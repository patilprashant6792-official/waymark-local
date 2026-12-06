# Language support: code inside other formats

Branch: `feature/embedded-formats-indexing`. Razor components and views (`.razor`, `.cshtml`), Vue and Svelte single-file components (`.vue`, `.svelte`) and Jupyter notebooks (`.ipynb`) are indexed by the parsers Waymark already has, with no new tool, tool parameter or database column.

## The rule: same lines

Each format is turned into a text of its host language with **exactly the lines of the file**, and that text goes to the existing parser. Every line number the index stores is therefore a real line of the file, so `code_outline`, `code_method`, `code_callers`, flows, drift checks and `file_edit_lines` need no mapping.

| Format | Indexer | Host parser | Stored as |
|---|---|---|---|
| `.razor`, `.cshtml` | `Modules.Code/Razor/RazorIndexer` | Roslyn (`SyntaxExtractor`) | `csharp` |
| `.vue`, `.svelte` | `Languages.TypeScript/SfcIndexer` | tree-sitter TypeScript/TSX/JavaScript (`TypeScriptExtractor`) | `typescript` or `javascript`, after the scripts' `lang` |
| `.ipynb` | `Languages.Python/NotebookIndexer` | tree-sitter Python (`PythonExtractor`) | `python` |

The shared pieces are in `Waymark.Core/Code`: `EmbeddedFormats` (extensions, outline notices, component names), `Embedded/LineProjection` and `Embedded/TextLines` (the same-lines text), `Notebooks/NotebookView` (a notebook as text, and edits back to JSON), `SourceFileReader` and `CodeIndexFormat`.

## Razor

```
Counter.razor                          what Roslyn parses
 1 @page "/counter"                     1 public partial class Counter {
 2 @using Shop.Models                   2
 3 @inject ILogger<Counter> Log         3 [Inject] public ILogger<Counter> Log { get; set; }
 4 <h1>@Title</h1>                      4 protected override void BuildRenderTree() { _ = Title;
 5 <button @onclick="Increment">        5 Increment();
 6   @Format(count)</button>            6 _ = Format(count); }
 7 @code {                              7
 8   int count;                         8   int count;
 9   void Increment() => count++;       9   void Increment() => count++;
10 }                                   10
```

- The class is named after the file; Roslyn closes it at the end of the file. Namespace: `@namespace`, else the nearest `.csproj` name plus the folders below it (a `RootNamespace` property is not read).
- Directives are read by the projector: `@using` (usings), `@page` (`Route`), `@attribute`, `@layout`, `@rendermode` (attributes), `@inherits`, `@implements`, `@model` (base list), `@typeparam`, `@inject` (an `[Inject]` property in its line).
- `@code` and `@functions` stay in their lines as members; Roslyn finds where they end (`MemberBlockEnd`), so strings and raw strings with braces are safe.
- Each run of markup lines is a render method (`BuildRenderTree`, or `ExecuteAsync` in `.cshtml`) whose statements are the markup's C#: `@x`, `@(x)`, event handlers (`@onclick`, `On…` parameters of components, `@bind:set` / `@bind:after`), the headers of `@if`, `@foreach`, `@for`, `@while`, `@switch`, `@using`, `@lock`, and the code of `@{ }` blocks. A bare handler name becomes a call (`Increment();`), so the handler in a code-behind `partial class` is linked too.
- Every statement is parsed on its own before it is used, and a render method that does not parse is rebuilt without `@{ }` code, then without statements. Broken markup can never swallow the members after it.
- Classification: `page` (with `@page`), `component` (.razor), `view` (.cshtml), `configuration` (`_Imports.razor`, `_ViewImports.cshtml`).

## Vue and Svelte

```
UserCard.vue                           what the TypeScript parser sees
 1 <template>                           1 function template() {
 2   <li v-for="u in users"             2 (users);
 3       @click="select(u)">            3 (select(u));
 4     {{ format(u.name) }}</li>        4 (format(u.name));
 5 </template>                          5 }
 6 <script setup lang="ts">             6
 7 import { format } from './fmt'       7 import { format } from './fmt'
 8 function select(u: User) { … }       8 function select(u: User) { … }
 9 </script>                            9
```

- Script code keeps its lines and columns (Vue `<script>` and `<script setup>`, Svelte instance and module scripts). Every top-level name is public, because the template uses it.
- A Vue `<template>`, and each run of Svelte markup, is `function template()` with the markup's code: `{{ }}` / `{expr}`, bound attributes (`:x`, `v-bind:`, `v-if`, `v-show`, `v-model`, …), the source of `v-for` / `{#each}`, `{#if}`, `{#await}`, `{#key}`, `{@html}`, `{@const}`, `{@render}`, `use:` actions, and event handlers (`@click`, `v-on:`, `on:click`, `onclick`). A bare handler name becomes a call.
- Vue's options API (`export default { … }`, `defineComponent({ … })`) is a namespace named after the component; the entries of `methods`, `computed` and `watch` are its members (`TypeScriptExtractor.SfcComponentName`).
- Svelte runes (`$state`, `$derived`, `$effect`, `$props`, …) are not recorded as calls.
- A template in another language (`lang="pug"`) gets its member but no statements.
- Component tags (`<UserCard>`) are not calls, the same as JSX tags; find their uses with `code_grep`.

## Notebooks

```
analysis.ipynb on disk                 what every tool shows and edits
41  "source": [                        41 # %% [code] cell 3
42   "def train(df):\n",               42 def train(df):
43   "    return fit(df)\n",           43     return fit(df)
44   "%time train(df)"                 44 %time train(df)
45  ],                                 45
46  "outputs": [ …image… ]             46
```

- `NotebookView` reads the JSON once and makes the view: code lines in their lines, markdown and raw lines as `# text`, a `# %%` line per cell, everything else blank. Outputs are never shown or indexed.
- The view is what `code_read`, `code_grep`, `code_method`, flows and the file tools see (`LoadedText.LoadAsync`, `CopySourceReader.LoadAsync`), with the hash of the file's bytes.
- The parser reads the code cells only, without IPython lines (`%magic`, `!shell`, `obj?`) and without cells that start with a non-Python cell magic (`%%bash`).
- `file_edit_lines` edits the view; each edit must stay inside one cell (`NotebookView.ApplyEdits`). Only the cells' `source` arrays are rewritten, in Jupyter's layout; outputs and metadata keep their bytes and the result is parsed again before it is written. `append`, cuts out of a notebook and `file_replace` are refused; `file_write` must write notebook JSON.
- Size: up to 25 MB (`NotebookView.MaxBytes`), because outputs are not read.
- Only notebooks stored one source line per JSON line (Jupyter, VS Code, Colab) are shown as cells; others are read as JSON, indexed without members, and say why in the outline. Notebooks of non-Python kernels are shown as cells but not indexed.
- `.ipynb` is an allowed extension; `.ipynb_checkpoints` is a blocked folder.

## Rebuilding after an indexer change

The index skips files whose bytes did not change. `CodeIndexFormat.Version` is stored under the setting `code.index_format`; at start-up a different number rebuilds every enabled workspace once (`IndexScheduler.QueueEnabledWorkspacesAsync`). Bump it when an indexer stores something different for the same bytes.

## Known limits

- Vue options API: links from the template to methods are matched by name only (the template cannot know the receiver).
- Razor: plain C# lines inside `@if` / `@foreach` bodies are not read (headers and `@` expressions are); tag helpers (`asp-action`, `asp-page-handler`) are not calls.
- Notebooks: new cells cannot be added by line; edited cells keep their old outputs.
