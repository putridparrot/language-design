using System.Reflection;
using Piper.Binding;
using Piper.Plugins;
using Piper.Plugins.Shared;
using Piper.Text;
using static Piper.Plugins.Shared.ServiceChecks;

namespace Piper.Plugins.Services;

/// <summary>
/// What's missing where a program builds its own provider,
/// <c>AppServices(ServiceCollection()).BuildServiceProvider()</c>. The function making the collection has all that's
/// registered in sight: the blocks and functions it's passed to, and .NET's <c>Add…</c> methods. DI makes a service only
/// when it's asked for, so:
/// <list type="bullet">
/// <item>one the same function asks for (<c>provider.GetRequiredService&lt;Reminder&gt;()</c>) that can't be made is an error;</item>
/// <item>any other class that couldn't be made is a warning at <c>BuildServiceProvider</c>, as it matters only if it's asked for
/// elsewhere. Not in a <c>test</c>, which may build part of a program's services for the one it tests.</item>
/// </list>
/// </summary>
internal static class ProviderChecks
{
    public static void Check(PluginAnalysis analysis)
    {
        var program = analysis.Program;
        foreach (var function in program.Functions.Concat(program.Methods))
            Check(analysis, function, isTest: false);
        foreach (var test in program.Tests)
            Check(analysis, test.Function, isTest: true);
    }

    private static void Check(PluginAnalysis analysis, BoundFunction function, bool isTest)
    {
        if (function.Symbol.DeclaringFile is not { } file)
            return;
        var nodes = BoundTreeWalker.DescendantsAndSelf(function.Body).ToList();
        var builds = nodes.OfType<BoundClrInvocationExpression>().Where(IsBuild).ToList();
        if (builds.Count == 0)
            return;

        var values = new Dictionary<VariableSymbol, BoundExpression>();
        foreach (var node in nodes)
        {
            if (node is BoundVariableDeclaration { Variable: { IsMutable: false } variable, Initializer: { } value })
                values[variable] = value;
            else if (node is BoundUsingStatement { Variable: { } used } statement)
                values[used] = statement.Resource;
        }
        // Each collection made here has a provider's services: what's registered in one isn't in another. One the function is given
        // may have more in it already, so its provider isn't checked.
        var collections = builds.GroupBy(b => MadeHere(CollectionOf(b), values), ReferenceEqualityComparer.Instance).ToList();
        foreach (var group in collections)
        {
            if (group.Key is BoundExpression collection)
                Check(analysis, function, file, nodes, values, collection, [.. group], isOnlyCollection: collections.Count == 1, isTest);
        }
    }

    /// <summary>Checks the providers built from one collection.</summary>
    private static void Check(PluginAnalysis analysis, BoundFunction function, SourceText file, List<BoundNode> nodes, Dictionary<VariableSymbol, BoundExpression> values,
        BoundExpression collection, List<BoundClrInvocationExpression> builds, bool isOnlyCollection, bool isTest)
    {
        // A call given a collection that can't be followed to where it's made could be for any.
        bool mayBeAnothers = false;
        bool Includes(BoundNode node)
        {
            var given = CollectionsGiven(node).ToList();
            if (given.Count == 0)
                return node is not BoundCallExpression;
            var made = given.Select(g => MadeHere(g, values)).ToList();
            if (made.Any(m => ReferenceEquals(m, collection)))
                return true;
            if (!made.Contains(null))
                return false;
            mayBeAnothers = true;
            return true;
        }
        var registered = RegisteredBy(analysis.Program, function, Includes);
        // With several providers of one collection, what's registered with `many` may be after the one asked.
        bool isKnown = builds.Count == 1 && (isOnlyCollection || !mayBeAnothers);
        var reported = new HashSet<Made>();
        bool IsOneOfMany(Service service)
        {
            Need(registered, [service]);
            return isKnown && registered.Many.Contains(service);
        }
        foreach (var asked in nodes.OfType<BoundClrInvocationExpression>().Where(IsAsk))
        {
            if (!IsFrom(asked.Receiver ?? asked.Arguments.FirstOrDefault(), builds, values) || asked.SourceSpan is not { } span)
                continue;
            if (RegisteredAs(asked) is not { } service)
                continue;
            // `GetServices<Handler>()` asks for them all, as an IEnumerable<Handler> is.
            if (asked.Member.Name is "GetServices" or "GetKeyedServices")
                service = service with { Type = ClrTypeSymbol.For(typeof(IEnumerable<>)).Construct([service.Type]) };
            else if (IsOneOfMany(service))
            {
                Report(analysis, registered, file, span, $"{service.Text} is registered with 'many', so there can be several: ask for them all, with GetServices<{service.Text}>().");
                continue;
            }
            Need(registered, [service]);
            if (MissingFor(service, registered) is not { } path)
                continue;
            reported.UnionWith(path.Select(s => s.Made).OfType<Made>());
            Report(analysis, registered, file, span, path.Count == 1
                ? OtherKeys(service, registered, key => $"GetRequiredKeyedService<{service.Type.Name}>({key})") ??
                  $"Nothing registers {path[0].Service.Text}, so asking for it throws. Add 'singleton {path[0].Service.Text};' (or scoped, or transient) to a services block this uses."
                : $"{path[0].Service.Text} can't be made, so asking for it throws: {string.Join(" → ", path.Select(s => s.Text))}, which nothing registers.{Keys(path[^1].Service, registered)}");
        }

        // Where a registration may be out of sight, that one is missing and that it's asked for are both guesses.
        if (isTest || registered.MayBeHidden || builds.FirstOrDefault(b => b.SourceSpan is not null)?.SourceSpan is not { } at)
            return;
        // Only the class that takes what's missing, not each that needs it in turn.
        foreach (var (made, missing) in Lacking(registered).Where(l => !reported.Contains(l.Made)))
            analysis.ReportWarning(file, at, $"{made.Service.Text} can't be made by this provider, and throws if it's asked for: {made.Text} → {missing.Text}, which nothing registers.{Keys(missing, registered)}");
        foreach (var (made, message) in NeverMade(analysis, registered))
            analysis.ReportWarning(file, at, $"{made.Service.Text} can't be made by this provider, and throws if it's asked for: {message}");
    }

    private static string Keys(Service missing, Registrations registered) => OtherKeys(missing, registered) is { } keys ? " " + keys : "";

    private static bool IsBuild(BoundClrInvocationExpression call) =>
        call.Member is { Name: "BuildServiceProvider", DeclaringType.Name: "ServiceCollectionContainerBuilderExtensions" };

    private static bool IsAsk(BoundClrInvocationExpression call) =>
        call.Member is { Name: "GetRequiredService" or "GetServices", DeclaringType.Name: "ServiceProviderServiceExtensions" }
            or { Name: "GetRequiredKeyedService" or "GetKeyedServices", DeclaringType.Name: "ServiceProviderKeyedServiceExtensions" } && call.TypeArguments.Length == 1;

    private static BoundExpression? CollectionOf(BoundClrInvocationExpression call) => call.Receiver ?? call.Arguments.FirstOrDefault(a => IsCollection(a.Type));

    /// <summary>
    /// Where a service collection is made, if that's here as a new one: the <c>ServiceCollection()</c> of
    /// <c>AppServices(ServiceCollection())</c>, or of a variable holding it.
    /// </summary>
    private static BoundExpression? MadeHere(BoundExpression? collection, Dictionary<VariableSymbol, BoundExpression> values) => collection switch
    {
        BoundConversionExpression conversion => MadeHere(conversion.Expression, values),
        BoundVariableExpression { Variable: var variable } => values.TryGetValue(variable, out var value) ? MadeHere(value, values) : null,
        BoundCallExpression call => call.Arguments.Where(a => IsCollection(a.Type)).ToList() is [var given] ? MadeHere(given, values) : null,
        BoundClrInvocationExpression { Member: ConstructorInfo { DeclaringType.Name: "ServiceCollection" } made } => made.GetParameters().Length == 0 ? collection : null,
        BoundClrInvocationExpression call => MadeHere(CollectionOf(call), values),
        _ => null,
    };

    /// <summary>The service collections a call is given, or called on.</summary>
    private static IEnumerable<BoundExpression> CollectionsGiven(BoundNode node) => (node switch
    {
        BoundCallExpression call => call.Arguments,
        BoundMethodCallExpression call => call.Arguments,
        BoundObjectCreationExpression creation => creation.Arguments,
        BoundDelegateInvocationExpression invoked => invoked.Arguments,
        BoundClrInvocationExpression { Receiver: { } receiver } call => call.Arguments.Add(receiver),
        BoundClrInvocationExpression call => call.Arguments,
        _ => [],
    }).Where(a => IsCollection(a.Type));

    private static bool IsCollection(TypeSymbol type) => type is ClrTypeSymbol { Type.Name: "IServiceCollection" or "ServiceCollection" };

    /// <summary>Whether a provider is one of those built here, or a scope's of one.</summary>
    private static bool IsFrom(BoundExpression? provider, List<BoundClrInvocationExpression> builds, Dictionary<VariableSymbol, BoundExpression> values) => provider switch
    {
        BoundConversionExpression conversion => IsFrom(conversion.Expression, builds, values),
        BoundVariableExpression { Variable: var variable } => values.TryGetValue(variable, out var value) && IsFrom(value, builds, values),
        BoundClrMemberExpression { Member.Name: "ServiceProvider" } scope => IsFrom(scope.Receiver, builds, values),
        BoundClrInvocationExpression { Member.Name: "CreateScope" or "CreateAsyncScope" } call => IsFrom(call.Receiver ?? call.Arguments.FirstOrDefault(), builds, values),
        BoundClrInvocationExpression call => builds.Contains(call),
        _ => false,
    };
}
