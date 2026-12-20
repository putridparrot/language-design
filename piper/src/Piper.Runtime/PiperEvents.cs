using System.Collections.Concurrent;
using System.Text.Json;

namespace Piper.Runtime;

/// <summary>
/// Where a <c>persisted</c> actor's events are kept: one stream for each actor (<c>Product/tea</c>), each event as
/// JSON, in order. An actor replays its stream as it starts, and appends the events of each message it handles
/// together, once its handler has finished.
/// </summary>
public interface IEventStore
{
    /// <summary>The stream's events, oldest first; none for a stream not written yet.</summary>
    Task<IReadOnlyList<string>> LoadAsync(string stream);

    /// <summary>
    /// Adds <paramref name="events"/> to the end of the stream, if it holds <paramref name="expected"/> events now;
    /// otherwise something else wrote to it (the same actor running twice, on two nodes), and this throws
    /// <see cref="EventStreamConflictException"/> having written nothing.
    /// </summary>
    Task AppendAsync(string stream, int expected, IReadOnlyList<string> events);

    /// <summary>
    /// The stream's events from the <paramref name="from"/>th (counting from 0) on: those after a snapshot. A store
    /// that can read part of a stream does; this one reads it all and skips the start.
    /// </summary>
    async Task<IReadOnlyList<string>> LoadAsync(string stream, int from) => [.. (await LoadAsync(stream)).Skip(from)];

    /// <summary>
    /// The stream's latest snapshot (its actor's state after its first <c>Version</c> events), or null if it has none,
    /// or the store doesn't keep them: then the actor replays all its events, which is slower but the same.
    /// </summary>
    Task<StoredSnapshot?> LoadSnapshotAsync(string stream) => Task.FromResult<StoredSnapshot?>(null);

    /// <summary>
    /// Keeps <paramref name="snapshot"/> as the stream's latest, unless it has a later one. A store that doesn't keep
    /// snapshots ignores it.
    /// </summary>
    Task SaveSnapshotAsync(string stream, StoredSnapshot snapshot) => Task.CompletedTask;

    /// <summary>
    /// Events of every stream whose name starts with <paramref name="prefix"/> (<c>Product/</c>: every product's), in the
    /// order they were saved, from just after <paramref name="after"/>, at most <paramref name="max"/>: what a projection
    /// reads. Events saved at once are ordered by stream and place. A store that can't is a NotSupportedException.
    /// </summary>
    Task<IReadOnlyList<StoredEventAt>> ReadAfterAsync(string prefix, EventPosition after, int max) =>
        throw new NotSupportedException($"{GetType().Name} can't read events across streams, which a projection needs.");
}

/// <summary>An event as a projection reads it: its stream, its place in it (from 0), its JSON, and when it was saved.</summary>
public sealed record StoredEventAt(string Stream, int Version, string Json, DateTime Saved)
{
    public EventPosition Position => new(Saved, Stream, Version);
}

/// <summary>Where an event is in the order a projection reads events in: when it was saved, then its stream and place.</summary>
public readonly record struct EventPosition(DateTime Saved, string Stream, int Version) : IComparable<EventPosition>
{
    /// <summary>Before every event saved at <paramref name="saved"/> or later.</summary>
    public static EventPosition Before(DateTime saved) => new(saved, "", -1);

    public int CompareTo(EventPosition other)
    {
        var bySaved = Saved.CompareTo(other.Saved);
        if (bySaved != 0)
            return bySaved;
        var byStream = string.CompareOrdinal(Stream, other.Stream);
        return byStream != 0 ? byStream : Version.CompareTo(other.Version);
    }
}

/// <summary>An actor's state as JSON, after the first <paramref name="Version"/> events of its stream.</summary>
public sealed record StoredSnapshot(int Version, string State);

/// <summary>A stream was written to by something else since this actor read it: two actors with one identity.</summary>
public sealed class EventStreamConflictException(string stream, int expected, int actual)
    : Exception($"The events of {stream} were written by something else: expected {expected} of them, found {actual}. " +
                "Is the same actor running twice?");

/// <summary>Events in memory: for tests, and programs whose actors needn't outlive the process.</summary>
public sealed class MemoryEventStore : IEventStore
{
    private readonly ConcurrentDictionary<string, List<string>> _streams = new();

    public Task<IReadOnlyList<string>> LoadAsync(string stream)
    {
        var events = _streams.GetOrAdd(stream, _ => []);
        lock (events)
            return Task.FromResult<IReadOnlyList<string>>([.. events]);
    }

    public Task AppendAsync(string stream, int expected, IReadOnlyList<string> events)
    {
        var existing = _streams.GetOrAdd(stream, _ => []);
        lock (existing)
        {
            if (existing.Count != expected)
                throw new EventStreamConflictException(stream, expected, existing.Count);
            existing.AddRange(events);
            var saved = PiperRuntime.Current.UtcNow;
            lock (_saved)
            {
                for (var i = 0; i < events.Count; i++)
                    _saved.Add(new StoredEventAt(stream, expected + i, events[i], saved));
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Every event, as it was saved, for reading across streams.</summary>
    private readonly List<StoredEventAt> _saved = [];

    public Task<IReadOnlyList<StoredEventAt>> ReadAfterAsync(string prefix, EventPosition after, int max)
    {
        lock (_saved)
        {
            return Task.FromResult<IReadOnlyList<StoredEventAt>>(
            [
                .. _saved.Where(e => e.Stream.StartsWith(prefix, StringComparison.Ordinal) && e.Position.CompareTo(after) > 0)
                    .OrderBy(e => e.Position).Take(max),
            ]);
        }
    }

    private readonly ConcurrentDictionary<string, StoredSnapshot> _snapshots = new();

    public Task<StoredSnapshot?> LoadSnapshotAsync(string stream) => Task.FromResult(_snapshots.GetValueOrDefault(stream));

    public Task SaveSnapshotAsync(string stream, StoredSnapshot snapshot)
    {
        _snapshots.AddOrUpdate(stream, snapshot, (_, kept) => kept.Version >= snapshot.Version ? kept : snapshot);
        return Task.CompletedTask;
    }

    /// <summary>The streams written, for a test to look at.</summary>
    public IReadOnlyList<string> Streams => [.. _streams.Keys.Order(StringComparer.Ordinal)];
}

/// <summary>
/// What a <c>persisted</c> actor's generated code calls: its events as JSON (a Piper enum: <c>{"kind": "Received",
/// "quantity": 5}</c>), and the events of the message being handled, saved together when it's done.
/// </summary>
public sealed class PiperEventLog<TEvent>(IEventStore store, string stream, PiperEventFormat<TEvent>? format = null)
{
    private readonly List<TEvent> _pending = [];

    /// <summary>How many events the stream held when last read or written: what the next append expects.</summary>
    private int _version;

    /// <summary>Where replaying starts: after the snapshot the actor's state was restored from, or 0.</summary>
    private int _from;

    /// <summary>The version of the latest snapshot this actor saved or read: when the next is due.</summary>
    private int _snapshotted;

    /// <summary>
    /// The stream's latest snapshot, for an actor that takes them, before it replays the events after it; one with
    /// <see cref="PiperSnapshot.Found"/> false if there's none. If the actor can't restore it (its state's types have
    /// changed since), it calls <see cref="ForgetSnapshot"/> and replays every event instead.
    /// </summary>
    public async Task<PiperSnapshot> LoadSnapshotAsync()
    {
        var stored = await store.LoadSnapshotAsync(stream);
        _from = _snapshotted = stored?.Version ?? 0;
        return stored is null ? PiperSnapshot.None : PiperSnapshot.Read(stored.State);
    }

    /// <summary>The snapshot couldn't be restored: replay every event, from the first.</summary>
    public void ForgetSnapshot() => _from = 0;

    /// <summary>The stream's events (after the snapshot restored, if any), decoded, to replay; and where the next append starts.</summary>
    public async Task<IReadOnlyList<TEvent>> ReplayAsync()
    {
        var stored = _from == 0 ? await store.LoadAsync(stream) : await store.LoadAsync(stream, _from);
        _version = _from + stored.Count;
        _from = 0;
        _pending.Clear();
        return [.. stored.Select(Read)];
    }

    /// <summary>How the events are read and written: as JSON, with their versions, upgrading older ones.</summary>
    private readonly PiperEventFormat<TEvent> _format = format ?? new PiperEventFormat<TEvent>();

    /// <summary>The events' current versions (see <see cref="PiperEventFormat{TEvent}.Versions"/>).</summary>
    public void Versions(string versions) => _format.Versions(versions);

    /// <summary>The same, and how to read older versions (see <see cref="PiperEventFormat{TEvent}.Upgrades{TPast}"/>).</summary>
    public void Upgrades<TPast>(string versions, Func<TPast, TEvent> upgrade) => _format.Upgrades(versions, upgrade);

    private TEvent Read(string json) => _format.Read(json, stream);

    private string Write(TEvent @event) => _format.Write(@event);
    /// <summary>Whether <paramref name="every"/> events have been saved since the last snapshot, so another is due.</summary>
    public bool SnapshotDue(int every) => _version - _snapshotted >= every;

    /// <summary>
    /// Keeps the actor's state, after the events saved so far, as the stream's latest snapshot. It's only to make
    /// starting quicker (the events are kept already), so a store that fails to keep it doesn't fail the message: the
    /// failure is reported (<see cref="PiperDiagnostics"/>: logged the first time, counted every time), and the next
    /// message tries again.
    /// </summary>
    public async Task SaveSnapshotAsync(PiperSnapshot snapshot)
    {
        try
        {
            await store.SaveSnapshotAsync(stream, new StoredSnapshot(_version, snapshot.Write()));
            _snapshotted = _version;
            if (_snapshotsFailing)
                PiperDiagnostics.SnapshotsRecovered(stream, _version);
            _snapshotsFailing = false;
        }
        catch (Exception e)
        {
            PiperDiagnostics.SnapshotFailed(stream, _version, e, log: !_snapshotsFailing);
            _snapshotsFailing = true;
        }
    }

    /// <summary>Whether the last snapshot failed to be kept: the next failure isn't logged again, only counted.</summary>
    private bool _snapshotsFailing;

    /// <summary>An event the handler emitted, applied already, to be saved when the handler finishes.</summary>
    public void Add(TEvent @event) => _pending.Add(@event);

    /// <summary>Saves the handled message's events, together; nothing if it emitted none.</summary>
    public async Task CommitAsync()
    {
        if (_pending.Count == 0)
            return;
        var events = _pending.Select(Write).ToList();
        _pending.Clear();
        await store.AppendAsync(stream, _version, events);
        _version += events.Count;
    }

    /// <summary>Drops the handled message's events: its handler threw, so its state is put back too.</summary>
    public void Discard() => _pending.Clear();
}

/// <summary>
/// How a <c>persisted</c> actor's events are read and written: as JSON (a Piper enum: <c>{"kind": "Received",
/// "quantity": 5}</c>), each of a version after 1 saved with it, and older ones upgraded as they're read. The actor's
/// generated <c>ProductEvent.Format()</c> makes it, for the actor and for projections of its events, so both read an
/// event saved by an older release the same way.
/// </summary>
public sealed class PiperEventFormat<TEvent>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The property an event's version is saved in, beside its fields, when it's after 1: no Piper field can be called it.</summary>
    public const string VersionProperty = "$version";

    /// <summary>Each event's current version, for those after 1 (<c>event Placed version 2</c>).</summary>
    private Dictionary<string, int> _versions = [];

    /// <summary>Reads an event saved as an older version (as JSON naming it <c>Placed_1</c>), and upgrades it to the current one.</summary>
    private Func<string, TEvent>? _upgrade;

    /// <summary>
    /// The events' current versions, <c>"Placed:2,Shipped:3"</c> (the rest are 1): saved with each event of a later
    /// version than 1, and checked as each is read.
    /// </summary>
    public PiperEventFormat<TEvent> Versions(string versions)
    {
        _versions = versions.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split(':'))
            .ToDictionary(pair => pair[0], pair => int.Parse(pair[1], System.Globalization.CultureInfo.InvariantCulture));
        return this;
    }

    /// <summary>
    /// The same, and how to read an event saved as an older version: as <typeparamref name="TPast"/>, whose variants are
    /// the versions the actor's upgrades read (<c>Placed_1</c>), which <paramref name="upgrade"/> makes current.
    /// </summary>
    public PiperEventFormat<TEvent> Upgrades<TPast>(string versions, Func<TPast, TEvent> upgrade)
    {
        Versions(versions);
        _upgrade = json => upgrade(JsonSerializer.Deserialize<TPast>(json, Json) ?? throw new InvalidOperationException("An event is empty."));
        return this;
    }

    /// <summary>
    /// An event as saved (in <paramref name="stream"/>, for messages): of its current version, read as it is; of an
    /// older one, through its upgrades. Without versions, every event is version 1, and read straight.
    /// </summary>
    public TEvent Read(string json, string stream = "")
    {
        var of = stream.Length == 0 ? "" : $" of {stream}";
        if (_versions.Count == 0 && _upgrade is null)
            return JsonSerializer.Deserialize<TEvent>(json, Json) ?? throw new InvalidOperationException($"An event{of} is empty.");

        // A variant without fields is saved as its name, at version 1; otherwise an object naming it in "kind".
        var node = System.Text.Json.Nodes.JsonNode.Parse(json) ?? throw new InvalidOperationException($"An event{of} is empty.");
        string kind;
        int version = 1;
        if (node is System.Text.Json.Nodes.JsonObject saved)
        {
            kind = saved[PiperEnumJsonConverterFactory.Kind]?.GetValue<string>() ?? throw new InvalidOperationException($"An event{of} doesn't say what it is: {json}");
            if (saved[VersionProperty] is { } number)
            {
                version = number.GetValue<int>();
                saved.Remove(VersionProperty);
            }
        }
        else
        {
            kind = node.GetValue<string>();
        }
        var current = _versions.GetValueOrDefault(kind, 1);
        var where = stream.Length == 0 ? "The store" : stream;
        if (version == current)
            return node.Deserialize<TEvent>(Json) ?? throw new InvalidOperationException($"An event{of} is empty.");
        if (version > current)
        {
            throw new InvalidOperationException(
                $"{where} has a {kind} event of version {version}, saved by a later version of the program than this one, which reads {kind} up to version {current}.");
        }
        if (_upgrade is null)
            throw new InvalidOperationException($"{where} has a {kind} event of version {version}, but nothing upgrades it to version {current}: add 'upgrade {kind} version {version} (…) => {kind}(…);'.");
        // Named as the older version's variant, read, and upgraded.
        if (node is System.Text.Json.Nodes.JsonObject old)
            old[PiperEnumJsonConverterFactory.Kind] = $"{kind}_{version}";
        else
            node = System.Text.Json.Nodes.JsonValue.Create($"{kind}_{version}");
        return _upgrade(node.ToJsonString());
    }

    /// <summary>An event as it's saved: with its version, if that's after 1.</summary>
    public string Write(TEvent @event)
    {
        var json = JsonSerializer.Serialize(@event, Json);
        if (_versions.Count == 0)
            return json;
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        var kind = node is System.Text.Json.Nodes.JsonObject saved ? saved[PiperEnumJsonConverterFactory.Kind]?.GetValue<string>() : node.GetValue<string>();
        if (kind is null || _versions.GetValueOrDefault(kind, 1) is var version && version == 1)
            return json;
        var versioned = node as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject { [PiperEnumJsonConverterFactory.Kind] = kind };
        versioned[VersionProperty] = version;
        return versioned.ToJsonString();
    }
}

/// <summary>
/// An actor's identity, read back from its stream's name (<c>Product/tea</c>'s <c>tea</c>), as the actor wrote it
/// (in the invariant culture): for a projection's <c>key</c>, typed as the actor's <c>persisted by</c> field.
/// </summary>
public static class PiperKeys
{
    /// <summary>
    /// <paramref name="text"/> as a <typeparamref name="T"/>: a string as it is; otherwise through the type's
    /// <c>TryParse</c> (a number, a Guid, a newtype, which has one). A FormatException if it isn't one.
    /// </summary>
    public static T Parse<T>(string text)
    {
        if (typeof(T) == typeof(string))
            return (T)(object)text;
        var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;
        var withCulture = typeof(T).GetMethod("TryParse", flags, [typeof(string), typeof(IFormatProvider), typeof(T).MakeByRefType()]);
        var plain = typeof(T).GetMethod("TryParse", flags, [typeof(string), typeof(T).MakeByRefType()]);
        object?[] arguments = withCulture is not null ? [text, System.Globalization.CultureInfo.InvariantCulture, null] : [text, null];
        if ((withCulture ?? plain) is { } tryParse && tryParse.Invoke(null, arguments) is true)
            return (T)arguments[^1]!;
        throw new FormatException($"'{text}', an actor's identity in its stream's name, isn't a {typeof(T).Name}.");
    }
}