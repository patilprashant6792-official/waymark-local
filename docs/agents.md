# Background agents

Waymark can run its own AI workers on your computer: **background agents**. Each one is a Claude model with your instructions, the Waymark tools you allow, the workspaces you allow, and a budget. They take work from you, from Claude in a chat, from a schedule, or from each other, and they report back with a written answer. Everything they do goes through the same tool pipeline, gates, secret hiding and audit trail as any client.

This page explains what an agent is, how work reaches one, how agents call each other, how Claude in a chat uses them, and how scheduled jobs work, with scenarios for each.

- [Why use agents](#why-use-agents)
- [What an agent is](#what-an-agent-is)
- [Set up your first agent](#set-up-your-first-agent)
- [Built-in agents](#built-in-agents)
- [How work reaches an agent: one queue](#how-work-reaches-an-agent-one-queue)
- [Claude in a chat calls your agents](#claude-in-a-chat-calls-your-agents)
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
| **Parallel work** | One thing at a time. | Several agents work at once (2 by default, up to 8), each on its own task. |
| **Cost** | Routine work runs on the model you chat with. | Routine work runs on a cheaper model you pick per agent, such as Claude Haiku. |
| **Routine** | Someone has to remember to ask. | Jobs run on a schedule: every weekday at 09:00, every hour, every 30 minutes. |

Good work for an agent is **self-contained**: it can be described in a prompt without the chat's history, and its answer is short enough to read in one go. "Bring the flows of the files changed today up to date", "check that flow 174 still matches the code", "list the public API of this package at version 4.2 that we call" are good. "Help me with this" is not.

## What an agent is

You create agents on the **Agents** page (**New agent**). Each has:

| Setting | What it does |
|---|---|
| **Name and description** | A name such as `memory-curator` (lower-case words joined by hyphens). Its tool calls show as `agent:memory-curator` on Live and in the audit trail, and it is the author of the notes it writes. The description says what it is for; other agents and Claude read it to decide whether to give it work. |
| **Model** | The provider and model id, for example Anthropic and `claude-haiku-5-5`. The key is saved once on **Setup > Agent providers**, encrypted on this computer and sent only to the provider. Anthropic is the only provider today. |
| **Instructions** | What the agent is for and how it should work, up to 20,000 characters. Waymark adds the rest: that it works alone and unattended, which workspace it is in, who asked, and to finish with a summary. |
| **Tools** | The Waymark tools it may use. Waymark enforces this list on its side: the agent cannot see or call any other tool. Presets: **Memory** (code reading plus `memory_recall` and `memory_save`), **Reader** (every reading tool for code, memory and packages), **Editor** (Reader plus creating, editing and moving files, never deleting), **Orchestrator** (Reader plus the `agents` tool), or **Custom**. A tool switched off on the **Tools** page is off for agents too, and the command gates on **Commands** still apply. |
| **Workspaces** | The workspaces it may name. None selected means every workspace. A task can narrow it to one. |
| **Approvals** | **Run at once** or **Ask me first**, for tools that change files. Reading tools and memory never ask. With Ask, a call waits on your approvals bell like any other, and is refused if nobody decides within 10 minutes. |
| **Limits** | Model turns per task (default 30), output tokens per reply (4,096), time per task (15 minutes) and a daily token budget (2 million, per UTC day; 0 means none). An agent that spent its budget waits until the next day. |
| **May call** | The other agents it may give work to with the `agents` tool. Needs the `agents` tool, so the editor warns until you pick the Orchestrator preset or tick `agents` yourself. |
| **Jobs** | Scheduled work, added on the agent's page once it is saved. See [Scheduled jobs](#scheduled-jobs). |

Agents never read Waymark's overview or workspace guides, and they don't get the owner's workspace instructions. You teach each agent what it needs in its own instructions; see [Teaching an agent its tools](#teaching-an-agent-its-tools).

## Set up your first agent

1. **Setup > Agent providers:** save your Anthropic API key and press **Test**. It should list the models the key can use.
2. **Agents > New agent:** name `memory-curator`, model `claude-haiku-5-5`, preset **Memory**, one workspace, **Run at once**.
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

4. **Save**, then press **Run** on its row and give it a task: *"Check that every flow in this workspace still matches the code."*
5. Open the task from the **Tasks** list and watch the transcript fill in. When it ends, the **Summary** is its answer.

## Built-in agents

Some agents come with Waymark itself. Their names start with `wm-`, which is kept for them, and the Agents page marks them **Waymark**.

| Agent | Wakes up when | What it does |
|---|---|---|
| `wm-cartographer` | a workspace finishes indexing and has no flows yet; every 30 minutes; someone asks it | reads the code: maps every feature as a flow, then works out how the flows of an area work together and every place a change must reach. It briefs the steward on what it learns |
| `wm-memory-steward` | it gets a brief; flows or notes were saved; memory drifted and your repair mode is **automatic**; every hour | writes the notes: records your decisions with their reasons, keeps the architecture, area and how-to-change notes, spreads each finding to the flows it matters to, and repairs drift |

Both run on Claude Haiku, read code and write Waymark's memory only (no file changes, no commands), and stop for the day at their token budget.

**How they work with Claude.** Claude, in your chat, is the only one who hears what you decide and why. Waymark's overview tells it to hand that to the steward when it is settled, and to ask the cartographer when it needs every place a change must reach. The two also call each other: the cartographer briefs the steward, and the steward asks the cartographer when a note needs more of the code.

```text
  you ◄─► Claude ── decisions and reasons ──► wm-memory-steward ──► notes
             │                                   ▲        │
             └── "where must this change?" ──► wm-cartographer ──► flows
                                             (briefs / answers questions)
```

Work you or Claude ask for goes ahead of their schedule. In a workspace where Waymark's agents are off, Claude saves the notes itself.

**Starting them.** They are created switched off, so nothing runs until you say so. Once a provider key is saved, the Agents page shows a **Start the team** card with each agent and the most they can spend in a day. **Start the team** switches them on and gives them the work already waiting: a workspace indexed with no flows is mapped, and repairs waiting are fixed. **Not now** hides the card; you can still switch any of them on from its row.

**What is yours and what is Waymark's.** Waymark owns what each built-in agent *is*: its name, description, instructions, tools, the agents it calls and its per-task limits. Each Waymark release can improve them, and the next start applies that, so you get better agents without doing anything. You own how it *runs*: on or off, its model, its workspaces, its approvals, its daily budget and its jobs' on/off switches. Those settings survive every update. The editor shows the rest but won't change it, and a built-in agent can't be deleted.

**Making your own version.** Press **Duplicate** (on its row or its page). The copy is an ordinary agent named like the original without the prefix (`memory-steward-copy`), switched off, and yours to change. Updates never touch it.

**When Waymark drops one.** If a release no longer ships a built-in agent, the next start switches it off and marks it **retired**. Its history stays; duplicate it to keep using it.

**Triggers.** Besides jobs, a built-in agent can wake on Waymark's own events. A trigger queues one task per workspace at job priority, and not again within its cooldown (an hour for repairs, a day for mapping) or while the same task still waits or runs. Triggers only wake agents that are switched on, allowed in that workspace, and able to run.

**For authors: testing a draft team.** Built-in agents are JSON manifests (one per agent plus `team.json`), checked at start-up with the same rules as the editor; any error keeps the whole team out and the Agents page lists why. To try a draft without rebuilding Waymark, set `Waymark:Agents:BuiltInFolder` to a folder of manifests and restart. The Agents page then says they come from that folder. Remove the setting to go back.
## How work reaches an agent: one queue

Every piece of work, whoever asks, becomes a **task** in one queue. The queue starts the highest priority first, then the oldest:

| Who asks | Priority |
|---|---|
| You, with **Run** on the Agents page | 90 |
| Claude or another agent, with `priority: 'high'` | 80 |
| Claude or another agent, normal | 50 |
| A scheduled job | 0 |

```text
  You (Run) ──────────┐
  Claude (agents tool)┤                 ┌─► memory-curator  (one task at a time)
  Another agent ──────┼─► queue ─► worker┼─► planner
  A job's schedule ───┘  (by priority,   └─► reviewer
                          then oldest)     at most 2 running at once by default
```

- **One task per agent at a time.** A high-priority task for a busy agent starts when its current task ends.
- **Several agents at once.** The worker runs up to 2 tasks in parallel by default (`Waymark:Agents:MaxConcurrent`, 1 to 8). A task that is only waiting for another agent's answer doesn't count, so the work it waits for can always start.
- **Every task is recorded:** who asked, the priority, the workspace, the model, turns, tool calls, tokens (input, output and cached), the full transcript, and the final answer or why it stopped. Every tool call is also in **Audit** under `agent:<name>`, and on **Home** under the Agents family.
- **Cancel** any queued or running task from the Tasks list, or with the `agents` tool.

Agents don't run in `--stdio` mode (there's no MCP listener for them to connect to), or when `Waymark:Agents:Enabled` is `false`. The Agents page says so when either is the case.

## Claude in a chat calls your agents

Claude Code, claude.ai, or any connected MCP client gets the **`agents`** tool. Claude may give work to **any agent that is switched on**:

| Action | What it does |
|---|---|
| `list` | The agents, with their description, model, workspaces, state and jobs. Claude reads the descriptions to choose one. |
| `run` | Queue a task: `agent`, `prompt` (precise and self-contained, since the agent sees nothing of the chat), optional `workspace` and `priority` (`normal` or `high`), and `waitSeconds`: `0` to go on at once, or up to 45 to wait for the answer. |
| `status` | Where one task stands: queued with its place in line, running, or done with the answer. With `waitSeconds` it waits for the end. |
| `tasks` | The tasks this client asked for, newest first, filterable by agent and state. |
| `cancel` | Stop a task this client asked for, queued or running. |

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

## Agents that call agents

An agent with the `agents` tool (the **Orchestrator** preset) can give work to other agents and wait for their answers, from inside its own task. That's what lets a planner break a job into parts and hand them out.

**Who may call whom is yours to decide:**

- An agent may call **only the agents ticked under its May call**. Claude and other MCP clients may call any agent that is on.
- **Never itself.** It runs one task at a time, so the new task would wait behind the one asking for it.
- **No loops.** An agent already above it in the chain can't be called back (A → B → A is refused, and the refusal tells B to finish and let its answer go back to A).
- **At most 3 levels deep:** level 1 is work an agent gave out, up to level 3. Deeper is refused with "do the work yourself".
- **At most 10 open tasks per asking task**, so a loop in a prompt can't flood the queue.
- **No deadlocks.** A wait that could never end (the other agent is busy with work that is waiting for this one) is refused with a note, instead of hanging both.

The called agent is told who asked and from which task, and that its final message goes back as the answer, so it writes a complete, self-contained answer. On the parent task's page, **Work it gave other agents** lists every child task; each child's page shows *From agent:planner*, *for task #N*, its level and priority, and the answer it gave back. Delegated work runs at priority 50, or 80 with `priority: 'high'`, so it always goes ahead of scheduled jobs.

```text
  you ─Run─► planner (task #4, level 0)
               ├─ agents run ─► memory-curator (task #5, level 1)  ── answer ─┐
               ├─ agents run ─► reviewer       (task #6, level 1)  ── answer ─┤
               │                   └─ agents run ─► researcher (task #7, level 2)
               └◄────────────── collects answers, writes one report ◄────────┘
```

## Orchestration from prompts alone

There's no workflow designer. The shape of the work comes from two things you write: **May call** (who can reach whom) and each agent's **instructions** (when to hand off, to whom, and what to do with the answer). Change a prompt and the orchestration changes with it.

**Planner and specialists.** One orchestrator, several narrow agents.

```text
planner (Orchestrator, may call: memory-curator, reviewer, researcher)
  You coordinate. Split the task into parts that each fit one agent:
  - flows and notes → memory-curator
  - code review of a change → reviewer
  - package APIs and upgrade questions → researcher
  Give each a precise, self-contained prompt with the workspace and the files or flows involved.
  Queue the independent parts with waitSeconds 0, then wait for each with status.
  Report one combined answer: what each agent found, with flow names and ids, and anything left open.
```

**A pipeline.** Each stage hands its result to the next. With May call set A → B → C, a prompt such as *"After you list the changed files, ask the reviewer to review them, and pass its findings to memory-curator to update the flows they touch"* runs three agents in order, without you wiring anything.

**A second opinion.** A reviewer may call a second reviewer on a different model with the same diff, and report where they agree and disagree.

**Self-checking.** A writer agent (Editor preset, Ask me first) makes the change; its instructions say to ask a Reader-preset checker to verify it before finishing. The checker can't edit, so it can only report.

Tips that make prompt-driven orchestration reliable:

- Give every agent a **description that says when to use it**. Orchestrators pick agents by reading `agents list`.
- Tell the orchestrator to send **self-contained prompts**: the called agent sees nothing of the caller's context.
- Prefer **`waitSeconds: 0` for independent parts**, then `status` for each, so the parts run in parallel.
- Ask for answers with **names and ids** (flows, notes, files), so the orchestrator can merge them without re-reading.
- Keep the tree **shallow**: three levels is the hard limit, and one or two is usually enough.

## Scheduled jobs

A job is an agent's routine work: a prompt, an optional workspace, and a schedule. Add them on the agent's page under **Jobs**; every job also shows in the **Jobs** table on the Agents page.

- **Schedule:** a cron expression in a time zone (this computer's by default), or every N minutes (5 to 10,080). One-click presets: every 15 minutes, every hour, every 4 hours, every day at 09:00, weekdays at 09:00, Mondays at 08:00.
- **Checked before you save:** the editor shows the next three runs in your time zone, and refuses a schedule that runs more often than every 5 minutes ("Agents cost tokens on every run; choose a calmer schedule") or one that can never run.
- **Daylight saving is handled:** a time skipped by a clock change runs at the first moment after it, and a time that happens twice runs once.
- **Never piles up:** while a job's last task still waits or runs, it skips that time. A job that was due while Waymark was off runs once when it's back, then continues from then.
- **Lowest priority:** a job's task runs at priority 0, behind anything you, Claude or another agent asked for.
- **A switch per job:** switch one off and it queues nothing until you switch it on again. **Run now** queues it once, on demand. At most 20 jobs per agent.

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

## Scenarios

**Keep memory fresh while you work.** You and Claude build a feature in the chat. When the change is in, Claude queues memory-curator with *"Update the flows touched by changes in src/Loans since 14:00"* and carries on. The flows are current by the next chat, and none of the tracing filled your conversation.

**Review before you commit.** Claude asks the reviewer (Reader preset) to review the files it changed and waits up to 45 seconds a call. The reviewer reads in its own context, on a cheaper model, and returns a list of findings with file and line. Claude fixes them before you commit.

**Audit several repositories at once.** You ask Claude for a dependency audit of the backend, frontend and worker. Claude fans out three tasks to the researcher, one per workspace, with `waitSeconds: 0`, then collects three short reports. With `MaxConcurrent` at 3, all three run at the same time.

**A planner that runs a whole investigation.** You press **Run** on the planner: *"Find why returns sometimes charge a late fee twice."* The planner asks memory-curator for the return flow, asks the reviewer to read the late-fee steps and their callers, and asks the researcher to check the date library's API at the pinned version. It merges the answers into one report with the flows, files and suspected cause.

**Morning briefing.** A weekday 08:30 job on the planner asks each specialist for its overnight work and open problems, and writes one summary you read in the Tasks list over coffee.

**Onboarding a codebase.** A daily job on memory-curator traces one untraced feature a day and saves it as a flow. After a few weeks the workspace's main features are mapped, and every chat starts from them.

**Upgrade research without risk.** The researcher has the Reader preset only, so it reads package APIs (`pkg_find`, `pkg_outline`) and your code, and can change nothing. Its Monday job lists what a major upgrade would break, with the call sites.

## Limits, costs and safety

| | |
|---|---|
| Running at once | 2 by default, `Waymark:Agents:MaxConcurrent` 1 to 8; one task per agent |
| Per task | 30 model turns, 4,096 output tokens a reply, 15 minutes (each set per agent: 1 to 100 turns, 256 to 64,000 tokens, 30 seconds to 2 hours) |
| Per day | 2 million tokens per agent by default, counted per UTC day; 0 means no budget |
| Agents calling agents | only those under May call, never itself, no loops, 3 levels, 10 open tasks per asking task, waits that would deadlock refused |
| Clients calling agents | any agent that is on, 50 open tasks per client |
| Jobs | every 5 minutes at most, 20 per agent, skipped while the last run is still open |
| Approvals | Ask me first waits for you for 10 minutes (`Waymark:Agents:ApprovalTimeoutMinutes`, 1 to 60), then refuses |
| History | task records are kept 30 days (`Waymark:Agents:RetentionDays`, 1 to 365) |

**Cost.** Every run spends tokens with your provider, billed to your key. The Agents page shows each agent's tokens today against its budget, and each task its tokens in, out and cached. Cheaper models such as Haiku suit steady background work; repeated prompts are cached, which brings the cost of a run down.

**Safety.** An agent is a client like any other, with less power, not more:

- Its credential lives only as long as its task, holds only its tools and workspaces, and is revoked when the task ends.
- Every call passes the same pipeline: **Pause all**, the tool switches, command gates, secret hiding and the audit trail.
- Approvals still happen only on this computer. An agent can't approve anything, for itself or for another agent.
- A refusal is final for an agent too: its prompt tells it not to look for another way to the same effect.

## Troubleshooting

| You see | What to do |
|---|---|
| The Agents page says agents don't run | Waymark runs in `--stdio` mode, or `Waymark:Agents:Enabled` is `false`. Start Waymark normally, or switch it back on. |
| Tasks stay queued | The agent is busy (one task at a time), its daily budget is spent, the provider key is missing or failing (**Setup > Agent providers > Test**), or all running slots are used. The Agents page says why next to the agent. Claude hears the same reason when it gives the agent work (all running slots used excepted), and is asked to tell you. Raise the budget on the agent's page and the waiting tasks start at once. |
| "It needs the agents tool" in the editor | You ticked agents under May call without the `agents` tool. Pick the Orchestrator preset or tick `agents`. |
| "may not call" or "would loop" refusals | Working as designed: tick the agent under May call, or let the called agent finish and answer. |
| A job never runs | It's switched off, its agent is off, or its workspace was switched off. The Jobs table shows its next run, or Off. |
| A task failed | Open it: the reason is under the summary, and the transcript shows the last calls. The full input and output of every call is in **Audit** under `agent:<name>`. |
