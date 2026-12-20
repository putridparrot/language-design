using System.Collections.Immutable;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// Error sets: a <c>Result</c>'s error written as some of an enum's variants (<c>Result&lt;T, IssueError.Invalid |
/// IssueError.NoIssue&gt;</c>) or several types (<c>StockError | PaymentError</c>), or inferred from a function's body
/// (<c>Result&lt;T, _&gt;</c>): each <c>Err(…)</c> it can give back, and each <c>?</c>. A set is checked in Piper and
/// erased in C#: to its enum, or to a trait or <c>object</c> (see <see cref="ErrorSetSymbol"/> and <see cref="ErrorUnionSymbol"/>).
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
                if (ContainsTypeParameter(type))
                {
                    _diagnostics.ReportErrorSet(member.Span,
                        $"'{type}' depends on a type parameter, so it can't be in a set of errors yet: use one type for the error.");
                    return TypeSymbol.Error;
                }
                cases.Add(type);
            }
            else
            {
                return TypeSymbol.Error;
            }
        }
        return CombineErrors(cases) ?? TypeSymbol.Error;
    }

    private static bool ContainsTypeParameter(TypeSymbol type) =>
        type is TypeParameterSymbol || type.TypeArguments.Any(ContainsTypeParameter);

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
    /// The one type <paramref name="cases"/> (variants and types) make. An enum's variants make an <see cref="ErrorSetSymbol"/>,
    /// or the enum when it's there whole; errors of several types make an <see cref="ErrorUnionSymbol"/>, without a member
    /// that converts to another (<c>StockError | AppError</c>, where StockError is an AppError, is AppError). Null when
    /// there are none.
    /// </summary>
    private TypeSymbol? CombineErrors(IEnumerable<object> cases)
    {
        var variants = new List<VariantSymbol>();
        var types = new List<TypeSymbol>();
        void Add(object @case)
        {
            switch (@case)
            {
                case VariantSymbol variant:
                    variants.Add(variant);
                    break;
                case ErrorSetSymbol set:
                    variants.AddRange(set.Variants);
                    break;
                case ErrorUnionSymbol union:
                    foreach (var member in union.Members)
                        Add(member);
                    break;
                case InferredErrorSymbol { Resolved: { } resolved }:
                    Add(resolved);
                    break;
                case InferredErrorSymbol:
                    break;
                case TypeSymbol type when type != TypeSymbol.Error:
                    types.Add(type);
                    break;
            }
        }
        foreach (var @case in cases)
            Add(@case);

        // Each enum once: whole if it's there as a type, otherwise the variants found.
        var members = types.Distinct().ToList();
        foreach (var @enum in variants.Select(v => v.Enum).Distinct())
        {
            if (!members.Contains(@enum))
                members.Add(ErrorSetSymbol.Create(@enum, variants.Where(v => v.Enum == @enum)));
        }
        var kept = new List<TypeSymbol>();
        foreach (var member in members)
        {
            if (kept.Any(k => KeepsValue(member, k)))
                continue;
            kept.RemoveAll(k => KeepsValue(k, member));
            kept.Add(member);
        }
        return kept.Count switch
        {
            0 => null,
            1 => kept[0],
            _ => ErrorUnionSymbol.Create(kept, ErasureOf(kept)),
        };
    }

    /// <summary>
    /// What a set of several types is in C#: the one Piper trait every member implements, most specific first (a trait
    /// that inherits another is chosen over it), so values convert to it as they are; otherwise <c>object</c>. Only when
    /// every member is a Piper type (or trait), as builtin and .NET types reach traits through wrappers.
    /// </summary>
    private TypeSymbol ErasureOf(IReadOnlyList<TypeSymbol> members)
    {
        var @object = ClrTypeSymbol.For(typeof(object));
        static TypeSymbol Own(TypeSymbol member) => member is ErrorSetSymbol set ? set.Enum : member;
        if (!members.All(m => m.IsTrait || Own(m).OriginalDefinition is RecordSymbol or ClassSymbol or EnumSymbol { BuiltinKind: BuiltinEnumKind.None }))
            return @object;
        var common = members.Select(m => TraitsOf(Own(m)).Where(t => t.IsTrait).ToHashSet())
            .Aggregate((all, next) => { all.IntersectWith(next); return all; });
        var specific = common.Where(t => !common.Any(other => other != t && TraitsOf(other).Contains(t))).ToList();
        return specific.Count == 1 ? specific[0] : @object;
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
        // Another function's Task given back as it is: its errors count, and its C# type is checked once the set is known.
        var tasks = cases.OfType<GivenTask>().ToList();
        cases.RemoveAll(c => c is GivenTask);
        cases.AddRange(tasks.Select(t => t.Error).Where(e => e != inferred));

        TypeSymbol resolved;
        if (CombineErrors(cases) is { } combined)
        {
            resolved = combined;
        }
        else
        {
            if (!cases.Contains(TypeSymbol.Error))
                _diagnostics.ReportNeverFails(declaration.Name.Span, function.Name);
            resolved = ClrTypeSymbol.For(typeof(object));
        }
        inferred.Resolved = resolved;
        function.ReturnType = ReplaceInferred(function.ReturnType, inferred, resolved);
        function.BodyReturnType = ReplaceInferred(function.BodyReturnType, inferred, resolved);
        // A Task can't be remade as a Result is, so one whose errors are another type in C# than the set's is reported:
        // two Tasks failing in different types make a set of several, erased to a trait or object.
        if (resolved != TypeSymbol.Error && tasks.FirstOrDefault(t => !SameInCSharp(t.Task, function.ReturnType)) is { } different)
        {
            _diagnostics.ReportErrorSet(declaration.Name.Span,
                $"'{function.Name}' gives back a '{different.Task}' as a '{function.ReturnType}', another type in C#, where a set " +
                "of several types is a trait or object, and a Task can't be remade as a Result can. Make it async and await " +
                "what it gives back, or write its errors out.");
        }
    }

    /// <summary>A Task (or ValueTask) of a Result that a function gives back as it is, with its Result's error.</summary>
    private sealed record GivenTask(TypeSymbol Task, TypeSymbol Error);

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
            // A function that isn't async gives back another's Task (or ValueTask): what its Result can fail with.
            case { Type: ClrTypeSymbol { TypeArguments: [{ IsResult: true } result] } task } when IsReadOnlyWrapper(task):
                cases.Add(new GivenTask(task, result.TypeArguments[1]));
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
    /// Conversions error sets allow. A set of variants to its enum, to a set with all its variants, or to what its enum
    /// converts to. A member to a set of several types holding it (or something it converts to), and such a set to
    /// anything every member converts to. And a <c>Result</c> whose error is one of these to the other: the same C# type
    /// when the errors erase alike, otherwise remade by the emitter. While a body with <c>_</c> is
    /// bound, any error converts to its <c>_</c>.
    /// </summary>
    private bool IsErrorSetConversion(TypeSymbol from, TypeSymbol to)
    {
        if (to is InferredErrorSymbol { Resolved: null })
            return true;
        if (to is InferredErrorSymbol { Resolved: { } resolvedTo })
            return from == resolvedTo || IsConvertible(from, resolvedTo);
        if (from is InferredErrorSymbol { Resolved: { } resolvedFrom })
            return resolvedFrom == to || IsConvertible(resolvedFrom, to);
        if (from is ErrorUnionSymbol union)
            return union.Members.All(m => m == to || KeepsValue(m, to));
        if (to is ErrorUnionSymbol target)
            return target.Members.Any(m => from == m || KeepsValue(from, m));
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
        // given an error its own type says it can't hold. Only where the C# type is the same: a Task can't be remade.
        if (from != to && IsReadOnlyWrapper(from) && from.OriginalDefinition == to.OriginalDefinition &&
            from.TypeArguments is [var fromValue] && to.TypeArguments is [var toValue] && fromValue != toValue &&
            IsErrorSetConversion(fromValue, toValue) && SameInCSharp(fromValue, toValue))
            return true;
        // Result<T, IssueError.Invalid> to Result<T, IssueError>, or Result<T, StockError> to Result<T, StockError | PaymentError>.
        return from.IsResult && to.IsResult && from.TypeArguments[0] == to.TypeArguments[0] &&
               from.TypeArguments[1] != to.TypeArguments[1] &&
               (IsErrorSet(from.TypeArguments[1]) || IsErrorSet(to.TypeArguments[1])) &&
               IsConvertible(from.TypeArguments[1], to.TypeArguments[1]);
    }

    /// <summary>
    /// Whether <paramref name="from"/> converts to <paramref name="to"/> as the same value, which a set of several types
    /// needs, as it holds its members' values as they are (as an <c>object</c>, or a trait): not an int widened to a
    /// long, made a Some, or changed by a .NET conversion operator, which a type test would then see wrongly.
    /// </summary>
    private bool KeepsValue(TypeSymbol from, TypeSymbol to) =>
        IsConvertible(from, to) && !Operators.IsArithmetic(from) && !to.IsOption && ImplicitClrConversion(from, to) is null;

    private static bool IsErrorSet(TypeSymbol type) => type is ErrorSetSymbol or ErrorUnionSymbol or InferredErrorSymbol;

    private static bool IsReadOnlyWrapper(TypeSymbol type) =>
        type.IsOption ||
        type is ClrTypeSymbol { Definition.Type: var definition } && (definition == typeof(Task<>) || definition == typeof(ValueTask<>));

    /// <summary>
    /// Whether two types are the same in C#, where a set is its enum and a set of several types what it's erased to. A
    /// <c>_</c> not worked out yet is taken as the same.
    /// </summary>
    private static bool SameInCSharp(TypeSymbol a, TypeSymbol b)
    {
        if (a is InferredErrorSymbol { Resolved: null } || b is InferredErrorSymbol { Resolved: null })
            return true;
        (a, b) = (Erased(a), Erased(b));
        if (a == b)
            return true;
        return !a.TypeArguments.IsEmpty && a.OriginalDefinition == b.OriginalDefinition &&
               a.TypeArguments.Length == b.TypeArguments.Length &&
               a.TypeArguments.Zip(b.TypeArguments).All(p => SameInCSharp(p.First, p.Second));
    }

    /// <summary>What an error type is in C#: a set of variants is its enum, a set of several types what it's erased to.</summary>
    internal static TypeSymbol Erased(TypeSymbol type) => type switch
    {
        ErrorSetSymbol set => set.Enum,
        ErrorUnionSymbol union => union.Erased,
        InferredErrorSymbol { Resolved: { } resolved } => Erased(resolved),
        _ => type,
    };

    /// <summary>
    /// <c>IssueError.Invalid(…)</c> where a set is expected: the variant's own one-variant set, so it converts to any set
    /// holding it, where the enum wouldn't (<c>Err(IssueError.Invalid(…))</c> as a <c>Result&lt;T, IssueError.Invalid&gt;</c>).
    /// </summary>
    private static BoundExpression AsVariantSet(BoundExpression creation, EnumSymbol @enum, VariantSymbol variant, TypeSymbol? expected)
    {
        while (expected is InferredErrorSymbol { Resolved: { } resolved })
            expected = resolved;
        if (expected is not (ErrorSetSymbol or ErrorUnionSymbol) || @enum.IsGeneric || @enum.BuiltinKind != BuiltinEnumKind.None ||
            creation.Type != @enum || ErrorSetSymbol.Create(@enum, [variant]) is not ErrorSetSymbol own)
            return creation;
        return new BoundConversionExpression(own, creation);
    }
}
