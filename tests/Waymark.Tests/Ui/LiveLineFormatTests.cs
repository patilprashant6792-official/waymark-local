using Microsoft.Extensions.Logging;
using Waymark.Core.LiveFeed;
using Waymark.Host.Ui;
using Waymark.Logging;

namespace Waymark.Tests.Ui;

/// <summary>The live log lines: which run a line is about, and which lines show their reason now that the list is drawn newest first.</summary>
public sealed class LiveLineFormatTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    private static LogEntry Line(long id, LogKind kind, string message) =>
        new(id, At.AddSeconds(id), LogLevel.Information, kind, "test", message, null, new Dictionary<string, string>(), null, null);

    [Fact]
    public void ACommandLineNamesItsRun()
    {
        Assert.Equal(42, LiveLineFormat.RunIdOf(Line(1, LogKind.Command, "#42 dotnet build started")));
        Assert.Null(LiveLineFormat.RunIdOf(Line(2, LogKind.Tool, "#42 code_read")));
        Assert.Null(LiveLineFormat.RunIdOf(Line(3, LogKind.Command, "# no number")));
        Assert.Null(LiveLineFormat.RunIdOf(Line(4, LogKind.Command, "#")));
    }

    [Fact]
    public void OnlyTheOldestLineOfARunShowsItsReason()
    {
        var lines = new[]
        {
            Line(1, LogKind.Command, "#7 started"),
            Line(2, LogKind.Tool, "#18011 code_read"),
            Line(3, LogKind.Command, "#7 finished"),
            Line(4, LogKind.Command, "#8 started"),
            Line(5, LogKind.Watcher, "file changed"),
        };

        var shown = LiveLineFormat.LinesShowingWhy(lines);

        Assert.Equal([1L, 2L, 4L, 5L], shown.Order());
    }

    [Fact]
    public void TheReasonStaysOnTheOldestLineWhateverOrderTheListDraws()
    {
        var lines = new[] { Line(10, LogKind.Command, "#3 a"), Line(11, LogKind.Command, "#3 b"), Line(12, LogKind.Command, "#3 c") };

        var shown = LiveLineFormat.LinesShowingWhy(lines);

        Assert.Equal(10L, Assert.Single(shown));
    }

    [Fact]
    public void NoLinesShowNothingAndNullIsRefused()
    {
        Assert.Empty(LiveLineFormat.LinesShowingWhy([]));
        Assert.Throws<ArgumentNullException>(() => LiveLineFormat.LinesShowingWhy(null!));
    }
}
