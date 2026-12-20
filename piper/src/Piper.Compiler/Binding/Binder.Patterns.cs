using System.Collections.Immutable;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

public sealed partial class Binder
{
    private BoundExpression BindMatch(MatchExpressionSyntax syntax, TypeSymbol? expected)
    {
        var scrutinee = RequireValue(BindExpression(syntax.Scrutinee), syntax.Scrutinee.Span);
        var scrutineeType = scrutinee.Type;

        // `match r { Ok(v) => Ok(f(v)), Err(e) => Err(e) }`: arms building a Result or Option say its type between them.
        if (expected is null && AnyBuildsVariant(syntax.Arms.Select(a => a.Body)))
        {
            expected = BranchesType([.. syntax.Arms.Select(a => a.Body)], (i, body) =>
            {
                var arm = syntax.Arms[i];
                var outer = _scope;
                _scope = new Scope(outer);
                try
                {
                    var type = Trial(() =>
                    {
                        BindPattern(arm.Pattern, scrutineeType, allowBindings: true);
                        if (arm.Guard is not null)
                            BindCondition(arm.Guard, allowPatternBindings: true);
                        return BindExpression(body).Type;
                    }, out bool failed);
                    return failed ? null : type;
                }
                finally
                {
                    _scope = outer;
                }
            });
        }

        var arms = new List<BoundMatchArm>();
        bool patternErrors = false;
        foreach (var arm in syntax.Arms)
        {
            var outer = _scope;
            _scope = new Scope(outer);

            int errorsBefore = _diagnostics.Count;
            var pattern = BindPattern(arm.Pattern, scrutineeType, allowBindings: true);
            patternErrors |= _diagnostics.Count != errorsBefore;

            BoundExpression? guard = null;
            if (arm.Guard is not null)
                guard = BindCondition(arm.Guard, allowPatternBindings: true);

            var body = BindExpression(arm.Body, expected);
            _scope = outer;
            arms.Add(new BoundMatchArm(pattern, guard, body));
        }

        var type = CommonType([.. arms.Select(a => a.Body.Type)], expected, out int failed);
        if (type is null)
        {
            var earlier = CommonType([.. arms.Take(failed).Select(a => a.Body.Type)], null, out _) ?? TypeSymbol.Error;
            _diagnostics.ReportIncompatibleArms(syntax.Arms[failed].Body.Span, earlier, arms[failed].Body.Type);
            type = TypeSymbol.Error;
        }

        if (NeedsBranchConversion(type))
            arms = arms.Select(a => new BoundMatchArm(a.Pattern, a.Guard, ConvertBranch(a.Body, type))).ToList();

        // A pattern that failed to bind acts as a wildcard; analysing it would only add noise.
        if (scrutineeType != TypeSymbol.Error && !patternErrors)
            CheckArms(syntax, scrutineeType, arms);

        return new BoundMatchExpression(scrutinee, [.. arms], type);
    }

    /// <summary>Warns about unreachable arms and reports a match that doesn't handle every value.</summary>
    private void CheckArms(MatchExpressionSyntax syntax, TypeSymbol scrutineeType, List<BoundMatchArm> arms)
    {
        // Guarded arms may not match, so they never make later arms unreachable or the match exhaustive.
        var covering = new List<BoundPattern>();
        for (int i = 0; i < arms.Count; i++)
        {
            if (!Exhaustiveness.IsUseful(covering, arms[i].Pattern))
                _diagnostics.ReportUnreachableArm(syntax.Arms[i].Pattern.Span);
            if (arms[i].Guard is null)
                covering.Add(arms[i].Pattern);
        }

        if (Exhaustiveness.FindMissingPattern(scrutineeType, covering) is { } missing)
        {
            _diagnostics.ReportNonExhaustiveMatch(syntax.Keyword.Span, missing);
            _semantic?.AddIncompleteMatch(new IncompleteMatch(_file.Source, syntax, Exhaustiveness.MissingArms(scrutineeType, covering)));
        }
    }

    /// <param name="allowBindings">False inside '|' alternatives, where bindings aren't supported yet.</param>
    private BoundPattern BindPattern(PatternSyntax syntax, TypeSymbol expected, bool allowBindings)
    {
        _patternDepth++;
        try
        {
            return BindPatternCore(syntax, expected, allowBindings);
        }
        finally
        {
            _patternDepth--;
        }
    }

    private BoundPattern BindPatternCore(PatternSyntax syntax, TypeSymbol expected, bool allowBindings)
    {
        switch (syntax)
        {
            case WildcardPatternSyntax or ErrorPatternSyntax:
                return new BoundWildcardPattern(expected);

            case RegexPatternSyntax regex:
                return BindRegexPattern(regex, expected);

            case NullPatternSyntax:
                if (expected.IsOption)
                    return new BoundConstructorPattern(_option.FindVariant("None")!, [], expected);
                if (expected != TypeSymbol.Error)
                    _diagnostics.ReportPatternTypeMismatch(syntax.Span, "A 'null' pattern", expected);
                return new BoundWildcardPattern(expected);

            case IdentifierPatternSyntax { Identifier: var name }:
            {
                if (name.IsMissing)
                    return new BoundWildcardPattern(expected);

                // A bare name is a fieldless variant of the matched enum if there is one, otherwise a binding.
                if (expected.OriginalDefinition is EnumSymbol @enum && @enum.FindVariant(name.Text) is { } variant)
                {
                    Record(name, variant);
                    if (expected is ErrorSetSymbol set && !set.Variants.Contains(variant))
                    {
                        _diagnostics.ReportVariantNotInErrorSet(syntax.Span, variant, set);
                        return new BoundWildcardPattern(expected);
                    }
                    if (variant.Fields.IsEmpty)
                        return new BoundConstructorPattern(variant, [], expected);
                    _diagnostics.ReportPatternArity(syntax.Span, variant.QualifiedName, variant.Fields.Length, 0);
                    return new BoundWildcardPattern(expected);
                }
                // A bare variant of one of a set's enums: `Declined` on `StockError | PaymentError`.
                if (expected is ErrorUnionSymbol union && UnionVariant(union, name, syntax.Span) is var (found, isMember))
                {
                    Record(name, found);
                    if (!isMember)
                        return new BoundWildcardPattern(expected);
                    if (found.Fields.IsEmpty)
                        return new BoundConstructorPattern(found, [], found.Enum);
                    _diagnostics.ReportPatternArity(syntax.Span, found.QualifiedName, found.Fields.Length, 0);
                    return new BoundWildcardPattern(expected);
                }

                // A constant's name matches its value, as in C#.
                if (PatternConstant(syntax) is not null)
                    return BindConstantPattern(syntax, expected);

                if (!allowBindings)
                {
                    _diagnostics.ReportBindingInOrPattern(syntax.Span);
                    return new BoundWildcardPattern(expected);
                }

                // A later alternative of `A(x) | B(x)` binds the same x as the first.
                if (_orBindings is { } shared)
                {
                    if (!shared.TryGetValue(name.Text, out var existing))
                    {
                        _diagnostics.ReportOrPatternBinding(name.Span, name.Text, "isn't bound by the first alternative");
                        return new BoundWildcardPattern(expected);
                    }
                    if (existing.Type != expected && expected != TypeSymbol.Error && existing.Type != TypeSymbol.Error)
                        _diagnostics.ReportOrPatternBinding(name.Span, name.Text, $"is a '{expected}' here but a '{existing.Type}' in the first alternative");
                    _orBindingsUsed.Add(name.Text);
                    return new BoundBindingPattern(existing);
                }

                var variable = Declared(new VariableSymbol(name.Text, expected, isMutable: false, VariableKind.PatternVariable), name);
                if (!_scope.TryDeclare(variable))
                    _diagnostics.ReportDuplicateDeclaration(name.Span, name.Text);
                return new BoundBindingPattern(variable);
            }

            // `Limits.Max`: a class's or namespace's constant.
            case ConstructorPatternSyntax { HasArgumentList: false, Qualifier: not null } when PatternConstant(syntax) is not null:
                return BindConstantPattern(syntax, expected);

            // `DayOfWeek.Sunday` on a DayOfWeek: a .NET enum's member, compared as C# compares it.
            case ConstructorPatternSyntax constructor when ClrEnumMemberPattern(constructor, expected) is { } member:
                return new BoundLiteralPattern(member, expected);

            // `Point(x, y)` on a `Point?` or an `object?` (such as a nullable .NET property): there's a value and it
            // matches, so `Some(Point(x, y))`. None doesn't match, as null doesn't in C#'s `o is Point(var x, var y)`.
            case ConstructorPatternSyntax constructor when expected.IsOption && !NamesOptionVariant(constructor):
                return new BoundConstructorPattern(
                    _option.FindVariant("Some")!, [BindConstructorPattern(constructor, expected.TypeArguments[0], allowBindings)], expected);

            case ConstructorPatternSyntax constructor:
                return BindConstructorPattern(constructor, expected, allowBindings);

            case TypePatternSyntax typed:
                return BindTypePattern(typed, expected, allowBindings);

            case LiteralPatternSyntax:
                return BindConstantPattern(syntax, expected);

            case RangePatternSyntax range:
                return BindRangePattern(range, expected);

            case TuplePatternSyntax tuple:
                return BindTuplePattern(tuple, expected, allowBindings);

            case ListPatternSyntax list:
                return BindListPattern(list, expected, allowBindings);

            case SlicePatternSyntax slice:
                _diagnostics.ReportSlicePattern(slice.Span, "'...' is only allowed in a list pattern, such as '[first, ...rest]'.");
                return new BoundWildcardPattern(expected);

            case PropertyPatternSyntax properties:
                return BindPropertyPattern(properties, expected, allowBindings);

            case RelationalPatternSyntax relational:
                return BindRelationalPattern(relational, expected);

            case OrPatternSyntax alternatives when allowBindings:
                return BindOrPatternWithBindings(alternatives, expected);

            case OrPatternSyntax alternatives:
                return new BoundOrPattern(
                    [.. alternatives.Alternatives.Select(a => BindPattern(a, expected, allowBindings: false))],
                    expected);

            case AndPatternSyntax both:
                return ReportIfNeverMatches(
                    new BoundAndPattern([.. both.Patterns.Select(p => BindPattern(p, expected, allowBindings))], expected), syntax);

            case NotPatternSyntax not:
                return ReportIfNeverMatches(BindNotPattern(not, expected), syntax);

            default:
                throw new InvalidOperationException($"Unexpected pattern {syntax.GetType().Name}");
        }
    }

    private BoundPattern BindConstantPattern(PatternSyntax syntax, TypeSymbol expected) =>
        ConvertPatternConstant(syntax, expected) is { } value ? new BoundLiteralPattern(value, expected) : new BoundWildcardPattern(expected);

    /// <summary>Whether the pattern is Option's own <c>Some(…)</c> or <c>None</c> (bare or qualified).</summary>
    private static bool NamesOptionVariant(ConstructorPatternSyntax pattern) =>
        (pattern.Qualifier is { Text: "Option" } && pattern.Namespace.IsEmpty) || (pattern.Qualifier is null && pattern.Name.Text is "Some" or "None");

    /// <summary>While binding a later alternative of `A(x) | B(x)`: the first alternative's variables, and those used.</summary>
    private Dictionary<string, VariableSymbol>? _orBindings;
    private HashSet<string> _orBindingsUsed = [];

    /// <summary>
    /// `A(x) | B(x)` in a match arm or an `is` test: every alternative must bind the same names with the same types (the first
    /// one declares them; the others reuse them). C# can't declare variables inside an `or` pattern, so lowering splits
    /// such an arm into one per alternative, and an `is` test into one test per alternative.
    /// </summary>
    private BoundPattern BindOrPatternWithBindings(OrPatternSyntax syntax, TypeSymbol expected)
    {
        var first = BindPattern(syntax.Alternatives[0], expected, allowBindings: true);
        var names = Bindings(first).ToDictionary(v => v.Name);
        var alternatives = new List<BoundPattern> { first };

        var (outerShared, outerUsed) = (_orBindings, _orBindingsUsed);
        foreach (var alternative in syntax.Alternatives.Skip(1))
        {
            (_orBindings, _orBindingsUsed) = (names, []);
            alternatives.Add(BindPattern(alternative, expected, allowBindings: true));
            foreach (var missing in names.Keys.Except(_orBindingsUsed))
                _diagnostics.ReportOrPatternBinding(alternative.Span, missing, "must be bound by every alternative");
            outerUsed.UnionWith(_orBindingsUsed);
        }
        (_orBindings, _orBindingsUsed) = (outerShared, outerUsed);
        return new BoundOrPattern([.. alternatives], expected);
    }

    /// <summary>
    /// `not P` matches only when P doesn't, so P's variables would never have values: they're an error, as in C#. P is
    /// bound in a scope of its own, so they don't clash with anything either.
    /// </summary>
    private BoundPattern BindNotPattern(NotPatternSyntax syntax, TypeSymbol expected)
    {
        var (outerScope, outerShared) = (_scope, _orBindings);
        (_scope, _orBindings) = (new Scope(outerScope), null);
        var pattern = BindPattern(syntax.Pattern, expected, allowBindings: true);
        (_scope, _orBindings) = (outerScope, outerShared);
        if (!pattern.HasBindings)
            return new BoundNotPattern(pattern, expected);
        _diagnostics.ReportBindingInNotPattern(syntax.Pattern.Span);
        return new BoundWildcardPattern(expected);
    }

    /// <summary>A `not` or `and` pattern no value matches (`>= 0 and < 0`, `not _`) is an error, as it is in C#.</summary>
    private BoundPattern ReportIfNeverMatches(BoundPattern pattern, PatternSyntax syntax)
    {
        if (pattern is not (BoundAndPattern or BoundNotPattern) || pattern.Type == TypeSymbol.Error || Exhaustiveness.IsUseful([], pattern))
            return pattern;
        _diagnostics.ReportPatternNeverMatches(syntax.Span);
        return new BoundWildcardPattern(pattern.Type);
    }

    private static IEnumerable<VariableSymbol> Bindings(BoundPattern pattern) => pattern switch
    {
        BoundAndPattern both => both.Patterns.SelectMany(Bindings),
        BoundBindingPattern binding => [binding.Variable],
        BoundTypePattern { Variable: { } variable } => [variable],
        BoundConstructorPattern constructor => constructor.Arguments.SelectMany(Bindings),
        BoundTuplePattern tuple => tuple.Elements.SelectMany(Bindings),
        BoundListPattern list => list.Elements.SelectMany(Bindings).Concat(list.Slice is { } slice ? Bindings(slice) : []),
        BoundPropertyPattern properties => properties.Properties.SelectMany(p => Bindings(p.Pattern)),
        BoundOrPattern or => or.Alternatives.Take(1).SelectMany(Bindings),
        BoundRegexPattern regex => regex.Captures.Select(c => c.Variable),
        _ => [],
    };

    /// <summary>
    /// What a pattern's qualifier names: the enum of <c>Shape.Circle</c>, the class or namespace of <c>Limits.Max</c>,
    /// looked up through <paramref name="namespace"/> when it's written (<c>Library.Loans.LoanError.UnknownBook</c>).
    /// With <paramref name="use"/>, an unknown namespace is reported and the names are recorded; without it (to ask
    /// what a pattern is) nothing is. Null when there's no such symbol, and <see cref="ErrorSymbol"/> when a namespace
    /// part isn't one (reported if <paramref name="use"/>).
    /// </summary>
    private Symbol? ResolvePatternQualifier(ImmutableArray<Token> @namespace, Token qualifier, bool use)
    {
        if (qualifier.IsMissing || @namespace.Any(p => p.IsMissing))
            return null;
        if (@namespace.IsEmpty)
            return _scope.Lookup(qualifier.Text);

        if (_scope.Lookup(@namespace[0].Text) is not NamespaceSymbol current)
        {
            if (use)
                _diagnostics.ReportUnknownNamespace(@namespace[0].Span, @namespace[0].Text);
            return ErrorSymbol.Instance;
        }
        if (use)
            Record(@namespace[0], current);
        foreach (var part in @namespace.Skip(1))
        {
            if (MemberOf(current, part.Text) is not NamespaceSymbol next)
            {
                if (use)
                    _diagnostics.ReportUnknownNamespace(part.Span, $"{current.FullName}.{part.Text}");
                return ErrorSymbol.Instance;
            }
            if (use)
                Record(part, next);
            current = next;
        }
        if (MemberOf(current, qualifier.Text) is { } member)
            return member;
        if (use)
            _diagnostics.ReportNotInNamespace(qualifier.Span, qualifier.Text, current.FullName);
        return ErrorSymbol.Instance;
    }

    private BoundPattern BindConstructorPattern(ConstructorPatternSyntax syntax, TypeSymbol expected, bool allowBindings)
    {
        if (ResolvePatternConstructor(syntax.Namespace, syntax.Qualifier, syntax.Name, expected, syntax.Span) is not var (constructor, fields, constructedType, displayName))
            return new BoundWildcardPattern(expected);

        if (syntax.Arguments.Length != fields.Length)
        {
            _diagnostics.ReportPatternArity(syntax.Span, displayName, fields.Length, syntax.Arguments.Length);
            return new BoundWildcardPattern(expected);
        }

        var arguments = syntax.Arguments.Zip(fields, (argument, field) =>
            BindPattern(argument, TypeSubstitution.FieldType(field, constructedType), allowBindings));
        return new BoundConstructorPattern(constructor, [.. arguments], constructedType);
    }

    /// <summary>
    /// The variant or record that <c>Circle</c>, <c>Shape.Circle</c> or <c>Point</c> names in a pattern matching
    /// <paramref name="expected"/>, with its fields and the type it's constructed at; null once an error is reported.
    /// </summary>
    private (Symbol Constructor, ImmutableArray<FieldSymbol> Fields, TypeSymbol Type, string DisplayName)? ResolvePatternConstructor(
        ImmutableArray<Token> @namespace, Token? qualifier, Token name, TypeSymbol expected, TextSpan span)
    {
        if (name.IsMissing || qualifier is { IsMissing: true })
            return null;

        NamedTypeDefinition definition;
        Symbol constructor;
        ImmutableArray<FieldSymbol> fields;
        string displayName;

        if (qualifier is { } container)
        {
            switch (ResolvePatternQualifier(@namespace, container, use: true))
            {
                case ErrorSymbol:
                    return null;
                // `Shape.Circle(r)`, `Library.Loans.LoanError.UnknownBook(code)`.
                case EnumSymbol @enum:
                    Record(container, @enum);
                    if (@enum.FindVariant(name.Text) is not { } variant)
                    {
                        _diagnostics.ReportUnknownVariant(name.Span, @enum, name.Text);
                        return null;
                    }
                    (definition, constructor, fields, displayName) = (@enum, variant, variant.Fields, variant.QualifiedName);
                    break;
                // `Geometry.Point(x, y)`: a record of another namespace.
                case NamespaceSymbol inNamespace when MemberOf(inNamespace, name.Text) is RecordSymbol record:
                    Record(container, inNamespace);
                    (definition, constructor, fields, displayName) = (record, record, record.Fields, $"{inNamespace.FullName}.{record.Name}");
                    break;
                default:
                    var written = string.Join(".", @namespace.Append(container).Append(name).Select(t => t.Text));
                    _diagnostics.ReportUnknownConstructorPattern(span, written, expected);
                    return null;
            }
        }
        else if (expected.OriginalDefinition is EnumSymbol @enum && @enum.FindVariant(name.Text) is { } variant)
        {
            (definition, constructor, fields, displayName) = (@enum, variant, variant.Fields, variant.QualifiedName);
        }
        else if (expected is ErrorUnionSymbol union && UnionVariant(union, name, span) is var (found, isMember))
        {
            Record(name, found);
            if (!isMember)
                return null;
            (definition, constructor, fields, displayName) = (found.Enum, found, found.Fields, found.QualifiedName);
        }
        else if (_scope.Lookup(name.Text) is RecordSymbol record)
        {
            (definition, constructor, fields, displayName) = (record, record, record.Fields, record.Name);
        }
        else
        {
            if (expected != TypeSymbol.Error)
                _diagnostics.ReportUnknownConstructorPattern(name.Span, name.Text, expected);
            return null;
        }
        Record(name, constructor);

        // The matched value's type supplies a generic definition's type arguments.
        if (expected == TypeSymbol.Error)
            return (constructor, fields, definition.Construct([.. definition.TypeParameters.Select(_ => TypeSymbol.Error)]), displayName);
        if (expected.OriginalDefinition != definition)
        {
            // `match message { Point(x, y) => … }` on an object, or on a trait or .NET interface the type implements:
            // a type test, as C#'s `message is Point(var x, var y)`.
            if (!definition.IsGeneric && CanHold(expected, definition))
            {
                // A set of several types may hold only some of the enum's variants.
                if (expected is ErrorUnionSymbol union && constructor is VariantSymbol inUnion &&
                    union.Members.OfType<ErrorSetSymbol>().FirstOrDefault(s => s.Enum == inUnion.Enum) is { } part && !part.Variants.Contains(inUnion))
                {
                    _diagnostics.ReportVariantNotInErrorSet(span, inUnion, union);
                    return null;
                }
                return (constructor, fields, definition, displayName);
            }
            _diagnostics.ReportPatternTypeMismatch(span, $"A '{displayName}' pattern", expected);
            return null;
        }
        // An error set holds only some of its enum's variants.
        if (expected is ErrorSetSymbol set && constructor is VariantSymbol held && !set.Variants.Contains(held))
        {
            _diagnostics.ReportVariantNotInErrorSet(span, held, set);
            return null;
        }
        return (constructor, fields, expected, displayName);
    }

    /// <summary>
    /// <c>c: Circle</c> on a <c>Shape</c>: a type test, as C#'s <c>shape is Circle c</c>. The matched value must be able
    /// to hold a <c>Circle</c>: it's a base class, a trait or interface the type implements, or object. On an optional,
    /// None doesn't match, as null doesn't in C#.
    /// </summary>
    private BoundPattern BindTypePattern(TypePatternSyntax syntax, TypeSymbol expected, bool allowBindings)
    {
        var tested = BindValueType(syntax.Type, "pattern");
        if (expected.IsOption && !tested.IsOption)
            return new BoundConstructorPattern(_option.FindVariant("Some")!, [BindTypePattern(syntax, expected.TypeArguments[0], allowBindings)], expected);

        bool always = tested == expected || IsConvertible(expected, tested);
        // Builtin and .NET types implement Piper traits through generated wrappers, which C#'s type tests don't see.
        static bool IsPiperType(TypeSymbol type) => type.OriginalDefinition is RecordSymbol or EnumSymbol or ClassSymbol;
        bool isObject = (expected is ClrTypeSymbol { Type: var clr } && clr == typeof(object)) || expected is ErrorUnionSymbol;
        bool throughWrapper = (expected.IsTrait && !tested.IsTrait && !IsPiperType(tested)) ||
                              (tested.IsTrait && !expected.IsTrait && !IsPiperType(expected) && !isObject);
        if (tested != TypeSymbol.Error && expected != TypeSymbol.Error &&
            (tested.IsOption || throughWrapper || !(always || IsDowncast(expected, tested))))
        {
            _diagnostics.ReportPatternTypeMismatch(syntax.Span, $"A '{tested}' pattern", expected);
            tested = TypeSymbol.Error;
        }

        var binding = syntax.Name.Text == "_"
            ? null
            : BindPattern(new IdentifierPatternSyntax(syntax.Name.Span, syntax.Name) { IsBinding = true }, tested, allowBindings) as BoundBindingPattern;
        return tested == TypeSymbol.Error && binding is null
            ? new BoundWildcardPattern(expected)
            : new BoundTypePattern(tested, binding?.Variable, always, expected)
            {
                // `e: PaymentError` on `StockError | PaymentError` handles every PaymentError, for a match to be exhaustive.
                CoveredMembers = expected is ErrorUnionSymbol union && tested != TypeSymbol.Error
                    ? [.. union.Members.Where(m => m == tested || IsConvertible(m, tested))]
                    : [],
            };
    }

    /// <summary>Whether a value of type <paramref name="expected"/> can be a <paramref name="definition"/>: it's `object`, or a trait or interface the type implements.</summary>
    private bool CanHold(TypeSymbol expected, NamedTypeDefinition definition) =>
        (expected is ClrTypeSymbol { Type: var type } && type == typeof(object)) ||
        ((expected.IsTrait || expected is ClrTypeSymbol { Type.IsInterface: true }) && Implements(definition, expected)) ||
        // A set of several types: one of its members is, or can hold, it.
        (expected is ErrorUnionSymbol union && union.Members.Any(m => m.OriginalDefinition == definition || CanHold(m, definition)));

    /// <summary>
    /// The variant named <paramref name="name"/> among the enums of a set of several types, and whether the set holds it
    /// (reported if not). Null if no enum of the set has one; reported, and null, if more than one has.
    /// </summary>
    private (VariantSymbol Variant, bool IsMember)? UnionVariant(ErrorUnionSymbol union, Token name, TextSpan span)
    {
        var found = union.Members
            .Select(m => (Member: m, Variant: m.OriginalDefinition is EnumSymbol { BuiltinKind: BuiltinEnumKind.None, IsGeneric: false } @enum ? @enum.FindVariant(name.Text) : null))
            .Where(f => f.Variant is not null)
            .ToList();
        if (found.Count == 0)
            return null;
        if (found.Count > 1)
        {
            _diagnostics.ReportErrorSet(span,
                $"'{name.Text}' is a variant of {string.Join(" and ", found.Select(f => f.Variant!.Enum.Name))}, both in '{union}': write which, as '{found[0].Variant!.QualifiedName}'.");
            return (found[0].Variant!, false);
        }
        var (member, variant) = found[0];
        if (member is ErrorSetSymbol set && !set.Variants.Contains(variant!))
        {
            _diagnostics.ReportVariantNotInErrorSet(span, variant!, union);
            return (variant!, false);
        }
        return (variant!, true);
    }

    /// <summary>
    /// <c>Point { x: 0 }</c> or <c>{ x: 0 }</c> on a record (or a variant) is a constructor pattern with <c>_</c> for the
    /// fields it doesn't name; <c>{ Length: &gt; 5 }</c> on a .NET type tests its properties and fields.
    /// </summary>
    private BoundPattern BindPropertyPattern(PropertyPatternSyntax syntax, TypeSymbol expected, bool allowBindings)
    {
        BoundPattern Unchecked()
        {
            foreach (var property in syntax.Properties)
                BindPattern(property.Pattern, TypeSymbol.Error, allowBindings);
            return new BoundWildcardPattern(expected);
        }

        var seen = new HashSet<string>();
        bool IsDuplicate(Token name)
        {
            if (seen.Add(name.Text))
                return false;
            _diagnostics.ReportDuplicateProperty(name.Span, name.Text);
            return true;
        }

        var resolved = syntax.Name is { } typeName
            ? ResolvePatternConstructor(syntax.Namespace, syntax.Qualifier, typeName, expected, syntax.Span)
            : expected.OriginalDefinition is RecordSymbol record
                ? (record, record.Fields, expected, record.Name)
                : null;
        if (resolved is var (constructor, fields, constructedType, _))
        {
            var arguments = fields.Select(f => (BoundPattern)new BoundWildcardPattern(TypeSubstitution.FieldType(f, constructedType))).ToArray();
            foreach (var property in syntax.Properties)
            {
                int index = fields.Select(f => f.Name).ToList().IndexOf(property.Name.Text);
                if (index < 0)
                {
                    if (!property.Name.IsMissing)
                        _diagnostics.ReportUnknownMember(property.Name.Span, constructedType, property.Name.Text);
                    BindPattern(property.Pattern, TypeSymbol.Error, allowBindings);
                    continue;
                }
                Record(property.Name, fields[index]);
                var pattern = BindPattern(property.Pattern, arguments[index].Type, allowBindings);
                if (!IsDuplicate(property.Name))
                    arguments[index] = pattern;
            }
            return new BoundConstructorPattern(constructor, [.. arguments], constructedType);
        }
        if (syntax.Name is not null || expected == TypeSymbol.Error)
            return Unchecked();

        if (!HasClrMembers(expected))
        {
            _diagnostics.ReportPropertyPatternType(syntax.Span, expected);
            return Unchecked();
        }

        // Each property is read as `value.Name` would be, from a stand-in for the matched value.
        var receiver = new BoundVariableExpression(new VariableSymbol("value", expected, isMutable: false, VariableKind.Local));
        var properties = new List<BoundPropertySubpattern>();
        foreach (var property in syntax.Properties)
        {
            if (property.Name.IsMissing || IsDuplicate(property.Name))
            {
                BindPattern(property.Pattern, TypeSymbol.Error, allowBindings);
                continue;
            }
            switch (BindClrInstanceMember(receiver, property.Name))
            {
                case BoundClrMemberExpression read:
                    properties.Add(new BoundPropertySubpattern(read.Member, BindPattern(property.Pattern, read.Type, allowBindings)));
                    break;
                case BoundErrorExpression:
                    BindPattern(property.Pattern, TypeSymbol.Error, allowBindings);
                    break;
                default:
                    _diagnostics.ReportNullablePropertyPattern(property.Name.Span, property.Name.Text);
                    BindPattern(property.Pattern, TypeSymbol.Error, allowBindings);
                    break;
            }
        }
        // `{}` matches anything, since Piper values are never null.
        return properties.Count == 0 ? new BoundWildcardPattern(expected) : new BoundPropertyPattern([.. properties], expected);
    }

    /// <summary>
    /// <c>[first, ...rest]</c> on an array, string, List or other .NET collection with a Count (or Length) and an int
    /// indexer, as C# allows. Only arrays, strings and Lists can bind the <c>...</c> part, which has the matched type.
    /// </summary>
    private BoundPattern BindListPattern(ListPatternSyntax syntax, TypeSymbol expected, bool allowBindings)
    {
        var shape = expected == TypeSymbol.Error ? null : ListShape(expected);
        if (shape is null && expected != TypeSymbol.Error)
            _diagnostics.ReportListPatternType(syntax.Span, expected);
        var elementType = shape?.Element ?? TypeSymbol.Error;

        var elements = new List<BoundPattern>();
        int sliceIndex = -1;
        BoundPattern? slice = null;
        foreach (var element in syntax.Elements)
        {
            if (element is not SlicePatternSyntax { Name: var name })
            {
                elements.Add(BindPattern(element, elementType, allowBindings));
                continue;
            }
            if (sliceIndex >= 0)
            {
                _diagnostics.ReportSlicePattern(element.Span, "A list pattern can only have one '...'.");
                continue;
            }
            sliceIndex = elements.Count;
            slice = new BoundWildcardPattern(expected);
            if (name is not { IsMissing: false, Text: not "_" } binding)
                continue;
            if (shape is { CanSlice: false })
                _diagnostics.ReportSlicePattern(element.Span, $"'...{binding.Text}' can't bind the rest of a '{expected}'; only arrays, strings and Lists can be sliced. Write '...' alone.");
            else
                slice = BindPattern(new IdentifierPatternSyntax(binding.Span, binding) { IsBinding = true }, expected, allowBindings);
        }
        return shape is null ? new BoundWildcardPattern(expected) : new BoundListPattern([.. elements], sliceIndex, slice, elementType, expected);
    }

    /// <summary>The element type of a type a list pattern can match, and whether a <c>...</c> can bind its slices.</summary>
    private (TypeSymbol Element, bool CanSlice)? ListShape(TypeSymbol type)
    {
        if (type is ClrTypeSymbol { IsArray: true, Rank: 1 } array)
            return (array.TypeArguments[0], true);
        if (type == TypeSymbol.String)
            return (TypeSymbol.Char, true);
        if (type is ClrTypeSymbol { TypeArguments: [var listElement] } list && list.Definition.Type == typeof(List<>))
            return (listElement, true);
        if (!IsClrBacked(type) || ClrTypes.ToClr(type) is not { } clr || ElementTypeOf(type) is not { } element)
            return null;

        var properties = clr.GetProperties().Concat(clr.GetInterfaces().SelectMany(i => i.GetProperties())).ToList();
        bool countable = properties.Any(p => p.Name is "Count" or "Length" && p.PropertyType == typeof(int) && p.GetIndexParameters().Length == 0);
        bool indexable = properties.Any(p => p.GetIndexParameters() is [{ ParameterType: var index }] && index == typeof(int));
        return countable && indexable ? (element, false) : null;
    }

    /// <summary><c>&lt; 0</c>, <c>&gt;= 'a'</c>: on numbers and chars, as in C#.</summary>
    private BoundPattern BindRelationalPattern(RelationalPatternSyntax syntax, TypeSymbol expected)
    {
        if (expected == TypeSymbol.Error)
            return new BoundWildcardPattern(expected);
        if (!expected.IsNumeric && expected != TypeSymbol.Char && !IsDuration(expected))
        {
            _diagnostics.ReportRelationalPatternType(syntax.Span, syntax.Operator.Text, expected);
            return new BoundWildcardPattern(expected);
        }
        if (ConvertPatternConstant(syntax.Value, expected) is not { } value)
            return new BoundWildcardPattern(expected);

        var pattern = new BoundRelationalPattern(syntax.Operator.Text, value, expected);
        if (Exhaustiveness.IsEmpty(pattern))
        {
            _diagnostics.ReportEmptyRelationalPattern(syntax.Span, expected);
            return new BoundWildcardPattern(expected);
        }
        return pattern;
    }

    private BoundPattern BindRangePattern(RangePatternSyntax syntax, TypeSymbol expected)
    {
        if (expected == TypeSymbol.Error)
            return new BoundWildcardPattern(expected);

        if (!expected.IsIntegral && expected != TypeSymbol.Char && !IsDuration(expected))
        {
            _diagnostics.ReportInvalidRangePattern(syntax.Span, expected);
            return new BoundWildcardPattern(expected);
        }

        if (ConvertPatternConstant(syntax.Start, expected) is not { } lower ||
            ConvertPatternConstant(syntax.End, expected) is not { } upper)
        {
            return new BoundWildcardPattern(expected);
        }

        int comparison = Comparer<object>.Default.Compare(lower, upper);
        if (comparison > 0 || (comparison == 0 && !syntax.IsInclusive))
        {
            _diagnostics.ReportEmptyRangePattern(syntax.Span);
            return new BoundWildcardPattern(expected);
        }

        return new BoundRangePattern(lower, upper, syntax.IsInclusive, expected);
    }

    /// <summary>
    /// Converts a literal's or constant's value in a pattern to the matched type, as C# converts a constant (widening, or
    /// an Int that fits a Byte), or reports a mismatch.
    /// </summary>
    private object? ConvertPatternConstant(PatternSyntax syntax, TypeSymbol expected)
    {
        BoundExpression bound;
        string what;
        if (syntax is LiteralPatternSyntax literalSyntax)
        {
            if (literalSyntax.Value is null)
                return null;
            bound = BindLiteral(new LiteralExpressionSyntax(syntax.Span, literalSyntax.Literal, literalSyntax.Value));
            what = $"A literal of type '{bound.Type}'";
        }
        else if (PatternConstant(syntax) is { } constant)
        {
            UsePatternConstant(syntax, constant);
            bound = ConstantValue(constant);
            if (bound is BoundErrorExpression)
                return null;
            what = $"The constant '{constant.Name}', of type '{constant.Type}',";
        }
        else
        {
            _diagnostics.ReportNotConstant(syntax.Span, $"'{_file.Source.ToString(syntax.Span)}' isn't a constant, which a pattern's bound must be: a literal, or the name of a 'const'.");
            return null;
        }

        // Only builtin types have literals, so compare by identity rather than trusting the name (records could shadow it).
        if (bound is BoundLiteralExpression literal && TypeSymbol.Builtins.Contains(expected))
        {
            if (literal.Type == expected)
                return literal.Value;
            if (literal.Type.IsNumeric && expected.IsNumeric &&
                (Operators.IsImplicitlyConvertible(literal.Type, expected) || ConstantFolding.FitsImplicitly(literal, expected)) &&
                ConstantFolding.Cast(literal.Value, expected, out var value) == ConstantFolding.Failure.None)
            {
                return value;
            }
        }

        // A duration (`30s`) matches a TimeSpan, the one .NET type with literals of its own.
        if (bound is BoundLiteralExpression { Value: TimeSpan duration } && IsDuration(expected))
            return duration;

        // `const Weekend = DayOfWeek.Saturday;` matches a DayOfWeek.
        if (ClrEnumValue(bound) is { } member && ClrTypes.ToClr(expected) == member.GetType())
            return member;

        if (expected != TypeSymbol.Error)
            _diagnostics.ReportPatternTypeMismatch(syntax.Span, what, expected);
        return null;
    }

    /// <summary>The .NET enum member an expression is (<c>DayOfWeek.Sunday</c>), as a value of the enum's own type.</summary>
    private static Enum? ClrEnumValue(BoundExpression bound) => bound switch
    {
        BoundConversionExpression conversion => ClrEnumValue(conversion.Expression),
        BoundClrMemberExpression { Receiver: null, Member: System.Reflection.FieldInfo { IsLiteral: true, FieldType.IsEnum: true } field } =>
            (Enum)Enum.ToObject(field.FieldType, field.GetRawConstantValue()!),
        _ => null,
    };

    /// <summary>
    /// <c>DayOfWeek.Sunday</c> (or <c>System.DayOfWeek.Sunday</c>) where a .NET enum is matched: the member, if the
    /// pattern names the matched enum's type and one of its members.
    /// </summary>
    private static Enum? ClrEnumMemberPattern(ConstructorPatternSyntax syntax, TypeSymbol expected)
    {
        if (syntax is not { HasArgumentList: false, Qualifier: { IsMissing: false } qualifier, Name: { IsMissing: false } name } ||
            ClrTypes.ToClr(expected) is not { IsEnum: true } type)
            return null;
        var written = string.Join(".", syntax.Namespace.Select(t => t.Text).Append(qualifier.Text));
        var full = type.FullName?.Replace('+', '.');
        if (written != type.Name && written != full)
            return null;
        var field = type.GetField(name.Text, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        return field is { IsLiteral: true } ? (Enum)Enum.ToObject(type, field.GetRawConstantValue()!) : null;
    }

    /// <summary>Whether <paramref name="type"/> is <c>TimeSpan</c>, the type of duration literals (<c>30s</c>).</summary>
    private static bool IsDuration(TypeSymbol type) => type is ClrTypeSymbol { Type: var clr } && clr == typeof(TimeSpan);
}
