using System.Globalization;
using System.Text.Json;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Core.Workspaces;

namespace Waymark.Host.Ui;

/// <summary>What wakes an agent: a job, a Waymark event, another agent that may call it, or anyone who asks.</summary>
public enum AgentWakeKind
{
    Job,
    Event,
    Caller,
    OnDemand
}

/// <param name="Title">The longer text for a tooltip: the job's task, the event's meaning.</param>
public sealed record AgentWake(AgentWakeKind Kind, string Label, string? Title = null, long? AgentId = null);

/// <summary>The figures at the top of the Agents page; every one comes from what the page already loads.</summary>
/// <param name="BudgetToday">The summed daily budgets of the agents that are on and have one; 0 when none has.</param>
/// <param name="BudgetUsedToday">Today's tokens of those same agents, so the share of the budget compares like with like.</param>
/// <param name="NextJob">The enabled job of an enabled agent that runs soonest, with its agent's name.</param>
public sealed record AgentsPulse(
    int On,
    int Total,
    int BuiltIn,
    int Running,
    int Queued,
    long TokensToday,
    long BudgetToday,
    int WaitingForYou,
    (AgentJob Job, string AgentName)? NextJob,
    long BudgetUsedToday = 0);

/// <summary>One line of the activity list: a task and how far it is indented under the task that handed it on.</summary>
public sealed record AgentActivityRow(AgentTask Task, int Level);

public enum TranscriptKind
{
    Note,
    Said,
    Call,
    Error
}

public enum TranscriptFilter
{
    All,
    Said,
    Calls,
    Errors
}

/// <summary>One row of a task's transcript: a call and what came back are one row, so the transcript reads as what happened.</summary>
/// <param name="Text">What was said, the note, or the call's arguments.</param>
/// <param name="Result">What a call got back; null while it runs, or for anything that is not a call.</param>
public sealed record TranscriptRow(TranscriptKind Kind, string Text, string? Tool, string? Result, bool IsError, DateTimeOffset At);

/// <summary>One agent in the chain of an agent's page: how deep it sits and the agent that may hand it work.</summary>
public sealed record AgentChainLink(AgentDefinition Agent, int Level, long? From);

/// <summary>A piece of the New agent page's sentence; the strong ones are what the owner chose.</summary>
public sealed record SentencePart(string Text, bool Strong = false);

/// <summary>A Ctrl K entry for an agent or one of its jobs.</summary>
public sealed record AgentPaletteEntry(string Title, string Href, string Hint, string Keywords);

public static partial class AgentsView
{
    /// <summary>The trigger kinds of built-in agents, in words.</summary>
    public static string TriggerLabel(string on) => on switch
    {
        BuiltInTriggerKinds.MemoryRepairs => "Memory drift",
        BuiltInTriggerKinds.IndexCompleted => "Workspace indexed",
        BuiltInTriggerKinds.MemorySaved => "Memory saved",
        _ => on,
    };

    public static string TriggerTitle(BuiltInTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        var what = trigger.On switch
        {
            BuiltInTriggerKinds.MemoryRepairs => "A workspace's repair queue has items agents may fix",
            BuiltInTriggerKinds.IndexCompleted => "A workspace finished indexing and has no flows yet",
            BuiltInTriggerKinds.MemorySaved => "Flows or notes changed in a workspace (not by this agent itself)",
            _ => trigger.On,
        };
        return $"{what}; at most once every {CooldownText(trigger.CooldownMinutes)} per workspace. Set by Waymark.";
    }

    /// <summary>60 min, 24 h, 2 d.</summary>
    public static string CooldownText(int minutes) => minutes switch
    {
        < 60 => $"{minutes} min",
        _ when minutes % 1440 == 0 => $"{minutes / 1440} d",
        _ when minutes % 60 == 0 => $"{minutes / 60} h",
        _ => $"{minutes} min",
    };

    /// <summary>The agents that may hand work to this one (their May call list names it), by name.</summary>
    public static IReadOnlyList<AgentDefinition> Callers(AgentDefinition agent, IReadOnlyList<AgentDefinition> all)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(all);
        return [.. all.Where(other => other.Id != agent.Id && other.Settings.Delegates.Contains(agent.Id)).OrderBy(other => other.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// What gets this agent working, in the order the row shows it: its jobs that are on, the Waymark events it wakes on, the agents that may call
    /// it, and always "On demand" (the owner and MCP clients can give any agent that is on work).
    /// </summary>
    public static IReadOnlyList<AgentWake> Wakes(AgentDefinition agent, IReadOnlyList<AgentJob> jobs, IReadOnlyList<BuiltInTrigger> triggers, IReadOnlyList<AgentDefinition> all)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(triggers);
        var wakes = new List<AgentWake>();
        wakes.AddRange(jobs
            .Where(job => job.AgentId == agent.Id && job.Settings.Enabled)
            .OrderBy(job => job.Settings.Name, StringComparer.Ordinal)
            .Select(job => new AgentWake(AgentWakeKind.Job, AgentJobRules.ShortDescribe(job.Settings), $"Job {job.Settings.Name}: {AgentJobRules.Describe(job.Settings)}")));
        wakes.AddRange(triggers.Select(trigger => new AgentWake(AgentWakeKind.Event, TriggerLabel(trigger.On), TriggerTitle(trigger))));
        wakes.AddRange(Callers(agent, all).Select(caller => new AgentWake(AgentWakeKind.Caller, caller.Name, $"{caller.Name} may hand it work", caller.Id)));
        wakes.Add(new AgentWake(AgentWakeKind.OnDemand, "On demand", "You, Claude and other MCP clients can give it work while it is on."));
        return wakes;
    }

    /// <summary>The figures at the top of the Agents page.</summary>
    public static AgentsPulse Pulse(IReadOnlyList<AgentOverviewRow> rows, IReadOnlyList<AgentJob> jobs, int waitingForYou)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(jobs);
        var on = rows.Where(row => row.Agent.Settings.Enabled).ToList();
        var names = rows.ToDictionary(row => row.Agent.Id, row => row.Agent);
        var next = jobs
            .Where(job => job.Settings.Enabled && job.NextRunUtc is not null && names.TryGetValue(job.AgentId, out var owner) && owner.Settings.Enabled)
            .OrderBy(job => job.NextRunUtc)
            .ThenBy(job => job.Id)
            .FirstOrDefault();
        var budgeted = on.Where(row => row.Agent.Settings.Limits.DailyTokenBudget > 0).ToList();
        return new AgentsPulse(
            on.Count,
            rows.Count,
            rows.Count(row => row.Agent.IsBuiltIn),
            rows.Sum(row => row.Summary.Running),
            rows.Sum(row => row.Summary.Queued),
            rows.Sum(row => row.Summary.TokensToday),
            budgeted.Sum(row => row.Agent.Settings.Limits.DailyTokenBudget),
            waitingForYou,
            next is null ? null : (next, names[next.AgentId].Name),
            budgeted.Sum(row => row.Summary.TokensToday));
    }

    /// <summary>A share of a budget as a whole percent from 0 to 100; 0 when there is no budget.</summary>
    public static int Percent(long used, long budget) =>
        budget <= 0 ? 0 : (int)Math.Clamp(used * 100 / budget, 0, 100);

    /// <summary>
    /// The state of an agent's row, with one more than <see cref="StateOf(AgentOverviewRow)"/>: a call of it that waits for the owner comes first,
    /// because nothing moves until the owner decides.
    /// </summary>
    public static (StatusState State, string Text) StateOf(AgentOverviewRow row, int callsWaiting) =>
        callsWaiting > 0 ? (StatusState.Attention, "Waiting for you") : StateOf(row);

    /// <summary>
    /// The activity list with handed-on work under the task that handed it on. A task whose parent is on the page goes under it (oldest first);
    /// one whose parent is not stays a top line and says "from #n". The order of the top lines is the page's (newest first).
    /// </summary>
    public static IReadOnlyList<AgentActivityRow> ActivityRows(IReadOnlyList<AgentTask> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        var onPage = tasks.Select(task => task.Id).ToHashSet();
        var children = tasks
            .Where(task => task.ParentTaskId is { } parent && parent != task.Id && onPage.Contains(parent))
            .GroupBy(task => task.ParentTaskId!.Value)
            .ToDictionary(group => group.Key, group => group.OrderBy(task => task.Id).ToList());
        var rows = new List<AgentActivityRow>(tasks.Count);
        var placed = new HashSet<long>();
        foreach (var task in tasks.Where(task => task.ParentTaskId is not { } parent || parent == task.Id || !onPage.Contains(parent)))
        {
            Add(task, 0);
        }

        // A loop of parent links (never written by Waymark, but a damaged row could) leaves tasks unplaced: show them flat rather than lose them.
        foreach (var task in tasks.Where(task => !placed.Contains(task.Id)))
        {
            Add(task, 0);
        }

        return rows;

        void Add(AgentTask task, int level)
        {
            if (!placed.Add(task.Id))
            {
                return;
            }

            rows.Add(new AgentActivityRow(task, level));
            foreach (var child in children.GetValueOrDefault(task.Id) ?? [])
            {
                Add(child, Math.Min(level + 1, AgentDelegation.MaxDepth));
            }
        }
    }

    /// <summary>
    /// The transcript as rows: each call joined with the result that follows it, what the model said, Waymark's notes and errors. A result with no
    /// call before it (a transcript cut at its limit) still gets its own row.
    /// </summary>
    public static IReadOnlyList<TranscriptRow> Transcript(IReadOnlyList<StoredAgentStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var rows = new List<TranscriptRow>(steps.Count);
        var open = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        foreach (var stored in steps.OrderBy(step => step.Seq))
        {
            var step = stored.Step;
            switch (step.Kind)
            {
                case AgentStepKind.ToolCall:
                    var tool = step.Tool ?? string.Empty;
                    if (!open.TryGetValue(tool, out var waiting))
                    {
                        open[tool] = waiting = new Queue<int>();
                    }

                    waiting.Enqueue(rows.Count);
                    rows.Add(new TranscriptRow(TranscriptKind.Call, step.Text, step.Tool, null, false, stored.CreatedUtc));
                    break;
                case AgentStepKind.ToolResult when step.Tool is { } name && open.TryGetValue(name, out var calls) && calls.Count > 0:
                    var index = calls.Dequeue();
                    rows[index] = rows[index] with { Result = step.Text, IsError = step.IsError };
                    break;
                case AgentStepKind.ToolResult:
                    rows.Add(new TranscriptRow(TranscriptKind.Call, string.Empty, step.Tool, step.Text, step.IsError, stored.CreatedUtc));
                    break;
                case AgentStepKind.Text:
                    rows.Add(new TranscriptRow(TranscriptKind.Said, step.Text, null, null, false, stored.CreatedUtc));
                    break;
                case AgentStepKind.Error:
                    rows.Add(new TranscriptRow(TranscriptKind.Error, step.Text, step.Tool, null, true, stored.CreatedUtc));
                    break;
                default:
                    rows.Add(new TranscriptRow(step.IsError ? TranscriptKind.Error : TranscriptKind.Note, step.Text, step.Tool, null, step.IsError, stored.CreatedUtc));
                    break;
            }
        }

        return rows;
    }

    public static IReadOnlyList<TranscriptRow> Filter(IReadOnlyList<TranscriptRow> rows, TranscriptFilter filter)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return filter switch
        {
            TranscriptFilter.Said => [.. rows.Where(row => row.Kind == TranscriptKind.Said)],
            TranscriptFilter.Calls => [.. rows.Where(row => row.Kind == TranscriptKind.Call)],
            TranscriptFilter.Errors => [.. rows.Where(row => row.IsError || row.Kind == TranscriptKind.Error)],
            _ => rows,
        };
    }

    /// <summary>
    /// What a task changed, from its transcript: "2 file changes, 1 flow saved, 3 notes saved". Only calls that succeeded count. Null when it
    /// changed nothing.
    /// </summary>
    public static string? TaskChanges(IReadOnlyList<TranscriptRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        int files = 0, flows = 0, notes = 0;
        foreach (var row in rows.Where(row => row.Kind == TranscriptKind.Call && row.Result is not null && !row.IsError))
        {
            switch (row.Tool)
            {
                case "file_edit_lines" or "file_write" or "file_replace" or "file_move" or "file_delete" or "folder_create" or "folder_move" or "folder_delete":
                    files++;
                    break;
                case "memory_save":
                    var action = ActionOf(row.Text);
                    if (action is "save_feature_map" or "delete_feature_map")
                    {
                        flows++;
                    }
                    else if (action is not null)
                    {
                        notes++;
                    }

                    break;
            }
        }

        var parts = new List<string>(3);
        if (files > 0)
        {
            parts.Add(files == 1 ? "1 file change" : $"{files} file changes");
        }

        if (flows > 0)
        {
            parts.Add(flows == 1 ? "1 flow saved" : $"{flows} flows saved");
        }

        if (notes > 0)
        {
            parts.Add(notes == 1 ? "1 note saved" : $"{notes} notes saved");
        }

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    /// <summary>What a cancel did, for the snackbar: "Task #21 is cancelled, with 2 tasks it handed on."</summary>
    public static string CancelText(long taskId, AgentCancelOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var handedOn = outcome.HandedOn switch
        {
            0 => string.Empty,
            1 => ", with 1 task it handed on",
            var n => $", with {n} tasks it handed on",
        };
        return outcome.Cancelled
            ? $"Task #{taskId} is cancelled{handedOn}."
            : outcome.HandedOn > 0 ? $"Task #{taskId} had already ended; {outcome.HandedOn} task(s) it handed on were cancelled." : $"Task #{taskId} had already ended.";
    }

    /// <summary>
    /// The figures at the end of a task's line: a queued task's priority; a running one's time, calls and tokens; an ended one's age, then its time
    /// and tokens only when it ran (a task cancelled before it started has neither).
    /// </summary>
    public static string TaskLineMeta(AgentTask task, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        switch (task.Status)
        {
            case AgentTaskStatus.Queued:
                return $"priority {task.Priority.ToString(CultureInfo.InvariantCulture)}";
            case AgentTaskStatus.Running:
                return $"{Duration(task, now)} · {(task.ToolCalls == 1 ? "1 call" : $"{task.ToolCalls.ToString(CultureInfo.InvariantCulture)} calls")} · {Tokens(task.Usage.Total)}";
        }

        var parts = new List<string>(3) { DisplayFormat.Ago(task.FinishedUtc ?? task.CreatedUtc, now) };
        if (task.StartedUtc is not null)
        {
            parts.Add(Duration(task, now));
        }

        if (task.Usage.Total > 0)
        {
            parts.Add(Tokens(task.Usage.Total));
        }

        return string.Join(" · ", parts);
    }
    /// <summary>The words of a fix button.</summary>
    public static string FixLabel(AgentEndFix fix) => fix switch
    {
        AgentEndFix.RaiseLimits => "Raise the limits",
        AgentEndFix.AddKey => "Check the key",
        AgentEndFix.ChangeTools => "Give it tools",
        AgentEndFix.Resume => "Run again after resuming",
        AgentEndFix.AllowWorkspace => "Allow Waymark agents there",
        _ => "Run again",
    };

    /// <summary>
    /// The agents this one may hand work to, and the ones those may hand work to, as deep as a chain may go; an agent already on the path is not
    /// repeated, as the agents tool would refuse that call.
    /// </summary>
    public static IReadOnlyList<AgentChainLink> Chain(AgentDefinition agent, IReadOnlyList<AgentDefinition> all)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(all);
        var byId = all.ToDictionary(other => other.Id);
        var links = new List<AgentChainLink>();
        Walk(agent, 1, [agent.Id]);
        return links;

        void Walk(AgentDefinition from, int level, HashSet<long> path)
        {
            if (level > AgentDelegation.MaxDepth)
            {
                return;
            }

            foreach (var id in from.Settings.Delegates.Order())
            {
                if (!byId.TryGetValue(id, out var next) || path.Contains(id))
                {
                    continue;
                }

                links.Add(new AgentChainLink(next, level, from.Id));
                Walk(next, level + 1, [.. path, id]);
            }
        }
    }

    /// <summary>
    /// The workspaces Give work offers for an agent: open workspaces its own list allows and, for one of Waymark's agents, only those that let
    /// Waymark's agents in (the same rule the queue applies).
    /// </summary>
    public static IReadOnlyList<string> GiveWorkspaces(AgentDefinition agent, IReadOnlyList<Workspace> open)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(open);
        return [.. open
            .Where(workspace => workspace.Enabled && AgentRules.AllowsWorkspace(agent.Settings.Workspaces, workspace.Name) && (!agent.IsBuiltIn || BuiltInAgents.WorksIn(workspace)))
            .Select(workspace => workspace.Name)];
    }

    /// <summary>
    /// The agents that may work in one workspace, as its card and page show them: the owner's agents its list allows, and Waymark's agents only
    /// when the workspace lets them in.
    /// </summary>
    public static IReadOnlyList<AgentOverviewRow> AgentsIn(Workspace workspace, IReadOnlyList<AgentOverviewRow> rows)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return [.. AgentsIn(workspace.Name, rows).Where(row => !row.Agent.IsBuiltIn || BuiltInAgents.WorksIn(workspace))];
    }

    /// <summary>
    /// A workspace card's agents line: "3 agents may work here · 1 on · 1 working". Tokens are left out: an agent's count covers every workspace
    /// it worked in, so it would read as this workspace's.
    /// </summary>
    public static string WorkspaceAgentsText(IReadOnlyList<AgentOverviewRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var on = rows.Count(row => row.Agent.Settings.Enabled);
        var working = rows.Count(row => row.Summary.Running > 0);
        var text = $"{rows.Count} {(rows.Count == 1 ? "agent" : "agents")} may work here · {on} on";
        return working > 0 ? $"{text} · {working} working" : text;
    }

    /// <summary>The agents that may work in a workspace: those with no workspace list, and those whose list names it.</summary>
    public static IReadOnlyList<AgentOverviewRow> AgentsIn(string workspace, IReadOnlyList<AgentOverviewRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return [.. rows.Where(row => AgentRules.AllowsWorkspace(row.Agent.Settings.Workspaces, workspace)).OrderBy(row => row.Agent.IsBuiltIn ? 1 : 0).ThenBy(row => row.Agent.Name, StringComparer.Ordinal)];
    }

    /// <summary>The header's activity chip: calls in progress and agents at work.</summary>
    public static string ActiveText(int calls, int agents)
    {
        var callText = calls switch
        {
            0 => null,
            1 => "1 call in progress",
            _ => $"{calls} calls in progress",
        };
        var agentText = agents switch
        {
            0 => null,
            1 => "1 agent working",
            _ => $"{agents} agents working",
        };
        return (callText, agentText) switch
        {
            (null, null) => "Idle",
            ({ } only, null) => only,
            (null, { } only) => only,
            _ => $"{callText} · {agentText}",
        };
    }

    /// <summary>Ctrl K entries: give work to each agent that is on, open each agent, open each job's agent page.</summary>
    public static IReadOnlyList<AgentPaletteEntry> PaletteEntries(IReadOnlyList<AgentDefinition> agents, IReadOnlyList<AgentJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(jobs);
        var entries = new List<AgentPaletteEntry>();
        foreach (var agent in agents.OrderBy(agent => agent.Name, StringComparer.Ordinal))
        {
            var id = agent.Id.ToString(CultureInfo.InvariantCulture);
            if (agent.Settings.Enabled)
            {
                entries.Add(new AgentPaletteEntry($"Give work to {agent.Name}", $"agents?give={id}", "Agent · queue a task", "run task queue agent " + agent.Settings.Description));
            }

            entries.Add(new AgentPaletteEntry($"Open {agent.Name}", $"agents/{id}", agent.Settings.Enabled ? "Agent" : "Agent · off", "agent " + agent.Settings.Description));
        }

        var names = agents.ToDictionary(agent => agent.Id, agent => agent.Name);
        foreach (var job in jobs.Where(job => names.ContainsKey(job.AgentId)).OrderBy(job => job.Settings.Name, StringComparer.Ordinal))
        {
            entries.Add(new AgentPaletteEntry(
                $"Open job {job.Settings.Name}",
                $"agents/{job.AgentId.ToString(CultureInfo.InvariantCulture)}/{AgentSections.Automation.Slug}",
                $"Job of {names[job.AgentId]} · {AgentJobRules.ShortDescribe(job.Settings)}",
                "job schedule cron " + names[job.AgentId]));
        }

        foreach (var template in AgentTemplates.All)
        {
            entries.Add(new AgentPaletteEntry($"New agent: {template.Title}", $"agents/new?from={template.Id}", "Agents · " + template.Line, "new create agent template"));
        }

        return entries;
    }

    /// <summary>The line under the name field.</summary>
    public static string NameStatusText(AgentNameStatus status, string name) => status switch
    {
        AgentNameStatus.Free => $"Free. Its calls show as {AgentRules.ClientIdOf(name.Trim().ToLowerInvariant())} in the audit trail.",
        AgentNameStatus.Taken => "Another agent has this name.",
        AgentNameStatus.Reserved => $"Names starting with '{BuiltInAgents.NamePrefix}' are kept for Waymark's built-in agents.",
        AgentNameStatus.Invalid => "2 to 40 lower-case letters, digits or single hyphens, such as release-notes.",
        _ => "Lower-case words joined by hyphens, such as release-notes.",
    };

    /// <summary>
    /// The New agent page's sentence: "When you or another agent asks, release-scribe reads code, memory and packages in Waymark, never changes
    /// files, and stops at 300k tokens a day."
    /// </summary>
    /// <param name="when">What starts it, in words ("you or another agent asks", "it is Fridays at 17:00, or someone asks").</param>
    /// <param name="does">What its tools let it do ("reads code, memory and packages").</param>
    public static IReadOnlyList<SentencePart> Sentence(AgentForm form, string when, string does, IReadOnlyList<string> delegateNames)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(delegateNames);
        var name = string.IsNullOrWhiteSpace(form.Name) ? "the new agent" : form.Name.Trim().ToLowerInvariant();
        var where = form.Workspaces.Count switch
        {
            0 => "any workspace",
            1 => form.Workspaces.First(),
            var n => $"{n} workspaces",
        };
        var changesFiles = form.Tools.Any(tool => tool.StartsWith("file_", StringComparison.Ordinal) || tool.StartsWith("folder_", StringComparison.Ordinal));
        var guard = !changesFiles
            ? "never changes files"
            : form.ApprovalMode == AgentApprovalMode.Ask ? "asks you before each file change" : "changes files without asking";
        var parts = new List<SentencePart>
        {
            new("When "),
            new(when, true),
            new(", "),
            new(name, true),
            new(" "),
            new(does, true),
            new(" in "),
            new(where, true),
            new(", "),
            new(guard),
        };
        if (delegateNames.Count > 0)
        {
            parts.Add(new(", may hand work to "));
            parts.Add(new(string.Join(", ", delegateNames), true));
        }

        parts.Add(new(", and "));
        parts.Add(long.TryParse(form.DailyTokenBudget.Replace(",", string.Empty, StringComparison.Ordinal).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var budget) && budget > 0
            ? new SentencePart($"stops at {Tokens(budget)} tokens a day", true)
            : new SentencePart("has no daily token budget", true));
        parts.Add(new("."));
        return parts;
    }

    /// <summary>What a set of tools lets an agent do, in a few words.</summary>
    public static string DoesText(IReadOnlyCollection<string> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        if (tools.Count == 0)
        {
            return "has no tools yet";
        }

        var reads = tools.Any(tool => tool.StartsWith("code_", StringComparison.Ordinal));
        var memory = tools.Contains("memory_save");
        var packages = tools.Any(tool => tool.StartsWith("pkg_", StringComparison.Ordinal));
        var files = tools.Any(tool => tool.StartsWith("file_", StringComparison.Ordinal));
        var commands = tools.Any(tool => tool.StartsWith("cmd_", StringComparison.Ordinal));
        var hands = tools.Contains(AgentPrompt.AgentToolName);
        var verbs = new List<string>(4);
        if (reads || packages)
        {
            verbs.Add(packages ? "reads code and packages" : "reads code");
        }

        if (memory)
        {
            verbs.Add("keeps memory");
        }

        if (files)
        {
            verbs.Add("edits files");
        }

        if (commands)
        {
            verbs.Add("runs commands");
        }

        if (hands)
        {
            verbs.Add("hands work on");
        }

        return verbs.Count switch
        {
            0 => $"uses {tools.Count} tools",
            1 => verbs[0],
            _ => string.Join(", ", verbs.Take(verbs.Count - 1)) + " and " + verbs[^1],
        };
    }

    /// <summary>The <c>action</c> of a memory_save call's arguments, or null when they are cut or not JSON.</summary>
    private static string? ActionOf(string arguments)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("action", out var action)
                && action.ValueKind == JsonValueKind.String
                    ? action.GetString()
                    : null;
        }
        catch (JsonException)
        {
            // The transcript keeps a shortened copy of long arguments: count the call as a note rather than drop it.
            return arguments.Contains("save_feature_map", StringComparison.Ordinal) ? "save_feature_map" : arguments.Contains("note", StringComparison.Ordinal) ? "note" : null;
        }
    }
}
