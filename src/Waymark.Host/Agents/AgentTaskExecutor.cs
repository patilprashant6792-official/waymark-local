using System.Text.Json;
using ModelContextProtocol;
using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <summary>
/// Runs one claimed task from start to end: resolves the agent, its provider and key, issues the task's grant (its tools and workspaces), opens
/// Waymark's MCP endpoint with it, runs the tool loop and writes how it ended. Every way it can end is recorded: done, failed with a reason,
/// cancelled by the owner, out of time, or put back in the queue because Waymark is stopping. The grant is always revoked at the end.
/// A turn of a conversation starts from the saved messages, with the agent's settings as they are now, and saves the messages when it ends, also
/// when its answer was cut off, its time ran out or the provider failed: what it read is not read and paid for twice. What a finished answer still asks
/// the owner is read out of it (<see cref="AgentReportReader"/>) and put to them on the wall with the ending.
/// </summary>
public sealed class AgentTaskExecutor(
    IAgentStore agents,
    IAgentTaskStore tasks,
    IAgentProviders providers,
    AgentKeyStore keys,
    AgentProviderHealth health,
    AgentGrants grants,
    IAgentToolHostFactory toolHosts,
    IAgentApprovalGate approvals,
    IToolRegistry registry,
    AgentRuns runs,
    AgentWorkSignal signal,
    IEventBus events,
    TimeProvider time,
    AgentOptions options,
    IWorkspaceStore workspaces,
    IWallStore wall,
    ILogger<AgentTaskExecutor> logger,
    ConnectorHub? connectors = null,
    AgentSpending? spending = null)
{
    /// <summary>A grant outlives the run's time limit by this much, so a slow last call is not refused while the run winds down.</summary>
    private static readonly TimeSpan GrantSlack = TimeSpan.FromMinutes(5);

    public async Task RunAsync(AgentTask task, CancellationToken shutdown)
    {
        ArgumentNullException.ThrowIfNull(task);
        var observer = new StoreObserver(tasks, events, time, task, spending);
        try
        {
            // Before anything is read: a cancel, a pause or a deletion from now on finds the run.
            using var run = runs.Begin(task.Id, task.AgentId, shutdown);
            try
            {
                await WorkAsync(task, observer, run).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (run.Reason != AgentStopReason.None)
            {
                await StoppedAsync(task, observer, run.Reason, run.TimeLimit).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            await RequeueAsync(task).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var reference = Guid.NewGuid().ToString("N")[..8];
            logger.LogError(ex, "Agent task {TaskId} failed unexpectedly (reference {Reference})", task.Id, reference);
            await EndAsync(task, observer, AgentTaskStatus.Failed, null, $"Unexpected failure, reference {reference}. The Live page has the details.", AgentEndReason.Unexpected).ConfigureAwait(false);
        }
        finally
        {
            signal.Notify();
        }
    }

    // From the claimed task to its end, stopped by the run's own token at any point.
    private async Task WorkAsync(AgentTask task, StoreObserver observer, AgentRuns.Run run)
    {
        run.Token.ThrowIfCancellationRequested();
        var agent = await agents.GetAsync(task.AgentId, run.Token).ConfigureAwait(false);
        if (agent is null)
        {
            await EndAsync(task, observer, AgentTaskStatus.Failed, null, "The agent was deleted before the task started.", AgentEndReason.AgentDeleted).ConfigureAwait(false);
            return;
        }

        var model = agent.Settings.Model;
        observer.Model = model;
        observer.Provider = agent.Settings.Provider;
        if (await PlaceProblemAsync(agent, task, run.Token).ConfigureAwait(false) is { } place)
        {
            await EndAsync(task, observer, AgentTaskStatus.Failed, null, place.Why, place.Reason).ConfigureAwait(false);
            return;
        }
        var provider = providers.Find(agent.Settings.Provider);
        if (provider is null)
        {
            await EndAsync(task, observer, AgentTaskStatus.Failed, null, $"The provider '{agent.Settings.Provider}' is not available in this Waymark.", AgentEndReason.ProviderMissing).ConfigureAwait(false);
            return;
        }

        var apiKey = await keys.GetAsync(provider.Id, run.Token).ConfigureAwait(false);
        if (apiKey is null)
        {
            await EndAsync(task, observer, AgentTaskStatus.Failed, null, $"No {provider.DisplayName} key is saved. Add one on the Setup page.", AgentEndReason.NoKey).ConfigureAwait(false);
            return;
        }

        // A connected app's agent has that app's tools and nothing else, read now: the owner may have switched one, or the app changed it.
        var app = agent.IsConnector ? connectors is null ? new ConnectorRun(null, [], "Connectors are not available in this Waymark.") : await connectors.PrepareAsync(agent, run.Token).ConfigureAwait(false) : null;
        if (app?.Problem is { } problem)
        {
            // Stopped while the app was being reached: that is why it did not answer.
            run.Token.ThrowIfCancellationRequested();
            await EndAsync(task, observer, AgentTaskStatus.Failed, null, problem, AgentEndReason.NoTools).ConfigureAwait(false);
            return;
        }

        var known = registry.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        // A withheld tool never reaches the grant, even when settings saved before it was withheld still name it. The wall's tools go by who the agent is.
        List<string> allowed = app is not null
            ? [.. app.Tools.Select(tool => tool.Name)]
            : [.. agent.Settings.Tools.Where(tool => known.Contains(tool) && !AgentToolProfiles.IsWithheld(tool) && (!WallRules.IsWallTool(tool) || WallRules.IsHerald(agent.Name)))];
        if (Reports(agent) && known.Contains(WallRules.ToolName))
        {
            allowed.Add(WallRules.ToolName);
        }
        IReadOnlyList<string>? scope = app is not null ? null : task.Workspace is { } only ? [only] : agent.Settings.Workspaces.Count == 0 ? null : agent.Settings.Workspaces;
        var asking = app is not null
            ? app.Tools.Where(tool => tool.WaitsForOwner).Select(tool => tool.Name)
            : registry.Tools.Where(tool => tool.Gate == ToolGate.Confirm).Select(tool => tool.Name);
        var where = app?.Connector is { } connected ? $"connected to {connected.Name}" : scope is null ? "every workspace" : "workspaces: " + string.Join(", ", scope);
        var timeLimit = TimeSpan.FromSeconds(agent.Settings.Limits.TaskTimeoutSeconds);

        var told = app?.Instructions is { } instructions ? agent with { Settings = agent.Settings with { Instructions = instructions } } : agent;
        var turn = await PrepareAsync(told, task, run.Token).ConfigureAwait(false);
        if (turn.Lost is { } lost)
        {
            await EndAsync(task, observer, AgentTaskStatus.Failed, null, lost, AgentEndReason.ConversationLost).ConfigureAwait(false);
            return;
        }

        run.Token.ThrowIfCancellationRequested();
        run.StartTimer(timeLimit);
        var (bearer, grant) = grants.Issue(agent.Id, agent.Name, task.Id, allowed, scope, timeLimit + GrantSlack);
        try
        {
            await observer.StepAsync(
                new AgentStep(AgentStepKind.Note, $"Started with {provider.DisplayName} {model}; {allowed.Count} tools; {where}; approvals: {(app is not null ? "set per tool" : agent.Settings.ApprovalMode.ToString().ToLowerInvariant())}."),
                CancellationToken.None).ConfigureAwait(false);

            if (turn.Conversation is { } conversation)
            {
                await observer.StepAsync(
                    new AgentStep(AgentStepKind.Note, $"Conversation {task.ThreadId}, turn {task.ThreadTurn}; {conversation.History?.Messages.Count ?? 0} earlier messages."),
                    CancellationToken.None).ConfigureAwait(false);
            }

            AgentRunResult result;
            try
            {
                await using var tools = await toolHosts.ConnectAsync(bearer, agent.ClientId, run.Token).ConfigureAwait(false);
                var plan = new AgentRunPlan(
                    task.Id,
                    agent.Id,
                    agent.Name,
                    model,
                    apiKey,
                    turn.System,
                    turn.Prompt,
                    task.Workspace,
                    app is not null ? AgentApprovalMode.Ask : agent.Settings.ApprovalMode,
                    asking.ToHashSet(StringComparer.Ordinal),
                    agent.Settings.Limits.MaxTurns,
                    turn.Conversation,
                    app is not null ? null : DescribeCall,
                    app?.Tools.ToDictionary(tool => tool.Name, tool => new AgentToolLabel(tool.Label, app.Connector!.Name), StringComparer.Ordinal),
                    WorksWithoutTools: app is null && BuiltInAgents.WorksWithoutTools(agent.Name));
                result = await new AgentRunner(provider, options.Runner).RunAsync(plan, tools, approvals, observer, run.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or McpException)
            {
                logger.LogWarning(ex, "Agent task {TaskId} could not reach Waymark's MCP endpoint", task.Id);
                await EndAsync(task, observer, AgentTaskStatus.Failed, null, "The agent could not connect to Waymark's MCP endpoint: " + ex.Message, AgentEndReason.ConnectFailed).ConfigureAwait(false);
                return;
            }

            if (result.ProviderFailure is { } failure)
            {
                health.ReportFailure(provider.Id, failure, result.RetryAfter, result.Error ?? failure.ToString());
            }
            else
            {
                health.ReportOk(provider.Id);
            }

            await EndAsync(task, observer, result.Status, result.Summary, result.Error, result.EndReason ?? (result.Status == AgentTaskStatus.Succeeded ? AgentEndReason.Done : AgentEndReason.Unexpected), result).ConfigureAwait(false);
        }
        finally
        {
            grants.Revoke(grant.Id);
        }
    }

    /// <summary>
    /// Why the task may not start where it was meant to, or null. Checked when it starts and not only when it was queued: meanwhile the owner may have
    /// taken the workspace away from the agent, switched the workspace off, or Waymark's own agents in it.
    /// </summary>
    private async Task<(string Why, AgentEndReason Reason)?> PlaceProblemAsync(AgentDefinition agent, AgentTask task, CancellationToken ct)
    {
        if (agent.IsConnector)
        {
            return null;
        }

        if (task.Workspace is not { } name)
        {
            return agent.IsBuiltIn && !BuiltInAgents.WorksWithoutWorkspace(agent.Name) ? (BuiltInAgents.NoWorkspaceMessage(agent.Name), AgentEndReason.WorkspaceOff) : null;
        }

        if (!AgentRules.AllowsWorkspace(agent.Settings.Workspaces, name))
        {
            return ($"{agent.Name} may no longer work in '{name}': it was taken away while this task waited. It works in {string.Join(", ", agent.Settings.Workspaces.Order(StringComparer.OrdinalIgnoreCase))}.", AgentEndReason.WorkspaceTaken);
        }

        var place = await workspaces.GetByNameAsync(name, ct).ConfigureAwait(false);
        if (agent.IsBuiltIn && !BuiltInAgents.WorksIn(place))
        {
            return (BuiltInAgents.NotAllowedMessage(agent.Name, name), AgentEndReason.WorkspaceOff);
        }

        return place is { Enabled: true } ? null : ($"The workspace '{name}' was removed or switched off while this task waited.", AgentEndReason.WorkspaceTaken);
    }

    // What a call asks for, for its transcript line; read from the arguments while they are still whole.
    private static string? DescribeCall(string tool, JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
            ? CallIntent.Describe(tool, arguments.EnumerateObject().GroupBy(property => property.Name).ToDictionary(group => group.Key, group => group.Last().Value))
            : null;

    /// <summary>What the model is told: a task alone, or a conversation's next turn with the messages before it. Lost says why there is no going on.</summary>
    private async Task<(string System, string Prompt, AgentConversationPlan? Conversation, string? Lost)> PrepareAsync(AgentDefinition agent, AgentTask task, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var brief = await BriefAsync(agent, task, ct).ConfigureAwait(false);
        if (task.ThreadId is not { } threadId)
        {
            return (AgentPrompt.Compose(agent, task, now, brief), task.Prompt, null, null);
        }

        if (await tasks.GetThreadAsync(threadId, ct).ConfigureAwait(false) is not { } thread)
        {
            return Gone($"Conversation {threadId} is no longer kept. Start a new one.");
        }

        var stored = await tasks.ReadThreadHistoryAsync(threadId, ct).ConfigureAwait(false);
        var history = AgentHistoryJson.Read(stored.Json);
        if (stored.Unreadable || (stored.Json is not null && history is null))
        {
            logger.LogWarning("The history of agent conversation {ThreadId} could not be read (decrypted: {Decrypted})", threadId, !stored.Unreadable);
            return Gone($"The saved messages of conversation {threadId} can no longer be read on this computer. Start a new one.");
        }

        var earlier = await tasks.ListAsync(new AgentTaskQuery(ThreadId: threadId, BeforeId: task.Id, Limit: AgentOptions.HighestMaxTurnsPerThread), ct).ConfigureAwait(false);
        return (
            AgentPrompt.ComposeConversation(agent, task.Workspace),
            AgentPrompt.ComposeTurn(task, earlier, thread.SavedTurn, now, brief),
            new AgentConversationPlan(history, options.CompactionTriggerTokens),
            null);

        static (string, string, AgentConversationPlan?, string?) Gone(string why) => (string.Empty, string.Empty, null, why);
    }

    // What waits for the owner here and what they answered lately. Without it the agent may ask again, which does no harm: the same question is counted.
    private async Task<WallBrief> BriefAsync(AgentDefinition agent, AgentTask task, CancellationToken ct)
    {
        if (!Reports(agent))
        {
            return WallBrief.Empty;
        }

        try
        {
            var now = time.GetUtcNow();
            return await wall.BriefAsync(task.Workspace, WallRules.BriefOpen, WallRules.BriefAnswered, now - WallRules.AnswerHolds, now, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "What waits for the owner could not be read; task {TaskId} of {Agent} starts without it", task.Id, agent.Name);
            return WallBrief.Empty;
        }
    }

    /// <summary>Whether an agent reports to the owner itself: every one does, but the one that sorts the wall only sorts, and the script checker's answer is read where the owner asked for it.</summary>
    private static bool Reports(AgentDefinition agent) => !BuiltInAgents.StaysOffTheWall(agent.Name);

    /// <summary>What a finished answer holds for the trail; null when the run did not succeed or its answer could not be read.</summary>
    private AgentReport? ReportOf(AgentTask task, StoreObserver observer, AgentTaskStatus status, string? summary)
    {
        if (status != AgentTaskStatus.Succeeded || summary is null)
        {
            return null;
        }

        try
        {
            var points = AgentReportReader.Points(summary);
            var nothing = AgentReportReader.SaysNothingNew(summary);
            // Sorting the wall is what the owner sees on the wall, and a script check is read on the approval card; such a run is worth showing only
            // when something went wrong.
            var offTheWall = BuiltInAgents.StaysOffTheWall(task.AgentName);
            var quiet = AgentReportRules.IsQuiet(task, nothing, points.Count, observer.FailedCalls, observer.Tools)
                || (offTheWall && observer.FailedCalls == 0);

            // Those two hand in nothing. For every other run that found or did something Waymark hands in its first words when the agent
            // handed in no update of its own, so the one that sorts hears of it either way. That nothing is new counts only from a run that only looked.
            var silent = quiet || (nothing && AgentReportRules.ChangedNothing(observer.Tools));
            return offTheWall ? new AgentReport(quiet, []) : new AgentReport(quiet, points, silent ? null : AgentReportReader.Update(summary));
        }
        catch (Exception ex)
        {
            // The answer itself is kept whole; only the trail knows less about it.
            logger.LogWarning(ex, "What the answer of agent task {TaskId} leaves for the owner could not be read", task.Id);
            return null;
        }
    }

    private async Task StoppedAsync(AgentTask task, StoreObserver observer, AgentStopReason reason, TimeSpan timeLimit)
    {
        switch (reason)
        {
            case AgentStopReason.Shutdown:
                await RequeueAsync(task).ConfigureAwait(false);
                break;
            case AgentStopReason.Paused:
                await EndAsync(task, observer, AgentTaskStatus.Cancelled, null, "Stopped because Waymark was paused. Queue it again after you resume.", AgentEndReason.Paused).ConfigureAwait(false);
                break;
            case AgentStopReason.TimeLimit:
                await EndAsync(task, observer, AgentTaskStatus.Failed, null, $"Stopped at the time limit of {(timeLimit.TotalMinutes == 1 ? "1 minute" : $"{timeLimit.TotalMinutes:0.#} minutes")}. Raise the agent's time limit or split the task.", AgentEndReason.TimeLimit).ConfigureAwait(false);
                break;
            case AgentStopReason.ParentCancelled:
                await EndAsync(task, observer, AgentTaskStatus.Cancelled, null, "Cancelled with the task that handed it on.", AgentEndReason.CancelledWithParent).ConfigureAwait(false);
                break;
            case AgentStopReason.Caller:
                await EndAsync(task, observer, AgentTaskStatus.Cancelled, null, "Cancelled by whoever asked for it.", AgentEndReason.CancelledByCaller).ConfigureAwait(false);
                break;
            default:
                await EndAsync(task, observer, AgentTaskStatus.Cancelled, null, "Cancelled by the owner.", AgentEndReason.CancelledByOwner).ConfigureAwait(false);
                break;
        }
    }

    private async Task RequeueAsync(AgentTask task)
    {
        try
        {
            if (await tasks.RequeueAsync(task.Id, CancellationToken.None).ConfigureAwait(false))
            {
                await events.PublishAsync(new AgentTaskChanged(task.Id, task.AgentId, AgentTaskStatus.Queued)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Shutting down: the next start finds it running and recovers it.
            logger.LogWarning(ex, "Agent task {TaskId} could not be put back in the queue", task.Id);
        }
    }

    private async Task EndAsync(AgentTask task, StoreObserver observer, AgentTaskStatus status, string? summary, string? error, AgentEndReason reason, AgentRunResult? result = null)
    {
        var kept = result?.History ?? (AgentEndReasons.KeepsFinishedSteps(reason) ? observer.FinishedSteps : null);
        var report = ReportOf(task, observer, status, summary);
        var outcome = new AgentTaskOutcome(
            status,
            summary,
            error,
            result?.Usage ?? observer.Usage,
            result?.Turns ?? observer.Turns,
            result?.ToolCalls ?? observer.ToolCalls,
            observer.Model,
            reason,
            task.ThreadId is { } threadId && kept is not null ? new AgentThreadSave(threadId, task.ThreadTurn, AgentHistoryJson.Write(kept)) : null,
            report);
        try
        {
            // The runner writes the error line itself only when the provider failed; every other failure gets it here.
            if (error is not null && status != AgentTaskStatus.Succeeded && result?.ProviderFailure is null)
            {
                await observer.StepAsync(new AgentStep(AgentStepKind.Error, error), CancellationToken.None).ConfigureAwait(false);
            }

            await tasks.CompleteAsync(task.Id, outcome, time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            await events.PublishAsync(new AgentTaskChanged(task.Id, task.AgentId, status)).ConfigureAwait(false);
            if (report is { Points.Count: > 0 } or { Update: not null })
            {
                await events.PublishAsync(new WallChanged(WallChangeKind.Submitted)).ConfigureAwait(false);
            }

            var level = status == AgentTaskStatus.Succeeded ? LogLevel.Information : LogLevel.Warning;
            logger.Log(level, "Agent task {TaskId} of {Agent} ended {Status} after {Turns} turns and {ToolCalls} tool calls ({Tokens} tokens){Error}",
                task.Id, task.AgentName, status, outcome.Turns, outcome.ToolCalls, outcome.Usage.Total, error is null ? string.Empty : ": " + error);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The end of agent task {TaskId} could not be recorded", task.Id);
        }
    }

    /// <summary>Writes each step, what each reply cost and the running totals as they come, and keeps the totals for an ending the runner did not report (cancelled, out of time).</summary>
    private sealed class StoreObserver(IAgentTaskStore tasks, IEventBus events, TimeProvider time, AgentTask task, AgentSpending? spending) : IAgentRunObserver
    {
        public AgentUsage Usage { get; private set; } = AgentUsage.Zero;

        public int Turns { get; private set; }

        public int ToolCalls { get; private set; }

        /// <summary>Every tool it called.</summary>
        public HashSet<string> Tools { get; } = new(StringComparer.Ordinal);

        public int FailedCalls { get; private set; }

        /// <summary>The model the agent works with; null until the agent is read.</summary>
        public string? Model { get; set; }

        public string? Provider { get; set; }

        /// <summary>The conversation up to the last finished step of this turn; null before the first.</summary>
        public AgentHistory? FinishedSteps { get; private set; }

        // Steps are written even while the run is being cancelled: the transcript should say how far it got.
        public async Task StepAsync(AgentStep step, CancellationToken ct)
        {
            if (step.Kind == AgentStepKind.ToolCall && step.Tool is { } tool)
            {
                Tools.Add(tool);
            }
            else if (step is { Kind: AgentStepKind.ToolResult, IsError: true })
            {
                FailedCalls++;
            }

            await tasks.AppendStepAsync(task.Id, step, time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            await events.PublishAsync(new AgentStepAdded(task.Id, task.AgentId)).ConfigureAwait(false);
        }

        // The reply is paid for whatever happens to the run now, so its cost is kept also while the run is being cancelled.
        public Task SpentAsync(IReadOnlyList<AgentUsage> requests, CancellationToken ct) =>
            spending is not null && Provider is { } provider && Model is { } model ? spending.RecordAsync(task, provider, model, requests, CancellationToken.None) : Task.CompletedTask;
        public async Task ProgressAsync(AgentUsage usage, int turns, int toolCalls, CancellationToken ct)
        {
            Usage = usage;
            Turns = turns;
            ToolCalls = toolCalls;
            await tasks.UpdateProgressAsync(task.Id, usage, turns, toolCalls, CancellationToken.None).ConfigureAwait(false);
            await events.PublishAsync(new AgentTaskChanged(task.Id, task.AgentId, AgentTaskStatus.Running)).ConfigureAwait(false);
        }

        public void Checkpoint(AgentHistory history) => FinishedSteps = history;
    }
}
