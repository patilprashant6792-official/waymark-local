using System.Globalization;
using Waymark.Core.Commands;

namespace Waymark.Host.Ui;

/// <summary>
/// Which lines of Home are pinned above the calls: whatever is still going, so it is found however many calls came after it. What waits for the owner
/// is pinned at once, a command or a call once it takes longer than a moment. A command that outlived its call then settles where it ended. Programs
/// in a terminal run until they are stopped, so they are never pinned: the title bar shows them. Pure, so it is tested on its own.
/// </summary>
public static class LinePins
{
    /// <summary>How long a command or a call goes on before it is pinned: the many that end sooner must not make the page jump.</summary>
    public static readonly TimeSpan After = TimeSpan.FromSeconds(5);

    private const char RunKey = 'r';
    private const char LiveCallKey = 'a';

    /// <summary>Whether the line with this key can change its place while it is open: an agent's work, a command, or a call on its way.</summary>
    public static bool Moves(string? key) => AgentLineView.IsWork(key) || key is [RunKey or LiveCallKey, _, ..];

    /// <summary>The command run a line's key stands for; null for any other line.</summary>
    public static long? RunOf(string? key) =>
        key is [RunKey, _, ..] && long.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>A command that went on after its call returned takes its place among the calls at the time it ended; any other line stays as it is.</summary>
    public static LineItem Settle(LineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item is { CallId: not null, Run: { TerminalId: null, EndedUtc: { } ended } } && ended > item.AtUtc
            ? item with { AtUtc = ended, WhenUtc = item.AtUtc }
            : item;
    }

    /// <summary>
    /// Parts the lines into those pinned, the longest going first, and the rest. The open line keeps the place it had when it was opened.
    /// </summary>
    /// <returns>Also when the next line is due to be pinned, since nothing else happens at that moment; null when none is.</returns>
    public static (IReadOnlyList<LineItem> Pinned, List<LineItem> Others, DateTimeOffset? NextUtc) Split(IReadOnlyList<LineItem> items, WatchedLine? watched, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(items);
        var pinned = new List<LineItem>();
        var rest = new List<LineItem>();
        DateTimeOffset? next = null;
        foreach (var item in items)
        {
            if (watched is not null && watched.Key == item.Key && Moves(item.Key))
            {
                if (watched.Pinned)
                {
                    pinned.Add(item);
                }
                else
                {
                    rest.Add(item with { AtUtc = watched.AtUtc, WhenUtc = item.WhenUtc ?? item.AtUtc });
                }

                continue;
            }

            if (item.Verdict == LineVerdict.Held)
            {
                pinned.Add(item);
                continue;
            }

            if (GoingSince(item) is not { } since)
            {
                rest.Add(item);
                continue;
            }

            var due = since + After;
            if (due <= now)
            {
                pinned.Add(item);
                continue;
            }

            rest.Add(item);
            next = next is { } first && first <= due ? first : due;
        }

        // By when each began, which never changes: a pinned line does not move when it is approved or ends.
        return ([.. pinned.OrderBy(item => item.Run?.RequestedUtc ?? item.AtUtc).ThenBy(item => item.Key, StringComparer.Ordinal)], rest, next);
    }

    // Counted from the request, not from the start: a command the owner just approved was pinned while it waited, and stays.
    private static DateTimeOffset? GoingSince(LineItem item) => item switch
    {
        { Notice: not null } => null,
        { Run: { TerminalId: null, Status: CommandRunStatus.Queued or CommandRunStatus.Running } run } => run.RequestedUtc,
        { CallId: null, Verdict: LineVerdict.Running or LineVerdict.Approved } => item.AtUtc,
        _ => null,
    };
}
