using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Ui;

/// <summary>How the redesigned Agents pages say things: wakes, the pulse, the activity tree, the transcript, the chain, the sentence.</summary>
public sealed class AgentsViewLinesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    private static AgentDefinition Agent(long id, string name, bool enabled = true, IReadOnlyList<long>? delegates = null, long budget = 0, IReadOnlyList<string>? workspaces = null, BuiltInAgentInfo? builtIn = null) =>
        new(id, AgentSamples.Settings(name: name, enabled: enabled, delegates: delegates, workspaces: workspaces, limits: AgentRules.DefaultLimits with { DailyTokenBudget = budget }), Now, Now, "test", builtIn);

    private static AgentOverviewRow Row(AgentDefinition agent, int queued = 0, int running = 0, long tokens = 0) =>
        new(agent, new AgentTaskSummary(agent.Id, queued, running, null, null, tokens), null);

    private static AgentJob Job(long id, long agentId, string name, bool enabled = true, DateTimeOffset? next = null) =>
        new(id, agentId, AgentSamples.Job(name: name, enabled: enabled), null, next, Now, Now, "test");

    private static AgentTask Task(long id, long? parent = null, AgentTaskStatus status = AgentTaskStatus.Queued) =>
        AgentSamples.Task(id: id, parentTaskId: parent, status: status);

    private static StoredAgentStep Step(int seq, AgentStepKind kind, string text, string? tool = null, bool isError = false) =>
        new(seq, 1, seq, new AgentStep(kind, text, tool, isError), Now.AddSeconds(seq));

    [Fact]
    public void WakesAreJobsThenEventsThenCallersThenOnDemand()
    {
        var curator = Agent(1, "memory-curator");
        var planner = Agent(2, "planner", delegates: [1]);
        var jobs = new[] { Job(1, 1, "nightly"), Job(2, 1, "paused", enabled: false), Job(3, 2, "other") };
        var triggers = new[] { new BuiltInTrigger(BuiltInTriggerKinds.MemoryRepairs, "Fix it.", 60) };

        var wakes = AgentsView.Wakes(curator, jobs, triggers, [curator, planner]);

        Assert.Equal([AgentWakeKind.Job, AgentWakeKind.Event, AgentWakeKind.Caller, AgentWakeKind.OnDemand], wakes.Select(wake => wake.Kind));
        Assert.Equal(["02:00 daily", "Memory drift", "planner", "On demand"], wakes.Select(wake => wake.Label));
        Assert.Equal(2, wakes[2].AgentId);
    }

    [Fact]
    public void AnAgentNobodyCallsWakesOnDemandOnly()
    {
        var agent = Agent(1, "alone");

        var wake = Assert.Single(AgentsView.Wakes(agent, [], [], [agent]));

        Assert.Equal(AgentWakeKind.OnDemand, wake.Kind);
    }

    [Fact]
    public void ThePulseSumsTheRowsAndFindsTheNextJobOfAnAgentThatIsOn()
    {
        var on = Agent(1, "on-agent", budget: 300_000);
        var off = Agent(2, "off-agent", enabled: false, budget: 1_000_000);
        var builtIn = Agent(3, "wm-steward", budget: 100_000, builtIn: new BuiltInAgentInfo("wm-steward", 1, false));
        var rows = new[] { Row(on, queued: 2, running: 1, tokens: 1_000), Row(off, queued: 1, tokens: 50), Row(builtIn, tokens: 10) };
        var jobs = new[]
        {
            Job(1, 2, "soonest-but-agent-off", next: Now.AddMinutes(1)),
            Job(2, 1, "disabled", enabled: false, next: Now.AddMinutes(2)),
            Job(3, 1, "next", next: Now.AddMinutes(5)),
            Job(4, 3, "later", next: Now.AddHours(1)),
        };

        var pulse = AgentsView.Pulse(rows, jobs, waitingForYou: 3);

        Assert.Equal((2, 3, 1, 1, 3, 1_060L, 400_000L, 3), (pulse.On, pulse.Total, pulse.BuiltIn, pulse.Running, pulse.Queued, pulse.TokensToday, pulse.BudgetToday, pulse.WaitingForYou));
        Assert.Equal(("next", "on-agent"), (pulse.NextJob!.Value.Job.Settings.Name, pulse.NextJob.Value.AgentName));
    }

    [Fact]
    public void TheBudgetShareComparesOnlyTheAgentsThatHaveTheBudget()
    {
        // An agent that is off, or on without a budget, spends tokens that must not count against the others' budgets.
        var budgeted = Agent(1, "budgeted", budget: 300_000);
        var unbudgeted = Agent(2, "unbudgeted", budget: 0);
        var off = Agent(3, "off-agent", enabled: false, budget: 1_000_000);

        var pulse = AgentsView.Pulse([Row(budgeted, tokens: 30_000), Row(unbudgeted, tokens: 500_000), Row(off, tokens: 150_000)], [], 0);

        Assert.Equal((680_000L, 300_000L, 30_000L), (pulse.TokensToday, pulse.BudgetToday, pulse.BudgetUsedToday));
        Assert.Equal(10, AgentsView.Percent(pulse.BudgetUsedToday, pulse.BudgetToday));
    }

    [Fact]
    public void AQueuedTaskShowsItsPriority() =>
        Assert.Equal("priority 90", AgentsView.TaskLineMeta(AgentSamples.Task(status: AgentTaskStatus.Queued) with { Priority = 90 }, Now));

    [Fact]
    public void ARunningTaskShowsTimeCallsAndTokens()
    {
        var task = AgentSamples.Task(status: AgentTaskStatus.Running) with { StartedUtc = Now.AddSeconds(-12), ToolCalls = 1, Usage = new AgentUsage(1_000, 500, 0, 0) };

        Assert.Equal("12 s · 1 call · 1.5k", AgentsView.TaskLineMeta(task, Now));
    }

    [Fact]
    public void AnEndedTaskShowsAgeTimeAndTokens()
    {
        var task = AgentSamples.Task(status: AgentTaskStatus.Succeeded) with { StartedUtc = Now.AddMinutes(-3), FinishedUtc = Now.AddMinutes(-2), Usage = new AgentUsage(2_000, 0, 0, 0) };

        Assert.Equal($"{DisplayFormat.Ago(Now.AddMinutes(-2), Now)} · 1 min 0 s · 2k", AgentsView.TaskLineMeta(task, Now));
    }

    [Fact]
    public void ATaskCancelledBeforeItStartedShowsOnlyItsAge()
    {
        var task = AgentSamples.Task(status: AgentTaskStatus.Cancelled) with { StartedUtc = null, FinishedUtc = Now.AddDays(-2) };

        Assert.Equal(DisplayFormat.Ago(Now.AddDays(-2), Now), AgentsView.TaskLineMeta(task, Now));
    }

    [Fact]
    public void TheWorkspaceLineCountsAgentsWithoutTokens()
    {
        var rows = new[] { Row(Agent(1, "a"), running: 1, tokens: 9_000), Row(Agent(2, "b", enabled: false)), Row(Agent(3, "c")) };

        Assert.Equal("3 agents may work here · 2 on · 1 working", AgentsView.WorkspaceAgentsText(rows));
        Assert.Equal("1 agent may work here · 0 on", AgentsView.WorkspaceAgentsText([Row(Agent(2, "b", enabled: false))]));
    }

    [Fact]
    public void ThePulseOfNoAgentsIsEmpty()
    {
        var pulse = AgentsView.Pulse([], [], 0);

        Assert.Equal((0, 0, 0L), (pulse.Total, pulse.On, pulse.BudgetToday));
        Assert.Null(pulse.NextJob);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(50, 0, 0)]
    [InlineData(50, 200, 25)]
    [InlineData(500, 200, 100)]
    public void APercentIsClampedAndZeroWithoutABudget(long used, long budget, int expected) =>
        Assert.Equal(expected, AgentsView.Percent(used, budget));

    [Fact]
    public void ACallWaitingForTheOwnerComesBeforeEveryOtherState()
    {
        var row = Row(Agent(1, "busy"), running: 1);

        Assert.Equal((StatusState.Attention, "Waiting for you"), AgentsView.StateOf(row, 1));
        Assert.Equal(AgentsView.StateOf(row), AgentsView.StateOf(row, 0));
    }

    [Fact]
    public void HandedOnWorkSitsUnderTheTaskThatHandedItOn()
    {
        // Newest first, as the page lists them: 5 and 4 were handed on by 3, 6 by 5; 2 has a parent that is not on the page.
        var tasks = new[] { Task(6, parent: 5), Task(5, parent: 3), Task(4, parent: 3), Task(3), Task(2, parent: 1) };

        var rows = AgentsView.ActivityRows(tasks);

        Assert.Equal([(3L, 0), (4L, 1), (5L, 1), (6L, 2), (2L, 0)], rows.Select(row => (row.Task.Id, row.Level)));
    }

    [Fact]
    public void ALoopOfParentsIsShownFlatRatherThanLost()
    {
        var tasks = new[] { Task(2, parent: 1), Task(1, parent: 2), Task(3, parent: 3) };

        var rows = AgentsView.ActivityRows(tasks);

        Assert.Equal(new[] { 1L, 2L, 3L }, rows.Select(row => row.Task.Id).Order());
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public void TheTranscriptJoinsEachCallWithItsResult()
    {
        var steps = new[]
        {
            Step(1, AgentStepKind.Note, "Started."),
            Step(2, AgentStepKind.ToolCall, "{\"a\":1}", "code_read"),
            Step(3, AgentStepKind.ToolCall, "{\"b\":2}", "code_read"),
            Step(4, AgentStepKind.ToolResult, "first", "code_read"),
            Step(5, AgentStepKind.ToolResult, "second", "code_read", isError: true),
            Step(6, AgentStepKind.Text, "Done."),
            Step(7, AgentStepKind.ToolResult, "orphan", "memory_save"),
            Step(8, AgentStepKind.Error, "Boom."),
            Step(9, AgentStepKind.ToolCall, "{}", "code_grep"),
        };

        var rows = AgentsView.Transcript(steps);

        Assert.Equal([TranscriptKind.Note, TranscriptKind.Call, TranscriptKind.Call, TranscriptKind.Said, TranscriptKind.Call, TranscriptKind.Error, TranscriptKind.Call], rows.Select(row => row.Kind));
        Assert.Equal(("first", false), (rows[1].Result, rows[1].IsError));
        Assert.Equal(("second", true), (rows[2].Result, rows[2].IsError));
        Assert.Equal((string.Empty, "orphan"), (rows[4].Text, rows[4].Result));
        Assert.Null(rows[6].Result);
    }

    [Fact]
    public void TheTranscriptFilterKeepsOneKind()
    {
        var rows = AgentsView.Transcript(
        [
            Step(1, AgentStepKind.Text, "said"),
            Step(2, AgentStepKind.ToolCall, "{}", "code_read"),
            Step(3, AgentStepKind.ToolResult, "bad", "code_read", isError: true),
            Step(4, AgentStepKind.Error, "error"),
        ]);

        Assert.Equal(3, AgentsView.Filter(rows, TranscriptFilter.All).Count);
        Assert.Equal("said", Assert.Single(AgentsView.Filter(rows, TranscriptFilter.Said)).Text);
        Assert.Equal("code_read", Assert.Single(AgentsView.Filter(rows, TranscriptFilter.Calls)).Tool);
        Assert.Equal(2, AgentsView.Filter(rows, TranscriptFilter.Errors).Count);
    }

    [Fact]
    public void WhatATaskChangedCountsOnlyCallsThatWorked()
    {
        var rows = AgentsView.Transcript(
        [
            Step(1, AgentStepKind.ToolCall, "{}", "file_write"),
            Step(2, AgentStepKind.ToolResult, "ok", "file_write"),
            Step(3, AgentStepKind.ToolCall, "{}", "file_edit_lines"),
            Step(4, AgentStepKind.ToolResult, "denied", "file_edit_lines", isError: true),
            Step(5, AgentStepKind.ToolCall, "{\"action\":\"save_feature_map\"}", "memory_save"),
            Step(6, AgentStepKind.ToolResult, "ok", "memory_save"),
            Step(7, AgentStepKind.ToolCall, "{\"action\":\"add_note\"}", "memory_save"),
            Step(8, AgentStepKind.ToolResult, "ok", "memory_save"),
            Step(9, AgentStepKind.ToolCall, "{\"action\":\"edit_note\"}", "memory_save"),
            Step(10, AgentStepKind.ToolResult, "ok", "memory_save"),
            Step(11, AgentStepKind.ToolCall, "{}", "code_read"),
            Step(12, AgentStepKind.ToolResult, "ok", "code_read"),
        ]);

        Assert.Equal("1 file change, 1 flow saved, 2 notes saved", AgentsView.TaskChanges(rows));
    }

    [Fact]
    public void ACutMemorySaveCallStillCounts()
    {
        var rows = AgentsView.Transcript(
        [
            Step(1, AgentStepKind.ToolCall, "{\"action\":\"save_feature_map\",\"steps\":\"cut…", "memory_save"),
            Step(2, AgentStepKind.ToolResult, "ok", "memory_save"),
        ]);

        Assert.Equal("1 flow saved", AgentsView.TaskChanges(rows));
    }

    [Fact]
    public void ATaskThatOnlyReadChangedNothing() =>
        Assert.Null(AgentsView.TaskChanges(AgentsView.Transcript([Step(1, AgentStepKind.ToolCall, "{}", "code_read"), Step(2, AgentStepKind.ToolResult, "ok", "code_read")])));

    [Theory]
    [InlineData(true, 0, "Task #7 is cancelled.")]
    [InlineData(true, 1, "Task #7 is cancelled, with 1 task it handed on.")]
    [InlineData(true, 3, "Task #7 is cancelled, with 3 tasks it handed on.")]
    [InlineData(false, 0, "Task #7 had already ended.")]
    [InlineData(false, 2, "Task #7 had already ended; 2 task(s) it handed on were cancelled.")]
    public void TheCancelTextSaysWhatWent(bool cancelled, int handedOn, string expected) =>
        Assert.Equal(expected, AgentsView.CancelText(7, new AgentCancelOutcome(cancelled, handedOn)));

    [Theory]
    [InlineData(AgentEndFix.RaiseLimits, "Raise the limits")]
    [InlineData(AgentEndFix.AddKey, "Check the key")]
    [InlineData(AgentEndFix.ChangeTools, "Give it tools")]
    [InlineData(AgentEndFix.Resume, "Run again after resuming")]
    [InlineData(AgentEndFix.RunAgain, "Run again")]
    public void EachFixHasItsButton(AgentEndFix fix, string label) =>
        Assert.Equal(label, AgentsView.FixLabel(fix));

    [Fact]
    public void TheChainFollowsMayCallAsDeepAsAllowedWithoutRepeatingAnAgentOnThePath()
    {
        var a = Agent(1, "a", delegates: [2, 3]);
        var b = Agent(2, "b", delegates: [1, 4]);
        var c = Agent(3, "c");
        var d = Agent(4, "d", delegates: [5]);
        var e = Agent(5, "e", delegates: [6]);
        var f = Agent(6, "f");

        var chain = AgentsView.Chain(a, [a, b, c, d, e, f]);

        // a → b → d → e is three levels; f would be the fourth, past AgentDelegation.MaxDepth; b's way back to a is left out.
        Assert.Equal([(2L, 1, (long?)1), (4L, 2, 2), (5L, 3, 4), (3L, 1, 1)], chain.Select(link => (link.Agent.Id, link.Level, link.From)));
    }

    [Fact]
    public void CallersAreTheAgentsWhoseMayCallNamesIt()
    {
        var target = Agent(1, "target");
        var zed = Agent(2, "zed", delegates: [1]);
        var amy = Agent(3, "amy", delegates: [1]);
        var other = Agent(4, "other", delegates: [2]);

        Assert.Equal(["amy", "zed"], AgentsView.Callers(target, [target, zed, amy, other]).Select(agent => agent.Name));
    }

    [Fact]
    public void TheAgentsOfAWorkspaceAreThoseForEveryWorkspaceAndThoseThatNameIt()
    {
        var everywhere = Row(Agent(1, "everywhere"));
        var shop = Row(Agent(2, "shop-only", workspaces: ["Shop"]));
        var api = Row(Agent(3, "api-only", workspaces: ["Api"]));
        var steward = Row(Agent(4, "wm-steward", builtIn: new BuiltInAgentInfo("wm-steward", 1, false)));

        var inShop = AgentsView.AgentsIn("shop", [steward, api, shop, everywhere]);

        Assert.Equal(["everywhere", "shop-only", "wm-steward"], inShop.Select(row => row.Agent.Name));
    }

    [Theory]
    [InlineData(0, 0, "Idle")]
    [InlineData(1, 0, "1 call in progress")]
    [InlineData(0, 1, "1 agent working")]
    [InlineData(2, 3, "2 calls in progress · 3 agents working")]
    public void TheHeaderChipCountsCallsAndAgents(int calls, int agents, string expected) =>
        Assert.Equal(expected, AgentsView.ActiveText(calls, agents));

    [Fact]
    public void ThePaletteOffersGiveWorkOnlyForAgentsThatAreOn()
    {
        var on = Agent(1, "on-agent");
        var off = Agent(2, "off-agent", enabled: false);

        var entries = AgentsView.PaletteEntries([on, off], [Job(9, 1, "nightly"), Job(10, 77, "orphan")]);

        Assert.Contains(entries, entry => entry.Href == "agents?give=1");
        Assert.DoesNotContain(entries, entry => entry.Href == "agents?give=2");
        Assert.Contains(entries, entry => entry.Href == "agents/2" && entry.Hint == "Agent · off");
        Assert.Contains(entries, entry => entry.Title == "Open job nightly" && entry.Href == "agents/1/automation");
        Assert.DoesNotContain(entries, entry => entry.Title == "Open job orphan");
        Assert.Equal(AgentTemplates.All.Count, entries.Count(entry => entry.Href.StartsWith("agents/new?from=", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(AgentNameStatus.Free, "Free. Its calls show as agent:release-scribe in the audit trail.")]
    [InlineData(AgentNameStatus.Taken, "Another agent has this name.")]
    [InlineData(AgentNameStatus.Reserved, "Names starting with 'wm-' are kept for Waymark's built-in agents.")]
    public void TheNameLineSaysWhatTheCheckFound(AgentNameStatus status, string expected) =>
        Assert.Equal(expected, AgentsView.NameStatusText(status, " Release-Scribe "));

    [Fact]
    public void TheSentenceSaysWhatWillBeCreated()
    {
        var form = AgentForm.From(AgentSamples.Settings(name: "Release-Scribe", tools: ["code_read", "file_write"], workspaces: ["Shop"], mode: AgentApprovalMode.Ask, limits: AgentRules.DefaultLimits with { DailyTokenBudget = 300_000 }));

        var text = string.Concat(AgentsView.Sentence(form, "you or another agent asks", "reads code and edits files", ["planner"]).Select(part => part.Text));

        Assert.Equal("When you or another agent asks, release-scribe reads code and edits files in Shop, asks you before each file change, may hand work to planner, and stops at " + AgentsView.Tokens(300_000) + " tokens a day.", text);
    }

    [Fact]
    public void TheSentenceOfAnUnnamedReaderWithoutBudget()
    {
        var form = AgentForm.From(AgentSamples.Settings(name: "x", tools: ["code_read"], limits: AgentRules.DefaultLimits with { DailyTokenBudget = 0 }));
        form.Name = string.Empty;

        var parts = AgentsView.Sentence(form, "it is Weekdays 09:00, or someone asks", "reads code", []);

        Assert.Equal("When it is Weekdays 09:00, or someone asks, the new agent reads code in any workspace, never changes files, and has no daily token budget.", string.Concat(parts.Select(part => part.Text)));
        Assert.Contains(parts, part => part.Strong && part.Text == "the new agent");
    }

    [Theory]
    [InlineData(new string[0], "has no tools yet")]
    [InlineData(new[] { "code_read" }, "reads code")]
    [InlineData(new[] { "code_read", "pkg_find" }, "reads code and packages")]
    [InlineData(new[] { "code_read", "memory_save" }, "reads code and keeps memory")]
    [InlineData(new[] { "code_read", "file_write", "cmd_shell", "agents" }, "reads code, edits files, runs commands and hands work on")]
    [InlineData(new[] { "waymark_guide" }, "uses 1 tools")]
    public void WhatToolsLetAnAgentDo(string[] tools, string expected) =>
        Assert.Equal(expected, AgentsView.DoesText(tools));

    [Theory]
    [InlineData(30, "30 min")]
    [InlineData(60, "1 h")]
    [InlineData(90, "90 min")]
    [InlineData(1440, "1 d")]
    [InlineData(2880, "2 d")]
    public void ACooldownReadsInItsLargestWholeUnit(int minutes, string expected) =>
        Assert.Equal(expected, AgentsView.CooldownText(minutes));

    [Fact]
    public void ATriggerReadsInWords()
    {
        var trigger = new BuiltInTrigger(BuiltInTriggerKinds.IndexCompleted, "Map it.", 1440);

        Assert.Equal("Workspace indexed", AgentsView.TriggerLabel(trigger.On));
        Assert.Equal("A workspace finished indexing and has no flows yet; at most once every 1 d per workspace. Set by Waymark.", AgentsView.TriggerTitle(trigger));
        Assert.Equal("something.else", AgentsView.TriggerLabel("something.else"));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("RUNS", "runs")]
    [InlineData("automation", "automation")]
    [InlineData("nothing-here", "")]
    public void AnAgentsTabIsFoundByItsAddress(string? slug, string expected) =>
        Assert.Equal(expected, AgentSections.Find(slug).Slug);

    [Fact]
    public void AnAgentsTabLinksBelowTheAgent()
    {
        Assert.Equal("agents/5", AgentSections.Overview.Href(5));
        Assert.Equal("agents/5/tools", AgentSections.Tools.Href(5));
        Assert.Equal(5, AgentSections.All.Count);
    }

    [Fact]
    public void AnAgentsCallWaitsInTheBellAfterCommandsAndBeforePairings()
    {
        var call = new PendingAgentApproval(3, new AgentApprovalRequest(12, 1, "small-fixer", "file_write", "{\"path\":\"a.cs\"}", "Shop"), Now.AddSeconds(-5), Now.AddMinutes(5));
        var expired = call with { Id = 4, ExpiresUtc = Now.AddSeconds(-1) };

        var list = PendingDecisionList.Build([], [], TimeSpan.FromMinutes(10), Now, [call, expired]);

        var decision = Assert.Single(list);
        Assert.Equal(new DecisionRef(DecisionKind.Agent, 3), decision.Ref);
        Assert.Equal("file_write", decision.Title);
        Assert.Equal("small-fixer · Shop", decision.Where);
        Assert.Equal("Task #12 of agent small-fixer", decision.Purpose);
        Assert.Equal("Changes files", decision.Caution);
        Assert.False(decision.NeedsReview);
        Assert.Same(call, decision.AgentCall);
    }

    [Fact]
    public void AnAgentsCallWithoutAWorkspaceNamesOnlyTheAgent()
    {
        var call = new PendingAgentApproval(3, new AgentApprovalRequest(12, 1, "small-fixer", "file_write", "{}", null), Now, Now.AddMinutes(5));

        Assert.Equal("small-fixer", PendingDecisionList.FromAgentCall(call).Where);
    }

    [Theory]
    [InlineData(DecisionKind.Agent, true, "file_write approved: the agent goes on.")]
    [InlineData(DecisionKind.Agent, false, "file_write denied: the agent was told.")]
    [InlineData(DecisionKind.Command, true, "file_write approved: it runs now.")]
    [InlineData(DecisionKind.Pairing, false, "App connection denied.")]
    public void TheOutcomeOfADecisionReadsAsASentence(DecisionKind kind, bool approved, string expected) =>
        Assert.Equal(expected, DecisionActions.OutcomeMessage(kind, "file_write", approved));
}
