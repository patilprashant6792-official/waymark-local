# Waymark file tools

These tools change files in a workspace. The owner switches them on in Waymark (a tool that is not listed is off: ask the owner), and every change is written to the audit trail. Unless the user already told you to proceed, state the planned change and get a yes first. There are no backups: undo is git (`cmd_git`).

## Which call

| Situation | Call |
|---|---|
| Part of an existing file | `file_edit_lines` |
| The same text or C# identifier in many places, across files | `file_replace` (preview, then apply) |
| New files, or a rewrite of more than 80% of a file | `file_write` (one call, many entries) |
| Move or duplicate lines or whole files (also between workspaces) | `from` in `file_edit_lines` / `file_write` (section "Copy, don't retype") |
| A whole folder tree into a new layout | `fromFolder` in `file_write` |
| Move or rename files | `file_move` |
| Move or rename a folder | `folder_move` (one per call, on purpose) |
| Delete | `file_delete`, `folder_delete` |
| Empty folders | `folder_create` (rarely needed: `file_write` creates parent folders) |

## file_write

`filesJson` is a JSON array of `{"relativeFilePath":"Services/OrderService.cs","content":"...","mode":"create"}`.

- Always set `mode`. Left out, it is upsert, which silently overwrites. `create` fails if the file exists (a free existence check); `overwrite` fails if it is missing.
- An existing file keeps its encoding and line endings; new files are UTF-8 (a new file made with `from` keeps its source's).
- The result gives line count, size and modified time per file.
- An entry may carry `from` instead of `content` to copy a file or lines of it (section "Copy, don't retype"). With `fromFolder` one entry copies a whole tree.

## file_edit_lines

`patchesJson` is a JSON array of `{"action":"patch","startLine":45,"endLine":89,"content":"..."}`.

| action | Effect |
|---|---|
| patch | replace startLine..endLine (inclusive, 1-based) with content |
| insert | insert content after startLine; 0 prepends |
| delete | remove startLine..endLine |
| append | add content at the end; line numbers ignored |

A patch, insert or append may carry `from` instead of `content` to copy lines (same file, another file, another workspace), with `remove: true` to cut them.

Each rule prevents a known failure:

1. Send all edits to one file in ONE call. They apply bottom-up on the original line numbers; a second call would use stale numbers and land in the wrong place.
2. Take the numbers from your latest read of that file (`code_method`, `code_read`).
3. Ranges must not overlap; the call is rejected otherwise.
4. Send complete syntactic units with the file's indentation (a whole method or using block). Half a brace is the commonest build break. Code that already exists somewhere is copied with `from`, not retyped.
5. Read the changed range again afterwards to confirm the placement.
6. Several files: one call per file, and finish all of them before building.

### Jupyter notebooks (.ipynb)

Every tool shows a notebook as its cells, in the lines of the file: a `# %% [code] cell 3` line opens each cell, code lines hold the code, markdown lines start with `# `, and outputs and JSON are not shown (blank lines).

- `file_edit_lines` works on those lines: patch, insert and delete must stay inside one cell (insert after its `# %%` line to add at its top). Only the cell's source changes; outputs, metadata and the JSON keep their bytes, and the result is checked to be a notebook. Outputs of an edited cell are not rerun.
- `append`, new cells and cuts (`from` with `remove`) out of a notebook into another file are refused; copying lines out of a notebook works.
- `file_write` on a notebook must be the whole notebook JSON; `file_replace` leaves notebooks out.
- A notebook not stored one source line per line (written by a tool other than Jupyter, VS Code or Colab) is shown as JSON and cannot be edited by line.
## file_replace

Find and replace across the files of one workspace, in two calls. The server changes only the matched characters: encoding, byte order mark and every line ending stay as they were, so it is safe on files with mixed line endings. It also works on lines that hold a secret (you would see `[redacted:...]` there and could not retype the line).

1. **Preview**: `find`, `with`, and `pathGlob` (`**/*.cs`, `src/Orders/**`, `**` for all) or `pathsJson` (exact files, e.g. those `code_grep` found). Nothing is written. The result lists every match with its line (`⟦match⟧`), the count, and a `planId`.
2. **Check the preview.** Drop false matches with `excludeJson`: `"path"` drops a file, `"path#L12"` every match on that line. Show the user the plan when more than 5 files change.
3. **Apply**: the same arguments plus `planId` and `confirmCount` (the count after exclusions). Every file changes, or none.

| Option | Meaning |
|---|---|
| `mode: "literal"` (default) | Plain text on one line. `caseSensitive` defaults to true; `wholeWord` (default false) keeps `Order` from matching `OrderId`. |
| `mode: "csharp"` | `find` and `with` are identifiers; every identifier token with that name in `.cs` files is renamed (declarations, uses, `nameof`, doc `cref`, `#if` symbols), never strings or comments. Syntax only: a same-named member of another type changes too, so read the preview. Run a literal pass afterwards for `.razor`, `.json` and docs. |
| `mode: "java"` | The same for `.java` files: every identifier and type name `find` (declarations, uses, imports, annotations, method references) is renamed, never strings, text blocks, comments or Javadoc. A file renamed with its class (`Order.java` to `Invoice.java`) is a `file_move` you do yourself; run a literal pass afterwards for `.jsp`, `.xml`, `.properties` and docs. |

Rules that prevent known failures:

1. A plan lasts 10 minutes and is used once. A wrong `confirmCount` or different arguments are refused and the plan stays usable: correct the call and send it again. A planned file that changed or was deleted after the preview is refused too, nothing is written, and that plan is used up: preview again.
2. A preview without a `planId` cannot be applied: the scan was partial (too slow, too many files, over 200 changed files or 5,000 matches), a named path was refused, or nothing matched. Narrow the scope.
3. Ask the user to save files open in an editor first: an unsaved buffer saved later would overwrite the change.
4. `find` and `with` are one line each. A `with` that carries a `[redacted:...]` marker is refused.
5. Build or test afterwards. For a rename, `code_search` the old name (`matchIn='Names'`) to confirm nothing is left, then build: a clean build is the proof.
6. Undo is git: the result lists the paths for `cmd_git` restore.

## Copy, don't retype

When code only moves or is duplicated, the server copies it. You write no code, so it costs no output and cannot be mistyped. Use it for any block of more than about 10 lines that stays mostly the same: moving a method to another class, extracting a class, duplicating a file, migrating legacy code into a new layout.

`file_edit_lines`: a patch, insert or append carries `from` instead of `content`. `file_write`: an entry carries `from` instead of `content`.

```json
{"action":"insert","startLine":12,"from":{"workspace":"Legacy","file":"Billing/InvoiceService.cs","startLine":40,"endLine":180,"expectFirstLine":"public async Task<Invoice> CreateAsync(","expectLastLine":"}","csharp":{"namespaces":{"Legacy.Billing":"App.Orders"},"identifiers":{"Invoice":"Order"}},"indent":-4}}
```

| `from` field | Meaning |
|---|---|
| `file` | Source file. Default in `file_edit_lines`: the file being edited (duplicate or move inside it). Required in `file_write`. |
| `workspace` | Source workspace, any enabled one. Default: the workspace of the call. |
| `startLine`, `endLine` | Lines to copy (from `code_outline` / `code_method`; you need not read them). Leave both out for the whole file. |
| `expectFirstLine`, `expectLastLine` | Text of those lines, compared trimmed. If they differ, the file changed: nothing is copied. Always give both for ranges over 10 lines. |
| `remove` | `true` cuts: the lines also leave their file. Both `expect...` fields are required. Changes both files or neither. `file_edit_lines` only; for a whole file use `file_move`. |
| `replace` | `[{"find":"a","with":"b","count":3}]`, literal and in order. The number of matches must equal `count`, otherwise nothing is copied. Use it for non-C# text. |
| `csharp` | `namespaces` renames a namespace and everything below it, in `namespace`, `using`, `using static`, aliases and qualified names. `identifiers` renames every identifier token with that name. Strings and comments are never touched. It works on syntax, not meaning: a same-named member of another type changes too, so check the counts in the result. |
| `indent` | Shifts every line: `-4` removes up to 4 leading spaces or tabs (block namespace to file-scoped), `4` adds 4 spaces. |

Order of transforms: `replace`, `csharp`, `indent`. Line numbers in `from` are those of the source as it is now; in a `file_edit_lines` call they are not shifted by the other patches of the call.

Rules that prevent known failures:

1. The server copies text from disk to disk without showing it to you, so a copy of lines that hold a secret is allowed: copy them rather than retyping what you saw as `[redacted:...]`.
2. A new file made with `from` keeps the encoding and line endings of its source. Use `mode: create` so nothing is overwritten.
3. Binary files, files over the copy limit and files the access rules block are refused. Cutting from a file in another workspace needs that workspace to be enabled.
4. `dryRun: true` runs every check and transform and shows the line, match and rename counts without writing. Use it first when a rename or replace is involved.
5. Copy first, then edit what differs with small patches. Build afterwards: a clean build is the proof.

### Many files: `fromFolder`

An entry of `file_write` with only `fromFolder` copies a folder tree: `{"fromFolder":{"workspace":"Legacy","folder":"src/Billing","toFolder":"src/Orders","glob":"**/*.cs","pathRename":[{"find":"Invoice","with":"Order"}],"csharp":{...},"confirmCount":37}}`.

1. Run it with `dryRun: true`: it lists every file with its target and gives the count. Show the user the plan for anything over 5 files.
2. Run it again without `dryRun` and pass the count as `confirmCount`. If the tree changed in between, the call is refused.
3. At most 500 files per call. A file that fails (binary, blocked, target exists) fails alone and the others are copied; keep the result as the migration record, since git cannot follow a copy between repositories.
4. Blocked folders, links and files the access rules refuse are left out.

### Migrating a codebase

1. Orient in both workspaces (`code_skeleton`), decide the target layout, and tell the user the plan.
2. Per folder: `fromFolder` with `dryRun: true`, check the file list and the rename counts, then the real call with `confirmCount`. Use `pathRename` for the new folder layout and `csharp.namespaces` for the new namespaces.
3. Fix what differs with small `file_edit_lines` patches (or copy a few methods with `from` and `remove: true` to reshape a class).
4. Build the target (`cmd_project`) after each folder and fix the errors before the next one. A clean build is the proof, not the copy report.
5. Keep the copy reports: git cannot follow a copy between repositories.

Limits (owner settings under `Waymark:Files:`): files up to 2 MB are written (`MaxWriteBytes`), sources up to 10 MB are read (`MaxCopySourceBytes`), 200 patches and 50 files per call, 500 files per folder copy (`MaxCopyFilesPerCall`), 50 replace rules per copy (`MaxTransformsPerCopy`). `file_replace` limits are under `Waymark:Files:Replace:` (`MaxFiles` 200, `MaxMatches` 5000, `PlanMinutes` 10, `ScanBudgetSeconds` 20).

## Structure changes

| Tool | Input | Behavior |
|---|---|---|
| `file_move` | `movesJson`: `[{"from":"a/Old.cs","to":"b/New.cs"}]` | Same folder renames, another folder moves. All entries are checked first; one bad entry aborts the batch. Never overwrites. |
| `folder_move` | `from`, `to` | Moves the contents; the code index follows. |
| `file_delete` | `pathsJson` | Per-file results; partial success is possible, so report each failure. |
| `folder_delete` | `pathsJson` | Recursive, deepest first; missing folders are skipped; a folder that contains a link is refused. |
| `folder_create` | `pathsJson` | Idempotent. |

Always blocked: .git and .ssh. Blocked by default: files that hold secrets, keys, index credentials (.npmrc, .pypirc, pip.conf) or databases, paths with a sensitive word (secret, password, credential, token, private, apikey), and bin, obj, .vs, node_modules, .venv, venv, __pycache__, site-packages, backups, logs, packages and similar build, dependency and log folders. Only the owner can unblock one of these, one file or folder at a time (Workspaces, Access rules, Unblock); when one holds code you need, tell the user which path and why, and do not look for a way around.

Before a move or delete, check the impact (`code_callers`, `code_types`, `code_search`, and `code_grep` for text in non-C# files; code guide).

## After a move, rename or delete

Moves leave C# namespaces and usings alone, and renaming a file does not rename its type. In Python a moved file changes its module name, so every `import` of it breaks.

In Java the folder is the package. Moving a package is `fromFolder` (or `folder_move`) with `pathRename` on `com/old`, plus `file_replace` on the `package com.old` and `import com.old.` lines, previewed with `dryRun` first. Renaming a public class also needs its file renamed (`file_move`), then a replace plan for its references in `.java`, Spring XML, `.properties`, `.yml` and `META-INF/services`.

Copies made with `from` / `fromFolder` can rename namespaces and types as they are copied (`csharp`, C# files only; use `replace` for Python and other text), so prefer a copy to a move plus manual fixes when the namespace changes. `file_move` itself never changes file content.

1. `code_search` the old namespace or type name (`matchIn='Names'`, so only declarations match), and `code_grep` it for references outside C# (.csproj, .razor, json, docs).
2. Fix the references: for a name used in many files, `file_replace` (`mode: "csharp"` for C#, `mode: "java"` for Java, literal with `wholeWord` for other text) in one previewed step; otherwise `file_edit_lines` (one call per file), including the type and its references for a rename.
3. Build with `cmd_project`: CS0246 and CS0234 errors show what is left. For Python, run the tests (`py_test`) and the type check (`py_typecheck`): an `ImportError` shows a moved module.

After a delete, build at once: a clean build is the only proof that nothing depended on it.

## Redaction markers

Waymark hides secrets in results with `[redacted:...]` markers. Never write a marker into a file or command; the call is refused. Refer to a vault secret by name, or ask the user for the real value.

## Flows (feature maps)

`file_edit_lines`, `file_write`, `file_replace`, `file_move` and `file_delete` add a `🧭` line to their result when the change touched a step of a saved flow and something no longer matches: a link no longer holds, a step is gone from its file, or the file that held steps was moved or deleted. Update the flow in the same task (`memory_recall`, then `memory_save` with `expectedVersion`; see the code guide). Most edits touch no step and give no such line. Folder moves and folder deletes give none; check `memory_recall(ws, 'list', query=<a method name>)` after one. The owner can switch the hint off (`Waymark:FeatureMaps:EditHints`).
