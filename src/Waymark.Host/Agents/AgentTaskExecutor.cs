using ModelContextProtocol;
using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;

namespace Waymark.Host.Agents;

/// <summary>
/// Runs one claimed task from start to end: resolves the agent, its provider and key, issues the task's grant (its tools and workspaces), opens
/// Waymark's MCP endpoint with it, runs the tool loop and writes how it ended. Every way it can end is recorded: done, failed with a reason,
/// cancelled by the owner, out of time, or put back in the queue because Waymark is stopping. The grant is always revoked at the end.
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
    ILogger<AgentTaskExecutor> logger)
{
    /// <summary>A grant outlives the run's time limit by this much, so a slow last call is not refused while the run winds down.</summary>
    private static readonly TimeSpan GrantSlack = TimeSpan.FromMinutes(5);

    public async Task RunAsync(AgentTask task, CancellationToken shutdown)
    {
        ArgumentNullException.ThrowIfNull(task);
        var observer = new StoreObserver(tasks, events, time, task);
        var model = (string?)null;
        try
        {
            var agent = await agents.GetAsync(task.AgentId, shutdown).ConfigureAwait(false);
            if (agent is null)
            {
                await EndAsync(task, observer, AgentTaskStatus.Failed, null, "The agent was deleted before the task started.", model, AgentEndReason.AgentDeleted).ConfigureAwait(false);
                return;
            }

            // Waymark agents may have been switched off in the task's workspace while it waited: it does not start there.
            if (agent.IsBuiltIn)
            {
                var place = task.Workspace is { } named ? await workspaces.GetByNameAsync(named, shutdown).ConfigureAwait(false) : null;
                if (!BuiltInAgents.WorksIn(place))
                {
                    var why = task.Workspace is { } name ? BuiltInAgents.NotAllowedMessage(agent.Name, name) : BuiltInAgents.NoWorkspaceMessage(agent.Name);
                    await EndAsync(task, observer, AgentTaskStatus.Failed, null, why, agent.Settings.Model, AgentEndReason.WorkspaceOff).ConfigureAwait(false);
                    return;
                }
            }
            model = agent.Settings.Model;
            var provider = providers.Find(agent.Settings.Provider);
            if (provider is null)
            {
                await EndAsync(task, observer, AgentTaskStatus.Failed, null, $"The provider '{agent.Settings.Provider}' is not available in this Waymark.", model, AgentEndReason.ProviderMissing).ConfigureAwait(false);
                return;
            }

            var apiKey = await keys.GetAsync(provider.Id, shutdown).ConfigureAwait(false);
            if (apiKey is null)
            {
                await EndAsync(task, observer, AgentTaskStatus.Failed, null, $"No {provider.DisplayName} key is saved. Add one on the Setup page.", model, AgentEndReason.NoKey).ConfigureAwait(false);
                return;
            }

            var known = registry.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
            // A withheld tool never reaches the grant, even when settings saved before it was withheld still name it.
            var allowed = agent.Settings.Tools.Where(tool => known.Contains(tool) && !AgentToolProfiles.IsWithheld(tool)).ToList();
            IReadOnlyList<string>? scope = task.Workspace is { } only ? [only] : agent.Settings.Workspaces.Count == 0 ? null : agent.Settings.Workspaces;
            var timeLimit = TimeSpan.FromSeconds(agent.Settings.Limits.TaskTimeoutSeconds);

            using var run = runs.Begin(task.Id, task.AgentId, timeLimit, shutdown);
            var (bearer, grant) = grants.Issue(agent.Id, agent.Name, task.Id, allowed, scope, timeLimit + GrantSlack);
            try
            {
                await observer.StepAsync(
                    new AgentStep(AgentStepKind.Note, $"Started with {provider.DisplayName} {model}; {allowed.Count} tools; {(scope is null ? "every workspace" : "workspaces: " + string.Join(", ", scope))}; approvals: {agent.Settings.ApprovalMode.ToString().ToLowerInvariant()}."),
                    CancellationToken.None).ConfigureAwait(false);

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
                        AgentPrompt.Compose(agent, task, time.GetUtcNow()),
                        task.Prompt,
                        task.Workspace,
                        agent.Settings.ApprovalMode,
                        registry.Tools.Where(tool => tool.Gate == ToolGate.Confirm).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal),
                        agent.Settings.Limits.MaxTurns,
                        agent.Settings.Limits.MaxOutputTokens);
                    result = await new AgentRunner(provider, options.Runner).RunAsync(plan, tools, approvals, observer, run.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (run.Reason != AgentStopReason.None)
                {
                    await StoppedAsync(task, observer, run.Reason, timeLimit, model).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or McpException)
                {
                    logger.LogWarning(ex, "Agent task {TaskId} could not reach Waymark's MCP endpoint", task.Id);
                    await EndAsync(task, observer, AgentTaskStatus.Failed, null, "The agent could not connect to Waymark's MCP endpoint: " + ex.Message, model, AgentEndReason.ConnectFailed).ConfigureAwait(false);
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

                await EndAsync(task, observer, result.Status, result.Summary, result.Error, model, result.EndReason ?? (result.Status == AgentTaskStatus.Succeeded ? AgentEndReason.Done : AgentEndReason.Unexpected), result).ConfigureAwait(false);
            }
            finally
            {
                grants.Revoke(grant.Id);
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
            await EndAsync(task, observer, AgentTaskStatus.Failed, null, $"Unexpected failure, reference {reference}. The Live page has the details.", model, AgentEndReason.Unexpected).ConfigureAwait(false);
        }
        finally
        {
            signal.Notify();
        }
    }

    private async Task StoppedAsync(AgentTask task, StoreObserver observer, AgentStopReason reason, TimeSpan timeLimit, string? model)
    {
        switch (reason)
        {
            case AgentStopReason.Shutdown:
                await RequeueAsync(task).ConfigureAwait(false);
                break;
            case AgentStopReason.Paused:
                await EndAsync(task, observer, AgentTaskStatus.Cancelled, null, "Stopped because Waymark was paused. Queue it again after you resume.", model, AgentEndReason.Paused).ConfigureAwait(false);
                break;
            case AgentStopReason.TimeLimit:
                await EndAsync(task, observer, AgentTaskStatus.Failed, null, $"Stopped at the time limit of {timeLimit.TotalMinutes:0.#} minutes. Raise the agent's time limit or split the task.", model, AgentEndReason.TimeLimit).ConfigureAwait(false);
                break;
            case AgentStopReason.ParentCancelled:
                await EndAsync(task, observer, AgentTaskStatus.Cancelled, null, "Cancelled with the task that handed it on.", model, AgentEndReason.CancelledWithParent).ConfigureAwait(false);
                break;
            default:
                await EndAsync(task, observer, AgentTaskStatus.Cancelled, null, "Cancelled by the owner.", model, AgentEndReason.CancelledByOwner).ConfigureAwait(false);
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

    private async Task EndAsync(AgentTask task, StoreObserver observer, AgentTaskStatus status, string? summary, string? error, string? model, AgentEndReason reason, AgentRunResult? result = null)
    {
        var outcome = new AgentTaskOutcome(
            status,
            summary,
            error,
            result?.Usage ?? observer.Usage,
            result?.Turns ?? observer.Turns,
            result?.ToolCalls ?? observer.ToolCalls,
            model,
            reason);
        try
        {
            // The runner writes the error line itself only when the provider failed; every other failure gets it here.
            if (error is not null && status != AgentTaskStatus.Succeeded && result?.ProviderFailure is null)
            {
                await observer.StepAsync(new AgentStep(AgentStepKind.Error, error), CancellationToken.None).ConfigureAwait(false);
            }

            await tasks.CompleteAsync(task.Id, outcome, time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            await events.PublishAsync(new AgentTaskChanged(task.Id, task.AgentId, status)).ConfigureAwait(false);
            var level = status == AgentTaskStatus.Succeeded ? LogLevel.Information : LogLevel.Warning;
            logger.Log(level, "Agent task {TaskId} of {Agent} ended {Status} after {Turns} turns and {ToolCalls} tool calls ({Tokens} tokens){Error}",
                task.Id, task.AgentName, status, outcome.Turns, outcome.ToolCalls, outcome.Usage.Total, error is null ? string.Empty : ": " + error);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The end of agent task {TaskId} could not be recorded", task.Id);
        }
    }

    /// <summary>Writes each step and the running totals as they come, and keeps the totals for an ending the runner did not report (cancelled, out of time).</summary>
    private sealed class StoreObserver(IAgentTaskStore tasks, IEventBus events, TimeProvider time, AgentTask task) : IAgentRunObserver
    {
        public AgentUsage Usage { get; private set; } = AgentUsage.Zero;

        public int Turns { get; private set; }

        public int ToolCalls { get; private set; }

        // Steps are written even while the run is being cancelled: the transcript should say how far it got.
        public Task StepAsync(AgentStep step, CancellationToken ct) => tasks.AppendStepAsync(task.Id, step, time.GetUtcNow(), CancellationToken.None);

        public async Task ProgressAsync(AgentUsage usage, int turns, int toolCalls, CancellationToken ct)
        {
            Usage = usage;
            Turns = turns;
            ToolCalls = toolCalls;
            await tasks.UpdateProgressAsync(task.Id, usage, turns, toolCalls, CancellationToken.None).ConfigureAwait(false);
            await events.PublishAsync(new AgentTaskChanged(task.Id, task.AgentId, AgentTaskStatus.Running)).ConfigureAwait(false);
        }
    }
}
