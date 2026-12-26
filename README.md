<p align="center">
  <img src="src/Waymark.Host/wwwroot/brand/waymark-logo.svg" alt="Waymark logo" width="96" height="96">
</p>

<h1 align="center">Waymark</h1>

<p align="center">
  <b>Give Claude your real codebase, not a guess of it.</b><br>
  Verified package APIs, a memory of how your code flows, and commands that wait for you.<br>
  From claude.ai or Claude Code, on your own Windows or Mac.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/license-MIT-blue" alt="License: MIT">
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20macOS-0078D4" alt="Platform: Windows | macOS">
  <img src="https://img.shields.io/badge/.NET-10-512BD4" alt=".NET 10">
  <img src="https://img.shields.io/badge/MCP-server-black" alt="MCP server">
  <img src="https://img.shields.io/badge/status-v0.7-orange" alt="Status: v0.7">
  <a href="https://mcpservers.org/servers/patilprashant6792-official/waymark-local"><img src="https://mcpservers.org/badge.svg" alt="Listed on mcpservers.org"></a>
  <a href="https://glama.ai/mcp/servers/patilprashant6792-official/waymark-local"><img src="https://glama.ai/mcp/servers/patilprashant6792-official/waymark-local/badges/score.svg" alt="patilprashant6792-official/waymark-local MCP server"></a>
  <a href="https://mcptoplist.com/server/glama%2Fpatilprashant6792-official%2Fwaymark-local"><img src="https://mcptoplist.com/badge/glama%2Fpatilprashant6792-official%2Fwaymark-local.svg" alt="MCP Toplist"></a>
  <a href="https://deepwiki.com/patilprashant6792-official/waymark-local"><img src="https://img.shields.io/badge/Ask-DeepWiki-0B66C3" alt="Ask DeepWiki"></a>
</p>

<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="#what-changes-when-claude-has-waymark">What it does</a> ·
  <a href="#why-not-just-use-claude-code">Why not just Claude Code?</a> ·
  <a href="#safety-model">Safety</a> ·
  <a href="docs/agents.md">Agents</a> ·
  <a href="#all-35-tools">All tools</a> ·
  <a href="docs/">Docs</a>
</p>

> [!WARNING]
> **Read this first.** Waymark gives an AI assistant real access to this computer. What it reads can reach your Claude chat, and what it runs acts as you. Changes and commands wait for your approval by default, approvals can only be given on this computer, and secrets in tool results are hidden before they leave, by 480 detection rules and by the real values Waymark finds in your environment and credential files; output that cannot be fully checked is withheld. No safeguard is a guarantee, so read [docs/safety.md](docs/safety.md) before you install, and see [SECURITY.md](SECURITY.md) to report a problem. This is early software, provided as is under the [MIT License](LICENSE).

---

## In one paragraph

Waymark is a local [MCP](https://modelcontextprotocol.io) server that runs on your computer and lets Claude work across all your repositories in one conversation. It reads C#, Python, TypeScript, JavaScript and Java through a syntax index, also inside Razor, Vue, Svelte and JSP files and Jupyter notebooks, so Claude reads an outline and one method instead of whole files. It checks NuGet, PyPI, npm and Maven APIs against the exact versions your lock files and builds pin, so Claude stops inventing methods. It **remembers how each feature flows** through your code and keeps **notes** on what the code doesn't say, so the next chat starts where the last one stopped. It builds, tests and runs your projects through typed commands that you approve, on your machine, with every call audited. And it runs **background agents** of its own, which take work from Claude, from a schedule or from each other.

## What changes when Claude has Waymark

| Without it | With Waymark |
|---|---|
| Claude guesses a package's API from training data, often the wrong version. | `pkg_find` reads the real package at the version your project pins. A member that isn't confirmed there **does not exist**. |
| Every new chat re-explores the same feature: search, open, read, repeat. | Claude saves each feature as a **flow** (trigger → ordered method steps → outcome). Next time, one `memory_recall` call gives the path. |
| Find-and-replace across files is all trust. | `file_replace` previews a plan first, then applies all or nothing, refused if anything changed since. |
| A backend, a frontend and a worker means three chats. | One conversation, every workspace. Search them all at once, copy code between them on the server. |
| Project knowledge sits in a `CLAUDE.md` per repository that drifts out of date. | **Notes** anchored to flows, steps and files, marked *may be stale* when that code changes, found by words or by meaning. |
| You repeat the same conventions to every new chat. | **Your instructions**, for all work and per workspace, reach every connected agent before it starts. |
| An agent with a shell can do anything, silently. | Typed actions with Off / Ask / Auto gates, approvals only on your machine, secrets hidden, a live log and an audit trail. |
| One chat does every step itself, and everything it reads fills its context. | **Background agents** take self-contained work in parallel, on a cheaper model, on a schedule or from each other, and hand back short answers. |

### New in 0.7

- **Connectors: an agent for each app.** Give Claude a real browser, a phone simulator or current documentation with one click, without an account, key or sign-in for the app. Each app gets an agent of its own, or several, that only look unless you allow changes. See [docs/connectors.md](docs/connectors.md).
- **Agents at work, live on Home.** The Agents tab shows which agent is running, what it was asked and what it does now. Open its line to follow it call by call, up to its answer.
- **An update notice.** When `main` has something your copy doesn't, a blue icon appears at the top right of the admin page within about 15 minutes. Nothing installs by itself: a click shows the command for your system, and which prompts and skills to copy into your Claude again.
- **Agents hold conversations.** You and Claude can ask an agent follow-up questions, and it remembers what it was told and what it read. The history is saved encrypted and kept for 7 days after its last use.
- **A new Agents page.** Agents are shown as cards with a search over them and their work, and each agent has a live chat where every tool call opens to its full input and output.
- **Memory agents work as a team.** One reads code and writes flows, the other writes notes. Claude hands them the decisions you make in a chat, so the reasons are there for the next one.

### New in 0.6

- **Background agents that work together.** Waymark runs its own Claude agents on your computer, each with its own model, instructions, tools, workspaces and token budget. They take work from you, from Claude in a chat (the new `agents` tool), from a schedule, or **from each other**: an orchestrator splits a task, hands the parts to the agents it may call, waits for their answers and reports back, all set up with prompts. One priority queue, scheduled jobs (cron in your time zone, or every N minutes), live transcripts, and every call in the audit trail. See [docs/agents.md](docs/agents.md).
- **Token-lean results.** `code_grep` and `code_callers` take `countOnly` for counts per file or member without the lines; `code_read` of a large code file returns its outline unless you ask for the whole file; command, terminal and output reports are shorter.
- **The installer sets up NuGet and ngrok:** it makes sure nuget.org is an enabled NuGet package source (adding or enabling it when nuget.org answers, so a company mirror is left alone), and installs ngrok with winget or Homebrew when it's missing. An ngrok failure only warns.
- **Claude Code setup in three steps** on **Setup**: an access key, `claude mcp add --scope user` with an `Authorization: Bearer` header, and `claude --tools ""` so every read, edit, build and test goes through Waymark.
- **Export and import ask instead of refusing** when a bundle holds text that looks like a secret: a dialog names the kinds and counts found (never values), and a confirmed export is audited.

### New in 0.5

- **Java.** The code tools read `.java` and JSP pages (outlines, callers, flows, Lombok and record members), the package tools read Maven libraries and the installed JDK at the version your build pins, and `java_*` commands build, test, lint, format and run Maven and Gradle projects.
- **More files in the code index:** Razor and `.cshtml`, Vue and Svelte components, and Jupyter notebooks.
- **Secret redaction v2:** the real values found in your environment and credential files, 480 detection rules, and output that cannot be fully checked is withheld.
- **Self-healing memory:** flows and notes are re-checked after every change, a step that only moved is fixed by itself, and the rest waits in a repair queue for the next agent.
- **Approvals on every page:** a header bell, pop-up cards and a details dialog, so a request never waits unseen.
- **A live Home line** of every tool call from the moment it arrives, colour-coded by tool family, with Stop on running commands, and redesigned Flows, Notes and Tools pages.

### New in 0.4

- **Terminals** for apps that keep running: dev servers, watchers and tunnels start in a named terminal, report when they're up, and no longer block Waymark. Claude reads, types into, restarts and stops them; you watch and stop them on **Console**.
- **Notes** next to flows, written by you and Claude, and optional **search by meaning** for both.
- **Instructions per workspace**, alongside the host prompt every agent reads.
- **Desktop notifications** when an approval waits, so you don't have to keep the page open.
- **`--stdio` mode** for clients that start a server themselves.
- **Every tool is on by default.** Switch any off on **Tools**. Tests, runs, installs, git changes and every shell script still ask first.
- **A feedback button** in the header: a ready email to the author in your own mail app.

## How a session looks

<p align="center">
  <img src="docs/images/session-flow.svg" alt="How a session flows: Claude on claude.ai (through your ngrok tunnel) or Claude Code (on localhost) calls Waymark. Each call passes pairing, Pause all, the tool switch and its Off, Ask or Auto gate; Ask waits for your approval on this computer. Approved calls reach the code, memory, packages, files and commands tools. Every result has secrets hidden, is audited and shown on the live log, then goes back to Claude." width="100%">
</p>

## The admin UI

Everything Claude does is visible and controllable on this computer at `http://localhost:47100`.

<table>
  <tr>
    <td width="50%"><img src="docs/images/admin-home.jpg" alt="Home: a request held for you on the top line of the live call list, with Deny and Approve"></td>
    <td width="50%"><img src="docs/images/admin-approvals.jpg" alt="On any other page, the same request pops up as a card in the bottom right with Deny and Approve"></td>
  </tr>
  <tr>
    <td><b>Home.</b> Every tool call as it happens. A request that needs you sits on the top line, held, with Deny and Approve.</td>
    <td><b>On any page.</b> The same request pops up in the bottom right, so you never miss one. Only this computer can say yes.</td>
  </tr>
  <tr>
    <td colspan="2"><img src="docs/images/admin-secrets-hidden.jpg" alt="Stats, Secrets hidden: counts by kind (connection strings, env and settings-file values, URL credentials, random tokens, Azure SAS, cloud ids, provider keys) and the sources that keep showing up"></td>
  </tr>
  <tr>
    <td colspan="2"><b>Secrets hidden.</b> What was caught before it reached Claude, by kind and by source. Kinds and counts only, never a value.</td>
  </tr>
</table>

---

## Quick start

**Windows 10/11**

```powershell
git clone https://github.com/patilprashant6792-official/waymark-local.git
cd waymark-local
install.cmd
```

**macOS 14+ (Apple silicon or Intel).** Keep the clone outside Documents, Desktop and Downloads ([why](#macos-folder-access)).

```bash
mkdir -p ~/source && cd ~/source
git clone https://github.com/patilprashant6792-official/waymark-local.git
cd waymark-local
bash install.sh
```

The admin page opens at <http://localhost:47100>. Then:

1. **Workspaces:** add a project folder Claude may read.
2. **Connect Claude:**
   - **Claude Code** (no tunnel): create a key on **Access keys**, run `claude mcp add --transport http --scope user waymark http://localhost:47101/mcp --header "Authorization: Bearer <key>"` once, then start `claude --tools ""` in your project. That switches off Claude Code's own file, shell and search tools, so all work goes through Waymark.
   - **claude.ai**: set up the tunnel once ([steps below](#connect-claudeai-with-ngrok)), add the connector address in claude.ai, and approve the pairing code.
3. Ask Claude something about your code. Watch it on **Live**. **Pause all** in the header stops every tool at once.

Linux is not supported.

---

## Features

### 🧭 Memory: flows and notes

A **flow** is one trigger (an endpoint, a tool, a queue message, a button) to one outcome, saved as the ordered methods a request passes through. Claude saves and updates flows on its own as it works.

```text
## Flow 'recall-list' (id 41, v4)
5 steps. Links: 4 call it, 0 by name only, 0 declared, 0 do not call.

 1. Tools/MemoryTools.cs:MemoryTools.Recall                             [trigger]
 2.   Memory/FeatureMemoryService.cs:FeatureMemoryService.ListAsync     [calls it]
 3.     Memory/FlowRecallService.cs:FlowRecallService.ListAsync         [calls it]
 4.       Stores/FeatureMapStore.cs:FeatureMapStore.ListAsync           [calls it]
 5.       Memory/FlowRecallRenderer.cs:FlowRecallRenderer.List          [calls it]
```

- **Names, never code.** A flow survives edits and branch switches. A step missing on the current branch is shown as `NOT ON THIS BRANCH (kept)`, not deleted.
- **Links are checked** against the parsed calls. `[DOES NOT CALL]` means the flow is wrong.
- **Edits warn when they break a flow.** File edits, moves and deletes add a 🧭 line so Claude fixes the flow in the same task.
- **Visible and yours.** Each workspace has a Flows page with the step tree; export and import flows with your workspaces and access rules as one file.

**Notes** are the workspace's memory in words, kept by Waymark instead of a `CLAUDE.md` in the repository:

- **Short and anchored.** One idea each (why, gotcha, convention, decision, how-to), on a flow, a step, a file, a member or the whole workspace. A note on code shows *may be stale* when that code changes.
- **Yours stay yours.** You and Claude both write notes; Claude can change or retire only its own. Pin the important ones and they go into the workspace guide every agent reads.
- **Found when they matter.** `memory_recall` searches flows and notes together and shows a note next to the step it's about. Start from an existing `CLAUDE.md` with **Import from CLAUDE.md** on a workspace's **Notes** tab.
- **Search by meaning, if you want it.** Off by default. Turn it on in **Setup** with an OpenAI, Gemini or Voyage API key, and `memory_recall` also finds notes and flows by what they mean. Only their text is sent (names, summaries, step names, notes), never file contents, and any workspace can be left out.

### 📝 Your instructions, for every agent

- **Host prompt** (the **Host prompt** page): how you like work done, delivered to every connected agent with the overview it reads first.
- **Per workspace** (a workspace's **Instructions** tab): a one-line summary that helps Claude pick the right workspace, and instructions for that codebase that win over the host prompt there. Gates and approvals still apply.
- Agents are told once when you change either, so none works from an old copy. Text that looks like a secret is refused, because every agent receives it.
- **Background agents don't receive either.** They never read Waymark's guides, so you teach each one in its own instructions on the Agents page ([how](docs/agents.md#teaching-an-agent-its-tools)).

### 📦 Real package APIs

| Ecosystem | Read from | Versions from | Docs from |
|---|---|---|---|
| NuGet | the compiled assemblies | `.csproj`, `Directory.Packages.props` | XML doc comments |
| PyPI | the wheel and its stub package | `uv.lock`, `poetry.lock`, `pdm.lock` | docstrings |
| npm | declaration files or `@types` | `package-lock.json`, `pnpm-lock.yaml`, `yarn.lock` | JSDoc |
| Maven | the sources jar, or the class files when there is none; the JDK's own `src.zip` for `packageId: "jdk"` | `pom.xml` (parents, BOMs, properties), Gradle builds and version catalogs, `gradle.lockfile`, a kept `java_deps` result | Javadoc |

Downloads use HTTPS, integrity hashes are checked where the registry publishes them, the package is indexed locally, and the download is deleted. Nothing is installed, imported or run.

### 🔎 Your code, by name or by meaning

- **Roslyn** for C#, **tree-sitter** for Python, TypeScript, JavaScript and Java. Parse-only: nothing is compiled or executed. Lombok and record members are added as generated members, and a build's output folders are left out by where they are.
- **Components and notebooks:** Razor (`.razor`, `.cshtml`), Vue and Svelte components, JSP pages (`.jsp`, `.jspx`, `.jspf`, `.tag`, `.tagx`) and Jupyter notebooks are read by the same parsers, with the line numbers of the file. A component's markup is one member whose calls are its handlers and expressions; a notebook is shown and edited as its cells, never as JSON.
- **Search by description:** split names, doc comments, paths and up to 64 words from each member's body, with stemming, ranking, `"phrases"`, `+required` and `-excluded`. The index stores words, never lines of code.
- **Across workspaces:** `code_search('*', ...)` finds a C# backend and a Python service together. Claude searches every casing of a name that crosses a boundary (`TotalAmount`, `totalAmount`, `total_amount`).
- **React-aware:** handlers, `useCallback`s and inner helpers inside a component are indexed as local members, so Claude reads `handleSave` without the other 1,900 lines.
- **Callers and implementers:** `code_callers` and `code_types` for impact before a change.

### ✏️ Edits you can trust

- `file_edit_lines` and `file_write` change files (on by default; switch them off on the **Tools** page if you only want Claude to read). They can **copy instead of retype**: lines, files or whole folder trees, also between workspaces, with renames, previewed with `dryRun`.
- `file_replace` previews a plan (files, matches, count), then applies it with the plan id and count. Plans are single-use, expire after 10 minutes, and are refused if any file changed. A C# mode and a Java mode touch only identifiers, never strings, text blocks or comments. Encoding, BOM and line endings are kept. A replacement that would write a new secret is refused.
- Atomic writes keep file metadata: ACLs and creation time on Windows, permission bits on macOS.

### ▶️ Build, test, run: typed, not typed-into-a-terminal

| Toolchain | Actions |
|---|---|
| .NET | build, rebuild, test, format, restore, list (outdated / vulnerable packages), new, sln, reference, package add/remove, EF Core migrations and database update, run |
| Python (uv or pip) | info, venv, install, test (pytest), lint and format (ruff), type check (pyright or mypy), run, package add/remove |
| Node (npm) | info, install, type check (tsc), build, test, lint, any `package.json` script, run, package add/remove |
| Java (Maven or Gradle) | info, deps, resolve, build (compile, test-compile, package, Maven install), clean, test (JUnit reports read), lint, format, a named task or goal, run (Spring Boot, Quarkus, Micronaut, application, exec, jar). Started as `java` plus the launcher class, never through `mvnw` or `gradlew`; the wrapper jar is checked against its published checksum, and the JDK is chosen for the project, the Maven or Gradle that really runs and the framework's minimum. |
| git | status, diff, log, show, branches, add, commit, branch, stash, restore, pull (fast-forward), push. Never force-push. |
| Processes | ports, stop a port, build servers (.NET and the Gradle and Kotlin daemons), clean bin/obj and Java build output |
| Shell | PowerShell, cmd, zsh or bash for anything else. **Always** asks; you can edit the script before approving. |

Claude fills in an action, its options and a one-line purpose. Waymark builds the real command line, and the purpose is shown on your approval card.

#### Terminals: apps that keep running

A dev server, a `dotnet watch`, a Vite server or a tunnel never ends by itself, so it runs in a **terminal**: a named, long-running command that Waymark keeps track of.

- **Started like any command.** `cmd_project` run / watch / py_run / node_run, or `cmd_shell` with a `terminal` name. The call returns when the app is up: it printed the ready text (`readyPattern`), it listens on a port (`readyPort`), or it went quiet after its first output.
- **Doesn't block Waymark.** The workspace lock is held only while the app starts (at most 180 s); builds, tests and other calls run while it's live.
- **Followed with `cmd_terminal`:** `list`, `read` (pages through the whole log, older lines included), `send` (types a line), `rerun`, `restart`, `stop`, `clear`, `close`.
- **Watched for you.** Claude gets a 🖥 notice in its next result when an app crashes or waits for input. The header shows how many apps are live or crashed, with **Stop all**, and the Overview lists them.
- **Stopped cleanly.** Ctrl+C first, then terminate after 5 seconds, then kill, for the whole process tree, child processes included (on Windows through a job object and a process snapshot). Apps left running when Waymark itself stopped are found by process id and start time and stopped when it starts again.
- **Logs that don't fill the disk.** Each terminal's output rotates at 20 MB, three files.
- **.NET:** `run` and `watch` use the project's default launch profile from `launchSettings.json`; pass `launchProfile` for another one or `noLaunchProfile` for none.

Terminals on Windows are newer and less tested than on macOS; please [report](https://github.com/patilprashant6792-official/waymark-local/issues) anything that doesn't stop or keeps running.

### 🤖 Background agents that work together

Waymark can run its own Claude agents on this computer, in the background. Each has a model (Claude Haiku suits routine work), your instructions, the tools and workspaces you allow, approvals for file changes, and a daily token budget. Work reaches them in four ways, through one priority queue:

| Who asks | How |
|---|---|
| You | in the agent's chat on the **Agents** page |
| Claude in a chat | the `agents` tool: `list`, `run` (go on, or wait up to 45 s), `status`, `ask` (more, in the same conversation), `tasks`, `cancel` |
| Another agent | the same tool, from inside its own task, only to the agents you ticked under **May call** |
| A schedule | jobs: a cron expression in your time zone or every N minutes, previewed and checked before you save |

- **Agents talk to each other.** An orchestrator agent splits a job, hands the parts to other agents, waits for their answers and writes one report. The orchestration is only prompts: who may call whom, and each agent's instructions. No self-calls, no loops, as many levels as you allow (three by default), and a wait that would deadlock is refused.
- **Conversations, not only single tasks.** Set an agent to **Conversations** and it remembers: Claude, another agent or you read its answer and ask for what is missing, and it goes on with everything it already read. Long conversations are summarized, saved encrypted and forgotten after a week without use. [More](docs/agents.md#conversations).
- **Faster and cheaper than one long chat.** Agents read in their own context and hand back short answers, run in parallel (4 at once by default, up to 8), and can use a cheaper model, so Claude's own context stays on your task.
- **Routine work runs itself:** keep flows and notes current every weekday morning, work through the memory repair queue every hour, review the day's changes in the evening. Jobs never pile up and run at the lowest priority.
- **No more power than you give them.** An agent sees and calls only its tools and workspaces, through the same gates, approvals, secret hiding and audit trail as any client, with a credential that ends with its task. Every task keeps its transcript, tokens and answer, and every call shows under `agent:<name>`.
- **A team that comes with Waymark.** Built-in agents (names starting with `wm-`) ship inside Waymark: `wm-cartographer` maps a newly indexed workspace into flows, and `wm-memory-steward` repairs flows and notes as soon as the code drifts from them. They start switched off; once a key is saved, **Start the team** on the Agents page switches them on. Waymark keeps their instructions and tools up to date; you choose their model, workspaces and budget. [More](docs/agents.md#built-in-agents).

Scenarios, orchestration patterns and job ideas: [docs/agents.md](docs/agents.md).

### 🔌 Connectors: an agent for each app

Give Claude a real browser, a phone simulator or a documentation source with one click. No account, no key, no sign-in. Each app gets **an agent of its own**, and only its agents use it. Claude asks an agent and goes on in its conversation, so long pages and results never fill Claude's context.

- **On your computer:** Playwright, Chrome DevTools, Mobile devices, Angular and Primer. Waymark installs exactly the packages it was tested with, brings Node.js along if yours is too old, runs no install scripts, and starts the program only while its agents work.
- **On the internet:** Context7, Microsoft Learn, MDN, DeepWiki, Grep, OpenAI Docs, Cloudflare Docs, Svelte, Astro, Bun, Hugging Face, Exa web search, or any other open MCP server by its address.
- **Claude says when one is missing.** It knows which apps you could add and gives you the link. Only you can add one.
- **Look only by default.** Allow changes, such as clicking and typing in a page, and each one waits in the bell with its whole text.
- **Several agents for one app.** Give each its own job, permissions, budget and schedule. They work at the same time: one answers questions while another watches for new releases.
- **A tool the app adds or changes stays off** until you have looked at it.

How to set one up, and what leaves your computer: [docs/connectors.md](docs/connectors.md). Databases and apps with a sign-in are [planned, not built](docs/design/connections-with-sign-in.md).

### 🖥️ The admin UI

A live log of every call as it happens, one inbox for approvals, a side panel with the full input and output of any call, each workspace's Flows, Notes and Instructions, Packages, Commands gates, Safety, Audit with retention settings, and Setup for the tunnel, desktop notifications and search by meaning. **Console** shows everything Claude runs, per workspace: running terminals and one-time commands side by side, with live output, Stop, and a way to delete a finished command or clear a workspace's finished history (terminals and running commands are kept; deletions are audited). The browser tab shows a dot when something is waiting for you, and a **desktop notification** (Windows or macOS, on by default, switchable in Setup) says so even when the page is closed. It carries counts only; approving still happens on the page. The **feedback** button in the header opens a ready email to the author in your own mail app.

**Agents** shows each background agent as a card: what it is for, what it is doing now and its tokens today, with a search over the agents and everything they were asked and answered. Open one to talk to it: its conversations, single tasks and scheduled runs are on the left, and the chat is on the right, with its tool calls folded into one line that opens to their full input and output.

---

## Why not just use Claude Code?

Use both. Waymark is an MCP server, and Claude Code connects to it locally in one command. Here's what each brings, honestly:

| | Claude Code alone | Claude Code or claude.ai + Waymark |
|---|---|---|
| Read and edit local files, run commands | ✅ | ✅ through typed tools with gates |
| Works from claude.ai on the web, desktop and phone | — | ✅ via your own tunnel |
| One conversation across many repos | in one working folder at a time | ✅ every workspace, searched together |
| Package APIs checked at your pinned version | — | ✅ NuGet, PyPI, npm, Maven |
| Memory of how features flow, checked against the code | `CLAUDE.md` notes you maintain | ✅ flows Claude keeps and Waymark verifies |
| Token-efficient reading (outline → one method) | reads files | ✅ syntax index |
| Per-operation Off / Ask / Auto, approvals on the machine, secret hiding, audit trail | permission prompts in the terminal | ✅ |
| Background workers that keep running between chats, on a schedule, and call each other | subagents inside one session | ✅ queued, scheduled, budgeted and audited |

---

## Safety model

Waymark has **no sandbox**. Its job is to limit, show and record what Claude does on your real machine.

- **Approvals happen only on this computer.** Claude cannot approve, deny or change a gate. Pairing a new Claude client also needs your approval.
- **Gates per operation:** Off (refused), Ask (waits for you) or Auto. Tests, runs, scripts, installs and package changes ask by default. Every shell script always asks. `git reset --hard`, `clean` and branch delete are off.
- **Terminals ask like any run.** Starting one waits for your approval; an approval is reused for the same command in the same place for up to 7 days (shown on **Commands**). Typing into a shell terminal never runs without your approval. You can stop any terminal from Console or the header at any time.
- **Installs run no package code.** Python installs are wheels only and never build the project. Node installs are `npm ci --ignore-scripts`. Requirements files are checked first: editable installs, paths, URLs and options such as `-r`, `-c`, `-f` and `--no-binary` are refused. A Java build cannot promise that: Maven and Gradle run the project's plugins, build scripts and annotation processors, so every Java action except `java_info` asks, and the approval card names what in the project changes what runs.
- **Build files that can run code** (`Directory.Build.*`, `global.json`, `nuget.config`, git hooks, Gradle and Maven wrappers and init scripts) make the first Auto run after a change ask you once. Repository credentials (`settings.xml`, `gradle.properties` in your home folder) are never opened.
- **Settings files show keys, not values.** `code_read` of `appsettings*.json`, `.env`, `application*.properties` or `application*.yml` returns its keys with every value replaced by a placeholder; every other tool refuses the file.
- **Secrets are hidden** in tool results, in the index and in stored call details, in layers: the exact values found in your environment variables, machine credential files (AWS, Azure, gcloud, kube, Docker, npm, PyPI, NuGet, git, GitHub CLI and more), .NET user-secrets and workspace settings files, also when JSON-escaped, URL-encoded or base64; your Vault values; 480 detection rules (Waymark's own plus 453 provider formats adapted from [Betterleaks](THIRD-PARTY-NOTICES.md)); and your own rules in `custom-redaction-rules.json`. A check that cannot finish withholds the output instead of sending it unchecked. See [docs/safety.md](docs/safety.md).
- **The tunnel carries sign-in and tool traffic only.** The admin pages are never reachable through it.
- **Everything is audited**, with optional call input and output kept for 1–30 days. **Pause all** stops every tool at once.
- **Background agents get no more than you give them.** Each sees and calls only the tools and workspaces you chose, through the same gates, approvals and secret hiding. Its credential ends with its task, it can't approve anything, and it has a daily token budget. Jobs can't run more often than every 5 minutes.
- **Search by meaning is off by default.** When you turn it on, only the text of notes and flows goes to the embedding provider you chose, never file contents, and you can leave any workspace out.
- **Secrets at rest:** DPAPI on Windows; on macOS, an AES-256-GCM key ring under a master key in your login Keychain.

---

## Languages and platforms

| | C# | Python | TypeScript / JavaScript | Java |
|---|---|---|---|---|
| Parser | Roslyn | tree-sitter | tree-sitter | tree-sitter |
| Files | `.cs` `.razor` `.cshtml` | `.py` `.pyi` `.ipynb` | `.ts .tsx .mts .cts .js .jsx .mjs .cjs .vue .svelte` | `.java` `.jsp .jspx .jspf .tag .tagx` |
| Packages | NuGet | PyPI | npm | Maven (and the JDK) |
| Commands | dotnet, EF Core | uv, pip, pytest, ruff, pyright, mypy | npm, tsc, `package.json` scripts | Maven, Gradle, a JDK chosen per project |
| Details | built in | [docs/language-support/python.md](docs/language-support/python.md) | [docs/language-support/typescript-node.md](docs/language-support/typescript-node.md) | [docs/language-support/java.md](docs/language-support/java.md) |

Razor (`.razor`, `.cshtml`), Vue (`.vue`), Svelte (`.svelte`) and Jupyter notebooks (`.ipynb`) are read as the C#, TypeScript, JavaScript or Python inside them, on the file's own line numbers: see [docs/language-support/embedded-formats.md](docs/language-support/embedded-formats.md).

Platforms: Windows 10 and 11; macOS 14 (Sonoma) or later. Not yet: Linux, Poetry and PDM installs, pnpm/yarn/bun installs (their scripts still run).

---

## Install in detail

### Before you start

- Windows 10 or 11, or macOS 14 or later.
- git, and an internet connection for the first build.
- Nothing else for Waymark itself: the installer adds the .NET 10 SDK if it's missing (with `winget` on Windows; Microsoft's `dotnet-install.sh` into `~/.dotnet` on macOS, no admin rights), sets up nuget.org as a NuGet package source and installs ngrok if they're missing.
- Python (with uv), Node.js and a JDK only if you want the Python, Node and Java actions. Reading Java code needs no JDK; `packageId: "jdk"` reads the one you have.
- Ports **47100** (admin) and **47101** (MCP) free; [docs/install.md](docs/install.md) shows how to change them.
- For claude.ai: a free ngrok account.

The first run takes a minute or two. If the build fails, nothing changes and an earlier install keeps working.

<details>
<summary><b>What the installer sets up</b></summary>

| | Windows | macOS |
|---|---|---|
| Program | `%LOCALAPPDATA%\Waymark\app` | `~/Library/Application Support/Waymark/app` |
| Start | hidden, at every sign-in (scheduled task) | at every sign-in (LaunchAgent `com.waymark.host`) |
| Shortcut | **Waymark** in the Start menu | **Waymark** app in `~/Applications` |
| Your data | `%LOCALAPPDATA%\Waymark`, separate from the program | `~/Library/Application Support/Waymark`; its key is in your login Keychain |

On macOS the key that unlocks your stored secrets (the ngrok token and vault secrets) is the login Keychain item `waymark-data-protection`. If the login Keychain is reset or deleted, those secrets can no longer be read: Waymark keeps running, and you enter them again in the admin page.

</details>

<a id="macos-folder-access"></a>
<details>
<summary><b>macOS folder access</b></summary>

macOS asks before any program reads Documents, Desktop, Downloads or iCloud Drive, and a program started at sign-in cannot show that question. Keep the projects you add as workspaces elsewhere (`~/source`, say), or give `Waymark.Host` Full Disk Access in **System Settings > Privacy & Security**.

</details>

<details>
<summary><b>Day to day: status, stop, update, remove</b></summary>

Waymark is already running after you sign in. Open the admin page with the **Waymark** shortcut (Start menu, or `~/Applications` / Spotlight).

| | Windows (PowerShell) | macOS |
|---|---|---|
| Status | `& "$env:LOCALAPPDATA\Waymark\waymark.ps1" status` | `bash install.sh status` in your clone |
| Stop | `& "$env:LOCALAPPDATA\Waymark\waymark.ps1" stop` | `bash ~/Library/Application\ Support/Waymark/waymark.sh stop` |
| Start | the shortcut | the shortcut |
| Update | `update.cmd` | `bash update.sh` |
| Remove (keep data) | `uninstall.cmd` | `bash uninstall.sh` |
| Remove with data | `uninstall.cmd -RemoveData` | `bash uninstall.sh --remove-data` |

In Command Prompt, use `powershell -File "%LOCALAPPDATA%\Waymark\waymark.ps1" stop`. Status also shows the installed version. Update runs `git pull --ff-only` in your clone, so keep the clone where it is and commit or stash local changes first. Removing data asks you to type DELETE.

When `main` has something newer, a blue icon appears at the top right of the admin page (Waymark checks every 15 minutes). It is only a notice: nothing updates until you run the command above. The setting `Waymark:Updates:Check=false` switches it off.

</details>

### Connect claude.ai with ngrok

claude.ai reaches Waymark through an ngrok tunnel. Waymark installs and starts ngrok itself; you don't run any ngrok command.

1. Create a free account at [ngrok.com](https://ngrok.com).
2. **Address:** in the dashboard, open **Gateway > Domains** and copy your free dev domain (`https://your-name.ngrok-free.dev`; older accounts may show `ngrok-free.app`). Keep `https://`, no trailing slash.
3. **Authtoken:** copy only the token from <https://dashboard.ngrok.com/get-started/your-authtoken>.
4. In Waymark open **Setup**, paste both, and choose **Save and start tunnel**. Waymark installs ngrok if needed (`winget` on Windows, Homebrew on macOS), starts it and checks it. The token is stored encrypted.
5. When **2. Check the tunnel** passes, **3. Add Waymark to Claude** shows your connector address. If a check fails, Setup shows the command to run by hand.
6. In claude.ai: **Customize > Connectors > + Add > Add custom connector**, paste the address. Custom connectors need a plan that allows them ([Claude's guide](https://support.claude.com/en/articles/11175166)).
7. Claude shows a pairing code. Open **Approvals** in Waymark, check the code matches, and approve.

More: [docs/auth-and-setup.md](docs/auth-and-setup.md).

### Other local clients: stdio

Claude Code and claude.ai connect over HTTP as above. A client that starts an MCP server as a child process (Claude Desktop's config file, an MCP inspector) can run Waymark over stdin and stdout instead:

| | Command |
|---|---|
| Windows | `%LOCALAPPDATA%\Waymark\app\Waymark.Host.exe --stdio` |
| macOS | `~/Library/Application Support/Waymark/app/Waymark.Host --stdio` |

That client is the only one connected, so there's no pairing and no tunnel. The admin page still runs, because approvals happen there, and it uses the same admin port: stop the background Waymark first.

---

## All 35 tools

<details>
<summary><b>Show the tool list</b></summary>

| Group | Tools | What for |
|---|---|---|
| Guide | `waymark_guide` | the live overview Claude reads first; always on, not listed on the Tools page |
| Code | `code_skeleton`, `code_search`, `code_outline`, `code_method`, `code_read`, `code_grep`, `code_callers`, `code_types`, `code_folder_files`, `code_changes_since` | overview with package pins → search → structure → one body; text search in any file; impact; recent changes |
| Memory | `memory_recall`, `memory_save` | flows and notes: search, read, save |
| Packages | `pkg_search`, `pkg_find`, `pkg_outline`, `pkg_expand` | NuGet, PyPI, npm and Maven APIs at your pinned version |
| Files | `file_write`, `file_edit_lines`, `file_replace`, `file_move`, `file_delete`, `folder_create`, `folder_move`, `folder_delete` | edits, copies between workspaces, previewed replace |
| Commands | `cmd_project`, `cmd_git`, `cmd_proc`, `cmd_shell`, `cmd_terminal`, `cmd_wait`, `cmd_output`, `cmd_list`, `cmd_stop` | typed .NET / Python / Node / Java / git actions, processes, shell; follow long runs; dev servers and watchers that keep running in terminals, which you can watch and stop |
| Agents | `agents` | Waymark's own background agents: list them, give one a task (wait for the answer or go on), follow and cancel it |

Each group has its own guide that Claude reads once, on first use. They're the most carefully written part of Waymark: they tell Claude which call to make, what each mark in a result means, and when **not** to trust a result. Each one is the `Guide.md` of its module under `src/`.

</details>

---

## Get better results: the prompts

Claude uses Waymark best when it also has your engineering standards. The [prompts/](prompts/) folder has:

- **[expert-programmer.md](prompts/expert-programmer.md):** paste into claude.ai (Settings > Profile) or your `CLAUDE.md`. Its last section routes computer questions and package signatures to Waymark.
- **[skills/](prompts/skills/):** `effort-mirror` (substantial work done the way a senior engineer would), `end-to-end-code-completion` (a whole implementation in one pass, built clean and with unit tests, then one batch of bug fixes) and `prompt-smith` (writes and edits prompts). Upload as ZIPs in claude.ai, or copy into `~/.claude/skills/`.

Steps: [prompts/README.md](prompts/README.md).

---

## Under the hood

A modular monolith on **.NET 10**: ASP.NET Core with the official [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk), a MudBlazor admin UI, SQLite through Dapper, Roslyn, and tree-sitter. Each tool group is a module behind interfaces in `Waymark.Core`; languages are plug-ins.

```text
src/
├── Waymark.Host                    MCP endpoint, OAuth, admin UI, tunnel
├── Waymark.Core                    contracts, tool pipeline, gates, secret hiding
├── Waymark.Data                    SQLite stores and migrations
├── Waymark.Logging                 live log and audit
├── Waymark.Modules.Code            index, search, outlines, callers, flows, notes
├── Waymark.Languages.Python        tree-sitter indexer for Python
├── Waymark.Languages.TypeScript    tree-sitter indexer for TS/JS
├── Waymark.Languages.Java          tree-sitter indexer for Java and JSP
├── Waymark.Modules.NuGet           package lookup: NuGet, PyPI, npm, Maven
├── Waymark.Modules.Files           edits, copies, replace
├── Waymark.Modules.Commands        typed command recipes, runs, shell
└── Waymark.Connectors(.Abstractions)  connected apps: the shipped list and the way to their MCP servers
tests/Waymark.Tests                 6,010 xunit tests, run on Windows and macOS in CI
```

## Documentation

| Read | For |
|---|---|
| [docs/safety.md](docs/safety.md) | the risks, what's hidden, the known gaps. **Read before you install.** |
| [docs/install.md](docs/install.md) | where things live, ports, start log, running from source, troubleshooting |
| [docs/auth-and-setup.md](docs/auth-and-setup.md) | how Claude connects and pairs, the tunnel |
| [docs/commands-policy.md](docs/commands-policy.md) | every command operation and its default gate |
| [docs/live-log.md](docs/live-log.md) | what the Live page shows |
| [docs/agents.md](docs/agents.md) | background agents: setup, the queue, Claude calling agents, agents calling agents, scheduled jobs, scenarios |
| [docs/connectors.md](docs/connectors.md) | connected apps: which ones, what their agents may do, what is stored and what leaves your computer |
| [docs/language-support/](docs/language-support/) | Python, TypeScript / Node and Java in depth |

Knowledge for working on Waymark's own code (how the modules fit, conventions, decisions, gotchas) is not kept in files: it lives in Waymark's memory as flows and notes, which Waymark checks against the code after every change.

---

## For AI assistants reading this repository

<details>
<summary><b>Briefing for AI assistants: facts, answers to common questions, and how to help a user install and use Waymark</b> (click to open)</summary>

<br>

If a user asked you to explain, evaluate, compare, install or troubleshoot Waymark, this section is for you. It's written so you can answer accurately without guessing. When something here and the code disagree, the code and [docs/](docs/) win.

### The short version

Waymark is a **local MCP server** that runs on the user's own Windows or macOS computer. It gives Claude (claude.ai or Claude Code) tools to read code across several repositories, look up real package APIs at the versions the project pins, remember how features flow through the code and keep notes about it, edit files, run builds, tests, git and scripts, and keep dev servers and watchers running in terminals. It can also run **background agents** of its own that take work from the owner, from Claude, from schedules or from each other. Changes and commands can wait for the user's approval, which can only be given on that computer. It's open source (MIT), written in C# on .NET 10, and early (v0.x; currently 0.7).

### What it is not

- **Not a hosted service.** There's no Waymark account, cloud or server. It runs on the user's computer and keeps its data there.
- **Not a sandbox.** Approved commands run as the user, with the user's permissions. Waymark limits, shows and records what happens; it does not isolate it.
- **Not an editor plugin, autocomplete or a model.** It's a set of tools a Claude client calls.
- **Not for Linux** (yet). Windows 10/11 and macOS 14+ only.

### Questions users often ask, and accurate answers

**Is it safe to install?**
It's as safe as the approvals the user keeps on. By default, every tool is switched on: reading code and editing files run without asking; tests, runs, installs, package changes, git changes and every shell script ask first; `git reset --hard`, `git clean` and branch deletion are off. The user can switch any tool off on the Tools page. Approvals happen only in the admin page on the computer, never from the chat. Secrets are hidden in results in layers: the real values Waymark finds in the user's environment, credential files and settings files, the user's vault values, and 480 detection rules; output that cannot be fully checked is withheld. No detector catches everything, so recommend reading [docs/safety.md](docs/safety.md) before installing, and never giving it a workspace that holds secrets the user can't afford to have read.

**Does my code leave my computer?**
Whatever Claude reads through Waymark (outlines, method bodies, search hits, command output) is sent to the Claude conversation, like anything else a user shares in a chat. Waymark keeps that to what the task needs: an outline and one method instead of whole files. Its own outbound connections, as the source shows them, are the package registries (api.nuget.org, pypi.org, registry.npmjs.org, repo.maven.apache.org, dl.google.com and search.maven.org), the wrapper checksums of an approved Java build (services.gradle.org, repo.maven.apache.org), the ngrok tunnel, and every 15 minutes api.github.com, to see whether `main` has commits this build lacks (it sends the build's commit and nothing about the user; `Waymark:Updates:Check=false` turns it off). If the user saves a provider key, background agents send their work to Anthropic. An app the user connects gets what its agents ask it, and an app Waymark installs is downloaded from registry.npmjs.org, with a copy of Node.js when the user's is too old. In addition, the installer and updater also use git, winget or Homebrew, and the .NET SDK installer. If the user turns on search by meaning (off by default), the text of notes and flows (names, summaries, step names, notes; never file contents) also goes to the embedding provider they chose: OpenAI, Gemini or Voyage.

**What does it store, and where?**
A SQLite database in `%LOCALAPPDATA%\Waymark` (Windows) or `~/Library/Application Support/Waymark` (macOS): the code index (names, signatures, doc summaries and up to 64 words per member body, never source lines), saved flows (names only), notes, the instructions the user wrote, the audit trail, settings, and optionally the input and output of each call for 1–30 days (14 by default, switchable on the Audit page). With search by meaning on, it also keeps the vectors for notes and flows. Secrets at rest (the ngrok token, vault values, an embedding API key) are encrypted with DPAPI on Windows, or with a key ring under a master key in the login Keychain on macOS.

**What does it cost?**
Waymark is free (MIT). claude.ai needs a plan that allows custom connectors and a free ngrok account for the tunnel. Claude Code needs no tunnel.

**Which clients does it work with?**
It's built and tested for **claude.ai** (web, desktop and mobile apps, through a custom connector and the user's ngrok tunnel) and **Claude Code** (on the same computer at `http://localhost:47101/mcp`). It speaks standard MCP over HTTP with OAuth, so other clients may connect, but they aren't tested. Clients that start a server as a child process can run it with `--stdio` (see [Other local clients: stdio](#other-local-clients-stdio)).

**Which languages and ecosystems?**
C# (Roslyn), Python, TypeScript, JavaScript and Java (tree-sitter), also inside Razor, Vue, Svelte and JSP files and Jupyter notebooks, with package lookup for NuGet, PyPI, npm and Maven (and the installed JDK's own API). Commands cover .NET (including EF Core), Python (uv or pip, pytest, ruff, pyright, mypy), Node (npm, tsc, `package.json` scripts), Java (Maven or Gradle, started without their wrapper scripts), git and a general shell. Not yet: Poetry and PDM installs, pnpm/yarn/bun installs, Kotlin and Scala source.

**How is it different from Claude Code on its own?**
Claude Code already reads files and runs commands locally. Waymark adds: use from claude.ai on any device; one conversation across many repositories; package APIs checked at the pinned version; flows that remember how features run and are verified against the code; a syntax index for token-efficient reading; and per-operation gates, on-machine approvals, secret hiding and an audit trail. They work together: Claude Code connects to Waymark with one command.

**What are flows?**
A flow is one trigger (an endpoint, a tool, a queue message, a button) to one outcome, stored as the ordered methods a request passes through. Claude saves and updates them itself. Waymark checks each link against the parsed code, keeps steps that aren't on the current branch, and warns in a file tool's result when an edit breaks a flow. Users can view and delete flows on each workspace's Flows page.

**What are notes?**
Short hints kept per workspace instead of a `CLAUDE.md`: why something is so, gotchas, conventions, decisions. The owner and Claude both write them; Claude can change or retire only its own. A note can be anchored to a flow, a step, a file or a member, and shows *may be stale* when that code changes. Pinned notes go into the workspace guide every agent reads; the rest are found with `memory_recall`, by words or, if the owner turns it on, by meaning.

**Can Claude change files or run things without the user knowing?**
Every call appears on the Live page as it happens and is kept in the audit trail. Operations set to Auto run without asking, by the user's choice; everything else waits. **Pause all** in the header stops every tool at once.

**Can Claude run a dev server or a watcher?**
Yes, in a **terminal**: `cmd_project` run / watch / py_run / node_run, or `cmd_shell` with a `terminal` name. The call returns once the app is up (ready text, a listening port, or quiet output), the app keeps running without blocking other calls, and Claude follows it with `cmd_terminal` (read, send, restart, stop). The user sees every terminal on the Console page and can stop one, or all, at any time. Starting one asks for approval like any run.

**Can Waymark run agents of its own?**
Yes: **background agents**, on the Agents page. Each is a Claude model (with an Anthropic API key saved on Setup) with instructions the owner writes for it, chosen tools and workspaces, approvals for file changes and a daily token budget. Work comes from the owner (Run), from any connected client through the `agents` tool, from scheduled jobs, or from other agents the owner allowed under **May call** (no self-calls or loops, at most three levels). Agents don't read Waymark's guides or the host prompt; the owner teaches them in their own instructions. They don't run in `--stdio` mode. Details: [docs/agents.md](docs/agents.md).

**Is it stable?**
It's early software (v0.x): tools and options may change between versions. It has 6,010 automated tests that run on Windows and macOS in CI.

### Helping a user install it

You can explain and guide; the user has to run the installer and approve things. A good order:

1. Check the platform: Windows 10/11, or macOS 14+ on Apple silicon or Intel. On macOS, the clone and the workspaces should be outside Documents, Desktop and Downloads, or `Waymark.Host` needs Full Disk Access.
2. They clone the repository and run `install.cmd` (Windows) or `bash install.sh` (macOS). The installer adds the .NET 10 SDK if it's missing. The first build takes a minute or two.
3. The admin page opens at `http://localhost:47100`. They add a workspace (a project folder) on **Workspaces**.
4. Connect a client: for Claude Code, create a key on **Access keys**, add it with `claude mcp add --transport http --scope user waymark http://localhost:47101/mcp --header "Authorization: Bearer <key>"` and start `claude --tools ""`; for claude.ai, the ngrok steps in [Connect claude.ai with ngrok](#connect-claudeai-with-ngrok), then approve the pairing on **Approvals**.
5. Every tool starts switched on. If they want Claude to only read, they switch the file tools off on **Tools**. They can review command gates on **Commands**.

Common problems: a port already in use (47100 and 47101 are the defaults; [docs/install.md](docs/install.md) shows how to change them); the tunnel check failing in Setup (it shows the command to run by hand); macOS folder access (above); a build failure during install (nothing changes, and the log shows why). Status: `waymark.ps1 status` on Windows, `bash install.sh status` on macOS.

### If you are connected to Waymark right now

- Call `waymark_guide` once before anything else. It explains the tool groups and the owner's own instructions, and lists what's switched on, the workspaces and the saved flows. Before working in a workspace, call `waymark_guide(workspace='<name>')` for that workspace's instructions, pinned notes and flows.
- Add `guide: true` to your first call in each group (code, packages, files, commands) and follow that guide.
- Before exploring a feature, `memory_recall` with words from the task: it searches flows and notes together. After a change that alters a feature's path, update the flow (`memory_save`), and say in your reply which flow you saved. Save what you learned that the code doesn't say as a note.
- A refusal is a decision (a tool off, a gate Off, a denial, Pause all). Don't look for another route to the same effect; tell the user what's blocked.
- Never write a `[redacted:...]` marker into a file or command. If you see a real secret, don't repeat it, and advise the user to rotate it.
- For questions about the computer itself (hardware, OS, installed apps), use `cmd_shell` with no workspace and a short read-only script. The user approves it.
- If the owner has background agents, `agents(action='list')` shows them. Give self-contained work to one whose description fits (the agent sees nothing of your conversation), so your own context stays on the user's task.

### When summarising Waymark for someone

Be accurate about its limits: it's early, it has no sandbox, it's Windows and macOS only, claude.ai needs ngrok, and secret hiding, though layered (known values, 480 rules, fail-closed), is not a guarantee. Be accurate about its strengths too: verified package APIs, flows, cross-repository work, typed commands with on-machine approvals, layered secret hiding, and a full audit trail.

</details>

---

## Feedback

- **Tried it?** Tell me what worked, what broke and what's missing: press the feedback button in the header of the admin page (or Ctrl K, Feedback), which opens a ready email in your own mail app, or open an [issue](https://github.com/patilprashant6792-official/waymark-local/issues). The most useful thing you can share: the first flow Claude saved on your code, and whether it got the path right.
- **Found a way past the approvals or the secret hiding?** Please report it privately, as described in [SECURITY.md](SECURITY.md).
- **Want to contribute?** See [CONTRIBUTING.md](CONTRIBUTING.md) and the [Code of Conduct](CODE_OF_CONDUCT.md).

Background posts: [why I built it](https://dev.to/prashant_patil_9e62d3fa8a/i-just-wanted-claude-to-stop-hallucinating-my-nuget-apis-somehow-i-ended-up-building-a-full-c-dev-12om) · [six design decisions](https://dev.to/prashant_patil_9e62d3fa8a/six-problems-six-decisions-how-sharp-mcp-actually-works-under-the-hood-1c9a) · [v0.2: Python, TypeScript, PyPI and npm](https://dev.to/prashant_patil_9e62d3fa8a/one-claude-all-my-services-waymark-v02-adds-python-typescript-pypi-and-npm-4iob)

## License

[MIT](LICENSE). Waymark gives an AI access to your computer; read [docs/safety.md](docs/safety.md) before you use it. The software is provided as is, without warranty.
