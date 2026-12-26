using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The services plugin (plugins/Piper.Plugins.Services): what `services` becomes and checks, without the web. The plugin
/// is loaded from its build output, as a program's piper.json would load it, and the program is bound against just the
/// package it asks for (restored from nuget.org the first time, then from the local cache). samples/services runs it.
/// </summary>
public class ServicesPluginTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Services = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(), ["Piper.Plugins.Services/bin/plugin/Piper.Plugins.Services.dll"]);
        Assert.Empty(errors);
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Directory.CreateTempSubdirectory("piper-services-").FullName,
            plugins.SelectMany(p => p.Packages).ToImmutableDictionary(), [.. plugins.SelectMany(p => p.Frameworks)], []);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private static CompilationResult Compile(string text) =>
        Compilation.Compile([new SourceText(text, "main.piper")],
            new CompilationOptions { Plugins = Services.Value.Plugins, References = Services.Value.References });

    private const string Types = """
        trait Clock { fn Now() => string; }
        record FixedClock(time: string);
        extend FixedClock: Clock { fn Now() => string = this.time; }
        class Report(clock: Clock) { fn Text() => string = $"at {clock.Now()}"; }
        """;

    /// <summary>The one error <paramref name="text"/> has, which must be the plugin's, at <paramref name="at"/>.</summary>
    private static void AssertPluginError(string text, string at, string message)
    {
        var error = Assert.Single(Compile(text).Diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains(message, error.Message);
        Assert.Equal(text.IndexOf(at, StringComparison.Ordinal), error.Span.Start);
    }

    [Fact]
    public void It_needs_the_dependency_injection_package_and_no_web_framework()
    {
        var plugin = Assert.Single(Services.Value.Plugins);
        Assert.Empty(plugin.Frameworks);
        Assert.Contains("Microsoft.Extensions.DependencyInjection", plugin.Packages.Keys);
    }

    [Fact]
    public void Services_become_a_function_a_console_program_builds_a_provider_from()
    {
        var result = Compile(Types + """

            services Registrations {
                singleton Clock = FixedClock("noon");
                scoped FixedClock = provider => FixedClock("later");
                transient Report;
            }
            fn Main() {
                let provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(
                    Registrations(Microsoft.Extensions.DependencyInjection.ServiceCollection()));
                let report = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Report>(provider);
                PrintLine(report.Text());
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        Assert.Contains("ServiceCollectionServiceExtensions.AddTransient<Report>(services)", result.CSharp);

        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("at noon", run.Output.Trim());
    }

    [Fact]
    public void Dependency_injection_takes_traits_as_type_arguments_without_the_plugin_s_syntax()
    {
        var result = Compile(Types + """

            fn Main() {
                let services = Microsoft.Extensions.DependencyInjection.ServiceCollection();
                Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Clock>(services, FixedClock("noon"));
                Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddTransient<Report>(services);
                let provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
                PrintLine(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Report>(provider).Text());
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("at noon", run.Output.Trim());
    }

    [Fact]
    public void A_service_registered_twice_is_reported()
    {
        AssertPluginError(Types + """

            services Registrations {
                singleton Clock = FixedClock("noon");
                scoped Clock = FixedClock("later");
            }
            fn Main() {}
            """, "Clock = FixedClock(\"later\")", "'Clock' is already registered (as singleton)");
    }

    /// <summary>
    /// What's wrong wherever the block is used is an error at the registration to change. What's missing isn't, as the
    /// block may be only part of what's registered.
    /// </summary>
    [Theory]
    [InlineData("scoped Session; transient Report; singleton Cache;", "singleton Cache", "Cache is a singleton, but takes Session, which is scoped: it would keep the first scope's for every other. Make Cache scoped, or Session a singleton.")]
    [InlineData("scoped Session; singleton Store => Cache;", "singleton Store => Cache", "Make Store scoped, or Session a singleton.")]
    [InlineData("scoped Session = Session(); singleton Cache;", "singleton Cache", "Cache is a singleton, but takes Session")]
    [InlineData("singleton Orders; transient Billing;", "transient Billing", "Billing can't be made, as it needs itself: Billing → Orders → Billing.")]
    [InlineData("singleton Clock => Loud;", "singleton Clock => Loud", "Clock can't be made, as it needs itself: Clock (Loud) → Clock (Loud).")]
    [InlineData("singleton Cache; singleton Orders; transient Report;", null, null)]
    [InlineData("scoped Session; scoped Cache; transient Store => Cache;", null, null)]
    [InlineData("scoped Session; singleton Cache = provider => Cache(Session());", null, null)]
    public void A_block_is_checked_for_what_is_wrong_wherever_its_used(string registrations, string? at, string? message)
    {
        var text = Types + $$"""

            class Session() { }
            trait Store { }
            class Cache(session: Session): Store { }
            class Orders(billing: Billing) { }
            class Billing(orders: Orders) { }
            class Loud(clock: Clock): Clock { fn Now() => string = clock.Now() + "!"; }
            services Registrations { {{registrations}} }
            fn Main() {}
            """;
        if (message is null)
            Assert.Empty(Compile(text).Diagnostics);
        else
            AssertPluginError(text, at!, message);
    }

    private const string Handlers = Types + """

        trait Handler { fn Name() => string; }
        class Audit(): Handler { fn Name() => string = "audit"; }
        class Mail(clock: Clock): Handler { fn Name() => string = $"mail at {clock.Now()}"; }
        class Bus(handlers: System.Collections.Generic.IEnumerable<Handler>) {
            fn Names() => string = string.Join(", ", System.Linq.Enumerable.Select(handlers, h => h.Name()));
        }

        """;

    /// <summary>With `many`, a service has several implementations, from any number of blocks, taken as an IEnumerable in order.</summary>
    [Fact]
    public void A_service_can_have_many_implementations()
    {
        var result = Compile("using Microsoft.Extensions.DependencyInjection;\n" + Handlers + """
            class Other(): Handler { fn Name() => string = "other"; }
            services Basics { singleton Clock = FixedClock("noon"); singleton many Handler => Audit; singleton Bus; }
            services More { transient many Handler => Mail; scoped many Handler = Other(); }
            services None { singleton Bus; }
            fn Main() {
                using let provider = More(Basics(ServiceCollection())).BuildServiceProvider();
                using let scope = provider.CreateScope();
                PrintLine(string.Join(", ", System.Linq.Enumerable.Select(scope.ServiceProvider.GetServices<Handler>(), h => h.Name())));
                using let basic = Basics(ServiceCollection()).BuildServiceProvider();
                PrintLine(basic.GetRequiredService<Bus>().Names());
                using let none = None(ServiceCollection()).BuildServiceProvider();
                PrintLine($"[{none.GetRequiredService<Bus>().Names()}]");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        // Nor is Bus, a singleton, warned about for the IEnumerable it's given.
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.Equal(["audit, mail at noon, other", "audit", "[]"], run.Output.Trim().ReplaceLineEndings("\n").Split('\n'));
    }

    /// <summary>The checks follow an IEnumerable to every implementation, and one taken as if it were the only one is an error.</summary>
    [Theory]
    [InlineData("singleton many Handler => Audit; transient many Handler => Mail; singleton Bus;", null, null)]
    [InlineData("scoped many Handler => Kept; singleton Wrong = Wrong(Audit()); scoped Session; scoped Bus;", null, null)]
    [InlineData("singleton many Handler => Audit; singleton Wrong;", "singleton Wrong", "Wrong takes a Handler. Handler is registered with 'many', so there can be several: take an IEnumerable<Handler>.")]
    [InlineData("singleton many Handler => Audit; scoped many Handler => Kept; singleton Bus;", "singleton Bus", "Bus is a singleton, but takes every Handler, and Kept is scoped: it would keep the first scope's for every other. Make Bus scoped, or Kept a singleton.")]
    [InlineData("scoped many Handler = Audit(); singleton Bus;", "singleton Bus", "takes every Handler, and one of them is scoped: it would keep the first scope's for every other. Make Bus scoped, or that one a singleton.")]
    [InlineData("scoped Session; singleton many Handler => Audit; singleton many Handler => Kept;", "singleton many Handler => Kept", "Kept is a singleton, but takes Session, which is scoped: it would keep the first scope's for every other. Make Kept scoped, or Session a singleton.")]
    [InlineData("singleton Bus; singleton many Handler => Audit; singleton many Handler => Loop;", "singleton Bus", "Bus can't be made, as it needs itself: Bus → Handler (Loop) → Bus.")]
    [InlineData("singleton many Handler => Audit; singleton many Handler => All;", "singleton many Handler => All", "Handler can't be made, as it needs itself: Handler (All) → Handler (All).")]
    [InlineData("singleton many Handler => Audit; singleton Handler => Kept;", "Handler => Kept", "'Handler' is registered both with 'many' and without: write it in each, or in none.")]
    [InlineData("singleton Handler => Audit; scoped Handler => Kept;", "Handler => Kept", "'Handler' is already registered (as singleton); a later registration would replace it. To have several, write 'many' in each: 'scoped many Handler'.")]
    [InlineData("singleton many;", null, null)]
    [InlineData("singleton many = many(); singleton many Handler => Audit;", null, null)]
    public void Many_implementations_are_checked(string registrations, string? at, string? message)
    {
        var text = Handlers + $$"""
            class Session() { }
            class Kept(session: Session): Handler { fn Name() => string = "kept"; }
            class Loop(bus: Bus): Handler { fn Name() => string = "loop"; }
            class All(handlers: System.Collections.Generic.IEnumerable<Handler>): Handler { fn Name() => string = "all"; }
            class Wrong(handler: Handler) { }
            class many() { }
            services Registrations { {{registrations}} }
            fn Main() {}
            """;
        if (message is null)
            Assert.Empty(Compile(text).Diagnostics);
        else
            AssertPluginError(text, at!, message);
    }

    /// <summary>What .NET gives a singleton isn't changed, but what's in it must be safe to share too; and one it's given otherwise may be changed.</summary>
    [Theory]
    [InlineData("singleton Board; singleton Bus2; singleton many Counter;", new[] { "Board is a singleton", "Counter is a singleton" })]
    [InlineData("singleton Bus; singleton Outer2;", new string[0])]
    [InlineData("singleton Listed = Listed(System.Collections.Generic.List<string>());", new[] { "its 'names' holds a IEnumerable<string>" })]
    public void An_injected_enumerable_is_as_shareable_as_whats_in_it(string registrations, string[] messages)
    {
        var result = Compile(Handlers + $$"""
            class Counter() { mut count = 0; fn Add() { count += 1; } }
            class Board(counters: System.Collections.Generic.IEnumerable<Counter>) { }
            class Bus2(handlers: System.Collections.Generic.IEnumerable<Handler>) { }
            class Outer2(bus: Bus) { }
            class Listed(names: System.Collections.Generic.IEnumerable<string>) { }
            services Registrations { {{registrations}} }
            fn Main() {}
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal(messages.Length, result.Diagnostics.Length);
        foreach (var (message, diagnostic) in messages.Zip(result.Diagnostics.OrderBy(d => d.Span.Start)))
            Assert.Contains(message, diagnostic.Message);
    }

    private const string Providers = Types + """

        class Store() { }
        class Left(store: Store) { }
        class Top(left: Left) { }
        class Repo<T>() { }
        class Uses<T>(repo: Repo<T>) { }
        class Greeting(text: string = "hello") { }
        class Keyed([FromKeyedServices("early")] clock: Clock) { fn Text() => string = clock.Now(); }
        class Outer(services: IServiceCollection) { fn Add() { services.AddSingleton<Store>(); } }
        services Lacking { singleton Report; singleton Top; singleton Left; }
        class Every(clocks: System.Collections.Generic.IEnumerable<Clock>) { }
        class Late(store: Store): Clock { fn Now() => string = "late"; }
        services Several { singleton many Clock = FixedClock("noon"); singleton many Clock => Late; singleton Every; }
        services Clocks { singleton Clock = FixedClock("noon"); singleton Store; }
        fn Use(provider: IServiceProvider) { }
        fn Extra(services: IServiceCollection) { services.AddSingleton<Clock>(FixedClock("noon")); }

        """;

    private static CompilationResult CompileProvider(string body, bool test = false) =>
        Compilation.Compile([new SourceText("using System;\nusing Microsoft.Extensions.DependencyInjection;\n" + Providers + (test ? $"fn Main() {{}}\ntest \"t\" {{ {body} }}" : $"fn Main() {{ {body} }}"), "main.piper")],
            new CompilationOptions { Plugins = Services.Value.Plugins, References = Services.Value.References, IncludeTests = test });

    /// <summary>A service the function building the provider asks for, which can't be made, is an error where it's asked for: it could only throw.</summary>
    [Theory]
    [InlineData("let p = Clocks(ServiceCollection()).BuildServiceProvider(); PrintLine(p.GetRequiredService<Report>().Text());", "Report>().T", "Nothing registers Report, so asking for it throws. Add 'singleton Report;'")]
    [InlineData("let p = Clocks(ServiceCollection()).BuildServiceProvider(); using let scope = p.CreateScope(); let _ = scope.ServiceProvider.GetRequiredService<Top>();", "Top>()", "Nothing registers Top")]
    [InlineData("let s = ServiceCollection(); s.AddTransient<Report>(); let _ = s.BuildServiceProvider().GetRequiredService<Report>();", "Report>();", "Report can't be made, so asking for it throws: Report → Clock, which nothing registers.")]
    [InlineData("let s = ServiceCollection(); s.AddTransient<Top>().AddTransient<Left>(); let p = s.BuildServiceProvider(); let get = () => p.GetRequiredService<Top>(); let _ = get();", "Top>();", "Top → Left → Store, which nothing registers.")]
    [InlineData("let s = ServiceCollection(); s.AddSingleton<Uses<int>>(); s.AddSingleton<Repo<string>>(); let _ = s.BuildServiceProvider().GetRequiredService<Uses<int>>();", "Uses<int>>();", "Uses<int> can't be made, so asking for it throws: Uses<int> → Repo<int>, which nothing registers.")]
    [InlineData("let p = Several(ServiceCollection()).BuildServiceProvider(); let _ = p.GetRequiredService<Every>();", "Every>()", "Every can't be made, so asking for it throws: Every → Clock (Late) → Store, which nothing registers.")]
    [InlineData("let p = Several(ServiceCollection()).AddSingleton<Store>().BuildServiceProvider(); let _ = p.GetRequiredService<Clock>();", "Clock>()", "Clock is registered with 'many', so there can be several: ask for them all, with GetServices<Clock>().")]
    public void A_service_that_cant_be_made_is_an_error_where_its_asked_for(string body, string at, string message)
    {
        foreach (var test in new[] { false, true })
        {
            var result = CompileProvider(body, test);
            var error = Assert.Single(result.Diagnostics);
            Assert.Equal("PIP0503", error.Code);
            Assert.Contains(message, error.Message);
            // The whole call, as far as the type asked for.
            var asked = error.Source!.ToString(error.Span);
            Assert.Contains("GetRequiredService<" + at[..at.IndexOf('>')], asked);
        }
    }

    /// <summary>One that isn't asked for there is a warning where the provider is built, at the class lacking something; a test isn't warned.</summary>
    [Fact]
    public void A_service_a_provider_couldnt_make_is_a_warning_where_its_built()
    {
        const string Body = "let p = Lacking(ServiceCollection()).BuildServiceProvider(); Use(p);";
        var warnings = CompileProvider(Body).Diagnostics;
        Assert.All(warnings, d => Assert.Equal("PIP0505", d.Code));
        Assert.Equal(["Left can't be made by this provider, and throws if it's asked for: Left → Store, which nothing registers. (services)",
            "Report can't be made by this provider, and throws if it's asked for: Report → Clock, which nothing registers. (services)"], warnings.Select(d => d.Message));
        Assert.Empty(CompileProvider(Body, test: true).Diagnostics);
        Assert.Equal(["Clock can't be made by this provider, and throws if it's asked for: Clock (Late) → Store, which nothing registers. (services)"],
            CompileProvider("Use(Several(ServiceCollection()).BuildServiceProvider());").Diagnostics.Select(d => d.Message));
        Assert.Contains("Clock can't be made, so asking for it throws: Clock (Late) → Store",
            Assert.Single(CompileProvider("let _ = Several(ServiceCollection()).BuildServiceProvider().GetServices<Clock>();").Diagnostics).Message);
        // One asked for is an error, and not a warning too.
        Assert.Equal(["PIP0503", "PIP0505"], CompileProvider(Body + " let _ = p.GetRequiredService<Top>();").Diagnostics.Select(d => d.Code).Order());
    }

    [Theory]
    [InlineData("let p = Lacking(Clocks(ServiceCollection())).BuildServiceProvider(); PrintLine(p.GetRequiredService<Report>().Text()); let _ = p.GetRequiredService<Top>();")]
    [InlineData("let s = ServiceCollection(); s.AddSingleton<Report>(); Extra(s); let _ = s.BuildServiceProvider().GetRequiredService<Report>();")]
    [InlineData("let s = ServiceCollection(); s.AddSingleton<Uses<int>>(); s.AddSingleton<Repo<int>>(); let _ = s.BuildServiceProvider().GetRequiredService<Uses<int>>();")]
    [InlineData("let s = ServiceCollection(); s.AddSingleton<Greeting>(); let _ = s.BuildServiceProvider().GetRequiredService<Greeting>();")]
    [InlineData("let p = Clocks(ServiceCollection()).BuildServiceProvider(); PrintLine(p.GetService<Report>() is None);")]
    [InlineData("let p = Several(ServiceCollection()).AddSingleton<Store>().BuildServiceProvider(); let _ = p.GetRequiredService<Every>(); let _ = p.GetServices<Clock>(); let _ = p.GetServices<Report>();")]
    [InlineData("let made = (s: IServiceCollection) => s.BuildServiceProvider().GetRequiredService<Report>(); let _ = made(Clocks(ServiceCollection()));")]
    public void A_provider_that_can_make_what_its_asked_for_reports_nothing(string body) => Assert.Empty(CompileProvider(body).Diagnostics);

    /// <summary>Where a registration may be out of sight, it's a warning where it's asked for, and nothing where it isn't.</summary>
    [Theory]
    [InlineData("s.AddSingleton(typeof(Store));")]
    [InlineData("Outer(s).Add();")]
    [InlineData("let add = (more: IServiceCollection) => { more.AddSingleton<Store>(); }; add(s);")]
    public void What_may_be_out_of_sight_is_only_a_warning(string hides)
    {
        var result = CompileProvider($"let s = ServiceCollection(); s.AddSingleton<Left>(); {hides} let p = s.BuildServiceProvider(); Use(p); let _ = p.GetRequiredService<Report>();");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Contains("Nothing registers Report", Assert.Single(result.Diagnostics).Message);
    }

    private const string Caches = "using System;\nusing System.Collections.Generic;\nusing Microsoft.Extensions.DependencyInjection;\n" + Types + """

        trait Cache { fn Name() => string; }
        class MemoryCache(): Cache { fn Name() => string = "memory"; }
        class DiskCache(path: string): Cache { fn Name() => string = $"disk at {path}"; }
        class Session() { }
        class SessionCache(session: Session): Cache { fn Name() => string = "session"; }
        class LoopCache(shop: Shop): Cache { fn Name() => string = "loop"; }
        class Shop([FromKeyedServices("fast")] cache: Cache) { fn Name() => string = cache.Name(); }
        class Plain(cache: Cache) { }
        class All([FromKeyedServices("fast")] caches: IEnumerable<Cache>) { }
        class Counter() { mut count = 0; fn Add() { count += 1; } }
        const Big: string = "big";

        """;

    /// <summary>A service has a key in brackets, told apart from others of its type, and from one with none.</summary>
    [Fact]
    public void A_service_can_have_a_key()
    {
        var result = Compile(Caches + """
            services App {
                singleton Cache["fast"] => MemoryCache;
                singleton Cache[Big] = DiskCache("d");
                scoped Cache["made"] = provider => DiskCache(provider.GetRequiredKeyedService<Cache>("fast").Name());
                singleton MemoryCache["itself"];
                singleton Cache = DiskCache("plain");
                singleton Shop;
            }
            fn Main() {
                using let provider = App(ServiceCollection()).BuildServiceProvider();
                using let scope = provider.CreateScope();
                PrintLine(provider.GetRequiredService<Shop>().Name());
                PrintLine(provider.GetRequiredKeyedService<Cache>("big").Name());
                PrintLine(scope.ServiceProvider.GetRequiredKeyedService<Cache>("made").Name());
                PrintLine(provider.GetRequiredKeyedService<MemoryCache>("itself").Name());
                PrintLine(provider.GetRequiredService<Cache>().Name());
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.Equal(["memory", "disk at d", "disk at memory", "memory", "disk at plain"], run.Output.Trim().ReplaceLineEndings("\n").Split('\n'));
    }

    [Theory]
    [InlineData("singleton Cache[\"fast\"] => MemoryCache; singleton Cache[Big] = DiskCache(\"d\"); singleton Shop; singleton All;", null, null)]
    [InlineData("scoped Cache[\"big\"] = DiskCache(\"d\"); singleton Cache[\"fast\"] => MemoryCache; singleton Shop;", null, null)]
    [InlineData("singleton Cache[\"fast\"] => MemoryCache; scoped Cache[\"fast\"] = DiskCache(\"d\");", "scoped Cache", "'Cache[\"fast\"]' is already registered; a later registration would replace it.")]
    [InlineData("singleton Cache[Big] => MemoryCache; scoped Cache[\"big\"] = DiskCache(\"d\");", "scoped Cache", "'Cache[\"big\"]' is already registered")]
    [InlineData("singleton Cache[5] => MemoryCache;", "5] => M", "A service's key is a constant string, written out or a 'const'")]
    [InlineData("singleton Cache[Guid.NewGuid().ToString()] => MemoryCache;", "Guid.New", "A service's key is a constant string")]
    [InlineData("singleton many Cache[\"fast\"] => MemoryCache;", "Cache[\"fast\"] =>", "A service registered with 'many' can't have a key")]
    [InlineData("scoped Session; scoped Cache[\"fast\"] => SessionCache; singleton Shop;", "singleton Shop", "Shop is a singleton, but takes Cache[\"fast\"], which is scoped: it would keep the first scope's for every other. Make Shop scoped, or Cache[\"fast\"] a singleton.")]
    [InlineData("scoped Session; scoped Cache[\"fast\"] => SessionCache; singleton All;", "singleton All", "All is a singleton, but takes every Cache[\"fast\"], and SessionCache is scoped")]
    [InlineData("scoped Session; singleton Cache[\"slow\"] = DiskCache(\"d\"); singleton Cache[\"fast\"] => SessionCache;", "singleton Cache[\"fast\"]", "SessionCache is a singleton, but takes Session, which is scoped")]
    [InlineData("singleton Cache[\"fast\"] => LoopCache; singleton Shop;", "singleton Cache[\"fast\"]", "Cache[\"fast\"] can't be made, as it needs itself: Cache[\"fast\"] (LoopCache) → Shop → Cache[\"fast\"] (LoopCache).")]
    [InlineData("singleton Cache[\"slow\"] => LoopCache; singleton Shop;", null, null)]
    public void Keyed_services_are_checked(string registrations, string? at, string? message)
    {
        var text = Caches + $"services Registrations {{ {registrations} }}\nfn Main() {{}}";
        if (message is null)
        {
            Assert.Empty(Compile(text).Diagnostics);
            return;
        }
        var error = Assert.Single(Compile(text).Diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains(message, error.Message);
        Assert.Equal(text.LastIndexOf(at!, StringComparison.Ordinal), error.Span.Start);
    }

    [Fact]
    public void A_keyed_singleton_that_isnt_shareable_is_warned_about() =>
        Assert.Contains("Counter is a singleton, one instance", Assert.Single(Compile(Caches + "services Registrations { singleton Counter[\"a\"]; }\nfn Main() {}").Diagnostics).Message);

    /// <summary>A provider is asked with the right key, or none where there's none, as what a class takes is.</summary>
    [Theory]
    [InlineData("let _ = provider.GetRequiredKeyedService<Cache>(\"fats\");", "No Cache is registered as \"fats\"; there are \"big\" and \"slow\".")]
    [InlineData("let _ = provider.GetRequiredService<Cache>();", "Cache is registered only with a key, \"big\" or \"slow\": say which, with GetRequiredKeyedService<Cache>(\"big\").")]
    [InlineData("let _ = provider.GetRequiredService<Shop>();", "Shop can't be made, so asking for it throws: Shop → Cache[\"fast\"], which nothing registers. No Cache is registered as \"fast\"; there are \"big\" and \"slow\".")]
    [InlineData("let _ = provider.GetRequiredKeyedService<Clock>(\"noon\");", "No Clock is registered as \"noon\"; there is one with no key.")]
    [InlineData("let _ = provider.GetRequiredKeyedService<Cache>(\"big\"); let _ = provider.GetKeyedServices<Cache>(\"none\");", null)]
    [InlineData("let key = Console.ReadLine() ?? \"\"; let _ = provider.GetRequiredKeyedService<Cache>(key);", null)]
    public void A_provider_is_asked_with_a_key_it_has(string body, string? message)
    {
        var result = Compile(Caches + $$"""
            services Registrations { singleton Cache["slow"] => MemoryCache; singleton Cache[Big] => MemoryCache; singleton Clock = FixedClock("noon"); transient Shop; }
            fn Main() { let provider = Registrations(ServiceCollection()).BuildServiceProvider(); {{body}} }
            """);
        var errors = result.Diagnostics.Where(d => d.Code == "PIP0503").ToList();
        if (message is null)
            Assert.Empty(errors);
        else
            Assert.Contains(message, Assert.Single(errors).Message);
    }

    /// <summary>.NET's attribute on what a class takes says which of several it's given, registered by hand too.</summary>
    [Fact]
    public void A_class_can_take_a_keyed_service()
    {
        var result = CompileProvider("""
            let s = ServiceCollection();
            s.AddKeyedSingleton<Clock>("late", FixedClock("midnight"));
            s.AddKeyedSingleton<Clock>("early", FixedClock("dawn"));
            s.AddSingleton<Keyed>();
            PrintLine(s.BuildServiceProvider().GetRequiredService<Keyed>().Text());
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.Equal("dawn", run.Output.Trim());
    }

    [Fact]
    public void An_unknown_lifetime_is_reported()
    {
        AssertPluginError(Types + """

            services Registrations {
                forever Clock = FixedClock("noon");
            }
            fn Main() {}
            """, "forever", "Expected 'singleton', 'scoped' or 'transient'.");
    }

    [Fact]
    public void A_singleton_whose_class_isnt_shareable_is_warned_about()
    {
        var text = """
            using System.Collections.Generic;
            using System.Threading;
            trait Log { fn Write(message: string); }
            class ListLog: Log { let lines: List<string> = []; fn Write(message: string) { lines.Add(message); } }
            class Hits { mut count = 0; fn Hit() { count += 1; } }
            class Guarded { let gate = Lock(); mut count = 0; fn Hit() { lock gate { count += 1; } } }
            class Fresh { mut count = 0; fn Hit() { count += 1; } }
            [Piper.Runtime.Shareable]
            class Vouched { mut count = 0; fn Hit() => int = Interlocked.Increment(ref count); }
            services AppServices {
                singleton Log => ListLog;
                singleton Hits = Hits();
                singleton Guarded;
                scoped Fresh;
                singleton Vouched;
            }
            fn Main() {}
            """;
        var result = Compile(text);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.All(result.Diagnostics, d => Assert.Equal(("PIP0505", Diagnostics.DiagnosticSeverity.Warning), (d.Code, d.Severity)));
        Assert.Equal(
            [text.IndexOf("singleton Log", StringComparison.Ordinal), text.IndexOf("singleton Hits", StringComparison.Ordinal)],
            result.Diagnostics.Select(d => d.Span.Start));
        Assert.Contains("ListLog is a singleton, one instance used by every request and worker at once, but its 'lines' holds a List<string>",
            result.Diagnostics[0].Message);
        Assert.Contains("Hits is a singleton, one instance used by every request and worker at once, but its 'count' is mut",
            result.Diagnostics[1].Message);
    }
}
