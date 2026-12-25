# Piper for VS Code

Support for [Piper](https://piper-lang.org) `.piper` files. Piper is an experimental language that compiles to C# on
.NET.

- **Syntax highlighting**, including string interpolation, raw strings, regex literals and markup.
- **Language features** from the Piper language server (`piper lsp`):
  - errors and warnings as you type
  - hover
  - go to definition (Ctrl+click or F12), for types too, wherever their names are written
  - go to type definition, from a variable, expression or function to the declaration of its type (for `List<Point>`
    or `Point?`, to Point)
  - find references and highlights
  - rename
  - completion, including members after a dot. After `x.` on an optional, it offers the value's members (turning the
    `.` into `?.`) and snippets to unwrap it: `match`, `ifSome`, `letElse` and `orDefault`
  - signature help for the call being written
  - inlay hints for the types of variables declared without one
  - semantic highlighting (variants, traits, parameters and so on, coloured by what they are)
  - a quick fix that adds a match's missing arms
  - a quick fix that adds the `using` a name needs (a .NET type or extension method, or a declaration in another of the
    program's namespaces)
  - a quick fix that writes a spread's `...` where it's C#'s `..`
  - an outline
  - in markup: completion of tags, attributes and a typed form's field names; hover on HTML's elements and
    attributes; and closing tags as you type a start tag's `>` (the `piper.autoClosingTags` setting turns it off)
- **Running:** the ▶ button in the editor title bar, **Piper: Run** or Ctrl+Shift+F5 saves your files and runs the
  current file's program with `piper run`, in the terminal panel.
- **Tests:** **Piper: Run Tests**, in the same run menu as ▶ and debug, runs the current file's program's `test`
  blocks with `piper test`.
- **Debugging:** F5, or the debug button next to ▶, builds the current file's program and debugs it with breakpoints,
  stepping and variables in the `.piper` source. It uses the .NET debugger from Microsoft's
  [C# extension](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp), which needs to be installed.

## Getting started

The extension needs the Piper compiler, which comes as a .NET tool. With the
[.NET 10 SDK](https://dotnet.microsoft.com/download) installed:

```
dotnet tool install -g PiperLang
```

Then restart VS Code (close every window, so it sees `piper` on the PATH) and open a `.piper` file: it's highlighted,
errors show as you type, and ▶ runs it. Try it with a `hello.piper`:

```piper
fn Main() {
    PrintLine("Hello from Piper");
}
```

`dotnet tool update -g PiperLang` updates the compiler; then run **Piper: Restart Language Server**. If `piper` is
somewhere else, set `piper.server.path` (and `piper.server.args`, e.g. `["path/to/piper.dll", "lsp"]` with `dotnet`
as the path).

The [language guide](https://piper-lang.org/language.html) and the
[repository](https://github.com/putridparrot/language-design/tree/main/piper) have the rest.

## Debugging

Without a `launch.json`, F5 debugs the program the current file belongs to. To debug something else, or pass
arguments, add a configuration (**Run: Add Configuration…** → **Piper: Debug**):

```json
{
  "type": "piper",
  "request": "launch",
  "name": "Debug Piper program",
  "program": "${workspaceFolder}/src",
  "args": ["--verbose"],
  "console": "integratedTerminal"
}
```

`program` is a `.piper` file (debugged with the rest of its program) or a folder. The extension builds it with
`piper build --exe` into a folder under your temp directory, then starts the C# extension's `coreclr` debugger on the
result. `console` is `internalConsole` (the Debug Console) by default; use `integratedTerminal` for a program that
reads input. Stepping into code Piper generates rather than code you wrote (such as the boxes behind trait calls on
builtin types) finds no source, since the generated C# isn't kept; step out of it.

## Programs with several files

A file is analyzed together with every `.piper` file under the nearest folder above it that has a `piper.json` file
or a `.csproj` using PiperLang.Build, matching what `piper run <folder>` and PiperLang.Build compile. A file outside
any such folder is a program on its own. To make a folder one program, add a `piper.json` to it: empty, or with a
`name` and an `output` of `"exe"` or `"library"` for `piper build`.

## Workspace trust

In a workspace VS Code doesn't trust, the extension still works, but the language server doesn't load what a
piper.json lists that could run code from the workspace: plugins given by path, packages and assemblies. VS Code also
ignores the workspace's own `piper.server.*` settings. Trusting the workspace loads them.

## Working on Piper itself

With Piper's repository open in VS Code, the language server is the piper built in the workspace
(`src/Piper.Cli/bin/Debug` or `Release`, whichever is newer), not the installed tool, so the editor knows what was
just built. It runs from a copy in the extension's storage, so `dotnet build` is never blocked by a locked file, and
when a build finishes it restarts on the new one by itself (the status bar says so; the **Piper** output panel says
which piper it runs). Setting `piper.server.path` turns this off.

To run the extension from source: `npm install` in `editors/vscode`, open that folder in VS Code and press F5, which
starts an Extension Development Host with it loaded. To install your own build, `npx @vscode/vsce package` there,
then **Extensions: Install from VSIX…**.
