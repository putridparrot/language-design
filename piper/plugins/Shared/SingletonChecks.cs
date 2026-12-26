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
        var injected = Injected(analysis.Program);
        foreach (var call in BoundTreeWalker.DescendantsAndSelf(function.Body).OfType<BoundClrInvocationExpression>())
        {
            // A registration's statement ends where it does, after its `singleton`: what `config` or `bus` registers
            // ends after a word of its own, and what a function it calls registers isn't in this file's words.
            if (call.Member.Name is not ("AddSingleton" or "AddKeyedSingleton") || call.SourceSpan is not { } span ||
                RegistrationClauses.LifetimeBefore(span.End, words) is not { Text: "singleton" } word || word.Span.Start < span.Start)
                continue;
            var open = ServiceChecks.OpenOf(call);
            if (call.TypeArguments.IsEmpty && open is null)
                continue;
            var implementation = open is var (_, generic) ? (generic as GenericTypeDefinition)?.SelfType ?? generic
                : call.TypeArguments.Length > 1 ? call.TypeArguments[^1]
                : call.Arguments.SelectMany(BoundTreeWalker.DescendantsAndSelf).OfType<BoundLambdaExpression>().FirstOrDefault() is { } factory ? factory.BodyType
                : call.TypeArguments[0];
            if (Problem(implementation, injected) is { } problem)
                analysis.ReportWarning(expansion.File, TextSpan.FromBounds(word.Span.Start, span.End),
                    $"{implementation} is a singleton, one instance used by every request and worker at once, but {problem}. " +
                    "Use it only inside a 'lock', or keep it in a concurrent collection (ConcurrentDictionary), or make the " +
                    "service scoped (one per request); if it's safe by means the compiler can't see (Interlocked), mark the class [Shareable].");
        }
    }

    /// <summary>
    /// Each <c>IEnumerable&lt;Handler&gt;</c> a class DI makes takes, of handlers that can be shared: .NET gives it one nothing changes,
    /// so it can be too, though not every <c>IEnumerable</c> can.
    /// </summary>
    private static HashSet<TypeSymbol> Injected(BoundProgram program) =>
        [.. ServiceChecks.RegisteredBy(program).Made.SelectMany(m => m.Takes).Select(s => s.Type).Distinct()
            .Where(t => t is ClrTypeSymbol { Type: var definition } && definition == typeof(IEnumerable<>) &&
                        t.TypeArguments.All(item => Sharing.Is(item, SharingLevel.Shareable)))];

    /// <summary>What isn't shareable in an instance of <paramref name="type"/>, worded to follow "but"; null if it all is.</summary>
    private static string? Problem(TypeSymbol type, HashSet<TypeSymbol> injected)
    {
        if (type.OriginalDefinition is not ClassSymbol @class)
            return Sharing.Check(type, SharingLevel.Shareable, injected) is { } part ? $"it holds a {part}" : null;
        foreach (var (name, fieldType, isMutable, _, _) in Sharing.State(@class).Where(f => !f.IsGuarded && !f.IsVouchedFor))
        {
            if (isMutable)
                return $"its '{name}' is mut, which two of them could change at once, losing an update";
            if (Sharing.Check(fieldType, SharingLevel.Shareable, injected) is { } part)
                return $"its '{name}' holds a {part}, which two of them could change at once";
        }
        return null;
    }
}
