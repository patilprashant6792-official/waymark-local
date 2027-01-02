using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Tests.Agents;

/// <summary>What an agent's page reads: its conversations, what it was asked, what it does on its own, a search over it, and a run followed call by call.</summary>
public sealed class AgentWorkTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AgentSettings Talker(string name) => AgentSamples.Settings(name: name) with { Kind = AgentKind.Conversation };

    private async Task<AgentHarness> StartAsync(params ModelTurn[] turns) => await AgentHarness.CreateAsync(ScriptedProvider.Of(turns), _ct);

    private async Task<AgentTask> AddAsync(AgentHarness h, long agentId, string prompt, string source = AgentTaskSources.Manual, DateTimeOffset? at = null, long? jobId = null, string? requestedBy = null) =>
        (await h.Tasks.EnqueueAsync(new NewAgentTask(agentId, prompt, "Shop", source, JobId: jobId, RequestedBy: requestedBy), at ?? T0, _ct)).Task;

    private async Task<AgentTask> WorkAsync(AgentHarness h)
    {
        var task = (await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!;
        await h.Executor.RunAsync(task, _ct);
        return (await h.Tasks.GetAsync(task.Id, _ct))!;
    }

    [Fact]
    public async Task ARunKeepsWhatEachCallAskedForAndItsAuditRowAndSaysSoAtOnce()
    {
        await using var h = await StartAsync(AgentSamples.CallTurn(("a", "code_read", "{\"relativeFilePath\":\"src/Loans.cs\"}")), AgentSamples.TextTurn("Done."));
        h.Factory.Host = new FakeToolHost([AgentSamples.Spec("code_read")], (_, _) => new AgentToolOutput("text", false, 77));
        var agent = await h.AgentAsync(_ct);
        var task = await h.ClaimedTaskAsync(agent, _ct);
        var heard = new List<AgentStepAdded>();
        using var subscription = h.Events.Subscribe<AgentStepAdded>(step =>
        {
            lock (heard)
            {
                heard.Add(step);
            }

            return ValueTask.CompletedTask;
        });

        await h.Executor.RunAsync(task, _ct);

        var steps = await h.Tasks.ListStepsAsync(task.Id, 100, _ct);
        var call = steps.Single(step => step.Step.Kind == AgentStepKind.ToolCall).Step;
        var result = steps.Single(step => step.Step.Kind == AgentStepKind.ToolResult).Step;
        Assert.Contains("Loans.cs", call.Intent, StringComparison.Ordinal);
        Assert.Null(call.CallId);
        Assert.Equal(77, result.CallId);
        Assert.Equal(steps.Count, heard.Count);
        Assert.All(heard, step => Assert.Equal(new AgentStepAdded(task.Id, agent.Id), step));

        // The lines about how the run was set up are not part of the reply, and the answer is there once.
        var done = (await h.Tasks.GetAsync(task.Id, _ct))!;
        var parts = AgentChatView.Parts(done, AgentsView.Transcript(steps));
        Assert.Equal([ChatPartKind.Calls, ChatPartKind.Said], parts.Select(part => part.Kind));
        Assert.Equal("Done.", parts[1].Text);
    }

    [Fact]
    public async Task ALongIntentIsCutAndAMissingOneStaysEmpty()
    {
        await using var h = await StartAsync();
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolCall, "{}", "code_read", Intent: new string('x', 900)), T0, _ct);
        await h.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.Text, "Hi."), T0, _ct);

        var steps = await h.Tasks.ListStepsAsync(task.Id, 10, _ct);
        Assert.InRange(steps[0].Step.Intent!.Length, 1, 300);
        Assert.Equal((null, (long?)null), (steps[1].Step.Intent, steps[1].Step.CallId));
    }

    [Fact]
    public async Task TranscriptsFromBeforeTheMigrationStillRead()
    {
        await using var h = await StartAsync();
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);
        await h.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolCall, "{}", "code_read"), T0, _ct);
        await h.Db.UndoStepCallsMigrationAsync(_ct);

        await h.Db.CreateMigrator().MigrateAsync(_ct);

        var step = Assert.Single(await h.Tasks.ListStepsAsync(task.Id, 10, _ct)).Step;
        Assert.Equal(("code_read", null, (long?)null), (step.Tool, step.Intent, step.CallId));
    }

    [Fact]
    public async Task ConversationsAreListedByLastUseWithWhoTookPart()
    {
        await using var h = await StartAsync(AgentSamples.TextTurn("a"), AgentSamples.TextTurn("b"), AgentSamples.TextTurn("c"));
        var agent = await h.AgentAsync(_ct, Talker("mapper"));
        var other = await h.AgentAsync(_ct, Talker("other"));
        var admin = h.Admin();
        await h.Delegation().RunAsync(new AgentToolCaller("claude-code", null), "mapper", "Where must I change?", "Shop", null, 0, _ct);
        await WorkAsync(h);
        await admin.RunNowAsync(agent.Id, "Something else.", "Shop", _ct);
        await WorkAsync(h);
        await admin.AskAsync(1, "And the installer?", _ct);
        await admin.RunNowAsync(other.Id, "Not mine.", "Shop", _ct);

        var talks = await admin.ListConversationsAsync(agent.Id, 10, _ct);

        Assert.Equal([1L, 2L], talks.Select(talk => talk.ThreadId));
        Assert.Equal(("Where must I change?", 2, AgentTaskStatus.Queued, true), (talks[0].FirstPrompt, talks[0].Turns, talks[0].LastStatus, talks[0].Kept));
        Assert.Equal([new AgentAsker(AgentTaskSources.Api, "claude-code"), new AgentAsker(AgentTaskSources.Manual, null)], talks[0].Askers);
        Assert.Equal((1, AgentTaskStatus.Succeeded), (talks[1].Turns, talks[1].LastStatus));
        Assert.Equal(1, Assert.Single(await admin.ListConversationsAsync(agent.Id, 1, _ct)).ThreadId);
    }

    [Fact]
    public async Task AConversationNoLongerKeptIsListedToRead()
    {
        await using var h = await StartAsync(AgentSamples.TextTurn("a"));
        var agent = await h.AgentAsync(_ct, Talker("mapper"));
        await h.Admin().RunNowAsync(agent.Id, "Q", "Shop", _ct);
        await WorkAsync(h);

        await h.Tasks.PruneThreadsAsync(DateTimeOffset.UtcNow.AddDays(1), _ct);

        Assert.False(Assert.Single(await h.Admin().ListConversationsAsync(agent.Id, 10, _ct)).Kept);
        var view = await h.Admin().ConversationAsync(1, _ct);
        Assert.Null(view.Thread);
        Assert.Single(view.Turns);
    }

    [Fact]
    public async Task AnUnknownConversationHasNoTurns()
    {
        await using var h = await StartAsync();

        Assert.Empty((await h.Admin().ConversationAsync(404, _ct)).Turns);
        Assert.Empty(await h.Admin().ListConversationsAsync(404, 10, _ct));
        Assert.Empty(await h.Admin().ListRoutinesAsync(404, _ct));
    }

    [Fact]
    public async Task WhatAnAgentDoesOnItsOwnIsOneRowPerJobWithTodaysCounts()
    {
        await using var h = await StartAsync();
        var agent = await h.AgentAsync(_ct);
        await AddAsync(h, agent.Id, "nightly", AgentTaskSources.Schedule, T0.AddDays(-1), jobId: 5);
        var failed = await AddAsync(h, agent.Id, "nightly", AgentTaskSources.Schedule, T0.AddHours(1), jobId: 5);
        await h.Db.ExecuteAsync($"UPDATE agent_tasks SET status = 'failed' WHERE id = {failed.Id}", _ct);
        var last = await AddAsync(h, agent.Id, "nightly", AgentTaskSources.Schedule, T0.AddHours(2), jobId: 5);
        await AddAsync(h, agent.Id, "drift", AgentTaskSources.Event, T0.AddHours(3));
        await AddAsync(h, agent.Id, "asked");

        var routines = await h.Tasks.ListRoutinesAsync(agent.Id, T0, _ct);

        Assert.Equal([(AgentTaskSources.Event, (long?)null, 1, 0), (AgentTaskSources.Schedule, 5, 2, 1)], routines.Select(row => (row.Source, row.JobId, row.Today, row.FailedToday)));
        Assert.Equal((last.Id, AgentTaskStatus.Queued, T0.AddHours(2)), (routines[1].LastTaskId, routines[1].LastStatus, routines[1].LastAtUtc));
    }

    [Fact]
    public async Task AskedOnlyLeavesOutJobsEventsAndConversations()
    {
        await using var h = await StartAsync();
        var agent = await h.AgentAsync(_ct, Talker("mapper"));
        await h.Admin().RunNowAsync(agent.Id, "a turn", "Shop", _ct);
        await AddAsync(h, agent.Id, "mine");
        await AddAsync(h, agent.Id, "a client's", AgentTaskSources.Api, requestedBy: "c");
        await AddAsync(h, agent.Id, "another agent's", AgentTaskSources.Agent, requestedBy: "agent:p");
        await AddAsync(h, agent.Id, "a job's", AgentTaskSources.Schedule);
        await AddAsync(h, agent.Id, "an event's", AgentTaskSources.Event);

        var asked = await h.Tasks.ListAsync(new AgentTaskQuery(AgentId: agent.Id, AskedOnly: true), _ct);

        Assert.Equal(["another agent's", "a client's", "mine"], asked.Select(task => task.Prompt));
    }

    [Theory]
    [InlineData("LOAN", "Trace the loan flow")]
    [InlineData("six places", "Where must I change?")]
    [InlineData("token limit", "Too much")]
    [InlineData("100%", "Is it 100% covered?")]
    [InlineData("a_b", "What does a_b do?")]
    [InlineData("c\\d", "Open c\\d")]
    [InlineData("nothing like it", null)]
    public async Task TheSearchFindsTextInTheQuestionTheAnswerAndTheErrorAsItIsWritten(string text, string? expected)
    {
        await using var h = await StartAsync();
        var agent = await h.AgentAsync(_ct);
        foreach (var prompt in new[] { "Trace the loan flow", "Where must I change?", "Too much", "Is it 100% covered?", "Is it 1000 covered?", "What does a_b do?", "What does axb do?", "Open c\\d", "Open c/d" })
        {
            await AddAsync(h, agent.Id, prompt);
        }

        await h.Db.ExecuteAsync("UPDATE agent_tasks SET summary = 'Six places.' WHERE prompt = 'Where must I change?'", _ct);
        await h.Db.ExecuteAsync("UPDATE agent_tasks SET error = 'A reply hit the token limit.' WHERE prompt = 'Too much'", _ct);

        var found = await h.Tasks.ListAsync(new AgentTaskQuery(Text: $" {text} "), _ct);

        Assert.Equal(expected is null ? [] : [expected], found.Select(task => task.Prompt));
        Assert.Empty(await h.Tasks.ListAsync(new AgentTaskQuery(AgentId: agent.Id + 1, Text: text), _ct));
    }

    [Fact]
    public async Task AnEmptySearchFindsEverything()
    {
        await using var h = await StartAsync();
        await AddAsync(h, (await h.AgentAsync(_ct)).Id, "a");

        Assert.Single(await h.Tasks.ListAsync(new AgentTaskQuery(Text: "  "), _ct));
    }

    [Fact]
    public async Task WhatAnAgentIsDoingIsItsNewestCall()
    {
        await using var h = await StartAsync();
        var agent = await h.AgentAsync(_ct);
        Assert.Empty(await h.Admin().ListNowAsync(_ct));
        var task = await h.ClaimedTaskAsync(agent, _ct);
        Assert.Equal(new AgentNow(agent.Id, task.Id, "Refresh the flows.", null, null, "Shop"), Assert.Single(await h.Admin().ListNowAsync(_ct)));

        await h.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolCall, "{}", "code_grep", Intent: "Find “a”"), T0, _ct);
        await h.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolCall, "{}", "code_read", Intent: "Read A.cs"), T0, _ct);
        await h.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolResult, "ok", "code_read"), T0, _ct);

        Assert.Equal(new AgentNow(agent.Id, task.Id, "Refresh the flows.", "code_read", "Read A.cs", "Shop"), Assert.Single(await h.Admin().ListNowAsync(_ct)));
    }

    [Fact]
    public async Task OnlyTasksThatFailedTodayCount()
    {
        await using var h = await StartAsync();
        var agent = await h.AgentAsync(_ct);
        var today = await AddAsync(h, agent.Id, "today", at: DateTimeOffset.UtcNow);
        var before = await AddAsync(h, agent.Id, "before", at: DateTimeOffset.UtcNow);
        await AddAsync(h, agent.Id, "fine", at: DateTimeOffset.UtcNow);
        await h.Db.ExecuteAsync($"UPDATE agent_tasks SET status = 'failed', finished_utc = created_utc WHERE id = {today.Id}", _ct);
        await h.Db.ExecuteAsync($"UPDATE agent_tasks SET status = 'failed', finished_utc = '2026-01-01T00:00:00.000Z' WHERE id = {before.Id}", _ct);

        Assert.Equal(["today"], (await h.Admin().ListFailedTodayAsync(_ct)).Select(task => task.Prompt));
    }
}
