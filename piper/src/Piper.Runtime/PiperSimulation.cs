namespace Piper.Runtime;

/// <summary>
/// Runs code deterministically, as FoundationDB and TigerBeetle test themselves: on one thread, with a simulated clock,
/// every choice of what runs next (which actor's message, which timer, which continuation), and every fault (a message
/// lost, a node crashing), made from one seed. So a run is the same every time it's given the same seed, a race found in
/// one run of thousands (<see cref="Explore"/>) is repeated exactly by running its seed again (<see cref="Run"/>), and
/// simulated time races ahead, so a test of minutes of timeouts and heartbeats takes milliseconds.
/// <code>
/// PiperSimulation.Explore(500, async sim => {
///     let cluster = await SimulatedCluster.StartAsync(sim, 3, …);  // nodes on a simulated network (Piper.Actors.Remote)
///     …                                                          // drive it, inject faults, check what's true
/// });
/// </code>
/// A failing run is shrunk, as a property test's values are: its choices are a list (<see cref="PiperChoices"/>), in
/// which 0 is always the calmest choice (the oldest ready work runs next, no message is lost, the shortest latency, no
/// fault), and the list is made shorter and lower while the run still fails the same way. What's reported is the run
/// fewest choices away from the calmest that still fails, with its timeline: the race, without the noise.
/// Whatever the body starts takes its time, randomness and background work from <see cref="PiperRuntime.Current"/>,
/// which is the simulation: Piper's actors, clusters and failure policies do, and so does a program's own code (the
/// compiler routes its clock, delays and random numbers there). Code that starts a thread or does real I/O isn't
/// simulated, and makes runs differ; the timeline says when work arrived from outside.
/// </summary>
public sealed class PiperSimulation : PiperRuntime
{
    /// <summary>Simulated time starts here, the same in every run.</summary>
    public static readonly DateTimeOffset Epoch = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Choices one run may make: one at every step with a choice to make, and one for each fault and latency.</summary>
    private const int MaxChoices = 50_000_000;

    private readonly PiperChoices _choices;
    private readonly Random _random;
    private readonly Clock _clock;
    private readonly List<(SendOrPostCallback Callback, object? State)> _ready = [];
    private readonly PriorityQueue<Timer, (long Due, long Order)> _timers = new();
    private readonly Queue<SimulationLine> _timeline = new();
    private readonly List<Func<Task>> _atEnd = [];
    private readonly Lock _gate = new();
    private Thread? _thread;
    private long _now;          // ticks since the epoch
    private long _timerOrder;
    private long _steps;
    private long _lines;
    private bool _outside;

    /// <summary>The choices this run made that weren't the calmest, when it's recording them (a failure's replay); else null.</summary>
    private readonly List<SimulationChoice>? _departures;

    /// <summary>What a choice made now is, if what draws it doesn't say.</summary>
    private string _kind = ProgramDraw;

    private const string ProgramDraw = "a random number the program drew";

    private PiperSimulation(int seed, SimulationOptions options, PiperChoices choices, bool record)
    {
        Seed = seed;
        Options = options;
        _choices = choices;
        _random = new ChoiceRandom(choices);
        _clock = new Clock(this);
        if (record)
        {
            _departures = [];
            choices.Drew = Drew;
        }
    }

    /// <summary>The simulation the running code is in (a <c>simulate</c> test's): an InvalidOperationException outside one.</summary>
    public static PiperSimulation Running => PiperRuntime.Current as PiperSimulation
        ?? throw new InvalidOperationException("This isn't running in a simulation: a test marked `simulate` (or PiperSimulation.Run) runs in one.");

    /// <summary>The seed this run's choices come from: running it again repeats the run.</summary>
    public int Seed { get; }

    public SimulationOptions Options { get; }

    public override TimeProvider Time => _clock;

    /// <summary>Random numbers from the run's choices: a seed's, or a shrunk run's. 0 (as a choice) is the lowest.</summary>
    public override Random Random => _random;

    public override bool IsSimulated => true;

    public override TaskCreationOptions Continuations => TaskCreationOptions.None;

    /// <summary>Simulated time since the run started.</summary>
    public TimeSpan Elapsed => TimeSpan.FromTicks(_now);

    /// <summary>What happened, in order, each line stamped with its simulated time: what <see cref="Log"/> and
    /// <see cref="Trace"/> were told, and the simulation's own notes (a fault injected, a node crashing).</summary>
    public IReadOnlyList<string> Timeline => [.. _timeline.Select(l => l.ToString())];

    /// <summary>The same lines, each with its number in the run and whether it's notable.</summary>
    public IReadOnlyList<SimulationLine> Lines => [.. _timeline];

    /// <summary>
    /// The choices this run made that weren't the calmest, each with when and what it decided, if it's recording them: a
    /// failure's run is replayed to record them (after shrinking), so a run that passes pays nothing for them.
    /// </summary>
    public IReadOnlyList<SimulationChoice> Departures => _departures is null ? [] : [.. _departures];

    /// <summary>How many things the simulation has run: continuations, timers and started work.</summary>
    public long Steps => _steps;

    /// <summary>Adds a notable line to the timeline, stamped with the simulated time: what a failure's report shows
    /// leading up to it (what the program logs, a node crashing, a flag's answer).</summary>
    public void Log(string line) => Add(line, notable: true);

    /// <summary>Adds a routine line (a message delivered): kept in the timeline, but counted rather than shown in a
    /// failure's report, unless it's just before the failure.</summary>
    public void Trace(string line) => Add(line, notable: false);

    private void Add(string line, bool notable)
    {
        lock (_timeline)
        {
            if (_timeline.Count >= Options.TimelineLimit)
                _timeline.Dequeue();
            _timeline.Enqueue(new SimulationLine(++_lines, Elapsed, line, notable));
        }
    }

    /// <summary>
    /// True with probability <paramref name="probability"/>: one of the run's choices, false when the choice is 0, so
    /// shrinking a failing run takes away the faults it doesn't need. <paramref name="label"/> says what it means when
    /// it's true (<c>() =&gt; $"lost: {from} -&gt; {to}"</c>), made only when a failure's run is replayed.
    /// <paramref name="stream"/> names whose choice it is (see <see cref="Choosing"/>).
    /// </summary>
    public bool Chance(double probability, Func<string>? label = null, string? stream = null) =>
        probability > 0 && (probability >= 1 || Choosing(
            () => _random.NextDouble() >= 1 - probability,
            taken => taken ? label?.Invoke() ?? $"a chance of {probability:0.###}, taken" : null,
            "a chance, not taken", stream));

    /// <summary>
    /// A time between <paramref name="least"/> and <paramref name="most"/>, chosen by the run (the least for choice 0).
    /// <paramref name="label"/> says what it's the time of, when it's more than the least (<c>() =&gt; "slow: …"</c>), and
    /// <paramref name="stream"/> whose choice it is (see <see cref="Choosing"/>).
    /// </summary>
    public TimeSpan Between(TimeSpan least, TimeSpan most, Func<string>? label = null, string? stream = null) =>
        most <= least ? least : Choosing(
            () => least + TimeSpan.FromTicks((long)(_random.NextDouble() * (most - least).Ticks)),
            time => $"{label?.Invoke() ?? "a time"}: {Duration(time, least)}, not {Duration(least)}",
            "a time", stream);

    /// <summary>
    /// Makes one decision from the run's choices (<paramref name="draw"/>, which may draw several), and if any wasn't
    /// the calmest, records them as one, labelled by <paramref name="label"/> given what was decided, or by
    /// <paramref name="kind"/> if it answers null. Without a recording (a run that's exploring or shrinking), it only draws.
    /// <paramref name="stream"/> names whose choices they are ("chaos", "network sim:1 -&gt; sim:2"): each stream's
    /// choices are its own while a failure is shrunk, so calming another's doesn't change which of its choices it gets.
    /// Without one, they're the stream of the decision this is part of, or the program's own.
    /// </summary>
    public T Choosing<T>(Func<T> draw, Func<T, string?> label, string kind = "a choice the simulation made", string? stream = null)
    {
        var outerStream = _choices.Stream;
        if (stream is not null)
            _choices.Stream = StreamId(stream);
        try
        {
            return _departures is null ? draw() : Recording(draw, label, kind);
        }
        finally
        {
            _choices.Stream = outerStream;
        }
    }

    /// <summary>A stream's number, the same in every run (unlike a string's hash code, which differs between processes).</summary>
    private static int StreamId(string stream)
    {
        var hash = 2166136261u;
        foreach (var c in stream)
            hash = (hash ^ c) * 16777619u;
        // 0 is the program's own stream.
        return hash == 0 ? 1 : (int)hash;
    }

    /// <summary>The stream of the scheduler's choices: which ready work runs next.</summary>
    private static readonly int SchedulerStream = StreamId("scheduler");

    private T Recording<T>(Func<T> draw, Func<T, string?> label, string kind)
    {
        int from;
        lock (_departures!)
            from = _departures.Count;
        var saved = _kind;
        _kind = kind;
        T result;
        try
        {
            result = draw();
        }
        finally
        {
            _kind = saved;
        }
        lock (_departures)
        {
            if (_departures.Count > from)
            {
                var first = _departures[from];
                List<int> indexes = [.. _departures.Skip(from).SelectMany(d => d.Indexes)];
                _departures.RemoveRange(from, _departures.Count - from);
                _departures.Add(first with { Label = label(result) ?? first.Label, Indexes = indexes });
            }
        }
        return result;
    }

    /// <summary>Records a choice that wasn't the calmest, as what's drawing it says it is.</summary>
    private void Drew(int index, ulong value)
    {
        if (value == 0)
            return;
        lock (_departures!)
            _departures.Add(new SimulationChoice(Elapsed, _lines, _kind) { Indexes = [index] });
    }

    /// <summary>A time as a failure's report shows it, in the largest of Piper's duration units it reaches (ms, s, min,
    /// h, days): 500 ms, 1.5 s, 1 min, 2 h, 7 days. Compared with <paramref name="than"/>, as precisely as it takes to
    /// differ from it, so a time just over the least isn't shown as it.</summary>
    internal static string Duration(TimeSpan time, TimeSpan? than = null)
    {
        var magnitude = time.Duration();
        var (value, unit) =
            magnitude < TimeSpan.FromSeconds(1) ? (time.TotalMilliseconds, "ms")
            : magnitude < TimeSpan.FromMinutes(1) ? (time.TotalSeconds, "s")
            : magnitude < TimeSpan.FromHours(1) ? (time.TotalMinutes, "min")
            : magnitude < TimeSpan.FromDays(1) ? (time.TotalHours, "h")
            : (time.TotalDays, time.TotalDays == 1 ? "day" : "days");
        var shown = $"{value:0.###} {unit}";
        return than is { } other && time != other && shown == Duration(other) ? $"{value:0.#######} {unit}" : shown;
    }

    /// <summary>Waits <paramref name="time"/> of simulated time (which passes at once, unless something's to be done).</summary>
    public override Task Delay(TimeSpan delay, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
            return Task.FromCanceled(cancellation);
        // Finished by the simulation's timer, or the cancellation, on its own thread: whatever follows runs as it comes
        // (no thread pool), so Task.WhenAny of it stays in the simulation.
        var done = new TaskCompletionSource();
        CancellationTokenRegistration registration = default;
        ITimer? timer = null;
        if (delay != Timeout.InfiniteTimeSpan)
            timer = _clock.CreateTimer(_ => { registration.Dispose(); done.TrySetResult(); }, null, delay < TimeSpan.Zero ? TimeSpan.Zero : delay, Timeout.InfiniteTimeSpan);
        if (cancellation.CanBeCanceled)
            registration = cancellation.Register(() => { timer?.Dispose(); done.TrySetCanceled(cancellation); });
        return done.Task;
    }

    /// <summary>Runs <paramref name="cleanUp"/> once the body has finished (stopping the nodes it started), so nothing it
    /// started is left waiting on a simulation that's gone.</summary>
    public void AtEnd(Func<Task> cleanUp) => _atEnd.Add(cleanUp);

    public override Task Start(Func<Task> work)
    {
        var done = new TaskCompletionSource();
        Enqueue(_ => _ = Relay(work, done), null);
        return done.Task;
    }

    private static async Task Relay(Func<Task> work, TaskCompletionSource done)
    {
        try
        {
            await work();
            done.TrySetResult();
        }
        catch (OperationCanceledException cancelled)
        {
            done.TrySetCanceled(cancelled.CancellationToken);
        }
        catch (Exception error)
        {
            done.TrySetException(error);
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> in a simulation seeded with <paramref name="seed"/>, to the end. If it fails, the run
    /// is shrunk (see the class's summary) and a <see cref="SimulationFailedException"/> thrown: the seed, which repeats
    /// it (shrinking included), why it failed, and the shrunk run's timeline. Blocks the calling thread, which the
    /// simulation runs on.
    /// </summary>
    public static void Run(int seed, Func<PiperSimulation, Task> body, SimulationOptions? options = null) =>
        Run<bool>(seed, async sim => { await body(sim); return true; }, options);

    /// <summary>The same, giving back what <paramref name="body"/> answers.</summary>
    public static T Run<T>(int seed, Func<PiperSimulation, Task<T>> body, SimulationOptions? options = null)
    {
        options ??= SimulationOptions.Default;
        // In streams, so shrinking one source's choices (the scheduler's) leaves the others' (a crash's) as they were.
        var run = Attempt(seed, new PiperChoices([], [], new Random(seed), 100) { Limit = MaxChoices }, body, options);
        if (run.Failure is null)
            return run.Result!;
        var (shrunk, shrinks, settled) = Shrink(run,
            (choices, streams) => Attempt(seed, new PiperChoices(choices, streams!, null, 100) { Limit = MaxChoices }, body, options),
            options.ShrinkAttempts);
        var (shown, recorded) = Recorded(shrunk,
            (choices, streams) => Attempt(seed, new PiperChoices(choices, streams!, null, 100) { Limit = MaxChoices }, body, options, record: true));
        var differences = recorded
            ? Compare(shown, (choices, streams) => Attempt(seed, new PiperChoices(choices, streams!, null, 100) { Limit = MaxChoices }, body, options))
            : [];
        throw new SimulationFailedException(seed, shown.Failure!, shown.Timeline)
        {
            Shrinks = shrinks, Departures = CountDepartures(shrunk.Choices), Lines = shown.Lines, Choices = shown.Departures,
            Recorded = recorded, AllNeeded = settled, ShrinkAttempts = options.ShrinkAttempts, Differences = differences,
            NearParting = options.NearParting,
        };
    }

    /// <summary>The most of a failure's choices each run again without, to show what it changed.</summary>
    private const int MostCompared = 10;

    /// <summary>
    /// What each of a failed run's first few choices changed: the run again without it (that choice the calmest, every
    /// other as it was, each stream its own), and where its timeline parts from the failed run's. One run per choice,
    /// only when a test fails, gives most of what tracing which message caused which would, without tracing every run.
    /// </summary>
    private static List<SimulationDifference> Compare<T>(Outcome<T> failed, Func<List<ulong>, IReadOnlyList<int>?, Outcome<T>> run)
    {
        List<SimulationDifference> differences = [];
        foreach (var choice in failed.Departures.Take(MostCompared))
        {
            var calmer = new List<ulong>(failed.Choices);
            foreach (var index in choice.Indexes)
                calmer[index] = 0;
            var without = run(calmer, failed.Streams);
            var (with, otherwise) = Parting(failed.Lines, without.Lines);
            // The first is often the choice's own doing (the crash, the LOST); the notable lines past it say what came of it.
            var (notableWith, notableOtherwise) = Parting(
                [.. failed.Lines.Where(l => l.Notable && !ReferenceEquals(l, with))],
                [.. without.Lines.Where(l => l.Notable && !ReferenceEquals(l, otherwise))]);
            differences.Add(new SimulationDifference(choice, without.Failure,
                without.Failure is { } failure && Same(failure, failed.Failure!), with, otherwise)
            {
                NotableWith = notableWith, NotableWithout = notableOtherwise,
            });
        }
        return differences;
    }

    /// <summary>The first line at which two runs' timelines differ (in time or text), in each: null for a run whose
    /// timeline had ended there, and both null if they don't differ.</summary>
    private static (SimulationLine? A, SimulationLine? B) Parting(IReadOnlyList<SimulationLine> a, IReadOnlyList<SimulationLine> b)
    {
        // Lines are numbered from the run's start; the earliest may have been let go (SimulationOptions.TimelineLimit).
        var (i, j) = (0, 0);
        while (i < a.Count && j < b.Count && a[i].Number != b[j].Number)
        {
            if (a[i].Number < b[j].Number)
                i++;
            else
                j++;
        }
        for (; i < a.Count && j < b.Count; i++, j++)
        {
            if (a[i].At != b[j].At || a[i].Text != b[j].Text)
                return (a[i], b[j]);
        }
        return (i < a.Count ? a[i] : null, j < b.Count ? b[j] : null);
    }

    /// <summary>
    /// A failed run again, recording what it did differently (<see cref="Departures"/>): the same choices make the same
    /// run, but if it now differs (work from outside the simulation), the run as it was, without them.
    /// </summary>
    private static (Outcome<T> Outcome, bool Recorded) Recorded<T>(Outcome<T> failed, Func<List<ulong>, IReadOnlyList<int>?, Outcome<T>> replay)
    {
        var again = replay(failed.Choices, failed.Streams);
        return again.Failure is { } failure && Same(failure, failed.Failure!) ? (again, true) : (failed, false);
    }

    /// <summary>
    /// Runs <paramref name="body"/> once, in a simulation whose choices come from <paramref name="choices"/>, without
    /// shrinking: for a simulated property test, whose values and run share their choices and are shrunk together.
    /// </summary>
    public static void Run(PiperChoices choices, Func<PiperSimulation, Task> body, SimulationOptions? options = null)
    {
        choices.Limit = MaxChoices;
        options ??= SimulationOptions.Default;
        Func<PiperSimulation, Task<bool>> run = async sim => { await body(sim); return true; };
        // The values were drawn first; the run's own choices are the rest, which a recording replays alone.
        var values = choices.Drawn.Count;
        var outcome = Attempt(0, choices, run, options);
        if (outcome.Failure is null)
            return;
        var (shown, recorded) = Recorded(outcome with { Choices = [.. outcome.Choices.Skip(values)] },
            (own, _) => Attempt(0, new PiperChoices(own, null, choices.Size) { Limit = MaxChoices }, run, options, record: true));
        // Shrunk with the values, by the property test, which knows how far.
        throw new SimulationFailedException(null, shown.Failure!, shown.Timeline)
        {
            Departures = CountDepartures(shown.Choices), Lines = shown.Lines, Choices = shown.Departures, Recorded = recorded,
        };
    }

    /// <summary>
    /// Runs <paramref name="body"/> in <paramref name="runs"/> simulations, each with its own seed (from
    /// <paramref name="seed"/> on, or a random one), stopping at the first that fails, shrunk: a
    /// <see cref="SimulationFailedException"/> naming its seed, which <see cref="Run"/> repeats.
    /// </summary>
    public static void Explore(int runs, Func<PiperSimulation, Task> body, int? seed = null, SimulationOptions? options = null)
    {
        var first = seed ?? Random.Shared.Next();
        for (var i = 0; i < runs; i++)
            Run(unchecked(first + i), body, options);
    }

    /// <summary>
    /// For a simulated property test: the case's choices themselves, as its last value, which the simulation goes on
    /// drawing from (<see cref="Run(PiperChoices, Func{PiperSimulation, Task}, SimulationOptions?)"/>), so the values
    /// and the run shrink together.
    /// </summary>
    public static IPiperGen Choices { get; } = new ChoicesGen();

    private sealed class ChoicesGen : PiperGen<PiperChoices>
    {
        public override PiperChoices Generate(PiperChoices choices) => choices;
    }

    /// <summary>One run: what it answered, or why it failed; its timeline; the choices it made; and, if it recorded them,
    /// those that weren't the calmest.</summary>
    private sealed record Outcome<T>(T? Result, Exception? Failure, IReadOnlyList<string> Timeline, List<ulong> Choices,
        IReadOnlyList<SimulationLine> Lines, IReadOnlyList<SimulationChoice> Departures, IReadOnlyList<int>? Streams);

    private static Outcome<T> Attempt<T>(int seed, PiperChoices choices, Func<PiperSimulation, Task<T>> body, SimulationOptions options, bool record = false)
    {
        var simulation = new PiperSimulation(seed, options, choices, record);
        var failure = simulation.Drive(body);
        return new Outcome<T>(failure is null ? (T)simulation._result! : default, failure, simulation.Timeline, [.. choices.Drawn],
            simulation.Lines, simulation.Departures, choices.Streams is { } streams ? [.. streams] : null);
    }

    /// <summary>
    /// Makes a failing run's choices simpler while it still fails the same way (the same type of exception, with the
    /// same message but for its numbers), in at most <paramref name="budget"/> runs. First fewer departures (choices
    /// that aren't the calmest): calming its tail (every choice after a point made 0), then runs of choices, longest
    /// first, then single ones, until a pass calms none. Only then lower ones: a run's latencies and pauses are drawn
    /// from up to 2^53, so lowering one by halves would take some fifty runs each, which is better spent on departures.
    /// Each run kept is simpler, so shrinking ends, and it's the same every time for a seed. Settled if the run it ends
    /// with is one a whole pass couldn't take any departure from: then each is needed.
    /// </summary>
    private static (Outcome<T> Best, int Shrinks, bool Settled) Shrink<T>(Outcome<T> best, Func<List<ulong>, IReadOnlyList<int>?, Outcome<T>> run, int budget)
    {
        var failure = best.Failure!;
        int attempts = 0, shrinks = 0;

        bool Try(List<ulong> candidate)
        {
            if (attempts >= budget || !Simpler(candidate, best.Choices))
                return false;
            attempts++;
            // Each candidate is the best's choices, some calmer or cut short: each still of the stream it was.
            var outcome = run(candidate, best.Streams);
            if (outcome.Failure is not { } failed || !Same(failed, failure) || !Simpler(outcome.Choices, best.Choices))
                return false;
            best = outcome;
            shrinks++;
            return true;
        }

        // Whether a pass took any departure away.
        bool Calmer()
        {
            // The calmest tail that still fails: every choice after the first so many at 0.
            foreach (var fraction in (double[])[0, 1 / 16.0, 1 / 8.0, 1 / 4.0, 1 / 2.0, 3 / 4.0])
            {
                if (Try([.. best.Choices.Take((int)(best.Choices.Count * fraction))]))
                    return true;
            }
            var improved = false;
            // Runs of choices, while there are enough departures that calming several at once saves runs; then each alone.
            for (var size = best.Choices.Count / 2; size >= 2 && CountDepartures(best.Choices) > FewDepartures && attempts < budget; size /= 2)
            {
                for (var start = 0; start + size <= best.Choices.Count && attempts < budget; start += size)
                {
                    if (best.Choices.Skip(start).Take(size).Any(c => c != 0) &&
                        Try([.. best.Choices.Take(start), .. Enumerable.Repeat(0UL, size), .. best.Choices.Skip(start + size)]))
                        improved = true;
                }
            }
            for (var i = 0; i < best.Choices.Count && attempts < budget; i++)
            {
                if (best.Choices[i] != 0 && Try(new List<ulong>(best.Choices) { [i] = 0 }))
                    improved = true;
            }
            return improved;
        }

        // Whether a pass lowered any choice: toward 0 by large steps first, as a choice can be up to 2^53 or more.
        bool Lower()
        {
            var improved = false;
            for (var i = 0; i < best.Choices.Count && attempts < budget; i++)
            {
                var value = best.Choices[i];
                foreach (var shift in (int[])[48, 32, 16, 8, 4, 1])
                {
                    if (value >> shift is var lower and > 0 && lower < value && Try(new List<ulong>(best.Choices) { [i] = lower }))
                    {
                        improved = true;
                        break;
                    }
                }
            }
            return improved;
        }

        // The run from which a whole pass took no departure: each of its departures is needed.
        Outcome<T>? settled = null;
        while (attempts < budget)
        {
            if (Calmer())
                continue;
            if (attempts >= budget)
                break;
            settled = best;
            if (!Lower())
                break;
        }
        return (best, shrinks, ReferenceEquals(settled, best));
    }

    /// <summary>How few departures a run has before shrinking tries each alone, rather than runs of them first.</summary>
    private const int FewDepartures = 16;

    /// <summary>The same failure: the same type, and the same message once its numbers are set aside.</summary>
    private static bool Same(Exception failed, Exception failure) =>
        failed.GetType() == failure.GetType() &&
        System.Text.RegularExpressions.Regex.Replace(failed.Message, @"-?\d+", "#") ==
        System.Text.RegularExpressions.Regex.Replace(failure.Message, @"-?\d+", "#");

    /// <summary>How many of a run's choices weren't the calmest (0).</summary>
    private static int CountDepartures(List<ulong> choices) => choices.Count(c => c != 0);

    /// <summary>Fewer choices that aren't 0, or as many and lower at the first that differs (trailing 0s aside).</summary>
    private static bool Simpler(List<ulong> candidate, List<ulong> best)
    {
        int a = CountDepartures(candidate), b = CountDepartures(best);
        if (a != b)
            return a < b;
        var count = Math.Max(candidate.Count, best.Count);
        for (var i = 0; i < count; i++)
        {
            ulong x = i < candidate.Count ? candidate[i] : 0, y = i < best.Count ? best[i] : 0;
            if (x != y)
                return x < y;
        }
        return false;
    }

    /// <summary>Runs the body to its end, and then what it left running: null, or why it failed.</summary>
    private Exception? Drive<T>(Func<PiperSimulation, Task<T>> body)
    {
        var context = SynchronizationContext.Current;
        _thread = Thread.CurrentThread;
        try
        {
            using (Use(this))
            {
                SynchronizationContext.SetSynchronizationContext(new Context(this));
                var started = Start(async () => { _result = await body(this); });
                var outcome = RunUntil(started);
                // Whatever the body started (nodes, heartbeats) is stopped, still in the simulation, before it's left.
                if (_atEnd.Count > 0)
                {
                    var cleanUp = Start(async () =>
                    {
                        for (var i = _atEnd.Count - 1; i >= 0; i--)
                            await _atEnd[i]();
                    });
                    RunUntil(cleanUp);
                }
                return outcome;
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    private object? _result;

    /// <summary>Runs until <paramref name="task"/> finishes: null, or why the run failed.</summary>
    private Exception? RunUntil(Task task)
    {
        var limit = Options.MaxTime.Ticks;
        while (!task.IsCompleted)
        {
            (SendOrPostCallback Callback, object? State)? next;
            try
            {
                next = Next();
            }
            catch (PiperDiscardException)
            {
                return new InvalidOperationException($"The run made more than {MaxChoices:N0} choices: something may be looping without waiting.");
            }
            if (next is { } step)
            {
                if (++_steps > Options.MaxSteps)
                    return new InvalidOperationException($"The run took more than {Options.MaxSteps:N0} steps: something may be looping without waiting.");
                try
                {
                    // Each step under a context of its own, so a continuation it completes is posted, not run inside it.
                    SynchronizationContext.SetSynchronizationContext(new Context(this));
                    step.Callback(step.State);
                }
                catch (Exception error)
                {
                    return new InvalidOperationException("Something run by the simulation threw, outside any task.", error);
                }
                continue;
            }
            if (!Advance(limit))
            {
                if (_now >= limit)
                    return new TimeoutException($"The run hadn't finished after {Duration(Options.MaxTime)} of simulated time.");
                return new InvalidOperationException(
                    "The run is stuck: nothing is left to do, and no timer is set, but it hasn't finished. It's waiting on something " +
                    "that won't happen (an ask with no timeout to a message that was lost), or on something outside the simulation.");
            }
        }
        return task.IsFaulted ? task.Exception!.InnerExceptions is [var only] ? only : task.Exception
            : task.IsCanceled ? new OperationCanceledException("The run was cancelled.") : null;
    }

    /// <summary>
    /// The next thing to run, chosen by the run among those ready (and timers due now), or null if none is: the one ready
    /// longest for choice 0, so a calm run runs things in the order they became ready.
    /// </summary>
    private (SendOrPostCallback Callback, object? State)? Next()
    {
        lock (_gate)
        {
            while (_timers.TryPeek(out var timer, out var at) && at.Due <= _now)
            {
                _timers.Dequeue();
                if (timer.Due(at.Order))
                    _ready.Add((static t => ((Timer)t!).Fire(), timer));
            }
            if (_ready.Count == 0)
                return null;
            var count = _ready.Count;
            // Labelled only when recording, as this is the simulation's busiest path.
            int index;
            if (count == 1)
            {
                index = 0;
            }
            else if (_departures is null)
            {
                var outer = _choices.Stream;
                _choices.Stream = SchedulerStream;
                index = (int)_choices.Draw((ulong)count);
                _choices.Stream = outer;
            }
            else
            {
                index = (int)Choosing(() => _choices.Draw((ulong)count), i => $"ran ready work out of order: {i} of {count} ready before it waited",
                    "ran ready work out of order", "scheduler");
            }
            var step = _ready[index];
            _ready.RemoveAt(index);
            return step;
        }
    }

    /// <summary>Moves the clock to the next timer that's set, unless it's past <paramref name="limit"/>: whether it moved.</summary>
    private bool Advance(long limit)
    {
        lock (_gate)
        {
            while (_timers.TryPeek(out var timer, out var at))
            {
                if (!timer.Due(at.Order))
                {
                    _timers.Dequeue();
                    continue;
                }
                if (at.Due > limit)
                {
                    _now = limit;
                    return false;
                }
                _now = Math.Max(_now, at.Due);
                return true;
            }
            return false;
        }
    }

    private void Enqueue(SendOrPostCallback callback, object? state)
    {
        lock (_gate)
        {
            if (_thread is not null && Thread.CurrentThread != _thread && !_outside)
            {
                _outside = true;
                Log("note: work arrived from outside the simulation (a real thread or I/O), so this run may not repeat exactly");
            }
            _ready.Add((callback, state));
        }
    }

    private void Schedule(Timer timer, long due)
    {
        lock (_gate)
        {
            var order = ++_timerOrder;
            timer.Order = order;
            _timers.Enqueue(timer, (due, order));
        }
    }

    /// <summary>Posts continuations to the simulation; a new one for each step (see <see cref="RunUntil"/>).</summary>
    private sealed class Context(PiperSimulation simulation) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => simulation.Enqueue(callback, state);

        public override void Send(SendOrPostCallback callback, object? state) => callback(state);

        public override SynchronizationContext CreateCopy() => this;
    }

    private sealed class Clock(PiperSimulation simulation) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Epoch + simulation.Elapsed;

        // From the epoch, not zero, as real timestamps are never near zero (code may take 0 to mean "never").
        public override long GetTimestamp() => Epoch.UtcTicks + simulation._now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(simulation, callback, state, ExecutionContext.Capture());
            timer.Change(dueTime, period);
            return timer;
        }
    }

    /// <summary>A timer on the simulated clock: it fires when the simulation chooses to run it, once its time comes.</summary>
    private sealed class Timer(PiperSimulation simulation, TimerCallback callback, object? state, ExecutionContext? context) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;
        private bool _disposed;

        /// <summary>Which scheduling of it is current: an earlier one, superseded by a <see cref="Change"/>, doesn't fire.</summary>
        public long Order { get; set; }

        public bool Due(long order) => !_disposed && order == Order;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (_disposed)
                return false;
            _period = period;
            Order = 0;
            if (dueTime != Timeout.InfiniteTimeSpan)
                simulation.Schedule(this, simulation._now + Math.Max(0, dueTime.Ticks));
            return true;
        }

        public void Fire()
        {
            if (_period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan)
                simulation.Schedule(this, simulation._now + _period.Ticks);
            if (context is null)
                callback(state);
            else
                ExecutionContext.Run(context, static s => { var (c, v) = ((TimerCallback, object?))s!; c(v); }, (callback, state));
        }

        public void Dispose() => _disposed = true;

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// How far a simulation may go before it's taken to have failed, how much of its timeline it keeps (the latest lines),
/// how many runs shrinking a failure may take, and how near its report looks for what a run did instead.
/// </summary>
public sealed record SimulationOptions(TimeSpan MaxTime, long MaxSteps, int TimelineLimit = 10_000, int ShrinkAttempts = 500)
{
    /// <summary>Seven days of simulated time (waiting days costs nothing when nothing else is happening), ten million
    /// steps, 500 runs to shrink a failure, and a second near a parting.</summary>
    public static readonly SimulationOptions Default = new(TimeSpan.FromDays(7), 10_000_000);

    /// <summary>
    /// In a failure's report, how near in simulated time the run without a choice's notable line must be to the run
    /// with it's (where their notable lines part) to be shown as what it did instead; further off, the report says
    /// there was nothing notable within it, and names the next. A second by default: longer for a system whose
    /// reactions take minutes (timeouts, retries, leases), shorter for one whose take milliseconds.
    /// </summary>
    public TimeSpan NearParting { get; init; } = TimeSpan.FromSeconds(1);

    // One setting changed each, as a simulated test's `simulate(maxTime: 1h, nearParting: 10s)` sets them.

    public SimulationOptions WithMaxTime(TimeSpan maxTime) => this with { MaxTime = maxTime };

    public SimulationOptions WithMaxSteps(long maxSteps) => this with { MaxSteps = maxSteps };

    public SimulationOptions WithTimelineLimit(int timelineLimit) => this with { TimelineLimit = timelineLimit };

    public SimulationOptions WithShrinkAttempts(int shrinkAttempts) => this with { ShrinkAttempts = shrinkAttempts };

    public SimulationOptions WithNearParting(TimeSpan nearParting) => this with { NearParting = nearParting };
}

/// <summary>
/// A simulated run that failed: its seed, which repeats it (shrinking included), why, how far it was shrunk, and what
/// happened up to the failure in the shrunk run.
/// </summary>
public sealed class SimulationFailedException(int? seed, Exception error, IReadOnlyList<string> timeline) : Exception(error.Message, error)
{
    /// <summary>The seed the run started from (0 for a run whose choices a property test made: its seed repeats it).</summary>
    public int Seed => seed ?? 0;

    /// <summary>Whether the run came from a seed of its own, which <see cref="PiperSimulation.Run(int, Func{PiperSimulation, Task}, SimulationOptions?)"/> repeats.</summary>
    public bool HasSeed => seed is not null;

    public IReadOnlyList<string> Timeline => timeline;

    /// <summary>How many times the failing run was made simpler.</summary>
    public int Shrinks { get; init; }

    /// <summary>How many of the shrunk run's choices weren't the calmest: the scheduling and faults the failure needs.</summary>
    public int Departures { get; init; }

    /// <summary>The run's timeline, each line numbered and marked notable or routine.</summary>
    public IReadOnlyList<SimulationLine> Lines { get; init; } = [];

    /// <summary>What the run did differently from the calmest run, each choice with when and what it decided.</summary>
    public IReadOnlyList<SimulationChoice> Choices { get; init; } = [];

    /// <summary>Whether <see cref="Choices"/> were recorded: the failed run was replayed, and failed the same way again.</summary>
    public bool Recorded { get; init; }

    /// <summary>
    /// Whether every choice left is needed: true if shrinking settled within its budget (it couldn't make any of them the
    /// calmest), false if it ran out first, and null if it isn't known (a property test shrinks its simulated runs).
    /// </summary>
    public bool? AllNeeded { get; init; }

    /// <summary>How many runs shrinking may take (<see cref="SimulationOptions.ShrinkAttempts"/>).</summary>
    public int ShrinkAttempts { get; init; }

    /// <summary>What each of the first few <see cref="Choices"/> changed, from the run again without it: for a run from
    /// a seed (a property test's run is shrunk with its values, so a choice can't be taken away alone).</summary>
    public IReadOnlyList<SimulationDifference> Differences { get; init; } = [];

    /// <summary>How near the run without a choice's notable line must be to be shown as what it did instead
    /// (<see cref="SimulationOptions.NearParting"/>).</summary>
    public TimeSpan NearParting { get; init; } = SimulationOptions.Default.NearParting;

    /// <summary>The routine lines always shown before the failure, with the notable ones.</summary>
    private const int LastLines = 10;

    /// <summary>The most choices or timeline entries a report lists without <c>whole</c>.</summary>
    private const int MostShown = 60;

    public override string Message
    {
        get
        {
            var shrunk = Shrinks == 0 ? "" : $" (shrunk {Shrinks} {(Shrinks == 1 ? "time" : "times")})";
            return (HasSeed ? $"The simulation with seed {Seed} failed{shrunk}: " : $"The simulation failed{shrunk}: ") +
                InnerException!.Message + "\n" +
                (HasSeed ? $"Repeat it with PiperSimulation.Run({Seed}, ...).\n" : "") +
                Report();
        }
    }

    /// <summary>
    /// What made the run fail, and what happened: the choices it made that weren't the calmest, then the lines leading up
    /// to the failure (the notable ones, the last few of any kind, and each choice, marked <c>&gt;</c>, with runs of routine
    /// lines counted), or with <paramref name="whole"/> every line kept. Its lines end with no newline.
    /// </summary>
    public string Report(bool whole = false)
    {
        var report = new List<string> { Cause() };
        var choices = Recorded ? Choices : [];
        foreach (var choice in choices.Take(whole ? int.MaxValue : MostShown))
        {
            report.Add("  " + choice);
            if (Differences.FirstOrDefault(d => ReferenceEquals(d.Choice, choice)) is { } difference)
                report.AddRange(Changed(difference));
        }
        if (!whole && choices.Count > MostShown)
            report.Add($"  ... and {choices.Count - MostShown} more");

        if (Lines.Count > 0)
        {
            report.Add(whole ? "The whole run (simulated time):" : "Leading up to it (simulated time):");
            report.AddRange(LeadingUp(whole));
        }
        return string.Join("\n", report);
    }

    /// <summary>
    /// What a choice changed, under it in the report: how the run went without it, and where the two runs part.
    /// </summary>
    private IEnumerable<string> Changed(SimulationDifference difference)
    {
        const string Indent = "                 ";   // under the choice's label
        var outcome = difference switch
        {
            { Failure: null } => "Without it, the run passes.",
            { FailsTheSame: true } => "Without it, the run fails the same way: it may not be needed.",
            { Failure: { } other } => $"Without it, the run fails otherwise: {FirstLine(other)}",
        };
        static string Line(SimulationLine? line) => line is null ? "(its timeline had ended)" : $"{line.At.TotalSeconds:0.000}s  {line.Text}";
        if (difference is { With: null, Without: null })
        {
            yield return Indent + outcome + " Their timelines don't differ.";
            yield break;
        }
        yield return Indent + outcome + " They part at:";
        yield return Indent + "  with it:     " + Line(difference.With);
        yield return Indent + "  without it:  " + Line(difference.Without);
        // Past that, where their notable lines part, if they do.
        if (difference is { NotableWith: null, NotableWithout: null })
            yield break;
        yield return Indent + "Then their notable lines part at:";
        yield return Indent + "  with it:     " + Line(difference.NotableWith);
        // The run without it may have nothing notable for a long while (nothing went wrong): its next notable line, far
        // off, would read as a counterpart. So it's shown as one only near the parting (SimulationOptions.NearParting).
        yield return Indent + "  without it:  " + (difference is { NotableWith: { } with, NotableWithout: { } without } && (without.At - with.At).Duration() > NearParting
            ? $"nothing notable within {PiperSimulation.Duration(NearParting)} (next: {Line(without)})"
            : Line(difference.NotableWithout));
    }

    /// <summary>An exception's message as one line, with its type unless it's an assertion's.</summary>
    private static string FirstLine(Exception error)
    {
        var message = error.Message.Split('\n')[0].TrimEnd();
        if (message.Length > 100)
            message = message[..97] + "...";
        return error is PiperAssertionException ? message : $"{error.GetType().Name}: {message}";
    }

    /// <summary>The report's first line: how far the run is from the calmest, and whether each choice is needed.</summary>
    private string Cause()
    {
        var count = Recorded ? Choices.Count : Departures;
        if (count == 0)
            return "What made it fail: nothing out of the ordinary. It fails in the calmest run:\n" +
                "  work runs in the order it became ready, nothing is lost, and every latency is the shortest.";
        var away = $"{count} {(count == 1 ? "choice" : "choices")} away from the calmest run";
        var needed = AllNeeded switch
        {
            true when count == 1 => ", needed (shrinking couldn't do without it)",
            true => ", each needed (shrinking couldn't do without any of them)",
            false => $", which may not all be needed (shrinking stopped at its {ShrinkAttempts} runs)",
            null => "",
        };
        var unknown = Recorded ? "" : " (which, it can't say: replayed, the run didn't fail the same way, so something outside the simulation changed it)";
        return $"What made it fail: {away}{needed}{unknown}" + (Recorded ? ":" : ".");
    }

    /// <summary>
    /// The timeline with each choice in its place, marked: every line with <paramref name="whole"/>, or else the notable
    /// ones and the last few, with what's left out counted.
    /// </summary>
    private List<string> LeadingUp(bool whole)
    {
        const string Gutter = "  ", Marker = "> ";
        const string Indent = "               ";   // under the text, past a line's time
        var choices = Recorded ? Choices : [];
        var entries = new List<(string Text, bool Shown)>();
        var next = 0;
        void ChoicesUpTo(long line)
        {
            for (; next < choices.Count && choices[next].AfterLine <= line; next++)
                entries.Add((Marker + choices[next], true));
        }

        var last = Lines.Count - LastLines;
        if (Lines[0].Number > 1)
            entries.Add(($"{Indent}... {Lines[0].Number - 1} earlier {(Lines[0].Number == 2 ? "line" : "lines")} not kept (SimulationOptions.TimelineLimit)", true));
        // Choices made before the first line kept.
        ChoicesUpTo(Lines[0].Number - 1);
        for (var i = 0; i < Lines.Count; i++)
        {
            var line = Lines[i];
            entries.Add((Gutter + line, whole || line.Notable || i >= last));
            ChoicesUpTo(line.Number);
        }
        ChoicesUpTo(long.MaxValue);

        var shown = new List<string>();
        for (var i = 0; i < entries.Count;)
        {
            if (entries[i].Shown)
            {
                shown.Add(entries[i++].Text);
                continue;
            }
            var start = i;
            while (i < entries.Count && !entries[i].Shown)
                i++;
            var left = i - start;
            shown.Add($"{Indent}... {left} routine {(left == 1 ? "line" : "lines")}");
        }
        if (whole || shown.Count <= MostShown)
            return shown;
        return [$"{Indent}... {shown.Count - MostShown} more before", .. shown.Skip(shown.Count - MostShown)];
    }
}

/// <summary>A line of a simulated run's timeline: its number in the run, when, what, and whether it's notable
/// (<see cref="PiperSimulation.Log"/>) or routine (<see cref="PiperSimulation.Trace"/>).</summary>
public sealed record SimulationLine(long Number, TimeSpan At, string Text, bool Notable)
{
    public override string ToString() => $"{At.TotalSeconds,10:0.000}s  {Text}";
}

/// <summary>
/// One of a run's choices that wasn't the calmest: when it was made, after which timeline line (its
/// <see cref="SimulationLine.Number"/>, 0 before any), and what it decided ("lost: sim:1 -&gt; sim:3: …").
/// </summary>
public sealed record SimulationChoice(TimeSpan At, long AfterLine, string Label)
{
    /// <summary>Where in the run's choices it was drawn (one decision may draw several), to make it the calmest.</summary>
    internal IReadOnlyList<int> Indexes { get; init; } = [];

    public override string ToString() => $"{At.TotalSeconds,10:0.000}s  {Label}";
}

/// <summary>
/// What one of a failed run's choices changed: how the run went without it (that choice the calmest, the rest as they
/// were), whether it failed, and so how, and the first line at which the two runs' timelines differ, in each (null
/// for one that had ended), or neither if they don't.
/// </summary>
public sealed record SimulationDifference(SimulationChoice Choice, Exception? Failure, bool FailsTheSame, SimulationLine? With, SimulationLine? Without)
{
    /// <summary>The first notable line (<see cref="PiperSimulation.Log"/>) at which the two runs differ, past those at
    /// which they first part (<see cref="With"/>, often the choice's own doing), in the run with the choice: what came of
    /// it, past the routine lines (null if the run had ended, or neither differs).</summary>
    public SimulationLine? NotableWith { get; init; }

    /// <summary>The same, in the run without it.</summary>
    public SimulationLine? NotableWithout { get; init; }
}

/// <summary>
/// A <see cref="Random"/> whose numbers are a run's choices (<see cref="PiperChoices"/>): a seed's when it's explored,
/// a shrunk list's when it's shrunk. Choice 0 is each method's lowest answer.
/// </summary>
internal sealed class ChoiceRandom(PiperChoices choices) : Random
{
    private const ulong DoubleBits = 1UL << 53;

    public override int Next() => (int)choices.Draw(int.MaxValue);

    public override int Next(int maxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxValue);
        return maxValue <= 1 ? 0 : (int)choices.Draw((ulong)maxValue);
    }

    public override int Next(int minValue, int maxValue)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minValue, maxValue);
        return maxValue - minValue <= 1 ? minValue : (int)(minValue + (long)choices.Draw((ulong)((long)maxValue - minValue)));
    }

    public override long NextInt64() => (long)choices.Draw(long.MaxValue);

    public override long NextInt64(long maxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxValue);
        return maxValue <= 1 ? 0 : (long)choices.Draw((ulong)maxValue);
    }

    public override long NextInt64(long minValue, long maxValue)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minValue, maxValue);
        return maxValue - minValue <= 1 ? minValue : unchecked(minValue + (long)choices.Draw(unchecked((ulong)(maxValue - minValue))));
    }

    public override double NextDouble() => choices.Draw(DoubleBits) / (double)DoubleBits;

    public override float NextSingle() => choices.Draw(1UL << 24) / (float)(1 << 24);

    public override void NextBytes(byte[] buffer) => NextBytes(buffer.AsSpan());

    public override void NextBytes(Span<byte> buffer)
    {
        for (var i = 0; i < buffer.Length; i++)
            buffer[i] = (byte)choices.Draw(256);
    }

    protected override double Sample() => NextDouble();
}
