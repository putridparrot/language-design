using System.Collections.Immutable;
using Piper.Diagnostics;
using Piper.Text;

namespace Piper.Tests;

public class BinderTests
{
    private static void AssertSingleError(string code, string program)
    {
        var diagnostics = Compilation.Compile(program).Diagnostics;
        Assert.True(
            diagnostics.Length == 1 && diagnostics[0].Code == code,
            $"Expected exactly one {code} but got:\n{string.Join("\n", diagnostics)}");
    }

    [Theory]
    [InlineData("PIP0297", "async fn f() => int = 1;")]
    [InlineData("PIP0297", "using System.Threading.Tasks; fn f() { let g: () => int = async () => { await Task.Yield(); 1 }; }")]
    // Returning nothing, an async lambda is allowed only as an event's handler (C#'s `async void`).
    [InlineData("PIP0297", "using System; using System.Threading.Tasks; fn f() { let a: Action = async () => { await Task.Yield(); }; }")]
    [InlineData("PIP0298", "using System.Threading.Tasks; async fn f() => Task<int> = 1;")]
    [InlineData("PIP0299", "using System.Threading.Tasks; fn f() => int { await Task.Yield(); 1 }")]
    [InlineData("PIP0299", "using System.Threading.Tasks; async fn f() { let g = () => await Task.Yield(); await Task.Yield(); }")]
    [InlineData("PIP0300", "async fn f() { await 5; }")]
    [InlineData("PIP0307", "fn f() { let x = { ...5, y: 1 }; }")]
    [InlineData("PIP0308", "record P(x: int); fn f(p: P) => P = { ...p, x: 1, x: 2 };")]
    [InlineData("PIP0284", "fn f() => int { defer { return 1; } 2 }")]
    [InlineData("PIP0284", "fn f() { while true { defer { break; } } }")]
    [InlineData("PIP0284", "fn f(x: int?) => int? { defer { let y = x?; } x }")]
    [InlineData("PIP0284", "fn f(x: int?) => int? { try { } finally { let y = x?; } x }")]
    [InlineData("PIP0306", "using System.Collections.Generic; fn f() => IEnumerable<int> { defer { yield return 1; } }")]
    [InlineData("PIP0200", "fn f() { defer PrintLine(x); let x = 1; }")]
    [InlineData("PIP0263", "fn f(r: Result<int, string>) => int = r?.CompareTo(0);")]
    [InlineData("PIP0200", "using System.Collections.Generic; fn f(d: Dictionary<string, string>) { if !d.TryGetValue(\"k\", out let v) { PrintLine(v); return; } }")]
    [InlineData("PIP0261", "using System.Collections.Generic; fn f(d: Dictionary<string, string>) { if d.TryGetValue(\"k\", out let v) { PrintLine(v ?? \"\"); } }")]
    [InlineData("PIP0212", "using System.Collections.Generic; fn f(d: Dictionary<string, string>) { if !d.TryGetValue(\"k\", out let v) { PrintLine(1); } PrintLine(v.Length); }")]
    [InlineData("PIP0312", "fn f() { let n = 0; System.Threading.Interlocked.Increment(ref n); }")]
    [InlineData("PIP0311", "fn g(x: int) { } fn f() { mut n = 0; g(ref n); }")]
    [InlineData("PIP0313", "fn f(c: System.Collections.ObjectModel.ObservableCollection<int>) { let h = c.CollectionChanged; }")]
    [InlineData("PIP0313", "fn f(c: System.Collections.ObjectModel.ObservableCollection<int>) { c.CollectionChanged = (s, e) => PrintLine(1); }")]
    [InlineData("PIP0309", "fn f() { let xs = [1, ...5]; }")]
    [InlineData("PIP0310", "fn f(xs: string[]) { let ys: int[] = [...xs]; }")]
    [InlineData("PIP0310", "fn f(xs: int[]) { let ys: int?[] = [...xs]; }")]
    [InlineData("PIP0221", "fn f(xs: string[]) { let ys = [1, ...xs]; }")]
    [InlineData("PIP0202", "record P(x: int); fn f(p: P) => P = { ...p, x: \"one\" };")]
    [InlineData("PIP0200", "record P(x: int); fn f(p: P) => P = { ...p, x };")]
    [InlineData("PIP0212", "record P(x: int); fn f(p: P) => P = { ...p, z: 1 };")]
    [InlineData("PIP0303", "fn f() => int { yield return 1; }")]
    [InlineData("PIP0303", "using System.Collections.Generic; async fn f() => IEnumerable<int> { await System.Threading.Tasks.Task.Yield(); yield return 1; }")]
    [InlineData("PIP0304", "fn f() { let g = () => { yield return 1; }; }")]
    [InlineData("PIP0305", "using System.Collections.Generic; fn f() => IEnumerable<int> { yield return 1; return; }")]
    [InlineData("PIP0306", "using System.Collections.Generic; fn f() => IEnumerable<int> { try { yield return 1; } catch (e) { } }")]
    [InlineData("PIP0306", "using System.Collections.Generic; fn f() => IEnumerable<int> { try { } finally { yield break; } }")]
    [InlineData("PIP0202", "using System.Collections.Generic; fn f() => IEnumerable<int> { yield return \"x\"; }")]
    [InlineData("PIP0219", "using System.Collections.Generic; fn Main() => IEnumerable<int> { yield return 1; }")]
    [InlineData("PIP0302", "async fn f() { await for x in [1, 2] { } }")]
    [InlineData("PIP0299", "fn f(s: System.Collections.Generic.IAsyncEnumerable<int>) { await for x in s { } }")]
    [InlineData("PIP0294", "async fn f() { await using let s = System.Text.StringBuilder(); }")]
    [InlineData("PIP0301", "using System.Threading.Tasks; trait T { async fn m() => Task; }")]
    [InlineData("PIP0219", "async fn Main() => System.Threading.Tasks.Task<int> = await System.Threading.Tasks.Task.FromResult(1);")]
    [InlineData("PIP0247", "extend Option: System.IComparable<int> { fn CompareTo(other: int) => int = 0; }")]
    public void Async_and_runtime_type_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, program);
    }

    [Theory]
    // `async` and `await` are contextual, as in C#: still usable as names.
    [InlineData("fn f() { let async = 1; let await = async + 1; PrintLine(await); }")]
    [InlineData("fn f() { let yield = 1; PrintLine(yield); }")]
    [InlineData("fn await(x: int) => int = x; fn f() => int = await(2) + 1;")]
    // An async main.
    [InlineData("using System.Threading.Tasks; async fn Main() { await Task.Delay(1); }")]
    public void Async_keywords_are_contextual(string program)
    {
        AssertNoErrors(program);
    }

    [Theory]
    // .NET's names for the builtin types are the same types, as in C#.
    [InlineData("using System; fn f(s: String, n: Int32) => string = s + n.ToString();")]
    [InlineData("fn f(o: object) => string = o.ToString() ?? \"\";")]
    [InlineData("fn f(x: int) => System.Int32 = x;")]
    public void Builtin_types_have_their_csharp_aliases(string program)
    {
        AssertNoErrors(program);
    }

    private static void AssertNoErrors(string program)
    {
        var result = Compilation.Compile(program);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }

    [Theory]
    [InlineData("PIP0200", "fn Main() { PrintLine(y); }")]
    [InlineData("PIP0201", "fn Main() { let a = 1; let a = 2; }")]
    [InlineData("PIP0201", "fn f() {} fn f() {}")]
    [InlineData("PIP0201", "record P(x: int, x: int);")]
    [InlineData("PIP0202", "fn Main() { let a: int = \"s\"; }")]
    [InlineData("PIP0202", "fn Main() { let a: int = 1.5; }")]
    [InlineData("PIP0202", "fn f(a: long) {} fn Main() { f(1.5); }")]
    [InlineData("PIP0203", "fn Main() { let a = 1 + true; }")]
    [InlineData("PIP0203", "fn Main() { let a = \"a\" < \"b\"; }")]
    [InlineData("PIP0204", "fn Main() { let a = -true; }")]
    [InlineData("PIP0205", "fn f(a: int) {} fn Main() { f(); }")]
    [InlineData("PIP0205", "record P(x: int); fn Main() { let p = P(1, 2); }")]
    [InlineData("PIP0206", "fn Main() { let a = 1; a(); }")]
    [InlineData("PIP0207", "fn Main() { let a = 1; a = 2; }")]
    [InlineData("PIP0207", "fn f(a: int) { a = 2; }")]
    [InlineData("PIP0207", "fn Main() { for i in 0..<3 { i = 1; } }")]
    [InlineData("PIP0208", "record P(x: int); fn Main() { let p = P(1); p.x = 2; }")]
    [InlineData("PIP0209", "fn f(a: int) => int { if a > 0 { return 1; } }")]
    [InlineData("PIP0209", "fn f() => int { let a = 1; }")]
    [InlineData("PIP0210", "fn Main() { if 1 { } }")]
    [InlineData("PIP0210", "fn Main() { while \"yes\" { } }")]
    [InlineData("PIP0211", "fn f(a: Foo) {}")]
    [InlineData("PIP0212", "record P(x: int); fn Main() { let p = P(1); PrintLine(p.y); }")]
    [InlineData("PIP0213", "fn Main() { break; }")]
    [InlineData("PIP0214", "fn Main() { let a = PrintLine(1); }")]
    [InlineData("PIP0214", "fn f(a: unit) {}")]
    [InlineData("PIP0215", "fn Main() { return 1; }")]
    [InlineData("PIP0215", "fn f() => int { return; }")]
    [InlineData("PIP0216", "fn Main() { let r = 0..<3; }")]
    [InlineData("PIP0216", "fn Main() { let xs = [1, 2]; let r = xs[(1..2)]; }")]
    [InlineData("PIP0216", "fn Main() { let r = [..3]; }")]
    [InlineData("PIP0216", "fn Main() { let r = [1..3]; }")]
    [InlineData("PIP0373", "fn Main() { let i = ^1; }")]
    [InlineData("PIP0374", "fn Main() { let s = System.Collections.Generic.HashSet<int>(); let x = s[^1]; }")]
    [InlineData("PIP0375", "fn Main() { let x = 5[1..2]; }")]
    [InlineData("PIP0375", "fn Main() { let s = System.Collections.Generic.HashSet<int>(); let x = s[1..2]; }")]
    [InlineData("PIP0376", "fn Main() { let a = int[2, 2]; let x = a[^1, 0]; }")]
    [InlineData("PIP0377", "fn Main() { let xs = [1, 2]; let x = xs[^0]; }")]
    [InlineData("PIP0377", "fn Main() { let xs = [1, 2]; let x = xs[..^0]; }")]
    [InlineData("PIP0378", "fn Main() { let xs = [1, 2]; let x = xs[1..<]; }")]
    [InlineData("PIP0379", "fn Main() { for i in ..3 { } }")]
    [InlineData("PIP0380", "fn Main() { let n = nameof(1 + 2); }")]
    [InlineData("PIP0110", "type Pair<T> = (T, T); fn Main() { }")]
    [InlineData("PIP0202", "record R(x: int) requires x > 0 else 5; fn Main() { }")]
    [InlineData("PIP0200", "record R(x: int) requires x > 0 else $\"{y}\"; fn Main() { }")]
    [InlineData("PIP0114", "fn Main() { let h = <div><p>text</div>; }")]
    [InlineData("PIP0114", "fn Main() { let h = <p>a < b</p>; }")]
    [InlineData("PIP0114", "fn Main() { let h = <p>text</b>; }")]
    [InlineData("PIP0114", "fn Card(title: string) => Html = <p>{title}</p>; fn Main() { let h = <Card data-x=\"1\" title=\"t\" />; }")]
    [InlineData("PIP0509", "fn Main() { let h = <p>{true}</p>; }")]
    [InlineData("PIP0509", "fn Main() { let h = <p>{() => 1}</p>; }")]
    [InlineData("PIP0509", "using System.Threading.Tasks; fn Main() { let h = <p>{Task.FromResult(1)}</p>; }")]
    [InlineData("PIP0509", "record R(x: int); fn Main() { let h = <p title={R(1)}></p>; }")]
    [InlineData("PIP0400", "fn Main() { let q = nosuch$\"select {1}\"; }")]
    [InlineData("PIP0402", "fn Main() { let q = sql$\"select {<p>x</p>}\"; }")]
    [InlineData("PIP0402", "record R(x: int); fn Main() { let q = sql$\"select {R(1)}\"; }")]
    [InlineData("PIP0402", "record R(x: int); fn Main() { let q: Sql = $\"select {R(1)}\"; }")]
    [InlineData("PIP0403", "fn Main() { let q = sql$\"select {1.5:N2}\"; }")]
    [InlineData("PIP0403", "fn Main() { let q = sql$\"select {1,5}\"; }")]
    [InlineData("PIP0402", "record R(x: int); fn Main() { let u = url$\"/lots/{R(1)}\"; }")]
    [InlineData("PIP0402", "fn Main() { let u = url$\"/lots/{<b>x</b>}\"; }")]
    [InlineData("PIP0402", "fn Main() { let u: Url = $\"/lots/{() => 1}\"; }")]
    [InlineData("PIP0402", "record R(x: int); fn Main() { let c = shell$\"git log {R(1)}\"; }")]
    [InlineData("PIP0402", "fn Main() { let c: Shell = $\"git log {<b>x</b>}\"; }")]
    [InlineData("PIP0403", "fn Main() { let c = shell$\"ls {\"a\",5}\"; }")]
    [InlineData("PIP0202", "newtype IssueId = int; newtype ProjectId = int; fn F(id: IssueId) { } fn Main() { F(ProjectId(1)); }")]
    [InlineData("PIP0202", "newtype IssueId = int; fn F(id: IssueId) { } fn Main() { F(1); }")]
    [InlineData("PIP0202", "newtype IssueId = int; fn Main() { let n: int = IssueId(1); }")]
    [InlineData("PIP0203", "newtype IssueId = int; fn Main() { let n = IssueId(1) + IssueId(2); }")]
    [InlineData("PIP0288", "newtype Name = string; fn Main() { let names = Name[3]; }")]
    [InlineData("PIP0335", "fn Main() { let newtype = 1; }")]
    [InlineData("PIP0381", "type A = B; type B = A; fn Main() { }")]
    [InlineData("PIP0201", "record R(x: int); type R = int; fn Main() { }")]
    [InlineData("PIP0111", "record R(params xs: int[]); fn Main() { }")]
    [InlineData("PIP0382", "fn F(params xs: int[], y: int) { } fn Main() { }")]
    [InlineData("PIP0382", "fn F(params xs: string) { } fn Main() { }")]
    [InlineData("PIP0382", "fn F(params xs: int[] = []) { } fn Main() { }")]
    [InlineData("PIP0383", "fn Main() { let n = 1; lock n { } }")]
    [InlineData("PIP0384", "async fn Main() { let o = System.Object(); lock o { await System.Threading.Tasks.Task.Delay(1); } }")]
    [InlineData("PIP0385", "class A { event E: int; } fn Main() { }")]
    [InlineData("PIP0385", "class A { event E: (int) => int; } fn Main() { }")]
    [InlineData("PIP0386", "class A { event E: System.EventHandler; } fn Main() { let a = A(); a.E(a, System.EventArgs.Empty); }")]
    [InlineData("PIP0313", "class A { event E: System.EventHandler; fn F() { let h = E; } } fn Main() { }")]
    [InlineData("PIP0313", "class A { event E: System.EventHandler; } fn Main() { let a = A(); a.E = (s, e) => PrintLine(1); }")]
    [InlineData("PIP0245", "class A: System.ComponentModel.INotifyPropertyChanged { } fn Main() { }")]
    [InlineData("PIP0246", "class A: System.ComponentModel.INotifyPropertyChanged { event PropertyChanged: System.EventHandler; } fn Main() { }")]
    [InlineData("PIP0200", "fn Main() { let n = nameof(nope); }")]
    [InlineData("PIP0212", "record P(x: int); fn Main() { let n = nameof(P.nope); }")]
    [InlineData("PIP0282", "fn Main() { for i in 3 { } }")]
    [InlineData("PIP0007", "fn Main() { let x = 2147483648; }")]
    [InlineData("PIP0288", "fn Main() { let names = string[3]; }")]
    [InlineData("PIP0107", "fn Main() { let t: (int) = 1; }")]
    [InlineData("PIP0292", "fn Main() { let b = (byte)300; }")]
    [InlineData("PIP0292", "fn Main() { let i = (int)1e20; }")]
    [InlineData("PIP0202", "fn Main() { let b: byte = 300; }")]
    [InlineData("PIP0202", "fn Main() { let i = 1; let b: byte = i; }")]
    [InlineData("PIP0202", "fn Main() { mut b: byte = 1; let i = 2; b += i; }")]
    [InlineData("PIP0203", "fn Main() { let x = 1UL + 1; }")]
    [InlineData("PIP0203", "fn Main() { let x = 1.5m + 1.5; }")]
    [InlineData("PIP0204", "fn Main() { let x = -1UL; }")]
    [InlineData("PIP0295", "fn Main() { let x = (int)\"1\"; }")]
    [InlineData("PIP0294", "fn Main() { using let s = \"text\"; }")]
    [InlineData("PIP0294", "fn Main() { using (1) { } }")]
    [InlineData("PIP0294", "fn Main() { let s: string? = None; using let t = s; }")]
    [InlineData("PIP0407", "fn Main() { let s = Piper.Runtime.Secret<string>(\"x\"); PrintLine($\"key {s}\"); }")]
    [InlineData("PIP0407", "fn Main() { let s: Piper.Runtime.Secret<int>? = None; PrintLine($\"pin {s}\"); }")]
    [InlineData("PIP0407", "fn Main() { let s = Piper.Runtime.Secret<double>(1.5); PrintLine($\"{s:F2}\"); }")]
    [InlineData("PIP0207", "fn Main() { using mut s = System.IO.MemoryStream(); s = System.IO.MemoryStream(); }")]
    [InlineData("PIP0108", "fn Main() { using let (a, b) = (1, 2); }")]
    [InlineData("PIP0292", "fn Main() { let x = int.MaxValue + 1; }")]
    [InlineData("PIP0292", "fn Main() { let x = 2_000_000_000 * 2; }")]
    [InlineData("PIP0292", "fn Main() { let x = -(-2147483648); }")]
    [InlineData("PIP0292", "fn Main() { let x = long.MinValue / -1L; }")]
    [InlineData("PIP0293", "fn Main() { let x = 10 / (5 - 5); }")]
    [InlineData("PIP0293", "fn Main() { let x = 7L % 0; }")]
    [InlineData("PIP0291", "fn f(x: int) {} fn Main() { f(out let n); }")]
    [InlineData("PIP0207", "fn Main() { let n = 0; int.TryParse(\"1\", out n); }")]
    [InlineData("PIP0274", "fn Main() { mut n = \"\"; int.TryParse(\"1\", out n); }")]
    [InlineData("PIP0274", "fn Main() { int.TryParse(out let n, \"1\"); }")]
    [InlineData("PIP0201", "fn Main() { let n = 1; int.TryParse(\"1\", out let n); }")]
    [InlineData("PIP0200", "fn Main() { while int.TryParse(\"1\", out let n) { break; } let m = n; }")]
    [InlineData("PIP0289", "fn Main() { let (a, b) = 1; }")]
    [InlineData("PIP0289", "fn Main() { let (a, b) = (1, 2, 3); }")]
    [InlineData("PIP0290", "fn Main() { let t = (x: 1, x: 2); }")]
    [InlineData("PIP0290", "fn Main() { let t = (Item2: 1, b: 2); }")]
    [InlineData("PIP0207", "fn Main() { let a = 1; mut b = 2; (a, b) = (b, a); }")]
    [InlineData("PIP0202", "fn Main() { mut a = 1; mut b = 2; (a, b) = (1L, 2); }")]
    [InlineData("PIP0230", "fn f(t: (bool, int)) => int = match t { (true, _) => 1, (false, 0) => 2 };")]
    [InlineData("PIP0236", "fn f(t: (int, int)) => int = match t { (a, b, c) => 1 };")]
    [InlineData("PIP0202", "fn Main() { let xs: int[] = [1]; let s: string[] = xs; }")]
    [InlineData("PIP0007", "fn Main() { let x = 3 - 2147483648; }")]
    [InlineData("PIP0240", "fn f<T>(x: T) {} fn Main() { let a = f; }")]
    [InlineData("PIP0217", "fn Main() { let a = PrintLine; }")]
    [InlineData("PIP0217", "fn Main() { let a = int[]; }")]
    [InlineData("PIP0219", "fn Main(a: int) {}")]
    [InlineData("PIP0219", "fn Main(args: string[], more: int) {}")]
    [InlineData("PIP0219", "fn Main(args: int[]) {}")]
    [InlineData("PIP0220", "record P(P: int);")]
    [InlineData("PIP0221", "fn Main() { let a = if true { 1 } else { \"s\" }; }")]
    public void Semantic_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, program);
    }

    private const string Shapes = "enum S { A, B(x: int) } record P(a: int, b: int); ";

    [Theory]
    [InlineData("PIP0201", "fn f(p: P) => int = match p { P(x, x) => x };")]
    [InlineData("PIP0207", "fn f(n: int) { match n { x => { x = 1; } } }")]
    [InlineData("PIP0221", "fn f(n: int) { let a = match n { 0 => 1, _ => \"s\" }; }")]
    [InlineData("PIP0222", "enum E { ToString }")]
    [InlineData("PIP0222", "record R(Equals: int);")]
    [InlineData("PIP0230", "fn f(s: S) => int = match s { A => 1 };")]
    [InlineData("PIP0232", "fn f() { let s = S.B; }")]
    [InlineData("PIP0232", "fn f() { let s = S.A(); }")]
    [InlineData("PIP0234", "fn f(n: int) => int = match n { \"a\" => 1, _ => 2 };")]
    [InlineData("PIP0234", "fn f(s: S) => int = match s { P(_, _) => 1, _ => 2 };")]
    [InlineData("PIP0235", "fn f() { let s = S.C; }")]
    [InlineData("PIP0235", "fn f(s: S) => int = match s { C(x) => 1, _ => 2 };")]
    [InlineData("PIP0236", "fn f(s: S) => int = match s { B(x, y) => 1, _ => 2 };")]
    [InlineData("PIP0236", "fn f(s: S) => int = match s { B => 1, _ => 2 };")]
    [InlineData("PIP0296", "fn f(s: S) => int = match s { B(x) | A => 1, _ => 2 };")]
    [InlineData("PIP0296", "fn f(p: P, t: string) => int = match (p, t) { (P(x, _), _) | (_, x) => 1 };")]
    [InlineData("PIP0296", "fn f(s: S) => int = if s is B(x) | A { 1 } else { 2 };")]
    [InlineData("PIP0262", "fn f(s: S) => bool = s is B(x) | B(x);")]
    [InlineData("PIP0238", "enum E {}")]
    [InlineData("PIP0238", "enum E { E }")]
    [InlineData("PIP0239", "fn f(t: string) => int = match t { \"a\"..\"z\" => 1, _ => 2 };")]
    [InlineData("PIP0239", "fn f(n: int) => int = match n { 5..1 => 1, _ => 2 };")]
    public void Pattern_matching_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, Shapes + program);
    }

    [Theory]
    [InlineData("match s { A => 1 }", "S.B(_)")]
    [InlineData("match s { B(_) => 1 }", "S.A")]
    [InlineData("match s { A => 1, B(0) => 2 }", "S.B(_)")]
    [InlineData("match s { A => 1, B(x) if x > 0 => 2 }", "S.B(_)")]
    [InlineData("match flag { true => 1 }", "false")]
    [InlineData("match n { 0 => 1, 1..9 => 2 }", "_")]
    [InlineData("match n { -2147483648..0 => 1, 2..2147483647 => 2 }", "1")]
    [InlineData("match n { -2147483648..0 => 1, 5..2147483647 => 2 }", "1..4")]
    [InlineData("match p { P(0, _) => 1, P(_, 0) => 2 }", "P(_, _)")]
    [InlineData("match pair { Pair(true, true) => 1, Pair(false, _) => 2 }", "Pair(true, false)")]
    public void Non_exhaustive_matches_name_a_missing_case(string match, string missing)
    {
        var program = Shapes + "record Pair(l: bool, r: bool); " +
            $"fn f(s: S, flag: bool, n: int, p: P, pair: Pair) => int = {match};";
        var diagnostic = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0230", diagnostic.Code);
        Assert.Contains($"'{missing}' is not covered", diagnostic.Message);
    }

    /// <summary>Durations are whole numbers of ticks, so a match on one is checked as a match on an integer is.</summary>
    [Theory]
    [InlineData("match t { < 0s => 1, 0s..1min => 2 }", "_")]
    [InlineData("match t { < 0s => 1, > 1s => 2 }", "0s..1s")]
    public void Non_exhaustive_duration_matches_name_a_missing_range(string match, string missing)
    {
        var diagnostic = Assert.Single(Compilation.Compile($"fn f(t: System.TimeSpan) => int = {match};").Diagnostics);
        Assert.Equal("PIP0230", diagnostic.Code);
        Assert.Contains($"'{missing}' is not covered", diagnostic.Message);
    }

    [Fact]
    public void A_match_on_durations_can_be_exhaustive_without_a_wildcard()
    {
        Assert.Empty(Compilation.Compile("fn f(t: System.TimeSpan) => int = match t { < 0s => 1, 0s => 2, > 0s => 3 };").Diagnostics);
    }

    [Theory]
    [InlineData("fn f(n: int) => bool = n is 5s;", "PIP0")]
    [InlineData("fn f() => int = 30s;", "PIP0")]
    public void Durations_are_timespans_not_numbers(string program, string code)
    {
        Assert.StartsWith(code, Assert.Single(Compilation.Compile(program).Diagnostics).Code);
    }

    [Theory]
    [InlineData("match n { _ => 1, 0 => 2 }")]
    [InlineData("match s { A => 1, A => 2, B(_) => 3 }")]
    [InlineData("match s { B(_) => 1, B(5) => 2, A => 3 }")]
    [InlineData("match flag { true | false => 1, true => 2 }")]
    [InlineData("match n { 1..5 => 1, 3 => 2, _ => 3 }")]
    [InlineData("match n { 0..<10 => 1, 5..9 => 2, _ => 3 }")]
    [InlineData("match n { 1 | 2 | 3 => 1, 2..3 => 2, _ => 3 }")]
    [InlineData("match n { 0..4 => 1, 5..9 => 2, 3..7 => 3, _ => 4 }")]
    [InlineData("match s { Typo => 1, A => 2 }")]
    public void Unreachable_arms_are_warnings(string match)
    {
        var result = Compilation.Compile(Shapes + $"fn f(s: S, flag: bool, n: int) => int = {match};");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal(("PIP0231", Diagnostics.DiagnosticSeverity.Warning), (warning.Code, warning.Severity));
    }

    [Fact]
    public void Every_hole_that_cant_go_in_sql_is_reported_where_it_is()
    {
        const string source = "record R(x: int); fn Main() { let q = sql$\"select {R(1)}, {2}, {true}, {R(3)}\"; }";
        var result = Compilation.Compile(source);
        var errors = result.Diagnostics.Where(d => d.Code == "PIP0402").ToList();
        Assert.Equal(2, errors.Count);
        Assert.Equal("R(1)", source.Substring(errors[0].Span.Start, errors[0].Span.Length));
        Assert.Equal("R(3)", source.Substring(errors[1].Span.Start, errors[1].Span.Length));
    }

    [Fact]
    public void A_programs_own_Sql_or_Url_type_hides_the_builtin_one()
    {
        // `$"…"` given to them is text, as they aren't kinds; and sql$/url$ still make Piper.Runtime's.
        const string source = """
            using System;
            record Sql(text: string);
            record Url(text: string);
            fn Main() {
                Console.WriteLine(Sql($"a {1}").text);
                Console.WriteLine(Url($"b {2}").text);
                Console.WriteLine(sql$"c {3}".Text);
                Console.WriteLine(url$"/d/{"e f"}");
            }
            """;
        var result = Compilation.Compile(source);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("a 1\nb 2\nc @p0\n/d/e%20f\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_shell_command_with_an_unclosed_quote_is_a_compile_error()
    {
        var result = Compilation.Compile("using System; fn Main() { let c = shell$\"git commit -m \\\"oops {1}\"; }");
        Assert.Equal(["PIP0414"], result.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public void An_argument_without_a_type_takes_it_from_the_others()
    {
        // None, Ok(…), [] alone can't say their type; a generic call's other arguments do, whichever comes first.
        var result = Compilation.Compile("""
            using System; using System.Collections.Generic;
            fn Parse(text: string) => Result<int, string> = int.TryParse(text, out let n) ? Ok(n) : Err("no");
            fn Same<T>(a: T, b: T) => bool = EqualityComparer<T>.Default.Equals(a, b);
            fn Pick<T>(a: T, b: T) => T = a;
            fn Main() {
                Console.WriteLine(Same(Ok(1), Parse("1")));
                Console.WriteLine(Same(None, Some(3)));
                Console.WriteLine(Same(Err("no"), Parse("x")));
                Console.WriteLine(Pick([], [1, 2]).Count);
                let none: int? = None;
                AssertEqual(Ok(1), Parse("1"));
                AssertEqual(None, none);
                AssertEqual(none, None);
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("True\nFalse\nTrue\n0\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_dotnet_null_through_a_type_parameter_is_None()
    {
        // .NET's T? for a Piper type parameter: null for any reference T, so Piper reads it as an Option.
        var result = Compilation.Compile("""
            using System; using System.Collections.Generic; using System.Linq; using System.Text.Json;
            record Book(title: string);
            fn Read<T>(json: string) => T? = JsonSerializer.Deserialize<T>(json);
            fn Head<T>(xs: List<T>) => T? = xs.FirstOrDefault();
            fn Main() {
                Console.WriteLine(Read<Book>("null") is None);
                Console.WriteLine(Read<Book>("{\"title\":\"Dune\"}")?.title ?? "none");
                Console.WriteLine(Head(List<string>()) ?? "empty");
                Console.WriteLine(Head(["a", "b"]) ?? "empty");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("True\nDune\nempty\na\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_Piper_optional_type_parameter_passes_to_dotnet_as_null()
    {
        // EqualityComparer<T>.Equals(T? x, T? y): None goes as null (default for a value type, as in C#).
        var result = Compilation.Compile("""
            using System; using System.Collections.Generic;
            fn Same<T>(a: T?, b: T?) => bool = EqualityComparer<T>.Default.Equals(a, b);
            fn Main() {
                let none: string? = None;
                Console.WriteLine(Same(none, none));
                Console.WriteLine(Same(Some("x"), none));
                Console.WriteLine(Same(Some("x"), Some("x")));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("True\nFalse\nTrue\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_dotnet_task_of_null_through_a_type_parameter_gives_None()
    {
        var result = Compilation.Compile("""
            using System; using System.IO; using System.Text; using System.Text.Json; using System.Threading.Tasks;
            record Book(title: string);
            async fn Read<T>(json: string) => Task<T?> {
                let stream = MemoryStream(Encoding.UTF8.GetBytes(json));
                await JsonSerializer.DeserializeAsync<T>(stream)
            }
            async fn Main() => Task {
                Console.WriteLine((await Read<Book>("null")) is None);
                Console.WriteLine((await Read<Book>("{\"title\":\"Dune\"}"))?.title ?? "none");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("True\nDune\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_dotnet_generic_taking_an_Option_infers_from_a_Piper_optional()
    {
        // ToNullableValue<T>(Option<T>): T is inferred from the `int?`, as .NET's Option<T> is Piper's.
        var result = Compilation.Compile("""
            using System; using Piper.Runtime;
            fn Main() {
                let some: int? = Some(3);
                let none: int? = None;
                Console.WriteLine(PiperInterop.ToNullableValue(some) ?? -1);
                Console.WriteLine(PiperInterop.ToNullableValue(none) ?? -1);
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("3\n-1\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_url_goes_in_markup_as_itself()
    {
        var result = Compilation.Compile("using System; fn Main() { let u = url$\"/lots/{\"a b\"}?x={1}\"; Console.WriteLine(<a href={u}>{u}</a>); }");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("<a href=\"/lots/a%20b?x=1\">/lots/a%20b?x=1</a>", run.Output.Trim());
    }

    [Fact]
    public void An_interpolated_string_can_be_a_formattable_string()
    {
        // As in C#: FormattableString.Invariant($"…") formats its holes in the invariant culture.
        var result = Compilation.Compile("using System; fn Main() { let n = 1234.5; Console.WriteLine(FormattableString.Invariant($\"{n:N1}\")); }");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("1,234.5", run.Output.Trim());
    }

    private const string Races ="using System.Collections.Generic; using System.Threading; using System.Threading.Tasks; ";

    /// <summary>
    /// Changing what code on other threads also uses, without a lock, is warned about: in a parallel loop's body,
    /// anything shared; in a group of tasks, what another task in it uses too.
    /// </summary>
    [Theory]
    [InlineData("mut total = 0; Parallel.For(0, 10, i => { total += i; });", true)]
    [InlineData("let names: List<string> = []; Parallel.For(0, 10, i => { names.Add($\"{i}\"); });", true)]
    [InlineData("let seen: Dictionary<int, int> = Dictionary<int, int>(); Parallel.For(0, 10, i => { seen[i] = i; });", true)]
    [InlineData("mut a = 0; Task.WaitAll(Task.Run(() => { a = 1; }), Task.Run(() => { a = 2; }));", true)]
    [InlineData("mut a = 0; Task.WaitAll(Task.Run(() => { a = 1; }), Task.Run(() => { PrintLine(a); }));", true)]
    [InlineData("mut total = 0; let gate = Lock(); Parallel.For(0, 10, i => { lock gate { total += i; } });", false)]
    [InlineData("mut total = 0; Parallel.For(0, 10, i => { Interlocked.Add(ref total, i); });", false)]
    [InlineData("Parallel.For(0, 10, i => { mut mine = 0; mine += i; let local: List<int> = []; local.Add(i); });", false)]
    [InlineData("mut a = 0; mut b = 0; Task.WaitAll(Task.Run(() => { a = 1; }), Task.Run(() => { b = 2; }));", false)]
    [InlineData("mut a = 0; Task.Run(() => { a = 1; }).Wait();", false)]
    public void Data_races_are_warnings(string body, bool warned)
    {
        var result = Compilation.Compile(Races + $"fn Main() {{ {body} }}");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        if (warned)
        {
            // Each task that writes is warned about, so a pair writing the same variable gets two.
            Assert.NotEmpty(result.Diagnostics);
            Assert.All(result.Diagnostics, d => Assert.Equal(("PIP0387", DiagnosticSeverity.Warning), (d.Code, d.Severity)));
        }
        else
            Assert.Empty(result.Diagnostics);
    }

    private const string ListPatterns = "using System.Collections.Generic; ";

    [Theory]
    [InlineData("match xs { [] => 0, [x] => x }", "[_, _, ...]")]
    [InlineData("match xs { [x, ...rest] => x }", "[]")]
    [InlineData("match xs { [] => 0, [x, y] => x, [x, y, z, ...] => z }", "[_]")]
    [InlineData("match xs { [] => 0, [0, ...] => 1 }", "[_]")]
    [InlineData("match n { < 0 => 1, > 0 => 2 }", "0")]
    [InlineData("match n { <= 10 => 1, 12..20 => 2, > 20 => 3 }", "11")]
    [InlineData("match p { { a: 0 } => 1, P { b: 0 } => 2 }", "P(_, _)")]
    [InlineData("match s { B { x: < 0 } => 1, A => 2 }", "S.B(_)")]
    [InlineData("match text { { Length: 0 } => 1 }", "_")]
    public void Non_exhaustive_new_patterns_name_a_missing_case(string match, string missing)
    {
        var program = ListPatterns + Shapes + $"fn f(xs: List<int>, n: int, p: P, s: S, text: string) => int = {match};";
        var diagnostic = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0230", diagnostic.Code);
        Assert.Contains($"'{missing}' is not covered", diagnostic.Message);
    }

    [Theory]
    [InlineData("match xs { [] => 0, [x, ...] => x }")]
    [InlineData("match xs { [x, y, ...] => 1, [x] => 2, [] => 3 }")]
    [InlineData("match xs { [..., last] => last, [] => 0 }")]
    [InlineData("match n { < 0 => 1, 0 => 2, > 0 => 3 }")]
    [InlineData("match n { < 5 => 1, >= 5 => 2 }")]
    [InlineData("match p { { a: 0 } => 1, P { a: _, b: _ } => 2 }")]
    [InlineData("match text { { Length: 0 } => 1, { } => 2 }")]
    public void New_patterns_can_be_exhaustive(string match)
    {
        var program = ListPatterns + Shapes + $"fn f(xs: List<int>, n: int, p: P, s: S, text: string) => int = {match};";
        AssertNoErrors(program);
        Assert.Empty(Compilation.Compile(program).Diagnostics);
    }

    [Theory]
    [InlineData("match xs { [...] => 1, [x] => 2 }")]
    [InlineData("match xs { [x, ...] => 1, [y, z] => 2, _ => 3 }")]
    [InlineData("match n { < 10 => 1, 5 => 2, _ => 3 }")]
    [InlineData("match p { P(_, _) => 1, { a: 1 } => 2 }")]
    public void New_patterns_make_later_arms_unreachable(string match)
    {
        var result = Compilation.Compile(ListPatterns + Shapes + $"fn f(xs: List<int>, n: int, p: P) => int = {match};");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal("PIP0231", Assert.Single(result.Diagnostics).Code);
    }

    [Theory]
    [InlineData("PIP0322", "fn f(n: int) => bool = n is [x];")]
    [InlineData("PIP0323", "fn f(xs: int[]) => bool = xs is [..., ...];")]
    [InlineData("PIP0323", "using System.Collections.Generic; fn f(xs: IReadOnlyList<int>) => int = match xs { [x, ...rest] => x, _ => 0 };")]
    [InlineData("PIP0324", "enum E { A } fn f(e: E) => bool = e is { x: 1 };")]
    [InlineData("PIP0324", "fn f(o: int?) => bool = o is { Value: 1 };")]
    [InlineData("PIP0325", "record P(a: int); fn f(p: P) => bool = p is { a: 1, a: 2 };")]
    [InlineData("PIP0212", "record P(a: int); fn f(p: P) => bool = p is P { b: 1 };")]
    [InlineData("PIP0212", "fn f(s: string) => bool = s is { Size: 1 };")]
    [InlineData("PIP0327", "fn f(s: string) => bool = s is < \"m\";")]
    [InlineData("PIP0328", "fn f(n: uint) => bool = n is < 0;")]
    [InlineData("PIP0234", "fn f(n: int) => bool = n is < 'a';")]
    public void Invalid_new_patterns_are_errors(string code, string program) => AssertSingleError(code, program);

    [Fact]
    public void A_property_pattern_on_a_member_that_can_be_null_is_an_error()
    {
        // Exception.InnerException is Exception?, which Piper reads as an optional.
        AssertSingleError("PIP0326", "fn f(e: System.Exception) => bool = e is { InnerException: _ };");
    }

    [Theory]
    [InlineData("PIP0329", "[Nonexistent] fn f() { }")]
    [InlineData("PIP0329", "[System.String] fn f() { }")]
    [InlineData("PIP0330", "fn g() => string = \"x\"; [System.Obsolete(g())] fn f() { }")]
    [InlineData("PIP0330", "[System.Obsolete(DiagnosticId = \"A\", \"x\")] fn f() { }")]
    [InlineData("PIP0274", "[System.Obsolete(1, 2, 3)] fn f() { }")]
    [InlineData("PIP0212", "[System.Obsolete(Nope = 1)] fn f() { }")]
    [InlineData("PIP0331", "[System.Serializable] fn f() { }")]
    [InlineData("PIP0331", "[System.Flags] record R(x: int);")]
    [InlineData("PIP0332", "[System.Obsolete] [System.Obsolete] fn f() { }")]
    [InlineData("PIP0334", "[System.Obsolete(\"gone\", true)] fn old() { } fn f() { old(); }")]
    public void Invalid_attributes_are_errors(string code, string program) => AssertSingleError(code, program);

    /// <summary>.NET says these go on any class, but C# takes them only on an attribute's, so it was an internal compiler error.</summary>
    [Theory]
    [InlineData("[System.AttributeUsage(System.AttributeTargets.Class)] class A { }")]
    [InlineData("[type: System.AttributeUsage(System.AttributeTargets.Class)] class A { }")]
    [InlineData("[System.AttributeUsage(System.AttributeTargets.Class)] class A(): System.Exception() { }")]
    [InlineData("[System.AttributeUsage(System.AttributeTargets.Class)] record A(x: int);")]
    [InlineData("[System.AttributeUsage(System.AttributeTargets.Class)] enum A { X, Y(z: int) }")]
    [InlineData("enum A { [System.AttributeUsage(System.AttributeTargets.Class)] X, Y(z: int) }")]
    [InlineData("[System.AttributeUsage(System.AttributeTargets.Class)] newtype A = int;")]
    [InlineData("[System.Diagnostics.Conditional(\"DEBUG\")] class A { }")]
    public void An_attribute_classs_attributes_need_one(string program)
    {
        var error = Assert.Single(Compilation.Compile(program + " fn Main() { }").Diagnostics);
        Assert.Equal("PIP0331", error.Code);
        Assert.Contains("unless it's a class that derives from System.Attribute.", error.Message);
    }

    /// <summary>Rules of C#'s that an attribute's own usage doesn't say, each of which was an internal compiler error.</summary>
    [Theory]
    [InlineData("[Conditional(\"DEBUG\")] fn F() => int = 1;", "so it can't return a value.")]
    [InlineData("[Conditional(\"DEBUG\")] async fn F() { await System.Threading.Tasks.Task.Yield(); }", "so it can't be async, as they'd have no Task to give.")]
    [InlineData("[Conditional(\"not a name\")] fn F() { }", "\"not a name\" isn't a symbol's name, such as \"DEBUG\".")]
    [InlineData("const Name = \"a b\"; [Conditional(Name)] fn F() { }", "\"a b\" isn't a symbol's name")]
    [InlineData("trait T { [Conditional(\"DEBUG\")] fn F(); }", "so it can't be a trait's method.")]
    [InlineData("trait T { [Conditional(\"DEBUG\")] fn F() { } }", "so it can't be a trait's method.")]
    [InlineData("trait T { fn F(); } class A(): T { [Conditional(\"DEBUG\")] fn F() { } }", "so it can't implement T's 'F'.")]
    [InlineData("trait P { fn F(); } trait T: P { } class A(): T { [Conditional(\"DEBUG\")] fn F() { } }", "so it can't implement P's 'F'.")]
    [InlineData("trait T { fn F(); } record R(x: int); extend R: T { [Conditional(\"DEBUG\")] fn F() { } }", "so it can't implement T's 'F'.")]
    [InlineData("class A(): IDisposable { [Conditional(\"DEBUG\")] fn Dispose() { } }", "so it can't implement IDisposable's 'Dispose'.")]
    [InlineData("class B() { virtual fn F() { } } class A(): B() { [Conditional(\"DEBUG\")] override fn F() { } }", "it goes on the virtual method, not on what overrides it.")]
    [InlineData("fn F([CallerLineNumber] n: int) { }", "so that needs a default: '= 0'.")]
    [InlineData("fn F([CallerMemberName] n: string) { }", "so that needs a default: '= \"\"'.")]
    [InlineData("fn F([CallerLineNumber] n: string = \"\") { }", "it gives an int, which a parameter of type 'string' can't take.")]
    [InlineData("fn F([CallerLineNumber] n: short = 0) { }", "it gives an int, which a parameter of type 'short' can't take.")]
    [InlineData("fn F([CallerFilePath] n: string? = null) { }", "it gives a string, which a parameter of type 'string?' can't take.")]
    [InlineData("fn F(a: int, [CallerArgumentExpression(\"a\")] n: int = 0) { }", "it gives a string, which a parameter of type 'int' can't take.")]
    [InlineData("record R([CallerLineNumber] n: int);", "so that needs a default")]
    [InlineData("enum E { A([CallerLineNumber] n: int) }", "so that needs a default")]
    [InlineData("class A([CallerLineNumber] n: int) { }", "so that needs a default")]
    [InlineData("trait T { fn F([CallerLineNumber] n: int); }", "so that needs a default")]
    [InlineData("fn F() { let f = ([CallerLineNumber] n: int) => n; PrintLine(f(1)); }", "so that needs a default")]
    [InlineData("[Extension] fn F() { }", "the C# compiler adds it itself, where it's needed. To add a method to a type, use 'extend'.")]
    [InlineData("[Extension] class A { }", "To add a method to a type, use 'extend'.")]
    [InlineData("[IsReadOnly] newtype A = int;", "the C# compiler adds it itself, where it's needed.")]
    [InlineData("[IsByRefLike] newtype A = int;", "the C# compiler adds it itself, where it's needed.")]
    [InlineData("class A { [FixedBuffer(typeof(int), 3)] let x = 1; }", "the C# compiler adds it itself, where it's needed.")]
    [InlineData("[System.Text.Json.Serialization.JsonSerializable(typeof(int))] newtype A = int;", "can't be applied to a newtype; it's valid on: Class.")]
    [InlineData("[InlineArray(4)] newtype A = int;", "can't be applied to a newtype")]
    public void An_attribute_keeps_to_csharps_rules(string program, string message)
    {
        var error = Assert.Single(Compilation.Compile($"using System; using System.Diagnostics; using System.Runtime.CompilerServices; {program} fn Main() {{ }}").Diagnostics);
        Assert.Equal("PIP0331", error.Code);
        Assert.Contains(message, error.Message);
    }

    [Theory]
    [InlineData("[System.Diagnostics.Conditional(\"DEBUG\")] fn F(x: int) { } fn Main() { [1].ForEach(F); }", "'(x) => F(x)'")]
    [InlineData("[System.Diagnostics.Conditional(\"DEBUG\")] fn F() { } fn Main() { let f: System.Action = F; f(); }", "'() => F()'")]
    [InlineData("class A { [System.Diagnostics.Conditional(\"DEBUG\")] static fn F(x: int, y: int) { } } fn Main() { let f = A.F; }", "'(x, y) => F(x, y)'")]
    public void A_conditional_function_is_only_called(string program, string message)
    {
        var error = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0523", error.Code);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void Attributes_that_keep_to_csharps_rules_work()
    {
        var result = Compilation.Compile([new Piper.Text.SourceText("""
            using System;
            using System.Diagnostics;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            [type: Serializable, StructLayout(LayoutKind.Auto)] newtype Id = int;
            record Place([CallerLineNumber] line: int = 0);
            class Log(): IDisposable {
                fn Dispose() { }
                [Conditional("NOPE")] fn Debug() { PrintLine("left out"); }
                [Conditional("NOPE")] virtual fn Trace() { PrintLine("left out"); }
                [Conditional("NOPE")] static fn All() { PrintLine("left out"); }
            }
            [Conditional("NOPE")] fn Each(x: int) { PrintLine("left out"); }
            fn Where([CallerMemberName] name: string = "", [CallerLineNumber] line: long = 0) => string = $"{name} {line}";
            fn Said(value: int, [CallerArgumentExpression("value")] text: string = "") => string = text;
            fn Main() {
                using let log = Log();
                log.Debug(); log.Trace(); Log.All();
                [1].ForEach(x => Each(x));
                PrintLine(Id(5));
                PrintLine(Place());
                PrintLine(Where());
                PrintLine(Said(1 + 2));
            }
            """, "main.piper")], new CompilationOptions(LineDirectives: true));
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.Empty(run.Errors);
        Assert.Equal(["5", "Place { line = 21 }", "Main 22", "1 + 2"], run.Output.Trim().ReplaceLineEndings("\n").Split('\n'));
    }

    /// <summary>C# takes a constant as a default only for a few types, so for others it was an internal compiler error.</summary>
    [Theory]
    [InlineData("fn F(o: object = \"hi\") { } fn Main() { F(); }", "The type 'object' can't have a default value, as .NET keeps only a number, bool, char, string or enum member. Write 'o: object? = null', and give the value with '??' where it's used.")]
    [InlineData("fn F(o: object = 5) { } fn Main() { F(); }", "'o: object? = null'")]
    [InlineData("fn F(o: object = System.DayOfWeek.Friday) { } fn Main() { }", "'o: object? = null'")]
    [InlineData("fn F(o: System.IComparable = 5) { } fn Main() { }", "'o: System.IComparable? = null'")]
    [InlineData("fn F(o: System.Type = typeof(int)) { } fn Main() { }", "'o: System.Type? = null'")]
    [InlineData("fn F(o: System.Numerics.BigInteger = 5) { } fn Main() { }", "'o: System.Numerics.BigInteger? = null'")]
    [InlineData("trait T { } extend int: T { } fn F(o: T = 5) { } fn Main() { }", "'o: T? = null'")]
    [InlineData("record R(o: object = 5); fn Main() { PrintLine(R()); }", "'o: object? = null'")]
    [InlineData("enum E { A(o: object = 5) } fn Main() { PrintLine(E.A()); }", "'o: object? = null'")]
    [InlineData("class A(o: object = 5) { } fn Main() { let _ = A(); }", "'o: object? = null'")]
    [InlineData("class A { fn F(o: object = 5) { } } fn Main() { A().F(); }", "'o: object? = null'")]
    [InlineData("fn Main() { fn F(o: object = 5) { } F(); }", "'o: object? = null'")]
    public void A_type_net_keeps_no_constant_of_has_no_default(string program, string message)
    {
        var error = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0345", error.Code);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void Constant_defaults_and_an_optional_for_the_rest_work()
    {
        var result = Compilation.Compile("""
            using System;
            fn F(a: byte = 1, b: char = 'c', c: bool = true, d: float = 1.5f, e: decimal = 2, f: string = "s", g: DayOfWeek = DayOfWeek.Friday) => string = $"{a}{b}{c}{e}{f}{g}{d > 1.0f}";
            fn Show(o: object? = null) { let shown = o ?? "hi"; PrintLine(shown); }
            fn Main() { PrintLine(F()); Show(); Show(5); }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.Empty(run.Errors);
        Assert.Equal(["1cTrue2sFridayTrue", "hi", "5"], run.Output.Trim().ReplaceLineEndings("\n").Split('\n'));
    }

    [Fact]
    public void An_attribute_class_takes_an_attribute_usage()
    {
        var result = Compilation.Compile("""
            using System;
            using System.Diagnostics;
            [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)] class Mark(): Attribute() { }
            [AttributeUsage(AttributeTargets.Method), Conditional("DEBUG")] class Special(): Mark() { }
            [Conditional("NOPE")] fn Log() { PrintLine("logged"); }
            fn Main() {
                for each in [typeof(Mark), typeof(Special)] {
                    for usage in each.GetCustomAttributes(typeof(AttributeUsageAttribute), false) { PrintLine(((AttributeUsageAttribute)usage).ValidOn); }
                }
                Log();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.Empty(run.Errors);
        Assert.Equal(["Class", "Method"], run.Output.Trim().ReplaceLineEndings("\n").Split('\n'));
    }

    [Fact]
    public void Using_an_obsolete_declaration_is_a_warning()
    {
        var result = Compilation.Compile("""
            [System.Obsolete("Use area.")]
            fn size() => int = 1;

            [System.Obsolete]
            record Old(x: int);

            fn Main() {
                PrintLine(size());
                PrintLine(Old(1).x);
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal(
            ["'size' is obsolete: Use area.", "'Old' is obsolete."],
            result.Diagnostics.Select(d => d.Message));
        Assert.All(result.Diagnostics, d => Assert.Equal(("PIP0333", DiagnosticSeverity.Warning), (d.Code, d.Severity)));
    }

    [Fact]
    public void Attributes_are_emitted_on_their_declarations()
    {
        var result = Compilation.Compile("""
            using System.Text.Json.Serialization;
            [System.Obsolete("old")]
            record P([JsonPropertyName("id")] x: int);
            fn f([System.Diagnostics.CodeAnalysis.StringSyntax("Regex")] p: string) { }
            """);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Contains("[global::System.ObsoleteAttribute(\"old\")]", result.CSharp);
        Assert.Contains("[property: global::System.Text.Json.Serialization.JsonPropertyNameAttribute(\"id\")] int x", result.CSharp);
        Assert.Contains("[global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute(\"Regex\")] string p", result.CSharp);
    }

    /// <summary>`typeof(Pair<,>)` is an open generic, as in C#: the definition, with a comma for each argument after the first.</summary>
    [Fact]
    public void Typeof_takes_an_open_generic()
    {
        var result = Compilation.Compile("""
            using System;
            using System.Collections.Generic;
            trait Repo<T> { fn Say() => string; }
            record Pair<A, B>(a: A, b: B);
            class Marked(made: Type) { public fn Name() => string = made.Name; }
            fn Main() {
                for each in [typeof(Repo<>), typeof(Pair<,>), typeof(List<>), typeof(System.Collections.Generic.Dictionary<,>), typeof(Action<,,>), typeof(Pair<int, List<int>>)] { PrintLine($"{each.Name}{each.IsGenericTypeDefinition}"); }
                PrintLine(typeof(Pair<int, string>).GetGenericTypeDefinition() == typeof(Pair<,>));
                PrintLine(Marked(typeof(Repo<>)).Name());
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.Empty(run.Errors);
        Assert.Equal(["Repo`1True", "Pair`2True", "List`1True", "Dictionary`2True", "Action`3True", "Pair`2False", "True", "Repo`1"], run.Output.Trim().ReplaceLineEndings("\n").Split('\n'));
    }

    [Theory]
    [InlineData("PIP0241", "record Pair<A, B>(a: A, b: B); fn Main() { PrintLine(typeof(Pair<>)); }")]
    [InlineData("PIP0241", "class Plain { } fn Main() { PrintLine(typeof(Plain<>)); }")]
    [InlineData("PIP0241", "fn Main() { PrintLine(typeof(System.Collections.Generic.List<,>)); }")]
    [InlineData("PIP0211", "fn Main() { PrintLine(typeof(Nope<>)); }")]
    public void An_open_generic_must_be_one(string code, string program) => AssertSingleError(code, program);

    [Fact]
    public void An_open_generic_is_only_in_a_typeof() =>
        Assert.Contains(Compilation.Compile("class Box<T> { } fn Take(box: Box<>) { } fn Main() { }").Diagnostics, d => d.Code == "PIP0241");

    /// <summary>Wherever a parameter is, its attribute is there in C#, where .NET (dependency injection, say) looks for it.</summary>
    [Fact]
    public void A_parameters_attribute_is_emitted_wherever_the_parameter_is()
    {
        var result = Compilation.Compile("""
            using System;
            using System.ComponentModel;
            using System.Linq;
            class A([Description("primary")] a: int, [param: Description("named")] n: int = 1) {
                public A([Description("second")] a: int, b: string) : this(a) {}
                fn M([Description("method")] a: int) => int = a;
                prop this[[Description("indexer")] a: int] => int = a;
            }
            trait T { fn R([Description("required")] a: int) => int; }
            fn Top([Description("top")] a: int) => int = a;
            fn Use(run: Func<int, int>) => int = run(1);
            fn Main() {
                let typed = ([Description("lambda")] a: int, [Description("another")] b: int) => a + b;
                let _ = typed(1, 2) + Use(([Description("inferred")] a) => a) + Use { ([Description("closure")] a) => a };
                fn Local([Description("local")] a: int) => int = a;
                let made = typeof(A).GetConstructors().SelectMany(c => c.GetParameters()).SelectMany(p => p.GetCustomAttributes(typeof(DescriptionAttribute), false));
                PrintLine(made.Count() + Local(0) + Top(0));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        foreach (var (text, parameter) in new[] { ("primary", "int a"), ("named", "int n"), ("second", "int a"), ("method", "int a"), ("indexer", "int a"), ("required", "int a"), ("top", "int a"), ("local", "int a"), ("lambda", "int a"), ("another", "int b"), ("inferred", "int a"), ("closure", "int a") })
            Assert.Contains($"[global::System.ComponentModel.DescriptionAttribute(\"{text}\")] {parameter}", result.CSharp);
        var run = Runner.Run(result.Files);
        Assert.Empty(run.Errors);
        Assert.Equal("3", run.Output.Trim());
    }

    [Theory]
    [InlineData("PIP0329", "class A([Nope] a: int) { }")]
    [InlineData("PIP0329", "fn Main() { fn Local([Nope] a: int) => int = a; PrintLine(Local(1)); }")]
    [InlineData("PIP0331", "class A([System.Serializable] a: int) { }")]
    [InlineData("PIP0329", "fn Main() { let f = ([Nope] a: int) => a; PrintLine(f(1)); }")]
    [InlineData("PIP0331", "fn Main() { let f = ([System.Serializable] a: int) => a; PrintLine(f(1)); }")]
    [InlineData("PIP0397", "using System; using System.Linq.Expressions; using System.ComponentModel; fn Main() { let f: Expression<Func<int, int>> = ([Description(\"x\")] a: int) => a; PrintLine(f); }")]
    public void A_parameters_attribute_is_checked(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("fn Main() { let type = 1; }")]
    [InlineData("fn Main() { mut class = 1; }")]
    [InlineData("fn test() { }")]
    [InlineData("fn F(self: int) { }")]
    [InlineData("record Event(type: string);")]
    [InlineData("record impl(x: int);")]
    [InlineData("enum E { A(const: int) }")]
    [InlineData("trait T { fn F<where>(); }")]
    [InlineData("fn Main() { let f = (module: int) => module; }")]
    [InlineData("fn F(x: int?) => int = match x { Some(public) => 1, None => 0 };")]
    public void Reserved_words_cant_be_names(string program) => AssertSingleError("PIP0335", program);

    [Fact]
    public void Using_an_obsolete_dotnet_member_is_a_warning()
    {
        var result = Compilation.Compile("fn F() { using let client = System.Net.WebClient(); }");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal(("PIP0333", DiagnosticSeverity.Warning), (warning.Code, warning.Severity));
        Assert.StartsWith("'WebClient' is obsolete: ", warning.Message);
    }

    [Fact]
    public void Using_a_dotnet_member_obsolete_as_an_error_is_an_error_not_an_internal_one()
    {
        AssertSingleError("PIP0334", "fn F() { let v = System.Runtime.CompilerServices.RuntimeOps.CreateRuntimeVariables(); }");
    }

    private const string Contracts = """
        fn Sqrt(x: double) => double requires x >= 0.0 = x;
        fn Between(low: int, high: int) => int requires low <= high, low >= 0 = high - low;
        record Percentage(value: int) requires value >= 0 && value <= 100;
        record P(x: int);
        extend P { fn Scale(k: int) => P requires k != 0 = P(this.x * k); }

        """;

    [Theory]
    [InlineData("PIP0340", "fn F() => double = Sqrt(-1.0);")]
    [InlineData("PIP0340", "fn F() => double = Sqrt(-1);")]
    [InlineData("PIP0340", "fn F() => int = Between(5, 2);")]
    [InlineData("PIP0340", "fn F() => int = Between(-1, 2);")]
    [InlineData("PIP0340", "fn F() => Percentage = Percentage(150);")]
    [InlineData("PIP0340", "fn F() => P = P(1).Scale(0);")]
    [InlineData("PIP0340", "trait T { fn F(n: int) => int requires n > 0; } fn G(t: T) => int = t.F(0);")]
    [InlineData("PIP0340", "trait T { fn F(n: int) => int requires n > 0; } fn G<X: T>(t: X) => int = t.F(0);")]
    [InlineData("PIP0210", "fn F(s: string) => int requires s.Length = 1;")]
    [InlineData("PIP0200", "fn F(n: int) => int requires m > 0 = n;")]
    [InlineData("PIP0335", "fn requires() { }")]
    public void Broken_and_invalid_contracts_are_errors(string code, string program) => AssertSingleError(code, Contracts + program);

    [Theory]
    [InlineData("fn F(n: double) => double = Sqrt(n);")]
    [InlineData("fn F() => int = Between(1, 2) + Between(0, 0);")]
    [InlineData("fn F(n: int) => Percentage = Percentage(n);")]
    [InlineData("fn F(p: Percentage) => Percentage = { ...p, value: 5 };")]
    public void Calls_that_meet_or_cant_be_checked_are_fine(string program) => AssertNoErrors(Contracts + program);

    [Theory]
    [InlineData("PIP0343", "fn F(x: int?) => int { let Some(v) = x else { PrintLine(0); }; v }")]
    [InlineData("PIP0343", "fn F(x: int?) => int { mut Some(v) = x else { return 0; }; v }")]
    [InlineData("PIP0200", "fn F(x: int?) => int { let Some(v) = x else { return v; }; v }")]
    [InlineData("PIP0347", "fn F(x: int?) => int { let Some(v) = x; v }")]
    [InlineData("PIP0347", "enum S { A(n: int), B } fn F(s: S) => int { let A(n) = s; n }")]
    [InlineData("PIP0347", "fn F(xs: int[]) => int { let [a, b] = xs; a + b }")]
    [InlineData("PIP0342", "fn F(n: int) => string = $\"{n,wide}\";")]
    [InlineData("PIP0345", "fn F(a: int = 1, b: int) => int = a;")]
    [InlineData("PIP0345", "record R(x: int); fn F(r: R = R(1)) => int = 0;")]
    [InlineData("PIP0345", "record V(x: int); extend V { operator +(o: V = V(0)) => V = o; }")]
    [InlineData("PIP0346", "fn F(a: int, b: int = 2) => int = a; fn G() => int = F(b: 1);")]
    [InlineData("PIP0346", "fn F(a: int, b: int = 2) => int = a; fn G() => int = F(1, c: 2);")]
    [InlineData("PIP0346", "fn F(a: int, b: int = 2) => int = a; fn G() => int = F(a: 1, 2);")]
    [InlineData("PIP0346", "fn F(a: int, b: int = 2) => int = a; fn G() => int = F(1, a: 2);")]
    [InlineData("PIP0346", "fn G(f: (int) => int) => int = f(x: 1);")]
    [InlineData("PIP0205", "fn F(a: int, b: int = 2) => int = a; fn G() => int = F();")]
    [InlineData("PIP0340", "fn F(n: int = 0) => int requires n > 0 = n; fn G() => int = F();")]
    public void Invalid_let_else_formats_defaults_and_named_arguments_are_errors(string code, string program) => AssertSingleError(code, program);

    [Fact]
    public void A_let_pattern_that_always_matches_needs_no_else()
    {
        AssertNoErrors("record P(x: int, y: int); record L(a: P, b: P); fn F(l: L) => int { let L(P(x1, _), P(x2, _)) = l; let P { y: h } = l.a; x2 - x1 + h }");
        Assert.Empty(Compilation.Compile("record P(x: int, y: int); fn F(p: P) => int { let P(x, y) = p; x + y }").Diagnostics);
    }

    [Fact]
    public void A_let_else_that_always_matches_is_a_warning()
    {
        var result = Compilation.Compile("record P(x: int); fn F(p: P) => int { let P(x) = p else { return 0; }; x }");
        Assert.True(result.Success);
        Assert.Equal(("PIP0344", DiagnosticSeverity.Warning), (Assert.Single(result.Diagnostics).Code, result.Diagnostics[0].Severity));
    }

    private const string Vectors = "record V(x: int); ";

    [Theory]
    [InlineData("PIP0339", "extend int { operator +(other: int) => int = 0; }")]
    [InlineData("PIP0339", "trait T { operator +(other: T) => T; }")]
    [InlineData("PIP0339", Vectors + "extend V { operator +() => V = this; }")]
    [InlineData("PIP0339", Vectors + "extend V { operator *(a: V, b: V) => V = this; }")]
    [InlineData("PIP0339", Vectors + "extend V { static operator +(a: int, b: int) => int = 0; }")]
    [InlineData("PIP0339", Vectors + "extend V { operator +(other: V) { } }")]
    [InlineData("PIP0339", Vectors + "extend V { operator +<U>(other: U) => V = this; }")]
    [InlineData("PIP0201", Vectors + "extend V { operator +(o: V) => V = this; operator +(p: V) => V = p; }")]
    [InlineData("PIP0203", Vectors + "extend V { operator +(o: V) => V = o; } fn F(v: V) => V = v - v;")]
    [InlineData("PIP0203", Vectors + "extend V { operator +(o: V) => V = o; } fn F(v: V) => V = v + 1;")]
    [InlineData("PIP0202", Vectors + "extend V { operator +(o: V) => int = 1; } fn F(v: V) { mut w = v; w += v; }")]
    public void Invalid_operators_are_errors(string code, string program) => AssertSingleError(code, program);

    [Fact]
    public void Operator_overloads_are_chosen_by_operand_types()
    {
        AssertNoErrors(Vectors + """
            extend V {
                operator -() => V = V(-this.x);
                operator -(other: V) => V = V(this.x - other.x);
                operator *(k: int) => V = V(this.x * k);
                static operator *(k: int, v: V) => V = v * k;
            }
            fn F(v: V) => V { mut w = -v - v * 2; w -= 3 * v; w }
            """);
    }

    private const string GenericTraits = "trait Convert<T> { fn convert() => T; } trait Ord<T: Ord<T>> { fn cmp(other: T) => int; } record M(x: int); ";

    [Theory]
    [InlineData("PIP0246", "extend M: Convert<string> { fn convert() => int = 1; }")]
    [InlineData("PIP0245", "extend M: Convert<string> { }")]
    [InlineData("PIP0314", "extend M: Convert<string>, Convert<int> { fn convert() => string = \"\"; }")]
    [InlineData("PIP0242", "fn f<T: Ord<T>>(x: T) => int = 0; fn g() => int = f(M(1));")]
    [InlineData("PIP0242", "record N(x: int); extend M: Ord<N> { fn cmp(other: N) => int = 0; }")]
    [InlineData("PIP0241", "fn f(c: Convert) => int = 0;")]
    [InlineData("PIP0315", "trait A: B { } trait B: A { }")]
    [InlineData("PIP0316", "trait A { fn m() => int; } trait B: A { fn m() => int; }")]
    [InlineData("PIP0246", "trait A { fn m() => int; } trait B: A { fn m() => string = \"\"; }")]
    [InlineData("PIP0250", "trait A { static fn m() => int = 0; } trait B: A { static fn m() => int = 1; }")]
    [InlineData("PIP0321", "trait A { fn m() => int; } trait B: A { fn m() => int = 1; } trait C: A { fn m() => int = 2; } trait D: B, C { }")]
    [InlineData("PIP0321", "trait A { fn m() => int; } trait B: A { fn m() => int = 1; } trait C: A { fn m() => int = 2; } extend M: B, C { }")]
    [InlineData("PIP0246", "trait P { fn pick<A: Convert<int>>(a: A) => A; } extend M: P { fn pick<A>(a: A) => A = a; }")]
    [InlineData("PIP0246", "trait P { fn pick<A>(a: A) => A; } extend M: P { fn pick<A, B>(a: A) => A = a; }")]
    [InlineData("PIP0250", "trait A { fn m() => int; } extend A { static fn n() => int = 1; }")]
    [InlineData("PIP0201", "trait A { fn m() => int; } extend A { fn m() => int = 1; }")]
    [InlineData("PIP0317", "trait A { fn m() => int; } trait B { fn m() => int; } trait C: A, B { }")]
    [InlineData("PIP0245", "trait A { fn m() => int; } trait B: A { fn n() => int; } extend M: B { fn n() => int = 1; }")]
    [InlineData("PIP0314", "trait E<T> { } trait O<T>: E<T> { } extend M: O<int>, E<string> { }")]
    [InlineData("PIP0248", "trait A: M { }")]
    [InlineData("PIP0318", "extend M: System.Collections.Generic.IList<int> { }")]
    [InlineData("PIP0319", "trait Z<T: Z<T>> { static fn zero() => T; } extend M: Z<M> { static fn zero() => M = M(0); } fn f(z: Z<M>) { }")]
    [InlineData("PIP0319", "trait Z<T: Z<T>> { static fn zero() => T; } extend M: Z<M> { static fn zero() => M = M(0); } fn f() { let zs: System.Collections.Generic.List<Z<M>> = []; }")]
    [InlineData("PIP0320", "trait Z<T: Z<T>> { static fn zero() => T; static fn d() => int = 1; } extend M: Z<M> { static fn zero() => M = M(0); } trait N { static fn d() => int = 1; } fn f() => int = N.d();")]
    [InlineData("PIP0246", "trait Z<T: Z<T>> { static fn zero() => T; } extend M: Z<M> { fn zero() => M = M(0); }")]
    [InlineData("PIP0245", "trait Z<T: Z<T>> { static fn zero() => T; } extend M: Z<M> { }")]
    [InlineData("PIP0246", "extend M: System.IComparable<M> { fn CompareTo(other: M) => int = 0; }")]
    [InlineData("PIP0246", "extend M: System.IComparable<M> { private fn CompareTo(other: M?) => int = 0; }")]
    [InlineData("PIP0245", "extend M: System.IDisposable { }")]
    [InlineData("PIP0242", "fn f<T: System.IComparable<T>>(x: T) => int = 0; fn g() => int = f(M(1));")]
    [InlineData("PIP0202", "extend M: Convert<string> { fn convert() => string = \"\"; } fn f(m: M) => int = m.convert();")]
    public void Generic_trait_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, GenericTraits + program);
    }

    [Fact]
    public void Exhaustive_matches_need_no_wildcard()
    {
        AssertNoErrors(Shapes + """
            record Pair(l: bool, r: bool);
            enum Tree { Leaf, Node(left: Tree, right: Tree) }
            fn a(s: S) => int = match s { A => 0, B(0) => 1, B(n) => n };
            fn b(p: Pair) => int = match p { Pair(true, true) => 1, Pair(false, _) => 2, Pair(_, false) => 3 };
            fn c(t: Tree) => int = match t { Leaf => 0, Node(Leaf, _) => 1, Node(Node(_, _), r) => 2 };
            fn d(flag: bool) => int = match flag { true => 1, false => 0 };
            fn e(s: S) => int = match s { S.A | S.B(_) => 1 };
            fn g(b: byte) => int = match b { 0..127 => 1, 128..255 => 2 };
            fn h(c: char, n: sbyte) => int = match (c, n) { (_, -128..<0) => 1, (_, 0) => 2, (_, 1..127) => 3 };
            """);
    }

    [Fact]
    public void Arms_that_return_have_type_Never()
    {
        AssertNoErrors(Shapes + "fn f(s: S) => int { let n = match s { A => return 0, B(x) => x }; n * 2 }");
    }

    private const string Declarations =
        "trait T { fn m() => int; } record R(x: int); enum O<V> { S(v: V), N } record B<X: T>(x: X); ";

    [Theory]
    [InlineData("PIP0201", "extend R { fn x() => int = 1; }")]
    [InlineData("PIP0201", "enum E { A(name: string) } extend E { fn name() => string = \"\"; }")]
    [InlineData("PIP0202", "fn f() { let t: T = R(1); }")]
    [InlineData("PIP0217", "extend R { fn g() => int = 1; } fn f(r: R) { let v = r.g; }")]
    [InlineData("PIP0240", "fn f() { let x = O.N; }")]
    [InlineData("PIP0241", "fn f(r: R<int>) {}")]
    [InlineData("PIP0241", "fn f(o: O) {}")]
    [InlineData("PIP0242", "fn f(b: B<int>) {}")]
    [InlineData("PIP0242", "fn f() { let b = B(1); }")]
    [InlineData("PIP0243", "fn f(r: R) { r.nope(); }")]
    [InlineData("PIP0244", "fn f() => R = this;")]
    [InlineData("PIP0244", "static fn f() {}")]
    [InlineData("PIP0244", "extend R { static fn make() => R = R(1); } fn f(r: R) { r.make(); }")]
    [InlineData("PIP0244", "extend R { fn get() => int = this.x; } fn f() { R.get(); }")]
    [InlineData("PIP0245", "extend R: T { }")]
    [InlineData("PIP0246", "extend R: T { fn m() => string = \"\"; }")]
    [InlineData("PIP0247", "extend int: System.IDisposable { fn Dispose() { } }")]
    [InlineData("PIP0245", "extend int: T { }")]
    [InlineData("PIP0247", "extend T: T { }")]
    [InlineData("PIP0247", "extend O<int> { }")]
    [InlineData("PIP0248", "fn f<X: R>(x: X) {}")]
    [InlineData("PIP0251", "fn f();")]
    [InlineData("PIP0251", "extend R { fn g(); }")]
    [InlineData("PIP0252", "extend string { fn Length() => int = 0; }")]
    public void Generics_and_trait_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, Declarations + program);
    }

    [Fact]
    public void Type_arguments_are_inferred_from_arguments_and_expected_types()
    {
        AssertNoErrors(Declarations + """
            record Pair<A, C>(a: A, c: C);
            fn id<Q>(q: Q) => Q = q;
            fn none<Q>() => O<Q> = O.N;
            extend O {
                fn either<U>(whenSome: U, whenNone: U) => U = match this { S(_) => whenSome, N => whenNone };
                static fn empty() => O<V> = O.N;
            }
            extend R: T { fn m() => int = this.x; }
            fn useBound<Y: T>(b: B<Y>) => int = b.x.m();
            fn Main() {
                let p: Pair<O<int>, long> = Pair(O.N, 1);
                let d: double = id(1);
                let n: O<string> = none();
                let e: O<bool> = O.empty();
                let s = O.S(R(1)).either("yes", "no");
                let t: T = if d > 0.0 { R(1) } else { R(2) };
                PrintLine(useBound(B(R(3))) + t.m());
            }
            """);
    }

    [Fact]
    public void Exhaustiveness_substitutes_type_arguments()
    {
        var program = Declarations + "fn f(o: O<bool>) => int = match o { S(true) => 1, N => 0 };";
        var diagnostic = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Contains("'O.S(false)' is not covered", diagnostic.Message);
    }

    private const string Users = "record U(name: string, nick: string?); ";

    [Theory]
    [InlineData("PIP0202", "fn f(r: Result<int, string>) => Result<int, int> = Ok(r?);")]
    [InlineData("PIP0212", "fn f(u: U?) => string = u.name;")]
    [InlineData("PIP0230", "fn f(x: int?) => int = match x { Some(v) => v };")]
    [InlineData("PIP0234", "fn f(x: int) => int = match x { null => 0, _ => 1 };")]
    [InlineData("PIP0260", "fn f() { let x = null; }")]
    [InlineData("PIP0260", "fn f() { let s: string = null; }")]
    [InlineData("PIP0261", "fn f(n: int) => int = n ?? 0;")]
    [InlineData("PIP0261", "fn f(u: U) => string? = u?.name;")]
    [InlineData("PIP0262", "fn f(x: int?) => bool { let b = x is Some(v); b }")]
    [InlineData("PIP0262", "fn f(x: int?) { if !(x is Some(v)) { } }")]
    [InlineData("PIP0262", "fn f(x: int?) { if x is Some(v) || true { } }")]
    [InlineData("PIP0263", "fn f(x: int?) => int = x?;")]
    [InlineData("PIP0263", "fn f(x: int) => int? = x?;")]
    [InlineData("PIP0263", "fn f(r: Result<int, string>) => int? = r?;")]
    [InlineData("PIP0264", "enum Option { A }")]
    [InlineData("PIP0264", "record Result(x: int);")]
    public void Null_safety_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, Users + program);
    }

    [Fact]
    public void Missing_none_is_reported_by_name()
    {
        var diagnostic = Assert.Single(Compilation.Compile("fn f(x: int?) => int = match x { Some(v) => v };").Diagnostics);
        Assert.Contains("'Option.None' is not covered", diagnostic.Message);
    }

    [Fact]
    public void Optional_values_work_without_ceremony()
    {
        AssertNoErrors(Users + """
            extend U { fn label() => string = this.name; }
            fn a(x: int?) => int = x ?? 0;
            fn b(u: U?) => string? = u?.nick;
            fn c(u: U?) => string? = u?.label();
            fn e() => int? = 5;
            fn g(r: Result<int, string>) => Result<int, string> = Ok(r? + 1);
            fn k(x: int?) => bool = x == null || x == 3;
            fn m<T>(v: T?) => bool = v is Some(_);
            fn n() => bool = m(5);
            fn p(x: int?) => string { if x is Some(v) && v > 1 { $"{v}" } else { "none" } }
            fn q(x: int?) => int = match x { Some(v) if v is 1 | 2 => v, _ => 0 };
            fn r(flag: bool) => long? = if flag { 1 } else { null };
            fn s() => Result<int, string> = if true { Ok(1) } else { Err("no") };
            fn t(x: int?) => int { mut total = 0; mut y = x; while y is Some(v) && v > 0 { total += v; y = v - 1; } total }
            """);
    }

    private static ImmutableArray<Diagnostic> CompileFiles(params string[] files) =>
        Compilation.Compile(files.Select((text, i) => new SourceText(text, $"file{i}.piper"))).Diagnostics;

    private static void AssertSingleErrorInFiles(string code, params string[] files)
    {
        var diagnostics = CompileFiles(files);
        Assert.True(
            diagnostics.Length == 1 && diagnostics[0].Code == code,
            $"Expected exactly one {code} but got:\n{string.Join("\n", diagnostics.Select(d => d.Format()))}");
    }

    [Theory]
    [InlineData("PIP0106", "fn f() {} namespace X;")]
    [InlineData("PIP0106", "fn f() {} using System;")]
    [InlineData("PIP0240", "using System.Collections.Generic; fn f() { let xs = List(); }")]
    [InlineData("PIP0252", "using System.Text; extend StringBuilder { fn Append() {} }")]
    [InlineData("PIP0270", "private record P(x: int); fn f(p: P) {}")]
    [InlineData("PIP0270", "private trait T { fn m(); } record R(x: int); extend R: T { fn m() {} }")]
    [InlineData("PIP0272", "using Nope.Missing;")]
    [InlineData("PIP0272", "fn f() { let x = System.Nope.Thing(); }")]
    [InlineData("PIP0274", "using System; fn f() => double = Math.Sqrt(\"x\");")]
    [InlineData("PIP0277", "using System; fn f(x: System) {}")]
    [InlineData("PIP0278", "using System; fn f() { let m = Math(); }")]
    [InlineData("PIP0212", "using System; fn f() => int = \"abc\".Lenght;")]
    [InlineData("PIP0243", "using System.Text; fn f() { let b = StringBuilder(); b.Apend(\"x\"); }")]
    public void Module_and_interop_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, program);
    }

    /// <summary>What's public is a library's API, so it can mention only public types; what isn't stays out of it.</summary>
    [Theory]
    [InlineData("PIP0363", "record P(x: int); public fn F(p: P) {}", "'F' is public, so it can't mention 'P'")]
    [InlineData("PIP0363", "record P(x: int); public fn F() => List<P> = [];", "can't mention 'P'")]
    [InlineData("PIP0363", "record P(x: int); public record Q(p: P);", "'Q' is public")]
    [InlineData("PIP0363", "record P(x: int); public enum E { A(p: P) }", "'E' is public")]
    [InlineData("PIP0363", "trait T { fn M(); } public trait U: T { }", "'U' is public")]
    [InlineData("PIP0363", "class B { } public class C: B { }", "'C' is public")]
    [InlineData("PIP0363", "record P(x: int); public class C { public let p = P(1); }", "'C' is public")]
    [InlineData("PIP0363", "record P(x: int); public class C { fn Make() => P = P(1); }", "'Make' is public")]
    [InlineData("PIP0363", "record P(x: int); public record Q(x: int); extend Q { fn Make() => P = P(1); }", "'Make' is public")]
    [InlineData("PIP0362", "public private fn F() {}", "can't be both public and private")]
    [InlineData("PIP0247", "public record P(x: int); public extend P { fn M() {} }", "make 'P' public instead")]
    public void Public_declarations_mention_only_public_types(string code, string program, string message)
    {
        var diagnostics = Compilation.Compile("using System.Collections.Generic;\n" + program).Diagnostics;
        var error = Assert.Single(diagnostics);
        Assert.Equal(code, error.Code);
        Assert.Contains(message, error.Message);
    }

    [Theory]
    [InlineData("record P(x: int); public fn F() => int = 1; fn G(p: P) {}")]
    [InlineData("record P(x: int); public class C { private fn Make() => P = P(1); let p = P(1); }")]
    [InlineData("public record P(x: int); public fn F(p: P) => List<P> = [p];")]
    [InlineData("record P(x: int); public extend int { fn Twice() => int = this * 2; private fn Make() => P = P(this); }")]
    [InlineData("public trait T { fn M(); } public record R(x: int); extend R: T { fn M() {} }")]
    public void What_isnt_exported_can_mention_anything(string program) =>
        Assert.Empty(Compilation.Compile("using System.Collections.Generic;\n" + program).Diagnostics);

    [Fact]
    public void Private_declarations_are_invisible_to_other_files()
    {
        AssertSingleErrorInFiles("PIP0271", "namespace N; private fn helper() => int = 1;", "using N; fn f() => int = helper();");
        AssertSingleErrorInFiles("PIP0271", "namespace N; private record R(x: int);", "using N; fn f(r: R) {}");
        AssertSingleErrorInFiles("PIP0271",
            "namespace N; record R(x: int); extend R { private fn secret() => int = 1; }",
            "using N; fn f(r: R) => int = r.secret();");
    }

    [Fact]
    public void Names_imported_from_two_namespaces_are_ambiguous()
    {
        AssertSingleErrorInFiles("PIP0273", "namespace A; record R(x: int);", "namespace B; record R(x: int);", "using A; using B; fn f(r: R) {}");
    }

    [Fact]
    public void A_program_has_one_main()
    {
        AssertSingleErrorInFiles("PIP0276", "fn Main() {}", "namespace Other; fn Main() {}");
    }

    [Fact]
    public void Namespaces_span_files_and_can_be_qualified()
    {
        var diagnostics = CompileFiles(
            "namespace Geo.Shapes; record Point(x: int, y: int); private fn secret() => int = 1; fn origin() => Point = Point(secret(), 0);",
            "namespace Geo.Shapes; fn far() => Point = Point(100, 100);",
            "namespace App; using Geo.Shapes; fn Main() { let a: Geo.Shapes.Point = origin(); let b = Geo.Shapes.far(); PrintLine(a == b); }");
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void Interop_members_resolve()
    {
        AssertNoErrors("""
            using System;
            using System.Text;
            using System.Collections.Generic;
            extend StringBuilder { fn line(s: string) { this.AppendLine(s); } }
            fn a(s: string?) => bool = string.IsNullOrEmpty(s);
            fn b() => double = Math.Max(1, 2.5) + Math.Sqrt(2);
            fn c() => int = "abc".IndexOf('b') + "x".Length;
            fn d() => string = TimeSpan.FromSeconds(90).ToString();
            fn e() { let sb = StringBuilder(); sb.line("hi"); let xs: List<int> = List(); xs.Add(1); PrintLine(xs.Count); }
            fn g() => string? = Environment.GetEnvironmentVariable("HOME");
            fn h() => long = Math.Abs(-3L) + int.MaxValue;
            """);
    }

    [Fact]
    public void Errors_do_not_cascade()
    {
        AssertSingleError("PIP0200", "fn Main() { let a = missing + 1; let b = a * 2; PrintLine(b); }");
    }

    [Fact]
    public void Declarations_can_appear_in_any_order()
    {
        AssertNoErrors("""
            fn Main() { PrintLine(isEven(10)); let l = Line(Point(0, 0), Point(1, 1)); }
            fn isEven(n: int) => bool = if n == 0 { true } else { isOdd(n - 1) };
            fn isOdd(n: int) => bool = if n == 0 { false } else { isEven(n - 1) };
            record Line(start: Point, end: Point);
            record Point(x: int, y: int);
            """);
    }

    [Fact]
    public void Shadowing_in_nested_scopes_is_allowed()
    {
        AssertNoErrors("fn f(x: int) { let x = x + 1; { let x = \"s\"; } }");
    }

    [Fact]
    public void Numeric_widening_is_implicit()
    {
        AssertNoErrors("""
            fn f(a: double) => double = a;
            fn Main() { let l: long = 1; let d: double = l; mut x = 1L; x += 1; PrintLine(f(2) + d); let m = if true { 1 } else { 2.5 }; }
            """);
    }

    [Fact]
    public void Diverging_branches_take_the_type_of_the_other_branch()
    {
        AssertNoErrors("""
            fn f(a: int) => int {
                let b = if a > 0 { a } else { return 0; };
                if b > 10 { return 10; } else { return b; }
            }
            """);
    }

    [Theory]
    // Parallel.ForEach has many overloads, but only one takes a one-parameter lambda with a List.
    [InlineData("fn Main() { System.Threading.Tasks.Parallel.ForEach([1, 2], n => {\n    let s: string = n;\n}); }")]
    [InlineData("fn Main() { let xs = [1, 2]; xs.ForEach(n => {\n    let s: string = n;\n}); }")]
    [InlineData("fn Main() { System.Threading.Tasks.Task.Run(() => {\n    let s: string = 1;\n}); }")]
    public void An_error_in_a_lambda_passed_to_dotnet_is_reported_where_it_is(string program)
    {
        var error = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0202", error.Code);
        Assert.Equal(program.IndexOf("let s", StringComparison.Ordinal) + "let s: string = ".Length, error.Span.Start);
    }

    [Fact]
    public void A_lambda_fitting_no_overload_is_still_reported_as_no_overload()
    {
        AssertSingleError("PIP0274", "fn Main() { let xs = [1, 2]; xs.ForEach((a, b) => { }); }");
    }

    [Theory]
    [InlineData("PIP0348", "fn Main() { private fn f() { } }")]
    [InlineData("PIP0244", "fn Main() { static fn f() { } }")]
    [InlineData("PIP0201", "fn Main() { fn f() { } fn f() { } }")]
    [InlineData("PIP0200", "fn Main() { if true { fn f() { } } f(); }")]
    [InlineData("PIP0209", "fn Main() { fn f() => int { } }")]
    public void Local_function_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0349", "sealed class A { } class B: A { } fn Main() { }")]
    [InlineData("PIP0349", "class A: int { } fn Main() { }")]
    [InlineData("PIP0349", "class A: System.IComparable<int>, System.Exception { fn CompareTo(other: int) => int = 0; } fn Main() { }")]
    [InlineData("PIP0349", "class A: B { } class B: A { } fn Main() { }")]
    [InlineData("PIP0350", "abstract class A { } fn Main() { let a = A(); }")]
    [InlineData("PIP0351", "class A { mut x = 1; } fn Main() { PrintLine(A().x); }")]
    [InlineData("PIP0351", "class A { private fn F() { } } fn Main() { A().F(); }")]
    [InlineData("PIP0352", "class A { fn F() { } } class B: A { override fn F() { } } fn Main() { }")]
    [InlineData("PIP0352", "class A { virtual fn F() { } } class B: A { override fn F(x: int) { } } fn Main() { }")]
    [InlineData("PIP0352", "class A { virtual fn F() { } } class B: A { fn F() { } } fn Main() { }")]
    [InlineData("PIP0352", "class A { override fn F() { } } fn Main() { }")]
    [InlineData("PIP0352", "class A { abstract fn F(); } fn Main() { }")]
    [InlineData("PIP0352", "class A { fn F(); } fn Main() { }")]
    [InlineData("PIP0352", "abstract class A { abstract fn F() { } } fn Main() { }")]
    [InlineData("PIP0352", "class A { static virtual fn F() { } } fn Main() { }")]
    [InlineData("PIP0352", "class A: System.Collections.ObjectModel.Collection<string> { override fn InsertItem(index: int, item: int) { } } fn Main() { }")]
    [InlineData("PIP0353", "abstract class A { abstract fn F(); } class B: A { } fn Main() { }")]
    [InlineData("PIP0354", "class A { mut x = 1; static fn F() => int = x; } fn Main() { }")]
    [InlineData("PIP0354", "class A { let x = 1; let y = x; } fn Main() { }")]
    [InlineData("PIP0354", "class A { fn F() { } static fn G() { F(); } } fn Main() { }")]
    [InlineData("PIP0207", "class A { let x = 1; fn F() { x = 2; } } fn Main() { }")]
    [InlineData("PIP0201", "class A { let x = 1; fn x() { } } fn Main() { }")]
    [InlineData("PIP0205", "class A(x: int) { } fn Main() { let a = A(); }")]
    [InlineData("PIP0212", "class A: System.Collections.ObjectModel.Collection<int> { } fn Main() { PrintLine(A().Items); }")]
    [InlineData("PIP0200", "class A: System.Exception { static fn F() => string = Message; } fn Main() { }")]
    public void Class_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0354", "class A { static let x = y; static let y = 1; } fn Main() { }")]
    [InlineData("PIP0354", "class A { static let x = x; } fn Main() { }")]
    [InlineData("PIP0354", "class A(p: int) { static let x = p; } fn Main() { }")]
    [InlineData("PIP0354", "class A { let y = 1; static let x = y; } fn Main() { }")]
    [InlineData("PIP0354", "class A { public static let x = 1; } fn Main() { PrintLine(A().x); }")]
    [InlineData("PIP0354", "class A { public static mut x = 1; } fn Main() { A().x = 2; }")]
    [InlineData("PIP0354", "class A<T> { public static let x = 1; } fn Main() { PrintLine(A.x); }")]
    [InlineData("PIP0351", "class A { static let x = 1; } fn Main() { PrintLine(A.x); }")]
    [InlineData("PIP0351", "class A { static mut x = 1; } fn Main() { A.x = 2; }")]
    [InlineData("PIP0351", "class A { static let x = 1; } class B: A { fn F() => int = A.x; } fn Main() { }")]
    [InlineData("PIP0207", "class A { public static let x = 1; } fn Main() { A.x = 2; }")]
    [InlineData("PIP0207", "class A { static let x = 1; static fn F() { x = 2; } } fn Main() { }")]
    [InlineData("PIP0201", "class A { static let x = 1; let x = 2; } fn Main() { }")]
    [InlineData("PIP0201", "class A { static let x = 1; static fn x() { } } fn Main() { }")]
    [InlineData("PIP0206", "class A { public static let x = 1; } fn Main() { A.x(); }")]
    public void Static_field_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0340", "class A(x: int) requires x > 0 { } fn Main() { let a = A(-1); }")]
    [InlineData("PIP0340", "class A(x: int, y: int) requires x < y { } fn Main() { let a = A(y: 1, x: 2); }")]
    [InlineData("PIP0354", "class A(x: int) requires y > 0 { let y = 1; } fn Main() { }")]
    [InlineData("PIP0354", "class A(x: int) requires F() { fn F() => bool = true; } fn Main() { }")]
    [InlineData("PIP0200", "class A(x: int) requires z > 0 { } fn Main() { }")]
    public void Class_invariant_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0356", "class A { prop X: int { get; private set; } = 0; } fn Main() { A().X = 1; }")]
    [InlineData("PIP0356", "class A { prop X: int { get; private set; } = 0; } class B: A { fn F() { X = 1; } } fn Main() { }")]
    [InlineData("PIP0356", "class A { static prop X: int { get; private set; } = 0; } fn Main() { A.X += 1; }")]
    [InlineData("PIP0207", "class A { prop X => int = 1; } fn Main() { A().X = 2; }")]
    [InlineData("PIP0207", "class A { prop X => int = 1; fn F() { X = 2; } } fn Main() { }")]
    [InlineData("PIP0351", "class A { private prop X => int = 1; } fn Main() { PrintLine(A().X); }")]
    [InlineData("PIP0354", "class A { prop X => int = 1; let y = X; } fn Main() { }")]
    [InlineData("PIP0354", "class A { prop X => int = 1; static fn F() => int = X; } fn Main() { }")]
    [InlineData("PIP0355", "class A { mut x = 0; prop X => int { set { x = value; } } } fn Main() { }")]
    [InlineData("PIP0355", "class A { prop X => int { get = 1; get = 2; } } fn Main() { }")]
    [InlineData("PIP0355", "class A { mut x = 0; prop X => int { private get = x; set { x = value; } } } fn Main() { }")]
    [InlineData("PIP0355", "class A { mut x = 0; private prop X => int { get = x; private set { x = value; } } } fn Main() { }")]
    [InlineData("PIP0355", "class A { prop X: int { get; } } fn Main() { }")]
    [InlineData("PIP0355", "class A { prop X => int { get = 1; } = 2; } fn Main() { }")]
    [InlineData("PIP0355", "class A { prop X => int { get = 1; set; } } fn Main() { }")]
    [InlineData("PIP0355", "class A { prop X { get = 1; } } fn Main() { }")]
    [InlineData("PIP0355", "class A { virtual prop X: int { get; } = 1; } fn Main() { }")]
    [InlineData("PIP0355", "abstract class A { abstract prop X => int { get; } = 1; } fn Main() { }")]
    [InlineData("PIP0352", "class A { override prop X => int = 1; } fn Main() { }")]
    [InlineData("PIP0352", "class A { virtual prop X => int = 1; } class B: A { override prop X => string = \"\"; } fn Main() { }")]
    [InlineData("PIP0352", "class A { virtual prop X => int = 1; } class B: A { prop X => int = 2; } fn Main() { }")]
    [InlineData("PIP0352", "class A { virtual prop X => int = 1; } class B: A { mut x = 0; override prop X => int { get = x; set { x = value; } } } fn Main() { }")]
    [InlineData("PIP0352", "class A { abstract prop X => int { get; } } fn Main() { }")]
    [InlineData("PIP0352", "abstract class A { abstract prop X => int { get = 1; } } fn Main() { }")]
    [InlineData("PIP0352", "class A { static mut x = 0; static virtual prop X => int { get = x; set { x = value; } } } fn Main() { }")]
    [InlineData("PIP0352", "class E: System.Exception { override prop Message => int = 1; } fn Main() { }")]
    [InlineData("PIP0353", "abstract class A { abstract prop X => int { get; set; } } class B: A { } fn Main() { }")]
    [InlineData("PIP0109", "class A { public prop X => int = 1; } fn Main() { }")]
    [InlineData("PIP0201", "class A { mut x = 0; prop x => int = 1; } fn Main() { }")]
    [InlineData("PIP0243", "class A { prop X => int = 1; } fn Main() { A().get_X(); }")]
    public void Property_errors(string code, string program) => AssertSingleError(code, program);

    /// <summary>
    /// What computes its value is written as a function is (`prop X => int = …`), what stores one as a field is
    /// (`prop X: int { get; set; } = …`). C#'s spellings are read, and reported with Piper's.
    /// </summary>
    [Theory]
    [InlineData("PIP0109", "class A { prop X: int => 1; } fn Main() { }", "'prop X => int = …;'")]
    [InlineData("PIP0109", "class A { mut x = 0; prop X => int { get => x; set { x = value; } } } fn Main() { }", "'get = …;'")]
    [InlineData("PIP0355", "class A { mut x = 0; prop X: int { get = x; set { x = value; } } } fn Main() { }", "'prop X => int = …'")]
    [InlineData("PIP0355", "abstract class A { abstract prop X: int { get; } } fn Main() { }", "'prop X => int { get; … }'")]
    [InlineData("PIP0355", "class A { prop X => int; } fn Main() { }", "'prop X: int { get; set; } = …;'")]
    [InlineData("PIP0109", "trait T { prop X: int { get; } } fn Main() { }", "'prop X => Type;'")]
    public void Properties_are_written_as_functions_or_fields(string code, string program, string suggestion)
    {
        var error = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal(code, error.Code);
        Assert.Contains(suggestion, error.Message);
    }

    /// <summary>An initializer sets each member as an assignment would, except that it can set `init` properties.</summary>
    [Theory]
    [InlineData("class A { prop X: int { get; init; } = 0; } fn Main() { let a = A() { X: 1 }; }")]
    [InlineData("class A { prop X: int { get; set; } = 0; public mut y = 0; } fn Main() { let a = A() { X: 1, y: 2 }; PrintLine(a.X + a.y); }")]
    [InlineData("class A(n: int) { prop X: int { get; init; } = n; } fn Main() { let a = A(n: 1) { X: 2 }; }")]
    [InlineData("using System; fn Main() { let u = UriBuilder() { Host: \"x\" }; }")]
    [InlineData("class A { prop X: int { get; private set; } = 0; static fn Make() => A = A() { X: 1 }; } fn Main() { }")]
    public void Object_initializers_set_members(string program) =>
        Assert.Empty(Compilation.Compile(program).Diagnostics);

    [Theory]
    [InlineData("PIP0359", "class A { prop X: int { get; init; } = 0; } fn Main() { let a = A(); a.X = 1; }")]
    [InlineData("PIP0356", "class A { prop X: int { get; private set; } = 0; } fn Main() { let a = A() { X: 1 }; }")]
    [InlineData("PIP0207", "class A { prop X => int = 0; } fn Main() { let a = A() { X: 1 }; }")]
    [InlineData("PIP0207", "class A { public let x = 0; } fn Main() { let a = A() { x: 1 }; }")]
    [InlineData("PIP0351", "class A { mut x = 0; } fn Main() { let a = A() { x: 1 }; }")]
    [InlineData("PIP0202", "class A { prop X: int { get; set; } = 0; } fn Main() { let a = A() { X: \"no\" }; }")]
    [InlineData("PIP0212", "class A { } fn Main() { let a = A() { Y: 1 }; }")]
    [InlineData("PIP0308", "class A { prop X: int { get; set; } = 0; } fn Main() { let a = A() { X: 1, X: 2 }; }")]
    [InlineData("PIP0360", "class A { prop X: int { get; set; } = 0; } fn Main() { let a = A { X: 1 }; }")]
    [InlineData("PIP0361", "class A { prop X: int { get; set; } = 0; } fn Make() => A = A(); fn Main() { let a = Make() { X: 1 }; }")]
    [InlineData("PIP0361", "record P(x: int); fn Main() { let p = P(1) { x: 2 }; }")]
    [InlineData("PIP0285", "using System; fn Main() { let u = Uri(\"http://x\") { Host: \"y\" }; }")]
    public void Object_initializers_report_what_assignments_would(string code, string program)
    {
        var error = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal(code, error.Code);
    }

    /// <summary>`Font: { … }` and `Items: { … }` change the object a member holds, which must be one, and can't be made with a block.</summary>
    [Theory]
    [InlineData("class F { prop S: int { get; set; } = 0; } class A { prop Font: F { get; } = F(); } fn Main() { let a = A() { Font: { S: 1 } }; }")]
    [InlineData("class A { prop Items: List<int> { get; } = []; } fn Main() { let a = A() { Items: {} }; }")]
    [InlineData("class A { prop Items: List<int> { get; } = []; } fn Main() { let a = A() { Items: { 1, ({ 2 }) } }; }")]
    [InlineData("using System.Collections.ObjectModel; class A { prop D: Dictionary<string, int> { get; } = Dictionary<string, int>(); prop C: Collection<string> { get; } = Collection<string>(); } fn Main() { let a = A() { D: { { \"k\", 1 } }, C: { \"x\" } }; }")]
    [InlineData("class A { prop Items: List<int> { get; set; } = []; } fn Main() { let a = A() { Items: [1, 2] }; }")]
    public void Nested_initializers_change_members_in_place(string program) =>
        Assert.Empty(Compilation.Compile("using System.Collections.Generic; " + program).Diagnostics);

    [Theory]
    [InlineData("PIP0359", "class F { prop S: int { get; init; } = 0; } class A { prop Font: F { get; } = F(); } fn Main() { let a = A() { Font: { S: 1 } }; }")]
    [InlineData("PIP0365", "class F { prop S: int { get; set; } = 0; } class A { prop Font: F? { get; } = None; } fn Main() { let a = A() { Font: { S: 1 } }; }")]
    [InlineData("PIP0366", "class A { prop P: (int, int) { get; set; } = (0, 0); } fn Main() { let a = A() { P: { Item1: 1 } }; }")]
    [InlineData("PIP0367", "class F { } class A { prop Font: F { get; } = F(); } fn Main() { let a = A() { Font: { 1 } }; }")]
    [InlineData("PIP0243", "class A { prop Name: string { get; } = \"\"; } fn Main() { let a = A() { Name: { \"x\" } }; }")]
    [InlineData("PIP0217", "class A { fn Items() => List<int> = []; } fn Main() { let a = A() { Items: { 1 } }; }")]
    [InlineData("PIP0274", "class A { prop Items: List<int> { get; } = []; } fn Main() { let a = A() { Items: { \"x\" } }; }")]
    [InlineData("PIP0207", "class A { prop Items: List<int> { get; } = []; } fn Main() { let a = A() { Items: [1, 2] }; }")]
    [InlineData("PIP0212", "class F { } class A { prop Font: F { get; } = F(); } fn Main() { let a = A() { Font: { Size: 1 } }; }")]
    [InlineData("PIP0308", "class F { prop S: int { get; set; } = 0; } class A { prop Font: F { get; } = F(); } fn Main() { let a = A() { Font: { S: 1, S: 2 } }; }")]
    public void Nested_initializer_errors(string code, string program)
    {
        var error = Assert.Single(Compilation.Compile("using System.Collections.Generic; " + program).Diagnostics);
        Assert.Equal(code, error.Code);
    }

    private const string NamedTrait = "trait Named { prop Name => string { get; set; } } ";
    private const string ZeroedTrait = "trait Zeroed<T: Zeroed<T>> { static prop Zero => T; } ";

    /// <summary>A trait's settable property is implemented by a class's public, settable property, and its static ones as its static methods are.</summary>
    [Theory]
    [InlineData(NamedTrait + "class A: Named { prop Name: string { get; set; } = \"\"; } fn Main() { let n: Named = A(); n.Name = \"x\"; }")]
    [InlineData(NamedTrait + "class A: Named { public mut Name = \"\"; } fn Main() { let a = A(); a.Name = \"x\"; }")]
    [InlineData(NamedTrait + "class A: Named { mut stored = \"\"; prop Name => string { get = stored; set { stored = value; } } } fn Main() { }")]
    [InlineData(NamedTrait + "fn F<T: Named>(t: T) { t.Name += \"!\"; } fn Main() { }")]
    [InlineData(ZeroedTrait + "class A: Zeroed<A> { static prop Zero => A = A(); } fn Z<T: Zeroed<T>>() => T = T.Zero; fn Main() { let a = Z<A>(); }")]
    public void Trait_property_kinds_are_implemented_and_used(string program) =>
        Assert.Empty(Compilation.Compile(program).Diagnostics);

    [Theory]
    [InlineData("PIP0371", NamedTrait + "record R(n: int); extend R: Named { prop Name => string = \"r\"; } fn Main() { }")]
    [InlineData("PIP0371", NamedTrait + "extend int: Named { prop Name => string = \"i\"; } fn Main() { }")]
    [InlineData("PIP0245", NamedTrait + "class A: Named { } fn Main() { }")]
    [InlineData("PIP0246", NamedTrait + "class A: Named { prop Name: string { get; private set; } = \"\"; } fn Main() { }")]
    [InlineData("PIP0246", NamedTrait + "class A: Named { public let Name = \"\"; } fn Main() { }")]
    [InlineData("PIP0246", NamedTrait + "class A: Named { prop Name: int { get; set; } = 0; } fn Main() { }")]
    [InlineData("PIP0109", "trait Named { prop Name => string { get = \"\"; set { } } } fn Main() { }")]
    [InlineData("PIP0109", "trait Named { static prop Name => string { get; set; } } fn Main() { }")]
    [InlineData("PIP0109", "extend int { prop Name => string { get; set; } } fn Main() { }")]
    [InlineData("PIP0372", NamedTrait + "class A: Named { public mut Name = \"\"; } fn Get() => Named = A(); fn Main() { Get().Name += \"!\"; }")]
    [InlineData("PIP0285", "trait Sized { prop Size => int; } fn F(s: Sized) { s.Size = 1; } fn Main() { }")]
    [InlineData("PIP0245", ZeroedTrait + "class A: Zeroed<A> { } fn Main() { }")]
    [InlineData("PIP0319", ZeroedTrait + "class A: Zeroed<A> { static prop Zero => A = A(); } fn Main() { let z: Zeroed<A> = A(); }")]
    public void Trait_property_kind_errors(string code, string program)
    {
        var error = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void A_dotnet_init_property_is_set_only_in_an_initializer()
    {
        const string program = """
            using System.Diagnostics.Metrics;
            fn Main() {
                let advice = InstrumentAdvice<double>() { HistogramBucketBoundaries: [1.0, 5.0] };
                advice.HistogramBucketBoundaries = [2.0];
            }
            """;
        var error = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0359", error.Code);
        Assert.Contains("{ HistogramBucketBoundaries: … }", error.Message);
        Assert.DoesNotContain("constructor", error.Message);
    }

    [Theory]
    [InlineData("PIP0356", "class A { mut x = 0; prop this[i: int] => int { get = x; private set { x = value; } } } fn Main() { A()[0] = 1; }")]
    [InlineData("PIP0285", "class A { prop this[i: int] => int = i; } fn Main() { A()[0] = 1; }")]
    [InlineData("PIP0351", "class A { private prop this[i: int] => int = i; } fn Main() { PrintLine(A()[0]); }")]
    [InlineData("PIP0274", "class A { prop this[i: int] => int = i; } fn Main() { PrintLine(A()[1, 2]); }")]
    [InlineData("PIP0202", "class A { prop this[i: int] => int = i; } fn Main() { PrintLine(A()[\"x\"]); }")]
    [InlineData("PIP0275", "class A { prop this[i: long] => int = 1; prop this[d: double] => int = 2; } fn Main() { PrintLine(A()[1]); }")]
    [InlineData("PIP0355", "class A { static prop this[i: int] => int = i; } fn Main() { }")]
    [InlineData("PIP0355", "class A { prop this[value: int] => int = value; } fn Main() { }")]
    [InlineData("PIP0355", "class A { prop this[i: int] => int { get; set; } } fn Main() { }")]
    [InlineData("PIP0355", "class A { prop this[i: int] => i; } fn Main() { }")]
    [InlineData("PIP0355", "class A { prop this[i: int] => int = i; prop this[j: int] => string = \"\"; } fn Main() { }")]
    [InlineData("PIP0352", "abstract class A { abstract prop this[i: int] => int { get; } } class B: A { prop this[i: int] => int = i; } fn Main() { }")]
    [InlineData("PIP0353", "abstract class A { abstract prop this[i: int] => int { get; } } class B: A { } fn Main() { }")]
    public void Indexer_errors(string code, string program) => AssertSingleError(code, program);

    private const string ProtectedBase = "class A { protected mut x = 1; protected fn F() => int = 1; protected prop P => int = 2; protected static fn S() => int = 3; prop Q: int { get; protected set; } = 0; protected prop this[i: int] => int = i; }\n";

    [Theory]
    [InlineData("PIP0357", "fn Main() { PrintLine(A().F()); }")]
    [InlineData("PIP0357", "fn Main() { PrintLine(A().P); }")]
    [InlineData("PIP0357", "fn Main() { PrintLine(A().x); }")]
    [InlineData("PIP0357", "fn Main() { PrintLine(A.S()); }")]
    [InlineData("PIP0357", "fn Main() { PrintLine(A()[0]); }")]
    [InlineData("PIP0357", "class B: A { fn G(other: A) => int = other.F(); } fn Main() { }")]
    [InlineData("PIP0357", "class B: A { fn G(other: A) => int = other.x; } fn Main() { }")]
    [InlineData("PIP0357", "class C { fn G(a: A) => int = a.P; } fn Main() { }")]
    [InlineData("PIP0356", "fn Main() { A().Q = 1; }")]
    [InlineData("PIP0356", "class C { fn G(a: A) { a.Q = 1; } } fn Main() { }")]
    [InlineData("PIP0352", "class B { private virtual fn F() { } } fn Main() { }")]
    [InlineData("PIP0352", "class B { virtual fn F() { } } class C: B { protected override fn F() { } } fn Main() { }")]
    [InlineData("PIP0355", "class B { prop P => int { protected get = 1; } } fn Main() { }")]
    [InlineData("PIP0355", "class B { mut v = 0; protected prop P => int { get = v; protected set { v = value; } } } fn Main() { }")]
    public void Protected_errors(string code, string program) => AssertSingleError(code, ProtectedBase + program);

    [Theory]
    [InlineData("PIP0331", "class A { [System.Serializable] let x = 1; } fn Main() { }")]
    [InlineData("PIP0331", "class A { [System.NonSerialized] prop P => int = 1; } fn Main() { }")]
    [InlineData("PIP0331", "class A { [System.NonSerialized] prop this[i: int] => int = i; } fn Main() { }")]
    [InlineData("PIP0331", "[System.NonSerialized] class A { } fn Main() { }")]
    [InlineData("PIP0332", "class A { [System.Obsolete, System.Obsolete] let x = 1; } fn Main() { }")]
    public void Class_attribute_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0354", "trait T { fn Name() => string; static fn Make() => string = Name(); } fn Main() { }")]
    [InlineData("PIP0200", "trait T { static fn Zero() => int; fn F() => int = Zero(); } fn Main() { }")]
    public void Bare_trait_method_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0358", "class A(x: int) { A(y: int): this(y) { } } fn Main() { }")]
    [InlineData("PIP0358", "class A { A() { } } fn Main() { }")]
    [InlineData("PIP0358", "class A(x: int) { A() { } } fn Main() { }")]
    [InlineData("PIP0275", "class A(x: long) { A(d: double): this(1L) { } } fn Main() { let a = A(1); }")]
    [InlineData("PIP0274", "class A(x: int) { A(s: string): this(1) { } } fn Main() { let a = A(true); }")]
    [InlineData("PIP0351", "class A(x: int) { private A(): this(1) { } } fn Main() { let a = A(); }")]
    [InlineData("PIP0357", "class A(x: int) { protected A(): this(1) { } } class B: A(1) { fn F() { let a = A(); } } fn Main() { }")]
    [InlineData("PIP0354", "class A(x: int) { let y = 1; A(): this(y) { } } fn Main() { }")]
    [InlineData("PIP0207", "class A(x: int) { let y = 1; A(): this(1) { y = 2; } } fn Main() { }")]
    [InlineData("PIP0359", "class A { prop P: int { get; init; } = 0; } fn Main() { A().P = 1; }")]
    [InlineData("PIP0359", "class A { prop P: int { get; init; } = 0; fn F() { P = 1; } } fn Main() { }")]
    [InlineData("PIP0359", "class A(x: int) { prop P: int { get; init; } = 0; A(other: A): this(1) { other.P = 2; } } fn Main() { }")]
    [InlineData("PIP0359", "class A(x: int) { prop P: int { get; init; } = 0; A(): this(1) { let f = () => { P = 2; }; } } fn Main() { }")]
    [InlineData("PIP0355", "class A { mut v = 0; prop this[i: int] => int { get = v; init { v = value; } } } fn Main() { }")]
    [InlineData("PIP0352", "class A { mut v = 0; virtual prop P => int { get = v; init { v = value; } } } class B: A { override prop P => int { get = 1; set { } } } fn Main() { }")]
    public void Constructor_and_init_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0109", "trait T { prop X => int { get; init; } } fn Main() { }")]
    [InlineData("PIP0109", "extend int { prop X: int { get; } = 1; } fn Main() { }")]
    [InlineData("PIP0109", "extend int { prop X { get = 1; } } fn Main() { }")]
    [InlineData("PIP0109", "extend int { prop this[i: int] => int = i; } fn Main() { }")]
    [InlineData("PIP0245", "trait T { prop X => int; } record R(a: int); extend R: T { } fn Main() { }")]
    [InlineData("PIP0246", "trait T { prop X => int; } class C: T { public let X = \"\"; } fn Main() { }")]
    [InlineData("PIP0246", "trait T { prop X => int; } class C: T { let X = 1; } fn Main() { }")]
    [InlineData("PIP0246", "trait T { prop X => int; } record R(a: int); extend R: T { prop X => string = \"\"; } fn Main() { }")]
    [InlineData("PIP0243", "extend int { prop X => int = 1; } fn Main() { PrintLine(1.get_X()); }")]
    [InlineData("PIP0285", "extend int { static prop X => int = 1; } fn Main() { int.X = 2; }")]
    [InlineData("PIP0285", "extend int { prop X => int = 1; } fn Main() { let n = 1; n.X = 2; }")]
    public void Trait_and_extend_property_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0352", "abstract class A<T> { abstract fn F(x: T) => T; } class B: A<int> { override fn F(x: string) => string = x; } fn Main() { }")]
    [InlineData("PIP0352", "class A<T>(v: T) { virtual prop P => T = v; } class B: A<int>(1) { override prop P => string = \"\"; } fn Main() { }")]
    [InlineData("PIP0353", "abstract class A<T> { abstract fn F(x: T); } class B: A<int> { } fn Main() { }")]
    [InlineData("PIP0357", "class A<T> { protected let x = 1; } class B: A<int> { } fn Main() { PrintLine(B().x); }")]
    [InlineData("PIP0202", "class A<T>(v: T) { public mut x: T = v; } class B: A<int>(1) { fn F() { x = \"s\"; } } fn Main() { }")]
    [InlineData("PIP0202", "class A<T>(v: T) { public mut x: T = v; } class B: A<int>(1) { } fn Main() { let b = B(); b.x = \"s\"; }")]
    [InlineData("PIP0202", "class A<T>(v: T) { fn Get() => T = v; } class B: A<int>(1) { fn F() => string = Get(); } fn Main() { }")]
    public void Generic_base_errors(string code, string program) => AssertSingleError(code, program);

    private const string VarianceShapes = "trait Shape { fn Area() => double; } record Circle(r: double); extend Circle: Shape { fn Area() => double = this.r; } extend int: Shape { fn Area() => double = 1.0; }\n";

    [Theory]
    [InlineData("PIP0202", "fn Main() { let ints: System.Collections.Generic.List<int> = [1]; let s: System.Collections.Generic.IEnumerable<Shape> = ints; }")]
    [InlineData("PIP0202", "fn Main() { let circles: System.Collections.Generic.List<Circle> = []; let s: System.Collections.Generic.List<Shape> = circles; }")]
    [InlineData("PIP0274", "fn Main() { let s = System.Collections.Generic.List<Shape>(); s.Add(\"x\"); }")]
    [InlineData("PIP0202", "record ByRadius(); extend ByRadius: System.Collections.Generic.IComparer<Circle> { fn Compare(a: Circle?, b: Circle?) => int = 0; } fn Main() { let c: System.Collections.Generic.IComparer<Shape> = ByRadius(); }")]
    public void Variance_errors(string code, string program) => AssertSingleError(code, VarianceShapes + program);

    [Theory]
    // The function's signature must be the delegate's.
    [InlineData("PIP0274", "fn Both(a: int, b: int) => int = a + b; fn Main() { let n: System.Collections.Generic.List<int> = [1]; n.ConvertAll(Both); }")]
    [InlineData("PIP0274", "fn Wrong(s: string) => bool = true; fn Main() { let n: System.Collections.Generic.List<int> = [1]; n.FindAll(Wrong); }")]
    // A variable holding a Func is a delegate already, which C# doesn't convert to another delegate type.
    [InlineData("PIP0274", "fn IsEven(n: int) => bool = n % 2 == 0; fn Main() { let f: System.Func<int, bool> = IsEven; let n: System.Collections.Generic.List<int> = [1]; n.FindAll(f); }")]
    public void Function_as_delegate_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0295", "fn Main() { let s = (string)System.DayOfWeek.Monday; }")]
    [InlineData("PIP0295", "fn Main() { let d = (System.DayOfWeek)\"Monday\"; }")]
    // None goes only where .NET takes null.
    [InlineData("PIP0274", "fn Main() { PrintLine(System.Math.Abs(None)); }")]
    // Several overloads take it equally well, as in C#.
    [InlineData("PIP0275", "fn Main() { let sb = System.Text.StringBuilder(); sb.Append(None); }")]
    public void Enum_cast_and_none_argument_errors(string code, string program) => AssertSingleError(code, program);

    [Fact]
    public void An_override_of_a_generic_base_s_method_is_described_with_its_type_arguments()
    {
        var result = Compilation.Compile("abstract class A<T> { abstract fn F(x: T) => T; } class B: A<int> { override fn F(x: string) => string = x; } fn Main() { }");
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("(x: int) => int"));
    }

    [Fact]
    public void A_derived_class_s_constructor_sets_its_base_s_init_properties()
    {
        var result = Compilation.Compile(
            "class A { prop P: int { get; init; } = 0; }\nclass B: A { B(x: int): this() { P = x; } }\n" +
            "fn Main() { PrintLine(B(4).P); }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("4", run.Output.Trim());
    }

    [Theory]
    [InlineData("class B: A { fn G() => int = F() + P + x + S() + this[1]; fn H(other: B) => int = other.F() + other.x; fn K() { Q = 5; } } fn Main() { }")]
    [InlineData("class B: A { override fn ToString() => string = $\"{base.ToString()}\"; } fn Main() { }")]
    public void Protected_members_are_usable_in_derived_classes(string program)
    {
        var result = Compilation.Compile(ProtectedBase + program);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        // C# agrees: its access rules for protected members are the ones Piper checks.
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
    }

    [Fact]
    public void A_class_can_override_a_dotnet_property()
    {
        var result = Compilation.Compile(
            "class NotFound(id: int): System.Exception { override prop Message => string = $\"No item {id}\"; }\n" +
            "fn Main() { try { throw NotFound(3); } catch (e: System.Exception) { PrintLine(e.Message); } }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("No item 3", Runner.Run(result.Files).Output.Trim());
    }

    private const string ClassShapes = "abstract class Shape { } class Circle: Shape { } class Other { } trait T { fn F() => int; } extend int: T { fn F() => int = 1; }\n";

    [Theory]
    [InlineData("PIP0230", "fn F(s: Shape) => int = match s { c: Circle => 1 };")]
    [InlineData("PIP0234", "fn F(s: Shape) => int = match s { o: Other => 1, _ => 2 };")]
    [InlineData("PIP0234", "fn F(s: Shape) => int = match s { n: int => 1, _ => 2 };")]
    [InlineData("PIP0234", "fn F(s: Shape) => int = match s { c: Circle? => 1, _ => 2 };")]
    [InlineData("PIP0234", "fn F(t: T) => int = match t { n: int => 1, _ => 2 };")]
    [InlineData("PIP0234", "fn F(n: int) => int = match n { t: T => 1, _ => 2 };")]
    [InlineData("PIP0211", "fn F(s: Shape) => int = match s { c: Nope => 1, _ => 2 };")]
    [InlineData("PIP0109", "fn F() { let b = base; }")]
    [InlineData("PIP0354", "fn F() { base.ToString(); }")]
    [InlineData("PIP0354", "abstract class A { abstract fn G() => int; } class B: A { override fn G() => int = base.G(); }")]
    [InlineData("PIP0354", "class B { static fn G() => string = base.ToString() ?? \"\"; }")]
    [InlineData("PIP0295", "fn F(o: Other) => Circle = (Circle)o;")]
    [InlineData("PIP0221", "fn F() { let xs = [Circle(), Other()]; }")]
    public void Type_test_base_and_downcast_errors(string code, string program) => AssertSingleError(code, ClassShapes + program);

    [Fact]
    public void Invariants_are_lowered_like_initializers()
    {
        var result = Compilation.Compile(
            "record Limit(max: int?) requires (max ?? 0) >= 0;\n" +
            "fn Main() { PrintLine(Limit(Some(3)).max ?? 0); let bad = -1; try { Limit(Some(bad)); } catch (e: System.ArgumentException) { PrintLine(e.Message); } }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("3\nInvariant failed: (max ?? 0) >= 0 (max = Some(-1))", Runner.Run(result.Files).Output.Trim().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Records_and_enums_can_override_ToString()
    {
        var result = Compilation.Compile(
            "record Money(amount: decimal);\nextend Money { override fn ToString() => string = $\"£{this.amount}\"; }\n" +
            "enum Suit { Hearts, Joker(n: int) }\nextend Suit { override fn ToString() => string = match this { Hearts => \"H\", Joker(n) => $\"J{n}\" }; }\n" +
            "fn Main() { PrintLine($\"{Money(2m)} {Suit.Hearts} {Suit.Joker(3)} {Option.Some(Money(1m))}\"); }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("£2 H J3 Some(£1)", Runner.Run(result.Files).Output.Trim());
    }

    [Theory]
    [InlineData("PIP0352", "record M(a: int); extend M { fn ToString() => string = \"x\"; }")]
    [InlineData("PIP0352", "record M(a: int); extend M { override fn ToString(x: int) => string = \"x\"; }")]
    [InlineData("PIP0352", "record M(a: int); extend M { override fn Other() => string = \"x\"; }")]
    [InlineData("PIP0352", "record M(a: int); extend M { virtual fn ToString() => string = \"x\"; }")]
    [InlineData("PIP0352", "extend int { override fn ToString() => string = \"x\"; }")]
    public void ToString_override_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0245", "record R(a: int); extend R: System.Collections.Generic.IEnumerable<int> { } fn Main() { }")]
    [InlineData("PIP0246", "record R(a: int); extend R: System.Collections.Generic.IEnumerable<int> { fn GetEnumerator() => System.Collections.Generic.IEnumerator<string> { yield return \"\"; } } fn Main() { }")]
    [InlineData("PIP0203", "record V(a: int); fn Main() { PrintLine(V(1) < V(2)); }")]
    public void Enumerable_and_comparison_errors(string code, string program) => AssertSingleError(code, program);

    [Theory]
    [InlineData("PIP0261", "fn Abs(n: int) => int = n; fn Main() { let x = 1 ?> Abs; }")]
    [InlineData("PIP0210", "fn Main() { let x = 5 ? 1 : 2; }")]
    [InlineData("PIP0221", "fn Main() { let x = true ? 1 : \"a\"; }")]
    [InlineData("PIP0202", "fn Bad(n: int) => Result<int, int> = Ok(n); fn Main() { let r: Result<int, string> = Ok(1); let s = r ?> Bad; }")]
    [InlineData("PIP0200", "fn Main() { let x: int? = Some(1); let y = x ?> Missing; }")]
    public void Conditional_and_optional_pipe_errors(string code, string program) => AssertSingleError(code, program);
    [Fact]
    public void Comparing_without_IComparable_suggests_it()
    {
        var result = Compilation.Compile("record V(a: int); fn Main() { PrintLine(V(1) < V(2)); }");
        Assert.Contains("Implement IComparable<V>", Assert.Single(result.Diagnostics).Message);
    }
    [Fact]
    public void Dotnet_implicit_conversions_apply()
    {
        var result = Compilation.Compile(
            "using System.Numerics;\nusing System.Xml.Linq;\nfn Twice(b: BigInteger) => BigInteger = b * 2;\n" +
            "fn Main() {\n    let big: BigInteger = 5;\n    let e = XElement(\"root\", XElement(\"child\", \"hi\"));\n" +
            "    PrintLine($\"{BigInteger.Pow(2, 70)} {big + 1} {Twice(21)} {e.Element(\"child\")?.Value ?? \"\"}\");\n}");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("1180591620717411303424 6 42 hi", Runner.Run(result.Files).Output.Trim());
    }
    [Fact]
    public void An_always_matching_type_pattern_makes_later_arms_unreachable()
    {
        var result = Compilation.Compile(ClassShapes + "fn F(s: Shape) => int = match s { o: Shape => 1, c: Circle => 2 };\nfn Main() { }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("PIP0231", Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public void Base_calls_type_tests_and_downcasts_run()
    {
        var result = Compilation.Compile(
            "class A { virtual fn Name() => string = \"A\"; }\n" +
            "class B: A { override fn Name() => string = \"B<\" + base.Name() + \">\"; }\n" +
            "fn Kind(o: object) => string = match o { b: B => b.Name(), _: A => \"plain A\", s: string => s, _ => \"?\" };\n" +
            "fn Main() { let a: A = B(); PrintLine($\"{Kind(a)} {Kind(A())} {Kind(\"s\")} {Kind(1)} {((B)a).Name()}\"); }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("B<A> plain A s ? B<A>", Runner.Run(result.Files).Output.Trim());
    }
    [Fact]
    public void A_class_names_inherited_dotnet_members_bare_including_protected_ones()
    {
        var result = Compilation.Compile(
            "class Upper: System.Collections.ObjectModel.Collection<string> {\n    override fn InsertItem(index: int, item: string) { Items.Insert(index, item.ToUpper()); }\n    fn Size() => int = Count;\n}\nclass Oops: System.Exception(\"oops\") { fn Shout() => string = Message.ToUpper(); }\nfn Main() { let u = Upper(); u.Add(\"a\"); PrintLine($\"{u[0]} {u.Size()} {Oops().Shout()}\"); }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("A 1 OOPS", Runner.Run(result.Files).Output.Trim());
    }

    [Fact]    public void A_class_overrides_a_protected_dotnet_method_of_a_generic_base()
    {
        var result = Compilation.Compile(
            "class Recording: System.Collections.ObjectModel.Collection<string> {\n    public mut inserted = 0;\n    override fn InsertItem(index: int, item: string) { inserted += 1; }\n}\nfn Main() { let r = Recording(); r.Add(\"a\"); r.Add(\"b\"); PrintLine(r.inserted); }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("2", Runner.Run(result.Files).Output.Trim());
    }

    [Fact]
    public void An_interfaces_inherited_properties_can_be_read()
    {
        // IList<T>.Count is declared on ICollection<T>, which IList<T> inherits.
        var result = Compilation.Compile("fn Count(xs: System.Collections.Generic.IList<int>) => int = xs.Count;\nfn Main() { PrintLine(Count([1, 2, 3])); }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("3", Runner.Run(result.Files).Output.Trim());
    }

    [Theory]
    [InlineData("fn Main(args: string[]) { PrintLine(string.Join(\"|\", args)); }")]
    [InlineData("async fn Main(args: string[]) { await System.Threading.Tasks.Task.Yield(); PrintLine(string.Join(\"|\", args)); }")]
    public void Main_can_take_the_command_line_arguments(string program)
    {
        var result = Compilation.Compile(program);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("a|--b", Runner.Run(result.Files, args: ["a", "--b"]).Output.Trim());
    }

    [Theory]
    [InlineData("PIP0203", "fn f() { let x = 1.5 & 2; }")]
    [InlineData("PIP0203", "fn f() { let x = 1 << 2L; }")]
    [InlineData("PIP0203", "fn f() { let x = 1.5 >> 1; }")]
    [InlineData("PIP0204", "fn f() { let x = ~true; }")]
    [InlineData("PIP0203", "fn f() { let x = true | 1; }")]
    [InlineData("PIP0203", "fn f() { let x = 1 ^ 1UL; }")]
    [InlineData("PIP0203", "enum Flag { A, B } fn f() { let x = Flag.A | Flag.B; }")]
    [InlineData("PIP0203", "fn f() { let x = System.IO.FileAttributes.Hidden | System.DayOfWeek.Monday; }")]
    [InlineData("PIP0203", "fn f() { mut x = 1.5; x |= 1; }")]
    [InlineData("PIP0202", "fn f(n: int) { mut b: byte = 0; b |= n; }")]
    [InlineData("PIP0388", "fn f() { mut x = 1; x ??= 2; }")]
    [InlineData("PIP0389", "fn f(xs: int?[]) { xs[0 + 1] ??= 1; }")]
    [InlineData("PIP0389", "record R(x: int?); fn g() => R = R(null); fn f() { g().x ??= 1; }")]
    [InlineData("PIP0390", "fn f(o: int?) => bool = o is not Some(x);")]
    [InlineData("PIP0390", "fn f(o: int?) => int = match o { not Some(x) => 0, _ => 1 };")]
    [InlineData("PIP0393", "fn f(n: int) => bool = n is >= 0 and < 0;")]
    [InlineData("PIP0393", "fn f(n: int) => bool = n is not _;")]
    [InlineData("PIP0393", "fn f(o: int?) => bool = o is null and not null;")]
    [InlineData("PIP0391", "fn f() { a: for x in [1] { a: for y in [2] { } } }")]
    [InlineData("PIP0392", "fn f() { for x in [1] { break b; } }")]
    [InlineData("PIP0392", "fn f() { a: for x in [1] { } for y in [2] { continue a; } }")]
    [InlineData("PIP0213", "fn f() { break a; }")]
    [InlineData("PIP0213", "fn f() { a: for x in [1] { let g = () => { break a; }; } }")]
    [InlineData("PIP0284", "fn f() { a: while true { for x in [1] { defer { break a; } } } }")]
    public void Bitwise_pattern_and_label_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, program);
    }

    [Theory]
    [InlineData("fn f(b: byte, n: int) => int = b & 0x0F | n << 2 ^ ~b;")]
    [InlineData("fn f(c: char) => int = c & 0x1F;")]
    [InlineData("fn f(x: ulong, n: byte) => ulong = x >> n;")]
    [InlineData("fn f() { let b: byte = 0x0F | 0x30; let m: byte = 1 << 7; }")]
    [InlineData("fn f(n: int) { mut b: byte = 0; b |= 0x04; b <<= n; b ^= b; mut l = 1L; l <<= 40; }")]
    [InlineData("fn f(a: bool, b: bool) => bool { mut ok = a & b ^ a | b; ok &= a; ok }")]
    [InlineData("using System.IO; fn f(a: FileAttributes) => FileAttributes { mut b = a | FileAttributes.Hidden; b &= ~FileAttributes.ReadOnly; b ^ a }")]
    [InlineData("using System.Numerics; fn f(a: BigInteger) => BigInteger = (a << 3 | a) & ~a;")]
    [InlineData("fn f() { mut s: string? = null; s ??= \"x\"; mut n: int? = null; n ??= 1; n ??= null; }")]
    [InlineData("record R(x: int?); class C { mut r: R? = null; fn Get() => R { this.r ??= R(1); this.r ?? R(2) } }")]
    [InlineData("fn f(xs: int?[], i: int) { xs[i] ??= 1; }")]
    [InlineData("fn f(o: string?) => bool = o is not null && o is not Some(\"\");")]
    [InlineData("fn f(s: string) => int = match s { not \"\" and not \"-\" => 1, _ => 0 };")]
    [InlineData("fn f(c: char) => bool = c is >= 'a' and <= 'z' | >= 'A' and <= 'Z' | '_';")]
    [InlineData("fn f(xs: int[]) => int = match xs { [a, ...] and [_, b, ...] => a + b, _ => 0 };")]
    [InlineData("enum S { A(x: int), B(x: int), C } fn f(s: S) => int = match s { A(x) | B(x) and not B(0) => x, _ => 0 };")]
    [InlineData("fn f(n: int) => int { mut t = 0; outer: for i in 0..n { inner: for j in 0..n { if j > i { continue outer; } if i * j > 10 { break outer; } t += j; } } t }")]
    [InlineData("fn f() => int { loop: while true { for x in [1] { break loop; } } 1 }")]
    [InlineData("fn f() => int { mut n = 0; again: while true { n += 1; match n { 3 => break again, _ => continue again, } } n }")]
    public void Bitwise_patterns_and_labels_compile(string program)
    {
        var result = Compilation.Compile(program);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Empty(result.Diagnostics);
    }

    [Theory]
    [InlineData("match s { not A => 1, A => 2 }")]
    [InlineData("match o { not null => 1, null => 2 }")]
    [InlineData("match o { Some(not 0) => 1, Some(0) | null => 2 }")]
    [InlineData("match n { < 0 => 1, not < 0 => 2 }")]
    [InlineData("match n { >= 0 and <= 9 => 1, < 0 | > 9 => 2 }")]
    [InlineData("match n { not (0..9) => 1, 0..4 => 2, 5..9 => 3 }")]
    [InlineData("match flag { not true => 1, true => 2 }")]
    [InlineData("match s { B(not 0) => 1, B(0) => 2, A => 3 }")]
    [InlineData("match p { not P(0, _) => 1, P(0, _) => 2 }")]
    [InlineData("match s { not (A | B(> 5)) => 1, A => 2, B(_) => 3 }")]
    [InlineData("match s { A | B(_) and not B(1) => 1, B(1) => 2 }")]
    public void Not_and_and_patterns_count_towards_exhaustiveness(string match)
    {
        var result = Compilation.Compile(Shapes + $"fn f(s: S, flag: bool, n: int, p: P, o: int?) => int = {match};");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Empty(result.Diagnostics);
    }

    [Theory]
    [InlineData("match s { not A => 1 }", "S.A")]
    [InlineData("match n { not (0..9) => 1 }", "0..9")]
    [InlineData("match n { >= 0 and <= 9 => 1, < 0 => 2 }", "_")]
    [InlineData("match flag { not false => 1 }", "false")]
    [InlineData("match s { A => 1, B(not 0 and not 1) => 2 }", "S.B(0..1)")]
    public void Not_and_and_patterns_leave_cases_uncovered(string match, string missing)
    {
        var diagnostics = Compilation.Compile(Shapes + $"fn f(s: S, flag: bool, n: int) => int = {match};").Diagnostics;
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PIP0230", diagnostic.Code);
        Assert.Contains($"'{missing}' is not covered", diagnostic.Message);
    }

    [Theory]
    [InlineData("match n { not 5 => 1, 6 => 2, _ => 3 }")]
    [InlineData("match s { not A => 1, B(3) => 2, _ => 3 }")]
    [InlineData("match n { 0..9 => 1, >= 2 and <= 7 => 2, _ => 3 }")]
    [InlineData("match s { A => 1, B(_) => 2, not A => 3 }")]
    public void Arms_after_not_and_and_patterns_can_be_unreachable(string match)
    {
        var result = Compilation.Compile(Shapes + $"fn f(s: S, n: int) => int = {match};");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal(("PIP0231", DiagnosticSeverity.Warning), (warning.Code, warning.Severity));
    }

    [Theory]
    [InlineData("PIP0394", "record struct Node(value: int, next: Node?);")]
    [InlineData("PIP0394", "record struct Box<T>(item: T); record struct Node(children: (int, Box<Node>));")]
    [InlineData("PIP0383", "record struct P(x: int); fn f(p: P) { lock p { } }")]
    [InlineData("PIP0288", "record struct Name(text: string); fn f() { let names = Name[3]; }")]
    [InlineData("PIP0288", "record struct Size(w: int) requires w >= 0; fn f() { let sizes = Size[3]; }")]
    public void Record_struct_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, program);
    }

    [Theory]
    [InlineData("PIP0395", "fn f() { let d = [\"a\": 1, \"b\": 2, \"a\": 3]; }")]
    [InlineData("PIP0395", "fn f() { let d = [1: \"x\", 1L: \"y\"]; }")]
    [InlineData("PIP0396", "fn f() { let d = [\"a\": 1, 2]; }")]
    [InlineData("PIP0396", "fn f(xs: int[]) { let d = [\"a\": 1, ...xs]; }")]
    [InlineData("PIP0396", "fn f() { let d: System.Collections.Generic.Dictionary<string, int> = [1]; }")]
    [InlineData("PIP0310", "fn f(d: System.Collections.Generic.Dictionary<string, long>) { let e: System.Collections.Generic.Dictionary<string, int> = [...d]; }")]
    [InlineData("PIP0221", "fn f() { let d = [\"a\": 1, \"b\": \"two\"]; }")]
    [InlineData("PIP0202", "fn f() { let d: System.Collections.Generic.Dictionary<string, int> = [\"a\": \"one\"]; }")]
    [InlineData("PIP0202", "fn f() { let xs: System.Collections.Generic.List<int> = [\"a\": 1]; }")]
    public void Dictionary_literal_errors_are_reported(string code, string program)
    {
        AssertSingleError(code, program);
    }

    [Theory]
    [InlineData("using System.Collections.Generic; fn f() => Dictionary<string, int> = [\"a\": 1, \"b\": 2];")]
    [InlineData("using System.Collections.Generic; fn f() => IReadOnlyDictionary<string, int> = [];")]
    [InlineData("using System.Collections.Generic; fn f() => IDictionary<int, string?> = [1: \"one\", 2: null];")]
    [InlineData("using System.Collections.Generic; fn f(a: Dictionary<string, int>, b: Dictionary<string, int>) => Dictionary<string, int> = [...a, ...b, \"c\": 3];")]
    [InlineData("fn f(k: string, flag: bool) => int { let d = [k: flag ? 1 : 2, $\"{k}!\": 3]; d[k] }")]
    [InlineData("fn f() => long = [1: 1, 2: 2L][2];")]
    public void Dictionary_literals_compile(string program)
    {
        var result = Compilation.Compile(program);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Dictionary_literals_evaluate_in_order_and_later_keys_win()
    {
        var result = Compilation.Compile("""
            fn Log(log: System.Collections.Generic.List<string>, text: string) => string { log.Add(text); text }
            fn Main() {
                let log = System.Collections.Generic.List<string>();
                let defaults = ["port": "80", "host": "localhost"];
                let config = [Log(log, "k1"): Log(log, "v1"), ...defaults, "port": Log(log, "v2")];
                PrintLine($"{string.Join(",", log)} {config.Count} {config["port"]}");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("k1,v1,v2 3 v2", Runner.Run(result.Files).Output.Trim());
    }

    [Fact]
    public void Each_record_struct_in_a_cycle_is_reported()
    {
        var diagnostics = Compilation.Compile("record struct A(b: B); record struct B(a: Result<A, string>);").Diagnostics;
        Assert.Equal(["PIP0394", "PIP0394"], diagnostics.Select(d => d.Code));
    }

    [Theory]
    // A record or enum holds a reference, so it may hold a record struct holding it.
    [InlineData("record struct Leaf(parent: Tree?); enum Tree { Node(leaves: Leaf[]), Empty }")]
    [InlineData("record struct Link(next: Chain?); record Chain(link: Link);")]
    [InlineData("record struct Point(x: int, y: int); fn f() => Point[] = Point[4];")]
    [InlineData("record struct Pair<A, B>(a: A, b: B); fn f() => (int, string) { let (n, s) = Pair(1, \"x\"); (n, s) }")]
    public void Record_structs_compile(string program)
    {
        var result = Compilation.Compile(program);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Null_coalescing_assignment_evaluates_its_value_only_when_needed()
    {
        var result = Compilation.Compile("""
            fn Next(log: System.Collections.Generic.List<string>, value: string) => string { log.Add(value); value }
            fn Main() {
                let log = System.Collections.Generic.List<string>();
                mut name: string? = null;
                name ??= Next(log, "first");
                name ??= Next(log, "second");
                PrintLine($"{name ?? ""} {string.Join(",", log)}");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("first first", Runner.Run(result.Files).Output.Trim());
    }

    [Fact]
    public void Diagnostics_are_formatted_with_file_line_and_column()
    {
        var result = Compilation.Compile("fn Main() {\n    PrintLine(y);\n}", "test.piper");
        Assert.Equal(
            "test.piper(2,15): error PIP0200: The name 'y' does not exist in the current scope.",
            Assert.Single(result.FormattedDiagnostics));
    }

    private const string Query = "using System.Linq; record P(name: string, age: int, email: string?); fn f(q: IQueryable<P>) { let r = ";

    /// <summary>
    /// What an expression-tree lambda can't contain is reported (PIP0397), and the query still binds to Queryable's
    /// operator rather than quietly falling back to Enumerable's, which would run it in memory.
    /// </summary>
    [Theory]
    [InlineData("q.Where(p => { let a = p.age; a > 1 });")]
    [InlineData("q.Select(p => (p.name, p.age));")]
    [InlineData("q.Where(p => p.email is Some(_));")]
    [InlineData("q.Select(p => match p.age { 1 => \"one\", _ => \"many\" });")]
    [InlineData("q.Select(p => if p.age > 0 { p.age } else { throw System.Exception() });")]
    public void An_expression_tree_lambda_must_be_a_single_translatable_expression(string query) =>
        AssertSingleError("PIP0397", Query + query + " }");

    /// <summary>`?` returns early, which a tree can't, so `result?.name`, the same on a Result, can't be in one either.</summary>
    [Theory]
    [InlineData("string?", "Some(p.email?)")]
    [InlineData("Result<int, string>", "Ok(checked?.Length)")]
    public void An_expression_tree_cannot_return_early(string type, string body) =>
        AssertSingleError("PIP0397", "using System; using System.Linq.Expressions; record P(email: string?); " +
            "fn f(checked: Result<string, string>) { let t: Expression<Func<P, " + type + ">> = p => " + body + "; }");

    private const string Joined = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        record P(id: int, name: string);
        record I(id: int, who: int?);
        fn Name(i: I, p: P?) => string = p?.name ?? "-";
        fn Plain(i: I, p: P) => string = p.name;
        fn Missing<T>(keys: List<int>, rows: List<T>, key: (T) => int) => string = string.Join(",", keys.LeftJoin(rows, k => k, key, (k, r) => r == None));

        """;

    /// <summary>.NET marks the row a left or right join may not find as one that may be null, so it's an optional.</summary>
    [Fact]
    public void A_joins_missing_row_is_an_optional()
    {
        var result = Compilation.Compile(Joined + """
            fn Main() {
                let ps = [P(1, "ada")];
                let xs = [I(1, Some(1)), I(2, None)];
                fn Show<T>(rows: IEnumerable<T>) { PrintLine(string.Join(",", rows)); }
                Show(xs.LeftJoin(ps, i => i.who, p => Some(p.id), (i, p) => p?.name ?? "-"));
                Show(xs.LeftJoin(ps, i => i.who, p => Some(p.id), (i: I, p: P?) => p?.name));
                Show(xs.LeftJoin<I, P, int?, bool>(ps, i => i.who, p => Some(p.id), (i, p) => p == None));
                Show(xs.LeftJoin(ps, i => i.who, p => Some(p.id), Name));
                Show(xs.AsQueryable().LeftJoin(ps, i => i.who, p => Some(p.id), Name));
                Show(xs.LeftJoin(ps, i => i.who, p => Some(p.id), (i, p) => { if p is Some(q) { return q.name; } "nobody" }));
                Show(xs.LeftJoin(ps, i => i.who, p => Some(p.id), (i, p) => { let later = () => p?.name ?? "later"; later() }));
                Show(xs.LeftJoin(ps, i => i.who, p => Some(p.id), (_, _) => 1));
                Show(ps.RightJoin(xs, p => Some(p.id), i => i.who, (p, i) => i.id.ToString() + (p?.name ?? "-")));
                // A value has no null: .NET gives its default, as in C#.
                Show(xs.LeftJoin([1, 5], i => i.id, n => n, (i, n) => n + 1));
                Show(xs.LeftJoin([Some(1)], i => Some(i.id), n => n, (i, n) => n));
                PrintLine(ps.Where(p => p.id > 5).Select(p => Some(p)).DefaultIfEmpty().Count(p => p == None));
                Show(xs.LeftJoin(["ada"], i => i.id, n => 1, (i, n) => n ?? "none"));
                PrintLine(Missing([1, 2], ps, p => p.id));
                PrintLine(xs.AsQueryable().LeftJoin(ps, i => i.who, p => Some(p.id), (i, p) => p?.name ?? "-").Expression.ToString().Contains("(i, p) => IIF((p != null), p.name, \"-\")"));
                PrintLine(xs.AsQueryable().LeftJoin(ps, i => i.who, p => Some(p.id), (i, p) => p == None).Expression.ToString().Contains("(i, p) => Not((p != null))"));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.Equal("ada,-\nSome(ada),None\nFalse,True\nada,-\nada,-\nada,nobody\nada,later\n1,1\n1ada,2-\n2,1\nSome(1),None\n1\nada,none\nFalse,True\nTrue\nTrue\n",
            run.Output.Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("xs.LeftJoin(ps, i => i.who, p => Some(p.id), (i, p) => p.name)", "PIP0212", "Type 'P?' has no member 'name'; use '?.name'")]
    [InlineData("xs.AsQueryable().LeftJoin(ps, i => i.who, p => Some(p.id), (i, p) => p.name)", "PIP0212", "use '?.name'")]
    [InlineData("ps.RightJoin(xs, p => Some(p.id), i => i.who, (p, i) => p.name)", "PIP0212", "use '?.name'")]
    [InlineData("xs.LeftJoin(ps, i => i.who, p => Some(p.id), (i: I, p: P) => 1)", "PIP0281", "declared as 'P' but must be 'P?'")]
    [InlineData("xs.LeftJoin(ps, i => i.who, p => Some(p.id), Plain)", "PIP0274", "A 'Func<I, P, string>' can't be passed here, as what it's given may be missing")]
    [InlineData("xs.LeftJoin(ps, i => i.who, p => Some(p.id), kept)", "PIP0274", "A 'Func<I, P?, string>' can't be passed here")]
    // A mistake in a lambda whose result decides the call's type is reported as itself, not as no overload.
    [InlineData("ps.Select(p => p.nam)", "PIP0212", "Type 'P' has no member 'nam'")]
    [InlineData("xs.Select(i => i.who.Length)", "PIP0212", "use '?.Length'")]
    public void A_joins_missing_row_has_to_be_checked(string call, string code, string message)
    {
        var result = Compilation.Compile(Joined + $$"""
            fn Main() {
                let ps = [P(1, "ada")];
                let xs = [I(1, Some(1)), I(2, None)];
                let kept = (i: I, p: P?) => p?.name ?? "-";
                PrintLine(kept(xs[0], None) + ps.Count.ToString());
                PrintLine({{call}}.Count());
            }
            """);
        var error = Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(code, error.Code);
        Assert.Contains(message, error.Message);
    }

    /// <summary>A join to values, which can't be None, and a null among rows typed as if there were none, are warned of.</summary>
    [Theory]
    [InlineData("xs.LeftJoin(ids, i => i.id, n => n, (i, n) => n + 1)", "PIP0427", "no 'int' to give this", "n")]
    [InlineData("xs.AsQueryable().LeftJoin(ids, i => i.id, n => n, (i, n) => n)", "PIP0427", "or a query throws", "n")]
    [InlineData("ids.RightJoin(xs, n => n, i => i.id, (n, i) => n)", "PIP0427", "Join to the rows", "n")]
    [InlineData("xs.LeftJoin(ps.Select(p => (p.id, p.name)), i => i.id, t => t.id, (i, t) => t.id)", "PIP0427", "no '(id: int, name: string)'", "t")]
    [InlineData("xs.LeftJoin(ps.Select(p => Key(p.id)), i => Key(i.id), k => k, (i, k) => k)", "PIP0427", "no 'Key'", "k")]
    [InlineData("xs.LeftJoin(ids, i => i.id, n => n, Sum)", "PIP0427", "no 'int'", "Sum")]
    [InlineData("ps.DefaultIfEmpty()", "PIP0428", "as if it were a 'P'", null)]
    [InlineData("ps.AsQueryable().DefaultIfEmpty()", "PIP0428", "Use 'LeftJoin'", null)]
    [InlineData("Enumerable.DefaultIfEmpty(ps)", "PIP0428", "'DefaultIfEmpty(…)'", null)]
    [InlineData("xs.SelectMany(i => ps.Where(p => p.id == i.id).DefaultIfEmpty(), (i, p) => i.id)", "PIP0428", "'P'", null)]
    public void A_missing_row_that_cannot_say_so_is_a_warning(string call, string code, string message, string? at)
    {
        var warning = Assert.Single(Missing(call));
        Assert.Equal((code, DiagnosticSeverity.Warning), (warning.Code, warning.Severity));
        Assert.Contains(message, warning.Message);
        if (at is not null)
            Assert.Equal(at, MissingProgram(call).Substring(warning.Span.Start, warning.Span.Length));
    }

    [Theory]
    [InlineData("xs.LeftJoin(ps, i => i.id, p => p.id, (i, p) => p?.id ?? 0)")]
    [InlineData("xs.LeftJoin(ids, i => i.id, n => n, (i, _) => i.id)")]
    [InlineData("xs.LeftJoin(ids.Select(n => Some(n)), i => Some(i.id), n => n, (i, n) => n ?? 0)")]
    [InlineData("xs.Join(ids, i => i.id, n => n, (i, n) => n)")]
    [InlineData("xs.GroupJoin(ids, i => i.id, n => n, (i, ns) => ns.Count())")]
    [InlineData("ids.DefaultIfEmpty()")]
    [InlineData("ps.DefaultIfEmpty(P(0, \"nobody\"))")]
    [InlineData("ps.Select(p => Some(p)).DefaultIfEmpty()")]
    public void A_join_that_can_say_a_row_is_missing_is_not_warned_of(string call) => Assert.Empty(Missing(call));

    private static ImmutableArray<Diagnostic> Missing(string call) => [.. Compilation.Compile(MissingProgram(call)).Diagnostics];

    private static string MissingProgram(string call) => Joined + $$"""
        newtype Key = int;
        fn Sum(i: I, n: int) => int = i.id + n;
        fn Main() {
            let ps = [P(1, "ada")];
            let xs = [I(1, Some(1)), I(2, None)];
            let ids = [1, 5];
            PrintLine(Name(xs[0], None) + Plain(xs[0], ps[0]) + Missing(ids, ps, p => p.id) + Sum(xs[0], 1).ToString());
            PrintLine({{call}}.Count());
        }
        """;

    /// <summary>
    /// `??` and `?.` in an expression tree are one condition, without the temporaries they have elsewhere, and a chain of them
    /// is read once through, for a provider to translate. Compiled and run, it gives what a function would.
    /// </summary>
    [Fact]
    public void An_expression_tree_reads_an_optional()
    {
        var result = Compilation.Compile("""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Linq.Expressions;
            record Address(town: string?, lines: List<string>);
            record P(name: string, email: string?, address: Address?);
            fn Show<T>(tree: Expression<Func<P, T>>) {
                PrintLine(tree.Body);
                let read = tree.Compile();
                let people = [P("ada", Some("a@b"), Some(Address(Some("Ely"), ["1"]))), P("bob", None, Some(Address(None, []))), P("cy", None, None)];
                PrintLine(string.Join(" ", people.Select(read)));
            }
            fn Main() {
                Show<string>(p => p.email ?? "-");
                Show<int?>(p => p.email?.Length);
                Show<string>(p => p.address?.town ?? "nowhere");
                Show<int?>(p => p.address?.town?.Length);
                Show<int>(p => p.address?.lines.FirstOrDefault()?.Length ?? 0);
                Show<string?>(p => p.email ?? p.address?.town);
                Show<string>(p => p.email ?? p.address?.town ?? "-");
                Show<string>(p => (if p.name == "bob" { None } else { p.address?.town }) ?? "-");
                Show<bool>(p => p.address?.lines.Any(l => (p.email ?? "") != l) ?? false);
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("""
            IIF(p.email.IsSome, p.email.Value, "-")
            a@b - -
            IIF(p.email.IsSome, Some(p.email.Value.Length), Option`1.None)
            Some(3) None None
            IIF((p.address.IsSome AndAlso p.address.Value.town.IsSome), p.address.Value.town.Value, "nowhere")
            Ely nowhere nowhere
            IIF((p.address.IsSome AndAlso p.address.Value.town.IsSome), Some(p.address.Value.town.Value.Length), Option`1.None)
            Some(3) None None
            IIF((p.address.IsSome AndAlso (p.address.Value.lines.FirstOrDefault() != null)), p.address.Value.lines.FirstOrDefault().Length, 0)
            1 0 0
            IIF((p.email.IsSome OrElse (p.address.IsSome AndAlso p.address.Value.town.IsSome)), Some(IIF(p.email.IsSome, p.email.Value, p.address.Value.town.Value)), Option`1.None)
            Some(a@b) None None
            IIF(p.email.IsSome, p.email.Value, IIF((p.address.IsSome AndAlso p.address.Value.town.IsSome), p.address.Value.town.Value, "-"))
            a@b - -
            IIF((Not((p.name == "bob")) AndAlso (p.address.IsSome AndAlso p.address.Value.town.IsSome)), p.address.Value.town.Value, "-")
            Ely - -
            IIF(p.address.IsSome, p.address.Value.lines.Any(l => (IIF(p.email.IsSome, p.email.Value, "") != l)), False)
            True False False
            """.ReplaceLineEndings("\n"), Runner.Run(result.Files).Output.Trim().ReplaceLineEndings("\n"));
    }

    /// <summary>`let _ = f();` discards the value, as `_` does in patterns, so a block can have several; `_` can't be read.</summary>
    [Fact]
    public void Let_underscore_discards()
    {
        AssertNoErrors("fn F() => int = 1; fn Main() { let _ = F(); let _ = F(); using let _ = System.IO.MemoryStream(); }");
        AssertSingleError("PIP0200", "fn F() => int = 1; fn Main() { let _ = F(); PrintLine(_); }");
    }

    /// <summary>A .NET type's static property is assigned as C# assigns it; one without a public setter is reported.</summary>
    [Fact]
    public void A_static_dotnet_property_can_be_assigned()
    {
        AssertNoErrors("using System; fn Main() { Environment.ExitCode = 3; Environment.ExitCode = 0; }");
        AssertSingleError("PIP0285", "using System; fn Main() { Math.PI = 3.0; }");
    }

    /// <summary>A type position looks past a function or variable of the name to a type, as C# does.</summary>
    [Fact]
    public void A_function_doesnt_hide_a_type_of_its_name()
    {
        AssertNoErrors("using System.Collections.Generic; fn List(n: int) => int = n; fn Make() => List<int> = [List(1)];");
        AssertNoErrors("record Point(x: int); fn F(p: Point) => Point { let Point = 1; let q: Point = p; q }");
    }

    [Fact]
    public void A_query_on_an_IQueryable_is_an_expression_tree()
    {
        AssertNoErrors(Query + "q.Where(p => p.age > 1 && p.email != None).Select(p => p.name); let e: IQueryable<string> = r; }");
        // A list's LINQ stays Enumerable's, where anything goes.
        AssertNoErrors("using System.Linq; fn f() { let r = [1, 2].Select(n => { let m = n * 2; m }); }");
    }
}
