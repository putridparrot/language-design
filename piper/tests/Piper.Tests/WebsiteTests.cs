using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Piper.Diagnostics;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// Every Piper example on the website compiles, so the site can't go stale as the language changes. An example is a
/// <c>&lt;pre&gt;&lt;code class="lang-piper"&gt;</c> block. Most are snippets rather than whole files, so each is made
/// into one: the usings a reader takes for granted are added, and its statements go into a function, its declarations
/// staying at the top. What a snippet needs besides is said on its <c>&lt;code&gt;</c> element, where a reader (and the
/// copy button) doesn't see it:
/// <list type="bullet">
/// <item><c>data-plugins="actors web"</c>: the plugins it uses (or a <c>// piper.json: { "plugins": [...] }</c> line).</item>
/// <item><c>data-with="shapes"</c>: the example of that <c>id</c> on the same page, which it goes on from, compiled with it as another file of the program (with its plugins).</item>
/// <item><c>data-packages="Microsoft.EntityFrameworkCore.Sqlite@10.0.14"</c>: NuGet packages, as piper.json's "packages".</item>
/// <item><c>data-given="let n = -3;"</c>: what it assumes, put before it.</item>
/// <item><c>data-in="fn Load(text: string) =&gt; Result&lt;int, string&gt; { … Ok(port) }"</c>: the function its statements are in, with … where they go (for <c>?</c>, which needs a function returning a Result).</item>
/// <item><c>data-error="PIP0407"</c>: it shows a mistake, so it must fail with that error.</item>
/// </list>
/// An example with <c>…</c> in it leaves something out on purpose, so isn't compiled.
/// </summary>
public class WebsiteTests
{
    private static string WebsiteDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "website"));

    private sealed record Example(string Page, int Line, string Code, string? Id, string[] Plugins, string[] With, string? Given, string? In, string? Error, string[] Packages);

    private static readonly Regex Block = new("<pre><code class=\"lang-piper\"(?<attributes>[^>]*)>(?<code>.*?)</code></pre>", RegexOptions.Singleline);
    private static readonly Regex Attribute = new("(?<name>[\\w-]+)=\"(?<value>[^\"]*)\"");
    private static readonly Regex PiperJsonPlugins = new(@"//\s*piper\.json:.*""plugins"":\s*\[(?<names>[^\]]*)\]");

    private static readonly Lazy<List<Example>> Examples = new(() =>
    {
        var examples = new List<Example>();
        foreach (var path in Directory.GetFiles(WebsiteDirectory(), "*.html").Order())
        {
            var html = File.ReadAllText(path);
            foreach (Match match in Block.Matches(html))
            {
                var attributes = Attribute.Matches(match.Groups["attributes"].Value)
                    .ToDictionary(a => a.Groups["name"].Value, a => WebUtility.HtmlDecode(a.Groups["value"].Value));
                var code = WebUtility.HtmlDecode(Regex.Replace(match.Groups["code"].Value, "<[^>]+>", ""));
                var plugins = attributes.TryGetValue("data-plugins", out var named) ? named.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    : PiperJsonPlugins.Match(code) is { Success: true } json ? [.. json.Groups["names"].Value.Split(',').Select(n => n.Trim().Trim('"')).Where(n => n != "")]
                    : [];
                examples.Add(new Example(Path.GetFileName(path), html[..match.Index].Count(c => c == '\n') + 1, code,
                    attributes.GetValueOrDefault("id"), plugins,
                    attributes.TryGetValue("data-with", out var with) ? with.Split(' ', StringSplitOptions.RemoveEmptyEntries) : [],
                    attributes.GetValueOrDefault("data-given"), attributes.GetValueOrDefault("data-in"), attributes.GetValueOrDefault("data-error"),
                    attributes.TryGetValue("data-packages", out var packages) ? packages.Split(' ', StringSplitOptions.RemoveEmptyEntries) : []));
            }
        }
        return examples;
    });

    public static TheoryData<string> Compiled()
    {
        var data = new TheoryData<string>();
        foreach (var example in Examples.Value.Where(e => !Elided(e.Code)))
            data.Add($"{example.Page}:{example.Line}");
        return data;
    }

    /// <summary>Whether an example leaves something out on purpose: a … in its code, not in a comment saying what it shows.</summary>
    private static bool Elided(string code) => code.Split('\n').Any(line => Regex.Replace(line, "//.*$", "").Contains('…'));

    [Theory]
    [MemberData(nameof(Compiled))]
    public void Compiles(string where)
    {
        var example = Examples.Value.Single(e => $"{e.Page}:{e.Line}" == where);
        // The examples it goes on from are other files of the same program, each with its own namespace and usings,
        // and their plugins and packages are the program's too.
        var before = example.With.Select(id => Examples.Value.SingleOrDefault(e => e.Page == example.Page && e.Id == id)
            ?? throw new InvalidOperationException($"{where}: no example with id '{id}' on {example.Page}")).ToList();
        var files = before.Select((e, i) => new SourceText(Snippet(e.Given is { } g ? $"{g}\n{e.Code}" : e.Code, e.In, $"Before{i}"), $"{e.Id}.piper")).ToList();
        var source = Snippet(example.Given is { } given ? $"{given}\n{example.Code}" : example.Code, example.In);
        files.Add(new SourceText(source, "example.piper"));

        var result = Compilation.Compile(files, Options(
            [.. before.SelectMany(e => e.Plugins).Concat(example.Plugins).Distinct()],
            [.. before.SelectMany(e => e.Packages).Concat(example.Packages).Distinct()]));
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (example.Error is { } expected)
            Assert.True(errors.Any(e => e.Code == expected), $"{where} should fail with {expected}:\n{string.Join("\n", result.FormattedDiagnostics)}\n\n{source}");
        else
            Assert.True(result.Success, $"{where}:\n{string.Join("\n", result.FormattedDiagnostics)}\n\n{source}");
    }

    /// <summary>The website has examples, and most of them are compiled: what's left out with … is the exception.</summary>
    [Fact]
    public void Most_examples_are_compiled()
    {
        var all = Examples.Value.Count;
        var elided = Examples.Value.Count(e => Elided(e.Code));
        Assert.True(all > 50, $"only {all} examples found: has the markup changed?");
        Assert.True(elided * 3 < all, $"{elided} of {all} examples are left out with …");
    }

    // Compiling with plugins, as a program whose piper.json lists them: one project for each set of plugins.
    private static readonly ConcurrentDictionary<string, CompilationOptions> ByPlugins = new();

    private static CompilationOptions Options(string[] plugins, string[] packages)
    {
        var options = new CompilationOptions(IncludeTests: true);
        if (plugins.Length == 0 && packages.Length == 0)
            return options;
        return ByPlugins.GetOrAdd(string.Join(" ", plugins.Order().Concat(packages.Order())), key =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "piper-website-tests", string.Join("+", plugins.Order()) + (packages.Length > 0 ? $"+{packages.Length}-packages" : ""));
            Directory.CreateDirectory(folder);
            // data-packages="Name@1.2.3": piper.json's "packages".
            var listed = string.Join(", ", packages.Select(p => p.Split('@') is [var name, var version] ? $"\"{name}\": \"{version}\"" : throw new InvalidOperationException($"'{p}' isn't Name@Version")));
            File.WriteAllText(Path.Combine(folder, PiperProject.FileName),
                $$"""{ "plugins": [{{string.Join(", ", plugins.Select(p => $"\"{p}\""))}}], "packages": { {{listed}} } }""");
            var (project, errors) = LoadedProject.Load(folder);
            Assert.True(errors.IsEmpty, string.Join("\n", errors));
            return options with { Plugins = project!.Plugins, References = project.References };
        });
    }

    private static readonly string[] Usings = ["System", "System.Collections.Generic", "System.Linq", "System.Threading.Tasks"];

    // A line at the left margin that starts a statement rather than a declaration.
    private static readonly Regex Statement = new(
        @"^(let |mut |for |while |if |match |await |try |return |defer |using let |parallel |concurrency |\w*\$?""|'|re""|\(|\d|[A-Za-z_][\w.]*(<[^>]*>)?\s*(\(|\.|\[|\{|=[^>=]|\+=|-=|\?\?=|\?|\|>|$))");

    /// <summary>A snippet made a file: the usings it takes for granted, its declarations, and its statements in a function.</summary>
    internal static string Snippet(string code, string? within = null, string name = "")
    {
        var lines = code.Replace("\r", "").Split('\n');
        var head = new List<string>();          // namespace and usings
        var declarations = new List<string>();
        var statements = new List<string>();
        var waiting = new List<string>();       // comments and attributes, until what they're on
        List<string>? current = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var atMargin = line.Length > 0 && !char.IsWhiteSpace(line[0]) && line[0] is not ('}' or ')' or ']');
            if (!atMargin)
            {
                (current ?? waiting).Add(line);
                continue;
            }
            if (line.StartsWith("//") || Regex.IsMatch(line, @"^\[(\w+:\s*)?[A-Z][\w.]*(\(|\]|,)"))
            {
                waiting.Add(line);
                continue;
            }
            if (line.StartsWith("namespace ") || (line.StartsWith("using ") && !line.StartsWith("using let ")))
            {
                head.Add(line);
                current = null;
                continue;
            }
            current = Statement.IsMatch(line) ? statements : declarations;
            current.AddRange(waiting);
            waiting.Clear();
            // A value on a line of its own (`Light.Values   // [Red, Amber, Green]`) is shown, not used: discard it.
            var next = i + 1 < lines.Length ? lines[i + 1] : "";
            var bare = Regex.Replace(line, @"\s+//.*$", "").TrimEnd();
            if (current == statements && !Regex.IsMatch(bare, @"(;|\{|\}|\(|\[|,|=>|=|\+|-|\*|/|&&|\|\||\?\?|\|>|\?>)$")
                && !(next.Length > 0 && char.IsWhiteSpace(next[0]) && next.Trim() != "")
                && !Regex.IsMatch(bare, @"^(let|mut|for|while|if|match|try|return|defer|using|await using) "))
                line = $"let _ = {bare};";
            current.Add(line);
        }
        declarations.AddRange(waiting);

        var text = new List<string>(head.Where(h => h.StartsWith("namespace ")));
        text.AddRange(Usings.Where(u => !head.Contains($"using {u};")).Select(u => $"using {u};"));
        text.AddRange(head.Where(h => !h.StartsWith("namespace ")));
        text.AddRange(declarations);
        if (statements.Count > 0)
        {
            // In the function it's in (`data-in`, with … where the statements go), or one of its own.
            var (before, after) = within?.Split('…') is [var b, var a] ? (b, a) : (statements.Any(s => s.Contains("await ")) ? $"async fn WebsiteExample{name}() {{" : $"fn WebsiteExample{name}() {{", "}");
            text.Add(before);
            text.AddRange(statements);
            text.Add(after);
        }
        return string.Join("\n", text);
    }
}
