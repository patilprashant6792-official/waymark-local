<p align="center">
  <img src="src/Waymark.Host/wwwroot/brand/waymark-logo.svg" alt="Waymark logo" width="96" height="96">
</p>

<h1 align="center">Waymark</h1>

<p align="center">
  <b>Give Claude your real codebase, not a guess of it.</b><br>
  Verified package APIs, a memory of how your code flows, and commands that wait for you.<br>
  Straight from claude.ai, on any device, to your own Windows or Mac. Claude Code works too.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/license-MIT-blue" alt="License: MIT">
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20macOS-0078D4" alt="Platform: Windows | macOS">
  <img src="https://img.shields.io/badge/.NET-10-512BD4" alt=".NET 10">
  <img src="https://img.shields.io/badge/MCP-server-black" alt="MCP server">
  <img src="https://img.shields.io/badge/status-v1.2-brightgreen" alt="Status: v1.2">
  <a href="https://mcpservers.org/servers/patilprashant6792-official/waymark-local"><img src="https://mcpservers.org/badge.svg" alt="Listed on mcpservers.org"></a>
  <a href="https://glama.ai/mcp/servers/patilprashant6792-official/waymark-local"><img src="https://glama.ai/mcp/servers/patilprashant6792-official/waymark-local/badges/score.svg" alt="patilprashant6792-official/waymark-local MCP server"></a>
  <a href="https://mcptoplist.com/server/io.github.patilprashant6792-official%2Fwaymark-local"><img src="https://mcptoplist.com/badge/io.github.patilprashant6792-official%2Fwaymark-local.svg" alt="MCP Toplist: Top 5% of 244,355"></a>
  <a href="https://deepwiki.com/patilprashant6792-official/waymark-local"><img src="https://img.shields.io/badge/Ask-DeepWiki-0B66C3" alt="Ask DeepWiki"></a>
</p>

<p align="center">
  <a href="#a-day-with-waymark">A day with it</a> ·
  <a href="#what-changes">What changes</a> ·
  <a href="#install-in-four-steps">Install</a> ·
  <a href="#you-stay-in-charge">Safety</a> ·
  <a href="docs/">Docs</a>
</p>

---

## Claude is the best developer you have ever worked with. On its first day. Every day.

It has never seen your project. It half remembers your libraries. And it cannot touch your computer, so you do the typing: run this, paste that, explain it all again tomorrow.

**Waymark is day two.**

It is a free, open-source program that runs on your own computer and gives Claude three things it never had: a **memory** of your code that keeps itself true, the **real packages** your project uses, and **hands on your machine**, with your finger on the Approve button.

Then it goes further. Claude gets a **team of agents** that reports back to you, a **browser**, live documentation, and every **tool you ever wrote for yourself**, all behind one chat.

**And you stay in claude.ai.** In the browser, in the desktop app or on your phone: a free ngrok tunnel, which Waymark sets up and runs, connects the Claude you already use to your own computer. Claude Code works too.
<p align="center">
  <img src="docs/images/admin-home.jpg" alt="Waymark's Home page: a test run and an agent pinned under Working now, a request waiting with Deny and Approve, and every call below as it happens" width="100%">
</p>
<p align="center"><sub>Waymark while it was building this README: a test run, an agent at work, and a request that waits for a yes.</sub></p>

### What you stop doing

- Explaining your project at the start of every chat.
- Copying errors out of a terminal and into a chat window.
- Fixing calls to methods that never existed.
- Opening one chat per repository.
- Opening twelve tools to answer one question.
- Writing the same rules into every prompt.

> [!WARNING]
> Waymark gives an AI real access to your computer. There is no sandbox: what you approve runs as you. Read [You stay in charge](#you-stay-in-charge) before you install.

---

## A day with Waymark

One bug, start to finish. An example, using only what ships today.

| | |
|---|---|
| **09:10** | **A new chat, and no introduction.** You ask why an order is sometimes charged twice. Claude does not search the repository. It recalls the checkout path it saved three weeks ago, sees that one step changed since, and reads that one method. |
| **09:14** | **No invented API.** The fix needs a retry option of your HTTP library. Claude opens the exact version in your lock file. The option it had in mind arrived one major version later, so it uses the one you really have. |
| **09:20** | **It runs its own code.** Claude edits, builds, and asks to run the tests. A card appears on your screen and you press **Approve**. Two tests fail. It reads them, fixes the cause, and runs them again. |
| **09:26** | **A second pair of eyes.** Claude asks to run a cleanup script you do not quite follow. You press **Check this script**: an agent reads it, says what it does, and whether that matches the reason Claude gave. Then you decide. |
| **09:31** | **It looks at the page.** Claude asks its browser agent to click through checkout on `localhost`. The answer comes back in three lines, not three thousand lines of HTML. |
| **09:35** | **You say why, once.** *"Never retry a payment without an idempotency key."* That sentence becomes a note on the payment step. Every future chat that goes near it will know. |
| **10:15** | **Your own tool joins in.** *"What is staging missing compared to dev?"* The small migration checker you wrote last month answers: two migrations and an index. Claude tells you which one must run first. |
| **13:00** | **You are at lunch.** One agent reviews the morning's changes. Another notices that a rename moved two remembered steps, and repairs the memory. The one question only you can answer waits on the wall. |
| **Tomorrow** | **New chat. Nobody explains anything.** |

### How it fits together

<p align="center">
  <img src="docs/images/session-flow.svg" alt="How a session flows: Claude on claude.ai (through your ngrok tunnel) or Claude Code (on localhost) calls Waymark on your computer. Each call passes pairing, Pause all, the tool switch and its Off, Ask or Auto gate; Ask waits for your approval on this computer. Calls reach code, memory, packages, files, commands and agents. The agents give each connected app an agent of its own: apps on your computer, services over the internet, and tools you built. Every result has secrets hidden, is recorded and shown live, then goes back to Claude." width="100%">
</p>

---

## What changes

### 1. It remembers, and the memory keeps itself true

Most AI memory is a text file that slowly becomes wrong. Waymark's memory is checked against your code after every change, whoever made it: Claude, you in your editor, or a `git pull`.

```mermaid
flowchart LR
    A["Builds<br/>Claude saves how a feature<br/>runs while working on it"] --> B["Checks<br/>every step is compared<br/>with the code"]
    B --> C["Heals<br/>a step that only moved<br/>is fixed by itself"]
    C --> D["Repairs<br/>the rest waits in a queue<br/>for the next agent"]
    D --> E["Spreads<br/>a finding reaches every<br/>feature it matters to"]
    E --> F["Refines<br/>stale notes are rewritten<br/>or retired"]
    F --> A
    F ~~~ room["&emsp;&emsp;&emsp;&emsp;"]
    %% Empty box: keeps GitHub's zoom buttons off the last step.
    style room fill:none,stroke:none
```

It holds two things:

- **Flows** are how a feature runs: from the button or the endpoint to the result, as the methods it passes through. One question brings back the whole path. Break a step, and Claude is told in the same reply.
- **Notes** are what code cannot say: why it is like this, what went wrong last time, what you decided and what you turned down. Each note is tied to the exact step or file, and is marked *may be stale* when that code changes.

What that means for you:

- **Day 1 and day 100 start the same way:** already knowing.
- **Your decisions outlive the chat.** The reason you gave in March is there in June.
- **So do your todos.** Park an idea as a todo, and a new chat can pick it up by name.
- **"Where else must this change?"** has an answer before the first edit.
- **Branches are safe.** A step that is missing on this branch is kept for the branch that has it.
- **It stays with you.** The memory is on your computer, stores names and never code, and needs no commit.

Claude keeps all of this by itself as it works. Switch on the built-in agents and it goes on without you: `wm-cartographer` maps a new project and works out everything a change must reach, and `wm-memory-steward` writes down your decisions and keeps the notes true.

<p align="center">
  <img src="docs/images/admin-flows.jpg" alt="The Flows page of Waymark's own workspace: 176 flows, checked against the code, with one opened to its steps" width="100%">
</p>

> **Waymark is built with Waymark.** This is its own memory: almost 200 flows and more than 500 notes. That is how a change made today still respects a decision from last month.

### 2. It knows your packages as they are

A model knows the most popular version of a library. You use version 4.2.1.

Waymark opens the real package, at the version your project pins, from **NuGet, PyPI, npm or Maven**, and shows Claude the true signatures and the docs that ship inside it. If a member is not in there, it does not exist, and Claude stops writing it.

- No more code that was never going to compile.
- No more answers for the wrong major version.
- Upgrade questions get real answers: *"what breaks if we move to version 5?"*
- Nothing is installed or run to find out.

### 3. It does the work on your machine

Ask for the result, not for instructions.

| You say | What happens |
|---|---|
| *Fix the failing build.* | Claude builds, reads the errors, edits, and builds again until it is clean. |
| *Start the app and check the login page.* | The app starts in a terminal that keeps running. Claude notices if it crashes. |
| *What is using port 3000? Why is my laptop slow? Open last week's log.* | Your whole computer, not only your code. |
| *Copy this module into the other repo.* | Moved on disk, with renames, not retyped word by word. |
| *Rename this across the project.* | Every match is listed first. Then it changes all of them or none. |

.NET, Python, Node, Java and git have typed actions that Waymark understands and checks. A shell covers everything else.

From claude.ai this works on your phone too: ask from the sofa, and the work happens on your computer. Approving stays on the computer. Leaving a long build or test run behind? Claude asks whether to keep the computer awake until it is done.

### 4. It has a team, and the team reports to you

Waymark runs agents of its own in the background. Each is a Claude model you choose, often a cheaper one, with its own instructions, tools and daily token limit.

- **One wall, not twelve logs.** Open **Base camp**. A question only you can decide stands there once, however many agents asked it, and your answer goes straight back to work. Runs that made a difference are there too, and you can comment on them.
- **Only news gets through.** You say what each agent should tell you about. `wm-herald` merges repeats and keeps routine reports off, and shows you what it held back.
- **It grows for the job.** When no agent fits, Claude can make up to five for one piece of work, after you said yes once. They answer, and an hour after their last work they are gone. One was good? Press **Keep**.
- **They hold conversations.** Claude asks one, reads the answer, and asks for what is missing. The agent remembers everything it already read.
- **They ask each other.** One splits a job, hands out the parts, waits, and writes a single report.
- **They keep hours.** Every weekday at eight, or every thirty minutes, whether a chat is open or not.
- **They keep your chat small.** An agent reads fifty files and hands back five sentences. Your chat pays for the five sentences.
- **You see what they cost, in dollars.** This month on the wall, day by day under **Stats**, and beside every run, with prices read live from Anthropic. So you know what one useful answer costs you, and what the same work would cost on another model.
- **You can watch them.** A live timeline shows what is done, who works now and what comes next, and the trail shows everything they did since you were last there. The header says how many work now; one click shows who and where, one more opens the run.

<p align="center">
  <img src="docs/images/admin-agents.jpg" alt="Your team in Base camp: Waymark's own agents, your agents and the agents of connected apps, each with what it is for, what it does now and its tokens today" width="100%">
</p>

### 5. It gets a browser, live docs and web search, with nothing to sign up for

One click each. No account and no API key for the app.

| On your computer | Over the internet |
|---|---|
| Playwright, Chrome DevTools, phones and simulators, Angular, Primer | Context7, Microsoft Learn, MDN, DeepWiki, code search across GitHub (Grep), web search (Exa), Hugging Face, and the docs of OpenAI, Cloudflare, Svelte, Astro and Bun |

Here is the clever part. Normally every app you connect loads its whole tool list into your chat, and it stays there. In Waymark **each app gets an agent of its own**. Claude sees one tool, asks the agent in plain words, and never carries the rest.

Connect all seventeen. Your chat still carries one tool.

<p align="center">
  <img src="docs/images/admin-connectors.jpg" alt="The Connectors page: apps that run on this computer, open services on the internet, and Another app, by address, also on this computer" width="100%">
</p>

Agents only look, until you allow them to click or change something. Apps with a sign-in are planned.

*Agents, including those of connected apps, run on your own Anthropic API key. Everything else in Waymark works without one.*

### 6. It runs the tools you built yourself

Every developer has them. The script that compares two databases. The one that checks a release. The one only you know how to run. You wrote them to save time, and now there are twelve, each with its own window and its own flags.

Turn one into a small local MCP server and connect it to Waymark. From then on, you just ask.

> **You:** What is staging missing compared to dev?
>
> **Claude:** Two migrations and one index. `0042_add_refunds` has to run before `0043`, because it creates the table that one changes. Shall I write the rollback for both?

The function behind it can be the one you already have:

```csharp
[McpServerTool(Name = "migration_diff", ReadOnly = true)]
[Description("Compares the migrations of two environments and lists what is missing.")]
public Task<string> MigrationDiff(string from, string to) => _checker.CompareAsync(from, to);
```

Run it on your computer, in any language that has an MCP library. In Waymark choose **Connectors > Add an app > Another app**, give its address, such as `http://localhost:5200/mcp`, and one line on what it is for. Done.

- **One Claude runs them all.** It picks the right tool by its purpose and joins the answer with your code: the diff comes from your app, the fix lands in your repository.
- **Add as many as you like.** Each gets its own agent, so your chat still sees a single tool.
- **Put it on a schedule.** The same check can run every morning, before you ask.
- **It looks before it touches.** A tool that changes something stays off until you allow it, and then each change waits for you.

*Your app speaks MCP over HTTP and is started by you, or by Claude in a Waymark terminal. What it returns goes to the model that runs its agent, so return the difference, not the data.* [More](docs/connectors.md#another-app)

### 7. It works on any project

Give Waymark any folder: reading, searching, editing, notes, git, and any build or test command your computer can run.

For **C#, Java, Python, and JavaScript / TypeScript** it also understands the code. Claude reads an outline and then one method instead of a 2,000-line file, asks who calls it before changing it, and remembers flows. Razor, Vue, Svelte, JSP and Jupyter notebooks are included.

So a Go or Rust project works today. It only costs Claude more reading. (Go, Rust, PHP, Dart and Swift files are allowed once per workspace, under **Access rules**.)

### 8. It follows your rules, said once

Write how you like things done: once for everything, and once per project. Every Claude that connects gets it before it starts. *"Tests are mandatory." "Never edit an old migration." "Update the changelog before a push."*

You will not type it again.

---

## Install in four steps

**1. Install Waymark.** You need Windows 10 or 11, or macOS 14 or later, and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
dotnet tool install -g Waymark.Local
waymark install
```

**Mac says `command not found: waymark`?** Your terminal does not look in .NET's tools folder yet. Run this once, then `waymark install` again:

```bash
echo 'export PATH="$PATH:$HOME/.dotnet/tools"' >> ~/.zprofile && source ~/.zprofile
```

On Windows, open a new terminal instead.

Keep your projects outside Documents, Desktop and Downloads on a Mac ([why](docs/install.md#troubleshooting-1)).

<details>
<summary><b>Rather build it yourself?</b> Clone it. The script brings what it needs, the SDK too.</summary>

Windows:

```powershell
git clone https://github.com/patilprashant6792-official/waymark-local.git
cd waymark-local
install.cmd
```

macOS, Apple silicon or Intel. Keep the clone outside Documents, Desktop and Downloads too:

```bash
mkdir -p ~/source && cd ~/source
git clone https://github.com/patilprashant6792-official/waymark-local.git
cd waymark-local
bash install.sh
```

</details>

**2. Add a project.** The admin page opens at <http://localhost:47100>. On **Workspaces**, add the folders Claude may work in.

**3. Connect claude.ai.** Once, and it works on the web, in the desktop app and on your phone. claude.ai reaches your computer through a free [ngrok](https://ngrok.com) tunnel. Waymark installs ngrok and runs it for you, so there is no ngrok command to type.

1. Create a free account at [ngrok.com](https://ngrok.com).
2. **Address:** in the ngrok dashboard, open **Gateway > Domains** and copy your free dev domain (`https://your-name.ngrok-free.dev`). Keep `https://`, no trailing slash.
3. **Authtoken:** copy it from <https://dashboard.ngrok.com/get-started/your-authtoken>.
4. In Waymark open **Setup**, paste both, and choose **Save and start tunnel**. When the check passes, Setup shows your connector address.
5. In claude.ai open **Customize > Connectors > + Add > Add custom connector** and paste that address. Your plan must allow custom connectors ([Claude's guide](https://support.claude.com/en/articles/11175166)).
6. Claude shows a pairing code. In Waymark open **Approvals**, check that the code matches, and approve. Done.

Only Claude's connection goes through the tunnel. The admin page, where you approve, never does. [How it works](docs/auth-and-setup.md)

<details>
<summary><b>Using Claude Code instead?</b> It needs no tunnel.</summary>

Create a key on **Access keys**, then run:

```bash
claude mcp add --transport http --scope user waymark http://localhost:47101/mcp --header "Authorization: Bearer <key>"
```

Start it with `claude --tools ""` and all of its work goes through Waymark.

Claude Desktop on its own, or another client that can only start a program? It uses [`waymark mcp`](docs/auth-and-setup.md#other-local-clients-waymark-mcp).

</details>

**4. Give Claude the prompts.** Please do not skip this one. Waymark gives Claude the hands. The prompts give it the habits: look in the memory first, check an API before using it, build and test before saying "done". In Waymark open **Setup > Prompts for Claude**:

| What | Where it goes |
|---|---|
| **Copy the prompt**: how a careful senior engineer works ([read it](prompts/expert-programmer.md)) | claude.ai: **Settings > Your Claude > Instructions**. Claude Code: `~/.claude/CLAUDE.md` |
| **Download** the [three skills](prompts/skills/): deep work, whole features in one pass, better prompts | claude.ai: upload each ZIP as a skill. Claude Code: unzip into `~/.claude/skills/` |
| Your project's own rules | Waymark: the workspace's **Instructions** tab |

An update can change them. A blue icon in Waymark's header then tells you to copy the new ones. [More about them](prompts/README.md)

**Then say something like:**

> *Map how login works in this project, and remember it.*
>
> *Which of our packages are outdated, and what would break if we updated them?*
>
> *Start the app, open it in the browser, and tell me what looks wrong.*

---

## You stay in charge

<table>
  <tr>
    <td width="50%"><img src="docs/images/admin-approvals.jpg" alt="The bell open on Base camp: one request waiting, with its reason, its script, and Details, Deny and Approve"></td>
    <td width="50%"><img src="docs/images/admin-secrets-hidden.jpg" alt="Stats: how many secrets were hidden before reaching the AI, by kind and by source"></td>
  </tr>
  <tr>
    <td><b>On any page.</b> A request pops up and waits in the bell: why, what exactly, and your choice.</td>
    <td><b>Secrets hidden.</b> What was caught before it reached Claude. Kinds and counts, never a value.</td>
  </tr>
</table>

Everything Claude does shows on your screen as it happens, and the risky part waits for you.

| | |
|---|---|
| **Runs without asking** | Reading, searching, editing files in your workspaces, building, and reading git. Switch any tool off on **Tools**, editing included. |
| **Waits for you** | Tests, running apps, installs, git changes, and every shell script, which you can edit before you approve it. Each kind can be Off, Ask or Auto. |
| **Helps you decide** | **Check this script**: an agent with no tools at all reads a shell script, says whether it looks safe, and whether it does what Claude said it would. It only advises. |
| **Only this computer can say yes** | Claude cannot approve anything. Nobody can through the tunnel. |
| **Secrets are hidden** | Before a result leaves: the real values found in your environment and credential files, plus 480 known patterns. What cannot be checked is not sent. |
| **Everything is recorded** | Every call, for 90 days. Its full input and output, for 10. |
| **One button stops it all** | **Pause all**, in the header of every page. |

**What leaves your computer.** What Claude reads through Waymark goes to your Claude chat, like anything you paste there. If you add an API key, agents send their work to Anthropic, and a connected app gets the questions its agents ask. If you turn on search by meaning, the text of your notes and flows goes to the provider you pick, never your files. Waymark itself contacts package registries, ngrok if you use it, GitHub or nuget.org to check for updates, and Anthropic's public price list (models.dev when that fails) to say what your agents cost. There is no Waymark account and no Waymark server.

**What stays.** One database on your computer: names and signatures from your code, the memory, and the record of what happened.

No safeguard is a guarantee. Read [docs/safety.md](docs/safety.md) for the known gaps, and do not add a folder whose secrets you cannot afford to have read.

---

## Good to know

**I already use Claude Code. Why this?**
Keep it. They work together. Waymark adds a memory that is checked against the code, packages at your pinned version, all your repositories in one chat, agents that go on after the chat ends, your own tools, and the same setup from claude.ai and your phone.

**What does it cost?**
Waymark is free under the [MIT License](LICENSE). claude.ai needs a plan that allows custom connectors and a free ngrok account. An Anthropic API key is needed only for background agents and connected apps; everything else works without one.

**Does it run on Linux?**
Not yet. Windows and macOS.

**Is it stable?**
Yes, since 1.0. Its commands, settings and tool names keep working throughout 1.x, and an update keeps your data. A change that breaks something waits for 2.0 and is named in the [changelog](CHANGELOG.md). It has 7,264 automated tests and is tested on Windows and macOS.

**How does it work inside?**
[Ask DeepWiki](https://deepwiki.com/patilprashant6792-official/waymark-local) about the architecture, or read the [docs](docs/): [install and update](docs/install.md) · [connecting](docs/auth-and-setup.md) · [safety](docs/safety.md) · [commands](docs/commands-policy.md) · [agents](docs/agents.md) · [connectors](docs/connectors.md) · [languages](docs/language-support/) · [the NuGet package](docs/packaging.md) · [what changed](CHANGELOG.md)

<details>
<summary><b>All 35 tools</b></summary>

| Group | Tools |
|---|---|
| Guide | `waymark_guide` |
| Code | `code_skeleton`, `code_search`, `code_outline`, `code_method`, `code_read`, `code_grep`, `code_callers`, `code_types`, `code_folder_files`, `code_changes_since` |
| Memory | `memory_recall`, `memory_save` |
| Packages | `pkg_search`, `pkg_find`, `pkg_outline`, `pkg_expand` |
| Files | `file_write`, `file_edit_lines`, `file_replace`, `file_move`, `file_delete`, `folder_create`, `folder_move`, `folder_delete` |
| Commands | `cmd_project`, `cmd_git`, `cmd_proc`, `cmd_shell`, `cmd_terminal`, `cmd_wait`, `cmd_output`, `cmd_list`, `cmd_stop` |
| Agents | `agents` |

</details>

---

<p align="center">
  <b>Claude already knows how to write code. Waymark lets it know yours.</b>
</p>

<p align="center">
  Found a bug or have an idea? <a href="https://github.com/patilprashant6792-official/waymark-local/issues">Open an issue</a>. Want to help? <a href="CONTRIBUTING.md">Start here</a>.
</p>
