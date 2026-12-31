using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>What is read out of an answer: models write the agreed heading in many ways, and everything else must not be taken for a point.</summary>
public sealed class AgentReportReaderTests
{
    [Theory]
    [InlineData("## For the owner")]
    [InlineData("# for the owner:")]
    [InlineData("**For the owner**")]
    [InlineData("**For the owner:**")]
    [InlineData("**For the owner**:")]
    [InlineData("For the owner")]
    [InlineData("For the owner:")]
    [InlineData("### **For the owner**")]
    [InlineData("Left for the owner")]
    public void TheHeadingCountsInEveryWayItIsWritten(string heading) =>
        Assert.Equal(["Set the GitHub rules.", "Pick a name."], AgentReportReader.Points($"Done.\n\n{heading}\n- Set the GitHub rules.\n- Pick a name."));

    [Fact]
    public void NumbersStarsAndTicksAreItemsToo() =>
        Assert.Equal(["One.", "Two.", "Three.", "Four."], AgentReportReader.Points("For the owner:\n1. One.\n2) Two.\n* Three.\n- [ ] Four."));

    [Fact]
    public void MarksAreTakenOutAndAWrappedLineJoinsItsPoint() =>
        Assert.Equal(
            ["docs/packaging.md line 186 is wrong: fix the doc, or turn the gate on.", "Pick a name."],
            AgentReportReader.Points("## For the owner\n- `docs/packaging.md` line 186 is **wrong**:\n  fix the doc, or turn the gate on.\n\n- Pick a name."));

    [Fact]
    public void SmallerItemsBelongToTheirPoint() =>
        Assert.Equal(["Pick a name: Shop Store", "Say when."], AgentReportReader.Points("For the owner\n- Pick a name:\n  - Shop\n  - Store\n- Say when."));

    [Fact]
    public void OneParagraphIsOnePoint() =>
        Assert.Equal(["Decide whether the gate stays off. Nothing else is open."], AgentReportReader.Points("For the owner\n\nDecide whether the gate stays off.\nNothing else is open.\n\nBye."));

    [Theory]
    [InlineData("**For the owner:** decide whether the gate stays off.")]
    [InlineData("For the owner: decide whether the gate stays off.")]
    [InlineData("- **For the owner:** decide whether the gate stays off.\n- **Checked:** everything.")]
    public void ThePointCanStandOnTheHeadingsLine(string answer) =>
        Assert.Equal(["decide whether the gate stays off."], AgentReportReader.Points(answer));

    [Theory]
    [InlineData("## Next run")]
    [InlineData("**Next run**")]
    [InlineData("---")]
    [InlineData("\nThat is all from me.")]
    public void ThePartEndsWhereSomethingElseBegins(string after) =>
        Assert.Equal(["Pick a name."], AgentReportReader.Points($"For the owner\n- Pick a name.\n{after}\n- Not a point."));

    [Theory]
    [InlineData("For the owner\n- None.")]
    [InlineData("For the owner: none")]
    [InlineData("For the owner\nNothing this time.")]
    [InlineData("For the owner\n- None. All was settled.")]
    [InlineData("For the owner")]
    [InlineData("For the owner this means nothing changes.")]
    [InlineData("Everything went well for the owner.\n- One thing.")]
    [InlineData("```\nFor the owner\n- in code\n```")]
    [InlineData("")]
    [InlineData(null)]
    public void WhatIsNoPointIsNotTaken(string? answer) => Assert.Empty(AgentReportReader.Points(answer));

    [Fact]
    public void APointThatOnlyBeginsWithNothingIsKept() =>
        Assert.Equal(["Nothing runs the tests on Windows."], AgentReportReader.Points("For the owner\n- Nothing runs the tests on Windows."));

    [Fact]
    public void TheSamePointCountsOnceAndAFloodIsCut()
    {
        Assert.Equal(["Pick a name."], AgentReportReader.Points("For the owner\n- Pick a name.\n- pick a  name"));
        Assert.Equal(AgentReportRules.MaxPointsPerRun, AgentReportReader.Points("For the owner\n" + string.Join('\n', Enumerable.Range(1, 200).Select(i => $"- Point {i}"))).Count);
    }

    [Fact]
    public void AVeryLongPointIsCutToWhatCanBeKept()
    {
        var point = Assert.Single(AgentReportReader.Points("For the owner\n- " + new string('x', 5_000)));

        Assert.Equal(AgentReportRules.MaxPointChars, point.Length);
        Assert.EndsWith("\u2026", point, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Nothing new.", true)]
    [InlineData("\n**Nothing new.**\n\n- Checked: six files.", true)]
    [InlineData("nothing new", true)]
    [InlineData("Nothing new. I read six files.", true)]
    [InlineData("Nothing newer than task 600 was found.", false)]
    [InlineData("Quiet check: nothing new.", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AQuietRunSaysSoFirst(string? answer, bool quiet) => Assert.Equal(quiet, AgentReportReader.SaysNothingNew(answer));

    [Theory]
    [InlineData("Refreshed 3 flows. All links hold.", "Refreshed 3 flows")]
    [InlineData("## Result\n\nFixed the **login** flow.", "Fixed the login flow")]
    [InlineData("Nothing new. I read six files.", "I read six files")]
    [InlineData("Nothing new.", null)]
    [InlineData("Nothing new", null)]
    [InlineData("**Nothing new.**\n\nTwo flows were repaired.", "Two flows were repaired")]
    [InlineData(" \n ", null)]
    [InlineData(null, null)]
    public void AnAnswerMakesAnUpdateOfItsFirstSentence(string? answer, string? title) => Assert.Equal(title, AgentReportReader.Update(answer)?.Title);

    [Fact]
    public void AnUpdateIsCutToWhatTheWallKeeps()
    {
        var update = AgentReportReader.Update(new string('x', 20_000))!;

        Assert.True(update.Title.Length <= WallRules.MaxTitleChars);
        Assert.True(update.Body.Length <= WallRules.MaxBodyChars);
    }
    [Fact]
    public void TheSameWordsHaveTheSameKey()
    {
        Assert.Equal(AgentReportRules.KeyOf("Pick a name."), AgentReportRules.KeyOf("  pick a\n name"));
        Assert.NotEqual(AgentReportRules.KeyOf("Pick a name."), AgentReportRules.KeyOf("Pick the name."));
    }

    [Theory]
    [InlineData(AgentTaskSources.Schedule, true, 0, 0, "memory_recall", 1, true)]
    [InlineData(AgentTaskSources.Schedule, true, 0, 0, "memory_save", 1, false)]
    [InlineData(AgentTaskSources.Event, true, 0, 0, "code_read", 1, true)]
    [InlineData(AgentTaskSources.Manual, true, 0, 0, "code_read", 1, false)]
    [InlineData(AgentTaskSources.Schedule, false, 0, 0, "code_read", 1, false)]
    [InlineData(AgentTaskSources.Schedule, true, 1, 0, "code_read", 1, false)]
    [InlineData(AgentTaskSources.Schedule, true, 0, 1, "code_read", 1, false)]
    [InlineData(AgentTaskSources.Schedule, true, 0, 0, "file_write", 1, false)]
    [InlineData(AgentTaskSources.Schedule, true, 0, 0, "cmd_shell", 1, false)]
    [InlineData(AgentTaskSources.Schedule, true, 0, 0, "agents", 1, false)]
    [InlineData(AgentTaskSources.Schedule, true, 0, 0, "con_tickets_find", 1, false)]
    [InlineData(AgentTaskSources.Schedule, true, 0, 0, "code_read", 2, false)]
    public void ARunIsQuietOnlyWhenEverythingAgrees(string source, bool saysSo, int points, int failed, string tool, int attempts, bool quiet) =>
        Assert.Equal(quiet, AgentReportRules.IsQuiet(AgentSamples.Task(source: source) with { Attempts = attempts }, saysSo, points, failed, ["waymark_guide", tool]));

    [Theory]
    [InlineData("code_read", true)]
    [InlineData("memory_recall", true)]
    [InlineData("pkg_find", true)]
    [InlineData("wall", true)]
    [InlineData("memory_save", false)]
    [InlineData("file_write", false)]
    [InlineData("cmd_project", false)]
    [InlineData("agents", false)]
    [InlineData("con_tickets_find", false)]
    public void OnlyARunThatLookedChangedNothing(string tool, bool nothing) => Assert.Equal(nothing, AgentReportRules.ChangedNothing(["waymark_guide", tool]));
    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(2, 5, false)]
    [InlineData(2, 4, true)]
    [InlineData(6, 8, true)]
    public void HalfItsCallsFailingAsksForCare(int failed, int calls, bool care) => Assert.Equal(care, AgentReportRules.NeedsCare(failed, calls));
}
