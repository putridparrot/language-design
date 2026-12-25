using System.Text;
using System.Text.RegularExpressions;
using Piper.Plugins;

namespace Piper.Mcp;

/// <summary>
/// Piper's own reference, the language's and the plugins', as this version has it (language.md and plugins.md, built in),
/// by topic: each heading's section.
/// </summary>
internal static partial class Reference
{
    /// <param name="Text">The section's own text, with its heading; its subsections are topics of their own.</param>
    /// <param name="Parent">The title of the section a subsection is in.</param>
    private sealed record Topic(string Document, string Title, string? Parent, string Text)
    {
        /// <summary>The title without Markdown's marks, which nobody asks by.</summary>
        public string Name { get; } = Title.Replace("`", "");

        /// <summary>The assemblies of the plugins it's about, which its first paragraph links to; none for a topic of the language's.</summary>
        public IReadOnlyList<string> Plugins { get; } = [.. Blocks(Text).Skip(1).Take(1)
            .SelectMany(block => PluginLink().Matches(block)).Select(match => match.Groups[1].Value).Distinct()];

        public bool IsAbout(string plugin) =>
            PluginLoader.BundledAssembly(plugin) is { } assembly && Plugins.Contains(Path.GetFileNameWithoutExtension(assembly));
    }

    [GeneratedRegex(@"\]\(\.\./plugins/(Piper\.Plugins\.[\w.]+)")]
    private static partial Regex PluginLink();

    private static readonly Lazy<IReadOnlyList<Topic>> Topics = new(() => [.. Read("language.md"), .. Read("plugins.md")]);

    private static IEnumerable<Topic> Read(string document)
    {
        using var stream = typeof(Reference).Assembly.GetManifestResourceStream(document)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? title = null, section = null;
        var parent = (string?)null;
        var text = new StringBuilder();
        var code = false;
        while (reader.ReadLine() is { } line)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                code = !code;
            var level = code ? 0 : line.StartsWith("### ", StringComparison.Ordinal) ? 3 : line.StartsWith("## ", StringComparison.Ordinal) ? 2 : 0;
            if (level > 0)
            {
                if (title is not null)
                    yield return new Topic(document, title, parent, text.ToString().TrimEnd());
                text.Clear();
                title = line[(level + 1)..].Trim();
                if (level == 2)
                    section = title;
                parent = level == 3 ? section : null;
            }
            text.Append(line).Append('\n');
        }
        if (title is not null)
            yield return new Topic(document, title, parent, text.ToString().TrimEnd());
    }

    /// <summary>Every topic, for choosing one.</summary>
    public static string Contents()
    {
        var text = new StringBuilder("Topics (ask for one by its name, or part of it):\n");
        foreach (var document in Topics.Value.GroupBy(t => t.Document))
        {
            text.Append($"\n{document.Key}\n");
            foreach (var topic in document)
                text.Append(topic.Parent is null ? "- " : "  - ").Append(topic.Name).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>
    /// The section named <paramref name="name"/>, or the only one whose name has it, or about the plugin of that name;
    /// otherwise those to choose from. Where only plugins' topics have it, it's the one the program uses, if that's one
    /// of <paramref name="plugins"/>: two may share a word, as both kinds of `actor` do.
    /// </summary>
    public static string Section(string name, IReadOnlyCollection<string> plugins)
    {
        name = name.Replace("`", "").Trim();
        var found = Topics.Value.Where(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0)
            found = [.. Topics.Value.Where(t => t.Name.Contains(name, StringComparison.OrdinalIgnoreCase))];
        if (found.Count == 0 && PluginLoader.BundledNames.Contains(name))
            found = [.. Topics.Value.Where(t => t.IsAbout(name))];
        var others = "";
        if (found.Count > 1 && found.All(t => t.Plugins.Count > 0) && found.Where(t => plugins.Any(t.IsAbout)).ToList() is [var used])
        {
            others = $"\n\nThis is the program's plugin's. Other topics whose names have '{name}': {string.Join("; ", found.Where(t => t != used).Select(t => t.Name))}";
            found = [used];
        }
        switch (found)
        {
            case []:
                var mentions = Search(name);
                throw new ToolException($"No topic's name has '{name}'. " + (mentions ?? "Nothing mentions it either; call 'reference' with no arguments for the topics."));
            case [var topic]:
                var inside = Topics.Value.Where(t => t.Document == topic.Document && t.Parent == topic.Title).Select(t => t.Name).ToList();
                return topic.Text + (inside.Count == 0 ? "" : $"\n\nTopics in it: {string.Join("; ", inside)}") + others;
            default:
                return $"Several topics' names have '{name}'; ask for one by its whole name:\n" + string.Concat(found.Select(t => $"- {t.Name}\n"));
        }
    }

    /// <summary>The topics whose text has <paramref name="words"/>, those with most first, each with the first paragraph, list item or line of code that does; null if none does.</summary>
    public static string? Search(string words)
    {
        var found = Topics.Value
            .Select(t => (Topic: t, Blocks: Blocks(t.Text).Where(b => b.Contains(words, StringComparison.OrdinalIgnoreCase)).ToList()))
            .Where(t => t.Blocks.Count > 0)
            .OrderByDescending(t => t.Blocks.Count)
            .Take(15)
            .ToList();
        return found.Count == 0 ? null
            : $"Topics that mention '{words}':\n" + string.Concat(found.Select(t => $"\n## {t.Topic.Name} ({t.Blocks.Count})\n{Around(t.Blocks[0], words)}\n"));
    }

    /// <summary>A section's text as it's read: a paragraph or list item on one line, however it's wrapped, and code by the line.</summary>
    private static IEnumerable<string> Blocks(string text)
    {
        var block = new StringBuilder();
        var code = false;
        foreach (var line in text.Split('\n').Select(l => l.Trim()))
        {
            var fence = line.StartsWith("```", StringComparison.Ordinal);
            var alone = code || fence || line.StartsWith('|') || line.StartsWith('#');
            if (block.Length > 0 && (alone || line.Length == 0 || ListItem().IsMatch(line)))
            {
                yield return block.ToString();
                block.Clear();
            }
            if (fence)
                code = !code;
            else if (alone && line.Length > 0)
                yield return line;
            else if (line.Length > 0)
                block.Append(block.Length > 0 ? " " : "").Append(line);
        }
        if (block.Length > 0)
            yield return block.ToString();
    }

    [GeneratedRegex(@"^([-*]|\d+\.) ")]
    private static partial Regex ListItem();

    /// <summary>A long block's part around <paramref name="words"/>, from a word's start to another's end.</summary>
    private static string Around(string block, string words)
    {
        const int before = 200, longest = 600;
        if (block.Length <= longest)
            return block;
        var at = block.IndexOf(words, StringComparison.OrdinalIgnoreCase);
        var start = Math.Max(0, Math.Min(at - before, block.Length - longest));
        if (start > 0 && block.IndexOf(' ', start, at - start) is >= 0 and var space)
            start = space + 1;
        var end = Math.Min(block.Length, Math.Max(start + longest, at + words.Length));
        if (end < block.Length && block.LastIndexOf(' ', end) is var last && last >= at + words.Length)
            end = last;
        return $"{(start > 0 ? "… " : "")}{block[start..end]}{(end < block.Length ? " …" : "")}";
    }
}
