using System.Text;
using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Plugins.Shared;

/// <summary>
/// A clause that reads a section of the configuration itself, rather than through a <c>config</c>: <c>bus</c>,
/// <c>provider</c> and <c>database</c>, each <c>from "Section"</c>. <paramref name="Service"/> is the service or
/// database's type, without its namespace; for a bus, the transport's.
/// </summary>
internal sealed record SectionRead(string Clause, string Service, ExpressionSyntax Section);

/// <summary>
/// <c>piper doc</c>'s configuration page, for what a <c>server</c>'s and a <c>host</c>'s clauses read: which section, how
/// its <c>Provider</c> is chosen and what it is if it isn't set, and the settings each provider takes. The providers
/// are the ones Piper has; a plugin or the program can register more, so the page doesn't say there are no others.
/// </summary>
internal static class HostDocs
{
    /// <summary>A setting some of a service's providers take: which, and the rest of its line on the page.</summary>
    private sealed record Setting(string Key, string About);

    /// <summary>What a service's <c>Provider</c> can be: the local one (none if there's no default), the others, and their settings.</summary>
    private sealed record Choices(string Local, string Others, params Setting[] Settings);

    private const string Databases = "`sqlite`, `sqlserver` or `postgres`";

    private static readonly Setting Connection =
        new("Connection", $"`string`, required by {Databases}: the database's connection string. Keep one with a password out of appsettings.json, in the environment or a secret store");

    private static readonly Setting[] Address =
    [
        new("Host", "`string`, `127.0.0.1` if it isn't set, for `http` and `proto`: the address other nodes reach this one at"),
        new("Port", "`int`, any free port if it isn't set, for `http` and `proto`"),
    ];

    private static readonly Choices Database = new("sqlite", "`sqlserver` or `postgres`, each with its EF Core package in the program",
        Connection with { About = Connection.About.Replace($"required by {Databases}", "required") });

    /// <summary>The services Piper has providers of. OperatorDocTests checks these against the providers registered.</summary>
    private static readonly Dictionary<string, Choices> Services = new()
    {
        ["IMessageTransport"] = new("memory", "`rabbitmq` (the rabbitmq plugin)",
            new("Connection", "`string`, required by `rabbitmq`: the broker's URI, `amqp://…`. Keep one with a password out of appsettings.json, in the environment or a secret store"),
            new("Prefetch", "`int`, `16` if it isn't set, for `rabbitmq`: how many messages each subscription may be handling or holding at once")),
        ["IEventStore"] = new("memory", $"{Databases} (the data plugin, and the database's EF Core package)", Connection),
        ["IDistributedLocks"] = new("memory", $"{Databases} (the data plugin, and the database's EF Core package)", Connection),
        ["IClusterMembership"] = new("memory", $"`static`, or {Databases} (the data plugin, and the database's EF Core package)",
            new("Members", "`string`, required by `static`: every node's address, separated by commas"),
            Connection,
            new("Lease", $"a number of seconds, `30` if it isn't set, for {Databases}: how long a node is a member after it was last heard from")),
        ["IActorTransport"] = new("memory", "`http`, or `proto` (the proto-actor plugin)", Address),
        ["IFeatureFlags"] = new("config", "`openfeature`, or one the program names with `OpenFeatureFlags.Register` (the openfeature plugin), with its own settings",
            new Setting("<flag>", "for `config`, one for each flag: `true` or `false`, a percentage of keys (`10%`), or a section of variants and their shares (`blue: 50`, `green: 50`)")),
    };

    /// <summary>Writes a section of the page for each section of the configuration <paramref name="owner"/>'s clauses read.</summary>
    public static void Document(PluginAnalysis analysis, SourceText file, Token owner, IEnumerable<SectionRead> reads)
    {
        foreach (var section in reads.GroupBy(read => Section(file, read.Section)))
        {
            var text = new StringBuilder();
            foreach (var read in section.DistinctBy(read => (read.Clause, read.Service)))
                Read(text, owner.Text, section.Key.Name, section.Key.Literal, read);
            analysis.Document(OperatorPage.Configuration, $"{section.Key.Name} ({owner.Text})", text.ToString());
        }
    }

    /// <summary>The section's name, or, where it isn't written as a string, the code that gives it.</summary>
    private static (string Name, bool Literal) Section(SourceText file, ExpressionSyntax section) =>
        section is LiteralExpressionSyntax { Value: string name } ? (name, true) : (file.ToString(section.Span), false);

    private static void Read(StringBuilder text, string owner, string section, bool literal, SectionRead read)
    {
        var chooses = read.Clause switch
        {
            "bus" => "what its bus sends and receives messages through",
            "database" => $"the database `{read.Service}` is in",
            _ => $"its `{read.Service}`",
        };
        text.Append(literal ? $"Read from the `{section}` section" : $"Read from the section `{section}` names").Append($" as `{owner}` starts, to choose {chooses}:\n\n");

        string Key(string name) => literal ? $"`{section}:{name}`" : $"`{name}`";
        var choices = read.Clause == "database" ? Database : Services.GetValueOrDefault(read.Service);
        if (choices is null)
        {
            // A service of the program's own, or another plugin's: its providers are known only as it runs.
            text.Append($"- {Key("Provider")}: `string`, the name of a registered provider of `{read.Service}`; required unless it has a local one\n")
                .Append("- the settings that provider takes, in the same section\n\n");
            return;
        }
        text.Append($"- {Key("Provider")}: `string`, `{choices.Local}` if it isn't set{(choices.Others.Length > 0 ? $"; or {choices.Others}" : "")}\n");
        foreach (var setting in choices.Settings)
            text.Append($"- {Key(setting.Key)}: {setting.About}\n");
        text.Append('\n');
    }
}
