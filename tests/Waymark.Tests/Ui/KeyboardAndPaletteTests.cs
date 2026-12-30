using Waymark.Host.Components.Layout;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

/// <summary>Where Tab enters a group of choices, what the Ctrl K palette lists first, and what the menu holds.</summary>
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
        var found = NavCatalog.Visible
            .Where(entry => $"{entry.Title} {entry.Hint} {entry.Keywords}".Contains("conn", StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => PaletteOrder.Rank(entry.Title, ["conn"]))
            .Select(entry => entry.Title)
            .ToList();

        Assert.Equal("Connectors", found[0]);
        Assert.Contains("Approvals", found);
    }

    /// <summary>The menu has no scrollbar; it can only keep that promise for so many rows.</summary>
    [Fact]
    public void TheMenuHasNoMoreRowsThanFit() => Assert.InRange(NavCatalog.Menu.Count(), 1, NavCatalog.MaxInMenu);

    [Fact]
    public void ConnectorsIsAPartOfAgents()
    {
        var menu = NavCatalog.Menu.ToList();
        var at = menu.FindIndex(entry => entry.Title == "Connectors");

        Assert.True(menu[at].Child);
        Assert.Equal((AgentSections.Title, false, menu[at].Group), (menu[at - 1].Title, menu[at - 1].Child, menu[at - 1].Group));
    }

    [Fact]
    public void EachGroupIsOneRunOfTheMenuAndNoChildComesFirst()
    {
        var menu = NavCatalog.Menu.ToList();

        Assert.Equal(menu.Select(entry => entry.Group).Order(), menu.Select(entry => entry.Group));
        Assert.All(menu.GroupBy(entry => entry.Group), group => Assert.False(group.First().Child));
        Assert.Equal(menu.Count, menu.Select(entry => entry.Href).Distinct().Count());
    }

    [Fact]
    public void FeedbackIsFoundWithThePickerAndVaultNowhere()
    {
        Assert.DoesNotContain(NavCatalog.Menu, entry => entry.Title is "Feedback" or "Vault");
        Assert.Contains(NavCatalog.Visible, entry => entry.Title == "Feedback");
        Assert.DoesNotContain(NavCatalog.Visible, entry => entry.Title == "Vault");
    }
}
