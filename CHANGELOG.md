# What changed

## Next

- **What your agents cost, in dollars.** The wall shows what they cost this month, or on the days you pick, and where it went. **Stats** has it day by day, by agent, by model and by kind of token, with what a useful run costs you. Every run, every agent and every request to create one says its cost too, and **Model and limits** shows what the same work would have cost on another model. Prices are read live from Anthropic's own list, and each run keeps the price it ran at. What ran before is worked out from its tokens and says **about**. See [docs/agents.md](docs/agents.md#what-your-agents-cost).
- **The team at a glance, however large.** Under **Base camp > Team** every agent is one mark, in the colour of its group: from Waymark, yours, for your connectors, or temporary. Below is a list that puts those who need you first, with the details of one beside it. Tick several to switch them, or to give them a model or a daily budget, in one go. See [docs/agents.md](docs/agents.md#base-camp).
- **From the header to the agent at work.** The line that says how many agents work now opens the team with just those, and a click on a working one opens its run, live.
- **Claude and your agents, one click apart.** Home and Base camp share a switch at the top left. Each half says what happens there now, so you see from one page when the other wants you. Press **B** to go across and back.
- **The wall reads like a feed.** One column of posts with faces, "3 h ago" and the run attached, and your talk with an agent as bubbles below. Faces on top show who works, who has something new and who waits for you. A box on top gives the team work, and what happens now and next stays beside the feed while you scroll.
- **Wall, Team, Trail.** The sides of Base camp now stand in the order you need them: what is new, who it is from, and every run.
- **Settings in tabs.** An agent's settings start with one sentence that says what it is set to, and have a tab for each part. Nothing is lost when you change the tab, and a bar names what is not saved. Agents of your connected apps have their permissions right there.
- **Every model your key can use**, read live from Anthropic, with its size and a mark when it will be retired. It was three names before the key was tested.
- **A limit you can judge.** A chart of the last 7 days shows which days the daily limit would have cut short, and the limit says about how many dollars it is. It still counts tokens.
- **Hand-offs by search.** Type a name or what an agent does; the chosen ones stand below.
- **Your rules for the wall** have a link on the wall itself. You could always change them, but they were hard to find.
- **An approval card that fits the window.** However long a script is, **Deny** and **Approve** stay in view and the script scrolls in the space between. The details are one line, and a verdict that says *Looks safe*, for a reason that matches, is folded to one sentence. Any other verdict shows at once what it rests on. See [docs/agents.md](docs/agents.md#checking-a-script-before-you-approve).
- **Fixed:** the page of a connected app said each change waits for you even when you had set its tools to run at once.
- **Fixed:** **Esc** closes the megaphone's list again. Before, only keys without a shortcut of their own did, such as an arrow key.

## 1.2

**Your agents now work like a team.** They report to you, ask only what you alone can decide, hire help when a job needs it, and read a script for you before you approve it.

- **Base camp: your agents report to you.** The Agents page has a new name and opens on a **wall**. Each question an agent has for you stands there once, however many runs asked it, with how often and by whom. Answer it, and the agent that asked goes on; whoever asks the same later is told your answer. An agent hands in an update when its work is done, and you can comment on what stands there: the agent answers under your comment. **Settle all** closes every open question at once, and one you leave alone closes by itself 30 days after it was last asked. The megaphone in the header turns yellow when something is new; press it or **W** for a short list. See [docs/agents.md](docs/agents.md#base-camp).
- **Claude can create agents.** For work no agent of yours fits, it asks once for up to five temporary agents with their first tasks. They are deleted with all they did when they were idle for an hour, unless you press **Keep**. It can also ask for permanent agents, for agents of your connected apps, and for a change to an agent, which you see as before and after. You set what it may do, and whether it asks, under **Base camp > Team > What Claude may do**. See [docs/agents.md](docs/agents.md#agents-that-claude-creates).
- **Check a script before you approve it.** The approval card of a shell script has a new button, **Check this script**. `wm-script-checker` reads the script and says what it does and whether it looks safe, with the commands that made it say so. It also compares the script with the reason Claude gave for it: a reason that matches is a good sign, and a script whose reason does not match is never called safe. It has no tools, so nothing in a script can make it act; it only advises, and Approve and Deny stay yours. "Could not tell" is one of its answers. See [docs/agents.md](docs/agents.md#checking-a-script-before-you-approve).
- **See your team at work, live.** A timeline on top of the wall shows what is done, who works now and on what, and what comes next. Each run is a small pile of stones, one stone for each call, so a long, a short or a failed run is seen at a glance; one with a report leads to it.
- **Signal, not noise.** `wm-herald`, a new built-in agent, merges questions that are the same, weighs each update against the last reports and keeps routine ones off the wall. You see what it held back and why, and can correct it. Points your agents left for you before are merged into the wall by it.
- **You say what is news.** Each agent has a field **What should it tell you about?**, so its reports read like a colleague's update and not like a log. News that names files, lines or note numbers goes back to the agent to be said in plain words. See [docs/agents.md](docs/agents.md#what-it-should-tell-you-about).
- **Todos in a workspace's memory.** A note can now be of kind `todo`: something still to build or do. Open todos are listed by title in the workspace guide, so "pick up the todos" starts from them, and a todo is done when its note is retired. The Notes page shows the kind with its own colour, and an import from CLAUDE.md reads `TODO:` lines as todos.
- **Long work, and the computer stays awake.** Before a long build or test run that you will not watch, Claude now asks once whether to keep the computer awake until it is done. It changes no setting.
- **The trail shows everything your agents did** since your last visit, the newest on top. The cards are one click away under **Team**.
- **Quiet checks stay quiet.** Runs that changed nothing and found nothing share one line. One that changed something, if only a note, is always shown and reported.
- **Enter sends** in an agent's chat, and Shift+Enter starts a new line. The list of its conversations can be hidden.
- **Versions of an agent's settings.** Go back to what an agent was before a change. Its budget and whether it asks before file changes stay as you set them.

**Sturdier**

- **Budgets count everything.** What a run spent before Waymark restarted counts for its day, and the day's total no longer shrinks when an agent is deleted.
- **What you change holds for work that already waits.** A task for a workspace you took away from its agent, or switched off, ends with that reason instead of starting there. A task stopped in its very first moment stays stopped.
- **Conversations belong to the agent, not to its name.** A renamed agent goes on with its own, and a new agent with an old name does not get the earlier one's.
- **The number of a deleted agent is never used again**, so an agent that was allowed to call it cannot reach a newer one by mistake.
- **An open chat keeps working after an update.** It still has the old description of a tool and can send a list or a number as text; Waymark now reads it.

**Upgrading from 1.1**

- Run `waymark update`. Your data stays: the database is upgraded on the first start, after a copy of it is saved in the `backups` folder.
- `wm-herald` and `wm-script-checker` are new and start switched off, so they spend nothing until you say so. Switch on the herald under **Base camp > Team**, and the checker right on a script's approval card. **Start the team** switches on every built-in agent.

## 1.1

- **Prompts on the Setup page.** Copy the main prompt with one button and download each skill as a ZIP that claude.ai takes as it is. They are built into Waymark, so you need no clone. When an update changes one you have, the blue icon in the header takes you to the new version.
- **The update notice fits a package.** Its second step no longer sends you to look for files. In a clone it also shows how to switch to the package, so the next update is just `waymark update`.
- **A clone updates from release to release.** `main` now moves only when a version is published, so the update notice and the update command bring releases, not work in progress. New work collects on `develop`.

## 1.0

- **Install without cloning.** `dotnet tool install -g Waymark.Local`, then `waymark install`. The same command updates, starts, stops and removes Waymark, and it can take over from a clone without losing data. See [docs/install.md](docs/install.md#install-from-nuget).
- **`waymark mcp` for clients that can only start a program**, such as Claude Desktop: they share the Waymark that already runs, with an access key.
- **`--stdio` works from any folder.** It finds its settings and pages beside the program, wherever the client starts it.
- **One line for each piece of work on Home.** A conversation with an agent is one line, however often it is asked more. Open it to read the whole conversation.
- **Work that is still going stays on top.** A test run, a build or an agent is pinned under **Working now** until it ends, however many calls come after it.
- **What an agent calls is under its own work**, not mixed into your list. What waits for your approval still shows on Home.
- **Longer answers.** An agent's answer has no length limit of its own any more: it writes what the question needs, and it reaches Claude whole, up to 50,000 characters. The **Max output tokens** setting is gone.
- **An agent keeps what it read when a turn ends early.** After a time limit or a failed connection, the next question goes on from there instead of looking everything up again.
- **A new README**, with the version history here.

## 0.7

- **Connectors: an agent for each app.** Give Claude a real browser, a phone simulator or current documentation with one click, without an account, key or sign-in for the app. Each app gets an agent of its own, or several, that only look unless you allow changes. See [docs/connectors.md](docs/connectors.md).
- **Agents at work, live on Home.** The Agents tab shows which agent is running, what it was asked and what it does now. Open its line to follow it call by call, up to its answer.
- **An update notice.** When `main` has something your copy doesn't, a blue icon appears at the top right of the admin page within about 15 minutes. Nothing installs by itself: a click shows the command for your system, and which prompts and skills to copy into your Claude again.
- **Agents hold conversations.** You and Claude can ask an agent follow-up questions, and it remembers what it was told and what it read. The history is saved encrypted and kept for 7 days after its last use.
- **A new Agents page.** Agents are shown as cards with a search over them and their work, and each agent has a live chat where every tool call opens to its full input and output.
- **Memory agents work as a team.** One reads code and writes flows, the other writes notes. Claude hands them the decisions you make in a chat, so the reasons are there for the next one.

## 0.6

- **Background agents that work together.** Waymark runs its own Claude agents on your computer, each with its own model, instructions, tools, workspaces and token budget. They take work from you, from Claude in a chat (the new `agents` tool), from a schedule, or **from each other**: an orchestrator splits a task, hands the parts to the agents it may call, waits for their answers and reports back, all set up with prompts. One priority queue, scheduled jobs (cron in your time zone, or every N minutes), live transcripts, and every call in the audit trail. See [docs/agents.md](docs/agents.md).
- **Token-lean results.** `code_grep` and `code_callers` take `countOnly` for counts per file or member without the lines; `code_read` of a large code file returns its outline unless you ask for the whole file; command, terminal and output reports are shorter.
- **The installer sets up NuGet and ngrok:** it makes sure nuget.org is an enabled NuGet package source (adding or enabling it when nuget.org answers, so a company mirror is left alone), and installs ngrok with winget or Homebrew when it's missing. An ngrok failure only warns.
- **Claude Code setup in three steps** on **Setup**: an access key, `claude mcp add --scope user` with an `Authorization: Bearer` header, and `claude --tools ""` so every read, edit, build and test goes through Waymark.
- **Export and import ask instead of refusing** when a bundle holds text that looks like a secret: a dialog names the kinds and counts found (never values), and a confirmed export is audited.

## 0.5

- **Java.** The code tools read `.java` and JSP pages (outlines, callers, flows, Lombok and record members), the package tools read Maven libraries and the installed JDK at the version your build pins, and `java_*` commands build, test, lint, format and run Maven and Gradle projects.
- **More files in the code index:** Razor and `.cshtml`, Vue and Svelte components, and Jupyter notebooks.
- **Secret redaction v2:** the real values found in your environment and credential files, 480 detection rules, and output that cannot be fully checked is withheld.
- **Self-healing memory:** flows and notes are re-checked after every change, a step that only moved is fixed by itself, and the rest waits in a repair queue for the next agent.
- **Approvals on every page:** a header bell, pop-up cards and a details dialog, so a request never waits unseen.
- **A live Home line** of every tool call from the moment it arrives, colour-coded by tool family, with Stop on running commands, and redesigned Flows, Notes and Tools pages.

## 0.4

- **Terminals** for apps that keep running: dev servers, watchers and tunnels start in a named terminal, report when they're up, and no longer block Waymark. Claude reads, types into, restarts and stops them; you watch and stop them on **Console**.
- **Notes** next to flows, written by you and Claude, and optional **search by meaning** for both.
- **Instructions per workspace**, alongside the host prompt every agent reads.
- **Desktop notifications** when an approval waits, so you don't have to keep the page open.
- **`--stdio` mode** for clients that start a server themselves.
- **Every tool is on by default.** Switch any off on **Tools**. Tests, runs, installs, git changes and every shell script still ask first.
- **A feedback button** in the header: a ready email to the author in your own mail app.
