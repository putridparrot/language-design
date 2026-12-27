# Future requirements

Work planned for later releases. Piper is at 0.x, so an item may change the language where that's better, with the
change listed in the CHANGELOG; additions are still preferred.

## Next

Nothing chosen yet. The items below that aren't struck through are what's left.

## Builds

### ~~Remove code only tests use~~

Done (see [Tests](language.md#tests)): an executable keeps what `Main` reaches, a library what its public
declarations reach, and C# written out what anything not private reaches; every app and sample builds and runs as
before. Still to come: the "Later" below. The requirement as written:

A normal build leaves out `test` blocks, but compiles everything they call. Functions, records, enums, traits and
methods used only by tests still end up in the binary.

**Requirement:** a normal build (`piper build`, `piper run`, Piper.Build) leaves out every declaration reachable only
from tests. The binary should hold the bare minimum the program needs.

- **Roots:** what the program can reach without tests: `Main`, every public declaration when building a library (C# and
  other assemblies may call it), and whatever .NET reaches by reflection or attributes (see below).
- **Reachability:** follow calls, constructions, types named in signatures and fields, trait implementations
  (a trait method is reachable if the trait is and the type is), operators, extend blocks, and functions used as values.
- **Scope:** private and test-only declarations in an executable can go. In a library, only declarations private to a
  file and unreachable from its public ones can, since anything public may be called from outside.
- **Unsafe cases:** code .NET finds by reflection (serializers reading properties, `[ModuleInitializer]`, attribute-driven
  frameworks) must stay. Removing whole declarations, not record fields or properties, avoids most of this.
- **Checking:** `piper build --exe` on a program with test-only helpers produces an assembly without them. The output of
  every sample and golden program is unchanged, and the binary is smaller or the same.
- **Later:** extend the same analysis to remove anything unreachable, test-only or not, behind an option, since a
  library's public API must stay intact.

### ~~References in a Piper.Build project~~

Done: the targets write the project's resolved references (`@(ReferencePath)`, frameworks by name) to
`obj/…/piper.references`, which `piper build --references` reads, and the Piper code is compiled again when they change.
A `fn Main` in a Piper.Build project that's an executable is its entry point too (it once gave C# two, `MainModule.Main`
and `PiperEntryPoint.Main`).

`piper.json`'s `"packages"`, `"frameworks"` and `"references"` work for a program folder. In a project using Piper.Build,
the `.piper` files are still only checked against .NET's own assemblies, not the project's `PackageReference`s. The
build should pass the project's resolved references (`@(ReferencePath)`) to the compiler, so Piper code there can use
them too.

## Language

- ~~**`const` declarations**~~, done (see [Constants](language.md#constants)), usable in patterns, attribute arguments
  and default values. ~~Constant arithmetic on durations, .NET enum constants in patterns and constants in extend
  blocks~~ are done too. ~~Constants in traits~~, done: `const Symbol: string;`, each implementing type giving its own
  value (or the trait's default), read through a bound as `T.Symbol`. Still to come: a duration as an attribute
  argument (attributes can't hold a TimeSpan).
- ~~**`using` on an Option**~~ (found writing the actor tracing test), done: `using let span = source.StartActivity("x");` (an `Activity?`) disposes it if there is one, as C#'s `using` skips a null.
- ~~**Spans:**~~ done: `Span<T>` and `ReadOnlySpan<T>` (and ref structs generally), so APIs such as `AsSpan` and span overloads can be called. They can't be captured by lambdas or live across `await`, as in C#.
  Designed below: [spans](#spans-a-design).
- ~~**Namespace-qualified variants in patterns**~~, done: `Library.Loans.LoanError.UnknownBook(code)`, and records
  (`Geometry.Point(x, y)`) and constants (`Shop.Limits.Max`) the same way.
- ~~**Explicit attribute targets** (`[return: …]`), and `[Obsolete]` warnings for using an obsolete enum variant.~~,
  done: `method:`, `return:`, `type:`, `property:`, `field:` and `param:` where the declaration has them. Uses of an
  obsolete variant were already reported; the enum's generated `Name`, `Values` and `Parse` no longer are.
- **More contracts:** ~~`requires` on trait methods (implementations must not demand more than the trait does)~~,
  done (see [Preconditions and invariants](language.md#preconditions-and-invariants)): every implementation checks
  the trait's, and one of its own is PIP0415. ~~Invariants on enum variants~~, done: `Circle(radius: double) requires radius > 0.0`.
  Postconditions (`ensures result >= 0`, with Eiffel's `old(expression)`) were built and then taken out: no app or
  sample used them, and as runtime checks at every return they cost a keyword and many rules for what a test does.
  Revisit only if property tests want them as a ready-made oracle (for all inputs meeting `requires`, check `ensures`).
- ~~**Obsolete warnings for setting obsolete .NET properties and subscribing to obsolete events**~~, done: and a
  getter or setter obsolete on its own is reported where it's used. ~~Attributes on Piper's own events~~, done: on
  the event, or `[field: …]` on its delegate field, so they can be obsolete too.
- ~~**.NET's `T?` through a Piper type parameter**~~ (found by apps/tracker-desktop), done: in `fn Read<T>(…) => T? =
  JsonSerializer.Deserialize<T>(…)` the result is a `T?`, with null as None, for results, properties, `out` parameters
  and tasks, and a `T?` passes to .NET the other way.
- ~~**`AssertEqual(Ok(age), ParseAge(text))`**~~ (found by samples/testing.piper), done: an argument with no type of
  its own (`None`, `Ok(…)`, `[]`) takes it from a generic call's other arguments, wherever it comes.
- ~~**Async event handlers**~~ (found by apps/tracker-desktop), done: `button.Click += async (_, e) => { await Save(); }`
  is C#'s `async void`, allowed as an event's handler only (for Piper's events and .NET's); elsewhere an async lambda
  returning nothing is still an error. What it throws surfaces on the event's synchronization context, as in C#.
  Still to consider: reporting a handler's failure through a hook, as `[Command]`'s `OnCommandFailed` does.
- **Found by apps/auction:**
  - ~~**Helper methods in a `statemachine`** (and an `actor`)~~, done: a machine can declare `fn`s, its class's methods.
    And in an `actor`, as local functions where its loop starts, beside its state.
  - ~~**A list literal's `None`s typed by a later `Some`**~~, done: elements with no type of their own take the others'.
  - ~~**`[NotNullIfNotNull]` results**~~, done: given a plain value, the result is one.
- **Newtypes, later:** ~~a newtype with type parameters, for phantom-typed ids~~ (`newtype Id<T> = Guid;`, so an
  `Id<Issue>` isn't an `Id<Project>`), done; and ~~newtypes as JSON dictionary keys~~ (`Dictionary<IssueId, …>`
  written as an object, through the converter's property-name methods), done.
- **Interpolation that escapes for where it's going.** Markup escapes its holes by type, so cross-site scripting can't
  be written by accident; the same for the other places text goes would do that for injection generally.
  ~~`sql$"…"`~~, ~~`url$"…"`~~ and ~~`shell$"…"`~~ are done: `sql$`'s holes are parameters, `url$`'s are encoded for
  their part of the URL, `shell$`'s are each one argument of a program run without a shell, a plain `$"…"` is one of
  these where it's wanted, and a library adds a kind with `[InterpolationKind]` (see
  [SQL strings](language.md#sql-strings), [URL strings](language.md#url-strings) and
  [shell strings](language.md#shell-strings)). ~~Enums in holes~~ (a Piper enum without fields, as its text) and
  ~~an unclosed quote in a `shell$` literal reported by the compiler~~ (PIP0414) are done, as are ~~an Option or list
  of an enum, and a .NET enum in a `sql$` hole~~ (as its number), and ~~a newtype inside an Option or list in a
  `sql$` hole~~ (as its value), and ~~kinds declared in Piper~~ (a builder whose one `Hole` takes a type, trait or
  bounded type parameter), and ~~`Url` overloads for the web plugin's `htmx.Redirect`, `PushUrl` and
  `ReplaceUrl`~~ (beside the string ones, with PIP0406 quiet when no hole can do harm).
- **Typestate from `statemachine`.** A machine's state as part of its type: `OrderPending`, `OrderPaid`, where
  `Ship()` on a pending order is a compile error rather than a refused transition at run time, and each transition
  returns the machine in its next state. Designed below: [typestate](#typestate-from-state-machines-a-design).
- **Error sets inferred** (as Zig's): `fn Place(…) => Result<Order, _>` gets as its error exactly what it can fail
  with, so a `match` on it handles exactly those, and a new failure deep down shows at every caller that doesn't.
  Designed below: [error sets](#error-sets-a-design); all three steps are built.
- ~~**Transient errors, which retries understand**~~, done (see [Transient errors](language.md#transient-errors)):
  `[Transient]` on a variant, an enum or a record; `[Retry]` on a function returning a `Result` tries again on a
  transient `Err` and gives the rest back at once, `[CircuitBreaker]` counts only transient `Err`s as failures, a
  workflow's activity is retried on one, and a `[Retry]` whose errors can never be transient is a warning. Still to
  come: asks to remote actors (once those take policies, item 4 of [Cloud and distributed](#cloud-and-distributed));
  and a function returning a type alias for a `Result`, which the decorators, reading syntax, don't see as one.
  ~~With inferred error sets (above), a transient failure deep down staying one in every caller's error~~, done.
- **`requires` proven where it can be.** Constant checking already reports a `requires` that constant arguments
  break. Following the code's flow, the compiler could also know that after `if amount > 0m`, `Money(amount)` can't
  fail, and warn where a `requires` must fail on some path. A light refinement type, with
  nothing new to write: newtypes and their `requires` are the refinements. Designed below:
  [`requires` proven](#requires-proven-where-it-can-be-a-design); built, with hover showing what's known.
- ~~**Nested updates in a spread:** `{ ...order, address.city: "Leeds" }`~~, done: through records to any depth,
  updates along one path sharing a copy, ~~and `{ ...board, cells[i].worker: "a" }` for a collection's item~~,
  done: through an immutable collection's `SetItem` (apps/grid's board uses it). A `List` or an array, changed in
  place, can't be (PIP0420).
- ~~**String-literal enums:**~~ done, as `enum Swap { InnerHtml = "innerHTML", OuterHtml = "outerHTML", None = "none" }`:
  named variants with a text each, so they can be matched by name. Still to come: the markup completion's values
  could come from them.
- ~~**What can cross between threads**~~ (Swift's `Sendable`), done (see [shared state](language.md#threads-and-locks)
  and [the design](#what-can-cross-between-threads-a-design)): one model, inferred with nothing to write, answers
  actors' messages and state, messaging, singletons, static fields, workflows and the data-race check; a class guards
  its state with a `lock`, or vouches for it with `[Shareable]`. Still to come: `[Shareable]` on a trait, for a
  library's (open question 3), and a `Shareable` bound for generic code that starts threads (open question 2).
- ~~**Duration literals**~~, done (see [Durations](language.md#durations)): `30s`, `500ms`, `1.5s`, `5min`, `2h`,
  `1day`, as `TimeSpan`s, exact to the tick, in expressions and patterns (exhaustiveness checked, as for integers), and
  taken by `[Timeout]`, `[Retry]` and `[CircuitBreaker]`. Days are `day`/`days`, as `1d` is already C#'s double. Still
  to come: durations in the plugins' clauses that read `shutdown 30 seconds` today (a server's, an actor's).
- ~~**Regex literals, checked, with typed captures:** `re"(?<year>\d{4})-(?<month>\d\d)"`~~, done: a checked `Regex`
  made once, and as a whole pattern (`is`, a match arm, `let … else`) its named groups bind strings. Still to come:
  captures of other types (`(year: int)`, parsed as an `is` test would), and regex patterns inside other patterns.
- ~~**A disposable never disposed is a warning**~~, done (PIP0413): a construction dropped, or kept in a `let` that's
  only read from. Still to come: following values from factory methods (`File.OpenRead`), whose ownership would need
  marking, and fields of a class that owns disposables but isn't disposable itself.
- ~~**Patch types for `PATCH` endpoints**~~, done (see [Patch types](language.md#patch-types-patcht)): `Patch<Issue>`
  has each of a record's fields optional (one that's already optional a `T??`: left alone, or cleared), and
  `patch.ApplyTo(issue)` gives the changed record, checking its `requires` again, or why not. JSON reads only the fields
  sent, and the OpenAPI schema requires none. Still to come: patching a record from a referenced library, and nested
  patches (a field that's itself a record, patched rather than replaced).

### Ideas from other languages

Weighed against what the apps needed (see each); in rough order of value for the cost.

- ~~**Property-based tests**~~ (QuickCheck, Hypothesis, FsCheck), done: `test "name" for (a: int in 1..500, …) { … }`
  runs the body over generated values and shrinks a failure to the smallest that fails, with a seed to repeat it
  (see [Property tests](language.md#property-tests)). apps/grid's "any order gives the same figures" and "every
  scenario is counted once" now check any order and any count, and apps/auction checks that bids never fall. Writing
  generators in Piper is done too (`PiperGen`'s `Select`, `Where`, `SelectMany`, `OneOf`, `ListOf` and `Shuffled`;
  the grid's order test uses `Shuffled`), as are ~~a per-test number of cases~~ (`runs 1000`) and ~~`PiperGen` without
  `using Piper.Runtime;`~~, and ~~keeping the failures found~~ (as Hypothesis's database does): each failure's shrunk
  choices, and a simulated test's seed, saved in a committed `piper.failures.json` and tried before new cases (see
  [saved property-test failures](#saved-property-test-failures-a-design)).
- **Structured concurrency** (Swift's `async let` and task groups, Kotlin's coroutine scopes): tasks started in a scope
  are awaited or cancelled when it ends, and their exceptions aren't lost. Designed below:
  [structured concurrency](#structured-concurrency-a-design).
- ~~**Doc tests** (Rust, Elixir, Python)~~, done: fenced examples in `///` comments are tests, with `// => value`
  for an expected result. Still to come: showing them, with their output, in generated docs (below).
- ~~**Stepped ranges**~~ (Kotlin's `step` and `downTo`, Swift's `stride`, Rust's `step_by`, Python's
  `range(a, b, k)`), done (see [Ranges](language.md#collections)): `for i in 0..<n by 2`, and `for i in 10..0 by -1`.
  The design and what was decided: [stepped ranges](#stepped-ranges-a-design). Still to come: steps in slices, and
  dates and times stepped by a duration.
- **Units of measure** (F#), on hold: `decimal<GBP>`, `int<shares>`, checked at compile time and erased in the C#, so
  `value + holding.shares` is an error. Valuable for money and quantities (apps/grid multiplies shares, prices and
  volatilities), but unit arithmetic in the type checker is a large piece of work.
- **Weighed and not taken:**
  - **A checked `pure` keyword:** its strongest case, safety for actors and the parallel plugin, is about what crosses
    a boundary, which a `Sendable`-style check (as Swift's) addresses directly: the actor plugins already warn about
    mutable message fields, and lambdas given to the parallel plugin could be checked for captured `mut` variables.
    Purity itself would have caught nothing in the apps so far (the grid's determinism is held by a test), D's checked
    `pure` sees little use, and checking .NET calls needs a hand-kept list of pure members.
  - **Macros or compile-time evaluation** (Zig, Rust): plugins already do this job.
  - **Higher-kinded types, effect systems:** a large cost to learn, for little in the programs Piper is for.
  - **Active patterns** (F#): `match` with property and list patterns, and helper functions, covered what the apps
    needed.

### Stepped ranges: a design

**Status:** done as proposed (option 1, `by`), with the open questions settled: the word is `by`; a range written
backwards without `by` stays empty, with a warning when both ends are constants (PIP0419); and a step can be any
integer expression, checked for zero before the loop (PIP0418 when it's a constant). The loop with a step calls
`PiperRange.Starts` and `PiperRange.Next` in the runtime, which do the sums without overflowing. The rest of this
section is the design as it was discussed.

**Before.** `for i in a..b` (end included) and `for i in a..<b` (end excluded) count up by one, over `int`, `long`
or `char`. Each compiles to a C# `for` loop, with the start and end evaluated once: `for (int i = a; i <= end; i++)`.
To count by two, or to count down, there's only a `while` loop:

```piper
mut i = 0;
while i < n {
    …
    i += 2;          // and a `continue` above this line skips it, as in C#
}
```

The alternatives are counting steps and working out the value (`for k in 0..<(n + 1) / 2 { let i = k * 2; … }`), or
`Enumerable.Range(…).Select(…)`. Three more things turned up while looking at this:

- ~~**A range ending at the type's largest value never stops.**~~ Fixed: `for i in (int.MaxValue - 1)..int.MaxValue`
  wrapped around, because `i <= int.MaxValue` is always true; now an inclusive range whose end isn't a constant short
  of the largest value stops at its end rather than counting past it. A step would need the same care
  (`0..int.MaxValue by 2`).
- **A range written backwards is silently empty.** `for i in 5..1` runs no times, with no warning, which is what C#'s
  `for` does but rarely what was meant.
- ~~**Char ranges work in patterns, not in `for`.**~~ Fixed: `for c in 'a'..'e'` was PIP0202, and now counts
  characters.

**How other languages write it.**

| Language | Up by 2 | Down by 1 |
|---|---|---|
| C# | `for (var i = 0; i < n; i += 2)` | `for (var i = 10; i >= 0; i--)` |
| Kotlin | `for (i in 0 until n step 2)` | `for (i in 10 downTo 0)` |
| Swift | `for i in stride(from: 0, to: n, by: 2)` | `for i in stride(from: 10, through: 0, by: -1)` |
| Rust | `for i in (0..n).step_by(2)` | `for i in (0..=10).rev()` |
| F# | `for i in 0 .. 2 .. n - 1` | `for i in 10 .. -1 .. 0` |
| Python | `for i in range(0, n, 2)` | `for i in range(10, -1, -1)` |

**Options.**

1. **A `by` clause:** `for i in 0..<n by 2`, `for i in 10..0 by -1`. Proposed. It reads as it runs, keeps Piper's
   one shape of `for`, and compiles to the C# loop a C# programmer would write. `by` would be a keyword only there,
   as `prop`, `get` and `set` are only in a type.
2. **A C#-style three-part `for`:** `for (mut i = 0; i < n; i += 2)`. The most familiar to C# programmers, and Piper
   usually follows C# where it can. But it would be a second `for` beside `for … in`, and it brings back what a range
   rules out: an end tested on every pass, and a counter changeable in the body. Where C# and Piper's own
   consistency clash, consistency has won before (declarations).
3. **A library function:** `for i in Stride(0, n, 2)`. Needs no new syntax, but is an iterator rather than a plain
   loop, and it isn't clear from the call whether `n` is included (Swift needs both `to:` and `through:`).
   Rust-style `(0..<n).StepBy(2)` would need ranges to be values, which they aren't outside `for`, slices and patterns.
4. **F#'s step in the middle (`0..2..10`):** short, but `0..2..10` is easily misread as two ranges. Not proposed.

**What `by` would mean.**

- **Direction from the step's sign.** A negative step counts down, and the end test turns around: `10..0 by -1` is
  10 down to 0, and `10..<0 by -1` stops at 1. No `downTo` keyword. Without `by` the step is 1, as now.
- **The end isn't passed.** `0..10 by 3` is 0, 3, 6, 9: `..` includes the end only if a step lands on it.
- **A zero step** that's a constant is an error. One worked out at run time throws `ArgumentOutOfRangeException`
  before the loop, rather than looping forever.
- **Evaluated once:** start, end and step, in that order, before the first pass, as start and end are now.
- **No wrapping:** the loop stops rather than wrapping past the type's limits (`0..int.MaxValue by 2`), as a range
  ending at `int.MaxValue` now does. In C#, that means checking that there's room before the next step: something
  like `more = end - i >= step` before `i += step`.
- **Types:** `int`, `long` and `char`, as ranges count now. Not `double`: `0.0..1.0 by 0.1` adds up
  rounding errors, so Kotlin leaves floating-point steps out while Swift allows them. Later, perhaps dates and times
  stepped by a [duration](language.md#durations): `for t in start..<end by 15min`.
- **Only in `for`,** at first. A step in a slice (`xs[0..<n by 2]`) and ranges as values (`let evens = 0..<n by 2`)
  are separate questions.

**Alongside it:**
- A warning for a backwards range without `by`, when both ends are constants (`for i in 5..1`): probably a mistake.
  When the ends are worked out at run time, staying silently empty is still right (`0..<items.Count` with no items).

**Open questions.**
1. Is `by` the word? `step` (Kotlin) is the other candidate; `by` reads as English and is what Swift's `stride` calls
   its argument.
2. Should a backwards range without `by` count down on its own (`5..1` as 5, 4, 3, 2, 1, as in Swift's `stride` with a
   negative step, or Ruby's `downto`)? That's arguably less surprising than an empty loop, but it changes what
   `for i in a..b` means when `a > b` at run time, which code using `0..<count` relies on.
3. Is a step written as a constant enough for a first version? It would allow a plain `i += 2` with the end test
   known, a constant zero rejected outright, and the direction known without a check at run time.

### Structured concurrency: a design

**Status:** parts 1 and 2 are done: `TaskScope`, and the three checks. From part 3, "whichever happens first" is done
(`TaskScope.First`); `async let` and implicit cancellation were left out.

**The problem.** A task Piper code starts isn't tied to anything. It can outlive the code that started it, and if it
fails and nothing awaits it, its exception is lost. The apps work around this by hand, the same way each time:

- **apps/grid:** `main.piper` and `grid.tests.piper` each make a `CancellationTokenSource`, collect worker tasks in a
  list, then `stop.Cancel(); await Task.WhenAll(workers);`. If anything between starting the workers and that line
  throws (a failed assertion, in a test), the workers are never cancelled, and they keep running against a cluster
  the test has finished with.
- **apps/stock:** `load.piper` starts `concurrency` clients with `Task.WhenAll`. One client failing doesn't stop the
  others: the load runs to the end before the failure is seen.
- **The aspects plugin:** `[Command]` started an async method and dropped its task, so a failing command did nothing
  and said nothing, until `OnCommandFailed` was added.
- **Nothing warns:** calling an async function and not awaiting its task (`Save(order);` in an `async fn`) compiles
  silently. C# warns for that (CS4014); Piper doesn't.

**The proposal: a library first, then compiler checks.** As Piper's own advice says for a feature that's "run this
code, somehow": a runtime type used with a trailing closure, with no new syntax. The compiler then adds what only it can
check.

#### 1. `TaskScope`, in Piper.Runtime

```piper
await TaskScope.Run { scope =>
    for i in 1..3 {
        scope.Start { stop => RunWorkers(nodes[i], coordinator, $"worker-{i}", 1, stop) }
    }
    await GridServer(jobs, url).RunAsync();
    scope.Cancel();                    // the workers run until the server stops
}                                      // here every task the scope started has finished
```

- **`TaskScope.Run(body)`** runs `body` with a new scope, and finishes only when the body and every task it started
  have finished. `Run<T>` gives the body's value. An optional `CancellationToken` links the scope to an outer one.
- **`scope.Start(work)`** starts `work` (taking the scope's `CancellationToken`) as a child task, and returns its
  `Task<T>` (or `Task`) to await for its result if wanted. Awaiting it is optional: the scope waits for it anyway.
- **At the end of the body:** the scope waits for its children, as Kotlin's `coroutineScope`, Swift's task groups
  and Trio's nurseries do. Nothing is cancelled silently. Work that should stop calls `scope.Cancel()`, as grid's
  workers do above.
- **If the body throws:** the children are cancelled and awaited, then the body's exception is rethrown. A failed
  test can't leave workers running.
- **If a child fails** (with anything but cancellation): the scope is cancelled, so the other children and anything in
  the body using `scope.Token` stop. Once all have finished, `Run` throws the child's exception, the first if several
  failed, as `await Task.WhenAll` does.
- **Simulated:** `Start` runs its work through `PiperRouting.Run`, as `Task.Run` already does, so scopes work
  unchanged in `simulate` tests, and a seed repeats which child runs when.

What changes in the apps:

```piper
// apps/grid/grid.tests.piper. Before: a CancellationTokenSource, a list of tasks, and "cancel, then WhenAll" at the end.
let view = await TaskScope.Run { scope =>
    for i in 2..4 {
        scope.Start { stop => RunWorkers(cluster[i], coordinator.Address, $"w{i}", 1, stop) }
    }
    let view = await WaitForJob(jobs, 1);
    scope.Cancel();
    view
};

// apps/stock/load/load.piper. One client failing now stops the rest, and its exception is the one reported.
await TaskScope.Run { scope =>
    for _ in 0..<concurrency {
        scope.Start { stop =>
            while !stop.IsCancellationRequested && pending.TryDequeue(out let n) {
                outcomes.Add(await ReserveOne(http, nodes[n % nodes.Count], sku));
            }
        }
    }
};
```

Cancellation tokens stay explicit, as in C#: grid's `Work` loop still takes `stop` and checks it. The scope gives the
token rather than each caller making and threading a `CancellationTokenSource`.

#### 2. Compiler checks

- **An unobserved task is a warning:** a call whose `Task` is neither awaited, stored, returned nor passed on
  (`Save(order);`), anywhere, not only in `async fn`s as C#'s CS4014. The fix it suggests is `await`, or
  `scope.Start` if it should run alongside. `let _ = Save(order);` says the task is dropped on purpose.
- **Data races:** the lambdas a scope `Start`s run at once, so they're checked as the `Task.Run` lambdas given
  together to `Task.WhenAll` are now (a `List` they all `Add` to, a variable they all assign).
- **A scope can't escape:** `scope` stored in a field, returned, or captured by a lambda the scope doesn't run is a
  warning, as starting tasks on it after `Run` has finished would fail.

#### 3. Left for later

- **`async let`** (Swift): `async let a = Fetch(1); async let b = Fetch(2); PrintLine(await a + await b);`, a child task
  per variable, in an implicit scope for the block. It's shorter for a fixed number of tasks, but it's new syntax C#
  doesn't have, and `TaskScope` covers the same cases. To reconsider once the apps have used scopes.
- **Implicit cancellation** (Kotlin's and Swift's): `Task.Delay` and other routed calls seeing the scope's
  cancellation without being given a token. `PiperRouting` could do it, but code that cancels without saying so is
  surprising to anyone who knows C#.
- ~~**Async event handlers**~~ ([above](#language)), done, as C#'s `async void`. A shared hook reporting their
  failures, as `[Command]`'s are, is still to consider.
- ~~**Whichever happens first**~~ (Go's `select`, made structured), done (see [Structured
  concurrency](language.md#structured-concurrency-taskscope)): `TaskScope.First(arm, …)` starts each arm in a scope
  of its own, gives the first to finish's result, and cancels the rest and waits for them. `TaskScope.After(30s,
  value)` is a timeout arm, on the simulation's clock in simulated tests. The arms are checked for data races against
  each other.
  - **Built differently from the sketch:** the sketch was syntax, `await first { reply from jobs.Take(worker) =>
    Got(reply), after 30s => TimedOut }`. It's a method instead, for the same reason `async let` was left out: it's
    syntax C# doesn't have, and `TaskScope` is already a library type used with closures. The sketch's `stop.Cancelled`
    arm is the outer token, `TaskScope.First(stop, …)`, which throws `OperationCanceledException` as C# code expects.
  - **The compiler change it needed:** inferring a generic method's type arguments from lambdas given to its `params`
    array, as it already did from other arguments there.
  - The sketch said apps/grid's leases did this by hand. They don't: a lease expires by its timestamp, so no app
    needed moving to it.

#### Decided

1. **The end of the body waits** for the children; nothing is cancelled unless `scope.Cancel()` asks.
2. **The name is `TaskScope`.**
3. **The unobserved-task warning applies everywhere**, not only in `async fn`s; `let _ =` drops a task on purpose.

**In order:** ~~`TaskScope`~~, done (see [Structured concurrency](language.md#structured-concurrency-taskscope)),
with ~~apps/grid and apps/stock moved to it~~ (grid's workers in its main, its tests and `RunWorkers`; stock's load
clients). An outer token comes first, `TaskScope.Run(stop) { scope => … }`, so the body stays a trailing closure.
So is ~~the unobserved-task warning~~ (PIP0409, see [Async and await](language.md#async-and-await)): no
code in the repository's samples, apps or their tests dropped a task, so it needed no `let _ =` anywhere.
`[ObservedTask]` on a .NET method exempts the task it gives (`scope.Start`). So are ~~the data-race grouping~~ (PIP0387
for a scope's tasks: each with the others, or with itself when started in a loop) and ~~the escape check~~ (PIP0410;
a local alias in the body, `scope.Token`, and passing the scope to a function aren't escapes).

### What can cross between threads: a design

**Status:** built, steps 1 to 5. The model is `Piper.Binding.Sharing`, which the plugins ask through
`PluginAnalysis.Sharing`; singletons, static fields and workflows are checked; a private field used only inside a
`lock` is guarded; `[Shareable]` (`Piper.Runtime.ShareableAttribute`) vouches for a class; the data-race check knows
which methods change a Piper class; and a remote actor's message that isn't data is an error. Built differently from
the proposal: `static let` fields are checked as `static mut` ones are (the type is what's shared), a public field
is never guarded (code outside the program could use it), and `[Shareable]` is only for classes (a trait's, open
question 3, isn't built).

**Before.** Five checks each ask, in their own way, whether a value is safe to share:

| Check | Where it lives | Severity |
|---|---|---|
| A lambda run on several threads at once changing what it shares (PIP0387) | the compiler, `Binder.DataRaces.cs` | warning |
| An in-process actor's message holding something mutable | the actors plugin | warning |
| A remote actor's message holding something that can't cross a process | the remote-actors plugin | warning |
| A `messages` command or event holding something that can't cross a service | the messaging plugin | error |
| A persisted actor's state, or one with `rollback` or `restart`, that isn't immutable | both actor plugins | error |

The last four share one function, `ActorSyntax.MutablePart`, which knows records, enums, builtin types, a list of
immutable .NET types and `System.Collections.Immutable`. The data-race check doesn't use it: it has its own list of
.NET collections that aren't safe to change, and of the methods that change them. So the same question gets
different answers in different places, and the gaps between them are where real bugs go unreported:

- **A `singleton` service with `mut` fields.** Every request runs on its own thread, all sharing the one instance: the
  classic ASP.NET bug. Nothing checks it.
- **A `static mut` field,** shared by every thread in the program. Nothing checks it either.
- **A Piper class changed through its own methods.** The data-race check knows that `names.Add(n)` changes a `List`,
  but not that `cart.AddItem(n)` changes a Piper class whose `AddItem` assigns a field.
- **A workflow's input, signals and activity results** are saved and replayed as JSON, but nothing checks that they're
  data (immutable, and with no lambda, stream or connection in them).

**The idea:** one model of sharing in the compiler, inferred from types with nothing new to write, as Swift's
`Sendable` is (but inferred everywhere, not only within a module). Every check above asks it, and the gaps get checks
of their own.

**Two levels.**

- **Shareable:** safe for several threads to use at once. That's anything that can't change, and anything that
  guards its own changes.
- **Data:** safe to send to another process, or to keep and read back later. That's shareable, and also serializable
  as Piper serializes it, holding nothing that only means something in this process: no lambda, stream, connection,
  task, or actor handle. Everything that's data is shareable; not everything shareable is data (a
  `ConcurrentDictionary`, an actor handle in the same process).

**What's shareable, inferred:**

| Type | Shareable | Data |
|---|---|---|
| Builtin types, durations, `Guid`, `DateTime` and the other immutable .NET values | yes | yes |
| Records, enums, newtypes, tuples, Options, `Result` | if every field is | if every field is |
| `System.Collections.Immutable` collections, frozen collections | if their items are | if their items are |
| A Piper class whose fields are all `let` | if every field is | no: a class isn't sent as data |
| A Piper class whose `mut` fields are only touched inside a `lock` | yes, inferred | no |
| An actor's handle | yes | in-process only; remotely, send its name |
| `Concurrent*` collections, `Channel<T>` | yes | no |
| `Task`, `CancellationToken`, `ILogger`, `HttpClient` and similar documented thread-safe .NET types | yes | no |
| `List`, `Dictionary`, `HashSet`, arrays, `StringBuilder`, a Piper class with unguarded `mut` fields | no | no |
| A lambda | if what it captures is | no |
| A trait | if every type implementing it in the program is | if every implementing type is |
| A type parameter `T` | checked where it's given a type, not inside the generic code | likewise |

The lock rule is what makes the model useful for real classes rather than only values: a class that guards its state
is written as it is today, and the compiler follows each `mut` field's uses to see that every one is inside a `lock`.
An escape hatch, `[Shareable]` on a class, says "safe, by means the compiler can't see" (`Interlocked`, a
`volatile` flag, a .NET thread-safe type inside), as Swift's `@unchecked Sendable` does. It's taken on trust, and
shows on hover.

**Where it's checked:**

| Place | Needs | Severity |
|---|---|---|
| A `singleton` in `services`, a `server` or a `host` | shareable | warning (new) |
| A `static mut` field | shareable, or only touched inside a `lock` | warning (new) |
| An in-process actor's message fields | shareable | warning (as now) |
| A remote actor's message fields | data | **error** (a warning before) |
| A `messages` command or event | data | error (as now) |
| A workflow's input, signals and activities' results | data | error (new) |
| Persisted or `rollback`/`restart` actor state | immutable (a stricter case of shareable: nothing guarded by a lock) | error (as now) |
| What a concurrent lambda changes (`parallel for`, `concurrency`, `Task.Run` groups, `scope.Start`) | the data-race check, now knowing which methods change a value | warning (as now) |

Threads stay warnings: the compiler can't see everything (a .NET type it doesn't know, a value only one thread
touches in practice), and PIP0387 has been a warning for that reason. A process boundary is an error: a message that
can't be serialized fails at run time on its first send, always, so finding it as the program compiles is strictly
better. That changes remote actors' message warning to an error, which goes in the changelog.

**Captures stay precise.** Swift requires everything a concurrent closure captures to be `Sendable`. That would flag
the commonest safe case here, a `parallel for` reading a `List` that nothing changes, so Piper keeps today's approach
for lambdas: report what's *changed* from several threads, not what's merely *captured*. What the model adds is
knowing what changes a value. For a Piper class, a method that assigns a field (directly or through methods it calls)
changes it, inferred, in place of the hand-kept list of `Add`, `Remove`, `Clear` and the rest, which stays only for
.NET types.

**Messages say why.** Each diagnostic names the part that isn't shareable, as `MutablePart` does today, and what to
use instead:

```
warning PIP04xx: 'Prices' is a singleton, shared by every request at once, but its 'cache' is a
  Dictionary<string, decimal> changed outside a lock. Use a ConcurrentDictionary, a lock, or an
  ImmutableDictionary swapped whole.
error PIP04xx: Checkout's signal 'paid' is a Payment, whose 'card' is a CardReader, which can't be saved and
  replayed: it isn't data. Send the card's token instead.
```

**What other languages do.**

| Language | Model | Written by hand |
|---|---|---|
| Swift | `Sendable`, a protocol; inferred for structs and enums within a module, checked strictly since Swift 6 | public types, classes, `@unchecked` |
| Rust | `Send` and `Sync`, auto traits, inferred everywhere; `unsafe impl` to assert | only assertions |
| Kotlin, C#, Java | none; documentation, and analyzers at best | not applicable |
| Pony | reference capabilities (`iso`, `val`, `ref`, `tag`) on every reference | every type |

Rust is the model to follow: inferred everywhere, so ordinary code needs nothing, with an assertion for what the
compiler can't see. Piper's version is lighter, as it checks at the places values are sent or shared rather than in
every generic bound, and it warns rather than refuses at thread boundaries.

**In order:**

1. **One model in the compiler,** exposed to plugins (`PluginAnalysis.Sharing(type, level)`, giving the part that
   isn't immutable, shareable or data, or none). The actor, remote-actor and messaging plugins move to it, and
   `MutablePart` goes. Nothing reported changes yet. **Done.**
2. **The new places:** singletons, `static mut` fields, and workflows' inputs, signals and results. **Done.**
3. **Classes guarded by `lock`,** inferred, and `[Shareable]`. **Done.**
4. **The data-race check learning what changes a Piper class,** from the model, in place of its method list. **Done.**
5. **Remote actors' messages as errors,** in a release whose changelog says so. **Done.**

**Open questions.**

1. **Unknown .NET types.** The compiler can't see inside a .NET class. Trusting it (no warning) avoids noise from
   types that are thread-safe but not on any list; distrusting it catches `StringBuilder`-like mistakes the list
   misses. Proposed: a list of known-safe and known-unsafe types, and trust for the rest at thread level, but not at
   a process boundary, where "data" already means Piper's own types, the immutable collections and known values.
2. **A `Shareable` bound** (`fn Fan<T: Shareable>(…)`) for generic code that starts threads itself, rather than
   checking only where `T` is given a type. Probably later, if a library needs it: no app does.
3. **Traits.** "Every implementing type in the program" is exact for a program but not for a library, whose users add
   implementations. A library's trait might need `[Shareable]` to promise it, checked on each implementation.
4. **Whether to lift today's actor rule** that persisted state be immutable, now that "guarded by a lock" exists. No:
   rollback keeps old values, and a locked class kept is still the same object, changed. Immutable stays the rule
   there.

### Error sets: a design

**Status:** steps 1 to 3 are built (see [Errors as values](language.md#errors-as-values-result)). Step 2: sets across
several types, written (`StockError | PaymentError.Declined`) or inferred, matched member by member (a type pattern
handles a whole member; a bare variant name works when one enum has it), and erased to the one Piper trait all members
implement, or `object`. Decided while building it: the trait isn't written in the set but found, as the most specific
one every member implements, when all are Piper types (a builtin reaches a trait only through a wrapper); a `Result`
whose error changes C# type on the way into or out of a set is remade at run time (`PiperResults.WidenError`), but not
inside a `Task`, so a function that isn't async giving back Tasks of different errors as they are is an error saying
to await them (a single one gives its errors, as a Result given back does); `not` a variant of one member matches
every other member too; a member joins or leaves a set only as the same value (not an `int` widened to a `long`, or made a
Some), as a type test must see it; and a member can't depend on a type parameter yet. Building it found step 1 didn't
take `Err(IssueError.Invalid(…))` where a set was written, only from an inferred function: it does now. Step 1 and 3: variant sets of one
enum, `_` inferred, sets written with `|`, exhaustiveness, widening, and erasure to the enum; transient errors through
sets, `[Retry]`'s exact warning, and apps/tracker's functions moved to `_`. OpenAPI lists only a set's statuses: the
compiler puts `[return: PiperErrors(typeof(…), …)]` on a function or lambda whose Result holds a set, which Piper.Web
reads in place of the erased type. How it works: a function whose set is
worked out is bound before its callers, ordered by the names its body calls, so each body is bound once, and a cycle
of `_` functions is reported. A local function's set is worked out where it's declared (the aspects' decorators wrap
a body in one); a use above that, or inside it, is reported. Moving the tracker found two things, both done: a set
widens inside a `Task` (and a `ValueTask` or Option), and a web handler may answer some of its `api` call's error's
variants. apps/tracker-core's `Apply` is the only function there that fails, so it alone moved.

**Before.** A function's error is one type, and in practice one enum for a whole area: apps/tracker-core's
`IssueError` has `NoIssue`, `NoProject`, `NotAllowed` and `Invalid`, and every function in the tracker returns it.
So the type says too much:

- `ParseStatus` can only fail with `Invalid`, but its callers must handle all four, with arms that can never run.
- When a function starts failing in a new way, nothing tells its callers: their `match` already had an arm, or a
  `_`, for every variant.
- Combining two areas' errors (`StockError` and `PaymentError`) needs a third type, or a trait both implement, written
  by hand.

**The idea:** a function's error type can be a set: some variants of an enum, or several types. Inferred where it's
written `_`, as Zig infers its error sets. The set is checked in Piper and erased in C#, so values don't change shape
and nothing is wrapped.

```piper
fn ParseStatus(text: string) => Result<WorkflowState, _> = match WorkflowState.Parse(text) {   // _: inferred
    Some(state) => Ok(state),
    None => Err(IssueError.Invalid($"no status '{text}'")),
};
// Its type: Result<WorkflowState, IssueError.Invalid>

match ParseStatus(text) {
    Ok(state) => …,
    Err(Invalid(detail)) => …,          // exhaustive: Invalid is the only way it fails
}

fn Act(id: IssueId, text: string) => Result<Issue, _> {
    let state = ParseStatus(text)?;     // adds Invalid
    let issue = Find(id)?;              // adds NoIssue, if that's Find's set
    Ok(issue with { state })
}
// Act's type: Result<Issue, IssueError.Invalid | IssueError.NoIssue>
```

**What a set is.** Each member is a whole type (`PaymentError`, `string`) or one variant of an enum
(`IssueError.Invalid`). Written in a `Result`'s error position, joined by `|`: `Result<Order, StockError |
PaymentError>`, or `Result<Issue, IssueError.Invalid | IssueError.NoIssue>`. A variant and its whole enum in one set
is just the enum. Only in a `Result`'s error position: it isn't a general union type.

**Inference,** for `Result<T, _>` (and `Task<Result<T, _>>`) in a function's declared result:

- **What adds to the set:** each `Err(…)` the function can give back, and each `?`.
  - `Err(IssueError.Invalid(…))` adds that variant.
  - `Err(e)` adds `e`'s type, or `e`'s set.
  - `?` on a `Result` adds its error, or its set.
  - Returning another function's `Result` as it is (`return Find(id);`) adds that function's set.
- **Order:** a function's set is worked out before its callers'. A function that's part of a cycle of calls
  (recursion) must write its errors out, as Zig requires. Its `_` is an error saying so.
- **Nothing fails:** a function whose set is empty (it never gives an `Err`) is a warning. It needn't return a
  `Result`.

**What a set does:**

- **`match`:** exhaustive when every member is handled. `Err(Invalid(detail))` handles a variant, `Err(e:
  PaymentError)` a type.
- **Widening:** a set converts to any set holding all its members, and to a type all its members convert to.
  `Result<T, IssueError.Invalid>` is a `Result<T, IssueError>` wherever one is expected, so a declared `IssueError`
  still works for every caller of a function that moves to a set.
- **`?`** works as now: the operand's set must convert to the function's error type. An inferred `_` takes it in.
- **Transient errors** keep their marking: a set holding a `[Transient]` variant can be retried. A transient
  failure deep down stays one in every caller's set, as nothing converts it into something else. `[Retry]`'s warning
  that retrying can't help becomes exact: none of the set's members is transient.
- **Hover and errors** show the set (`Result<Issue, IssueError.Invalid | IssueError.NoIssue>`).

**In C#,** a set is erased:

- Variants of one enum become that enum: `Result<Issue, IssueError>`.
- Anything else becomes the members' common Piper trait, if they implement one that's written in the set, or
  `object`. A `match` on it is a C# type switch.
- Values aren't wrapped: an `Err(PaymentError.Declined)` is the same object in every function's set.

**Steps:**

1. Variant sets of one enum: `_` inferred, sets written with `|`, `match` exhaustiveness, widening, hover, and erasure
   to the enum. This covers apps/tracker's case, the common one.
2. Sets across several types (`StockError | PaymentError`), erased to a trait or `object`.
3. Transient errors through sets, `[Retry]`'s exact warning, and moving apps/tracker-core's functions to `_` where
   their set is smaller than `IssueError`.

**Decided:**

1. **A `public` function writes its errors out:** `_` there is an error. An inferred set changes when the body does,
   and a library's callers would see their `match` break without the signature having changed. That's the reason
   Rust and Swift infer types inside functions, not in signatures. Inside a program, `_` is the point: a new failure
   should reach every caller.
2. **Sets across types are erased** in C#, to the members' common trait written in the set, or `object`, rather
   than a generated union that would wrap every value. A public function's set is written, so its author can name a
   trait.
3. **A variant is a type only in a set,** not elsewhere (`let e: IssueError.Invalid = …` stays an error), for now.
   Sets stay a feature of errors.

### Typestate from state machines: a design

**Status:** built, steps 1 to 3 (see [`statemachine`](plugins.md#statemachine-state-machines)): the classes, the
outcomes, `New` and `Now`, the run-time check, the warning for an out-of-date view, and the website and
samples/state-machines showing it. The warning doesn't evaluate conditions: a loop that ends once a view is replaced
(`while paid == None { match unpaid.Pay(…) { Paid(p) => paid = Some(p), Pending(s) => unpaid = s } }`) is reported,
as the `Paid` arm leaves `unpaid` used; a `break` there, or recursion, says it plainly. Each event is split into
`__TryX`, which the views call and which says whether a transition was taken, and `X`, which throws when none was, so
a view runs each guard once. The warning's flow analysis is the plugin's own (`StaleViews`), over the bound tree,
with `BoundTreeWalker.Children` added to the compiler for it.

**Before.** A `statemachine` checks its events at run time. `order.Ship("x")` on a pending order compiles, then
throws `Order can't Ship while Pending`. The order of a protocol (pay, then ship; open, then bid, then close) is
written in the machine, but nothing checks it where the machine is used.

**The idea:** each state is also a type, with only that state's events as methods. Each event returns the machine in
the state it moves to, so `Ship` on a pending order is a compile error. As with Rust's typestate builders, it's done
with ordinary types: nothing new in the type checker.

```piper
let pending = Order.New("order-42", 30m);   // an OrderPending: a new machine, in its initial state
let paid = match pending.Pay(30m) {          // Pay can end in Paid or Pending, so it says which
    OrderPaidOrPending.Paid(paid) => paid,
    OrderPaidOrPending.Pending(_) => return,
};
let shipped = paid.Ship("TRK-1");            // an OrderShipped
pending.Ship("TRK-1");                       // error: OrderPending has no Ship
```

**What's generated,** next to today's `Order`, `OrderState` and `OrderEvent`, all of which stay as they are:

- **A class for each state, `Order{State}`** (`OrderPending`, `OrderPaid`, `OrderShipped`). It wraps the machine and
  has:
  - a method for each event that state has transitions for, and `CanX` for those with a guard;
  - `Machine`, the `Order` itself, for its data and for what the typed views don't cover.
  
  A final state's class has only `Machine`.
- **What an event returns:**
  - When its transitions from that state can end in one state only, it returns that state's class: `Ship` returns
    `OrderShipped`.
  - When they can end in several, it returns an enum named after them, with a variant for each:
    `OrderPaidOrPending`. A guard decides at run time, so the type says every state it could decide on, and `match`
    makes the caller handle each.
  - When every transition for the event is guarded, none may be taken, and the machine stays where it is. Its own
    state is then one of the outcomes, rather than an exception: the typed view never throws for a refused event.
  - The names in an outcome are in alphabetical order. They aren't in the order the states are written in, so
    reordering states never renames a type ([explicit, not by position](ideas.md)). An outcome with the same states
    is the same type, whichever state and event it comes from.
- **`Order.New(…)`** takes the machine's parameters and returns its initial state's class.
- **`order.Now`** gives a machine of unknown state (one kept in an actor, or resumed from a database) as an enum of
  every state, `OrderNow`: `match order.Now { OrderNow.Paid(paid) => paid.Ship(code), _ => … }`.

**A view that's out of date.** `let paid = pending.Pay(30m)` leaves `pending` still in scope, wrapping a machine that
has moved on. Without linear types that can't be prevented, only caught:

- **At run time** (step 1): each method of a view first checks that the machine is still in the view's state, and
  otherwise throws `This OrderPending is out of date: the Order is Paid now`.
- **At compile time** (step 2): calling an event on a view in a local variable, parameter or pattern variable after
  an earlier event was called on it is a warning. Only events, as reading `Machine` or calling `CanX` on an
  out-of-date view doesn't throw. The check is by flow, as definite assignment is, through branches, loops, `return`,
  `break` and `throw`, and reassigning a `mut` view makes it current again. A view passed to a function, kept in a
  field, or used in a lambda isn't followed.

**Steps:**

1. The classes, the outcomes, `New` and `Now`, with the run-time check.
2. The warning for a view used after an event was called on it.
3. Docs, the website, and samples/state-machines showing both ways in.

**Checks this adds** to a machine's shape: a state called `State`, `Event` or `Now` would make a type that clashes
with one the machine already has (`OrderState`), and events called `New` or `Machine` would clash with the new
members.

**Open questions:**

1. ~~**The order of transitions.**~~ Decided: an event takes the first transition whose guard holds, as `match` takes
   its first arm whose guard holds, which Piper and C# already teach. It's the one exception to never depending on
   the order things are written in. Requiring guards that can't both hold can't be checked in general. Typestate
   doesn't depend on it, as the outcome type lists every target either way.
2. **Typed views in actors and persistence.** An actor holds the `Order`, and `Now` gives the typed view for one
   message. Proposed: nothing more, unless an app needs it.

### `requires` proven where it can be: a design

**Status:** built, steps 1 to 3 (see [Preconditions and invariants](language.md#preconditions-and-invariants)): facts over
numbers, Options, enums, `bool` and strings, from conditions, early exits, `&&` and `||`, patterns and guards, `let …
else`, the function's own `requires`, counted `for` loops and constants; a call that can only fail is PIP0425. It's
`ContractFlow`, run after binding. Durations aren't followed yet (their constants aren't folded as numbers). Lambdas,
local functions and `defer` bodies start knowing nothing but their own `requires`. The apps had no call it reports.
Step 2 is built too: a record's or newtype's `requires` are facts about any value of it in hand (through its fields,
at any depth), a string's `Length` isn't negative, `Trim()`, `TrimStart()`, `TrimEnd()`, `ToUpperInvariant()` and
`ToLowerInvariant()` are pure (so `title.Trim().Length` is a term), and a term plus or minus a constant is followed:
for whole numbers only where what's known says it can't overflow, and never for floating point, whose sums round.
Measured on the apps after step 2: of the 18 conditions their calls are checked against, 1 is proven and 17 are left
to run time, none refuted. That's what the apps' code should give: their `requires` are the validation, with input
(request bodies, a CSV's fields) going straight into `NewIssue(…)` or `Order(…)`, so nothing before the call says
anything. Collections' `Count` isn't followed, as most collections can change. Step 3 is built too: hover shows
what's known at a variable's use (not what its type alone says), `Never reached here.` where no path goes, and each
of a call's conditions as always holding, always failing, or checked when it runs. All three steps are done.

**Before.** A `requires` is checked at run time on every call, and at compile time only when every argument it
mentions is a constant (PIP0340: `Sqrt(-1.0)`, `Percentage(150)`). What the code around a call already knows is
ignored:

```piper
fn Refund(amount: decimal) => Money {
    if amount <= 0m {
        return Money(amount);       // always fails (Money requires value > 0m), and compiles quietly
    }
    Money(amount)                   // can't fail: checked anyway, and nothing says so
}
```

**The idea:** the compiler follows each function's flow and keeps what it learns about values (*facts*). It checks
each call's and construction's conditions against them. There's nothing new to write: newtypes and records with
`requires` are already the refinement types (as Liquid Haskell's, without the annotations), and this makes them
known where they're used.

- **Where facts come from:**
  - an `if`'s or `while`'s condition, in its branches: `&&`, `||` and `!` are followed;
  - an early exit (`if amount <= 0m { return …; }`, also `throw`, `break` and `continue`), after it;
  - a `match`'s constant and range patterns and guards, in their arms, and `let … else`;
  - the function's own `requires`, in its body: they were checked on the way in;
  - a `let` of a constant, and a `mut` variable's assignments: assigning one replaces what was known about it, and a
    loop forgets what's known of the variables it assigns.
- **What a fact is about** (a *term*): a parameter, a `let`, a `mut` variable, or a field of one of these, through
  records, as those can't change (`order.quantity`). Step 2 adds a record's or newtype's own `requires` as facts about
  any value of it in hand (a `Percentage`'s `value` is between 0 and 100), and a few members known to be pure, kept on
  a list: a string's `Length` and `Trim()`, so `title.Trim().Length > 0` can be followed.
- **What's known about a term:** a range for numbers (`int`, `long`, `decimal`, `double`, durations), with its ends
  open or closed; equal or not equal to a constant (an enum's variants, `bool`, strings); and `Some` or `None` for an
  Option. A condition beyond these (a call, two terms compared with each other) teaches nothing, and checks nothing.
- **What a call is checked for:** with the arguments put in place of the parameters, each condition is evaluated over
  the facts. It's *proven* (always holds), *refuted* (never holds), or neither, which is most calls, and nothing is
  said.

**What's reported:**

- **A call that can only fail** (refuted) is reported, saying why: `Money(amount)` "always fails here: Money requires
  value > 0m, and amount <= 0m on this path (from the if on line 2)". PIP0340 stays the error for constant arguments.
  It's a warning (decided 1).
- **A call that might fail** is never reported: almost every call might.
- **A condition that's always true** isn't reported either. It's what a guard before a call is for.

**What it doesn't do:** nothing about loops beyond forgetting (no counting, no induction); no arithmetic between terms
(`a + b > 0` from `a > 0` and `b > 0`); no facts across calls (a function's result knows nothing, unless its type is a
newtype or record with `requires`, in step 2); lambdas and local functions start knowing only their captures that
can't change.

**Leaving checks out** (decided 2, not now): a call proven to hold could skip its run-time check. Today the check is in
the callee (before its body, or in a record's constructor), so skipping it at one call needs a second, unchecked
entry for each function and record with `requires`, called only where proven.

**Steps:**

1. The facts over numbers, Options, enums and `bool`, from conditions, early exits, patterns and the function's own
   `requires`; refuted calls reported. A flow analysis over the bound tree, in the compiler, after binding.
2. Facts from values in hand (a record's or newtype's `requires`, through its fields), and the list of pure members
   for strings.
3. Hover in the language server saying what's known of a variable where it's used. (Leaving proven checks out isn't
   planned: see decided 2.)

**Step 3, hover.** The apps' 17 conditions left to run time say nothing about why. Hover shows what the analysis
knows, so a reader can see what a check earlier would prove:

```piper
fn Refund(amount: decimal) => Money {
    if amount <= 0m { return Money.Zero; }
    Money(amount)     // hover on amount:  amount: decimal
                      //                   Known here: amount > 0m
                      // hover on Money:   requires value > 0m: always holds here
}
```

- **On a variable's use:** under its type, `Known here:` and the facts about it and the terms through it
  (`order.quantity >= 1`, `title.Trim().Length in 1..200`), as the warning words them. Nothing's added when nothing's
  known. Code no path reaches says `Never reached here`.
- **On a call or construction with `requires`:** each condition, and whether it *always holds here*, *always fails
  here* (the warning's case), or *is checked when it runs*.
- **How:** ContractFlow is given the editor's `SemanticModel` (only when the language server analyses, so a build
  costs nothing more) and records, at each variable's use and each checked call, what it knew there. The language
  server adds that to the hover it shows today.
- **Decided:** every use of a variable shows what's known, not only a call's arguments, so facts can be seen building
  up; facts from the type alone (a string's `Length >= 0`, a newtype's own `requires`) are left out, as the type is
  already shown and they'd be on every use; a call's hover lists its conditions with what's known of each.

**Decided:**

1. **A call that can only fail is a warning,** not an error as PIP0340 is for constants. It leaves room for a mistake
   in the analysis while it's new, and for a path that's written on purpose but never taken. It can become an error
   once it proves reliable.
2. **Proven checks stay in,** for now. Leaving them out would need an unchecked entry for every function and record
   with `requires`, and the check would no longer guard against a mistake in the analysis. The checks are cheap, and
   the analysis earns its keep through what it reports. Revisit if a program's profile shows checks mattering.
3. **`mut` variables:** an assignment replaces what's known of the variable, and a loop forgets what it assigns.
   Tracking `x += 1` through a loop would need induction, which isn't done.

### Saved property-test failures: a design

**Status:** done (see [property tests](language.md#property-tests)).

**Before.** A property test (`test "…" for (a: int in 1..500)`) draws new random cases on every run, and shrinks a
failure to the smallest case that still fails. That case lives only in the run that found it:

- **A fix can't be confirmed** without copying the seed from the failure into `piper test --seed …` by hand.
- **A rare failure comes and goes.** A case that random drawing finds one run in twenty fails CI once, then passes
  the next nineteen times: a flaky test, from the one kind of test meant to find what examples miss.
- **What was learnt is lost.** apps/grid's property tests found chunks that ran backwards; that case is now only in a
  commit message, and nothing checks it still passes.

**The idea** (Hypothesis's example database): a failing case is saved, and every later run tries the saved cases
before drawing new ones. Piper's generators make this cheap: a case is exactly the list of choices it was made from
(`PiperChoices`), so saving one is saving that list, and replaying it remakes the same values for every type, a
record's or a `PiperGen`'s alike, with nothing per type.

**What's saved:** for each failing test, its shrunk case: the choices, the size it was made at (which bounds
collections' lengths), and the test's *shape*, its parameters' names and types (in … for one with a range, a list or a
`PiperGen`).
A test whose shape has changed skips its saved cases, rather than reading old choices as new values.

**Where:** one committed file per project (decided 1), `piper.failures.json` beside `piper.json` (or
`<name>.failures.json` beside a single-file program), written as readable JSON so a diff shows the test and the values:

```json
{
  "small sums": [
    { "shape": "xs: List<int>", "size": 9, "choices": "1 100 0", "values": "xs = [100]" }
  ]
}
```

(`values` is for a person reading the diff; replaying reads only the choices.)

**When it runs:**

- **Each run** tries a test's saved cases first, then draws new ones as now. A saved case that still fails reports at
  once, as it did before, saying it was saved: `Falsified by a case saved from an earlier run: xs = [100]`.
- **A new failure** adds its shrunk case to the file.
- **A saved case that passes** stays, as a check that the bug doesn't come back (decided 2).
- **`--seed`** repeats a run exactly, so it doesn't try saved cases, and doesn't save.
- **`piper test --prune`** removes saved cases whose test no longer exists, or whose shape has changed.

**Steps:**

1. ~~Done.~~ In Piper.Runtime: `PiperProperty.Check` takes a test's saved cases to try first, and gives back the case that
   failed. In the compiler's runner and the CLI: reading and writing the file, the shape, and the report.
2. ~~Done.~~ `--prune`, and the docs.

**Decided:**

1. **The file is committed,** not a local cache: CI and everyone else replay the same cases, and a failure found
   once on one machine stays checked everywhere. (Hypothesis's default is a gitignored cache, which makes no diffs
   but loses a case found on CI.)
2. **A saved case that passes again is kept,** as a check that its bug stays fixed. The file only grows when
   something fails. `--prune` removes what can't be replayed.
3. **Simulated tests too:** a `simulate` test without parameters fails with a seed, which is saved in the same file
   and tried first.

### Spans: a design

**Status:** done: all three steps. One change from the design: a `defer` can use a span, as it's a `finally` block
(which C# allows), not a lambda.

**Before.** A .NET member whose signature mentions a ref struct (`Span<T>`, `ReadOnlySpan<T>`, `Utf8JsonReader`) is
invisible to Piper: the compiler's view of .NET drops it, so `"12,34".AsSpan()` is "No overload of 'AsSpan' accepts
arguments (string)", and `int.Parse(span)`, `SHA256.HashData(bytes, destination)`, `string.Create`,
`MemoryExtensions` and System.IO.Pipelines can't be called. Newer .NET APIs often come only in span form.

**The idea:** spans as C# has them, with C#'s rules, reported by Piper rather than left for the generated C# to fail:

```piper
let text = "12,34";
let comma = text.IndexOf(',');
let first = int.Parse(text.AsSpan()[..<comma]);      // a slice: no string copied
mut total = 0;
for b in Encoding.UTF8.GetBytes(text).AsSpan() { total += b; }
fn Sum(values: ReadOnlySpan<int>) => int { mut s = 0; for v in values { s += v; } s }
Sum([1, 2, 3].ToArray())                             // an array is a span (as C# 14's conversions)
```

- **What works:** a ref struct as a `let` or `mut` local, a parameter, a function's result, and an argument to or
  result from .NET; `Length`, indexing (reading, and writing a `Span<T>`'s items: `span[0] = 1`), slicing with
  Piper's ranges (`span[1..3]`, already allowed for anything with `Slice(int, int)`), `for x in span`, and the
  members .NET gives (`IndexOf`, `SequenceEqual`, `ToArray`, `CopyTo`). A `ref` result (`Span<T>`'s indexer) is read
  as its value.
- **What's an error,** as in C# (one new diagnostic, saying which rule):
  - captured by a lambda or local function, or used in a `defer`;
  - in an `async fn`, used after an `await` that follows where it was made;
  - in an iterator (`yield`);
  - a field of a record, class or enum variant, or a `prop`;
  - a type argument: `List<Span<int>>`, `Task<…>`, a tuple's element, or an Option (`Span<int>?`);
  - converted to `object` or a trait (it can't be boxed): `PrintLine(span)` and `$"{span}"` among them.
- **Conversions** (C# 14's first-class spans): an array to `Span<T>` or `ReadOnlySpan<T>`, `Span<T>` to
  `ReadOnlySpan<T>`, and a `string` to `ReadOnlySpan<char>`. See the questions.

**Steps:**

1. Ref structs in the compiler's view of .NET; `ref` results read as values; locals, parameters, results, indexing,
   slicing and `for`; the conversions.
2. The checks, as Piper errors.
3. Docs, and a sample (parsing a CSV line without copying).

**Not now:** `stackalloc`, `scoped`, `ref` locals and fields, declaring ref structs in Piper, and generic methods
whose type parameter `allows ref struct`.

**Decided:**

1. **All of C# 14's conversions:** an array to either span, `Span<T>` to `ReadOnlySpan<T>`, and a `string` to
   `ReadOnlySpan<char>`. Overload resolution prefers an exact match, so `int.Parse(text)` still takes the string.
2. **Piper's functions take and return spans,** as C#'s do, under the same rules.
3. **`==` on spans is an error,** saying to write `a.SequenceEqual(b)`: C#'s `==` asks whether two spans are the same
   memory, which equal contents needn't be.
4. **Every ref struct,** not only spans: the rules are about ref structs, so `Utf8JsonReader` and the like come too.

## Production web and services

The `endpoints` and `services` plugins are thin layers over ASP.NET Core and Microsoft.Extensions.DependencyInjection.
To be production-ready they need Piper's own types to work at the boundary, and to use what the compiler knows (types,
contracts, the dependency graph) to catch at compile time what ASP.NET Core and DI only find when the program runs.

### Web, in order

Piper's types on the wire are done: Options, enums and invariants in JSON, optional handler parameters, and Options and
Results answered as 200, 404 or ProblemDetails (see [JSON](language.md#json) and [plugins](plugins.md)). What's left:

1. ~~**Testing.**~~ Done: `TestClient.Start(() => BuildApp())` (Piper.Web) serves an app from memory for `test`
   blocks, keeping cookies and sending forms' anti-forgery tokens (see [plugins](plugins.md#testing-a-web-app)). It
   found that a request ASP.NET Core couldn't bind broke the response filter (a 500, not a 400), now fixed.
2. **Endpoint metadata.** Authorization, anonymous access, rate limiting, CORS and output caching are done (`authorize`,
   `anonymous`, `ratelimit`, `cors` and `cache` on groups and endpoints, defined by a `policies` declaration), and so
   are ~~OpenAPI response types~~, from each handler's type (200 with its value, 404 for an Option, ProblemDetails with
   each status an error's `[Status]`es give), and ~~OpenAPI tags~~ (`tags "Books"`, or the declaration's name).
   ~~OpenAPI schemas for Piper's types~~ are done too, opted in to with the `openapi` plugin (Options as their value or
   null, newtypes as their value, enums as their variants), for Microsoft.AspNetCore.OpenApi; Swashbuckle would need
   a schema filter of its own. ~~Per-user rate limits~~ are done, `per user` or `per address`,
   rather than shared by everyone. ~~An optional query parameter described as its type~~ (found by
   samples/todo-api), done: `done: bool?` was described as a `string`, as it's bound by its Option's `TryParse`.
3. **Hosting and operations.** ~~A `server` declaration~~ is done (see [plugins](plugins.md#a-server)): services,
   policies and endpoints with their middleware in order, ProblemDetails, OpenAPI, health and readiness checks,
   `stopping` hooks and the shutdown timeout. Still to come:
   - ~~**Checking the server at compile time**~~, done: a handler, check or hook needing a service nothing in the
     server registers, a class DI makes needing one, a singleton taking a scoped service, and `authorize` with no
     authentication scheme, and ~~cycles between services~~. The same is done for
     [`services` blocks used without a server](#checking-a-services-block-a-design).
   - ~~**Configuration in the server**~~, done: `config Smtp;` reads a `config` record as the app starts and registers
     it (and as `IOptions<Smtp>`), and `IOptionsMonitor<Smtp>` has it as it is after appsettings.json changes.
   - ~~**HTTPS**~~, done: `https;` redirects HTTP to HTTPS (with HSTS outside Development), and `https certificate
     path password p;` or `… key keyPath;` serves a .pfx or PEM certificate, from a `config` if wanted. ~~Trusting a
     TLS-ending proxy's forwarded headers~~ is done too: `forwarded;` (or `forwarded from "10.0.0.0/8";`), so `https`
     works behind an ingress. Still to come: `X-Forwarded-Host` and a path prefix (`X-Forwarded-Prefix`), for an app
     served under a path of another's host.
   - ~~**The other apps on it**~~, done: every web app is now a `server`. apps/stock and apps/grid moved their routes
     into `endpoints`, and their hand-written `/healthz` became liveness and readiness checks (their Kubernetes
     readiness probes use `/ready`); apps/auction's server takes its auctioneer, which Main and the tests make.
   - ~~**Publishing for a container**~~, done: `piper build --publish` writes the compiled app, its packages (native
     libraries for Linux) and a Dockerfile on .NET's runtime or aspnet image. Still to come: a self-contained build
     (the runtime packs for each platform, from NuGet), and building the image itself without Docker, as .NET's own
     container publishing does (base images pulled from a registry, layers written).
   - **Starting and stopping in a cluster:** draining before stopping, work in hand handed back, and the deploy
     plugin's grace period worked out from the server. Designed below:
     [starting and stopping in a cluster](#starting-and-stopping-in-a-cluster-a-design).

Server-side HTML belongs with [UI](#ui) (htmx over plain endpoints), not Razor.

### Services

- **Checking the dependency graph at compile time,** done for a `server` and a `host`: a dependency nothing registers, a
  singleton depending on a scoped service (a captive dependency), and a cycle. A `services` block alone is checked for the last two, and a
  provider the program builds itself for the first (see [the design](#checking-a-services-block-a-design)).
- **Several implementations of a service,** done: `singleton many Handler => AuditHandler;`, taken as an `IEnumerable<Handler>`.
- **Keyed services,** done: `singleton Cache["fast"] => MemoryCache;`, taken with `[FromKeyedServices("fast")]`.
- **Open generics,** done: `scoped Repository<> => SqlRepository<>;` (see [the design](#more-ways-to-register-a-service-a-design) of all three).
- **Configuration and options:** typed configuration is done (the `config` plugin), and a `server` registers one with
  `config Smtp;` (as `IOptions<Smtp>` too), and so does a `host`, for programs without a web server. ~~Reloading
  it when appsettings.json changes~~ is done too: `IOptionsMonitor<Smtp>` and `IOptionsSnapshot<Smtp>`.
- **Databases:** the `data` plugin covers EF Core models and queries, and ~~registering a database with DI~~ is done: a
  server's or host's `database db: TrackerDb from "Database";` (or `(settings.provider, settings.connection)`), the
  provider chosen by configuration (sqlite, sqlserver, postgres), scoped, and `db` a factory for the clauses after
  (apps/tracker uses it), and so are ~~migrations~~ (a database's shape recorded and checked as it builds, and
  `piper db migrate` writing reviewed SQL scripts from it; see [plugins](plugins.md#migrations-a-databases-shape-and-the-sql-that-changes-it)).
  So are ~~relationships between tables~~ (`foreign key`; see [its design](#relationships-between-tables-a-design)).
  So is ~~comparing an optional column with an optional variable in a query~~, or a list of them, and joining by one,
  and so is ~~a `LeftJoin`'s other row typed as optional~~ (see [its design](#a-row-that-may-be-missing-a-design)).
- ~~**Background work**~~ in a `server`, done: `hosted Mailer;` (`AddHostedService`), and `worker` handlers whose
  parameters are services, run for the app's life or `every` period (apps/auction's clock is one), and in a `host` too.
- ~~**Composition and testing**~~, done: a `services` block includes another, and replaces what it registers, as a test does
  (`services Test { services AppServices; singleton Clock = FixedClock("noon"); }`), written as a `server` uses one.
- ~~**Hosts beyond the web**~~, done: the `hosting` plugin's `host`, over `Host.CreateApplicationBuilder`, gives console
  programs and workers configuration, logging and a lifetime, with a server's clauses (apps/grid's worker nodes are
  hosts). ~~Checking the services its handlers take~~, as a server's are, is done too (the checks are shared).

### Starting and stopping in a cluster: a design

**Status:** done, all four steps: `starting`, `drain`, readiness following them, and the order; `Shutdown` and
`hand back`, with apps/grid giving back its chunk; and `runs` in the deploy plugin, with apps/stock, apps/grid and
apps/orders moved to it. A plugin's analysis sees only its own declarations, so `runs` reads the server from the
type-checked program instead: the calls its clauses became (`PiperHost.Drain(builder, …)`,
`PiperHealth.Map(app, …)`). That needed no compiler change, and reads what the program does whichever plugin wrote it.
One change from the design: a worker's plain `CancellationToken` keeps its exact meaning, cancelled as workers are
asked to stop (after the `stopping` hooks), which is a little later than `Requested`. Checked first, as planned:
.NET calls `IHostedLifecycleService.StoppingAsync` before any hosted service's `StopAsync`, Kestrel's among them, so
requests are still served while it drains. On SIGTERM, `ApplicationStopping` fires before `StoppingAsync`, so the
`stopping` hooks moved from the one to the other, to run after the drain.

**Before.** A `server` or `host` already stops as an orchestrator asks: SIGTERM runs its `stopping` hooks, cancels its
workers and waits for them for up to `shutdown`'s time. Its `health "/healthz" ready "/ready"` gives liveness and
readiness, and the deploy plugin's `stopping 30 seconds` becomes `terminationGracePeriodSeconds`. Four things still go
wrong, and apps/stock and apps/grid show each of them:

- **Requests fail while a pod stops.** Kubernetes sends SIGTERM and removes the pod from its Services at the same
  time, so for a few seconds the load balancer and other pods still send it requests. ASP.NET Core stops taking
  connections as soon as it's asked, so those requests fail. Nothing in .NET waits for the routing to catch up.
- **The times don't add up, and nothing says so.** The deploy plugin's `stopping` and the server's `shutdown` are
  written separately, in different files. If the pod's grace period is shorter than the server's shutdown, the pod is
  killed partway through its cleanup. Both default to 30 seconds, so adding any delay breaks it.
- **Slow starts are restarted, or sent requests too early.** A migration or a cache warmed in `Main` either holds up
  listening (so liveness fails and Kubernetes restarts the pod, over and over) or happens beside requests that need it.
- **Work in hand is lost.** A worker's `CancellationToken` is cancelled the moment the host stops, so a worker can't
  tell "take no more work" from "time's up, hand back what you have". A deleted grid pod abandons its chunk, which waits
  for the coordinator's timeout before another node takes it.

**The idea:** the program says how it starts and stops, in words that aren't Kubernetes': the same `server` and `host`
clauses run under ECS, Nomad, Azure Container Apps or Docker Compose, which all stop a container with SIGTERM and a
grace period. The deploy plugin reads them and writes Kubernetes' settings to match, so the times are written once.

```piper
server Stock(settings: Settings) {
    health "/healthz" ready "/ready";
    starting (db: StockDb) => await db.Migrate();          // before it's ready: /ready is 503 until every one ends
    drain 5 seconds;                                       // on SIGTERM: /ready is 503, requests still served
    stopping (cluster: Cluster) => await cluster.Leave();  // then these run, and workers are asked to stop
    shutdown 20 seconds;                                   // how long hooks, workers and requests then have
    worker async (jobs: Jobs, shutdown: Shutdown) => await RunWorkers(jobs, shutdown);
}

deploy Stock {
    role stock runs Stock {                                // its probes and grace period come from the server
        replicas 3;
        port http 8080 public 80;
    }
}
```

- **`starting`:** handlers whose parameters are services, run once the app is listening (so liveness passes) and before
  it's ready (`/ready` is 503 until they've all finished). Workers start after them, so a worker never sees a database
  that hasn't been migrated. If one throws, the app logs it and stops with a non-zero exit code, as a failed worker
  already does, so the orchestrator restarts it. As liveness passes while they run, no startup probe is needed.
- **`drain`:** on SIGTERM, `/ready` answers 503 straight away, and the app keeps serving for that long so the routing
  can catch up. Then the `stopping` hooks run and workers are asked to stop. Liveness stays healthy throughout. Drain
  and `shutdown` are separate budgets: .NET's `ShutdownTimeout` becomes their sum, so writing `drain` never shortens
  the time the hooks get.
- **`Shutdown`** (Piper.Hosting), a service a worker or hook can take instead of a `CancellationToken`:
  - `Requested`, cancelled when the drain ends: take no more work, but finish what's in hand.
  - `Ending`, cancelled shortly before `shutdown`'s time runs out: hand back what isn't finished (grid's chunk goes
    back to the coordinator), save a checkpoint, and return.
  - `Remaining`, the time left.

  A plain `CancellationToken` parameter keeps today's meaning, which is `Requested`.
- **`runs Stock` in a deploy role** reads the server's (or host's) clauses:
  - `health` and `ready` become its probes, so they're no longer written twice;
  - `terminationGracePeriodSeconds` becomes drain plus shutdown, plus 5 seconds for the process to exit;
  - a `stopping` written in the role that is shorter than that is an error, saying which clauses add up to what.

  Without `runs`, a role works as it does today.
- **Checked:** `drain` without a `ready` path is a warning, as nothing tells the routing to stop sending requests (the
  orchestrator's own endpoint removal is still waited for). A drain longer than `shutdown` is a warning too. `starting`
  in a `host` with no `health` is allowed: there's no readiness to hold back, so it only orders the workers after it.

**Steps:**

1. `drain` and `starting` in Piper.Hosting and Piper.Web, the readiness check they flip, and the order: starting hooks,
   then workers; on SIGTERM, drain, then stopping hooks with workers asked to stop. To check first: whether .NET's
   `IHostedLifecycleService.StoppingAsync` runs before Kestrel stops taking connections, which the drain needs. If it
   doesn't, the drain goes in an `ApplicationStopping` callback.
2. `Shutdown`, its three parts, and apps/grid handing back its chunk on `Ending` (a test: a worker stopped mid-chunk,
   and the chunk done by another node with no timeout).
3. `runs` in the deploy plugin: probes and the grace period from the server, and the check on a written `stopping`.
   This needs one plugin to read another's declaration; check what `PluginAnalysis` offers first. apps/stock, apps/grid
   and apps/orders move to it.
4. Docs, and the apps' READMEs (what a rolling update now looks like from a client: no failed requests).

**Not now:**

- **Why it's stopping** (an eviction, a node drain, a scale-down or an update). Kubernetes only says so through its
  API, which would need a Kubernetes client: a heavy dependency for a hint.
- **A `preStop` hook.** The in-process drain does the same job on every platform. A `preStop` sleep needs either
  Kubernetes' newer `sleep` action or a shell in the image, which chiseled images don't have.
- **PodDisruptionBudgets** in the deploy plugin, so a node drain doesn't take every replica at once (`disruption max
  unavailable 1;`): small, but separate.
- **Probes for a `host`** with no web server, such as grid's workers: it would need a port of its own to answer them.

**Decided:**

1. **No default drain,** as today. The deploy plugin warns for a role with a public or service port whose server has
   no `drain`: the delay only matters where something routes to it, and a default would slow every console program's
   Ctrl+C.
2. **`Ending` fires 5 seconds before the deadline,** or halfway through `shutdown` if that's sooner.
   `shutdown 20 seconds hand back 8 seconds;` changes it.
3. **The word is `starting`,** to pair with `stopping`, which already means "as it stops, before the end". (`warmup`
   says what it's for, but not when it runs.)

### Relationships between tables: a design

**Status:** done: `foreign key` on required and optional columns, its checks, shape and migrations, and class lists
using it (see [plugins](plugins.md#foreign-keys)), and apps/tracker uses it. What's left for later is listed below.

**The problem.** A `database` declares keys and indexes, but not that one table's column refers to another's rows, so the
database accepts an issue whose project doesn't exist. apps/tracker (before this) checks for the project itself before adding an
issue, and another request can remove it between the check and the save. Nothing says what removing a project does to
its issues.

**What happens today,** from trying it with SQLite:

| Tried | Result |
|---|---|
| A record with a field of another table's type (`customer: Customer`) | Fails as the model is built: EF Core can't give a constructor a related row |
| A class with a list of another table's rows (`public mut orders: List<Order> = [];`) | Works with `Include`, and `EnsureCreated` makes a foreign key that **cascades**, which nothing in the program says. `piper db migrate` leaves the key out, so the two make different databases |
| A class with an optional related row (`customer: Customer?`) | Fails as the model is built: EF Core doesn't map an Option of a row |
| Joins (`db.Orders.Join(db.Customers, …)`) and `db.Orders.Any(o => o.customerId == c.id)` inside a query | Work, as SQL joins and `EXISTS`, on records, with newtype keys |
| EF Core's own foreign key, set up by hand between two records | Works, with newtype keys: a row with no parent is refused |
| The same with an optional column (`customerId: CustomerId?`) | Fails as the model is built: EF Core wants the column's type to be the key's |

So queries across tables are already there. What's missing is the constraint: declared, checked, and in the migrations.

**The proposal: `foreign key`, as SQL says it.**

```piper
database TrackerDb {
    table Projects: Project key id;
    table Issues: Issue key id index (projectId, status)
        foreign key projectId references Projects;
    table Comments: Comment key id
        foreign key issueId references Issues on delete cascade;
}
```

- **Several columns** go in parentheses, as `key`'s do: `foreign key (orderId, line) references OrderLines`. They refer
  to the other table's key, in its order. A table can refer to itself (`parentId references Issues`), and can be named
  before it's declared.
- **Removing a row others refer to is refused,** unless the declaration says otherwise: `on delete cascade` removes them
  too, and `on delete set null` clears their column, which must be optional. This is SQL's default, not EF Core's, which
  cascades from a required column: rows being deleted should be written down.
- **An index** on the columns comes with it, as EF Core adds, unless an `index` or the `key` already starts with them.

**Checked as it compiles:**

- The columns are the row type's, and the table referred to is this database's and has a `key`.
- Each column has its key column's type. With newtype keys, `foreign key projectId references Customers` is an error, as
  a `ProjectId` isn't a `CustomerId`.
- `on delete set null` needs optional columns.
- Cascades that make a cycle, or reach a table by two paths, are a warning: SQL Server refuses to make them.
- A table a [projection](plugins.md#projections-the-read-side) writes can't have one. Different actors' events are
  applied in no promised order, so a row can arrive before the one it refers to.

**The shape and migrations.** `TrackerDb.schema.json` records each table's foreign keys, and `piper db migrate` writes
them. EF Core's model differ already does this for a model with relationships. Alongside the release still running:

| Change | |
|---|---|
| a foreign key on a new table, or on a new optional column, which the old release leaves empty | compatible |
| a foreign key added to a column there already | **breaking**: the old release may add or remove rows it refuses |
| a foreign key removed | compatible |
| what `on delete` does changed | **breaking**: the old release's deletes do something else |

Rows already there may refer to nothing. All three databases refuse to add the constraint then, and the migration rolls
back. SQLite does it as the rows are copied into the table that replaces the old one, but doesn't say which foreign key
failed, so Piper's message names the table.

**Optional columns** need their own way in, as EF Core's model won't take them. Piper.Data adds the constraint as the
tables are made, by extending EF Core's model differ (tried: the table is right, and a row with no parent is refused).
It has two costs:

- That class is internal to EF Core, so an upgrade may change it. Piper.Data already depends on one internal, for
  nullable Options, and pins EF Core's version; its tests would show a break.
- EF Core doesn't know of the relationship, so it doesn't order a save by it. A parent and a child added in one
  `SaveChangesAsync` can be sent child first, and refused (tried). Save the parent first. A key the database numbers
  needs that anyway, as the child must be given it.

**Related rows in memory.**

- **Records don't get them.** A related row in a record would have to be loaded always, or be missing without saying so.
  The query says what it needs, joining into a record of its own: `db.Issues.Join(db.Projects, …, (i, p) => IssueLine(i.title, p.name))`.
- **A class's list keeps working,** and uses the declared foreign key: `Customer.orders` with
  `table Orders: Order key id foreign key customerId references Customers`. Without a declared one it's a warning, as it
  makes a cascading key that migrations don't have. A list that wasn't loaded looks like an empty one, which is EF Core's
  behaviour, and the docs should say so.
- **Not proposed:** loading as a field is read (lazy loading), which hides a query per row; and generated members such as
  `db.IssuesOf(project)`, which save little over `db.Issues.Where(i => i.projectId == project.id)`.

**In order:**

1. ~~`foreign key` on required columns~~, done: the clause, the checks, the model, the shape and its breaking changes,
   migrations, and class lists using it. Tested on SQLite, PostgreSQL and SQL Server.
2. ~~Optional columns, and `on delete set null`~~, done. Joins by an optional column needed work too: EF Core couldn't
   translate `Some(p.id)`, so Piper.Data rewrites `i.ownerId == Some(p.id)`, and a `Join` by them, to compare the values
   stored. A class's list can't be filled by one.
3. ~~apps/tracker uses it~~, done, with a migration for the databases it has (0002-foreign-keys). Its own check stays,
   for the "no such project" answer; the constraint covers the moment between the check and the save.

**Since done:** `LeftJoin` and `GroupJoin` by an optional column. A refused save as a typed error, and `unique`, have
[a design of their own](#refused-saves-and-unique-a-design).

**Decided:**

1. Removing a row others refer to is refused unless `on delete cascade` is written.
2. Adding a foreign key to an existing table is breaking, and needs `--accept-breaking`.
3. Records are joined in queries; only classes have lists of related rows.

### Refused saves and `unique`: a design

**Status:** agreed. Done: `unique` and `TrySaveChangesAsync` (see [plugins](plugins.md#a-refused-save)), and
apps/tracker uses both. What's left for later is listed below.

**The problem.** A database can refuse a save for reasons a program expects: a code that's taken, a project removed a
moment ago. Today that's a `DbUpdateException`, whose cause is another exception, different for each provider. A program
that wants to answer "that code is taken" has to know SQLite's error numbers, PostgreSQL's and SQL Server's. And a
`database` can't say that a column is unique: apps/tracker looks for a project's code before adding it, so two requests
at once can both find it free, and both add it.

**What happens today,** from trying each on SQLite, PostgreSQL and SQL Server, with unique indexes set up by hand:

| Tried | SQLite | PostgreSQL | SQL Server |
|---|---|---|---|
| A value or key that's taken | 2067, or 1555 for a key; names the columns | 23505; names the index | 2601, or 2627 for a key; names the index, only in the message |
| A row whose parent isn't there | 787; **doesn't say which foreign key** | 23503; names it | 547; names it, only in the message |
| Removing a row still referred to | 1811; doesn't say by what | 23503, as above | 547, as above |
| Updating or removing a row that's gone | `DbUpdateConcurrencyException` | the same | the same |
| Which row was refused, of several saved | that row | **every row sent with it** | every row sent with it |
| A taken value and a missing parent in one save | reports one | reports one | reported two |
| Two rows with None in a unique optional column | allowed | allowed | **refused**, as Piper's model is today |
| `web` when there's `WEB` (or `WEB` and a space) | allowed | allowed | **refused**, by its default collation |
| Two rows swapping their unique values in one save | refused | refused | refused |
| Carrying on in the same transaction after a refusal | works | works | works |

So the kind of refusal, the table and the columns can be known on all three, but not which row it was.

**`unique`, as SQL says it,** beside `key` and `index`:

```piper
database TrackerDb {
    table Projects: Project key id unique code;
    table Issues: Issue key id unique (projectId, title)
        foreign key projectId references Projects;
}
```

- **It's an index too,** so `unique code` replaces `index code`. Both on the same columns is a warning.
- **None is never a duplicate:** any number of rows can have no value in an optional column. SQL Server needs a filter on the
  index for that (`WHERE [code] IS NOT NULL`). EF Core adds one to a migration's index but not to `EnsureCreated`'s, as
  Piper.Data marks an Option's column nullable after EF Core has decided, so Piper.Data must add it. With several
  columns, a row with None in any of them is never a duplicate.
- **What counts as the same text is the database's to say,** as it is for `==` in a query. SQL Server ignores case by default.
- **Checked as it compiles:** the columns are the row type's, as for `index`. A table a
  [projection](plugins.md#projections-the-read-side) writes can't have one, as it can't have a foreign key: one actor can
  take what another gave up, and have its events applied first.

**`TrySaveChangesAsync`** (and `TrySaveChanges`) gives a `Result`: the number of rows written, or why the database
refused. `SaveChangesAsync` still throws, as in C#.

```piper
async fn AddProject(db: TrackerDb, request: NewProject) => Task<Result<Project, _>> {
    let project = Project(ProjectId(0), request.code, request.name.Trim());
    db.Projects.Add(project);
    match await db.TrySaveChangesAsync() {
        Ok(_) => Ok(project),
        Err(ProjectsCodeTaken) => Err(IssueError.Invalid($"There's already a project {request.code}.")),
        Err(other) => throw InvalidOperationException($"Not saved: {other}"),
    }
}
```

**The error is an enum of the database's own,** which the plugin writes from its declaration:

```piper
[Status(409)]
enum TrackerDbRefusal {
    ProjectsIdTaken, IssuesIdTaken,          // key
    ProjectsCodeTaken,                       // unique code
    IssuesProjectIdTitleTaken,               // unique (projectId, title)
    IssuesProjectIdMissing,                  // foreign key projectId: no such project
    ProjectsInUse(by: string),               // removing a project that Issues refers to
    [Status(404)] RowGone(table: string),    // updating or removing a row that isn't there
}
```

- **Why not one enum for every database,** `Duplicate(table: string, columns: string)`? A `match` would compare
  strings, so renaming a column would stop an arm matching, and nothing would say so. Here it's a compile error. It
  also has to be written into the program, as only a Piper enum can be matched exhaustively, and Piper.Data is C#.
- **It works with error sets:** `(await db.TrySaveChangesAsync())?` in a function returning `Result<T, _>` adds it to the
  set, and an endpoint answers 409 or 404. The response names the variant, and so the table and column. A public API
  should turn it into an error of its own, as `AddProject` does.
- **A table that doesn't declare its key** has `ProjectsKeyTaken`, as the plugin writes the enum before it knows the row's
  fields.
- **Two variants of one name** (`unique (a, bC)` and `unique (aB, c)`) are an error saying which clauses made them.

**What isn't an `Err`:**

- **Anything else still throws:** a lost connection, a timeout, text too long for its column, or a refusal by a
  constraint the declaration doesn't have. So does one by Piper's own tables, such as an outbox's.
- **Only one refusal is given,** even if there are more. Correct that one, and the next save may give another.

**After an `Err`** nothing from that save is kept, and the rows are still waiting, as they are when `SaveChangesAsync`
throws: saving again tries them again. Correct or remove them, or call `db.ChangeTracker.Clear()`. A transaction the
program began is still usable.

**How it tells,** in Piper.Data, tried as a prototype: the cases below gave the same answer on all three, and on a SQL
Server replying in German.

- **The kind** is from the provider's error number, read without referring to its package, as Piper.Data has none of them.
- **A taken value:** the index's or key's name is looked for in the message (on SQLite, its columns). The words around it
  are translated, but the name isn't.
- **A foreign key:** Piper.Data asks the database which parent is missing, or which table still refers to the row. SQLite
  doesn't say, and the others say whether it's a missing parent or one in use only in words that are translated. It's a query or a few, only after a
  refusal, and none when only one foreign key could have refused it. If another request has put things right by then, there's nothing to find, and the exception is thrown.
- **A row in use whose children are loaded** needs one more change. `Remove` itself throws an `InvalidOperationException`
  today, before any save. With EF Core's `CascadeDeleteTiming` set to `OnSaveChanges`, the save throws instead (tried),
  so `TrySaveChangesAsync` looks for those children first, and gives `ProjectsInUse`. EF Core has no public way to set that
  for every context, so Piper.Data replaces its state manager, which is internal, as its model differ is. It also means that children removed by `on delete cascade` are
  marked as removed when saving, rather than at `Remove`.

**The shape and migrations.** `TrackerDb.schema.json` records each table's `unique`s, and `piper db migrate` writes
them. Alongside the release still running:

| Change | |
|---|---|
| `unique` on a new table, or including a new optional column, which the old release leaves empty | compatible |
| `unique` on columns there already, even if they had an `index` | **breaking**: the old release may save a duplicate. Not if the key, or a `unique` it has, covers some of them |
| `unique` removed, or made an `index` | compatible |

All three databases refuse to make the index if there are duplicates already. The migration rolls back, and Piper's
message names the table and columns, with a query that finds them.

**In order:**

1. ~~`unique`~~, done: the clause, its checks, the model with SQL Server's filter, the shape and its breaking changes, and
   migrations. Tested on SQLite, PostgreSQL and SQL Server.
2. ~~`TrySaveChangesAsync` and the enum~~, done, for `unique`, `key`, foreign keys and rows that are gone. One program of
   every kind gives the same answers on all three, and on a SQL Server replying in German.
3. ~~apps/tracker uses both~~, done: `unique code` with a migration (0003-unique-project-codes), and `AddProject`,
   `AddIssue` and `AddComment` without the check before the save. Each removes the row refused, as the next save on the
   same database would otherwise try it again.

**Left for later:** `on conflict` (add or update in one statement); a unique index over only some rows (`unique code
where …`); ignoring case the same way on every database; and a row version, to refuse a change to a row that
someone else has changed, which has [a design of its own](#a-row-version-a-design).

**Decided:**

1. **`unique code`** rather than `unique index code`: shorter, and beside `key` it reads the same way.
2. **An enum per database,** with a variant for each constraint, rather than one enum holding names as strings.
3. **The name `TrySaveChangesAsync`:** it sits beside `SaveChangesAsync`, and `Try` is C#'s word for not throwing.
4. **`RowGone` is one of its errors,** though it's not a constraint: it's as expected as the others, and the caller has the same choice to make.
5. **`Remove` no longer throws** when children are loaded, by moving EF Core's cascade to the save, for every `database`.

### A row version: a design

**Status:** agreed. Done: `version`, its migrations and `IssuesChanged` (see [plugins](plugins.md#a-row-version)), and
apps/tracker uses it. What's left for later is listed below.

**The problem.** Two people open the same issue, both change it, and the second save silently replaces the first. No
constraint can refuse it, as each save is valid alone. It happens within one request too: apps/tracker's `Transition` reads
an issue, checks that its workflow allows the move, and saves. Two moves at once can both read `Open`, both be allowed, and
both be saved, each with its own `IssueChanged`.

EF Core's answer is a concurrency token, which each provider has its own kind of (SQL Server's `rowversion`, PostgreSQL's
`xmin`, nothing on SQLite). A `database` can't declare one.

**`version`, naming a field that counts the row's changes:**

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

- **An ordinary `int` or `long` field,** which Piper raises by one each time it saves a change to the row. It's the same on every
  database, and can be read, shown and sent to a client. A new row keeps the value it's made with, usually 0.
- **A change or removal is saved only if the row still has the version that was read.** EF Core adds it to the
  statement (`WHERE id = 5 AND revision = 3`), so there's no moment between a check and the save, and no lock.
- **Only a real change counts:** setting a field to the value it had saves nothing, and the version stays.
- **Checked as it compiles:** the field is the row type's, `int` or `long`, not optional, and not in the `key`. A table has
  one at most. A table a [projection](plugins.md#projections-the-read-side) writes can't have one, as only the projection
  changes it.

**The refusal** is one more variant of [the database's enum](#refused-saves-and-unique-a-design), `IssuesChanged`, a 409:

```piper
match await db.TrySaveChangesAsync() {
    Ok(_) => Ok(issue),
    Err(IssuesChanged) => Err(IssueError.Changed(id)),     // someone else got there first
    Err(other) => throw InvalidOperationException($"Not saved: {other}"),
}
```

- **`RowGone` stays apart:** if the row isn't there at all, that's the answer. Telling them apart takes one query, only after
  a refusal.
- **`SaveChangesAsync` throws** `DbUpdateConcurrencyException`, as in C#.
- **Nothing from a refused save is kept,** including other rows and an outbox's messages.
- **Trying again needs the row read again.** The one in memory still has the old version, so saving it again is refused
  again: `await db.Entry(issue).ReloadAsync()`, or `db.ChangeTracker.Clear()` and start over.

**Between requests,** the client sends back the version it was shown. That needs nothing new:

```piper
let Some(issue) = await FindIssue(db, id) else { return Err(IssueError.NoIssue(id)); };
if issue.revision != request.revision { return Err(IssueError.Changed(id)); }
issue.title = request.title;      // and the save covers the moment since it was read
```

A whole row sent back can go to `db.Issues.Update(issue)`, which compares the version it carries.

**What was tried,** as an EF Core prototype on SQLite, PostgreSQL and SQL Server, with the same results on all three:

| Tried | Result |
|---|---|
| Two edits of one row, each read before the other saved | the second is refused |
| `Update` with a row carrying an old version, then the current one | refused, then saved |
| Removing a row that's been changed | refused |
| Changing a row that's gone | refused, and a query finds it gone |
| Three rows changed in one save, one of them out of date | refused, naming that row; none kept |
| Two saves of one row in a transaction | both saved, raising it by two |
| Removing a row whose loaded child someone else changed, with `on delete cascade` | refused, for the child |
| 80 edits by eight writers at once, trying again when refused (not on SQLite) | all 80 kept, and the version is 80 |
| `ExecuteUpdate` | **the version isn't raised** |

**Where it's raised:** in the state manager Piper.Data already gives EF Core. An interceptor was tried first, but EF Core
doesn't tell it that a save failed this way, so the row in memory kept a version that was never saved. The state manager
puts it back.

**What it doesn't cover:**

- **Changes that don't go through a save:** `ExecuteUpdate`, SQL of your own and other programs. They must raise the version
  themselves (`.SetProperty(i => i.revision, i => i.revision + 1)`), or an edit under way won't see their change.
- **What the database does itself:** `on delete set null` clearing a column doesn't raise the version, and `on delete cascade`
  removes rows that aren't loaded whatever their version.
- **Other rows:** adding a comment doesn't raise its issue's version.

**The shape and migrations.** `TrackerDb.schema.json` records each table's `version`. Alongside the release still running:

| Change | |
|---|---|
| `version` on a new table | compatible |
| `version` on a table there already, whether its field is new or not | **breaking**: the old release changes rows without raising it, so its changes can be overwritten unseen |
| `version` removed, keeping the field | **breaking**: the new release stops raising it, so the old one can overwrite its changes unseen |

Expanding then contracting doesn't help here, as the version protects only once every writer raises it. So it takes
`--accept-breaking`. Until the old release stops, its saves can overwrite others unseen, as they do today, so it
leaves nothing worse than it was. A new field is required, so a row the old release adds must get
a value too. Tested: both it and the rows there already start at 0.

**In order:**

1. ~~`version`~~, done: the clause, its checks, the model, raising it, the shape and its breaking changes, and migrations.
   A `version` that's `mut` is a warning too, as EF Core ignores a value assigned to it when it compares. Tested on all three databases, with rows there before the migration and rows added by the old release after it.
2. ~~`IssuesChanged`~~ from `TrySaveChangesAsync`, apart from `RowGone`, done. The program of every kind of refusal has it too,
   with the same answers on all three, and on a SQL Server replying in German.
3. ~~apps/tracker uses it~~, done: a `revision` on issues, with a migration (0004-issues-revision), and `Transition` answering
   409 when two moves race. A test has two moves read the same issue, and checks that one is saved and one `IssueChanged`
   is there to send. Before, both were saved. The API doesn't give the revision out, as it has no way to edit an issue's text yet.

**Left for later:** a warning for an `ExecuteUpdate` on a table with a `version` that doesn't raise it; and `ETag` and
`If-Match` from it in the web plugin, so HTTP's own way of saying this works without a field in each request.

**Decided:**

1. **A number Piper raises,** rather than each database's own kind. SQLite has none, and PostgreSQL's changes when a database is
   restored from a dump. The cost is that a change made outside a save must raise it itself.
2. **A field you declare,** rather than a hidden column. A hidden one would catch races within a request, but a client couldn't
   send it back, which is the case with two people.
3. **The word `version`,** followed by the field, as `key id` is. EF Core's words are `IsRowVersion` and
   `IsConcurrencyToken`; the first is SQL Server's own kind, which this isn't.
4. **A variant for each table,** `IssuesChanged`, rather than `RowChanged(table)`. It's what `ProjectsCodeTaken` does, and only
   tables with a `version` have one, so a `match` has no arm that can't happen.
5. **Removing checks it too.** Someone removing an issue may not have seen what was just written in it. A program
   that doesn't mind can use `ExecuteDelete`.

### A row that may be missing: a design

**Status:** agreed. What is done is marked in the order below.

**The problem.** `LeftJoin` keeps the issues with no owner, and gives its lambda a person who isn't there. Piper types that
person as a `Person`, so nothing says to check, and the null gets into a language that has none:

```piper
db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => Row(i.title, p.name))
```

And there was no good way to check. In a query, `??` and `?.` were errors on any optional (PIP0397), so a query couldn't say
`i.assignee ?? "nobody"` either.

**What happened,** when the row was missing:

| Tried | Result |
|---|---|
| `p.name`, in memory | `NullReferenceException` |
| `p.name`, in a query | a null `string`, which throws wherever it's first used |
| `p.id`, in a query | `Nullable object must have a value` |
| `Some(p.name)`, in a query | **`Some` with a null inside it** |
| `p` itself, in a record | a null `Person`, as above |
| `db.People.FirstOrDefault(…)`, in a query | None, as it should be |

**The row is optional,** so what's written is what it means:

```piper
db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => Row(i.title, p?.name ?? "nobody"))
```

`p` is a `Person?`, `p.name` is an error saying to use `?.`, and `p?.name` is a `string?`. `RightJoin` does the same for its first row.
It's so in memory and in a query.

**How the compiler knows:** .NET says so. `LeftJoin`'s lambda is declared to take a `TInner?`, and Piper didn't read that
mark on a lambda's parameter, though it did on a method's result (which is why `FirstOrDefault` is right). The rule is: when a
method marks its own type parameter with `?` in a lambda's parameter, that parameter is optional. Of the 2,627 `Func` and
`Action` parameters in .NET, ASP.NET Core and EF Core, 99 are given something that may be null. By this rule 18 change:
`LeftJoin` and `RightJoin` (12), and three methods meant for generated code or EF Core itself. The rest are mostly
an `object?` state or key, and stay as they are.

**`??` and `?.` in a query,** on any optional: a row that may be missing, or an optional column.

| Piper | SQL |
|---|---|
| `p?.name ?? "nobody"` | `CASE WHEN p.id IS NULL THEN 'nobody' ELSE p.name END` |
| `i.assignee ?? "nobody"` | `CASE WHEN i.assignee IS NOT NULL THEN i.assignee ELSE 'nobody' END` |
| `(i.points ?? 0) > 7` | the same in a `WHERE` |
| `i.assignee?.StartsWith("a") ?? false` | `… LIKE 'a%'` |
| `p?.email`, an optional column of a row that may be missing | both are checked, and it's a `string?`, not a `string??` |
| `p == None` | `p.id IS NULL` |

- **The compiler writes a plain condition,** as a tree can't hold `?.`, in C# either: `p == null ? "nobody" : p.name` for a
  row, and `i.assignee.IsSome ? i.assignee.Value : "nobody"` for an optional. A provider that knows nothing of
  Piper can read the first.
- **Piper.Data tells EF Core what `IsSome` and `Value` of an optional column are,** with a member translator, which is part of its
  public API. `Value` is the column itself, as the type it holds: otherwise EF Core uses the column's converter for the text beside
  it, and fails. The prototype used a `CAST` for that, which isn't needed. An index doesn't help a `CASE`, so to find rows
  `i.assignee == Some("ada")` is still the way to write it.
- **`match` and `is Some(p)`** stay errors in a query. The message will say to use `?.` and `??`.

**What was tried,** as an EF Core prototype on SQLite, PostgreSQL and SQL Server: 31 queries of these shapes, with the same results
on all three. They cover a row's own columns, its optional ones, the whole row, `Where`, `OrderBy`, `GroupBy`, `Sum`, `RightJoin` and
`DefaultIfEmpty`, on `string` and `int` columns. Newtype and enum columns, and comparing an optional made by `?.`
(`i.assignee?.Trim() == wanted`), weren't tried, and work now that it's built.

**What it doesn't cover:**

- **A join to values rather than rows,** `LeftJoin(db.People.Select(p => p.id), …)`. A missing `int` is 0 in .NET, and can't be told from a
  real 0; in a query it can also throw (`Nullable object must have a value`). The mark means nothing for a value type, so it can't
  be optional. It's a warning (PIP0427), saying to join the rows. Joining to optionals is fine, as a missing one is None.
- **`DefaultIfEmpty()`,** the older way to write a left join, gives a sequence with a null in it. That's a mark inside a
  result's type, which would need every element converted. It's a warning (PIP0428), saying to use `LeftJoin` or to give the
  default. With value types it's fine, and isn't warned of.

**It's a breaking change.** `p.name` in a `LeftJoin` stops compiling, as does a function passed by name that takes a
`Person`. The error says to write `?.`. No app or sample here uses either join. The code that breaks is code that
throws, or gives a null, once a row is missing.

**In order:**

1. ~~`??` and `?.` in queries~~, done, in the compiler and Piper.Data: in `Select`, `Where`, `OrderBy`, `GroupBy` and `Sum`, compared,
   and in compiled queries. Tested on SQLite, PostgreSQL and SQL Server.
2. ~~`LeftJoin`'s and `RightJoin`'s row is optional~~, done, in memory and in queries, and `RightJoin` by an optional column.
   A function kept in a variable can't be passed for the lambda, as its type is a delegate given the row itself. A
   mistake inside any lambda whose result decides a call's type is now reported as itself, where it was "No overload".
3. ~~The two warnings~~, done: PIP0427 and PIP0428. The first is only for a value from a sequence the method is given, as
   the three marked methods that aren't joins are given a state, which isn't missing.

**Left for later:** reading the mark inside a result's type, which would make `DefaultIfEmpty()` right rather than warned
of; `match` on an optional in a query; and `ExecuteUpdate` setting an optional column from a row's own value.

**Decided:**

1. **Read .NET's mark,** by the rule above, rather than a list of methods Piper knows. A library's own left join is then
   right too.
2. **An error at once,** rather than a warning for a release first. What it stops is a crash.
3. **`??` and `?.` on every optional in a query,** rather than only a missing row. It's little more work, and
   `i.assignee ?? "nobody"` is wanted more often.
4. **A warning for a join to values,** rather than leaving 0 unsaid.
5. **A warning for `DefaultIfEmpty()`** on rows, rather than leaving it until it can be made right.

### Checking a `services` block: a design

**Status:** agreed. What is done is marked in the order below.

**The problem.** A `server` and a `host` are checked, as they compile, for a service nothing registers, a singleton that keeps a
scoped service, and a service that needs itself. A `services` block used without either isn't, though it's the same words:

```piper
class Session() { }
class Cache(session: Session) { }

services AppServices {
    scoped Session;
    singleton Cache;                 // keeps the first scope's Session for every other
}

fn Main() {
    let provider = AppServices(ServiceCollection()).BuildServiceProvider();
    let cache = provider.GetRequiredService<Cache>();
}
```

**What happens as it runs,** with .NET 10's container, for a provider built as above:

| Mistake | `BuildServiceProvider()` | Asked for | With `ValidateOnBuild` and `ValidateScopes` |
|---|---|---|---|
| A class takes a service nothing registers | fine | throws | throws as it's built |
| A service needs itself | fine | throws | throws as it's built |
| A singleton takes a scoped service | fine | **works, with one instance shared by every scope** | throws as it's built |

The last is the worst, as nothing ever says so. The first two show an important difference from a server: **services are made only
when asked for,** so one that can't be made does no harm until then.

**A block on its own can't be told what's missing.** It's often part of a whole: samples/webapp's is passed `builder.Services`, which
has more in it, and a library's leaves services for the program to register. A cycle or a kept scoped service is different: if
both ends are in the block, it's wrong wherever it's used. So there are two checks, in two places.

**1. In the block: cycles, and singletons that keep a scoped service.** An error at the registration, whoever uses the block:

> Cache is a singleton, but takes Session, which is scoped: it would keep the first scope's for every other.

If a `server` uses the block, the mistake is reported here and not again at the server, which reports only what takes both to go
wrong (a singleton of its own taking the block's scoped service). It's the better place to be told: at the line to change.

**2. Where a provider is built: what's missing.** At `BuildServiceProvider()`, when the same function makes the
`ServiceCollection()`, everything registered can be seen: the blocks it's passed to, the program's own functions, and .NET's `Add…`
methods. Then:

- **`provider.GetRequiredService<Reminder>()` in that function,** where `Reminder`, or something it needs, isn't registered, is an
  error at the call. It can only throw.
- **Another registered class that needs a missing service** is a warning at `BuildServiceProvider()`, as it only fails if it's asked
  for somewhere else.
- **In a `test`,** only the first. A test may well build part of a program's services, for the one it's testing.

A function given its `IServiceCollection` isn't checked, as what's in it already can't be seen. As in a server, only the program's
own classes, traits and records are looked for, and where a registration could be out of sight an error becomes a warning.

**What it doesn't cover:**

- **A factory's needs,** `singleton Cache = provider => Cache(provider.GetRequiredService<Session>())`, as in a server.
- **`GetService<T>()`,** which gives a `T?`: None is an answer, not a mistake.
- **A scoped service asked for from the provider itself** rather than a scope: `provider.GetRequiredService<Session>()`. .NET gives one
  instance for the whole program unless it's told to validate scopes. A small console program may mean that.
- **Two providers built in one function** are checked as one, so what one lacks isn't reported if the other has it.

**How it fits.** Both use the code the `server` and `host` share (`plugins/Shared/ServiceChecks.cs`), called from the services
plugin's `Analyze`. A server checks each block it uses by itself first, and leaves out what that finds, so a mistake is reported once, and where it's
written.
Neither needs a change to the compiler.

**In order:**

1. ~~In the block~~, done, with the server and host no longer repeating it.
2. ~~Where a provider is built~~, done. Where a registration could be out of sight, a class that isn't asked for there isn't warned
   of either, as both would be guesses. A cycle or a kept scoped service that takes two blocks isn't reported here, only by a
   `server` or `host`.

**Decided:**

1. **An error in the block** for a cycle and a kept scoped service, though .NET lets the second run, as a `server`
   does. A program that means it can make the scoped service a singleton, which is what it has.
2. **Reported at the block, not the server using it.** It moves the message from where it was.
3. **What's missing: an error only where it's asked for,** and a warning otherwise, rather than an error for both, as in a
   `server`, where every handler is certain to ask.
4. **Tests are checked only for what they ask for.**
5. **A scoped service from the provider itself is left alone,** for now. A warning would be right for a program that
   makes scopes, and noise for one that doesn't.

### More ways to register a service: a design

**Status:** agreed, and done.

**The problem.** A `services` block, `server` or `host` registered one implementation of one type at a time. .NET's container does three
more things that programs commonly use, and none can be said here: several implementations of one service, services told apart by a
key, and one registration for a generic type whatever its arguments. A program can register the first two by hand, but then Piper's
checks don't understand them.

**What happened,** registering them by hand, with .NET 10's container:

| Tried | Result |
|---|---|
| `Handler` registered twice, a class takes `IEnumerable<Handler>` | it gets both, in the order registered |
| the same, and a class takes a plain `Handler` | it gets **the last one registered,** without a word |
| a handler that needs, in turn, what takes them all | "A circular dependency was detected" as it runs; **not reported** by Piper |
| a singleton takes `IEnumerable<Handler>`, and a handler is scoped | it keeps the first scope's; **not reported** by Piper |
| any singleton taking an `IEnumerable<Handler>` | a **false warning** that two threads could change it at once |
| `class Shop([FromKeyedServices("fast")] cache: Cache)`, with the right key | **throws:** Piper drops the attribute, which it keeps on a record |
| a mistyped key | throws as it runs; not reported |
| `typeof(Repository<>)`, which .NET needs to register an open generic | a compile error: Piper has no such type |

**1. Several implementations: `many`.**

```piper
services AppServices {
    singleton many Handler => AuditHandler;
    singleton many Handler => MailHandler;
    singleton Bus;                              // class Bus(handlers: IEnumerable<Handler>)
}
```

- **The word keeps today's check.** Registering a service twice without it is still an error, as it's usually a mistake. One service
  registered both with and without `many` is an error too.
- **A class taking a plain `Handler` is an error:** `Handler has several implementations, so take an IEnumerable<Handler>`. .NET would give
  the last registered, so moving a line would change what the program does.
- **They can come from several blocks,** so each part of a program can add its own.
- **The checks follow it.** What takes an `IEnumerable<Handler>` needs everything each handler needs: for what's missing, for a singleton
  keeping a scoped service, and for a cycle. Taking one when no `many Handler` is registered isn't reported, as having none is an answer.
- **The false warning goes:** what .NET injects is never changed, so it's what's in it that has to be safe to share.

**2. Keyed services.**

```piper
services AppServices {
    singleton Cache["fast"] => MemoryCache;
    singleton Cache["big"] => DiskCache;
    singleton Shop;                             // class Shop([FromKeyedServices("fast")] cache: Cache)
}
```

- **Taken as in .NET,** with its own attribute on a class's or a handler's parameter, or `provider.GetRequiredKeyedService<Cache>("fast")`.
- **A key is a constant `string`,** written out or a `const`, so it can be checked: `No Cache is registered as "fats"; there are "big" and
  "fast"`. The same key twice for a service is an error.
- **A keyed service isn't a plain one.** Taking a `Cache` with no key, when all have keys, is an error that lists them.
- A worker's or hook's parameters are found by Piper.Hosting itself, which has to learn the attribute.

**3. Open generics.**

```piper
services AppServices {
    scoped Repository<> => SqlRepository<>;     // any Repository<T> is a SqlRepository<T>
}
```

- **`Repository<>` is C#'s,** with a comma for each further argument (`Map<,>`). It's a type only in `typeof(…)` and a registration.
- **Checked as it compiles:** `SqlRepository<T>` has to be a `Repository<T>`, with the same parameters in the same order. .NET takes two
  plain `Type`s, and finds out as it runs.
- **The checks follow it.** A class taking a `Repository<Order>` has one, made as a `SqlRepository<Order>`, whose own needs are followed.
- **A trait bound is checked too.** .NET doesn't know Piper's, so it would make a `Bound<int>` of a `class Bound<T: Named>`.

All three are for a `server` and `host` too, which read registrations with the same code.

**Found on the way.** A `server` or `host` that registered the same service twice in its own clauses said nothing, though a `services`
block refused. It refuses too now. One that registers what a block it uses already does is replacing it, and stays allowed.

**What it doesn't cover:** `TryAdd…`, a service wrapped by another of the same type (a decorator), and `many` or an open generic with a
key.

**In order:**

1. ~~An attribute on a class's parameter reaches .NET~~, done: a bug whatever else is done, and keyed services need it. So do those
   on its other constructors', an indexer's and a local function's parameters. Each was dropped without being checked.
2. ~~`many`~~, done, with the checks following `IEnumerable<…>`, and a service registered twice in a `server` or `host`. A program that
   builds its own provider is checked too: `GetRequiredService<Handler>()` is an error, and `GetServices<Handler>()` is what to ask for.
3. ~~Keyed services~~, done. A lambda's parameters couldn't have attributes, which a handler's need, so now they can.
4. ~~`typeof(Repository<>)` in the compiler, then open generics~~, done. Open generics registered by hand are read as well, so they no
   longer turn a `server`'s errors into warnings.

**Decided:**

1. **`many` after the lifetime,** a line for each: `singleton many Handler => AuditHandler;`. A list,
   `singleton Handler => [AuditHandler, MailHandler];`, is shorter but keeps them all in one block, with one lifetime.
2. **A plain `Handler` is an error when there are `many`,** though .NET gives the last, as what a program does shouldn't
   depend on the order it's written in.
3. **.NET's attribute to take a keyed service,** rather than new syntax. It's what C# programmers know, and ASP.NET
   Core reads it on an endpoint's handler already.
4. **Only constant `string` keys.** .NET takes any object, but a key that isn't constant can't be checked.
5. **The same service twice in a `server` or `host` is an error,** as in a block. It could break a program that has
   one, where the first line does nothing today.

## Cloud and distributed

**Provider agnostic, always.** Every cloud-type service (secrets, queues, storage, event stores, functions, telemetry
backends) is defined by a trait or interface describing what it does, and the app assigns the implementation:
registered as a service, passed to `Spawn`, chosen by configuration at startup. A provider (Azure, AWS, Google Cloud, a
self-hosted broker) is an adapter or a package the app brings, never part of the language or a plugin's shape, so a
program moves between providers by changing its configuration, not its code. **And every one has a local
implementation** (in memory, a local file or database, a local container), so a program runs and is tested on a
developer's machine with no cloud at all. What's built so far follows this:

| Service | The abstraction | Local | Cloud, chosen at startup |
|---|---|---|---|
| Secrets and configuration | .NET's configuration sources (`sources`) | appsettings.json, the environment, files | Azure Key Vault, AWS Secrets Manager, GCP Secret Manager, HashiCorp Vault |
| Persisted actors' events | `IEventStore`, chosen by `Events:Provider` | `memory`; `sqlite` | `sqlserver` (Azure SQL, Amazon RDS), `postgres` (Amazon RDS and Aurora, Cloud SQL, Azure's) |
| Cluster membership | `IClusterMembership`, chosen by `Cluster:Provider` | `memory`; `static` (seed nodes); `sqlite` | `postgres`, `sqlserver` (leases in a database the nodes share) |
| Telemetry | OpenTelemetry's protocol (OTLP) | nothing, or Aspire's dashboard | any OTLP backend (Azure Monitor, AWS X-Ray, Google Cloud Trace, Jaeger) |
| Feature flags | `IFeatureFlags`, chosen by `Features:Provider` | `config` (the section's values) | any OpenFeature provider (the openfeature plugin) |
| Distributed locks | `IDistributedLocks`, chosen by `Locks:Provider` | `memory` | `postgres`, `sqlserver`, `sqlite` (leases in a database the processes share) |
| Remote actors' transport | `IActorTransport`, chosen by `Actors:Provider` | `memory` | `http` (HTTP/2 on Kestrel, built in); `proto` (Proto.Actor's gRPC, with the proto-actor plugin) |

The choice is made by Piper.Runtime's provider registry (see [plugins](plugins.md#providers-chosen-by-configuration)):
a service's providers by name, the local one built in, others registered by the plugins a program brings, chosen by
the configuration's `Provider` at startup, with a server's or host's `provider` clause. Code takes the service as a
value, so nothing depends on dependency injection. Planned services start the same way: the messaging plugin's
transport trait, with an in-memory transport first and brokers as registered providers.

What [apps/stock](../apps/stock/README.md) and [apps/grid](../apps/grid/README.md) wrote by hand, running as pods in
Kubernetes, that the language or its plugins could provide. They also raise the priority of what's planned above:
health checks (both apps hand-write `/healthz`), graceful shutdown (a deleted grid pod abandons its chunk rather than
finishing it), container publishing, and hosted workers; and of actor clustering (see the remote actors plugin in
[plugins.md](plugins.md)). In the order they'd best be done:

1. **Checking message compatibility at compile time.** The remote actors plugin needs every node to run the same
   program, but a rolling update (how Kubernetes deploys, as the stock app's redeploys did) always has old and new pods
   talking for a while. A message that gains a required field, renames one or changes a field's type breaks them
   mid-rollout. Piper knows every message type, so `piper build` could keep their shapes in a checked-in file and report
   breaking changes against it: a field removed or retyped, a new field without a default, a handler removed. The same
   check suits records sent as JSON by an API. Cheap, and a check only the compiler is placed to make.
   ~~**For an `api`**~~, done: its shape is recorded in `Name.shape.json` and each change checked against it (see
   [plugins](plugins.md#api-an-apis-shape-and-a-typed-client)), through the compiler's `WireShapes`, which
   `PluginAnalysis.CheckWireShape` gives any plugin. Still to come:
   - ~~the remote actors plugin's messages and replies~~, done: each actor's in `Name.shape.json` (apps/stock and
     apps/grid record theirs);
   - ~~`requires` tightened on a record callers send~~, done: each type's conditions are recorded, and one added to a
     type callers send is breaking unless one it had implies it (`stars > 0` for `stars >= 1`), as is one dropped from
     a type they read (their constructor still checks it);
   - ~~generic records~~, done: a generic type's type parameters are recorded, and its fields compared by each one's
     place, so renaming `T` isn't a break and swapping `Pair<A, B>` to `Pair<B, A>` is. A shape records its `format`
     (2): one recorded before has neither, so its conditions aren't compared;
   - ~~a server answering clients of more than one shape (versioned routes)~~, done: see
     [an api's versions](#an-apis-versions-a-design). So nothing here is still to come.
2. **Tracing through actors** (OpenTelemetry). The stock and grid apps needed hand-built dashboards and `servedBy`
   fields to see which node did what. The plugin generates each remote message's envelope, so it can carry the trace
   context: one request becomes one trace through HTTP, node A and the product actor on node B, with handler times and
   mailbox depth as metrics. Locally, .NET Aspire's dashboard shows them with no setup.
   ~~Done~~, mostly: a message carries its sender's trace in its headers, and each handler runs in a span
   continuing it, timed as `piper.actor.handler.duration` (Piper.Actors.Remote, on .NET's `Activity` and `Meter`). The
   new `telemetry` plugin's `telemetry;` (in a `server` or `host`) exports traces, metrics and logs over OTLP;
   apps/stock and apps/grid use it, and a request to stock is one trace through HTTP, the warehouse and the product.
   Since done too, so nothing here is still to come:
   - ~~mailbox depth, and spans for sends too (Producer and Client)~~, done: each tell is sent in a Producer span
     (`Back.Note send`) and each ask in a Client span (`Back.Where ask`, failed if the ask is), which the handler's
     continues, so a tell never handled still shows; `piper.actor.mailbox.depth` counts the messages waiting, by actor;
   - ~~a grid chunk as a trace of its own~~, done: a program's own spans come from Piper.Runtime's `PiperTracing`
     (the `Piper.App` source, which `telemetry;` exports), and `PiperTracing.StartTrace` begins a trace of its own,
     linked to the current span. Each grid chunk is one, from the worker's simulation to the coordinator handling its
     result. Not linked to its lending: the coordinator's answer to `Take` doesn't carry its trace, and the worker's
     ask is between polls, in no span of its own. That needs a reply's headers given back to the asker;
   - ~~leaving health probes (`/healthz`, `/ready`) out of the traces~~, done: a server's `health` and `ready`
     endpoints mark their requests' spans not recorded, and leave ASP.NET Core's request metrics, so it works with any
     OpenTelemetry setup, not only `telemetry;`'s;
   - ~~`log.Info($"…")` as structured logs with named fields~~, done (see structured logging, below).
3. **Actors that keep their state** (event sourcing). Both apps lose their state when a pod restarts: stock's counts,
   grid's jobs. Actors' handlers already take commands, so an actor could declare its events, save each as it's handled,
   and replay them when it starts:

   ```piper
   actor Product(sku: string) persisted {
       event Received(quantity: int) { onHand += quantity; }
       on Receive(quantity: int) => Level { emit Received(quantity); … }
   }
   ```

   The compiler can check that every event changes state, and that replaying needs nothing but the events. It would be
   stored through the data plugin. ~~The language part~~ is done, in both actor plugins
   (`persisted by sku`, `event`, `emit`; see [plugins](plugins.md#keeping-state-persisted-actors)), with an in-memory
   store and checks that state changes only through events, and so is ~~a durable store~~ (Piper.Data's
   `DatabaseEventStore`, through EF Core), and ~~stock using it~~ (each product persisted, its node's events in a SQLite
   file on the pod's own volume), ~~grid's jobs~~ (with `transient` state, for what isn't worth keeping) and
   ~~snapshots for long streams~~ (`snapshot every 100;`), and so is ~~clustering~~, on Piper's own actor runtime
   (Piper.Actors.Remote, which replaced Proto.Actor so the runtime owns its scheduling and network, as deterministic
   simulation in item 6 needs): `Cluster.JoinAsync`, a membership provider (`memory`, `static` seeds), pings between
   the nodes over their transport, owners by rendezvous hashing, actors started on their owner as messages arrive
   (`Product.InCluster(node, sku)`, `Product.HostInCluster(…)`) and moved as members change, with the store refusing a
   second writer while nodes disagree (see [plugins](plugins.md#clusters-actors-shared-out-among-nodes-moving-as-they-come-and-go)).
   apps/stock uses it, its products' events in PostgreSQL the nodes share, with no `hash % count` or fixed node list.
   Still to come:
   - ~~membership through leases in the shared database~~, done (the data plugin's `DatabaseClusterMembership`:
     `Cluster:Provider` `postgres`, `sqlite` or `sqlserver`), which apps/stock uses, so its pods are a Deployment with
     no list of nodes; still to come, Kubernetes' endpoints, for nodes with no shared database;
   - ~~tells to an actor that's moving are lost~~, done: passed on to the owner, held while their actor can't start
     (`ClusterOptions.HoldTells`), and those in a moving actor's mailbox go with it; a node leaving waits for the
     others to answer. Still at most once for a node that crashes;
   - placement beyond hashing: keeping an actor near what it uses, or on a node with room;
   - ~~**singletons**~~, done (`Scheduler.HostSingleton(cluster, …)`, `Scheduler.Singleton(node)`, the owner asking the
     others to let go first), and so is ~~the distributed lock~~ (Piper.Runtime's `IDistributedLocks`, see
     [plugins](plugins.md#distributed-locks): `await locks.Lock("nightly-report", 30s)`, held with `using`, renewed
     while held, with a fencing token and `Lost`; `memory` locally, leases in the shared database with the data plugin).
     Not on the cluster, as first written: a service chosen by configuration, as the others are, so a program with no
     cluster can use one too. As written: one instance of an actor in the whole cluster (a scheduler, a coordinator such as apps/grid's),
     started on its owner and moved as members change, as keyed actors already are, with the store's single writer
     keeping two nodes from running it while they disagree. Most needs for leader election are this, so no consensus
     algorithm (Raft, Paxos) is planned. A distributed lock (`await cluster.Lock("nightly-report", lease: 30s)`, held
     with `using`) could come from the same leases membership already keeps in the shared database;
   - **projections, the read side** (CQRS). An actor's events answer questions about one actor; "every product low
     on stock" needs them across all of them. A `projection` would consume a persisted actor type's events from the
     `IEventStore` and keep a view, a table through the data plugin, remembering how far it has read, so it resumes
     after a restart and can be rebuilt from the start when its code changes:

     ```piper
     projection LowStock from Product into StockDb {
         on Received(quantity) { … }        // `this` is the actor's key; update the view's rows
         on Sold(quantity) { … }
     }
     ```

     The compiler checks it handles each of the actor's events (or says which it ignores), and the events' recorded
     shapes cover it during a rollout. A view lags its events, so reading it is eventually consistent; one that must
     be current asks the actor instead. In simulated tests, projections run on the simulated clock like everything else.
     Designed below: [projections](#projections-the-read-side-a-design).
4. **Failure policies.** The same patterns were written by hand several times: stock retries once after a dead letter,
   grid lends chunks with a lease and ignores late results, the tracker retries its webhook (with `[Retry]`). The
   aspects plugin could add `[Timeout]` and `[CircuitBreaker]` beside `[Retry]`, and asks to remote actors take the
   same policies. And supervision, as Erlang's: an actor that throws is restarted by a policy its parent declares
   (restart it, restart its siblings too, or give up after so many failures in a minute), rather than each handler
   catching what it can; deterministic simulation (item 6) tests the policies.
   ~~`[Timeout]` and `[CircuitBreaker]`~~ are done (the aspects plugin, on Piper.Runtime's PiperPolicies), and so are
   ~~failure policies for actors~~: `on failure resume|rollback|restart [n per minute]|stop;` (see
   [plugins](plugins.md#actor-the-actor-model)), with `rollback` and `restart` checked to keep only immutable state.
   Still to come:
   - supervision trees (a `supervisor` owning child actors, restarting one or all of them), once something needs a
     hierarchy; Piper's actors have no parent yet;
   - `restart` recovering the actor's last state rather than starting empty, once actors keep their state (item 3);
   - ~~asks to remote actors taking `[Retry]`, `[Timeout]` and `[CircuitBreaker]` as functions do~~, done, with
     `[Bulkhead]` too, in both actor plugins (see [plugins](plugins.md#actor-the-actor-model)): on an ask's handler,
     applied where it's asked, wrapping each other in one order whatever order they're written in;
   - ~~**`[Bulkhead(max, queue)]`**~~, done, for functions and asks. As written: at most `max` calls running at once, up to `queue` more waiting, and
     the rest refused at once, so one slow dependency can't take every thread or connection a service has. On
     PiperPolicies as the others are, shared by every caller of the function (or named, `[Bulkhead("payments", 10)]`,
     to share one between functions), and for remote asks too. A refusal is a transient error (see
     [transient errors](#language)), so a `[Retry]` outside it may try again later.
5. **An outbox, and queues.** The tracker tells its webhook after saving a change; if the process dies in between, the
   notification is lost. An outbox writes the message in the change's own transaction and sends it afterwards, so it
   can't be lost, which suits the data plugin. ~~The outbox~~ is done (the messaging plugin's, with the data plugin's
   `outbox;`), and apps/tracker's webhook uses it. A queue plugin would give jobs that must survive a restart somewhere to
   live, as the grid's README suggests for long ones: see [the messaging plugin](#a-messaging-plugin) below.
6. **Testing distributed programs.** Both apps wrote their own `StartCluster` and `StopCluster`, and the grid's
   "vanished worker" test was put together by hand. A test helper could give a cluster in one process, with faults to
   inject: stop a node, drop or delay messages to one, split the network. Property-based tests (above) suit it, with
   the faults among the generated inputs. ~~The helper~~ is done: Piper.Actors.Remote's `PiperCluster` (see
   [plugins](plugins.md#testing-a-cluster-in-one-process)), which stock's and grid's tests use. Still to come: faults as
   generated inputs, and the rest of deterministic simulation (below).

   **Deterministic simulation** goes further, as FoundationDB and TigerBeetle test themselves, but built in: the whole
   cluster (actors, remote actors, messaging, timers) runs in one process on one thread, with a simulated clock and
   network, and every choice the run makes (which message is delivered next, which is dropped, delayed or duplicated,
   when a node restarts, when the network splits) comes from the property test's recorded choices. So:

   ```piper
   test "no stock is sold twice" for (orders: List<Order>) simulate (nodes: 3, faults: on) {
       …   // drive the cluster; check what's true however it ran
   }
   ```

   - A race is found by trying thousands of schedules in seconds, with simulated time racing ahead.
   - It shrinks like any failure, since the schedule is just more choices: to the fewest events that cause it ("node 2
     restarts between the reservation and its confirmation"), shown as a timeline.
   - `--seed` replays it exactly, under the debugger too, as nothing depends on real threads or time.
   - It's possible only because the compiler sees every place a program reads the clock, gets random numbers, sleeps,
     starts a task or does I/O, so in a simulated test each is routed to the simulator (and one it can't route, such
     as a .NET call doing its own I/O, is reported). Other languages need the program written against a framework from
     the start; Piper's actors, timers and messages would be simulated as written.

   ~~The runtime~~ is done: Piper.Runtime's `PiperSimulation` (one thread, a simulated clock, every choice from a seed;
   `Explore` over seeds, `Run` to repeat one, a timeline of what happened) and `PiperRuntime.Current`, the ambient
   runtime Piper's actors, clusters and failure policies take their time and background work from; and
   Piper.Actors.Remote's `SimulatedNetwork` (latency, loss, duplication, reordering, splits) and `SimulatedCluster`
   (crash, stop, restart, settle). See [plugins](plugins.md#simulating-a-cluster-every-run-repeatable-many-runs-in-seconds).
   It found, at once, that a node that hasn't yet noticed another crash sends it asks that time out rather than
   moving on. Still to come:
   - ~~the `simulate` clause on `test`~~, done, with `--seed` repeating a failure (see
     [simulated tests](language.md#simulated-tests)), and so is ~~the compiler routing a program's own clock reads,
     random numbers, delays and `Task.Run`~~ (Piper.Runtime's `PiperRouting`, in every build), and
     ~~reporting what can't be~~ (PIP0512: `Thread.Sleep`, blocking waits, real threads and timers, where a simulated
     test reaches them); still to come, a .NET library's own I/O and threads, which the compiler can't see into;
   - ~~shrinking a failing run~~, done: its choices are a list in which 0 is the calmest, shrunk as a property test's
     are (and together with its values, in a simulated property test), and so are ~~faults as the run's own choices~~
     (`SimulatedCluster.StartChaos` and `CalmAsync`), which apps/stock's simulated test uses;
   - shrinking to show the failure as the few events that matter, rather than the shrunk run's whole timeline:
     designed below, [a failed simulation, shown as what caused it](#a-failed-simulation-shown-as-what-caused-it-a-design);
   - the messaging plugin's transport and the data plugin's stores in simulation (an in-memory store already is).
7. **Deploying without hand-written files.** Each app had a Dockerfile copying the repository to build the compiler,
   and Kubernetes YAML with the same `POD_IP` plumbing. ~~`piper build --publish`~~ writes the program and its
   Dockerfile, and ~~a declaration of the app's roles~~ is done: the `deploy` plugin (see
   [plugins](plugins.md#deploy-kubernetes-manifests)), whose `deploy` writes the Kubernetes manifest on each build;
   apps/stock, apps/grid and apps/orders have theirs made so. Still to come: Docker Compose and Aspire's manifest,
   building the image without Docker (as the .NET SDK's container publishing does), and reading the server's health
   paths and `config` sections from the program rather than saying them again.
8. **Durable workflows, checked by the compiler** (a `workflow` plugin, as Temporal and Azure Durable Functions). A
   process that runs for minutes or weeks (an order paid, packed, shipped, refunded if it isn't), surviving restarts by
   replaying its history of steps. Those frameworks need the workflow's code to be deterministic, so a replay takes the
   same path, and leave that to discipline: a `DateTime.Now`, a `Random` or a direct HTTP call in one is a bug found in
   production. Piper can check it:

   ```piper
   workflow Fulfil(order: Order) {
       let payment = await activity Charge(order);            // run once, its result recorded
       await timer(TimeSpan.FromDays(2));                     // durable: survives restarts
       if !(await activity Shipped(order.id)) { await activity Refund(payment); }
   }
   ```

   - In a workflow's body, reading the clock, random numbers, I/O and anything else that differs between runs is a
     compile error; it goes in an `activity`, whose result is recorded and replayed.
   - A `statemachine` can be a workflow's state, and compensating steps (undo a charge if shipping fails) make sagas,
     with the messaging plugin's (item 7 there).
   - The compatibility check (item 1) covers workflows too: changing one while instances are mid-way is a breaking
     change unless the new code replays the old history.
   - Deterministic simulation (item 6) runs them, with crashes between their steps.

   ~~The runtime~~ is done: the `workflows` plugin's Piper.Workflows (`WorkflowEngine`, see
   [plugins](plugins.md#workflows-durable-workflows)), each instance's history a stream of the persisted actors'
   `IEventStore`, replayed on resuming: activities recorded once (retried, then failed into the workflow, which can
   compensate), durable timers, recorded values (`flow.Now()`), idempotent starts, one runner per instance, resuming
   unfinished instances, and a replay that takes another path failing the instance, saying where. Tested in
   simulations, restarted at random moments. Still to come, in order:
   - ~~`workflow`, `activity` and `timer`~~, done, with ~~the clock, random numbers, new ids, plain delays, threads,
     blocking and I/O in a workflow's code a compile error~~ (PIP0513, through what it calls; any function marked
     `[PiperDeterministic]`); still to come, mutable state shared outside the workflow (a static field) and the order of
     iterating a `HashSet` or `Dictionary`;
   - ~~running them from a server's or host's clause~~, done (`workflows Fulfil(shop) from store;`), and so is
     ~~waiting on signals~~ (`flow.Signal<T>(name, within)`, `Fulfil.Signal(engine, id, name, value)`), which makes
     sagas, a consumer passing a message on as a signal;
   - ~~a real app on them~~, done: [apps/orders](../apps/orders/README.md), an order's fulfilment waiting for its payment,
     and so is ~~the compatibility check for a workflow's code~~ (its input, result and steps in order recorded in
     `Name.shape.json`; a step inserted or moved before others is an error), and so are ~~versions~~ (`workflow Fulfil
     version 2`, the old kept as `workflow FulfilV1 as Fulfil version 1`; each instance replays on the version it
     started on). Still to come: seeing which versions still have instances running, to know when an old one can go.

More, around the services themselves:

- **What crosses a process boundary, checked.** A message to a remote actor, a queue or a workflow must be data that
  survives the trip: immutable, serializable, and holding no handles (a stream, a connection, a lambda). The actor
  plugins already warn about a message's mutable fields; a check like Swift's `Sendable` would make each of these an
  error where the message type is declared, rather than a failure when it's first sent.

- ~~**Typed clients generated from `endpoints`**~~, done as the `api` plugin (see [plugins](plugins.md#api-an-apis-shape-and-a-typed-client)):
  `api TrackerApi { fn Issue(id: IssueId) => IssueView? = get "/issues/{id:int}"; … }` is the API's shape and its
  typed client, and `endpoints Api: TrackerApi` is checked against it, so a change to either that the other doesn't
  follow is a compile error. Shared through piper.json's new `"projects"` (source compiled into each program),
  [apps/tracker-core](../apps/tracker-core) holds it with the tracker's domain; apps/tracker-desktop's hand-written
  `TrackerClient` and its copies of the records are gone. Still to come:
  - ~~calls answering nothing (`unit`), or `Result<T?, E>`~~, done: a `unit` call's client gives Piper.Runtime's
    `Done` (`unit` can't be a type argument), and `Result<T?, E>` reads a 404 as None unless `E` can be one and the
    ProblemDetails holds it;
  - generating the `api` from existing `endpoints` (or the reverse), for an API that has no clients in Piper yet;
  - ~~cancellation (a `CancellationToken` parameter passed to the request)~~, done, not sent; still to come, per-call
    headers;
  - `"projects"` in a Piper.Build project (MSBuild), which compiles only its own folder's files today;
  - between services: a client for another team's API from its OpenAPI document, checked the same way.
- ~~**Ids made anywhere**~~, done (see [Newtypes](language.md#newtypes)): every newtype of a `Guid` has
  `New()`, a time-ordered id (UUIDv7, `Guid.CreateVersion7()`), so `newtype OrderId = Guid;` and
  `OrderId.New()` make one on any node, before it's saved; the data plugin stores it as made. In a simulation it
  repeats by seed (`Guid.CreateVersion7` is routed as `Guid.NewGuid` is), and in a workflow it's PIP0513 at the call,
  outside an activity (`OrderId(await flow.NewGuid())` records one). The tracker's ids stay numbered by the database;
  moving them is a data migration, not a language change.
- ~~**Secrets that can't leak**~~, done (see [Secrets](language.md#secrets)): `Secret<T>` prints and serializes as
  `***`, the compiler refuses one in a string's hole (PIP0407), `.Reveal()` is the one way to its value, and a
  `config` field can be `secret`; apps/tracker's webhook URL is one. Where secrets come from is any configuration
  source, chosen by the app with a server's or host's `sources` clause (Azure Key Vault, AWS Secrets Manager,
  HashiCorp Vault, Kubernetes secrets as files: each its provider's `IConfigurationBuilder` extension). Still to come:
  refusing one in string concatenation (`"key " + secret` gives `***` today, safe but likely a mistake).
- ~~**Structured logging from interpolation**~~, done (see [Logging](language.md#logging)):
  `log.LogInformation($"Reserved {quantity} of {sku}")` is a template with named fields, checking the level first,
  and the telemetry plugin exports the logs with their traces. apps/tracker's webhook failures are logged so. Still
  to come: a high-performance form (`LoggerMessage.Define`, cached per call site, as C#'s generator makes), and event
  ids.
- **Serverless hosts, and Native AOT.** A `consumer` or an endpoint could also run as a serverless function (a queue
  or HTTP trigger), the code unchanged and only the host different: one host abstraction, with an adapter for each
  platform the app chooses (Azure Functions, AWS Lambda, Google Cloud Functions, Knative). That wants Native AOT and trimming, for fast starts
  when scaling from zero, and Piper's runtime uses reflection in places (enum JSON, the data plugin's converters,
  newtypes' delegates). Worth checking Piper programs against AOT early, before more reflection goes in, with
  source-generated JSON where it's needed.
- ~~**Idempotent endpoints**~~, done (see [plugins](plugins.md#idempotent-endpoints)): `post "/issues" idempotent …`
  keeps each request's `Idempotency-Key` and its response, in memory or a database (the data plugin's
  `idempotency;`), and answers a retry with the same response; apps/tracker's posts are. Still to come: a warning
  for `idempotent` endpoints mapped by hand without `PiperIdempotency.Use(app)` (a `server` always adds it).
- ~~**Feature flags**~~, done (see [plugins](plugins.md#feature-flags)): Piper.Runtime's `IFeatureFlags`
  (`flags.IsOn("new-checkout", user.id)`, `flags.Variant("banner", user.id)`), a service chosen by
  `Features:Provider` as the others are, its local provider (`config`) reading the section (`"new-checkout": 10` for
  10% of keys, hashed so a key's answer stays the same; `{ "blue": 50, "green": 50 }` for variants). Where flags meet
  Piper's checks: reading one in a workflow is PIP0513 (`await flow.IsOn(flags, …)` records it), and in a simulation
  each flag's answer is one of the run's choices, so both sides are tried and a failure shrinks to the flags that
  cause it. Still to come:
  - ~~providers beyond configuration~~, done: any OpenFeature provider, through its .NET SDK, with the openfeature plugin
    (see [plugins](plugins.md#flags-from-a-flag-service)); still to come, attributes beside the key (a plan, a country) for a
    service's rules, and awaiting an answer from a provider that calls its service for each;
  - ~~the local provider following changes to the configuration without a restart~~, done;
  - flags read in the program listed by `piper doc --ops` with the configuration, so stale ones can be found.

### Peer-to-peer networking: for discussion

**Status:** an idea to discuss, neither designed nor agreed. The question is whether a plugin could make peer-to-peer
programs simpler to write: ones whose nodes find each other and talk directly, with no server in the middle (sharing
files or a clipboard between machines on a network, a multiplayer game, chat, devices, apps that work offline and sync).

**What there is already.** Remote actors and clusters (Piper.Actors.Remote) are nodes talking directly, with typed
messages, recorded shapes, `IActorTransport` to swap the network, and a simulated network to test on. But a cluster is
one program's own nodes: they trust each other, know each other from a list or a shared database, and can all be
reached. Peers are other people's machines, so what's missing is:

- **Finding each other:** on a local network (multicast), from known peers, or through a rendezvous server.
- **Identity and trust:** a peer is its public key, not its address; connections are encrypted, and the program says
  which peers it accepts. A peer's messages are untrusted input, so `requires` is checked as they're read, and their
  size and rate are limited.
- **Reaching each other:** most machines are behind a router (NAT), which takes hole punching, or a relay when that
  fails. This is the hard part, and it needs a server somewhere.
- **Talking to many:** telling every peer (gossip), and agreeing on shared data without an owner (CRDTs).

**What it might look like,** only to have something to argue with:

```piper
peer Chat {
    message Said(from: string, text: string) requires text.Length <= 2000;

    on Said(from, text) { Console.WriteLine($"{from}: {text}"); }
    on joined(other) { Console.WriteLine($"{other.Id} is here"); }
}

await using let chat = await Chat.Join("friends");      // how peers are found: Peers:Provider
await chat.Broadcast(Said("Ann", "hello"));
```

**What it would have to follow,** as the rest does: discovery and transport behind interfaces chosen by configuration,
each with a local implementation (`memory`); .NET and our own code by default, with a library such as a libp2p port only
as an opt-in provider; message shapes recorded and checked, as peers upgrade whenever they like; and simulated tests,
where peers that vanish, or can't reach each other, matter most.

**To discuss:**

1. **Which programs is it for?** The local network only is small and useful alone; the internet brings NAT, relays and
   someone to run them. Suggested: the local network first, with a small app to prove it.
2. **A plugin of its own, or more of the remote actors plugin?** Peers could be actors with another way of being found
   and trusted. That reuses the most, but `ask` and location transparency suit nodes that trust each other.
3. **Which transport?** TCP with TLS works everywhere. QUIC suits this better (many streams, UDP for hole punching), but
   .NET's needs Windows 11 or Server 2022, or libmsquic on Linux, so it could only be a choice.
4. **How is trust given?** Accepting a key when first seen, a shared code to pair two machines, or an allow list. There
   should be no default that trusts everyone.
5. **Are gossip and CRDTs part of it?** Both are useful without it (gossip could also tell a cluster its members), so
   they may belong in the runtime, or later.

### A messaging plugin

Service buses and message queues, behind a transport trait the app chooses an implementation of (in-memory for tests;
adapters for RabbitMQ, Azure Service Bus, Amazon SQS and others), as declarations: what messages there are,
where they go and who handles them, so the compiler checks what C# libraries find only when the system runs. Programs
name what they mean (a command, an event, an ordering key); which broker carries it is configuration.

**Constraints.** No heavy dependencies, and only open source or Piper's own code. So no MassTransit or NServiceBus
(commercial licences), no Wolverine or Rebus (whose conventions and runtime code generation would show through), and no
Dapr (a sidecar per service). Instead, a thin runtime of Piper's own (`Piper.Messaging`) with an adapter per transport,
each over the broker's official, open-source client: Azure.Messaging.ServiceBus (MIT), RabbitMQ.Client (Apache 2.0 or MPL 2.0).
A program brings only its transport's package, as the data plugin's programs bring their database's provider.

**Meaning, not the lowest common denominator.** The brokers differ (Service Bus has sessions, scheduling, duplicate
detection and dead-lettering; RabbitMQ routes through exchanges; Kafka is a log, not a queue), so code says only what
they share, and each transport maps it:

| In code | Service Bus | RabbitMQ |
|---|---|---|
| **command**: to one receiver | a queue | a queue |
| **event**: to every subscriber | a topic, a subscription per consumer | a fanout exchange, a queue per consumer |
| **key**: in order, per key | a session id | a consistent-hash exchange |
| **delay** | a scheduled message | a delayed exchange, or a TTL and dead-letter queue |
| **reject** | the dead-letter queue | a dead-letter exchange |

Transport-specific settings (connection, prefetch, lock duration, duplicate detection) are configuration
(`"Messaging": { "Transport": "ServiceBus", … }`), never code. Kafka is left for later, as streams, a concept of its
own, rather than forced into queues.

**What it looks like:**

```piper
messages Orders {
    command PlaceOrder(orderId: OrderId, lines: ImmutableList<Line>) queue "orders";
    event OrderPlaced(orderId: OrderId, total: decimal) topic "order-events" key orderId;
}

consumer Billing(db: BillingDb) {
    on OrderPlaced(e) => Handled {
        if await AlreadyBilled(db, e.orderId) { return Handled.Done; }    // handlers are idempotent
        match await Charge(e) {
            Ok(_) => Handled.Done,
            Err(Declined(reason)) => Handled.Reject(reason),             // dead-lettered: retrying won't help
            Err(Unavailable) => Handled.RetryLater(TimeSpan.FromSeconds(30)),
        }
    }
}

await bus.Send(PlaceOrder(id, lines));
await bus.Publish(OrderPlaced(id, total));
```

**What Piper adds:**

1. **A handler's result is the message's fate.** `Handled` is `Done`, `RetryLater(after)` or `Reject(reason)`, matched
   exhaustively, rather than "throw to retry": complete, abandon or schedule again, and dead-letter. An unexpected
   exception still retries, by the configured policy, and dead-letters after the last attempt.
2. **Contracts and routing checked at compile time:** messages are data (records, enums, newtypes, immutable
   collections, as the actor plugin checks); a command has exactly one handler in the program; a handler for a message
   the program doesn't declare, or an ordered event without a `key`, is reported.
3. **Versions checked** ([item 1](#cloud-and-distributed) above): queues keep old messages for days, and other teams
   read your events, so breaking changes to a message's recorded shape are errors.
4. **An outbox, with the data plugin:** a `Publish` while saving to a database goes into the same transaction and is
   sent afterwards, so a change and its message are never separated.
5. **Topology from declarations:** the compiler knows every queue, topic and subscription, so they're created at start
   if missing, or written out as Bicep or Terraform, rather than drifting from the code.
6. **Testing:** an in-memory transport, with assertions on what was sent and published, and later the fault injection
   of item 6.
7. **Later, sagas:** a long-running process following several messages is a `statemachine` (the state-machines
   plugin) whose events are messages, correlated by a key and saved between them.

**Messages or actors:** actors are fast request and reply within one cluster; messages are durable and asynchronous,
between services. Both stay, and the docs say when to use which.

**In order:** ~~the transport trait and the runtime with the in-memory transport, `messages` and `consumer` with
`Handled`, the compile-time checks, and versions (recorded shapes)~~, done (see
[plugins](plugins.md#messaging-commands-and-events-between-services)), and so is ~~the outbox~~ (the data plugin's
`outbox;`, `bus.In(db.Outbox)` and `bus.Relay(…)`, relays sharing a table by claims; see
[plugins](plugins.md#the-outbox-a-change-and-its-messages-saved-together)), and so is ~~RabbitMQ~~ (the rabbitmq plugin,
chosen by `Messaging:Provider`; see [plugins](plugins.md#rabbitmq)); then the other brokers' adapters, each a provider
(Azure Service Bus, Amazon SQS, Google Pub/Sub), and topology (queues and topics made from the declarations at
startup, or written out as Bicep or Terraform); ~~consumers and relays started by a server's or host's clauses~~,
done (`bus from "Messaging";`, `consume`, `relay`); then sagas.

**To decide:** whether Piper services must interoperate with existing C# services on the same bus. Their envelope
(headers, type names, correlation) is a protocol; if they use MassTransit's or NServiceBus's, the transports would need
an option to read and write it.

### Projections, the read side: a design

**Status:** built (see [plugins](plugins.md#projections-the-read-side)): the runtime (Piper.Data's `PiperProjection`,
with a database's `projections;` for its tables), the `projection` declaration with its checks, and a server's or
host's `projections` clause, which apps/stock uses for `GET /low`. Two changes from the design: a handler uses only
its tables, reading as well as changing (one it read could hold something else by the time the view is rebuilt), and
`CatchUp` and `Run` take a function making the database, as they open one for each batch. Still to come from step 1: an index on the event table's `Saved` column, which reading a kind's events by
time would use (a table made before has none, and Piper's own tables are made by `EnsureCreated`, so it needs a
version of the event table, as the [versioning](#one-versioning-system-a-design) design leaves for later).

**The problem.** A persisted actor answers questions about itself: how much `tea` is in stock. A question across all
of them, such as "every product below its reorder level" or "what sold today", has nowhere to go. apps/stock would
have to ask every product actor in turn, on every node, which is slow and grows with the catalogue. The events that
answer it are all in the store already. What's missing is something that reads them as they're saved and keeps a
table that answers the question, the read side of CQRS.

**The proposal: a `projection`, from an actor's events into tables of a database.**

```piper
record Level(sku: string, onHand: int, reserved: int);

database StockViews {
    table Levels: Level key sku index onHand;
    projections;                                   // where each projection notes how far it has read
}

projection StockLevels from Product into StockViews(Levels) version 1 {
    on Received(quantity) { await Change(db, key, l => { ...l, onHand: l.onHand + quantity }); }
    on Reserved(quantity) { await Change(db, key, l => { ...l, onHand: l.onHand - quantity, reserved: l.reserved + quantity }); }
    ignore Released;
}

// Read like any table: eventually consistent, as it lags the events by a moment.
let low = await views.Levels.Where(l => l.onHand < 10).ToListAsync();
```

- **What a handler has:** the event's fields, as an actor's `event` does; `key`, the actor's identity (its
  `persisted by` field, typed as the actor declares it, read back from the stream's name); and `db`, the view's
  database, one for each batch of events.
- **Checked by the compiler:**
  - the actor is `persisted`, and the database has `projections;`;
  - each of the actor's events is handled or named in `ignore`, so an event added to the actor fails the build until
    every projection of it says what it does with it, and handling an event the actor doesn't have is an error;
  - a handler uses only the tables in its `into` (`db.Levels`), so a rebuild can empty them and nothing is left
    behind;
  - a handler can't read the clock, random numbers or new ids (as in a workflow, PIP0513): a rebuild would give
    other rows.
- **Exactly once, and in order for each actor:** the view's changes and how far the projection has read are saved in
  one transaction, in the view's database (Piper's `PiperProjections` table, as the outbox's is), so a crash between
  them can't apply an event twice or skip one. How far is kept for each stream (how many of `Product/tea`'s events are
  applied), so each actor's events are applied in order. No order across actors is promised, as there is none: their
  events are written at once, on different nodes. A question needing one uses times in the events.
- **Finding new events:** `IEventStore` gains a read of a kind's events (`Product/…`) saved since a time, through the
  event table's `Saved` column, with no new column. It looks back a margin (a minute by default) so an event whose save
  committed late, or came from a node whose clock is behind, isn't missed, and the per-stream counts skip what's
  already applied.
- **Reading the events as the actor does:** the actor plugin makes the actor's reading public
  (`ProductEvent.Format()`, its `Read(json)`), with its versions and upgrades, so a projection reads an event saved
  by an older release as the actor would. (Built: an upgrade is now written outside the actor's `Spawn`, so it can use
  only the old event's fields, not the actor's parameters, which it shouldn't anyway.)
- **Running:** a server's or host's `projections StockLevels from store into views;`, as `workflows` and `relay` are,
  polling every second by default (`every 5s`), on PiperRuntime's clock, so it's simulated too. With several nodes,
  one runs each projection at a time, through a lease in `PiperProjections`, as the outbox's relays claim their rows.
  The per-stream counts keep it right even if two overlap for a moment.
- **Rebuilding:** a projection's `version`. When the running version is later than the one recorded, its runner
  empties its tables and reads every event from the start. Until it has caught up, `StockLevels.IsCaughtUp(views)`
  is false, which a `ready` check can wait on.
- **Tests:** `await StockLevels.CatchUp(store, () => Views(options))` applies everything saved so far, so a test sends the actor its
  messages and checks the view straight after.
- **Compatibility:** the actor's events' recorded shapes already cover a projection, and its tables are in the
  database's shape, so migrations cover them. A change to a table that needs its rows made again is a new `version`.

**Decided:**

1. **Times, not a global sequence, to find new events.** An auto-numbered column would order events across streams,
   but numbers are taken when a save starts and seen when it commits, so a reader can pass a gap that's filled later
   and miss it for good. Per-stream counts with a look-back can't miss one, and need no change to tables already
   holding events.
2. **`ignore` is written out.** If saying nothing about an event meant skipping it, a new event would be skipped
   quietly by every projection; written out, each one is a decision someone made.
3. **Rebuilt in place,** not into a copy swapped in when done: simpler, and `IsCaughtUp` says when it can be read.
   A copy could come later if a view's readers can't wait.
4. **In the data plugin:** a projection is about a database's tables, and its runner is Piper.Data's. It finds the
   actor through the actor plugins' generated code (`ProductEvent`), so it works with either actor plugin.

**Steps:**

1. ~~The runtime~~, done: `IEventStore`'s read since a time (the memory and database stores), `ProductEvent.Format`, and
   Piper.Data's projection runner (per-stream counts and the lease in `PiperProjections`, each batch one
   transaction, `CatchUp`, `IsCaughtUp`, rebuilding on a new version).
2. ~~The `projection` declaration, with its checks~~, done.
3. ~~The `projections` clause in a server or host, and apps/stock using it~~, done: `GET /low?below=10`, read from
   the view rather than asking every actor.

**Later, if wanted:** a projection of several actors' events (`from Product, Order`); an event's saved time given to
handlers; waking a node's runner as its own actors save, so a read after a write usually sees it at once.

### A failed simulation, shown as what caused it: a design

**Status:** done: labelled choices, notable and routine lines, the report with `piper test --timeline`, and what each
departure changed.

**The problem.** A simulated test that fails is shrunk to the fewest choices that still fail it, and says how many
("shrunk 14 times, to 3 choices from the calmest run"), but not which. What it shows is the shrunk run's last 60
timeline lines, and most of those are routine: every message delivered between the nodes, each node starting. The
three things that went differently, a message lost, a node crashing, a reply slower than usual, are somewhere in
there, unmarked, or before the 60 lines start, or not in the timeline at all (a latency chosen, a step run out of
order). The reader has to find them by reading the run, which is the work shrinking was meant to save.

**The proposal: lead with what the run did differently, then the lines around it.**

```
FAIL no product is oversold, whatever the network and the nodes do
     Simulation failed (seed 1234; piper test --seed 1234 repeats it, shrunk 40 times): oversold: 101 reserved of 100
     What made it fail: 3 choices away from the calmest run, each needed (shrinking couldn't do without any of them):
            1.212s  chaos: sim:2 crashed
            1.215s  lost: sim:1 -> sim:3: Ask Product/gear {"Reserve":{"quantity":1}}
            1.230s  slow: sim:3 -> sim:1: Reply 1: 180 ms, not 1 ms
     Leading up to it (simulated time):
            0.000s  sim:1: started
                    ... 212 routine lines
     >      1.212s  chaos: sim:2 crashed
            1.212s  sim:2: crashed
     >      1.215s  lost: sim:1 -> sim:3: Ask Product/gear {"Reserve":{"quantity":1}}
            1.215s  sim:1 -> sim:3: Ask Product/gear {"Reserve":{"quantity":1}}  LOST
            1.216s  reserving gear again on sim:3
            ...
     The whole run: piper test --seed 1234 --timeline
```

(As built, the markers are ASCII, `>` and `...`: `piper test` writes to consoles that may not be UTF-8.)

- **Choices say what they decided.** Each choice the run makes is drawn where something is decided, so it's labelled
  there: `simulation.Chance(Faults.Drop, () => $"lost: {from} -> {to}: {message}")`. The label is a function, made
  only for a choice that wasn't the calmest (a departure). Departures are recorded only when the shrunk run is replayed
  once more for its report: an unshrunk run departs at almost every step, so recording while exploring would cost
  every run that passes. Piper's own draws are labelled (the network's losses, copies and latencies; a cluster's
  crashes, restarts and splits; a feature flag's answer; ready work run out of order); a draw with no label is named
  by its kind ("a random number the program drew"), and a property test's generated values aren't departures: they're
  shown as its inputs, as now.
- **"Each needed" is checked, not assumed.** Shrinking already tries every remaining departure at the calmest
  value; if it finished within its budget, none can go without the failure changing or going, and the report says
  so. If the budget ran out first, it says they "may not all be needed".
- **Routine and notable lines.** A timeline line is notable (what the program logs, a crash, a split, a flag's
  answer, a lock lost) or routine (a message delivered): `Log(line)` and `Trace(line)`. "Leading up to it" shows the
  notable lines, each departure marked `>`, and the last ten lines of any kind before the failure; runs of routine
  lines between are counted ("... 212 routine lines"), and past 60 entries only the last 60 are shown. Nothing is
  dropped from the run's timeline itself: `SimulationFailedException.Timeline` keeps all of it (up to
  `SimulationOptions.TimelineLimit`), `Report(whole: true)` shows it, and `piper test --seed 1234 --timeline` prints it.
- **What a departure changed (later).** For each needed departure, the run without it (which passes, or fails otherwise) and the run with
  it are compared, and the first line where their timelines differ is shown: "without it, sim:3 got the Reserve at
  1.216s and answered". One more run per departure, of which there are few, gives the "why" a causal trace would,
  without tracing what happens before what through every message.

**Decided:**

1. **Labels where choices are drawn,** not worked out afterwards from the timeline: the code drawing a choice knows
   what it means, and a label made only for departures costs nothing in the runs that pass.
2. **No causal tracing.** Following which message led to which (vector clocks through every frame) would be costly
   in every run and intrusive in the transports; comparing a departure's run with its neighbour's gives most of its
   value, only when a test fails.
3. **The full timeline stays one flag away,** as the short report can leave out the line someone needs.

**Steps:**

1. ~~Labelled choices and notable lines~~, done: the simulation, replaying a failure's shrunk run, keeps each
   departure's time, the timeline line it came after, and its label (`SimulationFailedException.Choices`); `Chance`
   and `Between` take labels, and `Choosing` makes one labelled decision of several draws (a fault and its node);
   `Log` and `Trace` (`Lines`); the simulated network, its chaos, the scheduler and feature flags label theirs. A lock
   lost isn't a choice but follows from one, so it's a notable line.
2. ~~The report~~, done: `SimulationFailedException.Report`, which its `Message`, `piper test` and simulated property
   tests show, leads with the departures and whether each is needed (`AllNeeded`), then the lines leading up to the
   failure; `piper test --timeline` shows the whole run.
3. ~~What each departure changed~~, done: for a run from a seed, each of the first ten departures is run again
   without (it the calmest, every other as it was, in its stream), and the report says under it whether that run
   passes, fails otherwise, or fails the same way (so it may not be needed), and the first line at which the two
   timelines part, in each (`SimulationFailedException.Differences`). A property test's run is shrunk with its values,
   in one stream, so a departure can't be taken away alone there, and isn't. For a crash, the runs part at the crash
   itself; for a lost message, where it was lost, delivered instead. So past that, where their notable lines part
   too (`NotableWith`, `NotableWithout`): what came of the choice, such as a message to the crashed node lost. The
   run without it is shown doing something instead only if its notable line is near that
   (`SimulationOptions.NearParting`, a second by default: longer for a system whose reactions take minutes); a run
   where nothing went wrong may have none for a long while, and then it says so, naming the next.

   ```
   What made it fail: 1 choice away from the calmest run, needed (shrinking couldn't do without it):
          2.504s  chaos: sim:1 crashed
                    Without it, the run passes. They part at:
                      with it:     2.504s  sim:1: crashed
                      without it:  3.005s  sim:2 -> sim:1: Reply ["sim:1","sim:2","sim:3"]
                    Then their notable lines part at:
                      with it:     2.505s  sim:2 -> sim:1: Ask Visits/home "Add"  LOST in flight
                      without it:  nothing notable within 1 s (next: 20.504s  network: healed)
   ```

**Seen once it was built, and fixed:** on a cluster with chaos, shrinking used its whole budget (500 runs) and the
report listed, besides the crash that matters, 8 slower pings and steps run out of order. Two causes:

- *Lowering before removing.* A latency is drawn from up to 2^53, and halving it counted as progress, so some 400
  runs went on halving values while departures that could go stayed. Now shrinking takes departures away until a
  whole pass takes none (each one left is then needed, which is what `AllNeeded` reports, even if lowering runs out
  of runs after), and only then lowers values, by large steps first (`v >> 48`, `>> 32`, …).
- *One list for every source of choices.* Choices were read in order from one list, so calming one (a step run out
  of order) changed how many were drawn after it, and the chaos's next choice read another's value: the crash moved
  or went, and every departure looked needed. Now a seeded run draws in streams (the scheduler, each network link,
  the chaos, each flag, the program's own numbers): `PiperChoices` keeps each choice's stream, and a stream replays
  only its own, so the crash is the crash whatever ran before it. A seed's first run draws the same numbers as
  before; property tests' choices, and their saved cases, are one stream as they were.

The same failure now shrinks in 41 runs to its one needed choice, `chaos: sim:1 crashed`.

## One versioning system: a design

**Status:** the database's shape, its checks and `piper db migrate` are done (parts 1 to 3, with the lock and the
`migrate` clause; see [plugins](plugins.md#migrations-a-databases-shape-and-the-sql-that-changes-it)), and so is
`piper check --since` (part 4), and part 5: `sql$` checked against the schema, and versioned events, and so is
migrating Piper's own tables in a program's shape (the outbox's and idempotency keys') when a later Piper changes them
([plugins](plugins.md#migrations-a-databases-shape-and-the-sql-that-changes-it)). Still to come: the same for the
tables stores make as they open (the event store's and cluster's), which would need a record of each one's version in
the database, as they aren't in a shape.

**The problem.** A release is safe to deploy only if everything it shares with what's already running still fits: old
pods during a rolling update, clients already installed, messages already queued, workflows half way through, and the
database's rows. Piper already checks four of those as it builds, through recorded shapes (`Name.shape.json`, see
[item 1](#cloud-and-distributed)): an `api`'s calls, a remote actor's messages, a `messages` block's commands and
events, and a workflow's steps. The fifth, the database, isn't checked at all:

- **Nothing records a database's schema.** Adding a field to a table's record changes the table, but nothing notices
  until the program runs against a database made before it. `EnsureCreated` makes missing databases, never missing
  tables or columns, so apps/tracker's checked-in `tracker.db` never got the `PiperIdempotency` table, and every
  `idempotent` post against it would fail.
- **There are no migrations.** EF Core's own (`dotnet ef migrations add`) generate C# classes with the Design package,
  which doesn't suit a Piper program, and their snapshot is C# too.
- **Nothing says whether a schema change is safe alongside the old release.** Dropping a column old pods still read,
  or adding a required one they don't write, breaks them mid-rollout, as a breaking API change does.

**The proposal: the database as a fifth shape, and migrations generated from it.** The same mechanism as the others:
recorded at build, checked against what's recorded, breaking changes errors unless accepted. Then a command that turns
the recorded change into SQL, reviewed and checked in.

#### 1. A database's shape

The data plugin's analysis already sees each table's record or class with its fields' types (it checks `key` and
`index` against them). From those it records `Shop.schema.json` beside the declaration, through the same
`PluginAnalysis` machinery as `CheckWireShape`:

```json
{
  "name": "TrackerDb",
  "tables": {
    "Issues": {
      "entity": "Issue",
      "key": ["id"],
      "columns": {
        "id": { "type": "IssueId", "stored": "int", "optional": false },
        "assignee": { "type": "string?", "stored": "string", "optional": true },
        "status": { "type": "WorkflowState", "stored": "string", "optional": false }
      },
      "indexes": [["projectId"], ["projectId", "status"]]
    }
  },
  "piper": ["outbox", "idempotency"]
}
```

- **Logical, not SQL:** columns as Piper types and what they're stored as (a newtype as its value, an Option as
  nullable, a fieldless enum as its variant's name, as Piper.Data's converters store them). The same for every
  provider, so one shape serves SQLite on a laptop and PostgreSQL in a cloud.
- **Piper's own tables** (`outbox;`, `idempotency;`) are listed by name and version, as Piper.Data owns their shape.

#### 2. Checked as it builds, as the other shapes are

| Change | Alongside the old release |
|---|---|
| a table, an optional column, an index | compatible: recorded |
| a required column **with** a default | compatible |
| a required column without one | **breaking**: old pods insert rows without it |
| a column or table removed, renamed, or its stored type changed | **breaking**: old pods read and write it |
| a column made required | **breaking**, unless every row has a value (the migration must fill them) |
| a column made optional | compatible |

A breaking change is an error at the field, saying why and what to do, the usual way to change a schema without
downtime: **expand, then contract**. Add the new column optional and have the release write both; once every pod runs
it, a later release drops the old one. `--accept-breaking` records it anyway, as for the other shapes, when the
downtime is deliberate (a database only one process uses, as a desktop app's).

#### 3. `piper db migrate`

```
piper db migrate apps/tracker            # write the next script, if the shape changed since the last
piper db migrate apps/tracker --apply    # apply the scripts not yet applied, to the configured database
piper db status apps/tracker             # which are applied, which are waiting
```

- **Scripts, not code:** the change between the last migration's shape and the current one becomes a numbered SQL
  script, `TrackerDb.migrations/0003-issues-priority.sql`, beside the declaration, with the shape it migrates to. Plain
  SQL to read in review and check in, as a schema change deserves.
- **Generated through EF Core's provider:** the change becomes EF Core's migration operations (`CreateTable`,
  `AddColumn`, `CreateIndex`, …), and the provider's `IMigrationsSqlGenerator` writes the SQL, in the Relational
  package Piper.Data already uses. No Design package, no generated C#, and each provider's SQL is its own (SQLite's
  table rebuilds for what it can't alter, PostgreSQL's `ALTER COLUMN`).
- **Applied once each:** a `PiperMigrations` table records what's applied (number, name, the script's hash). Applying
  takes a lock where the database has one (PostgreSQL's and SQL Server's application locks; SQLite's write lock), so two
  pods starting together don't both migrate. A script whose hash changed after it was applied is an error.
- **An existing database** (made by `EnsureCreated`, as every app's is today): the first `piper db migrate` records the
  current shape as migration 0001, the baseline, and applying it to a database whose tables are already there marks it
  applied without running it.
- **In a server or host** (optional): `database db: TrackerDb from "Database" migrate;` applies waiting scripts as the
  app starts, for development and single-instance apps, so `piper run` just works. A cluster migrates as a deploy step
  instead (a Kubernetes Job, which the `deploy` plugin could write).
- **Tests** keep their own databases made from the current shape (`EnsureCreated`), and a check that applying every
  script in order to an empty database gives the same schema as `EnsureCreated`, so scripts and model can't drift.

#### 4. One answer for a release

~~Done~~ (see [plugins](plugins.md#checking-a-release-piper-check)): `piper check <folder> [--since <ref>]` lists each
shape with what was added, removed and changed, the plugin's reasons for any break (with where), shapes the program no
longer has, and a database's migrations added since and whether one reaches its shape; it fails on a break. It doesn't
yet say whether a migration is applied (that needs a connection: `piper db status`), nor default to the last release's
tag. The design as written:

With the database a shape like the others, one command answers the question a deploy asks:

```
piper check apps/tracker --since piper-v1.4.0
  api TrackerApi       2 calls added                          compatible
  messages Notifications  no change
  database TrackerDb   column Issues.priority added (optional) compatible, migration 0004 waiting
  workflow Fulfil      step inserted before 'ship'            BREAKING: instances running v3 can't replay
```

It compares the recorded shapes against those at a git tag (or the last release), so CI can fail a release that would
break what's running, and the output doubles as the release's notes on what changed for callers.

#### 5. Built on it

- ~~**`sql$` checked against the schema.**~~ Done (see [plugins](plugins.md#data-ef-core-databases)) for queries given
  straight to `Query`, `Execute` and `ExecuteAsync`; still to come: a query built in a function and run elsewhere.
  With each database's shape recorded, every `sql$"…"` query can be checked as it compiles, without a database to
  connect to: its tables and columns exist, each hole's type suits its column, and
  the columns it selects fit the record it's read into (`shop.Query<OrderRow>(sql$"select …")`). A column renamed in
  the model then shows at every query using the old name. As Rust's sqlx checks queries, but from the recorded shape
  rather than a live database. The SQL is parsed for its table and column references only (a light parser of
  Piper's own, for the dialects the providers speak), and a query it can't follow is left unchecked, not refused.
- ~~**Persisted actors' events, versioned.**~~ Done (see [plugins](plugins.md#keeping-state-persisted-actors)), in
  both actor plugins, with each version recorded in `Name.events.json`. An upgrade declares the old version's field
  types (`upgrade Placed version 1 (id: OrderId, total: Money) => …`), as they're how it's read, and snapshots needed
  nothing new: one of other types is already discarded and rebuilt from the events. The design as written:
  A persisted actor's events are kept for ever, so changing an event record
  silently breaks replaying the streams written before. Their shapes are recorded as the others' are, and an old
  version is upgraded explicitly:

  ```piper
  event Placed version 2 (id: OrderId, total: Money, currency: string);
  upgrade Placed version 1 (id, total) => Placed(id, total, "GBP");
  ```

  Each stored event keeps its version; replaying one of an older version runs its upgrades in turn. The compiler
  checks that every version ever recorded still has a path to the current one, and that a changed event without a
  new version is an error, so the hardest part of event sourcing is checked rather than left to discipline. Snapshots
  (`snapshot every 100;`) are versioned the same way, or discarded and rebuilt from the events.

#### Decided

1. **Where migrations run:** `piper db migrate --apply`, as a deploy step, with the server clause's `migrate` (and a
   database's `Migrate()`) for development and single-instance apps.
2. **Scripts for several providers:** one script per provider the program brings a package for
   (`TrackerDb.migrations/sqlite/…`, `…/postgres/…`). Each migration also keeps the shape it reaches
   (`0002-issues-priority.json`), so a provider added later gets scripts for every migration before.
3. **Breaking schema changes:** errors, with `--accept-breaking`, as for the other shapes.

**In order:** ~~the database's shape and its checks; `piper db migrate` with SQLite and the baseline (apps/tracker's
`tracker.db` is the first user); PostgreSQL and SQL Server, and the lock; `migrate` in the server clause~~, done, and tested against PostgreSQL and SQL Server in containers (the tests skip
without Docker); then ~~`piper check --since`~~, done.

### An api's versions: a design

**Status:** built, as designed (see [plugins](plugins.md#api-an-apis-shape-and-a-typed-client)). Step 1: a type is
compared with the one that took its place in a call or a field, of the same kind, so renaming one isn't a break.
Steps 2 and 3: `as` and `version`, a shape and client class per version, the client marked
`[ApiVersion("ShopApi", 1)]`, and endpoints answering a version tagged `ShopApi v1` in OpenAPI (Piper.Web's
`PiperApis.Tag`, read as the app starts). Errors: a version declared twice, and two versions of one api on the same
method and route (two different apis may share one: a program can be a client of two services). The later items
(`deprecated`, versions by header) are still to come.

**The problem.** A breaking change to an `api` is an error, and `--accept-breaking` is the only way past it, which
strands every client built before: a desktop already installed, a partner's integration, old pods mid-rollout. The
way out that services take is to answer both shapes for a while, the old for the clients that have it and the new for
the rest, and drop the old once nothing calls it. Piper can't express that today: an api is one shape, recorded in one
file, so a second one needs a second api by another name, and nothing ties the two together or checks that the old
one is kept as it was.

**The proposal: versions, as workflows have them.** The same words, `version` and `as`, so it reads as workflows do:

```piper
api TrackerApi "/api/v2" version 2 {
    fn Issue(id: IssueId) => IssueView? = get "/issues/{id:int}";
    fn AddIssue(projectId: ProjectId, issue: NewIssue) => Result<IssueView, IssueError> = post "/projects/{projectId:int}/issues";
}

// What clients built before call, kept unchanged until none are left.
api TrackerApiV1 as TrackerApi "/api" version 1 {
    fn Issue(id: IssueId) => IssueViewV1? = get "/issues/{id:int}";
    fn AddIssue(projectId: ProjectId, issue: NewIssueV1) => Result<IssueViewV1, IssueError> = post "/projects/{projectId:int}/issues";
}
```

- **On the wire, a version is its route,** written out (`"/api/v2"`), not a header or a prefix Piper adds. It's
  explicit, shows in logs, caches and OpenAPI, needs no package (as Asp.Versioning would be), and asks nothing of a
  client already built: version 1 keeps the route it had, so adding a version changes nothing for the clients that
  have it. Two versions answering the same method and route is an error, as nothing could tell them apart.
- **A shape per version:** `TrackerApi.shape.json` is version 1 (an api without `version` is 1, so the file already
  checked in is it, unchanged) and `TrackerApi.v2.shape.json` version 2. Each is checked against its own, so the old
  version kept as it was keeps passing, and a change to it that would break its clients is still an error.
- **Renaming a type isn't breaking** (needed first): JSON carries fields, not type names, so the old version's
  `IssueViewV1` is the `IssueView` its clients read, if its fields are. Today the shape compares a call's types by
  name, so moving the old version to a renamed copy would look like a break. Instead a call's types are matched
  through the call: what it answered before and answers now are compared by their fields, whatever they're named.
- **The server** answers each version with its own endpoints, checked against that version as today:
  `endpoints Api: TrackerApi { … }` and `endpoints ApiV1: TrackerApiV1 { … }`. An old version's handler usually calls
  the new one and converts, so the logic is written once:
  `get "/issues/{id:int}" (id: IssueId, store: Store) => Issues.Find(store, id).Map(IssueViewV1.From)`.
- **Clients:** each version is its own class (`TrackerApi`, `TrackerApiV1`), so a client is built for the one it
  calls. A shared project keeps every version a server answers; a client uses the latest.
- **OpenAPI:** one document, each version's operations tagged with it (`v1`, `v2`); their routes differ, so they fit.
- **Dropping a version** is deleting it and its shape file, as for a workflow's: deliberate, and `piper check --since`
  lists it as a removed shape, so a release's notes say so.

**Steps:**

1. A renamed type that a call still sends or answers, with the same fields, isn't a break.
2. `version` and `as` on an api: a shape file per version, a client class per version, and two versions on one
   method and route an error.
3. The web plugin: endpoints per version, each checked against its version, and OpenAPI's tags. A test app answering
   two versions, a client of each calling it.

**Later, if wanted:** `version 1 deprecated` sending the `Deprecation` header (RFC 9745), and a `Sunset` date; versions
told apart by a header, for an api that can't change its routes.

## UI

Piper programs can be consoles and servers; a UI should come from .NET's UI frameworks, built in code rather than XAML
(nested object and collection initializers make a control tree read naturally).

- **Desktop through interop (first):** code-first samples, to find what's missing. Avalonia (cross-platform, from
  NuGet) is done: [apps/tracker-desktop](../apps/tracker-desktop) ([what it found](../apps/tracker/NOTES.md#phase-5-a-desktop-client-avalonia)).
  WPF (`"frameworks": ["Microsoft.WindowsDesktop.App"]`) works too: ~~`[STAThread]` reaching the generated entry
  point~~ (and `piper run` running such a Main on an STA thread) and ~~a windowed program~~ (`"output": "winexe"`,
  whose launcher's PE subsystem is GUI, as the SDK makes `WinExe`'s) are done. So is what they found: WPF's types
  didn't bind at all, as the core runtime's `WindowsBase` 4.0 stand-in was taken for the desktop framework's 10.0.
  Still to come: a WPF sample app, as tracker-desktop is for Avalonia. XAML is out of scope: it relies on generated
  `InitializeComponent` partials the binder can't see.
- **An MVU plugin:** Model-View-Update (as Elm and F#'s Fabulous) suits Piper: a record for the model, updated by
  spreading; an enum of messages, handled by an exhaustive `match`; and a view function returning a control tree. The
  plugin would supply the runtime (diffing the view, dispatching messages) over Avalonia. For the classic MVVM style
  instead, the `aspects` plugin's `[Notify]` gives a class `INotifyPropertyChanged`, as C# gets it from a source
  generator.
- **Web UI:** see [Web UI](#web-ui) below.
- **Terminal UI:** Spectre.Console or Terminal.Gui as packages should already work; a sample would show it.

### Web UI

**The problem, in Piper's own apps.** The stock and grid dashboards are hundreds of lines of HTML and JavaScript in
raw strings, which nothing checks: the JavaScript was syntax-checked with `node` by hand, values escaped by a
hand-written `esc()`, updates polled for, and URLs (`/stock/${sku}/receive`) tied to the routes by nothing. The server
is typed and the UI isn't, so they drift. One way of writing views should serve both kinds of app: content sites
(server-rendered, cached, found by search engines) and interactive ones (live, several people seeing the same thing
change), and a page should be able to start as one and gain parts of the other.

1. **Typed HTML.** Done: markup literals ([Markup](language.md#markup)), with escaping by type, components, `for` and
   `if` in holes, and pages from web handlers; typed links (`SiteRoutes.Lot(id)`) and forms read into records
   (`Form<T>`, with anti-forgery tokens), in the [web plugin](plugins.md). Still to come:
   - ~~**Editor support**~~, done: the grammar reads markup as markup (tags, attributes, text, holes as code), a
     component is its function for the editor (colour, hover, go to definition, rename in both tags), and completion
     offers tags, attributes and an input's fields in markup. Closing tags as `>` is typed, and hover on HTML's
     elements and attributes (a line and a link to MDN or htmx), are done too.
   - ~~**Messages for `requires`**~~, done: `requires … else "message"`, shown beside the field it's about.
   - ~~**All of a form's errors at once**~~, done: each `requires` is checked wherever the fields it mentions were read.
   - ~~**Typed forms in markup**~~, done: `<form for={NewLot}>` checks its inputs' names against the record's fields.
     Field names given to `errors.For(…)` and `form.Text(…)` are checked too (`FormErrors<T>`). Inputs made by
     components or holes aren't seen, which is also why a field with no input isn't reported.
   - ~~**Query values in route functions**~~, done: a handler's simple or optional parameters outside the route.
   Markup literals in expressions (as JSX, or Scala's XML), compiled to an `Html` value:

   ```piper
   fn LotRow(lot: LotView) => Html =
       <tr>
           <td><a href={Routes.Lot(lot.id)}>{lot.title}</a></td>
           <td>{lot.current:C}</td>
           <td>{match lot.state { Open(ends) => <Countdown until={ends} />, Sold(price) => $"sold for {price:C}", _ => "" }}</td>
       </tr>;
   ```

   - **Escaping by type:** a `string` in markup is always escaped; only an `Html` value goes in as markup, and raw HTML
     takes an explicit `Html.Raw(…)`. Cross-site scripting can't be written by accident.
   - **Links checked against routes:** the compiler knows every endpoint, so it generates `Routes.Lot(id: LotId)`; a
     link to no route, or with the wrong type ([newtypes](language.md#newtypes) included), is a compile error.
   - **Forms bound to records:** `<form for={NewLot}>` is checked against the record's fields; a submitted form is
     parsed into it, and its `requires` failures come back as messages beside the fields. Every `<form>` gets an
     anti-forgery token, which C# leaves to be remembered.
   - **`match` and `if` in markup,** so every state of an enum is rendered; **components are functions** returning
     `Html`, with nothing new to learn.
   - It's a language feature, as the lexer must read markup in expressions. The alternative needing no lexer change, a
     builder over trailing closures (`tr { td { … } }`, as Kotlin's HTML DSL), reads worse to anyone who knows HTML.
2. ~~**htmx support**~~, done (see the [web plugin](plugins.md)): the app serves htmx, `<Htmx.Script />` loads it with
   the anti-forgery token as a header, a group's `layout` gives browsers the page and htmx the fragment, and
   `HtmxRequest` reads and sets htmx's headers. `hx-get={SiteRoutes.Search()}` is checked like any other link.
3. ~~**Watching**~~, done: `piper run --watch` recompiles on save, restarts, and reloads the open pages. Still to
   come with live pages: keeping a live page's model across the restart.
4. ~~**Live pages**~~, done as htmx and pushed fragments (see the [web plugin](plugins.md)): pages watch topics over
   server-sent events, and `Live.Publish(topic, event, fragment)` updates every page watching. It was chosen over the
   MVU design below as much smaller, reusing markup, layouts, routes and forms, and keeping no state per page, so it
   scales as any site does; state stays where it is (actors, the database). The MVU design stays here, for if typed
   events from the browser (`on:click={Msg.Bid(5)}`) and a model per page are wanted later:

   **MVU on the server** (not built): the [MVU plugin](#ui)'s model, run on the server, as Phoenix LiveView does:

   ```piper
   live LotPage at "/lots/{id:int}" {
       record Model(lot: LotView, bidding: decimal?, message: string?);
       enum Msg { Bid(amount: decimal), Outbid(by: decimal), Tick }

       async fn Init(id: LotId, lots: Lots) => Model = …;
       async fn Update(model: Model, msg: Msg) => Model = match msg { … };
       fn View(model: Model) => Html = <div>…</div>;
   }
   ```

   - The model stays on the server. A small script of Piper's own (a few KB) sends the browser's events over a
     WebSocket or server-sent events; the server runs `Update`, compares the new view with the old, and sends what
     changed. No JavaScript, and no API layer for the app's own UI: typed from the database to the button.
   - The server can push: an actor or a message updates every page watching it.
   - A live page renders as ordinary HTML first, then connects, so it's found by search engines and shows at once.
   - The same model, messages and update can drive Avalonia on the desktop. `Update` is testable without a browser.
   - Each page holds a connection and a little memory, and lives in a sticky session or, better, an actor, so it can
     run on any node. That suits apps people sign in to, dashboards and live events; content pages stay plain.

**Not, for now:** Piper in the browser (WebAssembly through Blazor, or compiled to JavaScript): large downloads, or a
large compiler. If ever needed, Blazor components can be written as plain C# (`BuildRenderTree`), without Razor, so
markup literals could compile to them. A front end in TypeScript stays a fine choice: [typed clients](#cloud-and-distributed)
generated from `endpoints` can write TypeScript types too.

**The proving app: an auction site**, built: [apps/auction](../apps/auction/README.md), with what it found. It differs
from the plan below in places: lots open when listed (no Scheduled state), run in one process (not over pods), and
its pages aren't cached (see below). The plan, as written, still lists what's left for it (pods, persistence,
messaging); its `Money` and property test are done. As the tracker proved the API side, people list items, others
browse and search, then bid live as the clock runs down. Each part of it exercises one of the above:

- **Listing pages and search:** server-rendered, with search as you type through htmx. **Not cached**, as decided
  when it came to it: a page's prices are live, and a page only hears of changes after it connects, so a cached copy
  would miss the bids made since it was cached, for good. Its full pages also carry each visitor's anti-forgery token
  (which ASP.NET Core's output cache won't store, as it comes with a cookie). htmx's scripts are cached, for a day.
  Caching suits a content site's pages, not live ones.
- **Listing an item:** a form bound to `NewLot`, whose `requires` check the starting price, the reserve and the end.
- **A lot's life:** a `statemachine`, Scheduled → Open → Closing (extended by a last-minute bid) → Sold or Unsold,
  which each view `match`es on.
- **Bidding:** each lot an actor, taking bids one at a time, so two people can't both win at a price: the stock app's
  guarantee, in a UI people watch. Lots spread over pods with the remote actors plugin.
- **The lot page, live:** the current price, a countdown, "you've been outbid" and the bids, pushed to everyone
  watching.
- **Types and tests:** newtypes (`LotId`, `BidderId`, and, done, a `Money` requiring more than 0), and
  [property tests](language.md#property-tests) that the highest bid wins and bids never fall (done: any bids, in any
  order, against the lot's actor).
- **Later:** telling the winner and the seller through the [messaging plugin](#a-messaging-plugin) and an outbox, and
  the bids kept by persisted actors, so a restart loses nothing.

**In order:** typed HTML with routes and forms (with which the auction's pages and forms work, server-rendered); htmx
support; `piper watch`; live pages, proved by the auction's bidding. Like the tracker, the app records each gap it
finds, and what was done.

## Tools

- ~~**`piper fmt`**~~, done: `piper fmt app/` lays out .piper files as Piper is written (indentation from brackets and
  continued lines, blank lines tidied, nothing moved within a line), and so does Format Document in the editor;
  `--check` fails CI on files it would change. Still to come: spacing within a line (around operators and commas),
  wrapping long lines, and putting a `{` on the line it belongs to.
- **Language server:**
  - `piper.json` errors while typing, not just on save;
  - signature help inside lambdas.
- **~~`piper doc`: documentation from what the compiler knows~~: done,** but for what's listed as still to come under
  Status, below. Before it, `///` comments were shown in the editor and written
  into the generated C# as XML documentation (`piper build --exe` and `--library` write the `.xml`), which .NET tools
  such as DocFX can read, but as the C# Piper becomes: Options, newtypes, enums and contracts appear as their C#
  encodings. `piper doc app/ [-o docs/api]` documents the program as Piper, and what only Piper knows about it:
  - **The API, as written:** namespaces, records (fields and defaults), enums (variants and their fields), traits and
    what implements them, classes, functions and `extend` blocks, with their `///` comments. Types as Piper spells
    them (`string?`, `Result<Order, OrderError>`, `IssueId` with what it's stored as), linked to their pages.
  - **Contracts:** each record's, newtype's and function's `requires` (and their `else` messages), so a type's rules
    are part of its documentation: `Money` must be more than 0, a title can't be blank.
  - **A service's surface:** an `endpoints` block's routes, with their inputs, answers, the error statuses its
    `[Status]`es give and its policies (`authorize`, `idempotent`, rate limits); a `messages` block's commands and
    events, where they go and who handles them; remote actors' messages; workflows' inputs and steps. From the same
    information as the recorded shapes, so it's what's really on the wire.
  - **Configuration:** every `config`'s keys, with their types, defaults, `requires`, which are secret, and their
    names in appsettings.json and the environment (`Tracker:Connection`, `Tracker__Connection`), and what a
    server's `provider`, `database` and `bus` clauses read (`Events:Provider`, `Database:Connection`). What an operator
    needs to run the program, generated rather than kept by hand.
  - **Output:** Markdown first (a page per namespace, and an index; GitHub and most viewers render it), with no new
    dependencies; HTML later, through a small renderer of Piper's own rather than a static site generator.
  - **With doc tests** (above, [ideas from other languages](#ideas-from-other-languages)): the examples in `///`
    comments run by `piper test`, and shown in the docs with their output, so documentation can't drift from the code.
  - **Decided:** public declarations only by default, as for a library, with `--all` for everything, for a service's
    own team. The service and configuration pages come from the same command, as pages of their own beside the API's,
    linked from the index; `piper doc --ops` writes only them, as they're for a different reader.
  - **Status:** ~~the API pages~~ done (see [language](language.md#api-documentation-piper-doc)): Markdown, an index
    and a page per namespace, signatures linked to the types they name, `requires` in signatures, and `///` comments.
    ~~The operator pages~~ done too, written by the plugins (`IPiperPlugin.Document`): `configuration.md` (each
    `config`'s keys, and what a server's or host's `provider`, `database` and `bus` clauses read), `endpoints.md`
    (routes, what they take and answer, policies) and `messages.md` (commands, events, consumers), and `--ops` for
    only them. Still to come: an `api`'s calls, remote actors' messages and workflows; links from the operator pages
    to the API's types; `else` messages beside contracts; doc tests' output shown; and HTML.
- **MCP (Model Context Protocol), both ways.**
  - **`piper mcp`: the compiler as an MCP server,** for AI agents writing and changing Piper programs. An agent reading
    files and running the build sees text and error messages; the compiler knows the program. Over MCP (JSON-RPC over
    stdio, as the language server's LSP is, so written with the same plumbing rather than a new dependency) it would
    offer tools:
    - **understand:** a program's diagnostics (with their quick fixes), the type and documentation at a position,
      definitions and references, what calls a function and what it calls, and what it reaches (the clock, the
      database, the network, as the simulation and workflow checks already work out);
    - **check:** the recorded shapes and whether a change breaks them (API, messages, workflows and, with
      [versioning](#one-versioning-system-a-design), the database), `piper fmt`'s layout, and the generated C#;
    - **run:** tests, by name, with a property test's or simulation's seed to repeat a failure, and its shrunk
      timeline;
    - **know:** Piper's own reference (language.md and plugins.md, by topic), and a program's configuration keys and
      service surface (as [`piper doc`](#tools) would describe them),

    and resources for the recorded shapes and schemas. Running tests runs the program's code, so, as the language
    server does, only in a workspace the client trusts. Answers are structured (types as Piper spells them, spans,
    codes), not prose to parse. A language built so that an agent can ask it rather than guess is unusual, and suits
    how programs are increasingly written.

    **Status:** ~~the server~~ done (see the [README](../README.md#ai-agents)), with tools for all four, reading and
    running only: changes are left to the agent's own file tools. `--trust` is the person's say that programs' code
    can run, as MCP has no workspace trust of its own. Still to come: what a function reaches (the clock, the database,
    the network), shapes as resources, and `check_shapes` answering with structure rather than `piper check`'s text.
  - **An `mcp` clause in a server: a Piper service's endpoints as MCP tools,** for AI agents to call. The web plugin
    already knows each endpoint's inputs, answers and errors (the same as OpenAPI's and the recorded shapes'), so
    `mcp "/mcp" { tools Api; }` would serve the endpoints named as tools, with JSON schemas from their records (Options
    as optional, newtypes as their values, enums as their variants, `requires` as constraints where JSON Schema can say
    them), the endpoints' policies applying to each call (`authorize`, rate limits, `idempotent`). Descriptions come from
    the endpoints' `///` comments. As OpenAPI made an API describable to code, this makes it callable by agents with no
    hand-written tool definitions to drift from it.

    **Status:** ~~the clause~~ done (see [plugins](plugins.md#endpoints-as-tools-for-ai-agents)), in the web plugin; the
    [design](#an-mcp-clause-in-a-server-a-design) says what's still to come.

### An `mcp` clause in a server: a design

**Status:** ~~built~~ done (see [plugins](plugins.md#endpoints-as-tools-for-ai-agents)), all but what it doesn't cover, below.

**The problem.** A team that wants AI agents to use its service writes an MCP server beside it: a tool per endpoint, each
with a description and a JSON schema written by hand, and code that calls the service. That repeats what the endpoints
already say, drifts from them, and is a second way in, where a policy can be forgotten.

**The clause:**

```piper
server App(settings: Settings) {
    endpoints Api, Reports;
    mcp "/mcp" authorize {
        tools Api;                              // every endpoint in the group
        tools Reports { Summary, ByProject };   // or only these
    }
}
```

- **`tools Group;`** serves every endpoint in the group, and **`tools Group { A, B };`** only those named. The group must
  be one the server maps, with `endpoints`. Nothing is served unless a clause names it.
- **Policies on the clause** (`authorize`, `ratelimit`, as on a group) apply to the MCP address itself, so a client that
  isn't signed in gets a 401 it can act on, rather than a list of tools that all refuse it.

**A tool call is a request.** Each call becomes the HTTP request it stands for, sent through the server's own pipeline in
the same process. Whatever holds for the endpoint therefore holds for the tool, with no second copy of the rules:
`authorize`, rate limits, route constraints, `requires`, `idempotent`, and errors as ProblemDetails. A trial in plain
ASP.NET Core gave the right answer for signing in, roles, a per-user limit, a route constraint, a bad body and an
exception.

- **The caller's headers are passed on,** as a service may sign its users in by any of them (the tracker reads `X-User`).
  Left out are those about the MCP request itself: its body's length and type, `Accept` and `Accept-Encoding`, `Origin`,
  `Mcp-*`, `Idempotency-Key`, and forwarding headers, whose result (the scheme, host and caller's address) is passed on
  instead.
- **The MCP request's own context is put back after each call.** Without that, `IHttpContextAccessor` is empty
  afterwards.

**What an agent sees,** for the tracker's `AddIssue(projectId: ProjectId, issue: NewIssue)`:

- **Its name:** the endpoint's (`get Lot "/lots/{id:int}"`), or that of the `api` call it answers, as here. An endpoint
  with neither is an error, saying to name it: a name made from the route would change when the route did.
- **Its description:** the `///` comment on the endpoint, or on the `api` call. None is a warning, as it's what an agent
  chooses by.
- **Its arguments:** what the caller sends, by parameter name, with the body under its own: `{ "projectId": 3, "issue":
  { "title": … } }`. Services, the signed-in user and cancellation aren't arguments. Route, query and header values
  can't then clash with the body's fields. An `idempotent` endpoint also takes an optional `idempotencyKey`.
- **Its schemas:** made once, at the first request. .NET's `JsonSchemaExporter` describes the simple values, and Piper.Web
  what's made of them: an `Option` is its value or null and isn't required (.NET's writer says only "anything"), a
  newtype is its value, and an enum is its variants. A time isn't said to have a time zone where it may not, as a client
  that checks answers would refuse it.
- **Its answer:** a success is `structuredContent`, matching the tool's `outputSchema`, and the same as text for older
  clients. An answer that isn't an object, such as a list, is `{ "result": … }`, as earlier versions of the protocol
  allow only objects. A 4xx or 5xx is a tool error holding the ProblemDetails, so the agent can read what was wrong and
  try again.
- **Hints:** a `get` is read-only, a `delete` destructive, and a `put` or `delete` can be repeated.

**The protocol.** Our own code, as `piper mcp`'s is, sharing its message handling as source. MCP's current version
(2026-07-28) keeps no session, so every request is one POST answered with JSON, and any instance can answer it. The
earlier versions `piper mcp` speaks are answered too, also without a session. The headers that repeat the message
(`Mcp-Method`, `Mcp-Name`) must match it, and a browser's `Origin` from another site is refused, as the protocol asks.

**Errors as it builds:**

- a group the server doesn't map, or an endpoint the group doesn't have;
- an endpoint with no name;
- two tools with one name;
- a page, a form or a live stream among those named, which can't be a tool. With `tools Group;` too, so that leaving one
  out is written down, not silent.

**What it doesn't cover:**

- ~~**`requires` in the schema.**~~ Done, for OpenAPI documents too: the compiler writes on the type what its conditions
  say as JSON Schema, and the rest in words (see [plugins](plugins.md#what-requires-says-in-a-schema)). A schema stricter
  than the condition would have a client refuse what's allowed, so only what's known to be the same is translated. Regular
  expressions aren't, as .NET's differ from JSON Schema's (`\d` is any script's digits, and `$` allows a last line break).
  Nor are they in the schemas of answers, which have met them already.
- **OAuth discovery** (a protected resource's metadata), by which a client finds where to sign in. Until then, a client
  is given its token or key in its own settings.
- **Listing only what the caller may use.** Every tool is listed, and a call that isn't allowed is refused.
- **Tool names in the recorded API shape,** so that renaming one is reported as a breaking change.
- **Progress and streamed answers, resources and prompts.**

**In order:**

1. ~~The clause, its checks, and tools for endpoints with route and query values and JSON bodies, tested through a real
   server over HTTP.~~
2. ~~Schemas for Piper's types, answers and hints.~~
3. ~~`idempotencyKey`, policies on the clause, and the earlier protocol versions.~~
4. ~~The tracker serving its API to agents, tried with the official TypeScript clients (1.32 and 2.4); the reference,
   `piper doc`'s endpoints page and the website.~~
5. Later, each on its own: ~~`requires` in schemas~~ (done), OAuth discovery, and the rest above.

**Decided:**

- **In the web plugin,** not one of its own as OpenAPI is: OpenAPI's is separate because it brings a package. This brings
  none, and it's off until a server names it.
- **An endpoint must have a name,** rather than being given one from its verb and route.
- **The body is under its parameter's name,** so its fields can't clash with the route's values.
- **A whole group can be served.** An endpoint added to it later is offered to agents too, which the reference says.
