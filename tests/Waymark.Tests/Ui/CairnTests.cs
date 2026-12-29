using Waymark.Core.Tools;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

/// <summary>The pile of stones a run leaves: always the same for the same run, never larger than its size allows, and honest about failures.</summary>
public sealed class CairnTests
{
    private static CairnStone[] Calls(int count, ToolGroup group = ToolGroup.Code, bool failed = false) => [.. Enumerable.Repeat(new CairnStone(group, failed), count)];

    [Fact]
    public void ARunWithoutCallsLeavesNoCairn() => Assert.Null(Cairn.Draw([], 7));

    [Fact]
    public void TheSameRunAlwaysGivesTheSameCairnAndAnotherRunAnother()
    {
        var one = Cairn.Draw(Calls(30), 612)!;
        var again = Cairn.Draw(Calls(30), 612)!;
        var other = Cairn.Draw(Calls(30), 613)!;

        Assert.Equal(one.Layers, again.Layers);
        Assert.NotEqual(one.Layers, other.Layers);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(24)]
    [InlineData(100)]
    [InlineData(240)]
    public void EveryCallIsOneStoneInsideTheDrawing(int calls)
    {
        var cairn = Cairn.Draw(Calls(calls), 9)!;

        Assert.Equal((calls, 1), (cairn.Stones, cairn.CallsPerStone));
        var stones = Assert.Single(cairn.Layers).Path.Split('M', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(calls, stones.Length);
        Assert.All(stones, stone =>
        {
            var start = stone.Split('h')[0].Split(' ');
            Assert.InRange(double.Parse(start[0], System.Globalization.CultureInfo.InvariantCulture), 0, cairn.Width);
            Assert.InRange(double.Parse(start[1], System.Globalization.CultureInfo.InvariantCulture), 0, cairn.Height);
        });
    }

    [Fact]
    public void AVeryLongRunHasFewerStonesAndSaysHowManyCallsEachIs()
    {
        var cairn = Cairn.Draw(Calls(1_000), 9)!;

        Assert.Equal((200, 5), (cairn.Stones, cairn.CallsPerStone));
    }

    [Fact]
    public void EachFamilyIsOneLayerAndFailuresHaveTheirOwn()
    {
        var cairn = Cairn.Draw([.. Calls(3), .. Calls(2, ToolGroup.Memory), .. Calls(1, ToolGroup.Memory, failed: true)], 9)!;

        Assert.Equal(["wm-g-code", "wm-g-memory", Cairn.FailedCss], cairn.Layers.Select(layer => layer.Css));
    }

    [Fact]
    public void AStoneOfSeveralCallsFailedWhenHalfOfThemDid()
    {
        // 480 calls are two to a stone: here one of each two failed.
        var mixed = Cairn.Draw([.. Enumerable.Range(0, 480).Select(i => new CairnStone(ToolGroup.Code, i % 2 == 0))], 9)!;
        var fine = Cairn.Draw(Calls(480), 9)!;

        Assert.Equal(Cairn.FailedCss, Assert.Single(mixed.Layers).Css);
        Assert.Equal("wm-g-code", Assert.Single(fine.Layers).Css);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    public void AnyNumberCanBeTheSeed(long seed) => Assert.NotNull(Cairn.Draw(Calls(20), seed));
}
