using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Piper.Runtime;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// Regex literals: <c>re"\d+"</c> is a <see cref="Regex"/> (<c>PiperRegex.Get</c>, which keeps each one it makes), and
/// as a pattern <c>re"(?&lt;year&gt;\d{4})"(year)</c> matches a string, binding the named groups' text. A pattern that
/// .NET can't parse is an error here rather than an exception when the program runs.
/// </summary>
public sealed partial class Binder
{
    private static readonly ClrTypeSymbol RegexType = ClrTypeSymbol.For(typeof(Regex));

    /// <summary>How deep the pattern being bound is: 1 for a match arm's, an `is` test's or a `let … else`'s own.</summary>
    private int _patternDepth;

    private BoundExpression BindRegex(RegexExpressionSyntax syntax)
    {
        ParseRegex(syntax.Literal);
        return new BoundClrInvocationExpression(
            null, ClrTypeSymbol.For(typeof(PiperRegex)), typeof(PiperRegex).GetMethod(nameof(PiperRegex.Get))!,
            [new BoundLiteralExpression(syntax.Pattern, TypeSymbol.String)], RegexType);
    }

    private BoundPattern BindRegexPattern(RegexPatternSyntax syntax, TypeSymbol expected)
    {
        if (_patternDepth != 1)
        {
            _diagnostics.ReportRegexPattern(syntax.Span,
                "A regex pattern must be the whole pattern, as it is in 'if s is re\"…\"(x)' or a match arm; it can't be part of another.");
            return new BoundWildcardPattern(expected);
        }
        if (expected != TypeSymbol.String)
        {
            if (expected != TypeSymbol.Error)
                _diagnostics.ReportRegexPattern(syntax.Span, $"A regex pattern matches a 'string', not a '{expected}'.");
            return new BoundWildcardPattern(expected);
        }
        if (ParseRegex(syntax.Literal) is not { } regex)
            return new BoundWildcardPattern(expected);
        if (syntax.Captures.Length > PiperRegex.MaxCaptures)
        {
            _diagnostics.ReportRegexPattern(syntax.Captures[PiperRegex.MaxCaptures].Span,
                $"A regex pattern binds at most {PiperRegex.MaxCaptures} groups; match with the regex's own Match for more.");
            return new BoundWildcardPattern(expected);
        }

        var groups = regex.GetGroupNames().Where(n => !int.TryParse(n, out _)).ToHashSet();
        var captures = ImmutableArray.CreateBuilder<(string Group, VariableSymbol Variable)>();
        foreach (var name in syntax.Captures)
        {
            if (name.IsMissing)
                continue;
            if (!groups.Contains(name.Text))
            {
                var known = groups.Count == 0 ? "it has none" : $"it has {string.Join(", ", groups.Order().Select(g => $"'{g}'"))}";
                _diagnostics.ReportRegexPattern(name.Span,
                    $"The regex has no group named '{name.Text}' ({known}); name one with (?<{name.Text}>…).");
                continue;
            }
            var variable = Declared(new VariableSymbol(name.Text, TypeSymbol.String, isMutable: false, VariableKind.PatternVariable), name);
            if (!_scope.TryDeclare(variable))
            {
                _diagnostics.ReportDuplicateDeclaration(name.Span, name.Text);
                continue;
            }
            captures.Add((name.Text, variable));
        }
        return new BoundRegexPattern(syntax.Pattern, captures.ToImmutable(), expected);
    }

    /// <summary>The literal's regex, or null after reporting where .NET found it wrong.</summary>
    private Regex? ParseRegex(Token literal)
    {
        var pattern = literal.Value as string ?? "";
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant);
        }
        catch (RegexParseException e)
        {
            // "Invalid pattern '(' at offset 1. Not enough )'s." → "Not enough )'s."; the span shows where.
            var message = e.Message;
            int at = message.IndexOf(" at offset ", StringComparison.Ordinal);
            int detail = at < 0 ? -1 : message.IndexOf(". ", at, StringComparison.Ordinal);
            if (detail >= 0)
                message = message[(detail + 2)..];
            // The pattern is raw, so its offsets are the source's, after `re"`.
            int start = Math.Clamp(literal.Span.Start + 3 + e.Offset - 1, literal.Span.Start, Math.Max(literal.Span.Start, literal.Span.End - 1));
            _diagnostics.ReportInvalidRegex(e.Offset > 0 ? new TextSpan(start, 1) : literal.Span, message);
            return null;
        }
        catch (ArgumentException e)
        {
            _diagnostics.ReportInvalidRegex(literal.Span, e.Message);
            return null;
        }
    }
}
