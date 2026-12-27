# Piper project templates

Project templates for [Piper](https://piper-lang.org), an experimental language that compiles to C# on .NET. They need the
[.NET 10 SDK](https://dotnet.microsoft.com/download) or later.

```
dotnet new install PiperLang.Templates
dotnet new piper-console -o Hello
dotnet run --project Hello
```

| Template | Short name | What it makes |
|---|---|---|
| Piper Console App | `piper-console` | A program with a `Main` and a test |
| Piper Web API | `piper-web` | An ASP.NET Core web API, with tests |

In Visual Studio, once they're installed, look for `Piper` in **Create a new project**. The
[Piper extension](https://github.com/putridparrot/language-design/tree/main/piper/editors/visualstudio) adds highlighting,
completion and errors as you type.

The projects are ordinary .NET projects, which can have C# beside their Piper: the `PiperLang.Build` package compiles their
`.piper` files as part of the build. It leaves out `test` blocks, which the
[Piper tool](https://www.nuget.org/packages/PiperLang) runs:

```
dotnet tool install -g PiperLang
piper test Hello
```

`PiperLang.Build` doesn't load Piper's plugins (`services`, `web` and the rest), so the web API here uses ASP.NET Core
directly. For a program that uses plugins, without a `.csproj`, use the tool's `piper new api --template web`.

To update the templates, run `dotnet new update`; to remove them, `dotnet new uninstall PiperLang.Templates`.
