using System.Collections.Immutable;
using System.Reflection;

namespace Piper.Binding;

/// <summary>A type-checked pattern. <see cref="Type"/> is the type of the value being matched.</summary>
public abstract class BoundPattern(TypeSymbol type)
{
    public TypeSymbol Type { get; } = type;

    public bool HasBindings => this switch
    {
        BoundBindingPattern or BoundTypePattern { Variable: not null } => true,
        BoundConstructorPattern constructor => constructor.Arguments.Any(a => a.HasBindings),
        BoundTuplePattern tuple => tuple.Elements.Any(e => e.HasBindings),
        BoundOrPattern either => either.Alternatives.Any(a => a.HasBindings),
        BoundAndPattern both => both.Patterns.Any(p => p.HasBindings),
        BoundListPattern list => list.Elements.Any(e => e.HasBindings) || list.Slice is { HasBindings: true },
        BoundPropertyPattern properties => properties.Properties.Any(p => p.Pattern.HasBindings),
        BoundRegexPattern regex => !regex.Captures.IsEmpty,
        _ => false,
    };
}

/// <summary><c>_</c>; also produced for patterns that failed to bind, so they don't cause follow-on errors.</summary>
public sealed class BoundWildcardPattern(TypeSymbol type) : BoundPattern(type);

public sealed class BoundBindingPattern(VariableSymbol variable) : BoundPattern(variable.Type)
{
    public VariableSymbol Variable { get; } = variable;
}

/// <summary>
/// <c>c: Circle</c>: the value is a <see cref="TestedType"/>, bound to <see cref="Variable"/> as one (unless it was
/// <c>_</c>). <see cref="AlwaysMatches"/> when every value of the matched type is one.
/// </summary>
public sealed class BoundTypePattern(TypeSymbol testedType, VariableSymbol? variable, bool alwaysMatches, TypeSymbol type) : BoundPattern(type)
{
    public TypeSymbol TestedType { get; } = testedType;

    public VariableSymbol? Variable { get; } = variable;

    public bool AlwaysMatches { get; } = alwaysMatches;

    /// <summary>On a set of several types (an <see cref="ErrorUnionSymbol"/>), the members every one of which it matches.</summary>
    public ImmutableArray<TypeSymbol> CoveredMembers { get; init; } = [];
}

/// <summary>The value has already been converted to <see cref="BoundPattern.Type"/> (e.g. an Int literal matching a Long).</summary>
public sealed class BoundLiteralPattern(object value, TypeSymbol type) : BoundPattern(type)
{
    public object Value { get; } = value;
}

public sealed class BoundRangePattern(object lower, object upper, bool isInclusive, TypeSymbol type) : BoundPattern(type)
{
    public object Lower { get; } = lower;

    public object Upper { get; } = upper;

    public bool IsInclusive { get; } = isInclusive;
}

/// <summary>An enum variant (<see cref="VariantSymbol"/>) or a record deconstruction (<see cref="RecordSymbol"/>).</summary>
public sealed class BoundConstructorPattern(Symbol constructor, ImmutableArray<BoundPattern> arguments, TypeSymbol type)
    : BoundPattern(type)
{
    public Symbol Constructor { get; } = constructor;

    public ImmutableArray<BoundPattern> Arguments { get; } = arguments;
}

/// <summary><c>(0, _)</c>: one pattern per element of a tuple.</summary>
public sealed class BoundTuplePattern(ImmutableArray<BoundPattern> elements, TupleTypeSymbol type) : BoundPattern(type)
{
    public ImmutableArray<BoundPattern> Elements { get; } = elements;
}

/// <summary>Matches what any alternative does; with none, it matches nothing (only the exhaustiveness analysis makes one).</summary>
public sealed class BoundOrPattern(ImmutableArray<BoundPattern> alternatives, TypeSymbol type) : BoundPattern(type)
{
    public ImmutableArray<BoundPattern> Alternatives { get; } = alternatives;
}

/// <summary><c>&gt;= 0 and &lt;= 9</c>: matches what every one of <see cref="Patterns"/> matches.</summary>
public sealed class BoundAndPattern(ImmutableArray<BoundPattern> patterns, TypeSymbol type) : BoundPattern(type)
{
    public ImmutableArray<BoundPattern> Patterns { get; } = patterns;
}

/// <summary><c>not null</c>: matches what <see cref="Pattern"/> doesn't; it never binds variables.</summary>
public sealed class BoundNotPattern(BoundPattern pattern, TypeSymbol type) : BoundPattern(type)
{
    public BoundPattern Pattern { get; } = pattern;
}

/// <summary>
/// <c>[a, ...rest, z]</c>: <see cref="Elements"/> are the element patterns, and when there's a <c>...</c>,
/// <see cref="Slice"/> (a wildcard, or a binding of the matched type) stands for the elements between
/// <see cref="Elements"/>[..<see cref="SliceIndex"/>] and the rest.
/// </summary>
public sealed class BoundListPattern(ImmutableArray<BoundPattern> elements, int sliceIndex, BoundPattern? slice, TypeSymbol elementType, TypeSymbol type)
    : BoundPattern(type)
{
    public ImmutableArray<BoundPattern> Elements { get; } = elements;

    public int SliceIndex { get; } = sliceIndex;

    public BoundPattern? Slice { get; } = slice;

    public TypeSymbol ElementType { get; } = elementType;
}

/// <summary><c>{ Length: &gt; 5 }</c> on a .NET type (on a Piper record it's a <see cref="BoundConstructorPattern"/>).</summary>
public sealed class BoundPropertyPattern(ImmutableArray<BoundPropertySubpattern> properties, TypeSymbol type) : BoundPattern(type)
{
    public ImmutableArray<BoundPropertySubpattern> Properties { get; } = properties;
}

/// <summary>A property or field of a .NET type, and the pattern its value must match.</summary>
public sealed record BoundPropertySubpattern(MemberInfo Member, BoundPattern Pattern);

/// <summary>
/// <c>re"(?&lt;y&gt;\d+)"(y)</c>: a string <see cref="Regex"/> matches, each of <see cref="Captures"/> bound to its group's
/// text. It's always a whole pattern, and the analysis treats it as a test it can't see into, as it does a guard.
/// </summary>
public sealed class BoundRegexPattern(string regex, ImmutableArray<(string Group, VariableSymbol Variable)> captures, TypeSymbol type)
    : BoundPattern(type)
{
    public string Regex { get; } = regex;

    public ImmutableArray<(string Group, VariableSymbol Variable)> Captures { get; } = captures;
}

/// <summary><c>&lt; 0</c>: <see cref="Operator"/> is <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> or <c>&gt;=</c>, and the value is already of the matched type.</summary>
public sealed class BoundRelationalPattern(string @operator, object value, TypeSymbol type) : BoundPattern(type)
{
    public string Operator { get; } = @operator;

    public object Value { get; } = value;
}
