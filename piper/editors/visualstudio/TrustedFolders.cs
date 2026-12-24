using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Piper.VisualStudio;

/// <summary>
/// The folders the user trusts: their programs' piper.json may load plugins, packages and assemblies, which can run code.
/// Kept in a file of their own, a folder a line, so one can be taken out again.
/// </summary>
internal static class TrustedFolders
{
    private static readonly string List = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Piper", "VisualStudio", "trusted-folders.txt");

    /// <summary>Whether <paramref name="path"/> is in a trusted folder, at any depth, or is one. If that can't be told, it isn't.</summary>
    public static bool Contains(string path)
    {
        try
        {
            var full = WithSeparator(path);
            return Read().Any(folder => full.StartsWith(WithSeparator(folder), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static void Add(string folder)
    {
        if (Contains(folder))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(List)!);
        File.AppendAllLines(List, [Path.GetFullPath(folder)]);
    }

    private static IEnumerable<string> Read() =>
        File.Exists(List) ? File.ReadAllLines(List).Where(line => Path.IsPathRooted(line)) : [];

    /// <summary>With a separator at the end, so C:\code isn't taken to hold C:\code-from-elsewhere.</summary>
    private static string WithSeparator(string path) => Path.GetFullPath(path).TrimEnd('\\', '/') + "\\";
}
