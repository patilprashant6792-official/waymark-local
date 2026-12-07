using Waymark.Core.Memory;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

public sealed class FlowViewTests
{
    private static FeatureComponentStatus Here(FlowLinkState? link = FlowLinkState.Calls) => new("src/A.cs:A.M", true, null, link);

    private static FeatureComponentStatus Gone() => new("src/A.cs:A.M", false, "not in the code", FlowLinkState.NotOnThisBranch);

    [Fact]
    public void AFlowWithoutStatusesIsNotChecked()
    {
        var health = FlowHealth.Of(null);

        Assert.False(health.Checked);
        Assert.False(health.Matches);
        Assert.Equal("off", FlowView.DotClass(health));
        Assert.Equal("Not checked yet", FlowView.DotText(health));
    }

    [Fact]
    public void HealthCountsStepsOffTheBranchAndLinksThatDoNotCall()
    {
        var health = FlowHealth.Of([Here(null), Here(), Gone(), Here(FlowLinkState.DoesNotCall), Here(FlowLinkState.DoesNotCall)]);

        Assert.True(health.Checked);
        Assert.Equal(1, health.Missing);
        Assert.Equal(2, health.Broken);
        Assert.False(health.Matches);
    }

    [Fact]
    public void ACheckedFlowWithNoProblemMatches()
    {
        var health = FlowHealth.Of([Here(null), Here(), Here(FlowLinkState.Declared), Here(FlowLinkState.NameOnly)]);

        Assert.True(health.Matches);
        Assert.Equal("ok", FlowView.DotClass(health));
        Assert.Equal("Every step matches the code", FlowView.DotText(health));
    }

    [Fact]
    public void ABrokenLinkWinsOverAStepOffTheBranch()
    {
        var health = new FlowHealth(true, 3, 1);

        Assert.Equal("err", FlowView.DotClass(health));
        Assert.Equal("1 link does not call", FlowView.DotText(health));
    }

    [Theory]
    [InlineData(1, "1 step not on this branch")]
    [InlineData(2, "2 steps not on this branch")]
    public void StepsOffTheBranchAreAWarning(int missing, string text)
    {
        var health = new FlowHealth(true, missing, 0);

        Assert.Equal("warn", FlowView.DotClass(health));
        Assert.Equal(text, FlowView.DotText(health));
    }

    [Fact]
    public void TwoBrokenLinksArePlural() =>
        Assert.Equal("2 links do not call", FlowView.DotText(new FlowHealth(true, 0, 2)));

    [Theory]
    [InlineData(1, 0, true, 0, 0)]
    [InlineData(0, 1, true, 0, 0)]
    [InlineData(0, 0, false, 0, 0)]
    [InlineData(0, 0, true, 1, 0)]
    [InlineData(0, 0, true, 0, 1)]
    public void EachProblemPutsAFlowUnderNeedsAttention(int missing, int broken, bool ordered, int detached, int stale) =>
        Assert.True(FlowView.NeedsAttention(new FlowHealth(true, missing, broken), ordered, detached, stale));

    [Fact]
    public void AHealthyOrderedFlowWithoutNoteTroubleNeedsNoAttention()
    {
        Assert.False(FlowView.NeedsAttention(new FlowHealth(true, 0, 0), ordered: true, detachedNotes: 0, staleNotes: 0));
        Assert.False(FlowView.NeedsAttention(FlowHealth.NotChecked, ordered: true, detachedNotes: 0, staleNotes: 0));
    }

    [Theory]
    [InlineData(-3, "wm-depth-0")]
    [InlineData(0, "wm-depth-0")]
    [InlineData(1, "wm-depth-1")]
    [InlineData(4, "wm-depth-4")]
    [InlineData(7, "wm-depth-7")]
    [InlineData(8, "wm-depth-8")]
    [InlineData(12, "wm-depth-8")]
    public void DepthMapsToALiteralIndentClass(int depth, string expected) =>
        Assert.Equal(expected, FlowView.DepthClass(depth));

    [Fact]
    public void TheTriggerNodeIgnoresItsStatus()
    {
        Assert.Equal("trigger", FlowView.NodeClass(true, null));
        Assert.Equal("trigger", FlowView.NodeClass(true, Gone()));
    }

    [Fact]
    public void ANodeShowsWhatTheCheckFound()
    {
        Assert.Equal("off", FlowView.NodeClass(false, null));
        Assert.Equal("warn", FlowView.NodeClass(false, Gone()));
        Assert.Equal("err", FlowView.NodeClass(false, Here(FlowLinkState.DoesNotCall)));
        Assert.Equal("ok", FlowView.NodeClass(false, Here()));
        Assert.Equal("ok", FlowView.NodeClass(false, Here(FlowLinkState.Declared)));
    }

    [Theory]
    [InlineData("src/Orders/OrderService.cs:OrderService.Place", "src/Orders/OrderService.cs", "OrderService.Place")]
    [InlineData("src/app/user.py:load_user", "src/app/user.py", "load_user")]
    [InlineData("src/Pages/Home.razor", "src/Pages/Home.razor", null)]
    [InlineData("src/Data/schema.sql#L10-40", "src/Data/schema.sql#L10-40", null)]
    [InlineData("C:/repo/src/A.cs", "C:/repo/src/A.cs", null)]
    [InlineData("src/A.cs:", "src/A.cs:", null)]
    public void ASpecSplitsIntoPathAndMember(string spec, string path, string? member)
    {
        var (gotPath, gotMember) = FlowView.SplitSpec(spec);

        Assert.Equal(path, gotPath);
        Assert.Equal(member, gotMember);
    }

    [Fact]
    public void ThePathSummaryCountsStepsFilesAndLevels()
    {
        IReadOnlyList<FeatureMapStep> steps =
        [
            new("src/Home.razor.cs:Home.Pick", 0, "", ""),
            new("src/Home.razor.cs:Home.Apply", 1, "", ""),
            new("SRC/home.razor.cs:Home.Sync", 2, "", ""),
            new("src/Tray.cs:Tray.Set", 3, "", ""),
        ];

        Assert.Equal("4 steps in 2 files · 4 levels deep", FlowView.PathSummary(steps));
    }

    [Fact]
    public void APathOfOneStepIsSingular() =>
        Assert.Equal("1 step in 1 file · 1 level deep", FlowView.PathSummary([new FeatureMapStep("src/A.cs:A.M", 0, "", "")]));

    [Fact]
    public void AnEmptyPathHasNoDepth() =>
        Assert.Equal("0 steps in 0 files · 0 levels deep", FlowView.PathSummary([]));
}
