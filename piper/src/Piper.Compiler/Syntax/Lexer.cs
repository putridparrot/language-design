using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Piper.Diagnostics;
using Piper.Text;

namespace Piper.Syntax;

/// <summary>
/// Hand-written scanner. Whitespace and comments are skipped; positions are always absolute
/// within the <see cref="SourceText"/>, so a lexer over a sub-range (an interpolation hole)
/// reports diagnostics at the right place.
/// </summary>
public sealed partial class Lexer
{
    private readonly SourceText _source;
    private readonly DiagnosticBag _diagnostics;
    private readonly int _end;
    private int _position;

    public Lexer(SourceText source, DiagnosticBag diagnostics)
        : this(source, diagnostics, new TextSpan(0, source.Length))
    {
    }

    public Lexer(SourceText source, DiagnosticBag diagnostics, TextSpan range)
    {
        _source = source;
        _diagnostics = diagnostics;
        _position = range.Start;
        _end = range.End;
    }

    public static ImmutableArray<Token> Tokenize(SourceText source, DiagnosticBag diagnostics) =>
        new Lexer(source, diagnostics).TokenizeAll();

    public static ImmutableArray<Token> Tokenize(SourceText source, DiagnosticBag diagnostics, TextSpan range) =>
        new Lexer(source, diagnostics, range).TokenizeAll();

    private ImmutableArray<Token> TokenizeAll()
    {
        var tokens = ImmutableArray.CreateBuilder<Token>();
        Token token;
        do
        {
            token = NextToken();
            tokens.Add(token);
        }
        while (token.Kind != TokenKind.EndOfFile);
        return tokens.ToImmutable();
    }

    private bool IsAtEnd => _position >= _end;

    private char Current => Peek(0);

    private char Peek(int offset)
    {
        int index = _position + offset;
        return index < _end ? _source[index] : '\0';
    }

    public Token NextToken()
    {
        var token = ScanToken();
        _previous = token.Kind;
        return token;
    }

    private Token ScanToken()
    {
        SkipTrivia();

        if (IsAtEnd)
            return new Token(TokenKind.EndOfFile, new TextSpan(_position, 0), "");

        char c = Current;
        if (IsIdentifierStart(c))
            return ScanIdentifierOrKeyword();
        if (char.IsAsciiDigit(c))
            return ScanNumber();

        switch (c)
        {
            case '"': return ScanString();
            case '$' when Peek(1) == '"' || (Peek(1) == '$' && DollarsThenString()): return ScanString();
            case '\'': return ScanChar();
            case '(': return Punctuation(TokenKind.OpenParen, 1);
            case ')': return Punctuation(TokenKind.CloseParen, 1);
            case '{': return Punctuation(TokenKind.OpenBrace, 1);
            case '}': return Punctuation(TokenKind.CloseBrace, 1);
            case '[': return Punctuation(TokenKind.OpenBracket, 1);
            case ']': return Punctuation(TokenKind.CloseBracket, 1);
            case ',': return Punctuation(TokenKind.Comma, 1);
            case ';': return Punctuation(TokenKind.Semicolon, 1);
            case ':': return Punctuation(TokenKind.Colon, 1);
            case '?':
                return Peek(1) switch
                {
                    '?' when Peek(2) == '=' => Punctuation(TokenKind.QuestionQuestionEquals, 3),
                    '?' => Punctuation(TokenKind.QuestionQuestion, 2),
                    '.' => Punctuation(TokenKind.QuestionDot, 2),
                    _ => Punctuation(TokenKind.Question, 1),
                };
            case '.':
                if (Peek(1) != '.')
                    return Punctuation(TokenKind.Dot, 1);
                return Peek(2) switch
                {
                    '<' => Punctuation(TokenKind.DotDotLess, 3),
                    '.' => Punctuation(TokenKind.Ellipsis, 3),
                    _ => Punctuation(TokenKind.DotDot, 2),
                };
            case '-':
                return Peek(1) switch
                {
                    '>' => Punctuation(TokenKind.Arrow, 2),
                    '=' => Punctuation(TokenKind.MinusEquals, 2),
                    _ => Punctuation(TokenKind.Minus, 1),
                };
            case '=':
                return Peek(1) switch
                {
                    '=' => Punctuation(TokenKind.EqualsEquals, 2),
                    '>' => Punctuation(TokenKind.FatArrow, 2),
                    _ => Punctuation(TokenKind.Equals, 1),
                };
            case '!': return Peek(1) == '=' ? Punctuation(TokenKind.BangEquals, 2) : Punctuation(TokenKind.Bang, 1);
            case '^': return Peek(1) == '=' ? Punctuation(TokenKind.CaretEquals, 2) : Punctuation(TokenKind.Caret, 1);
            case '~': return Punctuation(TokenKind.Tilde, 1);
            case '<' when StartsMarkup():
                return ScanMarkup();
            case '<':
                return Peek(1) switch
                {
                    '<' when Peek(2) == '=' => Punctuation(TokenKind.LessLessEquals, 3),
                    '<' => Punctuation(TokenKind.LessLess, 2),
                    '=' => Punctuation(TokenKind.LessEquals, 2),
                    _ => Punctuation(TokenKind.Less, 1),
                };
            // `>>` and `>>=` are left to the parser, so `List<List<int>>` still closes both lists.
            case '>': return Peek(1) == '=' ? Punctuation(TokenKind.GreaterEquals, 2) : Punctuation(TokenKind.Greater, 1);
            case '+': return Peek(1) == '=' ? Punctuation(TokenKind.PlusEquals, 2) : Punctuation(TokenKind.Plus, 1);
            case '*': return Peek(1) == '=' ? Punctuation(TokenKind.StarEquals, 2) : Punctuation(TokenKind.Star, 1);
            case '/': return Peek(1) == '=' ? Punctuation(TokenKind.SlashEquals, 2) : Punctuation(TokenKind.Slash, 1);
            case '%': return Peek(1) == '=' ? Punctuation(TokenKind.PercentEquals, 2) : Punctuation(TokenKind.Percent, 1);
            case '&': return Peek(1) switch
            {
                '&' => Punctuation(TokenKind.AmpersandAmpersand, 2),
                '=' => Punctuation(TokenKind.AmpersandEquals, 2),
                _ => Punctuation(TokenKind.Ampersand, 1),
            };
            case '|': return Peek(1) switch
            {
                '|' => Punctuation(TokenKind.PipePipe, 2),
                '>' => Punctuation(TokenKind.PipeGreater, 2),
                '=' => Punctuation(TokenKind.PipeEquals, 2),
                _ => Punctuation(TokenKind.Pipe, 1),
            };
        }

        int length = char.IsHighSurrogate(c) && char.IsLowSurrogate(Peek(1)) ? 2 : 1;
        var span = new TextSpan(_position, length);
        _position += length;
        var text = _source.ToString(span);
        _diagnostics.ReportUnexpectedCharacter(span, text);
        return new Token(TokenKind.BadToken, span, text);
    }

    private Token Punctuation(TokenKind kind, int length)
    {
        var span = new TextSpan(_position, length);
        _position += length;
        return new Token(kind, span, _source.ToString(span));
    }

    private void SkipTrivia()
    {
        while (!IsAtEnd)
        {
            char c = Current;
            if (char.IsWhiteSpace(c))
            {
                _position++;
            }
            else if (c == '/' && Peek(1) == '/')
            {
                while (!IsAtEnd && Current is not ('\n' or '\r'))
                    _position++;
            }
            else if (c == '/' && Peek(1) == '*')
            {
                SkipBlockComment();
            }
            else
            {
                break;
            }
        }
    }

    /// <summary>Block comments nest, as in Rust and Swift, so code containing comments can be commented out.</summary>
    private void SkipBlockComment()
    {
        int start = _position;
        _position += 2;
        int depth = 1;
        while (depth > 0)
        {
            if (IsAtEnd)
            {
                _diagnostics.ReportUnterminatedComment(new TextSpan(start, 2));
                return;
            }

            if (Current == '/' && Peek(1) == '*')
            {
                depth++;
                _position += 2;
            }
            else if (Current == '*' && Peek(1) == '/')
            {
                depth--;
                _position += 2;
            }
            else
            {
                _position++;
            }
        }
    }

    private static bool IsIdentifierStart(char c) => char.IsAsciiLetter(c) || c == '_';

    private static bool IsIdentifierPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private Token ScanIdentifierOrKeyword()
    {
        int start = _position;
        while (IsIdentifierPart(Current))
            _position++;

        var span = TextSpan.FromBounds(start, _position);
        var text = _source.ToString(span);
        var keyword = SyntaxFacts.GetKeywordKind(text);
        if (text == "re" && Current == '"')
            return ScanRegex(start);
        if (keyword is null && Current == '$' && (Peek(1) == '"' || (Peek(1) == '$' && DollarsThenString())))
            return ScanPrefixedString(start, text);
        return new Token(keyword ?? TokenKind.Identifier, span, text);
    }

    /// <summary>
    /// prefixedString = identifier string ;  with no space between: <c>sql$"select * from lots where id = {id}"</c>,
    /// whose prefix names the kind of value it makes (an <c>[InterpolationKind("sql")]</c> type), which the binder finds.
    /// It's always an InterpolatedStringLiteral, holes or not, since the kind makes it.
    /// </summary>
    private Token ScanPrefixedString(int start, string prefix)
    {
        var prefixSpan = TextSpan.FromBounds(start, _position);
        var literal = ScanString();
        var span = TextSpan.FromBounds(start, literal.Span.End);
        var parts = literal.Kind == TokenKind.InterpolatedStringLiteral
            ? literal.Parts
            : [new InterpolationText(literal.Span, (string?)literal.Value ?? "")];
        return new Token(TokenKind.InterpolatedStringLiteral, span, _source.ToString(span))
        {
            Parts = parts,
            Prefix = prefix,
            PrefixSpan = prefixSpan,
        };
    }

    /// <summary>
    /// regex = "re" '"' { any character but '"' or a line break | "\" any character } '"' ;  with no space between:
    /// <c>re"(?&lt;year&gt;\d{4})-(?&lt;month&gt;\d\d)"</c>. It's raw: a backslash and braces are the regex's own, so
    /// nothing is escaped or interpolated, and <c>\"</c> is a quote in the pattern (which .NET reads as one).
    /// </summary>
    private Token ScanRegex(int start)
    {
        _position++; // the opening quote
        int contentStart = _position;
        while (true)
        {
            if (IsAtEnd || Current is '\n' or '\r')
            {
                _diagnostics.ReportUnterminatedString(TextSpan.FromBounds(start, _position));
                break;
            }
            if (Current == '"')
                break;
            _position += Current == '\\' && Peek(1) is not ('\0' or '\n' or '\r') ? 2 : 1;
        }
        var pattern = _source.ToString(TextSpan.FromBounds(contentStart, _position));
        if (!IsAtEnd && Current == '"')
            _position++;
        var span = TextSpan.FromBounds(start, _position);
        return new Token(TokenKind.RegexLiteral, span, _source.ToString(span), pattern);
    }

    /// <summary>
    /// number = digits [ "." digits ] [ exponent ] [ suffix ] | "0x" hexDigits [ "L" | "U" | "UL" ] | "0b" binaryDigits [ … ] ;
    /// Underscores may separate digits. Integers are Int unless suffixed (L Long, U UInt, UL ULong); F, D and M
    /// make Float, Double and Decimal numbers, as in C#.
    /// </summary>
    private Token ScanNumber()
    {
        int start = _position;
        bool isDouble = false;
        bool valid = true;
        int radix = 10;
        string digits;

        if (Current == '0' && Peek(1) is 'x' or 'X' or 'b' or 'B')
        {
            radix = Peek(1) is 'x' or 'X' ? 16 : 2;
            _position += 2;
            digits = ScanDigits(radix);
            valid = digits.Length > 0;
        }
        else
        {
            var builder = new StringBuilder(ScanDigits(10));
            // Only treat '.' as a decimal point when a digit follows, so `0..10` lexes as a range.
            if (Current == '.' && char.IsAsciiDigit(Peek(1)))
            {
                isDouble = true;
                _position++;
                builder.Append('.').Append(ScanDigits(10));
            }

            if (Current is 'e' or 'E' &&
                (char.IsAsciiDigit(Peek(1)) || (Peek(1) is '+' or '-' && char.IsAsciiDigit(Peek(2)))))
            {
                isDouble = true;
                builder.Append('e');
                _position++;
                if (Current is '+' or '-')
                {
                    builder.Append(Current);
                    _position++;
                }
                builder.Append(ScanDigits(10));
            }

            digits = builder.ToString();
        }

        // Duration units, before C#'s suffixes (which `ms`, `min` and `days` start with): `500ms`, `1.5s`, `5min`.
        if (radix == 10 && valid && DurationUnit() is { } unit)
            return ScanDuration(start, digits, unit);

        // Suffixes, as in C#: L (Long), U (UInt, or ULong if it doesn't fit), UL (ULong); and on decimal numbers
        // F (Float), D (Double), M (Decimal).
        string suffix = "";
        if (radix == 10 && Current is 'f' or 'F' or 'd' or 'D' or 'm' or 'M')
        {
            suffix = char.ToUpperInvariant(Current).ToString();
            _position++;
        }
        else if (!isDouble && Current is 'u' or 'U' or 'l' or 'L')
        {
            suffix = char.ToUpperInvariant(Current).ToString();
            _position++;
            if (Current is 'u' or 'U' or 'l' or 'L' && char.ToUpperInvariant(Current).ToString() != suffix)
            {
                suffix = "UL";
                _position++;
            }
        }
        bool isLong = suffix == "L";

        while (IsIdentifierPart(Current))
        {
            _position++;
            valid = false;
        }

        var span = TextSpan.FromBounds(start, _position);
        var text = _source.ToString(span);

        if (!valid)
        {
            _diagnostics.ReportInvalidNumber(span, text);
            return new Token(TokenKind.IntegerLiteral, span, text, 0);
        }

        switch (suffix)
        {
            case "F":
                if (!float.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) || !float.IsFinite(f))
                {
                    _diagnostics.ReportInvalidNumber(span, text);
                    f = 0;
                }
                return new Token(TokenKind.DoubleLiteral, span, text, f);
            case "M":
                if (!decimal.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var m))
                {
                    _diagnostics.ReportInvalidNumber(span, text);
                    m = 0;
                }
                return new Token(TokenKind.DoubleLiteral, span, text, m);
        }

        if (isDouble || suffix == "D")
        {
            if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d))
            {
                _diagnostics.ReportInvalidNumber(span, text);
                d = 0;
            }
            return new Token(TokenKind.DoubleLiteral, span, text, d);
        }

        bool parsed = TryParseInteger(digits, radix, out ulong value);
        if (suffix is "U" or "UL")
        {
            if (!parsed)
            {
                _diagnostics.ReportIntegerTooLarge(span, text, "ulong");
                value = 0;
            }
            return suffix == "U" && value <= uint.MaxValue
                ? new Token(TokenKind.IntegerLiteral, span, text, (uint)value)
                : new Token(TokenKind.IntegerLiteral, span, text, value);
        }
        if (isLong)
        {
            if (parsed && value == (ulong)long.MaxValue + 1)
                return new Token(TokenKind.IntegerLiteral, span, text, new NegatableLiteral(long.MinValue, "long"));
            if (!parsed || value > long.MaxValue)
            {
                _diagnostics.ReportIntegerTooLarge(span, text, "long");
                value = 0;
            }
            return new Token(TokenKind.IntegerLiteral, span, text, (long)value);
        }

        if (parsed && value == (ulong)int.MaxValue + 1)
            return new Token(TokenKind.IntegerLiteral, span, text, new NegatableLiteral(int.MinValue, "int"));
        if (!parsed || value > int.MaxValue)
        {
            _diagnostics.ReportIntegerTooLarge(span, text, "int");
            value = 0;
        }
        return new Token(TokenKind.IntegerLiteral, span, text, (int)value);
    }

    /// <summary>The duration units, with how many ticks (100 ns) each is.</summary>
    private static readonly (string Unit, long Ticks)[] DurationUnits =
    [
        ("ms", TimeSpan.TicksPerMillisecond),
        ("s", TimeSpan.TicksPerSecond),
        ("min", TimeSpan.TicksPerMinute),
        ("h", TimeSpan.TicksPerHour),
        ("days", TimeSpan.TicksPerDay),
        ("day", TimeSpan.TicksPerDay),
    ];

    /// <summary>The duration unit written directly after a number here (and not followed by more of a name), if any.</summary>
    private (string Unit, long Ticks)? DurationUnit()
    {
        foreach (var unit in DurationUnits)
        {
            bool matches = true;
            for (int i = 0; i < unit.Unit.Length && matches; i++)
                matches = Peek(i) == unit.Unit[i];
            if (matches && !IsIdentifierPart(Peek(unit.Unit.Length)))
                return unit;
        }
        return null;
    }

    /// <summary>
    /// duration = digits [ "." digits ] ( "ms" | "s" | "min" | "h" | "day" | "days" ) ;
    /// A <see cref="TimeSpan"/>, worked out exactly: it must be a whole number of ticks (100 ns), and fit in one.
    /// </summary>
    private Token ScanDuration(int start, string digits, (string Unit, long Ticks) unit)
    {
        _position += unit.Unit.Length;
        var span = TextSpan.FromBounds(start, _position);
        var text = _source.ToString(span);
        if (digits.Contains('e'))
        {
            _diagnostics.ReportInvalidDuration(span, text, "a duration can't have an exponent");
            return new Token(TokenKind.DurationLiteral, span, text, TimeSpan.Zero);
        }
        decimal ticks;
        try
        {
            ticks = decimal.Parse(digits, NumberStyles.Float, CultureInfo.InvariantCulture) * unit.Ticks;
        }
        catch (OverflowException)
        {
            ticks = decimal.MaxValue;
        }
        if (ticks > TimeSpan.MaxValue.Ticks)
        {
            _diagnostics.ReportInvalidDuration(span, text, "it's longer than a TimeSpan can hold");
            return new Token(TokenKind.DurationLiteral, span, text, TimeSpan.Zero);
        }
        if (ticks != decimal.Truncate(ticks))
        {
            _diagnostics.ReportInvalidDuration(span, text, "a TimeSpan counts whole ticks of 100 nanoseconds");
            return new Token(TokenKind.DurationLiteral, span, text, TimeSpan.Zero);
        }
        return new Token(TokenKind.DurationLiteral, span, text, TimeSpan.FromTicks((long)ticks));
    }

    private string ScanDigits(int radix)
    {
        var builder = new StringBuilder();
        while (true)
        {
            char c = Current;
            if (c == '_' && builder.Length > 0)
            {
                _position++;
            }
            else if (radix == 16 ? char.IsAsciiHexDigit(c) : radix == 2 ? c is '0' or '1' : char.IsAsciiDigit(c))
            {
                builder.Append(c);
                _position++;
            }
            else
            {
                return builder.ToString();
            }
        }
    }

    private static bool TryParseInteger(string digits, int radix, out ulong value)
    {
        value = 0;
        foreach (char c in digits)
        {
            ulong digit = (ulong)Convert.ToInt32(c.ToString(), 16);
            if (value > (ulong.MaxValue - digit) / (ulong)radix)
                return false;
            value = value * (ulong)radix + digit;
        }
        return true;
    }

    /// <summary>
    /// string = [ "$" ] '"' { char | escape | "{" expression "}" | "{{" | "}}" } '"' ;
    /// As in C#, only a <c>$"…"</c> string interpolates: its holes make it an InterpolatedStringLiteral (whose hole spans
    /// the parser re-lexes), and <c>{{</c> and <c>}}</c> are literal braces. In a plain string, braces are just text.
    /// </summary>
    private Token ScanString()
    {
        int start = _position;
        int dollars = 0;
        while (Current == '$')
        {
            dollars++;
            _position++;
        }
        bool interpolated = dollars > 0;
        if (Current == '"' && Peek(1) == '"' && Peek(2) == '"')
            return ScanRawString(start, dollars);
        if (dollars > 1)
            _diagnostics.ReportRawStringLayout(new TextSpan(start, dollars), "Only a raw string (\"\"\"…\"\"\") can start with more than one '$'.");

        _position++;

        var parts = ImmutableArray.CreateBuilder<InterpolationPart>();
        var text = new StringBuilder();
        int textStart = _position;
        int contentEnd;
        bool hasHoles = false;

        while (true)
        {
            if (IsAtEnd || Current is '\n' or '\r')
            {
                _diagnostics.ReportUnterminatedString(new TextSpan(start, 1));
                contentEnd = _position;
                break;
            }

            char c = Current;
            if (c == '"')
            {
                contentEnd = _position;
                _position++;
                break;
            }

            if (c == '\\')
            {
                ScanEscape(text);
                continue;
            }

            // `{{` and `}}` in a $"…" string are literal braces, as in C#.
            if (interpolated && c is '{' or '}' && Peek(1) == c)
            {
                text.Append(c);
                _position += 2;
                continue;
            }

            if (c == '{' && interpolated)
            {
                hasHoles = true;
                FlushText(parts, text, textStart, _position);

                int holeEnd = FindHoleEnd(_position + 1);
                if (holeEnd < 0)
                {
                    _diagnostics.ReportUnterminatedInterpolation(new TextSpan(_position, 1));
                    while (!IsAtEnd && Current is not ('\n' or '\r'))
                        _position++;
                    textStart = contentEnd = _position;
                    break;
                }

                var holeSpan = TextSpan.FromBounds(_position + 1, holeEnd);
                if (string.IsNullOrWhiteSpace(_source.ToString(holeSpan)))
                    _diagnostics.ReportEmptyInterpolation(TextSpan.FromBounds(_position, holeEnd + 1));
                else
                    parts.Add(new InterpolationHole(holeSpan));

                _position = holeEnd + 1;
                textStart = _position;
                continue;
            }

            text.Append(c);
            _position++;
        }

        FlushText(parts, text, textStart, contentEnd);

        var span = TextSpan.FromBounds(start, _position);
        var tokenText = _source.ToString(span);
        // A $"…" string without holes is a plain string, as in C#.
        if (!hasHoles)
        {
            var value = string.Concat(parts.OfType<InterpolationText>().Select(p => p.Value));
            return new Token(TokenKind.StringLiteral, span, tokenText, value);
        }

        return new Token(TokenKind.InterpolatedStringLiteral, span, tokenText) { Parts = parts.ToImmutable() };
    }

    /// <summary>
    /// A raw string literal, as in C# 11: three or more quotes, no escapes and no interpolation. Single-line,
    /// <c>"""say "hi" {here}"""</c>, or multi-line, where the content starts on the line after the opening quotes and
    /// ends on the line before the closing ones, whose indentation is removed from every line. Line breaks are
    /// always <c>\n</c>, whatever the source file uses.
    /// </summary>
    private Token ScanRawString(int start, int dollars)
    {
        int quotes = 0;
        while (Current == '"')
        {
            quotes++;
            _position++;
        }

        int contentStart = _position;
        int close = -1;
        for (int i = contentStart; i < _end; i++)
        {
            if (_source[i] != '"')
                continue;
            int run = 0;
            while (i + run < _end && _source[i + run] == '"')
                run++;
            if (run >= quotes)
            {
                close = i;
                break;
            }
            i += run - 1;
        }

        if (close < 0)
        {
            _position = _end;
            _diagnostics.ReportUnterminatedString(new TextSpan(start, quotes));
            return new Token(TokenKind.StringLiteral, TextSpan.FromBounds(start, _position), _source.ToString(TextSpan.FromBounds(start, _position)), "");
        }

        _position = close + quotes;
        var span = TextSpan.FromBounds(start, _position);

        // The content's lines, each with where it starts in the source, so a hole keeps its own position.
        var lines = new List<(int Start, string Text)>();
        for (int lineStart = contentStart; ;)
        {
            int lineEnd = lineStart;
            while (lineEnd < close && _source[lineEnd] is not ('\n' or '\r'))
                lineEnd++;
            lines.Add((lineStart, _source.ToString(TextSpan.FromBounds(lineStart, lineEnd))));
            if (lineEnd >= close)
                break;
            lineStart = lineEnd + (_source[lineEnd] == '\r' && lineEnd + 1 < close && _source[lineEnd + 1] == '\n' ? 2 : 1);
        }

        // The text that's the string's: a single line as it is, or the lines between the quotes' lines, with the
        // closing quotes' indentation removed from each.
        var kept = new List<(int Start, string Text)>();
        if (lines.Count == 1)
        {
            kept.Add(lines[0]);
        }
        else if (!string.IsNullOrWhiteSpace(lines[0].Text))
        {
            // Multi-line: nothing but whitespace may follow the opening quotes or precede the closing ones.
            _diagnostics.ReportRawStringLayout(new TextSpan(start, quotes), "The opening quotes of a multi-line raw string must end their line.");
            kept.AddRange(lines);
        }
        else if (!string.IsNullOrWhiteSpace(lines[^1].Text))
        {
            _diagnostics.ReportRawStringLayout(new TextSpan(close, quotes), "The closing quotes of a multi-line raw string must start their line.");
            kept.AddRange(lines);
        }
        else
        {
            var indentation = lines[^1].Text;
            for (int i = 1; i < lines.Count - 1; i++)
            {
                var (lineStart, line) = lines[i];
                if (line.StartsWith(indentation, StringComparison.Ordinal))
                {
                    kept.Add((lineStart + indentation.Length, line[indentation.Length..]));
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        _diagnostics.ReportRawStringLayout(new TextSpan(start, quotes), "Every line of a raw string must start with the closing quotes' indentation.");
                    kept.Add((lineStart + line.Length, ""));
                }
            }
        }

        if (dollars == 0)
            return new Token(TokenKind.StringLiteral, span, _source.ToString(span), string.Join("\n", kept.Select(l => l.Text)));
        return InterpolatedRawString(span, kept, dollars);
    }

    /// <summary>
    /// The parts of an interpolated raw string, <c>$"""…{x}…"""</c>: as in C#, its number of <c>$</c> is how many braces
    /// open a hole, <c>$$"""{"name": "{{name}}"}"""</c>, and fewer are text, so JSON's braces need no escaping.
    /// </summary>
    private Token InterpolatedRawString(TextSpan span, List<(int Start, string Text)> lines, int dollars)
    {
        var parts = ImmutableArray.CreateBuilder<InterpolationPart>();
        var text = new StringBuilder();
        int textStart = lines.Count > 0 ? lines[0].Start : span.Start;
        bool hasHoles = false;
        for (int l = 0; l < lines.Count; l++)
        {
            var (lineStart, line) = lines[l];
            if (l > 0)
                text.Append('\n');
            for (int i = 0; i < line.Length;)
            {
                int run = 0;
                while (i + run < line.Length && line[i + run] == '{')
                    run++;
                if (run < dollars)
                {
                    // Text, braces fewer than open a hole included.
                    text.Append(run > 0 ? line.AsSpan(i, run) : line.AsSpan(i, 1));
                    i += Math.Max(run, 1);
                    continue;
                }

                // Braces beyond those opening the hole are text, as in C#: `{` before `{{x}}` in a $$ string.
                text.Append('{', run - dollars);
                int holeStart = lineStart + i + run;
                FlushText(parts, text, textStart, holeStart - dollars);
                int holeEnd = FindHoleEnd(holeStart);
                if (holeEnd < 0)
                {
                    _diagnostics.ReportUnterminatedInterpolation(new TextSpan(holeStart - dollars, dollars));
                    textStart = lineStart + line.Length;
                    break;
                }
                for (int j = 1; j < dollars; j++)
                {
                    if (holeEnd + j >= _end || _source[holeEnd + j] != '}')
                    {
                        _diagnostics.ReportRawStringLayout(new TextSpan(holeEnd, 1), $"A hole opened with {dollars} braces closes with {dollars}.");
                        break;
                    }
                }
                var holeSpan = TextSpan.FromBounds(holeStart, holeEnd);
                if (string.IsNullOrWhiteSpace(_source.ToString(holeSpan)))
                    _diagnostics.ReportEmptyInterpolation(TextSpan.FromBounds(holeStart - dollars, holeEnd + dollars));
                else
                    parts.Add(new InterpolationHole(holeSpan));
                hasHoles = true;
                i = holeEnd + dollars - lineStart;
                textStart = holeEnd + dollars;
            }
        }
        FlushText(parts, text, textStart, span.End);

        if (!hasHoles)
            return new Token(TokenKind.StringLiteral, span, _source.ToString(span), string.Concat(parts.OfType<InterpolationText>().Select(p => p.Value)));
        return new Token(TokenKind.InterpolatedStringLiteral, span, _source.ToString(span)) { Parts = parts.ToImmutable() };
    }

    /// <summary>Whether the `$` here starts `$$"…` (or more `$`): a string, which reports more than one `$` unless it's raw.</summary>
    private bool DollarsThenString()
    {
        int i = 0;
        while (Peek(i) == '$')
            i++;
        return Peek(i) == '"';
    }

    private static void FlushText(ImmutableArray<InterpolationPart>.Builder parts, StringBuilder text, int start, int end)
    {
        if (text.Length == 0)
            return;
        parts.Add(new InterpolationText(TextSpan.FromBounds(start, end), text.ToString()));
        text.Clear();
    }

    /// <summary>Finds the '}' closing a hole that starts at <paramref name="index"/>, skipping nested braces and strings.</summary>
    private int FindHoleEnd(int index)
    {
        int depth = 0;
        while (index < _end)
        {
            switch (_source[index])
            {
                case '\n' or '\r':
                    return -1;
                case '{':
                    depth++;
                    index++;
                    break;
                case '}':
                    if (depth == 0)
                        return index;
                    depth--;
                    index++;
                    break;
                case '"':
                    index = SkipNestedQuoted(index, '"', interpolated: index > 0 && _source[index - 1] == '$');
                    if (index < 0)
                        return -1;
                    break;
                case '\'':
                    index = SkipNestedQuoted(index, '\'');
                    if (index < 0)
                        return -1;
                    break;
                default:
                    index++;
                    break;
            }
        }
        return -1;
    }

    /// <summary>Skips a string or char literal inside a hole; a nested $"…" string's own holes are skipped too.</summary>
    private int SkipNestedQuoted(int index, char quote, bool interpolated = false)
    {
        index++;
        while (index < _end)
        {
            char c = _source[index];
            if (c is '\n' or '\r')
                return -1;
            if (c == '\\')
            {
                index += 2;
                continue;
            }
            if (c == quote)
                return index + 1;
            if (interpolated && c is '{' or '}' && index + 1 < _end && _source[index + 1] == c)
            {
                index += 2;
                continue;
            }
            if (c == '{' && interpolated)
            {
                int end = FindHoleEnd(index + 1);
                if (end < 0)
                    return -1;
                index = end + 1;
                continue;
            }
            index++;
        }
        return -1;
    }

    /// <summary>escape = "\" ( "n" | "t" | "r" | "0" | "\" | '"' | "'" | "{" | "}" | "u{" hexDigits "}" | "u" hex4 | "U" hex8 ) ;</summary>
    private void ScanEscape(StringBuilder builder)
    {
        int start = _position;
        _position++;

        char c = Current;
        char? simple = c switch
        {
            'n' => '\n',
            't' => '\t',
            'r' => '\r',
            '0' => '\0',
            '\\' => '\\',
            '"' => '"',
            '\'' => '\'',
            '{' => '{',
            '}' => '}',
            _ => null,
        };

        if (simple is { } value && !IsAtEnd)
        {
            builder.Append(value);
            _position++;
            return;
        }

        if (c == 'u' && Peek(1) == '{')
        {
            int digitsStart = _position + 2;
            int index = digitsStart;
            while (index < _end && char.IsAsciiHexDigit(_source[index]) && index - digitsStart < 6)
                index++;

            if (index > digitsStart && index < _end && _source[index] == '}')
            {
                int codePoint = int.Parse(_source.ToString(TextSpan.FromBounds(digitsStart, index)), NumberStyles.HexNumber);
                _position = index + 1;
                if (codePoint <= 0x10FFFF && codePoint is < 0xD800 or > 0xDFFF)
                {
                    builder.Append(char.ConvertFromUtf32(codePoint));
                    return;
                }
                var span = TextSpan.FromBounds(start, _position);
                _diagnostics.ReportInvalidEscapeSequence(span, _source.ToString(span));
                return;
            }
        }

        // C#'s: `\u00e9`, exactly four hex digits for one UTF-16 code unit (a surrogate too, as in C#), and `\U0001F600`,
        // exactly eight for a code point.
        if (c is 'u' or 'U')
        {
            int length = c == 'u' ? 4 : 8;
            int digitsStart = _position + 1;
            int index = digitsStart;
            while (index < _end && index - digitsStart < length && char.IsAsciiHexDigit(_source[index]))
                index++;
            if (index - digitsStart == length)
            {
                long unit = long.Parse(_source.ToString(TextSpan.FromBounds(digitsStart, index)), NumberStyles.HexNumber);
                _position = index;
                if (c == 'u')
                {
                    builder.Append((char)unit);
                    return;
                }
                if (unit <= 0x10FFFF && unit is < 0xD800 or > 0xDFFF)
                {
                    builder.Append(char.ConvertFromUtf32((int)unit));
                    return;
                }
                var span = TextSpan.FromBounds(start, _position);
                _diagnostics.ReportInvalidEscapeSequence(span, _source.ToString(span));
                return;
            }
        }

        if (IsAtEnd || c is '\n' or '\r')
        {
            _diagnostics.ReportInvalidEscapeSequence(new TextSpan(start, 1), "\\");
            return;
        }

        _position++;
        var badSpan = TextSpan.FromBounds(start, _position);
        _diagnostics.ReportInvalidEscapeSequence(badSpan, _source.ToString(badSpan));
    }

    private Token ScanChar()
    {
        int start = _position;
        _position++;

        var builder = new StringBuilder();
        if (IsAtEnd || Current is '\n' or '\r' or '\'')
        {
            if (Current == '\'')
                _position++;
            return BadCharLiteral(start, report: true);
        }

        int errorsBefore = _diagnostics.Count;
        if (Current == '\\')
        {
            ScanEscape(builder);
        }
        else
        {
            builder.Append(Current);
            _position++;
            if (char.IsHighSurrogate(builder[0]) && char.IsLowSurrogate(Current))
            {
                builder.Append(Current);
                _position++;
            }
        }

        if (Current != '\'')
        {
            // `'ab'`: skip to the closing quote on this line so the stray quote doesn't start another literal.
            int index = _position;
            while (index < _end && _source[index] is not ('\'' or '\n' or '\r'))
                index++;
            if (index < _end && _source[index] == '\'')
                _position = index + 1;
            return BadCharLiteral(start, report: true);
        }

        _position++;
        bool escapeFailed = _diagnostics.Count != errorsBefore;
        if (builder.Length != 1)
            return BadCharLiteral(start, report: !escapeFailed);

        var span = TextSpan.FromBounds(start, _position);
        return new Token(TokenKind.CharLiteral, span, _source.ToString(span), builder[0]);
    }

    private Token BadCharLiteral(int start, bool report)
    {
        var span = TextSpan.FromBounds(start, _position);
        if (report)
            _diagnostics.ReportInvalidCharacterLiteral(span);
        return new Token(TokenKind.CharLiteral, span, _source.ToString(span), '\0');
    }
}
