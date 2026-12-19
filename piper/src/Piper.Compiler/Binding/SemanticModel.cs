using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

/// <summary>A match that isn't exhaustive, with the patterns of the arms that would make it so (see <see cref="Exhaustiveness.MissingArms"/>).</summary>
public sealed record IncompleteMatch(SourceText File, MatchExpressionSyntax Syntax, IReadOnlyList<string> MissingArms);

/// <summary>A name in the source that declares or refers to <paramref name="Symbol"/> (a definition, never an instantiation).</summary>
public sealed record SymbolOccurrence(SourceText File, TextSpan Span, Symbol Symbol, bool IsDeclaration);

/// <summary>An expression's type, and the scope it was bound in (what names were visible there).</summary>
public sealed record ExpressionInfo(SourceText File, TextSpan Span, TypeSymbol Type, Scope Scope);

/// <summary>
/// What the <c>requires</c> analysis knew where a variable is used: its facts (<c>amount &gt; 0m</c>), none of them from
/// its type alone; empty when nothing; or, with <paramref name="Reached"/> false, that no path gets there.
/// </summary>
public sealed record KnownAt(SourceText File, TextSpan Span, bool Reached, IReadOnlyList<string> Facts);

/// <summary>
/// A call or construction of <paramref name="Symbol"/> with <c>requires</c>, and each condition with what's known of
/// it there: <c>requires value &gt; 0m: always holds here</c>.
/// </summary>
public sealed record ContractsAt(SourceText File, TextSpan Span, Symbol Symbol, IReadOnlyList<string> Conditions);

/// <summary>
/// What the binder learned about the source, for editor tooling: which symbol each name means, where symbols are declared,
/// and each expression's type and scope. Filled only when <see cref="Compilation.Analyze"/> asks for it.
/// </summary>
public sealed class SemanticModel
{
    private readonly List<SymbolOccurrence> _occurrences = [];
    private readonly List<ExpressionInfo> _expressions = [];
    private readonly List<IncompleteMatch> _incompleteMatches = [];

    public IReadOnlyList<SymbolOccurrence> Occurrences => _occurrences;

    public IReadOnlyList<ExpressionInfo> Expressions => _expressions;

    public IReadOnlyList<IncompleteMatch> IncompleteMatches => _incompleteMatches;

    internal void AddIncompleteMatch(IncompleteMatch match) => _incompleteMatches.Add(match);

    private readonly List<PluginWordUse> _keywords = [];

    /// <summary>
    /// The plugins' keywords in the source (<c>services</c>, <c>endpoints</c>), and the words special to their
    /// constructs (<c>singleton</c>), which the grammar can't know.
    /// </summary>
    public IReadOnlyList<PluginWordUse> PluginKeywords => _keywords;

    internal void AddPluginKeyword(PluginWordUse use) => _keywords.Add(use);

    internal void AddOccurrence(SourceText file, TextSpan span, Symbol symbol, bool isDeclaration)
    {
        if (span.Length == 0)
            return;
        // A reference to `Box<int>` is to `Box`.
        if (symbol is TypeSymbol type && type.OriginalDefinition != type)
            symbol = type.OriginalDefinition;
        _occurrences.Add(new SymbolOccurrence(file, span, symbol, isDeclaration));
    }

    internal void AddExpression(SourceText file, TextSpan span, TypeSymbol type, Scope scope) =>
        _expressions.Add(new ExpressionInfo(file, span, type, scope));

    private readonly Dictionary<(SourceText File, TextSpan Span), KnownAt> _known = [];
    private readonly List<ContractsAt> _contracts = [];

    /// <summary>Keeps what's known at a use; a use some path reaches keeps that over a visit that found it unreachable.</summary>
    internal void AddKnown(KnownAt known)
    {
        if (_known.TryGetValue((known.File, known.Span), out var existing) && existing.Reached && !known.Reached)
            return;
        _known[(known.File, known.Span)] = known;
    }

    internal void AddContracts(ContractsAt contracts) => _contracts.Add(contracts);

    /// <summary>What was known of the variable used at <paramref name="span"/>, if the analysis went there.</summary>
    public KnownAt? KnownAt(SourceText file, TextSpan span) => _known.GetValueOrDefault((file, span));

    /// <summary>The innermost checked call of <paramref name="symbol"/> around <paramref name="span"/>, its name.</summary>
    public ContractsAt? ContractsAt(SourceText file, TextSpan span, Symbol symbol) =>
        _contracts.Where(c => c.File == file && c.Symbol == symbol && c.Span.Start <= span.Start && span.End <= c.Span.End)
            .OrderBy(c => c.Span.Length)
            .FirstOrDefault();

    /// <summary>The name at <paramref name="position"/>, including just after its last character.</summary>
    public SymbolOccurrence? OccurrenceAt(SourceText file, int position) =>
        _occurrences.Where(o => o.File == file && o.Span.Start <= position && position <= o.Span.End)
            .OrderBy(o => o.Span.Length)
            .FirstOrDefault();

    public SymbolOccurrence? DeclarationOf(Symbol symbol) =>
        _occurrences.FirstOrDefault(o => o.IsDeclaration && o.Symbol == symbol);

    public IEnumerable<SymbolOccurrence> ReferencesTo(Symbol symbol) =>
        _occurrences.Where(o => o.Symbol == symbol).DistinctBy(o => (o.File, o.Span));

    /// <summary>The innermost expression containing <paramref name="position"/>.</summary>
    public ExpressionInfo? ExpressionAt(SourceText file, int position) =>
        _expressions.Where(e => e.File == file && e.Span.Start <= position && position <= e.Span.End)
            .OrderBy(e => e.Span.Length)
            .FirstOrDefault();

    /// <summary>The smallest expression ending at <paramref name="position"/>: the receiver in <c>point.|</c>.</summary>
    public ExpressionInfo? ExpressionEndingAt(SourceText file, int position) =>
        _expressions.Where(e => e.File == file && e.Span.End == position && e.Span.Length > 0)
            .OrderBy(e => e.Span.Length)
            .FirstOrDefault();

    /// <summary>
    /// The scope at <paramref name="position"/>: that of the innermost expression around it, or failing that the nearest
    /// one before it in the file (so a blank line in a block sees the block's locals).
    /// </summary>
    public Scope? ScopeAt(SourceText file, int position) =>
        ExpressionAt(file, position)?.Scope ??
        _expressions.Where(e => e.File == file && e.Span.End <= position)
            .OrderByDescending(e => e.Span.End)
            .ThenBy(e => e.Span.Length)
            .FirstOrDefault()?.Scope;
}
