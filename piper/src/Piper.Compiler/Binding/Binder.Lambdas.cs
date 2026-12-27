using System.Collections.Immutable;
using Piper.Diagnostics;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// Lambdas and function values, collections (for, indexing, literals) and exceptions. Function types are
/// .NET delegates: <c>(int) =&gt; bool</c> is <c>Func&lt;int, bool&gt;</c> and a function returning unit is an <c>Action</c>.
/// </summary>
public sealed partial class Binder
{
    private static readonly Type[] FuncTypes =
        [.. Enumerable.Range(1, 17).Select(n => typeof(Func<>).Assembly.GetType($"System.Func`{n}")!)];

    private static readonly Type[] ActionTypes =
        [typeof(Action), .. Enumerable.Range(1, 16).Select(n => typeof(Action).Assembly.GetType($"System.Action`{n}")!)];

    private static readonly HashSet<Type> CollectionTypes =
    [
        typeof(List<>), typeof(IEnumerable<>), typeof(IReadOnlyList<>), typeof(IReadOnlyCollection<>), typeof(IList<>), typeof(ICollection<>),
    ];

    /// <summary>The delegate type for a function type: <c>Func&lt;…, R&gt;</c>, or <c>Action&lt;…&gt;</c> when it returns Unit.</summary>
    private static TypeSymbol FunctionType(IReadOnlyList<TypeSymbol> parameters, TypeSymbol returnType)
    {
        if (parameters.Contains(TypeSymbol.Error) || returnType == TypeSymbol.Error || parameters.Count > 16)
            return TypeSymbol.Error;
        if (returnType == TypeSymbol.Unit || returnType == TypeSymbol.Never)
        {
            var action = ClrTypeSymbol.For(ActionTypes[parameters.Count]);
            return parameters.Count == 0 ? action : action.Construct([.. parameters]);
        }
        return ClrTypeSymbol.For(FuncTypes[parameters.Count]).Construct([.. parameters, returnType]);
    }

    /// <summary>The parameter and return types of a delegate type, or null if <paramref name="type"/> isn't one Piper can call.</summary>
    private (ImmutableArray<TypeSymbol> Parameters, TypeSymbol Return)? DelegateSignature(TypeSymbol type)
    {
        if (type is not ClrTypeSymbol clr || !clr.Type.IsSubclassOf(typeof(MulticastDelegate)) || clr.IsGenericDefinition)
            return null;
        if (clr.Type.GetMethod("Invoke") is not { } invoke)
            return null;

        var map = clr.GenericMap;
        var parameters = ImmutableArray.CreateBuilder<TypeSymbol>();
        foreach (var parameter in invoke.GetParameters())
        {
            if (ClrTypes.FromClr(parameter.ParameterType, map, _option) is not { } mapped)
                return null;
            parameters.Add(mapped);
        }
        return ClrTypes.FromClr(invoke.ReturnType, map, _option) is { } returned ? (parameters.ToImmutable(), returned) : null;
    }

    /// <summary>Binds speculatively: diagnostics are discarded and <paramref name="failed"/> says whether there were errors.</summary>
    private T Trial<T>(Func<T> bind, out bool failed)
    {
        var real = _diagnostics;
        _diagnostics = new DiagnosticBag { CurrentSource = real.CurrentSource };
        _trials++;
        try
        {
            var result = bind();
            failed = _diagnostics.HasErrors;
            return result;
        }
        finally
        {
            _diagnostics = real;
            _trials--;
        }
    }

    /// <summary>
    /// How many <see cref="Trial"/>s are under way. Expression-tree restrictions are checked only outside them, so a
    /// lambda breaking one still chooses <c>Queryable.Where</c> and is reported, rather than quietly choosing
    /// <c>Enumerable.Where</c>, which would run the query in memory.
    /// </summary>
    private int _trials;

    // Lambdas

    /// <summary>
    /// The delegate type a lambda is bound as for <paramref name="type"/>: <c>D</c> for <c>Expression&lt;D&gt;</c>, as C#
    /// converts a lambda to an expression tree of D (<c>Queryable.Where</c>'s predicate), otherwise the type itself.
    /// Only lambdas convert so: a function value can't become an expression tree, and one can't be called.
    /// </summary>
    private static TypeSymbol LambdaTarget(TypeSymbol type) =>
        IsExpressionTree(type) ? type.TypeArguments[0] : type;

    /// <summary>Whether <paramref name="type"/> is <c>System.Linq.Expressions.Expression&lt;D&gt;</c>.</summary>
    private static bool IsExpressionTree(TypeSymbol type) =>
        type is ClrTypeSymbol { TypeArguments: [_] } clr && clr.Type == typeof(System.Linq.Expressions.Expression<>);

    /// <summary>
    /// Reports what an expression-tree lambda can't contain: it must be a single expression, as C# requires, since a
    /// provider (EF Core's SQL translation, say) reads it as data rather than running it. Nested lambdas are part of
    /// the tree, so they're checked too.
    /// </summary>
    private void CheckExpressionTree(LambdaExpressionSyntax lambda)
    {
        if (lambda.Async is { } async)
            _diagnostics.ReportNotInExpressionTree(async.Span, "'async'");
        var reported = new HashSet<string>();
        void Report(TextSpan span, string what)
        {
            if (reported.Add(what))
                _diagnostics.ReportNotInExpressionTree(span, what);
        }

        foreach (var attribute in lambda.Parameters.SelectMany(p => p.Attributes))
            Report(attribute.Span, "an attribute");

        foreach (var node in SyntaxWalker.DescendantsAndSelf(lambda.Body))
        {
            switch (node)
            {
                case BlockExpressionSyntax { Statements.IsEmpty: false } block:
                    Report(block.Statements[0].Span, "statements; write a single expression");
                    break;
                case AssignmentExpressionSyntax assignment:
                    Report(assignment.Span, "an assignment");
                    break;
                case AwaitExpressionSyntax await:
                    Report(await.Span, "'await'");
                    break;
                case ThrowExpressionSyntax @throw:
                    Report(@throw.Span, "'throw'");
                    break;
                case MatchExpressionSyntax match:
                    Report(match.Span, "'match'; use 'if … else …', or '?.' and '??' for an optional");
                    break;
                case IsExpressionSyntax @is:
                    Report(@is.Span, "'is' patterns; read an optional with '?.' and '??', or compare it with '== None'");
                    break;
                case TupleExpressionSyntax tuple:
                    Report(tuple.Span, "a tuple; make a record instead");
                    break;
            }
        }
    }

    /// <summary>A .NET parameter type's delegate type, looking through <c>Expression&lt;D&gt;</c> as a lambda does.</summary>
    private static Type LambdaTarget(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(System.Linq.Expressions.Expression<>) ? type.GetGenericArguments()[0] : type;

    /// <summary>Whether a lambda being bound is an expression tree, or is in one.</summary>
    private bool _inExpressionTree;

    /// <summary>A lambda takes its types from the delegate type the context expects, or else from its annotations.</summary>
    /// <param name="mayBeNull">A bit for each parameter .NET may give null for (see <see cref="MayBeNull"/>), which is an Option.</param>
    private BoundExpression BindLambda(LambdaExpressionSyntax syntax, TypeSymbol? expected, int mayBeNull = 0)
    {
        if (expected is not null && DelegateSignature(LambdaTarget(expected)) is { } signature)
        {
            if (signature.Parameters.Length != syntax.Parameters.Length)
            {
                _diagnostics.ReportLambdaParameterCount(syntax.Span, expected, signature.Parameters.Length, syntax.Parameters.Length);
                return new BoundErrorExpression();
            }
            if (IsExpressionTree(expected) && _trials == 0)
                CheckExpressionTree(syntax);
            bool wasInTree = _inExpressionTree;
            _inExpressionTree |= IsExpressionTree(expected);
            try
            {
                return BindLambdaWith(syntax, signature.Parameters, signature.Return, expected, mayBeNull);
            }
            finally
            {
                _inExpressionTree = wasInTree;
            }
        }

        if (syntax.Parameters.Any(p => p.Type is null))
        {
            _diagnostics.ReportCannotInferLambda(syntax.Span);
            return new BoundErrorExpression();
        }
        return BindLambdaWith(syntax, null, null, null);
    }

    /// <param name="parameterTypes">Null to use the parameters' annotations.</param>
    /// <param name="returnType">The delegate's return type (a Task for an async lambda), or null to infer it from the body.</param>
    /// <param name="delegateType">Null for the lambda's natural type (Func/Action).</param>
    private BoundExpression BindLambdaWith(
        LambdaExpressionSyntax syntax,
        IReadOnlyList<TypeSymbol>? parameterTypes,
        TypeSymbol? returnType,
        TypeSymbol? delegateType,
        int mayBeNull = 0)
    {
        if (parameterTypes is not null && parameterTypes.Count != syntax.Parameters.Length)
            return new BoundErrorExpression();

        var parameters = new List<VariableSymbol>();
        var optional = new List<VariableSymbol>();
        for (int i = 0; i < syntax.Parameters.Length; i++)
        {
            var parameter = syntax.Parameters[i];
            var annotated = parameter.Type is null ? null : BindValueType(parameter.Type, "parameter");
            var type = parameterTypes?[i] ?? annotated ?? TypeSymbol.Error;
            bool mayBeMissing = (mayBeNull & (1 << i)) != 0 && ClrTypes.IsNullableAtBoundary(type);
            if (mayBeMissing)
                type = _option.Construct([type]);
            if (parameterTypes is not null && annotated is not null && annotated != type && annotated != TypeSymbol.Error)
                _diagnostics.ReportLambdaParameterType(parameter.Span, parameter.Name.Text, type, annotated);
            parameters.Add(Declared(new VariableSymbol(parameter.Name.Text, type, isMutable: false, VariableKind.Parameter), parameter.Name));
            parameters[^1].Attributes = BindAttributeList(parameter.Attributes, AttributeTargets.Parameter, "a parameter", given: (type, false, false));
            if (mayBeMissing)
                optional.Add(parameters[^1]);
        }

        // An async lambda's body produces the Task's result: `async x => 1` is a (T) => Task<int>.
        bool isAsync = syntax.Async is not null;
        // An event's handler, `button.Click += async (_, e) => { await Save(); }`, is C#'s `async void`: allowed for an
        // event handler only, its body producing nothing. What it throws surfaces on the event's synchronization context
        // (the UI thread), as C#'s does.
        bool asyncHandler = isAsync && returnType == TypeSymbol.Unit && ReferenceEquals(syntax, _eventHandler);
        if (isAsync && returnType is not null && !asyncHandler)
        {
            var awaited = AsyncBodyType(returnType);
            if (awaited is null && returnType != TypeSymbol.Error)
                _diagnostics.ReportInvalidAsyncReturnType(syntax.Span, "lambda", returnType);
            returnType = awaited ?? TypeSymbol.Error;
        }

        if (returnType is null)
        {
            // Probe the body to see what it returns, then bind it for real with that return type.
            var returned = new List<TypeSymbol>();
            var probe = Trial(() => BindLambdaBody(syntax, parameters, new ReturnContext(TypeSymbol.Error, "lambda", returned, isAsync), null), out _);
            if (probe.Body.Trailing is { } trailing)
                returned.Add(trailing.Type);
            var values = returned.Where(t => t != TypeSymbol.Never).ToList();
            returnType = values.Count == 0 ? TypeSymbol.Unit : CommonType(values, null, out _) ?? values[0];
            if (returnType == TypeSymbol.Never || !returnType.IsValueType)
                returnType = TypeSymbol.Unit;
        }

        var (body, bodyType) = BindLambdaBody(syntax, parameters, new ReturnContext(returnType, "lambda", IsAsync: isAsync), returnType);
        delegateType ??= FunctionType([.. parameters.Select(p => p.Type)], isAsync ? AsyncReturnType(returnType) : returnType);
        return new BoundLambdaExpression([.. parameters], body, returnType, bodyType, syntax.Body is not BlockExpressionSyntax, delegateType)
        {
            IsAsync = isAsync,
            MayBeNull = [.. optional],
            OptionsMayBeLeftOut = syntax.OptionsMayBeLeftOut,
        };
    }

    /// <summary>Binds the body; <c>NaturalType</c> is the type of its value before conversion to the return type.</summary>
    private (BoundBlockExpression Body, TypeSymbol NaturalType) BindLambdaBody(
        LambdaExpressionSyntax syntax,
        List<VariableSymbol> parameters,
        ReturnContext context,
        TypeSymbol? returnType)
    {
        var (outerScope, outerReturn, outerLoopDepth, outerFinally, outerOutScope, outerSawAwait) = (_scope, _return, _loopDepth, _finallyLoopDepth, _outScope, _sawAwait);
        _outScope = null;
        _sawAwait = false;
        _scope = new Scope(_scope);
        foreach (var (parameter, syntaxParameter) in parameters.Zip(syntax.Parameters))
        {
            // `_` binds nothing, so `(_, _) => …` (an event handler ignoring both) is fine, as in C#.
            if (!syntaxParameter.Name.IsMissing && parameter.Name != "_" && !_scope.TryDeclare(parameter))
                _diagnostics.ReportDuplicateDeclaration(syntaxParameter.Name.Span, parameter.Name);
        }
        _return = context;
        _loopDepth = 0;
        _finallyLoopDepth = -1;

        try
        {
            var expected = returnType is null || returnType == TypeSymbol.Unit ? null : returnType;
            BoundBlockExpression body;
            if (syntax.Body is BlockExpressionSyntax block)
            {
                body = BindBlock(block, expected);
            }
            else
            {
                var expression = BindExpression(syntax.Body, expected);
                body = new BoundBlockExpression([], expression, expression.Type);
            }

            if (context.IsAsync && !_sawAwait && returnType is not null)
                _diagnostics.ReportAsyncWithoutAwait(syntax.Span, "lambda");

            var naturalType = body.Trailing?.Type ?? body.Type;
            if (returnType is null || returnType == TypeSymbol.Unit || returnType == TypeSymbol.Error)
                return (body, naturalType);

            if (body.Trailing is { } trailing && trailing.Type != TypeSymbol.Unit)
            {
                var trailingSpan = syntax.Body is BlockExpressionSyntax b ? b.Trailing!.Span : syntax.Body.Span;
                return (new BoundBlockExpression(body.Statements, Convert(trailing, returnType, trailingSpan), returnType), naturalType);
            }
            if (body.Type != TypeSymbol.Never)
                _diagnostics.ReportNotAllPathsReturn(syntax.Body.Span, "lambda");
            return (body, naturalType);
        }
        finally
        {
            (_scope, _return, _loopDepth, _finallyLoopDepth, _outScope, _sawAwait) = (outerScope, outerReturn, outerLoopDepth, outerFinally, outerOutScope, outerSawAwait);
        }
    }

    /// <summary>
    /// A top-level function used as a value becomes a delegate (its natural type, or the expected one). A generic
    /// function needs its type arguments written (<c>identity&lt;Int&gt;</c>) or inferable from the expected function type.
    /// Null if the function can't be a value (the caller reports that).
    /// </summary>
    private BoundExpression? BindFunctionReference(
        FunctionSymbol function,
        TypeSymbol? expected,
        ImmutableArray<TypeSymbol>? explicitArguments,
        TextSpan span)
    {
        if (function.Declaration is null)
            return null;
        CheckErrorsWorkedOut(function, span);
        if (function.Attributes.Any(a => ClrTypes.ToClr(a.Type) == typeof(System.Diagnostics.ConditionalAttribute)))
        {
            _diagnostics.ReportConditionalAsValue(span, function.Name, string.Join(", ", function.Parameters.Select(p => p.Name)));
            return new BoundErrorExpression();
        }

        var signature = expected is null ? null : DelegateSignature(expected);
        var map = new Dictionary<TypeParameterSymbol, TypeSymbol>();
        if (!ApplyExplicitTypeArguments(explicitArguments, function.TypeParameters, map, span, function.Name))
            return new BoundErrorExpression();
        if (!function.TypeParameters.IsEmpty && explicitArguments is null)
        {
            // `let f: (int) => int = identity;`
            var unresolved = function.TypeParameters.ToHashSet();
            if (signature is { } wanted && wanted.Parameters.Length == function.Parameters.Length)
            {
                foreach (var (parameter, type) in function.Parameters.Zip(wanted.Parameters))
                    Infer(parameter.Type, type, map, unresolved);
                Infer(function.ReturnType, wanted.Return, map, unresolved);
            }
            if (function.TypeParameters.FirstOrDefault(p => !map.ContainsKey(p)) is { } missing)
            {
                _diagnostics.ReportCannotInferTypeArgument(span, missing.Name, function.Name);
                return new BoundErrorExpression();
            }
        }

        var typeArguments = TypeArgumentsFrom(function.TypeParameters, map, span);
        var parameters = function.Parameters.Select(p => TypeSubstitution.Substitute(p.Type, map)).ToImmutableArray();
        var returnType = TypeSubstitution.Substitute(function.ReturnType, map);
        if (signature is { } exact && exact.Parameters.SequenceEqual(parameters) && exact.Return == returnType)
            return new BoundFunctionReferenceExpression(function, typeArguments, expected!);

        var natural = FunctionType(parameters, returnType);
        return natural == TypeSymbol.Error ? null : new BoundFunctionReferenceExpression(function, typeArguments, natural);
    }

    /// <summary>Calling a function value: <c>f(1)</c>.</summary>
    private BoundExpression BindDelegateInvocation(BoundExpression target, CallExpressionSyntax syntax, string name)
    {
        var signature = DelegateSignature(target.Type)!.Value;
        var arguments = BindArguments(syntax.Span, name, signature.Parameters, [], [], syntax.Arguments);
        return arguments is null
            ? new BoundErrorExpression()
            : new BoundDelegateInvocationExpression(target, arguments.Value, signature.Return);
    }

    // Collections

    /// <summary>
    /// A class type, then its Piper base classes as it sees them: for <c>class Names: Repository&lt;string&gt;</c>,
    /// <c>Repository&lt;string&gt;</c>, each base's type arguments substituted from the class below it.
    /// </summary>
    private static IEnumerable<TypeSymbol> SelfAndPiperBaseTypes(TypeSymbol type)
    {
        for (TypeSymbol? current = type; current?.OriginalDefinition is ClassSymbol definition;
             current = definition.Base is { } @base ? TypeSubstitution.Substitute(@base, TypeSubstitution.MapFor(current)) : null)
        {
            yield return current;
        }
    }

    /// <summary>
    /// The type itself, then its base classes and the .NET interfaces it implements, in Piper terms: for a Piper type,
    /// those its class header and extend blocks name (an <c>IEnumerable&lt;int&gt;</c> is iterated and queried like one).
    /// </summary>
    private IEnumerable<TypeSymbol> SelfAndBaseTypes(TypeSymbol type)
    {
        // A class, its Piper base classes, then its .NET base class's own bases and interfaces.
        if (type.OriginalDefinition is ClassSymbol)
        {
            var last = type;
            foreach (var self in SelfAndPiperBaseTypes(type))
                yield return last = self;
            var root = (ClassSymbol)last.OriginalDefinition;
            var clrBase = root.Base is { } @base ? TypeSubstitution.Substitute(@base, TypeSubstitution.MapFor(last)) : root.ClrBase;
            foreach (var ancestor in SelfAndBaseTypes(clrBase))
                yield return ancestor;
            foreach (var @interface in TraitsOf(type).OfType<ClrTypeSymbol>())
                yield return @interface;
            yield break;
        }

        yield return type;
        if (type.OriginalDefinition is NamedTypeDefinition { IsRuntimeType: false })
        {
            foreach (var @interface in TraitsOf(type).OfType<ClrTypeSymbol>())
                yield return @interface;
            yield break;
        }

        (Type Type, IReadOnlyDictionary<Type, TypeSymbol> Map)? clr = type switch
        {
            ClrTypeSymbol symbol => (symbol.Type, symbol.GenericMap),
            _ when ClrTypes.BuiltinTypes.TryGetValue(type, out var builtin) => (builtin, new Dictionary<Type, TypeSymbol>()),
            _ => null,
        };
        if (clr is not { } context)
            yield break;

        for (var baseType = context.Type.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (ClrTypes.FromClr(baseType, context.Map, _option) is { } mapped)
                yield return mapped;
        }
        foreach (var @interface in context.Type.GetInterfaces())
        {
            if (ClrTypes.FromClr(@interface, context.Map, _option) is { } mapped)
                yield return mapped;
        }
    }

    /// <summary>T for anything that implements <c>IEnumerable&lt;T&gt;</c> (lists, arrays, strings, LINQ results).</summary>
    private TypeSymbol? ElementTypeOf(TypeSymbol type) =>
        // A multi-dimensional array is only a non-generic IEnumerable, but C#'s foreach still knows its element type.
        type is ClrTypeSymbol { IsArray: true } array ? array.TypeArguments[0] :
        RefStructElementType(type) ??
        SelfAndBaseTypes(type)
            .OfType<ClrTypeSymbol>()
            .FirstOrDefault(t => t.Definition.Type == typeof(IEnumerable<>) && t.TypeArguments.Length == 1)
            ?.TypeArguments[0];

    /// <summary>
    /// A ref struct's items (a span's), which C#'s foreach finds through its <c>GetEnumerator()</c> and the enumerator's
    /// <c>Current</c> (a <c>ref T</c> for a span), as a ref struct can't implement <c>IEnumerable&lt;T&gt;</c>.
    /// </summary>
    private TypeSymbol? RefStructElementType(TypeSymbol type)
    {
        if (type is not ClrTypeSymbol { Type.IsByRefLike: true })
            return null;
        var (clr, map) = ClrContext(type);
        if (clr.GetMethod("GetEnumerator", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance, Type.EmptyTypes) is not { } enumerator ||
            enumerator.ReturnType.GetProperty("Current") is not { PropertyType: var current })
            return null;
        return ClrTypes.FromClr(current.IsByRef ? current.GetElementType()! : current, map, _option);
    }

    private static TypeSymbol ListOf(TypeSymbol element) => ClrTypeSymbol.For(typeof(List<>)).Construct([element]);

    /// <summary><c>[1, 2, 3]</c>: a <c>List&lt;T&gt;</c>, or an array when one is expected. The element type comes from the context or the elements.</summary>
    private BoundExpression BindCollection(CollectionExpressionSyntax syntax, TypeSymbol? expected)
    {
        // The annotation was already reported: `let xs: Bad<int> = [];` shouldn't also complain about the literal.
        if (expected == TypeSymbol.Error && syntax.Elements.IsEmpty)
            return new BoundErrorExpression();
        if (syntax.Elements.Any(e => e is DictionaryEntrySyntax) || DictionaryTypes(expected) is not null)
            return BindDictionary(syntax, expected);

        TypeSymbol? elementType = null;
        TypeSymbol? arrayType = null;
        if (expected is ClrTypeSymbol { IsArray: true, Rank: 1 } array)
        {
            (elementType, arrayType) = (array.TypeArguments[0], array);
        }
        else if (expected is ClrTypeSymbol { TypeArguments.Length: 1 } collection && CollectionTypes.Contains(collection.Definition.Type))
        {
            elementType = collection.TypeArguments[0];
        }

        // Elements that can't be typed on their own (None, null, Ok(…) and Err(…), lambdas, []) take their type from the
        // others, as an annotation would give it: [None, None, Some("ada")] is a List<string?>.
        var bound = new BoundExpression?[syntax.Elements.Length];
        if (elementType is null && syntax.Elements.Any(NeedsContext) && !syntax.Elements.All(NeedsContext))
        {
            for (int i = 0; i < bound.Length; i++)
            {
                if (!NeedsContext(syntax.Elements[i]))
                    bound[i] = BindCollectionElement(syntax.Elements[i], null);
            }
            var typed = bound.OfType<BoundExpression>().Where(e => e.Type != TypeSymbol.Error).Select(SpreadItemType).ToList();
            if (typed.Count > 0 && CommonType(typed, null, out _) is { } common)
                elementType = common;
        }
        var elements = syntax.Elements.Select((e, i) => bound[i] ?? BindCollectionElement(e, elementType)).ToList();
        if (elementType is null)
        {
            if (elements.Count == 0)
            {
                _diagnostics.ReportCannotInferCollection(syntax.Span);
                return new BoundErrorExpression();
            }
            // A spread contributes its item type: `[0, ...ints]` is a List<int>.
            var itemTypes = elements.Select(SpreadItemType).ToList();
            elementType = CommonType(itemTypes, null, out int failed);
            if (elementType is null)
            {
                _diagnostics.ReportIncompatibleElements(syntax.Elements[failed].Span, itemTypes[0], itemTypes[failed]);
                return new BoundErrorExpression();
            }
        }

        var converted = elements.Select((e, i) => ConvertCollectionElement(e, elementType, syntax.Elements[i].Span)).ToImmutableArray();
        return new BoundCollectionExpression(converted, arrayType ?? ListOf(elementType));
    }

    private static readonly HashSet<Type> DictionaryTypeDefinitions = [typeof(Dictionary<,>), typeof(IDictionary<,>), typeof(IReadOnlyDictionary<,>)];

    /// <summary>The key and value types of an expected <c>Dictionary</c>, <c>IDictionary</c> or <c>IReadOnlyDictionary</c>.</summary>
    private static (TypeSymbol Key, TypeSymbol Value)? DictionaryTypes(TypeSymbol? expected) =>
        expected is ClrTypeSymbol { TypeArguments: [var key, var value] } dictionary && DictionaryTypeDefinitions.Contains(dictionary.Definition.Type)
            ? (key, value)
            : null;

    /// <summary>The key and value types of a sequence's items, if they're <c>KeyValuePair</c>s.</summary>
    private (TypeSymbol Key, TypeSymbol Value)? PairTypes(TypeSymbol sequence) =>
        ElementTypeOf(sequence) is ClrTypeSymbol { TypeArguments: [var key, var value] } pair && pair.Definition.Type == typeof(KeyValuePair<,>)
            ? (key!, value!)
            : null;

    /// <summary>
    /// <c>["a": 1, "b": 2]</c>: a <c>Dictionary&lt;K, V&gt;</c>, when there's a <c>key: value</c> entry or a dictionary is
    /// expected, so <c>[]</c> and <c>[...defaults, ...overrides]</c> can be one too. A spread adds another dictionary's
    /// pairs (or any sequence of <c>KeyValuePair</c>s), and a later key replaces an earlier one. K and V come from the
    /// context, or else from the entries and spreads.
    /// </summary>
    private BoundExpression BindDictionary(CollectionExpressionSyntax syntax, TypeSymbol? expected)
    {
        var (keyType, valueType) = DictionaryTypes(expected) is var (k, v) ? (k, v) : ((TypeSymbol?)null, (TypeSymbol?)null);
        var elements = new List<BoundExpression>();
        bool failed = false;
        foreach (var element in syntax.Elements)
        {
            switch (element)
            {
                case DictionaryEntrySyntax entry:
                    elements.Add(new BoundDictionaryEntry(
                        RequireValue(BindExpression(entry.Key, keyType), entry.Key.Span),
                        RequireValue(BindExpression(entry.Value, valueType), entry.Value.Span)));
                    break;
                case SpreadElementSyntax spread:
                {
                    var bound = BindCollectionElement(spread, null);
                    if (bound is BoundSpreadElement && PairTypes(bound.Type) is null)
                    {
                        _diagnostics.ReportDictionaryElement(spread.Source.Span, $"'...' adds another dictionary's entries, so it needs key-value pairs, not '{SpreadItemType(bound)}' items.");
                        bound = new BoundErrorExpression();
                    }
                    elements.Add(bound);
                    break;
                }
                default:
                    BindExpression(element);
                    _diagnostics.ReportDictionaryElement(element.Span, "Every element of a dictionary literal is a 'key: value' entry or a '...' spread.");
                    elements.Add(new BoundErrorExpression());
                    break;
            }
            failed |= elements[^1].Type == TypeSymbol.Error;
        }
        if (failed)
            return new BoundErrorExpression();

        var entries = elements.OfType<BoundDictionaryEntry>().ToList();
        var pairs = elements.OfType<BoundSpreadElement>().Select(s => PairTypes(s.Type)!.Value).ToList();
        if (keyType is null || valueType is null)
        {
            if (elements.Count == 0)
            {
                _diagnostics.ReportCannotInferCollection(syntax.Span);
                return new BoundErrorExpression();
            }
            keyType = CommonDictionaryType([.. entries.Select(e => e.Key.Type), .. pairs.Select(p => p.Key)], syntax);
            valueType = CommonDictionaryType([.. entries.Select(e => e.Value.Type), .. pairs.Select(p => p.Value)], syntax);
            if (keyType is null || valueType is null)
                return new BoundErrorExpression();
        }

        var pairType = ClrTypeSymbol.For(typeof(KeyValuePair<,>)).Construct([keyType, valueType]);
        var keys = new HashSet<object>();
        var converted = new List<BoundExpression>();
        for (int i = 0; i < elements.Count; i++)
        {
            if (elements[i] is BoundDictionaryEntry entry)
            {
                var entrySyntax = (DictionaryEntrySyntax)syntax.Elements[i];
                var key = Convert(entry.Key, keyType, entrySyntax.Key.Span);
                if (ConstantKey(key) is { } constant && !keys.Add(constant))
                    _diagnostics.ReportDuplicateDictionaryKey(entrySyntax.Key.Span, _file.Source.ToString(entrySyntax.Key.Span));
                converted.Add(new BoundDictionaryEntry(key, Convert(entry.Value, valueType, entrySyntax.Value.Span)));
            }
            else if (SpreadItemType(elements[i]) == pairType)
            {
                converted.Add(elements[i]);
            }
            else
            {
                _diagnostics.ReportSpreadElementConversion(syntax.Elements[i].Span, SpreadItemType(elements[i]), pairType);
                converted.Add(new BoundErrorExpression());
            }
        }
        var type = ClrTypeSymbol.For(typeof(Dictionary<,>)).Construct([keyType, valueType]);
        return new BoundDictionaryExpression([.. converted], keyType, valueType, type);
    }

    /// <summary>The common type of a dictionary literal's keys (or values), reporting the first that doesn't fit.</summary>
    private TypeSymbol? CommonDictionaryType(List<TypeSymbol> types, CollectionExpressionSyntax syntax)
    {
        var common = CommonType(types, null, out int failed);
        if (common is null)
            _diagnostics.ReportIncompatibleElements(syntax.Span, types[0], types[failed]);
        return common;
    }

    /// <summary>A key whose value is known when compiling (a literal or constant), to find one written twice.</summary>
    private static object? ConstantKey(BoundExpression key) =>
        ConstantFolding.Value(key) ?? (key is BoundLiteralExpression { Value: string or char or bool } literal ? literal.Value : null);

    /// <summary>An element of a collection literal; <c>...items</c> must be a sequence.</summary>
    private BoundExpression BindCollectionElement(ExpressionSyntax syntax, TypeSymbol? elementType)
    {
        if (syntax is not SpreadElementSyntax spread)
            return RequireValue(BindExpression(syntax, elementType), syntax.Span);

        var source = RequireValue(BindExpression(spread.Source), spread.Source.Span);
        if (source.Type == TypeSymbol.Error)
            return source;
        if (ElementTypeOf(source.Type) is null)
        {
            _diagnostics.ReportSpreadNotEnumerable(spread.Source.Span, source.Type);
            return new BoundErrorExpression();
        }
        return new BoundSpreadElement(source);
    }

    /// <summary>Whether a collection's element needs its type from its context, having none of its own.</summary>
    private static bool NeedsContext(ExpressionSyntax syntax) => syntax switch
    {
        NameExpressionSyntax { Identifier.Text: "None" } => true,
        MemberAccessExpressionSyntax { Target: NameExpressionSyntax { Identifier.Text: "Option" }, Member.Text: "None" } => true,
        CallExpressionSyntax { Callee: NameExpressionSyntax { Identifier.Text: "Ok" or "Err" } } => true,
        NullLiteralExpressionSyntax => true,
        // `x => x * 2` needs its parameter's type; `(x: int) => x + 1` has it.
        LambdaExpressionSyntax lambda => lambda.Parameters.Any(p => p.Type is null),
        CollectionExpressionSyntax { Elements.IsEmpty: true } => true,
        _ => false,
    };

    private TypeSymbol SpreadItemType(BoundExpression element) =>
        element is BoundSpreadElement spread ? ElementTypeOf(spread.Type)! : element.Type;

    /// <summary>
    /// C# converts a spread's items one at a time, so only conversions C# makes itself are allowed:
    /// not the implicit <c>Some</c> or the element-wise tuple conversion Piper adds.
    /// </summary>
    private BoundExpression ConvertCollectionElement(BoundExpression element, TypeSymbol elementType, TextSpan span)
    {
        if (element is not BoundSpreadElement spread)
            return Convert(element, elementType, span);

        var itemType = SpreadItemType(spread);
        if (itemType == elementType || elementType == TypeSymbol.Error ||
            (!elementType.IsOption && elementType is not TupleTypeSymbol && IsConvertible(itemType, elementType)))
            return spread;
        _diagnostics.ReportSpreadElementConversion(span, itemType, elementType);
        return new BoundErrorExpression();
    }

    /// <summary><c>for x in collection</c> over anything that implements <c>IEnumerable&lt;T&gt;</c>.</summary>
    private BoundStatement BindForEach(ForStatementSyntax syntax)
    {
        var collection = RequireValue(BindExpression(syntax.Range), syntax.Range.Span);
        TypeSymbol? elementType;
        if (syntax.Await is { } await)
        {
            // `await for x in stream`: C#'s `await foreach`, over an IAsyncEnumerable<T>.
            CheckAwaitAllowed(await);
            elementType = collection.Type == TypeSymbol.Error ? TypeSymbol.Error : AsyncElementTypeOf(collection.Type);
            if (elementType is null)
                _diagnostics.ReportNotAsyncIterable(syntax.Range.Span, collection.Type);
        }
        else
        {
            elementType = collection.Type == TypeSymbol.Error ? TypeSymbol.Error : ElementTypeOf(collection.Type);
            if (elementType is null)
                _diagnostics.ReportNotIterable(syntax.Range.Span, collection.Type);
        }
        elementType ??= TypeSymbol.Error;

        var outer = _scope;
        _scope = new Scope(outer);
        var variable = Declared(new VariableSymbol(syntax.Variable.Text, elementType, isMutable: false, VariableKind.LoopVariable), syntax.Variable);
        BoundParenthesizedDesignation? deconstruction = null;
        if (syntax.Deconstruction is { } designation)
        {
            // `for (key, value) in dictionary`
            var declared = new List<(VariableSymbol, Token)>();
            deconstruction = BindDesignation(designation, elementType, isMutable: false, VariableKind.LoopVariable, declared);
            DeclareAll(declared);
        }
        else if (!syntax.Variable.IsMissing)
        {
            _scope.TryDeclare(variable);
        }

        var body = BindLoopBody(syntax.Body, syntax.Label, out bool breaks);
        _scope = outer;

        return new BoundForEachStatement(variable, collection, new BoundExpressionStatement(body), deconstruction) { IsAwait = syntax.Await is not null };
    }

    /// <summary><c>array[i]</c>, <c>text[i]</c>, <c>list[i]</c>, <c>dictionary[key]</c>.</summary>
    private BoundExpression BindIndex(IndexExpressionSyntax syntax)
    {
        // `Int[5]`: indexing a type creates an array, as calling one constructs it. `String?[5]` is an array of Nones.
        if (syntax.Target is TryExpressionSyntax { Operand: var operand } && ResolveContainer(operand) is TypeSymbol optionalElement)
            return BindArrayCreation(optionalElement.IsValueType ? _option.Construct([optionalElement]) : optionalElement, syntax);

        switch (ResolveContainer(syntax.Target))
        {
            case TypeSymbol element:
                return BindArrayCreation(element, syntax);
            case ClrTypeGroupSymbol group when NonGenericMember(group) is { } element:
                return BindArrayCreation(element, syntax);
            case ErrorSymbol:
                return BindArgumentsForDiagnostics(syntax.Arguments);
            case (NamespaceSymbol or ClrTypeGroupSymbol) and var container:
                _diagnostics.ReportNotAValue(syntax.Target.Span, container.Name, container is NamespaceSymbol ? "namespace" : "type");
                return BindArgumentsForDiagnostics(syntax.Arguments);
        }

        var target = RequireValue(BindExpression(syntax.Target), syntax.Target.Span);
        if (target.Type == TypeSymbol.Error)
            return BindArgumentsForDiagnostics(syntax.Arguments);

        // `xs[1..3]`, `xs[^1]`: a slice, or an element counted from the end, each the only argument.
        if (syntax.Arguments.Length > 1 && syntax.Arguments.FirstOrDefault(a => a is RangeExpressionSyntax || IsFromEnd(a)) is { } alone)
        {
            _diagnostics.ReportSliceNotAlone(alone.Span);
            // Their operands are still checked, without also reporting each `^` and range as out of place.
            return BindArgumentsForDiagnostics([.. syntax.Arguments.SelectMany(a => a switch
            {
                UnaryExpressionSyntax { Operator.Kind: TokenKind.Caret } caret => [caret.Operand],
                RangeExpressionSyntax range => new[] { range.Start, range.End }.OfType<ExpressionSyntax>(),
                _ => [a],
            })]);
        }
        if (syntax.Arguments is [RangeExpressionSyntax range])
            return BindSlice(target, range, syntax);
        var fromEnd = syntax.Arguments is [UnaryExpressionSyntax { Operator.Kind: TokenKind.Caret } caret] ? caret : null;
        var arguments = fromEnd is null ? syntax.Arguments : [fromEnd.Operand];
        if (fromEnd is not null && !CountsFromEnd(target.Type))
        {
            _diagnostics.ReportCannotCountFromEnd(fromEnd.Operator.Span, target.Type);
            return BindArgumentsForDiagnostics(arguments);
        }

        if (target.Type is ClrTypeSymbol { IsArray: true } array && array.Rank == arguments.Length)
        {
            var element = array.TypeArguments[0];
            var indices = arguments.Select(a => Convert(RequireValue(BindExpression(a, TypeSymbol.Int), a.Span), TypeSymbol.Int, a.Span));
            return new BoundIndexExpression(target, null, FromEnd([.. indices], fromEnd), element);
        }

        if (target.Type.OriginalDefinition is ClassSymbol && BindPiperIndex(target, syntax) is { } piperIndex)
            return piperIndex;

        if (HasClrMembers(target.Type))
        {
            var (clrType, map) = ClrContext(target.Type);
            var indexers = clrType.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(p => p.GetIndexParameters().Length > 0 && p.GetMethod is { IsPublic: true })
                .ToList();
            if (indexers.Count > 0)
            {
                // Counting from the end uses the int indexer, as C# does.
                if (fromEnd is not null)
                    indexers = [.. indexers.Where(p => p.GetIndexParameters() is [{ ParameterType: var parameter }] && parameter == typeof(int))];
                var resolved = ResolveClrOverload(indexers.Select(p => (System.Reflection.MethodBase)p.GetMethod!), target.Type, $"{target.Type}[]", arguments, [], syntax.Span, map);
                if (resolved is not { } chosen)
                    return new BoundErrorExpression();
                var indexer = indexers.First(p => p.GetMethod == chosen.Candidate.Member);
                var value = (chosen.Candidate.ReturnType, chosen.Candidate.ReturnBoundary);
                return FromClrBoundary(new BoundIndexExpression(target, indexer, FromEnd(chosen.Arguments, fromEnd), BoundaryInnerType(value)), value);
            }
        }

        BindArgumentsForDiagnostics(syntax.Arguments);
        _diagnostics.ReportNotIndexable(syntax.Target.Span, target.Type);
        return new BoundErrorExpression();
    }

    /// <summary>
    /// <c>Int[5]</c>, <c>Double[2, 3]</c>: an array of default values. Only for element types whose default isn't
    /// null (numbers, Bool, Char, optionals, .NET structs), since Piper has no null references; a <c>String[]</c> comes
    /// from a collection literal or .NET instead.
    /// </summary>
    private BoundExpression BindArrayCreation(TypeSymbol element, IndexExpressionSyntax syntax)
    {
        var sizes = syntax.Arguments
            .Select(a => Convert(RequireValue(BindExpression(a, TypeSymbol.Int), a.Span), TypeSymbol.Int, a.Span))
            .ToImmutableArray();
        if (element == TypeSymbol.Error)
            return new BoundErrorExpression();
        // `int[]` with no size names the array type; an array is made with its size, `int[3]`.
        if (sizes.IsEmpty)
        {
            _diagnostics.ReportNotAValue(syntax.Span, $"{element}[]", "type (an array is made with its size, as '" + element + "[3]')");
            return new BoundErrorExpression();
        }
        if (!element.IsValueType || element is ClrTypeSymbol { IsGenericDefinition: true } || element is NamedTypeDefinition { IsGeneric: true })
        {
            _diagnostics.ReportNotAValue(syntax.Target.Span, element.Name, "type");
            return new BoundErrorExpression();
        }
        if (!HasNonNullDefault(element))
        {
            _diagnostics.ReportArrayOfNullDefaults(syntax.Span, element, element.OriginalDefinition is RecordSymbol { IsStruct: true, Invariants.IsEmpty: false });
            return new BoundErrorExpression();
        }
        return new BoundArrayCreationExpression(sizes, ClrTypeSymbol.ArrayOf(element, sizes.Length));
    }

    /// <summary>
    /// True if C#'s <c>default</c> of the type is a valid Piper value (not a null reference). A record struct's is when
    /// its fields' are and it has no invariants, which its default (all fields zero) would skip.
    /// </summary>
    private static bool HasNonNullDefault(TypeSymbol type) =>
        type.IsNumeric || type == TypeSymbol.Bool || type == TypeSymbol.Char || type.IsOption ||
        type is ClrTypeSymbol { IsReferenceType: false } ||
        (type is TupleTypeSymbol tuple && tuple.ElementTypes.All(HasNonNullDefault)) ||
        (type.OriginalDefinition is RecordSymbol { IsStruct: true, Invariants.IsEmpty: true } record &&
         record.Fields.All(f => HasNonNullDefault(TypeSubstitution.FieldType(f, type))));

    /// <summary>Assigning a .NET property or indexer: <c>sb.Length = 0</c>, <c>scores["Ada"] += 1</c>.</summary>
    private BoundExpression? BindClrAssignment(AssignmentExpressionSyntax syntax)
    {
        BoundExpression target;
        string name;
        switch (syntax.Target)
        {
            case IndexExpressionSyntax index:
                target = BindIndex(index);
                name = "indexer";
                break;
            case MemberAccessExpressionSyntax member when ResolveContainer(member.Target) is null:
            {
                var receiver = RequireValue(BindExpression(member.Target), member.Target.Span);
                if (receiver.Type == TypeSymbol.Error || member.Member.IsMissing)
                    return new BoundErrorExpression();
                if (FindField(receiver.Type, member.Member.Text) is not null || !HasClrMembers(receiver.Type))
                    return null;
                if (FindClrEvent(receiver.Type, member.Member.Text, System.Reflection.BindingFlags.Instance) is { } instanceEvent)
                    return BindEventAssignment(syntax, receiver, receiver.Type, instanceEvent);
                target = BindClrAccessed(syntax, () => BindClrInstanceMember(receiver, member.Member));
                name = member.Member.Text;
                break;
            }
            // `Console.CancelKeyPress += …`: a static event.
            case MemberAccessExpressionSyntax member when ResolveContainer(member.Target) switch
            {
                TypeSymbol type => type,
                ClrTypeGroupSymbol group => NonGenericMember(group),
                _ => null,
            } is { } container && IsClrBacked(container) && FindClrEvent(container, member.Member.Text, System.Reflection.BindingFlags.Static) is { } staticEvent:
                return BindEventAssignment(syntax, null, container, staticEvent);
            // `Environment.ExitCode = 3`, `Console.ForegroundColor = …`: a .NET type's static property or field.
            case MemberAccessExpressionSyntax member when ResolveContainer(member.Target) switch
            {
                TypeSymbol type => type,
                ClrTypeGroupSymbol group => NonGenericMember(group),
                _ => null,
            } is { } staticContainer && IsClrBacked(staticContainer) &&
                StaticMembers(ClrContext(staticContainer).Type, member.Member.Text).Length > 0:
                target = BindClrAccessed(syntax, () => BindExpression(member));
                name = member.Member.Text;
                break;
            default:
                return null;
        }

        // A .NET `T?` value-type property (`Nullable<T>`, an Option in Piper) is assigned a Nullable, not an Option.
        var nullableValue = target is BoundNullableBoundaryExpression { Kind: NullableBoundaryKind.FromNullableValue };
        if (target is BoundNullableBoundaryExpression boundary)
            target = boundary.Operand;
        if (target.Type == TypeSymbol.Error)
        {
            BindExpression(syntax.Value);
            return new BoundErrorExpression();
        }

        if (target is BoundIndexExpression { PiperIndexer: { HasPrivateSetter: true } privateSet } && _currentClass != privateSet.Owner)
        {
            BindExpression(syntax.Value);
            _diagnostics.ReportPrivateSetter(syntax.Target.Span, "this[]", privateSet.Owner.Name);
            return new BoundErrorExpression();
        }
        if (target is BoundIndexExpression { PiperIndexer: { HasProtectedSetter: true } protectedSet, Target: var indexed } && !CanUseProtected(protectedSet.Owner, indexed))
        {
            BindExpression(syntax.Value);
            _diagnostics.ReportPrivateSetter(syntax.Target.Span, "this[]", protectedSet.Owner.Name, isProtected: true);
            return new BoundErrorExpression();
        }
        bool writable = target switch
        {
            BoundIndexExpression { PiperIndexer: { } piperIndexer } => piperIndexer.Setter is not null,
            BoundIndexExpression { Indexer: null } => true,
            BoundIndexExpression { Indexer: { } indexer } => indexer.SetMethod is { IsPublic: true } || IsWritableRef(indexer),
            BoundClrMemberExpression { Member: System.Reflection.PropertyInfo property } => property.SetMethod is { IsPublic: true },
            BoundClrMemberExpression { Member: System.Reflection.FieldInfo field } => !field.IsInitOnly && !field.IsLiteral,
            _ => false,
        };
        if (!writable)
        {
            BindExpression(syntax.Value);
            _diagnostics.ReportReadOnlyMember(syntax.Target.Span, name);
            return new BoundErrorExpression();
        }
        // A .NET `init` property: only in an object initializer, as Piper can't write the type's constructors.
        if (target is BoundClrMemberExpression { Member: System.Reflection.PropertyInfo initProperty, Receiver: var initReceiver } &&
            IsInitSetter(initProperty) && !IsInitializing(initReceiver))
        {
            BindExpression(syntax.Value);
            _diagnostics.ReportInitOnly(syntax.Target.Span, name, initReceiver?.Type.ToString() ?? initProperty.DeclaringType!.Name, isPiper: false);
            return new BoundErrorExpression();
        }

        var value = RequireValue(BindExpression(syntax.Value, target.Type), syntax.Value.Span);
        if (SyntaxFacts.GetCompoundAssignmentOperator(syntax.Operator.Kind) is not { } compound)
        {
            // None assigned to a .NET property that accepts null.
            if (value.Type.IsOption && value.Type.TypeArguments[0] == target.Type && ClrTypes.IsNullableAtBoundary(target.Type) &&
                target is not BoundIndexExpression { PiperIndexer: not null })
                return new BoundClrAssignmentExpression(target, null, new BoundNullableBoundaryExpression(value, NullableBoundaryKind.ToNullableReference, target.Type));
            var converted = Convert(value, target.Type, syntax.Value.Span);
            if (nullableValue && converted.Type.IsOption)
                converted = new BoundNullableBoundaryExpression(converted, NullableBoundaryKind.ToNullableValue, converted.Type);
            return new BoundClrAssignmentExpression(target, null, converted);
        }

        var kind = Operators.GetBinaryKind(compound)!.Value;
        var resolution = value.Type == TypeSymbol.Error ? null : Operators.ResolveBinary(kind, target.Type, value.Type);
        if (resolution is null || !CompoundResultFits(resolution, target.Type, value))
        {
            if (value.Type != TypeSymbol.Error)
                _diagnostics.ReportUndefinedBinaryOperator(syntax.Operator.Span, syntax.Operator.Text, target.Type, value.Type);
            return new BoundErrorExpression();
        }
        return new BoundClrAssignmentExpression(target, kind, Widen(value, resolution.RightOperandType));
    }

    /// <summary>
    /// How a .NET property being bound is used: read (the default), set by <c>=</c>, or both by <c>+=</c>. A property's
    /// getter or setter can be <c>[Obsolete]</c> on its own (C# 8), so which is reported depends on it.
    /// </summary>
    private (bool Reads, bool Writes) _clrPropertyUse = (true, false);

    /// <summary>The target of an assignment, bound with <see cref="_clrPropertyUse"/> saying how it's used.</summary>
    private BoundExpression BindClrAccessed(AssignmentExpressionSyntax syntax, Func<BoundExpression> bind)
    {
        var outer = _clrPropertyUse;
        _clrPropertyUse = (SyntaxFacts.GetCompoundAssignmentOperator(syntax.Operator.Kind) is not null, true);
        try
        {
            return bind();
        }
        finally
        {
            _clrPropertyUse = outer;
        }
    }

    /// <summary>Whether a .NET setter is an <c>init</c> (C# marks it with a required <c>IsExternalInit</c> modifier).</summary>
    private static bool IsInitAccessor(System.Reflection.MethodInfo setter) =>
        setter.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit");

    private static bool IsInitSetter(System.Reflection.PropertyInfo property) => property.SetMethod is { } setter && IsInitAccessor(setter);

    /// <summary>
    /// A <c>ref T</c> indexer (Span&lt;T&gt;'s), whose item is written through the reference it gives; not a
    /// <c>ref readonly</c> one (ReadOnlySpan&lt;T&gt;'s), which C# marks with <c>IsReadOnlyAttribute</c>.
    /// </summary>
    private static bool IsWritableRef(System.Reflection.PropertyInfo indexer) =>
        indexer.PropertyType.IsByRef && indexer.GetMethod is { IsPublic: true } getter &&
        !getter.ReturnParameter.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute");

    private static System.Reflection.EventInfo? FindClrEvent(TypeSymbol container, string name, System.Reflection.BindingFlags kind) =>
        ClrContext(container).Type.GetEvent(name, System.Reflection.BindingFlags.Public | kind);

    /// <summary>
    /// <c>list.CollectionChanged += handler</c> or <c>-= handler</c>: the handler (a lambda or function) is converted to the
    /// event's delegate type. An event can't be read or assigned otherwise, as in C#.
    /// </summary>
    private BoundExpression BindEventAssignment(AssignmentExpressionSyntax syntax, BoundExpression? receiver, TypeSymbol container, System.Reflection.EventInfo @event)
    {
        var target = (MemberAccessExpressionSyntax)syntax.Target;
        if (ClrTypes.FromClr(@event.EventHandlerType!, ClrContext(container).Map, _option) is not { } handlerType)
        {
            BindExpression(syntax.Value);
            _diagnostics.ReportUnknownMember(target.Member.Span, container, @event.Name);
            return new BoundErrorExpression();
        }

        var handler = RequireValue(BindEventHandler(syntax.Value, handlerType), syntax.Value.Span);
        if (syntax.Operator.Kind is not (TokenKind.PlusEquals or TokenKind.MinusEquals))
        {
            _diagnostics.ReportEventMisused(target.Member.Span, @event.Name);
            return new BoundErrorExpression();
        }
        CheckClrObsolete(target.Member.Span, @event);

        var kind = syntax.Operator.Kind == TokenKind.PlusEquals ? BoundBinaryOperatorKind.Add : BoundBinaryOperatorKind.Subtract;
        return new BoundClrAssignmentExpression(
            new BoundClrMemberExpression(receiver, container, @event, handlerType), kind, Convert(handler, handlerType, syntax.Value.Span));
    }

    // Exceptions

    private static bool IsException(TypeSymbol type) =>
        (type is ClrTypeSymbol clr && typeof(Exception).IsAssignableFrom(clr.Type)) ||
        // A class deriving from Exception: `class NotFound(id: int): Exception("No item {id}")`.
        (type.OriginalDefinition is ClassSymbol @class && typeof(Exception).IsAssignableFrom(@class.ClrBase.Type));

    private BoundExpression BindThrow(ThrowExpressionSyntax syntax)
    {
        var exception = RequireValue(BindExpression(syntax.Exception), syntax.Exception.Span);
        if (exception.Type != TypeSymbol.Error && !IsException(exception.Type))
            _diagnostics.ReportNotAnException(syntax.Exception.Span, exception.Type);
        return new BoundThrowExpression(exception);
    }

    private BoundStatement BindTryCatch(TryStatementSyntax syntax)
    {
        // As in C#: no `yield return` in a try that has a catch, and no `yield` in a catch or finally.
        var (outerReturnForbidden, outerBreakForbidden) = (_yieldReturnForbidden, _yieldBreakForbidden);
        if (syntax.Catches.Length > 0)
            _yieldReturnForbidden ??= "inside a try block that has a catch";
        var body = BindBlock(syntax.Body);
        _yieldReturnForbidden = outerReturnForbidden ?? (syntax.Catches.Length > 0 ? "in a catch block" : null);

        var catches = ImmutableArray.CreateBuilder<BoundCatchClause>();
        var caught = new List<TypeSymbol?>();
        foreach (var clause in syntax.Catches)
        {
            TypeSymbol? exceptionType = null;
            if (clause.Type is not null)
            {
                exceptionType = BindType(clause.Type);
                if (exceptionType != TypeSymbol.Error && !IsException(exceptionType))
                    _diagnostics.ReportNotAnException(clause.Type.Span, exceptionType);
            }
            else if (clause.Name is not null)
            {
                exceptionType = ClrTypeSymbol.For(typeof(Exception));
            }

            // C# rejects a catch that an earlier one already handles completely.
            var exceptionClr = exceptionType is ClrTypeSymbol c ? c.Type : null;
            if (caught.Any(earlier => earlier is null ||
                                      (earlier is ClrTypeSymbol e && (exceptionClr is null ? e.Type == typeof(Exception) : e.Type.IsAssignableFrom(exceptionClr)))))
            {
                _diagnostics.ReportUnreachableCatch(clause.Keyword.Span);
            }
            caught.Add(exceptionType);

            var outer = _scope;
            _scope = new Scope(outer);
            VariableSymbol? variable = null;
            if (clause.Name is { IsMissing: false } name && name.Text != "_")
            {
                variable = Declared(new VariableSymbol(name.Text, exceptionType ?? TypeSymbol.Error, isMutable: false, VariableKind.Local), name);
                _scope.TryDeclare(variable);
            }
            var clauseBody = BindBlock(clause.Body);
            _scope = outer;
            catches.Add(new BoundCatchClause(exceptionType, variable, new BoundExpressionStatement(clauseBody)));
        }

        BoundStatement? @finally = null;
        if (syntax.Finally is not null)
        {
            var outerFinally = _finallyLoopDepth;
            _finallyLoopDepth = _loopDepth;
            _yieldReturnForbidden = outerReturnForbidden ?? "in a finally block";
            _yieldBreakForbidden = outerBreakForbidden ?? "in a finally block";
            @finally = new BoundExpressionStatement(BindBlock(syntax.Finally));
            _finallyLoopDepth = outerFinally;
        }
        (_yieldReturnForbidden, _yieldBreakForbidden) = (outerReturnForbidden, outerBreakForbidden);

        return new BoundTryCatchStatement(new BoundExpressionStatement(body), catches.ToImmutable(), @finally);
    }

    /// <summary><c>defer body;</c>: the body becomes a finally block, so it has a finally's restrictions.</summary>
    private BoundStatement BindDefer(DeferStatementSyntax syntax)
    {
        var (outerFinally, outerReturnForbidden, outerBreakForbidden) = (_finallyLoopDepth, _yieldReturnForbidden, _yieldBreakForbidden);
        _finallyLoopDepth = _loopDepth;
        _yieldReturnForbidden = outerReturnForbidden ?? "in a defer block";
        _yieldBreakForbidden = outerBreakForbidden ?? "in a defer block";
        var body = BindExpression(syntax.Body);
        (_finallyLoopDepth, _yieldReturnForbidden, _yieldBreakForbidden) = (outerFinally, outerReturnForbidden, outerBreakForbidden);
        return new BoundDeferStatement(new BoundExpressionStatement(body));
    }

    /// <summary>
    /// <c>{ a; defer d; b; value }</c> → <c>{ a; T result; try { b; result = value; } finally { d } result }</c>, with
    /// the result variable only when the block has a value. Later defers nest inside, so they run first.
    /// </summary>
    private static (ImmutableArray<BoundStatement> Statements, BoundExpression? Trailing) ApplyDefers(
        ImmutableArray<BoundStatement> statements, BoundExpression? trailing, TypeSymbol type)
    {
        int index = 0;
        while (index < statements.Length && statements[index] is not BoundDeferStatement)
            index++;
        if (index == statements.Length)
            return (statements, trailing);

        var defer = (BoundDeferStatement)statements[index];
        var (rest, restTrailing) = ApplyDefers(statements[(index + 1)..], trailing, type);
        var before = statements[..index].ToBuilder();

        BoundBlockExpression body;
        BoundExpression? result = null;
        if (restTrailing is { Type.IsValueType: true })
        {
            var variable = new VariableSymbol("result", restTrailing.Type, isMutable: true, VariableKind.Temporary);
            before.Add(new BoundVariableDeclaration(variable, null));
            body = new BoundBlockExpression(
                [.. rest, new BoundExpressionStatement(new BoundAssignmentExpression(variable, null, restTrailing))], null, TypeSymbol.Unit);
            result = new BoundVariableExpression(variable);
        }
        else
        {
            body = new BoundBlockExpression(rest, restTrailing, restTrailing?.Type ?? type);
        }
        before.Add(new BoundTryCatchStatement(new BoundExpressionStatement(body), [], defer.Body) { SourceSpan = defer.SourceSpan });
        return (before.ToImmutable(), result);
    }
}
