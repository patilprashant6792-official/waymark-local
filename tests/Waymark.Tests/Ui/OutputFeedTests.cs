using Waymark.Core.Commands;
using Waymark.Host.Terminal;
using Waymark.Host.Ui;
using Waymark.Modules.Commands;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

public sealed class OutputFeedTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 16, 0, 0, TimeSpan.Zero);

    private static CommandOutputChunk Chunk(long run, long seq, string text) => new(run, 1, seq, text);

    // The text on screen: every line of every block, joined with line breaks.
    private static string Shown(OutputFeed feed) =>
        string.Join("\n", feed.Buffer.Blocks.SelectMany(block => block.Lines).Select(line => new string([.. line.Cells.Select(cell => cell.Character)])));

    [Fact]
    public void ChunksThatArriveWhileReadingAreAddedAfterTheStoredTextOnceAndInOrder()
    {
        var feed = new OutputFeed();
        feed.Begin(7);

        // Seq 1 is already in the stored text; 3 arrives before 2.
        Assert.False(feed.Accept(Chunk(7, 1, "a")));
        Assert.False(feed.Accept(Chunk(7, 3, "c")));
        Assert.False(feed.Accept(Chunk(7, 2, "b")));
        Assert.False(feed.Accept(Chunk(8, 4, "other run")));
        feed.Show(7, "a", 1, followsClears: false);
        feed.End();

        Assert.Equal("abc", Shown(feed));
        Assert.Equal(7, feed.RunId);
    }

    [Fact]
    public void OnlyTheShownRunsNextChunksAreDrawn()
    {
        var feed = new OutputFeed();
        feed.Begin(7);
        feed.Show(7, "a", 1, followsClears: false);
        feed.End();

        Assert.True(feed.Accept(Chunk(7, 2, "b")));
        Assert.False(feed.Accept(Chunk(7, 2, "b")));
        Assert.False(feed.Accept(Chunk(7, 1, "a")));
        Assert.False(feed.Accept(Chunk(8, 3, "x")));

        Assert.Equal("ab", Shown(feed));
    }

    [Fact]
    public void EndDropsWhatAReadKept()
    {
        var feed = new OutputFeed();
        feed.Begin(7);
        feed.Accept(Chunk(7, 2, "late"));
        feed.End();
        feed.Show(7, "a", 1, followsClears: false);

        Assert.Equal("a", Shown(feed));
    }

    [Fact]
    public void ATerminalStartsAgainAfterTheLastClearButARunKeepsAllItsOutput()
    {
        var stored = "old\n" + CommandCoordinator.ClearedMarker + "\nnew";

        var terminal = new OutputFeed();
        terminal.Show(7, stored, 1, followsClears: true);
        Assert.Equal("new", Shown(terminal));
        Assert.True(terminal.Accept(Chunk(7, 2, "\n" + CommandCoordinator.ClearedMarker + "\nfresh")));
        Assert.Equal("fresh", Shown(terminal));

        var run = new OutputFeed();
        run.Show(7, stored, 1, followsClears: false);
        Assert.StartsWith("old", Shown(run), StringComparison.Ordinal);
    }

    [Fact]
    public void ClearShowsNothingAndDrawsNoMoreChunks()
    {
        var feed = new OutputFeed();
        feed.Show(7, "a", 1, followsClears: false);

        feed.Clear();

        Assert.Null(feed.RunId);
        Assert.False(feed.Accept(Chunk(7, 2, "b")));
        Assert.True(feed.Buffer.IsEmpty);
    }

    [Fact]
    public void ADeletedRunShowsNothingOfWhatWasKept()
    {
        var feed = new OutputFeed();
        feed.Begin(7);
        feed.Accept(Chunk(7, 2, "b"));

        feed.Show(null, null, 0, followsClears: false);

        Assert.True(feed.Buffer.IsEmpty);
        Assert.False(feed.Accept(Chunk(7, 3, "c")));
    }

    [Fact]
    public void RunViewNamesTheStateAndTime()
    {
        var waiting = FakeCommandRuns.Run(1, CommandRunStatus.WaitingApproval, Now);
        var failed = FakeCommandRuns.Run(2, CommandRunStatus.Failed, Now, exitCode: 3) with { StartedUtc = Now, EndedUtc = Now.AddSeconds(75) };

        Assert.Equal("not started", RunView.Elapsed(waiting, Now));
        Assert.Equal("1 min 15 s", RunView.Elapsed(failed, Now.AddHours(1)));
        Assert.Equal("Failed (exit 3)", RunView.Chip(failed).Text);
        Assert.Equal("Waiting for you", RunView.Chip(waiting).Text);
    }
}
