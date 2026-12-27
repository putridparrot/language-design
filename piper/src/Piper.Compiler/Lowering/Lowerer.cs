using System.Collections.Immutable;
using Piper.Binding;

namespace Piper.Lowering;

/// <summary>
/// Rewrites the bound tree into a form that maps directly onto C#. Piper's blocks and ifs are
/// expressions, C#'s are not, so a value-producing <c>if</c> or block becomes either a ternary
/// (when its branches are plain expressions) or statements that store into a temporary / return.
///
/// Statements hoisted out of an expression run before it, so to preserve left-to-right evaluation
/// any operand evaluated earlier is spilled into a temporary first, and the right side of
/// <c>&amp;&amp;</c>/<c>||</c> stays conditional.
/// </summary>
public sealed class Lowerer
{
    /// <summary>While lowering a <c>?.</c> chain, its receiver variable stands for <c>target.Value</c>.</summary>
    private readonly Dictionary<VariableSymbol, BoundExpression> _substitutions = [];

    private Lowerer()
    {
    }

    /// <summary>Where calls to .NET's clock, delays, background work and randomness go instead (see <see cref="Piper.Runtime.PiperRouting"/>).</summary>
    private static readonly TypeSymbol Routing = ClrTypeSymbol.For(typeof(Piper.Runtime.PiperRouting));

    public static BoundProgram Lower(BoundProgram program)
    {
        var lowerer = new Lowerer();
        ImmutableArray<BoundFunction> LowerAll(ImmutableArray<BoundFunction> functions) =>
            [.. functions.Select(f => new BoundFunction(f.Symbol, lowerer.LowerFunction(f), f.IsExpressionBodied))];
        foreach (var @class in program.Types.OfType<ClassSymbol>())
        {
            foreach (var field in @class.StaticFields.Concat(@class.Fields).Where(f => f.Initializer is not null))
                field.Initializer = lowerer.LowerInitializer(field.Initializer!);
            @class.BaseArguments = [.. @class.BaseArguments.Select(lowerer.LowerInitializer)];
            @class.Invariants = lowerer.LowerInvariants(@class.Invariants);
            @class.Constructors = [.. @class.Constructors.Select(c => c with { ThisArguments = [.. c.ThisArguments.Select(lowerer.LowerInitializer)] })];
        }
        // What they say of the type's JSON is read from them as written, before they're lowered.
        foreach (var record in program.Types.OfType<RecordSymbol>().Where(r => !r.Invariants.IsEmpty))
        {
            record.ContractSchema = ContractSchemas.Write(record.Fields, record.InvariantFields, record.Invariants);
            record.Invariants = lowerer.LowerInvariants(record.Invariants);
        }
        foreach (var variant in program.Types.OfType<EnumSymbol>().SelectMany(e => e.Variants).Where(v => !v.Invariants.IsEmpty))
        {
            variant.ContractSchema = ContractSchemas.Write(variant.Fields, variant.InvariantFields, variant.Invariants);
            variant.Invariants = lowerer.LowerInvariants(variant.Invariants);
        }
        return new BoundProgram(program.Files, program.FileNamespaces, program.Types, program.BuiltinTypes, LowerAll(program.Functions), LowerAll(program.Methods), program.Main)
        {
            Tests = [.. program.Tests.Select(t => t with { Function = LowerAll([t.Function])[0], Generators = LowerAll(t.Generators) })],
            ExternalConformances = program.ExternalConformances,
            Constants = program.Constants,
        };
    }

    private BoundBlockStatement LowerFunction(BoundFunction function) =>
        LowerBody((BoundBlockExpression)function.Body, function.Symbol.BodyReturnType);

    /// <summary>
    /// A class field's initializer, or a base constructor argument: an expression C# runs in the constructor. One that
    /// lowers to statements (a `match` with blocks, say) runs them in a lambda called on the spot.
    /// </summary>
    /// <summary>A record's or class's invariants, checked in an initializer, so lowered as one.</summary>
    private ImmutableArray<BoundContract> LowerInvariants(ImmutableArray<BoundContract> invariants) =>
        [.. invariants.Select(contract => contract with
        {
            Condition = LowerInitializer(contract.Condition),
            Message = contract.Message is { } message ? LowerInitializer(message) : null,
        })];

    private BoundExpression LowerInitializer(BoundExpression value)
    {
        var prelude = new List<BoundStatement>();
        var lowered = LowerForValue(value, prelude);
        if (prelude.Count == 0 && lowered is not BoundThrowExpression)
            return lowered;
        var delegateType = ClrTypeSymbol.For(typeof(Func<>)).Construct([value.Type]);
        var lambda = new BoundLambdaExpression([], new BoundBlockExpression([], value, value.Type), value.Type, value.Type, isExpressionBodied: false, delegateType);
        return new BoundDelegateInvocationExpression(LowerForValue(lambda, prelude), [], value.Type);
    }

    /// <summary>A function or lambda body: Unit ones run for effect, others return their value.</summary>
    private BoundBlockStatement LowerBody(BoundBlockExpression body, TypeSymbol returnType)
    {
        var output = new List<BoundStatement>();
        if (returnType == TypeSymbol.Unit)
        {
            foreach (var statement in body.Statements)
                LowerStatement(statement, output);
            if (body.Trailing is not null)
                LowerForEffect(body.Trailing, output);
        }
        else
        {
            // The body's statements are the method's own, so a `using let` in them lasts until the method ends.
            foreach (var statement in body.Statements)
                LowerStatement(statement, output);
            if (body.Trailing is not null)
                LowerInto(body.Trailing, value => new BoundReturnStatement(value), output);
        }
        return new BoundBlockStatement([.. output]);
    }

    // Statements

    // Each entry point gives the statements it adds the span of the node they came from, for `#line` directives.

    private void LowerStatement(BoundStatement statement, List<BoundStatement> output)
    {
        int start = output.Count;
        LowerStatementCore(statement, output);
        Stamp(output, start, statement);
    }

    private void LowerForEffect(BoundExpression expression, List<BoundStatement> output)
    {
        int start = output.Count;
        LowerForEffectCore(expression, output);
        Stamp(output, start, expression);
    }

    private void LowerInto(BoundExpression expression, Func<BoundExpression, BoundStatement> sink, List<BoundStatement> output)
    {
        int start = output.Count;
        LowerIntoCore(expression, sink, output);
        Stamp(output, start, expression);
    }

    private BoundExpression LowerForValue(BoundExpression expression, List<BoundStatement> prelude)
    {
        int start = prelude.Count;
        var lowered = LowerForValueCore(expression, prelude);
        Stamp(prelude, start, expression);
        return lowered;
    }

    private static void Stamp(List<BoundStatement> statements, int start, BoundNode source)
    {
        if (source.SourceSpan is not { } span)
            return;
        for (int i = start; i < statements.Count; i++)
            statements[i].SourceSpan ??= span;
    }

    private void LowerStatementCore(BoundStatement statement, List<BoundStatement> output)
    {
        switch (statement)
        {
            case BoundLetElseStatement letElse:
                LowerLetElse(letElse, output);
                break;

            // `using let r = …;`: C# needs the initializer in the declaration itself.
            case BoundVariableDeclaration { IsUsing: true, Initializer: { } resource } declaration:
                output.Add(new BoundVariableDeclaration(declaration.Variable, LowerForValue(resource, output), isUsing: true)
                {
                    IsAwait = declaration.IsAwait,
                });
                break;

            case BoundYieldStatement { Value: { } value }:
                output.Add(new BoundYieldStatement(LowerForValue(value, output)));
                break;

            case BoundYieldStatement:
                output.Add(statement);
                break;

            case BoundLocalFunctionStatement local:
                output.Add(new BoundLocalFunctionStatement(
                    new BoundFunction(local.Function.Symbol, LowerFunction(local.Function), local.Function.IsExpressionBodied)));
                break;

            case BoundLockStatement @lock:
                output.Add(new BoundLockStatement(LowerForValue(@lock.Target, output), LowerToStatement(@lock.Body)));
                break;

            case BoundUsingStatement usingStatement:
            {
                var resource = LowerForValue(usingStatement.Resource, output);
                output.Add(new BoundUsingStatement(usingStatement.Variable, resource, LowerToStatement(usingStatement.Body))
                {
                    IsAwait = usingStatement.IsAwait,
                });
                break;
            }

            case BoundVariableDeclaration { Initializer: { } initializer } declaration:
                if (initializer is BoundIfExpression or BoundBlockExpression or BoundMatchExpression && !TryLowerPure(initializer, out _))
                {
                    // `let x = if c { ...; a } else { b };` → `T x; if (c) { ...; x = a; } else { x = b; }`
                    output.Add(new BoundVariableDeclaration(declaration.Variable, null));
                    LowerInto(initializer, value => Assign(declaration.Variable, value), output);
                }
                else
                {
                    var value = LowerForValue(initializer, output);
                    // `let x: int = { throw E() };`: C# has no throw expression there. Later code may name x (though
                    // it's never reached), so declare it, then throw.
                    output.Add(new BoundVariableDeclaration(declaration.Variable, value is BoundThrowExpression ? null : value));
                    if (value is BoundThrowExpression thrown)
                        output.Add(new BoundThrowStatement(thrown.Exception));
                }
                break;

            case BoundExpressionStatement expressionStatement:
                LowerForEffect(expressionStatement.Expression, output);
                break;

            case BoundReturnStatement { Value: { } value }:
                LowerInto(value, v => new BoundReturnStatement(v), output);
                break;

            case BoundWhileStatement loop:
                LowerWhile(loop, output);
                break;

            case BoundForEachStatement loop:
            {
                var collection = LowerForValue(loop.Collection, output);
                output.Add(new BoundForEachStatement(loop.Variable, collection, LowerToStatement(loop.Body), loop.Deconstruction)
                {
                    IsAwait = loop.IsAwait,
                });
                break;
            }

            case BoundTryCatchStatement attempt:
                output.Add(new BoundTryCatchStatement(
                    LowerToStatement(attempt.Body),
                    [.. attempt.Catches.Select(c => new BoundCatchClause(c.ExceptionType, c.Variable, LowerToStatement(c.Body)))],
                    attempt.Finally is null ? null : LowerToStatement(attempt.Finally)));
                break;

            case BoundForStatement loop:
                LowerFor(loop, output);
                break;

            case BoundBlockStatement block:
                output.Add(LowerBlockStatement(block.Statements));
                break;

            default:
                output.Add(statement);
                break;
        }
    }

    private void LowerWhile(BoundWhileStatement loop, List<BoundStatement> output)
    {
        if (NeedsBranching(loop.Condition))
        {
            // `while (true) { if (…) { if (…) { body; continue; } } break; }`
            var loopBody = Flatten(LowerToStatement(loop.Body)).ToList();
            if (!EndsInJump(loopBody))
                loopBody.Add(new BoundContinueStatement());
            var iteration = new List<BoundStatement>();
            LowerBranch(loop.Condition, loopBody, iteration);
            iteration.Add(new BoundBreakStatement());
            output.Add(new BoundWhileStatement(new BoundLiteralExpression(true, TypeSymbol.Bool), new BoundBlockStatement([.. iteration])));
            return;
        }

        var conditionPrelude = new List<BoundStatement>();
        var condition = LowerForValue(loop.Condition, conditionPrelude);
        var body = LowerToStatement(loop.Body);

        if (conditionPrelude.Count == 0)
        {
            output.Add(new BoundWhileStatement(condition, body));
            return;
        }

        // The condition needs statements: `while (true) { prelude; if (!cond) break; body }`.
        var inner = new List<BoundStatement>(conditionPrelude)
        {
            new BoundIfStatement(Not(condition), new BoundBreakStatement(), null),
        };
        inner.AddRange(Flatten(body));
        output.Add(new BoundWhileStatement(new BoundLiteralExpression(true, TypeSymbol.Bool), new BoundBlockStatement([.. inner])));
    }

    /// <summary>The upper bound is evaluated once, before the loop (C# would re-evaluate it every iteration).</summary>
    private void LowerFor(BoundForStatement loop, List<BoundStatement> output)
    {
        var bounds = LowerOperands(loop.Step is null ? [loop.Lower, loop.Upper] : [loop.Lower, loop.Upper, loop.Step], output);
        var lower = bounds[0];
        var upper = bounds[1];
        var step = loop.Step is null ? null : bounds[2];

        if (!IsInvariant(upper) || (step is not null && !IsInvariant(step)))
        {
            if (!IsConstant(lower))
                lower = Spill(lower, output);
            if (!IsInvariant(upper))
                upper = Spill(upper, output);
        }
        // The step, evaluated once, after the ends.
        if (step is not null && !IsInvariant(step))
            step = Spill(step, output);

        // The emitter compares the start with the end before the loop, too, when it can't count past the end (and
        // always with a step).
        if ((step is not null || MayEndAtLargest(loop.IsInclusive, upper)) && !IsInvariant(lower))
            lower = Spill(lower, output);

        output.Add(new BoundForStatement(loop.Variable, lower, upper, loop.IsInclusive, LowerToStatement(loop.Body), step));
    }

    /// <summary>
    /// Whether an inclusive range may end at its type's largest value (<c>..int.MaxValue</c>), where C#'s
    /// <c>i &lt;= end; i++</c> would wrap around and never stop. Only an end that's a constant short of it can't.
    /// </summary>
    internal static bool MayEndAtLargest(bool inclusive, BoundExpression upper)
    {
        if (!inclusive)
            return false;
        var value = upper;
        while (value is BoundConversionExpression conversion)
            value = conversion.Expression;
        if (value is not BoundLiteralExpression { Value: { } constant })
            return true;
        return constant switch
        {
            int i => upper.Type == TypeSymbol.Long ? false : i == int.MaxValue,
            long l => l == long.MaxValue,
            char c => c == char.MaxValue,
            _ => true,
        };
    }

    private BoundStatement LowerToStatement(BoundStatement statement)
    {
        var output = new List<BoundStatement>();
        LowerStatement(statement, output);
        return output is [BoundBlockStatement block] ? block : new BoundBlockStatement([.. output]);
    }

    private BoundBlockStatement LowerBlockStatement(IEnumerable<BoundStatement> statements)
    {
        var output = new List<BoundStatement>();
        foreach (var statement in statements)
            LowerStatement(statement, output);
        return new BoundBlockStatement([.. output]);
    }

    // Expressions evaluated only for their side effects

    private void LowerForEffectCore(BoundExpression expression, List<BoundStatement> output)
    {
        switch (expression)
        {
            case BoundIfExpression @if when NeedsBranching(@if.Condition):
                LowerBranchingIf(@if, sink: null, output);
                break;

            case BoundIfExpression @if:
            {
                var condition = LowerForValue(@if.Condition, output);
                var then = BlockForEffect(@if.Then);
                BoundStatement? @else = null;
                if (@if.Else is not null)
                {
                    var elseOutput = new List<BoundStatement>();
                    LowerForEffect(@if.Else, elseOutput);
                    @else = elseOutput is [BoundStatement single and (BoundIfStatement or BoundBlockStatement)]
                        ? single
                        : new BoundBlockStatement([.. elseOutput]);
                }
                output.Add(new BoundIfStatement(condition, then, @else));
                break;
            }

            case BoundBlockExpression block:
                output.Add(BlockForEffect(block));
                break;

            case BoundMatchExpression match:
                LowerMatch(match, sink: null, output);
                break;

            case BoundThrowExpression thrown:
                output.Add(new BoundThrowStatement(LowerForValue(thrown.Exception, output)));
                break;

            case BoundConditionalAccessExpression { Type: var type } access when type == TypeSymbol.Unit:
            {
                // `user?.greet();` → `if (user.IsSome) { user.Value.greet(); }`
                var target = LowerOptionalOperand(access.Target, output);
                var body = new List<BoundStatement>();
                WithReceiver(access, target, () => LowerForEffect(access.WhenNotNull, body));
                output.Add(new BoundIfStatement(HasValue(target), new BoundBlockStatement([.. body]), null));
                break;
            }

            case BoundConversionExpression conversion:
                LowerForEffect(conversion.Expression, output);
                break;

            case BoundLiteralExpression or BoundVariableExpression or BoundTypeOfExpression:
                break;

            default:
                output.Add(new BoundExpressionStatement(LowerForValue(expression, output)));
                break;
        }
    }

    private BoundBlockStatement BlockForEffect(BoundBlockExpression block)
    {
        var output = new List<BoundStatement>();
        foreach (var statement in block.Statements)
            LowerStatement(statement, output);
        if (block.Trailing is not null)
            LowerForEffect(block.Trailing, output);
        return new BoundBlockStatement([.. output]);
    }

    // Expressions whose value is consumed by a statement (assignment to a variable, or return)

    private void LowerIntoCore(BoundExpression expression, Func<BoundExpression, BoundStatement> sink, List<BoundStatement> output)
    {
        switch (expression)
        {
            case BoundIfExpression { Else: not null } @if when NeedsBranching(@if.Condition):
                LowerBranchingIf(@if, sink, output);
                break;

            case BoundIfExpression { Else: not null } @if when !TryLowerPure(@if, out _):
                output.Add(IfInto(LowerForValue(@if.Condition, output), @if, sink));
                break;

            // A block whose `using let` must be disposed when it ends stays a block: `T result; { …; result = value; }`.
            case BoundBlockExpression block when block.Statements.Any(s => s is BoundVariableDeclaration { IsUsing: true }):
            {
                VariableSymbol? result = block.Trailing is { Type.IsValueType: true } trailing ? NewTemp(trailing.Type) : null;
                if (result is not null)
                    output.Add(new BoundVariableDeclaration(result, null));
                var inner = new List<BoundStatement>();
                foreach (var statement in block.Statements)
                    LowerStatement(statement, inner);
                if (block.Trailing is not null)
                {
                    if (result is null)
                        LowerForEffect(block.Trailing, inner);
                    else
                        LowerInto(block.Trailing, value => Assign(result, value), inner);
                }
                output.Add(new BoundBlockStatement([.. inner]));
                if (result is not null)
                    output.Add(sink(new BoundVariableExpression(result)));
                break;
            }

            case BoundBlockExpression block:
                foreach (var statement in block.Statements)
                    LowerStatement(statement, output);
                // A block without a trailing value here has type Never: every path already returned or jumped.
                if (block.Trailing is not null)
                    LowerInto(block.Trailing, sink, output);
                break;

            case BoundMatchExpression match:
                LowerMatch(match, sink, output);
                break;

            // A throw never produces the value the sink wants.
            case BoundThrowExpression @throw:
                output.Add(new BoundThrowStatement(LowerForValue(@throw.Exception, output)));
                break;

            case BoundConversionExpression { Expression: BoundIfExpression or BoundBlockExpression or BoundMatchExpression } conversion:
                LowerInto(conversion.Expression, value => sink(Widen(value, conversion.Type)), output);
                break;

            default:
                output.Add(sink(LowerForValue(expression, output)));
                break;
        }
    }

    // Expressions whose value is used inside another expression

    /// <summary>
    /// Returns an expression with no blocks or ifs in it; statements that must run first are appended to <paramref name="prelude"/>.
    /// </summary>
    private BoundExpression LowerForValueCore(BoundExpression expression, List<BoundStatement> prelude)
    {
        switch (expression)
        {
            case BoundVariableExpression variable when _substitutions.TryGetValue(variable.Variable, out var substitute):
                return substitute;

            case BoundLiteralExpression or BoundVariableExpression or BoundErrorExpression or BoundOptionalMemberExpression or BoundTypeOfExpression:
                return expression;

            case BoundConversionExpression conversion:
                return Widen(LowerForValue(conversion.Expression, prelude), conversion.Type);

            case BoundIsPatternExpression test:
                return new BoundIsPatternExpression(LowerForValue(test.Expression, prelude), test.Pattern);

            case BoundNullCoalescingExpression coalescing:
                return LowerNullCoalescing(coalescing, prelude);

            case BoundConditionalAccessExpression access:
                return LowerConditionalAccess(access, prelude);

            case BoundTryExpression attempt:
                return LowerTry(attempt, prelude);

            case BoundUnaryExpression unary:
                return new BoundUnaryExpression(unary.Operator, LowerForValue(unary.Operand, prelude), unary.Type);

            case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalAnd or BoundBinaryOperatorKind.LogicalOr } logical:
                return LowerShortCircuit(logical, prelude);

            // `p == None` in an expression tree, of a row that may be missing: `p == null`, which a provider can read.
            case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals } test
                when _inExpressionTree && NullOrValue(test) is { } reference:
            {
                BoundExpression there = new BoundNotNullExpression(LowerForValue(reference, prelude));
                return test.Operator == BoundBinaryOperatorKind.NotEquals ? there : Not(there);
            }

            case BoundBinaryExpression binary:
            {
                var operands = LowerOperands([binary.Left, binary.Right], prelude);
                return new BoundBinaryExpression(operands[0], binary.Operator, operands[1], binary.Type);
            }

            case BoundCallExpression call:
                return new BoundCallExpression(call.Function, call.TypeArguments, LowerOperands(call.Arguments, prelude), call.Type)
                {
                    ArgumentNames = call.ArgumentNames,
                };

            case BoundMethodCallExpression { Receiver: { } receiver } call:
            {
                // The receiver is evaluated before the arguments.
                var operands = LowerOperands([receiver, .. call.Arguments], prelude);
                return new BoundMethodCallExpression(
                    operands[0], call.ReceiverType, call.Method, call.TypeArguments, operands[1..], call.Type)
                {
                    TraitType = call.TraitType,
                    ArgumentNames = call.ArgumentNames,
                };
            }

            case BoundMethodCallExpression call:
                return new BoundMethodCallExpression(
                    null, call.ReceiverType, call.Method, call.TypeArguments, LowerOperands(call.Arguments, prelude), call.Type)
                {
                    TraitType = call.TraitType,
                    ArgumentNames = call.ArgumentNames,
                };

            case BoundClrInvocationExpression { Receiver: { } receiver } invocation:
            {
                var operands = LowerOperands([receiver, .. invocation.Arguments], prelude);
                return new BoundClrInvocationExpression(
                    operands[0], invocation.ContainerType, invocation.Member, operands[1..], invocation.Type, invocation.TypeArguments)
                {
                    ArgumentNames = invocation.ArgumentNames,
                    LogLevel = invocation.LogLevel,
                };
            }

            case BoundClrInvocationExpression invocation:
            {
                // DateTime.Now, Task.Delay, Task.Run, Random(), Guid.NewGuid…: through the runtime, so a simulation can
                // run them (Piper.Runtime's PiperRouting, with the same parameters and result).
                var (container, member) = Piper.Runtime.PiperRouting.For(invocation.Member) is System.Reflection.MethodBase routed
                    ? (Routing, routed) : (invocation.ContainerType, invocation.Member);
                return new BoundClrInvocationExpression(
                    null, container, member, LowerOperands(invocation.Arguments, prelude), invocation.Type,
                    invocation.TypeArguments)
                {
                    ArgumentNames = invocation.ArgumentNames,
                    LogLevel = invocation.LogLevel,
                };
            }

            case BoundLambdaExpression lambda:
            {
                bool wasInTree = _inExpressionTree;
                _inExpressionTree |= lambda.Type is ClrTypeSymbol { TypeArguments: [_] } type && type.Type == typeof(System.Linq.Expressions.Expression<>);
                // `(i, p) => p?.name`, given a p that may be null: it's `(Issue i, Person p) => …` in C#, with Piper's p made from that one.
                var parameters = lambda.Parameters;
                foreach (var optional in lambda.MayBeNull)
                {
                    var given = new VariableSymbol(optional.Name, optional.Type.TypeArguments[0], isMutable: false, VariableKind.Parameter);
                    parameters = parameters.Replace(optional, given);
                    _substitutions[optional] = new BoundNullableBoundaryExpression(new BoundVariableExpression(given), NullableBoundaryKind.FromNullableReference, optional.Type);
                }
                var body = LowerBody((BoundBlockExpression)lambda.Body, lambda.ReturnType);
                _inExpressionTree = wasInTree;
                return new BoundLambdaExpression(
                    parameters, body, lambda.ReturnType, lambda.BodyType, lambda.IsExpressionBodied, lambda.Type)
                {
                    IsAsync = lambda.IsAsync,
                    OptionsMayBeLeftOut = lambda.OptionsMayBeLeftOut,
                };
            }

            case BoundAwaitExpression await:
                return new BoundAwaitExpression(LowerForValue(await.Operand, prelude), await.Type);

            case BoundFunctionReferenceExpression or BoundOutArgument:
                return expression;

            // Only reached where C# allows a throw expression: a ?: branch or the right of ??.
            case BoundThrowExpression @throw:
                return new BoundThrowExpression(LowerForValue(@throw.Exception, prelude));

            case BoundDelegateInvocationExpression invocation:
            {
                var operands = LowerOperands([invocation.Target, .. invocation.Arguments], prelude);
                return new BoundDelegateInvocationExpression(operands[0], operands[1..], invocation.Type);
            }

            case BoundIndexExpression index:
            {
                var operands = LowerOperands([index.Target, .. index.Arguments], prelude);
                return new BoundIndexExpression(operands[0], index.Indexer, operands[1..], index.Type) { PiperIndexer = index.PiperIndexer };
            }

            case BoundIndexFromEnd fromEnd:
                return new BoundIndexFromEnd(LowerForValue(fromEnd.Offset, prelude));

            case BoundEventSubscription subscription:
            {
                var operands = LowerOperands([subscription.Receiver, subscription.Handler], prelude);
                return new BoundEventSubscription(operands[0], subscription.Event, subscription.Add, operands[1]);
            }

            case BoundEventRaise raise:
            {
                var operands = LowerOperands([raise.Receiver, .. raise.Arguments], prelude);
                return new BoundEventRaise(operands[0], raise.Event, operands[1..]);
            }

            case BoundSliceRange slice:
            {
                // The start is evaluated before the end, as written.
                var operands = LowerOperands([.. new[] { slice.Start, slice.End }.OfType<BoundExpression>()], prelude);
                return new BoundSliceRange(slice.Start is null ? null : operands[0], slice.End is null ? null : operands[^1]);
            }

            case BoundCollectionExpression collection:
            {
                // Lower a spread's source in place, keeping it a spread.
                var operands = LowerOperands([.. collection.Elements.Select(e => e is BoundSpreadElement s ? s.Source : e)], prelude);
                return new BoundCollectionExpression(
                    [.. operands.Select((e, i) => collection.Elements[i] is BoundSpreadElement ? new BoundSpreadElement(e) : e)],
                    collection.Type);
            }

            case BoundDictionaryExpression dictionary:
            {
                // Each entry's key, then its value, and each spread's source, in the order written.
                var parts = dictionary.Elements.SelectMany(e => e switch
                {
                    BoundDictionaryEntry entry => new[] { entry.Key, entry.Value },
                    BoundSpreadElement spread => [spread.Source],
                    _ => [e],
                }).ToImmutableArray();
                var operands = LowerOperands(parts, prelude);
                int next = 0;
                var elements = dictionary.Elements.Select(e => e switch
                {
                    BoundDictionaryEntry => new BoundDictionaryEntry(operands[next++], operands[next++]),
                    BoundSpreadElement => new BoundSpreadElement(operands[next++]),
                    _ => operands[next++],
                }).ToImmutableArray();
                return new BoundDictionaryExpression(elements, dictionary.KeyType, dictionary.ValueType, dictionary.Type);
            }

            case BoundObjectInitializerExpression initializer:
            {
                // The constructor's arguments, then the values, in order. If a value needs statements first, the
                // arguments are spilled before them, so only the constructor's own work moves after the values (C#
                // can't set an `init` property later, so the object can't be made first).
                var (arguments, rebuild) = initializer.Creation switch
                {
                    BoundObjectCreationExpression creation => (creation.Arguments, (Func<ImmutableArray<BoundExpression>, BoundExpression>)(lowered =>
                        new BoundObjectCreationExpression(creation.Class, lowered, creation.Type) { ArgumentNames = creation.ArgumentNames })),
                    BoundClrInvocationExpression construction => (construction.Arguments, lowered =>
                        new BoundClrInvocationExpression(null, construction.ContainerType, construction.Member, lowered, construction.Type, construction.TypeArguments)
                        {
                            ArgumentNames = construction.ArgumentNames,
                        }),
                    _ => throw new InvalidOperationException($"Unexpected initialized {initializer.Creation.GetType().Name}"),
                };
                // Values set or added in place (`Font: { Size: 12 }`) are lowered with the others, in the order written.
                var values = new List<BoundExpression>();
                CollectValues(initializer.Members, values);
                var operands = LowerOperands([.. arguments, .. values], prelude);
                int next = arguments.Length;
                return new BoundObjectInitializerExpression(rebuild(operands[..arguments.Length]), RebuildValues(initializer.Members, operands, ref next));
            }

            case BoundArrayCreationExpression creation:
                return new BoundArrayCreationExpression(LowerOperands(creation.Sizes, prelude), creation.Type);

            case BoundRecordSpreadExpression spread when spread.Type.OriginalDefinition is RecordSymbol { Invariants.IsEmpty: false } record:
            {
                // C#'s `with` skips the constructor, where invariants are checked, so a copy of such a record is
                // constructed: `{ ...p, value: 5 }` is `Percentage(5)`, its other fields read from p (evaluated first).
                var operands = LowerOperands([spread.Source, .. spread.Updates.Select(u => u.Value)], prelude);
                var source = operands[0] is BoundVariableExpression ? operands[0] : Spill(operands[0], prelude);
                var arguments = record.Fields.Select(field =>
                    spread.Updates.Select((u, i) => (u.Field, Index: i)).FirstOrDefault(u => u.Field == field) is { Field: not null } update
                        ? operands[update.Index + 1]
                        : new BoundFieldAccessExpression(source, field, TypeSubstitution.FieldType(field, spread.Type)));
                return new BoundRecordCreationExpression(record, [.. arguments], spread.Type);
            }

            case BoundRecordSpreadExpression spread:
            {
                // The record first, then the new values, in order (as C#'s `with` evaluates them).
                var operands = LowerOperands([spread.Source, .. spread.Updates.Select(u => u.Value)], prelude);
                return new BoundRecordSpreadExpression(operands[0], [.. spread.Updates.Select((u, i) => (u.Field, operands[i + 1]))]);
            }

            case BoundCastExpression cast:
                return new BoundCastExpression(cast.Type, LowerForValue(cast.Operand, prelude));

            case BoundTupleExpression tuple:
                return new BoundTupleExpression(LowerOperands(tuple.Elements, prelude), (TupleTypeSymbol)tuple.Type);

            case BoundTupleElementExpression element:
                return new BoundTupleElementExpression(LowerForValue(element.Tuple, prelude), element.Index, element.Type);

            case BoundDeconstructionExpression deconstruction:
                return new BoundDeconstructionExpression(
                    deconstruction.Designation, LowerForValue(deconstruction.Value, prelude), deconstruction.Declares);

            // The variable or array element itself is passed, so only an element's array and index are evaluated.
            case BoundRefArgument reference:
                return new BoundRefArgument(reference.Target is BoundVariableExpression ? reference.Target : LowerForValue(reference.Target, prelude));

            case BoundClrAssignmentExpression assignment:
            {
                // The target's receiver and indices are evaluated before the value.
                var target = assignment.Target;
                ImmutableArray<BoundExpression> targetOperands = target switch
                {
                    BoundIndexExpression index => [index.Target, .. index.Arguments],
                    BoundClrMemberExpression { Receiver: { } receiver } => [receiver],
                    _ => [],
                };
                var operands = LowerOperands([.. targetOperands, assignment.Value], prelude);
                BoundExpression loweredTarget = target switch
                {
                    BoundIndexExpression index => new BoundIndexExpression(operands[0], index.Indexer, operands[1..^1], index.Type) { PiperIndexer = index.PiperIndexer },
                    BoundClrMemberExpression { Receiver: not null } member =>
                        new BoundClrMemberExpression(operands[0], member.ContainerType, member.Member, member.Type),
                    _ => target,
                };
                return new BoundClrAssignmentExpression(loweredTarget, assignment.CompoundOperator, operands[^1]);
            }

            case BoundClrMemberExpression { Receiver: null } member when Piper.Runtime.PiperRouting.For(member.Member) is { } routed:
                return new BoundClrMemberExpression(null, Routing, routed, member.Type);

            case BoundClrMemberExpression member:
                return new BoundClrMemberExpression(
                    member.Receiver is null ? null : LowerForValue(member.Receiver, prelude), member.ContainerType, member.Member, member.Type);

            case BoundNullableBoundaryExpression boundary:
                return new BoundNullableBoundaryExpression(LowerForValue(boundary.Operand, prelude), boundary.Kind, boundary.Type);

            case BoundRecordCreationExpression creation:
                return new BoundRecordCreationExpression(creation.Record, LowerOperands(creation.Arguments, prelude), creation.Type)
                {
                    ArgumentNames = creation.ArgumentNames,
                };

            case BoundObjectCreationExpression creation:
                return new BoundObjectCreationExpression(creation.Class, LowerOperands(creation.Arguments, prelude), creation.Type)
                {
                    ArgumentNames = creation.ArgumentNames,
                };

            case BoundFieldAssignmentExpression assignment:
            {
                var operands = LowerOperands([assignment.Target, assignment.Value], prelude);
                return new BoundFieldAssignmentExpression(operands[0], assignment.Field, assignment.CompoundOperator, operands[1]);
            }

            case BoundVariantCreationExpression creation:
                return new BoundVariantCreationExpression(creation.Variant, LowerOperands(creation.Arguments, prelude), creation.Type) { ArgumentNames = creation.ArgumentNames };

            case BoundMatchExpression match:
            {
                var temp = NewTemp(match.Type);
                prelude.Add(new BoundVariableDeclaration(temp, null));
                LowerMatch(match, value => Assign(temp, value), prelude);
                return new BoundVariableExpression(temp);
            }

            case BoundFieldAccessExpression access:
                return new BoundFieldAccessExpression(LowerForValue(access.Target, prelude), access.Field, access.Type);

            case BoundInterpolatedStringExpression interpolated:
            {
                // A formatted hole's value is lowered like any other, then given its alignment and format again.
                var values = LowerOperands([.. interpolated.Parts.Select(p => p is BoundFormattedExpression f ? f.Value : p)], prelude);
                return new BoundInterpolatedStringExpression([.. values.Select((value, i) => interpolated.Parts[i] is BoundFormattedExpression f
                    ? new BoundFormattedExpression(value, f.Alignment, f.Format)
                    : value)]);
            }

            case BoundAssignmentExpression assignment:
                return LowerAssignment(assignment, prelude);

            case BoundIfExpression @if:
                return LowerIfForValue(@if, prelude);

            case BoundBlockExpression block:
                foreach (var statement in block.Statements)
                    LowerStatement(statement, prelude);
                // Only reachable for blocks of type Never, whose value is never observed.
                return block.Trailing is null ? new BoundErrorExpression() : LowerForValue(block.Trailing, prelude);

            default:
                throw new InvalidOperationException($"Unexpected expression {expression.GetType().Name}");
        }
    }

    private BoundExpression LowerIfForValue(BoundIfExpression @if, List<BoundStatement> prelude)
    {
        if (NeedsBranching(@if.Condition))
        {
            var result = NewTemp(@if.Type);
            prelude.Add(new BoundVariableDeclaration(result, null));
            LowerBranchingIf(@if, value => Assign(result, value), prelude);
            return new BoundVariableExpression(result);
        }

        var condition = LowerForValue(@if.Condition, prelude);
        if (@if.Else is not null &&
            TryLowerPure(@if.Then, out var whenTrue) &&
            TryLowerPure(@if.Else, out var whenFalse))
        {
            return new BoundConditionalExpression(condition, whenTrue, whenFalse, @if.Type);
        }

        var temp = NewTemp(@if.Type);
        prelude.Add(new BoundVariableDeclaration(temp, null));
        prelude.Add(IfInto(condition, @if, value => Assign(temp, value)));
        return new BoundVariableExpression(temp);
    }

    /// <summary>Builds <c>if (condition) { ...; sink(a) } else { ...; sink(b) }</c> from an already-lowered condition.</summary>
    private BoundIfStatement IfInto(BoundExpression condition, BoundIfExpression @if, Func<BoundExpression, BoundStatement> sink)
    {
        var then = new List<BoundStatement>();
        LowerInto(@if.Then, sink, then);
        var @else = new List<BoundStatement>();
        LowerInto(@if.Else!, sink, @else);
        return new BoundIfStatement(
            condition,
            new BoundBlockStatement([.. then]),
            @else is [BoundIfStatement elseIf] ? elseIf : new BoundBlockStatement([.. @else]));
    }

    /// <summary>
    /// A condition that can't be a C# condition as it is: one that binds pattern variables and then needs statements
    /// (<c>if x is Some(v) &amp;&amp; f(v)? > 0</c>), which lowered to a value would store the binding test in a temporary
    /// first, so C# would no longer know the variables are assigned; or one with a <c>|</c> pattern that binds. It
    /// becomes branches instead (<see cref="LowerBranch"/>).
    /// </summary>
    private bool NeedsBranching(BoundExpression condition) =>
        (BindsVariables(condition) && !TryLowerPure(condition, out _)) || HasBindingAlternatives(condition);

    /// <summary>A condition <see cref="LowerBranch"/> can test with a single C# if.</summary>
    private bool IsSimpleCondition(BoundExpression condition) => TryLowerPure(condition, out _) && !HasBindingAlternatives(condition);

    private static bool BindsVariables(BoundExpression condition) => condition switch
    {
        BoundIsPatternExpression test => test.Pattern.HasBindings,
        BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalAnd } and => BindsVariables(and.Left) || BindsVariables(and.Right),
        _ => false,
    };

    /// <summary>An <c>is</c> test (in a <c>&amp;&amp;</c> chain) whose <c>|</c> alternatives bind variables, which C# can't express.</summary>
    private static bool HasBindingAlternatives(BoundExpression condition) => condition switch
    {
        BoundIsPatternExpression test => Alternatives(test.Pattern).Skip(1).Any(),
        BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalAnd } and => HasBindingAlternatives(and.Left) || HasBindingAlternatives(and.Right),
        _ => false,
    };

    /// <summary>
    /// Adds code that runs <paramref name="onTrue"/> when <paramref name="condition"/> holds and otherwise falls
    /// through. <c>a &amp;&amp; b</c> becomes <c>if (a) { if (b) { onTrue } }</c> when b needs statements, so they run only
    /// once a is true, inside the if that declares a's pattern variables.
    /// </summary>
    private void LowerBranch(BoundExpression condition, List<BoundStatement> onTrue, List<BoundStatement> output)
    {
        if (IsSimpleCondition(condition))
        {
            output.Add(new BoundIfStatement(LowerForValue(condition, output), new BoundBlockStatement([.. onTrue]), null));
        }
        else if (condition is BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalAnd } and)
        {
            var inner = new List<BoundStatement>();
            LowerBranch(and.Right, onTrue, inner);
            LowerBranch(and.Left, inner, output);
        }
        else if (condition is BoundIsPatternExpression test && HasBindingAlternatives(test))
        {
            LowerAlternativesBranch(test, onTrue, output);
        }
        else
        {
            output.Add(new BoundIfStatement(LowerForValue(condition, output), new BoundBlockStatement([.. onTrue]), null));
        }
    }

    /// <summary>
    /// <c>value is A(x) | B(x)</c>: x is declared first, and each alternative binds its own copy and jumps to the code
    /// that runs on a match, which C# then knows x is assigned in:
    /// <c>T x; if (value is A(var x1)) { x = x1; goto matched; } if (value is B(var x2)) { … } goto skip; matched: ; onTrue skip: ;</c>
    /// </summary>
    private void LowerAlternativesBranch(BoundIsPatternExpression test, List<BoundStatement> onTrue, List<BoundStatement> output)
    {
        int start = output.Count;
        var value = LowerForValue(test.Expression, output);
        if (value is not BoundVariableExpression)
            value = Spill(value, output);

        var matched = new BoundLabel("matched");
        var skip = new BoundLabel("skip");
        var variables = new List<VariableSymbol>();
        foreach (var alternative in Alternatives(test.Pattern))
        {
            var copies = new Dictionary<VariableSymbol, VariableSymbol>();
            var renamed = RenameBindings(alternative, copies);
            var body = new List<BoundStatement>();
            foreach (var (variable, copy) in copies)
            {
                if (!variables.Contains(variable))
                {
                    variables.Add(variable);
                    output.Insert(start + variables.Count - 1, new BoundVariableDeclaration(variable, null));
                }
                body.Add(Assign(variable, new BoundVariableExpression(copy)));
            }
            body.Add(new BoundGotoStatement(matched));
            output.Add(new BoundIfStatement(new BoundIsPatternExpression(value, renamed), new BoundBlockStatement([.. body]), null));
        }
        output.Add(new BoundGotoStatement(skip));
        output.Add(new BoundLabelStatement(matched));
        output.AddRange(onTrue);
        output.Add(new BoundLabelStatement(skip));
    }

    /// <summary>
    /// `let P(x) = value else { … };`: x is declared first, and each alternative of the pattern binds its own copy and
    /// jumps past the else block, which C# then knows x is assigned after:
    /// <c>T x; if (value is P(var x1)) { x = x1; goto matched; } { else block } matched: ;</c>
    /// </summary>
    private void LowerLetElse(BoundLetElseStatement letElse, List<BoundStatement> output)
    {
        var value = LowerForValue(letElse.Initializer, output);
        if (value is not BoundVariableExpression)
            value = Spill(value, output);

        var matched = new BoundLabel("matched");
        var declared = new HashSet<VariableSymbol>();
        foreach (var alternative in Alternatives(letElse.Pattern))
        {
            var copies = new Dictionary<VariableSymbol, VariableSymbol>();
            var renamed = RenameBindings(alternative, copies);
            var body = new List<BoundStatement>();
            foreach (var (variable, copy) in copies)
            {
                if (declared.Add(variable))
                    output.Add(new BoundVariableDeclaration(variable, null));
                body.Add(Assign(variable, new BoundVariableExpression(copy)));
            }
            body.Add(new BoundGotoStatement(matched));
            output.Add(new BoundIfStatement(new BoundIsPatternExpression(value, renamed), new BoundBlockStatement([.. body]), null));
        }
        // Without an else the pattern can't fail, so the end of the tests is never reached.
        output.Add(letElse.Else is { } @else ? LowerToStatement(new BoundExpressionStatement(@else)) : new BoundUnreachableStatement());
        output.Add(new BoundLabelStatement(matched));
    }

    /// <summary>The pattern with each variable it binds replaced by a fresh one, recorded in <paramref name="copies"/>.</summary>
    private static BoundPattern RenameBindings(BoundPattern pattern, Dictionary<VariableSymbol, VariableSymbol> copies) => pattern switch
    {
        BoundBindingPattern binding => new BoundBindingPattern(copies.TryGetValue(binding.Variable, out var copy)
            ? copy
            : copies[binding.Variable] = new VariableSymbol(binding.Variable.Name, binding.Variable.Type, isMutable: false, VariableKind.PatternVariable)),
        BoundTypePattern { Variable: { } variable } typed => new BoundTypePattern(typed.TestedType, copies.TryGetValue(variable, out var copy)
            ? copy
            : copies[variable] = new VariableSymbol(variable.Name, variable.Type, isMutable: false, VariableKind.PatternVariable), typed.AlwaysMatches, typed.Type),
        BoundConstructorPattern constructor => new BoundConstructorPattern(
            constructor.Constructor, [.. constructor.Arguments.Select(a => RenameBindings(a, copies))], constructor.Type),
        BoundTuplePattern tuple => new BoundTuplePattern([.. tuple.Elements.Select(e => RenameBindings(e, copies))], (TupleTypeSymbol)tuple.Type),
        BoundListPattern list => new BoundListPattern(
            [.. list.Elements.Select(e => RenameBindings(e, copies))], list.SliceIndex, list.Slice is { } slice ? RenameBindings(slice, copies) : null,
            list.ElementType, list.Type),
        BoundPropertyPattern properties => new BoundPropertyPattern(
            [.. properties.Properties.Select(p => p with { Pattern = RenameBindings(p.Pattern, copies) })], properties.Type),
        BoundRegexPattern regex => new BoundRegexPattern(regex.Regex, [.. regex.Captures.Select(c => (c.Group, copies.TryGetValue(c.Variable, out var copy)
            ? copy
            : copies[c.Variable] = new VariableSymbol(c.Variable.Name, c.Variable.Type, isMutable: false, VariableKind.PatternVariable)))], regex.Type),
        _ => pattern,
    };

    /// <summary>
    /// <c>if c { a } else { b }</c> where c needs branching: <c>if (…) { if (…) { a; goto end; } } b; end: ;</c>, so b
    /// runs when any part of c is false without being written twice.
    /// </summary>
    private void LowerBranchingIf(BoundIfExpression @if, Func<BoundExpression, BoundStatement>? sink, List<BoundStatement> output)
    {
        var then = new List<BoundStatement>();
        LowerArmBody(@if.Then, sink, then);
        if (@if.Else is null)
        {
            LowerBranch(@if.Condition, then, output);
            return;
        }

        var end = EndsInJump(then) ? null : new BoundLabel();
        if (end is not null)
            then.Add(new BoundGotoStatement(end));
        LowerBranch(@if.Condition, then, output);
        LowerArmBody(@if.Else, sink, output);
        if (end is not null)
            output.Add(new BoundLabelStatement(end));
    }

    private static bool EndsInJump(List<BoundStatement> statements) => statements.LastOrDefault() is
        BoundReturnStatement or BoundThrowStatement or BoundBreakStatement or BoundContinueStatement or BoundGotoStatement or
        BoundUnreachableStatement;

    /// <summary>
    /// <c>match s { P1 if g => a, P2 => b, P3 => c }</c> becomes
    /// <c>if (s is P1 &amp;&amp; g) { a } else if (s is P2) { b } else { c }</c>, with each arm's value passed to
    /// <paramref name="sink"/> (or evaluated for effect when it is null). The binder has proved the match
    /// exhaustive, so a final arm without guard or bindings needs no test; otherwise the chain ends in
    /// an unreachable throw, which also satisfies C#'s definite-assignment rules.
    /// </summary>
    /// <summary>
    /// A pattern as the alternatives C# can express: `|` alternatives that bind variables (anywhere inside it) are
    /// lifted out, so `Some(A(x) | B(x))` gives `Some(A(x))` and `Some(B(x))`. Other patterns are returned as they are.
    /// </summary>
    private static IEnumerable<BoundPattern> Alternatives(BoundPattern pattern) => pattern switch
    {
        BoundOrPattern { HasBindings: true } or => or.Alternatives.SelectMany(Alternatives),
        BoundAndPattern { HasBindings: true } both =>
            Combinations(both.Patterns).Select(patterns => new BoundAndPattern(patterns, both.Type)),
        BoundConstructorPattern { HasBindings: true } constructor =>
            Combinations(constructor.Arguments).Select(arguments => new BoundConstructorPattern(constructor.Constructor, arguments, constructor.Type)),
        BoundTuplePattern { HasBindings: true } tuple =>
            Combinations(tuple.Elements).Select(elements => new BoundTuplePattern(elements, (TupleTypeSymbol)tuple.Type)),
        BoundListPattern { HasBindings: true } list =>
            Combinations(list.Elements).Select(elements => new BoundListPattern(elements, list.SliceIndex, list.Slice, list.ElementType, list.Type)),
        BoundPropertyPattern { HasBindings: true } properties =>
            Combinations([.. properties.Properties.Select(p => p.Pattern)]).Select(patterns => new BoundPropertyPattern(
                [.. properties.Properties.Zip(patterns, (p, pattern) => p with { Pattern = pattern })], properties.Type)),
        _ => [pattern],
    };

    /// <summary>Every combination of the parts' alternatives (in order).</summary>
    private static IEnumerable<ImmutableArray<BoundPattern>> Combinations(ImmutableArray<BoundPattern> parts)
    {
        IEnumerable<ImmutableArray<BoundPattern>> combinations = [[]];
        foreach (var part in parts)
        {
            var choices = Alternatives(part).ToList();
            combinations = combinations.SelectMany(prefix => choices.Select(choice => prefix.Add(choice)));
        }
        return combinations;
    }

    private void LowerMatch(BoundMatchExpression match, Func<BoundExpression, BoundStatement>? sink, List<BoundStatement> output)
    {
        // The scrutinee is tested once per arm, so evaluate it only once.
        var scrutinee = LowerForValue(match.Scrutinee, output);
        if (scrutinee is not BoundVariableExpression)
            scrutinee = Spill(scrutinee, output);

        BoundStatement? chain = null;
        BoundLabel? end = null;
        // C# can't declare variables inside an `or` pattern: `A(x) | B(x) => body` becomes an arm per alternative.
        var arms = match.Arms.SelectMany(arm => Alternatives(arm.Pattern).Select(p => new BoundMatchArm(p, arm.Guard, arm.Body))).ToList();
        for (int i = arms.Count - 1; i >= 0; i--)
        {
            var arm = arms[i];
            var body = new List<BoundStatement>();
            bool isLast = chain is null;

            if (isLast && arm.Guard is null && (arm.Pattern is BoundBindingPattern || !arm.Pattern.HasBindings))
            {
                if (arm.Pattern is BoundBindingPattern binding)
                    body.Add(new BoundVariableDeclaration(binding.Variable, scrutinee));
                LowerArmBody(arm.Body, sink, body);
                chain = new BoundBlockStatement([.. body]);
                continue;
            }

            LowerArmBody(arm.Body, sink, body);

            // A guard that needs statements runs them only once the pattern matched:
            // `if (s is P(var x)) { …; if (guard) { body; goto end; } }`, then the later arms.
            if (arm.Guard is not null && !IsSimpleCondition(arm.Guard))
            {
                if (!EndsInJump(body))
                    body.Add(new BoundGotoStatement(end ??= new BoundLabel()));
                var test = arm.Pattern is BoundWildcardPattern
                    ? arm.Guard
                    : new BoundBinaryExpression(new BoundIsPatternExpression(scrutinee, arm.Pattern), BoundBinaryOperatorKind.LogicalAnd, arm.Guard, TypeSymbol.Bool);
                var branch = new List<BoundStatement>();
                LowerBranch(test, body, branch);
                branch.AddRange(Flatten(chain ?? new BoundUnreachableStatement()));
                chain = new BoundBlockStatement([.. branch]);
                continue;
            }

            chain = new BoundIfStatement(ArmCondition(scrutinee, arm), new BoundBlockStatement([.. body]), chain ?? new BoundUnreachableStatement());
        }

        if (chain is BoundBlockStatement block)
            output.AddRange(block.Statements);
        else if (chain is not null)
            output.Add(chain);
        if (end is not null)
            output.Add(new BoundLabelStatement(end));
    }

    private BoundExpression ArmCondition(BoundExpression scrutinee, BoundMatchArm arm)
    {
        BoundExpression? condition = arm.Pattern is BoundWildcardPattern ? null : new BoundIsPatternExpression(scrutinee, arm.Pattern);
        if (arm.Guard is not null)
        {
            var guardPrelude = new List<BoundStatement>();
            var guard = LowerForValue(arm.Guard, guardPrelude);
            if (guardPrelude.Count > 0)
                throw new InvalidOperationException("The binder should have rejected a guard that needs statements.");
            condition = condition is null ? guard : new BoundBinaryExpression(condition, BoundBinaryOperatorKind.LogicalAnd, guard, TypeSymbol.Bool);
        }
        return condition ?? new BoundLiteralExpression(true, TypeSymbol.Bool);
    }

    private void LowerArmBody(BoundExpression body, Func<BoundExpression, BoundStatement>? sink, List<BoundStatement> output)
    {
        var statements = new List<BoundStatement>();
        if (sink is null)
            LowerForEffect(body, statements);
        else
            LowerInto(body, sink, statements);
        output.AddRange(Flatten(statements is [var only] ? only : new BoundBlockStatement([.. statements])));
    }

    // Null safety. Option and Result are emitted as structs with IsSome/IsOk, Value and Error members.

    /// <summary>
    /// `a ?? b` → `a.IsSome ? a.Value : b`, or, when b needs statements,
    /// `T t; if (a.IsSome) { t = a.Value; } else { …; t = b; }` so b still runs only when needed.
    /// </summary>
    private BoundExpression LowerNullCoalescing(BoundNullCoalescingExpression coalescing, List<BoundStatement> prelude)
    {
        if (_inExpressionTree)
            return InTree(coalescing, prelude);
        var left = LowerOptionalOperand(coalescing.Left, prelude);
        // When the result is optional (`a ?? b` with b optional too) the left is used as it is.
        BoundExpression whenSome = coalescing.Type == left.Type ? left : Value(left);

        var rightPrelude = new List<BoundStatement>();
        var right = LowerForValue(coalescing.Right, rightPrelude);
        if (rightPrelude.Count == 0)
            return new BoundConditionalExpression(HasValue(left), whenSome, right, coalescing.Type);

        var temp = NewTemp(coalescing.Type);
        prelude.Add(new BoundVariableDeclaration(temp, null));
        rightPrelude.Add(Assign(temp, right));
        prelude.Add(new BoundIfStatement(
            HasValue(left),
            new BoundBlockStatement([Assign(temp, whenSome)]),
            new BoundBlockStatement([.. rightPrelude])));
        return new BoundVariableExpression(temp);
    }

    /// <summary>`a?.b.c()` → `a.IsSome ? Option&lt;T&gt;.Some(a.Value.b.c()) : Option&lt;T&gt;.None` (no Some when the chain is already optional).</summary>
    private BoundExpression LowerConditionalAccess(BoundConditionalAccessExpression access, List<BoundStatement> prelude)
    {
        if (_inExpressionTree)
            return InTree(access, prelude);
        var target = LowerOptionalOperand(access.Target, prelude);
        var chainPrelude = new List<BoundStatement>();
        BoundExpression chain = null!;
        WithReceiver(access, target, () => chain = LowerForValue(access.WhenNotNull, chainPrelude));

        var optional = (EnumSymbol)access.Type.OriginalDefinition;
        var whenSome = chain.Type == access.Type
            ? chain
            : new BoundVariantCreationExpression(optional.FindVariant("Some")!, [chain], access.Type);
        var whenNone = new BoundVariantCreationExpression(optional.FindVariant("None")!, [], access.Type);

        if (chainPrelude.Count == 0)
            return new BoundConditionalExpression(HasValue(target), whenSome, whenNone, access.Type);

        var temp = NewTemp(access.Type);
        prelude.Add(new BoundVariableDeclaration(temp, null));
        chainPrelude.Add(Assign(temp, whenSome));
        prelude.Add(new BoundIfStatement(
            HasValue(target),
            new BoundBlockStatement([.. chainPrelude]),
            new BoundBlockStatement([Assign(temp, whenNone)])));
        return new BoundVariableExpression(temp);
    }

    // In an expression tree. It can't hold a temporary, so an optional is read where it is, and more than once: a provider
    // describes it in SQL rather than running it. `a?.b?.c ?? d` is one condition, `a.IsSome && a.Value.b.IsSome ? a.Value.b.Value.c : d`,
    // as a provider can't look inside an Option made in the query.

    /// <summary>Whether a lambda being lowered is an expression tree, or is in one.</summary>
    private bool _inExpressionTree;

    /// <summary>`a ?? b` or `a?.b` in an expression tree.</summary>
    private BoundExpression InTree(BoundExpression expression, List<BoundStatement> prelude)
    {
        if (expression is BoundNullCoalescingExpression coalescing && coalescing.Type != coalescing.Left.Type)
        {
            // `db.People.Select(p => p.name).FirstOrDefault() ?? "nobody"`, as C# writes it, asks only once.
            if (coalescing.Left is BoundNullableBoundaryExpression { Kind: NullableBoundaryKind.FromNullableReference or NullableBoundaryKind.FromNullableValue } boundary)
                return new BoundNullCoalescingExpression(LowerForValue(boundary.Operand, prelude), LowerForValue(coalescing.Right, prelude), coalescing.Type);
            var left = Parts(coalescing.Left, prelude);
            return left.HasValue is null
                ? left.Value
                : new BoundConditionalExpression(left.HasValue, left.Value, LowerForValue(coalescing.Right, prelude), coalescing.Type);
        }
        var parts = Parts(expression, prelude);
        var optional = (EnumSymbol)expression.Type.OriginalDefinition;
        var some = new BoundVariantCreationExpression(optional.FindVariant("Some")!, [parts.Value], expression.Type);
        return parts.HasValue is null
            ? some
            : new BoundConditionalExpression(parts.HasValue, some, new BoundVariantCreationExpression(optional.FindVariant("None")!, [], expression.Type), expression.Type);
    }

    /// <summary>The .NET reference compared with None: what `p` is made from in `p == None`; null if it's no such comparison.</summary>
    private BoundExpression? NullOrValue(BoundBinaryExpression test)
    {
        var optional = IsNone(test.Right) ? test.Left : IsNone(test.Left) ? test.Right : null;
        if (optional is BoundVariableExpression { Variable: var variable })
            optional = _substitutions.GetValueOrDefault(variable);
        return optional is BoundNullableBoundaryExpression { Kind: NullableBoundaryKind.FromNullableReference } boundary ? boundary.Operand : null;

        static bool IsNone(BoundExpression expression) => expression is BoundVariantCreationExpression { Variant.Name: "None" };
    }

    /// <summary>An optional as whether it has a value (null if it always does), and the value, to be read only if it has.</summary>
    private (BoundExpression? HasValue, BoundExpression Value) Parts(BoundExpression optional, List<BoundStatement> prelude)
    {
        if (optional is BoundVariableExpression { Variable: var variable } && _substitutions.GetValueOrDefault(variable) is BoundNullableBoundaryExpression given)
            optional = given;
        switch (optional)
        {
            case BoundConditionalAccessExpression access:
            {
                var target = Parts(access.Target, prelude);
                _substitutions[access.Receiver] = target.Value;
                try
                {
                    if (access.WhenNotNull.Type != access.Type)
                        return (target.HasValue, LowerForValue(access.WhenNotNull, prelude));
                    var chain = Parts(access.WhenNotNull, prelude);
                    return (Both(target.HasValue, chain.HasValue), chain.Value);
                }
                finally
                {
                    _substitutions.Remove(access.Receiver);
                }
            }

            case BoundNullCoalescingExpression coalescing when coalescing.Type == coalescing.Left.Type:
            {
                var (left, right) = (Parts(coalescing.Left, prelude), Parts(coalescing.Right, prelude));
                if (left.HasValue is null)
                    return left;
                return (
                    right.HasValue is null ? null : new BoundBinaryExpression(left.HasValue, BoundBinaryOperatorKind.LogicalOr, right.HasValue, TypeSymbol.Bool),
                    new BoundConditionalExpression(left.HasValue, left.Value, right.Value, left.Value.Type));
            }

            case BoundVariantCreationExpression { Variant.Name: "Some", Arguments: [var value] }:
                return (null, LowerForValue(value, prelude));

            // `db.People.FirstOrDefault(…)?.name`: .NET's null, before it's made an Option.
            case BoundNullableBoundaryExpression { Kind: NullableBoundaryKind.FromNullableReference } boundary:
            {
                var reference = LowerForValue(boundary.Operand, prelude);
                return (new BoundNotNullExpression(reference), reference);
            }

            default:
                return PartsOf(LowerForValue(optional, prelude));
        }

        // `if i.points == None { Some("none") } else { i.who }`, once lowered.
        static (BoundExpression? HasValue, BoundExpression Value) PartsOf(BoundExpression lowered)
        {
            if (lowered is BoundVariantCreationExpression { Variant.Name: "Some", Arguments: [var value] })
                return (null, value);
            if (lowered is not BoundConditionalExpression choice)
                return (HasValue(lowered), Value(lowered));
            if (IsNone(choice.WhenFalse) && !IsNone(choice.WhenTrue))
            {
                var some = PartsOf(choice.WhenTrue);
                return (Both(choice.Condition, some.HasValue), some.Value);
            }
            if (IsNone(choice.WhenTrue) && !IsNone(choice.WhenFalse))
            {
                var some = PartsOf(choice.WhenFalse);
                return (Both(Not(choice.Condition), some.HasValue), some.Value);
            }
            if (IsNone(choice.WhenTrue))
                return (HasValue(lowered), Value(lowered));
            var (whenTrue, whenFalse) = (PartsOf(choice.WhenTrue), PartsOf(choice.WhenFalse));
            return (
                whenTrue.HasValue is null && whenFalse.HasValue is null ? null : new BoundConditionalExpression(
                    choice.Condition, whenTrue.HasValue ?? True(), whenFalse.HasValue ?? True(), TypeSymbol.Bool),
                new BoundConditionalExpression(choice.Condition, whenTrue.Value, whenFalse.Value, whenTrue.Value.Type));
        }

        static BoundExpression True() => new BoundLiteralExpression(true, TypeSymbol.Bool);

        static bool IsNone(BoundExpression expression) => expression is BoundVariantCreationExpression { Variant.Name: "None" };

        static BoundExpression? Both(BoundExpression? first, BoundExpression? second) =>
            first is null ? second : second is null ? first : new BoundBinaryExpression(first, BoundBinaryOperatorKind.LogicalAnd, second, TypeSymbol.Bool);
    }

    /// <summary>`f()?` → `T? t = f(); if (!t.IsSome) { return None; }` (or `return Err(t.Error)`), then `t.Value`.</summary>
    private BoundExpression LowerTry(BoundTryExpression attempt, List<BoundStatement> prelude)
    {
        var operand = LowerOptionalOperand(attempt.Operand, prelude);
        var returnType = attempt.FunctionReturnType;
        var returned = (EnumSymbol)returnType.OriginalDefinition;

        BoundExpression failure = operand.Type.IsOption
            ? new BoundVariantCreationExpression(returned.FindVariant("None")!, [], returnType)
            : new BoundVariantCreationExpression(
                returned.FindVariant("Err")!,
                [Widen(new BoundOptionalMemberExpression(operand, "Error", operand.Type.TypeArguments[1]), returnType.TypeArguments[1])],
                returnType);

        prelude.Add(new BoundIfStatement(Not(HasValue(operand)), new BoundReturnStatement(failure), null));
        return Value(operand);
    }

    /// <summary>Optional operands are tested and then read, so anything but a variable is evaluated once into a temporary.</summary>
    private BoundExpression LowerOptionalOperand(BoundExpression operand, List<BoundStatement> prelude)
    {
        var lowered = LowerForValue(operand, prelude);
        return lowered is BoundVariableExpression ? lowered : Spill(lowered, prelude);
    }

    private void WithReceiver(BoundConditionalAccessExpression access, BoundExpression target, Action lower)
    {
        _substitutions[access.Receiver] = Value(target);
        try
        {
            lower();
        }
        finally
        {
            _substitutions.Remove(access.Receiver);
        }
    }

    private static BoundExpression HasValue(BoundExpression optional) =>
        new BoundOptionalMemberExpression(optional, optional.Type.IsOption ? "IsSome" : "IsOk", TypeSymbol.Bool);

    private static BoundExpression Value(BoundExpression optional) =>
        new BoundOptionalMemberExpression(optional, "Value", optional.Type.TypeArguments[0]);

    /// <summary>`a &amp;&amp; { s; b }` →`bool t = a; if (t) { s; t = b; }` so the right side still runs only when needed.</summary>
    private BoundExpression LowerShortCircuit(BoundBinaryExpression logical, List<BoundStatement> prelude)
    {
        var left = LowerForValue(logical.Left, prelude);
        var rightPrelude = new List<BoundStatement>();
        var right = LowerForValue(logical.Right, rightPrelude);
        // `a && q.TryDequeue(out let n)`: n is declared here, not inside the `if (t)` below, where the code after the
        // condition (a loop's or if's body) couldn't see it. Declaring evaluates nothing, so it can move first; with
        // nothing else to run, `a && q.TryDequeue(out n)` stays as it is, and C# knows n is assigned when it's true.
        prelude.AddRange(rightPrelude.Where(s => s is BoundVariableDeclaration { Initializer: null }));
        rightPrelude.RemoveAll(s => s is BoundVariableDeclaration { Initializer: null });
        if (rightPrelude.Count == 0)
            return new BoundBinaryExpression(left, logical.Operator, right, logical.Type);

        var temp = NewTemp(TypeSymbol.Bool);
        prelude.Add(new BoundVariableDeclaration(temp, left));
        rightPrelude.Add(Assign(temp, right));
        BoundExpression test = new BoundVariableExpression(temp);
        if (logical.Operator == BoundBinaryOperatorKind.LogicalOr)
            test = Not(test);
        prelude.Add(new BoundIfStatement(test, new BoundBlockStatement([.. rightPrelude]), null));
        return new BoundVariableExpression(temp);
    }

    /// <summary>`x += { s; e }` reads x before s runs, so it becomes `T t = x; s; x = t + e;`.</summary>
    private BoundExpression LowerAssignment(BoundAssignmentExpression assignment, List<BoundStatement> prelude)
    {
        if (assignment.CompoundOperator is not { } op)
            return new BoundAssignmentExpression(assignment.Variable, null, LowerForValue(assignment.Value, prelude));

        var valuePrelude = new List<BoundStatement>();
        var value = LowerForValue(assignment.Value, valuePrelude);
        if (valuePrelude.Count == 0)
            return new BoundAssignmentExpression(assignment.Variable, op, value);

        var original = Spill(new BoundVariableExpression(assignment.Variable), prelude);
        prelude.AddRange(valuePrelude);
        var combined = new BoundBinaryExpression(original, op, value, assignment.Variable.Type);
        return new BoundAssignmentExpression(assignment.Variable, null, combined);
    }

    /// <summary>The values an initializer's members set or add, in order, including those inside its nested initializers.</summary>
    private static void CollectValues(ImmutableArray<(string Member, BoundExpression Value)> members, List<BoundExpression> values)
    {
        foreach (var (_, value) in members)
        {
            switch (value)
            {
                case BoundNestedInitializer nested:
                    CollectValues(nested.Members, values);
                    break;
                case BoundCollectionInitializer collection:
                    values.AddRange(collection.Elements.SelectMany(e => e));
                    break;
                default:
                    values.Add(value);
                    break;
            }
        }
    }

    /// <summary><paramref name="members"/> with the lowered values from <paramref name="operands"/>, starting at <paramref name="next"/>.</summary>
    private static ImmutableArray<(string Member, BoundExpression Value)> RebuildValues(
        ImmutableArray<(string Member, BoundExpression Value)> members, ImmutableArray<BoundExpression> operands, ref int next)
    {
        var rebuilt = ImmutableArray.CreateBuilder<(string, BoundExpression)>(members.Length);
        foreach (var (member, value) in members)
        {
            switch (value)
            {
                case BoundNestedInitializer nested:
                    rebuilt.Add((member, new BoundNestedInitializer(RebuildValues(nested.Members, operands, ref next), nested.Type)));
                    break;
                case BoundCollectionInitializer collection:
                {
                    var elements = ImmutableArray.CreateBuilder<ImmutableArray<BoundExpression>>(collection.Elements.Length);
                    foreach (var element in collection.Elements)
                    {
                        elements.Add(operands.Slice(next, element.Length));
                        next += element.Length;
                    }
                    rebuilt.Add((member, new BoundCollectionInitializer(elements.MoveToImmutable(), collection.Type)));
                    break;
                }
                default:
                    rebuilt.Add((member, operands[next++]));
                    break;
            }
        }
        return rebuilt.MoveToImmutable();
    }

    /// <summary>
    /// Lowers operands left to right. If a later operand needs prelude statements, earlier operands
    /// are first spilled into temporaries so they are still evaluated before those statements run.
    /// </summary>
    private ImmutableArray<BoundExpression> LowerOperands(ImmutableArray<BoundExpression> operands, List<BoundStatement> prelude)
    {
        var results = new List<BoundExpression>();
        foreach (var operand in operands)
        {
            // `out let n`: declare n before the call (`int n; f(out n)`). Declaring evaluates nothing, so earlier
            // operands needn't be spilled.
            if (operand is BoundOutArgument { Declares: true, Variable: { } declared } output)
            {
                prelude.Add(new BoundVariableDeclaration(declared, null));
                results.Add(new BoundOutArgument(declared, declares: false, output.ClrType, output.Boundary, output.Type));
                continue;
            }

            var local = new List<BoundStatement>();
            var value = LowerForValue(operand, local);
            // `F(a, { throw E() })`: C# has no throw expression there, so after evaluating the earlier operands (for
            // their effects, in order), throw as a statement; the call is then never reached.
            if (value is BoundThrowExpression thrown)
            {
                for (int i = 0; i < results.Count; i++)
                {
                    if (!IsInvariant(results[i]))
                        results[i] = Spill(results[i], prelude);
                }
                prelude.AddRange(local);
                prelude.Add(new BoundThrowStatement(thrown.Exception));
                results.Add(new BoundUnreachableExpression());
                continue;
            }
            if (local.Count > 0)
            {
                for (int i = 0; i < results.Count; i++)
                {
                    if (!IsInvariant(results[i]))
                        results[i] = Spill(results[i], prelude);
                }
                prelude.AddRange(local);
            }
            results.Add(value);
        }
        return [.. results];
    }

    /// <summary>Lowers <paramref name="expression"/> and succeeds only if that needed no prelude statements.</summary>
    private bool TryLowerPure(BoundExpression expression, out BoundExpression lowered)
    {
        var scratch = new List<BoundStatement>();
        lowered = LowerForValue(expression, scratch);
        return scratch.Count == 0;
    }

    // Helpers

    private static VariableSymbol NewTemp(TypeSymbol type) =>
        new("temp", type, isMutable: true, VariableKind.Temporary);

    private static BoundVariableExpression Spill(BoundExpression value, List<BoundStatement> prelude)
    {
        var temp = NewTemp(value.Type);
        prelude.Add(new BoundVariableDeclaration(temp, value));
        return new BoundVariableExpression(temp);
    }

    private static bool IsConstant(BoundExpression expression) => expression switch
    {
        BoundLiteralExpression => true,
        BoundConversionExpression conversion => IsConstant(conversion.Expression),
        _ => false,
    };

    /// <summary>Constants and immutable variables cannot change while a loop runs.</summary>
    private static bool IsInvariant(BoundExpression expression) => expression switch
    {
        BoundVariableExpression variable => !variable.Variable.IsMutable,
        BoundConversionExpression conversion => IsInvariant(conversion.Expression),
        // Creating a lambda or function value has no effects worth ordering (captures are by reference anyway).
        BoundLambdaExpression or BoundFunctionReferenceExpression => true,
        // An out or ref argument is a variable's address, not a value to evaluate early.
        BoundOutArgument or BoundRefArgument => true,
        _ => IsConstant(expression),
    };

    private static BoundExpressionStatement Assign(VariableSymbol variable, BoundExpression value) =>
        new(new BoundAssignmentExpression(variable, null, value));

    private static BoundExpression Widen(BoundExpression expression, TypeSymbol type) =>
        expression.Type == type ? expression : new BoundConversionExpression(type, expression);

    private static BoundUnaryExpression Not(BoundExpression operand) =>
        new(BoundUnaryOperatorKind.LogicalNot, operand, TypeSymbol.Bool);

    private static IEnumerable<BoundStatement> Flatten(BoundStatement statement) =>
        statement is BoundBlockStatement block ? block.Statements : [statement];
}
