using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Plugins.Shared;

/// <summary>
/// Reads the registrations a <c>services</c> block, a <c>server</c> or a <c>host</c> writes, and reports a service one of
/// them registers twice, as .NET would give the later without a word:
/// <code>
/// registration = ( "singleton" | "scoped" | "transient" ) [ "many" ] openableType [ "[" expression "]" ] [ "=>" openableType | "=" expression ] ";" ;
/// </code>
/// A key in brackets, <c>singleton Cache["fast"] =&gt; MemoryCache;</c>, tells several of a service apart, each taken by its own with
/// <c>[FromKeyedServices("fast")]</c>. Its value is known once the program is bound: see ServiceChecks.CheckClauses.
/// An open generic, <c>scoped Repository&lt;&gt; =&gt; SqlRepository&lt;&gt;;</c>, registers every <c>Repository&lt;T&gt;</c>.
/// With <c>many</c>, a service has as many implementations as are written, taken as an <c>IEnumerable&lt;Handler&gt;</c>.
/// <paramref name="services"/> is the service collection in the code written. This file is compiled into the three plugins.
/// </summary>
internal sealed class RegistrationClauses(string services)
{
    private const string Removal = "Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions";

    /// <summary>
    /// For each service registered (not one of <c>many</c>), a statement removing what's registered for it already: what a
    /// <c>services</c> block does before its own registrations, so that they replace those of the blocks it includes.
    /// </summary>
    public List<StatementSyntax> Replacing { get; } = [];

    private const string Many = "many";

    // The extension methods are called through their class, so the code works whatever the user's file imports.
    private const string Registrations = "Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions";

    private static readonly Dictionary<string, string> Lifetimes = new()
    {
        ["singleton"] = "AddSingleton",
        ["scoped"] = "AddScoped",
        ["transient"] = "AddTransient",
    };

    /// <summary>What <c>many</c> means, for hover and completion.</summary>
    public static KeyValuePair<string, string> ManyWord { get; } = new(Many,
        "One of several implementations of a service, a line for each: `singleton many Handler => AuditHandler;`. What uses them takes an `IEnumerable<Handler>`, in the order they're registered.");

    private readonly Dictionary<string, (Token Lifetime, bool IsMany)> _registered = [];

    public static bool IsLifetime(Token token) => token.Kind == TokenKind.Identifier && Lifetimes.ContainsKey(token.Text);

    /// <summary>Reads a registration, from its lifetime (see <see cref="IsLifetime"/>) to its <c>;</c>.</summary>
    public StatementSyntax Read(PluginParser p)
    {
        var lifetime = p.ReadWord();
        var method = Lifetimes[lifetime.Text];
        // A type can be called `many` too: then what follows it isn't another.
        bool isMany = p.AtWord(Many) &&
            p.Peek(1).Kind is not (TokenKind.FatArrow or TokenKind.Equals or TokenKind.Semicolon or TokenKind.Less or TokenKind.Dot or TokenKind.OpenBracket);
        if (isMany)
            p.ReadWord();

        var service = p.ParseOpenableType();
        bool isOpen = IsOpen(service);
        var key = TypeText(service);
        // `Cache["fast"]`: read here, as `Cache[]` is an array type.
        ExpressionSyntax? serviceKey = null;
        if (p.Current.Kind == TokenKind.OpenBracket)
        {
            p.NextToken();
            serviceKey = p.ParseExpression();
            p.Expect(TokenKind.CloseBracket);
            if (isOpen)
            {
                p.Report(service.Span, "An open generic can't have a key: register each type that needs one, with its type arguments.");
                serviceKey = null;
            }
            else
                method = method.Replace("Add", "AddKeyed", StringComparison.Ordinal);
        }

        if (serviceKey is not null)
        {
            if (isMany)
                p.Report(service.Span, "A service registered with 'many' can't have a key: 'many' is for taking them all, and a key for taking one.");
        }
        else if (!_registered.TryGetValue(key, out var first))
            _registered[key] = (lifetime, isMany);
        else if (first.IsMany != isMany)
            p.Report(service.Span, $"'{key}' is registered both with 'many' and without: write it in each, or in none.");
        else if (!isMany)
            p.Report(service.Span, $"'{key}' is already registered (as {first.Lifetime.Text}); a later registration would replace it. To have several, write 'many' in each: '{lifetime.Text} many {key}'.");

        if (!isMany)
        {
            Replacing.Add(serviceKey is not null ? p.Template.Statement($"{Removal}.RemoveAllKeyed<$service>({services}, $key);", ("service", service), ("key", serviceKey))
                : p.Template.Statement(isOpen ? $"{Removal}.RemoveAll({services}, typeof($service));" : $"{Removal}.RemoveAll<$service>({services});", ("service", service)));
        }

        string call;
        var parts = new List<(string, object)> { ("service", service) };
        var given = services;
        if (serviceKey is not null)
        {
            parts.Add(("key", serviceKey));
            given += ", $key";
        }
        if (p.Current.Kind == TokenKind.FatArrow)
        {
            // `singleton Clock => SystemClock;`: the service, and the type that implements it.
            p.NextToken();
            var implementation = p.ParseOpenableType();
            if (IsOpen(implementation) != isOpen)
            {
                p.Report(implementation.Span, isOpen
                    ? $"'{key}' is for any type, so what implements it is written the same way: '{TypeText(implementation, named: true)}{key[key.IndexOf('<')..]}'."
                    : $"'{TypeText(implementation)}' is for any type, but '{key}' is one: write its type arguments.");
                call = isOpen ? $"{Registrations}.{method}({given}, typeof($service))" : $"{Registrations}.{method}<$service>({given})";
            }
            else
            {
                parts.Add(("implementation", implementation));
                call = isOpen
                    ? $"{Registrations}.{method}({given}, typeof($service), typeof($implementation))"
                    : $"{Registrations}.{method}<$service, $implementation>({given})";
            }
        }
        else if (p.Current.Kind == TokenKind.Equals)
        {
            // `singleton Greeter = Greeter("Hello");` (made when first needed), or a factory taking the service provider.
            var equals = p.NextToken();
            var value = p.ParseExpression();
            if (isOpen)
                p.Report(TextSpan.FromBounds(equals.Span.Start, value.Span.End), $"'{key}' is for any type, so .NET makes each itself: write '=>' and the class that implements it.");
            var factory = value is LambdaExpressionSyntax { Parameters.Length: 1 } written
                ? written
                : (LambdaExpressionSyntax)p.Template.Expression("$provider => $value", ("provider", p.FreshName("provider")), ("value", value));
            // .NET gives a keyed service's factory its key too, which is written beside it.
            if (!isOpen)
                parts.Add(("factory", serviceKey is null ? factory
                : factory with { Parameters = factory.Parameters.Add(new LambdaParameterSyntax(factory.Parameters[0].Span, p.FreshName("key"), null)) }));
            call = isOpen ? $"{Registrations}.{method}({given}, typeof($service))" : $"{Registrations}.{method}<$service>({given}, $factory)";
        }
        else
        {
            call = isOpen ? $"{Registrations}.{method}({given}, typeof($service))" : $"{Registrations}.{method}<$service>({given})";
        }

        // .NET keeps every registration, so `many` changes only what's checked: the variable's name tells the checks,
        // which see the program and not another plugin's syntax (see IsMany).
        if (isMany)
        {
            parts.Add((Many, p.FreshName(Many)));
            call = $"let ${Many} = {call}";
        }
        var statement = p.Template.Statement(call + ";", [.. parts]);
        p.Expect(TokenKind.Semicolon);
        return statement;
    }

    /// <summary>Whether a variable is the one a registration with <c>many</c> is written with.</summary>
    public static bool IsMany(string variable) => variable.StartsWith($"__{Many}_", StringComparison.Ordinal);

    /// <summary>The lifetime a registration ending at <paramref name="end"/> starts with, among its construct's words, in order.</summary>
    public static Token? LifetimeBefore(int end, IEnumerable<Token> words) => words.LastOrDefault(w => w.Span.Start < end && w.Text != Many);

    private static bool IsOpen(TypeSyntax type) => type is NamedTypeSyntax { OpenArity: > 0 };

    /// <summary>How a type is written, to tell registrations of the same service apart; <paramref name="named"/>, without its arguments.</summary>
    private static string TypeText(TypeSyntax type, bool named = false) => type switch
    {
        NamedTypeSyntax { OpenArity: var arity and > 0 } open when !named => $"{TypeText(open, named: true)}<{new string(',', arity - 1)}>",
        NamedTypeSyntax name when named => string.Join(".", name.Qualifier.Select(q => q.Text).Append(name.Name.Text)),
        NamedTypeSyntax name => TypeText(name, named: true) + (name.TypeArguments.IsEmpty ? "" : $"<{string.Join(", ", name.TypeArguments.Select(a => TypeText(a)))}>"),
        _ => type.ToString(),
    };
}
