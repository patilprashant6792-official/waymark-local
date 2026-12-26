using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

/// <summary>Where Tab enters a group of choices, and what the Ctrl K palette lists first.</summary>
public sealed class KeyboardAndPaletteTests
{
    [Theory]
    [InlineData(new[] { true, true, true }, 1, 1)]
    [InlineData(new[] { true, true }, -1, 0)]
    [InlineData(new[] { false, true, true }, 0, 1)]
    [InlineData(new[] { false, false }, 1, -1)]
    [InlineData(new bool[0], -1, -1)]
    [InlineData(new[] { true }, 5, 0)]
    public void TabStopsAtTheChoiceOrAtTheFirstThatCanBeUsed(bool[] usable, int chosen, int expected) => Assert.Equal(expected, SegmentedKeys.TabStop(usable, chosen));

    [Theory]
    [InlineData("Connectors", "conn", 0)]
    [InlineData("Open wm-connect", "conn", 1)]
    [InlineData("Approvals", "conn", 2)]
    [InlineData("Access keys", "KEYS access", 1)]
    [InlineData("Access keys", "access tokens", 2)]
    [InlineData("Home", "", 1)]
    public void ANameThatWasTypedComesFirst(string title, string typed, int rank) =>
        Assert.Equal(rank, PaletteOrder.Rank(title, typed.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

    [Fact]
    public void ConnectorsComesBeforeApprovalsForConn()
    {
        var found = Waymark.Host.Components.Layout.NavCatalog.Visible
            .Where(entry => $"{entry.Title} {entry.Hint} {entry.Keywords}".Contains("conn", StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => PaletteOrder.Rank(entry.Title, ["conn"]))
            .Select(entry => entry.Title)
            .ToList();

        Assert.Equal("Connectors", found[0]);
        Assert.Contains("Approvals", found);
    }
}
