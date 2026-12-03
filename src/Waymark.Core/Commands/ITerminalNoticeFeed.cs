namespace Waymark.Core.Commands;

/// <summary>The terminal events Waymark keeps in memory (a crash, the owner's stop, an app down, a prompt, new errors), for the Home line.</summary>
public interface ITerminalNoticeFeed
{
    /// <summary>The events at or after the moment, newest first, at most <paramref name="limit"/>. Not stored: a restart starts the list empty.</summary>
    IReadOnlyList<TerminalNotice> Recent(DateTimeOffset sinceUtc, int limit);
}
