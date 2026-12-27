using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Commands;
using Waymark.Core.LiveFeed;
using Waymark.Core.Tools;
using Waymark.Host.Agents;
using Waymark.Modules.Commands.Tools;

namespace Waymark.Host.Ui;

/// <summary>What Waymark did with one line of the Home line.</summary>
public enum LineVerdict
{
    /// <summary>The call went through.</summary>
    Passed,

    /// <summary>The call failed (an error, a timeout).</summary>
    Failed,

    /// <summary>A rule refused it: Waymark paused, a tool or operation switched off, a blocked path.</summary>
    Refused,

    /// <summary>A command waits for the owner's decision.</summary>
    Held,

    /// <summary>A command the owner approved.</summary>
    Approved,

    /// <summary>A command the owner denied (or that was denied while it waited).</summary>
    Denied,

    /// <summary>Something the machine did on its own: a terminal crashed, printed errors, waits at a prompt.</summary>
    Notice,

    /// <summary>The call passed the line and the machine works on it; it has not returned yet.</summary>
    Running,
}

/// <summary>The filters of the Home line: by what happened, or by tool family (the family switch above the line).</summary>
public enum LineFilter
{
    All,
    Held,
    Refused,
    Secrets,
    Commands,
    Code,
    Packages,
    Memory,
    Notices,
    Guide,
    Files,
    Agents,
    Connectors,
}

/// <summary>
/// One line: a tool call (with the command run it started, if any), a command that waits before its call has returned, or a terminal event.
/// <see cref="Subject"/> is what the line is about (a file, a package, a workspace, the event) and <see cref="What"/> the words after it: the reason
/// Claude gave, the refusal, or the owner's decision. <see cref="Hidden"/> counts the secrets hidden in the result; <see cref="Actor"/> is the
/// client that called; <see cref="Operation"/> the call's action argument ("run" for cmd_project run), read from its kept input.
/// </summary>
public sealed record LineItem(
    string Key,
    DateTimeOffset AtUtc,
    LineVerdict Verdict,
    string Tool,
    string? Target,
    string What,
    int? Tokens,
    int? DurationMs,
    long? CallId,
    CommandRun? Run,
    int Hidden,
    string? HiddenKinds,
    string? Purpose,
    TerminalNotice? Notice,
    string Subject = "",
    string? Actor = null,
    string? Operation = null)
{
    /// <summary>For a call that gave no reason: what it asked for, described from its own arguments (<see cref="CallIntent"/>).</summary>
    public string? Intent { get; init; }

    /// <summary>For a call that came back: what came back, summed up from the start of its output (<see cref="CallResult"/>).</summary>
    public string? Result { get; init; }

    /// <summary>For a call of the agents tool, and for a piece of an agent's work: which agent, what it was asked and how that stands now.</summary>
    public AgentLine? Work { get; init; }

    /// <summary>For an agent's call that waits for the owner before it runs: the request to decide.</summary>
    public PendingAgentApproval? AgentCall { get; init; }

    /// <summary>On the line of an agent's work: the command of that agent that waits for the owner.</summary>
    public CommandRun? HeldRun { get; init; }

    /// <summary>The background agent that called; null when Claude or another client did.</summary>
    public string? Agent => AgentRules.NameOf(Actor);

    /// <summary>When it happened, for a line whose place (<see cref="AtUtc"/>) is not that time; null when both are the same.</summary>
    public DateTimeOffset? WhenUtc { get; init; }
}

/// <summary>A page of the line, newest first. <see cref="HasOlder"/> says that more calls are stored; <see cref="HeldCount"/> counts every waiting command.</summary>
public sealed record LinePage(IReadOnlyList<LineItem> Items, bool HasOlder, int HeldCount)
{
    /// <summary>What is still going, pinned above the calls: commands and calls that take long, what waits for the owner, and the agents' open work.</summary>
    public WorkNow AtWork { get; init; } = WorkNow.None;

    /// <summary>When a line that is going on is next due to be pinned; no event tells of that moment. Null when none is.</summary>
    public DateTimeOffset? NextPinUtc { get; init; }
}

/// <summary>
/// The line the owner has open, as it was when they opened it, for one that can change its place. It holds its place while they read: a pinned one
/// stays pinned after its work ended, and one among the calls stays there when its work goes on.
/// </summary>
public sealed record WatchedLine(string Key, bool Pinned, DateTimeOffset AtUtc);

/// <summary>
/// Builds the Home line from what is stored and what is in memory: tool calls from the audit trail (with their hidden secrets, source and command
/// run), calls still on their way (from the live activity), commands that wait for the owner, and terminal events. A call shows from the moment
/// it arrives; a waiting command has a line of its own until its call returns, and keeps that line's key afterwards. What is still going is pinned
/// above the calls (<see cref="LinePins"/>): a command is one line from its start to its end, and the calls that wait for it have none. What a
/// background agent calls stays under that agent's work (<see cref="HidesAgentCalls"/>); only what waits for the owner has a line here, until it is
/// decided. The work of an agent is one line however many calls a client makes about it (<see cref="ShowsAgentWork"/>): pinned while it is open,
/// among the calls at the time it ended afterwards.
/// </summary>
public sealed class LineService(
    IAuditStore audit,
    ICommandRuns runs,
    ITerminalNoticeFeed notices,
    TimeProvider time,
    LiveActivity? activity = null,
    AgentLines? agentLines = null,
    AgentApprovals? agentApprovals = null)
{
    public const int DefaultLimit = 60;
    public const int MaxLimit = 600;

    /// <summary>How far back terminal events are shown when there are no older calls to date the page.</summary>
    public static readonly TimeSpan NoticeWindow = TimeSpan.FromHours(24);

    private const int RecentRuns = 200;
    private const int MaxNotices = 100;
    private const int MaxCallsAtOnce = 500;
    private const int MaxWhatChars = 160;

    /// <summary>How many pieces of open work are pinned above every call; the Agents family shows them all.</summary>
    public const int MaxPinned = 3;

    /// <summary>The tool-name prefixes a filter keeps, one tool family each (<see cref="ToolGroups"/>); empty for the filters that do not look at the tool.</summary>
    public static IReadOnlyList<string> PrefixesOf(LineFilter filter) => filter switch
    {
        LineFilter.Guide => ToolGroups.PrefixesOf(ToolGroup.Guide),
        LineFilter.Code => ToolGroups.PrefixesOf(ToolGroup.Code),
        LineFilter.Memory => ToolGroups.PrefixesOf(ToolGroup.Memory),
        LineFilter.Files => ToolGroups.PrefixesOf(ToolGroup.Files),
        LineFilter.Packages => ToolGroups.PrefixesOf(ToolGroup.Packages),
        LineFilter.Commands => ToolGroups.PrefixesOf(ToolGroup.Commands),
        LineFilter.Agents => ToolGroups.PrefixesOf(ToolGroup.Agents),
        LineFilter.Connectors => ToolGroups.PrefixesOf(ToolGroup.Connectors),
        _ => [],
    };

    /// <summary>
    /// Whether a filter leaves out what the background agents call, which their own work shows. Connected apps are used by agents only, and a refusal
    /// or a hidden secret matters whoever called, so those filters keep them.
    /// </summary>
    public static bool HidesAgentCalls(LineFilter filter) => filter is not (LineFilter.Connectors or LineFilter.Refused or LineFilter.Secrets);

    /// <summary>Whether a filter shows the agents' work as one line each, in place of the calls that gave it, asked more and looked how it stands.</summary>
    public static bool ShowsAgentWork(LineFilter filter) => filter is LineFilter.All or LineFilter.Agents;

    /// <param name="watched">The line that is open on the page, when it can change its place (<see cref="LinePins.Moves"/>).</param>
    public async Task<LinePage> LoadAsync(LineFilter filter, int limit, CancellationToken ct, WatchedLine? watched = null)
    {
        if (limit is < 1 or > MaxLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), $"The limit must be between 1 and {MaxLimit}.");
        }

        var active = await runs.ListActiveAsync(ct);
        var pending = active.Where(run => run.Status == CommandRunStatus.WaitingApproval).ToList();
        var items = new List<LineItem>();
        var hasOlder = false;
        var shownRuns = new HashSet<long>();
        var showsRuns = filter is LineFilter.All or LineFilter.Commands;
        var hidesAgents = HidesAgentCalls(filter);
        var work = ShowsAgentWork(filter) ? agentLines : null;
        var asking = agentApprovals?.List() ?? [];
        List<LineItem> open = work is null ? [] : [.. (await work.OpenAsync(clientsOnly: filter == LineFilter.All, ct)).Select(item => WithHold(item, asking, pending))];
        List<LineItem> ended = work is null ? [] : [.. await work.EndedAsync(limit + 1, ct)];
        // Work that ended between the two reads is in both: it stays pinned until the event of its end reads again.
        ended.RemoveAll(item => open.Exists(other => other.Key == item.Key));
        var heldInWork = open.Select(item => item.HeldRun?.Id).OfType<long>().ToHashSet();
        var askedInWork = open.Select(item => item.AgentCall?.Id).OfType<long>().ToHashSet();
        var shownWork = open.Concat(ended).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        DateTimeOffset? oldest = null;

        if (filter is not (LineFilter.Held or LineFilter.Notices))
        {
            var query = new AuditQuery(
                AuditCategory.Tool,
                filter == LineFilter.Refused ? AuditOutcome.Denied : null,
                Limit: limit + 1,
                ActionPrefixes: PrefixesOf(filter),
                RedactedOnly: filter == LineFilter.Secrets,
                NotActorPrefix: hidesAgents ? AgentRules.ClientPrefix : null,
                WithoutAgentWork: work is not null,
                WithoutAction: showsRuns ? CommandReadTools.WaitToolName : null);
            var calls = await audit.QueryAsync(query, ct);
            hasOlder = calls.Count > limit;
            var page = calls.Take(limit).ToList();
            oldest = page.Count > 0 ? page.Min(call => call.Entry.TimestampUtc) : null;
            var known = await RunsOfAsync(page, active, ct);
            foreach (var line in await DescribeAsync(page, known, ct))
            {
                if (line.Run is { } run)
                {
                    shownRuns.Add(run.Id);
                }

                items.Add(line);
            }
        }

        // A waiting command whose call has not returned yet, or whose call is older than this page: a line of its own, unless the line of the agent's
        // work that started it asks already.
        if (filter is LineFilter.All or LineFilter.Held or LineFilter.Commands)
        {
            items.AddRange(pending.Where(run => !shownRuns.Contains(run.Id) && !heldInWork.Contains(run.Id)).Select(FromRun));
        }

        // An agent's call that waits for the owner before it runs: it has no audit row and no command yet, so its line comes from the request.
        if (filter is LineFilter.All or LineFilter.Held || PrefixesOf(filter).Count > 0)
        {
            var families = PrefixesOf(filter);
            items.AddRange(asking
                .Where(call => !askedInWork.Contains(call.Id) && (families.Count == 0 || families.Any(prefix => call.Request.Tool.StartsWith(prefix, StringComparison.Ordinal))))
                .Select(FromWaitingAgentCall));
        }

        if (filter == LineFilter.Held)
        {
            // Held lines only: the waiting commands, with the calls that asked for them when those have returned.
            var held = await audit.QueryAsync(new AuditQuery(AuditCategory.Tool, Limit: Math.Min(limit * 2, 500), ActionPrefixes: PrefixesOf(LineFilter.Commands)), ct);
            var waiting = pending.ToDictionary(run => run.Id);
            var byRun = held.Where(call => call.Entry.RunId is { } id && waiting.ContainsKey(id)).ToList();
            items.RemoveAll(item => item.Run is { } run && byRun.Any(call => call.Entry.RunId == run.Id));
            items.AddRange(byRun.Select(call => FromCall(call, waiting[call.Entry.RunId!.Value])));
        }

        if (filter is LineFilter.All or LineFilter.Notices)
        {
            // Terminal events from as far back as the calls shown, so they interleave instead of crowding the top.
            var since = filter == LineFilter.All && hasOlder && items.Count > 0
                ? items.Min(item => item.AtUtc)
                : time.GetUtcNow() - NoticeWindow;
            items.AddRange(notices.Recent(since, MaxNotices).Select(FromNotice));
        }

        if (activity is not null && (filter == LineFilter.All || PrefixesOf(filter).Count > 0))
        {
            // Calls on their way: from the moment Claude's call arrives until its row is stored. A call whose command waits already has its held line.
            var prefixes = PrefixesOf(filter);
            var waiting = pending.Select(run => run.Id).ToHashSet();
            foreach (var call in activity.Current())
            {
                if (call.Kind != LogKind.Tool || call.Tool is not { } tool || (prefixes.Count > 0 && !prefixes.Any(prefix => tool.StartsWith(prefix, StringComparison.Ordinal))))
                {
                    continue;
                }

                // An agent's call shows under its work; when its command waits for the owner, the held line above is already there.
                if (hidesAgents && AgentRules.NameOf(call.Actor) is not null)
                {
                    continue;
                }

                // A call about work that has its own line would only repeat it, and so would waiting for a command.
                if (showsRuns && string.Equals(tool, CommandReadTools.WaitToolName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (work is not null && call.AgentTasks is [var about, ..] && await work.HasLineAsync(about, shownWork, ct))
                {
                    continue;
                }

                CommandRun? run = null;
                if (call.RunId is { } runId)
                {
                    if (shownRuns.Contains(runId) || waiting.Contains(runId))
                    {
                        continue;
                    }

                    run = await runs.GetAsync(runId, ct);
                    shownRuns.Add(runId);
                }

                items.Add(FromLiveCall(call, run));
            }
        }

        if (showsRuns)
        {
            items.AddRange(await MissingRunsAsync(active, hasOlder ? oldest : null, shownRuns, watched, ct));
            items = [.. items.Select(LinePins.Settle)];
        }

        // The calls learn how the agent work they are about stands; the lines of the work itself know already.
        items = [.. await WithAgentsAsync(items, ct)];
        IReadOnlyList<LineItem> going = [];
        DateTimeOffset? nextPin = null;
        if (filter == LineFilter.All || PrefixesOf(filter).Count > 0)
        {
            (going, items, nextPin) = LinePins.Split(items, watched, time.GetUtcNow());
        }

        if (work is not null && watched is not null)
        {
            await HoldPlaceAsync(work, watched, items, open, ended, asking, pending, ct);
        }

        items.AddRange(ended);
        var ordered = items
            .OrderByDescending(item => item.AtUtc)
            .ThenByDescending(item => item.Key, StringComparer.Ordinal)
            .ToList();
        if (ordered.Count > limit)
        {
            ordered = ordered.Take(limit).ToList();
            hasOlder = true;
        }

        var pinned = Pin(open, filter, watched);
        return new LinePage(ordered, hasOlder, pending.Count)
        {
            AtWork = going.Count + pinned.Count == 0 ? WorkNow.None : new WorkNow([.. going, .. pinned], open.Count - pinned.Count),
            NextPinUtc = nextPin,
        };
    }

    // The open line stays where the owner reads it, whatever became of its work meanwhile.
    private static async Task HoldPlaceAsync(
        AgentLines work,
        WatchedLine watched,
        List<LineItem> items,
        List<LineItem> open,
        List<LineItem> ended,
        IReadOnlyList<PendingAgentApproval> asking,
        IReadOnlyList<CommandRun> pending,
        CancellationToken ct)
    {
        var isOpen = open.Find(item => item.Key == watched.Key);
        if (watched.Pinned && isOpen is not null)
        {
            return;
        }

        if ((isOpen ?? ended.Find(item => item.Key == watched.Key) ?? await work.OfAsync(watched.Key, ct)) is not { } line)
        {
            return;
        }

        open.RemoveAll(item => item.Key == watched.Key);
        ended.RemoveAll(item => item.Key == watched.Key);
        if (watched.Pinned)
        {
            open.Insert(0, line);
        }
        else
        {
            items.Add(WithHold(line, asking, pending) with { AtUtc = watched.AtUtc });
        }
    }

    // What waits for the owner is asked on the line of the work it belongs to: an agent runs one task at a time, so its command is that task's.
    private static LineItem WithHold(LineItem item, IReadOnlyList<PendingAgentApproval> asking, IReadOnlyList<CommandRun> pending)
    {
        if (item.Work is not { Live: true, TaskIds: [var task, ..] } work)
        {
            return item;
        }

        if (asking.FirstOrDefault(call => call.Request.TaskId == task) is { } asks)
        {
            return item with { Verdict = LineVerdict.Held, AgentCall = asks, Intent = "Waits for you: " + (FromWaitingAgentCall(asks).Intent ?? asks.Request.Tool) };
        }

        var actor = AgentRules.ClientIdOf(work.Agent);
        return pending.FirstOrDefault(run => string.Equals(run.Actor, actor, StringComparison.Ordinal)) is { } held
            ? item with { Verdict = LineVerdict.Held, HeldRun = held, Intent = "Waits for you: " + (OneLine(held.Purpose) ?? WaitsText(held)) }
            : item;
    }

    // Above every call only the first few; what waits for the owner and the open line are always among them. The Agents family cuts only the queue.
    private static List<LineItem> Pin(IReadOnlyList<LineItem> open, LineFilter filter, WatchedLine? watched)
    {
        var room = filter == LineFilter.All ? MaxPinned : int.MaxValue;
        var queue = filter == LineFilter.All ? MaxPinned : AgentLines.MaxWaiting;
        var pinned = new List<LineItem>();
        foreach (var item in open)
        {
            var waits = item.Work is { Waits: true };
            if (item.Verdict != LineVerdict.Held && item.Key != watched?.Key && (room <= 0 || (waits && queue <= 0)))
            {
                continue;
            }

            room--;
            queue -= waits ? 1 : 0;
            pinned.Add(item);
        }

        return pinned;
    }

    /// <summary>
    /// The lines of chosen calls by their id, as the Home line draws them; a call the audit no longer has is left out. An agent's transcript shows its
    /// calls this way.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, LineItem>> ForCallsAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var lines = new Dictionary<long, LineItem>();
        foreach (var chunk in ids.Distinct().Chunk(MaxCallsAtOnce))
        {
            var calls = await audit.ListByIdsAsync(chunk, ct);
            var known = calls.Any(call => call.Entry.RunId is not null) ? await RunsOfAsync(calls, [], ct) : [];
            foreach (var line in await WithAgentsAsync(await DescribeAsync(calls, known, ct), ct))
            {
                lines[line.CallId!.Value] = line;
            }
        }

        return lines;
    }

    private Task<IReadOnlyList<LineItem>> WithAgentsAsync(IReadOnlyList<LineItem> items, CancellationToken ct) =>
        agentLines is null ? Task.FromResult(items) : agentLines.FillAsync(items, ct);
    // Stored calls as lines, with what each asked for and what came back in a few words, read from their kept input and output.
    private async Task<IReadOnlyList<LineItem>> DescribeAsync(IReadOnlyList<StoredAuditEntry> calls, Dictionary<long, CommandRun> known, CancellationToken ct)
    {
        var operations = await audit.OperationsOfAsync([.. calls.Select(call => call.Id)], ct);

        // A call that gave no reason is described from its own arguments, read from its kept input.
        var unexplained = calls.Where(call => string.IsNullOrWhiteSpace(call.Entry.Purpose)).Select(call => call.Id).ToList();
        var arguments = unexplained.Count == 0
            ? new Dictionary<long, IReadOnlyDictionary<string, string>>()
            : await audit.ArgumentsOfAsync(unexplained, CallIntent.Names, ct);

        // A call that came back is summed up from the start of its kept output ("6 files · 10 matching lines").
        var returned = calls.Where(call => call.Entry.Outcome == AuditOutcome.Ok).Select(call => call.Id).ToList();
        var heads = returned.Count == 0
            ? new Dictionary<long, string>()
            : await audit.OutputHeadsOfAsync(returned, CallResult.HeadChars, ct);
        return
        [
            .. calls.Select(call => FromCall(call, call.Entry.RunId is { } id ? known.GetValueOrDefault(id) : null) with
            {
                Operation = operations.GetValueOrDefault(call.Id),
                Intent = arguments.TryGetValue(call.Id, out var asked) ? CallIntent.Describe(call.Entry.Action, asked) : null,
                Result = heads.TryGetValue(call.Id, out var head) ? CallResult.Summarize(head) : null,
                Work = IsAgentCall(call.Entry.Action) ? AgentLineView.Of(asked, head) : null,
            }),
        ];
    }

    // The commands the page's calls do not show: one still going whose call is older than the page, one that ended within the page's time though its
    // call is older, and the one the owner has open. An agent's commands show under its work, and a terminal's program has its own place.
    private async Task<IReadOnlyList<LineItem>> MissingRunsAsync(IReadOnlyList<CommandRun> active, DateTimeOffset? oldest, HashSet<long> shownRuns, WatchedLine? watched, CancellationToken ct)
    {
        var wanted = active.Where(run => run.Status != CommandRunStatus.WaitingApproval).ToList();
        if (oldest is { } from)
        {
            wanted.AddRange((await runs.ListAsync(new CommandRunQuery(Limit: RecentRuns, InTerminal: false), ct)).Where(run => run.EndedUtc >= from));
        }

        if (LinePins.RunOf(watched?.Key) is { } open && !shownRuns.Contains(open) && wanted.TrueForAll(run => run.Id != open)
            && await runs.GetAsync(open, ct) is { Status: not CommandRunStatus.WaitingApproval } read)
        {
            wanted.Add(read);
        }

        var missing = wanted
            .Where(run => run.TerminalId is null && AgentRules.NameOf(run.Actor) is null && shownRuns.Add(run.Id))
            .ToDictionary(run => run.Id);
        if (missing.Count == 0)
        {
            return [];
        }

        var calls = (await audit.ListByRunsAsync(missing.Keys, ct)).DistinctBy(call => call.Entry.RunId).ToList();
        var stored = calls.Select(call => call.Entry.RunId).ToHashSet();
        return
        [
            .. await DescribeAsync(calls, missing, ct),
            .. missing.Values.Where(run => run.Status.IsActive() && !stored.Contains(run.Id)).Select(FromRun),
        ];
    }

    // The runs the calls started: the active ones from the list, the rest from the recent runs, one read each only for what is older still.
    private async Task<Dictionary<long, CommandRun>> RunsOfAsync(IReadOnlyList<StoredAuditEntry> calls, IReadOnlyList<CommandRun> active, CancellationToken ct)
    {
        var wanted = calls.Select(call => call.Entry.RunId).OfType<long>().ToHashSet();
        var found = active.Where(run => wanted.Contains(run.Id)).ToDictionary(run => run.Id);
        if (found.Count == wanted.Count)
        {
            return found;
        }

        foreach (var run in await runs.ListAsync(new CommandRunQuery(Limit: RecentRuns), ct))
        {
            if (wanted.Contains(run.Id))
            {
                found.TryAdd(run.Id, run);
            }
        }

        foreach (var id in wanted.Where(id => !found.ContainsKey(id)).ToList())
        {
            if (await runs.GetAsync(id, ct) is { } run)
            {
                found[id] = run;
            }
        }

        return found;
    }

    /// <summary>The line of one stored tool call, with the run it started when there is one.</summary>
    public static LineItem FromCall(StoredAuditEntry call, CommandRun? run)
    {
        ArgumentNullException.ThrowIfNull(call);
        var entry = call.Entry;
        var verdict = VerdictOf(entry.Outcome, run);
        var tokens = entry.ResultTokens ?? (entry.ResultBytes is { } bytes ? (bytes + 3) / 4 : null);
        var purpose = entry.Purpose ?? run?.Purpose;
        return new LineItem(
            // A call that started a command shares the run's key with the held and running lines before it, so the line keeps its place and stays open.
            run is null ? "c" + call.Id.ToString(CultureInfo.InvariantCulture) : "r" + run.Id.ToString(CultureInfo.InvariantCulture),
            entry.TimestampUtc,
            verdict,
            entry.Action,
            entry.Target,
            WhatOf(verdict, entry.Error, purpose, run, tokens),
            tokens,
            entry.DurationMs,
            call.Id,
            run,
            entry.RedactedCount ?? 0,
            entry.RedactedKinds,
            purpose,
            null,
            SubjectOf(entry.Source, run, entry.Target),
            entry.Actor);
    }

    /// <summary>The line of a command without its call: the call has not returned yet, or is no longer kept.</summary>
    public static LineItem FromRun(CommandRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var verdict = VerdictOf(run);
        return new LineItem(
            "r" + run.Id.ToString(CultureInfo.InvariantCulture),
            run.RequestedUtc,
            verdict,
            run.Operation,
            run.WorkspaceId is null ? ThisComputer : run.WorkspaceName,
            WhatOf(verdict, null, run.Purpose, run, null),
            null,
            null,
            null,
            run,
            0,
            null,
            run.Purpose,
            null,
            run.WorkspaceId is null ? ThisComputer : run.WorkspaceName,
            run.Actor);
    }

    private static LineVerdict VerdictOf(CommandRun? run) => run switch
    {
        { Status: CommandRunStatus.WaitingApproval } => LineVerdict.Held,
        { Status: CommandRunStatus.Denied } => LineVerdict.Denied,
        { DecidedBy: not null } => LineVerdict.Approved,
        _ => LineVerdict.Running,
    };

    /// <summary>The line of an agent's call that waits for the owner before it runs.</summary>
    public static LineItem FromWaitingAgentCall(PendingAgentApproval call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var request = call.Request;
        return new LineItem(
            "g" + call.Id.ToString(CultureInfo.InvariantCulture),
            call.RequestedUtc,
            LineVerdict.Held,
            request.Tool,
            request.Workspace,
            "waits for you, nothing has run",
            null,
            null,
            null,
            null,
            0,
            null,
            null,
            null,
            request.Workspace ?? string.Empty,
            AgentRules.ClientIdOf(request.AgentName))
        {
            Intent = request.Label is { } app ? $"{app.Action} in {app.App}" : PendingDecisionList.FromAgentCall(call).Preview,
            AgentCall = call,
        };
    }

    /// <summary>
    /// The line of a call that has not returned yet: it passed the line and works on the machine, or it created a command that waits for the owner, or
    /// the owner approved that command and it runs. Its key is the run's when it has one, so the line keeps its place from held to running to done.
    /// </summary>
    public static LineItem FromLiveCall(ActivityItem call, CommandRun? run)
    {
        ArgumentNullException.ThrowIfNull(call);
        var verdict = VerdictOf(run);
        var purpose = call.Purpose ?? run?.Purpose;
        var what = verdict == LineVerdict.Running
            ? OneLine(purpose) ?? "on its way"
            : WhatOf(verdict, null, purpose, run, null);
        var workspace = call.Workspace ?? (run is null ? null : run.WorkspaceId is null ? ThisComputer : run.WorkspaceName);
        return new LineItem(
            run is null ? "a" + call.Id.ToString(CultureInfo.InvariantCulture) : "r" + run.Id.ToString(CultureInfo.InvariantCulture),
            call.StartedUtc,
            verdict,
            call.Tool ?? call.Label,
            workspace,
            what,
            null,
            null,
            null,
            run,
            0,
            null,
            purpose,
            null,
            run is null ? workspace ?? string.Empty : SubjectOf(null, run, workspace),
            call.Actor)
        {
            Intent = purpose is null ? call.Intent : null,
            Work = call.AgentTasks.Count > 0 ? new AgentLine(string.Empty, call.AgentTasks) : null,
        };
    }

    public static LineItem FromNotice(TerminalNotice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        return new LineItem(
            "n" + notice.Seq.ToString(CultureInfo.InvariantCulture),
            notice.AtUtc,
            LineVerdict.Notice,
            string.Empty,
            notice.TerminalName,
            OneLine(notice.Text) ?? "terminal event",
            null,
            null,
            null,
            null,
            0,
            null,
            null,
            notice,
            notice.TerminalName);
    }

    public static LineVerdict VerdictOf(AuditOutcome outcome, CommandRun? run) => outcome switch
    {
        AuditOutcome.Denied => LineVerdict.Refused,
        AuditOutcome.Error => LineVerdict.Failed,
        _ => run switch
        {
            { Status: CommandRunStatus.WaitingApproval } => LineVerdict.Held,
            { Status: CommandRunStatus.Denied } => LineVerdict.Denied,
            { DecidedBy: not null } => LineVerdict.Approved,
            _ => LineVerdict.Passed,
        },
    };

    /// <summary>
    /// What the line is about, in the owner's words: the file the call read (its name; the path is in the tooltip), the package and version, the
    /// workspace a command runs in, or the workspace the call names.
    /// </summary>
    public static string SubjectOf(string? source, CommandRun? run, string? target)
    {
        if (StatsService.ParsePackage(source) is { } package)
        {
            return package.Version == "latest" ? package.Id : $"{package.Id} {package.Version}";
        }

        if (OneLine(source) is { } read)
        {
            var name = read.TrimEnd('/', '\\');
            var cut = name.LastIndexOfAny(['/', '\\']);
            return cut >= 0 && cut < name.Length - 1 ? name[(cut + 1)..] : name;
        }

        if (run is not null)
        {
            return run.WorkspaceId is null ? ThisComputer : run.WorkspaceName;
        }

        return target ?? string.Empty;
    }

    /// <summary>
    /// The words after the subject: why a rule refused the call or why it failed; what the owner decided; otherwise the reason Claude gave for the
    /// call (with a failed command's end added), and for a call without a reason the tokens it sent.
    /// </summary>
    public static string WhatOf(LineVerdict verdict, string? error, string? purpose, CommandRun? run, int? tokens)
    {
        if (verdict is LineVerdict.Refused or LineVerdict.Failed)
        {
            return OneLine(error) ?? (verdict == LineVerdict.Refused ? "refused" : "failed");
        }

        if (run is not null)
        {
            switch (run.Status)
            {
                case CommandRunStatus.WaitingApproval:
                    return WaitsText(run);
                case CommandRunStatus.Denied:
                    return run.DecidedBy is null ? "denied while it waited, Claude is told" : "denied by you, Claude is told";
            }
        }

        var end = run?.Status switch
        {
            CommandRunStatus.Failed => run.ExitCode is { } code ? string.Create(CultureInfo.InvariantCulture, $"failed, exit {code}") : "failed",
            CommandRunStatus.TimedOut => "timed out",
            CommandRunStatus.Cancelled => "stopped",
            _ => null,
        };
        var approved = verdict == LineVerdict.Approved
            ? "approved by you, " + (run?.Status is CommandRunStatus.Queued or CommandRunStatus.Running ? "running" : end ?? "done")
            : null;
        var said = OneLine(purpose);
        if (approved is not null)
        {
            return said is null ? approved : $"{approved} · {said}";
        }

        if (said is not null)
        {
            return end is null ? said : $"{said} · {end}";
        }

        return end ?? (tokens is > 0 ? $"{DisplayFormat.Count(tokens.Value)} tokens" : "done");
    }

    /// <summary>The tool with its action, as the line shows it: "cmd_project run", "memory_save".</summary>
    public static string ToolLabel(string tool, string? operation) =>
        string.IsNullOrWhiteSpace(operation) ? tool : $"{tool} {operation.Trim()}";

    private const string ThisComputer = "this computer";

    private static bool IsAgentCall(string tool) => string.Equals(tool, AgentPrompt.AgentToolName, StringComparison.Ordinal);

    private static string WaitsText(CommandRun run) => TerminalView.ShortCommand(run.CommandLine, 90);

    private static string? OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length > MaxWhatChars ? line[..MaxWhatChars] + "..." : line;
    }
}
