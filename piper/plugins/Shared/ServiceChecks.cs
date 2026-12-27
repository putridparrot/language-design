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

    /// <summary>What's registered, and asked for: a type, and its key where it has one (`Cache["fast"]`), which make a service of their own.</summary>
    public readonly record struct Service(TypeSymbol Type, string? Key = null)
    {
        public string Text => Key is null ? Type.Name : $"{Type.Name}[\"{Key}\"]";

        public override string ToString() => Key is null ? $"{Type}" : $"{Type}[\"{Key}\"]";
    }

    /// <summary>A class DI makes itself (not a factory), and what its constructor takes, which must be services too.</summary>
    public sealed record Made(Service Service, TypeSymbol Implementation, Lifetime Lifetime, ImmutableArray<Service> Takes, BoundClrInvocationExpression Call)
    {
        /// <summary>For one made from an open generic, that generic's own, in terms of its type parameters: what's wrong in both is said of it.</summary>
        public Made? Generic { get; init; }

        /// <summary>Whether it's an open generic's own, which stands for any type and is never itself made.</summary>
        public bool IsGeneric { get; init; }

        /// <summary>`Clock`, or `Clock (LoggingClock)` where the class made isn't the service asked for.</summary>
        public string Text => Implementation == Service.Type ? Service.Text : $"{Service.Text} ({Implementation.Name})";
    }

    /// <summary>One registration of a service: with <c>many</c>, or not; and the function whose own clause it is, if it's one.</summary>
    public sealed record Registration(Service Service, TypeSymbol? Implementation, Lifetime Lifetime, bool IsMany, BoundFunction? Clause);

    /// <summary>
    /// A registration for any type arguments, <c>typeof(Repository&lt;&gt;)</c>: its definitions, and what's made in terms of the class's own
    /// type parameters, if it's a class of the program's that is what it's registered as.
    /// </summary>
    public sealed record OpenRegistration(TypeSymbol Service, TypeSymbol Implementation, bool Conforms, Lifetime Lifetime, bool IsMany, BoundFunction? Clause,
        BoundClrInvocationExpression Call, Made? Made);

    public sealed class Registrations(Func<TypeSymbol, TypeSymbol, bool> isA)
    {
        public Func<TypeSymbol, TypeSymbol, bool> IsA { get; } = isA;

        public Dictionary<Service, Lifetime> Services { get; } = [];

        /// <summary>Registrations for any type arguments. What's asked for of them is added to the rest (see <see cref="Need"/>).</summary>
        public List<OpenRegistration> Open { get; } = [];

        /// <summary>Services that only an open registration gives: .NET uses one registered with its arguments before any that's open.</summary>
        public HashSet<Service> FromOpen { get; } = [];

        /// <summary>What <see cref="Need"/> has seen.</summary>
        public HashSet<Service> Needed { get; } = [];
        public HashSet<Service> Closed { get; } = [];

        /// <summary>Types registered with a key that isn't a string this can read, so what's missing of them isn't known.</summary>
        public HashSet<TypeSymbol> UnknownKeys { get; } = [];

        public List<Made> Made { get; } = [];

        /// <summary>Every registration whose lifetime is known: what an <c>IEnumerable</c> of its service holds.</summary>
        public List<Registration> All { get; } = [];

        /// <summary>Services registered with <c>many</c>, which are taken as an <c>IEnumerable</c>.</summary>
        public HashSet<Service> Many { get; } = [];

        /// <summary>Services given as a value or made by a factory, whose own needs aren't seen.</summary>
        public HashSet<Service> Given { get; } = [];

        public bool HasAuthenticationScheme { get; set; }

        /// <summary>For each function registering services, those that a block including it registers itself instead.</summary>
        public IReadOnlyDictionary<FunctionSymbol, HashSet<Service>> Replaced { get; init; } = new Dictionary<FunctionSymbol, HashSet<Service>>();

        /// <summary>The <c>services</c> blocks used, whose own mistakes the services plugin reports.</summary>
        public List<BoundFunction> Blocks { get; } = [];

        /// <summary>A registration may be out of sight, so what's missing is a warning, not an error.</summary>
        public bool MayBeHidden { get; set; }

        /// <summary>Whether something may register it: something does, or registers its type with a key that can't be read.</summary>
        public bool Has(Service service) => Services.ContainsKey(service) || UnknownKeys.Contains(service.Type) ||
            (service.Key is null && Open.Any(o => o.Service == service.Type.OriginalDefinition));
    }

    /// <summary>What <paramref name="function"/> registers, and the Piper functions it calls.</summary>
    public static Registrations RegisteredBy(BoundProgram program, BoundFunction function)
    {
        var registered = new Registrations(program.IsA) { Replaced = ReplacedIn(program, function, null) };
        Collect(program, function, registered, []);
        Need(registered, registered.Made.SelectMany(m => m.Takes));
        return registered;
    }

    /// <summary>What <paramref name="function"/>, and the Piper functions it calls, register in one of its collections.</summary>
    /// <param name="includes">Whether a call in the function itself is for that collection.</param>
    public static Registrations RegisteredBy(BoundProgram program, BoundFunction function, Func<BoundNode, bool> includes)
    {
        var registered = new Registrations(program.IsA) { Replaced = ReplacedIn(program, function, includes) };
        Collect(program, function, registered, [], includes);
        Need(registered, registered.Made.SelectMany(m => m.Takes));
        return registered;
    }

    /// <summary>What every function of the program registers, wherever it's used.</summary>
    public static Registrations RegisteredBy(BoundProgram program)
    {
        var registered = new Registrations(program.IsA);
        var visited = new HashSet<FunctionSymbol>();
        foreach (var function in program.Functions)
            Collect(program, function, registered, visited);
        Need(registered, registered.Made.SelectMany(m => m.Takes));
        return registered;
    }

    /// <summary>
    /// Adds what open registrations give for each of <paramref name="services"/>, as .NET does when it's asked for one: a
    /// <c>Repository&lt;Order&gt;</c>, made as a <c>SqlRepository&lt;Order&gt;</c>, and then what that takes.
    /// </summary>
    public static void Need(Registrations registered, IEnumerable<Service> services)
    {
        if (registered.Open.Count == 0)
            return;
        var pending = new Queue<Service>(services.ToList());
        // A class can need itself for ever larger types (`Repo<T>` a `Repo<List<T>>`), so not without end.
        for (int left = 1000; left > 0 && pending.TryDequeue(out var service); left--)
        {
            if (!registered.Needed.Add(service))
                continue;
            var each = Each(service, registered);
            var wanted = each ?? service;
            if (wanted.Key is not null || (each is null && registered.Services.ContainsKey(wanted)) || !registered.Closed.Add(wanted))
                continue;
            foreach (var open in registered.Open.Where(o => o.Service == wanted.Type.OriginalDefinition && o.Conforms))
            {
                if (!registered.Services.ContainsKey(wanted))
                    registered.FromOpen.Add(wanted);
                // .NET gives the last registered.
                if (registered.FromOpen.Contains(wanted))
                    registered.Services[wanted] = open.Lifetime;
                var implementation = Construct(open.Implementation, wanted.Type.TypeArguments);
                registered.All.Add(new Registration(wanted, implementation, open.Lifetime, open.IsMany, open.Clause));
                if (open.IsMany)
                    registered.Many.Add(wanted);
                if (implementation.OriginalDefinition is ClassSymbol definition)
                {
                    var made = new Made(wanted, implementation, open.Lifetime, Takes(implementation, definition), open.Call) { Generic = open.Made };
                    registered.Made.Add(made);
                    foreach (var needed in made.Takes)
                        pending.Enqueue(needed);
                }
                else if (registered.FromOpen.Contains(wanted))
                    registered.Given.Add(wanted);
            }
        }
    }

    private static TypeSymbol Construct(TypeSymbol definition, ImmutableArray<TypeSymbol> arguments) => definition switch
    {
        ClrTypeSymbol clr => clr.Construct(arguments),
        GenericTypeDefinition generic => generic.Construct(arguments),
        _ => definition,
    };

    /// <summary>The definitions a call registers for any type arguments, <c>AddScoped(services, typeof(Repository&lt;&gt;), typeof(SqlRepository&lt;&gt;))</c>; or null.</summary>
    public static (TypeSymbol Service, TypeSymbol Implementation)? OpenOf(BoundClrInvocationExpression call)
    {
        if (!call.TypeArguments.IsEmpty || call.Member is not MethodInfo { Name: "AddSingleton" or "AddScoped" or "AddTransient" })
            return null;
        var types = call.Arguments.Select(Unconverted).OfType<BoundTypeOfExpression>().Where(t => t.OpenArity > 0).Select(t => t.Operand).ToList();
        return types.Count == call.Arguments.Length - 1 && types.Count is 1 or 2 ? (types[0], types[^1]) : null;
    }

    /// <summary>
    /// Whether an open generic is what it's registered as, for any type arguments: `SqlRepository<T>` a `Repository<T>`, with the same
    /// parameters in the same order, as .NET gives it those it's asked for.
    /// </summary>
    private static bool Conforms(TypeSymbol service, TypeSymbol implementation, Func<TypeSymbol, TypeSymbol, bool> isA)
    {
        if (service == implementation)
            return true;
        if (implementation is GenericTypeDefinition generic)
            return Arity(service) == generic.TypeParameters.Length && isA(generic.SelfType, Construct(service, [.. generic.TypeParameters]));
        if (service is not ClrTypeSymbol { Type: var asked } || implementation is not ClrTypeSymbol { Type: var made })
            return false;
        var bases = made.GetInterfaces().ToList();
        for (var type = made.BaseType; type is not null; type = type.BaseType)
            bases.Add(type);
        return bases.Any(b => b.IsGenericType && b.GetGenericTypeDefinition() == asked && b.GetGenericArguments().SequenceEqual(made.GetGenericArguments()));
    }

    private static int Arity(TypeSymbol definition) => definition switch
    {
        ClrTypeSymbol clr => clr.Type.GetGenericArguments().Length,
        GenericTypeDefinition generic => generic.TypeParameters.Length,
        _ => 0,
    };

    private static bool HasTypeParameter(TypeSymbol type) => type is TypeParameterSymbol || type.TypeArguments.Any(HasTypeParameter);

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
            foreach (var (parameter, service) in Services(syntax, lambda))
            {
                Need(registered, [service]);
                if (registered.Many.Contains(service))
                    Report(analysis, registered, file, parameter.Span, OneOfMany(service));
                else if (IsOwnType(service.Type) && !registered.Has(service))
                    Report(analysis, registered, file, parameter.Span, Missing(owner, service, registered, "it's given to this"));
            }
        }

        // What DI makes itself needs its constructor's services.
        foreach (var made in registered.Made)
        {
            foreach (var needed in MissingFrom(made, registered))
            {
                Report(analysis, registered, file, owner.Span,
                    $"{made.Implementation.Name} (registered for {made.Service.Text}) takes a {needed.Text}, which {owner.Text} doesn't register.{(OtherKeys(needed, registered) is { } keys ? " " + keys : "")}");
            }
        }

        // A mistake that's all in one `services` block is reported there.
        var inBlocks = InBlocks(analysis, registered);
        foreach (var mistake in Mistakes(registered, "request").Where(m => !inBlocks.Contains(m.Key)))
            Report(analysis, registered, file, owner.Span, mistake.Message);
    }

    /// <summary>The mistakes that are all in one of the <c>services</c> blocks used, by their keys.</summary>
    private static HashSet<string> InBlocks(PluginAnalysis analysis, Registrations registered) =>
        registered.Blocks.SelectMany(b => Mistakes(RegisteredBy(analysis.Program, b), "request")).Select(m => m.Key).ToHashSet();

    /// <summary>
    /// The classes registered, but not in a <c>services</c> block (which reports its own), that take an optional DI can't give (see
    /// <see cref="NotGiven"/>), and why.
    /// </summary>
    public static IEnumerable<(Made Made, string Message)> NeverMade(PluginAnalysis analysis, Registrations registered)
    {
        var inBlocks = InBlocks(analysis, registered);
        return registered.Made.SelectMany(made => NotGiven(made).Where(m => !inBlocks.Contains(m.Key)).Select(m => (made, m.Message)));
    }

    /// <summary>
    /// The optionals a class's constructor takes that have no default. DI has no <c>string?</c> to give, even where there's a
    /// <c>string</c>, so it can never make the class. Not for one with other constructors, which may be used instead.
    /// </summary>
    private static IEnumerable<(string Key, string Message)> NotGiven(Made made)
    {
        // For one made from an open generic, it's said of the generic.
        if (made.Generic is not null || made.Implementation.OriginalDefinition is not ClassSymbol { Constructors.IsEmpty: true } definition)
            yield break;
        foreach (var parameter in definition.Parameters.Where(p => p.Default is null && p.Type.IsOption))
        {
            var wanted = parameter.Type.TypeArguments[0];
            yield return ($"{made.Service}:{made.Implementation}:{parameter.Name}?",
                $"{made.Implementation.Name} can't be made, as dependency injection never has a {parameter.Type.Name} to give its '{parameter.Name}'{(IsOwnService(wanted) ? $", even with a {wanted.Name} registered" : "")}. " +
                (IsOwnService(wanted) ? $"Take a {wanted.Name}, or give it a default: '{parameter.Name}: {parameter.Type.Name} = null'." : $"Give it a default: '{parameter.Name}: {parameter.Type.Name} = null'."));
        }
    }

    /// <summary>
    /// Checks a <c>services</c> block by itself: what's wrong wherever it's used, reported at the registration to change.
    /// What's missing isn't, as the block may be only part of what's registered.
    /// </summary>
    public static void CheckBlock(PluginAnalysis analysis, PluginExpansion expansion, BoundFunction function)
    {
        var words = expansion.Words.OrderBy(w => w.Span.Start).ToList();
        var registered = RegisteredBy(analysis.Program, function);
        // A mistake that's all in a block it includes is reported there.
        var included = InBlocks(analysis, registered);
        foreach (var mistake in Mistakes(registered, "scope").Where(m => !included.Contains(m.Key)))
        {
            // From its lifetime's word to its end, as SingletonChecks finds it.
            var registration = mistake.Call is { } call && IsClause(call, function) ? ClauseSpan(call, words) : null;
            analysis.ReportError(expansion.File, registration ?? expansion.KeywordToken.Span, mistake.Message);
        }
    }

    /// <summary>
    /// Checks what a <c>services</c> block includes: not itself, through another; and not two that each register a service, as which
    /// it's then given would depend on their order. It's told by the block registering it itself, or by one including the other.
    /// </summary>
    public static void CheckIncludes(PluginAnalysis analysis, PluginExpansion expansion, BoundFunction function, IReadOnlyList<Token> names)
    {
        var program = analysis.Program;
        var included = Included(program, function, null).ToList();
        // What each name includes: the block itself, and those it includes in turn.
        var reached = new List<(Token Name, HashSet<BoundFunction> Blocks)>();
        foreach (var name in names)
        {
            if (included.FirstOrDefault(i => i.Symbol.Name == name.Text) is not { } block)
                continue;
            var blocks = AllIncluded(program, block);
            blocks.Add(block);
            if (!blocks.Contains(function))
                reached.Add((name, blocks));
            else
                analysis.ReportError(expansion.File, name.Span, block == function ? $"{name.Text} can't include itself."
                    : $"{function.Symbol.Name} can't include {name.Text}, which includes it.");
        }

        var sources = reached.SelectMany(r => r.Blocks).Distinct().ToList();
        var includes = sources.ToDictionary(s => s, s => AllIncluded(program, s));
        var registers = sources.ToDictionary(s => s, OwnServices);
        foreach (var service in registers.Values.SelectMany(r => r).Distinct().Except(OwnServices(function)))
        {
            // One that includes another that registers it replaces what that does, whichever comes first.
            var registering = sources.Where(s => registers[s].Contains(service)).ToList();
            var left = registering.Where(s => !registering.Any(o => o != s && includes[o].Contains(s))).ToList();
            // Two that are both in one of those included are reported there.
            if (left.SelectMany(s => left.Select(o => (First: s, Second: o)))
                .FirstOrDefault(p => p.First != p.Second && !reached.Any(r => r.Blocks.Contains(p.First) && r.Blocks.Contains(p.Second))) is not { First: { } first, Second: { } second })
                continue;
            analysis.ReportError(expansion.File, reached.First(r => r.Blocks.Contains(second)).Name.Span,
                $"{first.Symbol.Name} and {second.Symbol.Name} both register {Said(service)}, so which is used would depend on their order. " +
                $"Register {Said(service)} here too, to say which, or write 'many' in each to have both.");
        }

        static string Said(Service service) =>
            service.Type is GenericTypeDefinition or ClrTypeSymbol { Type.IsGenericTypeDefinition: true } ? Generic(service.Type) : service.Text;
    }

    /// <summary>The program's functions that <paramref name="function"/> gives a service collection to: the blocks it includes, or uses.</summary>
    private static IEnumerable<BoundFunction> Included(BoundProgram program, BoundFunction function, Func<BoundNode, bool>? includes) =>
        BoundTreeWalker.DescendantsAndSelf(function.Body).OfType<BoundCallExpression>()
            .Where(c => c.Arguments.Any(a => IsServicesOrBuilder(a.Type) || a.Type is ClrTypeSymbol { Type.Name: "ServiceCollection" }) && (includes is null || includes(c)))
            .Select(c => program.Functions.FirstOrDefault(f => f.Symbol == c.Function)).OfType<BoundFunction>().Distinct();

    /// <summary>Those, and those they include in turn.</summary>
    private static HashSet<BoundFunction> AllIncluded(BoundProgram program, BoundFunction function, Func<BoundNode, bool>? includes = null)
    {
        var all = new HashSet<BoundFunction>();
        var pending = new Queue<BoundFunction>(Included(program, function, includes));
        while (pending.TryDequeue(out var next))
        {
            if (!all.Add(next))
                continue;
            foreach (var further in Included(program, next, null))
                pending.Enqueue(further);
        }
        return all;
    }

    /// <summary>
    /// What a declaration's own clauses register, without <c>many</c>: what a block has instead of what those it includes do. An
    /// open generic is its definition.
    /// </summary>
    private static HashSet<Service> OwnServices(BoundFunction function)
    {
        var many = WithMany(BoundTreeWalker.DescendantsAndSelf(function.Body));
        return [.. BoundTreeWalker.DescendantsAndSelf(function.Body).OfType<BoundClrInvocationExpression>()
            .Where(c => IsClause(c, function) && c.Member.Name.StartsWith("Add", StringComparison.Ordinal) && !many.Contains(c))
            .Select(c => OpenOf(c) is var (open, _) ? new Service(open) : c.TypeArguments.IsEmpty ? null : RegisteredAs(c)).OfType<Service>()];
    }

    /// <summary>The registrations written with <c>many</c>, which are given to a variable that says so (see RegistrationClauses).</summary>
    private static HashSet<BoundClrInvocationExpression> WithMany(IEnumerable<BoundNode> nodes) =>
        [.. nodes.OfType<BoundVariableDeclaration>().Where(d => RegistrationClauses.IsMany(d.Variable.Name))
            .SelectMany(d => BoundTreeWalker.DescendantsAndSelf(d.Initializer!).OfType<BoundClrInvocationExpression>().Take(1))];

    /// <summary>For each function registering services for <paramref name="function"/>, those that a block including it has instead.</summary>
    private static Dictionary<FunctionSymbol, HashSet<Service>> ReplacedIn(BoundProgram program, BoundFunction function, Func<BoundNode, bool>? includes)
    {
        var replaced = new Dictionary<FunctionSymbol, HashSet<Service>>();
        var blocks = AllIncluded(program, function, includes);
        foreach (var block in blocks.Append(function).Where(IsBlock).Distinct())
        {
            var own = OwnServices(block);
            foreach (var included in AllIncluded(program, block).Where(i => i != block))
            {
                if (!replaced.TryGetValue(included.Symbol, out var services))
                    replaced[included.Symbol] = services = [];
                services.UnionWith(own);
            }
        }
        return replaced;
    }

    /// <summary>
    /// What's wrong in a declaration's own clauses that can be read only once the program is bound: a key must be a constant
    /// string, so that what takes it can be checked, and be given once for a service; and what implements an open generic must do so
    /// for any type.
    /// </summary>
    public static void CheckClauses(PluginAnalysis analysis, PluginExpansion expansion, BoundFunction function)
    {
        var words = expansion.Words.OrderBy(w => w.Span.Start).ToList();
        var seen = new HashSet<Service>();
        foreach (var call in BoundTreeWalker.DescendantsAndSelf(function.Body).OfType<BoundClrInvocationExpression>()
                     .Where(c => IsClause(c, function) && !c.Member.Name.StartsWith("Remove", StringComparison.Ordinal)).OrderBy(c => c.SourceSpan!.Value.End))
        {
            var at = ClauseSpan(call, words) ?? expansion.KeywordToken.Span;
            if (OpenOf(call) is var (open, made) && !Conforms(open, made, analysis.Program.IsA))
            {
                analysis.ReportError(expansion.File, at, $"{Generic(made)} isn't {A(made is GenericTypeDefinition { TypeParameters: var parameters } && parameters.Length == Arity(open) ? Construct(open, [.. parameters]).Name : Generic(open))}: " +
                    "what implements an open generic has to for any type, with the same type parameters in the same order.");
            }
            if (!IsKeyed(call) || call.TypeArguments.IsEmpty)
                continue;
            if (RegisteredAs(call) is not { } service)
            {
                if (KeyArgument(call) is { } key && key.Type != TypeSymbol.Error)
                    analysis.ReportError(expansion.File, key.SourceSpan ?? at, "A service's key is a constant string, written out or a 'const', so that what takes it can be checked.");
            }
            else if (!seen.Add(service))
            {
                analysis.ReportError(expansion.File, at, $"'{service.Text}' is already registered; a later registration would replace it.");
            }
        }
    }

    private static string A(string name) => $"{("AEIOU".Contains(name[0]) ? "an" : "a")} {name}";

    /// <summary>An open generic as its own declaration writes it, `SqlRepository<T>`.</summary>
    private static string Generic(TypeSymbol definition) => definition switch
    {
        GenericTypeDefinition generic => generic.SelfType.Name,
        ClrTypeSymbol clr => $"{clr.Type.Name.Split('`')[0]}<{string.Join(", ", clr.Type.GetGenericArguments().Select(a => a.Name))}>",
        _ => definition.Name,
    };

    /// <summary>What a registration's call spans as written, from its lifetime's word.</summary>
    private static TextSpan? ClauseSpan(BoundClrInvocationExpression call, List<Token> words) =>
        call.SourceSpan is not { } span ? null
        : RegistrationClauses.LifetimeBefore(span.End, words) is { } word ? TextSpan.FromBounds(word.Span.Start, span.End) : span;

    /// <summary>Whether a clause became this call: it spans from its declaration's keyword, unlike one the program writes.</summary>
    private static bool IsClause(BoundClrInvocationExpression call, BoundFunction function) =>
        call.SourceSpan is { } span && span.Start == function.Symbol.Declaration?.Span.Start;

    /// <summary>
    /// What's wrong whatever else is registered: a singleton keeping a scoped service, one of many taken as if it were the
    /// only one, one that takes an optional DI can't give, a service registered both with <c>many</c> and without, and one that needs itself. <c>Key</c> tells whether
    /// two are the same mistake, and <c>Call</c> is the registration it's about.
    /// </summary>
    private static IEnumerable<(string Key, BoundClrInvocationExpression? Call, string Message)> Mistakes(Registrations registered, string scope)
    {
        foreach (var made in registered.Made)
        {
            foreach (var (key, message) in NotGiven(made))
                yield return (key, made.Call, message);
            for (int i = 0; i < made.Takes.Length; i++)
            {
                // One that's so for any type is said of the open generic, not of each made from it.
                if (made.Takes.IndexOf(made.Takes[i]) < i || (made.Generic is { } generic && Taking(generic, generic.Takes[i]).Any()))
                    continue;
                foreach (var (key, message) in Taking(made, made.Takes[i]))
                    yield return (key, made.Call, message);
            }

            // .NET doesn't know a trait a type parameter must have, so it would make the class for a type without.
            if (made.Generic is null || made.Implementation.OriginalDefinition is not ClassSymbol { TypeParameters: var parameters })
                continue;
            var map = TypeSubstitution.MapFor(made.Implementation);
            foreach (var (parameter, argument) in parameters.Zip(made.Implementation.TypeArguments).Where(p => !HasTypeParameter(p.Second)))
            {
                foreach (var bound in parameter.Constraints.Select(c => TypeSubstitution.Substitute(c, map)).Where(b => !registered.IsA(argument, b)))
                {
                    yield return ($"{made.Service}:{made.Implementation}:{parameter} {bound}", made.Call,
                        $"{made.Service.Text} can't be {A(made.Implementation.Name)}: its {parameter.Name} has to be {A(bound.Name)}, which {argument.Name} isn't.");
                }
            }
        }

        IEnumerable<(string Key, string Message)> Taking(Made made, Service needed)
        {
            var (service, implementation, lifetime, _, _) = made;
            var change = registered.Many.Contains(service) ? implementation.Name : service.Text;
            if (registered.Many.Contains(needed))
            {
                yield return ($"{service}:{implementation}:one {needed}", $"{implementation.Name} takes a {needed.Text}. {OneOfMany(needed)}");
            }
            else if (lifetime == Lifetime.Singleton && Each(needed, registered) is { } item)
            {
                // One made by a factory has no class to name.
                foreach (var scoped in registered.All.Where(r => r.Service == item && r.Lifetime == Lifetime.Scoped).Select(r => r.Implementation?.Name ?? "one of them").Distinct())
                {
                    yield return ($"{service}:{implementation}:{needed}:{scoped}",
                        $"{implementation.Name} is a singleton, but takes every {item.Text}, and {scoped} is scoped: it would keep the first {scope}'s for every other. " +
                        $"Make {change} scoped, or {(scoped == "one of them" ? "that one" : scoped)} a singleton.");
                }
            }
            // .NET registers it as scoped, whatever it's of.
            else if (lifetime == Lifetime.Singleton && needed.Type is ClrTypeSymbol { Type: { Name: "IOptionsSnapshot`1", Namespace: "Microsoft.Extensions.Options" } })
            {
                var options = needed.Type.TypeArguments[0].Name;
                yield return ($"{service}:{implementation}:{needed}",
                    $"{implementation.Name} is a singleton, but takes an {needed.Text}, which is scoped: it would keep the first {scope}'s for every other. " +
                    $"Take an IOptionsMonitor<{options}>, whose CurrentValue is always the latest.");
            }
            else if (lifetime == Lifetime.Singleton && IsOwnType(needed.Type) && registered.Services.GetValueOrDefault(needed, Lifetime.Unknown) == Lifetime.Scoped)
            {
                yield return ($"{service}:{implementation}:{needed}",
                    $"{implementation.Name} is a singleton, but takes {needed.Text}, which is scoped: it would keep the first {scope}'s for every other. " +
                    $"Make {change} scoped, or {needed.Text} a singleton.");
            }
        }

        // In one declaration's own clauses, it's reported as they're read.
        foreach (var service in registered.Many)
        {
            var clauses = registered.All.Where(r => r.Service == service && r.Clause is not null).ToList();
            if (clauses.Any(m => m.IsMany && clauses.Any(one => !one.IsMany && one.Clause != m.Clause)))
                yield return ($"{service}:many", null, $"{service.Text} is registered both with 'many' and without: write it in each, or in none.");
        }

        // One through open generics is the same for every type they're made for.
        var cycles = new HashSet<string>();
        foreach (var cycle in Cycles(registered))
        {
            var key = string.Join(",", cycle.Skip(1).Select(m => m.IsGeneric || m.Generic is not null
                ? $"{m.Service.Type.OriginalDefinition}<>:{m.Implementation.OriginalDefinition}" : $"{m.Service}:{m.Implementation}").Order(StringComparer.Ordinal));
            if (!cycles.Add(key))
                continue;
            yield return (key, cycle[0].Call,
                $"{cycle[0].Service.Text} can't be made, as it needs itself: {string.Join(" → ", cycle.Select(m => m.Text))}. " +
                "Take one of them out of a constructor: give it to the method that uses it, or move what both need to another class.");
        }
    }

    /// <summary>Why a parameter can't be one of a service registered with <c>many</c>: .NET would give the last registered.</summary>
    public static string OneOfMany(Service service) =>
        $"{service.Text} is registered with 'many', so there can be several: take an IEnumerable<{service.Text}>.";

    /// <summary>
    /// The service whose every registration <paramref name="service"/>, an <c>IEnumerable&lt;Handler&gt;</c>, is given (those with its
    /// key, if it's asked for with one); null if it's another type, or registered itself.
    /// </summary>
    private static Service? Each(Service service, Registrations registered) =>
        service.Type is ClrTypeSymbol { Type: var definition } && definition == typeof(IEnumerable<>) && service.Type.TypeArguments is [var item] &&
        !registered.Services.ContainsKey(service) ? new Service(item, service.Key) : null;

    /// <summary>
    /// What DI makes to give a parameter that takes <paramref name="service"/>: every class registered for the service, for an
    /// <c>IEnumerable</c> of it, and one otherwise. Nothing for one registered in more than one way, as which is used depends
    /// on their order, which isn't known here; nor for one given as a value or made by a factory, whose needs aren't seen.
    /// </summary>
    private static IEnumerable<Made> MadeFor(Service service, Registrations registered)
    {
        if (Each(service, registered) is { } item)
            return registered.Made.Where(m => m.Service == item && !m.IsGeneric);
        return IsOnlyWay(service, registered) ? Ways(service, registered).Take(1) : [];
    }

    private static bool IsOnlyWay(Service service, Registrations registered) =>
        !registered.Given.Contains(service) && Ways(service, registered).Select(m => m.Implementation).Distinct().Count() == 1;

    /// <summary>The classes that may be made for a service taken by itself: not an open generic's, where there's one with its arguments.</summary>
    private static IEnumerable<Made> Ways(Service service, Registrations registered) =>
        registered.Made.Where(m => m.Service == service && !m.IsGeneric && m.Generic is not null == registered.FromOpen.Contains(service));

    /// <summary>A step on the way to what's missing: a class DI makes, or (<c>Made</c> null) the service nothing registers.</summary>
    public sealed record Step(Service Service, Made? Made)
    {
        public string Text => Made?.Text ?? Service.Text;
    }

    /// <summary>
    /// What's missing before <paramref name="service"/> can be made, as the path to it: itself, if nothing registers it, or
    /// `Reminder, Clock` where it takes a Clock nothing does. Null if there's nothing missing that can be seen.
    /// </summary>
    public static List<Step>? MissingFor(Service service, Registrations registered)
    {
        var seen = new HashSet<Made>(ReferenceEqualityComparer.Instance);
        return Find(service);

        List<Step>? Find(Service wanted)
        {
            if (Each(wanted, registered) is null)
            {
                if (!IsOwnType(wanted.Type))
                    return null;
                if (!registered.Has(wanted))
                    return [new Step(wanted, null)];
            }
            return MadeFor(wanted, registered).Select(In).FirstOrDefault(p => p is not null);
        }

        List<Step>? In(Made made) =>
            seen.Add(made) && made.Takes.Select(Find).FirstOrDefault(p => p is not null) is { } path ? [new Step(made.Service, made), .. path] : null;
    }

    /// <summary>
    /// What a class DI makes takes that nothing registers. Of one made from an open generic, not what's missing for any type, which is
    /// said of the generic; and of the generic, not what's registered for some types (a `Validator<Order>`, where it takes a `Validator<T>`).
    /// </summary>
    private static IEnumerable<Service> MissingFrom(Made made, Registrations registered)
    {
        for (int i = 0; i < made.Takes.Length; i++)
        {
            if (IsMissing(made.Takes[i]) && !(made.Generic is { } generic && IsMissing(generic.Takes[i])))
                yield return made.Takes[i];
        }

        bool IsMissing(Service service) => IsOwnType(service.Type) && !registered.Has(service) &&
            !(HasTypeParameter(service.Type) && registered.Services.Keys.Any(s => s.Key == service.Key && s.Type.OriginalDefinition == service.Type.OriginalDefinition));
    }

    /// <summary>
    /// The classes DI makes, each with the first thing its own constructor takes that nothing registers; not one that
    /// another registration may be used instead of (see <see cref="MadeFor"/>).
    /// </summary>
    public static IEnumerable<(Made Made, Service Missing)> Lacking(Registrations registered)
    {
        foreach (var made in registered.Made.DistinctBy(m => (m.Service, m.Implementation)).OrderBy(m => m.Text, StringComparer.Ordinal))
        {
            bool isUsed = made.IsGeneric
                ? registered.Open.Where(o => o.Service == made.Service.Type.OriginalDefinition).ToList() is [_] or [{ IsMany: true }, ..]
                : registered.Many.Contains(made.Service) || IsOnlyWay(made.Service, registered);
            if (isUsed && MissingFrom(made, registered).ToList() is [var missing, ..])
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
        var done = new HashSet<(Service, TypeSymbol)>();
        // By name, as what's registered isn't in the order it's written; an open generic's own first, as it's said of any type.
        foreach (var made in registered.Made.OrderBy(m => !m.IsGeneric).ThenBy(m => m.Text, StringComparer.Ordinal))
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

    public static string Missing(Token owner, Service service, Registrations registered, string why) =>
        OtherKeys(service, registered) ??
        $"{owner.Text} registers no {service.Text}, but {why}: add 'singleton {service.Text};' (or scoped, or transient) to it, or to a services block it names.";

    /// <summary>
    /// Where a service isn't registered as it's asked for, but its type is with other keys (a key misspelt, or left out), or with
    /// none: which. <paramref name="saying"/> is how to ask for one with a key.
    /// </summary>
    public static string? OtherKeys(Service service, Registrations registered, Func<string, string>? saying = null)
    {
        var registeredAs = registered.Services.Keys.Where(s => s.Type == service.Type && s != service).ToList();
        var keys = registeredAs.Where(s => s.Key is not null).Select(s => s.Key!).Order(StringComparer.Ordinal).ToList();
        if (registeredAs.Count == 0)
            return null;
        if (service.Key is null)
            return $"{service.Text} is registered only with a key, {List([.. keys.Select(Quoted)], "or")}: say which, with {(saying ?? (key => $"[FromKeyedServices({key})]"))(Quoted(keys[0]))}.";
        var others = keys.Select(Quoted).ToList();
        if (registeredAs.Count > keys.Count)
            others.Add("one with no key");
        return $"No {service.Type.Name} is registered as {Quoted(service.Key)}; there {(others.Count == 1 ? "is" : "are")} {List(others, "and")}.";

        static string Quoted(string key) => $"\"{key}\"";
        static string List(List<string> items, string last) => items.Count == 1 ? items[0] : $"{string.Join(", ", items[..^1])} {last} {items[^1]}";
    }

    /// <summary>The function a declaration's expansion became.</summary>
    public static BoundFunction? FunctionOf(PluginAnalysis analysis, PluginExpansion expansion) =>
        analysis.Program.Functions.FirstOrDefault(f => expansion.Result.Any(r => ReferenceEquals(r, f.Symbol.Declaration)));

    /// <summary>
    /// Registrations in <paramref name="function"/> and the Piper functions it calls: a generic .NET call given the
    /// service collection registers its type arguments; an authentication builder's Add… adds a scheme.
    /// </summary>
    /// <param name="includes">Which calls in <paramref name="function"/> itself to read; all of them, if null.</param>
    private static void Collect(BoundProgram program, BoundFunction function, Registrations registered, HashSet<FunctionSymbol> visited, Func<BoundNode, bool>? includes = null)
    {
        if (!visited.Add(function.Symbol))
            return;
        var nodes = BoundTreeWalker.DescendantsAndSelf(function.Body).ToList();
        var many = WithMany(nodes);
        // One of `many` isn't replaced: registering it both ways is a mistake.
        var replaced = registered.Replaced.GetValueOrDefault(function.Symbol);
        bool IsReplaced(Service service, BoundClrInvocationExpression call) => replaced is not null && replaced.Contains(service) && !many.Contains(call);
        foreach (var node in nodes.Where(n => includes is null || includes(n)))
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
                    // What's removed is only what a block then registers itself (see Replaced), or the program does by hand.
                    if (member.Name.StartsWith("Remove", StringComparison.Ordinal))
                        break;
                    if (OpenOf(invocation) is var (open, madeAs))
                    {
                        if (IsReplaced(new Service(open), invocation))
                            break;
                        bool conforms = Conforms(open, madeAs, registered.IsA);
                        var made = conforms && madeAs is ClassSymbol generic
                            ? new Made(new Service(Construct(open, [.. generic.TypeParameters])), generic.SelfType, LifetimeOf(member.Name), Takes(generic.SelfType, generic), invocation) { IsGeneric = true }
                            : null;
                        registered.Open.Add(new OpenRegistration(open, madeAs, conforms, LifetimeOf(member.Name), many.Contains(invocation), IsClause(invocation, function) ? function : null, invocation, made));
                        if (made is not null)
                            registered.Made.Add(made);
                        break;
                    }
                    if (parameters.Any(p => p.ParameterType == typeof(Type) || p.ParameterType.Name == "ServiceDescriptor"))
                        registered.MayBeHidden = true;
                    if (invocation.TypeArguments.IsEmpty)
                        break;
                    var lifetime = LifetimeOf(member.Name);
                    if (RegisteredAs(invocation) is not { } service)
                    {
                        registered.UnknownKeys.Add(invocation.TypeArguments[0]);
                        break;
                    }
                    if (IsReplaced(service, invocation))
                        break;
                    if (service.Key is not null)
                        registered.Services.TryAdd(service, lifetime);
                    else
                    {
                        foreach (var type in invocation.TypeArguments)
                            registered.Services.TryAdd(new Service(type), lifetime);
                    }
                    // Made by DI itself (no factory, no instance): AddSingleton<Store>() or AddSingleton<Clock, SystemClock>().
                    bool isMade = invocation.Arguments.Length == (service.Key is null ? 1 : 2);
                    if (lifetime != Lifetime.Unknown && isMade &&
                        invocation.TypeArguments[^1].OriginalDefinition is ClassSymbol implementation)
                        registered.Made.Add(new Made(service, invocation.TypeArguments[^1], lifetime, Takes(invocation.TypeArguments[^1], implementation), invocation));
                    else if (lifetime != Lifetime.Unknown)
                        registered.Given.Add(service);
                    // A TryAdd… may add nothing.
                    if (lifetime != Lifetime.Unknown && member.Name.StartsWith("Add", StringComparison.Ordinal))
                    {
                        registered.All.Add(new Registration(service, invocation.TypeArguments.Length > 1 || isMade ? invocation.TypeArguments[^1] : null,
                            lifetime, many.Contains(invocation), IsClause(invocation, function) ? function : null));
                        if (many.Contains(invocation))
                            registered.Many.Add(service);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// What a class's constructor takes, as the type made: `Uses<int>`, of a `class Uses<T>(repo: Repo<T>)`, takes a `Repo<int>`.
    /// A parameter with a default isn't needed, and one whose key can't be read isn't known.
    /// </summary>
    private static ImmutableArray<Service> Takes(TypeSymbol made, ClassSymbol definition) =>
        [.. definition.Parameters.Where(p => p.Default is null).Select(p => Taken(p, TypeSubstitution.Substitute(p.Type, TypeSubstitution.MapFor(made)))).OfType<Service>()];

    /// <summary>
    /// What a parameter is given, with the key its <c>[FromKeyedServices("fast")]</c> says. Null where that isn't a string: with none,
    /// it's the key of what takes it.
    /// </summary>
    private static Service? Taken(VariableSymbol parameter, TypeSymbol type)
    {
        if (parameter.Attributes.FirstOrDefault(a => a.Type.Name is "FromKeyedServicesAttribute" or "FromKeyedServices") is not { } keyed)
            return new Service(type);
        return keyed.Arguments is [var key] && ConstantString(key) is { } text ? new Service(type, text) : null;
    }

    private static string? ConstantString(BoundExpression expression) => expression switch
    {
        BoundConversionExpression conversion => ConstantString(conversion.Expression),
        BoundLiteralExpression { Value: string text } => text,
        _ => null,
    };

    /// <summary>What a generic call registers, or asks a provider for, with its key; null for a key that isn't a constant string.</summary>
    public static Service? RegisteredAs(BoundClrInvocationExpression call) =>
        !IsKeyed(call) ? new Service(call.TypeArguments[0])
        : KeyArgument(call) is { } argument && ConstantString(argument) is { } key ? new Service(call.TypeArguments[0], key)
        : null;

    private static bool IsKeyed(BoundClrInvocationExpression call) => call.Member.Name.Contains("Keyed", StringComparison.Ordinal);

    /// <summary>The argument given as .NET's <c>serviceKey</c>, as it's written.</summary>
    private static BoundExpression? KeyArgument(BoundClrInvocationExpression call)
    {
        int index = call.Member is MethodInfo method ? Array.FindIndex(method.GetParameters(), p => p.Name == "serviceKey") : -1;
        if (index < 0 || index >= call.Arguments.Length)
            return null;
        return Unconverted(call.Arguments[index]);
    }

    private static BoundExpression Unconverted(BoundExpression expression) =>
        expression is BoundConversionExpression { Expression: var converted } ? Unconverted(converted) : expression;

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

    /// <summary>Each parameter as written, with the service it takes; not one whose key can't be read.</summary>
    public static IEnumerable<(LambdaParameterSyntax Parameter, Service Service)> Services(LambdaExpressionSyntax syntax, BoundLambdaExpression lambda)
    {
        foreach (var (parameter, _) in Parameters(syntax, lambda))
        {
            var bound = lambda.Parameters.First(p => p.Name == parameter.Name.Text);
            if (Taken(bound, bound.Type) is { } service)
                yield return (parameter, service);
        }
    }

    /// <summary>A class or trait of the program's own, which a handler can only get from DI (a record is a request's body).</summary>
    public static bool IsOwnService(TypeSymbol type) => type.OriginalDefinition is ClassSymbol || type.IsTrait;

    /// <summary>A class, trait or record of the program's own.</summary>
    public static bool IsOwnType(TypeSymbol type) => IsOwnService(type) || type.OriginalDefinition is RecordSymbol;
}
