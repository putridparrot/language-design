# Piper for Visual Studio

Support for [Piper](https://piper-lang.org) `.piper` files in Visual Studio 2022 and 2026. Piper is an experimental
language that compiles to C# on .NET.

- **Syntax highlighting**, from the same grammar as the [VS Code extension](../vscode/README.md).
- **Language features** from the Piper language server (`piper lsp`), such as errors as you type, completion, hover and
  go to definition.
- **Run Piper Program**, **Run Piper Tests** and **Debug Piper Program**, on the editor's right-click menu and the
  Extensions menu while a `.piper` file is active. Each saves your files, then uses the file's whole program: the nearest
  folder above it with a `piper.json` (or a `.csproj` using PiperLang.Build), or the file alone. Debugging has
  breakpoints, stepping and variables in the `.piper` source.

F5 isn't Piper's: it starts the solution's own project, if one is open. To give the commands keys, look for `Piper` under
**Tools > Options > Environment > Keyboard**.

## Getting started

The extension needs the Piper compiler, which comes as a .NET tool. With the
[.NET 10 SDK](https://dotnet.microsoft.com/download) installed:

```
dotnet tool install -g PiperLang
```

Then download `Piper.VisualStudio.vsix` from the newest Piper release on the
[releases page](https://github.com/putridparrot/language-design/releases), or build it (below), close Visual Studio, and
open the file to install it. If errors show in `.piper` files but keywords and comments have no colours, Visual Studio
hasn't read the grammar's registration yet: close it, run `devenv /updateconfiguration` in a Developer PowerShell, and
open it again.

To update the compiler, close Visual Studio first, as its language server holds the tool's files, then run
`dotnet tool update -g PiperLang`.

## New projects

The project templates are a package of their own. Install them once, and **Create a new project** lists **Piper Console
App** and **Piper Web API** (search for `Piper`):

```
dotnet new install PiperLang.Templates
```

They make ordinary .NET projects, so F5 and the build are Visual Studio's own. For a program folder with a `piper.json`,
which can use plugins, run `piper new` and open it with **File > Open > Folder**.

## Trust

A program's `piper.json` can list plugins, packages and assemblies, and loading them can run code. So the language server
leaves them out until you trust the program's folder, and code using them shows errors. When something was left out, a bar
across the top of Visual Studio offers **Trust this folder**, which covers the folders inside it too. Plugins that come
with piper, or that you added with `piper plugin add`, always work.

- The server has one setting for everything it has open. While a file outside your trusted folders is open, trusted
  programs do without their plugins and packages as well; they come back when it's closed.
- Trusted folders are remembered in `%LocalAppData%\Piper\VisualStudio\trusted-folders.txt`, one a line. To stop trusting
  one, delete its line and restart Visual Studio.
- The run, test and debug commands run the program, so they load everything it lists, trusted or not.

## Building

It needs Visual Studio with the **Visual Studio extension development** workload, and builds with Visual Studio's
MSBuild, not `dotnet build`. In a Developer PowerShell, in this folder:

```
msbuild -restore -p:Configuration=Release
```

That writes `bin\Release\net472\Piper.VisualStudio.vsix`. To try it without touching your own Visual Studio, install it
into the Experimental instance, which has its own settings and extensions, and open a file there:

```
VSIXInstaller /rootSuffix:Exp bin\Release\net472\Piper.VisualStudio.vsix
devenv /rootSuffix Exp /updateconfiguration
devenv /rootSuffix Exp hello.piper
```

CI builds it the same way on each change, and a release's has the release's version.

The grammar, the bracket and comment settings, the icon and the licence are the VS Code extension's own files, linked by
the project, so change them there. `piper.pkgdef` tells Visual Studio where they are.
