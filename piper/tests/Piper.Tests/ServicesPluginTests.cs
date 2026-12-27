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
    [InlineData("singleton Session; singleton Labelled;", "singleton Labelled", "Labelled can't be made, as dependency injection never has a string? to give its 'label'. Give it a default: 'label: string? = null'.")]
    [InlineData("singleton Session; singleton Store => Hopeful;", "singleton Store", "Hopeful can't be made, as dependency injection never has a Session? to give its 'session', even with a Session registered. Take a Session, or give it a default: 'session: Session? = null'.")]
    [InlineData("transient Holder<>;", "transient Holder<>", "Holder<T> can't be made, as dependency injection never has a T? to give its 'item'.")]
    [InlineData("transient Defaulted; transient Several; transient Labelled = Labelled(\"x\");", null, null)]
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
            class Labelled(label: string?) { }
            class Hopeful(session: Session?): Store { }
            class Holder<T>(item: T?) { }
            class Defaulted(label: string? = null, session: Session? = null, n: int? = 5) { }
            class Several(label: string?) { Several(): this(null) { } }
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
        class Labelled(label: string?) { }
        class Outer(services: IServiceCollection) { fn Add() { services.AddSingleton<Store>(); } }
        services Lacking { singleton Report; singleton Top; singleton Left; }
        class Every(clocks: System.Collections.Generic.IEnumerable<Clock>) { }
        class Late(store: Store): Clock { fn Now() => string = "late"; }
        services Several { singleton many Clock = FixedClock("noon"); singleton many Clock => Late; singleton Every; }
        services Clocks { singleton Clock = FixedClock("noon"); singleton Store; }
        fn Other() { let _ = Several(ServiceCollection()).AddSingleton<Store>().BuildServiceProvider(); }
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

    /// <summary>What's registered in one provider's collection isn't in another's, and each is checked for `many`.</summary>
    [Theory]
    [InlineData("let a = Several(ServiceCollection()).AddSingleton<Store>().BuildServiceProvider(); let b = Clocks(ServiceCollection()).BuildServiceProvider(); let _ = b.GetRequiredService<Clock>(); let _ = a.GetServices<Clock>();", null)]
    [InlineData("let a = Several(ServiceCollection()).AddSingleton<Store>().BuildServiceProvider(); let b = Clocks(ServiceCollection()).BuildServiceProvider(); let _ = b.GetRequiredService<Clock>(); let _ = a.GetRequiredService<Clock>();", "Clock is registered with 'many', so there can be several: ask for them all, with GetServices<Clock>().")]
    [InlineData("let s = ServiceCollection(); let t = ServiceCollection(); s.AddSingleton<Left>(); t.AddSingleton<Store>(); let _ = t.BuildServiceProvider(); let _ = s.BuildServiceProvider().GetRequiredService<Left>();", "Left can't be made, so asking for it throws: Left → Store, which nothing registers.")]
    [InlineData("let s = ServiceCollection(); let t = ServiceCollection(); Extra(t); let _ = t.BuildServiceProvider(); let _ = s.BuildServiceProvider().GetRequiredService<Clock>();", "Nothing registers Clock")]
    [InlineData("let s = ServiceCollection(); let t = ServiceCollection(); let both = (c: IServiceCollection) => { c.AddSingleton<Store>(); }; both(s); both(t); let _ = t.BuildServiceProvider(); let _ = s.BuildServiceProvider().GetRequiredService<Store>();", null)]
    [InlineData("Other(); let _ = Clocks(ServiceCollection()).BuildServiceProvider().GetRequiredService<Clock>();", null)]
    public void Each_provider_has_its_own_services(string body, string? message)
    {
        var diagnostics = CompileProvider(body).Diagnostics;
        if (message is null)
            Assert.Empty(diagnostics);
        else
            Assert.Contains(message, Assert.Single(diagnostics).Message);
    }

    /// <summary>One registered by hand that takes an optional DI can't give; a `services` block reports its own, once.</summary>
    [Fact]
    public void A_provider_that_can_never_make_a_class_is_warned_about()
    {
        var warning = Assert.Single(CompileProvider("let s = ServiceCollection(); s.AddSingleton<Labelled>(); Use(s.BuildServiceProvider());").Diagnostics);
        Assert.Equal("PIP0505", warning.Code);
        Assert.Contains("Labelled can't be made by this provider, and throws if it's asked for: Labelled can't be made, as dependency injection never has a string?", warning.Message);
    }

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

    private const string Repositories = "using System;\nusing System.Collections.Generic;\nusing Microsoft.Extensions.DependencyInjection;\n" + """
        trait Named { fn Label() => string; }
        record Order(id: int);
        extend Order: Named { fn Label() => string = "order"; }
        trait Repository<T> { fn Say() => string; }
        trait Map<K, V> { fn Kind() => string = "ordered"; }
        class Db() { }
        class Sql<T>(): Repository<T> { fn Say() => string = $"sql {typeof(T).Name}"; }
        class Memory<T>(): Repository<T> { fn Say() => string = $"memory {typeof(T).Name}"; }
        class WithDb<T>(db: Db): Repository<T> { fn Say() => string = "db"; }
        class Special(): Repository<Order> { fn Say() => string = "special"; }
        class Bound<T: Named>(): Repository<T> { fn Say() => string = "bound"; }
        class Ordered<K, V>(): Map<K, V> { }
        class Swapped<K, V>(): Map<V, K> { }
        class OnlyInts<T>(): Repository<int> { fn Say() => string = "ints"; }
        trait Validator<T> { }
        class Checks<T>(): Validator<T> { }
        class OrderChecks(): Validator<Order> { }
        class Checked<T>(validator: Validator<T>): Repository<T> { fn Say() => string = "checked"; }
        class Audited<T>(all: IEnumerable<Repository<T>>): Repository<T> { fn Say() => string = "audited"; }
        class Orders(repository: Repository<Order>) { fn Say() => string = repository.Say(); }
        class Ints(repository: Repository<int>) { }
        class Everything(all: IEnumerable<Repository<Order>>) { fn Say() => string = string.Join(", ", System.Linq.Enumerable.Select(all, r => r.Say())); }
        class Counts<T>(): Repository<T> { mut count = 0; fn Say() => string { count += 1; $"{count}" } }

        """;

    /// <summary>Dependency injection leaves out a parameter with a default, which .NET can't keep for an optional's: there's a constructor without it.</summary>
    [Fact]
    public void A_service_has_its_optional_parameters_defaults()
    {
        var result = Compile("""
            using System;
            using Microsoft.Extensions.DependencyInjection;
            class Db() { }
            class Shop(db: Db, before: int = 1, retries: int? = 5, label: string? = null) { fn Say() => string = $"{before} {retries ?? -1} {label ?? "none"}"; }
            services App { singleton Db; singleton Shop; }
            fn Main() {
                using let app = App(ServiceCollection()).BuildServiceProvider();
                PrintLine(app.GetRequiredService<Shop>().Say());
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.Equal("1 5 none", run.Output.Trim());
    }

    /// <summary>One registration gives every type's, as .NET does: one with its arguments is used before it, and an IEnumerable has both.</summary>
    [Fact]
    public void An_open_generic_registers_every_type()
    {
        var result = Compile(Repositories + """
            services App { scoped Repository<> => Sql<>; singleton Map<,> => Ordered<,>; transient List<>; scoped Orders; }
            services Mixed { scoped many Repository<> => Memory<>; scoped many Repository<> => Sql<>; scoped many Repository<Order> => Special; scoped Everything; }
            services First { scoped Repository<Order> => Special; scoped Repository<> => Sql<>; scoped Orders; }
            fn Main() {
                using let app = App(ServiceCollection()).BuildServiceProvider();
                using let scope = app.CreateScope();
                PrintLine(scope.ServiceProvider.GetRequiredService<Orders>().Say());
                PrintLine(scope.ServiceProvider.GetRequiredService<Repository<string>>().Say());
                PrintLine(app.GetRequiredService<Map<int, string>>().Kind());
                using let mixed = Mixed(ServiceCollection()).BuildServiceProvider();
                using let mixedScope = mixed.CreateScope();
                PrintLine(mixedScope.ServiceProvider.GetRequiredService<Everything>().Say());
                using let first = First(ServiceCollection()).BuildServiceProvider();
                using let firstScope = first.CreateScope();
                PrintLine(firstScope.ServiceProvider.GetRequiredService<Orders>().Say());
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.Equal(["sql Order", "sql String", "ordered", "memory Order, sql Order, special", "special"], run.Output.Trim().ReplaceLineEndings("\n").Split('\n'));
    }

    [Theory]
    [InlineData("scoped Repository<> => WithDb<>; scoped Db; scoped Orders;", null, null)]
    [InlineData("scoped Repository<> => Bound<>; scoped Orders;", null, null)]
    [InlineData("scoped Repository<> => Checked<>; scoped Validator<Order> => OrderChecks; scoped Orders;", null, null)]
    [InlineData("scoped Map<,> => Swapped<,>;", "scoped Map", "Swapped<K, V> isn't a Map<K, V>: what implements an open generic has to for any type, with the same type parameters in the same order.")]
    [InlineData("scoped Repository<> => OnlyInts<>;", "scoped Rep", "OnlyInts<T> isn't a Repository<T>")]
    [InlineData("scoped Repository<> => Ordered<,>;", "scoped Rep", "Ordered<K, V> isn't a Repository<T>")]
    [InlineData("scoped IEnumerable<> => List<>; scoped IDictionary<,> => Dictionary<,>;", null, null)]
    [InlineData("scoped IDictionary<,> => SortedDictionary<,>; scoped IList<> => HashSet<>;", "scoped IList", "HashSet<T> isn't an IList<T>")]
    [InlineData("scoped Repository<> => Special;", "Special; }", "'Repository<>' is for any type, so what implements it is written the same way: 'Special<>'.")]
    [InlineData("scoped Map<,> => Ordered<int, string>;", "Ordered<int, s", "'Ordered<,>'.")]
    [InlineData("scoped Repository<Order> => Sql<>;", "Sql<>; }", "'Sql<>' is for any type, but 'Repository<Order>' is one: write its type arguments.")]
    [InlineData("scoped Repository<> = Special();", "= Special", "'Repository<>' is for any type, so .NET makes each itself")]
    [InlineData("scoped Repository<>[\"a\"] => Sql<>;", "Repository<>[", "An open generic can't have a key")]
    [InlineData("scoped Repository<> => Sql<>; scoped Repository<> => Memory<>;", "Repository<> => M", "'Repository<>' is already registered (as scoped); a later registration would replace it. To have several, write 'many' in each: 'scoped many Repository<>'.")]
    [InlineData("scoped Db; singleton Repository<> => WithDb<>; singleton Orders;", "singleton Rep", "WithDb<T> is a singleton, but takes Db, which is scoped: it would keep the first scope's for every other. Make Repository<T> scoped, or Db a singleton.")]
    [InlineData("scoped Repository<> => Sql<>; singleton Orders;", "singleton Orders", "Orders is a singleton, but takes Repository<Order>, which is scoped")]
    [InlineData("scoped Validator<> => Checks<>; singleton Repository<> => Checked<>; singleton Orders;", "singleton Rep", "Checked<T> is a singleton, but takes Validator<T>, which is scoped")]
    [InlineData("scoped Validator<Order> => OrderChecks; singleton Repository<> => Checked<>; singleton Orders;", "singleton Rep", "Checked<Order> is a singleton, but takes Validator<Order>, which is scoped")]
    [InlineData("scoped many Repository<> => Sql<>; scoped Orders;", "scoped Orders", "Orders takes a Repository<Order>. Repository<Order> is registered with 'many'")]
    [InlineData("scoped Repository<> => Sql<>; singleton Everything;", "singleton Every", "Everything is a singleton, but takes every Repository<Order>, and Sql<Order> is scoped")]
    [InlineData("scoped Repository<> => Audited<>; scoped Orders; scoped Ints;", "scoped Rep", "Repository<T> can't be made, as it needs itself: Repository<T> (Audited<T>) → Repository<T> (Audited<T>).")]
    [InlineData("scoped Repository<> => Bound<>; scoped Ints;", "scoped Rep", "Repository<int> can't be a Bound<int>: its T has to be a Named, which int isn't.")]
    public void Open_generics_are_checked(string registrations, string? at, string? message)
    {
        var text = Repositories + $"services Registrations {{ {registrations} }}\nfn Main() {{}}";
        var diagnostics = Compile(text).Diagnostics;
        if (message is null)
        {
            Assert.Empty(diagnostics);
            return;
        }
        var error = Assert.Single(diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains(message, error.Message);
        Assert.Equal(text.LastIndexOf(at!, StringComparison.Ordinal), error.Span.Start);
    }

    [Theory]
    [InlineData("scoped Repository<> => WithDb<>;", "let _ = provider.GetRequiredService<Repository<Order>>();", "PIP0503", "Repository<Order> can't be made, so asking for it throws: Repository<Order> (WithDb<Order>) → Db, which nothing registers.")]
    [InlineData("scoped Repository<> => WithDb<>;", "", "PIP0505", "Repository<T> can't be made by this provider, and throws if it's asked for: Repository<T> (WithDb<T>) → Db, which nothing registers.")]
    [InlineData("scoped Repository<> => Checked<>; scoped Validator<Order> => OrderChecks;", "let _ = provider.GetRequiredService<Repository<int>>();", "PIP0503", "Repository<int> (Checked<int>) → Validator<int>, which nothing registers.")]
    [InlineData("scoped Repository<> => Checked<>; scoped Validator<Order> => OrderChecks;", "let _ = provider.GetRequiredService<Repository<Order>>();", null, null)]
    [InlineData("scoped many Repository<> => Sql<>;", "let _ = provider.GetRequiredService<Repository<Order>>();", "PIP0503", "Repository<Order> is registered with 'many'")]
    [InlineData("scoped Db;", "let _ = provider.GetRequiredService<Repository<Order>>();", "PIP0503", "Nothing registers Repository<Order>")]
    public void A_provider_is_checked_for_what_an_open_generic_needs(string registrations, string body, string? code, string? message)
    {
        var diagnostics = Compile(Repositories + $$"""
            services Registrations { {{registrations}} }
            fn Main() { let provider = Registrations(ServiceCollection()).BuildServiceProvider(); {{body}} }
            """).Diagnostics;
        if (code is null)
        {
            Assert.Empty(diagnostics);
            return;
        }
        var reported = Assert.Single(diagnostics, d => d.Message.Contains(message!));
        Assert.Equal(code, reported.Code);
    }

    [Fact]
    public void An_open_generic_singleton_that_isnt_shareable_is_warned_about() =>
        Assert.Contains("Counts<T> is a singleton, one instance", Assert.Single(Compile(Repositories + "services Registrations { singleton Repository<> => Counts<>; }\nfn Main() {}").Diagnostics).Message);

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
            """, "forever", "Expected 'singleton', 'scoped', 'transient' or 'services'.");
    }

    private const string Blocks = Repositories + """
        trait Clock { fn Now() => string; }
        record FixedClock(time: string);
        extend FixedClock: Clock { fn Now() => string = this.time; }
        class Report(clock: Clock) { fn Say() => string = $"at {clock.Now()}"; }
        class Early([FromKeyedServices("early")] clock: Clock) { fn Say() => string = clock.Now(); }
        class All(all: IEnumerable<Clock>) { fn Say() => string = string.Join(", ", System.Linq.Enumerable.Select(all, c => c.Now())); }
        services Basics { singleton Clock = FixedClock("noon"); transient Report; transient All; }
        services Two { singleton many Clock = FixedClock("one"); singleton many Clock = FixedClock("two"); transient All; }

        """;

    /// <summary>What a block registers replaces what those it includes do, all of it, and however they're ordered.</summary>
    [Theory]
    [InlineData("services App { services Basics; }", "App", "Report", "at noon")]
    [InlineData("services App { services Basics; singleton Clock = FixedClock(\"dusk\"); }", "App", "Report", "at dusk")]
    [InlineData("services App { singleton Clock = FixedClock(\"dusk\"); services Basics; }", "App", "Report", "at dusk")]
    [InlineData("services App { singleton Clock = FixedClock(\"dusk\"); services Basics; }", "App", "All", "dusk")]
    // Through another, and by two ways: once, whichever is first.
    [InlineData("services Mid { services Basics; singleton Clock = FixedClock(\"dusk\"); } services App { services Mid; services Basics; }", "App", "All", "dusk")]
    [InlineData("services Mid { services Basics; singleton Clock = FixedClock(\"dusk\"); } services App { services Basics; services Mid; }", "App", "All", "dusk")]
    [InlineData("services Mid { services Basics; singleton Clock = FixedClock(\"dusk\"); } services App { services Mid; singleton Clock = FixedClock(\"dawn\"); }", "App", "All", "dawn")]
    [InlineData("services A { services Two; } services B { services Two; } services App { services A; services B; }", "App", "All", "one, two")]
    [InlineData("services App { singleton many Clock = FixedClock(\"three\"); services Two; }", "App", "All", "one, two, three")]
    // Two that conflict, settled here, or by one between.
    [InlineData("services Other { singleton Clock = FixedClock(\"dawn\"); } services App { services Basics; services Other; singleton Clock = FixedClock(\"dusk\"); }", "App", "All", "dusk")]
    [InlineData("services Other { singleton Clock = FixedClock(\"dawn\"); } services Mid { services Basics; services Other; singleton Clock = FixedClock(\"dusk\"); } services App { services Mid; }", "App", "All", "dusk")]
    [InlineData("services K { singleton Clock[\"early\"] = FixedClock(\"dawn\"); singleton Clock[\"late\"] = FixedClock(\"dusk\"); transient Early; } services App { services K; services Basics; singleton Clock[\"early\"] = FixedClock(\"six\"); }", "App", "Early", "six")]
    [InlineData("services K { singleton Clock[\"early\"] = FixedClock(\"dawn\"); } services App { services K; services Basics; singleton Clock[\"early\"] = FixedClock(\"six\"); }", "App", "Report", "at noon")]
    [InlineData("services R { scoped Repository<> => Sql<>; scoped Orders; scoped Everything; } services App { services R; scoped Repository<> => Memory<>; }", "App", "Everything", "memory Order")]
    [InlineData("services R { scoped Repository<> => Sql<>; scoped Orders; } services App { services R; scoped Repository<Order> => Special; }", "App", "Orders", "special")]
    // A function written by hand, and one that takes more.
    [InlineData("fn Hand(services: IServiceCollection, time: string) { services.AddSingleton<Clock>(FixedClock(time)); } services App { services Hand(\"three\"); transient Report; }", "App", "Report", "at three")]
    public void A_block_can_include_another(string blocks, string block, string service, string said)
    {
        var result = Compile(Blocks + blocks + $"\nfn Main() {{ let provider = {block}(ServiceCollection()).BuildServiceProvider(); PrintLine(provider.GetRequiredService<{service}>().Say()); }}");
        Assert.Empty(result.FormattedDiagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.Equal(said, run.Output.Trim());
    }

    [Theory]
    [InlineData("services App { services App; }", "App; }", "App can't include itself.")]
    [InlineData("services App { services Basics; services Basics; }", "Basics; }", "'Basics' is already included.")]
    [InlineData("services Other { singleton Clock = FixedClock(\"dawn\"); } services App { services Basics; services Other; }", "Other; }", "Basics and Other both register Clock, so which is used would depend on their order. Register Clock here too, to say which, or write 'many' in each to have both.")]
    // Said once, where the two meet.
    [InlineData("services Other { singleton Clock = FixedClock(\"dawn\"); } services Mid { services Basics; services Other; /**/ } services App { services Mid; }", "Other; /**/", "Basics and Other both register Clock")]
    [InlineData("services A { services Basics; singleton Clock = FixedClock(\"a\"); } services B { services Basics; singleton Clock = FixedClock(\"b\"); } services App { services A; services B; }", "B; }", "A and B both register Clock")]
    [InlineData("services R { scoped Repository<> => Sql<>; } services S { scoped Repository<> => Memory<>; } services App { services R; services S; }", "S; }", "R and S both register Repository<T>")]
    [InlineData("services App { services Two; singleton Clock = FixedClock(\"dusk\"); }", "services App", "Clock is registered both with 'many' and without")]
    // Checked with what it includes: a lifetime, and what's replaced.
    [InlineData("services Scoped { scoped Clock = FixedClock(\"dawn\"); } services App { services Scoped; singleton Report; }", "singleton Report", "Report is a singleton, but takes Clock, which is scoped")]
    [InlineData("services Shared { singleton Clock = FixedClock(\"dawn\"); singleton Report; } services App { services Shared; scoped Clock = FixedClock(\"dusk\"); }", "services App", "Report is a singleton, but takes Clock, which is scoped")]
    [InlineData("services Scoped { scoped Clock = FixedClock(\"dawn\"); } services App { services Scoped; singleton Clock = FixedClock(\"dusk\"); singleton Report; }", null, null)]
    [InlineData("services S { scoped Db; singleton Clock = FixedClock(\"x\"); } services App { singleton Db; services S; singleton Repository<> => WithDb<>; }", null, null)]
    public void What_a_block_includes_is_checked(string blocks, string? at, string? message)
    {
        var text = Blocks + blocks + "\nfn Main() {}";
        var diagnostics = Compile(text).Diagnostics;
        if (message is null)
        {
            Assert.Empty(diagnostics);
            return;
        }
        var error = Assert.Single(diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains(message, error.Message);
        Assert.Equal(text.LastIndexOf(at!, StringComparison.Ordinal), error.Span.Start);
    }

    [Fact]
    public void Blocks_that_include_each_other_are_reported() =>
        Assert.Equal(["A can't include B, which includes it. (services)", "B can't include A, which includes it. (services)"],
            Compile(Blocks + "services A { services B; }\nservices B { services A; }\nfn Main() {}").Diagnostics.Select(d => d.Message));

    [Theory]
    [InlineData("services Nowhere;", "Nowhere")]
    [InlineData("services Basics; singleton Nowhere;", "Nowhere")]
    [InlineData("services Basics; singleton Clock[Nowhere] = FixedClock(\"x\");", "Nowhere")]
    [InlineData("services Basics; singleton Repository<Nowhere> => Special;", "Nowhere")]
    [InlineData("services Basics(1);", "Basics")]
    public void What_isnt_there_is_one_error(string clauses, string message) =>
        Assert.Contains(message, Assert.Single(Compile(Blocks + $"services A {{ {clauses} }}\nfn Main() {{}}").Diagnostics).Message);

    /// <summary>What a test's provider is given instead is what it's checked with, and gets.</summary>
    [Fact]
    public void A_test_can_replace_a_service()
    {
        var result = Compile(Blocks + """
            services Test { services Basics; singleton Clock = FixedClock("midnight"); }
            fn Main() {
                PrintLine(Basics(ServiceCollection()).BuildServiceProvider().GetRequiredService<Report>().Say());
                PrintLine(Test(ServiceCollection()).BuildServiceProvider().GetRequiredService<Report>().Say());
                let both = ServiceCollection();
                Basics(both);
                Basics(both);
                Test(both);
                Basics(both);
                PrintLine(both.BuildServiceProvider().GetRequiredService<All>().Say());
            }
            """);
        Assert.Empty(result.FormattedDiagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.Equal(["at noon", "at midnight", "midnight"], run.Output.Trim().Split('\n').Select(l => l.Trim()));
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
