# Waymark command tools

Typed tools run programs in a workspace without a shell, and the owner watches every run live in the Waymark Console. A tool that is not listed is switched off: ask the owner. Option names and values are in each tool's own description; this guide covers how runs behave and how to work with them.

## Which tool

| Need | Tool |
|---|---|
| build, test, format, packages, EF Core, run a .NET project; install, test, lint, type-check, run a Python project (actions starting with `py_`); install, type-check, build, test, run a Node project (actions starting with `node_`); build, test, lint, format, run a Maven or Gradle project (actions starting with `java_`) | `cmd_project` |
| git | `cmd_git` |
| ports, stop a program, build servers and Java daemons, delete build output | `cmd_proc` |
| a question about the computer itself (monitors, hardware, OS settings, installed apps, processes, network, disks) | `cmd_shell` with no workspace, a short read-only script |
| anything else none of those can do | `cmd_shell` (last resort) |
| follow or inspect a run | `cmd_wait`, `cmd_output`, `cmd_list`, `cmd_stop` |
| follow, answer, restart or stop a program that keeps running (an app, a dev server, a watcher) | `cmd_terminal` (see Terminals) |

Prefer a typed tool: it is checked and can run without waiting for the owner. Give `purpose` as one sentence: the owner reads it before approving, sees it on the live log, and it is kept in the audit log.

## How a run behaves

- Each operation has a gate the owner chose: Off (refused), Ask (waits for approval) or Auto (runs at once). The result says which. You cannot approve, deny or change a gate.
- A tool call lasts at most 60 seconds, so every run is detached and returns a run id. `waitSeconds` is at most about 45; when the run is still going, call `cmd_wait(runId)` again until it ends.
- Waiting for approval means nothing has run. Tell the user to approve it in the Waymark admin UI (the approvals bell in the header, on every page), then `cmd_wait`. An undecided request is denied after about 10 minutes. After a denial do not resend the same command; ask the user why.
- A result is short on purpose, because you read it again on every later turn. It says the state first (running, waiting, succeeded, failed), then the parsed errors, warnings and test totals with the failed tests, then only a few of the last output lines: none when the totals say it all, 5 after another success (20 when the output is the answer: git status, diff and log, info, list, a shell script), 15 after a failure, 5 while it still runs. Its last line says when there is more.
- `cmd_output(runId)` reads the rest: the last 40 lines by default; `fromLine` with `lines` (up to 500) pages through it and says where the next page starts; `grep` shows only the lines that contain a text (30 by default, searched from `fromLine` on), the cheapest way into a long log. Every line is cut to 240 characters, a match to a window around it; pass `width` (up to 4000) only for a line the reply marked `…` that you must read further.
- `cmd_list(workspace?, limit up to 30)` shows recent runs with their ids and status.
- `cmd_stop(runId)` ends a run that waits, is queued or is running, with its whole process tree; a program in a terminal is stopped cleanly first (Ctrl+C, then terminate, then kill). It does nothing for a finished run.
- Operations that change files run one at a time per workspace; a second one is queued. A program in a terminal holds that turn only while it builds and starts, never while it runs.

## cmd_project: .NET

When `target` is left out, the only .sln or .slnx in the workspace root is used.

| Gate by default | Actions |
|---|---|
| Auto | build, rebuild, clean, restore, format_check, info, list |
| Ask | test, format, new, sln, reference, package_add, package_remove, tool_restore, ef_list, ef_migrations_add, ef_migrations_remove, ef_database_update, run |

Builds and many git commands load files that can run code (props and targets, Directory.Build.*, global.json, nuget.config, solution files, git hooks). The first Auto run after any of those changed asks the owner once, and the approval card names the changed files.

### Build until clean

1. `build`. The result lists compiler errors and warnings with workspace-relative paths, so warnings are always included.
2. For each error: read the location (`code_read`, line range), fix it (`file_edit_lines`, one call per file), rebuild. Fix errors before warnings, because errors cause spurious warnings.
3. Repeat until zero errors and zero warnings, then run `rebuild` once. Only a clean full rebuild means done.
4. A warning that existed before your change: tell the user, and leave unrelated code alone. Fix the ones you introduced.
5. The same error after two attempts: stop, re-read the surrounding code and the callers; do not loop.
6. Several projects: build the solution (leave `target` out) so dependents compile too.
7. A clean build is not proof that it works. For behavior, run `test` with `filter`.
8. After code was copied or migrated (`from` / `fromFolder` in the files tools), build the target solution at once. Typical errors are CS0246 / CS0234 (a using, namespace or project reference the copied code needs) and duplicate definitions; fix them with small patches, not by copying again.

### Adding a package

Confirm with the user first, because it edits the .csproj. Use `package_add` with `project`, `package` and `version`: the latest stable that fits the project's target framework, preferring the version other projects here already pin (`pkg_search` shows the latest). Then check the pinned version in `code_skeleton(ws, path=<project folder>)` and build.

## cmd_project: Python

Python actions start with `py_` and work on one project: option `project` is its folder (or its pyproject.toml or requirements file), default the workspace folder, and the command runs there. `py_info` shows what this computer has (Python, pip, uv, ruff, pyright, mypy) and what the project has (lock file, virtual environment); call it first when you do not know.

| Gate by default | Actions |
|---|---|
| Auto | py_info, py_lint |
| Ask | py_list, py_venv, py_install, py_test, py_format, py_typecheck, py_run, py_package_add, py_package_remove |

### How the Python actions keep the owner safe

- **Installs run no package code.** Wheels only: uv gets `--no-build`, pip gets `--only-binary :all:`, and the project itself is never built (`--no-install-project`). A package that has no wheel fails with a message that names it; the owner can install it through `cmd_shell`. Waymark never installs outside the project's virtual environment (`PIP_REQUIRE_VIRTUALENV` is set).
- **A requirements file is read before it is used.** Editable installs, paths, addresses (`git+...`, `name @ url`) and options such as `-r`, `-c`, `-f`, `--no-binary` are refused, because they build or fetch code that was not checked. When the file has `--hash=` lines, `--require-hashes` is added.
- **The project's own interpreter is a program inside the workspace.** `py_test`, `py_run`, `py_list`, mypy and pip use `.venv/Scripts/python.exe` (`.venv/bin/python` elsewhere), because they must run the project's code. The command line and the approval card show it; those actions ask by default and count as running code. `py_lint` and `py_format` use the `ruff` found on PATH only, never one from the workspace.
- **Poetry and PDM projects are not run yet.** `py_install` and `py_package_*` say so; use `tool: "pip"` with a requirements file or `cmd_shell`.

### Typical flows

1. Fresh project with a `uv.lock`: `py_install` (uv creates `.venv` itself), then `py_test`. With only a requirements file: `py_venv`, `py_install`, `py_test`.
2. `py_test` results list the failed tests (`failed: tests/test_a.py::test_b`) and the last lines. Read the failing test and the code it calls (`code_method`), fix, run `py_test` again with `filter` or `paths` set to just that test. Run the whole suite once at the end.
3. `py_lint` and `py_typecheck` list findings as `path(line): CODE message`. Fix errors before warnings; the same finding after two attempts means re-read the code.
4. Adding a package: look it up first (`pkg_find` with `ecosystem: "pypi"`), confirm with the user, then `py_package_add` with the exact `version`. It edits pyproject.toml and uv.lock. A pip project changes its requirements file with `file_edit_lines` instead, then `py_install`.
5. `py_run` keeps a server running in a terminal until it is stopped (see Terminals). Use `uvicorn --reload` style modules so edits apply by themselves, and read the terminal for errors. A port held by a terminal is stopped through the terminal (`cmd_terminal` stop), not `cmd_proc stop_port`.
6. A passing test run is the proof that a refactor works. The code index cannot see dynamic Python, so a clean `py_lint` is not proof.

## cmd_project: Node

Node actions start with `node_` and work on one project: option `project` is its folder (or its package.json), default the workspace folder, and the command runs there. `node_info` shows what this computer has (Node, npm) and what the project has (package manager, node_modules, TypeScript, scripts); call it first when you do not know.

| Gate by default | Actions |
|---|---|
| Auto | node_info |
| Ask | node_list, node_install, node_typecheck, node_build, node_test, node_lint, node_script, node_run, node_package_add, node_package_remove |

### How the Node actions keep the owner safe

- **npm is started as `node npm-cli.js`**, never as the `npm.cmd` shim: a .cmd file is read by cmd.exe, which would interpret the arguments.
- **Installs run no lifecycle scripts.** `node_install` is `npm ci --ignore-scripts` from `package-lock.json` (it refuses a project without one); `node_package_add` is `npm install name@exact --save-exact --ignore-scripts`. A package that needs its install script (esbuild, sharp, prisma) must be set up by the owner through `cmd_shell`.
- **A script runs only when package.json names it.** `node_build`, `node_test`, `node_lint`, `node_script` and `node_run` read package.json first; an unknown name is refused with the list of real ones, and the approval card shows the script's text. Extra `args` go after `--`, limited to plain characters; options that load or evaluate code (`--require`, `--import`, `--loader`, `--eval`, `--inspect`) are refused.
- **npm only for installs.** A pnpm, yarn or bun project can still build, test and run its scripts (`npm run`), but `node_install` and `node_package_*` refuse it and say so; use `cmd_shell` for those.
- `CI=1` is set for every run that ends by itself, so test runners do not start in watch mode. A program in a terminal does not get it.

### Typical flows

1. Fresh clone with a lock file: `node_install`, then `node_typecheck`, then `node_test`. The typecheck result lists `file(line): error TS...` findings; fix errors before warnings and run it again.
2. A failing test run lists the failed tests (`failed: ...`) and the last lines; read the test and the code it calls (`code_method`), fix, and run `node_test` again with `args` naming just that test (for vitest and jest `["-t", "name"]`, or a file path). Run the whole suite once at the end.
3. Adding a package: look it up first (`pkg_find` with `ecosystem: "npm"`), confirm with the user, then `node_package_add` with the exact `version` (and `dev: true` for a development dependency). It edits package.json and package-lock.json.
4. `node_run` keeps a dev server or watcher running in a terminal until it is stopped (see Terminals); hot reload applies your edits, and the terminal shows the compile errors.
5. Starting from an empty folder: write package.json, tsconfig.json and the sources with the file tools, create the lock file with `npm install --package-lock-only --ignore-scripts` through `cmd_shell`, then `node_install`.

## cmd_project: Java

Java actions start with `java_` and work on one Maven or Gradle project: option `project` is its folder (or its pom.xml or Gradle build file), default the workspace folder. The build runs from the build root (the reactor root or the folder with `settings.gradle`), and `module` picks one module of it. `java_info` shows the JDKs of this computer, the one a build would use, the wrapper, the modules and the profiles; call it first when you do not know.

| Gate by default | Actions |
|---|---|
| Auto | java_info |
| Ask | java_deps, java_resolve, java_build, java_clean, java_test, java_lint, java_format, java_task, java_run |

`java_task` can be raised to Ask at most, never Auto.

### How the Java actions keep the owner safe

- **Every action but `java_info` asks.** A Maven or Gradle build runs plugins, build scripts and annotation processors from the project, so it is code, not tooling. After a build file changes (a POM, a Gradle script, the version catalog, a wrapper file, anything under `buildSrc`) the next run asks again even if the owner set it to Auto.
- **Build tools start without their scripts.** Waymark starts the chosen JDK's `java` with the launcher class that `gradlew`, `mvnw` or `mvn` would start, never the script itself: a script is project text a shell interprets. A layout Waymark does not recognise is refused with its name. A script-only Maven wrapper that never ran must be run once by hand.
- **Wrappers are checked.** The approval card says when the wrapper jar does not match the checksum Gradle or Maven Central publishes for its version, when it could not be checked, when the distribution is not pinned by `distributionSha256Sum` or comes from another host, and when the first run will download the build tool.
- **`.mvn/jvm.config` is filtered.** Only memory, GC, `--add-opens`, `--add-exports` and plain `-D` options are kept; an agent, a boot class path or an `OnError` hook is dropped and listed on the approval card. `.mvn/maven.config`, Maven core extensions and `org.gradle.jvmargs`, which the tools apply themselves, are listed there too. `JAVA_TOOL_OPTIONS`, `MAVEN_OPTS`, `GRADLE_OPTS` and similar variables never reach the build.
- **Nothing is published.** `java_task` refuses deploy, publish, release, signing, jib and database migration names, and no action passes `-s`, `-gs`, `--init-script`, `--scan`, `-X` or a free `-D` or `-P` value. Use `cmd_shell` for those; it shows the owner the full script.
- The JDK is the lowest installed one that fits the project's Java release and the Maven or Gradle that really runs (`java_info` shows it on its `tool` line); with no release set, Spring Boot 3+, Quarkus 3 and Micronaut 4 need at least 17. `jdk` asks for a major version, which must be installed. `JAVA_HOME` of the run is set to it and the approval card names both.

### Typical flows

1. Every Java action except `java_info` asks: a build runs plugins and scripts from the project.
2. The first run can download the build tool and every dependency and take minutes; use `cmd_wait`.
3. `java_build` with `goal: "compile"` is the fastest check after an edit; `java_test` with `filter` (a class, `Class#method` or a pattern) runs one class or method. Test totals come from the JUnit XML reports, so a multi-module run counts every module.
4. A dependency is added by editing the build with the file tools, then building: in `pom.xml` a `<dependency>` with `groupId`, `artifactId` and `version` (leave `version` out when a parent or BOM manages it); in Groovy DSL `implementation 'group:artifact:version'`; in Kotlin DSL `implementation("group:artifact:version")`; with a version catalog, an entry under `[libraries]` in `gradle/libs.versions.toml` and `implementation(libs.name)`. Look the package up first with `pkg_find` and `ecosystem: "maven"`, and confirm with the user.
5. `CI=1` is set for one-shot runs, as for every toolchain; a build that behaves differently on CI will show that.
6. A running app locks files under `target/` on Windows; stop its terminal before `java_clean`.
7. `java_run` keeps the app running in a terminal (see Terminals): Spring Boot, Quarkus dev mode, Micronaut, the Gradle application plugin, `exec:java` with `mainClass`, or `java -jar` with `jar` (a jar from the project's own `target/` or `build/` is accepted). In a multi-module build name the `module`: Maven then runs that module alone and reads its sibling modules from `~/.m2`, so run `java_build` with `goal: "install"` first after changing them. A module of a `${revision}` reactor without the flatten plugin cannot run alone; the refusal names the `package` build and the `kind: "jar"` run that work.
8. `java_deps` shows the resolved tree; its versions are then used by `pkg_*` and the code skeleton until a build file changes.
## cmd_git

- Reading (status, diff, log, show, branches, stashes, remotes) is automatic. Changes ask the owner unless the owner set them to Auto. Nothing can force-push.
- `reset_hard`, `clean` and `branch_delete` are off unless the owner enables them. Use `clean` with `dryRun` first.
- Commit, push and branch changes only when the user asked for them.
- git is the undo for the file tools: `status` and `diff` show what changed.

## cmd_proc

Use it for a port that stays busy (`ports`, then `stop_port`), for files locked by compiler servers or build daemons (`build_server`, with `kind: "java"` for the Gradle, Kotlin and mvnd daemons), or for stale build output (`clean_outputs` with `dryRun` first; it removes bin and obj beside .NET projects, `target` beside a pom.xml and `build` beside a Gradle build file). `stop_port` only ends programs that run from the workspace, that are dotnet, Python or Node programs, or a `java` whose command line names the workspace; never Waymark.

## cmd_shell

Every script waits for the owner, who may edit it before approving; the edited text is what runs. So:

- Write for the shell that will run it: PowerShell on Windows and zsh on macOS, unless you name another with `shell`. The live setup of the overview names the computer's system.
- Keep it short and do one thing: it is approved faster.
- Without `terminal` nothing can be typed to it while it runs. With `terminal`, it keeps running (see Terminals).
- For a question about the computer itself, leave `workspace` out and keep the script read-only (a `Get-CimInstance` query on Windows; `sw_vers`, `system_profiler` or `sysctl` on macOS, say). This is the owner's real machine; answer from the output rather than saying you cannot reach it.
- `timeoutSeconds` is 5 to 3600 (default 300). With `workspace` it starts in that folder; without, it is a system script that starts in the home folder.
- Plan for slow approval: `waitSeconds` returns a run id, then use `cmd_wait`.

### Long one-off runs

A big test run or an installer can take minutes. Start it with a short `waitSeconds`, give the user the run id and say they can watch it live on the Console page; check back with `cmd_wait` now and then rather than in a tight loop. When it is done, read `cmd_output` and check the result before you report success.

### Keeping the computer awake

A computer that sleeps stops every run and this connection. Before long work the user will not watch (a full implementation, a long build or test run), ask once, in one line, whether to keep it awake until the work is done. On yes, start a system terminal: `cmd_shell` with no `workspace`, `terminal: "keep-awake"`, `readyPattern: "keep-awake started"` and this script:

| System | Script |
|---|---|
| macOS | `echo "keep-awake started"; exec caffeinate -ims` |
| Windows | `Add-Type -Namespace W -Name P -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);'; 'keep-awake started'; while ($true) { [void][W.P]::SetThreadExecutionState(1); Start-Sleep 30 }` |

- It changes no setting and needs no admin rights. The screen may still turn off; only when it must stay on, add `-d` on macOS or pass `3` on Windows.
- Its approval card is the last thing the user must do before leaving. Tell them first what still stops the work: a closed laptop lid, an empty battery, and every later step whose gate is Ask (an undecided request is denied after about 10 minutes).
- When the work ends, stop it (`cmd_terminal` `close`) and say so, unless they asked to keep it; the user can stop it earlier in the Console.

## Terminals: programs that keep running

A terminal is a named slot of a workspace (or of the computer) that runs one program at a time and keeps it running until it is stopped, like a terminal tab in an IDE. The owner watches it live in the Console and can only stop it; starting, answering and restarting are yours, so do it instead of giving the user the command. When the request did not include running it, offer in one line.

- **Start**: `cmd_project` `run` (builds, then runs), `watch` (dotnet watch, hot reload), `node_run`, `py_run`, or `cmd_shell` with `terminal`. Options: `terminal` (a name; default the project folder's), `readyPattern` / `readyPort` (how to tell it is up), `replace` (stop what runs there first). The call returns as soon as it is up, crashed or waits for the owner: never wait for it to end.
- **Prefer hot reload**: `watch`, `npm run dev`, `uvicorn --reload`. Your edits then apply by themselves; read the terminal for the errors they cause. Use `restart` only after a change it cannot reload (a new package, configuration read at start-up, a migration).
- **Read only what is new**: `cmd_terminal(action='read', name)` with no `since` gives the newest lines after your last read (40 unless `lines` asks for more, each cut to 240 characters), a count of error lines and the prompt it waits at, if any, and moves your cursor to the end.
- **Page through output**: `optionsJson={"since": N}` gives the lines after N in order, older ones from the stored log, and says where the next page starts. `grep` gives matching lines in order and does not move your cursor. `cmd_output(runId)` reads the same log with the same line numbers, also after the program ended.
- **.NET launch profile**: `run` and `watch` start the app the way `dotnet run` does: with the project's default launch profile (the first in `Properties/launchSettings.json`), so it gets the environment, addresses and variables the owner expects. Pass `launchProfile` for another one, or `noLaunchProfile: true` to start it bare (Production, port 5000; on macOS the AirPlay Receiver may hold 5000). A profile's `launchBrowser` never opens a browser here.
- **Answer a prompt**: `send` with `text` (Enter is pressed by default). Typing into an app is automatic; into a script the owner approves it.
- **Start again**: `rerun` (it must not run) or `restart` (stop, then start). The owner's approval is reused while the command and the project files are unchanged; a script always asks.
- **Do not build what a watch terminal already rebuilds**: read the terminal instead. Building a project whose app runs with `run` works, but the app keeps the old code until you `restart` it (on Windows the build may fail on locked files: stop it first).
- **The owner stopped it**: you hear it on your next call. Do not start it again unless the user asks.
- A short line in any result tells you when a terminal crashed, its app went down, it printed new errors or it waits for an answer. The workspace guide lists the terminals of the workspace.
- `cmd_terminal(action='list')` shows every terminal; `close` stops one and removes it. When Waymark stops, it stops every terminal, and nothing starts again by itself: `rerun` what your work or a Waymark restart ended.

### Project scripts

Projects often ship their own script for a multi-step job (install.cmd, install.sh, build.ps1, deploy.sh). Look for one (`code_skeleton`, the README, the docs) before redoing the steps by hand. Read it first (`code_read`) so you can tell the user what it does, run it with `cmd_shell` in the workspace, then hand off as above.

### Restarting Waymark itself

A run ends when Waymark stops. A script that restarts or reinstalls Waymark (an update, an installer) must start outside it, or the restart kills it halfway: on Windows as a one-shot scheduled task; on macOS detached in a subshell, `(nohup ./update.sh > /tmp/waymark-update.log 2>&1 &)`, which launchd lets outlive Waymark. Tell the user the connection will drop and wait for them.

## Output

Results are plain text. Waymark hides secrets as `[redacted:...]` markers; never write a marker into a file or command. Full output is also kept for the owner in the Console.
