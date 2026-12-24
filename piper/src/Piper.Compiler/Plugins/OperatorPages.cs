namespace Piper.Plugins;

/// <summary>
/// <c>piper doc</c>'s pages for whoever runs the program rather than codes against it: what it serves, what it sends
/// and receives, and what it reads from its configuration. Plugins fill them (<see cref="IPiperPlugin.Document"/>), as
/// they're what knows what an <c>endpoints</c> block or a <c>config</c> means.
/// </summary>
public enum OperatorPage
{
    /// <summary><c>configuration.md</c>: the keys the program reads, with their types, defaults and rules, and which are secret.</summary>
    Configuration,

    /// <summary><c>endpoints.md</c>: what it answers over HTTP, each route with what it takes and answers, and who may call it.</summary>
    Endpoints,

    /// <summary><c>messages.md</c>: the messages it sends and handles, and where they go.</summary>
    Messages,
}

/// <summary>A section of an operator page: a plugin's heading and Markdown, for one of its constructs.</summary>
public sealed record OperatorSection(OperatorPage Page, string Plugin, string Heading, string Markdown);
