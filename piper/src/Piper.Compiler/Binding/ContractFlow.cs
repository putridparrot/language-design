using System.Collections.Immutable;
using Piper.Diagnostics;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// <c>requires</c> checked against what the code around a call already knows: a call or construction whose condition
/// can't hold on the path it's on (<c>Money(amount)</c> inside <c>if amount &lt;= 0m</c>) is a warning (PIP0425).
/// <para>
/// A flow analysis over a function's bound tree, keeping <em>facts</em> about <em>terms</em> (a parameter, a local, a
/// pattern variable, or an immutable field through them): a range for a number, a constant it is or isn't (a
/// <c>bool</c>, a string, an enum's variant), and <c>Some</c> or <c>None</c> for an Option. Facts come from conditions
/// (in their branches, and after an early exit), patterns, guards, <c>let … else</c>, the function's own
/// <c>requires</c>, and constants given to a <c>let</c> or a <c>mut</c> variable. A fact holds where it holds on every
/// path, so paths that meet keep only what both know. An assignment replaces what's known of a variable, and a loop
/// forgets what it assigns; a variable a lambda or local function assigns is never known.
/// </para>
/// <para>
/// A condition the facts make true, or that they say nothing about, says nothing. One that constants alone break is
/// PIP0340's, an error reported as the call is bound.
/// </para>
/// </summary>
internal sealed class ContractFlow
{
    private readonly DiagnosticBag _diagnostics;
    private readonly HashSet<VariableSymbol> _neverKnown;

    /// <summary>What's known here; null where nothing reaches (after a <c>return</c>, or inside a branch that can't run).</summary>
    private Facts? _facts = new();

    private readonly Stack<List<Facts?>> _breaks = new();

    private ContractFlow(DiagnosticBag diagnostics, HashSet<VariableSymbol> neverKnown)
    {
        _diagnostics = diagnostics;
        _neverKnown = neverKnown;
    }

    public static void Check(DiagnosticBag diagnostics, IEnumerable<BoundFunction> functions)
    {
        foreach (var function in functions)
        {
            if (function.Symbol.DeclaringFile is not { } file)
                continue;
            diagnostics.CurrentSource = file;
            // A variable a lambda or local function assigns can change whenever it runs, so nothing's known of it.
            var neverKnown = BoundTreeWalker.DescendantsAndSelf(function.Body)
                .Where(n => n is BoundLambdaExpression or BoundLocalFunctionStatement)
                .SelectMany(n => Assigned(n))
                .ToHashSet();
            new ContractFlow(diagnostics, neverKnown).Function(function);
        }
    }

    /// <summary>A function's body, knowing its own <c>requires</c>, checked on the way in.</summary>
    private void Function(BoundFunction function)
    {
        _facts = new Facts();
        foreach (var contract in function.Symbol.Preconditions)
            Assume(contract.Condition, true);
        Visit(function.Body);
    }

    // The walk

    private void Visit(BoundNode? node)
    {
        if (node is null || _facts is null)
            return;
        switch (node)
        {
            // Runs later, or elsewhere: checked on its own, knowing nothing of here (but its own requires).
            case BoundLambdaExpression lambda:
                Apart(() => { _facts = new Facts(); Visit(lambda.Body); });
                break;
            case BoundLocalFunctionStatement local:
                Apart(() => Function(local.Function));
                break;
            case BoundDeferStatement defer:
                Apart(() => { _facts = new Facts(); Visit(defer.Body); });
                break;

            case BoundCallExpression call:
                Children(call);
                CheckCall(call, call.Function.Preconditions, call.Function.Parameters, call.Arguments, call.ArgumentNames, null, null, call.Function.Name, "precondition");
                break;
            case BoundMethodCallExpression call:
                Children(call);
                CheckCall(call, call.Method.Preconditions, call.Method.Parameters, call.Arguments, call.ArgumentNames, call.Method.This, call.Receiver,
                    $"{call.ReceiverType.OriginalDefinition}.{call.Method.Name}", "precondition");
                break;
            case BoundRecordCreationExpression creation:
                Children(creation);
                CheckCall(creation, creation.Record.Invariants, creation.Record.InvariantFields, creation.Arguments, creation.ArgumentNames, null, null, creation.Record.Name, "invariant");
                break;
            case BoundVariantCreationExpression creation:
                Children(creation);
                CheckCall(creation, creation.Variant.Invariants, creation.Variant.InvariantFields, creation.Arguments, creation.ArgumentNames, null, null, creation.Variant.QualifiedName, "invariant");
                break;
            case BoundObjectCreationExpression creation:
                Children(creation);
                CheckCall(creation, creation.Class.Invariants, creation.Class.Parameters, creation.Arguments, creation.ArgumentNames, null, null, creation.Class.Name, "invariant");
                break;

            case BoundVariableDeclaration declaration:
                Visit(declaration.Initializer);
                Forget(declaration.Variable);
                if (declaration.Initializer is { } initializer)
                    Given(declaration.Variable, initializer);
                break;
            case BoundAssignmentExpression assignment:
                Visit(assignment.Value);
                Forget(assignment.Variable);
                if (assignment.CompoundOperator is null)
                    Given(assignment.Variable, assignment.Value);
                break;
            case BoundOutArgument { Variable: { } variable }:
                Forget(variable);
                break;
            case BoundRefArgument { Target: BoundVariableExpression { Variable: var variable } }:
                Forget(variable);
                break;
            case BoundDeconstructionExpression deconstruction:
                Visit(deconstruction.Value);
                foreach (var variable in Designated(deconstruction.Designation))
                    Forget(variable);
                break;

            case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalAnd or BoundBinaryOperatorKind.LogicalOr } logical:
            {
                // The right side runs only when the left is true (&&) or false (||), and knows it.
                Visit(logical.Left);
                var left = _facts?.Copy();
                Assume(logical.Left, logical.Operator == BoundBinaryOperatorKind.LogicalAnd);
                Visit(logical.Right);
                _facts = Facts.Join(left, _facts);
                break;
            }

            case BoundIfStatement statement:
                Branches(statement.Condition, statement.Then, statement.Else);
                break;
            case BoundIfExpression expression:
                Branches(expression.Condition, expression.Then, expression.Else);
                break;
            case BoundConditionalExpression conditional:
                Branches(conditional.Condition, conditional.WhenTrue, conditional.WhenFalse);
                break;

            case BoundMatchExpression match:
            {
                Visit(match.Scrutinee);
                var before = _facts;
                var term = TermOf(match.Scrutinee);
                Facts? after = null;
                foreach (var arm in match.Arms)
                {
                    _facts = before?.Copy();
                    if (term is { } matched)
                        Matches(matched, arm.Pattern, true);
                    if (arm.Guard is { } guard)
                    {
                        Visit(guard);
                        Assume(guard, true);
                    }
                    Visit(arm.Body);
                    after = Facts.Join(after, _facts);
                }
                _facts = after;
                break;
            }

            case BoundLetElseStatement letElse:
            {
                Visit(letElse.Initializer);
                var otherwise = _facts?.Copy();
                if (TermOf(letElse.Initializer) is { } term)
                    Matches(term, letElse.Pattern, true);
                var matched = _facts;
                _facts = otherwise;
                Visit(letElse.Else);
                _facts = Facts.Join(matched, _facts);
                break;
            }

            case BoundWhileStatement loop:
                Loop(loop, [], loop.Condition, loop.Body, null);
                break;
            case BoundForStatement loop:
                Loop(loop, [loop.Lower, loop.Upper, loop.Step], null, loop.Body, loop);
                break;
            case BoundForEachStatement loop:
                Loop(loop, [loop.Collection], null, loop.Body, null);
                break;

            case BoundTryCatchStatement attempt:
            {
                // A catch or finally can start anywhere in what's before it, so it knows only what nothing there changes.
                var safe = _facts?.Copy();
                foreach (var variable in Assigned(attempt.Body).Concat(attempt.Catches.SelectMany(c => Assigned(c.Body))))
                    safe?.Forget(variable);
                Visit(attempt.Body);
                var after = _facts;
                foreach (var clause in attempt.Catches)
                {
                    _facts = safe?.Copy();
                    Visit(clause.Body);
                    after = Facts.Join(after, _facts);
                }
                if (attempt.Finally is { } @finally)
                {
                    _facts = safe?.Copy();
                    Visit(@finally);
                    foreach (var variable in Assigned(@finally))
                        after?.Forget(variable);
                    // Nothing after a finally that always leaves.
                    _facts = _facts is null ? null : after;
                }
                else
                {
                    _facts = after;
                }
                break;
            }

            case BoundReturnStatement { Value: var value }:
                Visit(value);
                _facts = null;
                break;
            case BoundThrowStatement { Exception: var exception }:
                Visit(exception);
                _facts = null;
                break;
            case BoundThrowExpression { Exception: var exception }:
                Visit(exception);
                _facts = null;
                break;
            case BoundBreakStatement:
                if (_breaks.TryPeek(out var breaks))
                    breaks.Add(_facts);
                _facts = null;
                break;
            case BoundContinueStatement:
                // The loop's start knows only what nothing in it changes, which this path knows too.
                _facts = null;
                break;

            default:
                Children(node);
                break;
        }
    }

    private void Children(BoundNode node)
    {
        foreach (var child in BoundTreeWalker.Children(node))
            Visit(child);
    }

    /// <summary>Checks what runs elsewhere (a lambda, a local function), leaving what's known here as it was.</summary>
    private void Apart(Action check)
    {
        var (facts, breaks) = (_facts, _breaks.ToArray());
        _breaks.Clear();
        check();
        _facts = facts;
        foreach (var saved in breaks.Reverse())
            _breaks.Push(saved);
    }

    private void Branches(BoundExpression condition, BoundNode then, BoundNode? otherwise)
    {
        Visit(condition);
        var before = _facts;
        _facts = before?.Copy();
        Assume(condition, true);
        Visit(then);
        var afterThen = _facts;
        _facts = before?.Copy();
        Assume(condition, false);
        Visit(otherwise);
        _facts = Facts.Join(afterThen, _facts);
    }

    /// <summary>
    /// A loop: what it assigns is forgotten as it starts, so one pass sees what every pass knows. It's left knowing its
    /// condition is false (when it ends that way) or what a <c>break</c> knew.
    /// </summary>
    private void Loop(BoundNode loop, IEnumerable<BoundExpression?> header, BoundExpression? condition, BoundNode body, BoundForStatement? counted)
    {
        foreach (var expression in header)
            Visit(expression);
        foreach (var variable in Assigned(loop))
            Forget(variable);
        Visit(condition);
        var start = _facts?.Copy();
        _breaks.Push([]);
        if (condition is not null)
            Assume(condition, true);
        if (counted is not null)
            Counted(counted);
        Visit(body);
        var breaks = _breaks.Pop();
        _facts = start;
        if (condition is not null)
            Assume(condition, false);
        foreach (var exit in breaks)
            _facts = Facts.Join(_facts, exit);
    }

    /// <summary><c>for i in 0..&lt;n</c>: inside, <c>i</c> is between its constant ends (counting up).</summary>
    private void Counted(BoundForStatement loop)
    {
        if (Number(loop.Lower) is not { } lower || Number(loop.Upper) is not { } upper || loop.Step is { } step && Number(step) is not > 0)
            return;
        var term = new Term(loop.Variable, "");
        Narrow(term, Interval.From(lower, false, null, false));
        Narrow(term, Interval.From(null, false, upper, !loop.IsInclusive));
    }

    // Variables

    private void Forget(VariableSymbol variable) => _facts?.Forget(variable);

    /// <summary>A variable given a value: a constant's, or what's known of another term.</summary>
    private void Given(VariableSymbol variable, BoundExpression value)
    {
        if (_facts is null || !CanKnow(variable))
            return;
        var term = new Term(variable, "");
        switch (OperandOf(value, null))
        {
            case Constant constant:
                Equal(term, constant.Value, true);
                break;
            case Term source when _facts.Get(source) is { } known:
                _facts.Set(term, known);
                break;
        }
    }

    private bool CanKnow(VariableSymbol variable) =>
        !_neverKnown.Contains(variable) && variable.Kind switch
        {
            VariableKind.Local or VariableKind.Parameter or VariableKind.LoopVariable or VariableKind.PatternVariable or
                VariableKind.This or VariableKind.ClassParameter => true,
            VariableKind.Field => variable.Field is { IsMutable: false, IsProperty: false },
            _ => false,
        };

    /// <summary>The variables <paramref name="node"/> assigns, anywhere in it.</summary>
    private static IEnumerable<VariableSymbol> Assigned(BoundNode node) =>
        BoundTreeWalker.DescendantsAndSelf(node).SelectMany(n => n switch
        {
            BoundAssignmentExpression assignment => [assignment.Variable],
            BoundOutArgument { Variable: { } variable } => [variable],
            BoundRefArgument { Target: BoundVariableExpression { Variable: var variable } } => [variable],
            BoundDeconstructionExpression deconstruction => Designated(deconstruction.Designation),
            _ => Enumerable.Empty<VariableSymbol>(),
        });

    private static IEnumerable<VariableSymbol> Designated(BoundDesignation designation) => designation switch
    {
        BoundVariableDesignation single => [single.Variable],
        BoundParenthesizedDesignation several => several.Elements.SelectMany(Designated),
        _ => [],
    };

    // Terms and operands

    /// <summary>What an expression is to the facts: a term, a constant, or neither (null).</summary>
    private abstract record Operand;

    /// <summary>A variable, or an immutable field through one: <c>order.quantity</c> (with <see cref="Path"/> ".quantity").</summary>
    private sealed record Term(VariableSymbol Root, string Path) : Operand
    {
        public override string ToString() => Root.Name + Path;
    }

    /// <summary>A number (as a decimal), a bool, a string, an enum's variant without fields, or <see cref="NoneValue"/>.</summary>
    private sealed record Constant(object Value) : Operand;

    private sealed class NoneMarker
    {
        public override string ToString() => "None";
    }

    private static readonly object NoneValue = new NoneMarker();

    private Term? TermOf(BoundExpression expression) => OperandOf(expression, null) as Term;

    /// <summary>
    /// <paramref name="expression"/> as a term or a constant. With <paramref name="given"/>, it's a callee's condition,
    /// whose parameters (and <c>this</c>) stand for what the call gives them.
    /// </summary>
    private Operand? OperandOf(BoundExpression expression, IReadOnlyDictionary<VariableSymbol, Operand?>? given)
    {
        switch (expression)
        {
            case BoundVariableExpression { Variable: var variable }:
                if (given is not null)
                    return given.TryGetValue(variable, out var operand) ? operand : null;
                return CanKnow(variable) ? new Term(variable, "") : null;
            case BoundFieldAccessExpression { Field: { IsMutable: false, IsProperty: false, IsStatic: false } field } access:
                return OperandOf(access.Target, given) switch
                {
                    Term term => term with { Path = term.Path + "." + field.Name },
                    _ => null,
                };
            // A number widened (int to decimal) is the same number.
            case BoundConversionExpression conversion when conversion.Type.IsNumeric && conversion.Expression.Type.IsNumeric:
                return Number(conversion) is { } converted ? new Constant(converted) : OperandOf(conversion.Expression, given);
            case BoundLiteralExpression { Value: bool or string } literal:
                return new Constant(literal.Value);
            case BoundVariantCreationExpression { Arguments.IsEmpty: true, Variant: var variant }:
                return variant.Enum.BuiltinKind switch
                {
                    BuiltinEnumKind.Option => new Constant(NoneValue),
                    BuiltinEnumKind.None => new Constant(variant),
                    _ => null,
                };
            default:
                return Number(expression) is { } number ? new Constant(number) : null;
        }
    }

    private static decimal? Number(BoundExpression expression) => ConstantFolding.Value(expression) is { } value ? AsDecimal(value) : null;

    private static decimal? AsDecimal(object value)
    {
        try
        {
            return value switch
            {
                double d when double.IsFinite(d) => (decimal)d,
                float f when float.IsFinite(f) => (decimal)f,
                double or float => null,
                IConvertible convertible when value is not (bool or string or char) => convertible.ToDecimal(null),
                _ => null,
            };
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static bool IsFloating(TypeSymbol type) => type == TypeSymbol.Double || type == TypeSymbol.Float;

    private static bool IsIntegral(TypeSymbol type) => type.IsNumeric && !IsFloating(type) && type != TypeSymbol.Decimal;

    /// <summary>The type of what a term names: its variable's, or its last field's.</summary>
    private static TypeSymbol TypeOf(Term term)
    {
        var type = term.Root.Type;
        foreach (var name in term.Path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var field = type.OriginalDefinition switch
            {
                RecordSymbol record => record.Fields.FirstOrDefault(f => f.Name == name),
                ClassSymbol @class => @class.Fields.FirstOrDefault(f => f.Name == name),
                _ => null,
            };
            if (field is null)
                return TypeSymbol.Error;
            type = type.TypeArguments.IsEmpty ? field.Type : TypeSubstitution.Substitute(field.Type, TypeMap(type));
        }
        return type;
    }

    private static Dictionary<TypeParameterSymbol, TypeSymbol> TypeMap(TypeSymbol type) =>
        type.OriginalDefinition is GenericTypeDefinition { TypeParameters: var parameters }
            ? parameters.Zip(type.TypeArguments).ToDictionary(p => p.First, p => p.Second)
            : [];

    // Learning facts

    /// <summary>Learns that <paramref name="condition"/> is <paramref name="truth"/> here. A contradiction leaves nothing reaching.</summary>
    private void Assume(BoundExpression condition, bool truth, IReadOnlyDictionary<VariableSymbol, Operand?>? given = null)
    {
        if (_facts is null)
            return;
        switch (condition)
        {
            case BoundLiteralExpression { Value: bool value }:
                if (value != truth)
                    _facts = null;
                break;
            case BoundUnaryExpression { Operator: BoundUnaryOperatorKind.LogicalNot, Operand: var operand }:
                Assume(operand, !truth, given);
                break;
            case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalAnd } and:
                if (truth)
                {
                    Assume(and.Left, true, given);
                    Assume(and.Right, true, given);
                }
                break;
            case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalOr } or:
                if (!truth)
                {
                    Assume(or.Left, false, given);
                    Assume(or.Right, false, given);
                }
                break;
            case BoundBinaryExpression binary when Compared(binary, given) is var (term, op, constant):
                Compare(term, op, constant, truth);
                break;
            case BoundIsPatternExpression test when OperandOf(test.Expression, given) is Term term:
                Matches(term, test.Pattern, truth);
                break;
            case var other when OperandOf(other, given) is Term flag && TypeOf(flag) == TypeSymbol.Bool:
                Equal(flag, truth, true);
                break;
        }
    }

    /// <summary>A comparison of a term with a constant, turned so the term is on the left.</summary>
    private (Term, BoundBinaryOperatorKind, object)? Compared(BoundBinaryExpression binary, IReadOnlyDictionary<VariableSymbol, Operand?>? given)
    {
        var (left, right) = (OperandOf(binary.Left, given), OperandOf(binary.Right, given));
        return (left, right) switch
        {
            (Term term, Constant constant) => (term, binary.Operator, constant.Value),
            (Constant constant, Term term) => (term, Flipped(binary.Operator), constant.Value),
            _ => null,
        };
    }

    private static BoundBinaryOperatorKind Flipped(BoundBinaryOperatorKind op) => op switch
    {
        BoundBinaryOperatorKind.Less => BoundBinaryOperatorKind.Greater,
        BoundBinaryOperatorKind.LessOrEqual => BoundBinaryOperatorKind.GreaterOrEqual,
        BoundBinaryOperatorKind.Greater => BoundBinaryOperatorKind.Less,
        BoundBinaryOperatorKind.GreaterOrEqual => BoundBinaryOperatorKind.LessOrEqual,
        _ => op,
    };

    private void Compare(Term term, BoundBinaryOperatorKind op, object value, bool truth)
    {
        switch (op)
        {
            case BoundBinaryOperatorKind.Equals:
                Equal(term, value, truth);
                break;
            case BoundBinaryOperatorKind.NotEquals:
                Equal(term, value, !truth);
                break;
            case BoundBinaryOperatorKind.Less or BoundBinaryOperatorKind.LessOrEqual or BoundBinaryOperatorKind.Greater or BoundBinaryOperatorKind.GreaterOrEqual
                when value is decimal number:
                // A floating-point comparison that's false says nothing: NaN fails every one.
                if (!truth && IsFloating(TypeOf(term)))
                    return;
                Narrow(term, Interval.Of(truth ? op : Negated(op), number));
                break;
        }
    }

    private static BoundBinaryOperatorKind Negated(BoundBinaryOperatorKind op) => op switch
    {
        BoundBinaryOperatorKind.Less => BoundBinaryOperatorKind.GreaterOrEqual,
        BoundBinaryOperatorKind.LessOrEqual => BoundBinaryOperatorKind.Greater,
        BoundBinaryOperatorKind.Greater => BoundBinaryOperatorKind.LessOrEqual,
        _ => BoundBinaryOperatorKind.Less,
    };

    /// <summary>Learns that <paramref name="term"/> is (or isn't) <paramref name="value"/>.</summary>
    private void Equal(Term term, object value, bool truth)
    {
        if (_facts is null)
            return;
        var known = _facts.Get(term) ?? Known.Nothing;
        if (value == NoneValue)
        {
            known = known.WithSome(!truth);
        }
        else if (value is decimal number)
        {
            if (truth)
                known = known.Within(Interval.From(number, false, number, false), IsIntegral(TypeOf(term)));
            else
                known = known.Not(number);
        }
        else if (value is bool flag)
        {
            known = known.Is(truth ? flag : !flag);
        }
        else
        {
            known = truth ? known.Is(value) : known.Not(value);
        }
        Set(term, known);
    }

    private void Narrow(Term term, Interval interval)
    {
        if (_facts is null)
            return;
        Set(term, (_facts.Get(term) ?? Known.Nothing).Within(interval, IsIntegral(TypeOf(term))));
    }

    private void Set(Term term, Known known)
    {
        if (known.IsContradiction)
            _facts = null;
        else
            _facts?.Set(term, known);
    }

    /// <summary>Learns what <paramref name="term"/> matching <paramref name="pattern"/> (or not) says of it.</summary>
    private void Matches(Term term, BoundPattern pattern, bool truth)
    {
        if (_facts is null)
            return;
        switch (pattern)
        {
            case BoundLiteralPattern literal when Literal(literal.Value) is { } value:
                Equal(term, value, truth);
                break;
            case BoundRangePattern range when truth && AsDecimal(range.Lower) is { } lower && AsDecimal(range.Upper) is { } upper:
                Narrow(term, Interval.From(lower, false, upper, !range.IsInclusive));
                break;
            case BoundRelationalPattern relational when truth && AsDecimal(relational.Value) is { } bound:
                Narrow(term, Interval.Of(relational.Operator switch
                {
                    "<" => BoundBinaryOperatorKind.Less,
                    "<=" => BoundBinaryOperatorKind.LessOrEqual,
                    ">" => BoundBinaryOperatorKind.Greater,
                    _ => BoundBinaryOperatorKind.GreaterOrEqual,
                }, bound));
                break;
            case BoundConstructorPattern { Constructor: VariantSymbol variant } constructor:
                if (variant.Enum.BuiltinKind == BuiltinEnumKind.Option)
                {
                    // Some(5) not matching doesn't make it None; Some(_) not matching does.
                    var some = variant.Name == "Some";
                    if (truth || constructor.Arguments.All(Irrefutable))
                        Equal(term, NoneValue, some != truth);
                }
                else if (variant.Enum.BuiltinKind == BuiltinEnumKind.None && (truth || constructor.Arguments.All(Irrefutable)))
                {
                    Equal(term, variant, truth);
                }
                break;
            case BoundConstructorPattern { Constructor: RecordSymbol record } deconstruction when truth:
                foreach (var (field, inner) in record.Fields.Zip(deconstruction.Arguments))
                {
                    if (!field.IsMutable)
                        Matches(term with { Path = term.Path + "." + field.Name }, inner, true);
                }
                break;
            case BoundAndPattern all when truth:
                foreach (var inner in all.Patterns)
                    Matches(term, inner, true);
                break;
            case BoundNotPattern not:
                Matches(term, not.Pattern, !truth);
                break;
            case BoundBindingPattern binding when truth && CanKnow(binding.Variable) && _facts.Get(term) is { } known:
                _facts.Set(new Term(binding.Variable, ""), known);
                break;
        }
    }

    private static bool Irrefutable(BoundPattern pattern) =>
        pattern is BoundWildcardPattern or BoundBindingPattern or BoundTypePattern { AlwaysMatches: true };

    private static object? Literal(object value) => value is bool or string ? value : AsDecimal(value);

    // Checking calls

    private void CheckCall(
        BoundExpression call, ImmutableArray<BoundContract> contracts, ImmutableArray<VariableSymbol> parameters,
        ImmutableArray<BoundExpression> arguments, ImmutableArray<string?> names, VariableSymbol? self, BoundExpression? receiver,
        string owner, string kind)
    {
        if (contracts.IsEmpty || _facts is null || call.SourceSpan is not { } span)
            return;
        var given = new Dictionary<VariableSymbol, Operand?>();
        for (int i = 0; i < arguments.Length; i++)
        {
            var name = names.IsDefaultOrEmpty || i >= names.Length ? null : names[i];
            var parameter = name is null ? (i < parameters.Length ? parameters[i] : null) : parameters.FirstOrDefault(p => p.Name == name);
            if (parameter is null || parameter.IsParams)
                continue;
            given[parameter] = OperandOf(arguments[i], null);
        }
        // One left out is given its default.
        foreach (var parameter in parameters)
        {
            if (!given.ContainsKey(parameter) && parameter.Default is { Value: var value })
                given[parameter] = OperandOf(value, null);
        }
        if (self is not null && receiver is not null)
            given[self] = OperandOf(receiver, null);

        foreach (var contract in contracts)
        {
            var used = new List<Term>();
            if (Evaluate(contract.Condition, given, used) is false && used.Count > 0)
            {
                var facts = string.Join(", and ", used.Distinct().Select(t => Describe(t, _facts.Get(t)!)));
                _diagnostics.ReportContractRefuted(span, owner, kind, contract.Text, facts);
                return;
            }
        }
    }

    /// <summary>
    /// Whether a condition holds over what's known: true or false when the facts (or constants) decide it, null when
    /// they don't. The terms whose facts decided it are added to <paramref name="used"/>.
    /// </summary>
    private bool? Evaluate(BoundExpression condition, IReadOnlyDictionary<VariableSymbol, Operand?> given, List<Term> used)
    {
        switch (condition)
        {
            case BoundLiteralExpression { Value: bool value }:
                return value;
            case BoundUnaryExpression { Operator: BoundUnaryOperatorKind.LogicalNot, Operand: var operand }:
                return !Evaluate(operand, given, used);
            case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalAnd } and:
            {
                var (left, right) = (Evaluate(and.Left, given, used), Evaluate(and.Right, given, used));
                return left is false || right is false ? false : left is true && right is true ? true : null;
            }
            case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalOr } or:
            {
                var (left, right) = (Evaluate(or.Left, given, used), Evaluate(or.Right, given, used));
                return left is true || right is true ? true : left is false && right is false ? false : null;
            }
            case BoundBinaryExpression binary when Compared(binary, given) is var (term, op, constant):
                return Decided(term, used, known => known.Compare(op, constant));
            case BoundIsPatternExpression { Pattern: BoundConstructorPattern { Constructor: VariantSymbol { Enum.BuiltinKind: BuiltinEnumKind.Option } variant } pattern } test
                when OperandOf(test.Expression, given) is Term term:
                return Decided(term, used, known => (known.Some, variant.Name) switch
                {
                    (null, _) => null,
                    (false, "Some") => false,
                    (true, "Some") => pattern.Arguments.All(Irrefutable) ? true : null,
                    (var some, _) => !some,
                });
            case var other when OperandOf(other, given) is Term flag && TypeOf(flag) == TypeSymbol.Bool:
                return Decided(flag, used, known => known.Value is bool value ? value : null);
            default:
                return null;
        }
    }

    private bool? Decided(Term term, List<Term> used, Func<Known, bool?> decide)
    {
        if (_facts?.Get(term) is not { } known || decide(known) is not { } result)
            return null;
        used.Add(term);
        return result;
    }

    /// <summary>What's known of a term, for a person: <c>amount &lt;= 0</c>, <c>status is Closed</c>.</summary>
    private static string Describe(Term term, Known known)
    {
        var parts = new List<string>();
        if (known.Range is { } range)
            parts.Add(range.Describe(term.ToString()));
        if (known.Value is { } value)
            parts.Add($"{term} is {Show(value)}");
        if (known.Some is { } some)
            parts.Add(some ? $"{term} is Some" : $"{term} is None");
        if (!known.Excluded.IsEmpty)
            parts.Add($"{term} isn't {string.Join(" or ", known.Excluded.Select(Show))}");
        return string.Join(", and ", parts) + " here";
    }

    private static string Show(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        string text => $"\"{text}\"",
        VariantSymbol variant => variant.Name,
        _ => value.ToString() ?? "",
    };

    // Facts

    /// <summary>What's known of each term, at one point.</summary>
    private sealed class Facts
    {
        private readonly Dictionary<Term, Known> _known = [];

        public Known? Get(Term term) => _known.GetValueOrDefault(term);

        public void Set(Term term, Known known) => _known[term] = known;

        /// <summary>Forgets a variable, and every field reached through it.</summary>
        public void Forget(VariableSymbol variable)
        {
            foreach (var term in _known.Keys.Where(t => t.Root == variable).ToList())
                _known.Remove(term);
        }

        public Facts Copy()
        {
            var copy = new Facts();
            foreach (var (term, known) in _known)
                copy._known[term] = known;
            return copy;
        }

        /// <summary>Where two paths meet: what both know. Null (nothing reaching) on one side is the other.</summary>
        public static Facts? Join(Facts? a, Facts? b)
        {
            if (a is null)
                return b?.Copy();
            if (b is null)
                return a.Copy();
            var joined = new Facts();
            foreach (var (term, known) in a._known)
            {
                if (b._known.TryGetValue(term, out var other) && Known.Join(known, other) is { } both)
                    joined._known[term] = both;
            }
            return joined;
        }
    }

    /// <summary>
    /// What's known of one term: a range (numbers), a value it is (a bool, string or variant), values it isn't, and
    /// whether an Option is Some.
    /// </summary>
    private sealed record Known(Interval? Range, object? Value, ImmutableHashSet<object> Excluded, bool? Some)
    {
        public static readonly Known Nothing = new(null, null, [], null);

        public bool IsContradiction =>
            Range is { IsEmpty: true } ||
            Value is not null && Excluded.Contains(Value) ||
            Range is { IsPoint: true, Lo: { } point } && Excluded.Contains(point);

        public Known Within(Interval interval, bool integral)
        {
            var range = Range is { } current ? current.Intersect(interval) : interval;
            return this with { Range = integral ? range.Tightened() : range };
        }

        public Known Not(object value) => this with { Excluded = Excluded.Add(value) };

        public Known Is(object value) => Value is not null && !Value.Equals(value)
            ? this with { Range = Interval.Empty }
            : this with { Value = value };

        public Known WithSome(bool some) => Some is { } current && current != some ? this with { Range = Interval.Empty } : this with { Some = some };

        /// <summary>Whether <c>term op value</c> holds, as far as this says.</summary>
        public bool? Compare(BoundBinaryOperatorKind op, object value)
        {
            if (value == NoneValue)
            {
                return op switch
                {
                    BoundBinaryOperatorKind.Equals => Some.HasValue ? !Some.Value : null,
                    BoundBinaryOperatorKind.NotEquals => Some,
                    _ => null,
                };
            }
            if (value is decimal number)
            {
                switch (op)
                {
                    case BoundBinaryOperatorKind.Equals:
                        if (Excluded.Contains(number) || Range is { } r && !r.Contains(number))
                            return false;
                        return Range is { IsPoint: true, Lo: var p } && p == number ? true : null;
                    case BoundBinaryOperatorKind.NotEquals:
                        return Compare(BoundBinaryOperatorKind.Equals, value) is { } equal ? !equal : null;
                    case BoundBinaryOperatorKind.Less or BoundBinaryOperatorKind.LessOrEqual or BoundBinaryOperatorKind.Greater or BoundBinaryOperatorKind.GreaterOrEqual:
                        if (Range is not { } range)
                            return null;
                        var wanted = Interval.Of(op, number);
                        if (range.Intersect(wanted).IsEmpty)
                            return false;
                        return wanted.Includes(range) ? true : null;
                    default:
                        return null;
                }
            }
            var equals = Value is not null ? Value.Equals(value) : Excluded.Contains(value) ? false : (bool?)null;
            return op switch
            {
                BoundBinaryOperatorKind.Equals => equals,
                BoundBinaryOperatorKind.NotEquals => !equals,
                _ => null,
            };
        }

        public static Known? Join(Known a, Known b)
        {
            var joined = new Known(
                a.Range is { } x && b.Range is { } y ? x.Hull(y) : null,
                a.Value is not null && a.Value.Equals(b.Value) ? a.Value : null,
                a.Excluded.Intersect(b.Excluded),
                a.Some == b.Some ? a.Some : null);
            return joined.Range is null && joined.Value is null && joined.Excluded.IsEmpty && joined.Some is null ? null : joined;
        }
    }

    /// <summary>A range of numbers, each end open or closed, or unbounded (null).</summary>
    private readonly record struct Interval(decimal? Lo, bool LoOpen, decimal? Hi, bool HiOpen, bool IsEmptyMarker = false)
    {
        public static readonly Interval Empty = new(null, false, null, false, true);

        public static Interval From(decimal? lo, bool loOpen, decimal? hi, bool hiOpen) => new(lo, loOpen, hi, hiOpen);

        /// <summary>The numbers <c>x op value</c> holds for.</summary>
        public static Interval Of(BoundBinaryOperatorKind op, decimal value) => op switch
        {
            BoundBinaryOperatorKind.Less => From(null, false, value, true),
            BoundBinaryOperatorKind.LessOrEqual => From(null, false, value, false),
            BoundBinaryOperatorKind.Greater => From(value, true, null, false),
            BoundBinaryOperatorKind.GreaterOrEqual => From(value, false, null, false),
            _ => From(value, false, value, false),
        };

        public bool IsEmpty => IsEmptyMarker || Lo is { } lo && Hi is { } hi && (lo > hi || lo == hi && (LoOpen || HiOpen));

        public bool IsPoint => !IsEmpty && Lo is { } lo && Hi is { } hi && lo == hi;

        public bool Contains(decimal value) =>
            !IsEmpty &&
            (Lo is not { } lo || value > lo || value == lo && !LoOpen) &&
            (Hi is not { } hi || value < hi || value == hi && !HiOpen);

        public Interval Intersect(Interval other)
        {
            if (IsEmpty || other.IsEmpty)
                return Empty;
            var (lo, loOpen) = Higher((Lo, LoOpen), (other.Lo, other.LoOpen));
            var (hi, hiOpen) = Lower((Hi, HiOpen), (other.Hi, other.HiOpen));
            return From(lo, loOpen, hi, hiOpen);
        }

        public Interval Hull(Interval other)
        {
            if (IsEmpty)
                return other;
            if (other.IsEmpty)
                return this;
            var lo = Lo is null || other.Lo is null ? ((decimal?)null, false)
                : Lo < other.Lo ? (Lo, LoOpen) : other.Lo < Lo ? (other.Lo, other.LoOpen) : (Lo, LoOpen && other.LoOpen);
            var hi = Hi is null || other.Hi is null ? ((decimal?)null, false)
                : Hi > other.Hi ? (Hi, HiOpen) : other.Hi > Hi ? (other.Hi, other.HiOpen) : (Hi, HiOpen && other.HiOpen);
            return From(lo.Item1, lo.Item2, hi.Item1, hi.Item2);
        }

        /// <summary>Whether every number in <paramref name="inner"/> is in this.</summary>
        public bool Includes(Interval inner) => inner.IsEmpty || Intersect(inner) == inner;

        /// <summary>For whole numbers: an open end moved in to the next whole number, closed (<c>&gt; 0</c> is <c>&gt;= 1</c>).</summary>
        public Interval Tightened()
        {
            if (IsEmpty)
                return Empty;
            var (lo, loOpen, hi, hiOpen) = (Lo, LoOpen, Hi, HiOpen);
            if (lo is { } l)
                (lo, loOpen) = loOpen || l != decimal.Ceiling(l) ? (l == decimal.Ceiling(l) ? l + 1 : decimal.Ceiling(l), false) : (l, false);
            if (hi is { } h)
                (hi, hiOpen) = hiOpen || h != decimal.Floor(h) ? (h == decimal.Floor(h) ? h - 1 : decimal.Floor(h), false) : (h, false);
            return From(lo, loOpen, hi, hiOpen);
        }

        private static (decimal?, bool) Higher((decimal? Value, bool Open) a, (decimal? Value, bool Open) b) =>
            a.Value is null ? b : b.Value is null ? a : a.Value > b.Value ? a : b.Value > a.Value ? b : (a.Value, a.Open || b.Open);

        private static (decimal?, bool) Lower((decimal? Value, bool Open) a, (decimal? Value, bool Open) b) =>
            a.Value is null ? b : b.Value is null ? a : a.Value < b.Value ? a : b.Value < a.Value ? b : (a.Value, a.Open || b.Open);

        public string Describe(string name)
        {
            static string Number(decimal value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (IsPoint)
                return $"{name} is {Number(Lo!.Value)}";
            return (Lo, Hi) switch
            {
                ({ } lo, { } hi) => $"{name} is from {Number(lo)}{(LoOpen ? " (not included)" : "")} to {Number(hi)}{(HiOpen ? " (not included)" : "")}",
                ({ } lo, null) => $"{name} {(LoOpen ? ">" : ">=")} {Number(lo)}",
                (null, { } hi) => $"{name} {(HiOpen ? "<" : "<=")} {Number(hi)}",
                _ => $"{name} is any number",
            };
        }
    }
}
