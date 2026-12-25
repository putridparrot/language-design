using Piper.Diagnostics;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Tests;

public class ParserTests
{
    private static CompilationUnitSyntax Parse(string text, out DiagnosticBag diagnostics)
    {
        diagnostics = new DiagnosticBag();
        return Parser.ParseCompilationUnit(new SourceText(text), diagnostics);
    }

    private static CompilationUnitSyntax ParseClean(string text)
    {
        var unit = Parse(text, out var diagnostics);
        Assert.Empty(diagnostics);
        return unit;
    }

    private static BlockExpressionSyntax Body(CompilationUnitSyntax unit, int index = 0) =>
        ((FunctionDeclarationSyntax)unit.Declarations[index]).BlockBody!;

    /// <summary>Renders an expression fully parenthesized so tests can assert precedence and associativity.</summary>
    private static string Show(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax e => e.Literal.Text,
        NameExpressionSyntax { TypeArguments.IsEmpty: false } e => $"{e.Identifier.Text}<{e.TypeArguments.Length}>",
        NameExpressionSyntax e => e.Identifier.Text,
        MemberAccessExpressionSyntax { TypeArguments.IsEmpty: false } e => $"{Show(e.Target)}.{e.Member.Text}<{e.TypeArguments.Length}>",
        UnaryExpressionSyntax e => $"({e.Operator.Text}{Show(e.Operand)})",
        CastExpressionSyntax e => $"(cast {Show(e.Operand)})",
        BinaryExpressionSyntax e => $"({Show(e.Left)} {e.Operator.Text} {Show(e.Right)})",
        PipeExpressionSyntax e => $"({Show(e.Left)} |> {Show(e.Right)})",
        RangeExpressionSyntax e => $"({(e.Start is null ? "" : Show(e.Start) + " ")}{e.Operator.Text}{(e.End is null ? "" : " " + Show(e.End))})",
        AssignmentExpressionSyntax e => $"({Show(e.Target)} {e.Operator.Text} {Show(e.Value)})",
        CallExpressionSyntax e => $"{Show(e.Callee)}({string.Join(", ", e.Arguments.Select(Show))})",
        MemberAccessExpressionSyntax e => $"{Show(e.Target)}.{e.Member.Text}",
        ParenthesizedExpressionSyntax e => Show(e.Expression),
        IfExpressionSyntax => "if",
        BlockExpressionSyntax => "{}",
        NullLiteralExpressionSyntax => "null",
        ImplicitReceiverSyntax => "",
        ConditionalAccessExpressionSyntax e => $"{Show(e.Target)}?{Show(e.WhenNotNull)}",
        TryExpressionSyntax e => $"{Show(e.Operand)}?",
        IsExpressionSyntax e => $"({Show(e.Expression)} is {e.Pattern.GetType().Name.Replace("PatternSyntax", "")})",
        _ => expression.GetType().Name,
    };

    [Theory]
    [InlineData("1 + 2 * 3", "(1 + (2 * 3))")]
    [InlineData("1 * 2 + 3", "((1 * 2) + 3)")]
    [InlineData("a - b - c", "((a - b) - c)")]
    [InlineData("-a * b", "((-a) * b)")]
    [InlineData("- -a", "(-(-a))")]
    [InlineData("!a && b || c", "(((!a) && b) || c)")]
    [InlineData("a || b && c", "(a || (b && c))")]
    [InlineData("a < b == c > d", "((a < b) == (c > d))")]
    [InlineData("a = b = c", "(a = (b = c))")]
    [InlineData("a += 1 + 2", "(a += (1 + 2))")]
    [InlineData("f(1, g(2)).x.y", "f(1, g(2)).x.y")]
    [InlineData("-p.x", "(-p.x)")]
    [InlineData("0..<n + 1", "(0 ..< (n + 1))")]
    [InlineData("0..n", "(0 .. n)")]
    [InlineData("(1 + 2) * 3", "((1 + 2) * 3)")]
    [InlineData("a ?? b ?? c", "(a ?? (b ?? c))")]
    [InlineData("a || b ?? c", "((a || b) ?? c)")]
    [InlineData("a?.b.c(1)", "a?.b.c(1)")]
    [InlineData("a?.b?.c", "a?.b?.c")]
    [InlineData("f(x)? + 1", "(f(x)? + 1)")]
    [InlineData("x is Some(v) && v > 1", "((x is Constructor) && (v > 1))")]
    [InlineData("!x is None", "((!x) is Identifier)")]
    [InlineData("x == null", "(x == null)")]
    // Type arguments, by C#'s rule: only if the token after '>' could follow a generic name.
    [InlineData("f<A, B>(x)", "f<2>(x)")]
    [InlineData("xs.Select<int, string>(f).Count", "xs.Select<2>(f).Count")]
    [InlineData("f<List<int>, int[]>()", "f<2>()")]
    [InlineData("a < b > (c)", "a<1>(c)")]
    [InlineData("f(a < b, c > d)", "f((a < b), (c > d))")]
    [InlineData("a < b && c > d", "((a < b) && (c > d))")]
    [InlineData("a < b > c", "((a < b) > c)")]
    // Casts, by C#'s rule: only if what follows the parentheses can start an operand.
    [InlineData("(int)x.y + 1", "((cast x.y) + 1)")]
    [InlineData("(byte)(a + b)", "(cast (a + b))")]
    [InlineData("(a) - b", "(a - b)")]
    [InlineData("(List<int>)x", "(cast x)")]
    [InlineData("-(int)x", "(-(cast x))")]
    [InlineData("(int)-x", "(cast (-x))")]
    [InlineData("{ ...p, y: 1 } == q", "(RecordSpreadExpressionSyntax == q)")]
    [InlineData("[1, ...xs, ...ys.z]", "CollectionExpressionSyntax")]
    [InlineData("a + b |> f(c) |> g == d", "((((a + b) |> f(c)) |> g) == d)")]
    [InlineData("x |> f ?? y", "((x |> f) ?? y)")]
    [InlineData("-x |> f * 2", "((-x) |> (f * 2))")]
    [InlineData("{ p }", "{}")]
    [InlineData("(x) => x", "LambdaExpressionSyntax")]
    [InlineData("f<(int) => int>(g)", "f<1>(g)")]
    [InlineData("f(a) { x => x }", "f(a, LambdaExpressionSyntax)")]
    [InlineData("run { 1 }", "run(LambdaExpressionSyntax)")]
    [InlineData("xs.each { x => x }.count", "xs.each(LambdaExpressionSyntax).count")]
    [InlineData("a + f { 1 }", "(a + f(LambdaExpressionSyntax))")]
    // Bitwise operators, at C#'s precedence: shifts below + and -, then & above ^ above | between == and &&.
    [InlineData("1 + 2 << 3", "((1 + 2) << 3)")]
    [InlineData("a >> b >> c", "((a >> b) >> c)")]
    [InlineData("a << 1 < b", "((a << 1) < b)")]
    [InlineData("a | b ^ c & d", "(a | (b ^ (c & d)))")]
    [InlineData("a & b == c", "(a & (b == c))")]
    [InlineData("a | b && c | d", "((a | b) && (c | d))")]
    [InlineData("~a & -b", "((~a) & (-b))")]
    [InlineData("(int)~x", "(cast (~x))")]
    [InlineData("x ^ y[^1]", "(x ^ IndexExpressionSyntax)")]
    [InlineData("x >> 2 |> f", "((x >> 2) |> f)")]
    public void Expressions_respect_precedence_and_associativity(string text, string expected)
    {
        var diagnostics = new DiagnosticBag();
        var expression = Parser.ParseExpression(new SourceText(text), diagnostics);
        Assert.Empty(diagnostics);
        Assert.Equal(expected, Show(expression));
    }

    [Fact]
    public void Function_with_parameters_return_type_and_trailing_expression()
    {
        var unit = ParseClean("fn add(a: int, b: int) => int { let c = a; c + b }");
        var function = Assert.IsType<FunctionDeclarationSyntax>(Assert.Single(unit.Declarations));
        Assert.Equal("add", function.Name.Text);
        Assert.Equal(["a", "b"], function.Parameters.Select(p => p.Name.Text));
        Assert.Equal("int", ((NamedTypeSyntax)function.ReturnType!).Name.Text);
        Assert.IsType<VariableDeclarationSyntax>(Assert.Single(function.BlockBody!.Statements));
        Assert.Equal("(c + b)", Show(function.BlockBody.Trailing!));
    }

    [Fact]
    public void Expression_bodied_function()
    {
        var function = (FunctionDeclarationSyntax)ParseClean("fn twice(x: int) => int = x * 2;").Declarations[0];
        Assert.Null(function.BlockBody);
        Assert.Equal("(x * 2)", Show(function.ExpressionBody!));
    }

    [Fact]
    public void Record_declaration()
    {
        var record = Assert.IsType<RecordDeclarationSyntax>(Assert.Single(ParseClean("record Point(x: int, y: int,);").Declarations));
        Assert.Equal(["x", "y"], record.Fields.Select(f => f.Name.Text));
    }

    [Fact]
    public void Block_like_statements_need_no_semicolon()
    {
        var body = Body(ParseClean("fn Main() { if a { b(); } { c(); } while x { } d(); }"));
        Assert.Equal(4, body.Statements.Length);
        Assert.Null(body.Trailing);
    }

    [Fact]
    public void Final_if_is_the_trailing_expression()
    {
        var body = Body(ParseClean("fn f() => int { if a { 1 } else if b { 2 } else { 3 } }"));
        var @if = Assert.IsType<IfExpressionSyntax>(body.Trailing);
        Assert.IsType<IfExpressionSyntax>(@if.Else);
    }

    [Fact]
    public void Interpolation_holes_are_parsed_as_expressions()
    {
        var diagnostics = new DiagnosticBag();
        var expression = Parser.ParseExpression(new SourceText("$\"sum={a + b}\""), diagnostics);
        Assert.Empty(diagnostics);
        var interpolated = Assert.IsType<InterpolatedStringExpressionSyntax>(expression);
        var hole = Assert.Single(interpolated.Parts.OfType<InterpolationSyntax>());
        Assert.Equal("(a + b)", Show(hole.Expression));
    }

    [Fact]
    public void Enum_declaration()
    {
        var @enum = Assert.IsType<EnumDeclarationSyntax>(Assert.Single(
            ParseClean("enum Shape { Circle(radius: double), Rect(w: double, h: double), Empty, }").Declarations));
        Assert.Equal(["Circle", "Rect", "Empty"], @enum.Variants.Select(v => v.Name.Text));
        Assert.Equal([1, 2, 0], @enum.Variants.Select(v => v.Fields.Length));
    }

    [Fact]
    public void Match_arms_with_guards_and_block_bodies()
    {
        var body = Body(ParseClean("""
            fn f(s: Shape) => int {
                match s {
                    Circle(r) if r > 1.0 => 1,
                    Rect(_, _) => { 2 }
                    Empty => return 3,
                }
            }
            """));
        var match = Assert.IsType<MatchExpressionSyntax>(body.Trailing);
        Assert.Equal(3, match.Arms.Length);
        Assert.NotNull(match.Arms[0].Guard);
        Assert.IsType<BlockExpressionSyntax>(match.Arms[1].Body);
        var jump = Assert.IsType<BlockExpressionSyntax>(match.Arms[2].Body);
        Assert.IsType<ReturnStatementSyntax>(Assert.Single(jump.Statements));
    }

    [Fact]
    public void Pattern_forms()
    {
        var body = Body(ParseClean("fn f() { match x { 1 | 2 => 0, -9..-1 => 0, Shape.Rect(Num(0), _) => 0, Shape.Empty => 0, y => 0, _ => 0 } }"));
        var arms = Assert.IsType<MatchExpressionSyntax>(body.Trailing).Arms;
        Assert.Equal(2, Assert.IsType<OrPatternSyntax>(arms[0].Pattern).Alternatives.Length);
        var range = Assert.IsType<RangePatternSyntax>(arms[1].Pattern);
        Assert.Equal((-9, -1, true), (((LiteralPatternSyntax)range.Start).Value, ((LiteralPatternSyntax)range.End).Value, range.IsInclusive));
        var rect = Assert.IsType<ConstructorPatternSyntax>(arms[2].Pattern);
        Assert.Equal("Shape", rect.Qualifier!.Text);
        Assert.IsType<ConstructorPatternSyntax>(rect.Arguments[0]);
        Assert.False(Assert.IsType<ConstructorPatternSyntax>(arms[3].Pattern).HasArgumentList);
        Assert.IsType<IdentifierPatternSyntax>(arms[4].Pattern);
        Assert.IsType<WildcardPatternSyntax>(arms[5].Pattern);
    }

    [Fact]
    public void Generic_declarations_and_types()
    {
        var record = Assert.IsType<RecordDeclarationSyntax>(Assert.Single(
            ParseClean("record Pair<A, B: Show + Eq>(first: A, second: Pair<A, List<B>>);").Declarations));
        Assert.Equal(["A", "B"], record.TypeParameters.Select(p => p.Name.Text));
        Assert.Equal(2, record.TypeParameters[1].Constraints.Length);
        var second = Assert.IsType<NamedTypeSyntax>(record.Fields[1].Type);
        Assert.Equal("Pair", second.Name.Text);
        Assert.Equal("List", Assert.IsType<NamedTypeSyntax>(second.TypeArguments[1]).Name.Text);
    }

    [Fact]
    public void Trait_with_required_and_default_methods()
    {
        var trait = Assert.IsType<TraitDeclarationSyntax>(Assert.Single(
            ParseClean("trait Shape { fn area() => double; fn describe(prefix: string) => string = prefix; }").Declarations));
        Assert.Equal(2, trait.Methods.Length);
        Assert.False(trait.Methods[0].HasBody);
        Assert.Null(trait.Methods[1].Static);
        Assert.Equal(["prefix"], trait.Methods[1].Parameters.Select(p => p.Name.Text));
    }

    [Fact]
    public void Extend_block_with_traits()
    {
        var extend = Assert.IsType<ExtendDeclarationSyntax>(Assert.Single(
            ParseClean("extend Circle: Shape, Show { fn area() => double = 1.0; static fn one() => Circle = Circle(1.0); }").Declarations));
        Assert.Equal("Circle", extend.Name.Text);
        Assert.Equal(2, extend.Traits.Length);
        Assert.NotNull(extend.Methods[1].Static);
    }

    [Fact]
    public void Generic_function_with_this_used_in_body()
    {
        var function = (FunctionDeclarationSyntax)ParseClean("fn first<T>(p: Pair<T, T>) => T = this.x;").Declarations[0];
        Assert.Equal("T", Assert.Single(function.TypeParameters).Name.Text);
        Assert.Equal("this.x", Show(function.ExpressionBody!));
    }

    [Fact]
    public void Optional_types_nest()
    {
        var function = (FunctionDeclarationSyntax)ParseClean("fn f(a: int?, b: Option<string>??) {}").Declarations[0];
        Assert.IsType<NamedTypeSyntax>(Assert.IsType<OptionalTypeSyntax>(function.Parameters[0].Type).Inner);
        var twice = Assert.IsType<OptionalTypeSyntax>(function.Parameters[1].Type);
        Assert.IsType<NamedTypeSyntax>(Assert.IsType<OptionalTypeSyntax>(twice.Inner).Inner);
    }

    [Fact]
    public void Null_pattern()
    {
        var body = Body(ParseClean("fn f() { match x { null => 0, Some(v) => v } }"));
        Assert.IsType<NullPatternSyntax>(Assert.IsType<MatchExpressionSyntax>(body.Trailing).Arms[0].Pattern);
    }

    [Fact]
    public void Missing_comma_between_arms_is_reported_once()
    {
        var unit = Parse("fn f() { match x { 1 => a 2 => b } }", out var diagnostics);
        Assert.Equal("PIP0100", Assert.Single(diagnostics).Code);
        Assert.Equal(2, Assert.IsType<MatchExpressionSyntax>(Body(unit).Trailing).Arms.Length);
    }

    [Fact]
    public void Missing_pattern_is_reported()
    {
        Parse("fn f() { match x { => 1 } }", out var diagnostics);
        Assert.Equal("PIP0105", Assert.Single(diagnostics).Code);
    }

    [Fact]
    public void Missing_semicolon_reports_one_error_and_recovers()
    {
        var unit = Parse("fn Main() { let a = 1 let b = 2; }\nfn other() {}", out var diagnostics);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PIP0100", diagnostic.Code);
        Assert.Contains("';'", diagnostic.Message);
        Assert.Equal(2, unit.Declarations.Length);
        Assert.Equal(2, Body(unit).Statements.Length);
    }

    [Fact]
    public void Missing_close_brace_does_not_swallow_the_next_function()
    {
        var unit = Parse("fn a() { let x = 1;\nfn b() {}", out var diagnostics);
        Assert.Equal("PIP0100", Assert.Single(diagnostics).Code);
        Assert.Equal(["a", "b"], unit.Declarations.Select(d => d.Name.Text));
    }

    [Theory]
    [InlineData("fn a() {\n    fn b() => int = 1;\n    b()\n}")]
    [InlineData("fn a() { fn b() => int = 1; b() }")]
    [InlineData("fn a() {\n    async fn b() { }\n}")]
    public void An_indented_fn_in_a_block_is_a_local_function(string text)
    {
        var body = Body(ParseClean(text));
        var local = Assert.IsType<LocalFunctionStatementSyntax>(body.Statements[0]);
        Assert.Equal("b", local.Function.Name.Text);
    }

    [Fact]
    public void Function_types_use_fat_arrows_and_nest_to_the_right()
    {
        var unit = ParseClean("fn twice(f: (int) => int) => (int) => int = x => f(f(x));");
        var function = Assert.IsType<FunctionDeclarationSyntax>(Assert.Single(unit.Declarations));
        var returned = Assert.IsType<FunctionTypeSyntax>(function.ReturnType);
        Assert.IsType<NamedTypeSyntax>(returned.ReturnType);
        Assert.IsType<FunctionTypeSyntax>(function.Parameters[0].Type);
        Assert.IsType<LambdaExpressionSyntax>(function.ExpressionBody);
    }

    [Fact]
    public void An_old_style_arrow_is_reported_but_understood()
    {
        var unit = Parse("fn f(x: int) -> int = x;", out var diagnostics);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("'=>'", diagnostic.Message);
        Assert.NotNull(Assert.IsType<FunctionDeclarationSyntax>(Assert.Single(unit.Declarations)).ReturnType);
    }

    [Theory]
    [InlineData("fn f() { let int = 1; }")]
    [InlineData("fn string() {}")]
    [InlineData("record R(object: int);")]
    public void Builtin_type_names_are_keywords(string text)
    {
        Parse(text, out var diagnostics);
        Assert.Contains(diagnostics, d => d.Code == "PIP0100");
    }

    [Fact]
    public void Garbage_at_top_level_is_reported_once_and_skipped()
    {
        var unit = Parse("123 + ; ) fn Main() {}", out var diagnostics);
        Assert.Equal("PIP0102", Assert.Single(diagnostics).Code);
        Assert.Single(unit.Declarations);
    }

    [Fact]
    public void Missing_expression_is_reported()
    {
        Parse("fn Main() { let a = ; }", out var diagnostics);
        Assert.Equal("PIP0101", Assert.Single(diagnostics).Code);
    }

    [Fact]
    public void Trailing_closure_parameters_and_body()
    {
        var call = Assert.IsType<CallExpressionSyntax>(Body(ParseClean("fn Main() { sort(xs) { (a: int, b) => a - b } }")).Trailing);
        var closure = Assert.IsType<LambdaExpressionSyntax>(call.Arguments[1]);
        Assert.Equal(["a", "b"], closure.Parameters.Select(p => p.Name.Text));
        Assert.NotNull(closure.Parameters[0].Type);
        Assert.Equal("(a - b)", Show(Assert.IsType<BlockExpressionSyntax>(closure.Body).Trailing!));
    }

    [Fact]
    public void Statement_ending_with_a_trailing_closure_needs_no_semicolon()
    {
        var body = Body(ParseClean("fn Main() { repeat(3) { i => print(i); } done(); }"));
        Assert.Equal(2, body.Statements.Length);
    }

    [Theory]
    [InlineData("fn Main() { if ready { go(); } }")]
    [InlineData("fn Main() { while ready { go(); } }")]
    [InlineData("fn Main() { for x in ready { go(); } }")]
    [InlineData("fn Main() { match ready { _ => 1 } }")]
    [InlineData("fn Main() requires ready { }")]
    public void A_brace_after_a_heads_name_is_the_body_not_a_trailing_closure(string text)
    {
        var function = (FunctionDeclarationSyntax)ParseClean(text).Declarations[0];
        var body = function.BlockBody!;
        var head = body.Trailing switch
        {
            IfExpressionSyntax e => e.Condition,
            MatchExpressionSyntax e => e.Scrutinee,
            _ => body.Statements.FirstOrDefault() switch
            {
                WhileStatementSyntax s => s.Condition,
                ForStatementSyntax s => s.Range,
                _ => Assert.Single(function.Requires),
            },
        };
        Assert.Equal("ready", Show(head));
    }

    [Fact]
    public void Trailing_closures_are_allowed_inside_brackets_in_a_head()
    {
        var unit = ParseClean("fn Main() { if all(items.map { x => x }) { go(); } }");
        var @if = Assert.IsType<IfExpressionSyntax>(Body(unit).Trailing);
        Assert.Equal("all(items.map(LambdaExpressionSyntax))", Show(@if.Condition));
    }

    [Theory]
    [InlineData("fn Main() { run { await go(); } }", true)]
    [InlineData("fn Main() { run { await for x in xs { } } }", true)]
    [InlineData("fn Main() { run { await (go()); } }", true)]
    [InlineData("fn Main() { run { go(); } }", false)]
    [InlineData("async fn Main() { run { go(); } }", false)]
    [InlineData("fn Main() { run { let f = async () => await go(); } }", false)]
    public void A_trailing_closure_is_async_when_it_awaits(string text, bool isAsync)
    {
        var call = Assert.IsType<CallExpressionSyntax>(Body(ParseClean(text)).Trailing);
        Assert.Equal(isAsync, Assert.IsType<LambdaExpressionSyntax>(call.Arguments[^1]).Async is not null);
    }

    [Fact]
    public void Several_independent_errors_are_all_reported()
    {
        Parse("fn a() { let x = ; }\nfn b() { let y = 1 }\nfn c() { foo(1 2); }", out var diagnostics);
        Assert.Equal(3, diagnostics.Count);
    }

    [Fact]
    public void Class_declaration()
    {
        var unit = ParseClean("abstract class Shape<T>(name: string): Base(name, 1), Named {\n    /// The area.\n    mut area: double = 0.0;\n    public let label = name;\n    abstract fn Area() => double;\n    virtual fn Describe() => string = name;\n    private fn Helper() { }\n    static override fn Odd() { }\n}");
        var @class = Assert.IsType<ClassDeclarationSyntax>(Assert.Single(unit.Declarations));
        Assert.NotNull(@class.Abstract);
        Assert.Null(@class.Sealed);
        Assert.Single(@class.TypeParameters);
        Assert.Equal("name", Assert.Single(@class.Parameters).Name.Text);
        Assert.Equal(2, @class.Bases[0].Arguments!.Value.Length);
        Assert.Null(@class.Bases[1].Arguments);
        Assert.Equal(["area", "label"], @class.Fields.Select(f => f.Name.Text));
        Assert.True(@class.Fields[0].IsMutable);
        Assert.Null(@class.Fields[0].Public);
        Assert.NotNull(@class.Fields[1].Public);
        Assert.Equal(["abstract", "virtual", null, "override"], @class.Methods.Select(m => m.Modifier?.Text));
        Assert.False(@class.Methods[0].HasBody);
        Assert.NotNull(@class.Methods[2].Private);
        Assert.NotNull(@class.Methods[3].Static);
    }

    [Fact]
    public void An_unexpected_class_member_is_reported_once()
    {
        var unit = Parse("class A { type T = int; fn F() { } let x = 1; }", out var diagnostics);
        Assert.Equal("PIP0109", Assert.Single(diagnostics).Code);
        var @class = Assert.IsType<ClassDeclarationSyntax>(Assert.Single(unit.Declarations));
        Assert.Single(@class.Methods);
        Assert.Single(@class.Fields);
    }

    [Fact]
    public void Type_patterns()
    {
        var body = Body(ParseClean("fn f() { match x { c: Circle => 1, _: List<int> => 2, (a: string, _) => 3, _ => 4 } }"));
        var arms = Assert.IsType<MatchExpressionSyntax>(body.Trailing).Arms;
        var circle = Assert.IsType<TypePatternSyntax>(arms[0].Pattern);
        Assert.Equal("c", circle.Name.Text);
        Assert.Equal("_", Assert.IsType<TypePatternSyntax>(arms[1].Pattern).Name.Text);
        Assert.IsType<TypePatternSyntax>(Assert.IsType<TuplePatternSyntax>(arms[2].Pattern).Elements[0]);
        Assert.IsType<WildcardPatternSyntax>(arms[3].Pattern);
    }

    [Fact]
    public void Conditional_expression_is_an_if()
    {
        var body = Body(ParseClean("fn f() { a ? b : c ? d : e }"));
        var outer = Assert.IsType<IfExpressionSyntax>(body.Trailing);
        Assert.NotNull(outer.Question);
        var inner = Assert.IsType<IfExpressionSyntax>(Assert.IsType<BlockExpressionSyntax>(outer.Else).Trailing);
        Assert.Equal("c", Assert.IsType<NameExpressionSyntax>(inner.Condition).Identifier.Text);
    }

    [Theory]
    [InlineData("fn f() { x? + 1 }")]
    [InlineData("fn f() { x? > 1 }")]
    [InlineData("fn f() { if x? { } }")]
    [InlineData("fn f() { g(x?, y: 1) }")]
    public void Question_without_a_colon_is_the_try_operator(string text)
    {
        var nodes = Descendants(ParseClean(text)).ToList();
        Assert.Contains(nodes, n => n is TryExpressionSyntax);
        Assert.DoesNotContain(nodes, n => n is IfExpressionSyntax { Question: not null });
    }

    private static IEnumerable<SyntaxNode> Descendants(object node)
    {
        if (node is SyntaxNode syntax)
            yield return syntax;
        foreach (var property in node.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0 && p.Name != "EqualityContract"))
        {
            var children = property.GetValue(node) switch
            {
                SyntaxNode child => [child],
                System.Collections.IEnumerable list and not string => list.OfType<SyntaxNode>(),
                _ => [],
            };
            foreach (var descendant in children.SelectMany(Descendants))
                yield return descendant;
        }
    }

    [Fact]
    public void Right_shift_needs_no_space_and_nested_type_arguments_still_close()
    {
        var shift = Assert.IsType<BinaryExpressionSyntax>(Body(ParseClean("fn f() { x >> 2 }")).Trailing);
        Assert.Equal(TokenKind.GreaterGreater, shift.Operator.Kind);
        Assert.Equal(">>", shift.Operator.Text);

        var assignment = Assert.IsType<AssignmentExpressionSyntax>(
            Assert.IsType<ExpressionStatementSyntax>(Assert.Single(Body(ParseClean("fn f() { x >>= 2; }")).Statements)).Expression);
        Assert.Equal(TokenKind.GreaterGreaterEquals, assignment.Operator.Kind);

        ParseClean("fn f() { let xs = List<List<int>>(); let d: Dictionary<string, List<int>> = Dictionary<string, List<int>>(); }");
        Assert.NotEmpty(Parse("fn f() { x > > 2 }", out var diagnostics).Declarations);
        Assert.NotEmpty(diagnostics);
    }

    [Theory]
    [InlineData("x is not null", "Not")]
    [InlineData("x is >= 1 and <= 9", "And")]
    [InlineData("x is not 1 and not 2 | 3", "Or")]
    [InlineData("x is (1 | 2)", "Or")]
    [InlineData("x is not (1 | 2)", "Not")]
    [InlineData("x is (_, not null)", "Tuple")]
    [InlineData("x is not { Length: 0 }", "Not")]
    [InlineData("x is not", "Identifier")]
    public void Not_and_and_patterns_bind_as_in_csharp(string text, string pattern)
    {
        var diagnostics = new DiagnosticBag();
        var expression = Assert.IsType<IsExpressionSyntax>(Parser.ParseExpression(new SourceText(text), diagnostics));
        Assert.Empty(diagnostics);
        Assert.Equal(pattern, expression.Pattern.GetType().Name.Replace("PatternSyntax", ""));
    }

    [Fact]
    public void And_binds_tighter_than_bar_and_not_tighter_than_and()
    {
        var diagnostics = new DiagnosticBag();
        var pattern = Assert.IsType<IsExpressionSyntax>(Parser.ParseExpression(new SourceText("x is not 1 and 2 | 3"), diagnostics)).Pattern;
        Assert.Empty(diagnostics);
        var or = Assert.IsType<OrPatternSyntax>(pattern);
        var and = Assert.IsType<AndPatternSyntax>(or.Alternatives[0]);
        Assert.IsType<NotPatternSyntax>(and.Patterns[0]);
        Assert.IsType<LiteralPatternSyntax>(and.Patterns[1]);
    }

    [Fact]
    public void Not_is_still_a_name_where_no_pattern_follows()
    {
        var match = Assert.IsType<MatchExpressionSyntax>(Body(ParseClean("fn f() { match x { not => 1 } }")).Trailing);
        Assert.IsType<IdentifierPatternSyntax>(Assert.Single(match.Arms).Pattern);
    }

    [Fact]
    public void Loops_can_be_labelled_for_break_and_continue()
    {
        var body = Body(ParseClean("""
            fn f() {
                outer: for x in xs {
                    inner: while true {
                        if x { continue outer; }
                        match x { 1 => break inner, _ => break, }
                    }
                }
                items: await for y in ys { break items; }
            }
            """));
        var outer = Assert.IsType<ForStatementSyntax>(body.Statements[0]);
        Assert.Equal("outer", outer.Label?.Text);
        var inner = Assert.IsType<WhileStatementSyntax>(Assert.Single(outer.Body.Statements));
        Assert.Equal("inner", inner.Label?.Text);
        var jumps = Descendants(inner).OfType<StatementSyntax>().ToList();
        Assert.Equal("outer", jumps.OfType<ContinueStatementSyntax>().Single().Label?.Text);
        Assert.Equal(["inner", null], jumps.OfType<BreakStatementSyntax>().Select(b => b.Label?.Text));
        var items = Assert.IsType<ForStatementSyntax>(body.Statements[1]);
        Assert.Equal(("items", "await"), (items.Label?.Text, items.Await?.Text));
    }

    [Fact]
    public void Only_loops_can_be_labelled()
    {
        Parse("fn f() { done: x += 1; }", out var diagnostics);
        Assert.Equal("PIP0112", Assert.Single(diagnostics).Code);
    }

    /// <summary>C#'s `..` for a spread is one error, saying to write `...`, and the code is read as if it had been.</summary>
    [Theory]
    [InlineData("fn f() { let ys = [0, ..xs, 4]; }")]
    [InlineData("fn f() { let ys = [..xs[1..3]]; }")]
    [InlineData("fn f() { let q = { ..p, y: 5 }; }")]
    [InlineData("fn f() { let g = l => { ..l, a.b: 1 }; }")]
    [InlineData("fn f() { let n = match xs { [a, ..rest] => a, _ => 0 }; }")]
    [InlineData("fn f() { let n = match xs { [_, .., b] => b, _ => 0 }; }")]
    [InlineData("fn f() { let n = match xs { [..] => 1 }; }")]
    [InlineData("fn f() { let [a, ..rest] = xs else { return; }; }")]
    public void A_spread_with_two_dots_is_one_error(string text)
    {
        Parse(text, out var diagnostics);
        var error = Assert.Single(diagnostics);
        Assert.Equal("PIP0116", error.Code);
        Assert.Contains("'...'", error.Message);
        Assert.Equal(new TextSpan(text.IndexOf("..", StringComparison.Ordinal), 2), error.Span);
        ParseClean(text.Insert(error.Span.Start, "."));
    }

    [Fact]
    public void Collection_literals_can_have_key_value_entries()
    {
        var diagnostics = new DiagnosticBag();
        var literal = Assert.IsType<CollectionExpressionSyntax>(
            Parser.ParseExpression(new SourceText("[\"a\": 1, ...more, k: c ? x : y, f(z): [1]]"), diagnostics));
        Assert.Empty(diagnostics);
        Assert.Equal(["DictionaryEntry", "SpreadElement", "DictionaryEntry", "DictionaryEntry"],
            literal.Elements.Select(e => e.GetType().Name.Replace("Syntax", "")));
        var ternary = Assert.IsType<DictionaryEntrySyntax>(literal.Elements[2]);
        Assert.Equal(("k", "if"), (Show(ternary.Key), Show(ternary.Value)));
    }

    [Fact]
    public void Records_can_be_structs()
    {
        var unit = ParseClean("record struct Point(x: int, y: int); record Line(a: Point, b: Point);");
        var point = Assert.IsType<RecordDeclarationSyntax>(unit.Declarations[0]);
        Assert.Equal(("Point", "struct"), (point.Name.Text, point.Struct?.Text));
        Assert.Null(Assert.IsType<RecordDeclarationSyntax>(unit.Declarations[1]).Struct);
    }

    [Fact]
    public void Optional_pipe_needs_no_space_between_its_characters()
    {
        var piped = Assert.IsType<PipeExpressionSyntax>(Body(ParseClean("fn f() { x ?> g |> h }")).Trailing);
        Assert.False(piped.IsOptional);
        Assert.True(Assert.IsType<PipeExpressionSyntax>(piped.Left).IsOptional);
        Assert.IsType<BinaryExpressionSyntax>(Body(ParseClean("fn f() { x? > g }")).Trailing);
    }
}
