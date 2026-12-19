namespace Piper.Binding;

/// <summary>How safely a value can be shared, from strictest to loosest need (see docs/future.md, "What can cross between threads").</summary>
public enum SharingLevel
{
    /// <summary>Can't change at all: what an actor's state must be to be put back by keeping its values.</summary>
    Immutable,

    /// <summary>Safe for several threads to use at once.</summary>
    Shareable,

    /// <summary>Shareable, and safe to send to another process or to keep and read back later.</summary>
    Data,
}

/// <summary>
/// The compiler's one model of what can be shared between threads and processes, inferred from types. Checks that a
/// value is safe to send or share ask it, rather than each keeping a list of its own.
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
    /// The part of <paramref name="type"/> that isn't <paramref name="level"/>, named for a message, or null if all of
    /// it is. Records, enums, Piper's builtin types, immutable .NET types and <c>System.Collections.Immutable</c> are
    /// all three, when what they hold is. A trait is shareable but not data: across processes a value is sent as data,
    /// and a trait says nothing about that. <paramref name="alsoShareable"/> are types known to be shareable in this
    /// program though the model can't see it, such as in-process actors' handles; they count at every level, so give
    /// them only where that's so.
    /// </summary>
    public static string? Check(TypeSymbol type, SharingLevel level, IReadOnlySet<TypeSymbol>? alsoShareable = null) =>
        Check(type, level, alsoShareable ?? new HashSet<TypeSymbol>(), []);

    /// <summary>Whether all of <paramref name="type"/> is <paramref name="level"/>.</summary>
    public static bool Is(TypeSymbol type, SharingLevel level, IReadOnlySet<TypeSymbol>? alsoShareable = null) =>
        Check(type, level, alsoShareable) is null;

    private static string? Check(TypeSymbol type, SharingLevel level, IReadOnlySet<TypeSymbol> alsoShareable, HashSet<TypeSymbol> seen)
    {
        if (type == TypeSymbol.Error || TypeSymbol.Builtins.Contains(type) || type is TypeParameterSymbol ||
            (type.IsTrait && level != SharingLevel.Data) || alsoShareable.Contains(type.OriginalDefinition) || !seen.Add(type))
            return null;

        var parts = type.OriginalDefinition switch
        {
            RecordSymbol record => record.Fields.Select(f => f.Type),
            EnumSymbol @enum => @enum.Variants.SelectMany(v => v.Fields).Select(f => f.Type),
            ClrTypeSymbol { Type: var clr } when clr.IsPrimitive || clr.IsEnum || ImmutableClrTypes.Contains(clr) ||
                                                 clr.Namespace == "System.Collections.Immutable" => [],
            _ => null,
        };
        return parts is null
            ? type.ToString()
            : parts.Concat(type.TypeArguments).Select(part => Check(part, level, alsoShareable, seen)).FirstOrDefault(part => part is not null);
    }
}
