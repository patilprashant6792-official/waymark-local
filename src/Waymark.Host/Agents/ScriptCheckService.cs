using System.Collections.Concurrent;
using Waymark.Core.Agents;
using Waymark.Core.Commands;
using Waymark.Host.Feedback;

namespace Waymark.Host.Agents;

/// <summary>Where the check of one waiting script stands, as the approval card shows it.</summary>
public enum ScriptCheckState
{
    /// <summary>The checker is ready and nothing was asked yet.</summary>
    Ready,

    /// <summary>There is no checker to ask, or it cannot start now; <see cref="ScriptCheckView.Message"/> says why.</summary>
    Unavailable,

    /// <summary>The checker is switched off; the owner can switch it on from the card.</summary>
    SwitchedOff,

    Checking,

    /// <summary>The checker answered; <see cref="ScriptCheckView.Verdict"/> holds what it said.</summary>
    Done,

    /// <summary>The check ended without an answer; <see cref="ScriptCheckView.Message"/> says why.</summary>
    Failed,
}

/// <param name="Message">For the owner, in plain words; null when the state says it all.</param>
/// <param name="TaskId">The checker's task, once one was queued: its page shows the whole answer.</param>
/// <param name="Fingerprint">Which text of the script the check was made for (<see cref="ScriptCheckRules.Fingerprint"/>); null while nothing was asked.</param>
public sealed record ScriptCheckView(ScriptCheckState State, string? Message = null, ScriptVerdict? Verdict = null, long? TaskId = null, long? AgentId = null, string? Fingerprint = null)
{
    /// <summary>False when the check was made for another text than this one: the owner edited the script since, and the verdict is not about what would run.</summary>
    public bool IsFor(string? script) => Fingerprint is null || string.Equals(Fingerprint, ScriptCheckRules.Fingerprint(script), StringComparison.Ordinal);
}

/// <summary>
/// Lets the owner ask the built-in script checker about a shell script that waits for their approval. It hands the checker the script (secrets
/// Waymark knows hidden first, since the text goes to the model's provider and is kept with the task), remembers which task checks which run, and
/// reads the answer as a verdict. It never approves, denies or changes a run: the verdict is advice beside the owner's own buttons.
/// What it remembers lives in memory only: a waiting script is gone within minutes, and a restart of Waymark ends it anyway.
/// </summary>
public sealed class ScriptCheckService(
    IAgentStore agents,
    IAgentTaskStore tasks,
    AgentAdminService admin,
    IOutboundTextScrubber scrubber,
    ILogger<ScriptCheckService> logger,
    int maxRemembered = ScriptCheckService.MaxRemembered)
{
    /// <summary>The most checks remembered at once; the oldest are forgotten first.</summary>
    public const int MaxRemembered = 200;

    private readonly int _maxRemembered = Math.Max(1, maxRemembered);

    public const string NotShippedMessage = "This Waymark has no script checker.";

    public const string RetiredMessage = "The script checker is no longer part of Waymark.";

    public const string NoAnswerMessage = "The check ended without an answer.";

    public const string GoneMessage = "The check is no longer kept. Check the script again.";

    private readonly ConcurrentDictionary<long, Entry> _byRun = new();

    /// <summary>Where the check of this run stands. Never throws on a missing agent or task: it says so in the view.</summary>
    public async Task<ScriptCheckView> GetAsync(long runId, CancellationToken ct)
    {
        if (_byRun.TryGetValue(runId, out var entry))
        {
            return await ViewOfAsync(entry, ct).ConfigureAwait(false);
        }

        var (checker, problem) = await CheckerAsync(ct).ConfigureAwait(false);
        return problem ?? new ScriptCheckView(ScriptCheckState.Ready, AgentId: checker!.Id);
    }

    /// <summary>
    /// Asks the checker about the script as it is shown now (the owner's edit, when there is one). Asking again for the same text while its check
    /// still runs returns that check; a new text starts a new one.
    /// </summary>
    /// <exception cref="ArgumentException">The run is no shell script, or there is no script text.</exception>
    public async Task<ScriptCheckView> StartAsync(CommandRun run, string script, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Tier != CommandTier.Shell)
        {
            throw new ArgumentException("Only a shell script can be checked.", nameof(run));
        }

        if (string.IsNullOrWhiteSpace(script))
        {
            throw new ArgumentException("There is no script to check.", nameof(script));
        }

        var fingerprint = ScriptCheckRules.Fingerprint(script);
        if (_byRun.TryGetValue(run.Id, out var known) && known.Fingerprint == fingerprint)
        {
            var current = await ViewOfAsync(known, ct).ConfigureAwait(false);
            if (current.State is ScriptCheckState.Checking or ScriptCheckState.Done)
            {
                return current;
            }
        }

        var (checker, problem) = await CheckerAsync(ct).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        if (admin.Offline is { } offline)
        {
            return new ScriptCheckView(ScriptCheckState.Unavailable, offline, AgentId: checker!.Id);
        }

        // Why its work would not start now (no key, the provider refuses, today's budget is spent): said at once, not after a wait.
        if (await admin.OverviewOfAsync(checker!.Id, ct).ConfigureAwait(false) is { Waiting: { } waiting })
        {
            return new ScriptCheckView(ScriptCheckState.Unavailable, waiting, AgentId: checker.Id);
        }

        var hidden = await scrubber.HideKnownSecretsAsync(script, ct).ConfigureAwait(false);
        var prompt = ScriptCheckRules.BuildPrompt(
            new ScriptCheckRequest(
                hidden,
                run.Shell,
                run.WorkspaceId is null ? null : run.WorkspaceName,
                run.WorkingDirectory,
                run.Purpose,
                string.Equals(run.Operation, CommandCatalog.TerminalShellInput, StringComparison.Ordinal)),
            NewBoundary(hidden));

        var outcome = await admin.RunNowAsync(checker.Id, prompt.Text, workspace: null, ct, dedupeKey: $"script-check:{run.Id}:{fingerprint[..16]}").ConfigureAwait(false);
        if (outcome.Task is not { } task || outcome.Result is not (EnqueueResult.Queued or EnqueueResult.Duplicate))
        {
            logger.LogWarning("The script check of command run {RunId} could not be queued: {Result}", run.Id, outcome.Result);
            return new ScriptCheckView(
                outcome.Result == EnqueueResult.AgentDisabled ? ScriptCheckState.SwitchedOff : ScriptCheckState.Unavailable,
                outcome.Message,
                AgentId: checker.Id);
        }

        var entry = new Entry(task.Id, checker.Id, fingerprint, prompt.ScriptCut, task.CreatedUtc);
        _byRun[run.Id] = entry;
        Forget();
        return await ViewOfAsync(entry, ct).ConfigureAwait(false);
    }

    /// <summary>Switches the checker on, as the owner asked from the card. False when there is none to switch on.</summary>
    public async Task<bool> SwitchOnAsync(CancellationToken ct)
    {
        var checker = await agents.GetByNameAsync(ScriptCheckRules.AgentName, ct).ConfigureAwait(false);
        return checker is { BuiltIn.Retired: false } && await admin.SetEnabledAsync(checker.Id, true, ct).ConfigureAwait(false);
    }

    /// <summary>Whether this task is a check this service waits for, so a card can tell which task changes concern it.</summary>
    public bool Follows(long runId, long taskId) => _byRun.TryGetValue(runId, out var entry) && entry.TaskId == taskId;

    private async Task<(AgentDefinition? Checker, ScriptCheckView? Problem)> CheckerAsync(CancellationToken ct)
    {
        var checker = await agents.GetByNameAsync(ScriptCheckRules.AgentName, ct).ConfigureAwait(false);

        // An agent of the owner's own cannot hold this name (the wm- prefix is Waymark's), but only the built-in one is trusted to be without tools.
        if (checker is not { IsBuiltIn: true })
        {
            return (null, new ScriptCheckView(ScriptCheckState.Unavailable, NotShippedMessage));
        }

        if (checker.BuiltIn is { Retired: true })
        {
            return (null, new ScriptCheckView(ScriptCheckState.Unavailable, RetiredMessage, AgentId: checker.Id));
        }

        return checker.Settings.Enabled
            ? (checker, null)
            : (checker, new ScriptCheckView(ScriptCheckState.SwitchedOff, AgentId: checker.Id));
    }

    private async Task<ScriptCheckView> ViewOfAsync(Entry entry, CancellationToken ct)
    {
        var task = await tasks.GetAsync(entry.TaskId, ct).ConfigureAwait(false);
        if (task is null)
        {
            return new ScriptCheckView(ScriptCheckState.Failed, GoneMessage, TaskId: entry.TaskId, AgentId: entry.AgentId, Fingerprint: entry.Fingerprint);
        }

        return task.Status switch
        {
            AgentTaskStatus.Queued or AgentTaskStatus.Running => new ScriptCheckView(ScriptCheckState.Checking, TaskId: task.Id, AgentId: entry.AgentId, Fingerprint: entry.Fingerprint),
            AgentTaskStatus.Succeeded => new ScriptCheckView(
                ScriptCheckState.Done, Verdict: ScriptCheckRules.ReadVerdict(task.Summary, entry.ScriptCut), TaskId: task.Id, AgentId: entry.AgentId, Fingerprint: entry.Fingerprint),
            _ => new ScriptCheckView(
                ScriptCheckState.Failed,
                string.IsNullOrWhiteSpace(task.Error) ? NoAnswerMessage : task.Error,
                TaskId: task.Id,
                AgentId: entry.AgentId,
                Fingerprint: entry.Fingerprint),
        };
    }

    // A mark no script can know: made anew for every check, and never one the script happens to contain.
    private static string NewBoundary(string script)
    {
        while (true)
        {
            var boundary = Guid.NewGuid().ToString("N");
            if (!script.Contains(boundary, StringComparison.OrdinalIgnoreCase))
            {
                return boundary;
            }
        }
    }

    // Task numbers only grow, so the lowest are the oldest checks.
    private void Forget()
    {
        var extra = _byRun.Count - _maxRemembered;
        if (extra <= 0)
        {
            return;
        }

        foreach (var old in _byRun.OrderBy(pair => pair.Value.TaskId).Take(extra).ToList())
        {
            _byRun.TryRemove(old.Key, out _);
        }
    }

    private sealed record Entry(long TaskId, long AgentId, string Fingerprint, bool ScriptCut, DateTimeOffset StartedUtc);
}
