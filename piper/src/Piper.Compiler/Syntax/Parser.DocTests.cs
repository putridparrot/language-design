using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Piper.Text;

namespace Piper.Syntax;

/// <summary>
/// Doc tests: an example in a <c>///</c> comment, in a fence (<c>```</c> or <c>```piper</c>), is a test, so the
/// documentation can't drift from the code. Every build checks it, and <c>piper test</c> runs it:
/// <code>
/// /// Adds two numbers.
/// ///
/// /// ```
/// /// Add(2, 3) // => 5
/// /// AssertEqual(0, Add(-1, 1));
/// /// ```
/// fn Add(a: int, b: int) => int = a + b;
/// </code>
/// A line ending in <c>// => value</c> is <c>AssertEqual(value, line)</c>, its expected result shown as a reader would
/// look for it. A fence naming another language (<c>```text</c>, <c>```json</c>) is left alone.
/// <para>
/// The example is parsed where it's written: the file with everything but the example's code blanked out, so each
/// token keeps its place, and an error in an example points at its line in the comment.
/// </para>
/// </summary>
public sealed partial class Parser
{
    private const string ExpectedMarker = "// =>";

    private sealed record DocExample(int Open, int Close, List<(int Start, int End)> Lines);

    private ImmutableArray<DeclarationSyntax> DocTests()
    {
        var examples = FindDocExamples();
        if (examples.Count == 0)
            return [];

        return [.. examples.Select(example => DocTest(example, DocumentedName(example.Close) ?? "documentation"))];
    }

    /// <summary>The fenced Piper examples in the file's <c>///</c> comments.</summary>
    private List<DocExample> FindDocExamples()
    {
        var examples = new List<DocExample>();
        var text = _source.Text;
        DocExample? open = null;
        for (int lineStart = 0; lineStart < text.Length;)
        {
            int lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0)
                lineEnd = text.Length;
            int contentEnd = lineEnd > lineStart && text[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;

            int slashes = lineStart;
            while (slashes < contentEnd && text[slashes] is ' ' or '\t')
                slashes++;
            bool isDoc = string.CompareOrdinal(text, slashes, "///", 0, 3) == 0 &&
                         (slashes + 3 >= contentEnd || text[slashes + 3] != '/') && !InsideToken(slashes);
            if (!isDoc)
            {
                open = null; // a fence left open at the end of its comment is just text
            }
            else
            {
                int content = slashes + 3 < contentEnd && text[slashes + 3] == ' ' ? slashes + 4 : Math.Min(slashes + 3, contentEnd);
                var line = text[content..contentEnd];
                var trimmed = line.Trim();
                if (open is null && trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    var language = trimmed[3..].Trim();
                    if (language is "" or "piper")
                        open = new DocExample(content + line.IndexOf('`'), -1, []);
                }
                else if (open is not null && trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    examples.Add(open with { Close = content + line.IndexOf('`') });
                    open = null;
                }
                else if (open is not null)
                {
                    open.Lines.Add((content, contentEnd));
                }
            }
            lineStart = lineEnd + 1;
        }
        return examples;
    }

    /// <summary>Whether <paramref name="position"/> is inside a token (a multi-line string), so `///` there isn't a comment.</summary>
    private bool InsideToken(int position)
    {
        int low = 0, high = _tokens.Length - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            var span = _tokens[middle].Span;
            if (position < span.Start)
                high = middle - 1;
            else if (position >= span.End)
                low = middle + 1;
            else
                return true;
        }
        return false;
    }

    /// <summary>The name of what the comment documents: the first declared name after it (<c>Add</c> in <c>fn Add(…)</c>).</summary>
    private string? DocumentedName(int after)
    {
        int index = _tokens.Length;
        for (int i = 0; i < _tokens.Length; i++)
        {
            if (_tokens[i].Span.Start > after)
            {
                index = i;
                break;
            }
        }
        for (int i = index + 1; i < Math.Min(index + 40, _tokens.Length); i++)
        {
            var previous = _tokens[i - 1];
            if (_tokens[i].Kind == TokenKind.Identifier &&
                (previous.Kind is TokenKind.FnKeyword or TokenKind.RecordKeyword or TokenKind.EnumKeyword or TokenKind.TraitKeyword or TokenKind.ExtendKeyword ||
                 previous is { Kind: TokenKind.Identifier, Text: "class" or "newtype" or "type" or "const" }))
            {
                return _tokens[i].Text;
            }
        }
        return null;
    }

    private TestDeclarationSyntax DocTest(DocExample example, string subject)
    {
        var text = _source.Text;
        var masked = new char[text.Length];
        for (int i = 0; i < text.Length; i++)
            masked[i] = text[i] is '\n' or '\r' ? text[i] : ' ';
        masked[example.Open] = '{';
        masked[example.Close] = '}';

        // `Add(2, 3) // => 5`: the expression is kept, ended with a `;` where the marker was, and the expected value
        // parsed on its own.
        var expectations = new List<(int ExpressionStart, int ExpectedStart, int ExpectedEnd)>();
        bool awaits = false;
        foreach (var (start, end) in example.Lines)
        {
            var line = text[start..end];
            int marker = line.IndexOf(ExpectedMarker, StringComparison.Ordinal);
            int codeEnd = marker < 0 ? end : start + marker;
            for (int i = start; i < codeEnd; i++)
                masked[i] = text[i];
            awaits |= AwaitWord().IsMatch(text[start..codeEnd]);
            if (marker >= 0)
            {
                int expressionStart = start;
                while (expressionStart < codeEnd && char.IsWhiteSpace(text[expressionStart]))
                    expressionStart++;
                masked[codeEnd] = ';';
                expectations.Add((expressionStart, codeEnd + ExpectedMarker.Length, end));
            }
        }

        var source = new SourceText(new string(masked), _source.FileName);
        var parser = new Parser(source, _diagnostics, Lexer.Tokenize(source, _diagnostics))
        {
            _plugins = _plugins,
            _inAsync = awaits,
            _asyncContext = awaits ? Plugins.AsyncContext.Async : Plugins.AsyncContext.Sync,
        };
        var body = parser.ParseBlock();

        if (expectations.Count > 0)
        {
            var statements = body.Statements.Select(statement =>
            {
                if (statement is not ExpressionStatementSyntax { Expression: var actual } ||
                    expectations.FirstOrDefault(e => e.ExpressionStart == actual.Span.Start) is not { ExpectedEnd: > 0 } expectation)
                    return statement;
                var expected = ParseExpectedValue(expectation.ExpectedStart, expectation.ExpectedEnd);
                var assert = new Token(TokenKind.Identifier, new TextSpan(actual.Span.Start, 0), "AssertEqual") { IsGenerated = true };
                var call = new CallExpressionSyntax(actual.Span, new NameExpressionSyntax(assert.Span, assert) { IsGenerated = true }, [expected, actual])
                {
                    IsGenerated = true,
                };
                return new ExpressionStatementSyntax(statement.Span, call) { IsGenerated = true };
            });
            body = body with { Statements = [.. statements] };
        }

        var fence = new TextSpan(example.Open, 3);
        var testName = $"{subject} example ({Path.GetFileName(_source.FileName)}:{_source.GetLineColumn(example.Open).Line})";
        var name = new Token(TokenKind.StringLiteral, fence, $"\"{testName}\"", testName) { IsGenerated = true };
        var span = TextSpan.FromBounds(example.Open, example.Close + 3);
        var function = new FunctionDeclarationSyntax(
            span, new Token(TokenKind.Identifier, fence, $"PiperTest_{example.Open}") { IsGenerated = true }, [], null, [], null, body, null)
        {
            Async = awaits ? new Token(TokenKind.Identifier, fence, "async") { IsGenerated = true } : null,
        };
        return new TestDeclarationSyntax(span, name, testName, function);
    }

    /// <summary>The value after <c>// =&gt;</c>, parsed where it's written.</summary>
    private ExpressionSyntax ParseExpectedValue(int start, int end)
    {
        var text = _source.Text;
        var masked = new char[text.Length];
        for (int i = 0; i < text.Length; i++)
            masked[i] = i >= start && i < end ? text[i] : text[i] is '\n' or '\r' ? text[i] : ' ';
        var source = new SourceText(new string(masked), _source.FileName);
        return ParseExpression(source, _diagnostics);
    }

    [GeneratedRegex(@"\bawait\b")]
    private static partial Regex AwaitWord();
}
