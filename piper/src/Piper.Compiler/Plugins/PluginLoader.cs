using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Piper.Diagnostics;
using Piper.Text;

namespace Piper.Plugins;

/// <summary>
/// Loads the plugins a piper.json lists: each assembly's public, non-abstract <see cref="IPiperPlugin"/> types with a
/// parameterless constructor.
/// </summary>
/// <remarks>
/// Each assembly gets its own load context, which shares Piper.Compiler with the compiler (so its types are the
/// compiler's) and resolves the plugin's other dependencies from its folder. The assembly is read into memory rather
/// than loaded from its file, so the language server doesn't lock it, and is reloaded when the file changes.
/// </remarks>
public static class PluginLoader
{
    private static readonly ConcurrentDictionary<string, (DateTime Written, ImmutableArray<IPiperPlugin> Plugins)> Loaded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Where the plugins that come with piper are: a folder per plugin, named as a piper.json names it
    /// (<c>plugins/web/Piper.Plugins.Web.dll</c>), beside the compiler.
    /// </summary>
    public static string BundledDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "plugins");

    /// <summary>The names of the plugins that come with piper, such as <c>web</c>.</summary>
    public static ImmutableArray<string> BundledNames =>
        Directory.Exists(BundledDirectory) ? [.. Directory.GetDirectories(BundledDirectory).Select(Path.GetFileName).OfType<string>().Order()] : [];

    /// <summary>
    /// Loads the plugin assemblies at <paramref name="paths"/>, relative to <paramref name="directory"/> (the program's
    /// folder), or named, as <c>web</c>, for one that comes with piper or was added with <c>piper plugin add</c>
    /// (<see cref="AddedPlugins"/>). Errors are reported against <paramref name="project"/>, the piper.json, when given.
    /// </summary>
    public static (ImmutableArray<IPiperPlugin> Plugins, ImmutableArray<Diagnostic> Errors) Load(
        string directory, IEnumerable<string> paths, SourceText? project = null)
    {
        var diagnostics = new DiagnosticBag { CurrentSource = project };
        var plugins = ImmutableArray.CreateBuilder<IPiperPlugin>();
        foreach (var relative in paths)
        {
            string path;
            if (IsBundledName(relative))
            {
                if ((BundledAssembly(relative) ?? AddedPlugins.Find(relative)) is not { } bundled)
                {
                    var names = BundledNames;
                    var added = AddedPlugins.Names;
                    var known = names.IsEmpty ? "no plugins come with this copy of piper" : $"it isn't one that comes with piper ({string.Join(", ", names)})";
                    if (!added.IsEmpty)
                        known += $" or one added with 'piper plugin add' ({string.Join(", ", added)})";
                    diagnostics.ReportPluginLoadFailed(relative, $"{known}. Add it with 'piper plugin add <folder>', or give the path to its assembly.");
                    continue;
                }
                path = bundled;
            }
            else
                path = Path.GetFullPath(Path.Combine(directory, relative));
            try
            {
                if (!File.Exists(path))
                {
                    diagnostics.ReportPluginLoadFailed(relative, "the file doesn't exist.");
                    continue;
                }
                var written = File.GetLastWriteTimeUtc(path);
                if (!Loaded.TryGetValue(path, out var cached) || cached.Written != written)
                    Loaded[path] = cached = (written, LoadAssembly(path));
                if (cached.Plugins.IsEmpty)
                    diagnostics.ReportPluginLoadFailed(relative, $"it has no public type implementing {nameof(IPiperPlugin)} with a parameterless constructor.");
                plugins.AddRange(cached.Plugins);
            }
            catch (Exception exception) when (exception is IOException or BadImageFormatException or ReflectionTypeLoadException or TargetInvocationException or MissingMethodException or TypeLoadException or MissingFieldException)
            {
                diagnostics.ReportPluginLoadFailed(relative, Explain(exception.InnerException ?? exception));
            }
            catch (PluginVersionException exception)
            {
                diagnostics.ReportPluginLoadFailed(relative, exception.Message);
            }
        }
        return (plugins.ToImmutable(), [.. diagnostics]);
    }

    /// <summary>
    /// A plugin failure's message. A plugin built against another version of Piper.Compiler fails when it uses
    /// something this version has changed: then the .NET exception (a missing method or type) is the symptom, and the
    /// message says so, and that rebuilding the plugin is the cure.
    /// </summary>
    public static string Explain(Exception exception) => exception is MissingMethodException or MissingFieldException or TypeLoadException
        ? $"{exception.Message} It was probably built against another version of piper's compiler: rebuild it against this one ({CompilerVersion})."
        : exception.Message;

    private static Version CompilerVersion => typeof(IPiperPlugin).Assembly.GetName().Version!;

    private sealed class PluginVersionException(string message) : Exception(message);

    /// <summary>`web` rather than `../plugins/Web.dll`: a name, without a folder or extension.</summary>
    internal static bool IsBundledName(string entry) =>
        entry.Length > 0 && entry.IndexOfAny(['/', '\\', '.']) < 0;

    /// <summary>The assembly of the bundled plugin <paramref name="name"/>: the Piper.Plugins one in its folder; null if there's none.</summary>
    public static string? BundledAssembly(string name)
    {
        var folder = Path.Combine(BundledDirectory, name);
        return Directory.Exists(folder) && Directory.GetFiles(folder, "Piper.Plugins.*.dll") is [var assembly] ? assembly : null;
    }

    /// <summary>
    /// The full paths of the assemblies <paramref name="plugin"/>'s <see cref="IPiperPlugin.References"/> names, beside
    /// its own. A plugin not loaded from a file (one a test constructs) has its references relative to the current folder.
    /// </summary>
    public static IEnumerable<string> References(IPiperPlugin plugin)
    {
        var folder = Folders.TryGetValue(plugin, out var loadedFrom) ? loadedFrom : Directory.GetCurrentDirectory();
        return plugin.References.Select(reference => Path.GetFullPath(Path.Combine(folder, reference)));
    }

    /// <summary>The folder each loaded plugin's assembly is in, for its <see cref="IPiperPlugin.References"/>.</summary>
    private static readonly ConditionalWeakTable<IPiperPlugin, string> Folders = [];

    private static ImmutableArray<IPiperPlugin> LoadAssembly(string path)
    {
        var context = new PluginLoadContext(path);
        using var stream = new MemoryStream(File.ReadAllBytes(path));
        var assembly = context.LoadFromStream(stream);
        // A plugin built against a newer compiler may use what this one doesn't have; better to say so than fail later.
        if (assembly.GetReferencedAssemblies().FirstOrDefault(name => name.Name == typeof(IPiperPlugin).Assembly.GetName().Name) is { Version: { } built } &&
            built > CompilerVersion)
            throw new PluginVersionException($"it was built for a newer piper (its compiler is {built}, this one's is {CompilerVersion}); update piper, or rebuild the plugin against this one.");
        ImmutableArray<IPiperPlugin> plugins = [.. assembly.GetExportedTypes()
            .Where(type => typeof(IPiperPlugin).IsAssignableFrom(type) && type is { IsAbstract: false, IsInterface: false } &&
                           type.GetConstructor(Type.EmptyTypes) is not null)
            .Select(type => (IPiperPlugin)Activator.CreateInstance(type)!)];
        foreach (var plugin in plugins)
            Folders.AddOrUpdate(plugin, Path.GetDirectoryName(path)!);
        return plugins;
    }

    private sealed class PluginLoadContext(string path) : AssemblyLoadContext($"Piper plugin {Path.GetFileName(path)}")
    {
        private readonly AssemblyDependencyResolver _resolver = new(path);

        protected override Assembly? Load(AssemblyName name)
        {
            // Assemblies the compiler has (Piper.Compiler itself, and the framework's) are shared, not loaded again.
            if (Default.Assemblies.Any(loaded => AssemblyName.ReferenceMatchesDefinition(name, loaded.GetName())))
                return null;
            return _resolver.ResolveAssemblyToPath(name) is { } dependency ? LoadFromAssemblyPath(dependency) : null;
        }
    }
}
