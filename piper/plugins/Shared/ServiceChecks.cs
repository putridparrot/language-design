using System.Collections.Immutable;
using System.Reflection;
using Piper.Binding;
using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Plugins.Shared;

/// <summary>
/// What a <c>server</c> (the web plugin) and a <c>host</c> (the hosting plugin) are checked for once the program is
/// type-checked: a handler (a worker, a stopping hook, a health check, an endpoint's) taking a service of the program's
/// own that nothing registers, which dependency injection would only find when it runs; and a class DI makes, as a
/// singleton, needing a scoped service (a captive dependency), one nothing registers, or itself, through what it needs (a cycle).
/// What's registered is read from the declaration's function and the Piper functions it calls (its <c>services</c>
/// blocks, <c>configure</c>): each generic call given the service collection (<c>AddSingleton&lt;Clock, SystemClock&gt;</c>,
/// <c>AddDbContext&lt;Db&gt;</c>) registers its type arguments. Where a registration could be hidden (a method of the
/// program's own given the services, or one taking a <c>Type</c>), what's missing is a warning, not an error.
/// </summary>
internal static class ServiceChecks
{
    public enum Lifetime { Singleton, Scoped, Transient, Unknown }

    public sealed class Registrations
    {
        public Dictionary<TypeSymbol, Lifetime> Services { get; } = [];

        /// <summary>A class DI makes itself (not a factory), and the types its constructor takes, which must be services too.</summary>
        public List<(TypeSymbol Service, ClassSymbol Implementation, Lifetime Lifetime, ImmutableArray<TypeSymbol> Takes)> Made { get; } = [];

        /// <summary>Services given as a value or made by a factory, whose own needs aren't seen.</summary>
        public HashSet<TypeSymbol> Given { get; } = [];

        public bool HasAuthenticationScheme { get; set; }

        /// <summary>The <c>services</c> blocks used, whose own mistakes the services plugin reports.</summary>
        public List<BoundFunction> Blocks { get; } = [];

        /// <summary>A registration may be out of sight, so what's missing is a warning, not an error.</summary>
        public bool MayBeHidden { get; set; }
    }

    /// <summary>What <paramref name="function"/> registers, and the Piper functions it calls.</summary>
    public static Registrations RegisteredBy(BoundProgram program, BoundFunction function)
    {
        var registered = new Registrations();
        Collect(program, function, registered, []);
        return registered;
    }

    /// <summary>
    /// Checks the handlers whose parameters all come from DI (workers, stopping hooks, health checks: records too),
    /// and the classes DI makes, against what <paramref name="registered"/> holds. <paramref name="owner"/> is the
    /// declaration's name, for the messages.
    /// </summary>
    public static void CheckServices(
        PluginAnalysis analysis, SourceText file, Token owner, Registrations registered,
        IEnumerable<(LambdaExpressionSyntax Syntax, BoundLambdaExpression Bound)> handlers)
    {
        foreach (var (syntax, lambda) in handlers)
        {
            foreach (var (parameter, type) in Parameters(syntax, lambda))
            {
                if (IsOwnType(type) && !registered.Services.ContainsKey(type))
                    Report(analysis, registered, file, parameter.Span, Missing(owner, type, "it's given to this"));
            }
        }

        // What DI makes itself needs its constructor's services.
        foreach (var (service, implementation, _, takes) in registered.Made)
        {
            foreach (var needed in takes.Where(t => IsOwnType(t) && !registered.Services.ContainsKey(t)))
            {
                Report(analysis, registered, file, owner.Span,
                    $"{implementation.Name} (registered for {service.Name}) takes a {needed.Name}, which {owner.Text} doesn't register.");
            }
        }

        // A mistake that's all in one `services` block is reported there.
        var inBlocks = registered.Blocks.SelectMany(b => Mistakes(RegisteredBy(analysis.Program, b), "request")).Select(m => m.Key).ToHashSet();
        foreach (var mistake in Mistakes(registered, "request").Where(m => !inBlocks.Contains(m.Key)))
            Report(analysis, registered, file, owner.Span, mistake.Message);
    }

    /// <summary>
    /// Checks a <c>services</c> block by itself: what's wrong wherever it's used, reported at the registration to change.
    /// What's missing isn't, as the block may be only part of what's registered.
    /// </summary>
    public static void CheckBlock(PluginAnalysis analysis, PluginExpansion expansion, BoundFunction function)
    {
        var words = expansion.Words.OrderBy(w => w.Span.Start).ToList();
        foreach (var mistake in Mistakes(RegisteredBy(analysis.Program, function), "scope"))
        {
            // From its lifetime's word to its end, as SingletonChecks finds it.
            var registration = BoundTreeWalker.DescendantsAndSelf(function.Body).OfType<BoundClrInvocationExpression>()
                .Where(c => !c.TypeArguments.IsEmpty && c.TypeArguments[0] == mistake.Service && LifetimeOf(c.Member.Name) != Lifetime.Unknown)
                .Select(c => c.SourceSpan).OfType<TextSpan>()
                .Select(span => words.LastOrDefault(w => w.Span.Start < span.End) is { } word ? TextSpan.FromBounds(word.Span.Start, span.End) : span)
                .Cast<TextSpan?>().FirstOrDefault();
            analysis.ReportError(expansion.File, registration ?? expansion.KeywordToken.Span, mistake.Message);
        }
    }

    /// <summary>
    /// What's wrong whatever else is registered: a singleton keeping a scoped service, and a service that needs itself.
    /// <c>Key</c> tells whether two are the same mistake, and <c>Service</c> is the one whose registration it's about.
    /// </summary>
    private static IEnumerable<(string Key, TypeSymbol Service, string Message)> Mistakes(Registrations registered, string scope)
    {
        foreach (var (service, implementation, _, takes) in registered.Made.Where(m => m.Lifetime == Lifetime.Singleton))
        {
            foreach (var needed in takes.Where(IsOwnType).Distinct()
                         .Where(t => registered.Services.GetValueOrDefault(t, Lifetime.Unknown) == Lifetime.Scoped))
            {
                yield return ($"{service}:{implementation}:{needed}", service,
                    $"{implementation.Name} is a singleton, but takes {needed.Name}, which is scoped: it would keep the first {scope}'s for every other. " +
                    $"Make {service.Name} scoped, or {needed.Name} a singleton.");
            }
        }

        foreach (var cycle in Cycles(registered))
        {
            yield return (string.Join(",", cycle.Skip(1).Select(s => s.ToString()).Order(StringComparer.Ordinal)), cycle[0],
                $"{cycle[0].Name} can't be made, as it needs itself: {string.Join(" → ", cycle.Select(Step))}. " +
                "Take one of them out of a constructor: give it to the method that uses it, or move what both need to another class.");
        }

        // `Clock`, or `Clock (LoggingClock)` where the class made isn't the service asked for.
        string Step(TypeSymbol service) =>
            registered.Made.First(m => m.Service == service).Implementation is var made && made == service.OriginalDefinition ? service.Name : $"{service.Name} ({made.Name})";
    }

    /// <summary>
    /// What each service DI makes takes, by service. One registered in more than one way is left out, as which is used
    /// depends on their order, which isn't known here.
    /// </summary>
    private static Dictionary<TypeSymbol, ImmutableArray<TypeSymbol>> Needs(Registrations registered) =>
        registered.Made.GroupBy(m => m.Service)
            .Where(g => !registered.Given.Contains(g.Key) && g.Select(m => m.Implementation).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Takes);

    /// <summary>
    /// What's missing before <paramref name="service"/> can be made, as the path to it: itself, if nothing registers it, or
    /// `Reminder, Clock` where it takes a Clock nothing does. Null if there's nothing missing that can be seen.
    /// </summary>
    public static List<TypeSymbol>? MissingFor(TypeSymbol service, Registrations registered)
    {
        var needs = Needs(registered);
        var seen = new HashSet<TypeSymbol>();
        return Find(service);

        List<TypeSymbol>? Find(TypeSymbol wanted)
        {
            if (!IsOwnType(wanted) || !seen.Add(wanted))
                return null;
            if (!registered.Services.ContainsKey(wanted))
                return [wanted];
            return needs.TryGetValue(wanted, out var takes) && takes.Select(Find).FirstOrDefault(p => p is not null) is { } path ? [wanted, .. path] : null;
        }
    }

    /// <summary>
    /// Services that need themselves, each as the path back to it (`Orders, Billing, Orders`): through the constructors of
    /// the classes DI makes (see <see cref="Needs"/>).
    /// </summary>
    private static List<List<TypeSymbol>> Cycles(Registrations registered)
    {
        var needs = Needs(registered);
        var cycles = new List<List<TypeSymbol>>();
        var path = new List<TypeSymbol>();
        var done = new HashSet<TypeSymbol>();
        // By name, as what's registered isn't in the order it's written.
        foreach (var service in needs.Keys.OrderBy(s => s.Name, StringComparer.Ordinal))
            Follow(service);
        return cycles;

        void Follow(TypeSymbol service)
        {
            if (path.IndexOf(service) is >= 0 and var start)
            {
                // From its first by name, wherever it was come upon.
                var cycle = path[start..];
                int first = cycle.IndexOf(cycle.MinBy(s => s.Name, StringComparer.Ordinal)!);
                cycles.Add([.. cycle[first..], .. cycle[..first], cycle[first]]);
                return;
            }
            if (!needs.TryGetValue(service, out var takes) || !done.Add(service))
                return;
            path.Add(service);
            foreach (var needed in takes.Distinct())
                Follow(needed);
            path.RemoveAt(path.Count - 1);
        }
    }

    /// <summary>An error, or a warning where a registration may be out of sight.</summary>
    public static void Report(PluginAnalysis analysis, Registrations registered, SourceText file, TextSpan span, string message)
    {
        if (registered.MayBeHidden)
            analysis.ReportWarning(file, span, message);
        else
            analysis.ReportError(file, span, message);
    }

    public static string Missing(Token owner, TypeSymbol type, string why) =>
        $"{owner.Text} registers no {type.Name}, but {why}: add 'singleton {type.Name};' (or scoped, or transient) to it, or to a services block it names.";

    /// <summary>The function a declaration's expansion became.</summary>
    public static BoundFunction? FunctionOf(PluginAnalysis analysis, PluginExpansion expansion) =>
        analysis.Program.Functions.FirstOrDefault(f => expansion.Result.Any(r => ReferenceEquals(r, f.Symbol.Declaration)));

    /// <summary>
    /// Registrations in <paramref name="function"/> and the Piper functions it calls: a generic .NET call given the
    /// service collection registers its type arguments; an authentication builder's Add… adds a scheme.
    /// </summary>
    private static void Collect(BoundProgram program, BoundFunction function, Registrations registered, HashSet<FunctionSymbol> visited)
    {
        if (!visited.Add(function.Symbol))
            return;
        foreach (var node in BoundTreeWalker.DescendantsAndSelf(function.Body))
        {
            switch (node)
            {
                case BoundCallExpression call when program.Functions.FirstOrDefault(f => f.Symbol == call.Function) is { } called:
                    if (IsBlock(called))
                        registered.Blocks.Add(called);
                    Collect(program, called, registered, visited);
                    break;
                case BoundMethodCallExpression method when method.Arguments.Any(a => IsServicesOrBuilder(a.Type)):
                case BoundObjectCreationExpression creation when creation.Arguments.Any(a => IsServicesOrBuilder(a.Type)):
                case BoundDelegateInvocationExpression invoked when invoked.Arguments.Any(a => IsServicesOrBuilder(a.Type)):
                    registered.MayBeHidden = true;
                    break;
                case BoundClrInvocationExpression { Member: MethodInfo member } invocation:
                    var parameters = member.GetParameters();
                    // `.AddCookie(…)` (an extension) or `.AddScheme<…>(…)` (a method of AuthenticationBuilder) adds a scheme.
                    if (member.Name.StartsWith("Add", StringComparison.Ordinal) &&
                        (parameters.Any(p => p.ParameterType.Name == "AuthenticationBuilder") || member.DeclaringType?.Name == "AuthenticationBuilder"))
                        registered.HasAuthenticationScheme = true;
                    if (!parameters.Any(p => p.ParameterType.Name == "IServiceCollection") && invocation.Receiver?.Type is not ClrTypeSymbol { Type.Name: "IServiceCollection" })
                        break;
                    if (parameters.Any(p => p.ParameterType == typeof(Type) || p.ParameterType.Name == "ServiceDescriptor"))
                        registered.MayBeHidden = true;
                    if (invocation.TypeArguments.IsEmpty)
                        break;
                    var lifetime = LifetimeOf(member.Name);
                    foreach (var type in invocation.TypeArguments)
                        registered.Services.TryAdd(type, lifetime);
                    // Made by DI itself (no factory, no instance): AddSingleton<Store>() or AddSingleton<Clock, SystemClock>().
                    if (lifetime != Lifetime.Unknown && invocation.Arguments.Length == 1 &&
                        invocation.TypeArguments[^1].OriginalDefinition is ClassSymbol implementation)
                        registered.Made.Add((invocation.TypeArguments[0], implementation, lifetime, Takes(invocation.TypeArguments[^1], implementation)));
                    else if (lifetime != Lifetime.Unknown)
                        registered.Given.Add(invocation.TypeArguments[0]);
                    break;
            }
        }
    }

    /// <summary>
    /// What a class's constructor takes, as the type made: `Uses<int>`, of a `class Uses<T>(repo: Repo<T>)`, takes a `Repo<int>`.
    /// A parameter with a default isn't needed.
    /// </summary>
    private static ImmutableArray<TypeSymbol> Takes(TypeSymbol made, ClassSymbol definition) =>
        [.. definition.Parameters.Where(p => p.Default is null).Select(p => TypeSubstitution.Substitute(p.Type, TypeSubstitution.MapFor(made)))];

    /// <summary>Whether a function is what a <c>services</c> block became: the parameter it's given is the plugin's, not the program's.</summary>
    private static bool IsBlock(BoundFunction function) =>
        function.Symbol.ReturnType is ClrTypeSymbol { Type.Name: "IServiceCollection" } && function.Symbol.Declaration?.Parameters is [{ Name.IsGenerated: true }];

    private static Lifetime LifetimeOf(string method) =>
        method.Contains("Singleton", StringComparison.Ordinal) ? Lifetime.Singleton
        : method.Contains("Scoped", StringComparison.Ordinal) || method.Contains("DbContext", StringComparison.Ordinal) ? Lifetime.Scoped
        : method.Contains("Transient", StringComparison.Ordinal) ? Lifetime.Transient
        : Lifetime.Unknown;

    private static bool IsServicesOrBuilder(TypeSymbol type) =>
        type is ClrTypeSymbol { Type.Name: "IServiceCollection" or "WebApplicationBuilder" or "HostApplicationBuilder" or "IHostApplicationBuilder" };

    /// <summary>A call to Piper.Hosting's <c>PiperHost</c>, which a server's workers and stopping hooks share with a <c>host</c>'s.</summary>
    public static bool IsHostCall(BoundClrInvocationExpression call, string method) =>
        call.Member.DeclaringType?.FullName == "Piper.Hosting.PiperHost" && call.Member.Name == method;

    /// <summary>The handler each matching call is given (its first lambda argument), in order.</summary>
    public static List<BoundLambdaExpression> HandlerLambdas(BoundNode body, Func<BoundClrInvocationExpression, bool> matches) =>
        [.. BoundTreeWalker.DescendantsAndSelf(body).OfType<BoundClrInvocationExpression>().Where(matches)
            .Select(call => call.Arguments.SelectMany(BoundTreeWalker.DescendantsAndSelf).OfType<BoundLambdaExpression>().FirstOrDefault())
            .OfType<BoundLambdaExpression>()];

    /// <summary>
    /// The handlers as written beside them as bound, matched by their parameters' names (the bound tree isn't walked in
    /// source order); those whose names more than one handler shares are paired in turn. Nothing if they don't line
    /// up, rather than a wrong report.
    /// </summary>
    public static IEnumerable<(LambdaExpressionSyntax Syntax, BoundLambdaExpression Bound)> Pair(
        ImmutableArray<LambdaExpressionSyntax> written, List<BoundLambdaExpression> bound)
    {
        if (written.Length != bound.Count)
            return [];
        static string Names(IEnumerable<string> names) => string.Join(",", names);
        var remaining = bound.ToList();
        var pairs = new List<(LambdaExpressionSyntax, BoundLambdaExpression)>();
        foreach (var syntax in written)
        {
            var names = Names(syntax.Parameters.Select(p => p.Name.Text));
            if (remaining.FirstOrDefault(b => Names(b.Parameters.Select(v => v.Name)) == names) is not { } match)
                return [];
            remaining.Remove(match);
            pairs.Add((syntax, match));
        }
        return pairs;
    }

    /// <summary>Each parameter as written, with its type as bound.</summary>
    public static IEnumerable<(LambdaParameterSyntax Parameter, TypeSymbol Type)> Parameters(LambdaExpressionSyntax syntax, BoundLambdaExpression lambda) =>
        syntax.Parameters.Length == lambda.Parameters.Length
            ? syntax.Parameters.Zip(lambda.Parameters).Where(pair => pair.First.Name.Text == pair.Second.Name).Select(pair => (pair.First, pair.Second.Type))
            : [];

    /// <summary>A class or trait of the program's own, which a handler can only get from DI (a record is a request's body).</summary>
    public static bool IsOwnService(TypeSymbol type) => type.OriginalDefinition is ClassSymbol || type.IsTrait;

    /// <summary>A class, trait or record of the program's own.</summary>
    public static bool IsOwnType(TypeSymbol type) => IsOwnService(type) || type.OriginalDefinition is RecordSymbol;
}
