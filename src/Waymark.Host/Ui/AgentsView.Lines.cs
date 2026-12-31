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

public enum TranscriptKind
{
    Note,
    Said,
    Call,
    Error
}

/// <summary>One row of a task's transcript: a call and what came back are one row, so the transcript reads as what happened.</summary>
/// <param name="Text">What was said, the note, or the call's arguments.</param>
/// <param name="Result">What a call got back; null while it runs, or for anything that is not a call.</param>
/// <param name="Intent">What a call asked for, in a few words.</param>
/// <param name="CallId">The call's row in the audit trail, once it came back.</param>
/// <param name="Took">From asking to getting it back, a wait for the owner included.</param>
/// <param name="Stopped">A call that never comes back: its task ended, or started again, first.</param>
public sealed record TranscriptRow(
    TranscriptKind Kind,
    string Text,
    string? Tool,
    string? Result,
    bool IsError,
    DateTimeOffset At,
    string? Intent = null,
    long? CallId = null,
    TimeSpan? Took = null,
    bool Stopped = false);

/// <summary>One agent in the chain of an agent's page: how deep it sits and the agent that may hand it work.</summary>
public sealed record AgentChainLink(AgentDefinition Agent, int Level, long? From);

/// <summary>A piece of the New agent page's sentence; the strong ones are what the owner chose.</summary>
public sealed record SentencePart(string Text, bool Strong = false);

/// <summary>A Ctrl K entry for an agent or one of its jobs.</summary>
public sealed record AgentPaletteEntry(string Title, string Href, string Hint, string Keywords);

public static partial class AgentsView
{
    /// <summary>How the line begins that Waymark writes each time a task starts.</summary>
    internal const string StartedNote = "Started with ";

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
    /// <param name="spentByDeleted">What agents that are gone by now spent today: the day's total does not shrink when one is deleted.</param>
    public static AgentsPulse Pulse(IReadOnlyList<AgentOverviewRow> rows, IReadOnlyList<AgentJob> jobs, int waitingForYou, long spentByDeleted = 0)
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
            rows.Sum(row => row.Summary.TokensToday) + spentByDeleted,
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
        callsWaiting > 0 ? (StatusState.Attention, "Needs you") : StateOf(row);

    /// <summary>
    /// The transcript as rows: each call joined with the result that follows it, what the model said, Waymark's notes and errors. A result with no
    /// call before it (a transcript cut at its limit) still gets its own row. A task that started again leaves the calls of its first try stopped.
    /// </summary>
    public static IReadOnlyList<TranscriptRow> Transcript(IReadOnlyList<StoredAgentStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var rows = new List<TranscriptRow>(steps.Count);
        var open = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        foreach (var stored in steps.OrderBy(step => step.Seq))
        {
            var step = stored.Step;
            if (step.Kind == AgentStepKind.Note && step.Text.StartsWith(StartedNote, StringComparison.Ordinal))
            {
                // Started again after Waymark stopped: calls of the first try get no answer any more, and must not take one of the second's.
                foreach (var index in open.Values.SelectMany(waiting => waiting))
                {
                    rows[index] = rows[index] with { Stopped = true };
                }

                open.Clear();
            }

            switch (step.Kind)
            {
                case AgentStepKind.ToolCall:
                    var tool = step.Tool ?? string.Empty;
                    if (!open.TryGetValue(tool, out var waiting))
                    {
                        open[tool] = waiting = new Queue<int>();
                    }

                    waiting.Enqueue(rows.Count);
                    rows.Add(new TranscriptRow(TranscriptKind.Call, step.Text, step.Tool, null, false, stored.CreatedUtc, step.Intent));
                    break;
                case AgentStepKind.ToolResult when step.Tool is { } name && open.TryGetValue(name, out var calls) && calls.Count > 0:
                    var index = calls.Dequeue();
                    rows[index] = rows[index] with { Result = step.Text, IsError = step.IsError, CallId = step.CallId, Took = stored.CreatedUtc - rows[index].At };
                    break;
                case AgentStepKind.ToolResult:
                    rows.Add(new TranscriptRow(TranscriptKind.Call, string.Empty, step.Tool, step.Text, step.IsError, stored.CreatedUtc, CallId: step.CallId));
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
            : outcome.HandedOn > 0 ? $"Task #{taskId} had already ended; {AgentWords.Count(outcome.HandedOn, "task")} it handed on {(outcome.HandedOn == 1 ? "was" : "were")} cancelled." : $"Task #{taskId} had already ended.";
    }

    /// <summary>The words of a fix button.</summary>
    public static string FixLabel(AgentEndFix fix) => fix switch
    {
        AgentEndFix.RaiseLimits => "Raise the limits",
        AgentEndFix.AddKey => "Check the key",
        AgentEndFix.ChangeTools => "Give it tools",
        AgentEndFix.ChangeModel => "Check the model",
        AgentEndFix.Resume => "Run again after resuming",
        AgentEndFix.AllowWorkspace => "Allow Waymark agents there",
        AgentEndFix.ChangeWorkspaces => "Check its workspaces",
        _ => "Run again",
    };

    /// <summary>
    /// The agents this one may hand work to, and the ones those may hand work to, as deep as a chain may go; an agent already on the path is not
    /// repeated, as the agents tool would refuse that call.
    /// </summary>
    /// <param name="maxDepth">How many levels deep the owner lets agents hand on work.</param>
    public static IReadOnlyList<AgentChainLink> Chain(AgentDefinition agent, IReadOnlyList<AgentDefinition> all, int maxDepth = AgentDelegation.DefaultMaxDepth)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(all);
        var byId = all.ToDictionary(other => other.Id);
        var links = new List<AgentChainLink>();
        Walk(agent, 1, [agent.Id]);
        return links;

        void Walk(AgentDefinition from, int level, HashSet<long> path)
        {
            if (level > maxDepth)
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

    /// <summary>What the field for an agent's news is for.</summary>
    public const string NewsLead = "What you want to hear from it on the wall, and what is only routine. wm-herald reads this too when it decides what you see. Leave it empty for the general rule.";

    /// <summary>The same for an agent whose news Waymark keeps: what the owner can do instead.</summary>
    public const string NewsKeptLead = "What you hear from it on the wall, and what is only routine. Waymark keeps this. Your own rules for the wall go before it: write them under Kept off the wall.";
    public const string NewsExample = "News: a failing build; a test that was removed.\nRoutine: a build that passed.";

    /// <summary>What an agent's kind means for whoever gives it work, under the choice in the editor.</summary>
    public static string KindText(AgentKind kind) => kind == AgentKind.Conversation
        ? "Whoever asked can ask more: it remembers what was said and what it read. For questions, research and anything that takes a few rounds. Its scheduled jobs stay single tasks."
        : "It decides alone, finishes and forgets. For jobs, upkeep and work that is done when it is done.";

    /// <summary>"at most 3 levels deep", or that it is switched off, for the pages that show whom an agent may hand work to.</summary>
    public static string DepthText(int maxDepth) => maxDepth switch
    {
        0 => "switched off in this Waymark (Waymark:Agents:MaxDepth is 0)",
        1 => "at most 1 level deep",
        _ => $"at most {maxDepth} levels deep",
    };

    /// <summary>Why the owner cannot go on in a conversation now, or null when they can.</summary>
    /// <param name="held">Why the agent does not start its queued work now, or null.</param>
    /// <param name="fix">What the owner can do about that.</param>
    public static string? ConversationClosed(AgentConversationView view, AgentDefinition? agent, AgentOptions options, string? held = null, AgentHoldFix fix = AgentHoldFix.None)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(options);
        if (view.Thread is not { } thread)
        {
            return $"This conversation is no longer kept: {AgentWords.Count(options.ThreadRetentionDays, "day")} after its last use only its turns stay, to read.";
        }

        if (agent?.Settings.Kind != AgentKind.Conversation)
        {
            return "This agent takes single tasks now, so the conversation cannot go on.";
        }

        if (!agent.Settings.Enabled)
        {
            return fix == AgentHoldFix.ConnectApp && held is not null ? held : "The agent is switched off. Switch it on to go on.";
        }

        if (view.Turns.Any(turn => turn.Status == AgentTaskStatus.Running))
        {
            return "It is working on a turn. You can ask more when it has answered.";
        }

        if (view.Turns.Any(turn => turn.IsOpen))
        {
            return held is null ? "The last question is in the queue. You can ask more when it is answered." : $"The last question waits. {held}";
        }

        return thread.Turns >= options.MaxTurnsPerThread ? $"It has used its {AgentWords.Count(options.MaxTurnsPerThread, "turn")}. Start a new conversation to go on." : null;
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
            .Where(workspace => workspace.Enabled && !agent.IsConnector && AgentRules.AllowsWorkspace(agent.Settings.Workspaces, workspace.Name) && (!agent.IsBuiltIn || BuiltInAgents.WorksIn(workspace)))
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

    /// <summary>The agents that may work in a workspace: those with no workspace list, and those whose list names it. A connected app's agent works in none.</summary>
    public static IReadOnlyList<AgentOverviewRow> AgentsIn(string workspace, IReadOnlyList<AgentOverviewRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return [.. rows.Where(row => !row.Agent.IsConnector && AgentRules.AllowsWorkspace(row.Agent.Settings.Workspaces, workspace)).OrderBy(row => row.Agent.IsBuiltIn ? 1 : 0).ThenBy(row => row.Agent.Name, StringComparer.Ordinal)];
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

    /// <summary>Ctrl K entries: give work to each agent that is on, open each agent, open each job's agent page, the trail of what they all did.</summary>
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
                AgentSections.JobsHref(job.AgentId),
                $"Job of {names[job.AgentId]} · {AgentJobRules.ShortDescribe(job.Settings)}",
                "job schedule cron " + names[job.AgentId]));
        }

        entries.Add(new AgentPaletteEntry("Open the trail", AgentSections.Trail, $"{AgentSections.Title} · from where you were", "trail activity history what happened runs cairn"));
        entries.Add(new AgentPaletteEntry("Kept off the wall", AgentSections.Held, $"{AgentSections.Title} · held reports, closed questions and your rules", "wall held muted rules herald reports questions"));
        foreach (var template in AgentTemplates.All)
        {
            entries.Add(new AgentPaletteEntry($"New agent: {template.Title}", $"agents/new?from={template.Id}", $"{AgentSections.Title} · {template.Line}", "new create agent template"));
        }

        return entries;
    }

    /// <summary>The line under the name field.</summary>
    public static string NameStatusText(AgentNameStatus status, string name) => status switch
    {
        AgentNameStatus.Free => $"Free. Its calls show as {AgentRules.ClientIdOf(name.Trim().ToLowerInvariant())} in the audit trail.",
        AgentNameStatus.Taken => "Another agent has this name.",
        AgentNameStatus.Reserved when AgentCreationRules.IsTemporaryName(name.Trim()) => $"Names starting with '{AgentCreationRules.TemporaryPrefix}' are kept for temporary agents.",
        AgentNameStatus.Reserved => $"Names starting with '{BuiltInAgents.NamePrefix}' are kept for Waymark's built-in agents.",
        AgentNameStatus.NeedsMark => $"A temporary agent's name starts with '{AgentCreationRules.TemporaryPrefix}'. Keep the agent to give it another name.",
        AgentNameStatus.Invalid => $"2 to {AgentRules.MaxNameLength} lower-case letters, digits or single hyphens, such as {AgentRules.NameExample}.",
        _ => $"Lower-case words joined by hyphens, such as {AgentRules.NameExample}.",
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
            0 => $"uses {AgentWords.Count(tools.Count, "tool")}",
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
