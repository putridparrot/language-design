using System.Collections.Immutable;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// Error sets: a <c>Result</c>'s error written as some of an enum's variants (<c>Result&lt;T, IssueError.Invalid |
/// IssueError.NoIssue&gt;</c>), or inferred from a function's body (<c>Result&lt;T, _&gt;</c>): each <c>Err(…)</c> it can
/// give back, and each <c>?</c>. A set is checked in Piper and erased to its enum in C# (see <see cref="ErrorSetSymbol"/>).
/// </summary>
public sealed partial class Binder
{
    /// <summary>
    /// The function whose result is being bound, where <c>_</c> may stand for its errors; null elsewhere, and for a public
    /// function, which writes its errors out.
    /// </summary>
    private FunctionDeclarationSyntax? _inferredErrorsFor;

    /// <summary>Why <c>_</c> can't be used in the result being bound, when it can't; null where it can.</summary>
    private string? _inferredErrorsRefused;

    /// <summary>A <c>Result</c>'s error type: a type, <c>_</c>, a variant, or several joined by <c>|</c>.</summary>
    private TypeSymbol BindErrorType(TypeSyntax syntax)
    {
        if (syntax is NamedTypeSyntax { Qualifier.IsEmpty: true, Name.Text: "_", TypeArguments.IsEmpty: true })
        {
            if (_inferredErrorsFor is { } declaration)
            {
                // Only the outermost Result's error is the function's own.
                _inferredErrorsFor = null;
                return new InferredErrorSymbol(declaration);
            }
            _diagnostics.ReportErrorSet(syntax.Span, _inferredErrorsRefused ??
                "'_' stands for the errors a function can give back, worked out from its body: it goes only in a function's result, as in 'fn Parse(text: string) => Result<int, _>'.");
            return TypeSymbol.Error;
        }

        var members = syntax is ErrorSetTypeSyntax set ? set.Members : [syntax];
        // A single type is just that type, as before; only variants, or several members, make a set.
        if (members.Length == 1 && !NamesVariant(members[0], out _, out _))
            return BindValueType(syntax, "type argument");

        var cases = new List<object>();
        foreach (var member in members)
        {
            if (NamesVariant(member, out var @enum, out var variant))
            {
                Record(((NamedTypeSyntax)member).Name, variant!);
                cases.Add(variant!);
            }
            else if (BindValueType(member, "type argument") is var type && type != TypeSymbol.Error)
            {
                cases.Add(type);
            }
            else
            {
                return TypeSymbol.Error;
            }
        }
        if (CombineErrors(cases, out var several) is { } combined)
            return combined;
        _diagnostics.ReportErrorSet(syntax.Span, SeveralTypes(several!));
        return TypeSymbol.Error;
    }

    private static string SeveralTypes(string types) =>
        $"These errors are of several types ({types}). A set of errors from different types comes in a later step; for " +
        "now, use a type they all convert to, such as a trait they implement.";

    /// <summary>
    /// Whether <paramref name="syntax"/> is a variant written as a type, <c>IssueError.Invalid</c>, which only an error
    /// set allows. Resolved quietly: anything else is bound, and reported, as a type.
    /// </summary>
    private bool NamesVariant(TypeSyntax syntax, out EnumSymbol? @enum, out VariantSymbol? variant)
    {
        (@enum, variant) = (null, null);
        if (syntax is not NamedTypeSyntax { Qualifier: [.. var outer, var enumName], Name: var name, TypeArguments.IsEmpty: true })
            return false;
        var enumSyntax = new NamedTypeSyntax(syntax.Span, [.. outer], enumName, []);
        if (Trial(() => ResolveTypeNameCore(enumSyntax), out _) is not EnumSymbol { BuiltinKind: BuiltinEnumKind.None } found ||
            found.FindVariant(name.Text) is not { } named)
            return false;
        Record(enumName, found);
        if (found.IsGeneric)
        {
            _diagnostics.ReportErrorSet(syntax.Span, $"'{found.Name}' is generic, so its variants can't be in an error set yet: use '{found.Name}<…>' itself.");
            return false;
        }
        (@enum, variant) = (found, named);
        return true;
    }

    /// <summary>
    /// The one type <paramref name="cases"/> (variants and types) make: an enum's variants make an <see cref="ErrorSetSymbol"/>,
    /// or the enum when it's there whole. Null, with the types named in <paramref name="several"/>, when they're of several
    /// types, which a later step allows.
    /// </summary>
    private static TypeSymbol? CombineErrors(IEnumerable<object> cases, out string? several)
    {
        several = null;
        var variants = new List<VariantSymbol>();
        var types = new List<TypeSymbol>();
        foreach (var @case in cases)
        {
            switch (@case)
            {
                case VariantSymbol variant:
                    variants.Add(variant);
                    break;
                case ErrorSetSymbol set:
                    variants.AddRange(set.Variants);
                    break;
                case InferredErrorSymbol { Resolved: { } resolved }:
                    if (CombineErrors([resolved], out several) is { } inner)
                        types.Add(inner);
                    else
                        return null;
                    break;
                case TypeSymbol type when type != TypeSymbol.Error:
                    types.Add(type);
                    break;
            }
        }
        // A set held as a type (from another function's result) is its variants.
        foreach (var set in types.OfType<ErrorSetSymbol>().ToList())
        {
            types.Remove(set);
            variants.AddRange(set.Variants);
        }

        var distinct = types.Distinct().ToList();
        var enums = variants.Select(v => v.Enum).Distinct().ToList();
        if (enums.Count == 0 && distinct.Count == 1)
            return distinct[0];
        if (enums.Count == 1 && distinct.All(t => t == enums[0]))
            return distinct.Count == 1 ? enums[0] : ErrorSetSymbol.Create(enums[0], variants);
        if (enums.Count == 0 && distinct.Count == 0)
            return null;
        several = string.Join(", ", enums.Select(e => e.Name).Concat(distinct.Where(t => !enums.Contains(t)).Select(t => t.ToString())));
        return null;
    }

    /// <summary>The <c>_</c> in a function's result, if it has one still to be worked out.</summary>
    private static InferredErrorSymbol? InferredErrors(TypeSymbol type) => type switch
    {
        InferredErrorSymbol inferred => inferred,
        _ => type.TypeArguments.Select(InferredErrors).FirstOrDefault(i => i is not null),
    };

    /// <summary>
    /// Why a function can't have <c>_</c> in its result: it's public, as a library's callers would see its errors change
    /// with its body. Null if it can.
    /// </summary>
    private static string? RefusesInferredErrors(FunctionDeclarationSyntax declaration, TypeSymbol? containingType)
    {
        var exportedType = containingType?.OriginalDefinition switch
        {
            RecordSymbol record => record.Declaration.Public is not null,
            EnumSymbol { Declaration: { } @enum } => @enum.Public is not null,
            ClassSymbol @class => @class.Declaration.Public is not null,
            _ => false,
        };
        if (declaration.Public is not null || (exportedType && declaration.Private is null))
            return $"'{declaration.Name.Text}' is public, part of a library's API, so it writes its errors out: an inferred set would change " +
                   "whenever its body did, and break its callers' matches without its signature changing.";
        return null;
    }

    /// <summary>
    /// The order to bind bodies in: each function whose result has <c>_</c> after those it calls, so its set is known
    /// before its callers are bound (calls are found by name, so this may order more than it needs to). Functions in a
    /// cycle of calls are reported: they write their errors out.
    /// </summary>
    private List<FunctionInfo> OrderForInferredErrors(IReadOnlyList<FunctionInfo> functions)
    {
        var inferring = functions.Where(f => InferredErrors(f.Symbol.ReturnType) is not null).ToList();
        if (inferring.Count == 0)
            return [.. functions];
        var byName = inferring.ToLookup(f => f.Symbol.Name);
        var ordered = new List<FunctionInfo>();
        var state = new Dictionary<FunctionInfo, bool>();   // false: being visited; true: done
        var stack = new List<FunctionInfo>();

        void Visit(FunctionInfo function)
        {
            if (state.TryGetValue(function, out var done))
            {
                if (!done)
                {
                    var cycle = stack.Skip(stack.IndexOf(function)).ToList();
                    foreach (var member in cycle)
                    {
                        var path = string.Join(" → ", cycle.Skip(cycle.IndexOf(member)).Concat(cycle.Take(cycle.IndexOf(member) + 1)).Select(f => f.Symbol.Name));
                        _diagnostics.CurrentSource = member.File.Source;
                        _diagnostics.ReportErrorSet(member.Syntax.Name.Span,
                            $"'{member.Symbol.Name}' calls itself ({path}), so its errors can't be worked out from what it calls: write them out instead of '_'.");
                        InferredErrors(member.Symbol.ReturnType)!.Resolved = TypeSymbol.Error;
                    }
                }
                return;
            }
            state[function] = false;
            stack.Add(function);
            foreach (var callee in CalledNames(function.Syntax).SelectMany(name => byName[name]))
                Visit(callee);
            stack.RemoveAt(stack.Count - 1);
            state[function] = true;
            ordered.Add(function);
        }

        foreach (var function in inferring)
            Visit(function);
        return [.. ordered, .. functions.Where(f => !state.ContainsKey(f))];
    }

    /// <summary>
    /// A local function with <c>_</c> is used before its body is bound (from above it in its block, or from inside
    /// itself), so its errors aren't known yet: reported, and its errors taken as unknown from here on.
    /// </summary>
    private void CheckErrorsWorkedOut(FunctionSymbol function, TextSpan span)
    {
        if (function.IsLocal && InferredErrors(function.ReturnType) is { Resolved: null } inferred)
        {
            _diagnostics.ReportErrorSet(span,
                $"'{function.Name}' is used before its errors are worked out, which is where it's declared, so a call above it, or inside it, " +
                "can't know them. Move it above where it's used, or write its errors out instead of '_'.");
            inferred.Resolved = TypeSymbol.Error;
        }
    }

    private static IEnumerable<string> CalledNames(FunctionDeclarationSyntax declaration) =>
        SyntaxWalker.DescendantsAndSelf(declaration)
            .Select(node => node switch
            {
                NameExpressionSyntax name => name.Identifier.Text,
                MemberAccessExpressionSyntax member => member.Member.Text,
                _ => null,
            })
            .OfType<string>()
            .Distinct();

    /// <summary>
    /// Once a body with <c>_</c> in its result is bound, works out its set from what the body gives back and every
    /// <c>?</c> in it, and puts the set in the function's result in place of <c>_</c>.
    /// </summary>
    private void ResolveInferredErrors(FunctionSymbol function, BoundFunction? bound, FunctionDeclarationSyntax declaration)
    {
        if (InferredErrors(function.ReturnType) is not { Resolved: null } inferred)
            return;
        var cases = new List<object>();
        if (bound is not null)
        {
            foreach (var node in OwnNodes(bound.Body))
            {
                switch (node)
                {
                    case BoundTryExpression { Operand.Type: { IsResult: true } operand }:
                        cases.Add(operand.TypeArguments[1]);
                        break;
                    case BoundReturnStatement { Value: { } value }:
                        GivenBack(value, cases);
                        break;
                }
            }
            if (bound.Body is BoundBlockExpression { Trailing: { } trailing })
                GivenBack(trailing, cases);
        }
        cases.RemoveAll(c => c == inferred);

        TypeSymbol resolved;
        if (cases.Count == 0)
        {
            _diagnostics.ReportNeverFails(declaration.Name.Span, function.Name);
            resolved = ClrTypeSymbol.For(typeof(object));
        }
        else if (CombineErrors(cases, out var several) is { } combined)
        {
            resolved = combined;
        }
        else
        {
            _diagnostics.ReportErrorSet(declaration.Name.Span, $"'{function.Name}' can fail with errors of several types ({several}). " +
                "A set of errors from different types comes in a later step; for now, write a type they all convert to, such as a trait they implement.");
            resolved = TypeSymbol.Error;
        }
        inferred.Resolved = resolved;
        function.ReturnType = ReplaceInferred(function.ReturnType, inferred, resolved);
        function.BodyReturnType = ReplaceInferred(function.BodyReturnType, inferred, resolved);
    }

    /// <summary>
    /// The nodes of a body that are its own: not those of a lambda or local function in it, whose `return`s and `?`s
    /// are theirs.
    /// </summary>
    private static IEnumerable<BoundNode> OwnNodes(BoundNode node)
    {
        yield return node;
        foreach (var child in BoundTreeWalker.Children(node))
        {
            if (child is BoundLambdaExpression or BoundLocalFunctionStatement)
                continue;
            foreach (var descendant in OwnNodes(child))
                yield return descendant;
        }
    }

    /// <summary>What a value the function gives back can fail with: its Err's variant, or its Result's error.</summary>
    private static void GivenBack(BoundExpression value, List<object> cases)
    {
        switch (value)
        {
            case BoundConversionExpression conversion:
                GivenBack(conversion.Expression, cases);
                break;
            case BoundVariantCreationExpression { Variant: { Name: "Err", Enum.BuiltinKind: BuiltinEnumKind.Result }, Arguments: [var error] }:
                var argument = error is BoundConversionExpression converted ? converted.Expression : error;
                cases.Add(argument is BoundVariantCreationExpression { Variant: { Enum.BuiltinKind: BuiltinEnumKind.None } variant } ? variant : argument.Type);
                break;
            case BoundVariantCreationExpression { Variant.Enum.BuiltinKind: BuiltinEnumKind.Result }:
                break;
            case BoundIfExpression @if:
                GivenBack(@if.Then, cases);
                if (@if.Else is { } otherwise)
                    GivenBack(otherwise, cases);
                break;
            case BoundConditionalExpression conditional:
                GivenBack(conditional.WhenTrue, cases);
                GivenBack(conditional.WhenFalse, cases);
                break;
            case BoundMatchExpression match:
                foreach (var arm in match.Arms)
                    GivenBack(arm.Body, cases);
                break;
            case BoundBlockExpression { Trailing: { } trailing }:
                GivenBack(trailing, cases);
                break;
            case { Type: { IsResult: true } type }:
                cases.Add(type.TypeArguments[1]);
                break;
        }
    }

    /// <summary><paramref name="type"/> with <paramref name="inferred"/> replaced by <paramref name="resolved"/>, at any depth.</summary>
    private static TypeSymbol ReplaceInferred(TypeSymbol type, InferredErrorSymbol inferred, TypeSymbol resolved)
    {
        if (type == inferred)
            return resolved;
        if (type.TypeArguments.IsEmpty || InferredErrors(type) is null)
            return type;
        var arguments = type.TypeArguments.Select(a => ReplaceInferred(a, inferred, resolved)).ToImmutableArray();
        if (arguments.Contains(TypeSymbol.Error))
            return TypeSymbol.Error;
        return type switch
        {
            ConstructedTypeSymbol constructed => constructed.Definition.Construct(arguments),
            ClrTypeSymbol { Definition: { } definition } => definition.Construct(arguments),
            _ => type,
        };
    }

    /// <summary>
    /// Conversions an error set allows, which cost nothing as a set is its enum in C#: a set to its enum, to a set with
    /// all its variants, or to what its enum converts to; and a <c>Result</c> whose error is one of these to the other.
    /// While a body with <c>_</c> is bound, any error converts to its <c>_</c>.
    /// </summary>
    private bool IsErrorSetConversion(TypeSymbol from, TypeSymbol to)
    {
        if (to is InferredErrorSymbol { Resolved: null })
            return true;
        if (to is InferredErrorSymbol { Resolved: { } resolvedTo })
            return from == resolvedTo || IsConvertible(from, resolvedTo);
        if (from is InferredErrorSymbol { Resolved: { } resolvedFrom })
            return resolvedFrom == to || IsConvertible(resolvedFrom, to);
        if (from is ErrorSetSymbol set)
        {
            return to switch
            {
                ErrorSetSymbol wider => wider.Enum == set.Enum && set.Variants.All(wider.Variants.Contains),
                _ => to == set.Enum || IsConvertible(set.Enum, to),
            };
        }
        // Any Result the body gives back, while its `_` is being worked out.
        if (from.IsResult && to.IsResult && to.TypeArguments[1] is InferredErrorSymbol { Resolved: null } && from.TypeArguments[0] == to.TypeArguments[0])
            return true;
        // Through a Task, ValueTask or Option, which nothing is written into once made: the same C# type, its errors
        // widened (Task<Result<T, IssueError.Invalid>> to Task<Result<T, IssueError>>). Not a List, which could then be
        // given an error its own type says it can't hold.
        if (from != to && IsReadOnlyWrapper(from) && from.OriginalDefinition == to.OriginalDefinition &&
            from.TypeArguments is [var fromValue] && to.TypeArguments is [var toValue] && fromValue != toValue &&
            IsErrorSetConversion(fromValue, toValue))
            return true;
        // Result<T, IssueError.Invalid> to Result<T, IssueError>: the same C# type.
        return from.IsResult && to.IsResult && from.TypeArguments[0] == to.TypeArguments[0] &&
               from.TypeArguments[1] != to.TypeArguments[1] &&
               (from.TypeArguments[1] is ErrorSetSymbol or InferredErrorSymbol || to.TypeArguments[1] is ErrorSetSymbol or InferredErrorSymbol) &&
               Erased(from.TypeArguments[1]) == Erased(to.TypeArguments[1]) &&
               IsConvertible(from.TypeArguments[1], to.TypeArguments[1]);
    }

    private static bool IsReadOnlyWrapper(TypeSymbol type) =>
        type.IsOption ||
        type is ClrTypeSymbol { Definition.Type: var definition } && (definition == typeof(Task<>) || definition == typeof(ValueTask<>));

    /// <summary>What an error type is in C#: a set is its enum.</summary>
    private static TypeSymbol? Erased(TypeSymbol type) => type switch
    {
        ErrorSetSymbol set => set.Enum,
        InferredErrorSymbol { Resolved: { } resolved } => Erased(resolved),
        InferredErrorSymbol => null,
        _ => type,
    };
}
