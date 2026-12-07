using Waymark.Core.Tools;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

public sealed class ToolsViewTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    // tokens = chars / 4, so the figures below read as written.
    private static ToolRow Row(string name, ToolGate gate = ToolGate.Read, int tokens = 100, bool on = true, bool used = true, string module = "Code") =>
        new(new ToolDescriptor(name, module, gate, tokens * 4), on, false, used ? At : null);

    private static IReadOnlyList<ToolRow> Catalog(bool allOn = true) =>
    [
        Row("code_grep", tokens: 400),
        Row("code_read", tokens: 300, used: false),
        Row("memory_recall", tokens: 200, module: "Memory"),
        Row("file_write", ToolGate.Confirm, 500, allOn, module: "Files"),
        Row("file_delete", ToolGate.Confirm, 100, allOn, used: false, module: "Files"),
        Row("folder_delete", ToolGate.Confirm, 100, allOn, used: false, module: "Files"),
        Row("cmd_shell", ToolGate.Confirm, 400, allOn, module: "Commands"),
    ];

    // ----- filter -----

    [Fact]
    public void NoFilterKeepsEveryRow() =>
        Assert.All(Catalog(), row => Assert.True(ToolFilter.None.Keeps(row)));

    [Theory]
    [InlineData("grep", "code_grep", true)]
    [InlineData("GREP", "code_grep", true)]
    [InlineData("  grep  ", "code_grep", true)]
    [InlineData("grep", "code_read", false)]
    [InlineData("files", "file_write", true)]
    [InlineData("memory", "memory_recall", true)]
    [InlineData("commands", "cmd_shell", true)]
    public void WordsMatchTheNameTheModuleOrTheFamily(string words, string tool, bool kept)
    {
        var row = Catalog().Single(r => r.Tool.Name == tool);

        Assert.Equal(kept, (ToolFilter.None with { Search = words }).Keeps(row));
    }

    [Fact]
    public void TheModuleNameMatchesToo()
    {
        var row = Row("code_grep", module: "Waymark.Modules.Code");

        Assert.True((ToolFilter.None with { Search = "modules" }).Keeps(row));
    }

    [Theory]
    [InlineData(ToolKindFilter.Reads, "code_grep", true)]
    [InlineData(ToolKindFilter.Reads, "file_write", false)]
    [InlineData(ToolKindFilter.AsksFirst, "file_write", true)]
    [InlineData(ToolKindFilter.AsksFirst, "code_grep", false)]
    [InlineData(ToolKindFilter.All, "file_write", true)]
    public void TheKindFilterKeepsReadingOrAskingTools(ToolKindFilter kind, string tool, bool kept) =>
        Assert.Equal(kept, (ToolFilter.None with { Kind = kind }).Keeps(Catalog().Single(r => r.Tool.Name == tool)));

    [Theory]
    [InlineData(ToolStateFilter.On, true, true)]
    [InlineData(ToolStateFilter.On, false, false)]
    [InlineData(ToolStateFilter.Off, false, true)]
    [InlineData(ToolStateFilter.Off, true, false)]
    [InlineData(ToolStateFilter.All, false, true)]
    public void TheStateFilterKeepsToolsByTheirSwitch(ToolStateFilter state, bool on, bool kept) =>
        Assert.Equal(kept, (ToolFilter.None with { State = state }).Keeps(Row("code_grep", on: on)));

    [Fact]
    public void TheFamilyFilterKeepsOnlyThatFamily()
    {
        var filter = ToolFilter.None with { Family = ToolGroup.Files };

        Assert.Equal(["file_write", "file_delete", "folder_delete"], Catalog().Where(filter.Keeps).Select(r => r.Tool.Name));
    }

    [Fact]
    public void EveryPartOfTheFilterMustHold()
    {
        var filter = new ToolFilter("delete", ToolKindFilter.AsksFirst, ToolStateFilter.On, ToolGroup.Files);

        Assert.Equal(["file_delete", "folder_delete"], Catalog().Where(filter.Keeps).Select(r => r.Tool.Name));
        Assert.DoesNotContain(Catalog(allOn: false), filter.Keeps);
    }

    // ----- profiles -----

    [Fact]
    public void ReadOnlyWantsOnlyReadingTools()
    {
        Assert.True(ToolsView.WantedBy(ToolsView.ReadOnlyProfile, Row("code_grep").Tool));
        Assert.False(ToolsView.WantedBy(ToolsView.ReadOnlyProfile, Row("file_write", ToolGate.Confirm).Tool));
    }

    [Fact]
    public void EditWantsEverythingButDeleting()
    {
        Assert.True(ToolsView.WantedBy(ToolsView.EditProfile, Row("file_write", ToolGate.Confirm).Tool));
        Assert.False(ToolsView.WantedBy(ToolsView.EditProfile, Row("file_delete", ToolGate.Confirm).Tool));
        Assert.False(ToolsView.WantedBy(ToolsView.EditProfile, Row("FOLDER_DELETE", ToolGate.Confirm).Tool));
    }

    [Fact]
    public void FullWantsEverything() =>
        Assert.All(Catalog(), row => Assert.True(ToolsView.WantedBy(ToolsView.FullProfile, row.Tool)));

    [Fact]
    public void EveryToolOnIsFull() =>
        Assert.Equal(ToolsView.FullProfile, ToolsView.ProfileOf(Catalog()));

    [Fact]
    public void OnlyReadingToolsOnIsReadOnly() =>
        Assert.Equal(ToolsView.ReadOnlyProfile, ToolsView.ProfileOf(Catalog(allOn: false)));

    [Fact]
    public void EverythingButDeletingIsEdit()
    {
        var rows = Catalog().Select(r => r with { Enabled = !r.Tool.Name.Contains("delete", StringComparison.Ordinal) }).ToList();

        Assert.Equal(ToolsView.EditProfile, ToolsView.ProfileOf(rows));
    }

    [Fact]
    public void AnyOtherMixIsCustom()
    {
        var rows = Catalog().Select(r => r.Tool.Name == "code_grep" ? r with { Enabled = false } : r).ToList();

        Assert.Equal(ToolsView.CustomProfile, ToolsView.ProfileOf(rows));
    }

    [Fact]
    public void NoToolsIsCustom() =>
        Assert.Equal(ToolsView.CustomProfile, ToolsView.ProfileOf([]));

    [Fact]
    public void AProfileChangeListsOnlyWhatMustMove()
    {
        var (on, off) = ToolsView.ProfileChange(Catalog(), ToolsView.ReadOnlyProfile);

        Assert.Empty(on);
        Assert.Equal(["file_write", "file_delete", "folder_delete", "cmd_shell"], off);
    }

    [Fact]
    public void GoingFromReadOnlyToEditSwitchesOnAllButDeleting()
    {
        var (on, off) = ToolsView.ProfileChange(Catalog(allOn: false), ToolsView.EditProfile);

        Assert.Equal(["file_write", "cmd_shell"], on);
        Assert.Empty(off);
    }

    [Fact]
    public void TheProfileInPlaceChangesNothing()
    {
        var (on, off) = ToolsView.ProfileChange(Catalog(), ToolsView.FullProfile);

        Assert.Empty(on);
        Assert.Empty(off);
    }

    // ----- families -----

    [Fact]
    public void FamiliesComeInTheHomeLineOrder() =>
        Assert.Equal(
            [ToolGroup.Code, ToolGroup.Memory, ToolGroup.Files, ToolGroup.Commands],
            ToolsView.Families([.. Catalog().Reverse()], ToolFilter.None).Select(f => f.Group));

    [Fact]
    public void AFamilyWithNoShownRowIsLeftOut()
    {
        var families = ToolsView.Families(Catalog(), ToolFilter.None with { Kind = ToolKindFilter.AsksFirst });

        Assert.Equal([ToolGroup.Files, ToolGroup.Commands], families.Select(f => f.Group));
    }

    [Fact]
    public void AFamilyCountsEveryRowButShowsOnlyTheFilteredOnes()
    {
        var rows = Catalog().Select(r => r.Tool.Name == "file_delete" ? r with { Enabled = false } : r).ToList();
        var files = ToolsView.Families(rows, ToolFilter.None with { Search = "write" }).Single();

        Assert.Equal(ToolGroup.Files, files.Group);
        Assert.Equal(["file_write"], files.Shown.Select(r => r.Tool.Name));
        Assert.Equal(3, files.All.Count);
        Assert.Equal(2, files.OnCount);
        Assert.Equal(600, files.OnTokens);
        Assert.True(files.ShownAllOn);
        Assert.Equal("2 of 3 on · 600 tokens", files.Summary);
    }

    [Fact]
    public void TheFamilySwitchIsOffWhenAnyShownToolIsOff()
    {
        var rows = Catalog().Select(r => r.Tool.Name == "file_delete" ? r with { Enabled = false } : r).ToList();
        var files = ToolsView.Families(rows, ToolFilter.None).Single(f => f.Group == ToolGroup.Files);

        Assert.False(files.ShownAllOn);
    }

    [Fact]
    public void TheSummaryWritesThousandsWithASeparator()
    {
        var family = new ToolFamily(ToolGroup.Commands, [], [Row("cmd_project", tokens: 1761)]);

        Assert.Equal("1 of 1 on · 1,761 tokens", family.Summary);
        Assert.False(family.ShownAllOn);
    }

    // ----- columns -----

    private static ToolFamily Family(ToolGroup group, int rows) =>
        new(group, [.. Enumerable.Range(0, rows).Select(i => Row($"x_{i}"))], []);

    [Fact]
    public void TheFiveFamiliesSplitIntoTwoColumnsOfAboutTheSameHeight()
    {
        var (left, right) = ToolsView.Columns(
        [
            Family(ToolGroup.Code, 10), Family(ToolGroup.Memory, 2), Family(ToolGroup.Files, 8), Family(ToolGroup.Packages, 4), Family(ToolGroup.Commands, 9),
        ]);

        Assert.Equal([ToolGroup.Code, ToolGroup.Memory, ToolGroup.Packages], left.Select(f => f.Group));
        Assert.Equal([ToolGroup.Files, ToolGroup.Commands], right.Select(f => f.Group));
    }

    [Fact]
    public void OneFamilyFillsTheLeftColumn()
    {
        var (left, right) = ToolsView.Columns([Family(ToolGroup.Files, 3)]);

        Assert.Single(left);
        Assert.Empty(right);
    }

    [Fact]
    public void NoFamiliesMeanTwoEmptyColumns()
    {
        var (left, right) = ToolsView.Columns([]);

        Assert.Empty(left);
        Assert.Empty(right);
    }

    [Fact]
    public void EachColumnKeepsTheHomeLineOrder()
    {
        var (left, right) = ToolsView.Columns([Family(ToolGroup.Commands, 1), Family(ToolGroup.Code, 1), Family(ToolGroup.Memory, 1), Family(ToolGroup.Files, 1)]);

        Assert.Equal([ToolGroup.Code, ToolGroup.Files], left.Select(f => f.Group));
        Assert.Equal([ToolGroup.Memory, ToolGroup.Commands], right.Select(f => f.Group));
    }

    // ----- shares -----

    [Fact]
    public void SharesFollowOneAnotherInPercentOfEveryDescription()
    {
        // Every tool on: 2,000 tokens in all; Code 700, Memory 200, Files 700, Commands 400.
        var shares = ToolsView.Shares(Catalog());

        Assert.Equal([ToolGroup.Code, ToolGroup.Memory, ToolGroup.Files, ToolGroup.Commands], shares.Select(s => s.Group));
        Assert.Equal([700, 200, 700, 400], shares.Select(s => s.Tokens));
        Assert.Equal([0d, 35d, 45d, 80d], shares.Select(s => Math.Round(s.Start, 6)));
        Assert.Equal([35d, 10d, 35d, 20d], shares.Select(s => Math.Round(s.Width, 6)));
    }

    [Fact]
    public void ToolsThatAreOffLeaveTheEndOfTheBarEmpty()
    {
        // Read-only: 900 tokens of 2,000 are on; files and commands have nothing on and get no slice.
        var shares = ToolsView.Shares(Catalog(allOn: false));

        Assert.Equal([ToolGroup.Code, ToolGroup.Memory], shares.Select(s => s.Group));
        Assert.Equal(45d, Math.Round(shares.Sum(s => s.Width), 6));
    }

    [Fact]
    public void NoToolsMeanNoShares() =>
        Assert.Empty(ToolsView.Shares([]));

    // ----- unused -----

    [Fact]
    public void UnusedToolsAreThoseOnButNotAmongTheRecentCalls()
    {
        Assert.Equal(["code_read", "file_delete", "folder_delete"], ToolsView.Unused(Catalog()).Select(r => r.Tool.Name));
        Assert.Equal(["code_read"], ToolsView.Unused(Catalog(allOn: false)).Select(r => r.Tool.Name));
    }

    [Fact]
    public void NothingIsUnusedWhenEveryToolOnWasUsed() =>
        Assert.Empty(ToolsView.Unused([Row("code_grep"), Row("code_read", on: false, used: false)]));

    [Fact]
    public void TheLastUsedWindowIsFiveHundredCalls() =>
        Assert.Equal(500, ToolCatalog.RecentCalls);
}
