using System.Collections.Immutable;
using System.Reflection;
using Piper.Diagnostics;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// Strings of a kind: <c>sql$"select * from lots where id = {id}"</c> makes a <c>Piper.Runtime.Sql</c>, whose holes are
/// parameters. A kind is a .NET type marked <c>[InterpolationKind("sql")]</c>; the literal is its builder's calls,
/// <c>Sql.Builder().Text("select … id = ").Hole(id).Build()</c>, so each hole is checked against the builder's
/// <c>Hole</c> overloads, and what can't go in one is an error at the hole. As C# target-types <c>$"…"</c>, a plain
/// interpolated string given where a kind is wanted (a parameter, a variable's type) is one of that kind too.
/// </summary>
public sealed partial class Binder
{
    private const string InterpolationKindAttribute = "Piper.Runtime.InterpolationKindAttribute";

    /// <summary>Kinds that need no `using`: Piper.Runtime's own.</summary>
    private static readonly Type[] BuiltinKinds =
        [.. typeof(Piper.Runtime.Sql).Assembly.GetExportedTypes().Where(t => KindPrefix(t) is not null)];

    /// <summary>The prefix <paramref name="type"/> is written with (<c>sql</c>), if it's a kind.</summary>
    private static string? KindPrefix(Type type) => KindAttribute(type)?.ConstructorArguments is [{ Value: string prefix }] ? prefix : null;

    private static CustomAttributeData? KindAttribute(Type type)
    {
        try
        {
            return type.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType.FullName == InterpolationKindAttribute);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            return null;
        }
    }

    private static string? KindHolds(Type type) =>
        KindAttribute(type)?.NamedArguments.FirstOrDefault(a => a.MemberName == "Holds").TypedValue.Value as string;

    /// <summary>Whether a value of <paramref name="type"/> can be made from an interpolated string.</summary>
    private static bool IsInterpolationKind(TypeSymbol type) => ClrTypes.ToClr(type) is { } clr && KindPrefix(clr) is not null;

    private static bool IsFormattableString(TypeSymbol type) => ClrTypes.ToClr(type) == typeof(FormattableString);

    /// <summary>
    /// The kind <c>prefix$"…"</c> makes: one the program declares where this file can see it (its namespace or one
    /// enclosing it, the global one, or one it imports), or else Piper.Runtime's, or a .NET one in a namespace this
    /// file imports.
    /// </summary>
    private TypeSymbol? FindInterpolationKind(string prefix, TextSpan span)
    {
        var imported = _file.Usings.Append(_file.Namespace)
            .Where(n => !n.IsGlobal)
            .Select(n => n.FullName)
            .Distinct()
            .SelectMany(n => _globalNamespace.Clr.TypesIn(n));
        var declared = _programTypes.OfType<NamedTypeDefinition>()
            .Where(t => PiperKindPrefix(t) == prefix && SeesKind(t))
            .Select(t => (Type: (TypeSymbol)t, Name: t.Namespace is { IsGlobal: false } ns ? $"{ns.FullName}.{t.Name}" : t.Name))
            .ToList();
        // The program's own kind comes before a library's of the same prefix, as a type of its own comes before one a
        // `using` imports (and Piper.Runtime's need no `using` to leave out).
        var found = declared.Count > 0
            ? declared
            : BuiltinKinds.Concat(imported)
                .Where(t => KindPrefix(t) == prefix)
                .DistinctBy(t => t.FullName)
                .Select(t => (Type: (TypeSymbol)ClrTypeSymbol.For(t), Name: t.FullName ?? t.Name))
                .ToList();
        switch (found.Count)
        {
            case 0:
                _diagnostics.ReportUnknownInterpolationKind(span, prefix);
                return null;
            case 1:
                return found[0].Type;
            default:
                _diagnostics.ReportAmbiguousInterpolationKind(span, prefix, found.Select(t => t.Name));
                return null;
        }
    }

    /// <summary>Whether this file sees a kind the program declares without naming it: its namespace encloses the file's, or is imported.</summary>
    private bool SeesKind(NamedTypeDefinition type)
    {
        if (type.Namespace is not { IsGlobal: false } ns)
            return true;
        for (var enclosing = _file.Namespace; enclosing is not null; enclosing = enclosing.Parent)
        {
            if (enclosing.FullName == ns.FullName)
                return true;
        }
        return _file.Usings.Any(u => u.FullName == ns.FullName);
    }

    /// <summary>The prefix a type the program declares is written with, if it's marked <c>[InterpolationKind("…")]</c>.</summary>
    private static string? PiperKindPrefix(TypeSymbol type) =>
        PiperKindAttribute(type)?.Arguments is [BoundLiteralExpression { Value: string prefix }, ..] ? prefix : null;

    private static BoundAttribute? PiperKindAttribute(TypeSymbol type) =>
        type is NamedTypeDefinition { IsRuntimeType: false, IsGeneric: false } definition
            ? definition.Attributes.FirstOrDefault(a => a.Type is ClrTypeSymbol { Type.FullName: InterpolationKindAttribute })
            : null;

    private static string? PiperKindHolds(TypeSymbol type) =>
        PiperKindAttribute(type)?.NamedArguments.FirstOrDefault(a => a.Name == "Holds").Value is BoundLiteralExpression { Value: string holds } ? holds : null;

    /// <summary>
    /// A literal as a value of a kind the program declares: <c>Ldap.Builder().Text("(cn=").Hole(name).Text(")").Build()</c>.
    /// A Piper method can't be overloaded, so the builder has one <c>Hole</c>, whose parameter says what a hole can
    /// hold: a type, a trait (anything implementing it), or a type parameter with bounds. Each hole is its own
    /// expression given to it, checked as any argument is, and one that doesn't fit is an error at the hole.
    /// </summary>
    private BoundExpression BindAsPiperKind(InterpolatedStringExpressionSyntax syntax, TypeSymbol kind)
    {
        var prefix = syntax.Prefix ?? PiperKindPrefix(kind)!;
        var builder = FindMethodWithOwner(kind, "Builder") is { Method: { IsStatic: true, Parameters.IsEmpty: true } }
            ? BindStaticMember(kind, new Token(TokenKind.Identifier, syntax.Span, "Builder"), [], syntax.Span, null)
            : null;
        if (builder is null)
        {
            BindPartsForDiagnostics(syntax);
            _diagnostics.ReportInvalidInterpolationKind(syntax.Span, kind, "static fn Builder()");
            return new BoundErrorExpression();
        }
        if (builder is BoundErrorExpression)
            return builder;

        // The builder's method, called with these arguments; null (reported) if it has none of that name.
        BoundExpression? Call(BoundExpression receiver, string method, ImmutableArray<ExpressionSyntax> arguments, TextSpan span)
        {
            if (FindMethodWithOwner(receiver.Type, method) is not { Method.IsStatic: false })
            {
                _diagnostics.ReportInvalidInterpolationKind(syntax.Span, kind, $"{method} method on its builder ('{receiver.Type}')");
                return null;
            }
            var name = new Token(TokenKind.Identifier, span, method);
            return BindMethodCall(receiver, name, new CallExpressionSyntax(span, new NameExpressionSyntax(span, name), arguments), null, []);
        }

        bool holeErrors = false;
        foreach (var part in syntax.Parts)
        {
            if (part is InterpolatedTextSyntax text)
            {
                var literal = new Token(TokenKind.StringLiteral, text.Span, text.Text, text.Text);
                if (Call(builder, "Text", [new LiteralExpressionSyntax(text.Span, literal, text.Text)], text.Span) is not { } next)
                    return new BoundErrorExpression();
                builder = next;
                continue;
            }

            var hole = (InterpolationSyntax)part;
            if (hole.Alignment is not null || hole.Format is not null)
            {
                BindExpression(hole.Expression);
                _diagnostics.ReportInterpolationKindFormat(hole.Span, prefix, alignment: hole.Alignment is not null);
                holeErrors = true;
                continue;
            }
            BoundExpression? withHole = null;
            var diagnostics = TrialDiagnostics(() => withHole = Call(builder, "Hole", [hole.Expression], hole.Expression.Span));
            if (withHole is null)
            {
                _diagnostics.AddRange(diagnostics);
                return new BoundErrorExpression();
            }
            if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) || withHole is BoundErrorExpression)
            {
                // The hole's own mistakes are reported as they are; a value that's fine but can't go in, as such.
                var alone = TrialDiagnostics(() => BindExpression(hole.Expression));
                if (alone.Any(d => d.Severity == DiagnosticSeverity.Error))
                    _diagnostics.AddRange(alone);
                else
                    _diagnostics.ReportNotInInterpolationKind(hole.Expression.Span, Trial(() => BindExpression(hole.Expression), out _).Type, prefix, PiperKindHolds(kind));
                holeErrors = true;
                continue;
            }
            _diagnostics.AddRange(diagnostics);
            builder = withHole;
        }
        if (holeErrors)
            return new BoundErrorExpression();

        if (Call(builder, "Build", [], syntax.Span) is not { } built)
            return new BoundErrorExpression();
        if (built is not BoundErrorExpression && built.Type != kind)
        {
            _diagnostics.ReportInvalidInterpolationKind(syntax.Span, kind, $"Build() on its builder returning '{kind}'");
            return new BoundErrorExpression();
        }
        return built;
    }

    /// <summary>Binds a literal's holes for what's wrong in them, when the literal itself can't be made.</summary>
    private void BindPartsForDiagnostics(InterpolatedStringExpressionSyntax syntax)
    {
        foreach (var hole in syntax.Parts.OfType<InterpolationSyntax>())
            BindExpression(hole.Expression);
    }

    private BoundExpression BindInterpolatedString(InterpolatedStringExpressionSyntax syntax, TypeSymbol? expected = null)
    {
        // A kind the program declares is bound from the literal's syntax: its builder's methods are Piper's.
        TypeSymbol? prefixed = null;
        if (syntax.Prefix is { } kindPrefix)
        {
            prefixed = FindInterpolationKind(kindPrefix, syntax.PrefixSpan);
            if (prefixed is null)
            {
                BindPartsForDiagnostics(syntax);
                return new BoundErrorExpression();
            }
            if (PiperKindPrefix(prefixed) is not null)
                return BindAsPiperKind(syntax, prefixed);
        }
        else if (expected is not null && PiperKindPrefix(expected) is not null)
            return BindAsPiperKind(syntax, expected);

        var parts = syntax.Parts.Select(part => part switch
        {
            InterpolatedTextSyntax text => new BoundLiteralExpression(text.Text, TypeSymbol.String),
            InterpolationSyntax { Alignment: null, Format: null } hole => Hole(hole),
            InterpolationSyntax hole => new BoundFormattedExpression(Hole(hole), hole.Alignment, hole.Format),
            _ => throw new InvalidOperationException(),
        });

        // A Secret in a hole is refused: a string is how one usually leaks (into a log, a message, a page).
        BoundExpression Hole(InterpolationSyntax hole)
        {
            var value = RequireValue(BindExpression(hole.Expression), hole.Expression.Span);
            if (IsSecret(value.Type))
                _diagnostics.ReportSecretInString(hole.Expression.Span);
            return value;
        }
        var bound = new BoundInterpolatedStringExpression([.. parts]) { Syntax = syntax };

        if (prefixed is not null)
            return BindAsKind(bound, prefixed);
        // `let query: Sql = $"…"`, as C# target-types an interpolated string.
        if (expected is not null && IsInterpolationKind(expected))
            return BindAsKind(bound, expected);
        return bound;
    }

    /// <summary>
    /// The quote a <c>shell$</c> literal's text opens and never closes, and where it is, following ShellBuilder.Text: a
    /// quote opens until the same quote closes it, and holes don't count (each is an argument of its own).
    /// </summary>
    private (char Quote, TextSpan At)? UnclosedShellQuote(BoundInterpolatedStringExpression interpolated, InterpolatedStringExpressionSyntax syntax)
    {
        char open = '\0';
        (int Part, int Occurrence) opened = default;
        for (int i = 0; i < interpolated.Parts.Length; i++)
        {
            if (interpolated.Parts[i] is not BoundLiteralExpression { Value: string text } || syntax.Parts[i] is not InterpolatedTextSyntax)
                continue;
            var seen = new Dictionary<char, int>();
            foreach (char c in text)
            {
                if (c is '"' or '\'')
                    seen[c] = seen.GetValueOrDefault(c) + 1;
                if (open != '\0')
                {
                    if (c == open)
                        open = '\0';
                }
                else if (c is '"' or '\'')
                {
                    open = c;
                    opened = (i, seen[c]);
                }
            }
        }
        if (open == '\0')
            return null;
        // The source shows the quote too (as \" for a double quote), so the n-th one in the part's source is it.
        var part = syntax.Parts[opened.Part].Span;
        var source = _file.Source.ToString(part);
        int index = -1;
        for (int n = 0; n < opened.Occurrence; n++)
        {
            index = source.IndexOf(open, index + 1);
            if (index < 0)
                return (open, part);
        }
        return (open, new TextSpan(part.Start + index, 1));
    }

    /// <summary>A Piper enum (not Option or Result, not generic) whose variants have no fields: a value written as text.</summary>
    private static bool IsTextEnum(TypeSymbol type) =>
        type is EnumSymbol { BuiltinKind: BuiltinEnumKind.None, TypeParameters.IsEmpty: true } @enum && @enum.Variants.All(v => v.Fields.IsEmpty);

    /// <summary>The newtype an Option or list holds, if it holds one.</summary>
    private TypeSymbol? OptionOrListOfNewtype(TypeSymbol type)
    {
        var item = type.IsOption ? type.TypeArguments[0] : type == TypeSymbol.String ? null : ElementTypeOf(type);
        return item?.OriginalDefinition is RecordSymbol { IsNewtype: true, Fields: [_] } ? item : null;
    }

    /// <summary><c>NewtypeValues.Of(value, n => n.field)</c>: an Option or list of newtypes as one of their values.</summary>
    private BoundExpression UnwrapNewtypes(BoundExpression value, TypeSymbol newtype, TextSpan span)
    {
        var field = ((RecordSymbol)newtype.OriginalDefinition).Fields[0];
        var parameter = new VariableSymbol("piperNewtype", newtype, isMutable: false, VariableKind.Parameter);
        var fieldType = TypeSubstitution.FieldType(field, newtype);
        var body = new BoundFieldAccessExpression(new BoundVariableExpression(parameter), field, fieldType);
        var unwrap = new BoundLambdaExpression(
            [parameter], new BoundBlockExpression([], body, fieldType), fieldType, fieldType, isExpressionBodied: true,
            FunctionType([newtype], fieldType));
        var methods = typeof(Piper.Runtime.NewtypeValues).GetMethods().Where(m => m.Name == nameof(Piper.Runtime.NewtypeValues.Of));
        return BindClrInvocation(null, ClrTypeSymbol.For(typeof(Piper.Runtime.NewtypeValues)), [.. methods], "NewtypeValues.Of", [],
            [value, unwrap], span, new Dictionary<Type, TypeSymbol>());
    }

    /// <summary>Piper.Runtime's <c>Secret&lt;T&gt;</c>, or an Option of one.</summary>
    private static bool IsSecret(TypeSymbol type) =>
        (type.IsOption ? type.TypeArguments[0] : type) is ClrTypeSymbol { Type: { IsGenericType: true } clr } &&
        clr.GetGenericTypeDefinition().FullName == "Piper.Runtime.Secret`1";

    /// <summary>
    /// An interpolated string, already bound as text, as a value of <paramref name="kind"/>: its builder's calls, with
    /// each hole checked against the builder's <c>Hole</c> overloads.
    /// </summary>
    private BoundExpression BindAsKind(BoundInterpolatedStringExpression interpolated, TypeSymbol kind)
    {
        var syntax = interpolated.Syntax!;
        var clr = ClrTypes.ToClr(kind)!;
        var prefix = syntax.Prefix ?? KindPrefix(clr)!;
        if (clr.GetMethod("Builder", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes) is not { } start)
        {
            _diagnostics.ReportInvalidInterpolationKind(syntax.Span, kind, "public static Builder()");
            return new BoundErrorExpression();
        }

        BoundExpression builder = BindClrInvocation(null, kind, [start], $"{kind}.Builder", [], [], syntax.Span, new Dictionary<Type, TypeSymbol>());
        bool failed = builder is BoundErrorExpression;
        BoundExpression Call(string method, ImmutableArray<BoundExpression> arguments, TextSpan span)
        {
            if (failed)
                return builder;
            var (builderClr, map) = ClrContext(builder.Type);
            var methods = InstanceMethods(builderClr).Where(m => m.Name == method).ToList();
            if (methods.Count == 0)
            {
                _diagnostics.ReportInvalidInterpolationKind(syntax.Span, kind, $"{method} method on its builder ('{builder.Type}')");
                failed = true;
                return builder;
            }
            return BindClrInvocation(builder, builder.Type, methods, method, [], arguments, span, map);
        }

        bool holeErrors = false;
        for (int i = 0; i < interpolated.Parts.Length && !failed; i++)
        {
            var part = interpolated.Parts[i];
            var span = syntax.Parts[i] is InterpolationSyntax hole ? hole.Expression.Span : syntax.Parts[i].Span;
            if (part is BoundLiteralExpression { Value: string text } && syntax.Parts[i] is InterpolatedTextSyntax)
            {
                builder = Call("Text", [part], span);
                continue;
            }

            var (value, alignment, format) = part is BoundFormattedExpression f ? (f.Value, f.Alignment, f.Format) : (part, null, null);
            if (value.Type == TypeSymbol.Error)
            {
                failed = true;
                break;
            }
            if (alignment is not null)
            {
                _diagnostics.ReportInterpolationKindFormat(syntax.Parts[i].Span, prefix, alignment: true);
                holeErrors = true;
                continue;
            }
            // A newtype goes in as its value: `{lot.id}`, a LotId of an int, is the int.
            if (value.Type.OriginalDefinition is RecordSymbol { IsNewtype: true, Fields: [var field] })
                value = new BoundFieldAccessExpression(value, field, TypeSubstitution.FieldType(field, value.Type));
            // A Piper enum without fields goes in as its text: the variant's name, or a string enum's text, as JSON and a
            // database column hold it (`{status}` is "Open").
            else if (IsTextEnum(value.Type))
                value = new BoundClrInvocationExpression(
                    value, ClrTypeSymbol.For(typeof(object)), typeof(object).GetMethod(nameof(ToString), Type.EmptyTypes)!, [], TypeSymbol.String);
            // An optional one, or a list of them, as an Option or list of their texts.
            else if ((value.Type.IsOption && IsTextEnum(value.Type.TypeArguments[0])) ||
                     (value.Type != TypeSymbol.String && ElementTypeOf(value.Type) is { } element && IsTextEnum(element)))
                value = BindClrInvocation(null, ClrTypeSymbol.For(typeof(Piper.Runtime.EnumText)),
                    [.. typeof(Piper.Runtime.EnumText).GetMethods().Where(m => m.Name == nameof(Piper.Runtime.EnumText.Of))],
                    "EnumText.Of", [], [value], span, new Dictionary<Type, TypeSymbol>());
            // An optional newtype, or a list of them, as an Option or list of their values: sql$ needs the value itself.
            else if (OptionOrListOfNewtype(value.Type) is { } newtype)
                value = UnwrapNewtypes(value, newtype, span);
            ImmutableArray<BoundExpression> arguments = format is null ? [value] : [value, new BoundLiteralExpression(format, TypeSymbol.String)];

            BoundExpression next = null!;
            var diagnostics = TrialDiagnostics(() => next = Call("Hole", arguments, span));
            if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) || next is BoundErrorExpression)
            {
                if (failed)
                    _diagnostics.AddRange(diagnostics);
                else if (format is not null && TrialDiagnostics(() => Call("Hole", [value], span)).All(d => d.Severity != DiagnosticSeverity.Error))
                    _diagnostics.ReportInterpolationKindFormat(syntax.Parts[i].Span, prefix, alignment: false);
                else
                    _diagnostics.ReportNotInInterpolationKind(span, value.Type, prefix, KindHolds(clr));
                // Carry on, to report every hole that's wrong.
                holeErrors = true;
                continue;
            }
            _diagnostics.AddRange(diagnostics);
            builder = next;
        }
        if (failed || holeErrors)
            return new BoundErrorExpression();

        // shell$"git commit -m \"{message}": a quote that isn't closed would throw when the command is made.
        if (clr == typeof(Piper.Runtime.Shell) && UnclosedShellQuote(interpolated, syntax) is var (quote, at))
        {
            _diagnostics.ReportUnclosedShellQuote(at, quote);
            return new BoundErrorExpression();
        }

        var built = Call("Build", [], syntax.Span);
        if (!failed && built.Type != kind)
        {
            _diagnostics.ReportInvalidInterpolationKind(syntax.Span, kind, $"Build() on its builder returning '{kind}'");
            return new BoundErrorExpression();
        }
        return built;
    }

    /// <summary>
    /// A plain <c>$"…"</c> given to a .NET parameter that takes a kind (<c>Sql</c>) or a <c>FormattableString</c>, as C#
    /// converts one. Null if it isn't such an argument.
    /// </summary>
    private BoundExpression? ConvertInterpolatedArgument(BoundExpression argument, TypeSymbol parameter)
    {
        if (argument is not BoundInterpolatedStringExpression { Syntax: { Prefix: null } } interpolated || parameter == TypeSymbol.String)
            return null;
        if (IsInterpolationKind(parameter))
            return BindAsKind(interpolated, parameter);
        if (IsFormattableString(parameter))
            return new BoundCastExpression(parameter, interpolated);
        return null;
    }

    /// <summary>
    /// How well a plain <c>$"…"</c> fits a parameter of a kind or <c>FormattableString</c>: less well than a string, as in
    /// C#, where <c>Log(string)</c> beats <c>Log(FormattableString)</c>.
    /// </summary>
    private static int? InterpolatedArgumentScore(BoundExpression argument, TypeSymbol parameter) =>
        argument is BoundInterpolatedStringExpression { Syntax: { Prefix: null } } && (IsInterpolationKind(parameter) || IsFormattableString(parameter))
            ? 5
            : null;

    /// <summary>
    /// A part of an interpolated string that can't change what the text around it means, wherever it goes: the text
    /// itself, a constant, or a number, bool, Guid, enum without fields (its name, or a string enum's text, both written
    /// in the program) or newtype of one. Not a date, which some cultures write with a '/'.
    /// </summary>
    private static bool HarmlessHole(BoundExpression part)
    {
        var value = part is BoundFormattedExpression formatted ? formatted.Value : part;
        if (value is BoundLiteralExpression)
            return true;
        var type = value.Type.OriginalDefinition is RecordSymbol { IsNewtype: true, Fields: [var field] } ? TypeSubstitution.FieldType(field, value.Type) : value.Type;
        return type.IsNumeric || type == TypeSymbol.Bool || ClrTypes.ToClr(type) == typeof(Guid) || IsTextEnum(type);
    }

    /// <summary>
    /// EF Core's methods that take SQL as a string and parameters separately, and the method whose holes are
    /// parameters instead: an interpolated string given to one of these puts its holes in the SQL as text.
    /// </summary>
    private static readonly Dictionary<string, string> RawSqlMethods = new()
    {
        ["FromSqlRaw"] = "FromSql($\"…\"), or the data plugin's Query(sql$\"…\")",
        ["SqlQueryRaw"] = "SqlQuery($\"…\"), or the data plugin's Query(sql$\"…\")",
        ["ExecuteSqlRaw"] = "ExecuteSql($\"…\"), or the data plugin's Execute(sql$\"…\")",
        ["ExecuteSqlRawAsync"] = "ExecuteSqlAsync($\"…\"), or the data plugin's ExecuteAsync(sql$\"…\")",
    };

    /// <summary>
    /// Warns when an interpolated string with holes is given as SQL text: to EF Core's <c>…Raw</c> methods, or as a
    /// string where the same method has an overload taking a kind or a <c>FormattableString</c> there, which C# (and
    /// Piper) prefers the string overload to.
    /// </summary>
    private void CheckInterpolatedSql(MethodBase chosen, IEnumerable<MethodBase> members, ImmutableArray<BoundExpression> arguments, int[]? positions)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            if (arguments[i] is not BoundInterpolatedStringExpression { Syntax: { Prefix: null } syntax } interpolated ||
                !interpolated.Parts.Any(p => p is not BoundLiteralExpression { Value: string }))
                continue;
            int position = positions?[i] ?? i;
            if (RawSqlMethods.TryGetValue(chosen.Name, out var safe) && chosen.DeclaringType?.Namespace?.StartsWith("Microsoft.EntityFrameworkCore") == true)
            {
                _diagnostics.ReportInterpolatedRawSql(syntax.Span, chosen.Name, safe);
                continue;
            }
            // `htmx.Redirect($"/lots/{id}")` with an int: no hole can change what the text means, so the string is as safe.
            if (interpolated.Parts.All(HarmlessHole))
                continue;
            var safer = members
                .Where(m => !ReferenceEquals(m, chosen))
                .Select(m => m.GetParameters() is var ps && position < ps.Length ? ps[position].ParameterType : null)
                .FirstOrDefault(t => t is not null && (t == typeof(FormattableString) || KindPrefix(t) is not null));
            if (safer is not null)
                _diagnostics.ReportStringOverloadChosen(syntax.Span, chosen.Name, safer.Name, KindPrefix(safer));
        }
    }
}
