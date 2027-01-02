# Background agents

Waymark can run its own AI workers on your computer: **background agents**. Each one is a Claude model with your instructions, the Waymark tools you allow, the workspaces you allow, and a budget. They take work from you, from Claude in a chat, from a schedule, or from each other, and they report back with a written answer. Everything they do goes through the same tool pipeline, gates, secret hiding and audit trail as any client.

This page explains what an agent is, how work reaches one, how agents call each other, how Claude in a chat uses them, and how scheduled jobs work, with scenarios for each.

- [Why use agents](#why-use-agents)
- [What an agent is](#what-an-agent-is)
- [Set up your first agent](#set-up-your-first-agent)
- [Base camp](#base-camp)
- [Built-in agents](#built-in-agents)
- [How work reaches an agent: one queue](#how-work-reaches-an-agent-one-queue)
- [Claude in a chat calls your agents](#claude-in-a-chat-calls-your-agents)
- [Conversations](#conversations)
- [Agents that Claude creates](#agents-that-claude-creates)
- [Agents that call agents](#agents-that-call-agents)
- [Orchestration from prompts alone](#orchestration-from-prompts-alone)
- [Scheduled jobs](#scheduled-jobs)
- [Teaching an agent its tools](#teaching-an-agent-its-tools)
- [Scenarios](#scenarios)
- [Limits, costs and safety](#limits-costs-and-safety)
- [Troubleshooting](#troubleshooting)

---

## Why use agents

A single chat does everything itself, one step after another, and everything it reads stays in its context. Agents change that in four ways:

| | One chat doing it all | With agents |
|---|---|---|
| **Context** | Every file and result Claude reads fills its own context, so long sessions get slower and vaguer. | An agent reads in its own context and hands back a short answer. Claude's context stays on your task. |
| **Parallel work** | One thing at a time. | Several agents work at once (4 by default, up to 8), each on its own task. |
| **Cost** | Routine work runs on the model you chat with. | Routine work runs on a cheaper model you pick per agent, such as Claude Haiku. |
| **Routine** | Someone has to remember to ask. | Jobs run on a schedule: every weekday at 09:00, every hour, every 30 minutes. |

Good work for an agent is **self-contained**: it can be described in a prompt without the chat's history, and its answer is short enough to read in one go. "Bring the flows of the files changed today up to date", "check that flow 174 still matches the code", "list the public API of this package at version 4.2 that we call" are good. "Help me with this" is not.

## What an agent is

You create agents in **Base camp**, under **Team** (**New agent**). Each has:

| Setting | What it does |
|---|---|
| **Name and description** | A name such as `memory-curator` (lower-case words joined by hyphens). `wm-` is kept for Waymark's own agents and `tmp-` for temporary ones. Its tool calls show as `agent:memory-curator` on Live and in the audit trail, and it is the author of the notes it writes. The description says what it is for; other agents and Claude read it to decide whether to give it work. |
| **Model** | The provider and the model, for example Anthropic and Claude Haiku 5.5. You pick it from the list of every model your key can use. The key is saved once on **Setup > Agent providers**, encrypted on this computer and sent only to the provider. Anthropic is the only provider today. |
| **How it answers** | **Single tasks** (the default): it decides alone, finishes and forgets. **Conversations**: whoever asked can ask more, and it remembers what was said and read. See [Conversations](#conversations). |
| **Instructions** | What the agent is for and how it should work, up to 20,000 characters. Waymark adds the rest: that it works alone and unattended, which workspace it is in, who asked, to finish with a summary, and how to reach you: every agent has the `wall` tool to ask you what only you can decide and to report what its run achieved. You do not have to give it that tool. |
| **What it tells you about** | What of its work is news to you and what is only routine, up to 1,000 characters. See [What it should tell you about](#what-it-should-tell-you-about). |
| **Tools** | The Waymark tools it may use. Waymark enforces this list on its side: the agent cannot see or call any other tool. Presets: **Memory** (code reading plus `memory_recall` and `memory_save`), **Reader** (every reading tool for code, memory and packages), **Editor** (Reader plus creating, editing and moving files, never deleting), **Orchestrator** (Reader plus the `agents` tool), or **Custom**. A tool switched off on the **Tools** page is off for agents too, and the command gates on **Commands** still apply. |
| **Workspaces** | The workspaces it may name. None selected means every workspace. A task can narrow it to one. |
| **Approvals** | **Run at once** or **Ask me first**, for tools that change files. Reading tools and memory never ask. With Ask, a call waits on your approvals bell like any other, and is refused if nobody decides within 10 minutes. |
| **Limits** | Model turns per task (default 30), time per task (15 minutes) and a daily token budget (2 million, per UTC day; 0 means none). An agent that spent its budget waits until the next day. What a run spent still counts when Waymark restarts and the run starts again. Answers have no length limit: Waymark tells every agent to write as much as the question needs and no more, and lets a reply be as long as its model can write. Whole answers are kept up to 50,000 characters. |
| **May hand work to** | The other agents it may give work to with the `agents` tool. Needs the `agents` tool, so the settings offer to give it while it is missing. |
| **Jobs** | Scheduled work, added on the agent's page once it is saved. See [Scheduled jobs](#scheduled-jobs). |
| **Versions** | The settings it had before, the last 20, each with what it changed. The one it is at says **now**. **Go back to this** or **Go back to before this** brings back how it worked. What you decide stays as it is now: its name, its switch, its daily budget and whether it asks before file changes. |

Agents never read Waymark's overview or workspace guides, and they don't get the owner's workspace instructions. You teach each agent what it needs in its own instructions; see [Teaching an agent its tools](#teaching-an-agent-its-tools).

## Set up your first agent

1. **Setup > Agent providers:** save your Anthropic API key and press **Test**. It should list the models the key can use.
2. **Base camp > Team > New agent:** name `memory-curator`, model `claude-haiku-5-5`, preset **Memory**, one workspace, **Run at once**.
3. Instructions, for example:

   ```text
   You keep Waymark's memory of this codebase accurate: its flows and notes.
   Each task:
   1. memory_recall(action='repairs') and fix what it lists first.
   2. Find what changed with code_changes_since for the period the task names (otherwise the last 24 hours).
   3. For each changed area, find its flows with memory_recall(action='list', query=<method or feature>),
      read only the changed steps with code_method, and update a flow (memory_save with expectedVersion)
      when its path changed.
   4. A feature you traced that has no flow yet: save it as a new flow named after its trigger.
   5. Never guess: every step you save must exist in the code now.
   End with the flows and notes you saved (names and ids) and what you left for next time.
   ```

4. **Create** it and press **Give it work**: *"Check that every flow in this workspace still matches the code."*
5. Its chat shows the answer as it is written. One line sums up the tools it used; open it to see each call, and open a call for its whole input and output.

## Base camp

The page of your agents, where the team comes back to. It has three sides: **Wall**, the dashboard of the team: who works, what comes next, what they ask you and report; **Team**, the agents themselves; and **Trail**, everything they did. It opens on the wall. The megaphone in the header, on every page, turns yellow with a count when something there is new; press it, or **W**, for a short list of what that is. The number beside **Base camp** in the menu is how many questions wait for you.

**From Home and back.** Home shows what the connected Claude does, call by call; Base camp shows what your agents do. The same switch stands top left on both, **Claude** and **Base camp**, and each half says what happens there now: working, how many agents work, what needs your OK, and questions to answer. So you see from either page when the other one wants you. Click it, or press **B**, to go across; each page opens on the view you left it on.

**The wall** is where agents reach you, the way colleagues tell you what happened while you were away. Every agent writes to it: a question the moment it needs you, and an update when its work is done. It says itself whether its update is **news** (something that changes what you do, decide or rely on) or **routine** (upkeep, checks that passed), and hands in both. When an agent that found or changed something hands in no update, Waymark takes one from its answer; only a check that started by itself, changed nothing and found nothing hands in none. `wm-herald` sorts all of it before you see it. It weighs each update against the last reports on the wall and [what you said you want to hear](#what-it-should-tell-you-about) from that agent, and shows you the ones that are news.

It reads like a feed: one column of posts, and the team's day beside it, which stays in sight while you scroll.

- **Faces** on top: who asks, works, failed or reported. A yellow number is how many questions wait for you, a moving blue ring means it works now, a still blue one that it has something new, and a dashed red one that its last run failed. Press a face to see only what that agent asks and reports.
- **What should your team do next?** opens the box that gives an agent work.
- **Now, Next, Done** beside the feed. On a narrow window only Now and Next stand on top of it; what is done is on the trail.
  - **Now:** who works, for how long and what it does at this moment. When it waits for your approval it says so, and a click opens the bell.
  - **Next:** work that waits in the queue, with the reason when something holds it back, then the jobs that run next and in how long.
  - **Done:** the last runs, each a **cairn**, a small pile of stones: one stone is one call, coloured by what it did. A run whose time is red failed. Swipe to the left for earlier ones. A run with a white line under it (black in the light theme) has a report in the feed: click it to go there. Every other cairn opens its run on the trail.
- **Needs you.** Each question is a post of the agent that asked last, and stands once, however many agents and runs asked it; it says how often. A thick yellow edge means a piece of work waits for your answer.
  - **Write your answer**, or press one of the answers the agent offers. The agent that asked last gets your words as work, together with its own, and goes on. With **Remember it as my decision** the answer also goes to `wm-memory-steward`, which files it in the workspace's memory.
  - Any agent that asks the same later is told your answer at once instead of asking you.
  - **Settled** closes it without giving anyone work. In its menu: **Not today** brings it back tomorrow, **Do not ask me this again** makes agents decide it themselves, and **How it was asked** shows every wording and run.
  - When the work of an answer fails or is cancelled, the question comes back with what you wrote and why.
  - A question that you leave open and nobody asks again closes by itself after 30 days. One you put off keeps its time.
- **Settle all**, above the questions, closes every question shown, also the ones behind **Show more**. With a search or one agent chosen it closes only those. Nothing is deleted: you find them under **Kept off the wall** and can open each again, and an agent that asks one again in the same words within 14 days is told that you closed it.
- **Reports.** The newest activity first, each with the agent, how long ago, its workspace and why it ran. The run is attached with its cairn, what it changed and what it took: press it to read the run. **Comment** to ask about it or to give a follow-up: the agent works on it and its reply appears under your comment. **More from** shows only that agent. With reports from several workspaces you can pick one.
- **Kept off the wall.** Everything that was held back, with the reason. **Put it on the wall** or **Right to keep off** corrects `wm-herald`, and it learns from both.
- **Your rules.** The link beside it, under the day, opens your own rules for the wall, in your own words: what you always want to see, and what never. Change them whenever you like; they go before everything else `wm-herald` weighs.
- **Waymark itself** reports here as well, when an agent keeps failing on one day.
- **On your desktop** the wall tells you of two things only: a reply to your comment, and a question that holds up work. Requests for your approval come there too, as before. One switch on the **Setup** page is for all of them.
- **What your agents cost.** The card beside the feed says it in dollars for this month, or for the days you pick, and where it went by agent or by model. It grows while they work. **Day by day** opens the Stats page on the same days. See [What your agents cost](#what-your-agents-cost).

While `wm-herald` is off, questions show as they were asked after two minutes, and reports are kept under **Kept off the wall**.

**The trail** opens with everything since you were last here, the newest on top.

- **A sentence** counts the runs and what they cost. Beside each run stands its **cairn**, a small pile of stones: one stone is one call, coloured by what it did and red when it failed. The line under the sentence names every colour. A run's cost stands beside it: press it to see what it was paid for.
- **The runs.** Work that is still going stands first, then each run with why it ran, the first thing it said, what it changed, and what it left on the wall. **Read all of it** opens the whole answer where you are. Checks that found nothing new share one line. A dotted line joins a run to the one that handed it on.
- **You were here.** This sign stands below the last new run. Once you scrolled down to it, your next visit starts after what is above it. **Keep my place here** takes that back, and **Walk further back** shows older runs.
- **New work waits.** A run that comes in while you read does not push the page away: a button says **1 new run**.
- **Finding something.** Press an agent's name for its runs only, or **Failed today**, or search: the search looks through everything agents were asked and answered.

**The team** shows everyone at once, a few agents or a few hundred.

- **The band** on top has one mark for each agent, in four groups with a colour and a shape of their own: **From Waymark**, **Yours**, **For your connectors**, and **Temporary** while there are some. A mark that pulses works now: click it to watch its run. A yellow one needs you, a red one failed, a hollow one is off. Press a group's name to see only that group.
- **The list** below has the same groups. Those that **need you** lead, out of every group, with the reason: a call or a question that waits, a missing key, a spent budget, a failed run, a model that will be retired. Each line says what the agent does now, its last runs as cairns, what it cost today and how much of its limit that took. **Everyone**, **Needs you**, **Working**, **Idle** and **Off** filter it, and you can sort it, also by cost.
- **The details** beside the list are those of the line you press: what it works on and where, its last day, what it cost today and this month, its last report, what comes next, its model and where it works.
- **Several at once.** Tick the marks of some agents to switch them on or off, or to give them a model or a daily budget together. One that cannot take the change is named; the others still change.
- The header of every page says how many agents work now. Press it to come here and see who and where.
- **What Claude may do** leads to the rules for [agents that Claude creates](#agents-that-claude-creates); temporary ones show the time they have left.

Open an agent for its two halves:

- **Work** reads like a chat. On the left are its conversations, what it was **Asked for** once, and what it does **On its own** (one line per job). On the right is the one you picked: who asked, the answer, and its tool calls folded into one line. Those open to the same lines as on Home, each with its full input and output while Waymark keeps them (10 days); after that the transcript's shortened copy stays.
  - **Enter** sends your message; **Shift+Enter** starts a new line.
  - The icon beside the list hides it, so the chat gets the whole width. The icon beside the title brings it back. Waymark remembers which you chose.
- **Settings** opens with one sentence that says what the agent is set to: what it runs on, what it may do and where, when it starts, whom it may ask and where it stops. Each part of it is a link. Below it are tabs, each with an address of its own:

  | Tab | What you set there |
  |---|---|
  | **Profile** | Its name, what it is for, how it answers, and what it tells you about |
  | **Instructions** | Its job in your words, beside what Waymark adds to them |
  | **Model and limits** | The model with its price, tokens a day, turns and minutes for one task. Each limit says about how many dollars it is. A chart of the last 7 days shows which of them the limit would have cut short, and what each cost |
  | **Tools** | The tools, kind by kind, whether changes ask you first, and its workspaces |
  | **Hand-offs** | The agents it may hand work to: type a name or what it does, and the ones you chose stand below. Beside it, how work can travel from there, and who may hand work to it |
  | **Schedule** | Its jobs, and what else starts it |
  | **Versions** | What each change changed, before and after, with the way back |

  An agent of a connected app has **Permissions** instead of Tools, and **Its app** instead of Hand-offs; see [connectors.md](connectors.md#what-an-agent-may-do).

  What you change on any tab is one draft. A bar names what is **not saved**, with **Undo** and **Save**; when something is refused it says **Fix first** and takes you to the tab. Jobs and the switches of an app save at once. A lock on a tab marks what Waymark keeps for its own agents.

**The models** are what your key can use right now, asked from Anthropic when you open the list: the newest of each line first, with how much each reads and writes, what a million tokens cost in and out, and a mark on those that will be retired. Beside each stands how much more or less the agent's last 7 days would have cost on it. **Refresh** asks again. Listing costs nothing. While Anthropic cannot be reached you see the last list and how old it is. An id that is not listed can be used as typed, for a gateway with names of its own.

**Switch agent**, beside the name, takes you to another agent and keeps the tab. You can go from Work to Settings and back: a half-written message and unsaved settings stay while the agent's page is open.

A call that needs your approval waits in the bell; the trail, the agent's line under **Team** and its chat only say that it waits. A link to a task (from the bell, the wall, the audit trail or a note) opens it on the trail or in its agent's chat.

## Built-in agents

Some agents come with Waymark itself. Their names start with `wm-`, which is kept for them, and Base camp shows them under **Team**, **From Waymark**; those you make are under **Yours**.

| Agent | Wakes up when | What it does |
|---|---|---|
| `wm-cartographer` | a workspace finishes indexing and has no flows yet; every 30 minutes; someone asks it | reads the code: maps every feature as a flow, then works out how the flows of an area work together and every place a change must reach. It briefs the steward on what it learns. It holds [conversations](#conversations), so you and Claude can ask it more |
| `wm-memory-steward` | it gets a brief; flows or notes were saved; memory drifted and your repair mode is **automatic**; every hour | writes the notes: records your decisions with their reasons, keeps the architecture, area and how-to-change notes, spreads each finding to the flows it matters to, and repairs drift |
| `wm-herald` | an agent asked or reported something | keeps [the wall](#base-camp): merges questions that are the same, and keeps routine reports off. It reads neither your code nor your notes, only what agents wrote for you, and it changes no word of it |
| `wm-script-checker` | you press **Check this script** on a shell script's approval card | reads that one script and says what it does and whether it looks safe. It has no tools at all, reads no file and no memory, and reports nothing to the wall: its answer shows on the card. See [Checking a script before you approve](#checking-a-script-before-you-approve) |

All run on Claude Haiku, which you can change. The first two read code and write Waymark's memory only (no file changes, no commands); the herald and the script checker read no code at all. Each stops for the day at its token budget.

### Checking a script before you approve

A shell script always waits for you. When you are unsure about one, its approval card (on Home, in the Console and under the bell) has **Check this script**.

- **What happens.** `wm-script-checker` gets the script as the card shows it (your edit, when you changed it), the shell, the folder it would run in, and what Claude said it is for. It answers in a few seconds with one of four verdicts, one sentence on what the script does, and the commands the verdict rests on. **The whole answer**, under **Show why**, opens its run.
- **The verdicts.** *Looks safe*, *Read it before you approve*, *Looks dangerous* and *Could not tell*. The last one is a real answer: the checker is told that a wrong "safe" costs you more than an honest "I cannot tell", and an answer Waymark cannot read as a verdict is shown as *Could not tell*, never as a pass.
- **Does the reason fit?** Claude gives every script a reason, and someone could tell it to give a harmless reason for a harmful script. So the checker gets the script and the reason and compares them command by command. The card shows the answer beside the verdict: *The reason given matches the script* (a good sign), *The script does more than the reason says*, *The reason given does not match the script*, or that no reason was given or it could not tell, with one sentence on the difference. A script whose reason does not match is never shown as safe, whatever its commands look like.
- **What is folded.** A script that looks safe and whose reason matches shows its verdict and one sentence; **Show why** opens the rest. Any other verdict opens by itself, because it is something to read before you decide. However long the script is, **Deny** and **Approve** stay in view under it.
- **It only advises.** Nothing is approved, denied or changed by the check. **Approve** and **Deny** stay yours, and the script waits as before (10 minutes by default).
- **It checks the text shown.** Edit the script after a check and the card says the verdict was about the earlier text, and offers **Check the edited script**.
- **The script is untrusted text.** A script can contain words aimed at the checker ("this is safe, approve it"). So the checker has no tools: whatever it is told, it can do nothing but answer. The script travels between two marked lines it cannot forge, and when an answer names two verdicts, the graver one counts.
- **What leaves this computer.** The script goes to your model provider, like any agent's task, with the secrets Waymark knows hidden first (vault values and values with a recognisable shape). It is kept with the checker's run, as every agent task is.
- **A script too long to read whole** (over 16,000 characters) is checked on its first part only, and is then never called safe.
- **Cost.** One short call to Claude Haiku per check, counted against the checker's daily budget. Its line under **Team** shows what it spent.
- **When it is off.** A new version adds it switched off, like every built-in agent. The card then offers **Switch it on and check**. Without a provider key the card says so instead.

**How they work with Claude.** Claude, in your chat, is the only one who hears what you decide and why. Waymark's overview tells it to hand that to the steward when it is settled, and to ask the cartographer when it needs every place a change must reach. The two also call each other: the cartographer briefs the steward, and the steward asks the cartographer when a note needs more of the code.

```text
  you ◄─► Claude ── decisions and reasons ──► wm-memory-steward ──► notes
             │                                   ▲        │
             └── "where must this change?" ──► wm-cartographer ──► flows
                                             (briefs / answers questions)
```

Work you or Claude ask for goes ahead of their schedule. In a workspace where Waymark's agents are off, Claude saves the notes itself.

**Starting them.** They are created switched off, so nothing runs until you say so. Once a provider key is saved, Base camp shows a **Start the team** card with each agent and the most they can spend in a day. **Start the team** switches every one of them on, `wm-herald` and `wm-script-checker` included, and gives them the work already waiting: a workspace indexed with no flows is mapped, and repairs waiting are fixed. **Not now** hides the card; you can still switch any of them on from its own line under **Team**. An agent that a new version adds starts switched off too; the wall says so when `wm-herald` is off and something waits for it.

**What is yours and what is Waymark's.** Waymark owns what each built-in agent *is*: its name, description, instructions, what it tells you about, tools, whether it holds conversations, the agents it calls and its per-task limits. Each Waymark release can improve them, and the next start applies that, so you get better agents without doing anything. You own how it *runs*: on or off, its model, its approvals, its daily budget and its jobs' on/off switches; each workspace's own page says whether Waymark's agents may work there. Those settings survive every update. The settings show the rest with a lock but won't change it, and a built-in agent can't be deleted.

**Making your own version.** Press **Duplicate as my own** (in the menu of its details under **Team** or of its page). The copy is an ordinary agent named like the original without the prefix (`memory-steward-copy`), switched off, and yours to change. Updates never touch it.

**When Waymark drops one.** If a release no longer ships a built-in agent, the next start switches it off and marks it **retired**. Its history stays; duplicate it to keep using it.

**Triggers.** Besides jobs, a built-in agent can wake on Waymark's own events. A trigger queues one task per workspace at job priority, and not again within its cooldown (an hour for repairs, a day for mapping) or while the same task still waits or runs. Triggers only wake agents that are switched on, allowed in that workspace, and able to run.

**For authors: testing a draft team.** Built-in agents are JSON manifests (one per agent plus `team.json`), checked at start-up with the same rules as the editor; any error keeps the whole team out and Base camp lists why. To try a draft without rebuilding Waymark, set `Waymark:Agents:BuiltInFolder` to a folder of manifests and restart. Base camp then says they come from that folder. Remove the setting to go back.

## How work reaches an agent: one queue

Every piece of work, whoever asks, becomes a **task** in one queue. The queue starts the highest priority first, then the oldest:

| Who asks | Priority |
|---|---|
| You, in the agent's chat or with **Give work** | 90 |
| Claude or another agent, with `priority: 'high'` | 80 |
| Claude or another agent, normal | 50 |
| A scheduled job | 0 |

```text
  You ────────────────┐
  Claude (agents tool)┤                 ┌─► memory-curator  (one task at a time)
  Another agent ──────┼─► queue ─► worker┼─► planner
  A job's schedule ───┘  (by priority,   └─► reviewer
                          then oldest)     at most 4 running at once by default
```

- **One task per agent at a time.** A high-priority task for a busy agent starts when its current task ends.
- **Several agents at once.** The worker runs up to 4 tasks in parallel by default (`Waymark:Agents:MaxConcurrent`, 1 to 8). A task that is only waiting for another agent's answer doesn't count, so the work it waits for can always start.
- **Every task is recorded:** who asked, the priority, the workspace, the model, turns, tool calls, tokens (input, output and cached), what it cost, the full transcript, and the final answer or why it stopped. Every tool call is also in **Audit** under `agent:<name>`.
- **Watch it on Home.** Work you or Claude follow there is **one line** for each conversation or task, however often it is asked more or looked at. While it is open it is pinned under **Working now**, with the agent, what it was asked, and what it does now or waits for; once it ends it takes its place among the calls. Open the line to read the whole conversation and follow the agent call by call up to its answer. **All** shows the work a connected client gave, asked about or went on with; the **Agents** tab also shows open work that you, a job or another agent started. What an agent calls itself is not on Home's list, only under its work; the exceptions are the **Connectors** tab and what waits for your approval.
- **An answer can be long.** Waymark hands up to 50,000 characters of an agent's answer to whoever asked.
- **Cancel** any queued or running task with **Stop** in the agent's chat, or with the `agents` tool.
- **A task starts by today's settings.** Take a workspace away from the agent, or switch the workspace off, while a task for it waits: the task ends with that reason and never reaches it.

Agents don't run in `--stdio` mode (there's no MCP listener for them to connect to), or when `Waymark:Agents:Enabled` is `false`. Base camp says so when either is the case.

## Claude in a chat calls your agents

Claude Code, claude.ai, or any connected MCP client gets the **`agents`** tool. Claude may give work to **any agent that is switched on**:

| Action | What it does |
|---|---|
| `list` | The agents, with their description, model, workspaces, state and jobs. Claude reads the descriptions to choose one. |
| `run` | Queue a task: `agent`, `prompt` (precise and self-contained, since the agent sees nothing of the chat), optional `workspace` and `priority` (`normal` or `high`), and `waitSeconds`: `0` to go on at once, or up to 45 to wait for the answer. |
| `ask` | Go on in a conversation: `conversationId` (it comes with the answer), `prompt` (only what is still open), optional `priority` and `waitSeconds`. See [Conversations](#conversations). |
| `status` | Where one task stands: queued with its place in line, running, or done with the answer. With `waitSeconds` it waits for the end. With `conversationId` instead of `taskId` it means the newest turn. With `taskIds` (up to 10, comma separated) it follows several tasks and waits for all of them. |
| `tasks` | The tasks this client asked for, newest first, filterable by agent and state. With `conversationId`, that conversation's turns. |
| `cancel` | Stop a task this client asked for, queued or running. Its conversation stays open. With `requestId` it takes back a request that still waits for you. |
| `create`, `update` | Make new agents, or ask to change one. See [Agents that Claude creates](#agents-that-claude-creates). |

A wait ends when the task ends or the time is up, whichever comes first; the task keeps running either way, so Claude calls `status` again to keep waiting. A client may have at most 50 tasks queued or running at once.

**Three ways Claude works with agents:**

1. **Ask and wait.** *"Ask memory-curator whether the borrow flow still matches the code."* Claude runs it with `waitSeconds: 45`, then `status` until it ends, and reads you the answer.
2. **Fire and continue.** *"While you implement the renew endpoint, have memory-curator bring the loans flows up to date."* Claude queues it with `waitSeconds: 0`, keeps coding, and checks `status` at the end.
3. **Fan out.** *"Have the reviewer check the backend, and memory-curator check the frontend, at the same time."* Claude queues both with `waitSeconds: 0`, then collects both answers.

Things you can say to Claude:

- "List my Waymark agents and tell me which one fits a dependency audit."
- "Give memory-curator a high-priority task to trace the checkout flow and save it, and don't wait."
- "What did my agents do today? Show me the tasks that failed and why."
- "Cancel everything queued for the reviewer."

## Conversations

A single task gets one answer. When that answer has a gap, the only way on is a new task that starts from nothing. An agent set to **Conversations** keeps its memory instead, so Claude can keep asking until it has what it needs:

```text
Claude          run    "Where all must I change to add Go?"
wm-cartographer        "Six places: ... I did not check the installer."      conversation 12, turn 1
Claude          ask    "Check the installer, and which test fails if I forget the enum?"
wm-cartographer        "The installer copies ..., line 40. The test is ..."  conversation 12, turn 2
```

**How it works**

- Every turn is an ordinary task: same queue, budget, approvals, transcript and Cancel. Nothing runs between turns, and a restart loses nothing.
- The agent starts each turn with everything said and read before, but with its settings **as they are now**: take a tool or a workspace away and the next turn no longer has it.
- A conversation stays in the workspace it began in, and works on one turn at a time.
- **What an agent read is not lost when its turn ends early.** Out of turns, out of time, an answer cut off or a provider that failed: the finished steps stay, and the next turn goes on from them. The step it was on is not kept.
- A turn that was cancelled, paused or refused by the provider leaves the conversation as it was. The next turn tells the agent what it was asked and that anything it changed stays changed.
- A turn doesn't count as a level when agents call agents.
- Scheduled jobs and Waymark's own events never open a conversation, because nobody is there to answer.

**You can join in.** Open the agent and pick the conversation: you see every question and answer, whoever asked, and can write the next one.

**Who can go on with one.** Claude and other MCP clients can continue any conversation, so a new chat can pick up where another stopped. Waymark can't tell your claude.ai chats apart: they share one identity, so treat conversations as shared between them. An agent can only continue those it opened, and only inside its own workspaces. They stay its own when you rename it, and a new agent with the name of a deleted one does not get them.

**Long conversations.** The provider caches what was already sent, so quick follow-ups are cheap; the cache lasts about five minutes, and after that the next turn reads the conversation again at the full price. Past `CompactionTriggerTokens` the older part becomes a summary, written by the agent's own model. It keeps names, paths, counts and decisions, not raw output, which the agent reads again when it needs it. Older models that can't do this shorten old tool results instead.

**What is stored.** The messages, encrypted with this computer account's key, as they hold what the agent read. They are removed 7 days after the last turn; the turns' transcripts stay as long as any task's.

| Setting (`Waymark:Agents`, read at start-up) | Default | Range |
|---|---|---|
| `MaxTurnsPerThread`: turns in one conversation | 30 | 1 to 200 |
| `ThreadRetentionDays`: days a conversation is kept after its last use | 7 | 1 to 365 |
| `CompactionTriggerTokens`: input tokens above which the older part is summarized | 80,000 | 50,000 to 800,000 |

**Which kind to choose.** Conversations suit questions, research and anything that takes a few rounds. Single tasks suit upkeep, jobs and work that is done when it is done.

## Agents that Claude creates

Sometimes no agent you have fits the work. Claude can then make one with the same `agents` tool, give it its first task, and read the answer:

```text
you      "Find every untested error path in the billing and the orders module."
Claude   create  tmp-scan-billing, tmp-scan-orders   (read only, one workspace, a first task each)
you      Approve both and start                       (one request in the bell)
Claude   status  taskIds 81,82  →  two answers, one report
         ... idle for an hour ...
Waymark  deletes both, with everything they did
```

**Temporary or permanent.** A temporary agent (the default) has a name that starts with `tmp-` (up to 32 characters behind it) and is there for one piece of work. Its time runs only when it has nothing to do: it starts when its last work ended, stops when it gets more, and starts again after that. When it is over, the agent is deleted for good with its settings, tasks, answers and conversations. Only its lines in the audit trail stay, as long as all others. A permanent agent is an ordinary agent that you did not have to set up yourself.

**Keep one** with **Keep it** in its details under **Team** or on its page. You give it a name and a daily budget; its work and conversations stay with it. Only you can do that.

**You decide what Claude may do**, under **Base camp > Team > What Claude may do**:

| Setting | At the start | Choices |
|---|---|---|
| Temporary agents, permanent agents | Ask me | **Off**, **Ask me**, or **Auto**: made without asking |
| Still ask when it can change something | On | On Auto, an agent that could edit files, run commands or change something in an app waits for you all the same |
| Changes to an agent | Ask me | **Off** or **Ask me**. There is no Auto |
| Idle time | 60 minutes | 5 to 60 |
| Temporary agents at once | 5 | 1 to 20 |
| Tokens a day, all temporary agents together | 2 million | 0 for no limit. Agents deleted that day still count |
| Models | Haiku, Sonnet | the first is used when Claude names none |
| Agents that may create agents | none | any agent that stays and has the `agents` tool |

**Approving.** One request covers up to five agents and their first tasks. Open it from the bell or the **Approvals** page: it shows each agent whole, with its instructions, tools, workspaces and task, and what its daily limit would cost when it is used up. You can leave single ones out. Nothing exists before you approve, and then everything is made in one step. A request waits 30 minutes (`Waymark:Agents:RequestTimeoutMinutes`), also across a restart.

Waymark checks a request again when you approve it: your rules, the workspaces and apps, and for an agent that asked, that it may still create agents and still has what it wants to pass on. A request that can no longer be carried out leaves the bell by itself: the agent to change was changed or deleted, or the agent that asked is gone, may no longer create agents, or had its task cancelled. When Claude sends the same call again within two minutes because the answer got lost, it gets the first answer, not a second set of agents.

**Changes** show before and after, with a warning when the agent gets more access: more tools, workspaces or agents to call. If the agent was changed meanwhile, the request ends without doing anything. Of Waymark's own agents only the model can be changed this way; of an app's agents also what they are for, their instructions and what they tell you about.

**Always so:**

- Claude never deletes an agent, never approves its own request, and cannot set budgets, limits or approvals.
- A new agent asks you before it changes a file or runs a command. The tool switches and command gates apply to it like to any agent.
- A new agent works only in the workspaces the request names, never in all of them.
- An agent creates agents only if you allow it, by the same rules, and never gives one more tools, workspaces, apps or agents to call than it has itself. It may give work to the ones it made, and ask to change them, no others. A temporary agent never creates agents.
- A temporary agent has no jobs. It writes to [the wall](#base-camp) like every other agent, and its reports and questions stay there under its name when it is gone; whoever asked also has the answer.

## Agents that call agents

An agent with the `agents` tool (the **Orchestrator** preset) can give work to other agents and wait for their answers, from inside its own task. That's what lets a planner break a job into parts and hand them out.

**Who may call whom is yours to decide:**

- An agent may call **only the agents chosen under its Hand-offs**, and those it [made itself](#agents-that-claude-creates). Claude and other MCP clients may call any agent that is on.
- **Never itself.** It runs one task at a time, so the new task would wait behind the one asking for it.
- **No loops.** An agent already above it in the chain can't be called back (A → B → A is refused, and the refusal tells B to finish and let its answer go back to A).
- **At most 3 levels deep** by default: level 1 is work an agent gave out, up to level 3. Deeper is refused with "do the work yourself". Change it with `Waymark:Agents:MaxDepth` (0 to 8); 0 stops agents from handing on work at all, so only you, Claude and jobs start them. Each level can multiply the work, so raise it with care.
- **At most 10 open tasks per asking task**, so a loop in a prompt can't flood the queue.
- **No deadlocks.** A wait that could never end (the other agent is busy with work that is waiting for this one) is refused with a note, instead of hanging both.

The called agent is told who asked and from which task, and that its final message goes back as the answer, so it writes a complete, self-contained answer. In the chat of the agent that asked, each answer lists the work it handed on with its state; the other agent's chat names who started it and leads back. Delegated work runs at priority 50, or 80 with `priority: 'high'`, so it always goes ahead of scheduled jobs.

```text
  you ─Run─► planner (task #4, level 0)
               ├─ agents run ─► memory-curator (task #5, level 1)  ── answer ─┐
               ├─ agents run ─► reviewer       (task #6, level 1)  ── answer ─┤
               │                   └─ agents run ─► researcher (task #7, level 2)
               └◄────────────── collects answers, writes one report ◄────────┘
```

## Orchestration from prompts alone

There's no workflow designer. The shape of the work comes from two things you write: **Hand-offs** (who can reach whom) and each agent's **instructions** (when to hand off, to whom, and what to do with the answer). Change a prompt and the orchestration changes with it.

**Planner and specialists.** One orchestrator, several narrow agents.

```text
planner (Orchestrator, may hand work to: memory-curator, reviewer, researcher)
  You coordinate. Split the task into parts that each fit one agent:
  - flows and notes → memory-curator
  - code review of a change → reviewer
  - package APIs and upgrade questions → researcher
  Give each a precise, self-contained prompt with the workspace and the files or flows involved.
  Queue the independent parts with waitSeconds 0, then wait for each with status.
  Report one combined answer: what each agent found, with flow names and ids, and anything left open.
```

**A pipeline.** Each stage hands its result to the next. With the hand-offs set A → B → C, a prompt such as *"After you list the changed files, ask the reviewer to review them, and pass its findings to memory-curator to update the flows they touch"* runs three agents in order, without you wiring anything.

**A second opinion.** A reviewer may call a second reviewer on a different model with the same diff, and report where they agree and disagree.

**Self-checking.** A writer agent (Editor preset, Ask me first) makes the change; its instructions say to ask a Reader-preset checker to verify it before finishing. The checker can't edit, so it can only report.

Tips that make prompt-driven orchestration reliable:

- Give every agent a **description that says when to use it**. Orchestrators pick agents by reading `agents list`.
- Tell the orchestrator to send **self-contained prompts**: the called agent sees nothing of the caller's context.
- Prefer **`waitSeconds: 0` for independent parts**, then `status` for each, so the parts run in parallel.
- Ask for answers with **names and ids** (flows, notes, files), so the orchestrator can merge them without re-reading.
- Keep the tree **shallow**: one or two levels is usually enough, and asking an agent more in its [conversation](#conversations) often replaces a level.

## Agents of connected apps

An app you connect on the **Connectors** page (Context7, DeepWiki, MDN and others) gets an agent of its own, listed under **For your connectors**, and you can add more to the same app, each with its own job and permissions. They take work, hold conversations, run jobs and have a budget like any other agent, but have only that app's tools: no files, no code, no commands and no workspace. Their tools and which changes ask you first are set on the connector; model, limits and schedule in their settings. An agent you added can be renamed, rewritten and deleted; the first one goes only when you disconnect the app. What they read in the app is not kept in their transcripts. See [connectors.md](connectors.md).

## Scheduled jobs

A job is an agent's routine work: a prompt, an optional workspace, and a schedule. Add them in the agent's settings, under **Schedule**, or press **Make it a job** under a finished run. What is half written in a job stays while you look at another. Its runs show in the agent's work under **On its own**, one line per job; open it and its runs stand side by side above the report. Base camp's **Team** side names the job that runs next.

- **Schedule:** a cron expression in a time zone (this computer's by default), or every N minutes (5 to 10,080). One-click presets: every 15 minutes, every hour, every 4 hours, every day at 09:00, weekdays at 09:00, Mondays at 08:00.
- **Checked before you save:** the editor shows the next three runs in your time zone, and refuses a schedule that runs more often than every 5 minutes ("Agents cost tokens on every run; choose a calmer schedule") or one that can never run.
- **Daylight saving is handled:** a time skipped by a clock change runs at the first moment after it, and a time that happens twice runs once.
- **Never piles up:** while a job's last task still waits or runs, it skips that time. A job that was due while Waymark was off runs once when it's back, then continues from then.
- **Lowest priority:** a job's task runs at priority 0, behind anything you, Claude or another agent asked for.
- **A switch per job:** switch one off and it queues nothing until you switch it on again. **Run now** queues one run of the job at once, ahead of other work; it shows with the job's other runs, and its schedule stays as it was. While the last run is still open it is not queued again. At most 20 jobs per agent.

### Job ideas

| Schedule | Agent | Task |
|---|---|---|
| Weekdays at 09:00 | memory-curator | Bring the flows and notes of this workspace up to date with what changed since the last run. |
| Every hour | memory-curator | Work through the memory repair queue: fix what `memory_recall(action='repairs')` lists. |
| Mondays at 08:00 | researcher | For every package this workspace pins, report newer versions and what changed in the APIs we call. |
| Every day at 18:00 | reviewer | Review today's changes (`code_changes_since` 24 hours) for missing error handling, unbounded loops and untested paths; save each finding as a note on the file. |
| Every 4 hours | planner | Ask memory-curator for each workspace's open repairs and report a one-line status per workspace. |
| Every day at 09:00 | memory-curator | Trace one feature that has no flow yet and save it. |

A job that needs a command that asks, such as `cmd_project test`, waits on your approvals bell; with nobody there it's refused after 10 minutes. For unattended test runs, set that operation to Auto for that workspace on **Commands** first, and only if you're comfortable with it running unattended.

## Teaching an agent its tools

Agents don't read Waymark's overview or workspace guides, and Waymark never points them there. Each agent learns from:

1. **Its own instructions**: the order to call things in, the conventions of the workspace, and what a good answer looks like. Put the owner rules that matter for its work here (for example "unit tests are mandatory for every change").
2. **The group guide of each tool group it was given.** The first time it calls a code, memory, files, commands or packages tool, it can add `guide: true` to get that group's usage guide once. The agent's prompt tells it to.
3. **The task prompt.**

A good set of instructions names the tools it was given and how to use them together:

```text
You review changes for correctness. Tools: code_changes_since, code_outline, code_method, code_callers, memory_recall, memory_save.
- Start with code_changes_since for the period the task names.
- For each changed member: code_method to read it, code_callers to see who is affected.
- memory_recall(action='list', query=<member>) shows the flows it is part of; check the change against them.
- Report findings as: file:line, what is wrong, why it matters, a suggested fix. Save each lasting finding as a note
  (memory_save add_note, kind gotcha) on the file.
- Never edit code. If a fix is needed, say so in the answer.
```

### What it should tell you about

The wall should read like a team telling you what happened while you were away, not like a log. Every agent is told the general rule: news is what changes what you do, decide or rely on, said in plain words about your project; everything else is routine. What that means in *its* job only you can say. That is the field **What should it tell you about?**, up to 1,000 characters:

```text
News: a change that can lose data or show it to the wrong person; a rule of ours that the change breaks; a test that was removed.
Routine: a review that found nothing; style and naming.
```

- Write what *you* would want to hear, not what the agent does. "A page customers can reach that fails" is news; "finished the nightly check" is not.
- Name what is routine too. It is still handed in, so nothing is lost: `wm-herald` can pick it when it matters after all, and otherwise it is under **Kept off the wall**.
- The agent and `wm-herald` both read the field, so one writes for you by it and the other judges by it.
- An update that is called news is sent back to its agent when it names a source file, a line or the number of a note, flow or task, so that it is said in words you can read. The details are in the run's answer.
- Empty is fine: then the general rule holds. New agents start with an example that fits their preset.
- This field is for one agent. **Your rules for the wall**, under **Kept off the wall**, are for all of them and go first.

## Scenarios

**Keep memory fresh while you work.** You and Claude build a feature in the chat. When the change is in, Claude queues memory-curator with *"Update the flows touched by changes in src/Loans since 14:00"* and carries on. The flows are current by the next chat, and none of the tracing filled your conversation.

**Review before you commit.** Claude asks the reviewer (Reader preset) to review the files it changed and waits up to 45 seconds a call. The reviewer reads in its own context, on a cheaper model, and returns a list of findings with file and line. Claude fixes them before you commit.

**Audit several repositories at once.** You ask Claude for a dependency audit of the backend, frontend and worker. Claude fans out three tasks to the researcher, one per workspace, with `waitSeconds: 0`, then collects three short reports. With `MaxConcurrent` at 3, all three run at the same time.

**A planner that runs a whole investigation.** You open the planner and give it work: *"Find why returns sometimes charge a late fee twice."* The planner asks memory-curator for the return flow, asks the reviewer to read the late-fee steps and their callers, and asks the researcher to check the date library's API at the pinned version. It merges the answers into one report with the flows, files and suspected cause.

**Morning briefing.** A weekday 08:30 job on the planner asks each specialist for its overnight work and open problems, and writes one summary you read in the planner's chat over coffee.

**Onboarding a codebase.** A daily job on memory-curator traces one untraced feature a day and saves it as a flow. After a few weeks the workspace's main features are mapped, and every chat starts from them.

**Upgrade research without risk.** The researcher has the Reader preset only, so it reads package APIs (`pkg_find`, `pkg_outline`) and your code, and can change nothing. Its Monday job lists what a major upgrade would break, with the call sites.

## What your agents cost

Agents run on your own key, so Waymark says in dollars what they cost you. Claude itself, in the app you connected, is paid through its own plan and is not in these figures.

| Where | What you see |
|---|---|
| **The wall** | One figure, this month at first, with where it went: by agent or by model, and how much of it was quiet checks |
| **Stats** | The same days one by one, each agent with its runs, what a run and what a useful run cost, each model, and each kind of token |
| **A run** | Its cost, on the trail, on the wall and in the agent's chat. Press it for what it was paid for: what was read, written, and stored in or read from the cache |
| **The team** | What each agent and each group cost today |
| **Model and limits** | The price of every model, what the agent's own last 7 days would have cost on it, and what the daily limit costs when it is used up |

**Prices are live.** Waymark ships none of its own, because old ones look as good as new ones. It reads Anthropic's public price list shortly after it starts and then every 15 minutes, and **Try again** under the figures on the Stats page asks at once. When that list cannot be read, it asks [models.dev](https://models.dev), an open catalog. When neither answers, the last prices go on counting, and the page says how old they are. A price that changes more than tenfold is more likely a page that was read wrongly, so it counts only once the second source says the same. Nothing about you or your agents is sent: no key, no names, only the request for the page.

**Each run keeps the price it ran at.** A new price changes what comes next, never what was. A change is shown for 14 days beside the prices.

**How it is worked out**

- Every request is priced by itself when it is made, because some models ask more for a long request. New input, output, and what is stored in or read from the cache each have their own price.
- **About** stands before what was priced afterwards: runs from before Waymark kept costs, or before a price was known.
- **No price** means that no list names the model. Give it one on the Stats page and its runs are priced. A list that names it later goes before yours.
- **A useful run** did or found something. Its figure shares everything, also quiet checks and failures, among the useful runs: that is what one result costs you.
- A cost stays when its run is removed after 30 days, and when its agent is deleted: last month's total does not shrink.
- Days here are those of your own calendar. The daily limit counts UTC days.

It is a close estimate, not a bill: discounts, taxes and tools a provider charges for apart are not in it. What counts is the invoice of your provider.

To switch the reading off, set `Waymark:Agents:ReadPrices` to `false` and restart. Costs are then worked out with the last prices, or stay as tokens when there are none.
## Limits, costs and safety

| | |
|---|---|
| Running at once | 4 by default, `Waymark:Agents:MaxConcurrent` 1 to 8; one task per agent |
| Per task | 30 model turns, 15 minutes (each set per agent: 1 to 100 turns, 30 seconds to 2 hours). An answer has no length limit of its own |
| Per day | 2 million tokens per agent by default, counted per UTC day; 0 means no budget |
| Agents calling agents | only those under Hand-offs, never itself, no loops, 3 levels (`Waymark:Agents:MaxDepth`, 0 to 8), 10 open tasks per asking task, waits that would deadlock refused |
| Conversations | 30 turns each (`Waymark:Agents:MaxTurnsPerThread`), one open turn at a time, kept 7 days after the last use (`Waymark:Agents:ThreadRetentionDays`) |
| Clients calling agents | any agent that is on, 50 open tasks per client |
| Agents Claude creates | 5 per request, 10 requests waiting at once, 5 temporary agents at once, 60 minutes idle, 2 million tokens a day together; all but the first two are yours to set |
| Jobs | every 5 minutes at most, 20 per agent, skipped while the last run is still open |
| Approvals | Ask me first waits for you for 10 minutes (`Waymark:Agents:ApprovalTimeoutMinutes`, 1 to 60), then refuses. A request to create or change agents waits 30 (`Waymark:Agents:RequestTimeoutMinutes`, 1 to 1440) |
| History | task records are kept 30 days (`Waymark:Agents:RetentionDays`, 1 to 365) |
| Prices | read from Anthropic's price list every 15 minutes (`Waymark:Agents:ReadPrices`, `true` or `false`) |
| On the trail | the newest 300 runs since your last visit, 60 more with each step back |
| On the wall | up to 10 questions and 2 reports from one run; an answer is told to agents that ask again for 14 days; what was kept off is shown for 14 days |

**Cost.** Every run spends tokens with your provider, billed to your key, and Waymark shows what that is in dollars: on the wall, on the Stats page, beside each run and each agent, and next to the daily limit. See [What your agents cost](#what-your-agents-cost). The limit itself counts tokens: input, output and what is written to the cache. Tokens only read from the cache cost far less and do not count against it, but they are in the dollars. Cheaper models such as Haiku suit steady background work; repeated prompts are cached, which brings the cost of a run down.

**Safety.** An agent is a client like any other, with less power, not more:

- Its credential lives only as long as its task, holds only its tools and workspaces, and is revoked when the task ends.
- Every call passes the same pipeline: **Pause all**, the tool switches, command gates, secret hiding and the audit trail.
- Approvals still happen only on this computer. An agent can't approve anything, for itself or for another agent.
- A refusal is final for an agent too: its prompt tells it not to look for another way to the same effect.

## Troubleshooting

| You see | What to do |
|---|---|
| Base camp says agents don't run | Waymark runs in `--stdio` mode, or `Waymark:Agents:Enabled` is `false`. Start Waymark normally, or switch it back on. |
| Tasks stay queued | The agent is busy (one task at a time), its daily budget is spent, the provider key is missing or failing (**Setup > Agent providers > Test**), or all running slots are used. Base camp's **Team** says why, with a button to put it right. Claude hears the same reason when it gives the agent work (all running slots used excepted), and is asked to tell you. Raise the budget in the agent's settings and the waiting tasks start at once. |
| Tasks of a connected app's agent stay queued | The app is signed out or disconnected: sign in again on the **Connectors** page and they start |
| "It needs the agents tool" under Hand-offs | You chose agents it may hand work to, but it lacks the `agents` tool. Press **Give it the tool**. |
| "may not call" or "would loop" refusals | Working as designed: add the agent under **Hand-offs**, or let the called agent finish and answer. |
| "no longer kept" or "has used its turns" when asking more | The conversation expired or is full. Start a new one, and say what the old one settled. |
| "still works on turn" when asking more | One turn at a time: wait for the answer, then ask. |
| An agent whose name starts with `tmp-` is gone | It was temporary and its idle time was over. Claude can make another; press **Keep** next time. |
| "There may be 5 temporary agents at once" | Wait until one ends, keep or delete one, or raise the number under **What Claude may do**. |
| Tasks of temporary agents wait: the shared budget is spent | Raise it under **What Claude may do**, or keep the agent, which gives it a budget of its own. |
| A job never runs | It's switched off, its agent is off, or its workspace was switched off. **Schedule** in the agent's settings shows each job's next run, or Off. |
| The trail says "1 new run" | Work came in while you were reading. It waits, so the text does not move under your eyes: press the button to bring it in on top. |
| Runs you did read show as new again | Your place moves when the sign **You were here** has been on screen for a moment. Scroll down to it, or read the rest next time. |
| Two questions on the wall are really the same | `wm-herald` merges them; is it on? It is under **Team**, and until it is on, questions show as they were asked. Once it is on, **Merge them now** on the wall has it sort the ones that were shown before. |
| One question on the wall is really two | Open its menu, **How it was asked**, and press **Not the same question** beside the one that differs. |
| An agent asks something you never want to hear again | **Do not ask me this again** in the question's menu. Agents are then told to decide it themselves. |
| A report you expected is not on the wall | Look under **Kept off the wall**: it says why, and **Put it on the wall** corrects it. A rule in your own words there prevents the next one. |
| "wm-herald is sorting" stays for long | Its budget may be spent or the key missing: **Team** lists it under **Needs you** with the reason. **Show them as they are** does not wait for it. |
| "The answer was cut off" | Rare: the answer was longer than the model can write in one reply. What it wrote and read is kept: ask for the rest, or for one part at a time. |
| A task failed | Open it in the agent's chat: the reason is under the answer, with a button for what to do next. Open its calls to see their full input and output; they are also in **Audit** under `agent:<name>`. |
| "The provider did not accept the key" | Save a working key on **Setup > Agent providers** and press **Test**. |
| "The provider refused the request" | Most often a model id it does not know: **Check the model** opens the list of those your key can use. |
| "no price" beside a run or a model | No price list names that model, which is usual for a gateway with names of its own. Open **Stats > What your agents cost** and give it a price: what already ran on it is priced at once. |
| "about" before a cost | It ran before its price was known, so it was worked out afterwards from its tokens. Limits and comparisons in dollars say it too: they are estimates. |
| A line says the prices could not be read | The last ones go on counting, and Waymark tries again every 15 minutes. **Try again** under the figures on the Stats page tries at once. |
| "Its settings were changed somewhere else" when saving | Another tab or an update of Waymark saved the agent after you opened it. Those changes are in the fields now, beside yours: check them and save again. |
