using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Commands;
using Waymark.Core.LiveFeed;
using Waymark.Core.Tools;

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

    /// <summary>For a call of the agents tool, and for an agent's open task: which agent, what it was asked and how that stands now.</summary>
    public AgentLine? Work { get; init; }
}

/// <summary>A page of the line, newest first. <see cref="HasOlder"/> says that more calls are stored; <see cref="HeldCount"/> counts every waiting command.</summary>
public sealed record LinePage(IReadOnlyList<LineItem> Items, bool HasOlder, int HeldCount)
{
    /// <summary>What the agents work on now; only on the page of the Agents family.</summary>
    public AgentWorkNow AtWork { get; init; } = AgentWorkNow.None;
}

/// <summary>
/// Builds the Home line from what is stored and what is in memory: tool calls from the audit trail (with their hidden secrets, source and command
/// run), calls still on their way (from the live activity), commands that wait for the owner, and terminal events. A call shows from the moment
/// it arrives; a waiting command has a line of its own until its call returns, and keeps that line's key afterwards.
/// </summary>
public sealed class LineService(IAuditStore audit, ICommandRuns runs, ITerminalNoticeFeed notices, TimeProvider time, LiveActivity? activity = null, AgentLines? agentLines = null)
{
    public const int DefaultLimit = 60;
    public const int MaxLimit = 600;

    /// <summary>How far back terminal events are shown when there are no older calls to date the page.</summary>
    public static readonly TimeSpan NoticeWindow = TimeSpan.FromHours(24);

    private const int RecentRuns = 200;
    private const int MaxNotices = 100;
    private const int MaxCallsAtOnce = 500;
    private const int MaxWhatChars = 160;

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

    /// <param name="watchedTask">An agent's task whose line is open on the page: it stays among the agents at work after it ended.</param>
    public async Task<LinePage> LoadAsync(LineFilter filter, int limit, CancellationToken ct, long? watchedTask = null)
    {
        if (limit is < 1 or > MaxLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), $"The limit must be between 1 and {MaxLimit}.");
        }

        var pending = await runs.ListPendingAsync(ct);
        var items = new List<LineItem>();
        var hasOlder = false;
        var shownRuns = new HashSet<long>();

        if (filter is not (LineFilter.Held or LineFilter.Notices))
        {
            var query = new AuditQuery(
                AuditCategory.Tool,
                filter == LineFilter.Refused ? AuditOutcome.Denied : null,
                Limit: limit + 1,
                ActionPrefixes: PrefixesOf(filter),
                RedactedOnly: filter == LineFilter.Secrets);
            var calls = await audit.QueryAsync(query, ct);
            hasOlder = calls.Count > limit;
            var page = calls.Take(limit).ToList();
            var known = await RunsOfAsync(page, pending, ct);
            foreach (var line in await DescribeAsync(page, known, ct))
            {
                if (line.Run is { } run)
                {
                    shownRuns.Add(run.Id);
                }

                items.Add(line);
            }
        }

        // A waiting command whose call has not returned yet, or whose call is older than this page: a line of its own.
        if (filter is LineFilter.All or LineFilter.Held or LineFilter.Commands)
        {
            items.AddRange(pending.Where(run => !shownRuns.Contains(run.Id)).Select(FromWaitingRun));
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

        var ordered = items
            .OrderByDescending(item => item.AtUtc)
            .ThenByDescending(item => item.Key, StringComparer.Ordinal)
            .ToList();
        if (ordered.Count > limit)
        {
            ordered = ordered.Take(limit).ToList();
            hasOlder = true;
        }

        return new LinePage(await WithAgentsAsync(ordered, ct), hasOlder, pending.Count)
        {
            AtWork = filter == LineFilter.Agents && agentLines is not null ? await agentLines.OpenAsync(watchedTask, ct) : AgentWorkNow.None,
        };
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
    // The runs the calls started: the waiting ones from the list, the rest from the recent runs, one read each only for what is older still.
    private async Task<Dictionary<long, CommandRun>> RunsOfAsync(IReadOnlyList<StoredAuditEntry> calls, IReadOnlyList<CommandRun> pending, CancellationToken ct)
    {
        var wanted = calls.Select(call => call.Entry.RunId).OfType<long>().ToHashSet();
        var found = pending.Where(run => wanted.Contains(run.Id)).ToDictionary(run => run.Id);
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

    /// <summary>The line of a command that waits for the owner while its call has not returned.</summary>
    public static LineItem FromWaitingRun(CommandRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return new LineItem(
            "r" + run.Id.ToString(CultureInfo.InvariantCulture),
            run.RequestedUtc,
            LineVerdict.Held,
            run.Operation,
            run.WorkspaceId is null ? ThisComputer : run.WorkspaceName,
            WaitsText(run),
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

    /// <summary>
    /// The line of a call that has not returned yet: it passed the line and works on the machine, or it created a command that waits for the owner, or
    /// the owner approved that command and it runs. Its key is the run's when it has one, so the line keeps its place from held to running to done.
    /// </summary>
    public static LineItem FromLiveCall(ActivityItem call, CommandRun? run)
    {
        ArgumentNullException.ThrowIfNull(call);
        var verdict = run switch
        {
            { Status: CommandRunStatus.WaitingApproval } => LineVerdict.Held,
            { Status: CommandRunStatus.Denied } => LineVerdict.Denied,
            { DecidedBy: not null } => LineVerdict.Approved,
            _ => LineVerdict.Running,
        };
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
            run is null ? workspace ?? string.Empty : SubjectOf(null, run, workspace))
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
