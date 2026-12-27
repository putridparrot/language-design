# Extending Piper without changing the compiler

> **Alpha: plugins are experiments.** They're here to try out what the language could do, not yet to build on. Their
> keywords, options and generated code may change, or a plugin may be removed, from one release to the next.

Piper's core is meant to stay small. Features such as concurrency blocks, parallel loops, dependency-injection wiring
and web endpoints shouldn't each need a compiler change. There are two ways to add them, and neither touches the
compiler:

| | **Trailing closures** (a library) | **Plugins** (a compiler add-on) |
|---|---|---|
| What you write | an ordinary Piper or .NET function | a .NET assembly implementing `IPiperPlugin` |
| What it looks like | `Retry(3) { … }`, `Guarded { … }` | `parallel for x in items { … }`, `services App { singleton Clock => SystemClock; }` |
| Syntax | a call with a block after it | any syntax after a keyword the plugin adds |
| Use it when | the feature is "run this code, somehow" | the feature has its own shape: declarations, clauses, words of its own |

Start with a library function and a trailing closure. Reach for a plugin when the construct can't be written as a
call.

## Trailing closures

A block after a call is the call's last argument, as a lambda. This is the same as in Kotlin and Swift:

```piper
Repeat(3) { i =>              // Repeat(3, i => { … })
    PrintLine($"tick {i}");
}

Guarded {                     // Guarded(() => { … }): no parentheses when the closure is the only argument
    RiskyWork();
}

let total = Measure("sum") {  // the block's last expression is the closure's value
    numbers.Sum()
};

names.Sort() { (a: string, b: string) => a.Length - b.Length }
```

- The block can start with parameters and `=>`, as `x =>` or `(a: int, b) =>`. Without them, the closure has no
  parameters.
- A statement that ends with a trailing closure needs no `;`, just as with `if`, `match` and `{ … }`.
- In the head of an `if`, `while`, `for`, `match` or `requires`, a `{` starts the body, so `if ready { … }` means what
  it always has. A closure inside brackets is fine there: `if all(items.Map { x => x.Ok }) { … }`.
- After a trailing closure, `.`, `?.` and `?` continue the expression (`Run { … }.Wait()`). A `(`, `[` or `{` on the
  next line starts a new statement.
- A closure that awaits is async, so `await Retry(3) { await Download(url) }` passes an `async () => { … }`. Awaits in
  a lambda inside it don't count, and neither does being in an `async fn`: a closure that doesn't await stays
  synchronous, so it can still be passed where an `Action` is wanted.

It's purely syntax: the parser turns it into an ordinary call with a lambda, so typing, overloads and the generated C#
are exactly those of the call written out.

## Plugins

A plugin adds keywords. When the parser meets one at the start of a statement (or of a top-level declaration), it
hands the rest of the construct to the plugin. The plugin reads it with Piper's own parser and returns **ordinary Piper
syntax**, which then goes through the binder, lowering and C# emitter like anything the user wrote. As a result:

- **The type checker checks everything.** A plugin can't produce code Piper wouldn't accept.
- **Errors point at the user's code.** User syntax keeps its source positions inside the rewritten code, and code the
  plugin generated is reported at the construct.
- **The language server works unchanged.** Hover, go-to-definition and completion inside a plugin's blocks work, because
  those blocks are plain Piper.
- **Plugins don't emit C#.** That keeps the guarantees above. (If a plugin ever needs code Piper can't express, the
  answer is a library function it calls.)

### Using a plugin

List the plugin in the program folder's `piper.json`. The plugins in this repository's [plugins](../plugins) folder
come with piper (in a `plugins` folder beside it), and are named: `actors`, `api`, `args`, `aspects`, `config`, `data`, `hosting`, `messaging`, `openapi`, `remote-actors`, `parallel`,
`services`, `state-machines` and `web`. Any other is given as the path of its assembly, relative to the folder:

```json
{
  "plugins": ["parallel", "../my-plugin/bin/My.Plugin.dll"]
}
```

`piper run`, `piper test`, `piper build` and `piper emit` on that folder load them, and so does the language server
for files in the folder. `piper new <folder> --template web` makes a program using `services` and `web`.
[samples/plugins](../samples/plugins) is a runnable example, using
[plugins/Piper.Plugins.Parallel](../plugins/Piper.Plugins.Parallel):

```piper
parallel for n in [1, 2, 3, 4, 5] {     // Parallel.ForEach([1, 2, 3, 4, 5], n => { … });
    Interlocked.Add(ref total, Square(n));
}

concurrency {                            // Task.WaitAll(Task.Run(() => { … }), Task.Run(() => { … }));
    first = Square(6);
    second = Square(7);
}
```

`piper emit` shows the C# the rewritten code becomes.

#### Adding a plugin by name

`piper plugin add` adds a plugin that a piper.json can then name, as it does those that come with piper:

```text
piper plugin add plugins/Piper.Plugins.MyPlugin          # a plugin project's folder (its bin/plugin), a folder, or a .dll
piper plugin add ../my-plugin --name my-plugin           # the name is the plugin's own unless --name gives another
piper plugin list                                        # those that come with piper, and those added
piper plugin remove my-plugin
```

- **Where it goes:** the plugin's folder is copied to `~/.piper/plugins/<name>` (`%USERPROFILE%\.piper\plugins` on
  Windows), or to the folder that `PIPER_PLUGINS` names.
- **Lookup:** names are looked up among the plugins that come with piper first, then those added. So an added
  plugin can't take a bundled plugin's name.
- **Finding the assembly:** a plugin's folder should hold one `Piper.Plugins.*.dll`, or only one .dll.
- **No reinstall:** a new plugin doesn't need a new copy of piper.
- **In the editor:** the language server is told when the plugins folder changes, so a plugin added while the editor
  is open is used straight away, keywords and highlighting included. This works in any editor whose client can watch
  files outside the workspace, as VS Code's can.

A plugin given by its path needs none of this. It's reloaded whenever its assembly is rebuilt, and it's read into
memory, so the editor never locks it.

#### Folders you haven't trusted

Loading a plugin runs its code. So in a folder the editor hasn't been told to trust, the language server leaves out
everything in its piper.json that could run code from the folder:

- **Plugins given by path.**
- **Packages:** restoring them runs MSBuild, which imports the folder's `Directory.Build` files.
- **Assemblies:** reading them can run their code.

The plugins that come with piper, and those added with `piper plugin add`, still load. What was left out is a warning
on piper.json (PIP0404), and code using it shows errors until the folder is trusted.

In VS Code, this is Workspace Trust: trusting the folder loads the rest at once. In an untrusted workspace, VS Code
also ignores the workspace's own `piper.server.path` and `piper.server.args`. The command line always trusts the
folder it's given.

A plugin keyword is a keyword only where its construct can start, and only when the token after it couldn't follow a
name. So the word is still an ordinary name elsewhere: `let parallel = 4;`, `parallel(items)` and `parallel.Count`
don't involve the plugin. One consequence is that a plugin's syntax can't continue its keyword with an operator, `(`,
`[`, `.` or `=`.

### Writing a plugin

A plugin is a class library that references `Piper.Compiler` (without copying it, since the compiler provides it):

```xml
<PropertyGroup>
  <EnableDynamicLoading>true</EnableDynamicLoading>
</PropertyGroup>
<ItemGroup>
  <ProjectReference Include="..\..\src\Piper.Compiler\Piper.Compiler.csproj" Private="false" ExcludeAssets="runtime" />
</ItemGroup>
```

Every public `IPiperPlugin` type in it with a parameterless constructor is loaded:

```csharp
public sealed class ParallelPlugin : IPiperPlugin
{
    public string Name => "parallel";

    public IReadOnlyList<PluginKeyword> Keywords { get; } =
    [
        new StatementKeyword("parallel", ParallelFor),
    ];

    // parallelFor = "parallel" "for" IDENT "in" expression block ;
    private static IEnumerable<StatementSyntax> ParallelFor(PluginParser p)
    {
        p.Expect(TokenKind.ForKeyword);
        var variable = p.Expect(TokenKind.Identifier);
        p.Expect(TokenKind.InKeyword);
        var items = p.ParseExpressionBeforeBlock();
        var body = p.ParseBlock();
        return [p.Template.Statement("System.Threading.Tasks.Parallel.ForEach($items, $x => $body);",
            ("items", items), ("x", variable), ("body", body))];
    }
}
```

- **Keywords:** a `StatementKeyword` starts a statement inside a block and returns statements. A `DeclarationKeyword`
  starts a top-level declaration and returns declarations.
- **Reading:** `PluginParser` gives the tokens after the keyword (`Current`, `Peek`, `NextToken` and `Expect`).
  - **Words special to the construct**, such as `singleton`: `AtWord` checks for one, and `ExpectWord` or `ReadWord`
    reads it.
  - **Highlighting:** words read with `ExpectWord` or `ReadWord` are coloured as keywords in the editor, as the
    plugin's own keyword is. Read them with these, not `NextToken`. It also gives Piper's parser for the
  pieces: `ParseExpression`, `ParseExpressionBeforeBlock` (where a `{` follows), `ParseBlock`, `ParseAsyncBlock`
  (for a block the rewritten code runs in async code, so it can `await`), `ParseType`,
  `ParseOpenableType` (a type that may also be an open generic, `Repository<>`), `ParsePattern`,
  `ParseLambdaParameters` (with `attributes: true` for a handler that stays a lambda, whose attributes .NET reads),
  `ParseVariableDeclaration` and `ParseDeclaration`. Like Piper's parser, these never throw:
  a missing token is reported and synthesized, so the plugin can carry on.
- **Errors:** `p.Report(span, message)` reports an error in the construct (PIP0503), followed by the plugin's name.
- **Writing the result:** `p.Template` builds syntax from Piper source with `$name` holes:
  - **What a hole can hold:** an expression or block, a type, a token, or a string (as a name). Where a list goes (call
    arguments, collection elements, a block's statements), a hole can hold a sequence, which is spliced in.
  - **Parameter lists:** write `fn $name($parameters: unit)`, with a sequence of `ParameterSyntax`. (A parameter
    needs a type to parse; the `unit` is ignored.)
  - **Holes in place of a block:** where Piper needs a block, write `{ $body }`. With a block as its value, that's the
    block itself.
  - **Source positions:** the template's own syntax is given the construct's position, and the holes' syntax keeps its
    own.
  - **Plugin bugs:** a template that doesn't parse, or a hole that isn't filled, throws.
- **Code Piper can't express:** put it in a .NET assembly shipped beside the plugin, list it in the plugin's
  `References` (paths relative to the plugin's assembly), and call it from the rewritten code. A program using the
  plugin references it, and a built one gets a copy. The web plugin's Piper.Web is one: an ASP.NET Core endpoint
  filter.
- **Providers it brings:** a plugin whose assembly implements a service (a cloud's store, a broker's transport) lists
  in `Providers` the static methods registering them with Piper.Runtime's `PiperProviders`
  (`["Piper.Data.DatabaseEventStore.RegisterProviders"]`). A program using the plugin calls them as it starts, so
  bringing the plugin is all it takes for configuration to choose its providers by name (see
  [Providers](#providers-chosen-by-configuration)).
- **Fresh names:** `p.FreshName("tasks")` gives a name like `__tasks_1` for a variable the rewritten code needs. It
  won't clash with the user's names or with another expansion's.
- **Async:** `p.AsyncContext` says whether the rewritten code can `await`:
  - `Async` in an `async fn` or `async` lambda.
  - `Sync` in other functions and lambdas.
  - `IfAwaited` in a trailing closure. The closure becomes async if its final code awaits, but the function it's
    passed to may want a synchronous one. So there, await only when the user's code in the construct does.
  - To check that, `SyntaxWalker.Awaits(node)` tells whether syntax awaits, ignoring nested lambdas.
- **Looking into syntax:** `SyntaxWalker.DescendantsAndSelf` and `ChildrenOf` walk any syntax node.
- **Failures:** a plugin that throws is reported (PIP0504), and its construct is skipped, so the rest of the file is
  still checked.
- **Built against another piper:** a plugin built against an older compiler fails when it uses something that has
  changed, as a missing method or type. That error, when loading, reading or analyzing, says to rebuild the plugin.
  A plugin built against a newer compiler than the one loading it is refused when it's loaded.
- **Editor help:** a keyword's `Description`, `Snippet` and `Words` (all optional, set with `init`) are what the
  editor shows:

  ```csharp
  new StatementKeyword("parallel", ParallelFor)
  {
      Description = "`parallel for x in items { … }` runs the body for each item at once.",   // hover, in Markdown
      Snippet = "parallel for ${1:item} in ${2:items} {\n\t$0\n}",                            // completion, in LSP snippet syntax
      Words = new Dictionary<string, string> { ["for"] = "…" },                                // hover on words read with ReadWord
  }
  ```

  Completion offers a declaration keyword at the top level, and a statement keyword inside a declaration.

#### Decorators

A `Decorator` is an attribute that a plugin handles: `[Retry(3)] fn Fetch() { … }`. The parser hands the function or
method it's on to the plugin, which returns the function rewritten. This is how a plugin adds a cross-cutting concern,
such as tracing, timing, retrying or authorization, to code that's already written.

```csharp
new Decorator("Timed", d =>
{
    var stopwatch = d.FreshName("stopwatch");
    return d.WithPrologue(d.Template.Statements("""
        let $stopwatch = System.Diagnostics.Stopwatch.StartNew();
        defer System.Console.Error.WriteLine($stopwatch.Elapsed);
        """, ("stopwatch", stopwatch)));
})
```

- **Compile time only:** a decorator is code generation, not reflection. The rewritten function is ordinary Piper that's
  type-checked as usual, and the attribute itself is removed, so it never reaches C#. At run time there are no
  proxies, no weaving and no attribute lookups, only the code the decorator wrote, which `piper emit` shows.
- **What a decorator gets:** a `DecoratorContext`:
  - The function (`Function`, `Name`, `Body`, `ReturnType`, `ReturnsUnit`, `IsAsync`, `IsIterator`, `IsMethod`).
  - The attribute and its `Arguments`, as expressions to put in the code it writes.
  - `Template` (whose syntax is placed at the attribute), `FreshName` and `Report`.
- **Rewriting:** `d.WithPrologue(statements)` runs statements before the body. With a `defer` among them, it wraps
  the body as `finally` would, so it also works in async functions and iterators. `d.WithBody(block)` replaces the
  body. Either way the function keeps its name, parameters, other attributes and `requires` clauses. Preconditions
  are still checked first, before anything a decorator adds.
- **Several on one function** apply nearest first, so the first one written is outermost:
  `[Trace] [Retry(3)] fn F()` traces one call, with its retries inside.
- **Where they go:** a decorator given a function handler goes on functions and methods with a body (of records, enums,
  classes and `extend` blocks). One given a `Type` handler goes on classes and records (see below). Anywhere else, such
  as a field, a parameter, an enum or a trait's required method, is error PIP0507, which says where it can go.
- **Names:** a decorator's name is unqualified, and is shared with keywords: a decorator and a keyword can't have the
  same name (PIP0502). An attribute that isn't a loaded plugin's decorator is an ordinary .NET attribute.
- **Analysis:** each use is an expansion, whose `KeywordToken` is the attribute's name and whose `Result` is what it
  returned. That's the very syntax that gets bound, so an analysis finds the symbols by reference.
- **Failures:** a decorator that throws is reported (PIP0504), and what it was on is left as it was.

##### Decorating classes and records

A decorator with a `Type` handler rewrites a class or record, as a C# source generator would. It can add members,
bases and declarations beside the type. One name can have both handlers: `[Trace]` on a function traces it, and on a
class traces each of its methods.

```csharp
new Decorator("Trace", Trace)                           // on functions and methods
{
    Type = d => [d.DecorateMethods(Trace)],             // on a class: each method, as if each had the attribute
}
```

- **What it gets:** a `TypeDecoratorContext`:
  - `Declaration`, and `Class` or `Record`: the type as nearer decorators left it, its methods' own decorators already
    applied.
  - `Attribute`, `Arguments`, `Template`, `FreshName` and `Report`, as for functions.
- **Writing members:** `d.ClassMembers("…", holes)` reads members written as in a class's body, returning its fields
  (properties included), methods and events. `d.WithMembers(fields, methods, events)` adds them, and `d.WithBase(type)`
  adds a trait or interface. To replace or remove members, rewrite the class with `with`.
- **What it returns:** the type, rewritten or not, and any declarations to add beside it. A record's methods go in an
  `extend` block, so a decorator adds methods to a record by returning one. Returning no version of the type is a bug
  in the plugin (PIP0504).
- **Several on one type** apply nearest first, as on functions.
- **Markers** are how a type decorator takes options per member. A `Decorator` with `ReadBy = "Notify"` has no
  handler: it stays on the class's methods, fields, properties and events for that type decorator to find with
  `TypeDecoratorContext.Marker(member.Attributes, "Command")`. It's removed once the class's type decorators have
  run. A marker on a member of a class without the decorator that reads it, or anywhere else, is error PIP0508.

  ```csharp
  new Decorator("Command") { ReadBy = "Notify" }
  ```

#### Starting a plugin with `piper plugin new`

```text
piper plugin new plugins/Piper.Plugins.Greet      # or any folder: my-plugin makes Piper.Plugins.MyPlugin, named my-plugin
cd plugins/Piper.Plugins.Greet
dotnet build                                      # builds it into bin/plugin, and adds it to piper
piper run example                                 # a program using it: "plugins": ["greet"]
```

It makes:

- **The project:** a plugin project with the settings above, and a plugin adding a `repeat 3 { … }` statement, to
  change into your own.
- **An example program:** in `example/`, which uses the plugin.
- **Its reference to the compiler:** in a clone of this repository, the compiler's project. Elsewhere, the
  `Piper.Compiler.dll` of the piper that made it.
- **A build step:** each build runs `piper plugin add` on the project, so a piper.json can name the plugin and an open
  editor picks up the change. To turn that off, set `PiperPluginName` in the project to empty.

### Analyzing the type-checked program

Rewriting happens while parsing, before anything has a type, so a plugin can't check types there. For checks that need
types, a plugin implements `Analyze`, which the compiler calls once the program is bound (and as the editor analyzes):

```csharp
public void Analyze(PluginAnalysis analysis)
{
    foreach (var expansion in analysis.Expansions)                      // each use of this plugin's keywords
    {
        var messages = expansion.Result.OfType<EnumDeclarationSyntax>().Single();
        var symbol = analysis.Program.Types.OfType<EnumSymbol>().Single(e => ReferenceEquals(e.Declaration, messages));
        // … look at the symbol's variants and their fields' types …
        analysis.ReportWarning(expansion.File, span, "…");
    }
}
```

- **What it sees:** `analysis.Program` is the bound program: its types, functions and methods, with their symbols.
  `analysis.Expansions` lists each use of the plugin's keywords, with the syntax it was rewritten into.
- **Finding the symbols:** the binder works on that very syntax, so a declaration the plugin wrote can be found by
  reference, as above.
- **Reporting:** `ReportError` (PIP0503) or `ReportWarning` (PIP0505), at any span in the user's files. Analysis only
  reports; it can't change the program.
- **Failures:** an analysis that throws is reported (PIP0506), and other plugins' analyses still run.

The actors plugin uses this to warn about messages that carry something mutable.

### Documenting for operators: `piper doc`

`piper doc` writes pages for whoever runs the program, beside its API pages: `configuration.md` (the settings it
reads), `endpoints.md` (what it answers over HTTP) and `messages.md` (what it sends and handles). The compiler doesn't
know what an `endpoints` block or a `config` means, so plugins write them, by implementing `Document`:

```csharp
public void Document(PluginAnalysis analysis)
{
    foreach (var config in analysis.Expansions.Select(e => e.Data).OfType<ConfigData>())
        analysis.Document(OperatorPage.Configuration, config.Name.Text, "Read from the `Smtp` section:\n\n- `Smtp:host`: …");
}
```

- **When:** only for `piper doc`, after `Analyze`, and only for a program without errors. It sees what `Analyze` sees.
- **What it writes:** a section of an `OperatorPage`, with a heading and Markdown. A section's own headings are `###`.
- **Which plugin writes what:** each plugin sees only its own constructs, so a page can have several plugins' sections.
  The config plugin writes each `config`'s, and the web and hosting plugins what their `bus`, `provider` and
  `database` clauses read.
- **Comments:** `PluginParser.Documentation` is the `///` comment above the construct's keyword, and
  `DocumentationBefore(token)` the one above a token inside it (a field, an endpoint). Keep them in `p.Data` to document.

The config plugin lists each config's keys, with their types, defaults, rules and which are secret. The web plugin
lists each endpoint's route, what it takes (route values, query values, the body), what it answers (an Option's 404, a
Result's statuses from its error's `[Status]`es) and its policies. The messaging plugin lists each message's queue or
topic, fields and consumers.

### Loading and errors

`PluginLoader` loads each assembly into its own load context:

- The context shares `Piper.Compiler` and the framework with the compiler, and resolves the plugin's other
  dependencies from its folder.
- It reads the assembly into memory instead of loading it from its file. So the language server never locks the
  file, and a rebuilt plugin is picked up on the next analysis.

| Code | Error |
|---|---|
| PIP0500 | A plugin can't be loaded: the file is missing, it isn't an assembly, or it has no plugin types. |
| PIP0501 | A plugin's keyword is one of Piper's keywords or reserved words, or isn't a name. |
| PIP0502 | Two plugins add the same keyword. |
| PIP0503 | An error a plugin found in its construct. |
| PIP0504 | A plugin threw while reading its construct. |
| PIP0505 | A warning a plugin's analysis found. |
| PIP0506 | A plugin threw while analyzing the program. |
| PIP0507 | A decorator is where it has no handler: on a function without a function handler, a class or record without a type handler, or anything else. |
| PIP0508 | A marker (such as `[Command]`) is on a member of a class without the decorator that reads it, or anywhere else. |

Loading errors are reported against `piper.json`, and in the editor they appear on that file.

## Features as plugins

### `parallel` and `concurrency`

Both are in [Piper.Plugins.Parallel](../plugins/Piper.Plugins.Parallel/ParallelPlugin.cs) and run in
[samples/plugins](../samples/plugins).

`concurrency` runs each statement as a task and waits for all of them. A `let` inside it is an error, since each
statement runs on its own.

```piper
concurrency {
    first = Square(6);
    second = Square(7);
}
```

becomes:

```piper
System.Threading.Tasks.Task.WaitAll(
    System.Threading.Tasks.Task.Run(() => { first = Square(6); }),
    System.Threading.Tasks.Task.Run(() => { second = Square(7); }));
```

In async code it's awaited instead, and the statements can themselves await:

```piper
concurrency {                            // await Task.WhenAll(
    a = await Fetch(1);                  //     Task.Run(async () => { a = await Fetch(1); }),
    b = await Fetch(2);                  //     Task.Run(async () => { b = await Fetch(2); }));
}
```

The plugin chooses using `p.AsyncContext`:

- In an `async fn`, it awaits.
- In a plain function, it waits.
- In a trailing closure, it awaits only if one of its statements does, which makes the closure async anyway.

Only the statements that await become async tasks, so Piper doesn't warn about async lambdas without an `await`.

The same could be a library function with a trailing closure taking a list of actions. The plugin's benefit is that
each statement is a task, with no lambdas to write.

### `aspects` (decorators: `[Trace]`, `[Timed]`, `[Retry]`, `[Timeout]`, `[CircuitBreaker]`, `[Bulkhead]` and `[Notify]`)

[Piper.Plugins.Aspects](../plugins/Piper.Plugins.Aspects/AspectsPlugin.cs) adds [decorators](#decorators).
`[Trace]`, `[Timed]`, `[Retry]`, `[Timeout]`, `[CircuitBreaker]` and `[Bulkhead]` go on functions and methods; `[Trace]`
also goes on a class, tracing each of its methods. `[Notify]` goes on classes:

```piper
[Trace]                       // writes "→ Fetch(url = …)" and "← Fetch" to standard error
[Retry(3, 100ms)]             // up to 3 attempts, 100 ms apart
fn Fetch(url: string) => string requires url != "" { … }

[Timed(Console.Out)]          // writes "Report took 12.3 ms", here to standard output
fn Report() { … }
```

- **`[Trace]`** writes each call, with its arguments, and each return. **`[Timed]`** writes how long each call took.
  Both write to standard error, or to the `TextWriter` given as an argument. Each is a statement or two and a `defer`
  before the body, so they work on async functions and iterators too.
- **`[Retry(times)]`** and **`[Retry(times, delay)]`** run the body again when it throws, up to `times` attempts in
  all. The last attempt's exception escapes. The delay is a duration (`100ms`), or a number of milliseconds; in an
  async function it's awaited. Preconditions are checked once, before the first attempt, so a broken one isn't
  retried. An iterator can't be retried, as it runs only when it's read.

`[Retry(3)]` on `fn Load() => string { … }` becomes:

```piper
fn Load() => string {
    fn __attempt_1() => string { … }          // the body, whose `return`s still return its value
    mut __tries_2 = 1;
    while __tries_2 < 3 {
        try { return __attempt_1(); } catch (_) { }
        __tries_2 += 1;
    }
    return __attempt_1();                     // the last attempt, whose exception escapes
}
```

**Errors as values:** on a function returning a `Result` (or an async one's `Task<Result<…>>`), `[Retry]` also tries
again when it gives an `Err` holding a **transient** error, one marked `[Transient]` (see
[transient errors](language.md#transient-errors)): a timeout, a service briefly unavailable. Any other `Err` (not
found, not allowed) is given back at once, as trying again would only fail the same way; and the last attempt's result,
`Ok` or `Err`, is the function's.

```piper
enum FetchError { [Transient] Timeout, [Transient] Unavailable, NotFound }

[Retry(3, 200ms)]
async fn Fetch(id: string) => Task<Result<Page, FetchError>> { … }   // Timeout, then Ok: Ok. NotFound: at once.
```

A `[Retry]` on a function whose `Result` can never hold a transient error (an enum with no `[Transient]` on it or any
variant, a record without one, a `string`) is a warning, as it would try again only on a throw.

Three more policies, for calls to something that can be slow or down (both in Piper.Runtime's
[PiperPolicies](../src/Piper.Runtime/PiperPolicies.cs)):

```piper
[Retry(3, 200ms)]               // outermost: a refused or timed-out attempt is tried again
[CircuitBreaker(5, 30s)]        // 5 failures in a row: refuse calls at once for 30 s
[Timeout(2s)]                   // innermost: each attempt waits at most 2 s
async fn Quote(sku: string) => Task<Price> { … }
```

- **`[Timeout(time)]`:** an async function that hasn't finished in `time` (a duration, `2s`, or a number of
  milliseconds) throws a `TimeoutException` ("Quote took more than 2 s.") to its caller. The work isn't stopped, only
  waited for no longer, since nothing outside it can stop it safely; a function that should stop takes a
  `CancellationToken` and passes it on. A synchronous function can't have one: its caller can't stop waiting for it.
- **`[CircuitBreaker(failures, open)]`:** after `failures` failures in a row, calls throw a `CircuitOpenException`
  at once for `open` (a duration, `30s`, or milliseconds), rather than waiting on what's failing and adding to its
  load. Its `RetryAfter` says how long is left. Then one call is let through to try: if it succeeds the circuit closes, and if it throws it
  opens again. A success resets the count. Each decorated function has one circuit, shared by all its callers (a
  service that's down is down for everyone); it works on async and synchronous functions. On a function returning a
  `Result`, a transient `Err` is a failure too, and any other `Err` a success: what it called answered.
- **`[Bulkhead(max)]`** and **`[Bulkhead(max, queue)]`:** at most `max` calls run at once, up to `queue` more (none, if
  it's left out) wait their turn, first come first served, and any beyond that throw a `BulkheadFullException` at once
  (a transient error), so one slow dependency can't take every thread or connection a service has. Each decorated
  function has one, shared by its callers; functions giving the same name share one (`[Bulkhead("payments", 10, 20)]`),
  and must give the same limits (an `InvalidOperationException` when called, if not). It works on async and synchronous
  functions, though a synchronous call waiting its turn holds its thread. Write it above a `[CircuitBreaker]`, so a
  refusal isn't counted as a failure of what's called, and below a `[Retry]`, so it can be tried again. A `[Timeout]`
  above it includes the wait (a caller that gives up doesn't give up the call's turn); one below it times only the call,
  and as a timeout doesn't stop the work, the call's place is free again though its work may still be running.
- **Together,** decorators nest with the first written outermost, so the order above retries a refused or timed-out
  attempt, counts each timeout as a failure, and times each attempt on its own.

**`[Notify]`** makes a class implement `INotifyPropertyChanged`, which WPF and Avalonia data binding use. This is
what C# gets from a source generator:

```piper
[Notify]
class Person(first: string, last: string) {
    prop First: string { get; set; } = first;
    prop Last: string { get; private set; } = last;
    public mut age: int = 0;
    prop FullName => string = $"{First} {Last}";
}
```

- **What's notified:** each settable instance property written as a field is (`prop P: T { get; set; } = …`, with a
  `private` or `protected set` too), and each `public mut` field. Setting one to a different value raises
  `PropertyChanged` with its name. Setting it to the same value raises nothing.
- **Computed properties:** a getter-only property that uses a notified property, directly (`First`, `this.First`) or
  through another computed property, is raised too when that property changes. Here, setting `First` raises `First`
  and `FullName`.
- **Left alone:** `init` properties (set only while the object is made), statics, and `virtual`, `override` and
  `abstract` properties.
- **What it needs:** each notified property needs a type and an initial value, so its setter can be written and its
  value kept in a field. A missing one is an error saying what to add.
- **What it adds:** the `INotifyPropertyChanged` base, the `PropertyChanged` event, and
  `protected fn OnPropertyChanged(name: string)`, which raises it. Each is added only if the class doesn't already
  have it, and a property's setter can't be written by hand while the decorator writes it, so call
  `OnPropertyChanged` from a method to raise one yourself.
- **On a record** it's an error: a record can't change.
- **Adjusting it:** `[NotifyIgnore]` on a property leaves it alone. `[AlsoNotify("Total", …)]` on a property raises
  the properties named too, for dependencies the decorator can't see, such as one through a method.
- **Commands:** `[Command]` on a method adds an `ICommand` property for buttons and menus to bind to. `Save` gets
  `SaveCommand`, and an `Async` suffix is dropped (`LoadAsync` gets `LoadCommand`).
  - A `CanSave` method or computed property, if there is one, is the command's `CanExecute`. Without one, the
    command can always run.
  - When a property that `CanSave` reads changes, directly or through computed properties, the command raises
    `CanExecuteChanged`, so the button enables and disables itself.
  - The method must be an instance method, not private, taking no parameters. An async one is started and not
    awaited, as a button's click would be.
  - **Failures:** a method `OnCommandFailed(command: string, error: Exception)` on the class, if there is one, hears
    of each command's exception (`"Save"` and what it threw), async or not, as a place to show it. Without one, a
    plain command's exception escapes `Execute`, and an async one's is thrown where C#'s `async void` would throw it:
    on the synchronization context the command started on (the UI thread, so the framework's unhandled-exception
    handling sees it), or else the thread pool. It's never lost in a task nobody awaits.
  - Each command is a small class implementing `ICommand`, made the first time the property is read.

```piper
[Notify]
class Editor {
    prop Name: string { get; set; } = "";
    [NotifyIgnore] prop Draft: string { get; set; } = "";
    prop IsValid => bool = Name.Length > 0;

    [Command] fn Save() { … }
    fn CanSave() => bool = IsValid;      // setting Name re-raises SaveCommand's CanExecuteChanged
}
```

`First` becomes a field and a property whose setter raises the changes:

```piper
mut __first_1: string = first;
prop First => string {
    get = __first_1;
    set {
        if __first_1 != value {
            __first_1 = value;
            OnPropertyChanged("First");
            OnPropertyChanged("FullName");
        }
    }
}
```

### `services` and `endpoints` (dependency injection and web APIs)

`services` is in [Piper.Plugins.Services](../plugins/Piper.Plugins.Services/ServicesPlugin.cs), which works in any
program, and `endpoints` in [Piper.Plugins.Web](../plugins/Piper.Plugins.Web/WebPlugin.cs). A web program lists both
plugins in its piper.json and uses them together, as [samples/webapp](../samples/webapp/main.piper) does;
[samples/services](../samples/services/main.piper) uses `services` in a console program. Both are
`DeclarationKeyword`s, and each becomes a function.

```piper
services AppServices {
    singleton Clock = FixedClock("noon");   // made by this expression (or a `provider => …` factory)
    scoped Greeter => FriendlyGreeter;      // a service, and the type implementing it, which DI constructs
    transient Mailer;                       // a type DI constructs
}

endpoints Api "/api" {
    get "/hello/{name}" (name: string, greeter: Greeter) => greeter.Greet(name);
    post "/todos/{id:int}" async (id: int, todos: Todos) => { await todos.Save(id); id }
}
```

become:

```piper
fn AppServices(services: IServiceCollection) => IServiceCollection {
    if !PiperServices.Begin(services, AppServices) { return services; }     // once for each collection
    ServiceCollectionServiceExtensions.AddSingleton<Clock>(services, __provider_1 => FixedClock("noon"));
    ServiceCollectionServiceExtensions.AddScoped<Greeter, FriendlyGreeter>(services);
    ServiceCollectionServiceExtensions.AddTransient<Mailer>(services);
    services
}

fn Api(app: IEndpointRouteBuilder) {
    let __group_2 = EndpointRouteBuilderExtensions.MapGroup(app, "/api");
    EndpointRouteBuilderExtensions.MapGet(__group_2, "/hello/{name}", (name: string, greeter: Greeter) => greeter.Greet(name));
    EndpointRouteBuilderExtensions.MapPost(__group_2, "/todos/{id:int}", async (id: int, todos: Todos) => { … });
}
```

A program calls them as `AppServices(builder.Services)` and `Api(app)`.

- **Writing the output:** the plugin calls the extension methods through their classes (fully qualified, shortened
  above), so the code works whatever the user's file imports. A plugin can't add a `using`.
- **A singleton is shared:** one instance, used by every request and worker at once. So a `singleton` whose class
  has a `mut` field, or holds a `List` or another value that isn't safe to share, is a warning, here and in a
  `server` or `host`, unless the field is private and only used inside a `lock` (see [shared
  state](language.md#threads-and-locks)): `ListLog is a singleton, one instance used by every request and worker at
  once, but its 'lines' holds a List<string>, which two of them could change at once.` An `IEnumerable` DI gives is as
  shareable as what's in it. A scoped or transient service
  isn't shared, and isn't reported, nor is a class marked `[Shareable]`, safe by means the compiler can't see.
- **Several implementations** of one service each say `many`, after their lifetime. What uses them takes an
  `IEnumerable`, which .NET gives every one, in the order they're registered:

  ```piper
  services AppServices {
      singleton many Handler => AuditHandler;
      singleton many Handler => MailHandler;
      singleton Bus;                              // class Bus(handlers: IEnumerable<Handler>)
  }
  ```

  Each can have its own lifetime, and they can come from several blocks, and a `server`'s or `host`'s own clauses. A
  service registered twice without `many` is an error, as the later would replace the earlier, and so is one
  registered both with it and without. So is a class or handler taking a plain `Handler`, or `GetRequiredService<Handler>()`: .NET
  would give the last registered, so what a program does would depend on the order of its lines (`Handler is registered with
  'many', so there can be several: take an IEnumerable<Handler>`). The checks below follow an `IEnumerable<Handler>` to every
  handler; when none is registered it's empty, which isn't reported.
- **Keyed services** tell several of one service apart by a key, and each is taken by its own, with .NET's attribute:

  ```piper
  services AppServices {
      singleton Cache["fast"] => MemoryCache;
      singleton Cache["big"] = DiskCache("/var/cache");
      singleton Shop;                             // class Shop([FromKeyedServices("fast")] cache: Cache)
  }
  ```

  The attribute goes on a class's parameter or a handler's: an endpoint's, a worker's, a hook's or a health check's
  (`worker ([FromKeyedServices("big")] cache: Cache) => …`). A provider is asked with `GetRequiredKeyedService<Cache>("fast")`. A key is a
  constant string, written out or a `const`, so a `server`, a `host` or a provider the program builds is checked for it: `No Cache is
  registered as "fats"; there are "big" and "fast"`. The same key twice for a service is an error. A keyed service isn't a plain
  one: taking a `Cache` with no key, when all have keys, is an error that lists them. `many` can't have a key.
- **Open generics** register a generic type once, whatever its arguments:

  ```piper
  services AppServices {
      scoped Repository<> => SqlRepository<>;     // any Repository<T> is a SqlRepository<T>
      scoped Repository<Audit> => AuditLog;       // but this one is an AuditLog
      scoped Orders;                              // class Orders(repository: Repository<Order>)
  }
  ```

  As in C#, there's a comma for each argument after the first (`Map<,> => HashMap<,>`). The class has to implement the service for any
  type, with the same type parameters in the same order, or it's an error, where .NET would throw as it ran. One registered with its
  arguments is used before an open one, in whichever order they're written. With `many`, an `IEnumerable<Repository<Order>>` has
  both. The checks follow what's taken: `Orders` needs what a `SqlRepository<Order>` needs. .NET doesn't know a trait that a type
  parameter must have, so with `class SqlRepository<T: Entity>`, taking a `Repository<int>` is an error here: `its T has to be an
  Entity, which int isn't`. .NET makes each instance itself, so an open generic can't be given a value or a factory (`=`), and it can't
  have a key.
- **Including another block**, as a `server` or `host` uses one, and replacing some of its services, as a test does:

  ```piper
  services TestServices {
      services AppServices;                       // everything it registers,
      singleton Clock = FixedClock("midnight");   // but this Clock, not its own
  }
  ```

  A block's own registrations replace those of the blocks it includes, wherever each is written, whatever their lifetimes, and with a key
  or for an open generic too. A `many` adds to theirs instead. A block registers its services in a collection once, however many include it,
  so two that share a third don't register its `many` handlers twice. Two included blocks that register the same service are an error where
  they meet, as which is used would depend on their order (`Basics and Other both register Clock`): register it there too, to
  say which. So is a block that includes itself, through others too. The checks below are of what's left once it's replaced. The name can also be a function
  written by hand that takes the services, and more in brackets (`services AddStore("shop.db");`). It isn't a block, so it runs each time it's included.
- **What's wrong wherever it's used** is an error at the registration to change: a singleton whose class takes a scoped
  service of the same block (`Cache is a singleton, but takes Session, which is scoped: it would keep the first scope's for every
  other`), which .NET allows without a word unless it's asked to validate, and a class that needs itself, through the
  constructors of what it takes (`Billing → Orders → Billing`), and one that takes an optional with no default (`label: string?`): DI
  never has a `string?` to give, nor a `Cache?` where a `Cache` is registered, so write `label: string? = null`. A service that nothing in the block registers isn't
  reported, as the block may be only part of a program's. A `server` or `host` using it knows the whole, and checks that.
- **Without the web:** a console program builds a provider from the function and asks it for services:

  ```piper
  let provider = AppServices(ServiceCollection()).BuildServiceProvider();
  let reminder = provider.GetRequiredService<Reminder>();
  ```

  All that's registered is in sight where a function makes the `ServiceCollection()` and builds the provider, so it's checked
  for what's missing. DI makes a service only when it's asked for: one asked for there that can't be made is an error (`Reminder
  can't be made, so asking for it throws: Reminder → Clock, which nothing registers`), and any other class lacking something is a
  warning at `BuildServiceProvider()`. Where a function builds several providers, each has only what its own collection was given.
  A `test` is checked only for what it asks for, as it may build part of a program. Where a
  registration could be out of sight, as for a [server](#a-server), the error is a warning, and the warning isn't given.
  `GetService<T>()` isn't checked: it gives a `T?`.

- **Packages and frameworks:** the services plugin lists the `Microsoft.Extensions.DependencyInjection` package, and
  the web plugin the `Microsoft.AspNetCore.App` framework, so a program needs only `"plugins"` in its piper.json. A web
  program gets dependency injection from ASP.NET Core, whose newer version wins over the package's.
- **Answering an api:** `endpoints Api: TrackerApi "/api" { … }` answers an `api` declaration (the [api
  plugin](#api-an-apis-shape-and-a-typed-client)), whose typed client calls it, and is checked against it: every call
  answered, each handler taking what its call sends and answering its type.
- **Routes** use ASP.NET Core's route syntax, so in `"/users/{id}"` the `{id}` is a route parameter: as in C#, only a `$"…"` string
  interpolates, so a plain string's braces are the route's own.
- **Typed links:** an endpoint can be named, between its verb and its route, and then has a route function in
  `<Group>Routes`, which makes its path. Its parameters are the route's values, with the types the handler takes them
  as, so a link with the wrong type, or to an endpoint that isn't there, doesn't compile:

  ```piper
  endpoints Site {
      get Lot "/lots/{id:int}" (id: LotId) => LotPage(id);
      get Files "/files/{*path}" (path: string) => FilePage(path);
  }

  <a href={SiteRoutes.Lot(lot.id)}>{lot.title}</a>     // "/lots/7"
  SiteRoutes.Files("photos/a b.jpg")                    // "/files/photos/a%20b.jpg"
  ```

  Each value is escaped for the path (a catch-all, `{*path}`, keeping its `/`s), and numbers, dates and ids are written
  in the invariant culture, as ASP.NET Core reads them. The group's prefix is included.

  **Query values** are parameters too, after the route's: those the handler takes that aren't in the route and are of a
  simple type (`string`, a number, `bool`, a date, `Guid`) or optional. Required ones come first; optional ones default
  to None, and are left out of the link when they are:

  ```piper
  get Search "/search" (q: string?, page: int?, auction: Auctioneer) => …;   // `auction`, a service, isn't one

  SiteRoutes.Search()                         // "/search"
  SiteRoutes.Search(q: "a&b", page: 2)        // "/search?q=a%26b&page=2"
  ```

  The plugin judges them from the types as written, before types are known, so a required query value of the
  program's own type (`page: PageNumber`) isn't seen; make it optional, or a builtin type.
- **Forms:** a handler taking a `Form<T>` (from Piper.Web) gets a posted HTML form read into the record `T`:

  ```piper
  record NewLot(title: string, startPrice: decimal, reserve: decimal?, category: Category, featured: bool)
      requires (reserve ?? startPrice) >= startPrice;

  post Create "/lots" (form: Form<NewLot>) => match form.Result {
      Ok(lot) => Listed(Save(lot)),
      Err(errors) => NewLotPage(Some(form), Some(errors)),   // shown again, as it was filled in, with what's wrong
  };
  ```

  - Each field is read from the form field of its name, by its type: text as it is; numbers (in the invariant culture,
    as browsers send them), dates, `Guid`s, enums and newtypes by parsing; a `bool` from a checkbox; and an optional
    field is None when empty.
  - `form.Result` is `Ok(record)`, or `Err(errors)`: a `FormErrors<NewLot>`, with `errors.For("startPrice")` the
    message for a field that's missing or isn't a value of its type ("'lots' isn't a number."), `errors.Form` the
    message for the whole form, and `errors.All` every message. `form.Text("title")` is what was sent, to fill the form
    in again. The field names given to `For` and `Text` are checked against the record's fields when they're
    constants: `errors.For("price")` is an error (PIP0511) listing them. (Any .NET method can ask for the same check,
    by marking a parameter `[PiperFieldName]`, from Piper.Runtime: its string names a field of a type argument of the
    method's type.)
  - **Every mistake at once:** each of the record's `requires` is checked wherever the fields it mentions were read, so
    a start price that isn't a number doesn't hide an empty title. Give each a message for people
    ([`else "…"`](language.md#preconditions-and-invariants)): one whose condition mentions a single field
    (`requires title.Trim().Length > 0 else "Give the lot a title."`) is that field's error (unless the field has one
    already), and any other the form's (several are put together, as sentences). Without a message, the condition
    itself is shown, which suits only a developer. (The compiler gives each record with `requires` a table of them,
    `__PiperRequirements`, which is how the form checks them one by one.)
  - **Typed forms:** `<form for={NewLot} method="post" …>` says which record the form is read into, and the name of each
    `input`, `select` and `textarea` written in it is checked against the record's fields: `name="startprice"` is an
    error (PIP0510) listing them. `for` isn't sent to the browser. Inputs a component or a hole makes aren't seen.
  - **Anti-forgery:** every `<form method="post">` in markup gets a hidden anti-forgery field, made for the request its
    page answers, and a `Form<T>` checks it before reading the form: a post without a valid one (a forged one, from
    another site) is a 400. It needs ASP.NET Core's antiforgery: `builder.Services.AddAntiforgery()`.
- **htmx** ([htmx.org](https://htmx.org), Zero-Clause BSD) for pages that update in part, with no JavaScript written:
  - **Served by the app:** each `endpoints` group maps `/_piper/htmx.min.js` (htmx 2.0.4, in Piper.Web; once per app),
    and `<Htmx.Script />` in a page's `<head>` loads it. It also sends the page's anti-forgery token as a header with
    every request htmx makes, so an `hx-post` on a button (with no form, so no field for the token) passes a
    `Form<T>`'s check as a form does.
  - **Layouts:** `endpoints Site layout Page { … }`, with `fn Page(body: Html) => Html`. An endpoint's markup is put in
    the layout for a browser loading the page, and sent alone, as the fragment htmx swaps in, when htmx asks (but in
    full for an `hx-boost`ed link, or history being restored, which want the page). So each handler is written once,
    for both:

    ```piper
    fn Page(body: Html) => Html = <html><head><Htmx.Script /></head><body>{body}</body></html>;

    endpoints Site layout Page {
        get Lot "/lots/{id:int}" (id: LotId) => LotView(id);              // the page, or just the fragment
        post Bid "/lots/{id:int}/bids" (id: LotId, form: Form<NewBid>) => match form.Result {
            Ok(bid) => PlaceBid(id, bid),
            Err(errors) => BidForm(id, Some(errors)),
        };
    }

    <button hx-post={SiteRoutes.Bid(lot.id)} hx-include="#amount" hx-target="#bids">Bid</button>
    ```

    The answer then varies by `HX-Request` (said in its `Vary` header), for caches.
  - **Live pages:** the server pushes fragments to the pages watching a topic, which htmx swaps in, so a price, a list
    or a countdown changes on every open page when it changes on the server. A page watches with htmx's server-sent
    events extension (htmx-ext-sse 2.2.2, Zero-Clause BSD, which `<Htmx.Script />` also loads), connecting to
    `Live.Url(topic)`, and elements in it say which events they swap in:

    ```piper
    <section hx-ext="sse" sse-connect={Live.Url($"lot-{lot.id}")}>
        <span sse-swap="price">{lot.current:C}</span>
    </section>
    ```

    Anything that changes it (a handler, the actor holding the lot) publishes the new fragment, by topic and event:
    `Live.Publish($"lot-{id}", "price", <span>{price:C}</span>)`, which says how many pages it went to. The app serves the
    connections at `/_piper/live` (mapped by every endpoints group, once per app): each sends its topics' events as
    they're published, and a comment every 15 seconds so proxies keep it open. A page that can't keep up has its oldest
    updates dropped rather than holding the publisher up, and a page that closes stops watching. There's no state per
    page beyond its connection, and the topics are the process's: an app on several pods publishes on each (from the
    actor that holds the state, say), as each pod's pages connect to it.
  - **All of it together:** [apps/auction](../apps/auction/README.md) is an auction site using markup, typed links,
    forms, a layout, htmx and live pages, with each lot an actor.
  - **`HtmxRequest`:** a handler taking `(htmx: HtmxRequest)` reads what htmx sent (`htmx.IsHtmx`, `Boosted`,
    `Target`, `TriggerId`, `TriggerName`, `CurrentUrl`), and tells it what to do next with response headers:
    `Redirect(url)`, `PushUrl(url)`, `ReplaceUrl(url)`, `TriggerEvent("bid-placed")` (for other parts of the page to
    react to, with `hx-trigger="bid-placed from:body"`), `Retarget(selector)`, `Reswap("outerHTML")` and `Refresh()`.
    `Redirect`, `PushUrl` and `ReplaceUrl` take a `Url` too, so `htmx.Redirect(url$"/search?q={text}")` encodes the
    hole; a plain `$"…"` with text in a hole is a warning (PIP0406) saying so.
- **Piper's types in requests and responses:**
  - An optional handler parameter, `(name: string?, page: int?)`, is None when the request leaves it out, rather than a
    400. (C# gets it as `Option<string>?`, which ASP.NET Core treats as optional, and parses with `Option`'s `TryParse`.)
  - Records, Options and enums are JSON as [the language describes](language.md#json): None is `null`, and a variant
    is its name or an object naming it in `"kind"`.
  - A request body that a record's `requires` rejects is answered 400 before the handler runs, so a record's invariants
    validate the request.
  - A handler returning [markup](language.md#markup) (`Html`) answers with a page, `text/html`, as do `Some(page)` and
    `Ok(page)`: `get "/lots/{id:int}" (id: LotId) => LotPage(id);`, where `LotPage` returns `Html?`, is the page or a 404.
  - A handler returning an Option answers 200 with the value, or 404 for None, and one returning a Result answers 200
    with the value, or the error as ProblemDetails. Awaited results count too, and `Ok(None)` is a 404:

    ```piper
    using Piper.Web;

    [Status(409)]                                  // every error of this enum is a 409 Conflict…
    enum LoanError {
        [Status(404)] UnknownBook(code: string),   // …but this one is a 404
        OutOnLoan(code: string, until: string),
    }

    endpoints Library {
        get "/books/{code}" (code: string, books: Books) => books.Find(code);   // Book?: 200 or 404
        post "/loans/{code}" (code: string, books: Books) => books.Lend(code);  // Result<Loan, LoanError>
    }
    ```

    `Err(LoanError.OutOnLoan("emma", "Friday"))` answers 409 with
    `{"type": "…", "title": "Conflict", "status": 409, "kind": "OutOnLoan", "code": "emma", "until": "Friday"}`: the
    error's JSON (a variant's `kind` and fields, or a record's fields) as extension members. A field named `detail`,
    `title`, `type` or `instance` fills that member instead, if it's a string (and one named `status` is left out). A
    string error is the `detail`. Without `[Status]` on the variant or its enum (or record), an error is a 400.
  - That's done at run time by Piper.Web, which comes with the plugin: each endpoint gets an ASP.NET Core endpoint
    filter, but only if its handler returns an Option or Result, so other handlers cost nothing and answer as before.
  - **OpenAPI** (and anything else reading an endpoint's metadata, such as Swashbuckle or
    Microsoft.AspNetCore.OpenApi) is told what each endpoint answers, from its handler's type, as it's answered: the
    library's `/books/{code}` is 200 with a `Book`, or 404; `/loans/{code}` is 200 with a `Loan`, or a ProblemDetails
    with 404 or 409, the statuses `LoanError`'s `[Status]`es give. A handler whose error is an
    [error set](language.md#errors-as-values-result) lists only its members' statuses: `Result<Book,
    LoanError.UnknownBook>` is 404 alone, and `LoanError.Closed | string` 409 or 400, though C# sees the whole enum, or
    `object` (the compiler records the set on the handler, as `[return: PiperErrors(…)]`). Markup is 200 `text/html`.
    In C#, these are `.Produces<Book>(200).Produces(404)`, written by hand beside the handler, where they can come to
    disagree with it. Piper.Web's own routes (htmx's script, live pages' stream) are left out of the description.
  - **OpenAPI tags** group endpoints in API documentation: `tags "Books"` after a group's route tags each of its
    endpoints, and an endpoint's own (`post "/{code}/loans" tags "Loans", "Admin" (…) => …;`) replace the group's.
    Without them, an endpoint is tagged with its declaration's name (`Library`), rather than ASP.NET Core's default,
    the application's name for every endpoint. Tags aren't policies, so they need no `policies` block.
- **Checks** report at the clause what ASP.NET Core would only find when the program runs, or not at all:
  - a service registered twice (the later would silently replace the earlier)
  - a route mapped twice with the same verb
  - a route parameter (`{postId}`) that no handler parameter takes
  - a handler parameter without a type (ASP.NET Core reads the types to bind the request)
  - an error type answered as ProblemDetails with a field named `status`, which would be left out, as ProblemDetails
    has its own (a warning, at the field)

  Errors in a handler's own code are reported in the handler, as for any lambda.

#### Who may call an endpoint, and how often

Words after a group's route apply to every endpoint in it. Words after an endpoint's route apply to it, replacing the
group's word for the same concern:

```piper
endpoints Admin "/admin" authorize "admin" ratelimit "api" {
    get "/users" (users: Users) => users.All();
    get "/status" anonymous () => "up";                     // anyone, in a group needing "admin"
    post "/import" authorize "owner" ratelimit "uploads" (users: Users) => …;
    get "/export" ratelimit off (users: Users) => …;        // not limited
    get "/report" cors "partners" cache "short" () => …;
}
```

| Word | Means | ASP.NET Core |
|---|---|---|
| `authorize` | signed-in users only | `RequireAuthorization()` |
| `authorize "a", "b"` | users the policies named allow | `RequireAuthorization("a", "b")` |
| `anonymous` | anyone | `AllowAnonymous()` |
| `ratelimit "p"`, `ratelimit off` | limited by the policy named, or not limited | `RequireRateLimiting("p")`, `DisableRateLimiting()` |
| `cors "p"` | other sites' pages may call it, as the policy says | `RequireCors("p")` |
| `cache`, `cache "p"` | responses are cached | `CacheOutput()`, `CacheOutput("p")` |
| `idempotent` | a request retried with its `Idempotency-Key` runs once (see [below](#idempotent-endpoints)) | Piper.Web's `PiperIdempotency` |

`authorize` with `anonymous`, or a word given twice in one place, is an error, as is `ratelimit` or `cors` without a
policy's name.

#### Idempotent endpoints

A client that times out on a POST can't tell whether it ran, so it retries, and adds the issue twice. `idempotent`
makes a retry safe:

```piper
endpoints Api "/api" authorize idempotent {                // the group's posts, puts, patches and deletes
    post "/issues" async (issue: NewIssue, db: TrackerDb) => await AddIssue(db, issue);
    get "/issues/{id:int}" async (id: IssueId, db: TrackerDb) => await FindIssue(db, id);   // gets aren't affected
}
```

- **The key:** a request with an `Idempotency-Key` header (a UUID the client makes, and sends again with each retry)
  runs once. A repeat is answered with the first one's response (its status, content type, `Location` and body),
  marked `Idempotent-Replayed: true`, and the handler doesn't run. A request without the header runs as usual.
- **Refused:**
  - **409** for the key while the first request with it is still running;
  - **422** for the key on a different request (another method, route, query or body);
  - **400** for a key that's empty or longer than 255 characters.
- **Failures run again:** a response of 500 or over, or an exception, isn't kept, so a retry runs again.
- **Per user:** keys are kept per signed-in user, so one user's key can't replay another's response. A user is told by their id
  (.NET's name identifier claim, or a token's `sub`) and who issued it, by their name if they have no id, or by all their claims if they
  have neither. Callers who aren't signed in share their keys, so a client should make each one a new UUID. The middleware
  runs after the policies', so a repeat is authorized and rate limited as the first was.
- **Where keys are kept:** the `IIdempotencyStore` the server registers. Without one, it's an in-memory store, which
  suits one process and tests. For a service with several pods, the data plugin's `idempotency;` adds a table to a
  database (see [`data`](#data-ef-core-databases)) and `DatabaseIdempotency` keeps keys there, so any pod answers a
  retry the same way:

  ```piper
  database TrackerDb { …; idempotency; }

  server TrackerServer(settings: Settings) {
      singleton IIdempotencyStore = DatabaseIdempotency.Store(() => Open(settings));
      …
  }
  ```
- **How long:** a running request holds its key for two minutes, after which one whose process died no longer blocks
  its retries. Responses are kept for 24 hours. Both can be changed by registering
  `singleton IdempotencyOptions = IdempotencyOptions() { Lease: …, Keep: … };`.
- **Checked:** `idempotent` on a `get` is an error, since a GET is idempotent already. On a group, it passes the
  group's gets by.
- **Without a server:** a `server` adds the middleware. An app built by hand calls `PiperIdempotency.Use(app)` after
  its policies' middleware and before mapping the endpoints.

A `policies` declaration defines the policies:

```piper
policies Security {
    authorize "admin" roles "Admin";
    authorize "staff" claim "department" = "IT", "Ops";
    authorize "members";                                    // any signed-in user
    ratelimit "api" fixed 100 per minute;
    ratelimit "burst" sliding 20 per 10 seconds segments 5;
    ratelimit "tokens" bucket 50 refill 10 per second;
    ratelimit "uploads" concurrent 2 per user;              // for each user, not shared by everyone
    ratelimit "sign-in" fixed 5 per minute per address;
    cors "partners" origins "https://partner.example";
    cache "short" expire 30 seconds;
}
```

It becomes two functions, since policies are registered before the app is built and the middleware is added after:

```piper
let builder = WebApplication.CreateBuilder();
Security(builder.Services);                                         // AddAuthorization, AddRateLimiter, AddCors, …
builder.Services.AddAuthentication("Cookies").AddCookie("Cookies"); // how users sign in: the app's choice
let app = builder.Build();
UseSecurity(app);                                                   // the middleware, in the order ASP.NET Core needs
Admin(app);
```

- **Rate limits:**
  - `fixed`: at most N calls in each window.
  - `sliding`: at most N calls in any window, counted in segments.
  - `bucket`: a bucket of tokens, refilled each period.
  - `concurrent`: at most N calls at once.

  A call over the limit is answered **429 Too Many Requests**, not ASP.NET Core's default 503. Counts are
  expressions, so constants and configuration work. Times are `per minute`, `per 10 seconds`, or `expire 30 seconds`,
  in milliseconds, seconds, minutes or hours.
- **Whose limit it is** comes last. Without it, everyone shares one, so one busy client can use it up for the rest.
  - `per user`: each signed-in user has their own, by their id (.NET's name identifier claim, or a token's `sub`), or their name if
    there's none. Where nobody is signed in, it's by address.
  - `per address`: each client's address has its own, whoever is signed in, as suits signing in. For IPv6 it's the /64
    network, as one client commonly has all of one.

  Behind a proxy, every client has the proxy's address unless the server is [`forwarded`](#a-server). Counts are kept in
  memory, so with several pods each counts for itself.
- **Authorization:** `roles` requires one of the roles, `claim` a claim (with one of the values given, if any), and a
  policy with neither any signed-in user.
- **Signing in** (cookies, JWT bearer tokens, an identity provider) is the program's own setup, as JWT bearer needs a
  package and its keys.
- **Middleware:** `UseSecurity` adds only what the policies need: CORS, authentication and authorization, the rate
  limiter, then output caching, in that order.
- **Checks:** the plugin compares the endpoints with the `policies` blocks. These are warnings, since a program can
  register policies in its own code:
  - an endpoint naming a policy no `policies` block declares (a typo such as `ratelimit "apii"`)
  - a declared policy no endpoint uses
  - endpoints using policy words in a program with no `policies` block at all

#### A server

`server` says what a web app is made of, rather than the builder code that makes it, and becomes the function
building it, with its middleware in the order ASP.NET Core needs:

```piper
server TrackerServer(settings: Settings, clock: Clock) {
    config smtp: Smtp;                              // a `config`, read as it starts, registered, and named
    urls settings.url;                              // a URL or a list of them
    https certificate settings.pfx;                 // HTTP redirected to HTTPS, serving this certificate
    logging off;
    services AppServices;                           // a `services` block, with its arguments if it takes any
    database db: TrackerDb from "Database";         // the database the configuration chooses, one per request
    singleton Clock = clock;                        // or registrations of its own, as `services` writes them
    policies Security(settings);                    // registered, and its middleware added before the endpoints
    configure {                                     // anything else, written against `builder`
        builder.Services.AddAuthentication("Cookies").AddCookie("Cookies");
    }
    problems;                                       // errors as ProblemDetails
    openapi;                                        // /openapi/v1.json, with the openapi plugin
    endpoints Api, Admin;
    mcp "/mcp" authorize { tools Api; }             // the endpoints as tools for AI agents (below)
    health "/healthz" ready "/ready" {
        check "database" async (db: TrackerDb) => await db.Database.CanConnectAsync();
    }
    worker every 1 minute (db: TrackerDb) => Purge(db); // background work: each minute, or for the app's life
    hosted Mailer;                                  // a .NET hosted service (a BackgroundService)
    starting (db: TrackerDb) => db.Warm();          // run once listening, before it's ready and its workers start
    drain 5 seconds;                                // asked to stop: unready, but still serving, for this long
    stopping (jobs: Jobs) => jobs.Finish();         // then this runs, and is waited for
    bus from "Messaging";                           // messaging: a bus over the configured transport, then
    consume Billing(settings);                      // consumers and outbox relays for the app's life
    relay DatabaseOutbox.Store(() => Db(settings));
    projections StockLevels from store into views;  // projections run, with the data plugin (below)
    shutdown 30 seconds;
}

async fn Main() => Task = await TrackerServer(Load(), SystemClock()).RunAsync();
```

- **What it becomes:** `fn TrackerServer(settings: Settings, clock: Clock) => WebApplication`. Its parameters are
  what the app is made from, so a test gives it others (`TestClient.Start(() => TrackerServer(settings,
  FixedClock(noon)))`) and `Main` runs it. The builder is `builder` and the app `app`, in `configure` and `use`.
- **Order:** registrations run in the order written, then the app is built and its middleware added: `problems` first
  (so it sees every exception), then `https`, then `use { … }` blocks (the app's own middleware, `app.Use(…)`), then the policies'
  (CORS, authentication, authorization, rate limits, caching), then [idempotent endpoints'](#idempotent-endpoints)
  replays, then health, OpenAPI and the endpoints. Writing
  `UseSecurity(app)` after the endpoints, where it silently does nothing, can't happen.
- **`provider`:** `provider store: IEventStore from "Events";` makes the implementation of a service the
  configuration chooses (see [Providers](#providers-chosen-by-configuration)) and registers it, naming it `store` for
  the clauses after. A provider that can't be made (an unknown name, a missing setting, a package not brought) stops
  the app as it starts, saying why. A `host` has it too.
- **`database`:** `database TrackerDb from "Database";` registers a [`database`](#data-ef-core-databases)
  declaration's class as a scoped service, one per request as EF Core's `AddDbContext` does, on the database the
  configuration chooses: `Database:Provider` (`sqlite`, the local one, if it isn't set; `sqlserver`; `postgres`) and
  `Database:Connection`. So the same program runs on a SQLite file on a laptop and on PostgreSQL in a cloud, by
  configuration, each provider's EF Core package brought in piper.json. `database db: TrackerDb from "Database";`
  also names `db`, a function making one, for the clauses after: `relay DatabaseOutbox.Store(db);`.
  `database db: TrackerDb(settings.provider, settings.connection);` takes them from a `config` record the program
  has instead, as apps/tracker's server does, whose tests give each its own database. An unknown provider, a missing
  connection or a missing package stops the app as it starts, saying which. `migrate` at the end
  (`database db: TrackerDb from "Database" migrate;`) applies the database's waiting
  [migrations](#migrations-a-databases-shape-and-the-sql-that-changes-it) as the app starts. A `host` has it too; it
  needs the data plugin.
- **`projections`:** `projections StockLevels, LowStock from store into views;` runs each
  [projection](#projections-the-read-side) while the app runs, reading `store`'s events (an `IEventStore`) into the
  database `views` makes (a function, as `database views: Views from "Views";` names one), every second or
  `every 5 seconds`. Every node runs it, and one at a time applies events, through its lease. A `host` has it too; it
  needs the data plugin.
- **`sources`:** `sources (configuration: IConfigurationBuilder) => configuration.AddAzureKeyVault(…);` adds where
  configuration comes from beyond appsettings.json and the environment, from any provider (a key vault, a cloud's
  secrets manager, mounted files), chosen by the app. It's added before anything reads configuration, wherever it's
  written, so every `config` sees it. A `host` has it too.
- **`config`:** `config Smtp;` reads a [`config`](#config-typed-configuration) record from the app's configuration
  (appsettings.json, environment variables) as the app is built, so a missing or invalid value stops it at startup,
  listing every problem, rather than failing the first request that needs it. It's registered as a singleton, and as
  `IOptions<Smtp>` for code written for .NET's options. `config smtp: Smtp;` also names it for the clauses after:
  `urls smtp.url;`, `policies Security(smtp);`.
- **Settings that change as it runs:** a `Smtp` is what it was at startup, and so is what the clauses made with it. To
  have a change to appsettings.json (or any source that says when it changes) without a restart, take .NET's own types
  instead, which `config Smtp;` registers too, in a `host` as well:

  ```piper
  class Mailer(smtp: IOptionsMonitor<Smtp>) {              // using Microsoft.Extensions.Options;
      fn Send(message: string) => Post(smtp.CurrentValue.host, message);          // as it is now
  }
  get "/from" (smtp: IOptionsSnapshot<Smtp>) => smtp.Value.from;                  // the same all through a request
  ```

  `smtp.OnChange((now, _) => …)` runs when a setting has really changed, not each time the file is saved. A change to what
  the `config` doesn't allow is logged as an error, under `Piper.Configuration`, with every problem, and the settings there were are
  kept, where .NET's own would throw at whatever asked next. Environment variables are read only as it starts, and win over
  appsettings.json. A singleton that takes an `IOptionsSnapshot`, which is scoped, is an error: it takes an `IOptionsMonitor`.
- **`https`:** HTTP requests are redirected to HTTPS (`UseHttpsRedirection`), and outside Development browsers are
  told to use only HTTPS from then on (`UseHsts`). The certificate it serves can be given, for every https:// address:
  - `https certificate "server.pfx";`, or `… password secret;` for a .pfx file with one;
  - `https certificate "/tls/tls.crt" key "/tls/tls.key";` for PEM files, as a Kubernetes TLS secret mounts them.

  Each is an expression, so it can come from a `config` (`config tls: Tls;` then `https certificate tls.path password
  tls.password;`). The file is loaded as the server binds its HTTPS address, so a missing or unreadable one stops the
  app as it starts, saying which; a test's `TestClient` serves from memory, so needs no file, and isn't redirected.
  Without `certificate`, Kestrel's own is used: its configuration (`Kestrel:Certificates:Default`), or the development
  certificate. `urls` written as literals with no https:// address is a warning, as there'd be nowhere to redirect to,
  unless the server is behind a proxy (`forwarded`).
- **`forwarded`:** behind a proxy that ends TLS (a Kubernetes ingress, a load balancer), each request's scheme and
  client address are the ones the proxy saw, from its `X-Forwarded-Proto` and `X-Forwarded-For`
  (`UseForwardedHeaders`, first in the pipeline). So `https` redirects only what really arrived as HTTP, while the app
  itself listens on http://, and links, logs and rate limits see the client rather than the proxy.
  - `forwarded;` believes any proxy, as ASP.NET Core's `ASPNETCORE_FORWARDEDHEADERS_ENABLED` does. That suits an app
    only the proxy can reach, as in a cluster.
  - `forwarded from "10.0.0.0/8", "192.168.1.1";` believes only those networks and addresses. A literal that isn't
    one is an error.

  Without `forwarded`, the headers are ignored, as anyone could send them.
- **`problems`:** an exception is a 500 ProblemDetails (`UseExceptionHandler`), and a status without a body, such as a
  route nothing maps, gets one (`UseStatusCodePages`).
- **`health`:** ASP.NET Core's health checks. With only a path, it runs every check. With `ready` too, the first is
  liveness, healthy while the app runs (so Kubernetes doesn't restart it because a database is down), and `ready`
  runs the checks (so it's sent no requests until they pass). A check is a handler whose parameters are services,
  resolved from a scope of their own: healthy when it gives `true` (or a `HealthCheckResult` saying so), unhealthy
  when it gives `false` or throws. They answer 200 `Healthy` or 503 `Unhealthy`. Probes are left out of traces and
  of ASP.NET Core's request metrics, as Kubernetes asks every few seconds: their requests' spans aren't recorded, so
  no OpenTelemetry setup exports them, or a check's own calls.
- **`starting`:** a handler whose parameters are services (a `CancellationToken` is cancelled if it's asked to stop
  meanwhile), run once the app is listening, in the order written: migrating a database, warming a cache. Until they've
  all finished, `ready` answers 503 and workers wait, while liveness passes, so Kubernetes neither restarts the pod nor
  sends it requests. One that throws stops the app with exit code 1, so the orchestrator restarts it. A test waits for
  them with `await PiperHost.WhenStarted(app.Services)` (`using Piper.Hosting;`), which throws if one failed.
- **`drain`:** once asked to stop, `ready` answers 503 straight away, but requests are still served for this long
  (`drain 5 seconds;`), so whatever routes requests to the pod (a Kubernetes Service, a load balancer) stops sending
  them before it stops taking them. Kubernetes sends SIGTERM as it starts removing the pod from its Services, not after,
  so without a drain the requests already on their way fail. Then the `stopping` hooks run. Its time comes on top of
  `shutdown`'s. It's a warning without a `ready` path, as nothing would tell the routing, and when it's longer than
  `shutdown`.
- **`stopping`:** a handler whose parameters are services, run when the app is asked to stop (Ctrl+C, or SIGTERM from
  Kubernetes), after any `drain`, and waited for before workers are asked to stop and the server stops: finishing work
  in hand, telling others it's going. A `CancellationToken` is cancelled when the time to stop runs out. `shutdown`
  says how long the hooks, workers and requests in flight have, ASP.NET Core's `ShutdownTimeout` (30 seconds without
  it), after any drain.
- **`Shutdown`** (`using Piper.Hosting;`): a worker or hook can take one instead of a `CancellationToken`, to tell
  "take no more work" from "time's up":
  - `Requested` is cancelled once the drain is over, before the `stopping` hooks: take no more work, but finish what's
    in hand.
  - `Ending` is cancelled shortly before the time to stop runs out: give back what isn't finished, or save where it
    got to, and return. That's 5 seconds before the end, or halfway through `shutdown` if that's sooner, or as
    `shutdown 20 seconds hand back 8 seconds;` says (which must be shorter than `shutdown`).
  - `Remaining` is the time left (`Timeout.InfiniteTimeSpan` until it's asked to stop).

  A worker's plain `CancellationToken` is cancelled later than `Requested`, as workers are asked to stop, after the
  `stopping` hooks. [apps/grid](../apps/grid/main.piper)'s workers finish the chunk in hand on `Requested`, and give
  it back to the coordinator on `Ending`.
- **The order,** with them all: listening; `starting` hooks; ready, and workers start. Asked to stop: unready; the
  drain; `stopping` hooks; workers asked to stop and requests finished; stopped.
- **`worker`:** a handler run in the background as the app starts, whose parameters are services; a
  `CancellationToken` parameter is cancelled as the app stops, and the app waits for the worker to finish. Without
  `every` it runs for the app's life, with its services from one scope, and if it throws, the app logs it and stops,
  as .NET's hosted services do, rather than carrying on without it:

  ```piper
  worker async (jobs: Jobs, stopping: CancellationToken) => await RunWorkers(jobs, stopping);
  worker every 30 seconds (lots: Lots) => lots.CloseEnded();
  worker every tick (auction: Auctioneer) => auction.Tick(DateTime.UtcNow);   // a TimeSpan, a parameter here
  ```

  With `every` (`every 30 seconds`, `every minute`, or a `TimeSpan`), it runs as the app starts and then once each
  period, each run with a scope of its own (so a database context is fresh each time); a run that throws is logged,
  and the next runs as usual. A worker taking a period as the server's parameter lets a test give it one long enough
  not to interfere ([apps/auction](../apps/auction/web/site.piper) does). A test's `TestClient` starts and stops
  workers with the app.
- **`hosted Mailer;`:** a .NET hosted service, a class implementing `IHostedService` (such as a `BackgroundService`),
  started and stopped with the app: `AddHostedService`.
- **Checks:** a clause given twice that can only be given once (`urls`, `health`…), a service its own clauses register
  twice (unless each says `many`; one that replaces what a `services` block registers is fine), an endpoints block mapped twice, a
  server mapping no endpoints, and an unknown clause are errors. A server mapping endpoints that use policy words
  without a `policies` clause is a warning, as they'd be answered without the middleware they need.
- **What it needs, checked against what it registers.** Once the program is type-checked, the server is checked for
  what dependency injection would only find when a request comes in (a 500, or a failed health check):
  - a handler taking a service of the program's own (a class or trait; a record is a request's body) that nothing in
    the server registers, reported at the parameter: `S registers no Store, but this handler takes it`;
  - a health check, `stopping` hook or worker taking a class, trait or record nothing registers;
  - a class DI makes (`singleton Store;`, `scoped Repo => SqlRepo;`) whose constructor takes a service nothing
    registers, or a singleton taking a scoped service: a captive dependency, where one request's instance (a database
    context) would be kept for every other;
  - a class DI makes that needs itself, through the constructors of what it takes: `Billing can't be made, as it needs
    itself: Billing → Orders → Billing`. What takes an `IEnumerable<Handler>` needs what
    every handler does. A service made by a factory (`= provider => …`) isn't followed. This and a captive dependency are
    reported in a `services` block when it registers all that's involved;
  - a key nothing is registered with (`[FromKeyedServices("fats")]`), or none where every one has a key;
  - a handler or a class taking one of a service's several implementations (`many`) as if it were the only one;
  - endpoints using `authorize` in a server that adds no authentication scheme (`AddCookie`, `AddJwtBearer`,
    `AddScheme<…>`), which ASP.NET Core would only refuse at the first such request.

  What's registered is read from the server and the Piper functions it calls (its `services` and `policies` blocks,
  `configure`): each generic call given the service collection registers its type arguments (`AddSingleton<Clock,
  SystemClock>`, `AddDbContext<Db>`). These are errors, or warnings where a registration could be out of sight: a
  method of the program's own given the services or the builder, or a registration taking a `Type`
  (`AddSingleton(typeof(Store))`), other than of open generics (`AddScoped(typeof(Repository<>), typeof(SqlRepository<>))`).

#### Endpoints as tools for AI agents

`mcp` in a `server` serves its endpoints as tools, by the [Model Context Protocol](https://modelcontextprotocol.io), so an
agent (Claude, or any other that speaks it) can call them:

```piper
server App(settings: Settings) {
    endpoints Api, Reports;
    mcp "/mcp" authorize {
        tools Api;                              // every endpoint in the group
        tools Reports { Summary, ByProject };   // or only these
    }
}
```

A client is given the address, `https://…/mcp`, and whatever headers it signs in with. Nothing is served that a clause
doesn't name. With `tools Api;`, an endpoint added to `Api` later is offered to agents too; name them to choose each one.

- **A call is the request it stands for,** sent through the server's own pipeline without leaving the process. So
  everything that holds for the endpoint holds for the tool: `authorize`, rate limits, route constraints, `requires` and
  `idempotent`. It's made as the MCP request's caller: their headers are passed on, whichever they sign in by.
- **Its name** is the endpoint's (`get Lot "/lots/{id:int}"`), or its call's in the `api` the group answers. One with
  neither is an error, as a name made from the route would change when the route did.
- **Its description** is the endpoint's `///` comment, or its `api` call's. It's what an agent chooses a tool by, so one
  without is a warning.
- **Its arguments** are what a caller sends, by the handler's parameters' names, with the body under its own:
  `{ "projectId": 3, "issue": { "title": "Crash on save" } }`. An `idempotent` endpoint's tool also takes an
  `idempotencyKey`, so an agent can try again without doing it twice. A header the client itself sends can't be changed
  by an argument. Their schemas say [what `requires` does](#what-requires-says-in-a-schema).
- **Its answer** is the endpoint's JSON, with a schema. A list or a string is `{ "result": … }`, as clients of
  earlier versions take only objects. An error (a 404, a refusal's ProblemDetails) is a tool error saying what was wrong.
- **`authorize` and `ratelimit` after the address** are the address's own: with `authorize`, a client that isn't signed in
  gets a 401, rather than tools that all refuse it. A server can have several, at different addresses, such as one
  for admins.
- **Pages, forms, files and live streams** can't be tools. An endpoint that is one, among those named, is an error; so are
  two tools with one name.
- **Browsers:** a page from another site is refused (403). On the machine it runs on, a page is let in only from an
  address that's the machine's, such as `localhost`.
- **The protocol** is Piper.Web's own code, with no package to add. It answers the current version (2026-07-28) and those
  back to 2024-11-05, over HTTP, and keeps nothing between requests, so any instance can answer any of them.
- **Not yet:** a client can't find out for itself where to sign in (OAuth), and every tool is listed, whether or not the
  caller may use it.

[apps/tracker](../apps/tracker/README.md) serves its API this way. (For an agent writing Piper, see
[`piper mcp`](../README.md#ai-agents).)

#### Testing a web app

`TestClient` (in Piper.Web) serves an app from memory for `test` blocks, with no port: requests go straight to the
app, and responses come back as it writes them.

```piper
using Piper.Web;

async test "a bid is taken" {
    using let site = await TestClient.Start(() => BuildApp("http://localhost:5090"));
    AssertEqual("hello Ada", await site.GetStringAsync("/hello?name=Ada"));
    let bid = await site.PostForm(SiteRoutes.Bid(LotId(1)), ["bidder": "Ada", "amount": "40"], htmx: true);
    Assert((await bid.Content.ReadAsStringAsync()).Contains("highest bidder"));
    site.App.auction.Tick(DateTime.UtcNow);                // what BuildApp returned, as `App`
}
```

- **`TestClient.Start(build)`** calls the program's own function for building its app, unchanged (a `server`'s, such
  as `() => AuctionServer(url, auction)`, or one written by hand): whatever builds
  one web app (`WebApplication.CreateBuilder()`, or a host builder) and returns it, alone or with what the test
  drives directly, as `App`. While it runs, the app is given an in-memory server in place of Kestrel, so the
  addresses it asks for aren't used. Then the app is started; disposing the client stops it.
- **It's an `HttpClient`,** at `http://localhost/`: `GetStringAsync`, `PostAsJsonAsync` and the rest work as they do
  against a real server. It keeps the cookies the app sets, as a browser does, and `Services` is the app's services.
- **`PostForm(url, fields, htmx: false)`** posts the fields as a form, with the anti-forgery token the page would
  have given it (so `Form<T>` takes it); `htmx: true` posts as htmx does, for the fragment a layout's group sends it.
- **Live pages:** a response streams as the app writes it, so a test can read a page's server-sent events, and
  disposing the response ends its request, as closing the page does.
- **Errors:** an exception the app throws before answering fails the test with it (as ASP.NET Core's `TestServer`
  does), rather than being a 500; a `BadHttpRequestException` is its status, as Kestrel answers it (a missing
  anti-forgery token is a 400).
- It's Piper.Web's own code: ASP.NET Core's `TestServer` would be another package for every web program to restore.
  [apps/auction](../apps/auction/README.md) and [apps/tracker](../apps/tracker/README.md) test their HTTP this way.

### `openapi` (OpenAPI documents)

[plugins/Piper.Plugins.OpenApi](../plugins/Piper.Plugins.OpenApi) adds no syntax. It brings Microsoft.AspNetCore.OpenApi,
and [Piper.Web.OpenApi](../plugins/Piper.Web.OpenApi/PiperOpenApi.cs), whose schemas describe Piper's types as Piper
writes them in JSON. It's a plugin of its own so that only programs wanting OpenAPI carry the package:

```piper
// piper.json: { "plugins": ["web", "openapi"] }
using Piper.Web.OpenApi;

builder.Services.AddPiperOpenApi();     // or AddOpenApi(o => o.AddPiperSchemas()), for a document set up otherwise
let app = builder.Build();
app.MapOpenApi();                       // /openapi/v1.json
```

- **Why it's needed:** Piper's types each have a JSON converter, which the OpenAPI generator can't see through, so
  without this they're described as anything at all.
- **What's described:**
  - An Option is its value or `null`, and an optional field isn't required.
  - A newtype is its value: an `IssueId` (`newtype IssueId = int;`) is an integer.
  - An enum of fieldless variants is one of their names, a string. One with fields is one of its variants: a
    fieldless variant is its name, and one with fields is an object with `kind` (its name) and its fields.
  - A record with invariants is an object of its fields.
  - What a `requires` does is [said too](#what-requires-says-in-a-schema).
  - A parameter from the query, route or a header that's an Option or a newtype (`done: bool?`, `after: BookId`) is
    the value it's read as: a boolean, an integer. An optional one isn't required. (ASP.NET Core binds them with
    their `TryParse`, and on its own describes them as any string.)
- **With the web plugin's metadata,** each operation has its responses (200 with its value, 404 for an Option,
  ProblemDetails with each status an error's `[Status]`es give) and its tags. Piper.Web's own routes aren't in it.

#### What `requires` says in a schema

The `requires` of a record, a newtype or an enum's variant is in the schemas made of it: an OpenAPI document's, and those
of the arguments a [tool for AI agents](#endpoints-as-tools-for-ai-agents) takes.

```piper
record NewProject(code: string, name: string)
    requires code.Length >= 2 && code.Length <= 10
    requires name.Trim().Length > 0 else "Give the project a name.";
```

```json
"code": { "type": "string", "minLength": 2, "maxLength": 10 },
"name": { "type": "string", "minLength": 1, "description": "Give the project a name." }
```

| Condition, on a field | In the schema |
| --- | --- |
| A number compared with a constant: `count > 0`, `0m < price`, `(page ?? 1) >= 1` | `minimum`, `exclusiveMinimum`, `maximum`, `exclusiveMaximum` |
| A string's length compared with one, `name != ""`, `!string.IsNullOrEmpty(name)` | `minLength`, `maxLength` |
| An array's `Length` or a list's `Count` compared with one | `minItems`, `maxItems` |
| `email.Contains("@")` | `pattern` |

- **Each part of an `&&`** is said on its own. **Anything else** is said in words, in the description: the condition's
  `else` message, or without one the condition as it's written. So is one said only in part, such as
  `name.Trim().Length > 0` above: a name that's all spaces is long enough for the schema, but not for the condition.
- **A condition over several fields** (`low <= high`) is in the description of the whole.
- **They're still checked** each time one is made. The schema tells a caller beforehand; it isn't what refuses them.
- **Conditions can be read** by whoever can read the document. Give one an `else` message to have that said instead.
- **A character outside the basic plane,** such as an emoji, is one to JSON Schema and two to a .NET string's `Length`. So
  a client that checks may refuse to send "👍" where `Length >= 2` would accept it.

### `api` (an API's shape, and a typed client)

[Piper.Plugins.Api](../plugins/Piper.Plugins.Api/ApiPlugin.cs) declares an HTTP API once, for its server and its
clients. Each call is written as a function whose body is its route:

```piper
// piper.json: { "plugins": ["api"] }
api TrackerApi "/api" {
    fn Projects() => List<Project> = get "/projects";
    fn Issue(id: IssueId) => IssueView? = get "/issues/{id:int}";
    fn Issues(projectId: ProjectId, status: string?, q: string?) => Result<List<IssueView>, IssueError> = get "/projects/{projectId:int}/issues";
    fn AddIssue(projectId: ProjectId, issue: NewIssue) => Result<IssueView, IssueError> = post "/projects/{projectId:int}/issues";
}
```

- **The client.** It becomes `class TrackerApi(http: HttpClient)`. Each call is an async method giving a `Result`, so
  nothing throws for a failed call: `await api.Issue(id)` is a `Task<Result<IssueView?, ApiError>>`.
  - What's sent: route values fill the route; simple and optional values are the query, left out for None; anything
    else is the JSON body (at most one, and not for GET or DELETE).
  - What comes back: the answer is read as the web plugin writes it. A 200 is the value. An Option's 404 is
    `Ok(None)`. A `Result`'s error is read back from its ProblemDetails: `ApiError<IssueError>`'s `Error` is the
    `IssueError` the handler returned (None for any other failure, such as a 401 or a 500).
  - Answering nothing: `fn Remove(id: ItemId) => unit = delete "/items/{id:int}";`, whose handler answers nothing,
    gives `Result<Done, ApiError>` (Piper.Runtime's `Done`, as `unit` can't be a type argument): `Ok(Done())` for any
    success. A handler that can fail with nothing else to answer answers `Result<Done, E>`.
  - `Result<T?, E>`: `Ok(None)` is answered as a 404 and read back as `Ok(None)`. A 404 is the error instead only when
    `E` can be one (a `[Status(404)]`) and its ProblemDetails holds it.
  - Cancelling: a `CancellationToken` parameter (`fn Stamp(cancel: CancellationToken) => string = get "/stamp";`)
    cancels the request, and isn't sent; the handler needn't take it (it can take the request's own).
  - Every `ApiError` has a `Status` (0 when the server couldn't be reached) and a `Message` (the ProblemDetails'
    `detail` or `title`). Headers every call sends, such as a token, go on the HttpClient.
- **The server.** `endpoints Api: TrackerApi "/api" { … }` says the endpoints answer the api, and the web plugin
  checks it once types are known:
  - every call has an endpoint of its method and route, and every endpoint is a call;
  - each handler takes what its call sends, by name and type, and takes nothing more the client would have to send
    (a required simple value, or a body); services (a record too, where the server registers it, as `singleton Settings
    = settings;` does), the user and optional values are the server's own;
  - each handler answers its call's type.

  A change to either side that the other doesn't follow is a compile error, rather than a failure in production.
- **Sharing it.** The api and the records it names go in a folder that both programs name in piper.json's
  `"projects"`, which compiles its source into each. [apps/tracker-core](../apps/tracker-core) holds the tracker's
  domain and `api TrackerApi`. [apps/tracker](../apps/tracker) answers it, and
  [apps/tracker-desktop](../apps/tracker-desktop) calls it, with the server's own records.
- **Light.** The client's code calls Piper.Runtime's `PiperClient`, so a client needs neither the web plugin nor
  ASP.NET Core. `[Status]` lives in Piper.Runtime too (still `using Piper.Web;`), so error enums can be shared.
- **Compatibility with clients already built.** Compiling the client and server together catches drift between
  them, but not a desktop already installed, or old pods during a rolling update. So an api's shape is recorded in
  `Name.shape.json` beside it, to check in. That covers its calls (method, route, what each sends and answers) and
  every record, enum and newtype they use, with which way each is sent. `piper build`, `run` and `test` record it the
  first time, then compare each change with it:
  - **Breaking, an error:**
    - a call removed, or its route or method changed;
    - a new value callers must send;
    - a value, or an answer, of another type;
    - a field callers send that's new and needed, or a field they read that's gone (unless it was optional);
    - a field of another type;
    - a variant removed from an enum callers send, or added to one they read;
    - a `requires` added to a type callers send (their values may now be refused), unless a condition it had already
      implies it (`stars > 0` for `stars >= 1`: a comparison of the same thing with a number), or one dropped from a
      type they read (their constructor still checks it as they read one);
    - a generic type's type parameters swapped (`Pair<A, B>` made `Pair<B, A>`): fields are compared by each type
      parameter's place, so renaming one isn't a change.
  - **Compatible, recorded:** a new call; a new optional value or a field with a default; a new field in an answer; a
    `requires` loosened on what callers send, or tightened on what they read.

  A shape records its `format`: a shape recorded before conditions and type parameters were has none, so its
  conditions aren't compared, and it's rewritten with them on the next build.

  A type is compared with the one it was, through the calls and fields that use it, not by its name: JSON carries
  fields, not type names, so renaming `Item` to `ItemV1` with the same fields isn't a break.

  `--accept-breaking` records a deliberate break. The editor and `piper emit` only check, and a program with errors
  is neither checked nor recorded. [apps/tracker-core/TrackerApi.shape.json](../apps/tracker-core/TrackerApi.shape.json)
  is the tracker's.
- **Versions.** When a change would break clients already built, answer both shapes for a while: the new as the next
  version, on routes of its own, and the old kept as it was until no client calls it. The words are a workflow's:

  ```piper
  api ShopApi "/api/v2" version 2 {
      fn Item(id: ItemId) => Item? = get "/items/{id:int}";
  }

  // What clients built before call, kept as it was.
  api ShopApiV1 as ShopApi "/api" version 1 {
      fn Item(id: ItemId) => ItemV1? = get "/items/{id:int}";
  }

  endpoints V2: ShopApi "/api/v2" { get "/items/{id:int}" (id: ItemId) => Find(id); }
  endpoints V1: ShopApiV1 "/api" {
      get "/items/{id:int}" (id: ItemId) => match Find(id) { Some(item) => Some(ItemV1(item.id, item.title)), None => None };
  }
  ```

  - **A version is its route,** written out: no header, and no prefix Piper adds, so version 1 keeps the route its
    clients call. Two versions of an api answering the same method and route is an error, as is a version declared
    twice.
  - **Each version has its own shape:** `ShopApi.shape.json` is version 1 (an api without `version` is version 1, so
    the file already checked in is it) and `ShopApi.v2.shape.json` version 2. Each is checked against its own, so the
    old version kept unchanged, its types renamed (`ItemV1`), still matches, and the new one's break with it is no
    error.
  - **Each version is its own client class** (`ShopApi`, `ShopApiV1`), and its own endpoints, checked against it. An old
    version's handler usually calls the new code and converts, so the logic is written once.
  - **OpenAPI** tags the endpoints answering a version with it (`ShopApi v1`), so each is a group of its own; an api
    without a version keeps the endpoints' name as their tag.
  - **Dropping a version** is deleting it and its shape file, once no client calls it; `piper check --since` lists it.

### `config` (typed configuration)

[Piper.Plugins.Config](../plugins/Piper.Plugins.Config/ConfigPlugin.cs) reads configuration (appsettings.json,
environment variables, anything an `IConfiguration` holds) into a record, checked when it's read:

```piper
config Smtp from "Smtp" {
    host: string;                                   // required: missing is reported
    port: int = 587 requires port > 0 && port < 65536;
    user: string?;                                  // optional: None when absent
    timeout: TimeSpan = TimeSpan.FromSeconds(30);
    recipients: List<string>;                       // Smtp:Recipients:0, :1, …; empty when absent
    tls: Tls;                                       // another config, read from Smtp:Tls
}

let smtp = SmtpFrom(builder.Configuration);         // throws, listing every problem
match LoadSmtp(configuration) { Ok(s) => …, Err(problems) => … }
```

- **What it becomes:** ordinary Piper, with no reflection:
  - `record Smtp(…)`, with the fields' `requires` clauses as its invariants, and their defaults, so code making one
    (a test's) can leave them out or name them: `Smtp("smtp.example")`, `Smtp("smtp.example", port: 2525)`. Adding a
    field with a default then breaks no such call. An optional field without one is None by default. As a record's
    defaults are constants after the fields without them, they're the trailing fields' whose default is a literal
    (`587`, `"sqlite"`) or that are optional; a field with another default (`TimeSpan.FromSeconds(30)`) or none ends
    the run, so it and the fields before it are required.
  - `fn LoadSmtp(configuration) => Result<Smtp, List<string>>`
  - `fn SmtpFrom(configuration) => Smtp`
- **The section** is the string after `from`, or the config's name. Keys are matched as .NET matches them, without
  regard to case, so `Smtp__Port` in the environment works.
- **Field types:**
  - `string`, `int`, `long`, `double`, `decimal`, `bool`, `Guid`, `TimeSpan` and `DateTime`, each parsed as its
    `TryParse` does, in the invariant culture
  - any of those optional (`T?`) or in a `List<T>`
  - another config, for a nested section
- **Secrets:** `secret password: string;` (or `string?`, `int`, any one value) is read as its type and kept as a
  [`Secret`](language.md#secrets), so the config prints as `Database { host = db, password = *** }` and its value is
  `settings.password.Reveal()`. apps/tracker's webhook URL, which carries its token, is one. Where they come from is
  any configuration source the app chooses: a server's or host's `sources` clause adds one (a key vault, a cloud's
  secrets manager, mounted files), before any `config` is read.
- **Problems** are all reported at once, each with its key: `Smtp:port: "abc" isn't a valid int`,
  `Smtp:host is missing`, and, once every value is there, a broken invariant (`Smtp: Invariant failed: port > 0 …`).
- **Packages:** it brings `Microsoft.Extensions.Configuration.Json` and `.EnvironmentVariables` for console programs. A
  web program has them in ASP.NET Core.

### `hosting` (programs without a web server)

[Piper.Plugins.Hosting](../plugins/Piper.Plugins.Hosting/HostingPlugin.cs) adds `host`: a [`server`](#a-server)
without the web, for a console program or a worker, over .NET's generic host (`Host.CreateApplicationBuilder`). It
gets configuration (appsettings.json, environment variables), logging, dependency injection and a lifetime: it runs
until Ctrl+C or SIGTERM, then stops its workers and waits for them.

```piper
// piper.json: { "plugins": ["hosting", "config"] }
using Microsoft.Extensions.Hosting;

host WorkerNode(node: ActorSystem, options: Options) {
    config settings: Settings;                      // the same clauses as a server's, without the web's
    logging off;
    services AppServices;
    singleton Options = options;
    worker (options: Options, stopping: CancellationToken) => RunWorkers(node, options, stopping);
    worker every 1 minute (db: Db) => Purge(db);
    hosted Mailer;
    stopping (log: Log) => log.Flush();
    shutdown 30 seconds;
}

async fn Main(args: string[]) => Task = await WorkerNode(await StartNode(), Options.FromArgs(args)).RunAsync();
```

- **What it becomes:** `fn WorkerNode(node: ActorSystem, options: Options) => IHost`. `Main` runs it (`RunAsync` is
  `Microsoft.Extensions.Hosting`'s), and a test starts it (`await host.StartAsync()`), reaches its services
  (`host.Services`) and stops it (`await host.StopAsync()`). The builder is `builder` in `configure`.
- **Its clauses** are a server's that aren't about the web, and mean the same (see [A server](#a-server)): `config`,
  `logging off`, `telemetry` (see [below](#telemetry-opentelemetry)), `services`, `singleton`/`scoped`/`transient`,
  `configure`, `worker` (for its life, or `every` period), `hosted`, `starting`, `drain`, `stopping` and `shutdown`.
  A host has no readiness, so its `starting` hooks only hold its workers back, and a `drain` is only a wait (and a
  warning). So a program moves
  between the two by changing the word and adding or removing the web's clauses. Both call Piper.Hosting, which comes
  with each plugin.
- **Checks:** a clause given twice that can only be given once, a service its own clauses register twice, an unknown clause and a handler parameter without a
  type are errors. As a server's are, its workers' and stopping hooks' services are checked against what it
  registers: one nothing registers, a class DI makes needing one or needing itself, and a singleton taking a scoped service are errors
  (warnings where a registration could be out of sight).
- **Packages:** it brings `Microsoft.Extensions.Hosting`. [apps/grid](../apps/grid/main.piper)'s worker nodes are hosts.

### Providers, chosen by configuration

Piper's cloud-type services are each a trait or interface (`IEventStore`, `IMessageTransport`, `IActorTransport`), with
implementations, called providers, that a program chooses among by configuration as it starts, not in code. So the
same program runs locally, or on Azure, AWS or Google Cloud, by changing its settings. Every service has a local
provider, used when nothing is configured, so a program runs and is tested with no cloud at all.

```json
// appsettings.json, or the environment: Events__Provider=sqlite, Events__Connection=…
"Events": { "Provider": "sqlite", "Connection": "Data Source=events.db" }
```

```piper
server Shop {
    provider store: IEventStore from "Events";      // registered, and named for the clauses after
    …
}
// or, anywhere there's an IConfiguration:
let store = PiperHost.Provider<IEventStore>(configuration, "Events");
```

- **Choosing:** the section's `Provider` names one, and the rest of the section is its settings. With no `Provider`
  it's the local one. An unknown name, a missing setting or a provider whose package the program hasn't brought is a
  `ProviderException` at startup, saying which, and listing the names there are.
- **Where providers come from:** the local ones with Piper.Runtime (an actor transport's with the remote-actors
  plugin, which actor transports need anyway); others with the plugin that brings them, which a
  program names in piper.json (with its packages). The compiler has the program register them as it starts.

| Service | Local | Others |
|---|---|---|
| `IEventStore` (persisted actors) | `memory` | `sqlite`, `sqlserver`, `postgres` (the data plugin; each with its EF Core package) |
| `IMessageTransport` (messaging) | `memory` | `rabbitmq` (the rabbitmq plugin); adapters to come for Azure Service Bus, Amazon SQS and Google Pub/Sub |
| `IActorTransport` (remote actors) | `memory` | `http` (HTTP/2); both come with the remote-actors plugin. `proto` (Proto.Actor's gRPC remoting, the proto-actor plugin) |
| `IFeatureFlags` (feature flags) | `config` (the section's own values) | any OpenFeature provider the program names, or `openfeature` (the [openfeature plugin](#flags-from-a-flag-service)) |
| `IDistributedLocks` (locks) | `memory` (within the process) | `sqlite`, `sqlserver`, `postgres` (the data plugin: leases in a database the processes share) |

- **Code doesn't depend on this:** an actor, a function or a test takes the service as a value
  (`Shelf.Spawn(store, …)`), so nothing outside a program's startup knows about configuration or dependency injection;
  a server's or host's `provider` clause also registers it, for code that's injected.
- **Writing one:** register it with `PiperProviders.Register<IEventStore>("name", settings => …, local: false)` from a
  static method your plugin lists in `Providers` (see [Writing a plugin](#writing-a-plugin)); `settings["Key"]`,
  `settings.Required("Key")` and `settings.RequiredSecret("Key")` read its settings, and `settings.All` lists them.

### Feature flags

Piper.Runtime's `IFeatureFlags` says whether a feature is on, for everyone or for a key (a user, a tenant, an order),
and which of a flag's variants a key gets. It's a service like the others above, so the flags can come from
configuration locally and from a flag service in the cloud, with no change to the code.

```json
"Features": { "dark-mode": true, "new-checkout": 10, "banner": { "blue": 50, "green": 50 } }
```

```piper
server Shop {
    provider flags: IFeatureFlags from "Features";
    …
}

if flags.IsOn("new-checkout", user.id) { … }           // on for 10% of users, each always getting the same answer
match flags.Variant("banner", user.id) { Some("blue") => …, Some(_) => …, None => … }
```

- **The local provider, `config`,** reads the section's values: `true` or `"on"`, `false` or `"off"`, a share of keys
  (`10` or `"10%"`), or an object of variants with their shares, each key getting one, or none (off) for the share
  left over. A key's place is a hash of the flag's name and the key, so its answer is the same on every node and after
  a restart, and raising a share only adds keys. A flag that isn't set is off; `IsOn(flag)` with no key is on only for
  a flag on for everyone. A value it can't read, or shares over 100%, stops the program as it starts. `ConfiguredFeatureFlags([("dark-mode", "on")])` makes one
  in code, for a test.
- **Changes need no restart:** when appsettings.json is saved, or another source says it changed, the flags are read again, all at
  once. A change it can't read is logged, and the flags stay as they were. Changing `Provider` does take a restart. Someone's answer
  can change between two requests, or during one, so code that needs it to stay the same asks once and keeps the answer.
- **In a simulation** (a `simulate` test), each flag's answer for each key is one of the run's choices, kept for the
  rest of the run: so runs try both sides of every flag, and a failing run shrinks towards the configured answers,
  leaving changed only the flags that cause it. The timeline says which answer each run took
  (`flag new-checkout for ada: on (configured off)`). A provider of its own does the same through `FeatureFlagRuns`.
- **In a workflow,** reading a flag is an error (PIP0513), as its answer could change before a replay:
  `await flow.IsOn(flags, "new-checkout", key)` and `flow.Variant(…)` record it as a step.

#### Flags from a flag service

The openfeature plugin gives a program flags from any service with an [OpenFeature](https://openfeature.dev) provider (flagd,
LaunchDarkly and many others), over OpenFeature's .NET SDK (open source), which it brings in. The program brings the provider's
package and names it; configuration chooses it, and code asks `IFeatureFlags` as before:

```json
// piper.json
{ "plugins": ["web", "openfeature"], "packages": { "OpenFeature.Providers.Flagd": "0.8.3" } }

// appsettings.json, where the flags are flagd's; without a Provider, they're the section's own
"Features": { "Provider": "flagd", "Connection": "http://localhost:8013" }
```

```piper
fn Main() {
    OpenFeatureFlags.Register("flagd", settings => FlagdProvider(Uri(settings.Required("Connection"))));    // before the server is built
    Shop().Run();
}
```

- **What's asked:** the key is OpenFeature's targeting key. A boolean flag is on or off. A string flag's value is its variant, and it's
  off if that's empty or `off`. A flag that isn't there is off.
- **Changes** take effect as the service sends them.
- **When the service is down,** flags are off, and it's logged. As it starts, a program waits up to 10 seconds for the provider to be
  ready, then goes on. `OpenFeatureFlags(provider, within: 2s)` makes one in code that waits for less.
- **Asking doesn't `await`:** most providers keep the flags in memory, and answer at once. With one that calls its service for every
  answer, the thread asking waits for it.
- **OpenFeature set up by the program itself:** `"Provider": "openfeature"` uses the provider given to `Api.Instance.SetProviderAsync`.
  Hooks and a context given to `Api.Instance` apply either way, and `OpenFeatureFlags`'s `Client` is OpenFeature's own, for what
  `IFeatureFlags` doesn't have.

### Distributed locks

Piper.Runtime's `IDistributedLocks` lets one process at a time, of all those sharing the provider, do something: run a
nightly report, migrate a table, call a service that mustn't be called twice. A lock is held for a lease, which its
holder renews while it runs, so a holder that crashes lets go when its lease runs out rather than holding the lock for
ever.

```json
"Locks": { "Provider": "postgres", "Connection": "…" }      // or sqlite, sqlserver; memory (the local one) if unset
```

```piper
host Reports {
    provider locks: IDistributedLocks from "Locks";
    worker every 1 hour (locks: IDistributedLocks) => RunNightly(locks);
}

async fn RunNightly(locks: IDistributedLocks) {
    // None at once if another holds it: this process leaves the report to them.
    if await locks.TryLock("nightly-report", 30s) is Some(held) {
        await using let _ = held;
        await Report(held.Token, held.Lost);
    }
}

await using let held = await locks.Lock("migrate", 30s);              // waits for it, as long as it takes
await using let held = await locks.Lock("migrate", 30s, within: 1min);  // or throws a TimeoutException
```

- **Held:** `TryLock` and `Lock` give a `HeldLock`, renewed every third of its lease until it's disposed, which lets
  go of it at once. `Lock` tries again every second (or every third of the lease, if that's shorter).
- **Lost:** a renewal refused (the lease ran out while the process was paused or cut off, and another took it), or
  none made for a whole lease (the store unreachable), cancels `held.Lost` and makes `held.IsHeld` false. Work done
  under the lock should take `Lost` and stop, as another may hold the lock by then.
- **Tokens:** each time a name is taken it gets a larger `held.Token` (a fencing token). A paused holder can't know
  it lost the lock until it next renews, so what it writes to can refuse a write carrying a token smaller than one it
  has seen.
- **Providers:** `memory`, the local one, keeps the leases in the process (`MemoryDistributedLocks`), on the
  runtime's clock, so in a simulation leases run out in simulated time and the timeline notes each one lost. With the
  data plugin, `sqlite`, `postgres` and `sqlserver` keep them in a `PiperLocks` table (made if it isn't there), a row
  for each name, timed by the database's clock as cluster membership's leases are. A provider of its own implements
  `AcquireAsync`, `RenewAsync` and `ReleaseAsync`; taking, waiting and renewing are the interface's own.
- **Not in a workflow or projection:** taking a lock in a workflow's code is an error (PIP0513), as who gets it can
  differ on a replay, which wouldn't hold it again; take it in an activity, around the work it guards. In a
  projection's handler it's an error too: it would hold up every event after it, and a projection is already
  applied by one node at a time.

### `telemetry` (OpenTelemetry)

[Piper.Plugins.Telemetry](../plugins/Piper.Plugins.Telemetry/TelemetryPlugin.cs) adds no syntax. A `server` or `host`
asks for telemetry with a clause, and the plugin brings what it calls: OpenTelemetry's SDK, its OTLP exporter, its
ASP.NET Core and HttpClient instrumentation, and [Piper.Telemetry](../plugins/Piper.Telemetry/PiperTelemetry.cs).

```piper
// piper.json: { "plugins": ["web", "telemetry"] }
server StockServer(shards: Shards, url: string) {
    telemetry "stock";               // or `telemetry;`, named as the server is
    …
}
```

- **Where it goes:** traces, metrics and logs go over OTLP to `OTEL_EXPORTER_OTLP_ENDPOINT`, configured by
  OpenTelemetry's standard `OTEL_*` settings (`OTEL_SERVICE_NAME`, `OTEL_EXPORTER_OTLP_PROTOCOL`, …). Without an
  endpoint nothing is added, so a run with no collector pays nothing.
- **Viewing it locally:** .NET Aspire's dashboard shows traces, metrics and structured logs with no setup:

  ```
  docker run --rm -p 18888:18888 -p 4317:18889 mcr.microsoft.com/dotnet/aspire-dashboard
  OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 piper run apps/stock -- …
  ```

  Then open http://localhost:18888. The dashboard prints a sign-in token in its own log.
- **What's in it:**
  - Traces: ASP.NET Core's requests (`POST /stock/{sku}/receive`, with the route and status), HttpClient's calls, and
    Piper's own sources (`Piper.*`): the program's own spans (`PiperTracing.Start("Price")`, or
    `PiperTracing.StartTrace("Chunk 3/7")` for a unit of work that's a trace of its own, linked to the span it began
    in), and [remote actors' sends and handlers](#actor-across-processes-and-machines), each continuing
    the trace that sent it. So one request is one trace, through HTTP, node A, and the actor on node B. Not the
    `health` and `ready` probes, which Kubernetes calls every few seconds.
  - Metrics: ASP.NET Core's, Kestrel's, HttpClient's, .NET's runtime (memory, GC, threads) and Piper's
    (`piper.actor.handler.duration`, `piper.actor.mailbox.depth`).
  - Logs: whatever is written through `ILogger`, each line with its trace.
- **Needs ASP.NET Core:** the instrumentation does, so a `host` with `telemetry` runs on the aspnet runtime, as a
  server does. [apps/stock](../apps/stock/README.md) and [apps/grid](../apps/grid/README.md) use it.

### `data` (EF Core databases)

[Piper.Plugins.Data](../plugins/Piper.Plugins.Data/DataPlugin.cs) declares an EF Core database, and
[samples/data](../samples/data/main.piper) uses it with SQLite:

```piper
database Shop {
    table Customers: Customer key id;
    table Orders: Order key id index customerId index (customerId, placed);
}

let shop = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=shop.db").Options);
let big = await shop.Orders.Where(o => o.total > 100m).OrderBy(o => o.placed).ToListAsync();
```

- **What it becomes:** `class Shop(options: DbContextOptions<Shop>): DbContext(options)`, with a `DbSet` property per
  table, and the keys and indexes in `OnModelCreating`. Without `key`, EF Core looks for a field named `id` or
  `<type>Id`.
- **Queries** are LINQ over the tables. Their lambdas are [expression trees](language.md#queries-and-expression-trees),
  so EF Core translates them to SQL. `ToQueryString()` shows the SQL.
- **Rows:**
  - A class with `public mut` fields is tracked: change one and `SaveChangesAsync()` updates its row.
  - A record is read, added and removed whole. To change one, `Update` a copy.
- **`unique code`** says that no two rows have the same `code`, so the database refuses the second, and
  `unique (projectId, title)` that no two have the same of both. It makes an index too, so it needs no `index` as well.
  - Any number of rows can have None in an optional column. With several columns, a row with None in any of them is
    never the same as another.
  - Whether `web` and `WEB` are the same is the database's to say, as it is for `==` in a query. They are on SQL Server,
    unless its collation says otherwise, and aren't on SQLite or PostgreSQL.
  - Two rows can't swap their values in one save, as each is changed in turn.
  - A table a [projection](#projections-the-read-side) writes can't have one. One actor may take what another gave up,
    and have its events applied first.
- **`version revision`** names a field counting the row's changes, so [no one overwrites a change they haven't
  seen](#a-row-version).
- **A save the database refuses** can be [an error to match on](#a-refused-save), with `TrySaveChangesAsync`.
- **[Foreign keys](#foreign-keys)** say which table's rows a column refers to, for the database to keep.
- **Optional fields** are nullable columns, None being NULL. A query compares one with `==` and `!=` as Piper does:
  - **With an optional value,** such as a `string?` variable, a record's field or a function's result.
    `db.Issues.Where(i => i.assignee == wanted)` finds the issues assigned to `wanted`, or those assigned to no one when
    it's None. The SQL is `= @p` or `IS NULL`, whichever it needs.
  - **With `None` or `Some(value)`** written out. The value can be another row's: `i.ownerId == Some(p.id)`.
  - **`!=` counts None as different:** `i.assignee != Some("ada")` finds issues assigned to no one too, unlike SQL's `<>`.
  - **For None to mean "any",** say so: `wanted == None || i.assignee == wanted`.
  - **One of several:** `names.Contains(i.assignee)` finds issues assigned to no one when `names`, a `List<string?>`, has a
    None in it, and `!names.Contains(i.assignee)` finds them when it hasn't. The SQL is `in (…)` with `is null` as needed.
  - **Reading one,** with `??` and `?.`, is SQL too: `db.Issues.Select(i => i.assignee ?? "nobody")`,
    `Where(i => (i.points ?? 0) > 7)` or `OrderBy(i => i.assignee?.Length)`. It's a `CASE`, which an index doesn't help, so to
    find rows by a column's value compare the column itself. `ExecuteUpdate` can't set an optional column from a row's own value
    (`SetProperty(i => i.points, i => Some(i.id))`), only from a value of the program's.
  - **A compiled query** needs its types written, as its lambda doesn't say them:
    `EF.CompileQuery<TrackerDb, string?, int>((db, wanted) => db.Issues.Count(i => i.assignee == wanted))`.
- **[Newtypes](language.md#newtypes)** are stored as their values: an `IssueId` (`newtype IssueId = int;`) column is
  an int column, and an optional one is nullable. A key that's a newtype of `int` or `long` is numbered by the
  database, as an `int` key is: add a row with `IssueId(0)` and it's given the next number. Queries compare them in SQL
  (`i.projectId == projectId`). [apps/tracker](../apps/tracker/README.md) keys its issues, projects and comments this way.
- **Raw SQL** is written [`sql$"…"`](language.md#sql-strings), whose holes are parameters:
  `shop.Orders.Query(sql$"select * from Orders where customerId = {id}")` is a query LINQ can go on with,
  `shop.Query<string>(sql$"select name as Value from …")` selects values, and `await shop.ExecuteAsync(sql$"update …")`
  runs a command, giving the rows it changed. EF Core's `FromSql($"…")` works too. Its `FromSqlRaw` and
  `ExecuteSqlRaw`, given an interpolated string, are a warning (PIP0405), as they'd put its holes in the SQL as text.
- **Raw SQL is checked as it compiles,** against the database's [shape](#migrations-a-databases-shape-and-the-sql-that-changes-it),
  with no database to connect to, as Rust's sqlx checks queries. Each `sql$"…"` given to `Query`, `Execute` or
  `ExecuteAsync` is checked against the database it runs on:
  - **Names:** its tables and columns exist (`'Orders' has no column 'custId'`, pointing at `custId` in the string).
    Aliases are understood (`from Orders o … o.total`), and so are names a select gives (`order by spent`).
  - **Holes:** each hole suits the column it's compared with, inserted into or set to. A `string` compared with a
    `decimal` column is an error; numbers suit numbers, and a newtype suits its value's column. An optional hole
    compared with `=` is a warning: when it's None, `note = NULL` matches no rows.
  - **What reads it:** `db.Query<string>(…)` needs one column named `Value`, and `db.Query<Summary>(…)` needs a column
    for each of Summary's fields. `db.Orders.Query(…)` needs every column of the table, which `select *` gives. An
    insert needs as many values as columns.

  So a column renamed in the model shows at every query still using the old name. The SQL is read only as far as its
  names, by a small reader of Piper's own. What it can't follow is left unchecked rather than refused: a subquery, a
  `union` or `with`, a name with a schema, a database's own tables (`sqlite_master`), SQL in a hole (`Sql.Raw`), and a
  query built elsewhere and passed in.
- **In a server or host,** the `database` clause registers one on the provider the configuration chooses (see
  [A server](#a-server)): `database db: Shop from "Database";`.
- **Packages:** the plugin brings EF Core. The program's piper.json adds its database's provider, such as
  `"packages": { "Microsoft.EntityFrameworkCore.Sqlite": "10.0.14" }`.
- **`outbox;`** adds a table of messages saved with the changes they tell of (see
  [the outbox](#the-outbox-a-change-and-its-messages-saved-together)). **`idempotency;`** adds a table,
  `PiperIdempotency`, of [idempotent endpoints'](#idempotent-endpoints) keys and responses, for
  `DatabaseIdempotency.Store(() => Db(options))`. Several pods share it: a key is claimed by inserting its row, which
  only one request can do. **`projections;`** adds the tables where [projections](#projections-the-read-side) into
  the database note their versions and how far they've read.
- **Checked:** a `key`, `index`, `unique`, `version` or `foreign key` naming a field its type doesn't have (a class's must be public, as EF Core maps
  properties), and a table declared twice.

#### Foreign keys

`foreign key` says that a column holds the key of another table's row, so the database refuses a row that refers to
nothing:

```piper
database TrackerDb {
    table Projects: Project key id;
    table Issues: Issue key id foreign key projectId references Projects;
    table Comments: Comment key id foreign key issueId references Issues on delete cascade;
}
```

- **Removing a row others refer to** is refused. With `on delete cascade` it removes them too, and with
  `on delete set null` it clears their column, which must be optional. EF Core's own default is to cascade; here it has
  to be written.
- **An optional column** (`parentId: IssueId?`) refers to nothing while it's None. EF Core doesn't know of the
  relationship then, so save a row before saving one that refers to it: added in one `SaveChangesAsync`, they may be
  sent in the wrong order, and refused. The same goes for removing them. A row already loaded doesn't show that
  `set null` cleared it until it's read again.
- **A refused change** is an `Err` from [`TrySaveChangesAsync`](#a-refused-save), or a `DbUpdateException` from
  `SaveChangesAsync`, and none of that save is kept. When EF Core is tracking the rows that refer to the one removed,
  `SaveChangesAsync` throws an `InvalidOperationException` instead, without asking the database. `Remove` itself doesn't
  throw, and rows tracked that `on delete cascade` removes are marked as removed by the save.
- **Several columns** go in parentheses, in the order of the other table's key:
  `foreign key (bookId, page) references Pages`. A table can refer to itself, or to one declared after it.
- **An index** on the columns is made too, unless a `key` or `index` starts with them.
- **Checked as it compiles:** the table is there and has a key, and each column has its key column's type, so with
  [newtype](language.md#newtypes) keys a `ProjectId` can't refer to `Customers`. Cascades that reach a table twice (a
  cycle, or two paths) are a warning, as SQL Server refuses to make them. A table a
  [projection](#projections-the-read-side) writes can't be in a foreign key: events of different actors are applied in
  no promised order, so a row can be there before the one it refers to.
- **Related rows:** a record doesn't hold them. Join the tables in a query:
  `db.Issues.Join(db.Projects, i => i.projectId, p => p.id, (i, p) => i.title + " in " + p.name)`. By an
  optional column, the other key is in `Some`: `db.Issues.Join(db.People, i => i.ownerId, p => Some(p.id), …)`, which
  leaves out issues with no owner. `LeftJoin` keeps them, and `GroupJoin` gives each row all of its matches. None never
  matches None in a join, as in SQL. In a `LeftJoin` the other row may be missing, so it's an optional:
  `db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => i.title + ": " + (p?.name ?? "nobody"))`, and
  `p == None` is one with no owner. In a `RightJoin` it's the first row that may be. Join to rows, not to values such as
  `db.People.Select(p => p.id)`: a value can't say that it's missing, so that's a warning (PIP0427), as is
  `DefaultIfEmpty()` on rows (PIP0428), the older way to write a left join. A class can have a list
  of them, which the foreign key fills when a query asks: `public let issues: List<Issue> = [];` with
  `db.Projects.Include(p => p.issues)`. Without `Include` it's empty, as if there were none. A list no foreign key is
  declared for is a warning: EF Core makes a cascading one of its own, which migrations leave out. So is a list by a
  foreign key with an optional column, which EF Core can't fill: query the other table instead.

#### A refused save

`TrySaveChangesAsync` (and `TrySaveChanges`) saves as `SaveChangesAsync` does, and gives a `Result`: the number of rows
written, or why the database refused. The error is an enum the declaration makes, `TrackerDbRefusal` for `TrackerDb`:

```piper
database TrackerDb {
    table Projects: Project key id unique code;
    table Issues: Issue key id foreign key projectId references Projects;
}

match await db.TrySaveChangesAsync() {
    Ok(_) => Ok(project),
    Err(ProjectsCodeTaken) => Err(IssueError.Invalid($"There's already a project {project.code}.")),
    Err(other) => throw InvalidOperationException($"Not saved: {other}"),
}
```

| Variant | Status | Why |
|---|---|---|
| `ProjectsIdTaken` | 409 | another row has its `key` (`ProjectsKeyTaken` for a table that doesn't declare one) |
| `ProjectsCodeTaken` | 409 | another row has the same in a `unique` (`unique (projectId, title)` makes `IssuesProjectIdTitleTaken`) |
| `IssuesProjectIdMissing` | 409 | the row a `foreign key` refers to isn't there |
| `ProjectsInUse(by)` | 409 | a row being removed is still referred to, by a row of table `by` |
| `IssuesChanged` | 409 | a row being updated or removed has been changed since it was read, in a table with a [`version`](#a-row-version) |
| `RowGone(table)` | 404 | a row being updated or removed isn't there |

- **The same on every database.** SQLite, PostgreSQL and SQL Server each say it their own way, and Piper.Data reads all
  three. It may ask the database which foreign key it was, or whether a row changed or went, only after a refusal.
- **Checked as it compiles:** renaming a column renames its variant, so each `match` naming it is an error until it's
  changed. Two clauses that would make one name are an error.
- **As an error of your function's:** `(await db.TrySaveChangesAsync())?` in one returning `Result<T, _>` adds it to the
  [set](language.md#errors-as-values-result), and an endpoint answers its status. The response names the variant, and so
  the table and column. A public API should turn it into an error of its own.
- **Which row** it was isn't said, as only SQLite knows. Nor is a second reason, if there are two.
- **Still thrown:** anything the declaration doesn't say. A lost connection, a timeout, text too long for its column, a
  constraint made by hand, one of Piper's own tables.
- **After an `Err`** nothing from that save is kept, and the rows are still waiting: saving again tries them again. Correct
  or remove them, or call `db.ChangeTracker.Clear()`. A transaction you began can still be used.

#### A row version

Two people open the same issue, both change it, and the second save silently replaces the first. A `version` refuses it:

```piper
class Issue(id: IssueId, title: string) {
    public let id = id;
    public mut title = title;
    public let revision = 0;
}

database TrackerDb {
    table Issues: Issue key id version revision;
}
```

- **What it does:** Piper raises the field by one each time it saves a change to the row. A change or removal is saved only if
  the row still has the version that was read. Otherwise `TrySaveChangesAsync` gives [`IssuesChanged`](#a-refused-save), a 409,
  and `SaveChangesAsync` throws a `DbUpdateConcurrencyException`. Nothing from that save is kept.
- **The field** is an `int` or a `long` of the row's own: not optional, and not in the `key`. A new row keeps the value it's
  made with, usually 0. Make it `let`: Piper sets it, and setting it yourself changes nothing (a warning, if it's `mut`).
- **Trying again** needs the row read again, as the one in memory still has the old version:
  `await db.Entry(issue).ReloadAsync()`, or `db.ChangeTracker.Clear()` and start over.
- **Between requests,** give the version out with the row and have the client send it back. Compare it with the row you
  read (`if issue.revision != request.revision { … }`), and the save covers the moment since. A whole record sent back can
  go to `Update`, which expects the version it carries.
- **Changes that aren't saved this way don't raise it:** `ExecuteUpdate`, SQL of your own, other programs, and what the
  database does itself (`on delete set null`). Raise it in the first two yourself:
  `.SetProperty(i => i.revision, i => i.revision + 1)`.
- **Only the row itself:** adding a comment to an issue doesn't raise the issue's.
- **A table a [projection](#projections-the-read-side) writes** can't have one, as only the projection changes it.

#### Migrations: a database's shape, and the SQL that changes it

Building a program records each database's shape in `Shop.schema.json`, beside the declaration, as an api's calls are
recorded in its `.shape.json`. The shape lists each table's columns, both as Piper types and as what they're stored
as, along with the key, the indexes, the uniques, the version, the foreign keys and Piper's own tables. The shape is the same for every provider. A change that
would break the release still running beside the new one is an error where the table is declared:

| Change | Alongside the old release |
|---|---|
| a table, an optional column, an index | compatible: recorded |
| a required column added | **breaking**: the old release adds rows without it |
| a column or table removed or renamed, or its stored type changed | **breaking**: the old release still reads and writes it |
| a column made required | **breaking**: the old release leaves it empty |
| a column made optional | compatible |
| a `unique` on a new table, or with a new optional column in it, or one removed or made an `index` | compatible |
| a `unique` on columns already there, even ones with an `index` | **breaking**: the old release may save a duplicate |
| a `version` on a new table | compatible |
| a `version` on a table already there, even on a new field, or one removed | **breaking**: only one of the two releases raises it, so a change can be overwritten unseen |
| a foreign key on a new table or a new optional column, or one removed | compatible |
| a foreign key added to a column already there | **breaking**: the old release may save rows it refuses, or remove ones referred to |
| a foreign key's table or `on delete` changed | **breaking**: the old release expects what it did before |

The usual way through is expand, then contract. Add the new column as an Option, and have the release write it. Once
every instance runs that release, a later one makes the column required or drops the old one. `--accept-breaking`
records a breaking change anyway, for when the downtime is deliberate, such as a database only one process uses.

`piper db migrate` turns the change since the last migration into SQL:

```
piper db migrate apps/tracker                       # write the next migration, if the shape changed
piper db migrate apps/tracker --apply --connection "Data Source=tracker.db"   # and apply what's waiting
piper db status apps/tracker [--connection …]       # which migrations there are, and which a database has
```

- **Scripts, not code:** each migration is the shape it reaches, `TrackerDb.migrations/0002-issues-priority.json`,
  and a SQL script for each provider whose EF Core package the program has, `sqlite/0002-issues-priority.sql`. You
  review the scripts and check them in. A migration is named after its first change (`--name` names it yourself),
  and the first is the baseline.
- **Written by EF Core:** the two shapes become EF Core models, and its model differ and the provider's SQL generator
  write the script, as `EnsureCreated` does for a whole model. There's no Design package and no generated C#. Each
  provider gets its own SQL: SQLite rebuilds a table to change what it can't alter, and SQL Server and PostgreSQL alter
  the column. If a provider is added later, the next `piper db migrate` writes its scripts for every migration so far,
  from their shapes.
- **Compiled in:** the program carries its scripts. Its database class gets `Migrate()`, which applies those it
  hasn't had yet and returns their names, and `MigrationStatus()`. In a server or host,
  `database db: Shop from "Database" migrate;` applies them as the program starts. That suits development and a
  single instance. For a cluster, run `piper db migrate --apply` as a deploy step instead.
- **Applied once each:** a `PiperMigrations` table records each migration applied, with its number, name, the
  script's hash and when it ran. Each migration runs in a transaction together with its row. A script changed after
  it was applied is an error, and so is a database with a migration the program doesn't have. Applying holds a lock
  (SQL Server's and PostgreSQL's application locks, SQLite's write lock), so two instances starting together don't
  both apply a migration. A database that isn't there yet (a new one on a server) is created first. Piper's tests
  apply migrations to PostgreSQL and SQL Server in containers, as well as SQLite.
- **A database made before migrations** (by `EnsureCreated`) takes the baseline without remaking what's there: the
  baseline's statements making a table or index that already exists are skipped, and the rest run. apps/tracker's
  `tracker.db` had no `PiperIdempotency` table, and the baseline added it.
- **A foreign key added to a table with rows** needs each of them to refer to one that's there. If one doesn't, the
  migration fails and is rolled back, naming the table or the foreign key: put the rows right, and migrate again. The
  baseline skips tables already there, so to add foreign keys to a database made before migrations, write the baseline
  first and declare them after.
- **A `unique` added to a table with rows** needs them to be different. If two are the same, the migration fails and is
  rolled back, and the message has a query that finds them. As with foreign keys, for a database made before migrations
  write the baseline first. An `index` made `unique` before then would be skipped, as an index of that name is there.
- **A `version` added to a table with rows** starts each at 0, and so does a row the old release adds afterwards. It needs
  `--accept-breaking`, and protects changes once every instance runs the new release.
- **Tests** can keep using `EnsureCreated`, which makes a database of the current shape. Piper's own tests check
  that applying every migration in turn makes the same schema as `EnsureCreated`.
- **Piper's own tables have versions.** The outbox's, the idempotency keys' and the migrations' tables are
  Piper.Data's, so a later Piper may change one. A migration records the version of each it makes
  (`"piper": {"outbox": 1}`; one written before versions were recorded names them as a list, which is version 1), and
  after upgrading Piper, `piper db migrate` (and `piper db status`, and `piper check`) see the change and write it as
  the next migration (`0004-piper-outbox-2`), applied as any other. A migration of a version this Piper.Data doesn't
  have (written by a later Piper) is an error. Piper changes its tables only in ways the release still running can use
  (a table, an index, an optional column), so they need no expand-and-contract. No table has a second version yet;
  Piper's tests check the mechanism with a table of their own.
- **Not yet:** a column's type that migrations can't store (a list, a record) is a warning, and it's left out of the
  shape. So is a table of a .NET type, whose fields the compiler can't see. The event store's and cluster's tables
  (`PiperEvents`, `PiperSnapshots`, the members') aren't in a program's shape: they're made, whole, when their store
  opens, so a later version of one won't reach a database that has it. The migrations table can't migrate itself.

#### Checking a release: `piper check`

Each shape a program records (an `api`'s, a remote actor's messages, a `messages` block's, a workflow's steps, a
database's) is checked as it builds, against the one beside it. `piper check` answers the question a deploy asks of
all of them at once: what does this release change for what's already running?

```
piper check apps/tracker --since piper-v1.4.0     # against the shapes checked in at a tag, branch or commit
piper check apps/tracker                          # against those recorded on disk
```

```
Shapes of apps/tracker since piper-v1.4.0:
  data TrackerDb           compatible
      added: Issues.priority
      migrations added: 0002-issues-priority
  messaging Notifications  no change
  api TrackerApi           BREAKING
      breaks: NewComment has a new field, 'mood', which callers built before don't send; give it a default, or make it optional (apps/tracker-core/api.piper(26,1))
      added: GET /api/ping, NewComment.mood
```

- **Nothing is written:** the program is compiled with its shapes compared, not recorded, so it's safe in CI. With
  `--since`, the shapes it compares with are read from git (`git show <ref>:<path>`), by the paths they're at now.
- **Each shape** is `new` (nothing recorded then), `no change`, `compatible`, or `BREAKING`, with the plugin's own
  reasons, as a build would report them, and where. Below come what was added, removed and changed, named as people
  name them (`Issues.priority`, `GET /api/count`, `Format.Audio`), so the output doubles as the release's notes.
- **A shape recorded then that the program no longer has** (an api removed) is breaking: what was built against it
  still uses it.
- **A database with migrations** lists those added since, and says when none reaches its shape yet (run
  `piper db migrate`), so a schema change isn't released without its script.
- **It fails** (exit code 1) when anything is breaking, or the program doesn't compile.
- **Not yet:** whether a migration is applied to a database (`piper db status --connection …` says), and a default
  for `--since` (the last release's tag).

### `deploy` (Kubernetes manifests)

[plugins/Piper.Plugins.Deploy](../plugins/Piper.Plugins.Deploy/DeployPlugin.cs) says how a program runs on Kubernetes,
once, beside its code: its roles (each a Deployment), their replicas, ports, arguments, settings, probes and storage,
and any database. `piper build`, `run` and `test` write the manifest from it, to check in, as a shape is (the editor
never writes it), so no app's YAML is written by hand or drifts from the others'.

```piper
// piper.json: { "plugins": ["deploy"] }
deploy Stock to "k8s/stock.yaml" {                // without `to`, Stock.k8s.yaml beside this file
    postgres "stock-db" database "stock";         // its Secret (password, connection), Service and StatefulSet
    role stock runs StockServer {                 // probes and grace period from the server's health, drain, shutdown
        replicas 3;
        args "--host", pod.ip;                    // pod.ip, pod.name: the downward API's, wired in
        port http 8080 public 80;                 // public: a LoadBalancer named as the app (on 80 here)
        port actors 8000;                         // `service`: a ClusterIP service named as the role, for other pods
        env Events__Provider = "postgres";
        env Events__Connection = secret "stock-db" "connection";
        stopping 30 seconds;                      // more than the server needs: time to leave the cluster after it
        resources cpu "100m" memory "128Mi" limit memory "256Mi";
    }
    role batch {                                  // without `runs`, said here:
        health "/healthz" ready "/ready";         // liveness and readiness probes, on the http port
        stopping 30 seconds;                      // terminationGracePeriodSeconds
    }
}
```

- **`runs`:** `role stock runs StockServer { … }` names the `server` or `host` the role's pods run, and takes from it
  what's otherwise written twice:
  - its `health` and `ready` paths become the probes;
  - its `drain` and `shutdown` (30 seconds without one, as .NET's) become the grace period, their sum plus 5 seconds
    to exit.

  A `stopping` written in the role is kept if it's long enough, for time the server doesn't know about (apps/stock's
  nodes leave their cluster after the server stops), and is an error if it's shorter. A `health` in the role is an
  error, as the server says it. If the server's times aren't written as numbers (`shutdown settings.seconds seconds`),
  it's a warning unless the role says `stopping`. A server with a public or service port and no `drain` is a warning,
  as requests already routed to a stopping pod would fail. A role without `runs` is as before.
- **A role** is a Deployment named as the app (`stock`), or `app-role` (`grid-worker`), labelled with both. `recreate`
  keeps it to one pod at a time through an update; `volume data "/data" size "1Gi";` gives it a PersistentVolumeClaim
  mounted there (and needs one replica).
- **The image** is `REGISTRY/app:1` unless `image "…"` says, to set as the apps' READMEs do (`sed`) or once here.
- **Checked:** an unknown clause, a value that isn't a string, number, `pod.ip`, `pod.name` or `secret "…" "…"`, two
  roles with public ports (they'd share the LoadBalancer), and a volume on several replicas.
- **The image itself:** `piper build --publish` writes the compiled program and its Dockerfile; with a server's
  address and settings from the environment (`env Orders__Urls = "http://*:8080";`), that image runs as the manifest says.
  apps/stock, apps/grid and apps/orders deploy so ([apps/orders/deploy.piper](../apps/orders/deploy.piper)).
- **Not yet:** Docker Compose files (a service per node, as apps/stock's hand-written one has), Aspire's manifest, and
  reading more of what the program already knows (its `config` sections, its ports) rather than restating it.

### `args` (command-line options)

[plugins/Piper.Plugins.Args](../plugins/Piper.Plugins.Args) declares what a program accepts on its command line, as a
record ([samples/todo-api](../samples/todo-api) uses it, as does `piper new --template web`):

```piper
args Options "Greets people." {               // the description is optional, and shown by --help
    greeting: string = "Hello" "What to say";  // --greeting Hi (or --greeting=Hi); a default, then a description
    times: int = 1;                            // --times 3
    loud: bool "Shout it";                     // --loud: a flag, false unless given
    name: string? "Who to greet";              // optional: None unless given
    dryRun: bool;                              // --dry-run: a field's name in kebab case
    files: List<string> "Names to add";        // the arguments that aren't options (and all those after --)
}

fn Main(args: string[]) {
    let options = Options.FromArgs(args);
    …
}
```

- **What it becomes:** `record Options(greeting: string, times: int, …)`, with `Options.Parse(args)`, a
  `Result<Options, string>`, and `Options.FromArgs(args)`, which gives the options or ends the program: on `--help`
  (or `-h`) it prints the usage and exits with 0, and on a mistake it prints the mistake and the usage and exits with 2.
  Tests use `Parse`.
- **Types:** `bool` (a flag), `string`, `int`, `long`, `double` and `decimal`, or one of those but `bool` made optional
  with `?`; and one `List<string>` for the other arguments. A field with no default that isn't optional is required.
- **Usage:** generated from the fields, with each one's type, description and default:

  ```
  Usage: greet [options] [files...]

  Greets people.

  Options:
    --greeting <string>  What to say (default: Hello)
    --times <int>        (default: 1)
    --loud               Shout it
    ...
  ```

- **Mistakes** on the command line are reported by name: an unknown option (suggesting the nearest, for a typo), a
  missing or malformed value (`'--times' must be an int, not 'abc'`), a value given to a flag, a missing required
  option, or an argument when the program takes only options.
- **Mistakes in the declaration** are reported where they are: an unsupported type, a default on a flag or an optional
  option, two fields with the same option name, or two `List<string>` fields.
- **Reading** is done by `PiperArguments` in Piper.Runtime, which every Piper program already references, so the
  plugin needs no package.

### `actor` (the actor model)

In [Piper.Plugins.Actors](../plugins/Piper.Plugins.Actors/ActorPlugin.cs), run in
[samples/actors](../samples/actors/main.piper). An actor has private state and handles one message at a time, so many
tasks can use it at once without locks:

```piper
actor Account(owner: string, opening: decimal) {
    mut balance = opening;                                   // state: only the handlers can reach it

    on Deposit(amount: decimal) { balance += amount; }       // a tell: the caller sends it and carries on
    on Balance() => decimal { balance }                      // an ask: the caller awaits the reply
}

await using let account = Account.Spawn("Ada", 100m);
account.Deposit(5m);
PrintLine(await account.Balance());
```

An actor can also have functions, for what its handlers share. They can read and change its state, and are only
ever run by its handlers, so one message at a time. They're the actor's own, so they're written `fn` (or `async fn`),
not `private fn`; the remote actors plugin takes them too:

```piper
actor Ledger(limit: int) {
    mut balance = 0;
    fn Fits(amount: int) => bool = balance + amount <= limit;
    on Deposit(amount: int) => bool { if Fits(amount) { balance += amount; true } else { false } }
}
```

It becomes ordinary Piper, on .NET's `System.Threading.Channels`:

- `enum AccountMessage { Deposit(amount: decimal), Balance(__reply: TaskCompletionSource<decimal>) }`, a variant for
  each handler; an ask's carries where its reply goes.
- `record Account(__mailbox: ChannelWriter<AccountMessage>, …)`, with a method for each handler (`Deposit(amount)`
  posts the message; `async Balance()` posts it and awaits the reply), `Stop()`, and `DisposeAsync()` for `await using`.
- `Account.Spawn(owner, opening)`: declares the state, and starts a loop that matches each message to its handler.
  The state lives in that loop's closure, so nothing else can reach it, and the match is checked to cover every
  message.

How it behaves:

- **Faults:** if an ask's handler throws, the caller's `await` throws. If a tell's handler throws, the exception is
  written to the error output. Then the actor does what its failure policy says.
- **Failure policies:** `on failure …;` in the actor says what a handler that throws does to it (both plugins):

  ```piper
  actor Account(owner: string) {
      mut balance = 0;
      on failure rollback;                 // or: resume, restart, restart 3 per minute, stop
      on Withdraw(amount: int) => int {
          balance -= amount;
          if balance < 0 { throw InvalidOperationException("overdrawn"); }   // balance is put back
          balance
      }
  }
  ```

  - `resume` (the default) carries on with the state as the failed handler left it, which may be half-changed.
  - `rollback` puts the state back as it was before the message, so a handler either finishes or changes nothing,
    and nothing else is lost.
  - `restart` puts the state back as `Spawn` made it. With `3 per minute` (or `per second`, `per hour`), more
    restarts than that in the window stop the actor instead. Until actors keep their state (see
    [future](future.md#cloud-and-distributed)), a restart starts again from empty.
  - `stop` ends the actor. In one process, a message sent to it then throws "Account has stopped." at once, and asks
    already waiting fail with that error; across processes, its node stops it, and an ask gets a
    `DeadLetterException`.

  `rollback` and `restart` work by keeping the state's values and putting them back, so the state must be immutable
  values throughout: numbers, strings, records, enums, `ImmutableList` and the like, checked at compile time. A
  `List`, kept, would be the same list with its changes, so it's an error, suggesting an immutable one or `stop`.
  Each state variable is declared on its own (`mut count = 0;`) for them.
- **An ask's policies:** `[Retry]`, `[Timeout]`, `[CircuitBreaker]` and `[Bulkhead]`, as the
  [aspects](#aspects-decorators-trace-timed-retry-timeout-circuitbreaker-bulkhead-and-notify) give a function, go on
  an ask's handler, and are applied where it's asked, so every caller, on any node, gets them (both plugins):

  ```piper
  actor Product(sku: string) persisted by sku {
      [Retry(3, 200ms)] [Timeout(2s)] [CircuitBreaker(5, 30s)]
      on Show() => Level { … }
  }
  ```

  - They wrap each other the same way whatever order they're written in: `Retry` outermost, each attempt through
    `CircuitBreaker`, then `Bulkhead`, then `Timeout`, so the timeout is each attempt's.
  - `Retry` asks again when the ask throws (its handler threw, it timed out, its actor wasn't there) or answers a
    `[Transient]` `Err`, waiting between attempts on the runtime's clock. An ask whose reply was lost may have been
    handled, so retry only asks that are safe to repeat: reads, or ones the actor makes idempotent.
  - A circuit or bulkhead is the ask's, shared by every handle in the process to any actor of the kind; a bulkhead
    given a name (`[Bulkhead("stock", 10)]`) is shared with whatever else names it.
  - Only asks take them, and only these: one on a tell (which no one waits for), another attribute, one written twice
    or with the wrong arguments is an error.
- **Async handlers:** handlers can `await`. The actor takes its next message only when the current one is done, so a
  handler that asks another actor waits for the reply first. Two actors asking each other would deadlock.
- **Stopping:** `Stop()` or disposing stops taking messages and finishes those already sent. Sending to a stopped actor
  throws.
- **Syntax checks:** untyped handler parameters, duplicate handler names, a handler named `Spawn`, `Stop` or
  `DisposeAsync`, a `return` in a handler (its result is its block's value) and an actor with no handlers.
- **Type checks (analysis):** a warning for a message field whose type could be changed after it's sent, such as a
  `List<T>`, an array, or a record containing one. Records, enums, Piper's builtin types, immutable .NET types
  (`DateTime`, `System.Collections.Immutable`) and other actors' handles are fine.

The syntax describes what an actor is, not how it runs, so another plugin can run the same declarations differently.

#### Testing a cluster in one process

The remote actors' runtime (Piper.Actors.Remote) starts a cluster in a test's process: nodes each with their own
actor system, talking to the others as separate processes would, their messages crossing as JSON. `StartAsync` has
them talk in memory; `StartOverNetworkAsync` puts them on free loopback ports, over HTTP/2. And it injects the faults
a real network has, so a test can show what happens when a node is lost or cut off. The nodes have joined a
[cluster](#clusters-actors-shared-out-among-nodes-moving-as-they-come-and-go) of their own, pinging each other every
tenth of a second and taking one unheard for a second to be down, so actors in the cluster move as faults come and go:

```piper
let store = MemoryEventStore();                // shared by the nodes, as their database would be
let cluster = await PiperCluster.StartAsync(3, node => {
    Product.HostInCluster(node.Cluster, (n, name, sku) => Product.Spawn(n, name, store, sku));
});

cluster.Isolate(2);                          // node 2 can't reach the others, nor they it
await cluster.WaitForMembersAsync(0, 2);     // until node 0 sees two members up
cluster.Partition(0, 1);                     // 0 and 1 can't reach each other
cluster.Drop(0, 1);                          // 0's messages to 1 are lost, but not 1's to 0
cluster.Slow(1, TimeSpan.FromSeconds(1));    // every message to 1 arrives a second late
cluster.Heal();                              // all reach each other again
await cluster.StopAsync(2);                  // node 2 leaves and stops, as a deleted pod
await cluster.KillAsync(1);                  // node 1 crashes: found down when it stops answering
let added = await cluster.AddNodeAsync();    // another joins, set up as the others were
await cluster.StopAsync();                   // all of them, faults healed
```

- **What's affected:** the messages nodes send and ask each other, the cluster's pings included, by address, so tests
  running at once on other clusters aren't. A lost tell is gone; a lost ask times out (after the handle's timeout, which
  `WithTimeout` sets), as one whose message the network lost does. A node's messages to its own actors aren't
  network traffic, so they still arrive.
- **`PiperNode.StartAsync(host, port)`** starts one node outside a test, as a program does: a loopback host binds to
  it alone, any other (a service's name, a pod's IP address) to every interface.
- apps/stock tests a node cut off from the rest (its dashboard shows it down while the others serve its products,
  then up again with them) and one leaving (its products carry on elsewhere, with their counts), and apps/grid a
  worker cut off mid-chunk (another does its chunk, and its late answer is ignored).

#### Simulating a cluster: every run repeatable, many runs in seconds

A test with real threads and a real clock tries one order of events each run, and a race it finds may not come
back. Piper.Runtime's `PiperSimulation` runs a test deterministically, as FoundationDB and TigerBeetle test
themselves:
- **One thread and a simulated clock:** everything runs on one thread, and simulated time jumps straight to the next
  timer, so minutes of heartbeats and timeouts pass in milliseconds.
- **One seed:** every choice is made from it (which ready message or continuation runs next, how long each network
  frame takes, which frames are lost), so a run with the same seed is the same, to the last message.
- **Many seeds:** `Explore` tries a seed after another until one fails, and names it; `Run` repeats that seed exactly,
  under the debugger too.
- **Shrunk:** a failing run is made as simple as it still fails: each of its choices is one of a list in which 0 is
  the calmest (the work ready longest runs next, no frame lost, the shortest latency, no fault), and the list is
  shortened and lowered, as a property test's values are. What's reported is the shrunk run, with how many choices it
  is from the calmest run: a race needing one order of messages, or one lost frame, or one crash, shows just that.
  The failure's `Choices` name each of them, with its time: "lost: sim:1 -> sim:3: Ask Product/gear …", "chaos:
  sim:2 crashed", "slow: … 180 ms, not 1 ms", "ran ready work out of order". Each link's choices, and the chaos's,
  are streams of their own (`Chance(p, label, stream)`), so shrinking another's leaves them as they were.

```piper
PiperSimulation.Explore(200, async sim => {
    let store = MemoryEventStore();
    let cluster = await SimulatedCluster.StartAsync(sim, 3, node => {
        Product.HostInCluster(node.Cluster, (n, name, sku) => Product.Spawn(n, name, store, sku));
    }, NetworkFaults.Lossy(0.05));               // each frame lost with probability 0.05, 1 to 10 ms each
    await Product.InCluster(cluster[0], "tea").Receive(10);
    await cluster.CrashAsync(1);                   // stops at once, handing nothing over
    cluster.Partition(0);                          // node 0 apart from the rest
    cluster.Heal();
    await cluster.RestartAsync(1);                 // at the same address, with nothing but what's stored
    await cluster.SettleAsync();                   // until every node sees the same members, and has heard from them
    sim.Log("checking");                           // into the run's timeline
    …                                              // throw if something isn't true
});
// A failure: "The simulation with seed 1234 failed (shrunk 40 times): …", how to repeat it
// (PiperSimulation.Run(1234, …)), what made it fail (each choice the calmest run wouldn't make: a frame lost, a
// crash), what each of those changed (the run again without it: whether it then passes, and where the two runs
// part), and what led up to it: each crash, split and restart, each of those choices in its place, the last few
// frames, and how many frames between (e.Report(whole: true) for every line).
```

Or the run chooses the faults, rather than the test, so seeds explore crashes and splits at times nobody thought to
write, and shrinking keeps only those a failure needs:

```piper
cluster.StartChaos();                    // every half a second to five seconds: a node crashes or comes back, one is
                                         // cut off, or the network heals, or (most often) nothing (ChaosOptions)
…                                        // the work, meanwhile
await cluster.CalmAsync();               // no more; heal, restart every node that's down, and settle
…                                        // check what must be true however it went
```

- **What's simulated:** whatever takes its time, randomness and background work from `PiperRuntime.Current`, which
  inside a simulation is the simulation: Piper's actors (mailboxes, asks and their timeouts), clusters (pings,
  heartbeats, failure detection), the failure policies (`[Timeout]`, `[CircuitBreaker]`, `restart n per minute`),
  and `sim.Delay`, `sim.Random`, `sim.Chance`. Nodes run on a `SimulatedNetwork` (`sim:1`, `sim:2`, …), in order
  between each two nodes unless `NetworkFaults` says they may overtake, and may duplicate frames for protocols that
  must cope with networks that do. `SimulatedCluster` is `PiperCluster` in a simulation; a single node is
  `PiperNode.StartAsync(SimulatedNetwork(sim).Transport())`.
- **The program's own code:** the compiler routes its `DateTime.Now`, `Task.Delay`, `Task.Run`, `Random()`,
  `Guid.NewGuid()` and `Guid.CreateVersion7()` through the runtime too, so they're simulated (see [simulated tests](language.md#simulated-tests)).
  What isn't (`Thread.Sleep`, blocking waits, real threads and timers) is a warning, PIP0512, where a simulated test
  reaches it; real I/O and a library's own threads still run, but outside the simulation's choices, so runs may
  differ, and the timeline says when work came from outside.
- **As a test:** `async test "…" simulate(runs: 50) { … }` runs the body over that many seeds, with `--seed`
  repeating one (`simulate runs 50` says the same); inside, `SimulatedCluster.StartAsync(3, setup, NetworkFaults.None)`
  starts nodes in the running simulation, and `PiperSimulation.Running` is the simulation. The test sets its
  simulation's other options by name too, as `SimulationOptions` has them: `maxTime`, `maxSteps`, `timelineLimit`,
  `shrinkAttempts`, and `nearParting`, how near the run without a choice must be for the report to show its next
  notable line. A cluster's reactions take seconds (pings, failure detection, timeouts), so a wider `nearParting`
  than the second it defaults to suits it:

  ```piper
  async test "no answered visit is forgotten" simulate(runs: 50, nearParting: 5s) {
      let cluster = await SimulatedCluster.StartAsync(3, node => {
          Visits.HostInCluster(node.Cluster, (n, name, key) => Visits.Spawn(n, name, key));
      }, NetworkFaults.None);
      cluster.StartChaos();
      …                                      // visit, counting the visits answered
      Assert(await cluster.CalmAsync(), "the cluster settled");
      …                                      // no answered visit is missing from the count
  }
  ```

  A `Visits` actor that isn't persisted fails it: the report shrinks the run to one choice, "chaos: sim:1 crashed",
  and says that without it the run passes, and that with it the next visit is "LOST in flight". Persisted, with the
  nodes sharing its events, it passes every seed. [samples/simulation](../samples/simulation) has both. apps/stock's
  "no product is oversold, whatever the network and the nodes do" is another: reservations from every node over a
  lossy network while the run crashes, restarts and cuts off nodes as it chooses. Given a product that oversells by
  one, it fails at once, shrunk to the calmest run: the bug needs no fault at all.
- **A node found down:** asks waiting on it fail at once with a `NodeDownException` (a `TimeoutException`), rather
  than at their timeout. They aren't retried, as the node may have handled the message before it went; the caller
  can ask again where that's safe.
- **Failures:** the body throwing; the run stuck (waiting with nothing left to do, such as an ask with no timeout
  whose message was lost); seven days of simulated time passing; or ten million steps (`SimulationOptions`, or a
  test's `simulate(maxTime: 1h, maxSteps: …)`).

#### Keeping state: persisted actors

An actor's state lives only in memory, so a process that stops loses it. A `persisted` actor keeps it as events
instead, saved as it handles messages and replayed when it starts again (event sourcing), in either actor plugin:

```piper
actor Shelf(sku: string) persisted by sku {
    mut onHand = 0;
    mut reserved = 0;

    event Received(quantity: int) { onHand += quantity; }
    event Reserved(quantity: int) { onHand -= quantity; reserved += quantity; }

    on Receive(quantity: int) { emit Received(quantity); }
    on Reserve(quantity: int) => bool {
        if quantity > onHand { false } else { emit Reserved(quantity); true }
    }
}

let store = MemoryEventStore();               // Piper.Runtime's; or any IEventStore
let tea = Shelf.Spawn(store, "tea");          // Spawn(system, name, store, …) across processes
```

- **Events are the only way the state changes.** A handler decides, and `emit Received(quantity);` applies the event
  at once (the handler sees its effect) and keeps it. When the handler finishes, the message's events are saved
  together, before an ask's answer is sent. When an actor with the same identity starts, in this process or after a
  restart, it replays its events to rebuild the state, before it handles any message.
- **State that isn't kept:** `transient mut asked = ImmutableDictionary.Create<string, DateTime>();` is state the
  handlers change themselves, with no event: what isn't worth keeping, such as when each client last asked (a poll
  every half second would make the stream grow without end). It starts again from its initial value whenever the
  actor starts or restarts, and, like the rest, it's put back when a handler fails. An event's body can't change it,
  as replaying the events would.
- **Snapshots, for long streams:** `snapshot every 100;` keeps the actor's state (all but its transient state) after
  every 100 events saved, so an actor starting again restores the latest and replays only the events since. Each
  value is kept with a fingerprint of its type's shape: a snapshot taken before the state's types changed (a field
  added to a record) is ignored, and every event replayed, rather than read with the new field made up. The events
  are what's kept; a snapshot is only a quicker way to the state they make, so a store that fails to keep one
  doesn't fail the message. It isn't silent either: the failure is logged as a warning under `Piper.Events` (to a
  server's or host's logger, or standard error; the first failure, and the recovery, not every message while the
  store is down), added to the span it happened in, and counted (`piper.actor.snapshot.failures`, on the
  `Piper.Events` meter the telemetry plugin collects). The store keeps them (`IEventStore`'s `LoadSnapshotAsync` and `SaveSnapshotAsync`):
  `MemoryEventStore` and the data plugin's database store do (a `PiperSnapshots` table, made beside `PiperEvents`),
  and a store of your own that doesn't is still correct, only slower to start.
- **Identity:** `persisted by sku` names each actor's stream of events, `Shelf/tea`. The store is the `store` that
  `Spawn` takes, first: Piper.Runtime's `MemoryEventStore`, or another `IEventStore` (`LoadAsync`, `AppendAsync`).
  Events are kept as JSON, as Piper's enums are written: `{"kind":"Received","quantity":10}`.
- **Failures:** a handler that throws saves none of its events, and its state is put back as before the message,
  so a persisted actor rolls back by its nature (`on failure resume` is an error). `restart` goes back to `Spawn`'s
  state and replays the saved events, reading the stream afresh; `stop` stops it.
- **Two writers:** a save expects the stream as the actor last read it. If something else wrote to it (the same
  actor running twice, on two nodes), the save throws `EventStreamConflictException` and saves nothing, so the
  handler fails; with `on failure restart`, the actor reads the stream again and catches up.
- **Checked at compile time:** a handler assigning the state itself (rather than emitting), an `emit` of an event
  the actor doesn't have, an event's body that awaits or emits (replaying it would do that again), a persisted actor
  without events, events in an actor that isn't persisted, and state that isn't immutable values (as for `rollback`).
- **Changing events: versions and upgrades.** Events are kept for ever, and every later version of the program
  replays them, so an event's fields can't simply change. Each version it reads is recorded in `Name.events.json`
  beside the actor (in either actor plugin), and a change that events already saved couldn't be read as is an error:
  a new field they don't have (unless it's optional: they read as `None`), a field of another type, a change to a type
  they hold, or an event removed. To change one, give it a new version, and say how the old one is read:

  ```piper
  event Paid version 3 (pence: int, currency: string, note: string) { total += pence; }
  upgrade Paid version 1 (pounds: int) => Paid(pounds * 100, "GBP");
  upgrade Paid version 2 (pence: int, currency: string) => Paid(pence, currency, "");
  ```

  An upgrade takes the old version's fields, and the event's name makes the next version (in `upgrade Paid version 1`,
  `Paid(…)` is version 2), so each is written against the version after it, and replaying runs them in turn: a
  version 1 event becomes 2, then 3. An event of version 2 or later is saved with it (`{"kind": "Paid", "$version": 3,
  …}`); one without is version 1, so streams saved before versions existed read as they are. The compiler checks that
  each upgrade's version is before the event's, that each version's upgrade reaches the next, and, against the
  recorded history, that every version ever recorded is still read: removing an upgrade while events of its version
  may be saved is an error. An event saved by a later program than this one (a version this one doesn't know) isn't
  guessed at: the actor fails to start, and each ask fails saying so, as it does for any event it can't replay.
  Snapshots need no versions: one kept as other types than the state's now is ignored, and the events replayed.
  An upgrade uses only the old event's fields, not the actor's parameters or state: it belongs to the events, and
  is also how a [projection](#projections-the-read-side) reads them (`Shelf`'s are `ShelfEvent.Format()`).
- **Where events are kept is configuration:** an actor takes an `IEventStore`, and which one is the app's choice at
  startup, not code (see [Providers](#providers-chosen-by-configuration)):

  ```json
  "Events": { "Provider": "postgres", "Connection": "Host=…" }
  ```

  `memory` (the local one, used when nothing is configured) comes with Piper.Runtime. With the
  [data plugin](#data-ef-core-databases), Piper.Data's `DatabaseEventStore` keeps them in a `PiperEvents` table,
  through EF Core, so they outlive the process: `sqlite` (a local file), `sqlserver` (Azure SQL, Amazon RDS) or
  `postgres` (Amazon RDS and Aurora, Google Cloud SQL, Azure's), each needing its `Connection` and its EF Core package
  in piper.json. The table can share the program's own database: opening the store makes it if it isn't there. Each
  event is a row keyed by its stream and place in it, so two writers racing for one stream can't both succeed, even on
  two machines: the second gets `EventStreamConflictException`. A test, or a program wanting its own, passes a store
  directly: `Shelf.Spawn(MemoryEventStore(), "tea")`, or `DatabaseEventStore.Open(options)`.
- **Not yet:** a field with a default (`note: string = ""`) added to an event counts as breaking, as saved events
  don't have it; make it optional, or a new version. An upgrade can only make the next version of its own event.

#### Projections: the read side

An actor answers questions about itself; one across every actor of a kind ("every product low on stock") is answered
by a projection, which reads the actors' events as they're saved and keeps tables that answer it (CQRS's read side).
The data plugin's `projection` declares one (the design: [projections](future.md#projections-the-read-side-a-design)):

```piper
record Level(sku: string, onHand: int);

database Views {
    table Levels: Level key sku;
    projections;                                  // PiperProjections and PiperProjectionStreams
}

projection StockLevels from Shelf into Views(Levels) version 1 {
    on Received(quantity) { await Change(db, key, quantity); }       // `key`: the shelf's sku; `db`: the view
    on Reserved(quantity) { await Change(db, key, -quantity); }
    ignore Counted;
}

host Node {                                                   // or a server
    provider store: IEventStore from "Events";
    database views: Views from "Views";
    projections StockLevels from store into views;            // run while it runs: every second, or `every 5 seconds`
}

await StockLevels.CatchUp(store, () => Views(options));       // everything saved so far: for a test
await StockLevels.Run(store, () => Views(options), stop);     // what the clause runs, until stopped
let ready = await StockLevels.IsCaughtUp(views);              // since it was made, or last rebuilt

let low = await views.Levels.Where(l => l.onHand < 10).ToListAsync();   // read like any table
```

- **Handlers:** `on Received(quantity) { … }` names the event's fields by position (`on Counted { … }` names none),
  with `key`, the actor's identity typed as its `persisted by` field is (read back from its stream's name, through
  `ShelfEvent.KeyOf`), and `db`, the view's database. Handlers needn't save: each event's changes are saved for them.
- **Checked:**
  - the actor is persisted, and the database has `projections;` and the tables in `into`;
  - each of the actor's events is handled or named in `ignore`, and none is named that the actor doesn't have: an
    event added to the actor is an error in every projection of it until it says what it does with it;
  - a handler uses only the projection's tables (`db.Notes`, another table of the database, is an error): a rebuild
    empties those and makes them again, and any other would keep what was done to it;
  - a handler can't read the clock, random numbers, new ids or flags, take a lock, wait, start other work, or do I/O beyond its
    database (PIP0513, followed through what it calls): a rebuild applies every event again, and must do the same.
- **Running:** a server's or host's `projections A, B from store into views [every <duration>];` runs each
  projection while it runs, `store` an `IEventStore` and `views` a function making the database (as the `provider`
  and `database` clauses' names are). [apps/stock](../apps/stock/views/views.piper) keeps its products' levels this
  way, for `GET /low`.
- **Made of:** a class with `CatchUp`, `IsCaughtUp`, `Run` and `Projection()`, Piper.Data's `PiperProjection`
  (`ProjectionOptions` for how often and how far back it looks, and its lease). The rest of this is the runtime's.
- **Exactly once, in order for each actor:** a batch's changes to the view and how many of each stream's events are
  applied are saved in one transaction. Each event's changes are saved (not committed) before the next is applied,
  so a handler's queries see the earlier ones'. No order across actors is promised.
- **Finding new events:** `IEventStore.ReadAfterAsync` reads a kind's events in the order they were saved
  (`MemoryEventStore` and `DatabaseEventStore` both can). The projection looks back a minute (`ProjectionOptions`'s
  `LookBack`) for an event whose save committed late; one older still is found through its stream when a later event
  of the stream is read.
- **Versions:** a later version than the database's empties the view and reads every event again; until it has caught
  up, `IsCaughtUp` is false. An earlier version (a release being replaced) applies nothing.
- **Several nodes:** `Run` holds a lease in `PiperProjections` (30 seconds, renewed as it runs), so one node
  applies the events at a time. If two overlap, the per-stream counts make the second's batch fail and try again.
  A failure is logged and counted (`piper.projection.failures`), and tried again.

### `actor` across processes and machines

[Piper.Plugins.Actors.Remote](../plugins/Piper.Plugins.Actors.Remote/RemoteActorPlugin.cs) reads the same `actor`
syntax, but expands it onto Piper.Actors.Remote's actor system, whose nodes talk over a transport. An actor hosted in
one process can then be used from others, on the same machine or across a network. A program picks it instead of the
in-process plugin in its piper.json; the plugin brings in ASP.NET Core itself, and nothing else: no packages.
[samples/remote-actors](../samples/remote-actors/main.piper) runs it:

```piper
// Every process that hosts or uses actors starts a node, an actor system other processes can reach:
let node = await PiperNode.StartAsync("127.0.0.1", 8000);

let account = Account.Spawn(node, "ada", "Ada", 100m);                 // host an actor here, under a name…
let remote = Account.Connect(node, "127.0.0.1:8000", "ada");           // …or reach one in another process

remote.Deposit(Transfer(25m, "salary"));                               // a tell: sent over the network
PrintLine(await remote.Withdraw(50m));                                 // an ask: awaits the reply
```

```text
piper run samples/remote-actors -- host 8000                        # in one terminal (or machine)
piper run samples/remote-actors -- client 8001 127.0.0.1:8000       # in another
```

What's different from in-process actors:

- **Naming:** `Spawn(system, name, …)` hosts the actor under a name, and `Connect(system, address, name)` refers
  to an actor by its node's address (`host:port`) and name, wherever it runs.
- **Transports:** a node's transport carries its messages to other nodes, and is chosen by the program:
  - `PiperNode.StartAsync(host, port)`: `http`, HTTP/2 served by ASP.NET Core's Kestrel. Each node keeps one
    long-lived request open to each node it sends to, so messages arrive in the order they were sent. A loopback host
    binds to loopback alone; any other (a pod's name or IP address) binds to every interface and tells the others
    that name.
  - `PiperNode.StartInMemoryAsync()`: `memory`, nodes in one process, for tests and for running a cluster's code on
    one machine. Messages still cross as JSON.
  - `PiperNode.StartAsync(transport)`: any `IActorTransport`, such as one chosen by configuration
    (`provider transport: IActorTransport from "Actors";`, with `Actors__Provider=http`, `Actors__Host` and
    `Actors__Port`), or one another plugin registers. A transport only carries bytes, so actors behave the same on
    every one.
  - `proto`: Proto.Actor's remoting (gRPC) carrying the messages, for a program that prefers it. List the
    `proto-actor` plugin beside `remote-actors` (`"plugins": ["remote-actors", "proto-actor"]`), which brings in
    Proto.Remote and registers the provider; then `Actors__Provider=proto`, or
    `PiperNode.StartAsync(ProtoActorTransport(host, port))`. Proto.Actor only carries the frames: the actors, their
    asks, failures, persistence and tracing are Piper's, as on the other transports. Without that plugin a program has
    no Proto.Actor packages.
- **Delivery is at most once:** messages from one node to another arrive in order, or not at all (the other node is
  down, or the connection broke). Nothing is retried; an ask whose message or answer is lost times out.
- **Messages travel as JSON** of the type they're declared as: the actor's message enum (`{"kind": "Deposit", …}`), and
  for an ask's answer, the handler's result type. Records, enums, `Option`, `Result`, Piper's builtin types and
  immutable .NET types can be sent. A field that can't be sent as data is an error, as it would fail the first time
  the message is sent: mutable collections, arrays, traits, and other actors' handles (send an actor's name instead).
- **Failures:**
  - An ask whose handler throws answers with the exception's message, which the caller throws as an
    `InvalidOperationException`.
  - An ask with no reply within 10 seconds throws a `TimeoutException`; `actor.WithTimeout(TimeSpan.FromSeconds(30))`
    gives a copy with another limit, and an ask's own `[Timeout(2s)]` a shorter one wherever it's asked.
  - An ask's `[Retry]`, `[CircuitBreaker]` and `[Bulkhead]` work as in one process (see the actor plugin above): a
    node that's down or slow opens the ask's circuit, and is asked no more until it's had time to recover.
  - Asking an actor that doesn't exist throws a `DeadLetterException` (Piper.Actors.Remote's) at once.
  - `on failure …` works as in one process (see the actor plugin above); `stop` stops the actor, so later asks to it
    are dead letters.
  - A tell that's lost (its node is down) is lost silently, as a message over a network can be.
- **Nodes needn't run the same build:** messages are named by their variants and fields, not by .NET types, so a
  node built from an older version of the program understands a newer one, as far as the shape check below allows.
- **Rolling updates are checked:** while a new version deploys, old and new nodes send each other messages. So each
  actor's messages are recorded in `Name.shape.json` beside it, as an [api's shape](#api-an-apis-shape-and-a-typed-client)
  is: each handler, what it takes, what it replies (or that it's a tell), and the records and enums they carry.
  `piper build`, `run` and `test` record it and check each change against it. A handler removed, a value it newly
  needs, a reply of another type, or a field the other side reads that's gone is an error, unless you build with
  `--accept-breaking`. A new handler, or a new optional value, is compatible.
  [apps/stock](../apps/stock/actors/Product.shape.json) and apps/grid record theirs.
- **Traced:** each tell is sent in a span of its own (`Product.Receive send`, kind Producer), and each ask
  (`Product.Level ask`, kind Client, from asking to the answer, and failed if the ask fails or times out). The message
  carries that span's trace context (`traceparent`) in its headers, so the message itself doesn't change. Each handler
  runs in a span continuing it: `Product.Receive`, kind Server for an ask and Consumer for a tell, tagged with the
  actor, the message and the node, and marked failed if it throws. So one request is one trace across nodes, and a
  tell that's never handled still shows. Each handler's time is the `piper.actor.handler.duration` metric, and the
  messages waiting in each kind of actor's mailboxes on a node `piper.actor.mailbox.depth`. This uses .NET's own `Activity` and `Meter` (the `Piper.Actors`
  source), so it costs nothing unless something listens, such as the [telemetry plugin](#telemetry-opentelemetry), or
  a test's `ActivityListener`.

For grid computing, which spreads one job over many machines, [samples/grid](../samples/grid/main.piper) builds on the
same handles. Each machine runs a worker node, which hosts a `Worker` actor per core. The coordinator splits the job
into chunks, and one loop per worker takes the next chunk from a shared queue, so faster nodes do more. A chunk whose
ask fails (its node stopped, or the ask timed out) goes back in the queue for another worker:

```piper
async fn Drain(worker: Worker, queue: ConcurrentQueue<Chunk>, results: ConcurrentDictionary<int, ChunkResult>) => Task<bool> {
    while queue.TryDequeue(out let chunk) {
        try {
            let result = await worker.Count(chunk);       // runs on the worker's machine
            results[result.id] = result;
        } catch (e: System.Exception) {
            queue.Enqueue(chunk);                         // another worker will take it
            return false;
        }
    }
    true
}
```

```text
piper run samples/grid -- worker 8001                                    # on each machine
piper run samples/grid -- coordinator 8000 10.0.0.6:8001 10.0.0.7:8001   # then share a job among them
```

[apps/grid](../apps/grid/README.md) turns that around for Kubernetes: workers ask the coordinator for chunks, so they
need only its address, and pods can be added or removed mid-job. A chunk not sent back within its lease goes to
another worker.

#### Clusters: actors shared out among nodes, moving as they come and go

Nodes can form a cluster, which shares actors out among them: each actor (a kind and a key, `Product/tea`) runs on one
node, its owner, and moves to another when a node stops, crashes or joins. Code asks the actor without knowing where it
is:

```piper
let node = await PiperNode.StartAsync(host, 8000);
// Leases in a database the nodes share (the data plugin); or StaticClusterMembership(seeds), or chosen by configuration.
await Cluster.JoinAsync(node, await DatabaseClusterMembership.OpenAsync(options), "stock");

// This node can run products: the cluster starts one here when a message for it arrives and this node owns it.
Product.HostInCluster(node.Cluster, (n, name, sku) => Product.Spawn(n, name, store, sku));

let tea = Product.InCluster(node, "tea");      // a handle with no fixed node
await tea.Reserve(1);                          // goes to tea's owner now, which starts it if it isn't running
```

- **Members:** a node joins through a membership provider, `IClusterMembership`, chosen in code or by configuration
  (`Cluster:Provider`): `memory` (nodes in one process, the local one); `static` (seed nodes, `Cluster__Members`); or,
  with the data plugin, `sqlite`, `sqlserver` or `postgres` (`Cluster__Connection`, and `Cluster__Lease` in seconds,
  thirty by default): each node holds a lease, a row of `PiperMembers` in a database the nodes share, renewed every
  third of the lease and given up as it leaves, so no node names another, and one that crashes drops out as its lease
  runs out. Leases are timed by the database's clock, so nodes whose clocks disagree still agree on them. Nodes that
  already share a database for their events can find each other through it too.
  The membership needn't list every node: the nodes ping each other (once a second, over their transport), share whom they know,
  and take a node unheard for five seconds to be down (`ClusterOptions` sets both). `node.Cluster.Members` are the
  nodes up, as this node sees them; `Known` adds those down; `Changed` says when they change.
- **Owners:** rendezvous hashing over the members up, so every node that sees the same members picks the same owner,
  and a node joining or leaving moves only the actors it gains or loses. `OwnerOf("Product/tea")` says which;
  `Hosted("Product")` lists the keys running on this node.
- **Moving:** when the members change, each node stops the actors it no longer owns (each finishing its message, a
  persisted one saving its events). An ask that reaches a node that isn't the owner is a dead letter, which an ask
  through an `InCluster` handle retries on the owner, until its timeout. A tell is passed on instead (below). A
  persisted actor starting on its new owner replays its events, so **the nodes must share their event store** (a
  database) for it to carry on where it was.
  Stopping a node (`node.StopAsync()`) leaves the cluster first, handing its actors over; a node that crashes is found
  down, and its actors start elsewhere.
- **Not exact:** while nodes disagree on the members (a split network, or the moment one joins), two may each start an
  actor. A persisted actor's store refuses the second writer (`EventStreamConflictException`), and the plugin's code
  stops an actor that's refused, so the next message starts it again from what was saved: its events are never
  written twice. Reads are covered too. A node that another took to be down restarts its persisted actors once the
  two see each other again, so each replays what the other's copy saved meanwhile. Otherwise the copy still running
  from before the split would answer from what it had. Each ping says how many times its sender has taken the
  receiver to be down, which catches a network lost one way only. An actor that isn't persisted has no such guard.
- **Tells aren't lost as actors move.** One that reaches a node that isn't its actor's owner is passed on to the owner
  (never back where it came from, and at most three times, in a `piper-hops` header); one whose actor can't start yet
  (a node leaving, a singleton not yet let go of, a kind not yet hosted by a node joining) is held, and tried again
  as the members change and at each heartbeat, for up to `ClusterOptions.HoldTells` (30 seconds), then dropped and
  said so on the error output. The tells left in a moving actor's mailbox go on with it, rather than being dropped (a
  deliberate `StopAsync` still drops them). A node leaving waits for the others to answer that they know, so what
  they sent before has reached it and been passed on.
- **Delivery** is otherwise as for any remote actor: at most once (a tell to a node that crashes is lost), and a
  tell passed on or held can arrive after ones sent later.

**Singletons:** one actor of a kind in the whole cluster (a scheduler, a coordinator), which most needs for leader
election come down to:

```piper
Scheduler.HostSingleton(node.Cluster, (n, name) => Scheduler.Spawn(n, name, jobs));   // on every node
await Scheduler.Singleton(node).Enqueue(job);                                         // from any
```

- **Starting:** it starts on its owner without waiting for a message, moves as members change, and is started again
  (by the next heartbeat) if it stops or its node goes. Every node should host it, as any may own it. A kind is hosted
  either as a singleton or by key, not both.
- **Never two, while the nodes can reach each other:** a node asks each other member that's up to let go of the singleton
  before starting it, and waits for one still handling a message. An ask meanwhile is retried until its timeout.
- **Not exact:** nodes split from each other may each run one, as for any actor in a cluster, and so may a node that
  joins without reaching the one running it, until they find each other. A persisted one's store refuses the second
  writer; give anything else it does a guard of its own (a lease, an idempotency key).

[apps/stock](../apps/stock/README.md) runs a cluster as pods in Kubernetes (AKS). Products are actors in the cluster,
and every node's HTTP API reaches any product wherever it is; the products keep their events in PostgreSQL, which
the nodes share, so a pod stopped or lost has its products carry on, with their counts, on the others. The nodes find
each other through leases in that database too, so they're a plain Deployment, each known by its pod's IP, with no
list of nodes.

Still to come: membership through Kubernetes' API (for nodes with no shared database), and TLS between nodes, for
networks that aren't private.

### `messaging` (commands and events between services)

[Piper.Plugins.Messaging](../plugins/Piper.Plugins.Messaging/MessagingPlugin.cs) declares the messages services send
each other, and the consumers handling them, over Piper.Messaging's bus and whichever transport the app chooses by
configuration ([Providers](#providers-chosen-by-configuration)): the in-memory one locally, a broker's in the cloud.

```piper
// piper.json: { "plugins": ["messaging"] }
messages Orders {
    command PlaceOrder(orderId: OrderId, quantity: int) queue "orders";              // for one receiver
    event OrderPlaced(orderId: OrderId, total: decimal) topic "order-events" key orderId;   // for every subscriber
}

consumer Billing(db: BillingDb) {
    on OrderPlaced(e) {
        if await AlreadyBilled(db, e.orderId) { return Handled.Done; }      // handlers are idempotent
        match await Charge(e) {
            Ok(_) => Handled.Done,
            Err(Declined(reason)) => Handled.Reject(reason),                // dead-lettered: retrying won't help
            Err(Unavailable) => Handled.RetryLater(TimeSpan.FromSeconds(30)),
        }
    }
}

let bus = Bus(PiperProviders.Create<IMessageTransport>(settings));          // or a server's `provider`
let billing = await Billing(db).Start(bus);                                  // until disposed
await bus.Send(PlaceOrder(id, 2));
await bus.Publish(OrderPlaced(id, total));
```

- **Messages** are records, marked as a **command** (sent to its queue, where one consumer's instance handles it,
  once) or an **event** (published to its topic, where every consumer gets its own copy). A destination defaults to
  the message's name in kebab-case. An event's `key` names a field: those with the same key are handled in order.
- **A handler's result is the message's fate:** `Handled.Done`, `Handled.RetryLater(after)` (handled again after a
  while) or `Handled.Reject(reason)` (to the dead letters). A handler that throws is retried, waiting
  `BusOptions.Backoff` doubled each time, and dead-lettered after `BusOptions.Attempts` (5 by default). A handler may
  await.
- **A consumer** is a class: its parameters are what its handlers use, and `Start(bus)` subscribes to the queues of
  its commands and to its events' topics (a subscription named for the consumer), until the result is disposed.
- **In a server or host,** three clauses do it for the app's life, stopping with it:

  ```piper
  server Shop(settings: Settings) {
      bus from "Messaging";                               // the transport configured (memory if none), and a Bus,
                                                          // both registered (IMessageTransport, Bus) for handlers
      consume Billing(settings);                          // a consumer, with its arguments
      relay DatabaseOutbox.Store(() => ShopDb(settings.options));   // an outbox's messages, sent (below)
  }
  ```

  `consume` and `relay` need the `bus` before them. apps/tracker's server runs its outbox and webhook consumer so.
- **Checked as it compiles:** a message's fields are data that can cross to another service (records, enums,
  newtypes, immutable collections; not a `List`); a command has one handler in the program; a handler's message is
  declared; a key is a field; a command goes to a queue and an event to a topic. Each `messages` block's shape is
  recorded in `Name.shape.json`, so a change that breaks its consumers, or messages already waiting in a queue (a new
  field they don't send, a message moved to another queue), is an error, as an api's is.
- **The local transport:** Piper.Messaging's `MemoryTransport` (the `memory` provider, used when nothing is
  configured) keeps queues and topics in memory, each subscription handling one message at a time. For tests, it keeps
  what was `Sent` and its `DeadLetters`, and `await transport.Idle()` waits until every message has been handled.
- **In a simulation** (a [`simulate` test](language.md#simulated-tests)), the in-memory transport, a handler's
  `RetryLater` and the outbox's relay run on the simulation's clock and scheduling: an hour's retry passes at once,
  and a seed's run repeats.
- **A broker:** RabbitMQ, with the rabbitmq plugin (below). Others (Azure Service Bus, Amazon SQS, Google Pub/Sub) are
  to come, each a provider.
- **Not yet:** creating queues and topics from the declarations at startup (RabbitMQ's are made as they're first
  used), and sagas. See [future](future.md#a-messaging-plugin).

#### RabbitMQ

The rabbitmq plugin carries the bus over RabbitMQ, through its official client (RabbitMQ.Client, open source), which
it brings in. It adds no syntax: a program lists it beside messaging and chooses it by configuration, so the same
code runs on the in-memory transport in tests and on RabbitMQ when deployed:

```piper
// piper.json: { "plugins": ["messaging", "rabbitmq"] }
// appsettings.json, or the environment (Messaging__Provider=rabbitmq, Messaging__Connection=amqp://…):
//   "Messaging": { "Provider": "rabbitmq", "Connection": "amqp://user:password@rabbit:5672/", "Prefetch": "16" }
provider transport: IMessageTransport from "Messaging";        // in a server or host
singleton Bus = Bus(transport);

let bus = Bus(RabbitMqTransport("amqp://guest:guest@localhost:5672/"));   // or in code
```

| In code | In RabbitMQ |
|---|---|
| `command … queue "orders"` | a durable queue `orders`, sent to through the default exchange; a consumer's instances share it |
| `event … topic "order-events"` | a durable fanout exchange `order-events`, and a queue per consumer bound to it, `order-events.Billing` |
| `… key orderId` | the consumers' queues let one instance at a time take messages (single active consumer), one at a time |
| a `delay`, or `RetryLater(after)` | a queue whose messages all wait the same time, then dead-letter to where they're going (`piper.delay.orders.5000`) |
| `Reject(reason)`, or the last attempt failing | the consumer's dead letters, `order-events.Billing.dead`, the reason in the `piper-reason` header |

- **Delays** need no broker plugin: the waits are steps about a quarter apart (1, 1.25, 1.6, 2, 2.5, 3.2, 4, 5, 6.3
  and 8 times a power of ten milliseconds), each its own queue, so a message waits at least as long as asked and at
  most a quarter longer, and a long wait never holds up a short one behind it. A step's queue is deleted after an hour
  unused.
- **Durable:** messages are persistent and published with confirms, so a send has reached the broker when it returns;
  a delivery is acknowledged once its handler has finished (and its retry or dead letter is published). One
  interrupted is delivered again: at least once, as with the outbox.
- **Queues and exchanges** are declared as they're first used: a destination when it's sent to or subscribed to.
  The connection recovers by itself, consumers and all.
- **Tests:** apps/tracker runs on it with `Messaging__Provider=rabbitmq`, and the tests (`RabbitMqTests`) run against
  a RabbitMQ in a container (`rabbitmq:4-alpine`), or the broker `PIPER_RABBITMQ` names.

#### The outbox: a change and its messages, saved together

A service that saves a change and then publishes an event can't do both at once: if it stops between them, the change
is saved and the event lost (or, the other way round, an event goes out for a change that failed). With the data
plugin, a `database` can have an **outbox**, a table its messages are saved in, by the same `SaveChangesAsync` as the
change, and a **relay** sends them once they're saved:

```piper
database Shop {
    table Orders: Order key id;
    outbox;                                                    // a PiperOutbox table, and an `Outbox` property
}

shop.Orders.Add(order);
await bus.In(shop.Outbox).Publish(OrderPlaced(order.id, order.total));   // routed as bus.Publish would be
await bus.In(shop.Outbox).Send(Ship(order.id));
await shop.SaveChangesAsync();                                 // the order and both messages, or none of them

await using let relay = bus.Relay(DatabaseOutbox.Store(() => Shop(options)));   // sends them, in the background
// or, in a server or host: relay DatabaseOutbox.Store(() => Shop(options));
```

- **Saved together:** `bus.In(outbox)` adds each message to the database's unit of work, as a row of `PiperOutbox`,
  so it's in the change's transaction: a save that fails (a key already taken, a lost connection) takes its messages
  with it, and nothing is sent before the save.
- **The relay** (`bus.Relay(store, options)`) sends saved messages through the bus's transport, oldest first, and
  marks them sent, every `Poll` (half a second) while there's nothing to do, and at once while there is; `FlushAsync()`
  sends what's waiting now, and `OutboxOptions() { Background: false }` makes a relay send only then, as a test may
  want. `DatabaseOutbox.WaitingAsync(db)` is the backlog, for a health check.
- **Several relays** (one in each of a service's pods) can share a table: each claims a batch for a while (`Lease`,
  thirty seconds) before sending it, timed by the database's clock, so a message is sent by one of them.
- **At least once:** a relay that stops after sending a batch but before marking it leaves its claim to run out, and
  the batch is sent again. A message keeps its id, and handlers should be idempotent (`AlreadyBilled`, above), as
  they must be for any broker that redelivers.
- **Without a database:** Piper.Runtime's `MemoryOutbox` is both an outbox and a store, for tests (`Waiting` shows
  what's not sent). Sent messages are deleted from `PiperOutbox` after a day (`DatabaseOutbox.Store(open, keepSent)`).

### `workflows` (durable workflows)

[Piper.Plugins.Workflows](../plugins/Piper.Plugins.Workflows/WorkflowsPlugin.cs) runs processes that take minutes or
weeks (an order paid, packed, shipped, refunded if it isn't), surviving restarts by replaying their history of steps, as
Temporal and Azure Durable Functions do. Those leave it to discipline that a workflow's code takes the same path each
time it's replayed; Piper checks it as it compiles.

```piper
// piper.json: { "plugins": ["workflows"] }
workflow Fulfil(shop: Shop) {                        // what its activities use, as a consumer's parameters
    start (order: Order) => Receipt {                // its input (saved with it) and its result
        activity payment = shop.Charge(order);       // run once; its result recorded, and replayed
        timer TimeSpan.FromDays(2);                  // a durable timer: survives restarts
        activity shipped = shop.Shipped(order.id);
        if !shipped {
            activity shop.Refund(payment);           // no result: recorded as done
        }
        Receipt(order.id, payment, shipped)
    }
}

let engine = WorkflowEngine(store);                  // an IEventStore: the one persisted actors use
Fulfil(shop).Register(engine);
await engine.ResumeAsync();                          // as the program starts: those a restart interrupted
await Fulfil.Start(engine, order.id, order);         // once per id: starting it again does nothing
let receipt = await Fulfil.Outcome(engine, order.id);
```

In a server or host, one clause does the engine's part for the app's life:

```piper
server Shop(shop: Shop) {
    provider store: IEventStore from "Events";
    workflows Fulfil(shop), Returns(shop) from store;   // an engine (registered, for handlers to start them),
}                                                       // resuming the unfinished as it starts, stopping them as it stops

post "/orders" async (order: Order, engine: WorkflowEngine) => await Fulfil.Start(engine, order.id, order);
```

**Sagas:** a workflow can wait for a signal from outside (a payment arriving, an approval), for as long as it takes or
up to a deadline, and compensate if it doesn't come:

```piper
workflow Checkout(stock: Stock, shop: Shop) {
    start (order: Order) => string {
        activity stock.Reserve(order.id);
        match await flow.Signal<Payment>("paid", TimeSpan.FromDays(1)) {     // Some(payment), or None after a day
            Some(payment) => { activity shop.Ship(order.id); "shipped" },
            None => { activity stock.Release(order.id); "cancelled" },      // compensating
        }
    }
}

consumer Payments(engine: WorkflowEngine) {                                 // a message passed on to the workflow
    on PaymentReceived(paid) {
        await Checkout.Signal(engine, paid.orderId, "paid", Payment(paid.amount));
        Handled.Done
    }
}
```

- **Signals** go to the instance's inbox (its own stream, `Workflow/Checkout/o-1/signals`), not its history, so
  senders never contend with its runner, and one sent before the workflow waits, or while it isn't running anywhere,
  is kept until it's taken. Which one it took is recorded, so a replay takes the same. `flow.Signal<T>(name)` waits
  for as long as it takes; with a time, the deadline is recorded (a restart waits only what's left) and it gives an
  Option. A signal sent through the engine the instance runs on wakes it at once; through another, within a second.

- **What it becomes:** a record of its input (`FulfilStart(order)`), and a class `Fulfil(shop: Shop)` whose `Run` is
  the `start` block, `Register(engine)` (the engine runs it with these dependencies), and `Start(engine, id, …)` and
  `Outcome(engine, id)`. Inside the block, `flow` is its context (Piper.Workflows' `WorkflowContext`).
- **`activity`** runs a call as a step: `activity x = call;` keeps its result, `activity call;` doesn't need one. It's
  named after what it calls (`shop.Charge`), and checked to be the same step when it's replayed. Async or not, with
  or without a result.
- **`timer`** waits durably: its due time is recorded, so a restart meanwhile waits only what's left.
- **Checked to replay the same (PIP0513, an error):** a workflow decides only by its input and its steps' results. In
  its `start` block, and anything it calls, these are errors, each saying what to use instead: reading the clock
  (`await flow.Now()` records it), `Task.Delay` and `Thread.Sleep` (`timer`), random numbers
  (`await flow.Record("roll", () => Random.Shared.Next(6))`), new GUIDs (`await flow.NewGuid()`; a newtype's `New()` too),
  [feature flags](#feature-flags) (`await flow.IsOn(flags, "new-checkout", key)`), background work, threads, timers and blocking, the environment, and I/O (files, the network, EF Core: in an activity). A function the
  block calls is followed, and the error says the way there (`reached through Stamp`). What's in an `activity` isn't
  checked, as it runs once and is recorded. The check works for any function marked
  `[Piper.Runtime.PiperDeterministic]`, skipping what's passed to a `[PiperEffects]` parameter.
- **History:** each instance's steps are the events of its stream in the store (`Workflow/Fulfil/order-42`). Running an
  instance runs its code from the start: a step already in the history gives its recorded result at once, and a new
  one runs and is added. So after a restart it replays to where it was and carries on, and a timer that came due
  meanwhile fires at once. `engine.StepsAsync` shows the history; `StatusAsync` says where it is.
- **Changes checked as it compiles:** a workflow's shape (its input's fields, its result, and its steps in the order
  they're written: `1: activity shop.Charge`, `2: timer`, `3: signal paid`) is recorded in `Name.shape.json` beside
  it, to check in, as an api's is. A change instances already running couldn't replay is an error: a step inserted,
  removed or moved before others ("step 1: activity shop.Charge is gone or has moved, but instances already running
  recorded it there"), a new input they weren't started with, another result. A step added after the others, or an
  optional input, is fine. `--accept-breaking` records a deliberate one, for when no instances are running.
- **Versions:** a change running instances couldn't replay is a new version, with the old code kept for them:
  `workflow Fulfil version 2 { … }` is the new code, and `workflow FulfilV1 as Fulfil version 1 { … }` the old (`as`
  names the workflow it's a version of), both registered. Each instance records the version it started on, new ones
  start on the latest registered, and each replays on its own; one whose version isn't registered is left waiting
  (another process may have it), not failed. Each version has its own shape (`Fulfil.shape.json` for 1,
  `Fulfil.v2.shape.json` for 2), so the old code kept unchanged still matches. Drop the old version once none of its
  instances are left.
  [apps/orders](../apps/orders/README.md) is a service on workflows: an order's fulfilment, waiting for its payment.
- **Changed code:** a replay asking for another step than the history has (the code changed while an instance was
  running) fails the instance, saying which step, what it asked for and what the history has.
- **Activities** run at least once: one interrupted after running but before its result was saved runs again, so
  they should be idempotent. One that throws is retried (`ActivityOptions`: 3 attempts, backoff from a second,
  doubling); after its last attempt the failure is recorded, and thrown in the workflow as an `ActivityFailedException`,
  then and on every replay, which it can catch to compensate (refund, apologise). One giving a `Result` is retried on
  a [transient](language.md#transient-errors) `Err` too (`[Transient] Busy`), and any other `Err` is its result at
  once; if its last attempt gives a transient one, that's its result, recorded like any value, for the workflow to
  handle.
- **One runner:** starting is idempotent, and an instance is run by one engine at a time: another writing its history
  meanwhile (two processes resuming it) is refused by the store's optimistic concurrency, and stops. `ResumeAsync`
  finds unfinished instances in an index stream (`Workflows`).
- **Simulated:** time comes from the runtime, so in a [simulated test](language.md#simulated-tests) a two-day timer
  passes at once, and an engine can be stopped and another started at any moment the run chooses: the tests restart a
  workflow twice at random times over thirty seeds, and it always ends the same, each activity recorded once.
- **The engine from code:** `engine.Register<TIn, TOut>("Name", async (flow, input) => …)`, with `flow.Activity(name, …)`
  and `flow.Delay(…)`, is what the declaration writes, for a workflow made at run time.

### `statemachine` (state machines)

[Piper.Plugins.StateMachines](../plugins/Piper.Plugins.StateMachines/StateMachinePlugin.cs) adds `statemachine`
declarations, for an object that moves between named states as events happen to it.
[samples/state-machines](../samples/state-machines/main.piper) runs it:

```piper
statemachine Order(id: string, total: decimal) {
    mut paid = 0m;                       // the machine's data: private fields…
    public mut tracking = "";            // …or public ones

    initial state Pending {              // where a machine starts: one state is marked initial
        on Pay(amount: decimal) => Paid if paid + amount >= total { paid += amount; }
        on Pay(amount: decimal) => Pending { paid += amount; }
        on Cancel(reason: string) => Cancelled;
    }
    state Paid {
        enter { PrintLine($"{id} is paid"); }
        on Ship(code: string) => Shipped { tracking = code; }
    }
    state Shipped;                       // no transitions: a final state
    state Cancelled;
}

let order = Order("order-42", 30m);
order.Pay(10m);                          // still Pending
order.Pay(20m);                          // Paid
PrintLine($"{order.State}: {string.Join(", ", order.Events)}");   // Paid: Ship
```

A machine starts in the state marked `initial`, wherever it's written. Every machine marks one, and only one: without
it, which state a machine starts in would depend on the order the states are written in, which nothing else does.

A transition is `on Event(parameters) => Target`, with an optional `if` guard and an optional block, its action. The
guard comes after the target, as a `match` arm's does.

A machine can also have functions, for what its transitions share. They're methods of its class, as a class's are:
public unless `private`, and able to read and change the machine's data:

```piper
statemachine LotLife(ends: DateTime) {
    public mut leader: string? = None;
    public mut bids = 0;

    private fn Take(bidder: string) {    // what every transition taking a bid does
        leader = Some(bidder);
        bids += 1;
    }

    initial state Open {
        on Bid(bidder: string, at: DateTime) => Closing if ends - at < TimeSpan.FromMinutes(1) { Take(bidder); }
        on Bid(bidder: string, at: DateTime) => Open { Take(bidder); }
    }
    state Closing { … }
}
```

The plugin generates:

- **`OrderState`:** an enum of the states.
- **`OrderEvent`:** an enum of the events, with a variant for each and its parameters as fields. Events are data,
  which can be stored, sent to an actor or another process, and replayed with `order.Fire(event)`.
- **`Order`:** a class, whose constructor takes the machine's parameters. It has:
  - the machine's `let`s and `mut`s as fields
  - `State`
  - `IsFinal` (its state has no transitions)
  - `Events`: the events the current state has transitions for, whether or not their guards hold
  - a method for each event (`Pay`), and `CanPay`, which says whether `Pay` would be taken now
  - `Fire(event)`, handling an event given as data, and `CanFire(event)`, which says whether it would be taken now
  - `Order.Resume(state, …)`: a machine made in a state it reached earlier, such as one saved in a database, without
    running that state's `enter` block
  - `Order.New(…)` and `order.Now`, for its typestate (below)
- **`OrderPending`, `OrderPaid`, …:** a class for each state, its typestate (below).

**Typestate.** Each state is also a type, with only that state's events as methods, so calling an event the machine
can't take where it is would be a compile error, not an exception:

```piper
let pending = Order.New("order-42", 30m);   // an OrderPending
let paid = match pending.Pay(30m) {          // a guard decides, so Pay says which state it ended in
    OrderPaidOrPending.Paid(paid) => paid,
    OrderPaidOrPending.Pending(_) => return,
};
let shipped = paid.Ship("TRK-1");            // an OrderShipped
pending.Ship("TRK-1");                       // error: OrderPending has no Ship
```

- **What an event returns:**
  - The state it ends in, when its transitions from that state all go to one: `Ship` returns `OrderShipped`.
  - Otherwise, an enum of the states it can end in, which `match` must handle: `OrderPaidOrPending`. The names are
    in alphabetical order, so reordering states renames nothing. The same states make the same enum, from any event.
  - When every transition for the event is guarded, it may be refused. The machine then stays where it is, and its
    state is one of the outcomes: a typed view never throws for a refused event.
- **Each view has:**
  - its events, and `CanX` for those with a guard;
  - `Machine`, the `Order` itself, for its data and everything else.
- **`Order.New(…)`** takes the machine's parameters and gives its initial state's view.
- **`order.Now`** gives a machine whose state isn't known (one in an actor, or resumed) as an enum of every state:
  `match order.Now { OrderNow.Paid(paid) => paid.Ship(code), _ => … }`.
- **A view that's out of date:** after `let paid = pending.Pay(30m)`, `pending` still wraps the machine, which has
  moved on.
  - Calling another event on it is a warning, followed by flow: one on another branch, after a `return`, or on a
    `mut` view given the event's result (`state = state.Pay(10m)`) isn't reported. A view passed to a function, kept
    in a field or used in a lambda isn't followed.
  - At run time, each method of a view first checks that the machine is still in its state, and otherwise throws
    `This OrderPending is out of date: the Order is Paid now`.

The untyped `Order` stays as it was, and both can be used on the same machine.

How it behaves:

- **Choosing a transition:** an event takes the current state's first transition for it whose guard holds, tried top
  to bottom as a `match`'s arms are. If there's none, it throws an `InvalidOperationException` (`Order can't Ship
  while Pending`).
- **Order:** the old state's `exit` block runs, then the transition's action, then the machine moves, then the new
  state's `enter` block runs. `exit` and `enter` run only when the state changes, so a transition back to its own state
  (`on Pay(…) => Pending`) runs only its action.
- **Synchronous:** actions, guards, and `enter` and `exit` blocks can't `await`.
- **Not thread-safe:** like any class, a machine isn't safe to use from several threads at once. To share one, keep it
  in an actor.
- **Syntax checks:**
  - a target that isn't a state, or a duplicate state
  - an event whose transitions take different parameters
  - a transition that's never taken, because an earlier one for the same event in that state has no guard
  - an event named after a generated member (`Fire`, `CanFire`, `Resume`, `State`, `IsFinal`, `Events`, `New`, `Now`,
    `Machine`, or `CanX` when there's an `X`)
  - a state called `State`, `Event` or `Now`, whose view would clash with a generated type (`OrderState`)
  - untyped parameters, a second `enter` or `exit` in a state, and a machine with no states
- **Analysis:** warnings for a state that no chain of transitions reaches from the initial one, and for an event
  called on a typed view that's out of date.

### Packages and frameworks for plugins

`services` and `endpoints` compile to calls into ASP.NET Core and its DI. A program gets those by listing
`"frameworks": ["Microsoft.AspNetCore.App"]` in its `piper.json` (see the [web sample](../samples/web/main.piper)).
A plugin whose code needs them says so itself, so a program using the plugin gets them without listing them:

```csharp
public IReadOnlyList<string> Frameworks => ["Microsoft.AspNetCore.App"];
public IReadOnlyDictionary<string, string> Packages => new Dictionary<string, string> { ["Humanizer.Core"] = "2.14.1" };
```

A version in the program's own `piper.json` wins over a plugin's.

A package's **native libraries** (SQLite's `e_sqlite3`, say) come with it too: those for the platform piper runs on
are loaded for `piper run` and `piper test`, and copied next to the program by `piper build`.

## Not yet

- **Keywords in expressions:** constructs that start mid-expression (`let x = select … from …`). Only statement and
  declaration positions exist.
- **Highlighting:** the TextMate grammar can't know plugin keywords. The language server's semantic highlighting could
  mark them.
- **More for actors:**
  - supervision policies (restart with fresh state after a fault)
  - bounded mailboxes (senders wait when one is full)
  - clustering (actors placed across nodes and moved when one fails), on Piper.Actors.Remote's own runtime
