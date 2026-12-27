# Changelog

## 0.7.1

No changes; released with Piper 0.7.1.

## 0.7.0

No changes; released with Piper 0.7.0.

## 0.6.0

No changes; released with Piper 0.6.0.

## 0.5.0

No changes; released with Piper 0.5.0.

## 0.4.0

No changes; released with Piper 0.4.0.

## 0.3.0

No changes; released with Piper 0.3.0.

## 0.2.0

No changes; released with Piper 0.2.0.

## 0.1.10

No changes; released with Piper 0.1.10.

## 0.1.9

No changes; released with Piper 0.1.9.

## 0.1.8

No changes; released with Piper 0.1.8.

## 0.1.7

No changes; released with Piper 0.1.7.

## 0.1.6

No changes; released with Piper 0.1.6.

## 0.1.5

No changes; released with Piper 0.1.5.

## 0.1.4

- A quick fix for a spread written with two dots (`[0, ..xs]`): it changes them to Piper's `...`. It comes from the language
  server, so it needs piper 0.1.4.

## 0.1.3

- Highlighting for `by` in a stepped range (`for i in 0..<n by 2`), and for C#'s escapes `\u00e9` and `\U0001F600` in
  strings and chars.

## 0.1.2

- On the VS Code Marketplace, with an icon; the README says how to get the compiler from nuget.org.
- Regex literals, `re"…"`, are coloured as regexes, with their braces left alone.

## 0.1.1

No changes; released with Piper 0.1.1.

## 0.1.0

- Highlighting for `const`.
- In a workspace holding Piper's own source (this repository), the language server is the piper built there, not the
  installed tool, so new keywords and types aren't errors until the tool is updated. It runs from a copy in the
  extension's storage (so `dotnet build` isn't blocked by locked files), and restarts on each new build.
  `piper.server.path` turns it off.
- Highlighting for `not` and `and` in patterns, and for loop labels (`outer: for …`, `break outer;`).
- Markup: tags, attributes, text and entities highlighted as HTML, with holes (`{…}`) as Piper; `<script>` and
  `<style>` as text. A component tag (`<Card>`, `</Card>`) is coloured, hovered, gone to and renamed as its function.
- Completion in markup: HTML's elements and the components at a tag; a component's parameters, or HTML's (and
  htmx's) attributes, in a tag; and the record's fields for an input's `name` inside `<form for={NewLot}>`.
- Closing tags as you type: `<div>` gets `</div>` after the cursor when its `>` is typed (not after a void element
  such as `<br>`, a self-closing tag, or one already closed). Turn it off with `piper.autoClosingTags`.
- Hover on HTML's elements and attributes in markup, and htmx's: what each is for, with a link to MDN or htmx.

### The first version

For Piper 0.1:

- Syntax highlighting for `.piper` files.
- The Piper language server's features:
  - diagnostics as you type, including mistakes in `piper.json`;
  - hover and go to definition;
  - find references and rename;
  - completion and signature help, with the wrapped value's members and unwrapping snippets after `x.` on an optional;
  - inlay hints for inferred types;
  - semantic highlighting;
  - a quick fix that adds a match's missing arms;
  - an outline.
- **Piper: Run** (▶, Ctrl+Shift+F5) and **Piper: Run Tests**.
- Debugging with F5, through the C# extension's .NET debugger, with breakpoints and stepping in `.piper` files.

See [Piper's changelog](https://github.com/putridparrot/language-design/blob/main/piper/CHANGELOG.md) for the language itself.
