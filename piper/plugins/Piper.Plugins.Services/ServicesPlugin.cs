using Piper.Plugins;
using Piper.Plugins.Shared;
using Piper.Syntax;

namespace Piper.Plugins.Services;

/// <summary>
/// Adds a declaration for dependency injection with Microsoft.Extensions.DependencyInjection, rewritten into a function
/// of ordinary Piper: <c>services Name { singleton Clock => SystemClock; … }</c> becomes
/// <c>fn Name(services: IServiceCollection) => IServiceCollection</c>. It works in any program: a console app builds a
/// provider from it (<c>Name(ServiceCollection()).BuildServiceProvider()</c>), and an ASP.NET Core app passes it
/// <c>builder.Services</c>. The plugin asks for the Microsoft.Extensions.DependencyInjection package, so a program using
/// it needn't. It also checks what DI would only find when the program runs, or never: a service registered
/// twice, a singleton keeping a scoped service, and a service that needs itself.
/// </summary>
public sealed class ServicesPlugin : IPiperPlugin
{
    private const string DependencyInjection = "Microsoft.Extensions.DependencyInjection";

    public string Name => "services";

    /// <summary>
    /// The DI package, for .NET 10. An ASP.NET Core program has it already, as part of its framework, whose version
    /// wins when it's newer.
    /// </summary>
    public IReadOnlyDictionary<string, string> Packages { get; } = new Dictionary<string, string> { [DependencyInjection] = "10.0.0" };

    public IReadOnlyList<PluginKeyword> Keywords { get; } =
    [
        new DeclarationKeyword("services", Services)
        {
            Description = "Declares services for dependency injection, as `fn Name(services: IServiceCollection) => IServiceCollection`. " +
                          "A console program builds a provider with `Name(ServiceCollection()).BuildServiceProvider()`; a web one passes `builder.Services`.",
            Snippet = "services ${1:AppServices} {\n\tsingleton ${2:Clock} => ${3:SystemClock};\n\t$0\n}",
            Words = new Dictionary<string, string>
            {
                ["singleton"] = "One instance, made when it's first needed and shared by everything: `AddSingleton`.",
                ["scoped"] = "One instance per scope, such as a web request: `AddScoped`.",
                ["transient"] = "A new instance each time it's asked for: `AddTransient`.",
                [RegistrationClauses.ManyWord.Key] = RegistrationClauses.ManyWord.Value,
            },
        },
    ];

    /// <summary>
    /// Warns about a singleton whose class isn't shareable (one instance, used by every request at once), and reports one that
    /// keeps a scoped service, and a service that needs itself; and, where the program builds a provider, what it couldn't make.
    /// </summary>
    public void Analyze(PluginAnalysis analysis)
    {
        foreach (var expansion in analysis.Expansions)
        {
            if (analysis.Program.Functions.FirstOrDefault(f => expansion.Result.Any(r => ReferenceEquals(r, f.Symbol.Declaration))) is { } function)
            {
                SingletonChecks.Check(analysis, expansion, function);
                ServiceChecks.CheckClauses(analysis, expansion, function);
                ServiceChecks.CheckBlock(analysis, expansion, function);
            }
        }
        ProviderChecks.Check(analysis);
    }

    /// <summary>
    /// services     = "services" IDENT "{" { registration } "}" ;
    /// registration: see RegistrationClauses, which a <c>server</c> and a <c>host</c> read theirs with too.
    /// </summary>
    private static IEnumerable<DeclarationSyntax> Services(PluginParser p)
    {
        var name = p.Expect(TokenKind.Identifier);
        p.Expect(TokenKind.OpenBrace);

        var registrations = new List<StatementSyntax>();
        var clauses = new RegistrationClauses("services");
        while (p.Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
        {
            if (RegistrationClauses.IsLifetime(p.Current))
            {
                registrations.Add(clauses.Read(p));
                continue;
            }
            p.Report(p.Current.Span, "Expected 'singleton', 'scoped' or 'transient'.");
            SkipClause(p);
        }
        p.Expect(TokenKind.CloseBrace);

        return p.Template.Declarations(
            $"fn $name(services: {DependencyInjection}.IServiceCollection) => {DependencyInjection}.IServiceCollection {{ $registrations; services }}",
            ("name", name), ("registrations", registrations));
    }

    /// <summary>Skips to the end of a clause that can't be read: past its `;`, or up to the block's `}`.</summary>
    private static void SkipClause(PluginParser p)
    {
        int depth = 0;
        while (p.Current.Kind != TokenKind.EndOfFile)
        {
            var token = p.Current;
            if (token.Kind == TokenKind.CloseBrace && depth == 0)
                return;
            p.NextToken();
            if (token.Kind == TokenKind.OpenBrace)
                depth++;
            else if (token.Kind == TokenKind.CloseBrace)
                depth--;
            else if (token.Kind == TokenKind.Semicolon && depth == 0)
                return;
        }
    }
}
