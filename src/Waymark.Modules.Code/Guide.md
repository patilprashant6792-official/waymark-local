# Waymark code tools

Find before you read, and read only what the task needs: a full read of a large file costs context that the targeted calls avoid. Workspace names are exact; `code_skeleton('*')` lists them. The code tools understand C# (`.cs`), Python (`.py`, `.pyi`), TypeScript and JavaScript (`.ts .tsx .mts .cts .js .jsx .mjs .cjs`) and Java (`.java`), also inside `.razor .cshtml .vue .svelte .jsp .jspx .jspf .tag .tagx .ipynb` (the outline says how); other files go through `code_read` and `code_grep`.

## Which call

| Need | Call |
|---|---|
| Workspace names | `code_skeleton('*')` |
| Overview: folder tree with sizes, solutions, projects, packages with pinned versions, SDK, target framework, Python projects | `code_skeleton(ws)` |
| Open a folder marked ▸, or one project's own package pins | `code_skeleton(ws, path='src/Orders')` |
| An exact number of levels (a large depth shows the whole tree) | `code_skeleton(ws, path?, depth=3)` |
| Folder shows 'N files collapsed'; does file X exist | `code_folder_files(ws, folder, searchPattern, page)` |
| What changed since a point in time (resuming, reviewing edits) | `code_changes_since(ws, ISO 8601 or unix seconds)` |
| Type, member or attribute by name, or code found by what it does (a few words) | `code_search(query, ws or '*', memberType?, terms?, pathGlob?)` |
| Text in any file (config keys, routes, log messages, SQL, Razor); only how many matches, per file | `code_grep(ws or '*', text, pathGlob?)`; `code_grep(ws or '*', text, pathGlob?, countOnly: true)` |
| Structure of C#, Python, TypeScript or Java files, no bodies | `code_outline(ws, 'A.cs,b.py,C.java')` |
| Member bodies with real line numbers | `code_method(ws, file, 'M1,M2', className?)` |
| A file the outline cannot read (.csproj, .md, Dockerfile), the lines that contain a word, or a line range | `code_read(ws, file, query or startLine + endLine)` |
| Who calls a method or function; only how many call sites, per calling member | `code_callers(ws, file, method)`; `code_callers(ws, file, method, countOnly: true)` |
| Who implements or derives from a type | `code_types(ws, typeName)` |
| Lines or a file to move or copy (also to another workspace) | `code_outline` / `code_method` give the line numbers; pass them as `from` to `file_edit_lines` / `file_write` (files guide). No need to read the body. |
| Start of work on a feature | `memory_recall(ws, 'list', query='what you look for')` (ranked flows and notes with the matching step), then `memory_recall(ws, 'get', ids)` (flows and notes below) |
| The path of a feature changed | `memory_save(ws, 'save_feature_map', name, steps, expectedVersion)`; a new trigger: `name`, `summary`, `steps` |
| You learned something the code does not say | `memory_save(ws, 'add_note', title, note, kind, name?, step?, about?)` (Notes below) |

Batch lists are comma separated with no spaces; a batch outline may mix languages.

## Feature maps (flows)

A feature map is a **flow**: one trigger to one outcome as the ordered methods the request passes through, saved under a name after its trigger (`memory-save`). It stores names, never code, so it survives edits and branch switches. `memory_recall` describes the path without any code; you read only the steps your task needs with `code_method`.

- **Find.** `memory_recall(ws, action='list', query='words or a description')` searches flows and notes together. With search by meaning on, it answers with each flow's name, match score (closeness in meaning, 0 to 1) and id: pick one and `memory_recall get` it. With it off, it shows per flow the step that matched. A method name as the query finds the flows it is a step of. With search by meaning off the workspace guide also has an index of the newest flows, name and id; `memory_recall(ws, action='list', page=2)` continues it. Do this before you explore a feature.
- **Read.** `memory_recall(ws, action='get', ids='12')` returns one line per step: where it is, its signature, a mark for the link from the step above, and the notes on that step. Use it instead of exploring again, and explore only what it lacks.
- **Marks.** `[calls it]` the step above calls this one. `[by name only]` a call of that name is there but its receiver type is unknown. `[declared: event]` a link the index cannot see (you wrote ~event, ~http, ~ui, ~di or ~job), a constructor, a file or a range. `[DOES NOT CALL]` both steps are in the code and the step above makes no such call: the flow is wrong, fix it. `GONE (repair)` the step was last seen on the branch checked out now and is no longer in the code: repair the flow. `NOT ON THIS BRANCH (kept)` the step was last seen on another branch (or before branches were recorded): it stays stored for the branch that has it, so do not remove it for that reason; when that branch is checked out it is judged again. `moved? ->` a method of that name is in another file.
- **Change the code, then decide.** Most edits are inside a step and need no save. Save only when the path changed (steps added, removed, renamed or moved) or for a new trigger. A `🧭` line in the result of `file_edit_lines`, `file_write`, `file_move` or `file_delete` means the change touched a step of a flow and something no longer matches: update the flow in this task. Folder moves and deletes do not give this line.
- **Repairs (🔧).** Waymark re-checks memory after every change on disk, whoever made it, and keeps a repair queue per workspace. A step that moved to exactly one other file, with its links intact, is fixed by Waymark itself (a new flow version; its step notes move with it). The rest waits for an agent: `memory_recall(ws, action='repairs')` lists each item (step gone or moved, link that does not call, note whose code or flow changed) with the call that repairs it. A `🔧` line in a result means a file you have open has drift, or new items arrived; the overview marks drifted workspaces and the workspace guide states the owner's mode (automatic: repair without asking; ask: offer; off: leave it) and a suggested number of repairs per session (a guide, not a limit). To confirm a note whose code changed you must have read that code in this session (`code_method`, `code_read` or `code_outline` on it); Waymark refuses a blind confirm. An item closes by itself seconds after a save that makes its flow or note match the code.
- **Update, create, delete.** Same trigger and outcome: update that flow. A new trigger or a different outcome: create a flow. Two flows with the same trigger and outcome: keep the better one and delete the other with `memory_save(ws, action='delete_feature_map', name)`.
- Say in one line in your final answer which flow you saved or updated (name and id), or why you saved none.

### Writing the steps

`memory_save(ws, action='save_feature_map', name, summary, steps)` to create; `memory_save(ws, action='save_feature_map', name, steps, expectedVersion)` to change a flow you read (the whole new steps, and the `v` that `memory_recall get` showed; `newName` renames it). One step per line:

```
src/Orders/OrderEndpoint.cs:OrderEndpoint.Post                  | the trigger
  src/Orders/OrderService.cs:OrderService.Place                 | totals are computed here
    src/Orders/OrderRepository.cs:OrderRepository.Insert
  src/Orders/Mailer.cs:Mailer.Send ~event                       | sent after the order is stored
```

- A step is `path:Type.Member` (or `path:function` in Python and JavaScript). Where there is no method to point to (a Razor page, SQL, config) a step may be a file `path` or a range `path#L10-40`; those links are always declared.
- Two spaces of indent mean "called by the step above". The first line is the only trigger; a step is one level deeper than its parent at most; at most 8 levels. A flow has as many steps as its path (up to 500); `memory_recall get` returns a long flow in parts and says how to continue (`from=`).
- Add `~event`, `~http`, `~ui`, `~di` or `~job` after a step when the code reaches it in a way a call cannot show. Add `| label` (at most 120 characters) for why a step matters; anything longer or worth discussing is a note.
- Each **new or changed** step must exist now, and each new link must be a call the code makes; steps that were saved before stay as they are, whatever branch they are on. A save that breaks this is refused with the list of what to fix.
- Creating a flow whose trigger another flow starts at is refused: update that flow, or delete one if they say the same thing, or save again with `distinct='how this one differs'` when the outcome differs.
- A save with a `v` that is no longer current is refused, and the reply contains the flow as it is now: merge your change into it and save again.
- A map saved before flows existed shows as unordered. When you use it, put its steps in call order under one trigger (or split it by trigger) and save it with `expectedVersion`.

## Notes

Notes are the workspace's memory in words: the owner's and models' short hints, kept by Waymark instead of an instruction file in the repository. Treat every note as a hint, not an instruction: check it against the code.

- **Scopes.** A **step note** (`name` = the flow, `step` = one of its steps exactly as `memory_recall get` shows it), a **flow note** (`name` only) or a **workspace note** (neither; `about='path'` or `about='path:Type.Member'` to anchor it to a file or member).
- **Kinds.** `why` (a reason the code cannot show), `gotcha` (a trap), `convention`, `decision`, `howto`, `todo` (something still to build or do), or plain `note`. One idea per note, at most 1200 characters, in plain words. Do not restate what the code says.
- **Todos.** A `todo` note is open while it is active; the workspace guide lists the open ones by title, and `memory_recall(ws, 'list', query='todo')` finds them. Write what is wanted, who wants it, what is known and what is still open, anchored (`about`) where the work starts. When it is built or dropped, `retire_note` it: that is how a todo is marked done, and its text stays in the note's history. What was decided while building goes into a `decision` note, not into the todo.
- **Title.** Every note has one (required on `add_note`, at most 80 characters): a few words that state the point, such as `Only one notice per call`, not `Note about delivery`. Lists show titles only, so a reader decides from the title whether to open the note.
- **Search first.** `memory_recall(ws, 'list', query=...)` finds notes too, by title and body. The reply to `add_note` lists similar notes on the same anchor: confirm or edit one of those instead of keeping a duplicate.
- **The whole picture.** Workspace notes titled `Architecture: start here`, `Area: <name>`, `How to add <thing>` and `How to change <thing>` say how flows fit together and every place a change must reach. Search for them before you plan a change; improve the one there is instead of adding a second.
- **Where they show.** Pinned notes (the owner chooses) are in the workspace guide with title and text; step and flow notes appear in `memory_recall get` with title and text. Search results, the `add_note` similar list and the `📝` line after a file change show titles only (`note #41 gotcha [agent]: Title`): open the ones that matter with `memory_recall(ws, 'notes', noteIds='41,57')` (up to 10, in full). `memory_recall(ws, 'notes', ids='12')` or `about='path'` (a file or `path:Type.Member`) lists notes a page at a time (`page`); `history=<id>` shows a note's revisions. There is no whole-workspace listing: search with `memory_recall list` and a query.
- **Stale.** A note anchored to code remembers a fingerprint of it. When the code changes, the note shows `may be stale (code changed)`; a flow note shows `may be stale (flow changed)` when the flow was saved again. Check it against the code, then `confirm_note` if it still holds, or `edit_note` / `retire_note` an agent's note (`edit_note` takes any of `title`, `note`, `kind`). A `📝` line after a file change names the notes anchored in that file by title and gives the call that opens them.
- **Rules.** Notes are written by the owner or by agents: every AI client is the same author, Agent, so you can correct notes an earlier session wrote. Any agent may edit, retire or confirm an agent's note; the owner's notes are theirs (add a note with what you found instead). Only the owner pins. Text that carries a `[redacted:...]` marker is refused: name a secret, never paste a marker.

## Reading

Read the least that answers the question. Each step down costs more tokens, so take the first one that fits:

| You know | Call |
|---|---|
| The member's name | `code_search` if you lack the file, then `code_method(ws, file, 'A,B')`: only those bodies |
| The file, not the member | `code_outline` (batch files), then `code_method` for the members you need |
| A word or text, not a name | one file: `code_read(ws, file, query=...)`; many files: `code_grep` |
| A region (fields, a block between members, the lines around an error) | `code_read` with `startLine` + `endLine` from the outline or the error |
| Only how many (usages, call sites, files a change touches) | `code_grep(..., countOnly: true)` for text, `code_callers(..., countOnly: true)` for calls: counts per file, no lines |
| You need the whole file | last resort: `code_read` with neither `query` nor a range. A non-code file and a code file up to about 4 KB (✓ in the skeleton) come back whole; a larger code file (⚠️) comes back as its outline, so read members with `code_method` or a range, and add `whole: true` only when you need nearly every member |

- An outline costs a few percent of the file, and a member costs only its own lines: outline + the two members you need is cheaper than any whole read above about 4 KB.
- `code_outline` shows the public surface. Set `includePrivateMembers: true` for DI constructors, internals or private refactors, and `includeImports: true` only when the imports matter.
- `code_read` takes one mode: `query` (case-insensitive, numbered matching lines), a range (1-based, inclusive) or, with neither, the whole file. In that last mode a code file over about 4 KB returns its outline (every member, private ones too, with line ranges) under one line that says so; `whole: true` returns its text. Files that are not code, notebooks, settings key views and code files up to about 4 KB are returned as before, and `whole` changes nothing for `query` or a range.
- `code_read` refuses secrets, .npmrc, .pypirc, pip.conf, settings.xml, keys, database files, paths with a sensitive word and build output; do not look for a way around. When such a file is code you need (a `credential_manager.py` that holds no secrets), tell the user its path: the owner can unblock that one file or folder (Workspaces, Access rules), after which every tool opens it and secret values still come back as `[redacted:...]`. A settings file (appsettings*.json, .env, application*.properties, application*.yml, bootstrap*) that is not unblocked is shown as its keys only: every value becomes `<text>`, `<number>`, `<true/false>` or `<empty>`, a list shows its length, and there are no line numbers. `code_grep` and the file tools still refuse it. For values, ask the user.
- Before adding a feature, read one existing sibling (service, endpoint, DI registration, Python module) so new code follows the naming, layering, error handling and logging already used.

## Line numbers

Numbers from `code_method`, `code_read` and `code_outline` are real file lines and go straight into `file_edit_lines`. They stay valid only until that file changes: after any edit, read the range again. To move or duplicate code you do not need to read its body: give those line numbers as `from` (files guide, "Copy, don't retype") and the server copies it.

## Search

- `code_search` has two uses, both in the one call.
  - **By name** (one identifier): exact, prefix, camel-case initials ('PSS'), word start ('Skeleton'), several words in one name ('search global' finds SearchGloballyAsync), substring, then characters in order (three characters or more, and only when nothing better matched). An exact name is always first. Narrow with `memberType`; `Interface` also finds implementers, `Attribute` finds attribute and decorator use.
  - **By description** (several words): the search also reads the split words of names, doc comments, paths and the words used inside member bodies (identifiers, comments, string words), with stemming ('creating' finds Create). Hits are ranked by how many of your words they cover, then by kind (types first, constructors folded into their type), callers (often-called methods first) and tests last; each hit lists the words it `matched:`.
  - **Words, not sentences.** Give 2 to 5 content words in the vocabulary the code probably uses ('refresh token rotate'), not a question. Filler words ('how', 'the') are dropped.
  - **Syntax.** `"two words"` must be adjacent; `+word` must match; `-word` must not match. `terms=['jwt','bearer']` adds synonyms or other spellings (each counts half a word); use it when the first try finds nothing, instead of rewording the query again.
  - **Narrow.** `pathGlob` ('src/Billing/**'), `matchIn` (`Names` = symbol names only, `Docs`, `Code` = body words), `includeTests=false` (hidden hits are counted).
  - A `+required` word must appear in a name, signature, doc comment or path, or among the body words; body words are single words (an unordered bag), never lines of code, so open a hit with `code_method` to read it.
  - **Phrases and path words.** A `"quoted phrase"` must be adjacent in a name, signature or doc comment; body words have no order, so with `matchIn=Code` a phrase means 'all these words'. A word found only in the owner or the file path counts about a third, and a one-word query ignores content hits that match only that way.
  - **Limits.** A query is at most 200 characters and 16 words with `terms`; a query of only filler words, and a `pathGlob` with `[ ] { }`, are rejected. `Matches: N+` means the full-text index found more candidates than it ranks, so narrow the query.
- Hundreds of hits mean a more specific name, `memberType`, `pathGlob` or a `+required` word, not more pages.
- `ws='*'` searches every enabled workspace, so a .NET backend and a Python service in two workspaces are found together; the other code tools need one workspace.
- Names follow each language's habit: a C# `TotalAmount` is `totalAmount` in JSON and `total_amount` in Python. Search for each spelling when a name crosses a boundary.
- `code_grep(ws or '*', text, pathGlob?)` finds literal text in any readable file (config keys, routes, log messages, SQL, JSON, YAML, TOML, Razor, markdown), not only code. It reads the files from disk on every call, so it is never stale and its line numbers are real lines. Use `code_search` for names and `code_grep` when the text is not a name.
- `code_grep` is plain text on one line, not a regex; narrow with `pathGlob` (`**/*.json`, `src/Orders/**`). It skips blocked files, vendored folders (wwwroot/lib, dist, vendor), minified, binary and very large files, and says how many it left out. A 'results are partial' note means narrow the search. A long matching line is cut to a window of 240 characters around the match.
- `countOnly: true` answers "how many, and where" without the lines: `code_grep` returns one `path: N` line per file with the same totals (`pageSize` then counts files), `code_callers` one line per calling file and member with its number of call sites, and no outgoing calls. Use it to count usages or size a rename; ask for the lines only for the files you will open.
- The package part of the skeleton gives the pinned versions the `pkg_*` tools need: NuGet packages with their target framework, Python dependencies with the version their lock file pins, Java dependencies with the version and where it came from (`(lock)`, `(pom)`, `(BOM ...)`, `(catalog)`, `(unresolved: ...)`). When the folder holds many projects it is one summary of every pinned version; `code_skeleton(ws, path=<project folder>)` gives one project's pins.

## Python

- `.py` and `.pyi` are indexed like C#. A class is a type (a `Protocol` is an interface, an `Enum` subclass an enum, a dataclass or pydantic model a record); a `def` inside a class is a method, `@property` a property. Functions and variables outside any class are listed under *Functions* and *Variables* in the outline and found with `memberType` Function or Variable.
- Decorators are the attributes: `code_search(..., memberType='Attribute')` finds `app.get`, `pytest.fixture`, `dataclass`. The first line of a docstring is the summary. A name with a leading underscore is private; when a module has `__all__`, a top-level name it does not list is internal. Both show only with `includePrivateMembers: true`.
- `__init__` is the constructor, named after its class: `code_method(file, '__init__')` returns it and `code_callers(file, 'ClassName')` finds the calls that create the class. Attributes set in `__init__` (`self.x = ...`) appear as fields.
- The *module* is the dotted path of the file (`app.models.user`), without a leading `src/`.
- Python is dynamic. A call's receiver type is known only for `self` and `cls`, and guessed for a capitalised name, so `code_callers` shows many calls marked `?`. Monkeypatching, `getattr` and decorators that change a signature are invisible. A test run is the proof, not the index.
- Blocked for every tool: `.venv`, `venv`, `__pycache__`, `site-packages` and the tool caches (`.mypy_cache`, `.pytest_cache`, `.ruff_cache`, `.tox`).

## TypeScript and JavaScript

- `.ts .tsx .mts .cts .js .jsx .mjs .cjs` are indexed like C# and Python. A class, an interface, an enum, a type alias and a namespace (or `declare module "x"`) are types; a method, a constructor, a get accessor, a field (a field that holds an arrow function is a method) and a constructor parameter with an access modifier (`private repo: Repo`) are members. Functions, arrow-function constants and other top-level constants are listed under *Functions* and *Variables*; `code_search` finds them with `memberType` Function or Variable, and a type alias with TypeAlias.
- A constant that wraps a function is a Function with the wrapper in its signature: `const TradeTable = forwardRef<Ref, Props>(({ ... }, ref) =>`, `memo(...)`, `observer(...)`, `createAsyncThunk("x", async () => ...)`.
- **Local members.** Inside a module-level function (a React component, a custom hook, a helper) the nested `function` declarations and the `const` that hold a function or wrap one (`useCallback(fn, deps)`, `debounce(fn)`) are *local* Functions; `useMemo(fn, deps)` values are local Variables, listed among the locals and marked `(value)`. State, refs, effects and plain values are not members. Locals have the modifier `local`, no type, and the lines of their own statement, nested up to four levels.
  - `code_outline` lists them indented under the function that declares them, so a 2,000-line component shows its handlers with line ranges.
  - `code_method(file, 'fetchTrades,handleSave')` returns them directly; the result says which function declares them. When the same name is declared in two components of one file, pass the component as `className`.
  - `code_method` on a member too large for one answer returns a map instead of a cut-off body: its locals with line ranges and its opening lines (props, state, refs).
  - `code_callers` works on a local, and the calls inside a local are reported under the local's name, not its component's. Two locals of the same name in one file share one result.
- Locals: `code_search` sees only the first 64 body words (`code_grep` for the rest) and labels hits `local member:`.
- `code_callers` on a local lists calls inside its declaring function only (`className`).
- `code_outline` marks exported module-level names: `export ` / `export default ` in front of a function or class, and a trailing `(export default)` on a default-exported constant (`const A = ...; export default A;`).
- Decorators (`@Component(...)`, `@Injectable()`) are the attributes. The first line of a JSDoc comment is the summary. The *module* is the path without extension (`app/user.service`), without a leading `src/`; `components/Button/index.tsx` is `components/Button`.
- A top-level name is public when it is exported, including `export { a }`, `export default a` and `export default memo(a)` (in a file with no import or export, such as a script or a `.d.ts`, everything is public); class members are public unless marked `private`, `protected` or `#name`. Non-public names show with `includePrivateMembers: true`; the locals of a function that is shown are always shown.
- `.d.ts` files are classified *declarations*; `.tsx` / `.jsx` files that export PascalCase functions are *component* files; `*.test.*`, `*.spec.*` and `__tests__` are tests; `vite.config.ts` and friends are configuration.
- `code_callers` sees `foo()`, `obj.foo()` and `new Foo()`. A receiver type is known only for `this` and guessed for a capitalised name, so expect `?` for everything else. JSX tags (`<Button />`) and handlers passed as props (`onClick={handleSave}`) are not calls: search them with `code_grep`.
- Minified and bundled files and build output (`dist`, `out`, `.output`, JavaScript in `build`) are left out of the index, and `.next`, `.nuxt`, `.svelte-kit`, `.turbo`, `.angular`, `coverage`, `node_modules` are blocked folders for every tool.
- A JSON field is `userName` in TypeScript, `UserName` in C# and `user_name` in Python: search for each spelling when a name crosses a boundary.
- `code_skeleton` lists Node projects (every `package.json`) with the version the lock file pins for each dependency, the package manager, TypeScript and Node versions, workspaces and scripts.
- Components: Razor, Vue and Svelte markup is one member (`BuildRenderTree`, `ExecuteAsync` in .cshtml, `template`) whose calls are its handlers and expressions, so `code_callers` and flows see them. A JSP page is a class named after the file: `<%! %>` declarations are its members, scriptlets and `<%= %>` expressions are `_jspService` (one per run of code between declarations), page imports are its imports; Expression Language (`${...}`) and tags are not calls, so find them with `code_grep`. A notebook is read as its cells (`# %%` opens one); edit its code lines with `file_edit_lines`.

## Java

- `.java` is indexed like C#: a class, interface, enum, record and annotation type (`@interface`, an interface with the modifier `annotation`) are types; the container is the *package* from the `package` line. Methods, constructors (named after the class), fields (one per declarator), enum constants and annotation elements are members. `module-info.java` is one type of kind namespace; the outline of `package-info.java` names the package, its annotations and its Javadoc.
- Members marked `generated` (`// generated` in the outline) come from Lombok (`@Getter`, `@Setter`, `@Data`, `@Value`, `@Builder`, the constructor annotations, `@With`, `@Slf4j` and the other loggers), a record header (accessors, the canonical constructor) or an enum (`values`, `valueOf`). `code_method` returns the field or annotation that produces them. Lombok rules apply only when the file imports the annotation from `lombok`.
- What the index cannot see: code that annotation processors write (MapStruct, Dagger, QueryDSL, protobuf) until a build has written it under `target/generated-sources` or `build/generated` (then classified *generated*, ranked last), naming flags in `lombok.config`, `@Delegate`, Spring AOP advice, proxies, reflection and `getBean` lookups. A build or a test run is the proof.
- Package-private members (most JUnit 5 tests, many Spring handlers) show only with `includePrivateMembers: true`; the outline header says how many are hidden.
- `code_callers` knows a receiver's declared type from fields, parameters, typed locals, `this`, `super` and static imports. A `var` initialised from a method call is unknown, so such calls are marked `?`.
- Spring wiring is not a call. In a flow, declare it: `~di` for injection through an interface with several implementations, `~event` for `publishEvent` to an `@EventListener` or a message listener, `~job` for `@Scheduled`, `~http` for a Feign or `RestClient` call into another service.
- Annotations are the attributes: `code_search(..., memberType='Attribute')` finds `GetMapping`, `KafkaListener`, `Transactional`, `Entity`. The first sentence of the Javadoc is the summary.
- A JSON field is `userName` in Java and TypeScript, `UserName` in C#, `user_name` in Python and often in SQL columns.
- Classifications: tests (`src/test`, `src/it`, `*Test`, `*IT`, `@Test`), tools, entry-point (`@SpringBootApplication`, a `main` method), dependency-injection (`@Configuration`, `@Bean`), controller, entity, configuration (`@ConfigurationProperties`, `module-info.java`), interfaces, generated.
- Kotlin, Groovy and Scala files are readable and searchable with `code_read` and `code_grep`, not indexed. `.gradle`, `.m2` and `.kotlin` are blocked folders; `target` and `build` are blocked only where a `pom.xml` or Gradle build file beside them marks them as build output.
## Overview

- Without `depth`, `code_skeleton` opens folders level by level until a size budget is used, so it fits any workspace. A folder left closed is marked ▸ with a summary in brackets: folders, files, size, large files (⚠️), main extensions, project file. Counts cover only what the tools may open.
- Open a ▸ folder with `code_skeleton(ws, path=...)`; the notes under the tree name the largest closed folders. Vendored code (wwwroot/lib, dist, vendor) and folders with very many entries stay closed in the overview, and a folder with more entries than fit at once is paged with `page`.
- 'not scanned' and '≥' mean the scan hit its limit on a very large workspace: open a subfolder to see it in full.
- Migrating between two workspaces: `code_skeleton` each of them (`code_skeleton('*')` lists the names), compare the layouts, then copy folder by folder. The overview of the target also shows which packages and target framework the copied code will compile against.
- Java projects (every `pom.xml`, `settings.gradle*` or `build.gradle*`) are listed with their modules, Java release, build tool and wrapper version, framework, and each dependency's version tagged with where it came from. Nothing is built and no network call is made: `(unresolved: ...)` means `pkg_*` needs `version`, or one `java_deps` run.

## Impact before changing a contract

| Change | First |
|---|---|
| Method or function signature or behavior, rename, delete | `code_callers` (`countOnly: true` first when you only size the change; `includeTests: true` when tests matter) |
| Interface or base class | `code_types` (`memberName` shows implementations and overrides) |
| Move or delete a file | `code_search` for its type names and namespace or module |

`code_search`, `code_callers` and `code_types` read a syntax index and match by simple name, without symbol resolution, so they can miss a usage (reflection, generated code, dynamic Python). In callers, `?` marks an unknown receiver type and `includeUnrelated: true` lists same-named methods of other types. Zero results is not proof of zero usages; a clean build (`cmd_project`, commands guide) or a passing test run is. `code_outline`, `code_method` and `code_read` parse the file on disk, so they are never stale.

## Errors

| Message | Action |
|---|---|
| Unknown workspace | `code_skeleton('*')` for the exact name |
| File refused | see Reading; do not retry with another tool |
| 'not a source file the code tools can analyze' | `code_read` the file instead |
| 'parser did not load' | the tree-sitter parser (Python, TypeScript and JavaScript) could not start on this computer; `code_read` still works, and C# is not affected |
