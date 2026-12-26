using System.Reflection;
using Piper.Binding;
using Piper.Plugins;
using Piper.Plugins.Shared;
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
        // A collection the function is given may have more in it already.
        builds.RemoveAll(b => !IsMadeHere(b.Arguments.FirstOrDefault() ?? b.Receiver, values));
        if (builds.Count == 0)
            return;

        var registered = RegisteredBy(analysis.Program, function);
        var reported = new HashSet<TypeSymbol>();
        foreach (var asked in nodes.OfType<BoundClrInvocationExpression>().Where(IsAsk))
        {
            if (!IsFrom(asked.Receiver ?? asked.Arguments.FirstOrDefault(), builds, values) ||
                MissingFor(asked.TypeArguments[0], registered) is not { } path || asked.SourceSpan is not { } span)
                continue;
            reported.UnionWith(path);
            Report(analysis, registered, file, span, path.Count == 1
                ? $"Nothing registers {path[0].Name}, so asking for it throws. Add 'singleton {path[0].Name};' (or scoped, or transient) to a services block this uses."
                : $"{path[0].Name} can't be made, so asking for it throws: {Path(path)}, which nothing registers.");
        }

        // Where a registration may be out of sight, that one is missing and that it's asked for are both guesses.
        if (isTest || registered.MayBeHidden || builds.FirstOrDefault(b => b.SourceSpan is not null)?.SourceSpan is not { } at)
            return;
        foreach (var service in registered.Made.Select(m => m.Service).Distinct().OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            // Only the class that takes what's missing, not each that needs it in turn.
            if (!reported.Contains(service) && MissingFor(service, registered) is { Count: 2 } path)
                analysis.ReportWarning(file, at, $"{service.Name} can't be made by this provider, and throws if it's asked for: {Path(path)}, which nothing registers.");
        }
    }

    private static string Path(List<TypeSymbol> path) => string.Join(" → ", path.Select(t => t.Name));

    private static bool IsBuild(BoundClrInvocationExpression call) =>
        call.Member is { Name: "BuildServiceProvider", DeclaringType.Name: "ServiceCollectionContainerBuilderExtensions" };

    private static bool IsAsk(BoundClrInvocationExpression call) =>
        call.Member is { Name: "GetRequiredService", DeclaringType.Name: "ServiceProviderServiceExtensions" } && call.TypeArguments.Length == 1;

    /// <summary>Whether a service collection starts as a new one: <c>AppServices(ServiceCollection())</c>, or a variable holding it.</summary>
    private static bool IsMadeHere(BoundExpression? collection, Dictionary<VariableSymbol, BoundExpression> values) => collection switch
    {
        BoundConversionExpression conversion => IsMadeHere(conversion.Expression, values),
        BoundVariableExpression { Variable: var variable } => values.TryGetValue(variable, out var value) && IsMadeHere(value, values),
        BoundCallExpression call => call.Arguments.Where(a => IsCollection(a.Type)).ToList() is [var given] && IsMadeHere(given, values),
        BoundClrInvocationExpression { Member: ConstructorInfo { DeclaringType.Name: "ServiceCollection" } made } => made.GetParameters().Length == 0,
        BoundClrInvocationExpression call => IsMadeHere(call.Receiver ?? call.Arguments.FirstOrDefault(a => IsCollection(a.Type)), values),
        _ => false,
    };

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
