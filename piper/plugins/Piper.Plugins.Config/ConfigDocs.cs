using System.Text;
using Piper.Plugins;
using Piper.Syntax;

namespace Piper.Plugins.Config;

/// <summary>
/// <c>piper doc</c>'s configuration page: each <c>config</c>'s keys, with their types, defaults and rules, and which are
/// secret, so whoever runs the program knows what to set without reading its code.
/// </summary>
public sealed partial class ConfigPlugin
{
    public void Document(PluginAnalysis analysis)
    {
        var configs = analysis.Expansions.Select(e => e.Data).OfType<ConfigData>().ToList();
        var names = configs.Select(c => c.Name.Text).ToHashSet();
        foreach (var config in configs)
        {
            var text = new StringBuilder();
            if (config.Documentation is { } documentation)
                text.Append(documentation.Trim()).Append("\n\n");
            text.Append($"Read from the `{config.Section}` section{(config.Fields.Any(f => f.Secret) ? "; its secrets are best kept out of appsettings.json, in the environment or a secret store" : "")}:\n\n");
            foreach (var field in config.Fields)
                text.Append($"- {Key(config, field, names)}\n");
            if (config.Fields.IsEmpty)
                text.Append("- (no keys)\n");
            analysis.Document(OperatorPage.Configuration, config.Name.Text, text.ToString());
        }
    }

    /// <summary>
    /// One key: <c>`Smtp:port`: `int`, 587 if it isn't set; it must be port &gt; 0.</c> A nested config is the section
    /// under the key, a list its numbered children.
    /// </summary>
    private static string Key(ConfigData config, Field field, HashSet<string> configs)
    {
        string Code(SyntaxNode node) => config.File.ToString(node.Span);
        var key = $"`{config.Section}:{field.Name.Text}`";
        var type = Code(field.Type);
        var line = Kind(field.Type) switch
        {
            "nested" => $"{key}: a section, read as {(configs.Contains(type) ? $"[{type}](#{type.ToLowerInvariant()})" : $"`{type}`")}",
            "list" => $"{key}: a list of `{Code(((NamedTypeSyntax)field.Type).TypeArguments[0])}`, as `{config.Section}:{field.Name.Text}:0`, `:1`, …" +
                      (field.Default is { } listDefault ? $"; `{Code(listDefault)}` if there are none" : "; empty if there are none"),
            "optional" => $"{key}: `{type}`, optional" + (field.Default is { } optionalDefault ? $"; `{Code(optionalDefault)}` if it isn't set" : ""),
            _ => $"{key}: `{type}`" + (field.Default is { } @default ? $", `{Code(@default)}` if it isn't set" : ", required"),
        };
        if (field.Secret)
            line += ", **secret** (never logged or shown)";
        if (!field.Requires.IsEmpty)
            line += $"; it must be {string.Join(" and ", field.Requires.Select(r => $"`{Code(r)}`"))}";
        if (field.Documentation is { } documentation)
            line += $". {documentation.Trim().ReplaceLineEndings(" ")}";
        return line;
    }
}
