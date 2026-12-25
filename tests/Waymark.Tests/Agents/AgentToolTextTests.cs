using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentToolTextTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);

    private static AgentTask Task(AgentTaskStatus status, string? summary = null, string? error = null) =>
        AgentSamples.Task(id: 12, status: status) with
        {
            StartedUtc = Start,
            FinishedUtc = status is AgentTaskStatus.Queued or AgentTaskStatus.Running ? null : Start.AddSeconds(34),
            Summary = summary,
            Error = error,
            Turns = 9,
            ToolCalls = 17,
            Usage = new AgentUsage(20, 5_000, 250_000, 0),
            Priority = 80,
        };

    [Fact]
    public void AnEmptyListSaysWhy()
    {
        Assert.StartsWith("There are no agents yet", AgentToolText.List([], 1, 1, 0, null, callerIsAgent: false), StringComparison.Ordinal);
        Assert.StartsWith("You may not give work to any agent", AgentToolText.List([], 1, 1, 0, null, callerIsAgent: true), StringComparison.Ordinal);
        Assert.StartsWith("No agent matches 'x'", AgentToolText.List([], 1, 1, 0, "x", callerIsAgent: false), StringComparison.Ordinal);
    }

    [Fact]
    public void EachAgentShowsItsPurposeScopeStateAndJobs()
    {
        var agent = AgentSamples.Definition(settings: AgentSamples.Settings(workspaces: ["Shop"], tools: ["code_read", "agents"]) with { Description = "" });
        var jobs = new[]
        {
            new AgentJob(1, 1, AgentSamples.Job(name: "nightly"), null, new DateTimeOffset(2026, 12, 13, 2, 0, 0, TimeSpan.Zero), Start, Start, "t"),
            new AgentJob(2, 1, AgentSamples.Job(name: "weekly", enabled: false), null, null, Start, Start, "t"),
            new AgentJob(3, 1, AgentSamples.Job(name: "stuck"), null, null, Start, Start, "t"),
        };
        var items = new[] { new AgentListItem(agent, new AgentTaskSummary(1, 2, 1, null, null, 0), jobs) };

        var text = AgentToolText.List(items, 1, 2, 3, null, callerIsAgent: false);

        Assert.Contains("- memory-curator: (no description)", text, StringComparison.Ordinal);
        Assert.Contains("fake-model · workspaces: Shop · 2 tools, can call agents · busy, 2 queued", text, StringComparison.Ordinal);
        Assert.Contains("jobs: nightly (0 2 * * * (UTC), next 2026-12-13 02:00 UTC); weekly (0 2 * * * (UTC), off); stuck (0 2 * * * (UTC), not scheduled)", text, StringComparison.Ordinal);
        Assert.Contains("More: agents(action='list', page=2).", text, StringComparison.Ordinal);
        Assert.EndsWith("waitSeconds=0 to go on or up to 45 to wait).", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 0, true, "idle")]
    [InlineData(3, 0, true, "3 queued")]
    [InlineData(0, 1, true, "busy")]
    [InlineData(0, 0, false, "switched off")]
    public void TheStateIsOneWord(int queued, int running, bool enabled, string state)
    {
        var agent = AgentSamples.Definition(settings: AgentSamples.Settings(enabled: enabled));

        var text = AgentToolText.List([new AgentListItem(agent, new AgentTaskSummary(1, queued, running, null, null, 0), [])], 1, 1, 1, "cur", false);

        Assert.Contains("· " + state + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.DoesNotContain("More:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AQueuedTaskSaysWhatIsAheadAndHowToWait()
    {
        var first = AgentToolText.Task(Task(AgentTaskStatus.Queued), 0, Start, null);
        var behind = AgentToolText.Task(Task(AgentTaskStatus.Queued), 2, Start, "A note.");

        Assert.StartsWith("Task #12 for memory-curator: queued, next in line for this agent (priority 80).", first, StringComparison.Ordinal);
        Assert.Contains("queued, 2 ahead of it for this agent", behind, StringComparison.Ordinal);
        Assert.Contains("A note.", behind, StringComparison.Ordinal);
        Assert.EndsWith("agents(action='status', taskId=12, waitSeconds=45).", behind, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunningTaskSaysHowFarItGot() =>
        Assert.Contains("running for 1 min 30 s, 9 turns and 17 tool calls so far.", AgentToolText.Task(Task(AgentTaskStatus.Running), null, Start.AddSeconds(90), null), StringComparison.Ordinal);

    [Fact]
    public void ADoneTaskBringsTheAnswerAndNoWaitHint()
    {
        var text = AgentToolText.Task(Task(AgentTaskStatus.Succeeded, summary: " Saved flow 174. "), null, Start, null);

        // The figure the budget and the card count; what was only read from the cache is named apart.
        Assert.Contains("done in 34 s, 9 turns, 17 tool calls, 5k tokens (250k more read from the cache).", text, StringComparison.Ordinal);
        Assert.EndsWith("Answer:" + Environment.NewLine + "Saved flow 174.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Wait for it", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ADoneTaskWithoutAFinalMessageSaysSo() =>
        Assert.Contains("(The agent ended without a final message.)", AgentToolText.Task(Task(AgentTaskStatus.Succeeded), null, Start, null), StringComparison.Ordinal);

    [Fact]
    public void FailedAndCancelledTasksSayWhy()
    {
        Assert.Contains("failed after 34 s: Out of budget.", AgentToolText.Task(Task(AgentTaskStatus.Failed, error: "Out of budget."), null, Start, null), StringComparison.Ordinal);
        Assert.Contains("failed after 34 s: no reason was recorded", AgentToolText.Task(Task(AgentTaskStatus.Failed), null, Start, null), StringComparison.Ordinal);
        Assert.Contains("cancelled: Cancelled before it started.", AgentToolText.Task(Task(AgentTaskStatus.Cancelled, error: "Cancelled before it started."), null, Start, null), StringComparison.Ordinal);
        Assert.Contains("cancelled: stopped before it finished", AgentToolText.Task(Task(AgentTaskStatus.Cancelled), null, Start, null), StringComparison.Ordinal);
    }

    [Fact]
    public void TasksListShortensEachLineAndShowsTheOutcome()
    {
        var done = Task(AgentTaskStatus.Succeeded, summary: "All flows current.") with { Id = 3, Prompt = "Refresh\nthe   flows.", CreatedUtc = Start };
        var failed = Task(AgentTaskStatus.Failed, error: "No key.") with { Id = 2, CreatedUtc = Start };
        var queued = Task(AgentTaskStatus.Queued) with { Id = 1, CreatedUtc = Start };

        var text = AgentToolText.Tasks([done, failed, queued], 1, more: true, "the ones you asked for");

        Assert.Contains("- #3 memory-curator · succeeded · 2026-12-12 08:00 UTC · Refresh the flows. → All flows current.", text, StringComparison.Ordinal);
        Assert.Contains("- #2 memory-curator · failed · 2026-12-12 08:00 UTC · Refresh the flows. → No key.", text, StringComparison.Ordinal);
        Assert.Contains("- #1 memory-curator · queued · 2026-12-12 08:00 UTC · Refresh the flows." + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("More: the same call with page=2.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void NoTasksIsSaid()
    {
        Assert.Equal("No tasks (mine).", AgentToolText.Tasks([], 1, false, "mine"));
        Assert.Equal("No tasks on page 3 (mine).", AgentToolText.Tasks([], 3, false, "mine"));
    }

    [Theory]
    [InlineData(-5, "0 s")]
    [InlineData(59, "59 s")]
    [InlineData(61, "1 min 1 s")]
    [InlineData(3_660, "1 h 1 min")]
    [InlineData(172_799, "47 h 59 min")]
    [InlineData(604_799, "6 d 23 h")]
    [InlineData(604_800, "7 d")]
    public void DurationsAreShort(int seconds, string text) => Assert.Equal(text, AgentToolText.Duration(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void ShortJoinsLinesAndCuts()
    {
        Assert.Equal("a b c", AgentToolText.Short(" a\n b \t c ", 10));
        Assert.Equal("abcd…", AgentToolText.Short("abcdefghij", 5));
    }

    [Fact]
    public void ACutNeverSplitsAnEmoji()
    {
        Assert.Equal("ab", AgentToolText.Start("ab😀cd", 3));
        Assert.Equal("ab😀", AgentToolText.Start("ab😀cd", 4));
        Assert.Equal("ab…", AgentToolText.Short("ab😀cd", 4));
    }

    [Fact]
    public void OneOfAThingIsNotCalledSeveral()
    {
        var done = AgentToolText.Task(Task(AgentTaskStatus.Succeeded, summary: "Ok.") with { Turns = 1, ToolCalls = 1 }, null, Start, null);
        var running = AgentToolText.Task(Task(AgentTaskStatus.Running) with { Turns = 1, ToolCalls = 0 }, null, Start, null);
        var agent = AgentSamples.Definition(settings: AgentSamples.Settings(tools: ["code_read"]));

        Assert.Contains(", 1 turn, 1 tool call, ", done, StringComparison.Ordinal);
        Assert.Contains("1 turn and 0 tool calls so far.", running, StringComparison.Ordinal);
        Assert.Contains(" · 1 tool · ", AgentToolText.List([new AgentListItem(agent, null, [])], 1, 1, 1, null, false), StringComparison.Ordinal);
    }
}
