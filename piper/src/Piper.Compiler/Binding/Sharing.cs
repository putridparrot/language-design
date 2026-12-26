namespace Piper.Binding;

/// <summary>How safely a value can be shared, from strictest to loosest need (see docs/future.md, "What can cross between threads").</summary>
public enum SharingLevel
{
    /// <summary>Can't change at all: what an actor's state must be to be put back by keeping its values.</summary>
    Immutable,

    /// <summary>Safe for several threads to use at once.</summary>
    Shareable,

    /// <summary>Safe to send to another process or to keep and read back later: immutable, and only what Piper serializes.</summary>
    Data,
}

/// <summary>
/// The compiler's one model of what can be shared between threads and processes, inferred from types. Checks that a
/// value is safe to send or share ask it, rather than each keeping a list of its own.
/// <list type="bullet">
/// <item>Piper's builtin types, records, enums, tuples, immutable .NET values and <c>System.Collections.Immutable</c>
/// are all three, when what they hold is.</item>
/// <item>A class whose fields are all <c>let</c>, holding what's immutable, is immutable; holding what's shareable,
/// shareable. A field the program only uses inside a <c>lock</c>, <c>mut</c> or holding a <c>List</c>, is shareable
/// too (but not immutable). So is a class marked <c>[Shareable]</c>, taken on trust. A class is never data: it isn't
/// sent as data.</item>
/// <item>A trait, a .NET interface other than a collection's, and a function are shareable: the type says nothing
/// either way, and the values are checked where they're made.</item>
/// <item>.NET types documented as safe to use from several threads (<c>ConcurrentDictionary</c>, <c>Channel</c>,
/// <c>HttpClient</c>, <c>ILogger</c>, …) are shareable. Other .NET classes aren't: most say they aren't.</item>
/// </list>
/// </summary>
public static class Sharing
{
    /// <summary>.NET types whose values can't change.</summary>
    private static readonly HashSet<Type> ImmutableClrTypes =
    [
        typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan), typeof(Guid),
        typeof(Uri), typeof(Version), typeof(System.Numerics.BigInteger), typeof(Half), typeof(Int128), typeof(UInt128),
        typeof(Nullable<>), typeof(KeyValuePair<,>), typeof(Tuple<>), typeof(Tuple<,>), typeof(Tuple<,,>), typeof(Tuple<,,,>),
        typeof(ValueTuple<>), typeof(ValueTuple<,>), typeof(ValueTuple<,,>), typeof(ValueTuple<,,,>), typeof(ValueTuple<,,,,>),
    ];

    /// <summary>
    /// .NET types documented as safe to use from several threads at once, by full name (a generic one's definition):
    /// named, not referenced, as most live in assemblies the compiler doesn't load.
    /// </summary>
    private static readonly HashSet<string> ThreadSafeClrTypes =
    [
        "System.Object", "System.Threading.Lock", "System.Threading.SemaphoreSlim", "System.Threading.Semaphore", "System.Threading.Mutex",
        "System.Threading.ManualResetEventSlim", "System.Threading.AutoResetEvent", "System.Threading.ManualResetEvent",
        "System.Threading.CountdownEvent", "System.Threading.Barrier", "System.Threading.ReaderWriterLockSlim",
        "System.Threading.Tasks.TaskCompletionSource", "System.Threading.Tasks.TaskCompletionSource`1", "System.Threading.CancellationToken",
        "System.Threading.CancellationTokenSource", "System.Threading.Tasks.Task", "System.Threading.Tasks.Task`1",
        "System.Threading.Tasks.ValueTask", "System.Threading.Tasks.ValueTask`1", "System.Lazy`1", "System.TimeProvider",
        "System.Type", "System.Text.Encoding", "System.StringComparer", "System.TimeZoneInfo", "System.Globalization.CultureInfo",
        "System.Text.RegularExpressions.Regex", "System.Text.Json.JsonSerializerOptions", "System.Net.Http.HttpClient",
        "System.Diagnostics.ActivitySource", "System.Diagnostics.Metrics.Meter", "System.Diagnostics.Metrics.Counter`1",
        "System.Diagnostics.Metrics.Histogram`1", "System.Diagnostics.Metrics.UpDownCounter`1", "System.Diagnostics.Metrics.Gauge`1",
        "System.Threading.Channels.Channel`1", "System.Threading.Channels.Channel`2", "System.Threading.Channels.ChannelReader`1",
        "System.Threading.Channels.ChannelWriter`1",
        // Piper's own runtime, made to be shared: the actor system, cluster and references, the bus, the workflow engine.
        "Piper.Actors.Remote.ActorSystem", "Piper.Actors.Remote.PiperCluster", "Piper.Actors.Remote.ActorRef", "Piper.Messaging.Bus",
        "Piper.Workflows.WorkflowEngine",
    ];

    /// <summary>
    /// The part of <paramref name="type"/> that isn't <paramref name="level"/>, named for a message (to follow "holds
    /// a"), or null if all of it is. <paramref name="alsoShareable"/> are types known to be shareable in this program
    /// though the model can't see it, such as in-process actors' handles (a generic type's definition is every one of it); they count at every level, so give them only
    /// where that's so.
    /// </summary>
    public static string? Check(TypeSymbol type, SharingLevel level, IReadOnlySet<TypeSymbol>? alsoShareable = null) =>
        Check(type, level, alsoShareable ?? new HashSet<TypeSymbol>(), []);

    /// <summary>Whether all of <paramref name="type"/> is <paramref name="level"/>.</summary>
    public static bool Is(TypeSymbol type, SharingLevel level, IReadOnlySet<TypeSymbol>? alsoShareable = null) =>
        Check(type, level, alsoShareable) is null;

    /// <summary>
    /// What an instance of <paramref name="class"/> keeps, its base classes' included: each field that stores a value
    /// (not a computed property), and each constructor parameter that isn't one, as its methods can use them; and
    /// whether the program only uses it inside a <c>lock</c> (<see cref="FieldSymbol.IsGuarded"/>), or it's declared in
    /// a class marked <c>[Shareable]</c> (<see cref="IsMarkedShareable"/>), which vouches for it.
    /// </summary>
    public static IEnumerable<(string Name, TypeSymbol Type, bool IsMutable, bool IsGuarded, bool IsVouchedFor)> State(ClassSymbol @class)
    {
        for (var type = @class; type is not null; type = type.Base?.OriginalDefinition as ClassSymbol)
        {
            var vouched = IsMarkedShareable(type);
            foreach (var field in type.Fields.Where(f => !f.IsStatic && (!f.IsProperty || f.IsAutomatic)))
                yield return (field.Name, field.Type, field.IsMutable && !field.IsInitOnly, field.IsGuarded, vouched);
            foreach (var parameter in type.Parameters.Where(p => type.Fields.All(f => f.Name != p.Name)))
                yield return (parameter.Name, parameter.Type, parameter.IsMutable, false, vouched);
        }
    }

    /// <summary>
    /// A class marked <c>[Shareable]</c> (<see cref="Piper.Runtime.ShareableAttribute"/>): safe on several threads by
    /// means the compiler can't see, taken on trust. Its fields aren't checked where a value must be shareable; a class
    /// deriving from it has its own checked. It's still not immutable, nor data.
    /// </summary>
    public static bool IsMarkedShareable(TypeSymbol type) =>
        type.OriginalDefinition is ClassSymbol @class &&
        @class.Attributes.Any(a => a.Type is ClrTypeSymbol { Type: var attribute } && attribute == typeof(Piper.Runtime.ShareableAttribute));

    private static string? Check(TypeSymbol type, SharingLevel level, IReadOnlySet<TypeSymbol> alsoShareable, HashSet<TypeSymbol> seen)
    {
        if (type == TypeSymbol.Error || TypeSymbol.Builtins.Contains(type) || type is TypeParameterSymbol ||
            (type.IsTrait && level != SharingLevel.Data) || alsoShareable.Contains(type) || alsoShareable.Contains(type.OriginalDefinition) || !seen.Add(type))
            return null;

        if (level == SharingLevel.Shareable && IsMarkedShareable(type))
            return null;
        if (type.OriginalDefinition is ClassSymbol @class && level != SharingLevel.Data)
        {
            // A field used only inside a lock, or that [Shareable] vouches for, is shareable, whatever it holds; but not
            // immutable, as it still changes.
            foreach (var (name, fieldType, isMutable, _, _) in State(@class).Where(f => level != SharingLevel.Shareable || !(f.IsGuarded || f.IsVouchedFor)))
            {
                if (isMutable)
                    return $"{type} with a mut field '{name}'";
                if (Check(fieldType, level, alsoShareable, seen) is { } held)
                    return held;
            }
            return type.TypeArguments.Select(part => Check(part, level, alsoShareable, seen)).FirstOrDefault(part => part is not null);
        }

        // An interface's type arguments (ILogger<Shop>) or a function's say nothing about what it shares.
        if (level == SharingLevel.Shareable && type is ClrTypeSymbol { Type: var opaque } && IsOpaque(opaque))
            return null;

        var parts = type.OriginalDefinition switch
        {
            RecordSymbol record => record.Fields.Select(f => f.Type),
            EnumSymbol @enum => @enum.Variants.SelectMany(v => v.Fields).Select(f => f.Type),
            TupleTypeSymbol tuple => tuple.ElementTypes,
            ClrTypeSymbol { Type: var clr } when clr.IsPrimitive || clr.IsEnum || ImmutableClrTypes.Contains(clr) ||
                                                 clr.Namespace == "System.Collections.Immutable" ||
                                                 (level == SharingLevel.Shareable && IsThreadSafe(clr)) => [],
            _ => null,
        };
        return parts is null
            ? type.ToString()
            : parts.Concat(type.TypeArguments).Select(part => Check(part, level, alsoShareable, seen)).FirstOrDefault(part => part is not null);
    }

    /// <summary>A .NET type documented as safe to use from several threads, or a concurrent collection: shareable if what it holds is.</summary>
    private static bool IsThreadSafe(Type clr)
    {
        var definition = clr.IsGenericType ? clr.GetGenericTypeDefinition() : clr;
        return ThreadSafeClrTypes.Contains(definition.FullName ?? "") || clr.Namespace == "System.Collections.Concurrent";
    }

    /// <summary>
    /// A function (whose captures are checked where it's made, not by its type), or an interface other than a
    /// collection's or a stream's, which, like a trait, says nothing either way: taken as shareable.
    /// </summary>
    private static bool IsOpaque(Type clr)
    {
        if (typeof(Delegate).IsAssignableFrom(clr))
            return true;
        if (!clr.IsInterface)
            return false;
        var definition = clr.IsGenericType ? clr.GetGenericTypeDefinition() : clr;
        return !typeof(System.Collections.IEnumerable).IsAssignableFrom(clr) && definition != typeof(IEnumerable<>) &&
               definition != typeof(IAsyncEnumerable<>) && definition != typeof(IAsyncEnumerator<>) && definition != typeof(IEnumerator<>);
    }
}
