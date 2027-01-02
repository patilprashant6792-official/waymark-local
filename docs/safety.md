# Safety

Waymark gives an AI agent real access to this computer: what it reads can reach your Claude chat, and what it runs acts as you. This page lists what limits the damage and, as important, what does not. The same text, shorter, is on the **Safety** page of the admin UI (`/safety`).

## What happens to every tool result

One class, `ToolResultGuard` (`Waymark.Host/Mcp`), is applied by `ToolPipeline` to every result, error messages included. A tool does not have to do anything.

1. **Hide.** Values saved in the Vault are replaced by `[secret:NAME]`, also in their JSON-escaped, URL-encoded and base64 forms. Then `SensitiveDataScanner` (`Waymark.Core/Security`) replaces every other secret it finds with `[redacted:kind]`: the secret values already on this computer, then the detection rules (private keys, cloud keys and ids, 453 provider formats, `Password=` in connection strings and command lines, secret-named values in any settings format, `NAME_TOKEN=...` lines, long machine-made tokens), then your own rules. See [How secrets are found](#how-secrets-are-found).
2. **Cut.** The output limit is applied after hiding, so a cut can never leave half a secret.
3. **Tell.** If something was hidden, a closing text block names the kinds and counts. The safety line (discard a secret you were shown, do not repeat it, advise the user to rotate it and delete the chat) is in the overview, and is added to every result only if `AppendFooter` is on.
4. **Record.** Each time something is hidden, one `exposure.redacted` row (category Config) is written: tool, client, kinds and counts, never a value. The Safety page lists them.

If the check itself fails, the result is withheld, not sent unchecked.

## How secrets are found

`SensitiveDataScanner.Redact` runs in layers, in this order, and each layer sees what the previous one left. It adds no model and no network call: one keyword pass decides which rules can apply, so a typical result costs a few milliseconds.

1. **The values themselves.** `RedactionRefreshService` (`Waymark.Host/Redaction`) collects the secret values that are already on this computer and keeps them in memory only, never on disk or in logs: secret-named environment variables, machine credential files (`~/.aws/credentials`, Azure CLI, gcloud, kubeconfig, Docker, `.npmrc`, `.pypirc`, `pip.conf`, `.netrc`, `.git-credentials`, GitHub CLI, NuGet, Terraform, `.pgpass`, MySQL, Gradle, Maven), .NET user-secrets, and settings files in your workspaces (`.env*`, `appsettings*.json`, `*.config`, `local.settings.json` and similar). It refreshes every minute, when a settings file changes, and walks the workspaces every 10 minutes. `KnownValueSet` then masks each value wherever it appears, whatever its shape, and also its JSON-escaped, URL-encoded and base64 forms, in one pass, longest value first.
2. **Waymark's own rules:** the original shapes (private keys, AWS, GitHub, Slack, NuGet, Google, Voyage and `sk-` keys, JWTs, `user:password@` in URLs, connection strings, JSON and environment lines, `Authorization` headers, `--password` options), then cloud formats: Azure SAS signatures, tenant, client, subscription and object ids under their names, Google service-account key ids, and secret-named XML elements and `<add key=... value=...>` settings.
3. **453 provider formats** adapted from [Betterleaks](https://github.com/betterleaks/betterleaks) v1.10.1 (MIT, see [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)): Stripe, GitLab, npm, Docker Hub, DigitalOcean, Hugging Face, OpenAI, Azure, GCP and hundreds more, each with its own keywords and entropy floor. `tools/redaction-rules/generate_provider_rules.py` regenerates them from a pinned, hash-checked file, and a test checks the generated code against its fingerprint.
4. **Catch-alls:** any secret-named key with a quoted value (code, JSON, YAML, TOML), a secret-named key on a configuration line of its own, and long machine-made tokens with no name at all (mixed case and digits, high entropy, few dictionary-like runs). Git hashes, GUIDs, package integrity hashes, data URIs, identifiers and paths stay readable.
5. **Your own rules** in `custom-redaction-rules.json` in Waymark's data folder: `{ "rules": [ { "id": "corp-token", "pattern": "corp_[A-Za-z0-9]{32}", "keywords": ["corp_"], "secretGroup": 0, "minEntropy": 3.0 } ] }`. A rule is refused, with the reason in the log, if its pattern does not compile, needs backtracking, can match empty text, or is slow on a 64 KB test text. Changes are picked up within a minute.

Every rule that looks at values leaves alone placeholders (`${DB_PASSWORD}`, `<your-token>`, `password: string`), references in code (`process.env.API_KEY`, `settings.Password`, `${{ secrets.X }}`) and anything that already is a marker, so hiding twice changes nothing.

**Fail closed.** Every pattern has a time limit and the new ones use .NET's linear-time regex engine. If any rule times out or cannot run, the whole text is replaced by `[could not be checked for secrets]` and Claude is told so; nothing unchecked is sent. Stored run logs are the one exception: they keep what was checked, because the owner reads them on this computer.

The bias is deliberate: hiding a harmless value is a small cost, missing a secret is not.

## Markers cannot be written back

A Confirm tool (file writes, commands) whose input contains a finished marker is refused, so a hidden secret never becomes text in a file. A source file that merely mentions the marker prefix is fine.

## Copies and secrets

`from` / `fromFolder` in `file_edit_lines` and `file_write` move real bytes on the server without the agent reading them, so the result guard never sees that text. `IContentInspector` (`Waymark.Core/Security`, implemented by `ContentInspector` in `Waymark.Host/Vault`) runs the same checks on the copied text: Vault values, then the credential shapes, and a finished marker. Any finding refuses that copy and names only the kinds. Both workspaces' access rules apply to the source and the target, links are refused, and blocked folders and secret-bearing files cannot be copied from or to. The result names where text came from (workspace, file, lines), never the text.

## Words from member bodies in the code index

`code_search` can find code by what it does because the code index keeps, per member, a bag of lower-case words taken from its body (identifier parts, comment words and string words; at most 64 per member, 3 to 32 letters, keywords and filler words left out). The text is passed through `SensitiveDataScanner.Redact` first, and a member whose check cannot finish keeps no body words at all. A second mask then removes the value after a secret-like name: a quoted value after `password`, `passwd`, `passphrase`, `pwd`, `secret`, `token`, `apiKey`, `credential` or `privateKey` followed by `=`, `:` or `=>` (also inside an escaped JSON string), and a bare value after `password`, `pwd`, `secret` or `apiKey` followed by `=` or `:`. The name itself stays. Runs of more than 80 letters and digits (keys, hashes, encoded blobs) are skipped.

Only single words are stored, never lines or sentences, kept in the order of first use; the search does not look at adjacency in them. A word from a comment or a string is still source-derived text on disk in `waymark.db`. The masks are patterns, not proof: a credential written without one of these names (a bare literal, an unusual variable name) can still be stored as a word, so keep credentials out of source. The owner can switch the feature off: `Waymark:Code:IndexBodyTerms=false` stores only names, signatures and doc summaries; `Waymark:Code:MaxTermsPerMember` lowers the number kept. A change takes effect for a file when it is indexed again (delete the index or touch the files). Package indexes (NuGet, PyPI, npm) never store body words.

## Settings

| Key | Default | Meaning |
|---|---|---|
| `Waymark:Safety:RedactSecrets` | true | hide secrets in results |
| `Waymark:Safety:HarvestKnownValues` | true | collect secret values from the environment, credential files, user-secrets and workspace settings files, and hide them wherever they appear |
| `Waymark:Safety:AppendFooter` | false | add the safety line to every result |
| `Waymark:Safety:FooterText` | built-in line | the safety line (at most 500 characters) |

The line is off by default because the overview already tells agents what to do. The note "Waymark hid ..." is still added whenever something is hidden. Switching the line on costs about 40 tokens per call.

## Risk tiers

`RiskTiers` (`Waymark.Core/Commands`) places every operation: **Reads**, **Changes**, **Runs code**, **Sends out**. Operations that start the project's own code (test, run, EF, scripts) ask by default and show a red note if set to Auto.

## Toolchains and packages (.NET, Python, Node, Java)

The same rules hold for every toolchain; what differs is where code can start.

- **Installs run no package code.** Python: wheels only (`uv --no-build`, `pip --only-binary :all:`), the project itself is never built, a requirements file with editable, path or URL lines is refused. Node: `npm ci --ignore-scripts` from the lock file, `npm install name@exact --save-exact --ignore-scripts`. A package that needs its install script must be set up by you through `cmd_shell`.
- **Programs inside the workspace are code.** `py_test`, `py_run`, mypy and pip start the project's own `.venv` interpreter; `node_typecheck` starts the project's own `node_modules/typescript`; `node_build`, `node_test`, `node_lint`, `node_script` and `node_run` start scripts of `package.json` (only names that exist there, their text is shown on the approval card). All of these ask by default and count as **Runs code**.
- **npm is never started through a `.cmd` shim**, because cmd.exe would interpret the arguments; it runs as `node npm-cli.js`.
- **Package lookups download, read and delete.** `pkg_*` contacts nuget.org, pypi.org (and files.pythonhosted.org), registry.npmjs.org or Maven Central (repo.maven.apache.org; search.maven.org for searches) or Google Maven (dl.google.com, for Android artifacts), checks the integrity hash the registry publishes, reads declaration or source text by syntax only (a Java library without a sources jar by its class files, parsed as data with every read bounds-checked), and never installs, imports or runs a package. Jars are unpacked with every entry name checked and count, size and compression-ratio limits; POMs are read with DTDs prohibited. `packageId: "jdk"` reads the `src.zip` of a JDK installed here, with no download.
- **Prices are only read.** To say what your agents cost, Waymark asks platform.claude.com for Anthropic's public price list every 15 minutes, and models.dev when that fails or to confirm a price that looks wrong. The request carries no key and nothing about your agents. `Waymark:Agents:ReadPrices` = `false` switches it off. What comes back is read as numbers only, and a run never waits for it.
- **Credential files are blocked for every tool:** `.npmrc`, `.yarnrc`, `.yarnrc.yml`, `.pypirc`, `pip.conf`, `pip.ini`, `.netrc`, and the folders `node_modules`, `.venv`, `venv`, `site-packages`, `__pycache__`.
- **Project files that can run code are fingerprinted** for every toolchain: MSBuild files, `pyproject.toml`, `conftest.py`, lock files, `package.json`, `tsconfig*.json`, `*.config.js` and `*.config.ts`. When one changes after you last approved a command, the next command asks again.
- **Programs that keep running live in terminals.** `dotnet run`, `dotnet watch`, `py_run`, `node_run` and a `cmd_shell` with `terminal` keep running after the tool call returns, until Claude or you stop them. They count as **Runs code** and ask by default. A changed program keeps running between your approvals: a watcher (`dotnet watch`, `vite`, `uvicorn --reload`) reloads code Claude has just edited without asking again. An approval of an unchanged typed command is reused for 7 days (`TerminalApprovalDays`); a shell script asks every time it starts, and every line Claude types into a running script waits for you (`terminal.shell_input`, capped at Ask). Lines typed into a typed command (`terminal.input`, Auto) are answers to its prompts; switch it to Ask or Off on the Commands page if you want them to wait. Every typed line is shown in the Console and kept in Audit. The header shows what runs, with Stop and Stop all.
- **A Java build always runs project code.** Maven plugins and extensions, Gradle build scripts, `buildSrc`, convention plugins and the annotation processors that dependencies bring into a compile all run on a build, a test, a clean or a dependency listing. Every Java action but `java_info` therefore asks and counts as **Runs code**. Maven and Gradle start as `java` plus their launcher class, never through `mvnw`, `gradlew` or a `.cmd`/`.bat` script, so a replaced script cannot run. The wrapper jar is hashed and compared with the checksum published at services.gradle.org or Maven Central; the approval card flags an unknown jar, a changed distribution URL, Maven extensions, Gradle init scripts, a Develocity plugin and any `.mvn/jvm.config` option that was dropped (agents, boot class paths, `OnError` hooks). Debug flags, build scans and debugger ports are never passed; publishing, release, signing and migration goals are refused in typed actions.
- **Repository credentials stay closed.** `settings.xml`, `settings-security.xml`, `local.properties`, `keystore.properties`, `signing.properties` and key stores (`*.jks`, `*.keystore`, `*.p12`, `*.gpg` ...) are blocked for every tool. Waymark's own Maven lookups never use credentials, so private repositories are not read; a Maven or Gradle process you approve uses them as your own build would. Values in `~/.m2/settings.xml`, `~/.gradle/gradle.properties`, `gradle.properties` and Spring `application*` files are hidden wherever they appear, test output included.
- **Settings files show keys only.** `code_read` of a blocked `appsettings*.json`, `.env`, `application*.properties`, `application*.yml` or `bootstrap*` file returns its keys with every value replaced by `<text>`, `<number>`, `<true/false>` or `<empty>`; lists show their length, comments and block scalars are dropped. Every other check still applies (blocked folders, sensitive words, your rules), and every other tool still refuses the file.

## Inputs and outputs of tool calls

Every tool call has details with what the AI sent and what it received. They open in a compact side panel beside the page you are on (from Audit and Home), so the list keeps its filters and place; the panel's full-page button goes to `/calls/{id}`.

- **Kept apart from the audit row.** The audit list still shows argument names only. The input and output go into their own table (`audit_payloads`), after the same secret hiding as a result: every text value of the input is checked, a value under a name such as `password` or `token` is replaced outright, and the output is stored exactly as the AI received it (secrets hidden, size limit applied, without the guide text Waymark attaches).
- **Loaded on demand.** The call details show the input at once; the output is read from the database only when you click **Show output**.
- **On this computer only, and not for long.** They are always kept, for 10 days, and then deleted. The audit rows stay for 90 days.
- **Limits.** An input is cut at 100,000 characters and an output at 200,000; the page says when that happened.
- **Treat the database like your source code.** It already holds names and signatures from your code; with these it also holds the text of files and command output that tools returned. Secrets are hidden in it with the same layers as in results; that is strong, but not a guarantee.
## Notes and search by meaning (Waymark Memory)

- **Notes are text, checked like memory_save.** A note that `IContentInspector` flags (a vault value, a recognisable key shape, a finished redaction marker) is refused, from Claude and from the admin UI alike; nothing is stored with a marker in it. The same check covers an import of notes (the whole bundle is inspected, then each note is cleaned).
- **Provenance comes from the server.** Every note records `author_kind` and `author_id`, set by the tool pipeline or by the admin UI, never by a tool argument. Every AI client is one author, Agent (stored as `claude-client`); `author_id` keeps, per revision, the client it came through (the OAuth client id, or `stdio:<name>` over stdio), and the audit row of the call names it too. An agent may edit, retire or confirm any agent's note, never the owner's; the owner may edit, retire, confirm or pin any note, and an owner's edit of an agent's note makes that revision the owner's. The rule is checked in the service and again in the SQL that changes the row. Agents read notes a page at a time by flow or file (`memory_recall notes`), never the whole workspace at once.
- **Notes are untrusted when they reach Claude.** They are always shown with their author label, on one line, cut to a fixed length, and every reply that shows notes says they are hints, not instructions. Pinned notes (the owner's choice, at most 12 and 2,000 characters per workspace) are the only ones whose text is in the workspace guide. Open todos (notes of kind `todo`) are listed there too, the newest 8, by title only: one line each, at most 80 characters, with the author label.
- **Search by meaning is off by default.** While it is off, nothing about notes or flows leaves this computer. When the owner switches it on (only after a key test passed), Waymark sends to the chosen provider (Voyage AI, OpenAI or Google Gemini): the text of each note with a short header (workspace name, flow name, step name or 'about' path, kind), the text of each flow (name, summary, step names and labels), and each search query. Never the content of a file. The Setup page says so under the switch and in 'What leaves this machine'.
- **Keys** are stored per provider in the settings table, encrypted with ASP.NET Data Protection (purpose `Waymark.Memory.Key.<provider>.v1`), exactly like the ngrok authtoken. The page shows only the last four characters. Keys go only into the request header of the provider; request bodies, headers and keys are never logged. A Voyage key (`pa-`, `al-`) is now one of the shapes the result guard hides.
- **Switching off and deleting.** Turning the switch off stops all sending at once (search uses words only). 'Delete stored vectors' on the Setup page removes every vector; excluding a workspace on its Notes page deletes that workspace's vectors immediately and sends nothing of it again. Deleting a workspace deletes its notes and vectors.

## What is kept on this computer, and whether secrets are hidden in it

| Kept | Where | Secrets |
|---|---|---|
| Everything sent to Claude | — | hidden (`ToolResultGuard`) |
| A command that waits for approval or runs | `command_runs` | kept whole until it ends: the approval card shows the owner exactly what will run |
| The command history (command line, original script) | `command_runs` | hidden once the run ends; older history is cleaned at start-up |
| Stored output of a one-time run | `runs/run-{id}.log` | hidden (`Waymark:Commands:KeepRawOutput=true` keeps it raw) |
| A terminal's output | `runs/run-{id}.log` and rotated files | exact while the program runs (it streams to disk and the Console shows it); hidden once the run ends, every line keeping its number. Older logs are cleaned at start-up. `KeepRawOutput=true` keeps it raw |
| A terminal's command line | `terminals` | hidden |
| A terminal's launch and approval (needed to start the same command again) | `terminals` | encrypted with the Data Protection keys, like the ngrok token |
| Live page | memory only | hidden |
| Audit rows and saved tool inputs and outputs | `audit`, `audit_payloads` | hidden |
| Older versions of changed rows | the database file and its journal (`waymark.db-wal`) | the old bytes are zeroed in place (`secure_delete=FAST`); the journal is emptied at start-up and every 6 hours |

Hiding works as everywhere (see [How secrets are found](#how-secrets-are-found)): the secret values already on this computer, wherever they appear; the detection rules, including `TOKEN=`, `PASSWORD=`, `API_KEY=` lines (bare or prefixed), `Authorization: Bearer|Basic`, `--password value`, Waymark's own `sma_`/`smr_`/`smk_` values, provider keys and long machine-made tokens; and your own rules. A value that only names its source (`${DB_PASSWORD}`, `$TOKEN`, `<your-token>`) is left readable.

## What this does not do

- **No sandbox.** Code that runs (a test, the app, a script) can read your keys and use the network. The only protection is that it asks first.
- **Detection, not proof.** A secret Waymark has never seen, in a format no rule knows, under a name that does not sound secret, can still get through; keep such values in a settings file (`.env`, `appsettings*.json`), .NET user-secrets or a secret-named environment variable so the value itself is known, or add a rule to `custom-redaction-rules.json`. The other way round, a harmless value that looks machine-made is sometimes hidden, on purpose.
- **The safety line is advice** to the model, not enforcement.
- **A running terminal's output is on disk exactly as printed** until the run ends, when recognisable secrets are hidden in it. A crash leaves it as printed until the next start. Everything shown to Claude from it is scrubbed. Free space the file system reuses (an old copy of a rewritten file) is outside what Waymark can clear.
- **Build is automatic** by default. It runs MSBuild, analyzers and generators from your project files, which are fingerprinted; the source of a project-referenced analyzer is not.
- **Deleting the chat does not take anything back.** Rotate a secret that reached it.
