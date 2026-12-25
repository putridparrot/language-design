using System.Text;

namespace Piper.Mcp;

/// <summary>
/// Piper's own reference, the language's and the plugins', as this version has it (language.md and plugins.md, built in),
/// by topic: each heading's section.
/// </summary>
internal static class Reference
{
    /// <param name="Text">The section's own text, with its heading; its subsections are topics of their own.</param>
    /// <param name="Parent">The title of the section a subsection is in.</param>
    private sealed record Topic(string Document, string Title, string? Parent, string Text)
    {
        /// <summary>The title without Markdown's marks, which nobody asks by.</summary>
        public string Name { get; } = Title.Replace("`", "");
    }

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

    /// <summary>The section named <paramref name="name"/>, or the only one whose name has it; otherwise those to choose from.</summary>
    public static string Section(string name)
    {
        name = name.Replace("`", "").Trim();
        var found = Topics.Value.Where(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0)
            found = [.. Topics.Value.Where(t => t.Name.Contains(name, StringComparison.OrdinalIgnoreCase))];
        switch (found)
        {
            case []:
                var mentions = Search(name);
                throw new ToolException($"No topic's name has '{name}'. " + (mentions ?? "Nothing mentions it either; call 'reference' with no arguments for the topics."));
            case [var topic]:
                var inside = Topics.Value.Where(t => t.Document == topic.Document && t.Parent == topic.Title).Select(t => t.Name).ToList();
                return topic.Text + (inside.Count == 0 ? "" : $"\n\nTopics in it: {string.Join("; ", inside)}");
            default:
                return $"Several topics' names have '{name}'; ask for one by its whole name:\n" + string.Concat(found.Select(t => $"- {t.Name}\n"));
        }
    }

    /// <summary>The topics whose text has <paramref name="words"/>, those with most first, with the first line; null if none does.</summary>
    public static string? Search(string words)
    {
        var found = Topics.Value
            .Select(t => (Topic: t, Lines: t.Text.Split('\n').Where(l => l.Contains(words, StringComparison.OrdinalIgnoreCase)).ToList()))
            .Where(t => t.Lines.Count > 0)
            .OrderByDescending(t => t.Lines.Count)
            .Take(15)
            .ToList();
        return found.Count == 0 ? null
            : $"Topics that mention '{words}':\n" + string.Concat(found.Select(t => $"- {t.Topic.Name} ({t.Lines.Count}): {t.Lines[0].Trim()}\n"));
    }
}
