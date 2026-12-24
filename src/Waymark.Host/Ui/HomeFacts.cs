using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Commands;
using TerminalModel = Waymark.Core.Commands.Terminal;

namespace Waymark.Host.Ui;

/// <summary>
/// What the Home header says beside the headline: today's calls, tokens and hidden secrets (from local midnight), and when the session of calls
/// that is still going began; null when Claude has made no call in the last half hour.
/// </summary>
public sealed record HomeFacts(int CallsToday, long TokensToday, int HiddenToday, DateTimeOffset? SessionStartUtc);

/// <summary>Where a terminal's lane is on one line of Home: nothing, the running line, where it started, ended, crashed or printed errors.</summary>
public enum LaneMark
{
    None,
    Running,
    Started,
    Ended,
    Crashed,
    Errors,
}

/// <summary>Reads the Home header's facts and names the client that called; works out the terminal lanes of each line.</summary>
public sealed class HomeFactsService(IAuditStore audit, IOAuthClientStore clients, TimeProvider time)
{
    /// <summary>The most lanes Home shows; the terminal card lists every terminal.</summary>
    public const int MaxLanes = 4;

    private static readonly TimeSpan SessionLookBack = TimeSpan.FromHours(12);
    private static readonly TimeSpan Slot = TimeSpan.FromMinutes(UsageSlots.Minutes);

    public async Task<HomeFacts> LoadAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var today = StatsService.SinceOf(StatsPeriod.Today, now, time.LocalTimeZone);
        var usage = await audit.UsageAsync(today, ct);
        var hidden = await audit.HiddenSinceAsync(today, ct);
        var slots = await audit.UsageBySlotAsync(now - SessionLookBack, ct);
        return new HomeFacts(usage.Calls, usage.Tokens, hidden, SessionStart(slots.Where(slot => slot.Usage.Calls > 0).Select(slot => slot.StartUtc), now));
    }

    /// <summary>The name of the client behind an audit actor, as the owner knows it: the app name it registered, or the name of a local client.</summary>
    public async Task<string> ClientNameAsync(string? actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            return UnknownClient;
        }

        if (LocalClientName(actor) is { } local)
        {
            return local;
        }

        var client = await clients.GetAsync(actor, ct);
        return string.IsNullOrWhiteSpace(client?.ClientName) ? UnknownClient : client.ClientName.Trim();
    }

    public const string UnknownClient = "your AI app";

    /// <summary>The name of a client that runs on this computer ("stdio:claude-code" gives "claude-code"); null for any other actor.</summary>
    public static string? LocalClientName(string actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        const string Prefix = "stdio:";
        return actor.StartsWith(Prefix, StringComparison.Ordinal) && actor.Length > Prefix.Length ? actor[Prefix.Length..] : null;
    }

    /// <summary>The head of Claude's column on the newest page: what the line waits for, or that Waymark is paused.</summary>
    public static string NowText(bool paused, string client)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(client);
        return paused ? "paused: every call is refused at the line" : $"waiting for {client}'s next call";
    }

    /// <summary>The words beside "Claude" in the column's head on an earlier page: the client is named only when it goes by another name.</summary>
    public static string AskedText(string client)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(client);
        return string.Equals(client, "Claude", StringComparison.OrdinalIgnoreCase) ? "why it asked" : $"{client} · why it asked";
    }

    /// <summary>
    /// The start of the session still going: the newest 15-minute slot with calls must be this slot or the one before, and the session reaches back
    /// through every slot that follows another without a gap. Null when the newest call is older than that.
    /// </summary>
    public static DateTimeOffset? SessionStart(IEnumerable<DateTimeOffset> busySlots, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(busySlots);
        var starts = busySlots.Distinct().OrderByDescending(start => start).ToList();
        if (starts.Count == 0 || nowUtc - starts[0] >= Slot * 2)
        {
            return null;
        }

        var start = starts[0];
        foreach (var earlier in starts.Skip(1))
        {
            if (start - earlier > Slot)
            {
                break;
            }

            start = earlier;
        }

        return start;
    }

    /// <summary>The terminals that get a lane: those that run, then those that crashed lately, at most <see cref="MaxLanes"/>.</summary>
    public static IReadOnlyList<TerminalModel> LanesOf(IEnumerable<TerminalInfo> live, IEnumerable<TerminalInfo> crashed)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(crashed);
        return live.Concat(crashed).Select(info => info.Terminal).DistinctBy(terminal => terminal.Id).Take(MaxLanes).ToList();
    }

    /// <summary>
    /// What a terminal's lane shows on one line: its own events (crash, end, errors), the command that started its program, or the running line
    /// while the line falls between the program's start and end.
    /// </summary>
    public static LaneMark MarkOf(LineItem item, TerminalModel lane)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(lane);
        if (item.Notice is { } notice && notice.TerminalId == lane.Id)
        {
            return notice.Kind switch
            {
                TerminalNoticeKind.Crashed => LaneMark.Crashed,
                TerminalNoticeKind.Exited or TerminalNoticeKind.StoppedByOwner => LaneMark.Ended,
                _ => LaneMark.Errors,
            };
        }

        if (item.Run is { } run && run.TerminalId == lane.Id && (run.Id == lane.CurrentRunId || run.Id == lane.LastRunId)
            && run.Status is not (CommandRunStatus.WaitingApproval or CommandRunStatus.Denied))
        {
            return LaneMark.Started;
        }

        return RunsAt(lane, item.AtUtc) ? LaneMark.Running : LaneMark.None;
    }

    /// <summary>True when the terminal's program ran at the moment.</summary>
    public static bool RunsAt(TerminalModel lane, DateTimeOffset atUtc)
    {
        ArgumentNullException.ThrowIfNull(lane);
        return lane.StartedUtc is { } started && atUtc > started && (lane.EndedUtc is not { } ended || atUtc < ended);
    }
}
