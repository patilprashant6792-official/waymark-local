using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Approvals;
using Waymark.Core.Commands;
using Waymark.Host.Agents;

namespace Waymark.Host.Ui;

/// <summary>The kinds of request that wait for the owner.</summary>
public enum DecisionKind
{
    Command,
    Pairing,

    /// <summary>A background agent's call to a tool that changes files, from an agent set to ask first.</summary>
    Agent,

    /// <summary>Claude, or an agent the owner allows, wants to create agents or change one.</summary>
    AgentRequest
}

/// <summary>Points at one waiting request. Command runs and pairings are numbered apart, so the kind is part of the key.</summary>
public readonly record struct DecisionRef(DecisionKind Kind, long Id);

/// <summary>
/// One waiting request as the approvals bell, its tray and the toasts show it. <see cref="NeedsReview"/> means it may not be approved from
/// a row: the owner opens the details first (a script of several lines, flagged risks, a very long command).
/// </summary>
public sealed record PendingDecision(
    DecisionRef Ref,
    string Title,
    string Where,
    string Purpose,
    string? Preview,
    string? PairingCode,
    string? Caution,
    bool NeedsReview,
    DateTimeOffset RequestedUtc,
    DateTimeOffset ExpiresUtc,
    CommandRun? Run,
    Approval? Pairing,
    PendingAgentApproval? AgentCall = null,
    AgentRequest? Request = null)
{
    public TimeSpan Left(DateTimeOffset now) => ExpiresUtc > now ? ExpiresUtc - now : TimeSpan.Zero;

    public bool IsExpired(DateTimeOffset now) => ExpiresUtc <= now;

    /// <summary>True when less than <see cref="PendingDecisionList.UrgentBelow"/> is left.</summary>
    public bool IsUrgent(DateTimeOffset now) => Left(now) < PendingDecisionList.UrgentBelow;
}

/// <summary>What happened to a request the owner decided in the tray, shown there for a few seconds.</summary>
public sealed record DecisionOutcome(DecisionRef Ref, string Title, bool Approved, DateTimeOffset AtUtc);

/// <summary>Builds the list the bell, the tray and the toasts show from what <see cref="ShellStatus"/> read. Pure, so it is tested alone.</summary>
public static class PendingDecisionList
{
    /// <summary>Characters of the command shown on a row.</summary>
    public const int PreviewChars = 120;

    /// <summary>A shell line longer than this is not approved from a row: the row cannot show all of it.</summary>
    public const int QuickApproveMaxChars = 160;

    /// <summary>Below this the bell and the countdown turn red.</summary>
    public static readonly TimeSpan UrgentBelow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Commands first (they hold up the client that is working now), then agents' calls, then requests to create or change agents, then pairings; each
    /// kind oldest first; expired requests are left out.
    /// </summary>
    public static IReadOnlyList<PendingDecision> Build(
        IReadOnlyList<CommandRun> commands,
        IReadOnlyList<Approval> pairings,
        TimeSpan commandTimeout,
        DateTimeOffset now,
        IReadOnlyList<PendingAgentApproval>? agentCalls = null,
        IReadOnlyList<PendingDecision>? agentRequests = null)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(pairings);
        var calls = agentCalls ?? [];

        var list = new List<PendingDecision>(commands.Count + pairings.Count + calls.Count);
        list.AddRange(commands
            .Where(run => run.Status == CommandRunStatus.WaitingApproval)
            .OrderBy(run => run.RequestedUtc)
            .ThenBy(run => run.Id)
            .Select(run => FromRun(run, commandTimeout)));
        list.AddRange(calls
            .OrderBy(call => call.RequestedUtc)
            .ThenBy(call => call.Id)
            .Select(FromAgentCall));
        list.AddRange(agentRequests ?? []);
        list.AddRange(pairings
            .Where(approval => approval.Status == ApprovalStatus.Pending)
            .OrderBy(approval => approval.RequestedUtc)
            .ThenBy(approval => approval.Id)
            .Select(FromPairing));
        return list.Where(decision => !decision.IsExpired(now)).ToList();
    }

    /// <summary>
    /// An agent's waiting call: what it does as the title, the agent and its workspace or app as where, the task it belongs to as purpose. A call
    /// whose arguments do not fit on the row is reviewed first, so the owner never approves text they could not see.
    /// </summary>
    public static PendingDecision FromAgentCall(PendingAgentApproval call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var request = call.Request;
        return new PendingDecision(
            new DecisionRef(DecisionKind.Agent, call.Id),
            request.Label?.Action ?? request.Tool,
            request.Label is { } app ? $"{app.App} · {request.AgentName}" : request.Workspace is { Length: > 0 } workspace ? $"{request.AgentName} · {workspace}" : request.AgentName,
            $"Task #{request.TaskId.ToString(CultureInfo.InvariantCulture)} of agent {request.AgentName}",
            CommandLineDisplay.Compact(request.Arguments, PreviewChars),
            null,
            request.Label is { } changed ? $"Changes something in {changed.App}" : "Changes files",
            request.Arguments.Trim().Length > PreviewChars,
            call.RequestedUtc,
            call.ExpiresUtc,
            null,
            null,
            call);
    }

    /// <summary>A request to create or change agents. Never approved from a row: the owner first sees the whole instructions, tools and tasks.</summary>
    /// <param name="clients">The names of clients that registered with an opaque id, as the card shows them.</param>
    public static PendingDecision FromAgentRequest(AgentRequest request, DateTimeOffset expires, IReadOnlyDictionary<string, string>? clients = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new PendingDecision(
            new DecisionRef(DecisionKind.AgentRequest, request.Id),
            AgentRequestView.Title(request),
            AgentRequestView.Who(request.RequestedBy, clients),
            AgentRequestView.Purpose(request),
            null,
            null,
            AgentRequestView.Caution(request),
            true,
            request.CreatedUtc,
            expires,
            null,
            null,
            Request: request);
    }

    public static PendingDecision FromRun(CommandRun run, TimeSpan commandTimeout)
    {
        ArgumentNullException.ThrowIfNull(run);
        var title = CommandCatalog.TryGet(run.Operation, out var info) && info is not null ? info.Label : run.Operation;
        var lines = CountLines(run.CommandLine);
        var cautions = new List<string>(3);
        if (run.Risks.Count > 0)
        {
            cautions.Add(string.Join(" · ", run.Risks));
        }
        else if (info is not null && RiskTiers.RunsProjectCode(info))
        {
            cautions.Add("Starts code with your user rights");
        }

        if (run.Operation == CommandCatalog.TerminalShellInput)
        {
            cautions.Add("Types into a running shell");
        }

        if (lines > 1)
        {
            cautions.Add($"{lines.ToString(CultureInfo.InvariantCulture)}-line script: read it before approving");
        }

        var needsReview = lines > 1
            || run.Risks.Count > 0
            || (run.Tier == CommandTier.Shell && run.CommandLine.Trim().Length > QuickApproveMaxChars);

        return new PendingDecision(
            new DecisionRef(DecisionKind.Command, run.Id),
            title,
            string.IsNullOrWhiteSpace(run.WorkspaceName) ? "system" : run.WorkspaceName,
            run.Purpose,
            CommandLineDisplay.Compact(run.CommandLine, PreviewChars),
            null,
            cautions.Count > 0 ? string.Join(" · ", cautions) : null,
            needsReview,
            run.RequestedUtc,
            run.RequestedUtc + commandTimeout,
            run,
            null);
    }

    public static PendingDecision FromPairing(Approval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        return new PendingDecision(
            new DecisionRef(DecisionKind.Pairing, approval.Id),
            "App wants to connect",
            $"{approval.ClientNameClaimed} · returns to {approval.RedirectHost}",
            "Asks to " + DescribeScope(approval.Scope),
            null,
            DisplayFormat.PairingCode(approval.PairingCode),
            null,
            false,
            approval.RequestedUtc,
            approval.ExpiresUtc,
            null,
            approval);
    }

    /// <summary>The OAuth scope in words.</summary>
    public static string DescribeScope(string scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var parts = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part switch
            {
                "mcp" => "use your Waymark tools",
                "offline_access" => "stay signed in for 30 days",
                _ => part
            })
            .ToList();
        return parts.Count == 0 ? "connect" : string.Join(", ", parts);
    }

    /// <summary>A countdown as m:ss.</summary>
    public static string LeftText(TimeSpan left)
    {
        var seconds = (int)Math.Max(0, Math.Ceiling(left.TotalSeconds));
        return (seconds / 60).ToString(CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>Lines that hold something; empty ones do not count.</summary>
    public static int CountLines(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.ReplaceLineEndings("\n").Split('\n').Count(line => line.Trim().Length > 0);
    }
}
