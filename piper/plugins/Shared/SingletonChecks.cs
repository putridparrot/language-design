using Piper.Binding;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Plugins.Shared;

/// <summary>
/// A <c>singleton</c> registration (in <c>services</c>, a <c>server</c> or a <c>host</c>) whose class isn't shareable:
/// one instance, used by every request and worker at once, holding a <c>mut</c> field or a <c>List</c> they could
/// change together, the classic ASP.NET bug. A field used only inside a <c>lock</c> is fine, as is a class marked
/// <c>[Shareable]</c>. A warning, as the data-race check's are: the compiler can't see everything (a value only one
/// thread touches in practice). Asks the compiler's model, <see cref="Sharing"/>.
/// </summary>
internal static class SingletonChecks
{
    /// <summary>The <c>singleton</c> registrations <paramref name="expansion"/> wrote, in <paramref name="function"/>, its function.</summary>
    public static void Check(PluginAnalysis analysis, PluginExpansion expansion, BoundFunction function)
    {
        var words = expansion.Words.OrderBy(w => w.Span.Start).ToList();
        foreach (var call in BoundTreeWalker.DescendantsAndSelf(function.Body).OfType<BoundClrInvocationExpression>())
        {
            // A registration's statement ends where it does, after its `singleton`: what `config` or `bus` registers
            // ends after a word of its own, and what a function it calls registers isn't in this file's words.
            if (call.Member.Name != "AddSingleton" || call.TypeArguments.IsEmpty || call.SourceSpan is not { } span ||
                words.LastOrDefault(w => w.Span.Start < span.End) is not { Text: "singleton" } word || word.Span.Start < span.Start)
                continue;
            var implementation = call.TypeArguments.Length > 1 ? call.TypeArguments[^1]
                : call.Arguments.SelectMany(BoundTreeWalker.DescendantsAndSelf).OfType<BoundLambdaExpression>().FirstOrDefault() is { } factory ? factory.BodyType
                : call.TypeArguments[0];
            if (Problem(implementation) is { } problem)
                analysis.ReportWarning(expansion.File, TextSpan.FromBounds(word.Span.Start, span.End),
                    $"{implementation} is a singleton, one instance used by every request and worker at once, but {problem}. " +
                    "Use it only inside a 'lock', or keep it in a concurrent collection (ConcurrentDictionary), or make the " +
                    "service scoped (one per request); if it's safe by means the compiler can't see (Interlocked), mark the class [Shareable].");
        }
    }

    /// <summary>What isn't shareable in an instance of <paramref name="type"/>, worded to follow "but"; null if it all is.</summary>
    private static string? Problem(TypeSymbol type)
    {
        if (type.OriginalDefinition is not ClassSymbol @class)
            return Sharing.Check(type, SharingLevel.Shareable) is { } part ? $"it holds a {part}" : null;
        foreach (var (name, fieldType, isMutable, _, _) in Sharing.State(@class).Where(f => !f.IsGuarded && !f.IsVouchedFor))
        {
            if (isMutable)
                return $"its '{name}' is mut, which two of them could change at once, losing an update";
            if (Sharing.Check(fieldType, SharingLevel.Shareable) is { } part)
                return $"its '{name}' holds a {part}, which two of them could change at once";
        }
        return null;
    }
}
