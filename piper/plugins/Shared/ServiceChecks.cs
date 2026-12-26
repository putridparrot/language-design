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
/// singleton, needing a scoped service (a captive dependency), one nothing registers, or itself, through what it needs (a cycle);
/// and one of a service's several implementations (<c>many</c>) taken as if it were the only one.
/// What's registered is read from the declaration's function and the Piper functions it calls (its <c>services</c>
/// blocks, <c>configure</c>): each generic call given the service collection (<c>AddSingleton&lt;Clock, SystemClock&gt;</c>,
/// <c>AddDbContext&lt;Db&gt;</c>) registers its type arguments. Where a registration could be hidden (a method of the
/// program's own given the services, or one taking a <c>Type</c>), what's missing is a warning, not an error.
/// </summary>
internal static class ServiceChecks
{
    public enum Lifetime { Singleton, Scoped, Transient, Unknown }

    /// <summary>A class DI makes itself (not a factory), and the types its constructor takes, which must be services too.</summary>
    public sealed record Made(TypeSymbol Service, TypeSymbol Implementation, Lifetime Lifetime, ImmutableArray<TypeSymbol> Takes)
    {
        /// <summary>`Clock`, or `Clock (LoggingClock)` where the class made isn't the service asked for.</summary>
        public string Text => Implementation == Service ? Service.Name : $"{Service.Name} ({Implementation.Name})";
    }

    /// <summary>One registration of a service: with <c>many</c>, or not; and the function whose own clause it is, if it's one.</summary>
    public sealed record Registration(TypeSymbol Service, TypeSymbol? Implementation, Lifetime Lifetime, bool IsMany, BoundFunction? Clause);

    public sealed class Registrations
    {
        public Dictionary<TypeSymbol, Lifetime> Services { get; } = [];

        public List<Made> Made { get; } = [];

        /// <summary>Every registration whose lifetime is known, but for those with a key: what an <c>IEnumerable</c> of its service holds.</summary>
        public List<Registration> All { get; } = [];

        /// <summary>Services registered with <c>many</c>, which are taken as an <c>IEnumerable</c>.</summary>
        public HashSet<TypeSymbol> Many { get; } = [];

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

    /// <summary>What every function of the program registers, wherever it's used.</summary>
    public static Registrations RegisteredBy(BoundProgram program)
    {
        var registered = new Registrations();
        var visited = new HashSet<FunctionSymbol>();
        foreach (var function in program.Functions)
            Collect(program, function, registered, visited);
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
                if (registered.Many.Contains(type))
                    Report(analysis, registered, file, parameter.Span, OneOfMany(type));
                else if (IsOwnType(type) && !registered.Services.ContainsKey(type))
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
                .Where(c => !c.TypeArguments.IsEmpty && c.TypeArguments[0] == mistake.Service && c.TypeArguments[^1] == mistake.Implementation && LifetimeOf(c.Member.Name) != Lifetime.Unknown)
                .Select(c => c.SourceSpan).OfType<TextSpan>()
                .Select(span => RegistrationClauses.LifetimeBefore(span.End, words) is { } word ? TextSpan.FromBounds(word.Span.Start, span.End) : span)
                .Cast<TextSpan?>().FirstOrDefault();
            analysis.ReportError(expansion.File, registration ?? expansion.KeywordToken.Span, mistake.Message);
        }
    }

    /// <summary>
    /// What's wrong whatever else is registered: a singleton keeping a scoped service, one of many taken as if it were the
    /// only one, a service registered both with <c>many</c> and without, and one that needs itself. <c>Key</c> tells whether
    /// two are the same mistake, and <c>Service</c> and <c>Implementation</c> are of the registration it's about.
    /// </summary>
    private static IEnumerable<(string Key, TypeSymbol Service, TypeSymbol? Implementation, string Message)> Mistakes(Registrations registered, string scope)
    {
        foreach (var made in registered.Made)
        {
            var (service, implementation, lifetime, takes) = made;
            foreach (var needed in takes.Distinct())
            {
                var change = registered.Many.Contains(service) ? implementation.Name : service.Name;
                if (registered.Many.Contains(needed))
                {
                    yield return ($"{service}:{implementation}:one {needed}", service, implementation, $"{implementation.Name} takes a {needed.Name}. {OneOfMany(needed)}");
                }
                else if (lifetime == Lifetime.Singleton && Each(needed, registered) is { } item)
                {
                    // One made by a factory has no class to name.
                    foreach (var scoped in registered.All.Where(r => r.Service == item && r.Lifetime == Lifetime.Scoped).Select(r => r.Implementation?.Name ?? "one of them").Distinct())
                    {
                        yield return ($"{service}:{implementation}:{needed}:{scoped}", service, implementation,
                            $"{implementation.Name} is a singleton, but takes every {item.Name}, and {scoped} is scoped: it would keep the first {scope}'s for every other. " +
                            $"Make {change} scoped, or {(scoped == "one of them" ? "that one" : scoped)} a singleton.");
                    }
                }
                else if (lifetime == Lifetime.Singleton && IsOwnType(needed) && registered.Services.GetValueOrDefault(needed, Lifetime.Unknown) == Lifetime.Scoped)
                {
                    yield return ($"{service}:{implementation}:{needed}", service, implementation,
                        $"{implementation.Name} is a singleton, but takes {needed.Name}, which is scoped: it would keep the first {scope}'s for every other. " +
                        $"Make {change} scoped, or {needed.Name} a singleton.");
                }
            }
        }

        // In one declaration's own clauses, it's reported as they're read.
        foreach (var service in registered.Many)
        {
            var clauses = registered.All.Where(r => r.Service == service && r.Clause is not null).ToList();
            if (clauses.Any(m => m.IsMany && clauses.Any(one => !one.IsMany && one.Clause != m.Clause)))
                yield return ($"{service}:many", service, null, $"{service.Name} is registered both with 'many' and without: write it in each, or in none.");
        }

        foreach (var cycle in Cycles(registered))
        {
            yield return (string.Join(",", cycle.Skip(1).Select(m => $"{m.Service}:{m.Implementation}").Order(StringComparer.Ordinal)), cycle[0].Service, cycle[0].Implementation,
                $"{cycle[0].Service.Name} can't be made, as it needs itself: {string.Join(" → ", cycle.Select(m => m.Text))}. " +
                "Take one of them out of a constructor: give it to the method that uses it, or move what both need to another class.");
        }
    }

    /// <summary>Why a parameter can't be one of a service registered with <c>many</c>: .NET would give the last registered.</summary>
    public static string OneOfMany(TypeSymbol service) =>
        $"{service.Name} is registered with 'many', so there can be several: take an IEnumerable<{service.Name}>.";

    /// <summary>
    /// The service whose every registration <paramref name="type"/>, an <c>IEnumerable&lt;Handler&gt;</c>, is given; null if it's
    /// another type, or registered itself.
    /// </summary>
    private static TypeSymbol? Each(TypeSymbol type, Registrations registered) =>
        type is ClrTypeSymbol { Type: var definition } && definition == typeof(IEnumerable<>) && type.TypeArguments is [var item] &&
        !registered.Services.ContainsKey(type) ? item : null;

    /// <summary>
    /// What DI makes to give a parameter of <paramref name="type"/>: every class registered for the service, for an
    /// <c>IEnumerable</c> of it, and one otherwise. Nothing for one registered in more than one way, as which is used depends
    /// on their order, which isn't known here; nor for one given as a value or made by a factory, whose needs aren't seen.
    /// </summary>
    private static IEnumerable<Made> MadeFor(TypeSymbol type, Registrations registered)
    {
        if (Each(type, registered) is { } item)
            return registered.Made.Where(m => m.Service == item);
        var made = registered.Made.Where(m => m.Service == type).ToList();
        return IsOnlyWay(type, registered) ? made.Take(1) : [];
    }

    private static bool IsOnlyWay(TypeSymbol service, Registrations registered) =>
        !registered.Given.Contains(service) && registered.Made.Where(m => m.Service == service).Select(m => m.Implementation).Distinct().Count() == 1;

    /// <summary>A step on the way to what's missing: a class DI makes, or (<c>Made</c> null) the service nothing registers.</summary>
    public sealed record Step(TypeSymbol Service, Made? Made)
    {
        public string Text => Made?.Text ?? Service.Name;
    }

    /// <summary>
    /// What's missing before <paramref name="type"/> can be made, as the path to it: itself, if nothing registers it, or
    /// `Reminder, Clock` where it takes a Clock nothing does. Null if there's nothing missing that can be seen.
    /// </summary>
    public static List<Step>? MissingFor(TypeSymbol type, Registrations registered)
    {
        var seen = new HashSet<Made>(ReferenceEqualityComparer.Instance);
        return Find(type);

        List<Step>? Find(TypeSymbol wanted)
        {
            if (Each(wanted, registered) is null)
            {
                if (!IsOwnType(wanted))
                    return null;
                if (!registered.Services.ContainsKey(wanted))
                    return [new Step(wanted, null)];
            }
            return MadeFor(wanted, registered).Select(In).FirstOrDefault(p => p is not null);
        }

        List<Step>? In(Made made) =>
            seen.Add(made) && made.Takes.Select(Find).FirstOrDefault(p => p is not null) is { } path ? [new Step(made.Service, made), .. path] : null;
    }

    /// <summary>
    /// The classes DI makes, each with the first thing its own constructor takes that nothing registers; not one that
    /// another registration may be used instead of (see <see cref="MadeFor"/>).
    /// </summary>
    public static IEnumerable<(Made Made, TypeSymbol Missing)> Lacking(Registrations registered)
    {
        foreach (var made in registered.Made.DistinctBy(m => (m.Service, m.Implementation)).OrderBy(m => m.Text, StringComparer.Ordinal))
        {
            if ((registered.Many.Contains(made.Service) || IsOnlyWay(made.Service, registered)) &&
                made.Takes.FirstOrDefault(t => IsOwnType(t) && !registered.Services.ContainsKey(t)) is { } missing)
                yield return (made, missing);
        }
    }

    /// <summary>
    /// Classes DI makes that need themselves, each as the path back to it (`Orders, Billing, Orders`): through the
    /// constructors of what they take (see <see cref="MadeFor"/>).
    /// </summary>
    private static List<List<Made>> Cycles(Registrations registered)
    {
        var cycles = new List<List<Made>>();
        var path = new List<Made>();
        var done = new HashSet<(TypeSymbol, TypeSymbol)>();
        // By name, as what's registered isn't in the order it's written.
        foreach (var made in registered.Made.OrderBy(m => m.Text, StringComparer.Ordinal))
            Follow(made);
        return cycles;

        void Follow(Made made)
        {
            if (path.FindIndex(m => IsSame(m, made)) is >= 0 and var start)
            {
                // From its first by name, wherever it was come upon.
                var cycle = path[start..];
                int first = cycle.IndexOf(cycle.MinBy(m => m.Text, StringComparer.Ordinal)!);
                cycles.Add([.. cycle[first..], .. cycle[..first], cycle[first]]);
                return;
            }
            if (!done.Add((made.Service, made.Implementation)))
                return;
            path.Add(made);
            foreach (var needed in made.Takes.Distinct().SelectMany(t => MadeFor(t, registered)))
                Follow(needed);
            path.RemoveAt(path.Count - 1);
        }

        static bool IsSame(Made a, Made b) => a.Service == b.Service && a.Implementation == b.Implementation;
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
        var nodes = BoundTreeWalker.DescendantsAndSelf(function.Body).ToList();
        // Registrations written with `many` are given to a variable that says so (see RegistrationClauses).
        var many = nodes.OfType<BoundVariableDeclaration>().Where(d => RegistrationClauses.IsMany(d.Variable.Name))
            .SelectMany(d => BoundTreeWalker.DescendantsAndSelf(d.Initializer!).OfType<BoundClrInvocationExpression>().Take(1)).ToHashSet();
        foreach (var node in nodes)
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
                        registered.Made.Add(new Made(invocation.TypeArguments[0], invocation.TypeArguments[^1], lifetime, Takes(invocation.TypeArguments[^1], implementation)));
                    else if (lifetime != Lifetime.Unknown)
                        registered.Given.Add(invocation.TypeArguments[0]);
                    // One with a key isn't in an IEnumerable of the service, and a TryAdd… may add nothing.
                    if (lifetime != Lifetime.Unknown && member.Name.StartsWith("Add", StringComparison.Ordinal) && !member.Name.Contains("Keyed", StringComparison.Ordinal))
                    {
                        // What a clause becomes spans from its declaration's keyword, unlike a call the program writes.
                        var clause = invocation.SourceSpan is { } span && span.Start == function.Symbol.Declaration?.Span.Start ? function : null;
                        registered.All.Add(new Registration(invocation.TypeArguments[0],
                            invocation.TypeArguments.Length > 1 || invocation.Arguments.Length == 1 ? invocation.TypeArguments[^1] : null, lifetime, many.Contains(invocation), clause));
                        if (many.Contains(invocation))
                            registered.Many.Add(invocation.TypeArguments[0]);
                    }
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
