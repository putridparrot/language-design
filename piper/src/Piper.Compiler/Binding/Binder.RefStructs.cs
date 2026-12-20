using System.Reflection;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// The rules for ref structs (<c>Span&lt;T&gt;</c>, <c>ReadOnlySpan&lt;T&gt;</c>, <c>Utf8JsonReader</c>), as C#'s, reported
/// as Piper errors (PIP0426) rather than left for the generated C# to fail. A ref struct lives only on the stack, so it
/// can't be kept anywhere that might outlive the call it's in:
/// <list type="bullet">
/// <item>a field of a record, class or enum variant;</item>
/// <item>a type argument (a <c>List</c>'s, an Option's, a <c>Task</c>'s, a generic function's), a tuple's element or an
/// array's item, unless the .NET type parameter allows one (<c>Func&lt;T, TResult&gt;</c>'s do);</item>
/// <item>used by a lambda or local function from outside it;</item>
/// <item>a parameter of an <c>async fn</c> or iterator, or one of their locals used after an <c>await</c> or
/// <c>yield</c> that follows where it was made;</item>
/// <item>boxed: given as <c>object</c> or an interface, printed, or put in a <c>$"…"</c> hole (a span of chars aside).</item>
/// </list>
/// And <c>==</c> on two is an error: C#'s asks whether they're the same memory, not whether they hold the same items.
/// </summary>
public sealed partial class Binder
{
    private static bool IsRefStruct(TypeSymbol type) => type is ClrTypeSymbol { Type.IsByRefLike: true };

    /// <summary>A ref struct inside <paramref name="type"/> where one can't be (not <paramref name="type"/> itself), if any.</summary>
    private static TypeSymbol? RefStructInside(TypeSymbol type)
    {
        var arguments = type is TupleTypeSymbol tuple ? tuple.ElementTypes : type.TypeArguments;
        var parameters = type is ClrTypeSymbol { IsArray: false, Definition.Type: { IsGenericTypeDefinition: true } definition }
            ? definition.GetGenericArguments()
            : null;
        for (int i = 0; i < arguments.Length; i++)
        {
            var argument = arguments[i];
            if (IsRefStruct(argument) && !(parameters is not null && i < parameters.Length && AllowsRefStruct(parameters[i])))
                return argument;
            if (RefStructInside(argument) is { } inner)
                return inner;
        }
        return null;
    }

    private static bool AllowsRefStruct(Type parameter) =>
        parameter.IsGenericParameter && parameter.GenericParameterAttributes.HasFlag(GenericParameterAttributes.AllowByRefLike);

    /// <summary>What to use instead of a span where it can't go: its Memory, which can be kept.</summary>
    private static string Instead(TypeSymbol type) => type is ClrTypeSymbol { Definition.Type: var definition, TypeArguments: [var element] }
        ? definition == typeof(Span<>) ? $"; a Memory<{element}> can be" : definition == typeof(ReadOnlySpan<>) ? $"; a ReadOnlyMemory<{element}> can be" : ""
        : "";

    private const string Stack = "a ref struct lives only on the stack";

    private void CheckRefStructs(IEnumerable<TypeSymbol> types, IEnumerable<BoundFunction> functions)
    {
        foreach (var type in types)
            CheckRefStructFields(type);
        foreach (var function in functions)
        {
            if (function.Symbol.DeclaringFile is not { } file)
                continue;
            _diagnostics.CurrentSource = file;
            CheckRefStructs(function);
        }
    }

    private void CheckRefStructFields(TypeSymbol type)
    {
        if (type.DeclaringFile is not { } file)
            return;
        _diagnostics.CurrentSource = file;
        void Field(string name, TypeSymbol fieldType, TextSpan span, string of)
        {
            if (IsRefStruct(fieldType) || RefStructInside(fieldType) is not null)
                _diagnostics.ReportRefStruct(span,
                    $"'{name}' can't be a {(IsRefStruct(fieldType) ? fieldType : RefStructInside(fieldType))}: {Stack}, so it can't be a field of {of}{Instead(fieldType)}.");
        }
        switch (type)
        {
            case RecordSymbol record:
                foreach (var syntax in record.Declaration.Fields)
                {
                    if (record.Fields.FirstOrDefault(f => f.Name == syntax.Name.Text) is { } field)
                        Field(field.Name, field.Type, syntax.Type.Span, record.IsNewtype ? "a newtype" : "a record");
                }
                break;
            case ClassSymbol @class:
                foreach (var syntax in @class.Declaration.Fields)
                {
                    if (@class.Fields.Concat(@class.StaticFields).FirstOrDefault(f => f.Name == syntax.Name.Text) is { } field)
                        Field(field.Name, field.Type, syntax.Type?.Span ?? syntax.Name.Span, "a class");
                }
                // Its primary constructor's parameters, kept for its methods.
                for (int i = 0; i < @class.Parameters.Length && i < @class.Declaration.Parameters.Length; i++)
                    Field(@class.Parameters[i].Name, @class.Parameters[i].Type, @class.Declaration.Parameters[i].Type.Span, "a class (its parameters are kept for its methods)");
                break;
            case EnumSymbol { Declaration: { } declaration } @enum:
                foreach (var variant in @enum.Variants)
                {
                    if (declaration.Variants.FirstOrDefault(v => v.Name.Text == variant.Name) is not { } syntax)
                        continue;
                    foreach (var fieldSyntax in syntax.Fields)
                    {
                        if (variant.Fields.FirstOrDefault(f => f.Name == fieldSyntax.Name.Text) is { } field)
                            Field(field.Name, field.Type, fieldSyntax.Type.Span, "an enum variant");
                    }
                }
                break;
        }
    }

    private void CheckRefStructs(BoundFunction function)
    {
        var symbol = function.Symbol;
        var declaration = symbol.Declaration;
        bool resumable = symbol.IsAsync || symbol.IteratorElementType is not null;
        // Types the signature has been reported for, which values of them in the body aren't again.
        var signature = new HashSet<TypeSymbol>();

        // Its signature.
        for (int i = 0; i < symbol.Parameters.Length; i++)
        {
            var parameter = symbol.Parameters[i];
            var span = declaration is not null && i < declaration.Parameters.Length ? declaration.Parameters[i].Type.Span : declaration?.Name.Span;
            if (span is not { } at)
                continue;
            if (RefStructInside(parameter.Type) is { } inside)
            {
                _diagnostics.ReportRefStruct(at, CantHold(parameter.Type, inside));
                signature.Add(parameter.Type);
            }
            else if (IsRefStruct(parameter.Type) && resumable)
                _diagnostics.ReportRefStruct(at,
                    $"'{parameter.Name}' is a {parameter.Type}, which {(symbol.IsAsync ? "an async function" : "an iterator")} can't take: {Stack}, and its parameters are kept across each {(symbol.IsAsync ? "'await'" : "'yield'")}{Instead(parameter.Type)}.");
        }
        if (declaration?.ReturnType is { } returned && RefStructInside(symbol.ReturnType) is { } inResult)
        {
            _diagnostics.ReportRefStruct(returned.Span, CantHold(symbol.ReturnType, inResult));
            signature.Add(symbol.ReturnType);
        }

        var nodes = BoundTreeWalker.DescendantsAndSelf(function.Body).ToList();
        CheckRefStructValues(function.Body, signature);
        foreach (var node in nodes)
        {
            switch (node)
            {
                case BoundLambdaExpression lambda:
                    CheckCaptures(lambda.Body, symbol.Parameters, function.Body);
                    if (lambda.IsAsync)
                        CheckResumes(lambda.Body, "'await'");
                    break;
                case BoundLocalFunctionStatement local:
                    CheckCaptures(local.Function.Body, symbol.Parameters, function.Body);
                    break;
            }
        }
        if (symbol.IsAsync)
            CheckResumes(function.Body, "'await'");
        else if (symbol.IteratorElementType is not null)
            CheckResumes(function.Body, "'yield'");
    }

    /// <summary>Each value's type, boxing, generic calls and <c>==</c>: reported once, at the outermost expression that's wrong.</summary>
    private void CheckRefStructValues(BoundNode body, HashSet<TypeSymbol> signature)
    {
        var reported = new HashSet<BoundNode>(ReferenceEqualityComparer.Instance);
        void Report(BoundNode node, string message)
        {
            if (node.SourceSpan is { } span && reported.Add(node))
                _diagnostics.ReportRefStruct(span, message);
        }

        void Visit(BoundNode node)
        {
            if (node is BoundExpression expression && expression is not BoundVariableExpression && RefStructInside(expression.Type) is { } inside &&
                expression.SourceSpan is not null)
            {
                if (!signature.Contains(expression.Type))
                    Report(expression, CantHold(expression.Type, inside));
                return;
            }
            switch (node)
            {
                case BoundCallExpression call:
                    if (call.Function == BuiltinFunctions.Print || call.Function == BuiltinFunctions.PrintLine || call.Function == BuiltinFunctions.AssertEqual)
                    {
                        if (call.Arguments.FirstOrDefault(a => IsRefStruct(a.Type)) is { } printed)
                            Report(printed, $"{call.Function.Name} can't take a {printed.Type}: {Stack}, so it can't be boxed to an object. Give it '.ToString()' or '.ToArray()'.");
                    }
                    else
                    {
                        if (call.TypeArguments.FirstOrDefault(IsRefStruct) is { } typeArgument)
                            Report(call, $"'{call.Function.Name}' can't take a {typeArgument} for a type parameter: {Stack}, and a Piper function's type parameters don't allow one.");
                        CheckBoxing(call.Arguments, call.Function.Parameters.Select(p => (TypeSymbol?)p.Type).ToList(), Report);
                    }
                    break;
                case BoundClrInvocationExpression invocation:
                    CheckClrRefStructs(invocation, Report);
                    break;
                case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals } comparison
                    when IsRefStruct(comparison.Left.Type) || IsRefStruct(comparison.Right.Type):
                    Report(comparison, SameMemory(comparison.Left.Type, comparison.Operator == BoundBinaryOperatorKind.Equals ? "==" : "!="));
                    break;
                case BoundInterpolatedStringExpression interpolated:
                    foreach (var part in interpolated.Parts)
                    {
                        if (IsRefStruct(part.Type) && !IsCharSpan(part.Type))
                            Report(part, $"A {part.Type} can't be in a $\"…\" hole: {Stack}, so it can't be boxed to be formatted. Give it '.ToString()' or '.ToArray()'.");
                    }
                    break;
            }
            foreach (var child in BoundTreeWalker.Children(node))
                Visit(child);
        }

        Visit(body);
    }

    private static string CantHold(TypeSymbol type, TypeSymbol inside) =>
        $"'{type}' can't hold a {inside}: {Stack}, so it can't be a type argument, a tuple's element, an Option or an array's item{Instead(inside)}.";

    private static string SameMemory(TypeSymbol type, string op) =>
        $"'{op}' on a {type} asks whether two spans are the same memory, not whether they hold the same items: write " +
        (op == "==" ? "'a.SequenceEqual(b)'" : "'!a.SequenceEqual(b)'") + ".";

    private static bool IsCharSpan(TypeSymbol type) =>
        type is ClrTypeSymbol { Definition.Type: var definition, TypeArguments: [var element] } &&
        (definition == typeof(Span<>) || definition == typeof(ReadOnlySpan<>)) && element == TypeSymbol.Char;

    /// <summary>A ref struct given where its parameter isn't one: as <c>object</c> or an interface, which would box it.</summary>
    private static void CheckBoxing(IReadOnlyList<BoundExpression> arguments, IReadOnlyList<TypeSymbol?> parameters, Action<BoundNode, string> report)
    {
        for (int i = 0; i < arguments.Count && i < parameters.Count; i++)
        {
            var argument = WithoutConversion(arguments[i]);
            if (IsRefStruct(argument.Type) && parameters[i] is { } parameter && parameter != TypeSymbol.Error && !IsRefStruct(parameter) &&
                parameter is not TypeParameterSymbol)
                report(argument, $"A {argument.Type} can't be given as a '{parameter}': {Stack}, so it can't be boxed to an object or an interface.");
        }
    }

    private static BoundExpression WithoutConversion(BoundExpression expression) =>
        expression is BoundConversionExpression conversion ? WithoutConversion(conversion.Expression) : expression;

    private void CheckClrRefStructs(BoundClrInvocationExpression invocation, Action<BoundNode, string> report)
    {
        if (invocation.Member is MethodInfo { IsSpecialName: true, Name: "op_Equality" or "op_Inequality" } op && op.DeclaringType is { IsByRefLike: true })
        {
            report(invocation, SameMemory(ClrTypeSymbol.For(op.DeclaringType), op.Name == "op_Equality" ? "==" : "!="));
            return;
        }
        // A generic method's type parameters, unless they allow one (`allows ref struct`).
        if (invocation.Member is MethodInfo { IsGenericMethod: true } generic && !invocation.TypeArguments.IsDefaultOrEmpty)
        {
            var parameters = generic.GetGenericMethodDefinition().GetGenericArguments();
            for (int i = 0; i < invocation.TypeArguments.Length && i < parameters.Length; i++)
            {
                if (IsRefStruct(invocation.TypeArguments[i]) && !AllowsRefStruct(parameters[i]))
                {
                    report(invocation, $"'{generic.Name}' can't take a {invocation.TypeArguments[i]} for its type parameter '{parameters[i].Name}': {Stack}, and it doesn't allow one.");
                    return;
                }
            }
        }
        // An extension method's receiver is its first argument, so arguments and parameters line up (by name, if named).
        var declared = invocation.Member.GetParameters();
        for (int i = 0; i < invocation.Arguments.Length; i++)
        {
            var name = invocation.ArgumentNames.IsDefaultOrEmpty || i >= invocation.ArgumentNames.Length ? null : invocation.ArgumentNames[i];
            if ((name is null ? (i < declared.Length ? declared[i] : null) : declared.FirstOrDefault(p => p.Name == name)) is not { } info)
                continue;
            var argument = WithoutConversion(invocation.Arguments[i]);
            var parameter = info.ParameterType;
            if (parameter.IsByRef)
                parameter = parameter.GetElementType()!;
            if (IsRefStruct(argument.Type) && !parameter.IsByRefLike && !parameter.IsGenericParameter && !parameter.ContainsGenericParameters)
                report(argument, $"A {argument.Type} can't be given as a '{parameter.Name}': {Stack}, so it can't be boxed to an object or an interface.");
        }
    }

    /// <summary>
    /// A lambda's or local function's use of a ref struct from outside it, which it would have to keep: one of the
    /// enclosing function's parameters, or a variable declared or used outside the lambda.
    /// </summary>
    private void CheckCaptures(BoundNode body, IEnumerable<VariableSymbol> outerParameters, BoundNode outer)
    {
        var inner = BoundTreeWalker.DescendantsAndSelf(body).ToHashSet(ReferenceEqualityComparer.Instance);
        var outside = BoundTreeWalker.DescendantsAndSelf(outer).Where(n => !inner.Contains(n)).ToList();
        var from = outside.OfType<BoundVariableDeclaration>().Select(d => d.Variable)
            .Concat(outside.OfType<BoundVariableExpression>().Select(v => v.Variable))
            .Concat(outerParameters)
            .ToHashSet();
        var reported = new HashSet<VariableSymbol>();
        foreach (var use in inner.OfType<BoundVariableExpression>())
        {
            if (IsRefStruct(use.Variable.Type) && from.Contains(use.Variable) && use.SourceSpan is { } span && reported.Add(use.Variable))
                _diagnostics.ReportRefStruct(span,
                    $"'{use.Variable.Name}' is a {use.Variable.Type}, which a lambda or local function can't use from outside it: {Stack}, and the lambda might run later. Pass it as a parameter instead.");
        }
    }

    /// <summary>
    /// In an async function or iterator, a ref struct used after an <c>await</c> (or <c>yield</c>) that follows where it was
    /// made, or in a loop that resumes with it; and a <c>for</c> over one with an <c>await</c> inside.
    /// </summary>
    private void CheckResumes(BoundNode body, string what)
    {
        // A lambda's body is checked on its own.
        var nodes = Outside(body).ToList();
        var resumes = nodes.Where(n => what == "'await'" ? n is BoundAwaitExpression : n is BoundYieldStatement)
            .Select(n => n.SourceSpan).OfType<TextSpan>().ToList();
        if (resumes.Count == 0)
            return;
        var loops = nodes.Where(n => n is BoundWhileStatement or BoundForStatement or BoundForEachStatement).ToList();
        var declared = nodes.OfType<BoundVariableDeclaration>().Where(d => IsRefStruct(d.Variable.Type) && d.SourceSpan is not null).ToList();
        foreach (var declaration in declared)
        {
            var made = declaration.SourceSpan!.Value;
            var uses = nodes.OfType<BoundVariableExpression>().Where(u => u.Variable == declaration.Variable && u.SourceSpan is not null).ToList();
            var after = uses.FirstOrDefault(u => resumes.Any(r => r.Start > made.End && u.SourceSpan!.Value.Start >= r.End) ||
                loops.Any(loop => loop.SourceSpan is { } around && !Within(made, around) && Within(u.SourceSpan!.Value, around) &&
                                  resumes.Any(r => Within(r, around))));
            if (after is not null)
                _diagnostics.ReportRefStruct(after.SourceSpan!.Value,
                    $"'{declaration.Variable.Name}' is a {declaration.Variable.Type}, which can't be kept across {(what == "'await'" ? "an" : "a")} {what}: {Stack}, and " +
                    $"{(what == "'await'" ? "an async function's" : "an iterator's")} locals are moved off it there. Make it again after the {what}{Instead(declaration.Variable.Type)}.");
        }
        foreach (var loop in nodes.OfType<BoundForEachStatement>())
        {
            if (IsRefStruct(loop.Collection.Type) && loop.SourceSpan is { } around && resumes.Any(r => Within(r, around)) && loop.Collection.SourceSpan is { } collection)
                _diagnostics.ReportRefStruct(collection,
                    $"A 'for' over a {loop.Collection.Type} can't have {(what == "'await'" ? "an" : "a")} {what} inside: {Stack}, and so does what goes through it. Loop over an array instead.");
        }

        static bool Within(TextSpan inner, TextSpan outer) => inner.Start >= outer.Start && inner.End <= outer.End;

        static IEnumerable<BoundNode> Outside(BoundNode node)
        {
            yield return node;
            foreach (var child in BoundTreeWalker.Children(node))
            {
                if (child is BoundLambdaExpression or BoundLocalFunctionStatement)
                    continue;
                foreach (var descendant in Outside(child))
                    yield return descendant;
            }
        }
    }
}
