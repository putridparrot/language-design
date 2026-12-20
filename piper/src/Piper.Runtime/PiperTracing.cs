using System.Diagnostics;

namespace Piper.Runtime;

/// <summary>
/// A program's own spans, from the <c>Piper.App</c> source, which the telemetry plugin exports with Piper's others
/// (<c>Piper.*</c>), so a program traces its own work with no setup: <c>using let span = PiperTracing.Start("Price");</c>.
/// With nothing listening, a span is None and costs nothing.
/// </summary>
public static class PiperTracing
{
    /// <summary>The source's name, to listen to: <c>Piper.App</c>.</summary>
    public const string Name = "Piper.App";

    private static readonly ActivitySource Source = new(Name);

    /// <summary>A span in the current trace, or starting one if there's none.</summary>
    public static Activity? Start(string name) => Source.StartActivity(name);

    /// <summary>
    /// A span starting a trace of its own, for a unit of work done apart from what led to it (a job's chunk, a message
    /// taken from a queue), so each is one trace rather than all of them one long one. It's linked to the current span,
    /// if there is one, so either leads to the other. Once it ends there's no current span, as it had no parent.
    /// </summary>
    public static Activity? StartTrace(string name)
    {
        if (!Source.HasListeners())
            return null;
        var current = Activity.Current;
        ActivityLink[]? links = current is null ? null : [new ActivityLink(current.Context)];
        // With no parent given, a span continues the current one: so for a new trace, there's none while it starts.
        Activity.Current = null;
        var started = Source.StartActivity(name, ActivityKind.Internal, default(ActivityContext), links: links);
        if (started is null)
            Activity.Current = current;
        return started;
    }
}
