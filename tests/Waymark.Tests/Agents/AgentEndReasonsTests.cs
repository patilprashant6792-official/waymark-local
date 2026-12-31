using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

/// <summary>What each ending means for the owner, how a schedule reads as a chip, and the New agent page's starting points.</summary>
public sealed class AgentEndReasonsTests
{
    [Theory]
    [InlineData(null, AgentEndFix.RunAgain)]
    [InlineData(AgentEndReason.Done, AgentEndFix.None)]
    [InlineData(AgentEndReason.CancelledByOwner, AgentEndFix.None)]
    [InlineData(AgentEndReason.CancelledWithParent, AgentEndFix.None)]
    [InlineData(AgentEndReason.CancelledByCaller, AgentEndFix.None)]
    [InlineData(AgentEndReason.TurnLimit, AgentEndFix.RaiseLimits)]
    [InlineData(AgentEndReason.OutputLimit, AgentEndFix.RunAgain)]
    [InlineData(AgentEndReason.TimeLimit, AgentEndFix.RaiseLimits)]
    [InlineData(AgentEndReason.NoKey, AgentEndFix.AddKey)]
    [InlineData(AgentEndReason.KeyRejected, AgentEndFix.AddKey)]
    [InlineData(AgentEndReason.RequestRejected, AgentEndFix.ChangeModel)]
    [InlineData(AgentEndReason.ProviderFailed, AgentEndFix.RunAgain)]
    [InlineData(AgentEndReason.NoTools, AgentEndFix.ChangeTools)]
    [InlineData(AgentEndReason.Paused, AgentEndFix.Resume)]
    [InlineData(AgentEndReason.ContextFull, AgentEndFix.RunAgain)]
    [InlineData(AgentEndReason.Interrupted, AgentEndFix.RunAgain)]
    [InlineData(AgentEndReason.Unexpected, AgentEndFix.RunAgain)]
    public void EachEndingOffersItsFix(AgentEndReason? reason, AgentEndFix fix) =>
        Assert.Equal(fix, AgentEndReasons.FixOf(reason));

    [Fact]
    public void EveryReasonHasAFix() =>
        Assert.All(Enum.GetValues<AgentEndReason>(), reason => Assert.True(Enum.IsDefined(AgentEndReasons.FixOf(reason))));

    [Theory]
    [InlineData(AgentTaskStatus.Queued, null, "Waiting in the queue")]
    [InlineData(AgentTaskStatus.Running, null, "Working")]
    [InlineData(AgentTaskStatus.Succeeded, AgentEndReason.Done, "Done")]
    [InlineData(AgentTaskStatus.Failed, AgentEndReason.TurnLimit, "Stopped at the turn limit")]
    [InlineData(AgentTaskStatus.Failed, AgentEndReason.NoKey, "No provider key is saved")]
    [InlineData(AgentTaskStatus.Cancelled, AgentEndReason.CancelledWithParent, "Cancelled with the task that handed it on")]
    [InlineData(AgentTaskStatus.Cancelled, AgentEndReason.CancelledByOwner, "Cancelled by you")]
    [InlineData(AgentTaskStatus.Cancelled, AgentEndReason.CancelledByCaller, "Cancelled by whoever asked for it")]
    [InlineData(AgentTaskStatus.Cancelled, null, "Cancelled")]
    [InlineData(AgentTaskStatus.Failed, null, "Failed")]
    [InlineData(AgentTaskStatus.Failed, AgentEndReason.Unexpected, "Failed")]
    public void TheHeadlineSaysHowItEnded(AgentTaskStatus status, AgentEndReason? reason, string expected) =>
        Assert.Equal(expected, AgentEndReasons.Headline(status, reason));

    [Fact]
    public void EveryFailureReasonHasAHeadline() =>
        Assert.All(Enum.GetValues<AgentEndReason>(), reason => Assert.False(string.IsNullOrWhiteSpace(AgentEndReasons.Headline(AgentTaskStatus.Failed, reason))));

    [Theory]
    [InlineData("0 2 * * *", "02:00 daily")]
    [InlineData("30 9 * * 1-5", "Weekdays 09:30")]
    [InlineData("0 10 * * 0,6", "Weekends 10:00")]
    [InlineData("0 8 * * 1", "Mon 08:00")]
    [InlineData("0 8 * * 7", "Sun 08:00")]
    [InlineData("0 8 * * 0", "Sun 08:00")]
    [InlineData("*/15 * * * *", "Every 15 min")]
    [InlineData("0 * * * *", "Hourly")]
    [InlineData("0 */4 * * *", "Every 4 h")]
    public void ACommonCronReadsAsAShortChip(string cron, string expected) =>
        Assert.Equal(expected, AgentJobRules.ShortDescribe(AgentSamples.Job(cron: cron, timeZone: "Europe/Berlin")));

    [Theory]
    [InlineData("0 9 1 * *")]
    [InlineData("15 * * * *")]
    [InlineData("0 9 * * 1,3")]
    [InlineData("bad")]
    public void AnyOtherCronFallsBackToTheLongForm(string cron)
    {
        var job = AgentSamples.Job(cron: cron, timeZone: "UTC");

        Assert.Equal(AgentJobRules.Describe(job), AgentJobRules.ShortDescribe(job));
    }

    [Theory]
    [InlineData(1440, "Daily")]
    [InlineData(60, "Hourly")]
    [InlineData(2880, "Every 2 d")]
    [InlineData(180, "Every 3 h")]
    [InlineData(15, "Every 15 min")]
    public void AnIntervalReadsAsAShortChip(int minutes, string expected) =>
        Assert.Equal(expected, AgentJobRules.ShortDescribe(AgentSamples.Job(cron: null, every: minutes)));

    [Fact]
    public void TheTemplatesHaveUniqueIdsAndOnlyTheBlankOneHasNoToolPreset()
    {
        Assert.Equal(AgentTemplates.All.Count, AgentTemplates.All.Select(template => template.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal([AgentTemplates.Blank], AgentTemplates.All.Where(template => template.Profile is null).Select(template => template.Id));
        Assert.All(AgentTemplates.All.Where(template => template.Profile is not null), template =>
        {
            Assert.True(AgentRules.IsValidName(template.ExampleName), template.ExampleName);
            Assert.False(BuiltInAgents.IsReservedName(template.ExampleName));
            Assert.InRange(template.ExampleInstructions.Length, 1, AgentRules.MaxInstructionsLength);
            Assert.InRange(template.ExampleDescription.Length, 1, AgentRules.MaxDescriptionLength);
            Assert.InRange(template.ExampleNews.Length, 1, AgentRules.MaxNewsLength);
        });
    }

    [Fact]
    public void TheEditorAsksBeforeFileChanges() =>
        Assert.Equal(AgentApprovalMode.Ask, AgentTemplates.Find(AgentTemplates.Editor).ApprovalMode);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-such-template")]
    public void AnUnknownTemplateIsTheMemoryKeeper(string? id) =>
        Assert.Same(AgentTemplates.All[0], AgentTemplates.Find(id));

    [Fact]
    public void ATemplateIsFoundIgnoringCase() =>
        Assert.Equal(AgentTemplates.Reader, AgentTemplates.Find(AgentTemplates.Reader.ToUpperInvariant()).Id);

    [Fact]
    public void TheBudgetsOfferNoneLast() =>
        Assert.Equal(0, AgentTemplates.Budgets[^1]);
}
