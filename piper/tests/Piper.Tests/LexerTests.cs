using System.Collections.Immutable;
using Piper.Diagnostics;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Tests;

public class LexerTests
{
    private static (ImmutableArray<Token> Tokens, DiagnosticBag Diagnostics) Lex(string text)
    {
        var diagnostics = new DiagnosticBag();
        return (Lexer.Tokenize(new SourceText(text), diagnostics), diagnostics);
    }

    private static TokenKind[] Kinds(string text)
    {
        var (tokens, diagnostics) = Lex(text);
        Assert.Empty(diagnostics);
        return tokens.Select(t => t.Kind).ToArray();
    }

    private static Token Single(string text)
    {
        var (tokens, diagnostics) = Lex(text);
        Assert.Empty(diagnostics);
        Assert.Equal(2, tokens.Length);
        return tokens[0];
    }

    private static string ErrorCode(string text) => Assert.Single(Lex(text).Diagnostics).Code;

    [Fact]
    public void Operators_use_longest_match()
    {
        Assert.Equal(
            [
                TokenKind.Identifier, TokenKind.PlusEquals, TokenKind.Identifier, TokenKind.EqualsEquals,
                TokenKind.Identifier, TokenKind.Arrow, TokenKind.Identifier, TokenKind.FatArrow,
                TokenKind.Identifier, TokenKind.DotDotLess, TokenKind.Identifier, TokenKind.DotDot,
                TokenKind.Identifier, TokenKind.BangEquals, TokenKind.Identifier, TokenKind.LessEquals,
                TokenKind.Identifier, TokenKind.GreaterEquals, TokenKind.Identifier, TokenKind.AmpersandAmpersand,
                TokenKind.Identifier, TokenKind.PipePipe, TokenKind.Identifier, TokenKind.EndOfFile,
            ],
            Kinds("a += b == c -> d => e ..< f .. g != h <= i >= j && k || l"));
    }

    [Fact]
    public void Bitwise_operators_and_their_assignments_are_tokens()
    {
        Assert.Equal(
            [
                TokenKind.Ampersand, TokenKind.AmpersandEquals, TokenKind.Pipe, TokenKind.PipeEquals, TokenKind.Caret,
                TokenKind.CaretEquals, TokenKind.Tilde, TokenKind.LessLess, TokenKind.LessLessEquals,
                TokenKind.QuestionQuestionEquals, TokenKind.EndOfFile,
            ],
            Kinds("& &= | |= ^ ^= ~ << <<= ??="));
    }

    [Fact]
    public void Right_shifts_are_left_to_the_parser_so_nested_type_arguments_close()
    {
        Assert.Equal([TokenKind.Greater, TokenKind.Greater, TokenKind.Greater, TokenKind.GreaterEquals, TokenKind.EndOfFile], Kinds(">> >>="));
    }

    [Fact]
    public void Keywords_and_identifiers()
    {
        Assert.Equal(
            [TokenKind.FnKeyword, TokenKind.LetKeyword, TokenKind.MutKeyword, TokenKind.Identifier, TokenKind.Identifier, TokenKind.EndOfFile],
            Kinds("fn let mut foo _bar1"));
    }

    [Theory]
    [InlineData("42", 42)]
    [InlineData("1_000_000", 1_000_000)]
    [InlineData("0xFF", 255)]
    [InlineData("0b1010", 10)]
    [InlineData("10L", 10L)]
    [InlineData("1.5", 1.5)]
    [InlineData("2e3", 2000.0)]
    [InlineData("2.5E-1", 0.25)]
    public void Numbers_are_decoded(string text, object expected)
    {
        Assert.Equal(expected, Single(text).Value);
    }

    [Theory]
    [InlineData("500ms", 500 * TimeSpan.TicksPerMillisecond)]
    [InlineData("30s", 30 * TimeSpan.TicksPerSecond)]
    [InlineData("1.5s", 15 * TimeSpan.TicksPerSecond / 10)]
    [InlineData("5min", 5 * TimeSpan.TicksPerMinute)]
    [InlineData("2h", 2 * TimeSpan.TicksPerHour)]
    [InlineData("1day", TimeSpan.TicksPerDay)]
    [InlineData("7days", 7 * TimeSpan.TicksPerDay)]
    [InlineData("1_000ms", TimeSpan.TicksPerSecond)]
    [InlineData("0.0001ms", 1L)]
    public void Durations_are_timespans(string text, long ticks)
    {
        var token = Single(text);
        Assert.Equal(TokenKind.DurationLiteral, token.Kind);
        Assert.Equal(TimeSpan.FromTicks(ticks), token.Value);
    }

    /// <summary>C#'s suffixes keep their meaning: `5m` is a decimal and `1d` a double, not minutes or a day.</summary>
    [Fact]
    public void Csharp_suffixes_are_not_durations()
    {
        Assert.Equal(5m, Single("5m").Value);
        Assert.Equal(1.0, Single("1d").Value);
        Assert.Equal(2.5f, Single("2.5f").Value);
    }

    [Theory]
    [InlineData("0.00001ms")]      // less than a tick
    [InlineData("1e3s")]           // an exponent
    [InlineData("99999999days")]   // more than a TimeSpan holds
    public void Durations_must_be_exact_ticks(string text)
    {
        Assert.Equal("PIP0011", ErrorCode(text));
    }

    [Fact]
    public void A_unit_followed_by_more_of_a_name_is_not_a_duration()
    {
        Assert.Equal("PIP0005", ErrorCode("5sec"));
        Assert.Equal("PIP0005", ErrorCode("3hours"));
    }

    [Fact]
    public void Range_is_not_mistaken_for_a_decimal_point()
    {
        Assert.Equal(
            [TokenKind.IntegerLiteral, TokenKind.DotDot, TokenKind.IntegerLiteral, TokenKind.EndOfFile],
            Kinds("0..10"));
        Assert.Equal(
            [TokenKind.IntegerLiteral, TokenKind.DotDotLess, TokenKind.IntegerLiteral, TokenKind.EndOfFile],
            Kinds("0..<10"));
        Assert.Equal([TokenKind.Ellipsis, TokenKind.Identifier, TokenKind.EndOfFile], Kinds("...xs"));
    }

    [Fact]
    public void String_escapes_are_decoded()
    {
        var token = Single("\"a\\n\\t\\\"\\{\\}\\\\\\u{41}\"");
        Assert.Equal(TokenKind.StringLiteral, token.Kind);
        Assert.Equal("a\n\t\"{}\\A", token.Value);
    }

    /// <summary>As in C#, only a $"…" string interpolates; in a plain one, braces are text.</summary>
    [Theory]
    [InlineData("\"{x} and {y}\"", "{x} and {y}")]
    [InlineData("\"/users/{id:int}\"", "/users/{id:int}")]
    [InlineData("\"}{\"", "}{")]
    [InlineData("$\"no holes\"", "no holes")]
    [InlineData("$\"{{literal}}\"", "{literal}")]
    public void Plain_strings_and_dollar_strings_without_holes_are_text(string text, string value)
    {
        var token = Single(text);
        Assert.Equal(TokenKind.StringLiteral, token.Kind);
        Assert.Equal(value, token.Value);
    }

    [Fact]
    public void Doubled_braces_in_an_interpolated_string_are_literal()
    {
        const string text = "$\"{{{x}}}\"";
        var token = Single(text);
        Assert.Equal(TokenKind.InterpolatedStringLiteral, token.Kind);
        Assert.Collection(
            token.Parts,
            part => Assert.Equal("{", Assert.IsType<InterpolationText>(part).Value),
            part => Assert.Equal("x", text.Substring(part.Span.Start, part.Span.Length)),
            part => Assert.Equal("}", Assert.IsType<InterpolationText>(part).Value));
    }

    [Fact]
    public void A_hole_can_hold_strings_plain_and_interpolated()
    {
        const string text = "$\"<{f(\"{plain}\", $\"{inner}\")}>\"";
        var token = Single(text);
        var hole = Assert.Single(token.Parts.OfType<InterpolationHole>());
        Assert.Equal("f(\"{plain}\", $\"{inner}\")", text.Substring(hole.Span.Start, hole.Span.Length));
    }

    [Fact]
    public void Interpolated_string_is_split_into_text_and_holes()
    {
        const string text = "$\"x={x + 1}!\"";
        var token = Single(text);
        Assert.Equal(TokenKind.InterpolatedStringLiteral, token.Kind);
        Assert.Collection(
            token.Parts,
            part => Assert.Equal("x=", Assert.IsType<InterpolationText>(part).Value),
            part => Assert.Equal("x + 1", text.Substring(part.Span.Start, part.Span.Length)),
            part => Assert.Equal("!", Assert.IsType<InterpolationText>(part).Value));
    }

    [Fact]
    public void Hole_may_contain_braces_and_strings()
    {
        const string text = "$\"<{f(\"}\", { 1 })}>\"";
        var token = Single(text);
        var hole = Assert.Single(token.Parts.OfType<InterpolationHole>());
        Assert.Equal("f(\"}\", { 1 })", text.Substring(hole.Span.Start, hole.Span.Length));
    }

    [Fact]
    public void Comments_are_skipped_and_block_comments_nest()
    {
        Assert.Equal(
            [TokenKind.Identifier, TokenKind.Identifier, TokenKind.EndOfFile],
            Kinds("a /* x /* y */ z */ b // c"));
    }

    [Fact]
    public void Char_literals()
    {
        Assert.Equal('a', Single("'a'").Value);
        Assert.Equal('\n', Single("'\\n'").Value);
        Assert.Equal('\'', Single("'\\''").Value);
    }

    [Fact]
    public void Unicode_escapes_as_in_CSharp_and_with_braces()
    {
        Assert.Equal('é', Single("'\\u00e9'").Value);
        Assert.Equal('\uFFFF', Single("'\\uFFFF'").Value);
        Assert.Equal('\uD800', Single("'\\uD800'").Value);     // a surrogate on its own is a char, as in C#
        Assert.Equal('é', Single("'\\U000000E9'").Value);
        // `\u00311` is `\u0031` then "1": exactly four digits.
        Assert.Equal("Hi 😀😀😀11", Single("\"\\u0048i \\U0001F600\\u{1F600}\\uD83D\\uDE00\\u00311\"").Value);
    }

    [Theory]
    [InlineData("\"\\u12\"", "PIP0004")]              // fewer than four digits
    [InlineData("\"\\U0001F60\"", "PIP0004")]         // fewer than eight
    [InlineData("\"\\U00110000\"", "PIP0004")]        // past the last code point
    [InlineData("\"\\U0000D800\"", "PIP0004")]        // a surrogate isn't a code point
    [InlineData("'\\U0001F600'", "PIP0003")]          // two UTF-16 code units, not a char
    public void Bad_unicode_escapes_are_reported(string text, string code)
    {
        Assert.Equal(code, ErrorCode(text));
    }

    [Theory]
    [InlineData("#", "PIP0001")]
    [InlineData("\"abc", "PIP0002")]
    [InlineData("''", "PIP0003")]
    [InlineData("'ab'", "PIP0003")]
    [InlineData("\"\\q\"", "PIP0004")]
    [InlineData("12abc", "PIP0005")]
    [InlineData("/* never closed", "PIP0006")]
    [InlineData("3000000000", "PIP0007")]
    [InlineData("$\"{oops\"", "PIP0008")]
    [InlineData("$\"{}\"", "PIP0009")]
    [InlineData("$$\"not raw {{x}}\"", "PIP0010")]
    public void Lexical_errors_are_reported(string text, string code)
    {
        Assert.Equal(code, ErrorCode(text));
    }

    [Fact]
    public void Positions_map_to_lines_and_columns()
    {
        var source = new SourceText("a\nbb\r\n  c");
        Assert.Equal((1, 1), source.GetLineColumn(0));
        Assert.Equal((2, 2), source.GetLineColumn(3));
        Assert.Equal((3, 3), source.GetLineColumn(8));
    }
}
