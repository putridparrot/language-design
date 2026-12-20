using System.Diagnostics;
using Piper.Runtime;

namespace Piper.Tests;

/// <summary>
/// A program's own spans (Piper.Runtime's PiperTracing): in the current trace, or starting one of their own linked to
/// it, as apps/grid's workers do for each chunk.
/// </summary>
public class PiperTracingTests
{
    [Fact]
    public void A_span_continues_the_trace_and_a_new_trace_is_linked_to_it()
    {
        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PiperTracing.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Add,
        };
        ActivitySource.AddActivityListener(listener);

        using (var request = PiperTracing.Start("Request"))
        {
            Assert.NotNull(request);
            using (var step = PiperTracing.Start("Step"))
                Assert.Equal(request.TraceId, step!.TraceId);

            using var chunk = PiperTracing.StartTrace("Chunk");
            Assert.NotNull(chunk);
            Assert.NotEqual(request.TraceId, chunk.TraceId);
            Assert.Equal(default, chunk.ParentSpanId);
            Assert.Equal(request.SpanId, Assert.Single(chunk.Links).Context.SpanId);
            // What's done in it is in its trace.
            using (var inside = PiperTracing.Start("Simulate"))
                Assert.Equal(chunk.TraceId, inside!.TraceId);
        }
        Assert.Equal(["Step", "Simulate", "Chunk", "Request"], stopped.Select(s => s.DisplayName));

        // Outside any span, a new trace has no link.
        using var alone = PiperTracing.StartTrace("Alone");
        Assert.Empty(alone!.Links);
    }
}
