using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentJobRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 1, 0, 0, TimeSpan.Zero); // a Monday, 06:30 in Kolkata

    private static IReadOnlyList<string> Errors(AgentJobSettings job, IReadOnlyCollection<string>? workspaces = null) =>
        AgentJobRules.Normalize(job, workspaces ?? [], Now, out _);

    [Fact]
    public void NormalizeCleansTheJob()
    {
        var input = AgentSamples.Job(name: "  nightly\u0007 ", cron: "  0   2 *  * * ", timeZone: " Asia/Kolkata ", prompt: "  Refresh. ", workspace: " shop ");

        var errors = AgentJobRules.Normalize(input, ["Shop"], Now, out var clean);

        Assert.Empty(errors);
        Assert.Equal(new AgentJobSettings("nightly", "0 2 * * *", null, "Asia/Kolkata", "Refresh.", "shop", true), clean);
    }

    [Fact]
    public void AnEmptyTimeZoneIsThisComputers()
    {
        AgentJobRules.Normalize(AgentSamples.Job(timeZone: "  "), [], Now, out var clean);

        Assert.Equal(AgentJobRules.DefaultTimeZone, clean.TimeZone);
    }

    [Fact]
    public void AnIntervalJobKeepsItsMinutesAndNoCron()
    {
        var errors = AgentJobRules.Normalize(AgentSamples.Job(cron: " ", every: 45), [], Now, out var clean);

        Assert.Empty(errors);
        Assert.Null(clean.Cron);
        Assert.Equal(45, clean.EveryMinutes);
    }

    [Theory]
    [InlineData("", "Give the job a name")]
    [InlineData("   ", "Give the job a name")]
    public void AJobNeedsAName(string name, string error) =>
        Assert.Contains(Errors(AgentSamples.Job(name: name)), e => e.StartsWith(error, StringComparison.Ordinal));

    [Fact]
    public void ANameOverTheLimitIsRefused() =>
        Assert.Contains(Errors(AgentSamples.Job(name: new string('n', AgentJobRules.MaxNameLength + 1))), e => e.Contains("at most 60", StringComparison.Ordinal));

    [Fact]
    public void AJobHasExactlyOneSchedule()
    {
        Assert.Contains(Errors(AgentSamples.Job(cron: "0 * * * *", every: 30)), e => e.StartsWith("Choose one schedule", StringComparison.Ordinal));
        Assert.Contains(Errors(AgentSamples.Job(cron: null, every: null)), e => e.StartsWith("Choose one schedule", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(10_080, true)]
    [InlineData(10_081, false)]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    public void AnIntervalIsFiveMinutesToAWeek(int minutes, bool valid) =>
        Assert.Equal(valid, Errors(AgentSamples.Job(cron: null, every: minutes)).Count == 0);

    [Theory]
    [InlineData("0 9 * * 1-5")]
    [InlineData("*/15 * * * *")]
    [InlineData("30 2 1 * *")]
    [InlineData("0 0 29 2 *")]
    [InlineData("@hourly")]
    [InlineData("@daily")]
    [InlineData("0 9 * * MON-FRI")]
    public void CommonCronExpressionsAreAccepted(string cron) => Assert.Empty(Errors(AgentSamples.Job(cron: cron)));

    [Theory]
    [InlineData("0 9 * *", "has five fields")]
    [InlineData("0 0 9 * * *", "has five fields")]
    [InlineData("61 * * * *", "is not a cron expression")]
    [InlineData("a b c d e", "is not a cron expression")]
    [InlineData("@sometimes", "is not a cron expression")]
    [InlineData("0 0 30 2 *", "never runs")]
    [InlineData("* * * * *", "more often than every 5 minutes")]
    [InlineData("*/2 * * * *", "more often than every 5 minutes")]
    [InlineData("0,1 * * * *", "more often than every 5 minutes")]
    [InlineData("@every_minute", "more often than every 5 minutes")]
    public void BadCronExpressionsSayWhy(string cron, string error) =>
        Assert.Contains(Errors(AgentSamples.Job(cron: cron)), e => e.Contains(error, StringComparison.Ordinal));

    [Fact]
    public void ACronOverTheLengthLimitIsRefused() =>
        Assert.Contains(Errors(AgentSamples.Job(cron: "0 " + new string('1', AgentJobRules.MaxCronLength))), e => e.Contains("at most 100", StringComparison.Ordinal));

    [Fact]
    public void AnUnknownTimeZoneIsRefused() =>
        Assert.Contains(Errors(AgentSamples.Job(timeZone: "Mars/Olympus")), e => e.Contains("not a time zone", StringComparison.Ordinal));

    [Fact]
    public void AnIntervalJobTakesNoNoticeOfALeftoverTimeZone()
    {
        var errors = AgentJobRules.Normalize(AgentSamples.Job(cron: null, every: 10_080, timeZone: "Mars/Base"), [], Now, out var clean);

        Assert.Empty(errors);
        Assert.Equal(AgentJobRules.DefaultTimeZone, clean.TimeZone);
    }

    [Fact]
    public void AnIntervalOutOfRangeSaysTheRange() =>
        Assert.Equal("Choose from 5 minutes to a week (10,080 minutes).", Assert.Single(Errors(AgentSamples.Job(cron: null, every: 3))));

    [Fact]
    public void TheTaskMustSaySomething() =>
        Assert.Contains(Errors(AgentSamples.Job(prompt: "  ")), e => e.StartsWith("Job task:", StringComparison.Ordinal));

    [Fact]
    public void TheWorkspaceMustBeOneOfTheAgents()
    {
        Assert.Contains(Errors(AgentSamples.Job(workspace: "Api"), ["Shop"]), e => e.Contains("'Api' is not one of the agent's workspaces", StringComparison.Ordinal));
        Assert.Contains(Errors(AgentSamples.Job(workspace: "*")), e => e.Contains("is not one of the agent's workspaces", StringComparison.Ordinal));
        Assert.Empty(Errors(AgentSamples.Job(workspace: "Api")));
    }

    [Fact]
    public void EveryProblemIsListedAtOnce()
    {
        var errors = Errors(new AgentJobSettings("", "x", null, "Nowhere/Zone", "", "Api", true), ["Shop"]);

        Assert.Equal(5, errors.Count);
    }

    [Fact]
    public void AnIntervalRunsThatManyMinutesLater() =>
        Assert.Equal(Now.AddMinutes(30), AgentJobRules.NextRun(AgentSamples.Job(cron: null, every: 30), Now));

    [Fact]
    public void ACronRunsInItsTimeZone()
    {
        var job = AgentSamples.Job(cron: "0 9 * * 1-5", timeZone: "Asia/Kolkata");

        // 09:00 in Kolkata is 03:30 UTC, the same Monday.
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 3, 30, 0, TimeSpan.Zero), AgentJobRules.NextRun(job, Now));
        // Strictly after: from that moment, the next is Tuesday.
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 3, 30, 0, TimeSpan.Zero), AgentJobRules.NextRun(job, new DateTimeOffset(2026, 12, 14, 3, 30, 0, TimeSpan.Zero)));
        // Friday's run is followed by Monday's.
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 3, 30, 0, TimeSpan.Zero), AgentJobRules.NextRun(job, new DateTimeOffset(2026, 12, 18, 4, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void ATimeSkippedByDaylightSavingRunsRightAfterTheJump()
    {
        // New York jumps from 02:00 to 03:00 on 14 March 2027; 02:30 does not exist that day.
        var job = AgentSamples.Job(cron: "30 2 * * *", timeZone: "America/New_York");

        var next = AgentJobRules.NextRun(job, new DateTimeOffset(2027, 3, 14, 5, 0, 0, TimeSpan.Zero))!.Value;

        Assert.Equal(new DateTimeOffset(2027, 3, 14, 7, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void AScheduleThatCannotBeReadNeverRuns()
    {
        Assert.Null(AgentJobRules.NextRun(AgentSamples.Job(cron: "nonsense"), Now));
        Assert.Null(AgentJobRules.NextRun(AgentSamples.Job(timeZone: "Mars/Olympus"), Now));
        Assert.Null(AgentJobRules.NextRun(AgentSamples.Job(cron: "0 0 30 2 *"), Now));
        Assert.Null(AgentJobRules.NextRun(AgentSamples.Job(cron: null, every: null), Now));
    }

    [Fact]
    public void UpcomingListsTheNextRunsInOrder()
    {
        var runs = AgentJobRules.Upcoming(AgentSamples.Job(cron: "0 */6 * * *"), Now, 3);

        Assert.Equal([Now.AddHours(5), Now.AddHours(11), Now.AddHours(17)], runs);
        Assert.Empty(AgentJobRules.Upcoming(AgentSamples.Job(cron: "0 0 30 2 *"), Now, 3));
        Assert.Empty(AgentJobRules.Upcoming(AgentSamples.Job(), Now, 0));
    }

    [Fact]
    public void AJobIsDueWhenItIsOnItsAgentIsOnAndItsTimeHasCome()
    {
        var job = new AgentJob(1, 1, AgentSamples.Job(), null, Now, Now, Now, "t");

        Assert.True(AgentJobRules.IsDue(job, agentEnabled: true, Now));
        Assert.True(AgentJobRules.IsDue(job, agentEnabled: true, Now.AddHours(5)));
        Assert.False(AgentJobRules.IsDue(job, agentEnabled: true, Now.AddSeconds(-1)));
        Assert.False(AgentJobRules.IsDue(job, agentEnabled: false, Now));
        Assert.False(AgentJobRules.IsDue(job with { Settings = job.Settings with { Enabled = false } }, agentEnabled: true, Now));
        Assert.False(AgentJobRules.IsDue(job with { NextRunUtc = null }, agentEnabled: true, Now));
    }

    [Theory]
    [InlineData(30, "Every 30 minutes")]
    [InlineData(60, "Every hour")]
    [InlineData(120, "Every 2 hours")]
    [InlineData(90, "Every 90 minutes")]
    [InlineData(1_440, "Every day")]
    [InlineData(2_880, "Every 2 days")]
    public void IntervalsReadNaturally(int minutes, string text) =>
        Assert.Equal(text, AgentJobRules.Describe(AgentSamples.Job(cron: null, every: minutes)));

    [Fact]
    public void ACronReadsAsItsPresetOrItself()
    {
        Assert.Equal("Weekdays at 09:00 (Asia/Kolkata)", AgentJobRules.Describe(AgentSamples.Job(cron: "0 9 * * 1-5", timeZone: "Asia/Kolkata")));
        Assert.Equal("15 3 * * 6 (UTC)", AgentJobRules.Describe(AgentSamples.Job(cron: "15 3 * * 6")));
    }

    [Fact]
    public void EveryPresetIsAValidSchedule() =>
        Assert.All(AgentJobRules.CronPresets, preset => Assert.Empty(Errors(AgentSamples.Job(cron: preset.Cron))));

    [Fact]
    public void AJobsTasksShareOneDedupeKey()
    {
        Assert.Equal("job:12", AgentJobRules.DedupeKeyOf(12));
        Assert.Equal("job:12", new AgentJob(12, 1, AgentSamples.Job(), null, null, Now, Now, "t").DedupeKey);
    }
}
