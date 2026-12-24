using Waymark.Core.Agents;
using Waymark.Core.Tools;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;

namespace Waymark.Tests.Agents;

public sealed class AgentsViewTests
{
    private static AgentOverviewRow Row(int queued = 0, int running = 0, string? waiting = null, bool enabled = true, AgentTaskStatus? last = null) =>
        new(AgentSamples.Definition(settings: AgentSamples.Settings(enabled: enabled)), new AgentTaskSummary(1, queued, running, last, null, 0), waiting);

    [Fact]
    public void TheFormRoundTripsTheSettings()
    {
        var settings = AgentSamples.Settings(
            tools: ["code_read", "memory_save"],
            workspaces: ["Api", "Shop"],
            mode: AgentApprovalMode.Ask,
            limits: new AgentLimits(12, 2048, 90, 1_000),
            delegates: [4, 2]);

        var form = AgentForm.From(settings);
        Assert.Equal("1.5", form.TimeLimitMinutes);
        var (back, errors) = form.ToSettings();

        Assert.Empty(errors);
        Assert.NotNull(back);
        Assert.Equal(settings.Limits, back.Limits);
        Assert.Equal([2L, 4L], back.Delegates);
        Assert.Equal(settings.Tools, back.Tools);
        Assert.Equal(settings.Workspaces, back.Workspaces);
        Assert.Equal((settings.Name, settings.Model, settings.ApprovalMode, settings.Enabled), (back.Name, back.Model, back.ApprovalMode, back.Enabled));
    }

    [Fact]
    public void FieldsThatAreNotNumbersAreNamed()
    {
        var form = AgentForm.From(AgentSamples.Settings());
        form.MaxTurns = "many";
        form.TimeLimitMinutes = "0";

        var (settings, errors) = form.ToSettings();

        Assert.Null(settings);
        Assert.Contains(errors, e => e.StartsWith("Max turns", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Time limit", StringComparison.Ordinal));
    }

    [Fact]
    public void NumbersMayCarryGroupSeparators()
    {
        var form = AgentForm.From(AgentSamples.Settings());
        form.DailyTokenBudget = "2,000,000";

        Assert.Equal(2_000_000, form.ToSettings().Settings!.Limits.DailyTokenBudget);
    }

    [Fact]
    public void TheAgentsItMayCallRoundTrip()
    {
        var form = AgentForm.From(AgentSamples.Settings(delegates: [3]));
        form.Delegates.Add(8);

        Assert.Equal([3L, 8L], form.ToSettings().Settings!.Delegates);
    }

    [Fact]
    public void AFormIsChangedOnlyWhenASettingIsNotWhenTheSwitchMoves()
    {
        var settings = AgentSamples.Settings(tools: ["code_read", "memory_save"], workspaces: ["Shop"], delegates: [4]);
        var saved = AgentForm.From(settings);
        var form = AgentForm.From(settings);
        Assert.True(form.SameAs(saved));

        form.Enabled = !form.Enabled;
        Assert.True(form.SameAs(saved));

        // Taken away and given back in another order is no change.
        form.Tools.Remove("code_read");
        Assert.False(form.SameAs(saved));
        form.Tools.Add("code_read");
        Assert.True(form.SameAs(saved));
    }

    public static TheoryData<string> FormChanges => ["name", "description", "provider", "model", "instructions", "approvals", "kind", "turns", "output", "time", "budget", "workspaces", "delegates"];

    [Theory]
    [MemberData(nameof(FormChanges))]
    public void EachSettingCountsAsAChange(string field)
    {
        var saved = AgentForm.From(AgentSamples.Settings());
        var form = AgentForm.From(AgentSamples.Settings());
        switch (field)
        {
            case "name": form.Name = "other"; break;
            case "description": form.Description = "Other."; break;
            case "provider": form.Provider = "other"; break;
            case "model": form.Model = "other"; break;
            case "instructions": form.Instructions = "Other."; break;
            case "approvals": form.ApprovalMode = AgentApprovalMode.Ask; break;
            case "kind": form.ChooseKind(AgentKind.Conversation); break;
            case "turns": form.MaxTurns = "9"; break;
            case "output": form.MaxOutputTokens = "9000"; break;
            case "time": form.TimeLimitMinutes = "9"; break;
            case "budget": form.DailyTokenBudget = "9"; break;
            case "workspaces": form.Workspaces.Add("Shop"); break;
            default: form.Delegates.Add(9); break;
        }

        Assert.False(form.SameAs(saved));
    }
    [Fact]
    public void StatesSayWhatTheAgentIsDoing()
    {
        Assert.Equal((StatusState.Working, "Running"), AgentsView.StateOf(Row(running: 1, waiting: "x")));
        Assert.Equal((StatusState.Off, "Off"), AgentsView.StateOf(Row(enabled: false, queued: 2)));
        Assert.Equal((StatusState.Working, "2 queued"), AgentsView.StateOf(Row(queued: 2)));
        Assert.Equal((StatusState.Attention, "2 waiting"), AgentsView.StateOf(Row(queued: 2, waiting: "No key")));
        Assert.Equal((StatusState.Attention, "Not ready"), AgentsView.StateOf(Row(waiting: "No key")));
        Assert.Equal((StatusState.Failed, "Last run failed"), AgentsView.StateOf(Row(last: AgentTaskStatus.Failed)));
        Assert.Equal((StatusState.Healthy, "Ready"), AgentsView.StateOf(Row(last: AgentTaskStatus.Succeeded)));
    }

    [Theory]
    [InlineData(AgentTaskStatus.Queued, "Queued")]
    [InlineData(AgentTaskStatus.Running, "Running")]
    [InlineData(AgentTaskStatus.Succeeded, "Done")]
    [InlineData(AgentTaskStatus.Failed, "Failed")]
    [InlineData(AgentTaskStatus.Cancelled, "Cancelled")]
    public void TaskStatesHaveWords(AgentTaskStatus status, string text) =>
        Assert.Equal(text, AgentsView.TaskState(AgentSamples.Task() with { Status = status }).Text);

    [Fact]
    public void ToolsAreSummarisedByPresetOrCount()
    {
        var memory = AgentToolProfiles.Resolve(AgentToolProfiles.Memory, AgentSamples.Registry);

        Assert.Equal($"Memory · {memory.Count} tools", AgentsView.ToolsSummary(memory.ToList(), AgentSamples.Registry));
        Assert.Equal("1 tool", AgentsView.ToolsSummary(["code_read"], AgentSamples.Registry));
    }

    [Fact]
    public void AnOlderAgentsWaymarkGuideIsNotCounted()
    {
        var memory = AgentToolProfiles.Resolve(AgentToolProfiles.Memory, AgentSamples.Registry);

        Assert.Equal($"Memory · {memory.Count} tools", AgentsView.ToolsSummary([.. memory, "waymark_guide"], AgentSamples.Registry));
        Assert.Equal("1 tool", AgentsView.ToolsSummary(["code_read", "waymark_guide"], AgentSamples.Registry));
    }

    [Theory]
    [InlineData(999, "999")]
    [InlineData(4_600, "4.6k")]
    [InlineData(1_250_000, "1.25M")]
    public void TokensAreShort(long tokens, string text) => Assert.Equal(text, AgentsView.Tokens(tokens));

    [Fact]
    public void ABudgetShowsSpentOfTotal()
    {
        Assert.Equal("4.6k / 2M", AgentsView.Budget(4_600, 2_000_000));
        Assert.Equal("4.6k", AgentsView.Budget(4_600, 0));
    }

    [Fact]
    public void FamiliesFollowTheToolsPageOrder()
    {
        var families = AgentsView.Families(AgentSamples.Registry);

        Assert.Equal([ToolGroup.Guide, ToolGroup.Code, ToolGroup.Memory, ToolGroup.Files, ToolGroup.Packages, ToolGroup.Commands, ToolGroup.Agents], families.Select(f => f.Group));
        Assert.Equal(["code_grep", "code_read"], families[1].Tools.Select(t => t.Name));
    }

    [Fact]
    public void DurationCountsFromTheStart()
    {
        var start = new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);
        var task = AgentSamples.Task() with { StartedUtc = start, FinishedUtc = start.AddSeconds(95) };

        Assert.Equal("1 min 35 s", AgentsView.Duration(task, start.AddHours(5)));
        Assert.Equal("-", AgentsView.Duration(task with { StartedUtc = null }, start));
        Assert.Equal("12 s", AgentsView.Duration(task with { FinishedUtc = null }, start.AddSeconds(12)));
    }

    [Fact]
    public void JobsAreCountedWithHowManyAreOn()
    {
        Assert.Equal("On demand", AgentsView.JobsText([]));
        Assert.Equal("1 job", AgentsView.JobsText([Job(1, AgentSamples.Job())]));
        Assert.Equal("2 jobs, 1 on", AgentsView.JobsText([Job(1, AgentSamples.Job()), Job(2, AgentSamples.Job(enabled: false))]));
    }

    [Fact]
    public void TheNextRunIsShownInTheJobsZoneAndFromNow()
    {
        var now = new DateTimeOffset(2026, 12, 14, 1, 0, 0, TimeSpan.Zero); // a Monday
        var job = Job(1, AgentSamples.Job(cron: "0 9 * * 1-5", timeZone: "Asia/Kolkata"), next: new DateTimeOffset(2026, 12, 14, 3, 30, 0, TimeSpan.Zero));

        Assert.Equal("Mon 09:00 Asia/Kolkata · in 2 h 30 min", AgentsView.NextRunText(job, now));
        Assert.Equal("Mon 09:00 Asia/Kolkata · due now", AgentsView.NextRunText(job, now.AddHours(3)));
        Assert.Equal("Off", AgentsView.NextRunText(job with { Settings = job.Settings with { Enabled = false } }, now));
        Assert.Equal("Never again", AgentsView.NextRunText(job with { NextRunUtc = null }, now));
    }

    [Fact]
    public void AnIntervalJobsNextRunIsShownInUtc()
    {
        var now = new DateTimeOffset(2026, 12, 14, 1, 0, 0, TimeSpan.Zero);
        var job = Job(1, AgentSamples.Job(cron: null, every: 30, timeZone: "Asia/Kolkata"), next: now.AddMinutes(5));

        Assert.Equal("Mon 01:05 UTC · in 5 min", AgentsView.NextRunText(job, now));
    }

    [Fact]
    public void TheNextRunFromNowIsShortForTheFigureStrip()
    {
        var now = new DateTimeOffset(2026, 12, 14, 1, 0, 0, TimeSpan.Zero);
        var job = Job(1, AgentSamples.Job(cron: null, every: 30), next: now.AddMinutes(25));

        Assert.Equal("in 25 min", AgentsView.NextRunIn(job, now));
        Assert.Equal("due now", AgentsView.NextRunIn(job, now.AddMinutes(25)));
        Assert.Equal("due now", AgentsView.NextRunIn(job, now.AddHours(1)));
        Assert.Equal("Off", AgentsView.NextRunIn(job with { Settings = job.Settings with { Enabled = false } }, now));
        Assert.Equal("Never again", AgentsView.NextRunIn(job with { NextRunUtc = null }, now));
        Assert.Throws<ArgumentNullException>(() => AgentsView.NextRunIn(null!, now));
    }

    [Fact]
    public void InZoneShowsTheLocalTime()
    {
        var at = new DateTimeOffset(2026, 12, 14, 3, 30, 0, TimeSpan.Zero);

        Assert.Equal("Mon 14 Dec 09:00", AgentsView.InZone(at, "Asia/Kolkata"));
        Assert.Equal("Mon 14 Dec 03:30", AgentsView.InZone(at, "Not/AZone"));
    }

    [Fact]
    public void TheJobFormRoundTripsACronJob()
    {
        var job = Job(5, AgentSamples.Job(name: "weekday", cron: "0 9 * * 1-5", timeZone: "Asia/Kolkata", workspace: "Shop", enabled: false));

        var form = AgentJobForm.From(job);
        var (settings, errors) = form.ToSettings();

        Assert.Empty(errors);
        Assert.Equal(5, form.Id);
        Assert.Equal(AgentJobForm.CronKind, form.Kind);
        Assert.Equal(job.Settings, settings);
    }

    [Fact]
    public void TheJobFormRoundTripsAnIntervalJobAndDropsTheCron()
    {
        var form = AgentJobForm.From(Job(1, AgentSamples.Job(cron: null, every: 90)));

        var (settings, _) = form.ToSettings();

        Assert.Equal(AgentJobForm.EveryKind, form.Kind);
        Assert.Null(settings!.Cron);
        Assert.Equal(90, settings.EveryMinutes);
        Assert.Null(settings.Workspace);
    }

    [Fact]
    public void ACronJobFormDropsTheMinutesAndAnEmptyWorkspaceMeansAny()
    {
        var form = new AgentJobForm { Name = "n", Cron = "0 * * * *", EveryMinutes = "not used", Prompt = "p", Workspace = "  " };

        var (settings, errors) = form.ToSettings();

        Assert.Empty(errors);
        Assert.Equal("0 * * * *", settings!.Cron);
        Assert.Null(settings.EveryMinutes);
        Assert.Null(settings.Workspace);
    }

    [Fact]
    public void MinutesThatAreNotANumberAreNamed()
    {
        var form = new AgentJobForm { Kind = AgentJobForm.EveryKind, EveryMinutes = "hourly" };

        var (settings, errors) = form.ToSettings();

        Assert.Null(settings);
        Assert.StartsWith("Every (minutes)", Assert.Single(errors), StringComparison.Ordinal);
    }

    private static AgentJob Job(long id, AgentJobSettings settings, DateTimeOffset? next = null) =>
        new(id, 1, settings, null, next ?? DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "test");
}
