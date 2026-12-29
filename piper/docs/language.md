# The Piper language (milestone 8)

Piper is an experimental language: a place to try out ideas from other languages and see how they fit together on
.NET. It isn't stable, so things may change between versions.

Piper is a small, C-style, expression-oriented language that transpiles to C#. It borrows
immutable-by-default bindings, block expressions, enums (sum types), exhaustive `match` and traits
from Rust, `let` and retroactive `extend` from Swift, `mut` from Rust, and records, generics, string
interpolation and the `T?` / `?.` / `??` null-handling syntax from C#. There are no null references:
absence is the built-in `Option<T>`, and errors are values of the built-in `Result<T, E>`. Generated code needs C# 14 (.NET 10), which is used for extension members.

```piper
record Point(x: int, y: int);

fn Add(a: int, b: int) => int = a + b;

fn Classify(n: int) => string {
    if n < 0 { "negative" } else if n == 0 { "zero" } else { "positive" }
}

fn Main() {
    let p = Point(1, 2);
    mut total = 0;
    for i in 0..<10 { total += i; }
    PrintLine($"p=({p.x}, {p.y}) total={total} {Classify(-3)}");
}
```

## Reference grammar

This grammar is **documentation**, not the source of truth: the hand-written parser in
[Parser.cs](../src/Piper.Compiler/Syntax/Parser.cs) is, and each `Parse*` method carries the rule
it implements. Keep the two in step when changing syntax.

Notation: `{ x }` is zero or more, `[ x ]` is optional, `|` separates alternatives, `"x"` is a literal token.

```ebnf
compilationUnit = { using } [ "namespace" qualifiedName ";" ] { using } { attributes [ "public" | "private" ] declaration } EOF ;
using           = "using" qualifiedName ";" ;                (* a Piper or .NET namespace *)
qualifiedName   = IDENT { "." IDENT } ;
declaration     = function | record | class | enum | trait | extend | typeAlias | newtype | const | test | pluginDeclaration ;
typeAlias       = "type" IDENT "=" type ";" ;                 (* another name for the type; "type" is a keyword only here *)
const           = "const" IDENT [ ":" type ] "=" expression ";" ;   (* a value known when compiling *)
newtype         = "newtype" IDENT [ typeParameters ] "=" type { requires } ";" ; (* a distinct type over the value; a keyword only here *)
pluginDeclaration = KEYWORD … ;                               (* a plugin's syntax: see plugins.md *)
test            = [ "async" ] "test" STRING [ "for" "(" property { "," property } ")" [ "runs" INT ] { requires } ]
                  [ "simulate" ( [ "runs" INT ] | "(" setting { "," setting } ")" ) ] block ;
                                                                (* run by piper test, left out of other builds; "runs" after "simulate", or as a setting, only without "for" *)
setting         = ( "runs" | "maxTime" | "maxSteps" | "timelineLimit" | "shrinkAttempts" | "nearParting" ) ":" expression ;
property        = IDENT ":" type [ "in" expression ] ;          (* a property test's input: from a range, a collection, or its type *)
attributes      = { "[" [ attributeTarget ":" ] attribute { "," attribute } [ "," ] "]" } ;
attributeTarget = "method" | "return" | "type" | "property" | "field" | "param" ;   (* for the brackets' attributes *)
attribute       = qualifiedName [ "(" [ expression { "," expression } [ "," ] ] ")" ] ;   (* constants, then Name = value *)

function        = [ "static" ] [ "async" ] ( "fn" IDENT [ typeParameters ] | "operator" ( "+" | "-" | "*" | "/" | "%" ) ) "(" [ parameters ] ")" [ "=>" type ]
                  { requires } ( block | "=" expression ";" | ";" ) ;      (* ";" only for required trait methods; "static" only in traits and extend blocks *)
record          = "record" [ "struct" ] IDENT [ typeParameters ] "(" [ parameters ] ")" { requires } ";" ;
class           = [ "abstract" | "sealed" ] "class" IDENT [ typeParameters ] [ "(" [ parameters ] ")" ]
                  [ ":" baseType { "," baseType } ] { requires } "{" { classMember } "}" ;
baseType        = type [ "(" [ arguments ] ")" ] ;               (* a base class first, with its constructor arguments; then traits and interfaces *)
classMember     = attributes [ "public" | "private" | "protected" ]
                  ( field | const | event | constructor | [ "static" ] [ "virtual" | "override" | "abstract" ] ( function | property ) ) ;
event           = "event" IDENT ":" type ";" ;               (* a delegate type returning nothing; public unless "private" *)
field           = [ "static" ] ( "let" | "mut" ) IDENT [ ":" type ] "=" expression ";" ;   (* private unless "public"; methods are public unless "private" *)
property        = "prop" ( IDENT | "this" "[" parameters "]" )                            (* "this[…]": an indexer; public unless "private" *)
                  ( "=>" type ( "=" expression ";" | ";" | "{" { accessor } "}" )             (* computes: written as a function is *)
                  | [ ":" type ] "{" { accessor } "}" "=" expression ";" ) ;                  (* stores: written as a field is *)
accessor        = [ "private" | "protected" ] ( "get" | "set" | "init" ) ( ";" | "=" expression ";" | block ) ;   (* prop, get, set and init are keywords only here *)
constructor     = IDENT "(" [ parameters ] ")" [ ":" "this" "(" [ arguments ] ")" ] block ;   (* IDENT is the class's name *)
requires        = "requires" condition { "," condition } ;    (* condition: an expression without assignment, of type bool *)
condition       = expression [ "else" expression ] ;           (* else: the message when it fails, a string *)
enum            = "enum" IDENT [ typeParameters ] "{" [ variant { "," variant } [ "," ] ] "}" ;
variant         = IDENT [ "(" [ parameters ] ")" { "requires" condition } ] [ "=" STRING ] ;   (* one condition per requires: a comma starts the next variant *)
trait           = "trait" IDENT [ typeParameters ] [ ":" type { "," type } ] "{" { attributes ( function | property | traitConst ) } "}" ;   (* ": Named" inherits *)
traitConst      = "const" IDENT ":" type [ "=" expression ] ";" ;   (* each implementing type gives it, or takes the default *)
extend          = "extend" namedType [ ":" type { "," type } ] "{" { attributes [ "private" ] ( function | [ "static" ] property | const ) } "}" ;
                  (* a trait's or extend block's property has a "get" alone, or a trait's "{ get; set; }" *)
typeParameters  = "<" typeParameter { "," typeParameter } [ "," ] ">" ;
typeParameter   = IDENT [ ":" type { "+" type } ] ;           (* bounds must be traits *)
parameters      = parameter { "," parameter } [ "," ] ;
parameter       = attributes [ "params" ] IDENT ":" type [ "=" expression ] ;   (* a default: a constant, or null for an optional; "params": a function's last, an array *)
type            = ( namedType | functionType | tupleType ) { "?" | "[" { "," } "]" } ;   (* T? is Option<T>; int[] an array, int[,] 2-D *)
functionType    = "(" [ type { "," type } [ "," ] ] ")" "=>" type ;   (* (int) => bool is Func<int, bool> *)
tupleType       = "(" tupleElement "," tupleElement { "," tupleElement } ")" ;
tupleElement    = [ IDENT ":" ] type ;                        (* (x: int, y: int) *)
namedType       = qualifiedName [ "<" type { "," type } [ "," ] ">" ] ;   (* e.g. System.Text.StringBuilder, List<int> *)

block           = "{" { statement } [ expression ] "}" ;      (* final expression = block's value *)
statement       = variableDecl | const | [ IDENT ":" ] ( while | for ) | return | try | using | lock | defer | yield   (* "outer: for …" labels a loop *)
                | "break" [ IDENT ] ";" | "continue" [ IDENT ] ";"   (* the label of a loop around this one *)
                | blockLike [ ";" ] | expression ";" | ";" | pluginStatement | localFunction ;
localFunction   = function ;                                  (* indented: an `fn` starting a line is taken to be the next top-level function *)
blockLike       = if | match | block | (* an expression ending with a trailingClosure *) ;   (* ends at its '}', no ';' needed *)
pluginStatement = KEYWORD … ;                                 (* a plugin's syntax: see plugins.md *)
variableDecl    = ( "let" | "mut" ) ( IDENT [ ":" type ] | designation ) "=" expression ";"
                | "let" pattern "=" expression "else" block [ ";" ] ;   (* let ... else: the pattern starts with "[" or a name followed by "(", "." or "{" *)
designation     = "(" ( IDENT | designation ) "," ( IDENT | designation ) { "," ( IDENT | designation ) } ")" ;   (* "_" discards *)
while           = "while" expression block ;
for             = [ "await" ] "for" ( IDENT | designation ) "in" expression [ "by" expression ] block ;   (* a range, anything enumerable, or with await an IAsyncEnumerable; "by", a range's step, is a keyword only there *)
try             = "try" block { catch } [ "finally" block ] ;   (* at least one catch or a finally *)
catch           = "catch" [ "(" IDENT [ ":" type ] ")" ] block ;   (* no type: any exception *)
defer           = "defer" ( block [ ";" ] | expression ";" ) ;   (* runs when the enclosing block ends *)
return          = "return" [ expression ] ";" ;
yield           = "yield" ( "return" expression | "break" ) ";" ;   (* makes the function an iterator *)
using           = [ "await" ] "using" ( "let" | "mut" ) IDENT [ ":" type ] "=" expression ";"   (* disposed at the end of the block *)
                | "using" "(" [ ( "let" | "mut" ) IDENT [ ":" type ] "=" ] expression ")" block ;
lock            = "lock" expression block ;                  (* one thread at a time; "lock" is a keyword only starting a statement *)

expression      = assignment ;
assignment      = conditional [ assignOp assignment ] ;
assignOp        = "=" | "+=" | "-=" | "*=" | "/=" | "%=" | "&=" | "|=" | "^=" | "<<=" | ">>=" | "??=" ;
conditional     = binary [ "?" expression ":" conditional ] ;  (* if binary { expression } else { conditional } *)
binary          = unary { binaryOp unary | "is" pattern } ;   (* precedence table below *)
unary           = ( "-" | "!" | "~" | "await" ) unary | "(" type ")" unary | postfix ;   (* a cast, by C#'s rule; see below *)
postfix         = primary { "(" [ arguments ] ")" [ trailingClosure | initializer ] | "[" arguments "]" | "." IDENT [ typeArguments ] | "?" | "?." IDENT postfix }
                | ( IDENT | postfix "." IDENT ) trailingClosure ;
                                                              (* after "?." the rest of the chain is skipped on None *)
initializer     = "{" [ memberInit { "," memberInit } [ "," ] ] "}" ;   (* Window() { Title: "x" }: after a constructor call *)
memberInit      = IDENT ":" ( initializer | "{" element { "," element } [ "," ] "}" | expression ) ;   (* Font: { Size: 12 }, Items: { "a" } *)
element         = expression | "{" expression { "," expression } [ "," ] "}" ;   (* { "key", 1 }: Add's arguments *)
trailingClosure = "{" [ ( IDENT | "(" [ lambdaParam { "," lambdaParam } [ "," ] ] ")" ) "=>" ] { statement } [ expression ] "}" ;
                                                              (* the call's last argument; not in an if/while/for/match/requires head *)
arguments       = argument { "," argument } [ "," ] ;
argument        = [ IDENT ":" ] ( expression | "out" [ "let" | "mut" ] IDENT | "ref" expression ) ;   (* name: a named argument; out and ref: only for .NET out and ref parameters *)
primary         = INT | DOUBLE | CHAR | STRING | "true" | "false" | "null" | IDENT [ typeArguments ] | "this"
                | "(" expression ")" | tuple | block | if | match | lambda | collection | recordSpread | "throw" expression
                | "typeof" "(" ( type | name "<" { "," } ">" ) ")" | "nameof" "(" expression ")"    (* keywords only before "(", as in C# *)
                | markup | REGEX ;                              (* REGEX: re"…", raw; see Regex literals *)
markup          = [ "<!doctype" TEXT ">" ] element ;             (* where an expression starts; see Markup *)
element         = "<" NAME { attribute } ( "/>" | ">" { TEXT | element | hole } "</" NAME ">" ) | "<>" { TEXT | element | hole } "</>" ;
attribute       = NAME [ "=" ( '"' TEXT '"' | "'" TEXT "'" | hole ) ] ;
hole            = "{" [ expression [ ":" FORMAT ] | "for" ( IDENT | parenthesizedDesignation ) "in" expression block ] "}" ;
index           = postfix "[" ( expression { "," expression } | "^" expression | sliceRange ) "]" ;
sliceRange      = [ indexEnd ] ( ".." | "..<" ) [ indexEnd ] ;   (* ".." includes its end, "..<" excludes it; "..<" needs one *)
indexEnd        = [ "^" ] expression ;                          (* "^n": counting from the end *)
recordSpread    = "{" "..." expression { "," IDENT { "." IDENT | "[" expression "]" } [ ":" expression ] } [ "," ] "}" ;   (* { ...p, y: 5, height, address.city: "Leeds", cells[i].worker: "a" } *)
typeArguments   = "<" type { "," type } ">" ;               (* only where C#'s rule allows; see below *)
tuple           = "(" [ IDENT ":" ] expression "," [ IDENT ":" ] expression { "," [ IDENT ":" ] expression } ")" ;
lambda          = [ "async" ] ( IDENT | "(" [ lambdaParam { "," lambdaParam } [ "," ] ] ")" ) "=>" ( block | expression ) ;
lambdaParam     = attributes IDENT [ ":" type ] ;             (* types may come from the expected function type *)
collection      = "[" [ element { "," element } [ "," ] ] "]" ;
element         = "..." expression | expression [ ":" expression ] ;   (* ...xs spreads a sequence: [0, ...xs]; "a": 1 makes a dictionary *)
if              = "if" expression block [ "else" ( block | if ) ] ;

match           = "match" expression "{" { arm ( "," | (* optional after a blockLike body *) ) } "}" ;
arm             = pattern [ "if" expression ] "=>" armBody ;
armBody         = expression | "return" [ expression ] | "break" [ IDENT ] | "continue" [ IDENT ] ;

pattern         = andPattern { "|" andPattern } ;
andPattern      = notPattern { "and" notPattern } ;           (* "and" is a keyword only after a pattern *)
notPattern      = "not" notPattern | primaryPattern ;         (* "not" is a keyword only before a pattern *)
primaryPattern  = "_"                                         (* wildcard *)
                | "null"                                      (* None *)
                | "(" pattern ")"                             (* grouping: not (A | B) *)
                | "(" pattern "," pattern { "," pattern } ")"     (* tuple *)
                | IDENT                                       (* fieldless variant, else a binding *)
                | ( IDENT | "_" ) ":" type                     (* type test: c: Circle *)
                | { IDENT "." } IDENT [ "(" [ pattern { "," pattern } [ "," ] ] ")" ]   (* variant / record, perhaps qualified: Shape.Circle(r), Library.Loans.LoanError.UnknownBook(c) *)
                | [ { IDENT "." } IDENT ] properties                      (* property pattern *)
                | "[" [ listElement { "," listElement } [ "," ] ] "]"     (* list pattern *)
                | ( "<" | "<=" | ">" | ">=" ) constantPattern              (* relational pattern *)
                | REGEX [ "(" [ IDENT { "," IDENT } [ "," ] ] ")" ]       (* regex: its named groups; only a whole pattern *)
                | constantPattern [ ( ".." | "..<" ) constantPattern ] ;
properties      = "{" [ IDENT ":" pattern { "," IDENT ":" pattern } [ "," ] ] "}" ;
listElement     = pattern | "..." [ IDENT ] ;
constantPattern = literalPattern | IDENT { "." IDENT } ;      (* a literal, or a const's name: Max, Limits.Max, Shop.Limits.Max *)
literalPattern  = [ "-" ] ( INT | DOUBLE ) | CHAR | STRING | "true" | "false" ;
```

### Operator precedence (highest first)

| Level | Operators | Associativity |
|---|---|---|
| 15 | postfix `()` `[]` `.` `?.` `?` | left |
| 14 | unary `-` `!` `~` | prefix |
| 13 | `*` `/` `%` | left |
| 12 | `+` `-` | left |
| 11 | `<<` `>>` | left |
| 10 | `\|>` `?>` | left |
| 9 | `<` `<=` `>` `>=` `is` | left |
| 8 | `==` `!=` | left |
| 7 | `&` | left |
| 6 | `^` | left |
| 5 | `\|` | left |
| 4 | `&&` | left |
| 3 | `\|\|` | left |
| 2 | `??` | right |
| 1 | `..` `..<` | left (only valid in `for`) |
| — | `? :` (parsed between `..` and assignment) | right |
| 0 | `=` `+=` `-=` `*=` `/=` `%=` `&=` `\|=` `^=` `<<=` `>>=` `??=` | right |

The table lives in [SyntaxFacts.cs](../src/Piper.Compiler/Syntax/SyntaxFacts.cs); changing a
number there is all it takes to change precedence. Apart from the pipes, the order is C#'s, so `a & b == c` is
`a & (b == c)` as it is there.

**`>>` is two tokens.** The lexer never makes a `>>` token, so `List<List<int>>` still closes both lists; the
parser reads two `>`s with nothing between them as a shift, and `>` then `>=` as `>>=`, much as Roslyn does.

**Type arguments or less-than?** As in C#, a `<` after a name starts type arguments only if the tokens up to the
matching `>` can be types and the token after it is one of `( ) ] } : ; , . ?. ? == != | && || |> [`. So
`parse<int>(s)` and `List<int>()` are generic, `a < b && c > d` is two comparisons, and `f(a < b, c > (d))` is a
generic call `a<b, c>(d)`, as in C#.

### Lexical structure

- **Identifiers:** ASCII letters, digits and `_`, not starting with a digit.
- **Reserved words:** `requires` is a keyword only after a signature, but can't be a name anywhere. `const operator test where type newtype impl module import self base public internal protected sealed abstract override virtual class struct interface` aren't keywords yet but may become ones, so they can't be used as names (of variables, parameters, fields, functions or types). `class`, `abstract`, `sealed`, `virtual`, `override`, `protected` and `base` are used by [classes](#classes), `type` by [type aliases](#type-aliases), `newtype` by [newtypes](#newtypes), `const` by [constants](#constants), and `struct` by [record structs](#types), and still can't be names. `lock`, `event`, `params`, `typeof` and `nameof` are keywords only where they start their constructs, so they can be names elsewhere. `prop`, `get`, `set`, `init` and `value` are keywords only where properties use them, and `not` and `and` only in [patterns](#pattern-matching) (`not` before a pattern, `and` after one), so they can be names elsewhere. They can still follow a dot, to reach a .NET member of that name.
- **Keywords:** `fn let mut if else while for in return break continue record enum match trait extend static this null is namespace using private try catch finally defer throw out true false`; `async`, `await`, `yield` and `ref`, which are contextual as in C# (still usable as names); and the builtin type names `int long double bool string char object byte sbyte short ushort uint ulong float decimal unit`.
- **Comments:** `// line` and `/* block */`. Block comments nest. `///` lines directly above a declaration, method, parameter, field or enum variant are its documentation: the editor shows it, and the generated C# carries it as XML documentation (`piper build --exe` and `--library` also write the `.xml` file), and `piper doc` writes it into the program's API pages (see [API documentation](#api-documentation-piper-doc)).
- **Integers:** `42`, `1_000_000`, `0xFF`, `0b1010`. Suffixes as in C#: `L` long (`3_000_000_000L`), `U` uint (or ulong if it doesn't fit), `UL` ulong. An unsuffixed literal must fit in int (C# would make a larger one a uint or long; Piper asks for the suffix); as in C#, `-2147483648` and `-9223372036854775808L` are allowed too.
- **Doubles:** `1.5`, `2e3`, `2.5E-1`. A digit is required after the `.`, so `0..10` is a range. Suffixes `F` (float), `D` (double) and `M` (decimal) work on any decimal number: `1.5f`, `19.99m`, `2m`.
- **Durations:** `500ms`, `30s`, `1.5s`, `5min`, `2h`, `1day`, `7days` are `TimeSpan`s (see [Durations](#durations)).
  The unit follows the number directly. C#'s suffixes keep their meaning, so `5m` is a decimal and `1d` a double.
- **Chars:** `'a'`, `'\n'`, `'\u00e9'`, with the same escapes as strings. A char is one UTF-16 code unit, so
  `'\u{1F99C}'`, two of them, is an error.
- **Strings:** `"..."`, with escapes `\n \t \r \0 \\ \" \' \{ \} \u{1F99C}`, and C#'s `\u00e9` (exactly four hex
  digits, one UTF-16 code unit) and `\U0001F99C` (exactly eight, a code point).
- **Raw strings:** as in C# 11, ```"""…"""``` (three or more quotes) has no escapes, so quotes and braces are literal. A multi-line raw string starts on the line after the opening quotes and ends on the line before the closing ones, whose indentation is removed from every line; line breaks are always `\n`.
- **Interpolated raw strings:** ```$"""…{x}…"""``` interpolates, as in C#. The number of `$` is how many braces open a hole, so with ```$$"""…"""``` a single brace is text and `{{x}}` is a hole, which suits JSON: ```$$"""{"name": "{{name}}"}"""```. More `$` than that work the same way. Only a raw string can start with more than one `$`.
- **Interpolation:** as in C#, a `$"…"` string interpolates `{expression}`, for example `$"sum={a + b}"`; in a plain string, braces are just text (`"/users/{id}"`). In a `$` string, `{{` and `}}` (or `\{` and `\}`) are literal braces. As in C#, an alignment and a format can follow the expression: `$"{price:C}"`, `$"{date:yyyy-MM-dd}"`, `$"{name,-10}"`, `$"{total,8:F2}"`. A `,` or `:` inside brackets (a named tuple element, a lambda's parameter type) is part of the expression.

## Semantics

### Types

The builtin types are C#'s, with C#'s names: `int`, `long`, `double`, `bool`, `string`, `char`, `object`, and the other numeric
types `byte`, `sbyte`, `short`, `ushort`, `uint`, `ulong`, `float` and `decimal`. As in C# they're keywords, so they can't name
anything else, and .NET's names for them (`String`, `Int32` with `using System;`) are the same types. The one addition is
`unit`, the type of expressions evaluated only for their effect, which is written as C# `void`.
- **Records:** `record Point(x: int, y: int);` declares an immutable value type with value equality. Construct one with `Point(1, 2)` and read fields with `p.x`. To change fields, copy with a spread, as in TypeScript: `{ ...p, y: 5 }` is `p` with `y` replaced, and a field written alone takes the variable of that name (`{ ...p, height }`). A path changes a field of a record within the record: `{ ...order, address.city: "Leeds" }` is `{ ...order, address: { ...order.address, city: "Leeds" } }`, and updates along one path share a copy (`address.city` and `address.street` copy `address` once). The source is evaluated once. Each field on the path must be a record, not an optional one (PIP0516), and a path needs a value (PIP0515); setting a field both whole and through a path is setting it twice (PIP0308). A path can go through an item of an immutable collection: `{ ...board, cells[i].worker: "a", workers[name].current: i, grid[r][c]: 0 }` is `cells: board.cells.SetItem(i, { ...board.cells[i], worker: "a" })`, and so on. Each key is evaluated once, updates of one item (by the same key, as written) share a copy of it, and each item is read from the collection as the spread found it. The collection needs an indexer and a `SetItem` that gives a changed copy, as `ImmutableList`, `ImmutableArray` and `ImmutableDictionary` have; a `List` or an array is changed in place, so it can't be (PIP0420).
- **Record structs:** `record struct Vec(x: double, y: double);` is a record that's a value type, C#'s `readonly record struct`: it's copied rather than shared, and making one allocates nothing, which suits small values made often (vectors, money, coordinates). Everything else is as for a record: value equality, spreads, patterns, `extend` methods, operators, traits, invariants and JSON.
  - **No holding itself:** a struct holds its fields inline, so a record struct can't hold itself, directly or through an optional, a tuple, a `Result` or another record struct (PIP0394). A `record` or enum in between holds a reference, so `record struct Leaf(parent: Tree?)` with `enum Tree { Node(leaves: Leaf[]), … }` is fine.
  - **Arrays:** `Vec[3]` makes an array of all-zero values when every field's default is a valid value (numbers, bools, optionals, other such structs) and the record has no invariants, which zeros would skip. Otherwise it's an error (PIP0288), as for `string[3]`.
  - **Not lockable:** like other values, a record struct can't be the target of `lock` (PIP0383).
  - **As a trait:** converting one to a trait (`let s: Shape = size;`) boxes it, as converting a C# struct to an interface does.
- **Implicit conversions:** C#'s implicit numeric conversions, which never lose magnitude: int → long → float → double, byte → int, char → int, int → decimal and so on. Narrowing needs a cast. As in C#, a constant that fits converts implicitly to a smaller integer type: `let b: byte = 200;`, `stream.WriteByte(7)`.
- **Arithmetic:** C#'s numeric promotion: mixed operands are converted to the wider type, so `1 + 2.5` is a double, and anything smaller than int is done as int, so `byte + byte` is an int and `'a' + 1` is 98. decimal doesn't mix with float or double, nor ulong with signed types, without a cast. `/` on integers truncates. `b += 1` on a byte works, as in C#.
- **Bitwise operators:** `&`, `|`, `^`, `~`, `<<` and `>>`, and their assignments `&=`, `|=`, `^=`, `<<=` and `>>=`, as in C#.
  - **On integers and chars,** the operands are promoted as for arithmetic, so `b & 0x0F` on a byte is an int; `b &= 0x0F` still works, as `b += 1` does.
  - **Shifts:** the count is an int (or converts to one), and only the shifted value is promoted: `1L << 40` is a long, `b << 2` on a byte an int. As in C#, the count is masked to the value's size, and `>>` keeps a signed value's sign.
  - **On bools,** `&`, `|` and `^` are logical operators that always evaluate both sides (`&&` and `||` stop early).
  - **On .NET enums,** `&`, `|`, `^` and `~` combine values as flags: `FileAttributes.ReadOnly | FileAttributes.Hidden`, `attributes &= ~FileAttributes.ReadOnly`. Both sides must be the same enum. Piper's own enums are sum types, so they have no flags.
  - **.NET types' own operators** are used too, as C#'s `op_BitwiseAnd`, `op_LeftShift` and so on: `BigInteger.Pow(2, 70) >> 60`.
  - **Constants fold,** so `let mask: byte = 0x0F | 0x30;` fits a byte.
- **Casts:** `(int)2.7` is 2, `(byte)300` wraps to 44 (unless it's a constant, when it's an error), `(char)65` is `'A'`, as in C#. A .NET enum casts to and from a number, and to another enum: `(int)response.StatusCode`, `(DayOfWeek)3`. Casts also go from a trait, `object`, a base class or a .NET base type to something more specific (throwing `InvalidCastException` if the value isn't one). As in C#, `(T)` is a cast only if the token after it can start an operand (an identifier, literal, `(`, `!`, …), so `(a) - b` is a subtraction.
- **Never:** the internal type of a block that always returns, breaks or continues. It fits wherever any type is expected, so `let x = if ok { 1 } else { return; };` type-checks.
- **Overflow:** integer arithmetic wraps around on overflow, as in C#'s default (unchecked) context: with `let max = int.MaxValue;`, `max + 1 == int.MinValue`. Constant expressions are checked, as in C#: `int.MaxValue + 1`, `(byte)300` and `1 / 0` are compile errors.
- **Tuples and arrays:** `(int, string)` is a tuple and `int[]` an array, both as in C#; see [Tuples](#tuples-and-deconstruction) and [Collections](#collections).

### Enums

An enum is a sum type: each value is exactly one of its variants, and a variant may carry fields.

```piper
enum Shape {
    Circle(radius: double),
    Rect(width: double, height: double),
    Empty,
}

let c = Shape.Circle(2.0);   // variants with fields are called like functions
let e = Shape.Empty;         // fieldless variants are written without parentheses
```

- **Variants are not types.** `Shape.Circle(2.0)` has type `Shape`.
- **Enums can be recursive**, e.g. `enum Expr { Num(value: int), Add(left: Expr, right: Expr) }`.
- **Values compare structurally** with `==`.
- **The only way to look inside a value is `match`.** There is no field access on enum values.
- **Names:** every value has its variant's `Name`: `Shape.Circle(2.0).Name` is `"Circle"`.
- **Listing and parsing:** an enum whose variants have no fields lists them in order with `Values` and finds one by
  name with `Parse`, which is None for a name that isn't one. This is for statuses read from a query string, a file or
  the command line:

  ```piper
  enum Light { Red, Amber, Green }

  Light.Values               // [Red, Amber, Green]
  Light.Parse("Amber")       // Some(Amber)
  Light.Parse("Blue")        // None
  ```

  They're written for each enum as an `extend` block would be, so an enum's own `extend` can define its own instead.
  They aren't in JSON: a variant is written as its kind and its fields. A variant prints as its fields:
  `Rect { width = 2, height = 3 }`.
- **String enums:** each variant of a fieldless enum can name the text that stands for it. The text is what `ToString`
  and markup attributes write, what JSON reads and writes, and what `Parse` looks for. In code, the variants are still
  checked and matched like any enum's.

  ```piper
  enum Swap { InnerHtml = "innerHTML", OuterHtml = "outerHTML", None = "none" }

  $"{Swap.OuterHtml}"        // "outerHTML"
  Swap.OuterHtml.Name        // "OuterHtml"
  Swap.Parse("innerHTML")    // Some(InnerHtml)
  Swap.Parse("InnerHtml")    // None
  ```

  It's every variant or none. Variants with fields and generic enums can't have texts, and two variants can't share
  one, since JSON and `Parse` couldn't tell them apart (PIP0517).

### Pattern matching

`match` tests a value against each arm's pattern in order and evaluates the first arm that matches.
Like `if`, it is an expression.

```piper
fn Area(s: Shape) => double = match s {
    Circle(r) => 3.14159 * r * r,
    Rect(w, h) if w == h => w * w,      // a guard
    Rect(w, h) => w * h,
    Empty => 0.0,
};
```

| Pattern | Matches |
|---|---|
| `_` | anything |
| `name` | anything, binding it to `name` (immutable) |
| `Circle(p)`, `Shape.Circle(p)`, `Library.Loans.LoanError.UnknownBook(code)` | that variant, matching its fields against the sub-patterns; the enum can be named through its namespace, and a record too (`Geometry.Point(x, y)`) |
| `Empty`, `Shape.Empty` | a fieldless variant; a bare name is a variant if the matched enum has one by that name, otherwise a binding |
| `Point(x, 0)` | a record, deconstructed positionally |
| `c: Circle`, `s: string`, `_: Circle` | a type test, as C#'s `shape is Circle c`: a value of that type, bound to the name as one (unless it's `_`). The matched value must be able to hold one: of a base class, a trait or interface the type implements, or `object`. Other values fall through, so a match needs a later arm for them |
| `Point(x, y)`, `Message.Add(n)` on an `object`, trait or interface | a type test, as C#'s `o is Point(var x, var y)`: a value of that record or variant (of a non-generic type that the matched type can hold), deconstructed. A match on such a value needs a `_` arm |
| `42`, `-1`, `2.5`, `'c'`, `"text"`, `true` | that literal; an int literal also matches long and double values |
| `MaxRetries`, `Limits.Max`, `< Max`, `Low..High` | a [constant](#constants)'s value, or a comparison or range with one; a bare name is a constant if one is in scope, otherwise a binding |
| `1..10`, `0..<10`, `'a'..'z'` | a range of integer or char values; `..` includes the end, as in Swift, and `..<` stops before it |
| `30s`, `< 100ms`, `100ms..<1s` | a duration, compared with a `TimeSpan` as numbers are (a match on durations can be exhaustive without `_`: `< 0s`, `0s`, `> 0s`) |
| `p1 \| p2` | either pattern; alternatives can bind variables if every one binds the same names with the same types, in a match arm (`Click(x, y) \| Touch(x, y) => …`) or an `is` test (`if s is Circle(r) \| Ring(r, _) { … }`) |
| `p1 and p2` | both patterns: `>= 1 and <= 9`, `[first, ...] and [_, second, ...]`; binds tighter than `\|`, as C#'s `and` does than `or`, and either side can bind variables |
| `not p` | anything `p` doesn't match: `not null`, `not (Red \| Green)`, `not >= 0`. It can't bind variables, as it matches only when `p` fails |
| `(p)` | `p`, for grouping: `not (1 \| 2)`. With a comma it's a tuple pattern |
| `< 0`, `>= 90.0`, `<= 'z'` | a number or char compared with a constant |
| `Point { x: 0 }`, `Circle { radius: r }`, `{ y: 0 }` | a record or variant by field name; fields it doesn't name match anything. Without a type name it matches the value's own type |
| `{ Length: > 5 }` | a .NET value by its properties and fields |
| `[]`, `[x]`, `[first, ...rest]`, `[_, ..., last]` | an array, string, `List` or other .NET collection by its elements; `...` matches any number of them, and `...rest` binds them |

Patterns nest to any depth, e.g. `Add(Num(0), x)` or `[{ x: 0 }, ...]`.

- **List patterns** work on arrays, strings, `List<T>` and any .NET type with a `Count` (or `Length`) and an `int` indexer, as in C#. `...rest` binds the elements between the patterns before and after it, as a value of the matched type (an array, string or `List`); other collections can only use `...` alone. A list pattern has at most one `...`.
- **Property patterns** on a record or variant are another way of writing a constructor pattern: `Point { x: 0 }` is `Point(0, _)`, so they count towards exhaustiveness the same way. On a .NET type, the names are its properties and fields, as you'd read them (`text is { Length: 0 }`); a member that can be null, which Piper reads as an optional, can't be matched this way. `{}` matches any value, since Piper values aren't null.
- **Relational patterns** compare with a literal of the matched type, as C#'s do. On integers and chars they're ranges as far as exhaustiveness goes: `< 0`, `0` and `> 0` cover every `int`, and `< 128` with `128..255` every `byte`.

- **Exhaustiveness:** a match must handle every possible value, or it is a compile error that names a missing case, e.g. `'Shape.Rect(_, _)' is not covered` or, for a list, `'[_, _, ...]' is not covered`. Integer and char values are covered by literals and ranges together, so `match b { 0..127 => …, 128..255 => … }` on a byte needs no wildcard; strings and doubles always need one.
  - Enums, records and bool are checked exactly.
  - int, string and the other types with unlimited values need a final `_` or binding arm.
  - Guarded arms don't count towards coverage.
  - `not` and `and` count as what they mean: `not Blue` covers the other variants, `not null` is `Some(_)`, `not (0..9)` the integers below 0 and above 9, and `>= 0 and <= 9` is `0..9`. So `match c { not Blue => …, Blue => … }` and `match o { not null => …, null => … }` need no `_`. Where the meaning can't be worked out (`not "x"`, two list patterns joined by `and`), the pattern covers nothing as far as exhaustiveness goes.
  - A `not` or `and` pattern that nothing matches, such as `>= 0 and < 0` or `not _`, is an error (PIP0393), as it is in C#.
- **Unreachable arms:** an arm that can never match, because earlier unguarded arms cover everything it would, is a warning. That includes overlapping literals and ranges: `3` after `1..5`. A misspelled variant name usually shows up this way: it becomes a binding that matches everything, so every later arm is unreachable.
- **Arm types:** the match's type is the arms' common type, unified as for `if`.
- **Jumps in arms:** an arm may also be `return …`, `break` or `continue`. These have type Never and jump out of the enclosing function or loop.
- **Guards:** guards are bool expressions evaluated after the pattern matches, with its bindings in scope. A guard can be any bool expression, including a block with statements, a `match`, or `?` (which returns from the function, as anywhere else). It runs only for values the pattern matched.

### Generics

Records, enums, functions and methods can take type parameters.

```piper
record Pair<A, B>(first: A, second: B);
enum Option<T> { Some(value: T), None }

fn Swap<A, B>(p: Pair<A, B>) => Pair<B, A> = Pair(p.second, p.first);
```

- **Inferred type arguments:** type arguments are usually inferred from the arguments, e.g. `Pair(1, "one")` is a `Pair<int, string>`.
  An argument with no type of its own (`None`, `Ok(…)`, `Err(…)`, `null`, `[]`) takes it from the others, wherever it
  comes: in `fn Same<T>(a: T, b: T)`, `Same(None, Some(3))` and `Same(Ok(1), Parse(text))` are both at the other
  argument's type, as is `AssertEqual(Ok(42), Parse("42"))`.
- **Explicit type arguments:** they can also be written, as in C#: `Empty<string>()`, `Identity<long>(1)`, `Pair<long, string>(1, "x")`, `Option<int>.None`, `Stack<int>.Empty()`.
- **The expected type helps.** When the arguments don't settle a type argument, the expected type does: `let x: Option<int> = Option.None;` or `fn F() => Option<int> = Option.None;`. If neither settles it, you get an error asking for a type annotation.
- **Numeric widening applies:** `let p: Pair<long, double> = Pair(1, 2);` converts the arguments.
- **Bounds:** `fn Largest<T: Shape>(a: T, b: T) => T` requires `T` to implement the `Shape` trait, so `a.Area()` can be called. Write several bounds as `T: A + B`. Bounds are checked wherever a type is instantiated.
- **Equality on type parameters:** `==` compares by value (`Equals`), on type parameters and trait-typed values too.
- **Exhaustiveness sees through type arguments:** `match o { Some(true) => …, None => … }` on an `Option<bool>` reports `'Option.Some(false)' is not covered`.

### Traits

A trait is a named set of methods, like a Rust trait or a Swift protocol. A method without a body must be
implemented; a method with a body is a default that implementers may override.

```piper
trait Shape {
    fn Area() => double;
    fn Describe() => string = $"area {this.Area()}";
}

record Circle(radius: double);

extend Circle: Shape {
    fn Area() => double = 3.14159 * this.radius * this.radius;
}
```

- **Implementing a trait:** `extend Type: Trait1, Trait2 { … }` declares that a record or enum implements traits. Every required method must be present, with exactly the trait's signature.
- **Bare names in defaults:** a trait's methods (and those an `extend Trait` block adds) name its other instance methods and properties, and those it inherits, bare: `fn Describe() => string = $"{Label}: {Area()}"` means `this.Label` and `this.Area()`.
- **Properties:** a trait can declare read-only properties, required (`prop Area => double;`) or with a default (`prop Label => string = "shape";`). A record or enum implements them in its `extend` block (`prop Area => double = …;`), a builtin or .NET type likewise, and a class with a property of the same name and type, or a public field or automatic property. They're read like fields, `shape.Area`, also through a bound `T: Shape`. C# sees them as interface properties.
  - **Settable:** `prop Name => string { get; set; }` requires a property that can be set, through the trait (`pet.Name = "Rex"`) or a bound `T: Named`. Only a class can implement one, with a public property of the same type and a public `set` (an automatic property, `{ get; set; }`, or a `public mut` field), since nothing else has somewhere to store the value; a trait can't give one a default for the same reason. `pet.Name += "!"` works through a name; through another expression, which it would evaluate twice, it's an error.
  - **Static:** `static prop Zero => T;` (or with a default, `static prop Label => string = "zeroed";`) is a static abstract (or virtual) property, implemented as static methods are (`static prop Zero => Money = Money(0);`) and read through a bound, `T.Zero`, or on an implementing type, `Money.Zero`. It can only be read.
- **Constants:** `const Symbol: string;` (or with a default, `const Max: int = 10;`) is a value each implementing type gives with a [constant](#constants) of its own, in its `extend` block or class, or takes the default from: `extend Metre: Unit { const Symbol = "m"; }`. Generic code reads it through a bound, `T.Symbol`, and code that knows the type by its name, `Metre.Symbol`.

  ```piper
  trait Unit {
      const Symbol: string;
      const Scale: double = 1.0;
  }

  record Kilometre(value: double);
  extend Kilometre: Unit {
      const Symbol = "km";
      const Scale = 1000.0;
  }

  fn Label<T: Unit>(amount: double) => string = $"{amount}{T.Symbol} = {amount * T.Scale}m";
  ```

  The trait states the type, since each type gives its own value, and it must be one a constant can have; the default must be a constant. A type that gives none, without a default, doesn't implement the trait (PIP0245), and one of the wrong type is an error (PIP0202). Like a static property, it makes the trait usable only as a bound, not as a value's type (PIP0319), and only a type declared in Piper can give one, since only those can have constants. It's read as the program runs, through the bound, so unlike a constant it can't be a pattern or an attribute argument. In C# it's a `static abstract` (or `static virtual`) property, and the implementing type's constant is its static property.
- **Traits as types:** a trait is also a type. A `Circle` converts implicitly to `Shape`, and calls through a `Shape` value dispatch dynamically.
- **Traits as bounds:** a type parameter bound by a trait gets static dispatch.
- **Using the expected type:** when an `if` or `match` produces different types that all implement the expected trait, the trait is used, e.g. `let s: Shape = if c { circle } else { rect };`.
- **Generic traits:** a trait can take type parameters, as `trait Convert<T> { fn Convert() => T; }`, implemented as `extend Celsius: Convert<string>` and used as a bound (`T: Convert<int>`) or a type (`List<Convert<string>>`). A generic type can implement one in terms of its own type parameters: `extend Box: Convert<T>`. A type implements each generic trait once, since its methods can't be overloaded: not both `Convert<string>` and `Convert<int>`.
- **Referring to the implementing type:** as in C# (`IComparable<T>`, `INumber<TSelf>`), a trait takes the implementing type as a type parameter bounded by the trait itself, and implementers name themselves: `trait Comparable<T: Comparable<T>> { fn CompareTo(other: T) => int; }` with `extend Money: Comparable<Money>`, and `fn Largest<T: Comparable<T>>(items: List<T>) => T`.
- **Inheritance:** `trait Person: Named, Aged { … }` builds on other traits (generic ones too: `trait Ordered<T>: Equatable<T>`). A child trait's defaults can call its parents' methods. Implementing `Person` means implementing `Named` and `Aged` as well, in the same `extend` block or separate ones. A `Person` converts to `Named`, and a bound `T: Person` gives `T` its parents' methods.
  - **Overriding:** a child trait can give an inherited method a new default by declaring it with a body and the same signature: `trait Formal: Named { fn Greet() => string = $"Good day, {this.Name()}"; }`. A required method gets a default the same way. Calls through `Named` use the most specific default, so a `Judge` that implements `Formal` greets formally wherever it is used. Static methods can't be overridden, and declaring an inherited method without a body is an error.
  - **Ambiguity:** two parents can't both declare a method with the same name. If two unrelated parents override the same method, a trait or type that inherits both must override it again, as in C#.
- **Generic methods:** a trait method can take type parameters of its own, `fn MapAll<U>(f: (T) => U) => List<U>;`. An implementation has as many type parameters, with the same bounds, under any names: `fn MapAll<R>(f: (int) => R) => List<R>`.
- **Adding methods to a trait:** `extend Named { fn Shout() => string = this.Greet().ToUpper(); }` adds default methods to a trait, including one declared in another file or namespace, and every implementer gets them. They must have bodies and can't be static or private, and the block can't make the trait implement other traits (list parents in its declaration).
- **.NET interfaces:** `extend` can implement a .NET interface too, and one can be a bound. Each method of `extend Money: IComparable<Money> { fn CompareTo(other: Money?) => int = … }` has the interface's signature as Piper sees it: a parameter or result .NET marks as possibly null is an Option, as when calling .NET. Then `wallet.Sort()` uses it, `using let c = Connection(…)` works for an `IDisposable`, and the record passes wherever .NET expects the interface (`words.Sort(ByLength())` for an `IComparer<string>`). `fn Largest<T: IComparable<T>>(items: List<T>)` accepts Piper types that implement it and .NET types such as `int` and `string`, and calls `a.CompareTo(b)` on them. Only interfaces made of instance methods (no properties, events, static or generic methods, or ref and out parameters) can be implemented, except that a class can also implement an interface's properties and events with its own (see [Classes](#classes)).
  - **Comparison operators:** a type that implements `IComparable<T>` for itself (`extend Version: IComparable<Version>`, or a class listing it) has `<`, `<=`, `>` and `>=`, which call its `CompareTo`. They're C# operators, so C# code can use them too, and sorting, `Max` and `Order` use the same `CompareTo`.
  - **Sequences:** a record, enum or class can implement `IEnumerable<T>` with one method, an iterator: `fn GetEnumerator() => IEnumerator<int> { … yield return i; … }`. Piper supplies the non-generic `IEnumerable.GetEnumerator` that C# also requires. The type then works with `for`, LINQ (`countdown.Where(n => n > 2)`) and anything that takes a sequence (`string.Join`, `List<int>(countdown)`).
- **Static methods:** `static fn Empty() => T;` in a trait is a C# static abstract member, and one with a body a default (`static virtual`). Implementers write `static fn Empty() => Total = …`. They are called through a type parameter bounded by the trait, as in C#: `fn Concat<T: Monoid<T>>(items: List<T>) => T { mut result = T.Empty(); … }`. They can also be called on a type that implements the trait, including a default it doesn't override (`Total.Describe()`), but not on the trait itself. Records, enums, builtin types and classes (`class Bag: Monoid<Bag> { static fn Empty() => Bag = …; }`) can implement them. A trait with static methods or properties can only be a bound, not the type of a value.
- **Builtin, .NET and runtime types implement traits too:** `extend int: Shape { fn Area() => double = … }`, and likewise `string`, `StringBuilder` or `Option` (`extend Option: Convert<string> { … }`). They get the trait's defaults (`3.Describe()`), convert to the trait (`let shapes: List<Shape> = [Circle(1.0), 2, 3];`), cast back from it (`(int)s`), and satisfy bounds (`Total([1, 2, 3])` for `fn Total<T: Shape>(items: List<T>)`, `Concat(["a", "b"])` for a `Monoid<T>` with static methods). Only Piper traits, not .NET interfaces: C# has no way to make `int` implement an interface, so a value used as a trait is wrapped in a generated box (see [How bounds are compiled](#how-trait-bounds-are-compiled)).

### Methods and `extend`

`extend` adds methods to an existing type: a record, an enum, a trait (see [Traits](#traits)), or a builtin such as `int` or `string`.

```piper
extend int {
    fn Squared() => int = this * this;
    static fn Zero() => int = 0;          // a static method, called as int.Zero()
}

extend Option {                           // generic types: their type parameters are in scope
    fn GetOr(fallback: T) => T = match this { Some(v) => v, None => fallback };
}

let n = 7.Squared();
let s = Option.Some(5).GetOr(0);
```

- **Operators:** an extend block for a record or enum can declare `+`, `-`, `*`, `/`, `%` and unary `-`, which become C# operators. The usual form takes `this` as the left (or only) operand; a `static operator` takes every operand as a parameter, one of them of the type, for when the type is on the right:

  ```piper
  extend Vector {
      operator +(other: Vector) => Vector = Vector(this.x + other.x, this.y + other.y);
      operator -() => Vector = Vector(-this.x, -this.y);
      operator *(k: double) => Vector = Vector(this.x * k, this.y * k);
      static operator *(k: double, v: Vector) => Vector = v * k;    // 2.0 * v
  }
  ```

  Operands convert as for a call (`2 * v` widens the int), the overload whose operand types match exactly wins, and `+=` and the other compound assignments use the operator. Comparisons and `==` can't be declared: records already compare by value, and implementing `IComparable<T>` gives `<`, `<=`, `>` and `>=` (see [Traits](#traits)). Nor can operators be declared on traits, builtin or .NET types.
- **Instance and static methods:** as in C#, a method is an instance method by default, with `this` referring to the receiver. Mark it `static fn` to call it on the type instead, e.g. `int.Zero()`. There is no explicit receiver parameter.
- **Properties:** an extend block can add read-only properties, computed each time they're read: `extend int { prop IsEven => bool = this % 2 == 0; static prop Answer => int = 42; }`, read as `4.IsEven` and `int.Answer`. Inside the block's methods they're named bare. On a builtin or .NET type they're C# 14 extension properties. They can't have a `set` or an initial value, since there's nowhere to store one.
- **`this` is immutable.** Using it in a static method or a top-level function is an error.
- **Generic types:** write `extend Option`, not `extend Option<int>`. Methods apply to every instantiation.
- **Name clashes are errors.** A method can't share a name with a field, a variant, a variant's field (variants inherit their enum's methods) or another method.
- **Printing:** records print as `Point { x = 1, y = 2 }` and fieldless variants by name. To choose how a record or enum prints, replace its `ToString`, which `PrintLine`, interpolation and .NET all use. As in C#, it's marked `override`:

  ```piper
  extend Money {
      override fn ToString() => string = $"£{this.amount}";
  }
  ```

  It's the only method an extend block can mark `override`. On an enum it covers every variant.
- **Builtin members:** on builtin types, a method can't reuse a name the .NET type already has (such as `string.Length`), because the .NET member would silently win.

### Classes

A class is a reference type with identity and state that can change, for the objects records don't suit: a bank
account, a cache, a connection. It follows C#: a primary constructor, then fields and methods in the body.

```piper
class Account(owner: string, opening: decimal) {
    mut balance = opening;                 // private
    public let name = owner;               // readable from outside
    public mut deposits = 0;               // readable and settable from outside

    fn Deposit(amount: decimal) {          // public
        balance += amount;
        deposits += 1;
        Log($"deposit {amount}");
    }

    fn Transfer(to: Account, amount: decimal) {
        balance -= amount;
        to.balance += amount;              // another Account's private field: visible inside Account
    }

    private fn Log(message: string) { PrintLine($"{owner}: {message}"); }

    static fn Empty(owner: string) => Account = Account(owner, 0m);
}

let ada = Account("Ada", 100m);
ada.Deposit(25m);
```

- **Making one:** call the class like a function, `Account("Ada", 100m)`, with named and default arguments as for any
  call. A class without parameters is made with `Counter()`. Generic classes take their type arguments explicitly or
  from the expected type: `Stack<int>()`, `let t: Stack<string> = Stack();`.
- **Constructor parameters** are in scope in every field initializer and instance method, as in a C# primary
  constructor. A field initializer can use the parameters, static fields and static methods, but not other instance
  fields.
- **Other constructors** are written as in C#, named after the class, and call the primary constructor first with
  `: this(…)`, then run their body:

  ```piper
  class Account(owner: string, opening: decimal) {
      mut balance = opening;
      prop Source: string { get; init; } = "opened";

      Account(owner: string): this(owner, 0m) {
          Source = "opened empty";
      }

      private Account(): this("anonymous", 0m) { }
  }
  ```

  - `: this(…)` can be left out when the primary constructor needs no arguments. A class written without parameters
    still has a primary constructor, `Counter()`, which the others call.
  - Its arguments come from the constructor's parameters and the class's static members; there's no instance yet. The
    body has one: it can call methods and set `mut` fields and properties, `init` ones included. `let` fields keep the
    value their initializers give them.
  - `Account("Ada")`, and a derived class's base list, choose among the constructors by their arguments, preferring
    one whose parameter types they match exactly. Two constructors can't take the same parameter types.
  - Constructors are public unless marked `private` (only the class can call it, say from a static factory) or
    `protected` (only derived classes, from their base list).
  - The class's invariants are checked by the primary constructor, so every constructor checks them.
- **Invariants:** `requires` clauses after the base list state what the constructor's arguments must satisfy, checked
  whenever one is made (see [Preconditions and invariants](#preconditions-and-invariants)):

  ```piper
  class Account(owner: string, opening: decimal): Audited(owner)
      requires owner.Length > 0
      requires opening >= 0m
  {
      mut balance = opening;
  }
  ```
- **Fields:** `let` fields are read-only, `mut` fields can be assigned in methods (`balance += amount`). Fields are
  private unless marked `public` or `protected`; a public field is a C# property, settable from outside when it's `mut`.
  The type may be left to the initializer.
- **Methods** are public unless marked `private` or `protected`. Inside an instance method, fields, parameters and the other methods
  are named bare (`balance`, `Log(…)`), or through `this` (`this.name`), which is needed only when a parameter of the
  method hides a field. Static methods have no instance, so using a field or an instance method in one is an error.
- **Properties** (`prop`) are read and set like fields, but compute their value, check what they're given, or can be
  set only inside the class:

  ```piper
  class Account(owner: string) {
      mut balance = 0m;
      mut name = owner;

      prop Balance => decimal = balance;                 // computes: written as a function is
      prop Deposits: int { get; private set; } = 0;      // stores: written as a field is; set only inside Account
      prop Name => string {                              // both accessors; the setter is given `value`
          get = name;
          set { name = value.Trim(); }
      }
      private prop Summary => string = $"{name}: {balance}";
  }

  account.Name = " Ada ";
  PrintLine($"{account.Name} {account.Balance} {account.Deposits}");
  ```

  - **Forms:** what a property is decides how it's written, so it reads as a function or a field does.
    - One that **computes** its value each time is written as a function is, `=> Type`, then its body: a getter alone,
      `prop P => T = expression;`, or accessors, `prop P => T { get … set … }`, each `= expression;` or a block, as a
      function's body is.
    - One that **stores** its value (an automatic property) is written as a field is, `: Type`, with its accessors
      without bodies and an initial value after them: `prop P: T { get; set; } = 0;`. It can take its type from the
      initial value, as a field can.

    The forms C# writes, `prop P: T => expression;` and `get => expression;`, are errors saying how to write them.
  - **Access:** properties are public unless marked `private` or `protected`, like methods. `private set` makes a public
    property settable only inside its class (not in derived classes, as in C#), and `protected set` in it and the classes
    deriving from it. Assigning to a property without a `set` is an error.
  - **`init`** in place of `set` makes a property settable only while the object is made: in an object initializer
    (below), or in a constructor of its class or of one deriving from it, on `this` (not in a lambda there).
    `prop Opened: DateOnly { get; init; } = DateOnly(2026, 1, 1);` A .NET type's `init` properties are the same.
- **Object initializers** set properties and fields in braces after the call that makes the object, as C#'s do:

  ```piper
  let w = Window("Piper") { Width: 640, Height: 480 };
  let options = JsonSerializerOptions() {
      WriteIndented: true,
      PropertyNamingPolicy: JsonNamingPolicy.CamelCase,
  };
  ```

  - Each is written `Name: value`, as named arguments and record copies are, and set as `w.Width = 640` would be,
    so a private setter, a property without one or a `let` field is an error; but `init` properties can be set here
    too. The values are evaluated in order, after the constructor's arguments.
  - **`required`:** a .NET type's `required` members must be set here when one is made, as C# requires:
    `Person() { Name: "Ada", Age: 36 }`, but `Person()` alone is an error. A constructor marked
    `[SetsRequiredMembers]` sets them itself, so `Person("Ada", 36)` needs none. A Piper class deriving from such a
    type has them too, unless the base constructor it calls sets them, in which case its own constructors do.
    A required member must be given a value, not changed in braces (below).
  - They follow a call to a class's or .NET type's constructor, its `()` included (`Window() { … }`, not
    `Window { … }`). A record's fields are given to its constructor instead, or changed in a copy, `{ ...p, y: 5 }`.
  - A `{` after a call starts an initializer when it's followed by `Name:`, and a trailing closure otherwise, so
    `items.ForEach() { x => … }` and `Retry(3) { … }` are unchanged. Unlike a record copy, there's no shorthand
    `{ Width }` for `Width: Width`, as that's a closure returning `Width`.
  - **In place:** a member's value in braces changes the object the member already holds instead of replacing it, as
    C#'s nested object and collection initializers do. `Name: { … }` sets its properties, and `Name: { a, b }` adds
    each element with its `Add` (an extension `Add` too), a `{ … }` element giving `Add` several arguments:

    ```piper
    let label = Label("Title") {
        Font: { Size: 14, Margins: { Left: 2 } },   // label.Font.Size = 14; label.Font.Margins.Left = 2
        Tags: { "a", "b" },                         // label.Tags.Add("a"); label.Tags.Add("b")
        Scores: { { "x", 1 }, { "y", 2 } },         // label.Scores.Add("x", 1); …
    };
    let start = ProcessStartInfo("dotnet") { ArgumentList: { "build", "--nologo" } };
    ```

    - The member is read, so it needs a `get`, but not a `set`; `Items: [1, 2]` would replace the list, and needs one.
    - It must hold an object: not an optional, which may be `None` (give it a new object instead), and not a value
      type such as a struct or tuple, whose copy would change. A collection must implement `IEnumerable`, as in C#.
    - The object isn't being made, so its `init` properties can't be set here, as in C#.
    - A `{` right after `Name:` always starts one of these, so a block as the value needs parentheses: `Width: ({ … })`.
  - Inside the class they're named bare, like fields (`Balance`, `Deposits += 1`). `static prop` belongs to the class:
    `Account.Opened`.
  - `get` and `set` are bodies like a method's: `set` is given the new value as `value`, `get` can `yield` (making it an
    iterator), and neither can `await`. `prop` is a keyword only in a class, before the property's name.
  - **Overriding:** `virtual prop`, `abstract prop P => T { get; set; }` (accessors without bodies, in an abstract class)
    and `override prop` work as for methods, and must keep the property's type. An override can't add a `set` the
    property it overrides doesn't have.
  - A class can override a .NET base's properties (`override prop Message => string = …` on an `Exception`), and must
    complete its abstract ones: a `Stream` needs `CanRead`, `CanSeek`, `CanWrite`, `Length` and `Position`.
  - A class implements a .NET interface's properties with its own, of the same name and type, with a public `set` if
    the interface's has one: `class Countdown(n: int): IReadOnlyCollection<int> { prop Count => int = n; … }`. A
    property .NET marks as possibly null is an Option, as for methods (`prop AsyncState => object? = None;`).
  - Traits and `extend` blocks can declare read-only properties too (see [Traits](#traits) and
    [Methods and `extend`](#methods-and-extend)).
- **Indexers** let a class be used with `[]`, as arrays and lists are. One is a property named `this` with parameters:

  ```piper
  class Grid(width: int, height: int) {
      let cells: int[] = int[width * height];

      prop this[x: int, y: int] => int {
          get = cells[y * width + x];
          set { cells[y * width + x] = value; }
      }
      prop this[cell: string] => int = …;      // overloaded by parameter types
  }

  grid[1, 2] = 5;
  grid[1, 2] += 1;
  ```

  - They have a `get`, and a `set` if they can be assigned. They take the property forms and access (`private set`,
    `protected`), and can be `virtual`, `abstract` and `override`, but can't be static, automatic or `init`.
  - Overloads must take different parameter types; `value[…]` chooses the one its arguments match exactly, otherwise
    the one they convert to.
  - A class implements a .NET interface's indexer with one of the same parameter and result types:
    `class Ring<T>: IReadOnlyList<T>` with `prop this[i: int] => T = …`. Where .NET marks a parameter or the result as
    possibly null, the indexer's is an Option, as for properties: `string? this[string? key] { get; set; }` is
    implemented by `prop this[key: string?] => string? { get = …; set { … } }`, and C# gets an implementation that
    converts between Option and null.
- **Protected members:** `protected` fields, properties, methods, indexers and constructors are for the class and the
  classes deriving from it. As in C#, a derived class uses an instance member through an instance of its own class
  (`this`, or another of its kind), not through the base class. Overrides keep the access of what they override, so an
  override of a protected method (Piper's or .NET's, like `Collection<T>.InsertItem`) is protected too, and can't be
  made protected if what it overrides is public. `private` can't be combined with `virtual`, `abstract` or `override`.
- **Attributes** go on a class and on its fields, properties, indexers, methods, constructors and events, as on
  records: `[JsonPropertyName("id")] public let Id = id;`. A public field or automatic property is a C# property with a
  backing field, so an attribute goes on the property if it applies to properties, otherwise on the field
  (`[field: …]`, for `[NonSerialized]`); a private or protected field is a C# field. An event is a C# field-like
  event: an attribute goes on the event, or on its delegate field when written `[field: NonSerialized]`. An
  `[Obsolete]` event is reported where it's subscribed to or raised.
- **Static fields** belong to the class, not an instance: one counter, cache or shared value for every `Account`.

  ```piper
  class Ticket(holder: string) {
      static mut issued = 0;
      public static let prefix = "T";
      static let pattern = $"{prefix}-*";       // can use the static fields before it
      let number = issued;                     // an instance field's initializer can use static fields

      fn Issue() => string {
          issued += 1;
          $"{prefix}{number} for {holder}"
      }
  }

  PrintLine(Ticket.prefix);
  ```

  - Inside the class (in instance and static methods, and initializers) they're named bare; outside, through the
    class: `Ticket.prefix`, `Config.created += 1`. Naming one through an instance (`ticket.prefix`) is an error.
  - Privacy, `let` and `mut` work as for instance fields. A public one is a C# static property, settable from outside
    when it's `mut`.
  - Their initializers run in the order they're declared, before any instance is made. An initializer can use the
    static fields before it and the static methods, but not the constructor's parameters or instance fields. Naming
    one declared after it is an error, where C# would silently read its default value.
  - Each instantiation of a generic class has its own: `Pool<int>.made` and `Pool<string>.made` are different fields,
    so outside the class the type arguments must be given.
  - A derived class names the public static fields of its Piper base classes bare, as it does their methods.
- **Privacy is per class,** as in C#: methods of `Account` can use the private members of any `Account`.
- **Identity:** classes compare by reference. Two accounts with the same balance aren't equal, and passing one around
  passes the same object.
- **Inheritance:** a class can derive from one class, a Piper class or a .NET one, passing its constructor arguments:

  ```piper
  abstract class Shape(name: string) {
      abstract fn Area() => double;                                   // no body: derived classes supply it
      virtual fn Describe() => string = $"{name} with area {Area()}";  // a default they may replace
  }

  class Circle(radius: double): Shape("circle") {
      override fn Area() => double = 3.0 * radius * radius;
  }

  class NotFound(id: int): System.Exception($"No item {id}") { public let item = id; }
  ```

  - **Generic bases:** a class can derive from a generic class, passing its type arguments:
    `class Names: Repository<string>("names")`, or `class Pairs<U>: Repository<List<U>>(…)`. What it inherits takes them:
    inside `Names`, the base's `items: List<T>` is a `List<string>`, and an override of `fn Describe(item: T)` is
    `override fn Describe(item: string)`. A generic class can derive from a generic .NET class too (`class Bag<T>: List<T>`),
    and a class deriving from `Bag<int>` has `List<int>`'s members.
  - A class converts implicitly to its base classes (`let shapes: List<Shape> = [Circle(1.0)];`), and calls through
    the base dispatch to the override.
  - Only `virtual` and `abstract` methods can be overridden, by a method marked `override` with the same signature.
    Redeclaring an inherited method without `override` is an error, rather than C#'s warning and hiding.
  - `base.F()` calls the base class's version of F, as in C#, from an override or any other instance method (and
    lambdas inside one). It works for Piper and .NET base classes, protected .NET methods included
    (`base.InsertItem(index, item)`). An abstract method has no base version to call.
  - **Getting the derived class back:** a type pattern tests for it, and a cast insists on it:

    ```piper
    fn Describe(shape: Shape) => string = match shape {
        c: Circle if c.Radius() > 1.0 => "big circle",
        _: Circle => "small circle",
        other => other.Describe(),
    };

    if shape is s: Square { PrintLine(s.Area()); }
    let circle = (Circle)shape;            // InvalidCastException if it isn't one
    ```

    Classes can always be derived from, so a match on one needs a final arm for the rest.
  - `abstract fn` has no body, and only an `abstract class` can declare one. An abstract class can't be made itself,
    and a class deriving from it must override every abstract method or be abstract too.
  - A `sealed class` can't be derived from.
  - Overriding a .NET method works for public and protected virtual ones, such as `ToString`, `Equals`, or
    `Collection<T>.InsertItem`. The signature is the .NET method's, with the base class's type arguments substituted
    (`InsertItem(index: int, item: string)` for a `Collection<string>`).
  - Inside its methods, a class names the .NET members it inherits bare, as C# does (`Message`, `Items.Add(x)`), and
    can use protected ones (on itself, or another instance of its class). Outside, protected members stay hidden.
  - A class deriving from a .NET collection can be indexed, iterated and queried with LINQ like the collection.
  - A class deriving from `Exception` can be thrown and caught by its type.
  - A collection literal of different classes needs a type, as in C#: `let shapes: List<Shape> = [Square(1.0), Circle(1.0)];`.
- **Traits and interfaces** follow the base class in the list, and are implemented by the class's methods:
  `class Dog(name: string): Named { fn Name() => string = name; }`, or
  `class Version(major: int): IComparable<Version> { … }`. A class gets the traits' defaults like any implementer.
- **`extend`** can add methods to a class from elsewhere, as for records.
- **Events:** `event Changed: EventHandler;` declares one, as a C# field-like event:

  ```piper
  class Person(first: string): INotifyPropertyChanged {
      mut name = first;
      event PropertyChanged: PropertyChangedEventHandler;

      prop Name => string {
          get = name;
          set {
              name = value;
              PropertyChanged(this, PropertyChangedEventArgs(nameof(Name)));   // raises it: each handler is called
          }
      }
  }

  person.PropertyChanged += (sender, e) => PrintLine(e.PropertyName);   // anywhere: adds a handler; -= removes one
  ```

  - **Its type** is a delegate that returns nothing: a .NET one (`EventHandler`, `EventHandler<T>`,
    `PropertyChangedEventHandler`) or a function type (`(string, string) => unit`).
  - **Raising:** only the class raises its events, by calling them (`Changed(this, args)` or `other.Changed(…)`).
    With no handlers, raising does nothing.
  - **Subscribing:** anyone it's visible to adds a handler with `+=` and removes one with `-=`. An event can't be read
    or assigned otherwise.
  - **Visibility:** events are public unless `private`.
  - **Interfaces:** a class implements a .NET interface's event, such as `INotifyPropertyChanged.PropertyChanged`
    (which WPF and Avalonia data binding use), by declaring it with the same name and type.
  - **`[Notify]`:** the `aspects` plugin's `[Notify]` writes all of the above for a class, raising `PropertyChanged`
    from each property's setter (see [plugins](plugins.md#aspects-decorators-trace-timed-retry-timeout-circuitbreaker-bulkhead-and-notify)).

### Null safety: `Option` and `T?`

Piper has no null references. A value that might be absent has the built-in type `Option<T>`, written
`T?` as in C#, so the compiler makes every use deal with the missing case.

```piper
enum Option<T> { Some(value: T), None }      // built in; Some(…) and None can be used unqualified
```

| Syntax | Meaning |
|---|---|
| `let x: int? = 5;` | implicit `Some`: a plain value converts to its optional type |
| `let y: int? = null;` / `return null;` | `null` is `None`; it only type-checks where an optional type is expected |
| `user?.name` | `Some(user.name)` if `user` has a value, else `None`. The whole chain after `?.` is skipped, and an already-optional result isn't wrapped again (`user?.email` is `string?`, not `string??`) |
| `user?.Greet();` | as a statement, the call only happens when there is a value |
| `name ?? "anonymous"` | the value, or the fallback (evaluated only if needed); right-associative, so `a ?? b ?? c` works |
| `cache ??= Load();` | `if cache == null { cache = Load(); }`: the value is evaluated, and the variable, field, property or element set, only when there's no value. The target must be a name, a member of one (`this.cache`) or an index of one (`xs[i]`), since it's read and then set |
| `let u = Find(id)?;` | the value, or **return `None` from the enclosing function** (which must return an optional) |
| `x == null`, `x != null`, `x == 5` | comparisons; `x == 5` compares with `Some(5)` |
| `if x is Some(n) && n > 3 { … n … }` | C#-style `is` patterns. Variables bound in an `if`/`while` condition (or a match guard) are in scope in the body |
| `match x { null => …, Some(n) => … }` | `null` is also a pattern for `None`; exhaustiveness checks apply |

- **Inference through `T?`:** `fn F<T>(v: T?)` can be called as `F(5)`, which infers `T = int` and wraps the argument in `Some`.
- **`is` patterns elsewhere:** outside a condition, an `is` pattern can test but not bind, e.g. `let ok = x is Some(_);`.
- **Ordering:** as C# orders nullables, None comes before any value, and values order as their type does, so a list
  sorts by an optional key: `lots.OrderBy(l => l.reserve)`, `reserves.Sort()`. As in C#, `Sum`, `Min`, `Max` and
  `Average` over optional numbers skip None (`[Some(3m), None, Some(1m)].Min()` is `Some(1m)`), and are None if
  there's nothing else.

### Errors as values: `Result`

```piper
enum Result<T, E> { Ok(value: T), Err(error: E) }    // built in; Ok(…) and Err(…) can be used unqualified

fn Compute(a: int, b: int) => Result<int, MathError> {
    let q = Divide(a, b)?;      // an Err returns from Compute immediately
    Ok(q * 10)
}
```

- **`?` propagates errors.** On a `Result`, `?` unwraps `Ok`, or returns the `Err` from a function that itself returns a `Result` with a compatible error type. A `Result` has no conditional access, so `Divide(a, b)?.ToString()` is `?` then `.ToString()`. On an `Option`, `?.` is always conditional access; write `(F()?).name` to unwrap first.
- **Pattern matching:** `Result` values match like any enum, e.g. `Err(MathError.DivideByZero)`.
- **Branches build one together:** where nothing says what type is expected, the arms of a `match` or the branches of an
  `if` that build `Ok(…)` and `Err(…)` (or `Some(…)` and `None`) say it between them:
  `match r { Ok(v) => Ok(v * 2), Err(e) => Err(e) }` is a `Result<int, E>`, though neither arm could say so alone.
- **No redeclaring:** `Option` and `Result` are built in, so they can't be redeclared. You can extend them with methods, e.g. `extend Option { fn IsNone() => bool = this is None; }`, and make them implement traits.
- **Error sets:** a function's error can be some of an enum's variants, so its callers handle just the ways it can
  fail. Write `_`, and the set is worked out from the body: each `Err(…)` it gives back, and each `?`.

  ```piper
  enum IssueError { NoIssue(id: int), NoProject(id: int), Invalid(detail: string) }

  fn ParseStatus(text: string) => Result<int, _> = match text {      // Result<int, IssueError.Invalid>
      "open" => Ok(1),
      _ => Err(IssueError.Invalid($"no status '{text}'")),
  };
  fn Act(id: int, text: string) => Result<Issue, _> {               // Result<Issue, IssueError.NoIssue | IssueError.Invalid>
      let status = ParseStatus(text)?;
      let issue = Find(id)?;
      Ok(issue with { status })
  }

  match ParseStatus(text) {
      Ok(status) => …,
      Err(Invalid(detail)) => …,         // exhaustive: Invalid is the only way it fails
  }
  ```

  - **Written out:** `Result<Issue, IssueError.NoIssue | IssueError.Invalid>`, in a `Result`'s error only. A set of
    every variant is the enum. `Err(IssueError.Invalid(…))` gives one of its variants.
  - **Several types:** a set can hold errors of different types, whole (`StockError | PaymentError`, `ParseError |
    string`) or some of an enum's variants (`StockError | PaymentError.Declined`), written out or worked out from `_`
    when a body fails in several ways. A member that converts to another is left out (`StockError | Problem`, where
    StockError implements the trait Problem, is just Problem). A member can't depend on a type parameter.
  - **`match`** is exhaustive once every variant in the set is handled. A pattern for a variant that isn't in it is an
    error (PIP0424). On a set of several types, a variant can be named bare when only one of the set's enums has it
    (`Err(Declined(reason))`), and a type pattern handles a whole member (`Err(e: StockError)`, `Err(text: string)`).
  - **Widening:** a set converts to its enum, and to a set holding all its variants, so `Result<Issue,
    IssueError.Invalid>` is a `Result<Issue, IssueError>` wherever one is expected, inside a `Task`, `ValueTask` or
    Option too (not a `List`, which could then be given an error the set doesn't hold). A function can move to `_`
    without changing its callers. A member converts to a set of several types holding it, and that set to anything
    every member converts to as the same value (a trait they implement, `object`), so `Result<Order, StockError>` is a
    `Result<Order, StockError | PaymentError>`; not through a `Task`, whose C# type would change.
  - **Where `_` goes:** in a function's, method's or local function's result, async ones too (`Task<Result<T, _>>`).
    Not in a `public` one, a library's API, which writes its errors out, as its callers' matches would otherwise change
    with its body. Not in one that calls itself, directly or through others; and a local function's set is worked out
    where it's declared, so one used above that, or inside itself, writes its errors out (PIP0422).
  - **Transient errors** stay transient: a set holding a `[Transient]` variant is retried by `[Retry]`, through every
    caller that passes it on with `?`, and `[Retry]` warns only when none of the set's own variants is transient (see
    [Transient errors](#transient-errors)).
  - **A function that never gives back an `Err`** is a warning (PIP0423): it needn't return a `Result`.
  - **In C#** a set is its enum, so values aren't wrapped, and C# code sees `Result<Issue, IssueError>`. A set of
    several types is the one Piper trait every member implements (the most specific, if one inherits another), when
    every member is a Piper type, and otherwise `object`: `Result<Order, Problem>` or `Result<Order, object>`, and a
    `match` on it is a C# type test. A `Result` whose error changes type in C# on the way into or out of one is remade
    (`PiperResults.WidenError`), which costs a copy of the `Result`, not of its value.
  - **Not yet:** a variant isn't a type outside a set.
- **One runtime:** they're defined once, in the `Piper.Runtime` assembly (as `Piper.Runtime.Option<T>` and `Piper.Runtime.Result<T, E>`), which every compiled Piper program and library references. So Piper libraries can pass them to each other, and C# code can use them too.

### Transient errors

Some errors are worth trying again (a timeout, a service briefly unavailable, a conflict that a moment's wait clears);
others would only fail the same way (not found, not allowed, invalid). `[Transient]` says which:

```piper
enum FetchError { [Transient] Timeout, [Transient] Unavailable, NotFound }   // those variants
[Transient] enum Network { Reset, Refused(port: int) }                       // every variant
[Transient] record Throttled(retryAfter: TimeSpan);                         // every value of it
```

- **Policies retry them:** `[Retry]` on a function returning a `Result` tries again on a transient `Err`, as on a throw,
  and gives any other `Err` back at once; `[CircuitBreaker]` counts only transient `Err`s as failures (see the
  [aspects plugin](plugins.md#aspects-decorators-trace-timed-retry-timeout-circuitbreaker-bulkhead-and-notify)). A workflow's
  activity is retried on one too ([workflows](plugins.md#workflows-durable-workflows)).
- **A `[Retry]` that can't help** is a warning: on a function whose error type can never be transient (an enum with no
  `[Transient]` on it or a variant, a record without one, a `string`, or an [error set](#errors-as-values-result) none
  of whose variants is), it would only retry throws.
- **In code:** `PiperTransient.IsTransient(error)` and `PiperTransient.IsTransientFailure(result)` (in Piper.Runtime)
  say whether an error, or a `Result`'s `Err`, is transient, for a policy of your own. A `TimeoutException` held as an
  error always is.
- **In C#** it's `Piper.Runtime.TransientAttribute` on the variant's (or type's) class, so it's known at run time, and
  `[Transient]` needs no `using`.

### Durations

`30s`, `500ms`, `5min`, `2h`, `1day` (or `3days`) are `TimeSpan`s, for the timeouts, leases, delays and retries
distributed code is full of: `await Task.Delay(500ms)`, `[Timeout(2s)]`, `lease: 30s` rather than
`TimeSpan.FromSeconds(30)`.

```piper
let timeout = 30s;
let total = 1h + 30min;                   // TimeSpan's own operators: +, -, * by a number, comparisons
fn Speed(elapsed: TimeSpan) => string = match elapsed {
    < 100ms => "fast",
    100ms..<1s => "slow",
    _ => "timed out",
};
```

- **Exact:** a fraction is fine where it's a whole number of ticks (100 ns): `1.5s`, `0.25ms`. One finer than a tick,
  longer than a `TimeSpan` holds, or with an exponent (`1e3s`) is an error (PIP0011).
- **Units:** `ms`, `s`, `min`, `h`, `day`/`days`, directly after the number. C#'s suffixes are unchanged: `5m` is a
  decimal and `1d` a double, so minutes are `min` and days `day`.
- **In patterns:** a duration matches a `TimeSpan` as a number does an int: literals, `<`/`>=` and ranges, checked for
  exhaustiveness (C# gets `{ Ticks: < 1000000L }`, as a `TimeSpan` isn't a C# constant).
- **In C#** a duration is `TimeSpan.FromSeconds(30)` (the largest unit that's exact). As C# has no `TimeSpan`
  constants, one can't be a .NET attribute's argument; the aspects plugin's decorators aren't .NET attributes, so
  `[Timeout(2s)]` works.

### Programs, namespaces and visibility

A program is any number of `.piper` files compiled together, e.g. `piper run src/`. As in C#, each file
may start with a file-scoped namespace and `using` directives:

```piper
namespace Geometry;          // everything in this file is in Geometry

using System.Text;           // .NET namespaces...
using Geometry.Shapes;       // ...and Piper ones alike

public record Point(x: double, y: double);       // part of the library's API
public fn Area(s: Shape) => double = ...;
fn Normalize(p: Point) => Point = ...;            // visible throughout the program, but not outside it
private fn Square(x: double) => double = x * x;   // visible only in this file
```

- **Namespaces span files.** Several files can declare the same namespace and see each other's declarations without a `using`. A file without a `namespace` contributes to the global namespace.
- **Qualified names always work**, without a `using`, in both expressions and types: `Geometry.Area(s)`, `Geometry.Point(1.0, 2.0)`, `System.Text.StringBuilder`.
- **`using N;` imports** N's types and functions, but not its sub-namespaces, as in C#. A name imported from two namespaces is an error where it's used; qualify it.
- **Lookup order:** this file's private declarations, then the file's namespace and the namespaces enclosing it, then Piper's builtins, then imports.
- **Visibility:** a top-level declaration is one of three, as in C#:
  - **Unmarked:** visible throughout the program, or the library, in every file and namespace, but not to other
    assemblies (C#'s `internal`). In an executable, that's everything there is, so programs needn't mark anything.
  - **`public`:** also visible to code using the library: its API. `public` goes on functions, records, enums, traits
    and classes. A `public extend` block exports what it adds to a builtin, .NET or runtime type
    (`public extend string { fn Shout() => string = … }`); what an extend block adds to a Piper type is as visible as
    the type.
  - **`private`:** visible only in its own file. It also applies to extend-block methods.

  A class's members keep their own defaults (fields private, methods and properties public), and a public method of a
  class that isn't public is visible only where the class is, as in C#.
- **What's visible can't mention what isn't:**
  - A declaration that isn't private can't mention a private type in its signature, fields or base. Make it private too,
    or the type not private.
  - A public declaration can't mention a type that isn't public: a public function's parameters and result, a public
    record's fields, a public class's base, constructor parameters, and the fields and methods code outside it sees.
    Code using the library would see the declaration but not the type, so make the type public too.
- **`extend` works across files.** An `extend` block can extend a type declared in another file (the emitted C# uses `partial` types).
- **One entry point:** exactly one `Main`, in any namespace.

### .NET interop

Any public type in the .NET base libraries can be used. So can the types of the NuGet packages, shared frameworks
(such as ASP.NET Core) and assemblies a program folder's `piper.json` lists in `"packages"`, `"frameworks"` and
`"references"`. Builtin Piper types are the corresponding .NET types, so their members are available too.

A lambda whose parameters all have types can be passed where .NET takes any `Delegate`, as in C#. ASP.NET Core's
minimal APIs rely on this:

```piper
app.MapGet("/hello/{name}", (name: string) => $"Hello {name}");   // a plain string's braces are text, as in C#
```

```piper
using System;
using System.Text;
using System.Collections.Generic;

let root = Math.Sqrt(16);                  // static method (int widens to double)
let max = int.MaxValue;                    // static field
let utf8 = UTF8Encoding.UTF8;              // a base class's static, through a derived type, as in C#
let shout = "piper".ToUpper();             // instance method on a builtin type
let length = shout.Length;                 // property
let builder = StringBuilder();             // constructor: call the type, as for Piper records
builder.Append("x = ");
builder.Append(42);                        // overload chosen by argument type

let points: List<Point> = List();          // generic types take their type arguments from the expected type
points.Add(Point(1, 2));                   // and can hold Piper values
```

- **Overload resolution** follows C#, simplified:
  - An exact match beats a numeric widening (int → long beats int → double).
  - That beats a conversion to a base type or interface, which beats `object`.
  - Ties go to the normal form over a `params` expansion, then to the overload needing fewer default arguments. Anything still tied is reported as ambiguous.
- **Null at the boundary:**
  - .NET members whose results are annotated as possibly null, and `Nullable<T>` values, come back as `T?`, with `null` becoming `None`. For example, `Environment.GetEnvironmentVariable(name) ?? "unset"`.
  - Where .NET accepts null, you can pass a `T?`, and `None` becomes `null`.
  - A result marked `[return: NotNullIfNotNull("text")]` isn't null when that argument isn't, so given a plain value it's a plain value: `WebUtility.HtmlDecode(text)` and `Path.GetFileName(path)` are `string`s for a `string`, and `string?`s for a `string?`.
  - Piper's records, enums and traits are C# classes and interfaces, so a generic .NET result that may be null is optional for them too: `people.FirstOrDefault()` on a `List<Person>` is a `Person?`.
  - So is one through a Piper type parameter, which may be a reference type: in `fn Read<T>(json: string) => T? =
    JsonSerializer.Deserialize<T>(json)`, the result is a `T?`, and JSON's `null` is `None`. The same goes for
    properties, `out` parameters, tasks (`DeserializeAsync<T>`), and passing a `T?` where .NET takes one. As in C#, a
    value-type `T` has no null: `Read<int>` is never `None`, and `Head(List<int>())` over `FirstOrDefault()` is
    `Some(0)`, where `FirstOrDefault()` on a `List<int>` written as such is the plain `0` it is in C#.
  - A lambda is given a `T?` where .NET says that its own type parameter may be null there. That's the row a `LeftJoin` or
    `RightJoin` may not find: `issues.LeftJoin(people, i => i.ownerId, p => Some(p.id), (i, p) => p?.name ?? "nobody")`. A
    function passed by name takes a `Person?` for it, and one kept in a variable can't be passed there. A value type has no
    null, so a missing `int` is 0, as in C#.
  - **A row that's missing and doesn't say so** is a warning. A `LeftJoin` to values, such as a `List<int>`, gives 0 where
    nothing matches, and in a database's query can throw (PIP0427): join to the rows, or in memory to optionals
    (`ids.Select(n => Some(n))`). LINQ's `DefaultIfEmpty()` on rows gives a null typed as one (PIP0428): use `LeftJoin`, or
    say what to give, `people.DefaultIfEmpty(nobody)`. On values it gives 0, and isn't warned of.
- **`extend` on .NET types:** a non-generic .NET type can be extended like a builtin, e.g. `extend StringBuilder { fn Line(s: string) { this.AppendLine(s); } }`, but not with a member name it already has.
- **Generic and extension methods:** type arguments are inferred from the arguments, including lambdas, and extension methods from imported namespaces apply, so LINQ works: `numbers.Where(n => n > 2).Select(n => n * 10).ToList()`.
- **Indexers and setters:** `list[0]`, `ages["Ada"] = 36`, `ages["Ada"] += 1` and `builder.Length = 0` use .NET indexers, arrays and property setters.
- **Constructors of builtin types** work like any other: `string('#', 3)` is C#'s `new string('#', 3)`.
- **Explicit type arguments** work for .NET too: `Dictionary<string, int>()`, `Enumerable.Empty<int>()`, `xs.Select<int, string>(…)`.
- **`out` parameters,** as in C#: `out let n` declares `n` (`out mut n` declares it mutable), `out n` assigns an existing `mut` variable of exactly the parameter's type, and `out _` discards. A variable declared in an `if` condition stays in scope after the `if`, as in C#, so guards work:
  ```piper
  if !int.TryParse(text, out let n) { return; }
  PrintLine(n * 2);
  ```
  Where .NET may write null (`out string?`), the variable is optional. `[MaybeNullWhen(false)]`, as on `Dictionary.TryGetValue` (or `[NotNullWhen(true)]` on an `out T?`, as on `Version.TryParse` and `HttpHeaders.TryGetValues`), means null only when the call returns false, so where it returned true the variable is a plain value: in the body of `if names.TryGetValue(key, out let name) { PrintLine(name.Length); }` (or a `while`, or later in an `&&` chain), and after a guard `if !names.TryGetValue(key, out let name) { return; }`. Anywhere else it is optional. Piper functions have no `out` parameters; they return several values as a [tuple](#tuples-and-deconstruction).
- **`Try…` methods without their `out`** give an optional: the value if the method returned true, otherwise None.
  ```piper
  let age = Console.ReadLine() ?> int.TryParse ?? 0;          // int?, None if the text isn't an int
  let cost = prices.TryGetValue("tea") ?? 0m;
  if Guid.TryParse(args[0]) is Some(id) { Open(id); }
  while queue.TryDequeue() is Some(job) { Run(job); }
  ```
  - **Which:** any .NET method, an extension method too, whose name starts with `Try`, which returns `bool`, and whose last parameter is its only `out` one. An `out` that's a [span](#spans) or another ref struct must be written, as an optional can't hold one.
  - **Only where nothing takes the call as it's written,** so `ages.TryAdd("Ada", 36)` is still a `bool`, as is any call with its `out`.
  - It does what the `out` form does, so any other arguments can be given: `double.TryParse(text, CultureInfo.InvariantCulture)`, `Enum.TryParse<DayOfWeek>(text, true)`.
  - A null that .NET gives as the value is None. A dictionary of optionals keeps its own None apart: `TryGetValue` on a `Dictionary<string, int?>` gives an `int??`, `Some(None)` for a key whose value is None.
  - A database query (an expression tree) can't contain one (PIP0397).
- **`in` parameters** take ordinary arguments.
- **`ref` parameters** take `ref x`, where x is a `mut` variable of exactly the parameter's type, or an array element: `Interlocked.Increment(ref counter)`, `Array.Resize(ref items, 10)`. .NET's nullability on a ref parameter is ignored, since the variable already has a type.
- **Operators** a .NET type declares work as in C#: `date > other` on DateOnly, `end - start` on DateTime (a TimeSpan), `span += TimeSpan.FromHours(1)`, BigInteger arithmetic.
- **Implicit conversions** a .NET type declares (C#'s `implicit operator`) apply as in C#: `BigInteger.Pow(2, 70)`, `let big: BigInteger = 5;`, `big + 1`, and `XElement("root", …)`, where a string becomes an `XName`. In overload resolution they come last, after exact matches, widening and base types.
- **`None` as an argument** goes where .NET takes null, and is typed once the overload is chosen: `client.PutAsync(url, None)` picks the `string` or `Uri` overload by the URL. If several overloads take null there and nothing else tells them apart (`sb.Append(None)`), the call is ambiguous, as in C#.
- **Piper types as type arguments:** a .NET generic given a Piper trait or class takes what implements or derives from it: `List<Shape>().Add(Circle(1.0))`, `services.AddSingleton<Clock>(SystemClock())`, `Task.FromResult<Shape>(…)`. A builtin implementing the trait is boxed on the way in (`shapes.Add(5)` with `extend int: Shape`).
- **Variance** works as in C#: a variant interface or delegate converts when its `out` type arguments convert by reference (and its `in` ones the other way), so a `List<Circle>` is an `IEnumerable<Shape>` (`shapes.AddRange(circles)`), a `Func<Dog>` a `Func<Animal>`, and an `IComparer<Shape>` sorts a `List<Circle>`. Value types don't vary: an `int` becomes a `Shape` only by boxing, so a `List<int>` isn't an `IEnumerable<Shape>`. `List<T>` itself is invariant, as in C#.
- **Spans** (`Span<T>`, `ReadOnlySpan<T>`) and other ref structs (`Utf8JsonReader`) work, under C#'s rules: see [Spans](#spans).
- **Events:** `list.CollectionChanged += handler` adds a handler and `-=` removes it, as in C#. The handler is a lambda or a function, converted to the event's delegate type. An event can't be read or assigned with `=`.

### Spans

`Span<T>` and `ReadOnlySpan<T>` are views over memory you already have: an array, a string, or a slice of one. Nothing
is copied, so they suit parsing and buffers. Newer .NET APIs often come only in span form (`int.Parse(span)`,
`SHA256.HashData(bytes, destination)`, `MemoryExtensions`).

```piper
using System;
using System.Text;

fn Sum(values: ReadOnlySpan<int>) => int {
    mut s = 0;
    for v in values { s += v; }
    s
}

let text = "12,34";
let comma = text.IndexOf(',');
let first = int.Parse(text.AsSpan()[..<comma]);   // a slice: no string copied
let bytes = Encoding.UTF8.GetBytes(text);
let span = bytes.AsSpan();
span[0] = 65;                                     // a Span's items can be written; a ReadOnlySpan's can't
Sum([1, 2, 3].ToArray())                          // an array is a span
```

- **What works:** a span as a `let` or `mut` local, a parameter, a function's result, and an argument to or result
  from .NET. So do `Length`, indexing, slicing with ranges (`span[1..3]`, which is not a copy), `for x in span`, list
  patterns (`[a, b, ..._]`), and .NET's members (`IndexOf`, `SequenceEqual`, `ToArray`, `CopyTo`).
- **Conversions,** as C# 14's: an array to `Span<T>` or `ReadOnlySpan<T>`, a `Span<T>` to `ReadOnlySpan<T>`, and a
  `string` to `ReadOnlySpan<char>`. Overload resolution prefers an exact match, so `int.Parse(text)` still takes the
  string.
- **Every ref struct** follows the same rules, so `Utf8JsonReader` and the like can be used too.
- **Where a span can't go** (PIP0426): a span lives only on the stack, so it can't be kept anywhere that might
  outlive the call it's in. It can't be:
  - a field of a record, class or enum variant, or a stored `prop` (use `Memory<T>` or `ReadOnlyMemory<T>`, which
    can be kept);
  - a type argument (`List<Span<int>>`, `Task<…>`, a generic function's), a tuple's element, an array's item or an
    Option (`Span<int>?`). A .NET type parameter that allows one, such as `Func<T, TResult>`'s, is fine;
  - used by a lambda or local function from outside it (pass it as a parameter instead);
  - a parameter of an `async fn` or iterator, or one of their locals used after an `await` or `yield` that follows
    where it was made, or a `for` over one with an `await` inside;
  - boxed: given as `object` or an interface, to `PrintLine`, or in a `$"…"` hole (a span of chars aside). Give it
    `.ToString()` or `.ToArray()` instead.
- **`==` on spans is an error:** C#'s `==` asks whether two spans are the same memory, not whether they hold the same
  items. Write `a.SequenceEqual(b)`.
- **A `defer`** can use a span, as it runs as a `finally` block, not a lambda.
- **Not supported:** `stackalloc`, `scoped`, `ref` locals and fields, and declaring your own ref structs.

### JSON

System.Text.Json (and so ASP.NET Core) reads and writes Piper's types as JSON a client would expect:

```piper
record Todo(id: int, note: string?, status: Status);
enum Status { Open, Closed(reason: string) }

JsonSerializer.Serialize(Todo(1, None, Status.Open))               // {"id":1,"note":null,"status":"Open"}
JsonSerializer.Serialize(Todo(2, Some("x"), Status.Closed("done"))) // {"id":2,"note":"x","status":{"kind":"Closed","reason":"done"}}
```

- **Records** are objects of their fields. A field missing from the JSON takes its default. (A record with a field
  that's None unless given has a constructor without parameters in C#, which JSON makes it through, so that .NET's
  JSON schema writer, OpenAPI's, can describe it.)
- **Options** are their value, or `null` for None. A field missing from the JSON reads as None. An Option of an
  Option (`string??`) keeps the two apart: a missing field is None, and `null` is `Some(None)`.
- **Enums:** a variant without fields is its name (`"Open"`), and one with fields an object naming it in `"kind"`, then its fields. Generic enums work too (`Tree<int>`). A variant's field that JSON would also call `kind` can't be told apart from the variant's name, so reading or writing such an enum throws an `InvalidOperationException` saying which field; give it another JSON name (`[JsonPropertyName("type")] kind: string`). An enum with a `[JsonConverter(…)]` of its own uses that instead.
- **Invariants:** JSON that a record's `requires` rejects is a `JsonException` with the invariant's message, as any other bad JSON is, rather than an `ArgumentException`. A web API answers it with 400 rather than 500. Otherwise such a record is JSON as any other: its fields' attributes (`[JsonPropertyName("sku")]`, `[JsonIgnore]`), their defaults and the serializer's options all apply. (C# gets a converter nested in the record, which lets System.Text.Json read a copy of its fields and then makes the record from them.) A record with a `[JsonConverter(…)]` of its own uses that instead.
- **Text:** `Option<T>` has a static `TryParse`, so a framework reading a value from text (a query string, a route) gets None for no text, and otherwise parses a T: a string, a .NET enum, or anything with a `TryParse` (numbers, `bool`, dates, `Guid`).

### Patch types: `Patch<T>`

A `PATCH` request sends only the fields it changes. `Patch<Issue>`, for any record `Issue` declared in Piper, is a
record the compiler writes with each of Issue's fields optional and None unless given, and `ApplyTo`:

```piper
record Issue(title: string, assignee: string?, points: int) requires points >= 0;

let issue = Issue("Fix", Some("ada"), 3);
Patch<Issue>(title: Some("Fix it")).ApplyTo(issue)        // Ok(Issue { title = Fix it, assignee = Some(ada), points = 3 })
Patch<Issue>(assignee: Some(None)).ApplyTo(issue)         // Ok(Issue { title = Fix, assignee = None, points = 3 })
Patch<Issue>(points: Some(-1)).ApplyTo(issue)             // Err(Invariant failed: points >= 0 (points = -1))

patch "/issues/{id:int}" (id: IssueId, changes: Patch<Issue>, db: TrackerDb) => …   // with the web plugin
```

- **Fields:** a field of type `T` is a `T?` in the patch, and one that's already optional a `T??`: None leaves it alone,
  `Some(None)` clears it, `Some(Some(x))` sets it. Each field keeps its attributes (`[JsonPropertyName(…)]`).
- **`patch.ApplyTo(target) => Result<T, string>`** makes the record again, from the patch's fields where it has them
  and the target's elsewhere, so its `requires` are checked: Ok with the changed record, or Err with the failed
  invariant's message.
- **JSON:** a field that isn't sent is None, and one sent as `null` clears an optional field (`Some(None)`); writing
  one leaves out its None fields. In the OpenAPI document it's `IssuePatch`, with no field required.
- **Which records:** one declared in Piper, without type parameters and not a newtype, named as it's declared rather
  than through an alias; anything else is PIP0416. The patch is written beside the record, public where the record
  is, when the program names it; a record from a referenced library can't be patched.
- It prints as `Patch<Issue> { title = Some(Fix it), assignee = None, points = None }`, and in C# is `PiperPatch_Issue`.

### Markup

HTML is written in expressions, as JSX has it, and is a value of type `Html`:

```piper
fn Badge(text: string, tone: string = "info") => Html = <span class={$"badge {tone}"}>{text}</span>;

fn Row(lot: Lot) => Html =
    <tr data-id={lot.id}>
        <td><a href={$"/lots/{lot.id}"}>{lot.title}</a></td>
        <td>{lot.current:C}</td>
        <td>{match lot.state {
            Open(ends) => <>closes {ends:d}</>,
            Sold(price) => <Badge text={$"sold for {price:C}"} tone="done" />,
            Withdrawn => <em>withdrawn</em>,
        }}</td>
    </tr>;

fn Table(lots: List<Lot>) => Html =
    <table>
        {for lot in lots { Row(lot) }}
        {if lots.Count == 0 { <tr><td>Nothing for sale.</td></tr> }}
    </table>;
```

- **Where markup starts:** a `<` followed by a letter (or `<>`, a fragment) where an expression starts: after `=`, `=>`,
  `(`, `[`, `{`, `,`, `:`, `return`, `??`, `|>`, `==` or `!=`. So `a < b`, `List<int>` and a relational pattern
  (`< 0`) aren't markup.
- **Holes,** `{expression}`, are escaped by their type, so markup can't be injected by accident:
  - an `Html` (a nested literal, a component's result) goes in as it is;
  - a `string` is text, escaped (`<` becomes `&lt;`);
  - a number, date, `Guid`, newtype of one, or anything else formattable is its text, in the current culture, and can
    take a format: `{price:C}`, `{ends:yyyy-MM-dd}`;
  - an optional one renders nothing for None, and a list of `Html` its items one after another;
  - anything else is an error (PIP0509) that says what can go in markup: a `Task` asks whether you meant to await it,
    a `bool` suggests an `if`, a function whether you meant to call it.
- **`for` and `if` in holes:** `{for x in xs { … }}` renders its body (a block whose value is `Html`) for each item,
  and can deconstruct (`{for (name, count) in totals { … }}`). An `if` without an `else` renders nothing when false,
  and its branches can be anything a hole can hold: `{if bids > 1 { $"{bids} bids" } else if bids == 1 { <i>one</i> }}`.
  `match` and `if … else` work as anywhere, each arm giving `Html`.
- **Attributes:** `name="text"` as written; `name={expression}` escaped, with a number or newtype in the invariant
  culture (as code reads attributes) and None leaving the attribute out; `name={flag}`, a `bool`, is HTML's boolean
  attribute, written alone when true and left out when false; and `name` alone is present.
- **Components** are functions returning `Html`, used as tags whose name starts with a capital (or has a dot:
  `<Ui.Card>`): `<Badge text="x" />` is `Badge(text: "x")`, with the attributes as named arguments (so their defaults
  apply), and the children, if any, as a `children: Html` argument.
- **Forms:** a `<form method="post">` gets a hidden anti-forgery field when a web handler renders it, which the web
  plugin's `Form<T>` checks (see the web plugin). `<form for={NewLot}>` names the record the form is read into, and the
  name of each `input`, `select` and `textarea` written in it must be one of the record's fields (PIP0510); `for` isn't
  written out.
- **Elements:** HTML's void elements (`<br>`, `<img …>`, `<input …>`) need no closing tag. Any other element written
  `<div />` is written out as `<div></div>`, as HTML has no self-closing tags. `<script>` and `<style>` hold code, read
  as written up to their closing tag, braces and all. A literal can start with `<!doctype html>`, for a whole page.
- **Text:** on one line, it's kept as written; whitespace running over lines goes, and the lines join with a space, as
  in JSX, so markup can be indented freely. Text can't contain `<`, `{` or `}`: write `&lt;`, or a hole such as
  `{"{"}`. HTML comments are left out.
- **Mistakes** are reported where they are (PIP0114): an unclosed or mismatched tag (an unclosed `<p>` in a `<div>` is
  one error, not a cascade), a `<` in text, an attribute of a component that isn't a parameter name (`data-x`).
- **The value:** `Html` is markup, as a `string` is text. `html.ToString()` is the markup, `Html.Empty` is none, and
  `Html.Raw(markup)` is the one way to make markup from a string, for HTML from somewhere trusted. Two are equal when
  their markup is. A web handler returning `Html` (or an Option or Result of it) answers with a page (see the web
  plugin).

### SQL strings

`sql$"…"` is SQL whose holes are parameters, never text, so SQL can't be injected by accident, as markup can't:

```piper
fn ByTitle(title: string) => Sql = sql$"select * from lots where title = {title}";

let query = sql$"select * from lots where id in ({ids}) and seller = {seller} order by {Sql.Raw(column)}";
query.Text        // "select * from lots where id in (@p0, @p1) and seller = @p2 order by ends"
query.Parameters  // [1, 2, "ann"]
```

- **Holes** are parameters (`@p0`, `@p1`, …): numbers, text, chars, bools, dates and times, Guids, bytes, and
  newtypes of them (as their value), and enums: a Piper enum without fields as its text (its name, or a string
  enum's text), as the data plugin stores one, and a .NET enum as its number, as EF Core does. An optional one (a
  newtype's value in it too) is NULL for None; a list is a parameter for each item, for `in ({ids})` (an empty one
  is `NULL`, which nothing is in). Another `Sql` goes in as SQL, with its parameters, so queries can be built in
  pieces: `Sql.Join(" and ", conditions)`.
- **Anything else** is an error at the hole (PIP0402), such as a record or `Html`; so is a format or an alignment
  (PIP0403), as parameters aren't text. `Sql.Raw(text)` is the one way to put text in the SQL itself, for what
  can't be a parameter (a table's or column's name the program chose).
- **A plain `$"…"`** becomes an `Sql` where one is wanted, as C# target-types an interpolated string: a parameter, a
  variable's type, a function's result (`fn ByTitle(…) => Sql = $"…"`). Given to a .NET `FormattableString`
  parameter, it's one, as in C#, so EF Core's `FromSql($"…")` makes its holes parameters too.
- **Running it:** `sql.ToCommand(connection)` is an ADO.NET command with the text and parameters;
  `sql.ToFormattableString()` is what EF Core takes. The data plugin runs it on a database, and checks it against
  the database's tables and columns as the program compiles (see [plugins](plugins.md#data-ef-core-databases)). `@`
  parameters suit SQL Server, SQLite, PostgreSQL and MySQL.
- **Warnings:** an interpolated string given to EF Core's `FromSqlRaw`, `SqlQueryRaw` or `ExecuteSqlRaw` puts its
  holes in the SQL as text (PIP0405). As in C#, a method with overloads taking a string and a `FormattableString`
  (or an `Sql`) takes a `$"…"` as the string; that's a warning too (PIP0406), unless no hole could change what the
  text means: constants, numbers, bools, Guids, enums without fields and newtypes of them (`$"/lots/{id}"`).
- **Other kinds:** `sql$` is one kind of string. A library adds another by marking a .NET type
  `[InterpolationKind("ldap")]` (Piper.Runtime) and giving it a static `Builder()`, whose builder has
  `Text(string)`, `Hole` overloads (what a hole can hold), and `Build()`. `ldap$"…"` is then found by a `using` of
  the type's namespace, and its holes are checked against the `Hole` overloads.
- **Kinds declared in Piper:** a record or class marked the same way is one too, its builder a Piper class. As a
  Piper method can't be overloaded, the builder has one `Hole`, whose parameter says what a hole can hold: a type,
  a trait (anything implementing it), or a type parameter with bounds (`fn Hole<T: IFormattable>(value: T)`). A hole
  that doesn't fit is an error there (PIP0402, saying what the attribute's `Holds` says), and a format or an
  alignment is PIP0403. It's seen where the file sees its namespace, and comes before a library's kind of the same
  prefix.

  ```piper
  trait LdapValue { fn LdapText() => string; }
  extend string: LdapValue { fn LdapText() => string = this.Replace("*", "\\2a").Replace("(", "\\28").Replace(")", "\\29"); }

  [InterpolationKind("ldap", Holds = "text, escaped")]
  record Ldap(filter: string);
  extend Ldap { static fn Builder() => LdapBuilder = LdapBuilder(); }

  class LdapBuilder {
      let text = StringBuilder();
      fn Text(part: string) => LdapBuilder { this.text.Append(part); return this; }
      fn Hole(value: LdapValue) => LdapBuilder { this.text.Append(value.LdapText()); return this; }
      fn Build() => Ldap = Ldap(this.text.ToString());
  }

  ldap$"(cn={name})".filter      // (cn=a\2a\29) for "a*)"
  ```

### URL strings

`url$"…"` is a `Url` whose holes are encoded for the part of the URL they're in, so text can't add a path segment, a
query parameter or a fragment by accident:

```piper
url$"/lots/{title}/bids"                          // /lots/lamps%2Fshades%3F/bids: a hole is one segment
url$"/search?q={text}&page={page}&tag={tags}"     // /search?q=lamp&tag=old&tag=brass when page is None
url$"{site}/lots/{id}"                            // a Url in the path goes in as it is
url$"/login?returnUrl={here}"                     // in the query, it's a value: encoded
```

- **In the path,** a hole is one segment (its `/` and `?` encoded), a list is a segment for each item, and a `Url`
  (or `Uri`) goes in as it is, for a site's address: `url$"{site}/lots"`.
- **In the query and the fragment,** every hole is a value, encoded, a `Url` too. After `name=`, a list repeats the
  parameter for each item (`tag=a&tag=b`), and None, or an empty list, leaves the parameter out.
- **Values** are written as code reads them, whatever the culture: numbers invariantly, bools as `true` and
  `false`, dates and times in ISO 8601 (`2026-11-15`). A format works as in `$"…"`: `{price:F2}`. Newtypes go in as
  their value, and an enum without fields as its text (`?swap={Swap.InnerHtml}` is `?swap=innerHTML`). Anything else
  (a record, `Html`) is an error at the hole (PIP0402).
- **The value:** `Url.Raw(text)` is one from a string, for one from somewhere trusted, such as configuration.
  `url.ToString()` is the text and `url.ToUri()` a `Uri`. It's formattable, so markup takes it in an attribute
  (`<a href={url}>`). As with `Sql`, a plain `$"…"` is a `Url` where one is wanted: `fn Lot(id: LotId) => Url =
  $"/lots/{id}";`.

### Shell strings

`shell$"…"` is a `Shell`: a program and its arguments, each hole one argument. No shell reads it; the program is
started with its arguments as a list, so a hole can't add an argument, a pipe or another command:

```piper
let result = await shell$"git log {branch} --oneline --author={author} -- {paths}".RunAsync();
if result.Succeeded { PrintLine(result.output); } else { PrintLine(result.error); }
```

- **Words:** the literal's text is split into arguments at spaces, and quotes in it group words:
  `shell$"git commit -m \"fix: {summary}\""` is `git`, `commit`, `-m` and one message.
- **Holes:** a hole is an argument of its own, even when it's empty or has spaces, semicolons or quotes in it, or
  part of the argument it's written against (`--author={name}`). None leaves out the argument it's in, so an
  optional flag is `--author={author}`. A list on its own is an argument for each item, and a `Shell` on its own is
  its words: `shell$"{tests} --filter {name}"`. Values are written invariantly, dates in ISO 8601, and a format works
  (`--size={size:F1}`). An enum without fields goes in as its text (its name, or a string enum's text). Anything
  else is an error at the hole (PIP0402).
- **The value:** `Program` and `Arguments`; `RunAsync()` (or `Run()`) runs it to the end, giving a `ShellResult` with
  its `exitCode`, `output`, `error` and `Succeeded`; `ToStartInfo()` is a `ProcessStartInfo`, for running it some other
  way. `ToString()` shows it as it might be typed, for logs. `Shell.Of(program, arguments…)` makes one from strings.
  As with `Sql`, a plain `$"…"` is a `Shell` where one is wanted.
- **Mistakes:** a quote the literal opens and doesn't close is an error at the quote (PIP0414), as the command's
  words can't be told apart. A quote inside a hole is only text.
- **On Windows,** a `.bat` or `.cmd` program is run by `cmd.exe`, which reads its arguments its own way, so for those
  a hole's text can still reach a shell. Run programs, not scripts, with arguments from outside.

### Regex literals

`re"…"` is a .NET `Regex`. The compiler checks the pattern, so a mistake in it is an error where it's written,
not an exception when the program runs. As a pattern, it matches a string and binds the named groups it lists:

```piper
let digits = re"\d+";
PrintLine(digits.Matches(text).Count);

if line is re"^(?<year>\d{4})-(?<month>\d\d)$"(year, month) {
    PrintLine($"{year}, {month}");     // year and month are strings
}

fn Kind(token: string) => string = match token {
    re"^\d+$" => "number",
    re"^(?<name>[a-z]+)\($"(name) => $"call of {name}",
    _ => "other",
};

let re"v(?<major>\d+)"(major) = version else { return; };
```

- **Raw text:** nothing in the literal is escaped or interpolated, so a backslash and braces are the regex's own
  (`re"\d{4}"`). `\"` is a quote in the pattern. A literal is one line.
- **Made once:** each pattern is built the first time it's used, then kept (`PiperRegex.Get`), so a literal in a loop
  costs only a lookup. It's culture-invariant; the regex's own options work inline: `re"(?i)^yes$"`.
- **Checked:** a pattern .NET can't read is PIP0518, at the place .NET found the problem.
- **As a pattern:** the names in parentheses must be the regex's named groups (`(?<year>…)`), up to eight. Each is a
  `string` with its group's text, or `""` when an optional group didn't take part. Without the parentheses it only
  tests: `re"^\d+$"`. It matches a `string`, and must be the whole pattern: in a match arm, after `is`, or in
  `let … else`, not inside a tuple or an alternative (PIP0519). Like a guarded arm it can't make a match exhaustive,
  so a match on strings still ends with `_`.

### Secrets

A password, a connection string or a webhook's URL with its token mustn't end up in a log, a message or a page. Piper.Runtime's
`Secret<T>` holds one:

```piper
let password = Secret<string>("hunter2");
PrintLine(password);                      // ***
PrintLine($"signing in with {password}");  // error PIP0407: a Secret can't go in a string's hole
db.Connect(password.Reveal());            // the one way to its value, where it's meant to go
```

- **It shows nothing:** printed, formatted, in a record's printout (`Settings { password = *** }`) and written to
  JSON, it's `***`. Read from JSON, it's the value written, so configuration and requests can carry one in.
- **The compiler refuses one in a string's hole** (PIP0407), an Option of one too, as that's the usual way one leaks:
  a `$"…"` built for a log or a message, or a log's own template. `.Reveal()` in the hole says it's meant.
- **From configuration,** a `config` record's field is one when marked `secret` (see the
  [config plugin](plugins.md#config-typed-configuration)): `secret password: string;`.
- **From any provider:** where configuration, secrets among it, comes from is the app's choice, not Piper's. A
  `server`'s or `host`'s `sources` clause adds any provider's configuration source (Azure Key Vault, AWS Secrets
  Manager, HashiCorp Vault, Kubernetes secrets mounted as files), before anything reads configuration:

  ```piper
  server Api {
      config settings: Settings;
      sources (configuration: IConfigurationBuilder) => configuration.AddAzureKeyVault(vault, credential);
  }
  ```

### Logging

A `$"…"` given to `ILogger`'s `Log…` methods (`LogInformation`, `LogWarning`, `LogError`, `Log(level, …)` and the rest,
from Microsoft.Extensions.Logging) is a template with a named field for each hole, as C#'s `LoggerMessage` generator
makes one. So the log is ordinary Piper, while a log store (Aspire's dashboard, Seq, Application Insights) gets each
hole as a field to search by, and every line of one call shares its template:

```piper
log.LogInformation($"Reserved {quantity} of {sku}");
// LoggerExtensions.LogInformation(log, "Reserved {quantity} of {sku}", quantity, sku)
log.LogWarning(error, $"Couldn't tell about issue {issue.id}");      // the field is "issue.id"
```

- **Field names** are what the hole says: `{quantity}` is `quantity`, `{order.id}` is `order.id`, `{Total(order)}` is
  `Total`, anything else `value`; a name used twice is numbered (`quantity2`). A format or alignment is kept
  (`{total:C}`), and the text's own braces are written as text.
- **Checked first:** as a statement, the call checks the level before anything else
  (`if (log.IsEnabled(LogLevel.Information))`), so a level that's off costs nothing and its holes aren't evaluated,
  as C#'s interpolated string handlers skip them. The logger must be a variable or a field for that, since it's named
  twice; any other logger, a call that isn't a statement, and `Log(level, …)` get the template without the check.
- **Unlike C#,** where a `$"…"` here makes one string, losing the fields (CA2254 warns about it), in Piper it's the
  way to write them. A plain string is logged as it is, and a call that already passes arguments is left alone.

### Attributes

.NET attributes go before a declaration, field or parameter, as in C#:

```piper
using System;
using System.Text.Json.Serialization;

record Person([JsonPropertyName("first_name")] first: string, age: int);

[Obsolete("Use parse.")]
fn LegacyParse(text: string) => int = int.Parse(text);
```

- **Names:** `Obsolete` means `ObsoleteAttribute` (tried first) or `Obsolete`, found like any type name, so it needs a `using` or a qualified name (`System.Obsolete`). It must be a .NET attribute class; Piper can't declare attributes.
- **Arguments** are the constructor's, which must be constants (literals, [`const`s](#constants), `typeof(…)`, `nameof(…)`, .NET enum members such as `AttributeTargets.Method`, constant fields, and operators on those), followed by `Name = value` for the attribute's settable properties and fields: `[Obsolete("Old", DiagnosticId = "APP001")]`. Several attributes can share brackets: `[Serializable, Obsolete]`.
- **Where they go:** on records, enums, enum variants (`[Status(404)] UnknownBook(code: string)`, on the variant's C# class), traits and classes (C# classes and interfaces), functions, methods and constructors, any of their parameters (a class's own too: `class Shop([FromKeyedServices("fast")] cache: Cache)`), record and variant fields, and a class's fields, properties and indexers (see [Classes](#classes) for where a class field's attribute lands). A record field's attribute goes on the C# property when it applies to properties (`[property: …]`, so System.Text.Json and similar see it), otherwise on the backing field, otherwise the constructor parameter. An attribute that can't go where it's written (`[Serializable]` on a function) is an error, as is repeating one that doesn't allow it. A `newtype` is a C# struct, so an attribute for classes alone can't go on one.
- **C#'s own rules** for a few are kept. `[AttributeUsage]` goes only on a class deriving from `Attribute`. `[Conditional("DEBUG")]` goes on a function that gives nothing back, as calls to it are left out where the symbol isn't defined: not an async one, a trait's, one implementing a trait's or an override, and one that has it can't be used as a value. `[CallerLineNumber]`, `[CallerMemberName]`, `[CallerFilePath]` and `[CallerArgumentExpression]` need a parameter with a default, of a type that holds what they give (`[CallerLineNumber] line: int = 0`). Those the C# compiler adds itself, such as `[Extension]`, can't be written. For attributes Piper has no check of its own for, what C# doesn't allow is an error at the attribute, with C#'s explanation (PIP0524): `C# doesn't allow 'ModuleInitializer' as it's used here: …`. It's found when the program is built or run, not as it's edited.
- **Targets:** `[target: …]` says where the attributes in its brackets go, as in C#: `[return: NotNullIfNotNull("text")]` on a function's return value. A function or method has `method:` (the default) and `return:`; a record or variant field `property:`, `field:` and `param:` (its constructor parameter); a class field the places it has (`property:` and `field:` for an automatic property, `field:` for a private field); a parameter `param:`; a type or variant `type:`. Another target is an error that lists these (`'type:' isn't an attribute target for a function; use 'method:' or 'return:'`), and an attribute that can't go on the target named is an error as above. An attribute that doesn't allow repeats can still appear once per target: `[Obsolete] [return: NotNull]`.
- **Decorators:** a plugin can handle an attribute itself, such as the `aspects` plugin's `[Trace]` and `[Retry(3)]`,
  rewriting the function it's on at compile time. Such an attribute isn't a .NET attribute and isn't passed on to C#.
  See [Decorators](plugins.md#decorators).
- **`[Obsolete]`** on a Piper declaration makes each use of it a warning, `'F' is obsolete: message` (an error with `[Obsolete("…", true)]`), as in C#. Uses of obsolete .NET types, methods, constructors, properties, fields and events are reported the same way (`'WebClient' is obsolete: … Use HttpClient instead.`): reading or setting a property, also in an object initializer, and subscribing to an event or unsubscribing from it. A property whose getter or setter alone is obsolete is reported where that one is used: setting it, reading it, or both for `+=`. On an enum variant, building it or matching it is the use (`Shape.Round(1.0)`, `Shape.Round(r) => …`); the enum's own `Name`, `Values` and `Parse`, which name every variant, aren't.

### `nameof` and `typeof`

They're as in C#:

```piper
nameof(order)          // "order": a variable, parameter, field or function
nameof(order.Total)    // "Total": a member, through a value
nameof(Order.Total)    // "Total": a member, through its type, even an instance one
nameof(Shape.Circle)   // "Circle": an enum variant
typeof(Point)          // the System.Type of Point
typeof(List<string>)
typeof(List<>)         // an open generic, any List
typeof(Dictionary<,>)  // with a comma for each argument after the first

[JsonDerivedType(typeof(Circle), "circle")]
class Shape { }
```

- **`nameof`** gives the last part of a name as a constant string. The name must refer to something: a variable,
  parameter, field, function, type, member, enum variant or namespace. So a misspelled name is an error, and renaming
  what it names in the editor renames it too. Other expressions (`nameof(1 + 2)`) are errors.
- **`typeof`** gives a type's `System.Type`. Piper's types are what they compile to: `typeof(int?)` is the runtime's
  `Option<int>`. A generic type with its arguments left out, `typeof(List<>)`, is its definition, which .NET calls an open
  generic. It's a type only there: a variable or parameter can't be a `List<>`.
- **Keywords:** both are keywords only before a `(`, so they can still name things elsewhere.

### Named arguments and default values

As in C#, a parameter (or record field) can have a default value, and a call can name its arguments:

```piper
fn Connect(host: string, port: int = 443, retries: int = 3) => Connection = …;

Connect("example.com");
Connect("example.com", retries: 5);
Connect(retries: 1, host: "localhost");

record Options(verbose: bool = false, label: string? = null);
let quiet = Options();
```

- **Defaults** must be constants (literals, [`const`s](#constants), .NET constants and enum members, operators on those) or `null` for an optional, and come after the parameters without them. As in C#, only a number, `bool`, `char`, `string` or .NET enum can have one other than `null`: for another type, such as `object`, write `o: object? = null` and use `o ?? "hi"`. Operators can't have them.
- **An optional's default** can be a value, `retries: int? = 5`: leaving it out gives 5, and `null` gives none. .NET can't keep such a default, so Piper gives it in each call, and JSON, a [form](plugins.md) and dependency injection that leave it out have it too. C# code calling the function has to pass it, and those before it (a class has a constructor without them).
- **Named arguments** come after the positional ones, each naming a parameter once; parameters with defaults can be left out. Arguments are evaluated in the order they're written, whatever order the parameters are in.
- **They work for** Piper functions, methods, records and enum variants (`Shape.Rect(height: 3.0, width: 2.0)`, `Some(value: 3)`), and .NET methods and constructors (`Math.Round(x, digits: 2)`, `DateTime(year: 2026, month: 3, day: 14)`). Not for function values (lambdas and delegates) or attributes, whose properties are set with `Name = value`.
- **Through traits:** a trait method's defaults apply when it's called through a generic bound too.
- **`params`:** a function's or method's last parameter can take any number of arguments as an array, as in C#:

  ```piper
  fn Log(format: string, params args: object[]) { PrintLine(string.Format(format, args)); }

  Log("{0} of {1}", 1, 2);   // args is [1, 2]
  Log("none");               // args is empty
  Log("{0}", values);        // an object[] is passed as the array itself
  ```

  - **Its type** is an array (`int[]`, `T[]`). It can follow parameters with defaults, but can't have one itself: left
    out, it's empty.
  - **Where it can be:** functions and methods. Not records, constructors, indexers or operators.
  - **In the C#** it's `params`, so C# code calling a Piper library can use it too.

### Constants

`const` names a value known when compiling, as in C#, declared as `let` is: the type can be left out.

```piper
const MaxRetries: int = 5;
const Greeting = $"Hello, {Product}";
const Product = "Piper";              // in any order, in any file
const Timeout = 30s;

class Page(size: int = DefaultSize) {
    public const DefaultSize = 20;    // Page.DefaultSize elsewhere
}

[Obsolete(Greeting)]
fn Describe(n: int, limit: int = MaxRetries) => string = match n {
    MaxRetries => "the last try",
    0..MaxRetries => "a try",
    > Page.DefaultSize => "far too many",
    _ => "too many",
};
```

- **Where:** at the top level, in a class (private unless `public` or `protected`, as fields are, and used through the
  class, `Page.DefaultSize`, or bare inside it), in an extend block of a type declared in Piper (public unless
  `private`, as its methods are: `extend Point { const Max = 100; }` is `Point.Max`, or `Max` in the block; a record's or
  enum's only place for them), and in a block, which sees it from there on. A trait declares one each implementing type
  gives ([trait constants](#traits)).
- **Types:** numbers, `bool`, `char`, `string`, durations (`TimeSpan`) and .NET enums. Not optionals, records or newtypes.
- **Values:** literals, other constants, .NET constants (`int.MaxValue`) and enum members, `nameof`, casts, and
  operators on those; strings joined with `+` or interpolated from constant strings. Arithmetic is checked, as for any
  constant. Durations add, subtract, and multiply or divide by numbers (`const Long = 2 * Timeout;`), and one divided
  by another is a `double`. Anything else (a call, say) is an error (PIP0411), as is a constant that depends on
  itself (PIP0412).
- **Uses:** anywhere a literal can go: [patterns](#pattern-matching), attribute arguments, default values, and
  conversions that depend on the value (`let b: byte = MaxRetries;`). As with a literal, a duration can be a pattern but
  not an attribute argument or default value. A .NET enum's member is a pattern written out (`DayOfWeek.Sunday`) or
  through a constant; as in C#, a match on one needs a `_`, since an enum can hold any number.
- **In patterns,** a bare name that's a constant matches its value, as in C#, where any other name binds. A nearer
  variable of the name hides the constant, and a variant of the matched enum comes first. The names in `c: Circle` and
  `...rest` always bind.
- **In the C#** each use is the value itself. Constants that aren't private are also `const` fields, for C# to use (a
  duration is `static readonly`); as in C#, code compiled against a library keeps the value it was compiled with. An
  executable leaves top-level ones out.

### Type aliases

`type Name = Type;` gives a type another name, as C#'s `using Name = Type;`:

```piper
type Lookup = Dictionary<string, List<Point>>;
type Money = decimal;
type Handler = (int) => string;

let prices: List<Money> = [1.5m];
let total: decimal = prices[0];   // Money is decimal: they mix freely
```

- **Just a name:** an alias is interchangeable with its type everywhere, and leaves nothing in the C#. To make a type
  that can't be mixed up with another (an `Email` that isn't any `string`), declare a [newtype](#newtypes).
- **What it can name:** any type (generic ones constructed, tuples, function types and other aliases), in any order in
  the program. A cycle (`type A = B; type B = A;`) is an error, as are type parameters on the alias, which C# doesn't
  allow either.
- **Visibility:** an alias belongs to its namespace (`Shop.Cart`) unless it's `private`, which keeps it to its file.

### Newtypes

`newtype Name = Type;` makes a distinct type over a value, as Rust's and Haskell's newtypes, F#'s single-case unions
and Kotlin's value classes do. Where an alias is another name for the same type, a newtype can't be mixed up with
its type, or with another newtype over it:

```piper
newtype IssueId = int;
newtype ProjectId = int;
newtype Email = string requires value.Contains("@");

fn FindIssue(id: IssueId) => Issue? { … }

FindIssue(IssueId(5))         // fine
FindIssue(ProjectId(5))       // error: Cannot convert type 'ProjectId' to 'IssueId'
FindIssue(5)                  // error: Cannot convert type 'int' to 'IssueId'
let n: int = IssueId(5);      // error: write IssueId(5).value
```

- **What it is:** a [record struct](#types) with one field, `value`: `newtype IssueId = int;` is
  `record struct IssueId(value: int);`. So it's made as `IssueId(5)`, its value is `id.value`, and it has a record's
  equality, patterns (`IssueId(5)`), spread (`{ ...id, value: 6 }`) and `extend` methods and operators. As a struct,
  it costs nothing: no allocation, just its value.
- **Comparing:** one whose value can be compared (a number, string or char, or a .NET type implementing
  `IComparable<T>`) has `<`, `<=`, `>` and `>=`, by its value: `price < limit` for a `newtype Money = decimal;`.
- **Nothing else passes through implicitly:** an `IssueId` has no `+`, and isn't an `int`. Add what makes sense with
  `extend` (`operator +` on a `Price`, a `Next()` on an id).
- **Invariants:** `requires` checks the value when one is made, as for any record: `Email("nobody")` throws an
  `ArgumentException`.
- **It stands for its value:**
  - **Printing and interpolation:** an `IssueId(5)` prints as `5`, and goes into a string or URL as `5`. A numeric
    one takes format specifiers (`{id:D5}`), and one whose value is comparable sorts by it (`ids.Order()`, LINQ's `OrderBy`).
  - **JSON:** it's its value: `5`, or `"ada@example.com"`, not `{"value": 5}`. JSON its invariants reject is a
    `JsonException` (a 400 from an API), as for records. As a dictionary's key it's its value as a property name: a
    `Dictionary<IssueId, string>` is `{"5": "five"}`.
  - **Parsing:** `IssueId.Parse("5")` is `Some(IssueId(5))`, and None for text that isn't a number, or whose value
    its invariants reject. Numbers are read in the invariant culture. It's there when the value can be read from
    text (a string, a number, `bool`, `char`, or a .NET type with a `TryParse`, such as `Guid` or `DateOnly`), unless
    the newtype declares its own `Parse`.
  - **Web APIs:** it also has the static `TryParse` ASP.NET Core binds route and query values with, so an endpoint
    can take `(id: IssueId)` from `/issues/{id:int}`.
  - **Databases:** the [data plugin](plugins.md) stores it as its value (an `IssueId` column is an int column, an
    optional one nullable), and numbers new rows for a key that's a newtype of `int` or `long`, as for an `int` key.
    A key that's a newtype of a `Guid` is stored as the program made it (see below).
- **New ids:** a newtype of a `Guid` has `New()`, making a new one: `OrderId.New()`. It's time-ordered (a version 7
  UUID, `Guid.CreateVersion7()`), so ids made later sort later and an index over them stays in order, and it can be
  made anywhere (a client, an actor, another node) before anything is saved, as an event sent through an outbox needs.
  A newtype can declare its own `New` instead. In a [simulated test](#simulated-tests) the id is the run's own, repeating by
  seed; in a workflow it's an error outside an `activity`, as any new id is (`OrderId(await flow.NewGuid())` records
  one).

  ```piper
  newtype OrderId = Guid;
  record Order(id: OrderId, customer: string);

  let order = Order(OrderId.New(), "ada");     // its id before it's stored
  ```
- **Defaults:** like any record struct, an array of newtypes can be made empty (`IssueId[3]`) only when the value's
  default is a value: so `Email[3]` is an error, as its strings would be null.
- **Type parameters:** `newtype Id<T> = Guid;` is a phantom-typed id: `T` isn't in the value, only in the type, so
  an `Id<Issue>` isn't an `Id<Project>` (one can't be passed, or compared, as the other), though both hold a `Guid`.
  Write the type argument when making one (`Id<Issue>(guid)`, or `Id<Issue>.Parse(text)`), as it can't be inferred
  from the value. The value can use the parameters too (`newtype Tagged<T> = T;`). Everything above holds for each
  instantiation: an `Id<Issue>` prints, compares, parses and is stored as its `Guid`.

### Lambdas and function values

A function type `(int, int) => bool` is the .NET delegate `Func<int, int, bool>`, and one returning unit is an
`Action`. They pass straight to .NET APIs, and other delegate types (`Comparison<T>`, `Predicate<T>`) are accepted where expected.

```piper
let increment: (int) => int = x => x + 1;     // parameter types come from the expected type
let add = (a: int, b: int) => a + b;          // or from annotations: add is (int, int) => int
let total = Apply(Doubled, 21);              // a top-level function is a value too
let twice: (int) => int = identity;           // a generic one takes its type arguments from the expected type
let echo = identity<string>;                  // or from explicit ones
names.Sort((a, b) => a.Length - b.Length);    // a .NET delegate type
```

- A lambda's return type is the expected one, or else the common type of its body's value and its `return`s.
- Lambdas capture variables by reference, as in C#, so `n => { total += n; }` updates `total`.
- Each iteration of a `for` loop has its own loop variable, over a range as over a collection, so
  `for i in 0..<3 { actions.Add(() => i); }` captures 0, 1 and 2.
- An error in a lambda passed to an overloaded .NET method is reported in the lambda, not as "no overload accepts
  these arguments", when its parameters say which overload is meant.
- A lambda without annotations needs an expected function type; a lambda with too few or many parameters for it is an error.
- A parameter named `_` binds nothing, so a lambda can have several: `window.Opened += (_, _) => Load();`.
- **A function named as a value** (top-level, local, or a static method of a record, enum or class: `Point.Make`)
  converts to any delegate type with its signature, as a C# method group does: `numbers.ConvertAll(Square)` (a
  `Converter`), `numbers.FindAll(IsEven)` (a `Predicate`), `words.Sort(ByLength)` (a `Comparison`), `Thread(Work)` (a
  `ThreadStart`). A generic .NET method infers its type arguments from the function's: `Array.ConvertAll(array, Describe)`.
  A variable holding a function is a delegate already, and, as in C#, doesn't convert to another delegate type.

### Queries and expression trees

A lambda passed where .NET takes an `Expression<Func<…>>` is an **expression tree**, as in C#: the method gets a
description of the lambda, which it can read, rather than code to run. That's how `IQueryable` works: a query
provider such as EF Core translates the description to SQL.

```piper
let adults = db.People.Where(p => p.age >= 18).OrderBy(p => p.name);   // Queryable's operators: becomes SQL
let isAdult: Expression<Func<int, bool>> = age => age >= 18;            // a tree, which can be compiled and run
PrintLine(isAdult);                                                     // age => (age >= 18)
```

- **Which operators:** a query on an `IQueryable` uses `Queryable`'s operators (`Where`, `Select`, `OrderBy`…), as in
  C#, not `Enumerable`'s, which would run it in memory. A query on a list is still `Enumerable`'s, with plain delegates.
- **What it can contain:** a single expression, as C# requires, since a provider reads it rather than running it.
  Comparisons, arithmetic, `&&`/`||`, member access, method calls, string interpolation, `if … else …` (C#'s `?:`),
  nested lambdas (`g => g.Any(n => n > 4)`), and `??`, `?.` and `== None` on an optional are fine.
- **What it can't** (PIP0397): statements or a block body, assignment, `await`, `throw`, `match`, `is` patterns,
  tuples, and `?`, which returns early. Read an optional with `?.` and `??` instead of matching on it.
- **`p.email?.Length ?? 0`** is a condition in the tree, `p.email.IsSome ? p.email.Value.Length : 0`, as C#'s trees can't hold a
  `?.` either. [EF Core](plugins.md) turns it into SQL. Another provider has to know Piper's `Option` to read it.

### Local functions

A function can be declared inside a block, as in C#:

```piper
fn Report(items: List<int>) {
    let limit = 10;
    fn Fib(n: int) => int = if n < 2 { n } else { Fib(n - 1) + Fib(n - 2) };   // can call itself
    fn Over(n: int) => bool { n > limit }                                       // captures `limit`
    for item in items {
        if Over(item) { PrintLine($"{item}: too big"); } else { PrintLine(Fib(item)); }
    }
}
```

- **Scope:** usable anywhere in its block, even before the declaration, so local functions can call each other.
- **Captures:** the variables around it, by reference, as a lambda does. In a loop, each iteration's variable.
- **Signatures:** can be generic, `async` or iterators, take defaults and `requires` clauses, and be passed as values,
  like any function. `return` leaves the local function.
- **Layout:** write it indented. An `fn` at the very start of a line inside a block is taken to be the next top-level
  function, so a forgotten `}` gives one clear error rather than swallowing the rest of the file.
- **In C#:** each is a C# local function.

### Trailing closures

A block after a call is its last argument, as a lambda, as in Kotlin and Swift. This lets a library function read like
a statement:

```piper
Repeat(3) { i => PrintLine(i); }          // Repeat(3, i => { PrintLine(i); })
Guarded { RiskyWork(); }                      // Guarded(() => { RiskyWork(); }): the closure is the only argument
let total = Measure("sum") { numbers.Sum() }; // the block's value is the closure's
names.Sort() { (a, b) => a.Length - b.Length }
```

- The block may start with lambda parameters and `=>`. Without them, the closure has none.
- A statement ending with a trailing closure needs no `;`.
- In an `if`, `while`, `for`, `match` or `requires` head, a `{` is the body (`if ready { … }`). A closure there must be
  inside brackets.
- After the closure, `.`, `?.` and `?` continue the expression. A `(`, `[` or `{` starts the next statement.

- A closure that awaits (outside a lambda of its own) is async, as if written `async () => { … }`. One that doesn't is
  synchronous, even in an `async fn`.

It's only syntax: the call is bound exactly as if the lambda were written in the parentheses.

### Plugins

A compiler plugin, listed in `piper.json`'s `"plugins"`, adds keywords that start a statement or a top-level
declaration, such as `parallel for x in items { … }`. The plugin rewrites its construct into ordinary Piper as it's
parsed, so everything after parsing, including type checking and errors, works as for code the user wrote. A plugin
keyword is still an ordinary name wherever its construct can't start. See [plugins.md](plugins.md).

### Collections

- **Literals:** `[1, 2, 3]` is a `List<int>`. The element type comes from the expected type (`List<T>`, `IEnumerable<T>`, `IReadOnlyList<T>`, … or a .NET array) or else the elements' common type. `[]` needs an expected type. Elements that have no type of their own (`None`, `null`, `Ok(…)` and `Err(…)`, `[]`, a lambda with untyped parameters) take the others' common type, as if it were written: `[None, None, Some("ada")]` is a `List<string?>`, and `[[1], []]` a `List<List<int>>`. With nothing else to go on (`[None]`), it needs an annotation.
- **Spread:** `[0, ...xs, 4]` puts every item of a sequence (a list, array, string, LINQ result or iterator: anything that is an `IEnumerable<T>`) into the literal, in order, as C#'s `[0, ..xs, 4]`. Piper's `..` is only a range, so C#'s spelling is an error saying to write `...` (PIP0116), here and in a record's spread or a list pattern. Its items count towards the common element type, and widen as C# allows (`let ys: long[] = [...ints];`), but not to an optional or a tuple of other element types.
- **Dictionaries:** `["Ada": 36, "Alan": 41]` is a `Dictionary<string, int>`, as Swift writes one (C# has no dictionary literal; this is its `new() { ["Ada"] = 36, … }`).
  - **When a literal is one:** when it has a `key: value` entry, or a `Dictionary`, `IDictionary` or `IReadOnlyDictionary` is expected, so `let none: Dictionary<string, int> = [];` is an empty one. Every element is then an entry or a spread (PIP0396).
  - **Types:** the key and value types come from the expected type, or else the entries' and spreads' common types, so `[1: 0.5, 2L: 2]` is a `Dictionary<long, double>`.
  - **Spreads** add another dictionary's entries, or any sequence of `KeyValuePair`s: `[...defaults, "port": "8080"]`. The pairs must be of the dictionary's key and value types exactly (PIP0310).
  - **Later keys win:** entries are added in order, setting the indexer, so a later key replaces an earlier one; overrides go after the defaults they change. A key written twice as a constant is an error (PIP0395).
  - **Order:** keys and values are evaluated in the order written.
- **Ranges:** `for i in 1..10` counts from 1 to 10, including 10, as in Swift; `for i in 0..<items.Count` stops before the end, for indexes. Ranges only appear in `for` loops, slices and patterns.
  - **What they count:** `int` and `long` (a `long` at either end makes it a `long`), or characters from one to
    another (`for c in 'a'..'z'`; `'a'..122` is an error). The start and end are worked out once, before the loop, and a
    range whose start is past its end runs no times: a warning (PIP0419) when both are constants (`for i in 5..1`).
  - **Steps:** `for i in 0..<n by 2` counts by two, and a negative step counts down: `for i in 10..0 by -1` is 10 to 0.
    The loop never passes its end (`0..10 by 3` is 0, 3, 6, 9), so `..` includes the end only if a step lands on it.
    The step is worked out once, after the start and end, and can be any integer expression (a character range steps
    by an `int`; a `long` step makes the range a `long`). A step of zero is an error when it's a constant (PIP0418),
    and otherwise throws an `ArgumentOutOfRangeException` before the loop starts. `by` only steps a range: a
    collection has no step (PIP0417).
  - **The largest value:** a range can end at its type's largest value (`..int.MaxValue`) and stops there, where C#'s
    `i <= end; i++` would wrap around and never stop.
- **`for x in collection`** works on anything implementing `IEnumerable<T>`: lists, arrays, strings (as `char`s), dictionaries and LINQ results.
- **Indexing:** `xs[i]` on arrays and on any .NET type with an indexer.
- **From the end:** `xs[^1]` is the last element and `xs[^2]` the one before, as in C#. It works on arrays, strings and .NET types with an int indexer and a `Length` or `Count`, such as `List<T>`. `^0` is past the end, so `xs[^0]` is an error.
- **Slices:** `xs[1..3]` is the elements from index 1 to 3. As in a `for` loop, a range includes its end unless it's `..<`, so `xs[1..<3]` is C#'s `xs[1..3]`.
  - **Open ends:** either end can be left out (`xs[2..]`, `xs[..<2]`, `xs[..]`), and either can count from the end. `xs[1..^1]` runs to the last element, and `xs[1..<^1]` stops before it.
  - **What can be sliced:** arrays and strings give another array or string. A .NET type with a `Slice(int, int)` method returning its own type and a `Length` or `Count`, such as `List<T>` or `Span<T>`, gives what its `Slice` does. A slice is a copy, except of a span.
  - **The only argument:** a slice or `^` index is the only thing in the brackets.

  ```piper
  let xs = [10, 20, 30, 40, 50];
  xs[^1]       // 50
  xs[1..3]     // [20, 30, 40]
  xs[1..<3]    // [20, 30]
  xs[^2..]     // [40, 50]
  "Piper language"[..4]   // "Piper"
  ```
- **Arrays:** `int[]` is an array of int and `int[,]` a two-dimensional one, as in C#. `let xs: int[] = [1, 2, 3];` makes one from a literal, and `int[5]` or `double[2, 3]` creates one of default values, like C#'s `new int[5]`. That needs an element type whose default isn't null (numbers, bool, char, optionals, .NET structs and tuples of those): `string[3]` is an error, as its elements would be null, but `string?[3]` (three `None`s) is fine.

### Tuples and deconstruction

Tuples are C#'s value tuples. Elements can be named, and are read by name or as `Item1`, `Item2`, …. Tuples from .NET keep their element names, so `Math.DivRem(20, 6).Quotient` works.

```piper
fn Divide(a: int, b: int) => (quotient: int, remainder: int) = (a / b, a % b);

let result = Divide(17, 5);
PrintLine($"{result.quotient} r {result.remainder}");
let (q, r) = Divide(7, 2);                    // deconstruction: tuples, records, .NET types with Deconstruct
let (x, (_, z)) = (1, (2, 3));                // nested; _ discards
(a, b) = (b, a);                              // into existing vars: the right side is evaluated first
for (name, age) in ages { … }                 // a Dictionary's KeyValuePairs deconstruct
match cell { (0, 0) => "origin", (0, _) | (_, 0) => "axis", _ => "elsewhere" }
```

- **Names** are inferred from variables and members, as in C#: `(name, p.x)` has elements `name` and `x`. They're part of the type but not of its identity: `(x: int, y: int)` and `(int, int)` convert to each other.
- **Conversions** go element by element: `let t: (long, int?) = (1, 2);`.
- **Equality:** `==` compares element by element, for elements that support `==`.
- **Records** deconstruct into their fields, in order: `let (x, y) = point;`.
- **Patterns:** `(p1, p2)` matches a tuple, and exhaustiveness checks it like a record: `match (a, b) { (true, true) => …, (true, false) | (false, true) => …, (false, false) => … }` is exhaustive.
- A tuple has at least two elements; .NET methods taking or returning tuples work up to seven.

### Threads and locks

Most of what Piper code shares is safe on several threads, as `let` bindings and records can't change. For what can
change:

- **`lock gate { … }`** (or `lock (gate) { … }`) runs the block holding `gate`'s lock, so one thread at a time does,
  as C#'s `lock`. It's a keyword only at the start of a statement, so `lock` can still be a name.
  - **What to lock:** a .NET 9 `System.Threading.Lock` (`let gate = Lock();`) is best; any object (a reference type)
    will do. A value (an `int`, a tuple, an optional) is an error, as each lock would hold a copy.
  - **No awaiting:** the block can't `await`, as the code after an await may run on another thread, which wouldn't
    hold the lock. For async code, use a `SemaphoreSlim` and `await gate.WaitAsync()`.
- **Interlocked:** `Interlocked.Increment(ref count)` and `Interlocked.Add(ref total, n)` change a number atomically.
- **Actors**, from the actors plugin, keep state that one message at a time changes; see [plugins](plugins.md).

**Data races** are warnings (PIP0387). In code that runs on several threads at once, changing what other threads use,
outside a `lock`, is reported:

```piper
mut total = 0;
parallel for n in numbers {
    total += n;             // warning: 'total' is changed on several threads at once here, so updates can be lost
}
Parallel.ForEach(items, item => {
    names.Add(item.Name);   // warning: 'names' is a List<string>, which isn't safe to change on several threads at once
});
```

- **What runs at once:** the body of `Parallel.For`, `Parallel.ForEach` and `Parallel.Invoke` (and the parallel
  plugin's `parallel for`) runs alongside itself. The `Task.Run` lambdas passed together to `Task.WhenAll` or
  `Task.WaitAll` (and the statements of `concurrency { }`) run alongside each other.
- **What's reported:** assigning a variable or field from outside the lambda, changing a `List`, `Dictionary`,
  `HashSet` or other collection from outside it, and calling a method of a Piper class that changes it
  (`cart.AddItem(n)`). Which methods change their object is inferred: one that assigns a field, changes a collection a
  field holds, or calls one that does, outside a `lock`. A class marked `[Shareable]` is taken at its word. For a
  group of tasks, only what another task in the group uses too.
- **What isn't:** anything inside a `lock`, `Interlocked` calls, what the lambda declares itself, and reading.

**Shared state.** The compiler infers from types what's safe to share between threads, with nothing to write:

- **Shareable:** Piper's builtin types, records, enums and tuples of shareable values, immutable collections, and a
  class whose fields are all `let` and hold shareable values. So are concurrent collections (`ConcurrentDictionary`),
  `Lock`, `SemaphoreSlim`, `Task`, `HttpClient`, `ILogger` and the other .NET types documented as safe on several
  threads; traits, functions and .NET interfaces other than collections, which say nothing either way; and Piper's
  actor systems, buses and workflow engines. A `List`, a `Dictionary`, an array, a `StringBuilder` and other .NET
  classes aren't.
- **Guarded by a lock:** a private field, `mut` or holding a `List`, that the program only uses inside a `lock` (its
  class's constructors aside) makes its class shareable. A use in a lambda made inside the lock doesn't count, as it
  may run after the lock is let go; nor can a public field be guarded, as code elsewhere could use it.

```piper
class Store {
    let gate = Lock();
    let names: List<string> = [];
    mut count = 0;

    fn Add(name: string) { lock gate { names.Add(name); count += 1; } }
    fn Count() => int { lock gate { return count; } }
}
```

- **`[Shareable]`** (with `using Piper.Runtime;`) on a class says it's safe on several threads by means the compiler
  can't see, such as `Interlocked`, as Swift's `@unchecked Sendable` does. It's taken on trust, and its hover says so;
  its fields aren't checked where a value must be shareable. It doesn't make the class immutable, or data, and a class
  deriving from it has its own fields checked.

```piper
[Shareable]
class Hits {
    mut count = 0;
    fn Hit() => int = Interlocked.Increment(ref count);
}
```

It's checked where a value is shared:

- **A static field** holding what isn't shareable is a warning (PIP0421): one value, which every thread sees.
  `static let cache: List<string> = [];` is reported unless it's only used inside a `lock`; `static mut issued = 0;`
  isn't (changing it from several threads at once is a data race, above).
- **A singleton** in `services`, a `server` or a `host` whose class has a `mut` field or holds what isn't shareable,
  outside a lock, is a warning: one instance, used by every request at once (see [plugins](plugins.md)).
- **A workflow's** input, result, activities' results, signals and recorded values must be data (records, enums,
  builtin types, immutable collections), as they're saved and replayed: anything else is an error.
- **An actor's messages:** shareable in one process, data across processes.

### Async and await

As in C#: an `async fn` returns `Task<T>`, `Task`, `ValueTask<T>` or `ValueTask`, and its body produces the `T` (or
nothing), awaiting as it goes.

```piper
using System.Net.Http;
using System.Threading.Tasks;

async fn PageLength(client: HttpClient, url: string) => Task<int> {
    let body = await client.GetStringAsync(url);
    body.Length
}

async fn Main() {                              // no return type: a plain Task
    using let client = HttpClient();
    let lengths = await Task.WhenAll(["https://a.example", "https://b.example"].Select(async url => await PageLength(client, url)));
    PrintLine(lengths.Sum());
}
```

- **`await x`** works on anything awaitable by C#'s rules: a Task, a ValueTask, `ConfigureAwait(false)`, or any type with a `GetAwaiter()`. Its value is the result (`int` for a `Task<int>`; nothing for a plain `Task`). It can appear anywhere in an expression: `if await Ready() { … }`, `$"{await Name()}"`.
- **Async lambdas:** `async x => await F(x)` and `async () => { … }`, as values of `(int) => Task<int>` and the like, or for .NET APIs such as `Task.Run` and LINQ.
- **Async event handlers:** an event's handler can be async though it returns nothing, as C#'s `async void`:
  `button.Click += async (_, e) => { await Save(); }`, for Piper's events and .NET's. Only there: anywhere else an
  async lambda must return a Task. What a handler throws surfaces on the event's synchronization context (the UI
  thread), as in C#; to report it instead, catch it in the handler, or run a `[Command]`, whose `OnCommandFailed` hears
  of it.
- **`async fn Main()`** may be the entry point.
- **`await for x in stream { … }`** iterates an `IAsyncEnumerable<T>` (C#'s `await foreach`), and **`await using`** disposes an `IAsyncDisposable` with `DisposeAsync`.
- `await` only works in an async function or lambda. An async function with no `await` gets a warning, as in C#, since it runs synchronously. `async` and `await` are contextual keywords, as in C#, so they can still be names.
- A trait's required methods can't be `async` (it's part of a body, not a signature), but an implementation can be.
- **A task nothing waits for is a warning** (PIP0409): a call giving a `Task` or `ValueTask` whose value is thrown
  away, as `Save(order);` is, since if it fails, its exception is lost. That's a statement, the last expression of a
  block, `if` or `match` whose value isn't used, or the body of a lambda returning nothing
  (`let handler: Action = () => Save(order);`). It's reported in any function, not only async ones as C#'s CS4014
  is. `await` it, start it in a [`TaskScope`](#structured-concurrency-taskscope), or write `let _ = Save(order);` to
  drop it on purpose. A .NET method marked `[ObservedTask]` (Piper.Runtime) gives a task something else waits for, as
  `scope.Start` does.

### Structured concurrency: `TaskScope`

A task started with `Task.Run`, or an async call that isn't awaited, isn't tied to anything: it can outlive the code
that started it, and if nothing awaits it, its exception is lost. A `TaskScope` ties tasks to a block. They can't
outlive it, and their failures are reported:

```piper
await TaskScope.Run { scope =>
    for i in 1..3 {
        scope.Start { stop => RunWorker(i, stop) }   // each task is given the scope's CancellationToken
    }
    await Serve();
    scope.Cancel();                                  // the workers run until serving ends
}                                                    // every task the scope started has finished here
```

- **`TaskScope.Run { scope => … }`** finishes only when its body and every task the body started have finished. A
  body with a value gives it: `let total = await TaskScope.Run { scope => … await a + await b };`.
- **`scope.Start { stop => … }`** starts a task, giving it the scope's token, and returns its `Task` (or `Task<T>`),
  which can be awaited for its result. The scope waits for it either way.
- **At the end of the body** the scope waits for its tasks. Nothing is cancelled unless `scope.Cancel()` asks.
- **If the body throws,** the tasks are cancelled and waited for, then the exception is rethrown. A failed test can't
  leave workers running.
- **If a task fails** (with anything but cancellation), the scope is cancelled, so the other tasks, and anything in
  the body using `scope.Token`, stop. Once they have, `Run` throws the failure, the first if several failed, as
  `await Task.WhenAll` does.
- **An outer token:** `TaskScope.Run(stop) { scope => … }` is cancelled when `stop` is as well. The token comes first
  so the body can be a trailing closure.
- **Cancellation stays explicit,** as in C#: a task stops when it checks its token, or passes it to what it awaits
  (`Task.Delay(t, stop)`).
- **Simulated:** tasks start as `Task.Run`'s do, so a scope runs unchanged in a [simulated test](#simulated-tests).
- **Data races:** a scope's tasks run at once, so they're checked as the `Task.Run` lambdas given to `Task.WhenAll`
  together are (PIP0387, see [threads and locks](#threads-and-locks)): each with the others, or, started in a loop, with itself, as
  a parallel loop's body is. Several tasks `Add`ing to one `List` is a warning; a `ConcurrentBag` isn't.
- **A scope can't outlive its body** (PIP0410): stored in a variable or field from outside the body (`kept =
  Some(scope)`), held by a lambda kept for later (`later = () => scope.Cancel()`), or returned, it's a warning, as
  once `Run` has finished it can't start tasks, and cancelling it does nothing. Using it in the body and its tasks,
  reading `scope.Token`, and passing it to a function (`StartWorkers(scope)`) are fine.
- `TaskScope` is in Piper.Runtime, and needs no `using`.

**Whichever finishes first.** `TaskScope.First` starts each arm as a task in a scope of its own. It gives the result
of the first to finish, then cancels the others and waits for them, so none outlives the call. It replaces
`Task.WhenAny` and the cancellation written around it:

```piper
enum Outcome { Got(reply: Reply), TimedOut }

let outcome = await TaskScope.First(
    async stop => Outcome.Got(await jobs.Take(worker, stop)),
    TaskScope.After(30s, Outcome.TimedOut),           // a timeout: this value, unless cancelled first
);
```

- **Each arm** takes the token it's cancelled with, and every arm gives the same type, so it's usually an enum saying
  which one finished.
- **A failure** is thrown: by the first arm to finish, or by an arm that fails, rather than stopping, once it's
  cancelled. An arm stopping because it was cancelled isn't a failure.
- **An outer token:** `TaskScope.First(stop, …)` cancels every arm when `stop` is cancelled, and then throws an
  `OperationCanceledException`.
- **Ties:** if several arms have finished by the time it looks, it takes the first of them as written, as
  `Task.WhenAny` does.
- **`TaskScope.After(delay, value)`** is an arm giving `value` after `delay`. In a [simulated test](#simulated-tests)
  it runs on the simulation's clock, so a 30-second timeout takes no real time.
- **Data races:** the arms run at once, so they're checked against each other, as a scope's tasks are (PIP0387).

### Iterators: `yield`

As in C#, a function whose body contains `yield` is an iterator: it returns `IEnumerable<T>` (or `IEnumerator<T>`, or with
`async` `IAsyncEnumerable<T>`), produces values with `yield return` and stops with `yield break` or at its end. It runs
lazily, a step at a time as the caller iterates.

```piper
fn Fibonacci() => IEnumerable<long> {
    mut (a, b) = (0L, 1L);
    while true {                              // endless: callers take what they need
        yield return a;
        (a, b) = (b, a + b);
    }
}

PrintLine(string.Join(", ", Fibonacci().Take(10)));

async fn Ticks(count: int) => IAsyncEnumerable<int> {
    for i in 1..count {
        await Task.Delay(100);
        yield return i;
    }
}

await for tick in Ticks(3) { PrintLine(tick); }
```

- An iterator can't `return`; `yield break` ends it early.
- As in C#, `yield return` can't be inside a `try` that has a `catch`, and `yield` can't be in a `catch` or `finally`; a `try`/`finally` around `yield return` is fine (the `finally` runs when the caller stops iterating).
- Lambdas can't be iterators.

### Exceptions

Exceptions are .NET exceptions, for code that crosses into .NET; within Piper, prefer `Result`.

```piper
try {
    PrintLine(Divide(1, 0));
} catch (e: ArgumentException) {
    PrintLine($"caught: {e.Message}");
} catch (_) {                                 // no type: any exception; `_` binds nothing
    PrintLine("something else");
} finally {
    PrintLine("always");
}
```

- `throw e` throws any value deriving from `System.Exception`. It is an expression of type Never, so it fits anywhere a value is expected: `if ok { v } else { throw InvalidOperationException("…") }`.
- `catch (e)` without a type catches `System.Exception`. A clause made unreachable by an earlier one is an error, as in C#.
- `break`, `continue`, `return` and `?` can't leave a `finally` block.

### Disposing resources: `using`

As in C#, `using` disposes a value that implements `System.IDisposable` when it goes out of scope.

```piper
fn CountLines(path: string) => int {
    using let reader = File.OpenText(path);   // disposed when the function returns, by any path
    mut count = 0;
    while reader.ReadLine() is Some(_) {
        count += 1;
    }
    count
}

using (let writer = StringWriter()) {         // disposed after the block
    writer.Write("hello");
}
```

- A `using let` (or `using mut`) variable is disposed at the end of the block that declares it, even when that block is an expression, and can't be reassigned.
- `using (expression) { … }` disposes the value of any expression after the block.
- An Option of something disposable is disposed if it's Some, as C#'s `using` skips a null:
  `using let span = source.StartActivity("request");` (an `Activity?`, None when nothing listens).
- **Forgetting is a warning (PIP0413).** It covers a disposable made with its constructor and thrown away
  (`CancellationTokenSource();`), or kept in a `let` that's only ever read from (`reader.ReadLine()`) and never
  disposed. A value doesn't count if any of these happen:
  - it's disposed: `Dispose()`, `DisposeAsync()` or `Close()`;
  - it's deferred;
  - it's used any other way, such as returned, stored, passed to something that may own it from then on (as
    `StreamReader(stream)` does), matched, or captured by a lambda.

  Values from methods aren't followed, since a method may give out something it still owns. Neither are `mut`
  variables. Types with nothing to release (`MemoryStream`, `StringReader`, `StringWriter`, `Task`) and `HttpClient`,
  which is meant to be kept, are left out. .NET's own analyzers miss most of these in generated code.

### Cleaning up: `defer`

`defer` runs code when the enclosing block ends, however it ends: by reaching its end, `return`, `break`, `continue`, `?`
or an exception. It is Swift's `defer`, and C#'s `try`/`finally` without the nesting.

```piper
fn Copy(from: string, to: string) {
    let input = File.OpenRead(from);
    defer input.Close();
    let output = File.Create(to);
    defer { output.Flush(); output.Close(); }
    input.CopyTo(output);
}                                             // output is closed, then input
```

- The deferred code is a single expression followed by `;`, or a block.
- Several defers in a block run in reverse order, last first.
- It runs at the end of the block it is written in, not the function: a `defer` in a loop body runs at the end of every iteration. A block with a value computes the value first, then runs its defers.
- It sees the variables declared before it, but not after.
- Like a `finally` block, it can't leave: no `return`, `?`, `yield`, or `break`/`continue` out of an enclosing loop.

### Labelled loops

`break` and `continue` act on the innermost loop. To leave or go round an outer one, label it, as in Swift, Java and
Rust, and name the label: C# would need a `goto`, which Piper doesn't have.

```piper
outer: for row in grid {
    for cell in row {
        if cell == target { break outer; }        // leaves both loops
        if cell < 0 { continue outer; }           // on to the next row
    }
}
```

- **What can be labelled:** a `while`, `for` or `await for` loop, by a name and `:` before it. Labelling anything else is
  an error (PIP0112).
- **Which loops a label reaches:** only loops around the `break` or `continue`, in the same function or lambda. Naming
  one that isn't there is an error (PIP0392), as is giving a loop the label of a loop around it (PIP0391). Labels don't
  clash with variables, and loops one after another can share one.
- **In match arms:** `n => break outer,` works, as `break` does.
- **`while true`:** a loop that `break label;` leaves from a loop inside it ends, so code after it is reachable.
- **`defer` and `finally`** blocks between the jump and the labelled loop run as they're left, as for `break`. A jump
  can't leave a `defer` or `finally` block (PIP0284).

### Bindings

- **`let … else`** unwraps a value or leaves: `let Some(user) = Find(id) else { return Err("no user"); };` binds `user` for the rest of the block when the value matches the pattern, and otherwise runs the `else` block, which must leave (`return`, `break`, `continue` or `throw`). Any pattern that starts with `[` or a name followed by `(`, `.` or `{` works: `let [first, ...rest] = items else { return 0; };`, `let Circle(r) | Ring(r, _) = shape else { … };`. The else block can't see the pattern's variables, and a pattern that always matches is a warning.
- **Destructuring with `let`:** a pattern that always matches needs no else: `let Point(x, y) = p;`, `let Line(Point(x1, _), _) = line;`, `let Point { y: height } = p;`. One that can fail, such as `let Some(v) = i;`, is an error that suggests adding an else (there's no unchecked unwrap).

- `let` declares an immutable binding and `mut` a mutable one. Assigning to a `let` binding, a parameter or a `for` loop variable is a compile error.
- Shadowing is allowed in nested scopes (`let x = x + 1;` inside a block), but redeclaring a name in the same scope is not.
- Declarations at the top level can appear in any order.

### Expressions everywhere

- **Blocks are expressions.** A block's value is its final expression, written without a `;`: `let y = { let t = 2; t * 3 };`.
- **`if` is an expression.** `let s = if c { "a" } else { "b" };` gives both branches' common type. An `if` without `else` has type unit.
- **`c ? a : b`** is shorthand for `if c { a } else { b }`, as in C#: `count == 1 ? "item" : "items"`. It binds looser than everything but assignment, nests to the right (`n < low ? low : n > high ? high : n`), and has the same typing as the `if`.
  - A `?` is the conditional only when a `:` follows it in the same expression. Otherwise it's the `?` operator: `parse(s)? + 1`, `if x? { … }`.
  - Inside an interpolation hole, the `:` of `c ? a : b` isn't taken as a format specifier, as long as the `?` has a space after it: `$"{n == 1 ? "item" : "items"}"`, `$"{big ? price : 0.0:F2}"`.
- **Function bodies follow the same rule.** A function body's final expression is its return value. A function with a return type must end in a value or return on every path; as in C#, a `while true` loop with no `break` never ends, so a function may end with one.
- **Assignment is a statement-like expression of type unit,** so `a = b = c` is rejected.
- **Conditions must be `bool`.** There is no truthiness.

### The pipe operators: `|>` and `?>`

`x |> F(a, b)` is `F(x, a, b)`: the value on the left becomes the first argument of the call on the right, and
`x |> F` is `F(x)`. A chain of calls then reads in the order it runs.

```piper
let total = orders
    |> Enumerable.Where(o => o.paid)
    |> Enumerable.Sum(o => o.amount)
    |> Round(2);
```

- The right side is anything that can be called: a function, a function value, a record, or a .NET method (`|> Math.Abs`, `|> Enumerable.ToList()`).
- It binds looser than arithmetic and tighter than comparison, so `a + b |> F == c` is `F(a + b) == c`. Chains go left to right.
- It is plain call syntax, so it emits an ordinary C# call.

**`?>`** pipes only a value that's there. `x ?> F(a)` is `F(v, a)` when `x` is `Some(v)`, and `None` when it's `None`, so a chain of steps on an optional reads like one with `|>`:

```piper
let port = Environment.GetEnvironmentVariable("PORT")   // string?
    ?> int.TryParse                                     // int?, None if it isn't an int; skipped if None
    ?> Clamp(1024, 65535)
    ?? 8080;
```

- The result is optional. A step that already returns an optional isn't wrapped again (`Some(8) ?> Half ?> Half` is an `int?`), as with `?.`.
- On a `Result`, an `Ok(v)` goes into the step and an `Err` passes through unchanged: `ParsePort(text) ?> CheckRange`. A step returning a plain value gives `Ok` of it; one returning a `Result` (with the same error type) is used as it is.
- A step with no value (`?> PrintLine`) runs only when there's a value, and the whole expression has type unit.
- It has `|>`'s precedence, so they mix: in `x ?> F |> G`, G receives the optional.
- The left side must be an optional or a `Result`; for anything else, use `|>`.
- Write it without a space: `x? > y`, with one, is still the `?` operator followed by a comparison.

### Evaluation order

Evaluation is strictly left to right, including operands that contain blocks.
- `x += e` reads `x` before evaluating `e`.
- `x |> F(a)` evaluates `F`, then `x`, then `a`, as the call `F(x, a)` would.
- The right-hand side of `&&` or `||` is evaluated only when needed.
- The upper bound of `for i in a..<b` is evaluated once.

### Preconditions and invariants

A function, method (a trait's too) or operator can state what its arguments must satisfy, a record or enum variant
what its fields must, and a class what its constructor's arguments must, with `requires` clauses:

```piper
fn Sqrt(x: double) => double
    requires x >= 0.0
= Math.Sqrt(x);

fn Withdraw(amount: decimal, balance: decimal) => decimal
    requires amount > 0
    requires amount <= balance
= balance - amount;

record Percentage(value: int) requires value >= 0 && value <= 100;

class Grid(width: int, height: int) requires width > 0, height > 0 { … }
```

- **Conditions** are `bool` expressions over the parameters (and `this` in an instance method), a record's fields, or a class's constructor parameters (and its static fields and methods). As in an `if`, they can bind with `is`: `requires count is Some(n) && n > 0`.
  Separate several with commas, or write several `requires` clauses; each is checked on its own.
- **At run time** every call checks its function's preconditions before the body runs. A broken one throws
  `ArgumentException`, saying which condition failed and the values it used, and naming the parameter when there's
  only one: `Precondition failed: x >= 0.0 (x = -1) (Parameter 'x')`. The stack trace points at the `requires` line. In an
  async function or iterator the check runs where C# runs a body's first statement: in the Task, or on the first item.
- **Records** are checked whenever one is made, including by a copy: `{ ...p, value: 200 }` is checked like
  `Percentage(200)`, and fails with `Invariant failed: value >= 0 && value <= 100 (value = 200)`. So a Percentage outside
  0 to 100 can't exist in Piper code. (C# code using `with` on the record isn't checked.)
- **Enum variants** with fields take them too, over their fields, checked whenever one is made, as a record's:

  ```piper
  enum Shape {
      Circle(radius: double) requires radius > 0.0,
      Rect(width: double, height: double) requires width > 0.0 requires height > 0.0,
      Empty,
  }
  ```

  As a comma starts the next variant, each `requires` takes one condition; write several, or join them with `&&`.
  JSON a variant's conditions reject is a `JsonException`, and a variant without fields has nothing to require
  (PIP0341).
- **Classes** are checked whenever one is made, before anything else runs: before the field initializers, and before
  the base class's constructor and its arguments. So `class Derived(n: int): Base(10 / n) requires n != 0` fails
  `Invariant failed: n != 0 (n = 0)` rather than dividing by zero. A class's conditions are over the arguments it was
  made with: fields can change afterwards, and they aren't checked again. A derived class's and its base class's are
  each checked, the derived class's first.
- **Messages:** `else` after a condition gives the message to fail with, for a person rather than a developer:

  ```piper
  record NewLot(title: string, startPrice: decimal, reserve: decimal?)
      requires title.Trim().Length > 0 else "Give the lot a title."
      requires (reserve ?? startPrice) >= startPrice else $"The reserve can't be below {startPrice:C}.";
  ```

  The message is a string (an interpolated one can name the fields or parameters), built only when the check fails.
  The failure is then a `PiperContractException` (an `ArgumentException`, from Piper.Runtime) whose `Message` is the
  message as written, whose `Field` is the field or parameter the condition is about, when it mentions just one (`title`
  above; none for the reserve's, which mentions two), and whose `Condition` is what failed, for a developer
  (`Invariant failed: … (…)`). A form read with the web plugin's `Form<T>` shows it beside that field, or for the whole
  form; JSON a record's invariant rejects is a `JsonException` with it; and a constant call breaking the condition is
  reported with it. A condition without `else` fails as described above.
- **At compile time** a call whose arguments are constants that break a condition is an error (PIP0340), such as
  `Sqrt(-1.0)`, `Percentage(150)` or `Grid(0, 5)`.
- **From what the code knows,** a call that can only fail on the path it's on is a warning (PIP0425):

  ```piper
  fn Refund(amount: decimal) => Money {
      if amount <= 0m {
          return Money(amount);   // warning: Money's invariant 'value > 0m' can't hold, as amount <= 0 here
      }
      Money(amount)               // fine: it holds here
  }
  ```

  What's known comes from conditions (in their branches, and after an early `return`, `throw`, `break` or
  `continue`), `&&` and `||`, `match` patterns and guards, `let … else`, the function's own `requires`, a counted
  `for` loop's range, and constants given to a `let` or `mut` variable; and from types, as every value of a record or
  newtype met its `requires` when it was made (a `Money`'s `value` is more than 0m wherever there's one), and a
  string's `Length` is never negative. It's about parameters, variables, their records' fields, a string's `Length`
  and `Trim()` (`title.Trim().Length`), and any of these plus or minus a constant (`n - 4`, where it can't overflow):
  a number's range, a `bool`, string or enum variant it is or isn't, and whether an Option is `None`.
  An assignment replaces what's known of a variable, a loop forgets what it assigns, and a variable a lambda assigns
  is never known. A condition the code can't decide (most calls) is left to run time, and so is one that holds:
  every call is still checked when it runs.

  In the editor, hover shows what's known. On a variable's use, under its type: `Known here: amount > 0m`, leaving out
  what its type says of any value (a string's `Length >= 0`), or `Never reached here.` in code no path gets to. On a
  call or construction with `requires`, each condition and what's known of it there: *always holds here*, *always
  fails here*, or *checked when it runs*. So when a call you expected to be proven isn't, hover shows what's missing.
- **Trait methods** can have them too, required ones or ones with a default, and every implementation checks them,
  however it's called: through the trait, a bound or its own type.

  ```piper
  trait Shape {
      prop Sides => int;
      fn Scale(k: double) => Shape requires k > 0.0;
      fn Corner(i: int) => Point requires i >= 0 && i < Sides;
  }

  extend Square: Shape {
      prop Sides => int = 4;
      fn Scale(factor: double) => Shape = Square(this.side * factor);   // checks factor > 0.0
      …
  }
  ```

  The trait's conditions are checked in the implementation, under its own names for the parameters (a failure says
  `k > 0.0 (k = -1) (Parameter 'factor')`). A bare name in one (`Sides`) is the implementing value's member. A child
  trait's override of an inherited method checks the parent's conditions in the same way.
  An implementation can't demand more than its trait does, since code calling it through the trait can't know to: a
  condition of its own that isn't one of the trait method's is a warning (PIP0415), and is still checked. Repeating one
  of the trait's, under any parameter names, is fine and is checked once.
- **Not yet:** lambdas can't have `requires` clauses.

### Tests

A `test` block checks something, with `Assert` and `AssertEqual`. `piper test` runs them; other builds type-check them
but leave them out, so they cost nothing in the program. So does what only tests use: a helper, a fixture's record or
enum, or a method only a test calls is left out too.

- **What counts as used** is what the program reaches from its roots, following calls, constructions, the types in
  signatures and fields, traits, and functions used as values. The roots are an executable's `Main` (`piper run`,
  `piper build --exe`), a library's `public` declarations (`--library`), or, for C# written out (`piper build`
  without either, `piper emit`, a Piper.Build project), everything not `private`, as other C# compiled with it may
  call it.
- **Kept regardless:** a declaration with an attribute (.NET may find it by reflection), what the tests don't use at
  all (only test-only code goes; dead code is as it was), and a type's operators, overrides, accessors, constructors,
  trait implementations and the methods C# calls by name (`ToString`, `Parse`, `GetEnumerator`, …).

```piper
using System.Threading.Tasks;

fn Add(a: int, b: int) => int = a + b;

test "adds two numbers" {
    AssertEqual(5, Add(2, 3));
    Assert(Add(-1, 1) == 0);
}

async test "waits" {
    await Task.Delay(10);
    Assert(true, "still here");
}
```

- **`Assert(condition)`** fails the test when the condition is false, reporting its source text: `Assertion failed: Add(-1, 1) == 0`. `Assert(condition, message)` reports the message instead.
- **`AssertEqual(expected, actual)`** fails unless the values are equal (by `Equals`, as `==` compares). Sequences other than strings are compared element by element, so `AssertEqual([1, 2], xs)` works on a List. They must have a common type. A failure shows both: `Expected [1, 2] but got [1, 2, 3]`.
- **Running:** `piper test src/` runs every test in order and prints `PASS` or `FAIL` for each, with the reason and the Piper line for a failure, then a count. It exits with 1 if any failed. `--filter text` runs only the tests whose name contains `text`, and `--seed n` repeats a property test's failure. Property and simulated tests' failures are saved, to be tried first by every run, with `--prune` to remove those no test can replay (see [property tests](#property-tests)). An exception fails a test too.
- **Names** are plain strings (no interpolation), unique in the program. A test can't be called and returns nothing; `async test` can `await`.

#### Doc tests

An example in a `///` comment, fenced with ```` ``` ```` (or ```` ```piper ````), is a test. Every build checks it, and
`piper test` runs it, so the documentation can't drift from the code:

````piper
/// Adds two numbers.
///
/// ```
/// Add(2, 3) // => 5
/// AssertEqual(0, Add(-1, 1));
/// ```
fn Add(a: int, b: int) => int = a + b;
````

- **`// => value`** at the end of a line is `AssertEqual(value, line)`. The result is written where a reader looks
  for it.
- **Names:** the test is named after what the comment documents and where the example is: `Add example (math.piper:5)`.
  `--filter Add` runs it with Add's other tests.
- **Errors** in an example, and its failures, point at the example's line in the comment.
- An example can `await`. It's a test body, so it sees what the file sees: its `using`s and the program's declarations.
- **Not run:** a fence naming another language (```` ```text ````, ```` ```json ````), and a fence left open.

#### Property tests

A test with `for (…)` checks something for any values: `piper test` runs it 100 times, with values made for its
parameters, from small to large. When it fails, the values are shrunk to the smallest that still fail it, which are
what's reported:

```piper
test "reversing twice gives the list back" for (xs: List<int>) {
    AssertEqual(xs, xs.AsEnumerable().Reverse().Reverse().ToList());
}

test "a bid beats the last" for (pounds: int in 1..5000, bidder: string in ["ada", "bob"]) {
    let last = Bid(bidder, pounds);
    Assert(NextBid(last).amount > last.amount);
}

test "division" for (a: int, b: int) requires b != 0 {
    AssertEqual(a, a / b * b + a % b);
}
```

```
FAIL small sums
     Falsified after 9 cases, shrunk 384 times (seed 403656620):
       xs = [100]
     Assertion failed: the sum is under 100
        at sums.piper:line 5
```

- **Values from their type:** numbers (`int`, `long`, `double`, `decimal` and C#'s others), `bool`, `char`, `string`,
  `Guid`, dates and times; arrays, `List`, `HashSet` and `Dictionary` (and their interfaces); `T?`, `Result`, tuples;
  and the program's records, newtypes and enums, made with generated fields. A record whose `requires` refuses the
  fields isn't used. Values include edge cases (0, ±1, a type's minimum and maximum, empty strings and lists), but not
  NaN or infinities. A type that can't be made (a `Stream`) fails the test, saying so.
- **`in`** chooses from a range of integers or chars (`n: int in 1..100`, `c: char in 'a'..'z'`, with `..<` excluding
  the end), or from a collection (`colour: Colour in Colour.Values`, `vowel: char in "aeiou"`), towards its first item
  when shrinking. A range of another type is an error (PIP0399), as is one without both ends (PIP0398).
- **`requires`** throws away the cases it refuses, rather than failing them. A test refusing nearly every case gives
  up after a thousand, saying so: an `in` range is the better way to ask for values in one.
- **Shrinking** makes lists shorter, numbers nearer 0 (or a range's start), strings shorter and simpler, and enums
  their earlier variants, while the test still fails the same way (with the same exception type). It's done on the
  random choices the values were made from, as Hypothesis does, so every type shrinks with no shrinker of its own.
- **How many:** 100 cases must pass, or as many as `runs` says, after the parameters:
  `test "bids never fall" for (bids: List<int>) runs 1000 { … }`. It's a whole number above 0 (PIP0115).
- **Seeds:** each run starts from a new seed, shown with a failure; `piper test --seed 403656620` repeats it.
- **Saved failures:** `piper test` saves a failure's smallest case in `piper.failures.json`, beside `piper.json` (or
  `main.failures.json` beside a single file, `main.piper`), and every later run tries the saved cases before drawing
  new ones, so a rare failure fails every run until it's fixed. Commit the file, so CI and everyone else try them too:

  ```json
  {
    "under fifty": [
      { "shape": "x: int in …", "size": 2, "choices": "50", "values": "x = 50" }
    ]
  }
  ```

  A case is the random choices its values were made from (`values` is only for reading), tried by its test while the
  test's parameters keep the same names and types: its *shape*. A saved case that fails again says so,
  `Falsified by a case saved from an earlier run:`. One that passes is kept, as a check that its bug stays fixed;
  `piper test --prune` removes those whose test is gone or has changed shape. A `simulate` test without parameters
  saves its failing seed the same way. `--seed` repeats one run exactly, so it neither tries nor saves cases.
- **Writing generators:** for values a type doesn't describe, `in` also takes a `PiperGen<T>` (no `using` is needed),
  made by `PiperGen`'s functions and changed with LINQ's names, as C#'s generator libraries
  do. A function returning one names it:

  ```piper
  fn Evens() => PiperGen<int> = PiperGen.For<int>().Where(n => n % 2 == 0);
  fn ChunksInAnyOrder() => PiperGen<List<int>> =
      PiperGen.Range(1, 8).SelectMany(chunks => PiperGen.Shuffled(Enumerable.Range(0, chunks)));

  test "whatever order the chunks come back in" for (order: List<int> in ChunksInAnyOrder()) { … }
  ```

  | Function | Makes |
  |---|---|
  | `PiperGen.For<T>()` | values of a type, as a parameter without `in` gets |
  | `PiperGen.Range(1, 10)`, `RangeExclusive(0, 10)`, `In(items)` | what `in 1..10`, `in 0..<10` and `in items` do |
  | `PiperGen.Constant(x)`, `OneOf(a, b, …)` | always `x`; values from one of the generators |
  | `PiperGen.ListOf(item)`, `ListOf(item, least, most)` | lists of a generator's values, of any length or between two |
  | `PiperGen.Shuffled(items)` | the items in any order |
  | `g.Select(f)`, `g.Where(keep)`, `g.SelectMany(f)` | each value changed; only those `keep` accepts (tried 100 times, then the case is thrown away); a value made from another's generator |

  What they make shrinks like everything else: a shuffle towards the order given, a `Select` as its source does.

The values come from Piper.Runtime's own generator (`PiperGen`), with no other library.

#### Simulated tests

A test marked `simulate` runs in a deterministic simulation. Everything runs on one thread with a simulated clock,
and every choice is made from one seed: which ready continuation or message runs next, each network message's
latency and loss. So a race that shows only in some orders of events is found by trying many seeds, a failing seed
repeats exactly, and hours of timeouts pass at once. It tries 100 seeds, or as many as `runs` says:

```piper
class Counter {
    public mut value = 0;
}

async fn Bump(counter: Counter) {
    let seen = counter.value;
    await Task.Yield();                      // others may run here
    counter.value = seen + 1;
}

async test "no update is lost" simulate runs 200 {
    let counter = Counter();
    await Task.WhenAll(Task.Run(() => Bump(counter)), Task.Run(() => Bump(counter)));
    AssertEqual(2, counter.value);
}
```

```
FAIL no update is lost
     Simulation failed (seed 1849; piper test --seed 1849 repeats it, shrunk 1 time): Expected 2 but got 1
        at sim.piper:line 16
     What made it fail: nothing out of the ordinary. It fails in the calmest run:
       work runs in the order it became ready, nothing is lost, and every latency is the shortest.
```

- **Shrinking:** a failing run is made as simple as it can be while it still fails the same way, as a property test's
  values are, and that's the run reported. Every choice a run makes (what runs next, a message lost, a latency, a
  fault the run chose) is one of a list, in which 0 is always the calmest: the work ready longest runs next, nothing is
  lost, the shortest latency, no fault. The list is shortened and lowered, so what's left is what the failure needs.
  "Nothing out of the ordinary" says it fails with no unusual order or fault at all, as here, where both bumps read
  before either writes. Shrinking is part of the run, so `--seed` repeats it too. Each source of choices (which work
  runs next, each network link, the faults the run chooses, the program's own random numbers) keeps its own, so
  calming one doesn't change another's: a crash the failure needs stays that crash.
- **What made it fail:** otherwise the report lists the choices the shrunk run made that the calmest run wouldn't, each
  with its time and what it decided, and says whether each is needed (shrinking couldn't do without any of them) or
  may not all be (it ran out of runs first). Then what led up to the failure: the lines the program and Piper logged
  as notable (a node crashing, a flag's answer), each choice in its place, marked `>`, and the last ten lines, with
  the routine lines between (messages delivered) counted. `piper test --seed 1849 --timeline` shows the whole run.

  Under each choice (the first ten), the run again without it says what it changed: whether it then passes, fails
  otherwise, or fails the same way, and where the two runs part. That's often the choice's own doing (the LOST), so
  past it, where their notable lines part too: what came of it (the retry, a node found down), when they do.

  ```
  What made it fail: 1 choice away from the calmest run, needed (shrinking couldn't do without it):
         0.003s  lost: sim:1 -> sim:2: Tell counter "Add"
                   Without it, the run passes. They part at:
                     with it:     0.003s  sim:1 -> sim:2: Tell counter "Add"  LOST
                     without it:  0.003s  sim:1 -> sim:2: Tell counter "Add"
  Leading up to it (simulated time):
         0.000s  sim:1: started
                 ... 4 routine lines
  >      0.003s  lost: sim:1 -> sim:2: Tell counter "Add"
         0.003s  sim:1 -> sim:2: Tell counter "Add"  LOST
                 ... 31 routine lines
         …
  ```

- **What's simulated:** the compiler routes a program's own `DateTime.Now`, `UtcNow` and `Today`,
  `DateTimeOffset.Now` and `UtcNow`, `Task.Delay`, `Task.Run`, `Random()`, `Random.Shared`, `Guid.NewGuid()`,
  `Guid.CreateVersion7()` (and so a newtype's `New()`, simulated at the simulated time) and `Stopwatch.GetTimestamp` / `GetElapsedTime` through Piper.Runtime (`PiperRouting`). In every build, so code is
  simulated as written; outside a simulation each does just what .NET's does. Piper's runtime libraries are simulated
  too: actors, clusters and their network (see the [remote actors plugin](plugins.md#simulating-a-cluster-every-run-repeatable-many-runs-in-seconds)),
  and the failure policies.
- **What isn't:** `Thread.Sleep`, a `Stopwatch` (`StartNew`), `Environment.TickCount`, `TimeProvider.System`, real
  threads (`new Thread`, `ThreadPool`, `Task.Factory.StartNew`, `Parallel`), real timers, and waiting by blocking
  (`.Wait()`, `.Result`, `GetResult()`), which would stop the simulation's one thread. Each that a simulated test
  reaches, through any of the program's functions and methods, is a warning (PIP0512) where it's called, naming the
  test, the functions leading there, and what to use instead. Real I/O and a library's own threads still work, but
  outside the simulation's choices, so a run may not repeat; the timeline notes work that came from outside.
- **`PiperSimulation.Running`** is the running simulation (no `using` is needed): `Log(line)` adds a notable line to
  its timeline, which a failure shows the end of, and `Trace(line)` a routine one; `Elapsed`, `Random`, `Chance(p)`
  and `Delay(t)`. `Chance(p, () => "lost: the reply")` says what a chance means when it's taken, so a failure's
  `Choices`, what its shrunk run did differently from the calmest run, says so too.
- **With `for`:** a property test can be simulated too: `test "x" for (n: int in 1..10) simulate { … }`. Each case's
  run goes on making its choices from the list its values came from, so the values and the run are shrunk together,
  and repeat with the property's seed (shown as `simulation = (the simulated run, shrunk with the values)`).
- **Limits:** a run fails if it's stuck (waiting, with nothing left to happen), passes seven days of simulated time,
  or takes ten million steps.
- **Settings:** `simulate(…)` sets them by name, each optional: `simulate(runs: 50, maxTime: 1h, shrinkAttempts: 2000)`.
  `runs` is how many seeds (100; `simulate runs 50` says the same), `maxTime` and `maxSteps` the limits above,
  `timelineLimit` how many lines a run's timeline keeps (10,000), `shrinkAttempts` how many runs shrinking may try
  (500), and `nearParting` how near the run without a choice must be to show its next notable line (1s). A setting it
  doesn't know is an error (PIP0520), as is one given twice (PIP0521), and `runs` beside `for` (PIP0522): there the
  property's own `runs` says how many.

### API documentation: `piper doc`

`piper doc <folder>` writes the program's API as Markdown pages, in Piper's terms: types as Piper spells them
(`string?`, `Result<Order, OrderError>`), with their `///` comments. It writes them to `<folder>/docs/api` (`-o` picks
another folder):

```text
piper doc samples/library --all
Wrote 3 pages to samples/library/docs/api, documenting 14 declarations.
```

- **Pages:** `index.md` lists the namespaces and holds the global namespace's declarations. Every other namespace has a
  page of its own, `Library.Catalogue.md`, with sections for its types, functions, constants and extensions.
- **Each declaration** has a heading, its signature, then its `///` comment. Records list their fields, enums their
  variants and traits their methods, each with its comment. A record's, function's and class's `requires` are part of
  its signature. A type lists the traits it implements and the methods its `extend` blocks add.
- **Classes** show what code outside them can use: their constructors, public fields and properties, indexers, events
  and methods (protected ones marked).
- **Extensions:** what a `public extend` adds to a builtin, .NET or runtime type (`extend string`), under that type.
- **Links:** a signature that names a documented type links to it, on its own page or another.
- **Examples:** a code fence in a `///` comment that names no language is Piper (and a [doc test](#doc-tests)).
- **What's included:** only `public` declarations, the API code using the library sees. `--all` documents everything
  else too, for a program's own team, and marks what's private to its file. Tests, `Main`, what plugins generate, and
  a shared project's declarations are never included.
- **For whoever runs it:** pages written by the program's plugins, linked from the index under "Running it". They are
  `configuration.md` (each `config`'s keys, with their types, defaults, rules and which are secret; and the sections a
  server's or host's `bus`, `provider` and `database` clauses read, with the providers to choose from and what each
  needs), `endpoints.md` (each route, what a caller sends and is answered, including the statuses of its errors, and its
  policies; not the services the server gives its handlers), and `messages.md` (each command's queue and event's topic,
  its fields and who handles it). `--ops` writes only these, for an
  operator's folder of their own: `piper doc app --ops -o ops/`.
- **Errors:** a program with errors isn't documented; `piper doc` lists them and fails.

### Builtins

`PrintLine(value)` writes any value followed by a newline, and `Print(value)` the value alone, as C#'s `Console.WriteLine` and `Console.Write`; `PrintLine()` ends a line. To read, use .NET's `Console.ReadLine()`, a `string?`: `Console.ReadLine() ?> int.TryParse` reads an `int?`. Both use the value's C# `ToString`: Bools print as `True`/`False`,
records as `Point { x = 1, y = 2 }`, fieldless enum variants by name (`Food`, as a C# enum member) and tuples as `(1, a)`. Output
is locale-independent. `Assert` and `AssertEqual` are for tests (see [Tests](#tests)), though they work anywhere: a failure throws.
`Main()` returns unit and is the program's entry point. It takes no parameters, or the command-line arguments as `Main(args: string[])`, as in C#; `piper run app -- one two` passes `one` and `two`. The `--` can be left out when the first argument starts with `-`: `piper run app --port 8001` passes `--port 8001`, as `dotnet run` does.

As in C#, functions and methods are PascalCase (`PrintLine`, `Main`, `Area()`), and variables, parameters and fields camelCase. That's a convention, not a rule: the compiler accepts any casing. A method added to a .NET or builtin type mustn't have the name of one of its members (`extend int { fn Clamp(…) }` clashes with `int.Clamp`).

## How Piper maps to C#

| Piper | C# |
|---|---|
| `record P(x: int)`, `record struct V(x: int)` | `internal sealed record P(int x);`, `internal readonly record struct V(int x);` (`public` when declared `public`) |
| `<td class="x">{title}</td>` | `PiperHtml.Concat(PiperHtml.Trusted("<td class=\"x\">"), PiperHtml.Hole(title), PiperHtml.Trusted("</td>"))`; an attribute's hole is `PiperHtml.Attribute("name", value)`, `{for x in xs { … }}` is `PiperHtml.Each(xs, (x) => …)`, and `<Card title="t" />` is `Card(title: "t")` |
| `newtype IssueId = int;` | `[PiperNewtype] internal readonly record struct IssueId(int @value) : IComparable<IssueId>, IFormattable`, with `ToString()` giving the value, `Parse` and a `TryParse` calling it, and a nested JSON converter writing the value |
| `class A(x: int): B(x), Named { mut n = x; public let m = 1; … }` | `internal partial class A(int x) : B(x), Named { private int n = x; public int m { get; } = 1; … }` |
| `static mut count = 0;`, `public static let Empty = A(0);` in a class | `private static int count = 0;`, `public static A Empty { get; } = new A(0);`, used as `A.count` |
| `prop Total => decimal = t;`, `prop N: int { get; private set; } = 0;`, `prop Name => string { get = n; set { n = value; } }` | `public decimal Total => this.t;`, `public int N { get; private set; } = 0;`, `public string Name { get => this.n; set { this.n = value; } }` |
| `prop this[i: int] => T { get = …; set { … } }` in a class | `public T this[int i] { get => …; set { … } }` |
| `Account(owner: string): this(owner, 0m) { … }` in a class | `public Account(string owner) : this(owner, 0m) { … }`, and the class always has a primary constructor, `()` if need be |
| `prop P: T { get; init; } = x;`, `protected fn F()` | `public T P { get; init; } = x;`, `protected void F()` |
| `Window("x") { Width: 640, Height: 480 }` | `new Window("x") { Width = 640, Height = 480 }` |
| `trait Shape { prop Area => double; }`, `extend int { prop IsEven => bool = … }` | `double Area { get; }` in the interface, and a C# 14 extension property: `extension(int self) { public bool IsEven => … }` |
| `extend R { override fn ToString() => string = … }`, `extend R: IComparable<R>` | `public override string ToString() => …` (`sealed override` on an enum), and `public static bool operator <(R left, R right) => ((IComparable<R>)left).CompareTo(right) < 0;` with `<=`, `>`, `>=` |
| `base.F()`, `c: Circle` (pattern), `(Circle)shape` | `base.F()`, `Circle c`, `(Circle)shape` |
| `virtual fn F()`, `override fn F()`, `abstract fn F();` | `public virtual void F()`, `public override void F()` (`protected` for a protected .NET method), `public abstract void F();` |
| `{ ...p, y: 5 }` | `p with { y = 5 }` |
| `{ ...o, address.city: "Leeds" }` | `o with { address = o.address with { city = "Leeds" } }` (a source that isn't a variable is held in one first) |
| `{ ...b, cells[i].worker: "a" }` | `var s = b; var k = i; var c = s.cells.SetItem(k, s.cells[k] with { worker = "a" });` then `s with { cells = c }` |
| `[0, ...xs]` | `(List<int>)[0, .. xs]` |
| `["a": 1]`, `[...d, "a": 1]` | `new Dictionary<string, int> { ["a"] = 1 }`, `global::Piper.Runtime.PiperDictionary.Of<string, int>([.. d, new KeyValuePair<string, int>("a", 1)])` (an initializer can't spread) |
| `enum Shape { Circle(r: double), Empty }` | `internal abstract record Shape` with a private constructor and nested `public sealed record Circle(double r) : Shape;`, `public sealed record Empty() : Shape;` |
| `Shape.Circle(1.0)` | `new Shape.Circle(1.0)` |
| `match s { Circle(r) if r > 1.0 => a, Empty => b, … }` | `if (s is Shape.Circle(var r) && r > 1.0) { … } else if … else { … }` |
| patterns `1 \| 2`, `1..9`, `_`, `< 0` | C# patterns `1 or 2`, `>= 1 and <= 9`, `_`, `< 0` |
| `30s`, `1.5s`; pattern `< 100ms` | `TimeSpan.FromSeconds(30)`, `TimeSpan.FromMilliseconds(1500)`; `{ Ticks: < 1000000L }` |
| `[Obsolete("x")] fn F()`, `record P([JsonPropertyName("id")] x: int)` | `[global::System.ObsoleteAttribute("x")] public static void F()`, `record P([property: global::…JsonPropertyNameAttribute("id")] int x)` |
| `[first, ...rest]`, `[_, ..., last]` | list patterns `[var first, .. var rest]`, `[_, .., var last]` |
| `Point { x: 0 }`, `{ Length: > 5 }` | `Point(0, _)` (positional, for a Piper record or variant), `{ Length: > 5 }` |
| `record Pair<A, B: Show>(…)`, `fn F<T: IComparable<T>>` | `internal sealed record Pair<A, B>(…)`: trait bounds aren't C# constraints (see below); .NET interface bounds are, `where T : IComparable<T>` |
| `Swap(p)` (generic) | `Swap<int, string>(p)`: type arguments are always explicit |
| `(int, string)`, `(x: int, y: int)`, `(1, "a")`, `t.x` | `(int, string)`, `(int x, int y)`, `(1, "a")`, `t.Item1` (always by position) |
| `let (a, b) = t;`, `(a, b) = (b, a);`, `for (k, v) in d` | `var (a, b) = t;`, `(a, b) = (b, a);`, `foreach (var (k, v) in d)` |
| `int[]`, `int[5]`, `double[2, 3]` | `int[]`, `new int[5]`, `new double[2, 3]` |
| `int.TryParse(s, out let n)` | `int n;` before the statement, then `int.TryParse(s, out n)`; an optional `out` goes through `PiperInterop.AfterOutReference(…)` |
| `int.TryParse(s)` | `PiperInterop.FromTry(int.TryParse(s, out var t), t)`, an `Option<int>` |
| `Interlocked.Increment(ref n)`, `list.Changed += h` | the same: `ref n`, `list.Changed += h` |
| `trait Shape { fn Area() => double; fn D() => string = …; }` | `internal interface Shape { double Area(); string D() => …; }` |
| `trait Ordered<T: Ordered<T>>: Equatable<T> { … }` | `internal interface Ordered<T> : Equatable<T> { … }`, with nested witness types `PiperWitness<TPiperSelf>`, `PiperVia<TPiperSelf>` and `PiperMapped<TPiperSelf, TPiperBox>` |
| `trait Formal: Named { fn Greet() => string = …; }` (an override) | `internal interface Formal : Named { string Named.Greet() => …; }` (an explicit implementation) |
| `trait Monoid<T: Monoid<T>> { static fn Empty() => T; static fn D() => string = …; }` | `interface Monoid<T> { static abstract T Empty(); static virtual string D() => …; }` |
| `trait Named { prop Name => string { get; set; } }`, `trait Zeroed<T> { static prop Zero => T; }` | `interface Named { string Name { get; set; } }`, `interface Zeroed<T> { static abstract T Zero { get; } }` |
| `x.Area()`, `T.Empty()` and `let s: Shape = x;` for `x: T`, `T: Shape` | `PiperTraits.Witness<Shape.PiperWitness<T>>().Area(x)`, `….Empty()` and `….PiperBox(x)` |
| `extend int: Shape { … }` | the methods as extension members, plus `file readonly record struct PiperBox_int(int Value) : Shape, IPiperBox<int, PiperBox_int>` forwarding to them, registered by a `[ModuleInitializer]` |
| `(int)s` for `s: Shape` | `PiperTraits.Unbox<int>(s)` |
| `extend Money: IComparable<Money> { fn CompareTo(other: Money?) => int … }` | `record Money : IComparable<Money>` with `public int CompareTo(Option<Money> other)`, plus `int IComparable<Money>.CompareTo(Money? other) => CompareTo(PiperInterop.FromNullableReference(other));` where nullability differs |
| `extend Circle: Shape { fn Area() … }` | members inside `internal sealed record Circle(…) : Shape { public double Area() … }` |
| `c.D()` where `D` is an un-overridden default | `((Shape)c).D()` (C# only exposes default interface methods through the interface) |
| `extend int { fn Squared() … static fn Zero() … }` | C# 14 `extension(int self) { public int Squared() … }` and `extension(int) { public static int Zero() … }` |
| `this` | `this` in members; in C# extension blocks the receiver parameter is named `self`, since C# reserves `this` |
| `int?`, `Result<int, E>` | `Option<int>`, `Result<int, E>`: small `readonly record struct`s added to the output when used (not C#'s `int?`, which can't represent `None` for an unconstrained generic `T` or nest) |
| `Some(x)`, `None`, `null` | `Option<int>.Some(x)`, `Option<int>.None` |
| `match o { Some(v) => …, None => … }`, `o is Some(v)` | property patterns `o is { IsSome: true, Value: var v }`, `{ IsSome: false }` |
| `a ?? b`, `a?.b` | `a.IsSome ? a.Value : b`, `a.IsSome ? Option<T>.Some(a.Value.b) : Option<T>.None` (non-variable operands are first stored in a temporary) |
| `let x = F()?;` | `var t = F(); if (!t.IsSome) { return Option<R>.None; } x = t.Value;` |
| a `.piper` file | a `.cs` file of the same name, starting `using Piper.Runtime;` (for Option, Result and the `PiperInterop` helpers); the file with `Main` also gets the entry point |
| `async fn F() => Task<int>`, `await t` | `async Task<int> F()`, `await t` |
| `async fn Main()` | an `async Task Main()`, run by `Main().GetAwaiter().GetResult()` |
| `await for x in s`, `await using let r = …;` | `await foreach (T x in s)`, `await using T r = …;` |
| `yield return x;`, `yield break;` | the same, in an iterator method returning `IEnumerable<T>` (or `IAsyncEnumerable<T>`) |
| `extend Option { … }` | C# 14 `extension<T>(Option<T> self) { … }`, since Option lives in Piper.Runtime |
| `namespace Geometry;` | `namespace Geometry { … }`; names from other namespaces are written `global::Geometry.Point` |
| `record R(…)`, `class C`, `trait T` | `internal sealed record R(…)`, `internal partial class C`, `internal interface T` |
| `public record R(…)`, `public fn F()` | `public sealed record R(…)`, `public static` in the file's module class (itself public when it holds one) |
| `fn F()` | `internal static` in the file's module class |
| `public extend string { fn Shout() … }` | a `public static` class of C# 14 extension members, each `public`; without `public`, `internal` |
| `private record R(…)` / `private trait T` | `file sealed record R(…)` / `file interface T` (C# 11 file-local types) |
| `private fn F()` / private method | `internal static` in the file's module class / `internal` member |
| `extend` of a type declared in another file | that type becomes `partial`; the other file holds a `partial record` (or, for a trait, `partial interface`) part with the added members |
| `extend Named { fn Shout() … }` | default interface methods, in `Named` itself or a `partial interface Named` part |
| `Math.Sqrt(2.0)`, `StringBuilder()`, `s.Length` | `global::System.Math.Sqrt(2.0)`, `new global::System.Text.StringBuilder()`, `s.Length` |
| a possibly-null .NET result / a `T?` passed to .NET | `PiperInterop.FromNullableReference(…)` / `PiperInterop.ToNullableReference(…)` (and `…Value` versions for `Nullable<T>`) |
| `fn F(a: int) => int { … }` | `internal static int F(int a) { … }` in a static module class (`public` when declared `public`) |
| `fn F(a: int) => int = e;` | `internal static int F(int a) => e;` |
| `let x = e;` / `mut x = e;` | `int x = e;` (immutability is checked by Piper, not C#) |
| `if` expression, simple branches | `c ? a : b` |
| `if` expression, branches with statements | a variable assigned in each branch, or `return` in each branch |
| `for i in a..<b` / `a..b` | `for (int i = a; i < b; i++)` / `<=` (non-constant bounds hoisted) |
| `for x in xs` | `foreach (int x in xs)` |
| `[1, 2]` | `new List<int> { 1, 2 }` (or `new T[] { … }` for an expected array), which needs no target type, unlike C#'s `[1, 2]` |
| `(int) => bool`, `x => x > 0` | `Func<int, bool>`, `(int x) => x > 0`: parameter types are always written |
| `F` used as a value | the method group `F` |
| `xs.Where(n => n > 2)` (extension method) | `Enumerable.Where<int>(xs, (int n) => n > 2)`: called statically, type arguments explicit |
| `try`/`catch (e: E)`/`finally`, `throw e` | `try`/`catch (E e)`/`finally`, `throw e;` (or a C# throw expression in `?:`) |
| `x \|> F(a)` | `F(x, a)` |
| `defer d; rest` | `try { rest } finally { d }`, with the block's value stored in a temporary inside the `try` |
| `$"…{e}…"`, `"…{e}…"` | `$"…{e}…"`, `"…{e}…"`: the same; only a `$` string interpolates |
| `test "adds" { … }` | with `piper test`, `[global::Piper.Runtime.PiperTestAttribute("adds")] public static void PiperTest_N() { … }` in the module class; otherwise nothing |
| `DateTime.UtcNow`, `Task.Delay(t)`, `Task.Run(f)`, `Random()`, `Guid.NewGuid()` | `global::Piper.Runtime.PiperRouting.DateTimeUtcNow`, `.Delay(t)`, `.Run(f)`, `.NewRandom()`, `.NewGuid()`: the same, unless in a [simulation](#simulated-tests) |
| `Assert(c)`, `AssertEqual(a, b)` | `global::Piper.Runtime.PiperAssert.True(c, "c")`, `global::Piper.Runtime.PiperAssert.Equal<T>(a, b)` |
| `fn F(x: int) => int requires x > 0 = …` | `internal static int F(int x) { global::Piper.Runtime.PiperContract.Require(x > 0, "x > 0", $"x = {x}", "x"); return …; }` |
| `record P(v: int) requires v >= 0;` | `record P(int v) { public int v { get; init; } = global::Piper.Runtime.PiperContract.Invariant(v, v >= 0, "v >= 0", …); }`, and copies construct a new P instead of using `with`. `[PiperSchema("…")]` on it says the same as JSON Schema, for [what describes it](plugins.md#what-requires-says-in-a-schema) |
| `extend V { operator +(o: V) => V = … }` | `public static V operator +(V self, V o) => …` in the record, with `this` as `self` |
| `let Some(u) = e else { return; };` | `T u; if (e is { IsSome: true, Value: var u1 }) { u = u1; goto matched; } { return; } matched: ;` |
| `fn F(a: int, b: int = 2)`, `F(1, b: 5)` | `static int F(int a, int b = 2)`, `F(1, b: 5)` (C#'s named arguments, so the written order is kept) |
| `/// Adds.` above `fn Add` | `/// <summary>Adds.</summary>` above `Add` |
| `Print(x)`, `PrintLine(x)` | `global::System.Console.Write(x)`, `global::System.Console.WriteLine(x)` |
| `re"\d+"`, `s is re"(?<y>\d+)"(y)` | `global::Piper.Runtime.PiperRegex.Get("\\d+")`, `global::Piper.Runtime.PiperRegex.TryMatch(s, "(?<y>\\d+)", "y", out var y)` |
| `(byte)x`, `1.5f`, `19.99m`, `string('#', 3)` | `(byte)x`, `1.5f`, `19.99m`, `new string('#', 3)` |
| `using let r = Open();`, `using (let r = Open()) { … }` | `using T r = Open();`, `using (T r = Open()) { … }` |
| `a == b` on a type parameter or trait | `EqualityComparer<T>.Default.Equals(a, b)` |
| `A(x) \| B(x) => body` | one `if` branch per alternative, each with the body (C# can't declare variables in an `or` pattern) |
| `not p`, `p1 and p2` | C#'s `not p`, `p1 and p2` |
| `x ??= v;` | `if (x == Option<T>.None) { x = Option<T>.Some(v); }`, as `if x == null { x = v; }` is |
| `outer: for …` with `break outer;` / `continue outer;` in an inner loop | `goto outer_break;` to an `outer_break: ;` after the loop, and `goto outer_continue;` to an `outer_continue: ;` at the end of its body (with a number added, as for other labels); a label on the innermost loop is plain `break;` / `continue;` |
| with `#line` directives (`piper run`, `piper build`, Piper.Build) | `#line 12 "hello.piper"` before each statement, so errors, stack traces and debuggers show Piper lines |

- **Locals** get unique C# names (`x`, `x_1`, …), because C# forbids shadowing.
- **Identifiers that are C# keywords** are escaped (`@class`).
- **The module class** is named after the source file (`hello.piper` → `Hello`). A `PiperEntryPoint.Main` calls the program's `Main`. In a
  Piper.Build project that builds an executable, the program's `Main` also has an optional parameter, so C# doesn't take
  it for a second entry point.

- **No double-checking:** Piper checks exhaustiveness and reachability itself. C# treats a switch arm it considers subsumed as an error, and its analysis isn't identical to Piper's.
- **Jumps:** a `break` inside a C# `switch` statement would exit the switch rather than the enclosing loop.
- **Shared lowering:** the chain reuses the lowering already used for `if`, which handles arms with statements, returns and values.

The match is known to be exhaustive, so a final arm without a guard or bindings becomes a plain `else`. Otherwise the chain ends in `throw new UnreachableException()`.

A guard that needs statements (a block, `?`, or `?.`/`??` on a call) can't go in an `if` condition, so its arm becomes nested
ifs: `if (s is P(var x)) { …; if (guard) { body; goto end; } }`, followed by the later arms and an `end: ;` label. An `if` or
`while` whose condition binds variables with `is` and then needs statements is lowered the same way, so C# still knows the
variables are assigned.

### How trait bounds are compiled

A bound `T: Shape` can be met by `int`, which C# can't make implement the `Shape` interface, so trait bounds aren't C#
constraints. Generic code reaches a trait through a *witness* for its type parameter instead:

- **The witness interface:** each trait has a nested `Shape.PiperWitness<TPiperSelf>`, with the trait's methods taking the value as their first parameter (static methods take none), and `PiperBox`, which turns the value into a `Shape`.
- **Calls:** `x.Area()` on a `T` becomes `PiperTraits.Witness<Shape.PiperWitness<T>>().Area(x)`. `PiperTraits` (in Piper.Runtime) finds the witness once per type and caches it in a static field, so a call costs a field read and an interface call.
- **Piper types:** records, enums and traits implement the interface themselves, and use `Shape.PiperVia<TPiperSelf>`, which calls it. Overrides and defaults dispatch as usual.
- **Builtin, .NET and runtime types:** these use `Shape.PiperMapped<TPiperSelf, TPiperBox>`. It wraps the value in a generated `readonly record struct` box that implements `Shape` by calling the type's extend methods. Wrapping an `int` in the struct allocates nothing, but a default method or a conversion to `Shape` puts the box on the heap. Each file registers its boxes' witnesses in a `[ModuleInitializer]`.
- **.NET interface bounds:** `T: IComparable<T>` stays a C# constraint, since .NET types implement those themselves.
- **Calling from C#:** C# code can call a Piper generic function with any type argument. One that doesn't implement the trait fails at run time, when its witness is first looked up.

## Known limitations

None known.

## Roadmap

1. ~~**Sum types and `match`**~~, done in milestone 2.
2. ~~**Null safety and errors**~~, done in milestone 4: `Option`/`T?`, `Result`, `null`, `?.`, `??`, `?` and `is` patterns.
3. ~~**Traits, generics and extensions**~~, done in milestone 3.
4. ~~**Modules, imports and .NET interop**~~, done in milestone 5: `namespace`, `using`, `private`, multi-file programs, and calling .NET.
5. ~~**Collections and lambdas**~~, done in milestone 6: lambdas and function types, LINQ, collection literals, `for x in collection`, indexing, property setters, and `try`/`catch`/`throw`.
6. ~~**Language freeze**~~, done in milestone 7: C#-compatible printing and minimum-value literals, arrays (`int[]`, `int[5]`), explicit type arguments, generic functions as values, tuples and deconstruction, and `out` parameters.
7. ~~**Robustness and tooling**~~, done in milestone 8: `#line` mapping to `.piper` sources, constant checking and C# errors reported as internal compiler errors, larger sample programs, raw strings, C#'s numeric types and casts, `using`, equality on type parameters, `|` patterns that bind, the `piper` dotnet tool and the Piper.Build MSBuild package.
8. ~~**Async and iterators**~~, done after milestone 8: `async`/`await`, async lambdas and `Main`, `await for`, `await using`, `yield` iterators (sync and async), and the shared `Piper.Runtime` assembly.
9. ~~**Smaller features**~~, done: spreading sequences into collection literals (`[0, ...xs]`), `defer` and the pipe operator `|>`, generic trait methods, traits overriding inherited methods, `extend Trait`, and builtin, .NET and runtime types implementing traits (through witnesses).
10. ~~**A language server**~~, done: `piper lsp`, reusing the fault-tolerant parser and binder, with a VS Code extension in `editors/vscode`.

Version 1.0 includes everything above, and also:

- **Tooling:** debugging in VS Code (breakpoints and stepping in `.piper` files, through the C# extension's debugger), and signature help, inlay hints, semantic highlighting and quick fixes ("add missing match arms", "add the missing `using`", "change `..` to `...`") in the language server.
- **Patterns:** list patterns (`[first, ...rest]`), property patterns (`Point { x: 0 }`, `{ Length: > 5 }`) and relational patterns (`< 0`).
- **Attributes:** .NET attributes on declarations, fields and parameters (a lambda's too), with `[Obsolete]` warnings for Piper declarations and .NET members.
- **Tests:** `test "name" { … }` blocks with `Assert` and `AssertEqual`, run by `piper test`.
- **Operators:** `operator +` and the other arithmetic operators on records and enums, as C# operators.
- **Preconditions and invariants:** `requires` clauses on functions, methods and records, checked at run time and, for constant arguments or what the code around a call knows, at compile time.
- **`let … else`,** **named arguments and default values,** **doc comments** (`///`, shown in the editor and written as XML documentation) and **format specifiers** in interpolation (`{price:C}`, `{name,-10}`).

What comes next, including removing code only tests use from normal builds, is in [future.md](future.md).
