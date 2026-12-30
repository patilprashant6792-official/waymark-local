using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentTaskExecutorTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASuccessfulRunIsRecordedAndItsGrantRevoked()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("Updated the order flow.")), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Succeeded, ended.Status);
        Assert.Equal("Updated the order flow.", ended.Summary);
        Assert.Equal((2, 1, "fake-model"), (ended.Turns, ended.ToolCalls, ended.Model));
        Assert.Equal(new AgentUsage(20, 10, 2, 1), ended.Usage);
        Assert.Equal(0, h.Grants.Count);
        Assert.True(h.Factory.Host.Disposed);
        Assert.False(h.Runs.IsRunning(task.Id));
        Assert.Null(h.Health.BlockReason("fake"));

        var steps = (await h.Tasks.ListStepsAsync(task.Id, 100, _ct)).Select(step => step.Step).ToList();
        Assert.Equal(AgentStepKind.Note, steps[0].Kind);
        Assert.Contains("Started with Fake fake-model", steps[0].Text, StringComparison.Ordinal);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.ToolCall && step.Tool == "code_read");
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Text && step.Text == "Updated the order flow.");
    }

    [Fact]
    public async Task TheGrantHoldsTheAgentsKnownToolsAndTheTasksWorkspace()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("done")), _ct);
        var agent = await h.AgentAsync(_ct, AgentSamples.Settings(tools: ["code_read", "no_such_tool"], workspaces: ["Shop", "Api"]));
        var task = await h.ClaimedTaskAsync(agent, _ct, workspace: "Shop");

        await h.Executor.RunAsync(task, _ct);

        var grant = h.Factory.Grant!;
        Assert.Equal(["code_read"], grant.Tools);
        Assert.Equal(["Shop"], grant.Workspaces!);
        Assert.Equal(task.Id, grant.TaskId);
        Assert.Equal("agent:memory-curator", h.Factory.ClientName);
    }

    [Fact]
    public async Task TheGrantNeverHoldsWaymarkGuideEvenWhenTheSavedSettingsDo()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("done")), _ct);
        var agent = await h.AgentAsync(_ct, AgentSamples.Settings(tools: ["code_read", "waymark_guide"]));
        var task = await h.ClaimedTaskAsync(agent, _ct, workspace: "Shop");

        await h.Executor.RunAsync(task, _ct);

        Assert.Equal(["code_read"], h.Factory.Grant!.Tools);
    }

    [Fact]
    public async Task WithoutATaskWorkspaceTheAgentsListIsTheScope()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("done")), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct, AgentSamples.Settings(workspaces: ["Shop", "Api"])), _ct, workspace: null);

        await h.Executor.RunAsync(task, _ct);

        Assert.True(h.Factory.Grant!.Workspaces!.SetEquals(["Shop", "Api"]));
    }

    [Fact]
    public async Task AnAgentWithoutAWorkspaceLimitGetsEveryWorkspace()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("done")), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct, workspace: null);

        await h.Executor.RunAsync(task, _ct);

        Assert.Null(h.Factory.Grant!.Workspaces);
    }

    [Fact]
    public async Task ARejectedKeyFailsTheTaskAndBlocksTheProvider()
    {
        await using var h = await AgentHarness.CreateAsync(new ScriptedProvider(_ => throw new ModelProviderException(ModelFailure.Unauthorized, "Fake answered 401.")), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Failed, ended.Status);
        Assert.Equal("Fake answered 401.", ended.Error);
        Assert.NotNull(h.Health.BlockReason("fake"));
        Assert.Single(await h.Tasks.ListStepsAsync(task.Id, 100, _ct), step => step.Step.Kind == AgentStepKind.Error);
    }

    [Fact]
    public async Task NoKeyFailsTheTaskWithoutCallingTheProvider()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("never")), _ct, withKey: false);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Failed, ended.Status);
        Assert.Contains("No Fake key", ended.Error, StringComparison.Ordinal);
        Assert.Empty(h.Provider.Requests);
        Assert.Contains(await h.Tasks.ListStepsAsync(task.Id, 100, _ct), step => step.Step.Kind == AgentStepKind.Error);
    }

    [Fact]
    public async Task AnUnknownProviderFailsTheTask()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct, AgentSamples.Settings(provider: "gone")), _ct);

        await h.Executor.RunAsync(task, _ct);

        Assert.Contains("'gone' is not available", (await h.Tasks.GetAsync(task.Id, _ct))!.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOwnerCancelsARunningTask()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("never"));
        await using var h = await AgentHarness.CreateAsync(provider, _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);
        provider.Before = ct =>
        {
            h.Runs.Cancel(task.Id);
            return Task.CompletedTask;
        };

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Cancelled, ended.Status);
        Assert.Equal("Cancelled by the owner.", ended.Error);
        Assert.Equal(0, h.Grants.Count);
    }

    [Fact]
    public async Task ATaskStopsAtItsTimeLimit()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("never"));
        provider.Before = ct => Task.Delay(Timeout.Infinite, ct);
        await using var h = await AgentHarness.CreateAsync(provider, _ct);
        // Below the editor's minimum, which only the store lets through: the limit itself is what is tested.
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct, AgentSamples.Settings(limits: AgentRules.DefaultLimits with { TaskTimeoutSeconds = 1 })), _ct);

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Failed, ended.Status);
        Assert.Contains("time limit", ended.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShutdownPutsTheTaskBackInTheQueue()
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("never"));
        provider.Before = async ct =>
        {
            await shutdown.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
        };
        await using var h = await AgentHarness.CreateAsync(provider, _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, shutdown.Token);

        Assert.Equal(AgentTaskStatus.Queued, (await h.Tasks.GetAsync(task.Id, _ct))!.Status);
        Assert.Equal(0, h.Grants.Count);
    }

    [Fact]
    public async Task AnUnreachableEndpointFailsTheTask()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        h.Factory.FailWith = new HttpRequestException("refused");
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Failed, ended.Status);
        Assert.Contains("could not connect", ended.Error, StringComparison.Ordinal);
        Assert.Equal(0, h.Grants.Count);
    }

    [Fact]
    public async Task AnUnexpectedFailureIsRecordedWithAReference()
    {
        await using var h = await AgentHarness.CreateAsync(new ScriptedProvider(_ => throw new InvalidOperationException("bug")), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Failed, ended.Status);
        Assert.StartsWith("Unexpected failure, reference", ended.Error, StringComparison.Ordinal);
        Assert.Equal(0, h.Grants.Count);
    }

    [Fact]
    public async Task WhatTheAnswerLeavesForTheOwnerIsKeptAndToldToTheNextRun()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("Done.\n\n## For the owner\n- Pick a name."), AgentSamples.TextTurn("Done again.")), _ct);
        var agent = await h.AgentAsync(_ct);
        var left = 0;
        using var listening = h.Events.Subscribe<AgentPointsChanged>(_ => { left++; return ValueTask.CompletedTask; });
        var first = await h.ClaimedTaskAsync(agent, _ct);

        await h.Executor.RunAsync(first, _ct);
        await h.Executor.RunAsync(await h.ClaimedTaskAsync(agent, _ct), _ct);

        var point = Assert.Single(await h.Trail.OpenPointsAsync(agent.Id, null, 10, _ct));
        Assert.Equal(("Pick a name.", first.Id, "Shop", 1), (point.Text, point.TaskId, point.Workspace, left));
        Assert.DoesNotContain("Pick a name.", h.Provider.Requests[0].System, StringComparison.Ordinal);
        Assert.Contains("  - Pick a name.", h.Provider.Requests[1].System, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATemporaryAgentLeavesNoPointsBecauseTheyWouldGoWithIt()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("Done.\n\n## For the owner\n- Pick a name.")), _ct);
        var agent = await h.AgentAsync(_ct);
        await h.Db.ExecuteAsync($"UPDATE agents SET idle_minutes = 60, made_by = 'claude' WHERE id = {agent.Id}", _ct);
        var task = await h.ClaimedTaskAsync(agent, _ct);

        await h.Executor.RunAsync(task, _ct);

        Assert.Equal(0, await h.Trail.CountOpenPointsAsync(_ct));
        // Whoever asked still reads them in the answer.
        Assert.Contains("Pick a name.", (await h.Tasks.GetAsync(task.Id, _ct))!.Summary, StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("code_read", true)]
    [InlineData("file_write", false)]
    public async Task ACheckThatFoundNothingIsQuietUnlessItCouldHaveChangedFiles(string tool, bool quiet)
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.CallTurn(("c1", tool, "{}")), AgentSamples.TextTurn("Nothing new.")), _ct);
        var agent = await h.AgentAsync(_ct, AgentSamples.Settings(tools: ["code_read", "file_write"]));
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Check.", "Shop", AgentTaskSources.Schedule), DateTimeOffset.UtcNow, _ct);

        await h.Executor.RunAsync((await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!, _ct);

        Assert.Equal(quiet, Assert.Single(await h.Trail.ListAsync(0, null, 10, _ct)).Quiet);
    }

    [Fact]
    public async Task AFailedRunIsOnTheTrailAndLeavesNoPoints()
    {
        await using var h = await AgentHarness.CreateAsync(new ScriptedProvider(_ => throw new ModelProviderException(ModelFailure.Unauthorized, "401")), _ct);

        await h.Executor.RunAsync(await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct), _ct);

        Assert.False(Assert.Single(await h.Trail.ListAsync(0, null, 10, _ct)).Quiet);
        Assert.Equal(0, await h.Trail.CountOpenPointsAsync(_ct));
    }
}
