using System.Collections.Immutable;
using Piper.Diagnostics;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Syntax;

/// <summary>
/// Hand-written recursive-descent parser; expressions use Pratt parsing driven by <see cref="SyntaxFacts"/>.
/// The parser never throws on bad input: it reports a diagnostic, synthesizes a missing token or
/// error node, and resynchronizes so later errors are still found. The grammar of each construct is
/// given (informally, EBNF-style) in the doc comment of its Parse method.
/// </summary>
public sealed partial class Parser
{
    private readonly SourceText _source;
    private readonly DiagnosticBag _diagnostics;
    private readonly ImmutableArray<Token> _tokens;
    private int _position;
    private int _lastErrorPosition = -1;
    private bool _inGuard;

    /// <summary>Inside an async function or lambda, where (as in C#) `await (x)` is the operator rather than a call.</summary>
    private bool _inAsync;

    /// <summary>Set when a `yield` is parsed, so the enclosing function can be marked an iterator.</summary>
    private bool _sawYield;

    /// <summary>
    /// Whether the innermost function, lambda or closure being parsed is async: an `async fn` or `async` lambda is, other
    /// functions and lambdas aren't, and a trailing closure is if it turns out to await (for plugins: see
    /// <see cref="Plugins.PluginParser.AsyncContext"/>).
    /// </summary>
    private AsyncContext _asyncContext;

    /// <summary>
    /// In the head of an `if`, `while`, `for`, `match` or `requires`, where a `{` starts the body rather than a trailing
    /// closure: `if ready(x) { … }`. Cleared again inside brackets and blocks.
    /// </summary>
    private bool _noTrailingClosure;

    /// <summary>Where the most recent trailing closure ended, so a statement ending with one needs no `;`.</summary>
    private int _trailingClosureEnd = -1;

    /// <summary>The file being parsed.</summary>
    internal SourceText Source => _source;

    private Parser(SourceText source, DiagnosticBag diagnostics, ImmutableArray<Token> tokens)
    {
        _source = source;
        _diagnostics = diagnostics;
        _tokens = tokens;
    }

    public static CompilationUnitSyntax ParseCompilationUnit(SourceText source, DiagnosticBag diagnostics)
    {
        diagnostics.CurrentSource = source;
        var parser = new Parser(source, diagnostics, Lexer.Tokenize(source, diagnostics));
        return parser.ParseCompilationUnit();
    }

    /// <summary>Parses a single expression that must span all of <paramref name="source"/>. Used by tests and tools.</summary>
    public static ExpressionSyntax ParseExpression(SourceText source, DiagnosticBag diagnostics)
    {
        var parser = new Parser(source, diagnostics, Lexer.Tokenize(source, diagnostics));
        return parser.ParseStandaloneExpression();
    }

    internal Token Current => Peek(0);

    internal Token Peek(int offset)
    {
        int index = Math.Min(_position + offset, _tokens.Length - 1);
        return _tokens[index];
    }

    internal Token Previous => _tokens[Math.Max(_position - 1, 0)];

    internal Token NextToken()
    {
        var token = Current;
        if (token.Kind != TokenKind.EndOfFile)
            _position++;
        return token;
    }

    internal Token Expect(TokenKind kind)
    {
        if (Current.Kind == kind)
            return NextToken();

        // A missing ';' or ')' is best reported right after the previous token, not at the start of the next line.
        var span = kind is TokenKind.Semicolon or TokenKind.CloseParen && _position > 0
            ? new TextSpan(Previous.Span.End, 0)
            : Current.Span;
        ReportOnce(span, () => _diagnostics.ReportExpectedToken(span, kind, Current));
        return Missing(kind);
    }

    private Token Missing(TokenKind kind) =>
        new(kind, new TextSpan(Current.Span.Start, 0), "") { IsMissing = true };

    /// <summary>Only one error per position, so a single mistake doesn't cascade into a wall of errors.</summary>
    private void ReportOnce(TextSpan span, Action report)
    {
        if (span.Start == _lastErrorPosition)
            return;
        _lastErrorPosition = span.Start;
        report();
    }

    private static TextSpan Span(SyntaxNode first, SyntaxNode last) => TextSpan.FromBounds(first.Span.Start, last.Span.End);

    private static TextSpan Span(Token first, SyntaxNode last) => TextSpan.FromBounds(first.Span.Start, last.Span.End);

    private TextSpan SpanFrom(Token first) => TextSpan.FromBounds(first.Span.Start, Math.Max(first.Span.End, Previous.Span.End));

    /// <summary>A literal's value; reports <c>2147483648</c> (or the Long equivalent) used without a minus sign.</summary>
    private object? LiteralValue(Token literal)
    {
        if (literal.Value is not NegatableLiteral min)
            return literal.Value;
        _diagnostics.ReportIntegerTooLarge(literal.Span, literal.Text, min.TypeName);
        return min.TypeName == "int" ? 0 : 0L;
    }

    /// <summary>Tokens that continue a postfix expression, which binds tighter than unary minus.</summary>
    private static bool IsPostfixStart(TokenKind kind) =>
        kind is TokenKind.Dot or TokenKind.QuestionDot or TokenKind.OpenParen or TokenKind.OpenBracket or TokenKind.Question;

    /// <summary>
    /// compilationUnit = { using } [ "namespace" qualifiedName ";" ] { using } { attributes [ "private" ] declaration } EOF ;
    /// using           = "using" qualifiedName ";" ;
    /// </summary>
    private CompilationUnitSyntax ParseCompilationUnit()
    {
        var usings = ImmutableArray.CreateBuilder<UsingDirectiveSyntax>();
        NamespaceDeclarationSyntax? @namespace = null;
        var declarations = ImmutableArray.CreateBuilder<DeclarationSyntax>();

        while (Current.Kind != TokenKind.EndOfFile)
        {
            int start = _position;
            switch (Current.Kind)
            {
                case TokenKind.UsingKeyword:
                {
                    var keyword = NextToken();
                    var name = ParseQualifiedName();
                    Expect(TokenKind.Semicolon);
                    var directive = new UsingDirectiveSyntax(SpanFrom(keyword), name);
                    if (declarations.Count > 0)
                        _diagnostics.ReportMisplacedDirective(directive.Span, "using");
                    usings.Add(directive);
                    break;
                }
                case TokenKind.NamespaceKeyword:
                {
                    var keyword = NextToken();
                    var name = ParseQualifiedName();
                    Expect(TokenKind.Semicolon);
                    var declaration = new NamespaceDeclarationSyntax(SpanFrom(keyword), name);
                    if (@namespace is not null || declarations.Count > 0)
                        _diagnostics.ReportMisplacedDirective(declaration.Span, "namespace");
                    else
                        @namespace = declaration;
                    break;
                }
                // `endpoints "/api" { … }`: a plugin's declaration.
                case TokenKind.Identifier when PluginKeywordAt<DeclarationKeyword>() is var (plugin, keyword):
                    declarations.AddRange(ExpandPlugin(plugin, keyword.Expand));
                    break;
                default:
                {
                    var documentation = DocumentationBefore(Current.Span.Start);
                    if (ParseDeclaration(documentation) is { } parsed)
                        declarations.Add(parsed);
                    break;
                }
            }
            // What type decorators added beside the types they're on.
            declarations.AddRange(_pendingDeclarations);
            _pendingDeclarations.Clear();
            if (_position == start)
                NextToken();
        }
        declarations.AddRange(DocTests());
        return new CompilationUnitSyntax(
            new TextSpan(0, _source.Length), _source, @namespace, usings.ToImmutable(), declarations.ToImmutable());
    }

    /// <summary>
    /// A declaration (see <see cref="ParseUndecoratedDeclaration"/>), with <paramref name="documentation"/>, and then its
    /// plugin decorators applied. They come last, so the syntax a decorator returns is the very syntax that's bound,
    /// which a plugin's analysis finds by reference.
    /// </summary>
    internal DeclarationSyntax? ParseDeclaration(string? documentation = null)
    {
        if (ParseUndecoratedDeclaration() is not { } declaration)
            return null;
        if (documentation is not null)
            declaration = declaration with { Documentation = documentation };
        return Decorate(declaration);
    }

    /// <summary>declaration = function | record | enum | trait | extend ;  optionally preceded by attributes and "private".</summary>
    private DeclarationSyntax? ParseUndecoratedDeclaration()
    {
        if (Current.Kind == TokenKind.OpenBracket)
        {
            var attributes = ParseAttributes();
            return ParseUndecoratedDeclaration() is { } declaration ? declaration with { Attributes = attributes } : null;
        }

        if (Current.Kind == TokenKind.PrivateKeyword)
        {
            var @private = NextToken();
            return ParseUndecoratedDeclaration() is { } declaration ? declaration with { Private = @private } : null;
        }

        // `public fn Area(…)`: exported from a library. `public` is reserved, so it can't be a name here.
        if (Current is { Kind: TokenKind.Identifier, Text: "public" })
        {
            var @public = NextToken();
            return ParseUndecoratedDeclaration() is { } declaration ? declaration with { Public = @public } : null;
        }

        switch (Current.Kind)
        {
            case TokenKind.FnKeyword or TokenKind.StaticKeyword:
                return ParseFunction();
            case TokenKind.Identifier when IsAsyncModifier(0):
                return ParseFunction();
            case TokenKind.Identifier when IsTestStart(0) || (Current.Text == "async" && IsTestStart(1)):
                return ParseTest();
            case TokenKind.RecordKeyword:
                return ParseRecord();
            case TokenKind.Identifier when IsClassStart():
                return ParseClass();
            case TokenKind.Identifier when IsTypeAliasStart():
                return ParseTypeAlias();
            case TokenKind.Identifier when IsNewtypeStart():
                return ParseNewtype();
            case TokenKind.Identifier when IsConstStart():
                return ParseConst();
            case TokenKind.EnumKeyword:
                return ParseEnum();
            case TokenKind.TraitKeyword:
                return ParseTrait();
            case TokenKind.ExtendKeyword:
                return ParseExtend();
            default:
                ReportOnce(Current.Span, () => _diagnostics.ReportExpectedDeclaration(Current.Span, Current));
                while (!IsDeclarationStart(Current.Kind) && !IsClassStart() && !IsTypeAliasStart() && !IsNewtypeStart() && !IsConstStart() && Current.Kind != TokenKind.EndOfFile)
                    NextToken();
                return null;
        }
    }

    /// <summary>
    /// The text of the `///` lines directly above the line <paramref name="position"/> starts, when it's the first thing
    /// on its line (a field after another on the same line has none). One space after `///` is dropped; `////` isn't a
    /// doc comment.
    /// </summary>
    internal string? DocumentationBefore(int position)
    {
        int lineStart = position;
        while (lineStart > 0 && _source[lineStart - 1] != '\n')
            lineStart--;
        for (int i = lineStart; i < position; i++)
        {
            if (!char.IsWhiteSpace(_source[i]))
                return null;
        }

        var lines = new List<string>();
        for (int end = lineStart; end > 0;)
        {
            int start = end - 1;
            while (start > 0 && _source[start - 1] != '\n')
                start--;
            var line = _source.ToString(TextSpan.FromBounds(start, end - 1)).Trim();
            if (!line.StartsWith("///", StringComparison.Ordinal) || line.StartsWith("////", StringComparison.Ordinal))
                break;
            lines.Insert(0, line.Length > 3 && line[3] == ' ' ? line[4..] : line[3..]);
            end = start;
        }
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>
    /// attributes = { "[" [ target ":" ] attribute { "," attribute } [ "," ] "]" } ;
    /// target     = "return" | IDENT ;   (* method, return, type, property, field, param *)
    /// attribute  = qualifiedName [ "(" [ expression { "," expression } [ "," ] ] ")" ] ;
    /// </summary>
    internal ImmutableArray<AttributeSyntax> ParseAttributes()
    {
        var attributes = ImmutableArray.CreateBuilder<AttributeSyntax>();
        while (Current.Kind == TokenKind.OpenBracket)
        {
            NextToken();
            // `[return: NotNull]`: the target applies to every attribute in the brackets, as in C#.
            Token? target = null;
            if (Current.Kind is TokenKind.Identifier or TokenKind.ReturnKeyword && Peek(1).Kind == TokenKind.Colon)
            {
                target = NextToken();
                NextToken();
            }
            attributes.AddRange(ParseSeparatedList(() =>
            {
                var name = ParseQualifiedName();
                var arguments = ImmutableArray<ExpressionSyntax>.Empty;
                if (Current.Kind == TokenKind.OpenParen)
                {
                    NextToken();
                    arguments = ParseSeparatedList(ParseExpression, TokenKind.CloseParen);
                    Expect(TokenKind.CloseParen);
                }
                return new AttributeSyntax(TextSpan.FromBounds(name.Span.Start, Previous.Span.End), name, arguments) { Target = target };
            }, TokenKind.CloseBracket));
            Expect(TokenKind.CloseBracket);
        }
        return attributes.ToImmutable();
    }

    private static bool IsDeclarationStart(TokenKind kind) => kind is
        TokenKind.FnKeyword or TokenKind.StaticKeyword or TokenKind.RecordKeyword or TokenKind.EnumKeyword or
        TokenKind.TraitKeyword or TokenKind.ExtendKeyword or TokenKind.PrivateKeyword or
        TokenKind.NamespaceKeyword or TokenKind.UsingKeyword;

    /// <summary>
    /// function = [ "static" ] "fn" IDENT [ typeParameters ] "(" [ parameter { "," parameter } [ "," ] ] ")"
    ///            [ "=>" type ] ( block | "=" expression ";" | ";" ) ;
    /// The bodiless form declares a required trait method, and 'static' only makes sense on methods;
    /// the binder reports either one elsewhere.
    /// </summary>
    private FunctionDeclarationSyntax ParseFunction()
    {
        // Modifiers, in either order as in C#: `static`, and the contextual `async`.
        Token? @static = null;
        Token? @async = null;
        var first = Current;
        while (true)
        {
            if (Current.Kind == TokenKind.StaticKeyword && @static is null)
                @static = NextToken();
            else if (IsAsyncModifier(0) && @async is null)
                @async = NextToken();
            else
                break;
        }
        // `operator +(other: T) => T`: an operator, which is declared like a method named by its symbol.
        Token? @operator = null;
        Token name;
        if (IsOperatorStart(0))
        {
            @operator = NextToken();
            if (@static is null && @async is null)
                first = @operator;
            name = NextToken();
        }
        else
        {
            var keyword = Expect(TokenKind.FnKeyword);
            if (@static is null && @async is null)
                first = keyword;
            name = Expect(TokenKind.Identifier);
        }
        var typeParameters = ParseTypeParameters();
        Expect(TokenKind.OpenParen);

        var parameters = ParseSeparatedList(ParseParameter, TokenKind.CloseParen);
        Expect(TokenKind.CloseParen);

        TypeSyntax? returnType = null;
        if (Current.Kind is TokenKind.FatArrow or TokenKind.Arrow)
        {
            // `->` (from older Piper) is reported but read as `=>`.
            Expect(TokenKind.FatArrow);
            if (Previous.Kind != TokenKind.FatArrow)
                NextToken();
            returnType = ParseType();
        }
        var requires = ParseRequires();

        var (outerAsync, outerYield, outerContext) = (_inAsync, _sawYield, _asyncContext);
        _inAsync = @async is not null;
        _asyncContext = _inAsync ? AsyncContext.Async : AsyncContext.Sync;
        _sawYield = false;
        BlockExpressionSyntax? block = null;
        ExpressionSyntax? expression = null;
        if (Current.Kind == TokenKind.Equals)
        {
            NextToken();
            expression = ParseExpression();
            Expect(TokenKind.Semicolon);
        }
        else if (Current.Kind == TokenKind.Semicolon)
        {
            NextToken();
        }
        else
        {
            block = ParseBlock();
        }

        bool isIterator = _sawYield;
        (_inAsync, _sawYield, _asyncContext) = (outerAsync, outerYield, outerContext);
        return new FunctionDeclarationSyntax(SpanFrom(first), name, typeParameters, @static, parameters, returnType, block, expression)
        {
            Async = @async,
            Operator = @operator,
            Requires = requires,
            IsIterator = isIterator,
        };
    }

    /// <summary>`async` is a keyword only where C# treats it as one: before `fn` (or `static fn`) and before a lambda.</summary>
    /// <summary>
    /// requires  = { "requires" condition { "," condition } } ;
    /// condition = expression [ "else" expression ] ;   (* the message when it fails: requires price > 0 else "…" *)
    /// Conditions are expressions without assignment, so a function's `= body` that follows isn't read as one.
    /// `requires` is reserved, so it only means this.
    /// An enum variant's take one condition each (<paramref name="commas"/> false), as a comma starts the next variant.
    /// </summary>
    private ImmutableArray<ExpressionSyntax> ParseRequires(bool commas = true)
    {
        var conditions = ImmutableArray.CreateBuilder<ExpressionSyntax>();
        while (Current is { Kind: TokenKind.Identifier, Text: "requires" })
        {
            NextToken();
            conditions.Add(ParseCondition());
            while (commas && Current.Kind == TokenKind.Comma)
            {
                NextToken();
                conditions.Add(ParseCondition());
            }
        }
        return conditions.ToImmutable();

        ExpressionSyntax ParseCondition()
        {
            var condition = ParseHead(() => ParseBinary(0));
            if (Current.Kind != TokenKind.ElseKeyword)
                return condition;
            NextToken();
            var message = ParseHead(() => ParseBinary(0));
            return new ContractMessageSyntax(TextSpan.FromBounds(condition.Span.Start, message.Span.End), condition, message);
        }
    }

    /// <summary>`test "name"`: `test` is reserved, so it only means this.</summary>
    private bool IsTestStart(int offset) =>
        Peek(offset) is { Kind: TokenKind.Identifier, Text: "test" } &&
        Peek(offset + 1).Kind is TokenKind.StringLiteral or TokenKind.InterpolatedStringLiteral;

    /// <summary>
    /// test     = [ "async" ] "test" STRING [ "for" "(" property { "," property } ")" [ "runs" INT ] requires ]
    ///            [ "simulate" ( [ "runs" INT ] | "(" setting { "," setting } ")" ) ] block ;
    ///            (* "runs" after "simulate", or as a setting, only without "for" *)
    /// property = IDENT ":" type [ "in" expression ] ;   (* a range, a collection, or a PiperGen *)
    /// setting  = ( "runs" | "maxTime" | "maxSteps" | "timelineLimit" | "shrinkAttempts" | "nearParting" ) ":" expression ;
    /// </summary>
    private TestDeclarationSyntax ParseTest()
    {
        var first = Current;
        var @async = Current.Text == "async" ? NextToken() : null;
        NextToken();
        var name = NextToken();
        if (name.Kind == TokenKind.InterpolatedStringLiteral)
            _diagnostics.ReportInterpolatedTestName(name.Span);
        var functionName = $"PiperTest_{name.Span.Start}";

        var parameters = ImmutableArray<ParameterSyntax>.Empty;
        var generators = ImmutableArray.CreateBuilder<FunctionDeclarationSyntax>();
        var requires = ImmutableArray<ExpressionSyntax>.Empty;
        int? runs = null;
        if (Current.Kind == TokenKind.ForKeyword)
        {
            NextToken();
            Expect(TokenKind.OpenParen);
            var properties = ParseSeparatedList(() =>
            {
                var parameterName = Expect(TokenKind.Identifier);
                Expect(TokenKind.Colon);
                var type = ParseType();
                ExpressionSyntax? source = null;
                if (Current.Kind == TokenKind.InKeyword)
                {
                    NextToken();
                    source = ParseBinary(0);
                }
                return (Parameter: new ParameterSyntax(Span(parameterName, source ?? (SyntaxNode)type), parameterName, type), Source: source);
            }, TokenKind.CloseParen);
            Expect(TokenKind.CloseParen);
            parameters = [.. properties.Select(p => p.Parameter)];
            for (int i = 0; i < properties.Length; i++)
            {
                if (properties[i].Source is { } source)
                    generators.Add(GeneratorFunction($"{functionName}_{i}", properties[i].Parameter.Type, source));
            }
            runs = ParseRuns();
            requires = ParseRequires();
        }

        // `simulate`: each run in a deterministic simulation (Piper.Runtime's PiperSimulation), its seed shown with a
        // failure. Without `for`, it may say how many runs (seeds) after it.
        var simulate = false;
        FunctionDeclarationSyntax? simulationOptions = null;
        if (Current is { Kind: TokenKind.Identifier, Text: "simulate" } && Peek(1).Kind is TokenKind.OpenBrace or TokenKind.Identifier or TokenKind.OpenParen)
        {
            NextToken();
            simulate = true;
            if (Current.Kind == TokenKind.OpenParen)
                (runs, simulationOptions) = ParseSimulationSettings(functionName, parameters.IsEmpty, runs);
            else if (parameters.IsEmpty)
                runs = ParseRuns();
        }

        var (outerAsync, outerContext) = (_inAsync, _asyncContext);
        _inAsync = @async is not null;
        _asyncContext = _inAsync ? AsyncContext.Async : AsyncContext.Sync;
        var body = ParseBlock();
        (_inAsync, _asyncContext) = (outerAsync, outerContext);
        if (requires.Length > 0)
        {
            // A case its `requires` refuses is thrown away, not failed: `PiperProperty.Assume(condition);` first.
            var assumptions = requires.Select(condition =>
            {
                var test = condition is ContractMessageSyntax message ? message.Condition : condition;
                return (StatementSyntax)new ExpressionStatementSyntax(test.Span,
                    new CallExpressionSyntax(test.Span, RuntimeMember(test.Span, "PiperProperty", "Assume"), [test]) { IsGenerated = true }) { IsGenerated = true };
            });
            body = body with { Statements = [.. assumptions, .. body.Statements] };
        }
        var testName = name.Value as string ?? name.Text;
        // The body becomes a function that nothing can call, since its name isn't declared in any scope.
        var function = new FunctionDeclarationSyntax(SpanFrom(first), new Token(TokenKind.Identifier, name.Span, functionName), [], null, parameters, null, body, null) { Async = @async };
        return new TestDeclarationSyntax(SpanFrom(first), name, testName, function)
        {
            Generators = generators.ToImmutable(),
            Runs = runs,
            Simulate = simulate,
            SimulationOptions = simulationOptions,
        };
    }

    /// <summary>A simulated test's settings, each a <c>SimulationOptions</c> method that sets it.</summary>
    private static readonly Dictionary<string, string> SimulationSettings = new()
    {
        ["maxTime"] = "WithMaxTime",
        ["maxSteps"] = "WithMaxSteps",
        ["timelineLimit"] = "WithTimelineLimit",
        ["shrinkAttempts"] = "WithShrinkAttempts",
        ["nearParting"] = "WithNearParting",
    };

    /// <summary>
    /// <c>simulate(runs: 50, maxTime: 1h, nearParting: 10s)</c>: named, as a call's arguments are, in any order. <c>runs</c>
    /// is how many seeds (a whole number above 0, as <c>simulate runs 50</c> gives); the rest make a function giving the
    /// simulation's options, bound as the test is, so a setting's value is checked against its type there.
    /// </summary>
    private (int? Runs, FunctionDeclarationSyntax? Options) ParseSimulationSettings(string functionName, bool mayRun, int? runs)
    {
        var open = Expect(TokenKind.OpenParen);
        var settings = ParseSeparatedList(() =>
        {
            var name = Expect(TokenKind.Identifier);
            Expect(TokenKind.Colon);
            return (Name: name, Value: ParseExpression());
        }, TokenKind.CloseParen);
        var close = Expect(TokenKind.CloseParen);

        var seen = new HashSet<string>();
        ExpressionSyntax? options = null;
        foreach (var (name, value) in settings)
        {
            if (!seen.Add(name.Text))
            {
                _diagnostics.ReportDuplicateSimulationSetting(name.Span, name.Text);
                continue;
            }
            if (name.Text == "runs")
            {
                if (!mayRun)
                    _diagnostics.ReportSimulationRunsInPropertyTest(name.Span);
                else if (value is LiteralExpressionSyntax { Literal.Kind: TokenKind.IntegerLiteral, Value: int count } && count > 0)
                    runs = count;
                else
                    _diagnostics.ReportInvalidTestRuns(value.Span);
                continue;
            }
            if (!SimulationSettings.TryGetValue(name.Text, out var method))
            {
                if (name.Kind == TokenKind.Identifier)
                    _diagnostics.ReportUnknownSimulationSetting(name.Span, name.Text, ["runs", .. SimulationSettings.Keys]);
                continue;
            }
            // Piper.Runtime.SimulationOptions.Default.WithMaxTime(1h)…, each setting's call at its name and value.
            var span = Span(name, value);
            options = new CallExpressionSyntax(span,
                new MemberAccessExpressionSyntax(span, options ?? RuntimeMember(span, "SimulationOptions", "Default"), Generated(name.Span, method)) { IsGenerated = true },
                [value]) { IsGenerated = true };
        }
        if (options is null)
            return (runs, null);
        var whole = TextSpan.FromBounds(open.Span.Start, close.Span.End);
        var returnType = new NamedTypeSyntax(whole, [Generated(whole, "Piper"), Generated(whole, "Runtime")], Generated(whole, "SimulationOptions"), []) { IsGenerated = true };
        return (runs, new FunctionDeclarationSyntax(whole, Generated(whole, $"{functionName}_simulation"), [], null, [], returnType, null, options) { IsGenerated = true });
    }

    /// <summary>A test's <c>runs 500</c>: how many cases must pass (or seeds be simulated), a whole number written out.</summary>
    private int? ParseRuns()
    {
        if (Current is not { Kind: TokenKind.Identifier, Text: "runs" })
            return null;
        var word = NextToken();
        if (Current is { Kind: TokenKind.IntegerLiteral, Value: int count } && count > 0)
        {
            NextToken();
            return count;
        }
        _diagnostics.ReportInvalidTestRuns(Current.Kind == TokenKind.IntegerLiteral ? Current.Span : word.Span);
        if (Current.Kind == TokenKind.IntegerLiteral)
            NextToken();
        return null;
    }

    /// <summary>
    /// <c>fn PiperTest_40_0() =&gt; PiperGen&lt;T&gt; = PiperGen.Range&lt;T&gt;(start, end)</c> for <c>x: T in start..end</c>
    /// (<c>RangeExclusive</c> for <c>..&lt;</c>), or <c>PiperGen.In&lt;T&gt;(source)</c> for a collection or generator.
    /// </summary>
    private FunctionDeclarationSyntax GeneratorFunction(string name, TypeSyntax type, ExpressionSyntax source)
    {
        // Everything here but the source's own expressions is the compiler's: the parameter's type is bound again in
        // it, so it's a generated copy, which the editor doesn't count twice.
        var span = source.Span;
        var generatedType = SyntaxTemplate.Generated(type);
        ExpressionSyntax call;
        if (source is RangeExpressionSyntax range)
        {
            if (range.Start is null || range.End is null)
                _diagnostics.ReportOpenTestRange(span);
            var method = range.IsInclusive ? "Range" : "RangeExclusive";
            call = new CallExpressionSyntax(span, RuntimeMember(span, "PiperGen", method) with { TypeArguments = [generatedType] },
                [range.Start ?? new ErrorExpressionSyntax(span), range.End ?? new ErrorExpressionSyntax(span)]) { IsGenerated = true };
        }
        else
        {
            call = new CallExpressionSyntax(span, RuntimeMember(span, "PiperGen", "In") with { TypeArguments = [generatedType] }, [source]) { IsGenerated = true };
        }
        var returnType = new NamedTypeSyntax(span, [Generated(span, "Piper"), Generated(span, "Runtime")], Generated(span, "PiperGen"), [generatedType]) { IsGenerated = true };
        return new FunctionDeclarationSyntax(span, Generated(span, name), [], null, [], returnType, null, call) { IsGenerated = true };
    }

    /// <summary><c>Piper.Runtime.Type.Member</c>, at <paramref name="span"/>, written by the compiler.</summary>
    private static MemberAccessExpressionSyntax RuntimeMember(TextSpan span, string type, string member)
    {
        ExpressionSyntax target = new NameExpressionSyntax(span, Generated(span, "Piper")) { IsGenerated = true };
        foreach (var part in new[] { "Runtime", type })
            target = new MemberAccessExpressionSyntax(span, target, Generated(span, part)) { IsGenerated = true };
        return new MemberAccessExpressionSyntax(span, target, Generated(span, member)) { IsGenerated = true };
    }

    private static Token Generated(TextSpan span, string text) => new(TokenKind.Identifier, span, text) { IsGenerated = true };

    private bool IsAsyncModifier(int offset) =>
        Peek(offset) is { Kind: TokenKind.Identifier, Text: "async" } &&
        (Peek(offset + 1).Kind is TokenKind.FnKeyword || (Peek(offset + 1).Kind == TokenKind.StaticKeyword && Peek(offset + 2).Kind == TokenKind.FnKeyword));

    /// <summary>Whether <paramref name="token"/> is the first thing on its line, with nothing (not even spaces) before it.</summary>
    private bool StartsLine(Token token) => token.Span.Start == 0 || _source[token.Span.Start - 1] is '\n' or '\r';

    /// <summary>A function declaration starts here: `fn`, `static fn`, `async fn`, `static async fn`, `operator +`, ….</summary>
    private bool AtFunctionStart(int offset = 0) =>
        Peek(offset).Kind is TokenKind.FnKeyword || IsAsyncModifier(offset) || IsOperatorStart(offset) ||
        (Peek(offset).Kind == TokenKind.StaticKeyword &&
         (Peek(offset + 1).Kind == TokenKind.FnKeyword || IsAsyncModifier(offset + 1) || IsOperatorStart(offset + 1)));

    /// <summary>`operator` (reserved, so only meaning this) followed by an operator that can be declared.</summary>
    private bool IsOperatorStart(int offset) =>
        Peek(offset) is { Kind: TokenKind.Identifier, Text: "operator" } &&
        Peek(offset + 1).Kind is TokenKind.Plus or TokenKind.Minus or TokenKind.Star or TokenKind.Slash or TokenKind.Percent;

    /// <summary>
    /// typeParameters = "&lt;" typeParameter { "," typeParameter } [ "," ] "&gt;" ;
    /// typeParameter  = IDENT [ ":" type { "+" type } ] ;
    /// </summary>
    private ImmutableArray<TypeParameterSyntax> ParseTypeParameters()
    {
        if (Current.Kind != TokenKind.Less)
            return [];

        NextToken();
        var parameters = ParseSeparatedList(() =>
        {
            var name = Expect(TokenKind.Identifier);
            var constraints = ImmutableArray.CreateBuilder<TypeSyntax>();
            if (Current.Kind == TokenKind.Colon)
            {
                NextToken();
                constraints.Add(ParseType());
                while (Current.Kind == TokenKind.Plus)
                {
                    NextToken();
                    constraints.Add(ParseType());
                }
            }
            return new TypeParameterSyntax(SpanFrom(name), name, constraints.ToImmutable());
        }, TokenKind.Greater);
        Expect(TokenKind.Greater);
        return parameters;
    }

    /// <summary>
    /// record = "record" [ "struct" ] IDENT [ typeParameters ] "(" [ parameter { "," parameter } [ "," ] ] ")" ";" ;
    /// "struct" is a reserved word, so here it can't be the record's name.
    /// </summary>
    private RecordDeclarationSyntax ParseRecord()
    {
        var keyword = Expect(TokenKind.RecordKeyword);
        var @struct = Current is { Kind: TokenKind.Identifier, Text: "struct" } ? NextToken() : null;
        var name = Expect(TokenKind.Identifier);
        var typeParameters = ParseTypeParameters();
        Expect(TokenKind.OpenParen);
        var fields = NoParams(ParseSeparatedList(ParseParameter, TokenKind.CloseParen));
        Expect(TokenKind.CloseParen);
        var requires = ParseRequires();
        Expect(TokenKind.Semicolon);
        return new RecordDeclarationSyntax(SpanFrom(keyword), name, typeParameters, fields) { Requires = requires, Struct = @struct };
    }

    /// <summary>`type` is a keyword only here, at the start of a declaration; the word is reserved, so it can't be a name.</summary>
    private bool IsTypeAliasStart() => Current is { Kind: TokenKind.Identifier, Text: "type" } && Peek(1).Kind == TokenKind.Identifier;

    /// <summary>typeAlias = "type" IDENT "=" type ";" ;</summary>
    private TypeAliasDeclarationSyntax? ParseTypeAlias()
    {
        var keyword = NextToken();
        var name = Expect(TokenKind.Identifier);
        if (Current.Kind == TokenKind.Less)
        {
            // `type Pair<T> = (T, T);`: its type would mention parameters that don't exist, so it's skipped.
            _diagnostics.ReportGenericTypeAlias(Current.Span);
            while (Current.Kind is not (TokenKind.Semicolon or TokenKind.EndOfFile))
                NextToken();
            Expect(TokenKind.Semicolon);
            return null;
        }
        Expect(TokenKind.Equals);
        var target = ParseType();
        Expect(TokenKind.Semicolon);
        return new TypeAliasDeclarationSyntax(SpanFrom(keyword), name, target);
    }

    /// <summary>`const` is a keyword only here, where a declaration or statement can start; the word is reserved, so it can't be a name.</summary>
    private bool IsConstStart() => Current is { Kind: TokenKind.Identifier, Text: "const" } && Peek(1).Kind == TokenKind.Identifier;

    /// <summary>const = "const" IDENT [ ":" type ] "=" expression ";" ;</summary>
    private ConstDeclarationSyntax ParseConst()
    {
        var keyword = NextToken();
        var name = Expect(TokenKind.Identifier);
        TypeSyntax? type = null;
        if (Current.Kind == TokenKind.Colon)
        {
            NextToken();
            type = ParseType();
        }
        Expect(TokenKind.Equals);
        var value = ParseExpression();
        Expect(TokenKind.Semicolon);
        return new ConstDeclarationSyntax(SpanFrom(keyword), name, type, value);
    }

    /// <summary>
    /// traitConst = "const" IDENT ":" type [ "=" expression ] ";" ; a trait's constant, which each implementing type
    /// gives (<c>const Symbol = "m";</c>), or which has a default. It's the getter of a static property, as C#'s
    /// <c>static abstract string Symbol { get; }</c>, read through a bound: <c>T.Symbol</c>.
    /// </summary>
    private FunctionDeclarationSyntax ParseTraitConst()
    {
        var keyword = NextToken();
        var name = Expect(TokenKind.Identifier);
        TypeSyntax? type = null;
        if (Current.Kind == TokenKind.Colon)
        {
            NextToken();
            type = ParseType();
        }
        else
            _diagnostics.ReportClassMember(name.Span, $"A trait's constant is given by each implementing type, so it needs a type: 'const {name.Text}: int;' (or with a default, 'const {name.Text}: int = 0;').");
        ExpressionSyntax? value = null;
        if (Current.Kind == TokenKind.Equals)
        {
            NextToken();
            value = ParseExpression();
        }
        Expect(TokenKind.Semicolon);
        var getter = new Token(TokenKind.Identifier, name.Span, "get_" + name.Text);
        return new FunctionDeclarationSyntax(SpanFrom(keyword), getter, [], keyword, [], type ?? new NamedTypeSyntax(name.Span, [], new Token(TokenKind.Identifier, name.Span, "int"), []), null, value)
        {
            AccessorOf = name.Text,
            IsTraitConstant = true,
        };
    }

    /// <summary>`newtype` is a keyword only here, at the start of a declaration; the word is reserved, so it can't be a name.</summary>
    private bool IsNewtypeStart() => Current is { Kind: TokenKind.Identifier, Text: "newtype" } && Peek(1).Kind == TokenKind.Identifier;

    /// <summary>
    /// newtype = "newtype" IDENT [ typeParameters ] "=" type [ requires ] ";" ;
    /// A record struct with one field, <c>value</c>: <c>newtype IssueId = int;</c> is <c>record struct IssueId(value: int);</c>,
    /// marked so that it's emitted to stand for its value (see <see cref="RecordDeclarationSyntax.Newtype"/>).
    /// </summary>
    private RecordDeclarationSyntax? ParseNewtype()
    {
        var keyword = NextToken();
        var name = Expect(TokenKind.Identifier);
        // newtype Id<T> = Guid;  An Id<Issue> isn't an Id<Project>, though both hold a Guid.
        var typeParameters = ParseTypeParameters();
        Expect(TokenKind.Equals);
        var target = ParseType();
        var requires = ParseRequires();
        Expect(TokenKind.Semicolon);
        var field = new ParameterSyntax(target.Span, new Token(TokenKind.Identifier, target.Span, "value"), target);
        return new RecordDeclarationSyntax(SpanFrom(keyword), name, typeParameters, [field]) { Requires = requires, Struct = keyword, Newtype = keyword };
    }

    /// <summary>
    /// `class` (and `abstract`/`sealed` before it) is a keyword only here, at the start of a declaration; the words are
    /// reserved, so they can't be names.
    /// </summary>
    private bool IsClassStart(int offset = 0) =>
        Peek(offset) is { Kind: TokenKind.Identifier, Text: "class" } ? Peek(offset + 1).Kind == TokenKind.Identifier
        : Peek(offset) is { Kind: TokenKind.Identifier, Text: "abstract" or "sealed" } && IsClassStart(offset + 1);

    /// <summary>
    /// class    = [ "abstract" | "sealed" ] "class" IDENT [ typeParameters ] [ "(" [ parameters ] ")" ]
    ///            [ ":" baseType { "," baseType } ] { requires } ( ";" | "{" { member } "}" ) ;
    /// baseType = type [ "(" [ arguments ] ")" ] ;
    /// member   = attributes [ "public" | "private" ] ( [ "static" ] ( "let" | "mut" ) IDENT [ ":" type ] "=" expression ";"
    ///                                               | [ "virtual" | "override" | "abstract" ] function ) ;
    /// </summary>
    private ClassDeclarationSyntax ParseClass()
    {
        var first = Current;
        Token? @abstract = Current.Text == "abstract" ? NextToken() : null;
        Token? @sealed = Current.Text == "sealed" ? NextToken() : null;
        NextToken();
        var name = Expect(TokenKind.Identifier);
        var typeParameters = ParseTypeParameters();

        ImmutableArray<ParameterSyntax> parameters = [];
        if (Current.Kind == TokenKind.OpenParen)
        {
            NextToken();
            parameters = NoParams(ParseSeparatedList(ParseParameter, TokenKind.CloseParen));
            Expect(TokenKind.CloseParen);
        }

        var bases = ImmutableArray.CreateBuilder<BaseTypeSyntax>();
        if (Current.Kind == TokenKind.Colon)
        {
            do
            {
                NextToken();
                var type = ParseType();
                ImmutableArray<ExpressionSyntax>? arguments = null;
                if (Current.Kind == TokenKind.OpenParen)
                {
                    NextToken();
                    arguments = ParseSeparatedList(ParseArgument, TokenKind.CloseParen);
                    Expect(TokenKind.CloseParen);
                }
                bases.Add(new BaseTypeSyntax(TextSpan.FromBounds(type.Span.Start, Previous.Span.End), type, arguments));
            }
            while (Current.Kind == TokenKind.Comma);
        }
        var requires = ParseRequires();

        var fields = ImmutableArray.CreateBuilder<ClassFieldSyntax>();
        var methods = ImmutableArray.CreateBuilder<FunctionDeclarationSyntax>();
        var events = ImmutableArray.CreateBuilder<ClassEventSyntax>();
        var constants = ImmutableArray.CreateBuilder<ConstDeclarationSyntax>();
        if (Current.Kind == TokenKind.Semicolon)
        {
            NextToken();
        }
        else
        {
            Expect(TokenKind.OpenBrace);
            while (Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
            {
                int start = _position;
                ParseClassMember(name, fields, methods, events, constants);
                if (_position == start)
                    NextToken();
            }
            Expect(TokenKind.CloseBrace);
        }

        return new ClassDeclarationSyntax(SpanFrom(first), name, typeParameters, parameters, bases.ToImmutable(), fields.ToImmutable(), methods.ToImmutable())
        {
            Abstract = @abstract,
            Sealed = @sealed,
            Requires = requires,
            Events = events.ToImmutable(),
            Constants = constants.ToImmutable(),
        };
    }

    private bool IsMethodModifier(int offset) => Peek(offset) is { Kind: TokenKind.Identifier, Text: "virtual" or "override" or "abstract" };

    /// <summary>`prop` is a keyword only where a property can start: in a class, before the property's name.</summary>
    private bool IsPropertyStart(int offset) =>
        Peek(offset) is { Kind: TokenKind.Identifier, Text: "prop" } &&
        (Peek(offset + 1).Kind == TokenKind.Identifier || (Peek(offset + 1).Kind == TokenKind.ThisKeyword && Peek(offset + 2).Kind == TokenKind.OpenBracket));

    /// <summary>
    /// property = "prop" ( IDENT | "this" "[" parameters "]" )
    ///            ( "=&gt;" type ( "=" expression ";" | ";" | "{" { accessor } "}" )   (* computes: written as a function is *)
    ///            | [ ":" type ] "{" { accessor } "}" "=" expression ";" ) ;          (* stores: written as a field is *)
    /// accessor = [ "private" | "protected" ] ( "get" | "set" | "init" ) ( ";" | "=" expression ";" | block ) ;
    /// </summary>
    private ClassFieldSyntax ParseProperty()
    {
        var keyword = NextToken();
        // `prop this[index: int]: T …`: an indexer.
        Token name;
        ImmutableArray<ParameterSyntax> parameters = [];
        if (Current.Kind == TokenKind.ThisKeyword)
        {
            name = NextToken();
            Expect(TokenKind.OpenBracket);
            parameters = NoParams(ParseSeparatedList(ParseParameter, TokenKind.CloseBracket));
            Expect(TokenKind.CloseBracket);
        }
        else
        {
            name = Expect(TokenKind.Identifier);
        }
        // `prop Total => decimal …` computes its value, written as a function is; `prop Count: int { get; set; } = 0`
        // stores one, written as a field is.
        Token? arrow = null;
        TypeSyntax? type = null;
        if (Current.Kind == TokenKind.FatArrow)
        {
            arrow = NextToken();
            type = ParseType();
        }
        else if (Current.Kind == TokenKind.Colon)
        {
            NextToken();
            type = ParseType();
        }

        var accessors = ImmutableArray.CreateBuilder<AccessorSyntax>();
        ExpressionSyntax? initializer = null;
        if (arrow is not null && Current.Kind == TokenKind.Equals)
        {
            // `prop Total => decimal = price * quantity;`: a getter alone, its body as a function's is.
            var equals = NextToken();
            var (body, isIterator) = ParseAccessorBody(() => ParseExpression());
            Expect(TokenKind.Semicolon);
            accessors.Add(new AccessorSyntax(Span(equals, body), new Token(TokenKind.Identifier, equals.Span, "get"), null, body) { IsIterator = isIterator });
        }
        else if (arrow is not null && Current.Kind == TokenKind.Semicolon)
        {
            // `prop Area => double;`: a getter without a body, as a trait's required property is.
            var semicolon = NextToken();
            accessors.Add(new AccessorSyntax(semicolon.Span, new Token(TokenKind.Identifier, semicolon.Span, "get"), null, null));
        }
        else if (Current.Kind == TokenKind.FatArrow)
        {
            // `prop Total: decimal => …`, as C# writes it: reported, then read as `prop Total => decimal = …`.
            var fatArrow = NextToken();
            arrow = fatArrow;
            _diagnostics.ReportClassMember(fatArrow.Span,
                $"A property that computes its value is written as a function is: 'prop {name.Text} => {(type is null ? "Type" : _source.ToString(type.Span))} = …;'.");
            var (body, isIterator) = ParseAccessorBody(() => ParseExpression());
            Expect(TokenKind.Semicolon);
            accessors.Add(new AccessorSyntax(Span(fatArrow, body), new Token(TokenKind.Identifier, fatArrow.Span, "get"), null, body) { IsIterator = isIterator });
        }
        else
        {
            Expect(TokenKind.OpenBrace);
            while (Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
            {
                var first = Current;
                Token? @private = Current.Kind == TokenKind.PrivateKeyword ? NextToken() : null;
                Token? @protected = @private is null && Current is { Kind: TokenKind.Identifier, Text: "protected" } ? NextToken() : null;
                if (Current is not { Kind: TokenKind.Identifier, Text: "get" or "set" or "init" })
                {
                    ReportOnce(Current.Span, () => _diagnostics.ReportClassMember(Current.Span,
                        $"Expected 'get', 'set' or 'init' in the property, but found '{Current.Text}'."));
                    NextToken();
                    continue;
                }
                var accessor = NextToken();
                BlockExpressionSyntax? block = null;
                ExpressionSyntax? expression = null;
                bool isIterator = false;
                if (Current.Kind is TokenKind.Equals or TokenKind.FatArrow)
                {
                    // `get = name;`, as a function's body is written; `get => name;` (C#'s) is read the same, and reported.
                    var equals = NextToken();
                    if (equals.Kind == TokenKind.FatArrow)
                        _diagnostics.ReportClassMember(equals.Span, $"An accessor's body is written as a function's is: '{accessor.Text} = …;'.");
                    (expression, isIterator) = ParseAccessorBody(() => ParseExpression());
                    Expect(TokenKind.Semicolon);
                }
                else if (Current.Kind == TokenKind.OpenBrace)
                {
                    (block, isIterator) = ParseAccessorBody(ParseBlock);
                }
                else
                {
                    Expect(TokenKind.Semicolon);
                }
                accessors.Add(new AccessorSyntax(SpanFrom(first), accessor, block, expression) { Private = @private, Protected = @protected, IsIterator = isIterator });
            }
            Expect(TokenKind.CloseBrace);
            if (Current.Kind == TokenKind.Equals)
            {
                NextToken();
                initializer = ParseExpression();
                Expect(TokenKind.Semicolon);
            }
        }
        return new ClassFieldSyntax(SpanFrom(keyword), keyword, name, type, initializer) { Accessors = accessors.ToImmutable(), Parameters = parameters, Arrow = arrow };
    }

    /// <summary>
    /// constructor = IDENT "(" [ parameters ] ")" [ ":" "this" "(" [ arguments ] ")" ] block ;  (* IDENT is the class's name *)
    /// It's a method named <c>.ctor</c>, which nothing can call by name.
    /// </summary>
    private FunctionDeclarationSyntax ParseConstructor()
    {
        var className = NextToken();
        Expect(TokenKind.OpenParen);
        var parameters = NoParams(ParseSeparatedList(ParseParameter, TokenKind.CloseParen));
        Expect(TokenKind.CloseParen);
        Token? @this = null;
        ImmutableArray<ExpressionSyntax> arguments = [];
        if (Current.Kind == TokenKind.Colon)
        {
            NextToken();
            @this = Expect(TokenKind.ThisKeyword);
            Expect(TokenKind.OpenParen);
            arguments = ParseSeparatedList(ParseArgument, TokenKind.CloseParen);
            Expect(TokenKind.CloseParen);
        }
        var (body, _) = ParseAccessorBody(ParseBlock);
        return new FunctionDeclarationSyntax(SpanFrom(className), new Token(TokenKind.Identifier, className.Span, ".ctor"), [], null, parameters, null, body, null)
        {
            Constructor = new ConstructorChainSyntax(className, @this, arguments),
        };
    }

    /// <summary>
    /// A property in a trait or `extend` block as its accessors, methods named <c>get_Name</c> and <c>set_Name</c> as .NET
    /// names them. It has a type and no initial value, since neither can store one, and so is read-only, except that a
    /// trait can require a settable one (`prop Name => string { get; set; }`, with no bodies), which only a class can
    /// implement. None after reporting one that isn't valid.
    /// </summary>
    private IEnumerable<FunctionDeclarationSyntax> PropertyAccessors(ClassFieldSyntax property, bool inTrait)
    {
        var name = property.Name.Text;
        var set = property.Accessors.FirstOrDefault(a => a.IsSetter);
        string? problem = property switch
        {
            { IsIndexer: true } => "Indexers can only be declared in classes.",
            { Arrow: null } => $"A trait's or extend block's property computes its value, so it's written as a function is: 'prop {name} => Type = …;' (or 'prop {name} => Type;' for a trait to require).",
            { Initializer: not null } => $"A trait's or extend block's property has nowhere to store a value, so it can't have an initial one; compute it: 'prop {name} => Type = …;'.",
            _ when set is not null && !inTrait =>
                $"An extend block's properties can only be read, as there's nowhere to store a value; give '{name}' a 'get' alone.",
            _ when set is not null && (set.IsInit || property.Accessors.Any(a => a.HasBody)) =>
                $"A trait's settable property has nowhere to store a value, so it can't have a default: write '{{ get; set; }}', which each class implementing the trait gives a property of its own.",
            _ when property.Accessors.Count(a => !a.IsSetter) != 1 || property.Accessors.Count(a => a.IsSetter) > 1 =>
                $"'{name}' needs a single 'get'{(inTrait ? ", and at most one 'set'" : "")}.",
            _ => null,
        };
        if (problem is not null)
        {
            _diagnostics.ReportClassMember(property.Name.Span, problem);
            yield break;
        }
        var get = property.Accessors.First(a => !a.IsSetter);
        yield return new FunctionDeclarationSyntax(property.Span, new Token(TokenKind.Identifier, property.Name.Span, "get_" + name), [], null, [],
            property.Type, get.BlockBody, get.ExpressionBody)
        {
            IsIterator = get.IsIterator,
            AccessorOf = name,
        };
        if (set is not null)
        {
            ImmutableArray<ParameterSyntax> value = [new ParameterSyntax(set.Keyword.Span, new Token(TokenKind.Identifier, set.Keyword.Span, "value"), property.Type!)];
            yield return new FunctionDeclarationSyntax(set.Span, new Token(TokenKind.Identifier, property.Name.Span, "set_" + name), [], null, value, null, null, null)
            {
                AccessorOf = name,
            };
        }
    }

    /// <summary>An accessor's body: never async, and an iterator if it yields.</summary>
    private (T Body, bool IsIterator) ParseAccessorBody<T>(Func<T> parse)
    {
        var (outerAsync, outerYield, outerContext) = (_inAsync, _sawYield, _asyncContext);
        (_inAsync, _sawYield, _asyncContext) = (false, false, AsyncContext.Sync);
        var body = parse();
        bool isIterator = _sawYield;
        (_inAsync, _sawYield, _asyncContext) = (outerAsync, outerYield, outerContext);
        return (body, isIterator);
    }

    private void ParseClassMember(Token className, ImmutableArray<ClassFieldSyntax>.Builder fields, ImmutableArray<FunctionDeclarationSyntax>.Builder methods, ImmutableArray<ClassEventSyntax>.Builder events,
        ImmutableArray<ConstDeclarationSyntax>.Builder constants)
    {
        var documentation = DocumentationBefore(Current.Span.Start);
        var attributes = Current.Kind == TokenKind.OpenBracket ? ParseAttributes() : [];
        Token? @public = Current is { Kind: TokenKind.Identifier, Text: "public" } ? NextToken() : null;
        Token? @private = @public is null && Current.Kind == TokenKind.PrivateKeyword ? NextToken() : null;
        Token? @protected = @public is null && @private is null && Current is { Kind: TokenKind.Identifier, Text: "protected" } ? NextToken() : null;
        Token? staticField = Current.Kind == TokenKind.StaticKeyword &&
                             (Peek(1).Kind is TokenKind.LetKeyword or TokenKind.MutKeyword || IsPropertyStart(1) || (IsMethodModifier(1) && IsPropertyStart(2)))
            ? NextToken()
            : null;

        // `event Changed: EventHandler;`: `event` is a keyword only here, before the event's name and a colon.
        if (Current is { Kind: TokenKind.Identifier, Text: "event" } && Peek(1).Kind == TokenKind.Identifier && Peek(2).Kind == TokenKind.Colon)
        {
            var keyword = NextToken();
            var eventName = NextToken();
            NextToken();
            var eventType = ParseType();
            Expect(TokenKind.Semicolon);
            if (@public is not null)
                _diagnostics.ReportClassMember(@public.Span, "Events are public unless marked 'private', so 'public' isn't needed.");
            if ((@protected ?? staticField) is { } unsupported)
                _diagnostics.ReportClassMember(unsupported.Span, $"An event can't be '{unsupported.Text}': only public or private, on an instance.");
            events.Add(new ClassEventSyntax(SpanFrom(keyword), keyword, eventName, eventType)
            {
                Private = @private,
                Attributes = NoDecorators(attributes, "an event", allowMarkers: true),
                Documentation = documentation,
            });
            return;
        }

        if (IsConstStart())
        {
            constants.Add(ParseConst() with
            {
                Public = @public,
                Private = @private,
                Protected = @protected,
                Attributes = NoDecorators(attributes, "a constant"),
                Documentation = documentation,
            });
            return;
        }

        if (IsPropertyStart(0) || (IsMethodModifier(0) && IsPropertyStart(1)))
        {
            Token? propertyModifier = IsMethodModifier(0) ? NextToken() : null;
            if (@public is not null)
                _diagnostics.ReportClassMember(@public.Span, "Properties are public unless marked 'private' or 'protected', so 'public' isn't needed.");
            fields.Add(ParseProperty() with
            {
                Private = @private,
                Protected = @protected,
                Static = staticField,
                Modifier = propertyModifier,
                Attributes = NoDecorators(attributes, "a property", allowMarkers: true),
                Documentation = documentation,
            });
            return;
        }

        if (Current.Kind is TokenKind.LetKeyword or TokenKind.MutKeyword)
        {
            var keyword = NextToken();
            var fieldName = Expect(TokenKind.Identifier);
            TypeSyntax? type = null;
            if (Current.Kind == TokenKind.Colon)
            {
                NextToken();
                type = ParseType();
            }
            Expect(TokenKind.Equals);
            var initializer = ParseExpression();
            Expect(TokenKind.Semicolon);
            fields.Add(new ClassFieldSyntax(SpanFrom(staticField ?? keyword), keyword, fieldName, type, initializer)
            {
                Public = @public,
                Protected = @protected,
                Static = staticField,
                Attributes = NoDecorators(attributes, "a field", allowMarkers: true),
                Documentation = documentation,
            });
            return;
        }

        // `Account(owner: string): this(owner, 0m) { … }`: a constructor, named as C# names one, after its class.
        if (Current.Kind == TokenKind.Identifier && Current.Text == className.Text && Peek(1).Kind == TokenKind.OpenParen)
        {
            methods.Add(ParseConstructor() with
            {
                Private = @private,
                Protected = @protected,
                Public = @public,
                Attributes = NoDecorators(attributes, "a constructor"),
                Documentation = documentation,
            });
            return;
        }

        // `static` may come before the modifier as well as after it; the binder reports the combination.
        Token? @static = Current.Kind == TokenKind.StaticKeyword && IsMethodModifier(1) && AtFunctionStart(2) ? NextToken() : null;
        Token? modifier = IsMethodModifier(0) && AtFunctionStart(1) ? NextToken() : null;
        if (!AtFunctionStart())
        {
            ReportOnce(Current.Span, () => _diagnostics.ReportClassMember(Current.Span,
                $"Expected a field ('let' or 'mut'), a constant ('const'), a property ('prop') or a method ('fn') in the class, but found '{Current.Text}'."));
            // Skip the rest of the member, so one mistake is one error.
            while (Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile or TokenKind.LetKeyword or TokenKind.MutKeyword) &&
                   !AtFunctionStart() && !IsMethodModifier(0) && !IsPropertyStart(0))
            {
                if (NextToken().Kind == TokenKind.Semicolon)
                    break;
            }
            return;
        }
        var function = ParseFunction();
        methods.Add(Decorate(function with
        {
            Static = @static ?? function.Static,
            Private = @private,
            Protected = @protected,
            Public = @public,
            Modifier = modifier,
            Attributes = attributes,
            Documentation = documentation,
        }, isMethod: true, inClass: true));
    }

    /// <summary>
    /// enum    = "enum" IDENT [ typeParameters ] "{" [ variant { "," variant } [ "," ] ] "}" ;
    /// variant = attributes IDENT [ "(" [ parameter { "," parameter } [ "," ] ] ")" ] ;
    /// </summary>
    private EnumDeclarationSyntax ParseEnum()
    {
        var keyword = Expect(TokenKind.EnumKeyword);
        var name = Expect(TokenKind.Identifier);
        var typeParameters = ParseTypeParameters();
        Expect(TokenKind.OpenBrace);
        var variants = ParseSeparatedList(ParseVariant, TokenKind.CloseBrace);
        Expect(TokenKind.CloseBrace);
        return new EnumDeclarationSyntax(SpanFrom(keyword), name, typeParameters, variants);
    }

    /// <summary>trait = "trait" IDENT [ typeParameters ] [ ":" type { "," type } ] "{" { function } "}" ;</summary>
    private TraitDeclarationSyntax ParseTrait()
    {
        var keyword = Expect(TokenKind.TraitKeyword);
        var name = Expect(TokenKind.Identifier);
        var typeParameters = ParseTypeParameters();
        var parents = ImmutableArray.CreateBuilder<TypeSyntax>();
        if (Current.Kind == TokenKind.Colon)
        {
            NextToken();
            parents.Add(ParseType());
            while (Current.Kind == TokenKind.Comma)
            {
                NextToken();
                parents.Add(ParseType());
            }
        }
        var methods = ParseMethodBlock(inTrait: true);
        return new TraitDeclarationSyntax(SpanFrom(keyword), name, typeParameters, parents.ToImmutable(), methods);
    }

    /// <summary>extend = "extend" type [ ":" type { "," type } ] "{" { function } "}" ;</summary>
    private ExtendDeclarationSyntax ParseExtend()
    {
        var keyword = Expect(TokenKind.ExtendKeyword);
        var target = ParseNamedType();
        var traits = ImmutableArray.CreateBuilder<TypeSyntax>();
        if (Current.Kind == TokenKind.Colon)
        {
            NextToken();
            traits.Add(ParseType());
            while (Current.Kind == TokenKind.Comma)
            {
                NextToken();
                traits.Add(ParseType());
            }
        }
        var constants = new List<ConstDeclarationSyntax>();
        var methods = ParseMethodBlock(inTrait: false, constants);
        return new ExtendDeclarationSyntax(SpanFrom(keyword), target.Name, target, traits.ToImmutable(), methods) { Constants = [.. constants] };
    }

    /// <param name="constants">Where an extend block's `const`s go; null in a trait, which can't have them.</param>
    private ImmutableArray<FunctionDeclarationSyntax> ParseMethodBlock(bool inTrait, List<ConstDeclarationSyntax>? constants = null)
    {
        Expect(TokenKind.OpenBrace);
        var methods = ImmutableArray.CreateBuilder<FunctionDeclarationSyntax>();
        while (Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
        {
            var documentation = DocumentationBefore(Current.Span.Start);

            // `const Max = 10;` or `private const Max = 10;`: the type's constant, `Point.Max`.
            if (IsConstStart() || (Current.Kind == TokenKind.PrivateKeyword && Peek(1) is { Kind: TokenKind.Identifier, Text: "const" }))
            {
                var @private = Current.Kind == TokenKind.PrivateKeyword ? NextToken() : null;
                if (inTrait)
                {
                    if (@private is not null)
                        _diagnostics.ReportClassMember(@private.Span, "A trait's constant is for every implementing type to give, so it can't be private.");
                    methods.Add(ParseTraitConst() with { Documentation = documentation });
                    continue;
                }
                var constant = ParseConst() with { Private = @private, Documentation = documentation };
                constants?.Add(constant);
                continue;
            }
            if (Current.Kind == TokenKind.OpenBracket)
            {
                var attributes = ParseAttributes();
                var @private = Current.Kind == TokenKind.PrivateKeyword && AtFunctionStart(1) ? NextToken() : (Token?)null;
                if (AtFunctionStart())
                    methods.Add(Decorate(ParseFunction() with { Attributes = attributes, Private = @private, Documentation = documentation }, isMethod: true));
                else
                    ReportOnce(Current.Span, () => _diagnostics.ReportExpectedToken(Current.Span, TokenKind.FnKeyword, Current));
                continue;
            }

            if (AtFunctionStart())
            {
                methods.Add(ParseFunction() with { Documentation = documentation });
                continue;
            }

            // `override fn ToString() => string` on a record or enum; the binder reports other modifiers.
            if (IsMethodModifier(0) && AtFunctionStart(1))
            {
                var modifier = NextToken();
                methods.Add(ParseFunction() with { Modifier = modifier, Documentation = documentation });
                continue;
            }

            if (Current.Kind == TokenKind.PrivateKeyword && AtFunctionStart(1))
            {
                var @private = NextToken();
                methods.Add(ParseFunction() with { Private = @private, Documentation = documentation });
                continue;
            }

            // `prop Area: double { get; }` (required, in a trait) or `prop Area: double => …;`: a getter.
            if (IsPropertyStart(0) || (Current.Kind is TokenKind.PrivateKeyword or TokenKind.StaticKeyword && IsPropertyStart(1)) ||
                (Current.Kind == TokenKind.PrivateKeyword && Peek(1).Kind == TokenKind.StaticKeyword && IsPropertyStart(2)))
            {
                var @private = Current.Kind == TokenKind.PrivateKeyword ? NextToken() : null;
                var @static = Current.Kind == TokenKind.StaticKeyword ? NextToken() : null;
                foreach (var accessor in PropertyAccessors(ParseProperty(), inTrait))
                {
                    // C# allows static abstract settable properties, but nothing in Piper could store the value.
                    if (@static is not null && accessor.Name.Text.StartsWith("set_", StringComparison.Ordinal))
                    {
                        _diagnostics.ReportClassMember(accessor.Span, $"A trait's static property can only be read: give '{accessor.AccessorOf}' a 'get' alone.");
                        continue;
                    }
                    methods.Add(accessor with { Private = @private, Static = @static, Documentation = documentation });
                }
                continue;
            }

            // Another declaration keyword probably means a missing '}'.
            if (IsDeclarationStart(Current.Kind))
                break;
            ReportOnce(Current.Span, () => _diagnostics.ReportExpectedToken(Current.Span, TokenKind.FnKeyword, Current));
            NextToken();
        }
        Expect(TokenKind.CloseBrace);
        return methods.ToImmutable();
    }

    private VariantSyntax ParseVariant()
    {
        var documentation = DocumentationBefore(Current.Span.Start);
        var attributes = Current.Kind == TokenKind.OpenBracket ? ParseAttributes() : [];
        var name = Expect(TokenKind.Identifier);
        var fields = ImmutableArray<ParameterSyntax>.Empty;
        if (Current.Kind == TokenKind.OpenParen)
        {
            NextToken();
            fields = NoParams(ParseSeparatedList(ParseParameter, TokenKind.CloseParen));
            Expect(TokenKind.CloseParen);
        }
        // `Circle(radius: double) requires radius > 0.0`: its invariants, checked whenever one is made.
        var requires = ParseRequires(commas: false);
        // `InnerHtml = "innerHTML"`: a string enum's variant, with its text.
        Token? text = null;
        if (Current.Kind == TokenKind.Equals)
        {
            NextToken();
            text = Expect(TokenKind.StringLiteral);
        }
        return new VariantSyntax(SpanFrom(name), name, fields) { Attributes = NoDecorators(attributes, "an enum variant"), Documentation = documentation, Text = text, Requires = requires };
    }

    /// <summary>Reports `params` where only a function's or method's parameters can have it: fields, constructors and indexers.</summary>
    private ImmutableArray<ParameterSyntax> NoParams(ImmutableArray<ParameterSyntax> parameters)
    {
        foreach (var parameter in parameters)
        {
            if (parameter.Params is { } @params)
                _diagnostics.ReportParamsNotAllowed(@params.Span);
        }
        return parameters;
    }

    /// <summary>parameter = attributes [ "params" ] IDENT ":" type [ "=" expression ] ;   ("params" only on a function's or method's last)</summary>
    private ParameterSyntax ParseParameter()
    {
        var documentation = DocumentationBefore(Current.Span.Start);
        var attributes = ParseAttributes();
        // `params args: int[]`: `params` is a keyword only before a parameter's name.
        var @params = Current is { Kind: TokenKind.Identifier, Text: "params" } && Peek(1).Kind == TokenKind.Identifier ? NextToken() : null;
        var name = Expect(TokenKind.Identifier);
        Expect(TokenKind.Colon);
        var type = ParseType();
        ExpressionSyntax? @default = null;
        if (Current.Kind == TokenKind.Equals)
        {
            NextToken();
            @default = ParseBinary(0);
        }
        return new ParameterSyntax(Span(@params ?? name, type), name, type) { Attributes = NoDecorators(attributes, "a parameter"), Documentation = documentation, Default = @default, Params = @params };
    }

    /// <summary>
    /// type = ( namedType | functionType ) { "?" | "[" { "," } "]" } ;
    /// (* T? is Option&lt;T&gt;; the lexer's "??" counts as two. Int[] is an array, Int[,] a two-dimensional one *)
    /// </summary>
    internal TypeSyntax ParseType()
    {
        TypeSyntax type = Current.Kind == TokenKind.OpenParen ? ParseParenthesizedType() : ParseNamedType();
        while (true)
        {
            if (Current.Kind is TokenKind.Question or TokenKind.QuestionQuestion)
            {
                int levels = Current.Kind == TokenKind.QuestionQuestion ? 2 : 1;
                var question = NextToken();
                for (int i = 0; i < levels; i++)
                    type = new OptionalTypeSyntax(TextSpan.FromBounds(type.Span.Start, question.Span.End), type);
            }
            else if (IsRankSpecifier())
            {
                NextToken();
                int rank = 1;
                while (Current.Kind == TokenKind.Comma)
                {
                    NextToken();
                    rank++;
                }
                Expect(TokenKind.CloseBracket);
                type = new ArrayTypeSyntax(TextSpan.FromBounds(type.Span.Start, Previous.Span.End), type, rank);
            }
            else
            {
                return type;
            }
        }
    }

    /// <summary><c>[]</c> or <c>[,]</c> after a type: an array rank specifier (rather than, say, an index).</summary>
    private bool IsRankSpecifier() =>
        Current.Kind == TokenKind.OpenBracket && Peek(1).Kind is TokenKind.CloseBracket or TokenKind.Comma;

    /// <summary>
    /// typeArgument = type { "|" type } ;   (* several joined by "|": an error set, as in Result&lt;T, A.X | A.Y&gt; *)
    /// </summary>
    private TypeSyntax ParseTypeArgument()
    {
        var type = ParseType();
        if (Current.Kind != TokenKind.Pipe)
            return type;
        var members = ImmutableArray.CreateBuilder<TypeSyntax>();
        members.Add(type);
        while (Current.Kind == TokenKind.Pipe)
        {
            NextToken();
            members.Add(ParseType());
        }
        return new ErrorSetTypeSyntax(TextSpan.FromBounds(type.Span.Start, Previous.Span.End), members.ToImmutable());
    }

    /// <summary>
    /// openableType = type | IDENT { "." IDENT } "&lt;" { "," } "&gt;" ;   (* an open generic: Repository&lt;&gt;, Map&lt;,&gt; *)
    /// </summary>
    internal TypeSyntax ParseOpenableType()
    {
        int offset = 0;
        while (Peek(offset).Kind == TokenKind.Identifier && Peek(offset + 1).Kind == TokenKind.Dot)
            offset += 2;
        if (Peek(offset).Kind != TokenKind.Identifier || Peek(offset + 1).Kind != TokenKind.Less)
            return ParseType();
        int end = offset + 2;
        while (Peek(end).Kind == TokenKind.Comma)
            end++;
        if (Peek(end).Kind != TokenKind.Greater)
            return ParseType();

        var first = Current;
        var names = ImmutableArray.CreateBuilder<Token>();
        for (int i = 0; i <= end; i++)
        {
            var token = NextToken();
            if (i <= offset && token.Kind == TokenKind.Identifier)
                names.Add(token);
        }
        return new NamedTypeSyntax(SpanFrom(first), [.. names.Take(names.Count - 1)], names[^1], []) { OpenArity = end - offset - 1 };
    }

    /// <summary>namedType = IDENT [ "&lt;" type { "," type } [ "," ] "&gt;" ] ;</summary>
    private NamedTypeSyntax ParseNamedType()
    {
        // `int`, `string`, …: a builtin type's keyword.
        if (Current.Kind == TokenKind.PredefinedTypeKeyword)
        {
            var keyword = NextToken();
            return new NamedTypeSyntax(keyword.Span, [], keyword, []);
        }

        if (Current.Kind == TokenKind.Identifier)
        {
            var first = Current;
            var parts = ImmutableArray.CreateBuilder<Token>();
            parts.Add(NextToken());
            while (Current.Kind == TokenKind.Dot)
            {
                NextToken();
                parts.Add(Expect(TokenKind.Identifier));
            }
            var name = parts[^1];
            parts.RemoveAt(parts.Count - 1);
            var qualifier = parts.ToImmutable();

            if (Current.Kind != TokenKind.Less)
                return new NamedTypeSyntax(SpanFrom(first), qualifier, name, []);

            NextToken();
            var arguments = ParseSeparatedList(ParseTypeArgument, TokenKind.Greater);
            Expect(TokenKind.Greater);
            return new NamedTypeSyntax(SpanFrom(first), qualifier, name, arguments);
        }

        ReportOnce(Current.Span, () => _diagnostics.ReportExpectedType(Current.Span, Current));
        var missing = Missing(TokenKind.Identifier);
        return new NamedTypeSyntax(missing.Span, [], missing, []);
    }

    /// <summary>
    /// functionType = "(" [ type { "," type } [ "," ] ] ")" "=>" type ;
    /// tupleType    = "(" tupleElement "," tupleElement { "," tupleElement } ")" ;
    /// tupleElement = [ IDENT ":" ] type ;
    /// </summary>
    private TypeSyntax ParseParenthesizedType()
    {
        var open = NextToken();
        var elements = ParseSeparatedList(() =>
        {
            var start = Current;
            Token? name = null;
            if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Colon)
            {
                name = NextToken();
                NextToken();
            }
            var type = ParseType();
            return new TupleElementTypeSyntax(Span(start, type), name, type);
        }, TokenKind.CloseParen);
        Expect(TokenKind.CloseParen);

        if (Current.Kind is TokenKind.FatArrow or TokenKind.Arrow)
        {
            Expect(TokenKind.FatArrow);
            if (Previous.Kind != TokenKind.FatArrow)
                NextToken();
            var returnType = ParseType();
            return new FunctionTypeSyntax(Span(open, returnType), [.. elements.Select(e => e.Type)], returnType);
        }

        var tuple = new TupleTypeSyntax(SpanFrom(open), elements);
        if (elements.Length < 2)
            ReportOnce(tuple.Span, () => _diagnostics.ReportTupleTooShort(tuple.Span));
        return tuple;
    }

    /// <summary>qualifiedName = IDENT { "." IDENT } ;</summary>
    private QualifiedNameSyntax ParseQualifiedName()
    {
        var parts = ImmutableArray.CreateBuilder<Token>();
        var first = Expect(TokenKind.Identifier);
        parts.Add(first);
        while (Current.Kind == TokenKind.Dot)
        {
            NextToken();
            parts.Add(Expect(TokenKind.Identifier));
        }
        return new QualifiedNameSyntax(TextSpan.FromBounds(first.Span.Start, Previous.Span.End), parts.ToImmutable());
    }

    private ImmutableArray<T> ParseSeparatedList<T>(Func<T> parseItem, TokenKind close)
    {
        var items = ImmutableArray.CreateBuilder<T>();
        while (Current.Kind != close && Current.Kind != TokenKind.EndOfFile)
        {
            int start = _position;
            items.Add(parseItem());

            if (Current.Kind == TokenKind.Comma)
            {
                NextToken();
                continue;
            }

            if (Current.Kind == close || _position == start || IsListTerminator(Current.Kind))
                break;

            // `f(1 2)`: report the missing ',' and keep parsing items.
            Expect(TokenKind.Comma);
        }
        return items.ToImmutable();
    }

    /// <summary>Tokens that can't continue a list; the caller's Expect(close) reports the error.</summary>
    private static bool IsListTerminator(TokenKind kind) => kind is
        TokenKind.Semicolon or TokenKind.OpenBrace or TokenKind.CloseBrace or TokenKind.EndOfFile or
        TokenKind.FnKeyword or TokenKind.RecordKeyword or TokenKind.EnumKeyword or TokenKind.TraitKeyword or
        TokenKind.ExtendKeyword or TokenKind.LetKeyword or TokenKind.MutKeyword or TokenKind.FatArrow;

    /// <summary>
    /// block = "{" { statement } [ expression ] "}" ;
    /// The optional final expression (no ';') is the block's value.
    /// </summary>
    internal BlockExpressionSyntax ParseBlock() => ParseBlockBody(Expect(TokenKind.OpenBrace));

    /// <summary>The rest of a block after its `{` (<paramref name="open"/>), which has already been read.</summary>
    private BlockExpressionSyntax ParseBlockBody(Token open)
    {
        var noTrailingClosure = _noTrailingClosure;
        _noTrailingClosure = false;
        var statements = ImmutableArray.CreateBuilder<StatementSyntax>();
        ExpressionSyntax? trailing = null;

        while (Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
        {
            // A declaration keyword inside a block almost always means a missing '}' (but `using let`/`using (` is a
            // statement, and an indented `fn` a local function: one at the start of a line is taken to be the next
            // top-level function, as declarations are written there, so a missing '}' doesn't swallow it).
            bool localFunction = (AtFunctionStart() || (Current.Kind == TokenKind.PrivateKeyword && AtFunctionStart(1))) && !StartsLine(Current);
            if ((IsDeclarationStart(Current.Kind) || IsAsyncModifier(0)) && !localFunction &&
                !(Current.Kind == TokenKind.UsingKeyword && Peek(1).Kind is TokenKind.LetKeyword or TokenKind.MutKeyword or TokenKind.OpenParen))
                break;

            int start = _position;
            switch (Current.Kind)
            {
                // `fn Helper(x: int) => int { … }`, `async fn Fetch() { … }`: a local function.
                case TokenKind.FnKeyword:
                case TokenKind.StaticKeyword when AtFunctionStart():
                case TokenKind.Identifier when IsAsyncModifier(0):
                case TokenKind.PrivateKeyword when localFunction:
                {
                    // `private` means nothing here, which the binder says; parsing it keeps the error to that.
                    var @private = Current.Kind == TokenKind.PrivateKeyword ? NextToken() : null;
                    var function = ParseFunction() with { Private = @private };
                    statements.Add(new LocalFunctionStatementSyntax(function.Span, function));
                    break;
                }
                case TokenKind.Semicolon:
                    NextToken();
                    break;
                case TokenKind.LetKeyword or TokenKind.MutKeyword:
                    statements.Add(ParseVariableDeclaration());
                    break;
                case TokenKind.Identifier when IsConstStart():
                {
                    var constant = ParseConst();
                    statements.Add(new ConstStatementSyntax(constant.Span, constant));
                    break;
                }
                case TokenKind.WhileKeyword:
                    statements.Add(ParseWhile());
                    break;
                // `outer: for x in xs { … }`: a loop's label, which `break outer;` and `continue outer;` name.
                case TokenKind.Identifier when Peek(1).Kind == TokenKind.Colon && IsLoopStart(2):
                    statements.Add(ParseLabeledLoop());
                    break;
                case TokenKind.Identifier when IsLockStart():
                    statements.Add(ParseLock());
                    break;
                case TokenKind.ForKeyword:
                    statements.Add(ParseFor());
                    break;
                case TokenKind.ReturnKeyword:
                    statements.Add(ParseReturn());
                    break;
                case TokenKind.TryKeyword:
                    statements.Add(ParseTry());
                    break;
                case TokenKind.UsingKeyword:
                    statements.Add(ParseUsing());
                    break;
                case TokenKind.DeferKeyword:
                    statements.Add(ParseDefer());
                    break;
                // `yield return x;`, `yield break;`: `yield` is a keyword only there, as in C#.
                case TokenKind.Identifier when Current.Text == "yield" && Peek(1).Kind is TokenKind.ReturnKeyword or TokenKind.BreakKeyword:
                {
                    var yieldKeyword = NextToken();
                    ExpressionSyntax? value = null;
                    if (NextToken().Kind == TokenKind.ReturnKeyword)
                        value = ParseExpression();
                    Expect(TokenKind.Semicolon);
                    _sawYield = true;
                    statements.Add(new YieldStatementSyntax(SpanFrom(yieldKeyword), yieldKeyword, value));
                    break;
                }
                // `await for x in stream { … }`, `await using …`: the asynchronous forms, as C#'s `await foreach`/`await using`.
                case TokenKind.Identifier when Current.Text == "await" && Peek(1).Kind is TokenKind.ForKeyword or TokenKind.UsingKeyword:
                {
                    var awaitKeyword = NextToken();
                    statements.Add(Current.Kind == TokenKind.ForKeyword
                        ? ParseFor() with { Await = awaitKeyword }
                        : ParseUsing() switch
                        {
                            VariableDeclarationSyntax declaration => declaration with { Await = awaitKeyword },
                            UsingStatementSyntax statement => statement with { Await = awaitKeyword },
                            var other => other,
                        });
                    break;
                }
                case TokenKind.BreakKeyword or TokenKind.ContinueKeyword:
                {
                    var jump = ParseLoopJump();
                    Expect(TokenKind.Semicolon);
                    statements.Add(jump with { Span = TextSpan.FromBounds(jump.Span.Start, Previous.Span.End) });
                    break;
                }
                // `parallel for x in items { … }`: a plugin's statement.
                case TokenKind.Identifier when PluginKeywordAt<StatementKeyword>() is var (plugin, keyword):
                    statements.AddRange(ExpandPlugin(plugin, keyword.Expand));
                    break;
                // `done: x += 1;`: only a loop can be labelled.
                case TokenKind.Identifier when Peek(1).Kind == TokenKind.Colon:
                {
                    var label = NextToken();
                    NextToken();
                    ReportOnce(label.Span, () => _diagnostics.ReportLabelNotOnLoop(label.Span, label.Text));
                    break;
                }
                default:
                    trailing = ParseExpressionStatementOrTrailing(statements);
                    break;
            }

            // The statement parsers report an error without consuming when they see a token that
            // cannot start anything; skip it so we always make progress.
            if (_position == start)
                NextToken();
        }

        Expect(TokenKind.CloseBrace);
        _noTrailingClosure = noTrailingClosure;
        return new BlockExpressionSyntax(SpanFrom(open), statements.ToImmutable(), trailing);
    }

    /// <summary>
    /// expressionStatement = blockLike [ ";" ] | expression ";" ;
    /// blockLike = if | match | block ;
    /// Returns the expression if it is the block's trailing value (immediately followed by '}').
    /// Like Rust, a statement that starts with 'if', 'match' or '{' ends at its closing brace, and so (like Kotlin) does
    /// one that ends with a trailing closure: `parallel(items) { x => … }`.
    /// </summary>
    private ExpressionSyntax? ParseExpressionStatementOrTrailing(ImmutableArray<StatementSyntax>.Builder statements)
    {
        bool isBlockLike = Current.Kind is TokenKind.IfKeyword or TokenKind.MatchKeyword || (Current.Kind == TokenKind.OpenBrace && !AtRecordSpread());
        var expression = Current.Kind switch
        {
            TokenKind.IfKeyword => ParseIf(),
            TokenKind.MatchKeyword => ParseMatch(),
            TokenKind.OpenBrace when !AtRecordSpread() => ParseBlock(),
            _ => ParseExpression(),
        };
        isBlockLike |= expression.Span.End == _trailingClosureEnd;

        if (Current.Kind == TokenKind.Semicolon)
        {
            NextToken();
            statements.Add(new ExpressionStatementSyntax(
                TextSpan.FromBounds(expression.Span.Start, Previous.Span.End), expression));
            return null;
        }

        if (Current.Kind == TokenKind.CloseBrace)
            return expression;

        if (!isBlockLike && expression is not ErrorExpressionSyntax)
            Expect(TokenKind.Semicolon);

        statements.Add(new ExpressionStatementSyntax(expression.Span, expression));
        return null;
    }

    /// <summary>
    /// variableDeclaration = ( "let" | "mut" ) ( IDENT [ ":" type ] | parenthesizedDesignation ) "=" expression ";" ;
    /// </summary>
    internal StatementSyntax ParseVariableDeclaration()
    {
        var keyword = NextToken();

        // `let Some(x) = value else { … };` or `let Point(x, y) = p;`: a pattern where a name would be (a list, or a name
        // followed by `(`, `.` or `{`, or a regex: `let re"(?<y>\d+)"(y) = line else { … };`).
        if (Current.Kind is TokenKind.OpenBracket or TokenKind.RegexLiteral ||
            (Current.Kind == TokenKind.Identifier && Peek(1).Kind is TokenKind.OpenParen or TokenKind.Dot or TokenKind.OpenBrace))
        {
            var pattern = ParsePattern();
            Expect(TokenKind.Equals);
            var value = ParseExpression();
            if (Current.Kind != TokenKind.ElseKeyword)
            {
                Expect(TokenKind.Semicolon);
                return new LetElseStatementSyntax(SpanFrom(keyword), keyword, pattern, value, null);
            }
            NextToken();
            var @else = ParseBlock();
            if (Current.Kind == TokenKind.Semicolon)
                NextToken();
            return new LetElseStatementSyntax(SpanFrom(keyword), keyword, pattern, value, @else);
        }

        if (Current.Kind == TokenKind.OpenParen)
        {
            // `let (a, (b, _)) = value;`
            var designation = ParseParenthesizedDesignation();
            Expect(TokenKind.Equals);
            var value = ParseExpression();
            Expect(TokenKind.Semicolon);
            return new DeconstructionDeclarationSyntax(SpanFrom(keyword), keyword, designation, value);
        }

        var name = Expect(TokenKind.Identifier);
        TypeSyntax? type = null;
        if (Current.Kind == TokenKind.Colon)
        {
            NextToken();
            type = ParseType();
        }

        Expect(TokenKind.Equals);
        var initializer = ParseExpression();
        Expect(TokenKind.Semicolon);
        return new VariableDeclarationSyntax(SpanFrom(keyword), keyword, name, type, initializer);
    }

    /// <summary>
    /// using = "using" ( "let" | "mut" ) IDENT [ ":" type ] "=" expression ";"
    ///       | "using" "(" [ ( "let" | "mut" ) IDENT [ ":" type ] "=" ] expression ")" block ;
    /// </summary>
    private StatementSyntax ParseUsing()
    {
        var keyword = NextToken();
        if (Current.Kind is TokenKind.LetKeyword or TokenKind.MutKeyword)
        {
            var statement = ParseVariableDeclaration();
            if (statement is VariableDeclarationSyntax declaration)
                return declaration with { Span = SpanFrom(keyword), Using = keyword };
            ReportOnce(statement.Span, () => _diagnostics.ReportUsingDeconstruction(statement.Span));
            return statement;
        }

        Expect(TokenKind.OpenParen);
        Token? name = null;
        TypeSyntax? type = null;
        if (Current.Kind is TokenKind.LetKeyword or TokenKind.MutKeyword)
        {
            NextToken();
            name = Expect(TokenKind.Identifier);
            if (Current.Kind == TokenKind.Colon)
            {
                NextToken();
                type = ParseType();
            }
            Expect(TokenKind.Equals);
        }
        var resource = ParseExpression();
        Expect(TokenKind.CloseParen);
        var body = ParseBlock();
        return new UsingStatementSyntax(Span(keyword, body), keyword, name, type, resource, body);
    }

    /// <summary>
    /// `lock` starts a lock statement when a name, `this` or `(` follows it, as the thing to lock; otherwise it's a name
    /// (`lock = …`, `lock.Wait()`).
    /// </summary>
    private bool IsLockStart() =>
        Current is { Kind: TokenKind.Identifier, Text: "lock" } && Peek(1).Kind is TokenKind.Identifier or TokenKind.ThisKeyword or TokenKind.OpenParen;

    /// <summary>lock = "lock" expression block ;</summary>
    private LockStatementSyntax ParseLock()
    {
        var keyword = NextToken();
        var target = ParseHead(ParseExpression);
        var body = ParseBlock();
        return new LockStatementSyntax(Span(keyword, body), keyword, target, body);
    }

    /// <summary>Whether a loop starts at <paramref name="offset"/>: `while`, `for` or `await for`.</summary>
    private bool IsLoopStart(int offset) =>
        Peek(offset).Kind is TokenKind.WhileKeyword or TokenKind.ForKeyword ||
        (Peek(offset) is { Kind: TokenKind.Identifier, Text: "await" } && Peek(offset + 1).Kind == TokenKind.ForKeyword);

    /// <summary>labeledLoop = IDENT ":" ( while | [ "await" ] for ) ;</summary>
    private StatementSyntax ParseLabeledLoop()
    {
        var label = NextToken();
        NextToken();
        StatementSyntax loop;
        if (Current.Kind == TokenKind.WhileKeyword)
        {
            loop = ParseWhile() with { Label = label };
        }
        else
        {
            var awaitKeyword = Current.Kind == TokenKind.ForKeyword ? null : NextToken();
            loop = ParseFor() with { Await = awaitKeyword, Label = label };
        }
        return loop with { Span = TextSpan.FromBounds(label.Span.Start, loop.Span.End) };
    }

    /// <summary>
    /// ( "break" | "continue" ) [ IDENT ] : the label names the loop to leave or go round again, and is taken to be one
    /// only where the statement or match arm ends after it, so a missing ';' isn't mistaken for one.
    /// </summary>
    private StatementSyntax ParseLoopJump()
    {
        var keyword = NextToken();
        var label = Current.Kind == TokenKind.Identifier && Peek(1).Kind is TokenKind.Semicolon or TokenKind.Comma or TokenKind.CloseBrace
            ? NextToken()
            : null;
        var span = SpanFrom(keyword);
        return keyword.Kind == TokenKind.BreakKeyword
            ? new BreakStatementSyntax(span, keyword) { Label = label }
            : new ContinueStatementSyntax(span, keyword) { Label = label };
    }

    /// <summary>while = "while" expression block ;</summary>
    private WhileStatementSyntax ParseWhile()
    {
        var keyword = NextToken();
        var condition = ParseHead(ParseExpression);
        var body = ParseBlock();
        return new WhileStatementSyntax(Span(keyword, body), condition, body);
    }

    /// <summary>
    /// for = "for" ( IDENT | parenthesizedDesignation ) "in" expression [ "by" expression ] block ; `by` is a keyword
    /// only there, after the range, where a name couldn't follow.
    /// </summary>
    private ForStatementSyntax ParseFor()
    {
        var keyword = NextToken();
        ParenthesizedDesignationSyntax? deconstruction = null;
        Token variable;
        if (Current.Kind == TokenKind.OpenParen)
        {
            deconstruction = ParseParenthesizedDesignation();
            variable = Missing(TokenKind.Identifier);
        }
        else
        {
            variable = Expect(TokenKind.Identifier);
        }
        Expect(TokenKind.InKeyword);
        var range = ParseHead(ParseExpression);
        Token? by = null;
        ExpressionSyntax? step = null;
        if (Current.Kind == TokenKind.Identifier && Current.Text == "by")
        {
            by = NextToken();
            step = ParseHead(ParseExpression);
        }
        var body = ParseBlock();
        return new ForStatementSyntax(Span(keyword, body), variable, range, body) { Deconstruction = deconstruction, Step = step, By = by };
    }

    /// <summary>
    /// parenthesizedDesignation = "(" designation "," designation { "," designation } ")" ;
    /// designation              = IDENT | parenthesizedDesignation ;   (* "_" discards *)
    /// </summary>
    private ParenthesizedDesignationSyntax ParseParenthesizedDesignation()
    {
        var open = Expect(TokenKind.OpenParen);
        var elements = ParseSeparatedList(
            () => Current.Kind == TokenKind.OpenParen
                ? ParseParenthesizedDesignation()
                : (DesignationSyntax)new SingleDesignationSyntax(Current.Span, Expect(TokenKind.Identifier)),
            TokenKind.CloseParen);
        Expect(TokenKind.CloseParen);
        var designation = new ParenthesizedDesignationSyntax(SpanFrom(open), elements);
        if (elements.Length < 2)
            ReportOnce(designation.Span, () => _diagnostics.ReportTupleTooShort(designation.Span));
        return designation;
    }

    /// <summary>return = "return" [ expression ] ";" ;</summary>
    private ReturnStatementSyntax ParseReturn(bool requireSemicolon = true)
    {
        var keyword = NextToken();
        ExpressionSyntax? value = Current.Kind is TokenKind.Semicolon or TokenKind.CloseBrace or TokenKind.Comma
            ? null
            : ParseExpression();
        if (requireSemicolon)
            Expect(TokenKind.Semicolon);
        return new ReturnStatementSyntax(SpanFrom(keyword), keyword, value);
    }

    private ExpressionSyntax ParseStandaloneExpression()
    {
        var expression = ParseExpression();
        if (Current.Kind != TokenKind.EndOfFile)
            ReportOnce(Current.Span, () => _diagnostics.ReportUnexpectedTokenInInterpolation(Current.Span, Current));
        return expression;
    }

    /// <summary>expression = assignment ;</summary>
    internal ExpressionSyntax ParseExpression() => ParseAssignment();

    /// <summary>assignment = conditional [ assignOp assignment ] ;   (right-associative)</summary>
    private ExpressionSyntax ParseAssignment()
    {
        var target = ParseConditional();
        Token op;
        if (AtShiftRightAssignment())
            op = JoinGreaters(TokenKind.GreaterGreaterEquals);
        else if (SyntaxFacts.IsAssignmentOperator(Current.Kind))
            op = NextToken();
        else
            return target;

        var value = ParseAssignment();
        return new AssignmentExpressionSyntax(Span(target, value), target, op, value);
    }

    /// <summary>
    /// conditional = binary [ "?" expression ":" conditional ] ;   (right-associative, as C#'s)
    /// <c>c ? a : b</c> is <c>if c { a } else { b }</c>.
    /// </summary>
    private ExpressionSyntax ParseConditional()
    {
        var condition = ParseBinary(0);
        if (Current.Kind != TokenKind.Question || !IsConditionalQuestion())
            return condition;

        var question = NextToken();
        var whenTrue = ParseExpression();
        Expect(TokenKind.Colon);
        var whenFalse = ParseConditional();
        static BlockExpressionSyntax Block(ExpressionSyntax value) => new(value.Span, [], value);
        return new IfExpressionSyntax(Span(condition, whenFalse), condition, Block(whenTrue), Block(whenFalse)) { Question = question };
    }

    /// <summary>
    /// Whether the current <c>?</c> starts <c>? a : b</c> rather than being the <c>?</c> operator (<c>parse(s)? + 1</c>):
    /// an operand follows (not a block, so <c>if x? { … }</c> is unchanged) and a <c>:</c> comes before the expression
    /// ends, outside any brackets.
    /// </summary>
    private bool IsConditionalQuestion()
    {
        if (!StartsOperand(Peek(1).Kind) || Peek(1).Kind == TokenKind.OpenBrace)
            return false;
        int depth = 0;
        for (int i = 1; ; i++)
        {
            switch (Peek(i).Kind)
            {
                case TokenKind.OpenParen or TokenKind.OpenBracket or TokenKind.OpenBrace:
                    depth++;
                    break;
                case TokenKind.CloseParen or TokenKind.CloseBracket or TokenKind.CloseBrace:
                    if (depth-- == 0)
                        return false;
                    break;
                case TokenKind.Colon when depth == 0:
                    return true;
                case TokenKind.Comma or TokenKind.FatArrow when depth == 0:
                    return false;
                case TokenKind.Semicolon or TokenKind.EndOfFile:
                    return false;
            }
        }
    }

    /// <summary><c>?&gt;</c>, written without a space (so <c>a? &gt; b</c> still compares), which isn't a token of its own so <c>List&lt;int?&gt;</c> still closes.</summary>
    private bool AtOptionalPipe() =>
        Current.Kind == TokenKind.Question && Peek(1).Kind == TokenKind.Greater && Peek(1).Span.Start == Current.Span.End;

    /// <summary><c>&gt;&gt;</c>, written without a space: two tokens, so <c>List&lt;List&lt;int&gt;&gt;</c> still closes both lists.</summary>
    private bool AtShiftRight() =>
        Current.Kind == TokenKind.Greater && Peek(1).Kind == TokenKind.Greater && Peek(1).Span.Start == Current.Span.End;

    /// <summary><c>&gt;&gt;=</c>, written without a space: a <c>&gt;</c> and a <c>&gt;=</c>.</summary>
    private bool AtShiftRightAssignment() =>
        Current.Kind == TokenKind.Greater && Peek(1).Kind == TokenKind.GreaterEquals && Peek(1).Span.Start == Current.Span.End;

    /// <summary>Reads the two tokens of <c>&gt;&gt;</c> or <c>&gt;&gt;=</c> as one.</summary>
    private Token JoinGreaters(TokenKind kind)
    {
        var first = NextToken();
        var second = NextToken();
        return new Token(kind, TextSpan.FromBounds(first.Span.Start, second.Span.End), first.Text + second.Text);
    }

    /// <summary>
    /// binary = unary { binaryOp binary } ;   precedence climbing, see <see cref="SyntaxFacts.GetBinaryPrecedence"/>
    /// unary  = ( "-" | "!" | "~" | "^" ) unary | ( ".." | "..<" ) [ binary ] | postfix ;   (* "^" and an open range only mean something in "[…]" *)
    /// </summary>
    private ExpressionSyntax ParseBinary(int parentPrecedence)
    {
        ExpressionSyntax left;
        int unaryPrecedence = SyntaxFacts.GetUnaryPrecedence(Current.Kind);
        if (Current.Kind == TokenKind.Minus && Peek(1) is { Kind: TokenKind.IntegerLiteral, Value: NegatableLiteral min } &&
            !IsPostfixStart(Peek(2).Kind) && unaryPrecedence >= parentPrecedence)
        {
            // `-2147483648`: the one literal too large for Int on its own, as in C#.
            var minus = NextToken();
            var number = NextToken();
            left = new LiteralExpressionSyntax(SpanFrom(minus), number, min.Negated);
        }
        else if (Current is { Kind: TokenKind.Identifier, Text: "await" } && StartsOperand(Peek(1).Kind) &&
                 (_inAsync || Peek(1).Kind != TokenKind.OpenParen) && CastPrecedence >= parentPrecedence)
        {
            // `await task`: like C#'s, a keyword only when an operand follows, and it binds like a unary operator.
            var keyword = NextToken();
            var operand = ParseBinary(CastPrecedence);
            left = new AwaitExpressionSyntax(Span(keyword, operand), keyword, operand);
        }
        else if (Current.Kind == TokenKind.OpenParen && CastPrecedence >= parentPrecedence && IsCast())
        {
            // `(Int)x`: binds like a unary operator, so `(Int)x.y` casts `x.y`.
            var open = NextToken();
            var type = ParseType();
            Expect(TokenKind.CloseParen);
            var operand = ParseBinary(CastPrecedence);
            left = new CastExpressionSyntax(Span(open, operand), type, operand);
        }
        else if (unaryPrecedence != 0 && unaryPrecedence >= parentPrecedence)
        {
            var op = NextToken();
            var operand = ParseBinary(unaryPrecedence);
            left = new UnaryExpressionSyntax(Span(op, operand), op, operand);
        }
        else if (Current.Kind is TokenKind.DotDot or TokenKind.DotDotLess && RangePrecedence >= parentPrecedence)
        {
            // `xs[..3]`, `xs[..<3]`, `xs[..]`: a slice's range without a start.
            var op = NextToken();
            var end = AtOpenRangeEnd() ? null : ParseBinary(RangePrecedence);
            left = new RangeExpressionSyntax(TextSpan.FromBounds(op.Span.Start, end?.Span.End ?? op.Span.End), null, op, end);
        }
        else
        {
            left = ParsePostfix(ParsePrimary());
        }

        while (true)
        {
            // isExpression = binary "is" pattern ;
            if (Current.Kind == TokenKind.IsKeyword && SyntaxFacts.IsPrecedence > parentPrecedence)
            {
                NextToken();
                var pattern = ParsePattern();
                left = new IsExpressionSyntax(TextSpan.FromBounds(left.Span.Start, pattern.Span.End), left, pattern);
                continue;
            }

            // `x ?> f`: binds like `|>`.
            int pipePrecedence = SyntaxFacts.GetBinaryPrecedence(TokenKind.PipeGreater);
            if (AtOptionalPipe() && pipePrecedence > parentPrecedence)
            {
                var question = NextToken();
                NextToken();
                var function = ParseBinary(pipePrecedence);
                left = new PipeExpressionSyntax(Span(left, function), left, question, function) { IsOptional = true };
                continue;
            }

            // `x >>= 1` is an assignment, not `x > (>= 1)`.
            if (AtShiftRightAssignment())
                return left;
            bool shift = AtShiftRight();
            int precedence = SyntaxFacts.GetBinaryPrecedence(shift ? TokenKind.GreaterGreater : Current.Kind);
            if (precedence == 0 || precedence <= parentPrecedence)
                return left;

            var op = shift ? JoinGreaters(TokenKind.GreaterGreater) : NextToken();
            if (op.Kind is TokenKind.DotDot or TokenKind.DotDotLess && AtOpenRangeEnd())
            {
                // `xs[2..]`: a slice's range without an end.
                left = new RangeExpressionSyntax(TextSpan.FromBounds(left.Span.Start, op.Span.End), left, op, null);
                continue;
            }
            var right = ParseBinary(SyntaxFacts.IsRightAssociative(op.Kind) ? precedence - 1 : precedence);
            left = op.Kind switch
            {
                TokenKind.PipeGreater => new PipeExpressionSyntax(Span(left, right), left, op, right),
                TokenKind.DotDot or TokenKind.DotDotLess => new RangeExpressionSyntax(Span(left, right), left, op, right),
                _ => new BinaryExpressionSyntax(Span(left, right), left, op, right),
            };
        }
    }

    /// <summary>
    /// postfix = primary { "(" [ expression { "," expression } [ "," ] ] ")" [ trailingClosure ] | "." IDENT | "?" | "?." IDENT postfixChain }
    ///         | ( IDENT | postfix "." IDENT ) trailingClosure ;
    /// After "?." the rest of the chain is parsed on an implicit receiver, so `a?.b.c()` skips `.c()` too when `a` is None.
    /// </summary>
    private ExpressionSyntax ParsePostfix(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (Current.Kind)
            {
                case TokenKind.QuestionDot:
                {
                    var receiver = new ImplicitReceiverSyntax(NextToken().Span);
                    var name = Expect(TokenKind.Identifier);
                    var first = new MemberAccessExpressionSyntax(TextSpan.FromBounds(receiver.Span.Start, Previous.Span.End), receiver, name);
                    var chain = ParsePostfix(first);
                    return new ConditionalAccessExpressionSyntax(Span(expression, chain), expression, chain);
                }
                // `?>` and `c ? a : b` are left for the operators.
                case TokenKind.Question when AtOptionalPipe() || IsConditionalQuestion():
                    return expression;
                case TokenKind.Question:
                    NextToken();
                    expression = new TryExpressionSyntax(TextSpan.FromBounds(expression.Span.Start, Previous.Span.End), expression);
                    break;
                case TokenKind.OpenParen:
                {
                    NextToken();
                    // Lambdas (and trailing closures) are fine inside an argument list, even within a match guard or an `if`'s head.
                    var (inGuard, noTrailingClosure) = (_inGuard, _noTrailingClosure);
                    (_inGuard, _noTrailingClosure) = (false, false);
                    var arguments = ParseSeparatedList(ParseArgument, TokenKind.CloseParen);
                    (_inGuard, _noTrailingClosure) = (inGuard, noTrailingClosure);
                    Expect(TokenKind.CloseParen);
                    expression = new CallExpressionSyntax(
                        TextSpan.FromBounds(expression.Span.Start, Previous.Span.End), expression, arguments);
                    if (AtObjectInitializer())
                        return ParseObjectInitializer(expression);
                    if (AtTrailingClosure())
                        return ParseTrailingClosure(expression);
                    break;
                }
                // `Window { Title: … }`: read as an initializer so the binder can say it needs its `()`.
                case TokenKind.OpenBrace when expression is NameExpressionSyntax or MemberAccessExpressionSyntax && AtObjectInitializer():
                    return ParseObjectInitializer(expression);
                // `concurrency { … }`, `items.each { x => … }`: a call whose only argument is a trailing closure.
                case TokenKind.OpenBrace when expression is NameExpressionSyntax or MemberAccessExpressionSyntax && AtTrailingClosure():
                    return ParseTrailingClosure(expression);
                case TokenKind.OpenBracket:
                {
                    NextToken();
                    var noTrailingClosure = _noTrailingClosure;
                    _noTrailingClosure = false;
                    var indices = ParseSeparatedList(ParseExpression, TokenKind.CloseBracket);
                    _noTrailingClosure = noTrailingClosure;
                    Expect(TokenKind.CloseBracket);
                    expression = new IndexExpressionSyntax(
                        TextSpan.FromBounds(expression.Span.Start, Previous.Span.End), expression, indices);
                    break;
                }
                case TokenKind.Dot:
                {
                    NextToken();
                    var member = Expect(TokenKind.Identifier);
                    var typeArguments = ParseTypeArgumentsIfGeneric();
                    expression = new MemberAccessExpressionSyntax(
                        TextSpan.FromBounds(expression.Span.Start, Previous.Span.End), expression, member) { TypeArguments = typeArguments };
                    break;
                }
                default:
                    return expression;
            }
        }
    }

    /// <summary>
    /// A `{` that starts a trailing closure: not in an `if`/`while`/`for`/`match` head (where it's the body), and not a
    /// record spread.
    /// </summary>
    private bool AtTrailingClosure() => Current.Kind == TokenKind.OpenBrace && !_noTrailingClosure && !AtRecordSpread();

    /// <summary>
    /// A `{` that starts an object initializer: `{ Name:` can't start a closure (a closure's typed parameters are in
    /// parentheses) or a block. Not where a trailing closure couldn't be either, where the `{` is a body.
    /// </summary>
    private bool AtObjectInitializer() =>
        Current.Kind == TokenKind.OpenBrace && !_noTrailingClosure &&
        Peek(1).Kind == TokenKind.Identifier && Peek(2).Kind == TokenKind.Colon;

    /// <summary>
    /// objectInitializer = call "{" memberInits "}" ;
    /// </summary>
    private ExpressionSyntax ParseObjectInitializer(ExpressionSyntax creation)
    {
        var members = ParseInitializerMembers();
        var initializer = new ObjectInitializerExpressionSyntax(TextSpan.FromBounds(creation.Span.Start, Previous.Span.End), creation, members);

        // As after a trailing closure: `Window() { … }.Show()` carries on, but a `(`, `[` or `{` on the next line starts
        // a new statement.
        return Current.Kind is TokenKind.Dot or TokenKind.QuestionDot or TokenKind.Question ? ParsePostfix(initializer) : initializer;
    }

    /// <summary>
    /// memberInits = "{" [ memberInit { "," memberInit } [ "," ] ] "}" ;
    /// memberInit  = IDENT ":" ( nestedInit | expression ) ;
    /// </summary>
    private ImmutableArray<FieldUpdateSyntax> ParseInitializerMembers()
    {
        Expect(TokenKind.OpenBrace);
        var members = ImmutableArray.CreateBuilder<FieldUpdateSyntax>();
        var noTrailingClosure = _noTrailingClosure;
        _noTrailingClosure = false;
        while (Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
        {
            var name = Expect(TokenKind.Identifier);
            Expect(TokenKind.Colon);
            var value = Current.Kind == TokenKind.OpenBrace && !AtRecordSpread() ? ParseNestedInitializer() : ParseExpression();
            members.Add(new FieldUpdateSyntax(SpanFrom(name), name, value));
            if (Current.Kind != TokenKind.Comma)
                break;
            NextToken();
        }
        _noTrailingClosure = noTrailingClosure;
        Expect(TokenKind.CloseBrace);
        return members.ToImmutable();
    }

    /// <summary>
    /// A member's value in braces, as in C#: properties of the object it holds (`{ Size: 12 }`, or `{}`), or elements to
    /// add to the collection it holds (`{ "a", "b" }`), each `{ … }` in that giving `Add` several arguments. A block
    /// as the value needs parentheses.
    /// nestedInit       = memberInits | "{" collectionElement { "," collectionElement } [ "," ] "}" ;
    /// collectionElement = expression | "{" expression { "," expression } [ "," ] "}" ;
    /// </summary>
    private ExpressionSyntax ParseNestedInitializer()
    {
        var open = Current;
        if (Peek(1).Kind == TokenKind.CloseBrace || (Peek(1).Kind == TokenKind.Identifier && Peek(2).Kind == TokenKind.Colon))
        {
            var members = ParseInitializerMembers();
            return new NestedInitializerSyntax(SpanFrom(open), members);
        }

        NextToken();
        var elements = ImmutableArray.CreateBuilder<CollectionElementSyntax>();
        var noTrailingClosure = _noTrailingClosure;
        _noTrailingClosure = false;
        while (Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
        {
            var start = Current;
            if (Current.Kind == TokenKind.OpenBrace && !AtRecordSpread())
            {
                NextToken();
                var arguments = ImmutableArray.CreateBuilder<ExpressionSyntax>();
                while (Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
                {
                    arguments.Add(ParseExpression());
                    if (Current.Kind != TokenKind.Comma)
                        break;
                    NextToken();
                }
                Expect(TokenKind.CloseBrace);
                elements.Add(new CollectionElementSyntax(SpanFrom(start), arguments.ToImmutable()));
            }
            else
            {
                var element = ParseExpression();
                elements.Add(new CollectionElementSyntax(element.Span, [element]));
            }
            if (Current.Kind != TokenKind.Comma)
                break;
            NextToken();
        }
        _noTrailingClosure = noTrailingClosure;
        Expect(TokenKind.CloseBrace);
        return new CollectionInitializerSyntax(SpanFrom(open), elements.ToImmutable());
    }

    /// <summary>
    /// trailingClosure = "{" [ lambdaParameters "=>" ] { statement } [ expression ] "}" ;
    /// Like Kotlin's and Swift's: `f(a) { x => … }` is `f(a, x => { … })`, and `f { … }` is `f(() => { … })`. A closure
    /// that awaits is async: `Retry(3) { await Fetch() }` is `Retry(3, async () => { await Fetch() })`.
    /// <paramref name="callee"/> is the call it's added to, or (when there are no parentheses) the function.
    /// </summary>
    private ExpressionSyntax ParseTrailingClosure(ExpressionSyntax callee)
    {
        var open = NextToken();
        ImmutableArray<LambdaParameterSyntax> parameters = [];
        if ((Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.FatArrow) ||
            (Current.Kind == TokenKind.OpenParen && IsParenthesizedLambda()))
        {
            parameters = ParseLambdaParameters(attributes: true);
            Expect(TokenKind.FatArrow);
        }

        // Whether it's async isn't known until its end, so `await` is read as an operator throughout. It's async if its
        // body, as plugins have rewritten it, awaits other than in a lambda of its own.
        var (outerYield, outerAsync, outerContext) = (_sawYield, _inAsync, _asyncContext);
        (_inAsync, _asyncContext) = (true, AsyncContext.IfAwaited);
        var body = ParseBlockBody(open);
        (_sawYield, _inAsync, _asyncContext) = (outerYield, outerAsync, outerContext);
        var closure = new LambdaExpressionSyntax(body.Span, parameters, body)
        {
            Async = SyntaxWalker.Awaits(body) ? new Token(TokenKind.Identifier, new TextSpan(open.Span.Start, 0), "async") : null,
        };

        var call = callee is CallExpressionSyntax withArguments
            ? withArguments with { Span = Span(callee, closure), Arguments = withArguments.Arguments.Add(closure) }
            : new CallExpressionSyntax(Span(callee, closure), callee, [closure]);
        _trailingClosureEnd = call.Span.End;

        // `f { … }.Wait()` carries on, but a `(`, `[` or `{` on the next line starts a new statement.
        return Current.Kind is TokenKind.Dot or TokenKind.QuestionDot or TokenKind.Question ? ParsePostfix(call) : call;
    }

    /// <summary>
    /// primary = INT | DOUBLE | CHAR | STRING | interpolatedString | "true" | "false"
    ///         | IDENT | "(" expression ")" | block | if ;
    /// </summary>
    private ExpressionSyntax ParsePrimary()
    {
        // `typeof(Point)`, `nameof(order.Total)`: as in C#, keywords before a `(`.
        if (Current is { Kind: TokenKind.Identifier, Text: "typeof" or "nameof" } && Peek(1).Kind == TokenKind.OpenParen)
        {
            var keyword = NextToken();
            NextToken();
            if (keyword.Text == "typeof")
            {
                var type = ParseOpenableType();
                Expect(TokenKind.CloseParen);
                return new TypeOfExpressionSyntax(SpanFrom(keyword), keyword, type);
            }
            var operand = ParseExpression();
            Expect(TokenKind.CloseParen);
            return new NameOfExpressionSyntax(SpanFrom(keyword), keyword, operand);
        }

        switch (Current.Kind)
        {
            case TokenKind.IntegerLiteral or TokenKind.DoubleLiteral or TokenKind.DurationLiteral or TokenKind.CharLiteral or TokenKind.StringLiteral:
            {
                var literal = NextToken();
                return new LiteralExpressionSyntax(literal.Span, literal, LiteralValue(literal));
            }
            case TokenKind.TrueKeyword or TokenKind.FalseKeyword:
            {
                var literal = NextToken();
                return new LiteralExpressionSyntax(literal.Span, literal, literal.Kind == TokenKind.TrueKeyword);
            }
            case TokenKind.InterpolatedStringLiteral:
                return ParseInterpolatedString();
            case TokenKind.RegexLiteral:
            {
                var literal = NextToken();
                return new RegexExpressionSyntax(literal.Span, literal);
            }
            case TokenKind.MarkupLiteral:
                return ParseMarkup();
            case TokenKind.NullKeyword:
            {
                var keyword = NextToken();
                return new NullLiteralExpressionSyntax(keyword.Span, keyword);
            }
            case TokenKind.Identifier when Peek(1).Kind == TokenKind.FatArrow && !_inGuard:
                return ParseLambda();
            // `async x => …`, `async (x) => …`
            case TokenKind.Identifier when Current.Text == "async" && !_inGuard &&
                                           ((Peek(1).Kind == TokenKind.Identifier && Peek(2).Kind == TokenKind.FatArrow) ||
                                            (Peek(1).Kind == TokenKind.OpenParen && IsParenthesizedLambda(start: 1))):
            {
                var asyncKeyword = NextToken();
                var outerAsync = _inAsync;
                _inAsync = true;
                var lambda = ParseLambda(isAsync: true);
                _inAsync = outerAsync;
                return lambda with { Span = TextSpan.FromBounds(asyncKeyword.Span.Start, lambda.Span.End), Async = asyncKeyword };
            }
            // A builtin type's keyword is used like its name: `int.Parse(s)`, `string.Join(…)`, `int[5]`.
            case TokenKind.Identifier or TokenKind.ThisKeyword or TokenKind.PredefinedTypeKeyword:
            {
                var identifier = NextToken();
                // `base` only reaches the base class's members, as in C#.
                if (identifier.Text == "base" && Current.Kind != TokenKind.Dot)
                {
                    ReportOnce(identifier.Span, () => _diagnostics.ReportClassMember(identifier.Span,
                        "'base' isn't a value; it calls the base class's version of a method, as in 'base.F()'."));
                    return new ErrorExpressionSyntax(identifier.Span);
                }
                var typeArguments = identifier.Kind == TokenKind.Identifier ? ParseTypeArgumentsIfGeneric() : [];
                return new NameExpressionSyntax(SpanFrom(identifier), identifier) { TypeArguments = typeArguments };
            }
            case TokenKind.OpenParen when IsParenthesizedLambda():
                return ParseLambda();
            case TokenKind.OpenParen:
            {
                // `(e)`, or a tuple: `(1, "a")`, `(x: 1, y: 2)`.
                var open = NextToken();
                var first = ParseTupleElement();
                if (first.Name is null && Current.Kind != TokenKind.Comma)
                {
                    Expect(TokenKind.CloseParen);
                    return new ParenthesizedExpressionSyntax(SpanFrom(open), first.Expression);
                }

                var elements = ImmutableArray.CreateBuilder<TupleElementSyntax>();
                elements.Add(first);
                while (Current.Kind == TokenKind.Comma && Peek(1).Kind != TokenKind.CloseParen)
                {
                    NextToken();
                    elements.Add(ParseTupleElement());
                }
                if (Current.Kind == TokenKind.Comma)
                    NextToken();
                Expect(TokenKind.CloseParen);
                var tuple = new TupleExpressionSyntax(SpanFrom(open), elements.ToImmutable());
                if (elements.Count < 2)
                    ReportOnce(tuple.Span, () => _diagnostics.ReportTupleTooShort(tuple.Span));
                return tuple;
            }
            case TokenKind.OpenBracket:
            {
                var open = NextToken();
                var elements = ParseSeparatedList(ParseCollectionElement, TokenKind.CloseBracket);
                Expect(TokenKind.CloseBracket);
                return new CollectionExpressionSyntax(SpanFrom(open), elements);
            }
            case TokenKind.ThrowKeyword:
            {
                var keyword = NextToken();
                var exception = ParseExpression();
                return new ThrowExpressionSyntax(Span(keyword, exception), keyword, exception);
            }
            case TokenKind.OpenBrace when AtRecordSpread():
                return ParseRecordSpread();
            case TokenKind.OpenBrace:
                return ParseBlock();
            case TokenKind.IfKeyword:
                return ParseIf();
            case TokenKind.MatchKeyword:
                return ParseMatch();
            default:
                ReportOnce(Current.Span, () => _diagnostics.ReportExpectedExpression(Current.Span, Current));
                return new ErrorExpressionSyntax(new TextSpan(Current.Span.Start, 0));
        }
    }

    /// <summary>typeArguments = "&lt;" type { "," type } "&gt;" ;   only where <see cref="LooksLikeTypeArguments"/> says so.</summary>
    private ImmutableArray<TypeSyntax> ParseTypeArgumentsIfGeneric()
    {
        if (Current.Kind != TokenKind.Less || !LooksLikeTypeArguments())
            return [];
        NextToken();
        var arguments = ParseSeparatedList(ParseType, TokenKind.Greater);
        Expect(TokenKind.Greater);
        return arguments;
    }

    /// <summary>
    /// C#'s rule for <c>f&lt;A, B&gt;(x)</c> versus <c>f &lt; A</c>: at a '&lt;' after a name, the tokens up to the
    /// matching '&gt;' must be able to form type arguments, and the token after it must be one of
    /// <c>( ) ] } : ; , . ?. ? == != | &amp;&amp; || [</c>. So <c>f(a &lt; b, c &gt; (d))</c> is a generic call, as in C#.
    /// </summary>
    private bool LooksLikeTypeArguments()
    {
        int depth = 0;
        for (int offset = 0; ; offset++)
        {
            switch (Peek(offset).Kind)
            {
                case TokenKind.Less:
                    depth++;
                    break;
                case TokenKind.Greater when --depth == 0:
                    return Peek(offset + 1).Kind is TokenKind.OpenParen or TokenKind.CloseParen or TokenKind.CloseBracket
                        or TokenKind.CloseBrace or TokenKind.Colon or TokenKind.Semicolon or TokenKind.Comma or TokenKind.Dot
                        or TokenKind.QuestionDot or TokenKind.Question or TokenKind.EqualsEquals or TokenKind.BangEquals
                        or TokenKind.Pipe or TokenKind.AmpersandAmpersand or TokenKind.PipePipe or TokenKind.PipeGreater or TokenKind.OpenBracket
                        or TokenKind.EndOfFile;
                case TokenKind.Greater or TokenKind.Identifier or TokenKind.PredefinedTypeKeyword or TokenKind.Dot or TokenKind.Comma or TokenKind.Question
                    or TokenKind.QuestionQuestion or TokenKind.OpenBracket or TokenKind.CloseBracket or TokenKind.OpenParen
                    or TokenKind.CloseParen or TokenKind.Colon:
                    break;
                // A function type's `=>` follows its parameter list's `)`, unlike a lambda's or a match arm's.
                case TokenKind.FatArrow when Peek(offset - 1).Kind == TokenKind.CloseParen:
                    break;
                default:
                    return false;
            }
        }
    }

    /// <summary>argument = [ IDENT ":" ] ( expression | "out" [ "let" | "mut" ] IDENT | "ref" expression ) ;</summary>
    private ExpressionSyntax ParseArgument()
    {
        // `retries: 5`: a named argument.
        if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Colon)
        {
            var parameterName = NextToken();
            NextToken();
            var value = ParseArgument();
            return new NamedArgumentSyntax(Span(parameterName, value), parameterName, value);
        }

        // `ref x`: `ref` is a keyword only before a name, so it can still be one itself.
        if (Current is { Kind: TokenKind.Identifier, Text: "ref" } && Peek(1).Kind == TokenKind.Identifier)
        {
            var refKeyword = NextToken();
            var target = ParseExpression();
            return new RefArgumentSyntax(Span(refKeyword, target), refKeyword, target);
        }
        if (Current.Kind != TokenKind.OutKeyword)
            return ParseExpression();
        var keyword = NextToken();
        Token? declaration = Current.Kind is TokenKind.LetKeyword or TokenKind.MutKeyword ? NextToken() : null;
        var name = Expect(TokenKind.Identifier);
        return new OutArgumentSyntax(SpanFrom(keyword), keyword, declaration, name);
    }

    /// <summary>A `{` that starts a record spread rather than a block: no block starts with `...`.</summary>
    private bool AtRecordSpread() => Current.Kind == TokenKind.OpenBrace && (Peek(1).Kind == TokenKind.Ellipsis || AtSpreadWithTwoDots(1));

    /// <summary>
    /// C#'s `..` where a spread goes (`[0, ..xs]`, `{ ..p, y: 5 }`), rather than a range without a start (`..3`, `..^1`
    /// or `..`), which isn't one there either but wasn't meant as a spread.
    /// </summary>
    private bool AtSpreadWithTwoDots(int offset = 0) =>
        Peek(offset).Kind == TokenKind.DotDot &&
        Peek(offset + 1).Kind is not (TokenKind.IntegerLiteral or TokenKind.Caret or TokenKind.CloseBracket or TokenKind.CloseBrace or TokenKind.Comma);

    /// <summary>The `...` of a spread, or `..` in its place, which is an error saying to write `...` (<paramref name="example"/>) and otherwise a spread.</summary>
    private Token NextSpreadDots(string example)
    {
        if (Current.Kind == TokenKind.DotDot)
            ReportOnce(Current.Span, () => _diagnostics.ReportSpreadWithTwoDots(Current.Span, example));
        return NextToken();
    }

    /// <summary>
    /// recordSpread = "{" "..." expression { "," fieldUpdate } [ "," ] "}" ;
    /// fieldUpdate  = IDENT { "." IDENT | "[" expression "]" } [ ":" expression ] ;   (* `height` alone is `height: height` *)
    /// </summary>
    private RecordSpreadExpressionSyntax ParseRecordSpread()
    {
        var open = NextToken();
        NextSpreadDots("{ ...p, y: 5 }");
        var source = ParseExpression();
        var updates = ImmutableArray.CreateBuilder<FieldUpdateSyntax>();
        while (Current.Kind == TokenKind.Comma)
        {
            NextToken();
            if (Current.Kind == TokenKind.CloseBrace)
                break;
            var name = Expect(TokenKind.Identifier);
            // `address.city: "Leeds"` changes a field of a record within the record, and `cells[i].worker: "a"` an
            // item of a collection within it.
            var path = ImmutableArray.CreateBuilder<Token>();
            var tail = ImmutableArray.CreateBuilder<SpreadStepSyntax>();
            while (Current.Kind is TokenKind.Dot or TokenKind.OpenBracket)
            {
                var start = NextToken();
                if (start.Kind == TokenKind.OpenBracket)
                {
                    var index = ParseExpression();
                    var close = Expect(TokenKind.CloseBracket);
                    tail.Add(new SpreadStepSyntax(TextSpan.FromBounds(start.Span.Start, close.Span.End), null, index));
                }
                else if (tail.Count == 0)
                {
                    path.Add(Expect(TokenKind.Identifier));
                }
                else
                {
                    var field = Expect(TokenKind.Identifier);
                    tail.Add(new SpreadStepSyntax(TextSpan.FromBounds(start.Span.Start, field.Span.End), field, null));
                }
            }
            ExpressionSyntax? value = null;
            if (Current.Kind == TokenKind.Colon)
            {
                NextToken();
                value = ParseExpression();
            }
            updates.Add(new FieldUpdateSyntax(SpanFrom(name), name, value) { Path = path.ToImmutable(), Tail = tail.ToImmutable() });
        }
        Expect(TokenKind.CloseBrace);
        return new RecordSpreadExpressionSyntax(SpanFrom(open), source, updates.ToImmutable());
    }

    /// <summary>tupleElement = [ IDENT ":" ] expression ;</summary>
    private TupleElementSyntax ParseTupleElement()
    {
        var start = Current;
        Token? name = null;
        if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Colon)
        {
            name = NextToken();
            NextToken();
        }
        var expression = ParseExpression();
        return new TupleElementSyntax(TextSpan.FromBounds(start.Span.Start, expression.Span.End), name, expression);
    }

    /// <summary>collectionElement = "..." expression | expression [ ":" expression ] ;   (* key: value makes a dictionary *)</summary>
    private ExpressionSyntax ParseCollectionElement()
    {
        if (Current.Kind != TokenKind.Ellipsis && !AtSpreadWithTwoDots())
        {
            var element = ParseExpression();
            if (Current.Kind != TokenKind.Colon)
                return element;
            NextToken();
            var value = ParseExpression();
            return new DictionaryEntrySyntax(Span(element, value), element, value);
        }
        var ellipsis = NextSpreadDots("[0, ...xs]");
        var source = ParseExpression();
        return new SpreadElementSyntax(TextSpan.FromBounds(ellipsis.Span.Start, source.Span.End), source);
    }

    private static readonly int CastPrecedence = SyntaxFacts.GetUnaryPrecedence(TokenKind.Minus);

    private static readonly int RangePrecedence = SyntaxFacts.GetBinaryPrecedence(TokenKind.DotDot);

    /// <summary>Whether a range's end is left out here, as in <c>xs[2..]</c>: the range ends its index argument.</summary>
    private bool AtOpenRangeEnd() => Current.Kind is TokenKind.CloseBracket or TokenKind.Comma;

    /// <summary>Tokens that can start an operand, so that `await` before one is the operator rather than a name.</summary>
    private static bool StartsOperand(TokenKind kind) => kind is
        TokenKind.Identifier or TokenKind.PredefinedTypeKeyword or TokenKind.IntegerLiteral or TokenKind.DoubleLiteral or TokenKind.DurationLiteral or
        TokenKind.CharLiteral or TokenKind.StringLiteral or TokenKind.InterpolatedStringLiteral or TokenKind.MarkupLiteral or TokenKind.RegexLiteral or
        TokenKind.OpenParen or TokenKind.OpenBracket or TokenKind.ThisKeyword or TokenKind.TrueKeyword or TokenKind.FalseKeyword or
        TokenKind.NullKeyword or TokenKind.Bang or TokenKind.Tilde or TokenKind.IfKeyword or TokenKind.MatchKeyword;

    /// <summary>
    /// C#'s rule for <c>(T)x</c> versus a parenthesized expression: the tokens inside the parentheses must be able to
    /// form a type, and the token after them must be one that can start an operand: an identifier, a literal,
    /// <c>(</c>, <c>!</c>, <c>this</c>, <c>true</c>, <c>false</c> or <c>null</c>. So <c>(Int)x</c> and
    /// <c>(Byte)(a + b)</c> are casts, but <c>(a) - b</c> is a subtraction.
    /// </summary>
    private bool IsCast()
    {
        // As in C#, a builtin type keyword alone in parentheses is always a cast: `(int)-x`.
        if (Peek(1).Kind == TokenKind.PredefinedTypeKeyword && Peek(2).Kind == TokenKind.CloseParen)
            return true;
        if (Peek(1).Kind is not (TokenKind.Identifier or TokenKind.OpenParen or TokenKind.PredefinedTypeKeyword))
            return false;
        int depth = 0;
        for (int offset = 0; ; offset++)
        {
            switch (Peek(offset).Kind)
            {
                case TokenKind.OpenParen:
                    depth++;
                    break;
                case TokenKind.CloseParen when --depth == 0:
                    return Peek(offset + 1).Kind is TokenKind.Identifier or TokenKind.PredefinedTypeKeyword or TokenKind.IntegerLiteral or TokenKind.DoubleLiteral or TokenKind.DurationLiteral
                        or TokenKind.CharLiteral or TokenKind.StringLiteral or TokenKind.InterpolatedStringLiteral or TokenKind.OpenParen
                        or TokenKind.Bang or TokenKind.Tilde or TokenKind.ThisKeyword or TokenKind.TrueKeyword or TokenKind.FalseKeyword or TokenKind.NullKeyword;
                case TokenKind.CloseParen or TokenKind.Identifier or TokenKind.PredefinedTypeKeyword or TokenKind.Dot or TokenKind.Less or TokenKind.Greater
                    or TokenKind.Comma or TokenKind.Question or TokenKind.QuestionQuestion or TokenKind.OpenBracket
                    or TokenKind.CloseBracket or TokenKind.Colon:
                    break;
                case TokenKind.FatArrow when Peek(offset - 1).Kind == TokenKind.CloseParen:
                    break;
                default:
                    return false;
            }
        }
    }

    /// <summary>True at a '(' that starts a lambda: the matching ')' is followed by '=>'.</summary>
    private bool IsParenthesizedLambda(int start = 0)
    {
        if (_inGuard)
            return false;
        int depth = 0;
        for (int offset = start; ; offset++)
        {
            var kind = Peek(offset).Kind;
            if (kind == TokenKind.EndOfFile)
                return false;
            if (kind == TokenKind.OpenParen)
                depth++;
            else if (kind == TokenKind.CloseParen && --depth == 0)
                return Peek(offset + 1).Kind == TokenKind.FatArrow;
        }
    }

    /// <summary>
    /// lambda          = ( IDENT | "(" [ lambdaParameter { "," lambdaParameter } [ "," ] ] ")" ) "=>" ( block | expression ) ;
    /// lambdaParameter = attributes IDENT [ ":" type ] ;
    /// </summary>
    private LambdaExpressionSyntax ParseLambda(bool isAsync = false)
    {
        var first = Current;
        var parameters = ParseLambdaParameters(attributes: true);
        Expect(TokenKind.FatArrow);
        // A lambda's `yield` doesn't make the enclosing function an iterator (it's reported: lambdas can't be iterators),
        // and its `await` doesn't make an enclosing trailing closure async.
        var (outerYield, outerContext) = (_sawYield, _asyncContext);
        _asyncContext = isAsync ? AsyncContext.Async : AsyncContext.Sync;
        ExpressionSyntax body = Current.Kind == TokenKind.OpenBrace && !AtRecordSpread() ? ParseBlock() : ParseExpression();
        (_sawYield, _asyncContext) = (outerYield, outerContext);
        return new LambdaExpressionSyntax(TextSpan.FromBounds(first.Span.Start, body.Span.End), parameters, body);
    }

    /// <summary>lambdaParameters = IDENT | "(" [ lambdaParameter { "," lambdaParameter } [ "," ] ] ")" ;</summary>
    /// <param name="attributes">Whether each can have attributes; false for what isn't a lambda's, which would lose them.</param>
    internal ImmutableArray<LambdaParameterSyntax> ParseLambdaParameters(bool attributes = false)
    {
        if (Current.Kind == TokenKind.Identifier)
        {
            var name = NextToken();
            return [new LambdaParameterSyntax(name.Span, name, null)];
        }

        Expect(TokenKind.OpenParen);
        var parameters = ParseSeparatedList(() =>
        {
            var written = attributes ? NoDecorators(ParseAttributes(), "a parameter") : [];
            var name = Expect(TokenKind.Identifier);
            TypeSyntax? type = null;
            if (Current.Kind == TokenKind.Colon)
            {
                NextToken();
                type = ParseType();
            }
            return new LambdaParameterSyntax(SpanFrom(name), name, type) { Attributes = written };
        }, TokenKind.CloseParen);
        Expect(TokenKind.CloseParen);
        return parameters;
    }

    /// <summary>
    /// Parses the head of an `if`, `while`, `for`, `match` or `requires`, where a `{` ends the head rather than starting
    /// a trailing closure.
    /// </summary>
    internal T ParseHead<T>(Func<T> parse)
    {
        var noTrailingClosure = _noTrailingClosure;
        _noTrailingClosure = true;
        var head = parse();
        _noTrailingClosure = noTrailingClosure;
        return head;
    }

    /// <summary>defer = "defer" ( block [ ";" ] | expression ";" ) ;</summary>
    private DeferStatementSyntax ParseDefer()
    {
        var keyword = NextToken();
        ExpressionSyntax body;
        if (Current.Kind == TokenKind.OpenBrace && !AtRecordSpread())
        {
            body = ParseBlock();
            if (Current.Kind == TokenKind.Semicolon)
                NextToken();
        }
        else
        {
            body = ParseExpression();
            Expect(TokenKind.Semicolon);
        }
        return new DeferStatementSyntax(SpanFrom(keyword), keyword, body);
    }

    /// <summary>
    /// try   = "try" block { catch } [ "finally" block ] ;
    /// catch = "catch" [ "(" IDENT [ ":" type ] ")" ] block ;
    /// </summary>
    private TryStatementSyntax ParseTry()
    {
        var keyword = NextToken();
        var body = ParseBlock();
        var catches = ImmutableArray.CreateBuilder<CatchClauseSyntax>();
        while (Current.Kind == TokenKind.CatchKeyword)
        {
            var catchKeyword = NextToken();
            Token? name = null;
            TypeSyntax? type = null;
            if (Current.Kind == TokenKind.OpenParen)
            {
                NextToken();
                name = Expect(TokenKind.Identifier);
                if (Current.Kind == TokenKind.Colon)
                {
                    NextToken();
                    type = ParseType();
                }
                Expect(TokenKind.CloseParen);
            }
            var catchBody = ParseBlock();
            catches.Add(new CatchClauseSyntax(SpanFrom(catchKeyword), catchKeyword, name, type, catchBody));
        }

        BlockExpressionSyntax? @finally = null;
        if (Current.Kind == TokenKind.FinallyKeyword)
        {
            NextToken();
            @finally = ParseBlock();
        }

        if (catches.Count == 0 && @finally is null)
            Expect(TokenKind.CatchKeyword);
        return new TryStatementSyntax(SpanFrom(keyword), body, catches.ToImmutable(), @finally);
    }

    /// <summary>if = "if" expression block [ "else" ( block | if ) ] ;</summary>
    private IfExpressionSyntax ParseIf()
    {
        var keyword = Expect(TokenKind.IfKeyword);
        var condition = ParseHead(ParseExpression);
        var then = ParseBlock();
        ExpressionSyntax? @else = null;
        if (Current.Kind == TokenKind.ElseKeyword)
        {
            NextToken();
            @else = Current.Kind == TokenKind.IfKeyword ? ParseIf() : ParseBlock();
        }
        return new IfExpressionSyntax(SpanFrom(keyword), condition, then, @else);
    }

    /// <summary>
    /// match   = "match" expression "{" { arm ( "," | (* nothing after a block-like body *) ) } "}" ;
    /// arm     = pattern [ "if" expression ] "=>" armBody ;
    /// armBody = expression | "return" [ expression ] | "break" | "continue" ;
    /// </summary>
    private MatchExpressionSyntax ParseMatch()
    {
        var keyword = Expect(TokenKind.MatchKeyword);
        var scrutinee = ParseHead(ParseExpression);
        Expect(TokenKind.OpenBrace);

        var arms = ImmutableArray.CreateBuilder<MatchArmSyntax>();
        while (Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile) && !IsDeclarationStart(Current.Kind))
        {
            int start = _position;
            var pattern = ParsePattern();
            ExpressionSyntax? guard = null;
            if (Current.Kind == TokenKind.IfKeyword)
            {
                NextToken();
                // `x if ok => …`: the guard's `ok =>` must not be read as the start of a lambda.
                _inGuard = true;
                guard = ParseExpression();
                _inGuard = false;
            }
            Expect(TokenKind.FatArrow);
            var body = ParseArmBody();
            arms.Add(new MatchArmSyntax(TextSpan.FromBounds(pattern.Span.Start, body.Span.End), pattern, guard, body));

            if (Current.Kind == TokenKind.Comma)
                NextToken();
            else if (Current.Kind != TokenKind.CloseBrace && body is not (BlockExpressionSyntax or IfExpressionSyntax or MatchExpressionSyntax))
                Expect(TokenKind.Comma);

            if (_position == start)
                NextToken();
        }

        Expect(TokenKind.CloseBrace);
        return new MatchExpressionSyntax(SpanFrom(keyword), keyword, scrutinee, arms.ToImmutable());
    }

    /// <summary>`return`, `break` and `continue` arms are wrapped in a block so the rest of the compiler sees an ordinary block.</summary>
    private ExpressionSyntax ParseArmBody()
    {
        StatementSyntax? jump = Current.Kind switch
        {
            TokenKind.ReturnKeyword => ParseReturn(requireSemicolon: false),
            TokenKind.BreakKeyword or TokenKind.ContinueKeyword => ParseLoopJump(),
            _ => null,
        };
        return jump is null ? ParseExpression() : new BlockExpressionSyntax(jump.Span, [jump], null);
    }

    /// <summary>pattern = andPattern { "|" andPattern } ;</summary>
    internal PatternSyntax ParsePattern()
    {
        var first = ParseAndPattern();
        if (Current.Kind != TokenKind.Pipe)
            return first;

        var alternatives = ImmutableArray.CreateBuilder<PatternSyntax>();
        alternatives.Add(first);
        while (Current.Kind == TokenKind.Pipe)
        {
            NextToken();
            alternatives.Add(ParseAndPattern());
        }
        return new OrPatternSyntax(TextSpan.FromBounds(first.Span.Start, Previous.Span.End), alternatives.ToImmutable());
    }

    /// <summary>
    /// andPattern = notPattern { "and" notPattern } ;   (* binds tighter than "|", as C#'s "and" does than "or" *)
    /// "and" is a keyword only after a pattern, where a name can't otherwise appear.
    /// </summary>
    private PatternSyntax ParseAndPattern()
    {
        var first = ParseNotPattern();
        if (Current is not { Kind: TokenKind.Identifier, Text: "and" })
            return first;

        var patterns = ImmutableArray.CreateBuilder<PatternSyntax>();
        patterns.Add(first);
        while (Current is { Kind: TokenKind.Identifier, Text: "and" })
        {
            NextToken();
            patterns.Add(ParseNotPattern());
        }
        return new AndPatternSyntax(TextSpan.FromBounds(first.Span.Start, Previous.Span.End), patterns.ToImmutable());
    }

    /// <summary>
    /// notPattern = "not" notPattern | primaryPattern ;
    /// "not" is a keyword only when a pattern follows it, so it can still be bound as a name: `not => …`.
    /// </summary>
    private PatternSyntax ParseNotPattern()
    {
        if (Current is not { Kind: TokenKind.Identifier, Text: "not" } || !StartsPattern(1))
            return ParsePrimaryPattern();
        var keyword = NextToken();
        var pattern = ParseNotPattern();
        return new NotPatternSyntax(SpanFrom(keyword), keyword, pattern);
    }

    /// <summary>Whether the token at <paramref name="offset"/> can start a pattern (other than with the name `and`).</summary>
    private bool StartsPattern(int offset) => Peek(offset) switch
    {
        { Kind: TokenKind.Identifier, Text: "and" } => false,
        { Kind: TokenKind.OpenBrace } => IsPropertyPatternStart(offset),
        { Kind: TokenKind.Minus } => Peek(offset + 1).Kind is TokenKind.IntegerLiteral or TokenKind.DoubleLiteral or TokenKind.DurationLiteral,
        var token => token.Kind is TokenKind.Identifier or TokenKind.NullKeyword or TokenKind.OpenParen or TokenKind.OpenBracket
            or TokenKind.Less or TokenKind.LessEquals or TokenKind.Greater or TokenKind.GreaterEquals
            or TokenKind.IntegerLiteral or TokenKind.DoubleLiteral or TokenKind.DurationLiteral or TokenKind.CharLiteral or TokenKind.StringLiteral
            or TokenKind.RegexLiteral or TokenKind.TrueKeyword or TokenKind.FalseKeyword,
    };

    /// <summary>
    /// primaryPattern = "_" | IDENT | IDENT ":" type | [ IDENT "." ] IDENT [ "(" [ pattern { "," pattern } [ "," ] ] ")" | properties ]
    ///                | properties | "[" [ listElement { "," listElement } [ "," ] ] "]"
    ///                | ( "<" | "<=" | ">" | ">=" ) constantPattern
    ///                | constantPattern [ ( ".." | "..<" ) constantPattern ] ;
    /// properties     = "{" [ IDENT ":" pattern { "," IDENT ":" pattern } [ "," ] ] "}" ;
    /// listElement    = pattern | "..." [ IDENT ] ;
    /// literalPattern = [ "-" ] ( INT | DOUBLE ) | CHAR | STRING | "true" | "false" ;
    /// </summary>
    private PatternSyntax ParsePrimaryPattern()
    {
        if (Current.Kind == TokenKind.NullKeyword)
            return new NullPatternSyntax(NextToken().Span);

        // regexPattern = REGEX [ "(" [ IDENT { "," IDENT } [ "," ] ] ")" ] ;  the names are the groups it binds.
        if (Current.Kind == TokenKind.RegexLiteral)
        {
            var regex = NextToken();
            var captures = ImmutableArray<Token>.Empty;
            if (Current.Kind == TokenKind.OpenParen)
            {
                NextToken();
                captures = ParseSeparatedList(() => Expect(TokenKind.Identifier), TokenKind.CloseParen);
                Expect(TokenKind.CloseParen);
            }
            return new RegexPatternSyntax(SpanFrom(regex), regex, captures);
        }

        if (Current.Kind == TokenKind.OpenBracket)
        {
            var open = NextToken();
            var elements = ParseSeparatedList(ParseListPatternElement, TokenKind.CloseBracket);
            Expect(TokenKind.CloseBracket);
            return new ListPatternSyntax(SpanFrom(open), elements);
        }

        if (IsPropertyPatternStart())
            return ParsePropertyPattern(Current, null, null);

        if (Current.Kind is TokenKind.Less or TokenKind.LessEquals or TokenKind.Greater or TokenKind.GreaterEquals)
        {
            var comparison = NextToken();
            if (ParseConstantPattern() is { } value)
                return new RelationalPatternSyntax(SpanFrom(comparison), comparison, value);
            ReportOnce(Current.Span, () => _diagnostics.ReportExpectedPattern(Current.Span, Current));
            return new ErrorPatternSyntax(comparison.Span);
        }

        if (Current.Kind == TokenKind.OpenParen)
        {
            // `(0, _)`: a tuple pattern; `(A | B)`, with no comma, groups a pattern, as in `not (A | B)`.
            var open = NextToken();
            var elements = ParseSeparatedList(ParsePattern, TokenKind.CloseParen);
            if (elements.Length == 1 && Current.Kind == TokenKind.CloseParen && Previous.Kind != TokenKind.Comma)
            {
                NextToken();
                return elements[0];
            }
            Expect(TokenKind.CloseParen);
            var tuple = new TuplePatternSyntax(SpanFrom(open), elements);
            if (elements.Length < 2)
                ReportOnce(tuple.Span, () => _diagnostics.ReportTupleTooShort(tuple.Span));
            return tuple;
        }

        if (Current.Kind == TokenKind.Identifier)
        {
            var name = NextToken();
            // `c: Circle`, `_: Circle`: a type test.
            if (Current.Kind == TokenKind.Colon)
            {
                NextToken();
                var type = ParseType();
                return new TypePatternSyntax(SpanFrom(name), name, type);
            }
            if (name.Text == "_")
                return new WildcardPatternSyntax(name.Span);

            var first = name;
            var (@namespace, qualifier) = ParsePatternQualifiers(ref name);

            if (Current.Kind == TokenKind.OpenParen)
            {
                NextToken();
                var arguments = ParseSeparatedList(ParsePattern, TokenKind.CloseParen);
                Expect(TokenKind.CloseParen);
                return new ConstructorPatternSyntax(SpanFrom(first), qualifier, name, arguments, HasArgumentList: true) { Namespace = @namespace };
            }

            if (IsPropertyPatternStart())
                return ParsePropertyPattern(first, qualifier, name) with { Namespace = @namespace };

            PatternSyntax named = qualifier is null
                ? new IdentifierPatternSyntax(name.Span, name)
                : new ConstructorPatternSyntax(SpanFrom(first), qualifier, name, [], HasArgumentList: false) { Namespace = @namespace };
            // `Low..High`: a range between constants.
            return Current.Kind is TokenKind.DotDot or TokenKind.DotDotLess ? ParseRangePattern(named) : named;
        }

        if (ParseLiteralPattern() is not { } literal)
        {
            ReportOnce(Current.Span, () => _diagnostics.ReportExpectedPattern(Current.Span, Current));
            return new ErrorPatternSyntax(new TextSpan(Current.Span.Start, 0));
        }

        return Current.Kind is TokenKind.DotDot or TokenKind.DotDotLess ? ParseRangePattern(literal) : literal;
    }

    private PatternSyntax ParseRangePattern(PatternSyntax start)
    {
        var op = NextToken();
        if (ParseConstantPattern() is not { } end)
        {
            ReportOnce(Current.Span, () => _diagnostics.ReportExpectedPattern(Current.Span, Current));
            return new ErrorPatternSyntax(TextSpan.FromBounds(start.Span.Start, op.Span.End));
        }
        return new RangePatternSyntax(Span(start, end), start, op, end);
    }

    /// <summary>constantPattern = literalPattern | IDENT { "." IDENT } ;  a bound: a literal, or a constant's name.</summary>
    private PatternSyntax? ParseConstantPattern()
    {
        if (Current.Kind != TokenKind.Identifier)
            return ParseLiteralPattern();
        var name = NextToken();
        var first = name;
        var (@namespace, qualifier) = ParsePatternQualifiers(ref name);
        return qualifier is null
            ? new IdentifierPatternSyntax(name.Span, name)
            : new ConstructorPatternSyntax(SpanFrom(first), qualifier, name, [], HasArgumentList: false) { Namespace = @namespace };
    }

    /// <summary>
    /// After a pattern's first name, the rest of a dotted name: <c>Shape.Circle</c>, or with a namespace,
    /// <c>Library.Loans.LoanError.UnknownBook</c>. <paramref name="name"/> becomes the last name; the one before it is
    /// the qualifier (the enum, or the class or namespace of a constant), and any before that the namespace.
    /// </summary>
    private (ImmutableArray<Token> Namespace, Token? Qualifier) ParsePatternQualifiers(ref Token name)
    {
        if (Current.Kind != TokenKind.Dot)
            return ([], null);
        var parts = new List<Token> { name };
        while (Current.Kind == TokenKind.Dot)
        {
            NextToken();
            parts.Add(Expect(TokenKind.Identifier));
        }
        name = parts[^1];
        return ([.. parts.Take(parts.Count - 2)], parts[^2]);
    }

    /// <summary>
    /// A `{` that starts a property pattern rather than a block (`if p is Point { … }` has both): one followed by
    /// `name:`, or an empty `{}` that isn't followed by a block.
    /// </summary>
    private bool IsPropertyPatternStart(int offset = 0) =>
        Peek(offset).Kind == TokenKind.OpenBrace &&
        ((Peek(offset + 1).Kind == TokenKind.Identifier && Peek(offset + 2).Kind == TokenKind.Colon) ||
         (Peek(offset + 1).Kind == TokenKind.CloseBrace && Peek(offset + 2).Kind != TokenKind.OpenBrace));

    private PropertyPatternSyntax ParsePropertyPattern(Token first, Token? qualifier, Token? name)
    {
        Expect(TokenKind.OpenBrace);
        var properties = ParseSeparatedList(() =>
        {
            var property = Expect(TokenKind.Identifier);
            Expect(TokenKind.Colon);
            var pattern = ParsePattern();
            return new PropertySubpatternSyntax(TextSpan.FromBounds(property.Span.Start, pattern.Span.End), property, pattern);
        }, TokenKind.CloseBrace);
        Expect(TokenKind.CloseBrace);
        return new PropertyPatternSyntax(SpanFrom(first), qualifier, name, properties);
    }

    private PatternSyntax ParseListPatternElement()
    {
        // .. alone, or before a name, is C#'s; no pattern starts with one.
        if (Current.Kind is not (TokenKind.Ellipsis or TokenKind.DotDot))
            return ParsePattern();
        var ellipsis = NextSpreadDots("[first, ...rest]");
        Token? name = Current.Kind == TokenKind.Identifier ? NextToken() : null;
        return new SlicePatternSyntax(SpanFrom(ellipsis), name);
    }

    private LiteralPatternSyntax? ParseLiteralPattern()
    {
        if (Current.Kind == TokenKind.Minus && Peek(1).Kind is TokenKind.IntegerLiteral or TokenKind.DoubleLiteral or TokenKind.DurationLiteral)
        {
            var minus = NextToken();
            var number = NextToken();
            object? negated = number.Value switch
            {
                int i => -i,
                long l => -l,
                double d => -d,
                TimeSpan t => -t,
                NegatableLiteral min => min.Negated,
                _ => null,
            };
            return new LiteralPatternSyntax(TextSpan.FromBounds(minus.Span.Start, number.Span.End), number, negated);
        }

        switch (Current.Kind)
        {
            case TokenKind.IntegerLiteral or TokenKind.DoubleLiteral or TokenKind.DurationLiteral or TokenKind.CharLiteral or TokenKind.StringLiteral:
            {
                var literal = NextToken();
                return new LiteralPatternSyntax(literal.Span, literal, LiteralValue(literal));
            }
            case TokenKind.TrueKeyword or TokenKind.FalseKeyword:
            {
                var literal = NextToken();
                return new LiteralPatternSyntax(literal.Span, literal, literal.Kind == TokenKind.TrueKeyword);
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// interpolatedString = '"' { text | "{" expression [ "," alignment ] [ ":" format ] "}" } '"' ;  each hole is lexed
    /// and parsed separately. As in C#, a `,` or `:` outside brackets ends the expression: `{price,10:C}`.
    /// </summary>
    private InterpolatedStringExpressionSyntax ParseInterpolatedString()
    {
        var token = NextToken();
        var parts = ImmutableArray.CreateBuilder<InterpolatedStringPartSyntax>();
        foreach (var part in token.Parts)
        {
            switch (part)
            {
                case InterpolationText text:
                    parts.Add(new InterpolatedTextSyntax(text.Span, text.Value));
                    break;
                case InterpolationHole hole:
                {
                    var (expressionSpan, alignment, format) = SplitHole(hole.Span);
                    var holeParser = new Parser(_source, _diagnostics, Lexer.Tokenize(_source, _diagnostics, expressionSpan));
                    var expression = holeParser.ParseStandaloneExpression();
                    parts.Add(new InterpolationSyntax(hole.Span, expression) { Alignment = alignment, Format = format });
                    break;
                }
            }
        }
        return new InterpolatedStringExpressionSyntax(token.Span, parts.ToImmutable()) { Prefix = token.Prefix, PrefixSpan = token.PrefixSpan };
    }

    /// <summary>
    /// Splits a hole into its expression and, after a `,` or `:` at its top level (outside brackets and literals), its
    /// alignment and format: `price,10:C` is `price`, 10 and "C".
    /// </summary>
    private (TextSpan Expression, int? Alignment, string? Format) SplitHole(TextSpan hole)
    {
        // A `?` followed by a space starts `c ? a : b`, whose `:` isn't the format's.
        int depth = 0, comma = -1, colon = -1, conditionals = 0;
        for (int i = hole.Start; i < hole.End && colon < 0; i++)
        {
            switch (_source[i])
            {
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' or ']' or '}':
                    depth--;
                    break;
                case '"' or '\'':
                    char quote = _source[i];
                    for (i++; i < hole.End && _source[i] != quote; i++)
                    {
                        if (_source[i] == '\\')
                            i++;
                    }
                    break;
                case ',' when depth == 0 && comma < 0:
                    comma = i;
                    break;
                case '?' when depth == 0 && i + 1 < hole.End && char.IsWhiteSpace(_source[i + 1]) && _source[i - 1] != '?':
                    conditionals++;
                    break;
                case ':' when depth == 0 && conditionals > 0:
                    conditionals--;
                    break;
                case ':' when depth == 0:
                    colon = i;
                    break;
            }
        }
        int expressionEnd = comma >= 0 ? comma : colon >= 0 ? colon : hole.End;
        int? alignment = null;
        if (comma >= 0)
        {
            var span = TextSpan.FromBounds(comma + 1, colon >= 0 ? colon : hole.End);
            if (int.TryParse(_source.ToString(span).Trim(), out var value))
                alignment = value;
            else
                _diagnostics.ReportInvalidAlignment(span);
        }
        string? format = colon >= 0 ? _source.ToString(TextSpan.FromBounds(colon + 1, hole.End)) : null;
        return (TextSpan.FromBounds(hole.Start, expressionEnd), alignment, format);
    }
}
