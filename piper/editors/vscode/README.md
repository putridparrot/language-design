# Piper for VS Code

Support for [Piper](../../README.md) `.piper` files:

- **Syntax highlighting**, including string interpolation and raw strings.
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
  - an outline
  - in markup: completion of tags, attributes and a typed form's field names; hover on HTML's elements and
    attributes; and closing tags as you type a start tag's `>` (the `piper.autoClosingTags` setting turns it off)

- **Running:** the ▶ button in the editor title bar, **Piper: Run** or Ctrl+Shift+F5 saves your files and runs the
  current file's program with `piper run`, in the terminal panel.
- **Tests:** **Piper: Run Tests**, in the same run menu as ▶ and debug, runs the current file's program's `test` blocks with `piper test`, in the terminal panel.
- **Debugging:** F5, or the debug button next to ▶, builds the current file's program and debugs it with breakpoints,
  stepping and variables in the `.piper` source. It uses the .NET debugger from Microsoft's
  [C# extension](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp), which needs to be installed.

## Installing it locally

Piper isn't on the Marketplace or nuget.org yet, so both the extension and the compiler come from this repository.

**1. Package and install the extension** (from the `piper` folder):

```
cd editors/vscode
npm install
npx @vscode/vsce package
code --install-extension piper-language-0.1.1.vsix
```

(or **Extensions: Install from VSIX…** in VS Code). It's then installed like any other extension, in every window.
After changing the extension, package and install it again.

**2. Give it the compiler**, in one of two ways, from the `piper` folder again (`cd ../..` after step 1):

- **As the `piper` tool**, which also gives you `piper` on the command line:

  ```
  dotnet pack src/Piper.Cli -c Release -o artifacts
  dotnet tool install -g PiperLang --add-source artifacts
  ```

  The tool installs into `%USERPROFILE%\.dotnet\tools` (`~/.dotnet/tools` elsewhere), which the .NET SDK puts on your
  PATH; `piper --version` checks it.

- **Or point the extension at the compiler you build**, in your user settings (**Preferences: Open User Settings
  (JSON)**), so a `dotnet build` is all it takes to update it:

  ```json
  "piper.server.path": "dotnet",
  "piper.server.args": ["D:/Development/putridparrot/language-design/piper/src/Piper.Cli/bin/Debug/net10.0/piper.dll", "lsp"]
  ```

**3. Restart VS Code**, closing every window rather than reloading one, so it loads the extension and sees `piper` on
the PATH. Then open a `.piper` file: it's highlighted, errors show as you type, and ▶ runs it.

### Keeping it up to date

The installed tool and extension are copies of what you built; changing this repository doesn't change them.

- **Working on Piper itself,** with this repository open in VS Code, there's nothing to do: the language server is the
  piper built in the workspace (`src/Piper.Cli/bin/Debug` or `Release`, whichever is newer), not the installed tool,
  so the editor knows what was just built. It runs from a copy in the extension's storage, so `dotnet build` is never
  blocked by a locked file, and when a build finishes it restarts on the new one by itself (the status bar says so;
  the **Piper** output panel says which piper it runs). Setting `piper.server.path` turns this off.

- **After changing the compiler**, for other workspaces, with the `piper` tool, pack and update it (each pack is numbered newer than the
  last, `0.1.0.463511`, so the update always takes it), from the `piper` folder:

  ```
  dotnet pack src/Piper.Cli -c Release -o artifacts
  dotnet tool update -g PiperLang --add-source artifacts
  ```

  With the settings instead, `dotnet build` is enough. Either way, then run **Piper: Restart Language Server** in VS
  Code. (Updating or rebuilding while VS Code runs the compiler fails with the file locked: close VS Code first.)

- **After adding or changing a plugin**, there's no need to reinstall. A plugin made with `piper plugin new` adds
  itself to piper each time it's built; for another, run `piper plugin add <its folder>`. The language server picks it
  up while VS Code is open. A plugin that piper.json gives by path is picked up when it's rebuilt, without even that.

- **Workspace trust:** in a workspace VS Code doesn't trust, the extension still works, but the language server
  doesn't load what a piper.json lists that could run code from the workspace: plugins given by path, packages and
  assemblies (see [docs/plugins.md](../../docs/plugins.md)). VS Code also ignores the workspace's own `piper.server.*`
  settings. Trusting the workspace loads them.

- **After changing the extension**, package and install it again, then restart VS Code:

  ```
  cd editors/vscode
  npx @vscode/vsce package
  code --install-extension piper-language-0.1.1.vsix --force
  ```

When the extension runs from this repository instead (F5 in `editors/vscode`) and `piper` isn't installed, it uses the
compiler built there (`src/Piper.Cli/bin/Debug` or `Release`) without any of this.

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
reads input. Stepping into code Piper generates rather than code you wrote (such as the boxes behind trait calls on builtin types)
finds no source, since the generated C# isn't kept; step out of it.

## Programs with several files

A file is analyzed together with every `.piper` file under the nearest folder above it that has a `piper.json` file
or a `.csproj` using Piper.Build, matching what `piper run <folder>` and Piper.Build compile. A file outside any such
folder is a program on its own. To make a folder one program, add a `piper.json` to it: empty, or with a `name` and an `output` of `"exe"` or `"library"` for `piper build` (see the [README](../../README.md)).

## Running from source

```
cd editors/vscode
npm install
```

Then open the folder in VS Code and press F5, which starts an Extension Development Host with the extension loaded. To
install it in VS Code itself, see [Installing it locally](#installing-it-locally).
