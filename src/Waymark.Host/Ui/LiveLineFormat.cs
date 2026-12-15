using Waymark.Core.LiveFeed;
using Waymark.Logging;

namespace Waymark.Host.Ui;

/// <summary>The words and style classes that describe a live log line. The Live page and the Home live card share them so a line looks the same in both.</summary>
public static class LiveLineFormat
{
    public static string KindWord(LogKind kind) => kind switch
    {
        LogKind.Tool => "tool",
        LogKind.Watcher => "watch",
        LogKind.Auth => "auth",
        LogKind.Command => "cmd",
        _ => "app"
    };

    public static string LevelClass(LogLevel level) => level switch
    {
        >= LogLevel.Error => "err",
        LogLevel.Warning => "warn",
        _ => string.Empty
    };

    // Colour alone is not enough: warnings and errors also carry a word.
    public static string LevelWord(LogLevel level) => level switch
    {
        >= LogLevel.Error => "ERR",
        LogLevel.Warning => "WARN",
        _ => string.Empty
    };

    /// <summary>The audit reference of the tool call a live line shows, so the line can link to the call's details; null for any other line, or when the audit row could not be written.</summary>
    public static long? CallIdOf(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Kind == LogKind.Tool
            && entry.Fields.TryGetValue(ActivityLogging.CallIdField, out var text)
            && long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
                ? id
                : null;
    }

    /// <summary>
    /// The ids of the lines that show their reason: every line that is not about a run, and the oldest line of each run (the lines of one run
    /// share one reason). Lines are given oldest first, whichever way the list then draws them.
    /// </summary>
    public static IReadOnlySet<long> LinesShowingWhy(IReadOnlyList<LogEntry> oldestFirst)
    {
        ArgumentNullException.ThrowIfNull(oldestFirst);
        var runs = new HashSet<long>();
        var lines = new HashSet<long>();
        foreach (var entry in oldestFirst)
        {
            if (RunIdOf(entry) is not { } runId || runs.Add(runId))
            {
                lines.Add(entry.Id);
            }
        }

        return lines;
    }

    /// <summary>The run a command line is about, from the number after #; null for any other line. The lines of one run share one reason, so the lists show it once.</summary>
    public static long? RunIdOf(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var message = entry.Message;
        if (entry.Kind != LogKind.Command || message.Length < 2 || message[0] != '#')
        {
            return null;
        }

        var end = 1;
        while (end < message.Length && char.IsAsciiDigit(message[end]))
        {
            end++;
        }

        return end > 1 && long.TryParse(message.AsSpan(1, end - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : null;
    }
}
