using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Piper.Text;

namespace Piper;

/// <summary>An attribute of the program's in the generated C#, <c>global::System.ObsoleteAttribute("Use area")</c>, and where it's written.</summary>
public sealed record GeneratedAttribute(string CSharp, SourceText Source, TextSpan Span);

/// <summary>
/// C# has rules for some attributes that .NET doesn't describe (a <c>[ModuleInitializer]</c> takes no parameters), and that
/// Piper has no check of its own for. Breaking one is the program's mistake, not a bug in Piper, so C#'s explanation is given at
/// the attribute.
/// </summary>
internal sealed partial class AttributeErrors
{
    private readonly Dictionary<AttributeSyntax, GeneratedAttribute> _written = [];

    /// <param name="files">The generated files, each with the C# tree it became.</param>
    public AttributeErrors(IEnumerable<(GeneratedFile File, SyntaxTree Tree)> files)
    {
        foreach (var (file, tree) in files.Where(f => !f.File.Attributes.IsEmpty))
        {
            var found = tree.GetRoot().DescendantNodes().OfType<AttributeSyntax>().ToLookup(a => a.ToString());
            // Those written alike are in the same order in both; if they don't pair up, none is said to be where it may not be.
            foreach (var alike in file.Attributes.GroupBy(a => a.CSharp))
            {
                var (written, inTree) = (alike.ToList(), found[alike.Key].ToList());
                bool isOne = written.Select(a => (a.Source, a.Span)).Distinct().Count() == 1;
                for (int i = 0; i < inTree.Count && (isOne || written.Count == inTree.Count); i++)
                    _written[inTree[i]] = written[isOne ? 0 : i];
            }
        }
    }

    /// <summary>What to report for C#'s errors: those about an attribute as errors in the program, and others as <paramref name="otherwise"/> says.</summary>
    public IEnumerable<string> Report(IEnumerable<Diagnostic> errors, Func<Diagnostic, string> otherwise)
    {
        var all = errors.Select(e => (Error: e, Attribute: About(e))).ToList();
        var reported = all.Select(e => e.Attribute).OfType<AttributeSyntax>().ToHashSet();
        var said = new HashSet<AttributeSyntax>();
        foreach (var (error, attribute) in all)
        {
            if (attribute is null)
            {
                // `[DefaultParameterValue(1)] a: int = 2` is wrong at its default too, which follows from the attribute.
                var parameter = NodeAt(error)?.AncestorsAndSelf().OfType<ParameterSyntax>().FirstOrDefault();
                if (parameter is null || !parameter.AttributeLists.SelectMany(l => l.Attributes).Any(reported.Contains))
                    yield return otherwise(error);
            }
            else if (said.Add(attribute))
            {
                var source = _written[attribute];
                var message = error.GetMessage(CultureInfo.InvariantCulture).Replace("global::", "").TrimEnd('.');
                yield return new Diagnostics.Diagnostic("PIP0524", Diagnostics.DiagnosticSeverity.Error, source.Span,
                    $"C# doesn't allow '{ShortName(attribute)}' as it's used here: {message} ({error.Id}).") { Source = source.Source }.Format();
            }
        }
    }

    /// <summary>The attribute of the program's that an error is about: the one it's in, or one that it names or follows from.</summary>
    private AttributeSyntax? About(Diagnostic error)
    {
        if (_written.Count == 0 || NodeAt(error) is not { } node)
            return null;
        if (node.AncestorsAndSelf().OfType<AttributeSyntax>().FirstOrDefault() is { } attribute)
            return _written.ContainsKey(attribute) ? attribute : null;

        var message = error.GetMessage(CultureInfo.InvariantCulture);
        // On what it's in: "Cannot use 'string' as a parameter type on a method attributed with 'UnmanagedCallersOnly'."
        var around = node.AncestorsAndSelf().SelectMany(AttributesOf).Where(_written.ContainsKey);
        if (around.FirstOrDefault(a => IsNamed(a, message) || (error.Id == "CS0656" && ShortName(a) == "AsyncMethodBuilder")) is { } own)
            return own;
        // On what it uses: "'F(int)' is attributed with 'UnmanagedCallersOnly' and cannot be called directly."
        return _written.Keys.FirstOrDefault(a => message.Contains($"attributed with '{ShortName(a)}'", StringComparison.Ordinal));
    }

    private static bool IsNamed(AttributeSyntax attribute, string message) =>
        message.Contains("attribute", StringComparison.OrdinalIgnoreCase) && Words().Matches(message).Any(m => m.Value == ShortName(attribute));

    private static SyntaxNode? NodeAt(Diagnostic error) =>
        error.Location.SourceTree?.GetRoot().FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true);

    private static IEnumerable<AttributeSyntax> AttributesOf(SyntaxNode node) => (node switch
    {
        MemberDeclarationSyntax member => member.AttributeLists,
        LocalFunctionStatementSyntax local => local.AttributeLists,
        ParameterSyntax parameter => parameter.AttributeLists,
        _ => default,
    }).SelectMany(l => l.Attributes);

    /// <summary>`ModuleInitializer`, for a `global::System.Runtime.CompilerServices.ModuleInitializerAttribute`.</summary>
    private static string ShortName(AttributeSyntax attribute)
    {
        var name = attribute.Name.ToString().Split('.', ':')[^1];
        return name.EndsWith("Attribute", StringComparison.Ordinal) && name != "Attribute" ? name[..^"Attribute".Length] : name;
    }

    [GeneratedRegex(@"\w+")]
    private static partial Regex Words();
}
