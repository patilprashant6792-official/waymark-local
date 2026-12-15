using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>Every way a run ends records why, so the task page can offer the matching fix.</summary>
public sealed class AgentEndReasonRunTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AgentRunner Runner(IAgentModelProvider provider) => new(provider, new AgentRunnerOptions());

    private static ModelTurn Stop(ModelStop stop) => new([new ModelText("part")], stop, new AgentUsage(1, 1, 0, 0), stop.ToString());

    [Theory]
    [InlineData(ModelStop.EndTurn, AgentEndReason.Done)]
    [InlineData(ModelStop.MaxTokens, AgentEndReason.OutputLimit)]
    [InlineData(ModelStop.Refusal, AgentEndReason.ModelRefused)]
    [InlineData(ModelStop.ContextExceeded, AgentEndReason.ContextFull)]
    [InlineData(ModelStop.Other, AgentEndReason.ModelError)]
    public async Task TheRunnerNamesHowTheModelStopped(ModelStop stop, AgentEndReason reason)
    {
        var result = await Runner(ScriptedProvider.Of(Stop(stop))).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(reason, result.EndReason);
    }

    [Fact]
    public async Task AToolUseTurnWithoutCallsIsAModelError()
    {
        var result = await Runner(ScriptedProvider.Of(Stop(ModelStop.ToolUse))).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentEndReason.ModelError, result.EndReason);
    }

    [Fact]
    public async Task UsingEveryTurnIsTheTurnLimit()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.CallTurn(("c2", "code_read", "{}")));

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(maxTurns: 2), FakeToolHost.With("code_read"), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentTaskStatus.Failed, result.Status);
        Assert.Equal(AgentEndReason.TurnLimit, result.EndReason);
    }

    [Fact]
    public async Task NoToolsAtAllIsNoTools()
    {
        var result = await Runner(ScriptedProvider.Of(AgentSamples.TextTurn("never"))).RunAsync(AgentSamples.Plan(), FakeToolHost.With(), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentEndReason.NoTools, result.EndReason);
    }

    [Fact]
    public async Task AProviderFailureIsProviderFailed()
    {
        var provider = new ScriptedProvider(_ => throw new ModelProviderException(ModelFailure.Unauthorized, "Fake answered 401."));

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentEndReason.ProviderFailed, result.EndReason);
    }

    [Fact]
    public async Task TheExecutorStoresDoneForASuccessfulRun()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("done")), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, _ct);

        Assert.Equal(AgentEndReason.Done, (await h.Tasks.GetAsync(task.Id, _ct))!.EndReason);
    }

    [Fact]
    public async Task TheExecutorStoresNoKeyWhenNoKeyIsSaved()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("never")), _ct, withKey: false);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, _ct);

        Assert.Equal(AgentEndReason.NoKey, (await h.Tasks.GetAsync(task.Id, _ct))!.EndReason);
    }

    [Fact]
    public async Task TheExecutorStoresProviderMissingForAnUnknownProvider()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct, AgentSamples.Settings(provider: "gone")), _ct);

        await h.Executor.RunAsync(task, _ct);

        Assert.Equal(AgentEndReason.ProviderMissing, (await h.Tasks.GetAsync(task.Id, _ct))!.EndReason);
    }

    [Fact]
    public async Task TheExecutorStoresProviderFailedFromTheRunner()
    {
        await using var h = await AgentHarness.CreateAsync(new ScriptedProvider(_ => throw new ModelProviderException(ModelFailure.Unauthorized, "Fake answered 401.")), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, _ct);

        Assert.Equal(AgentEndReason.ProviderFailed, (await h.Tasks.GetAsync(task.Id, _ct))!.EndReason);
    }

    [Fact]
    public async Task TheExecutorStoresConnectFailedWhenWaymarkCannotBeReached()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("never")), _ct);
        h.Factory.FailWith = new HttpRequestException("refused");
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Executor.RunAsync(task, _ct);

        Assert.Equal(AgentEndReason.ConnectFailed, (await h.Tasks.GetAsync(task.Id, _ct))!.EndReason);
    }

    [Theory]
    [InlineData(AgentStopReason.Owner, AgentEndReason.CancelledByOwner, "Cancelled by the owner.")]
    [InlineData(AgentStopReason.ParentCancelled, AgentEndReason.CancelledWithParent, "Cancelled with the task that handed it on.")]
    public async Task ACancelledRunRecordsWhoCancelledIt(AgentStopReason stop, AgentEndReason reason, string error)
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("never"));
        await using var h = await AgentHarness.CreateAsync(provider, _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);
        provider.Before = _ =>
        {
            h.Runs.Cancel(task.Id, stop);
            return Task.CompletedTask;
        };

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal((AgentTaskStatus.Cancelled, reason, error), (ended.Status, ended.EndReason, ended.Error));
    }

    [Fact]
    public async Task TheExecutorStoresTimeLimit()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("never"));
        provider.Before = ct => Task.Delay(Timeout.Infinite, ct);
        await using var h = await AgentHarness.CreateAsync(provider, _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct, AgentSamples.Settings(limits: AgentRules.DefaultLimits with { TaskTimeoutSeconds = 1 })), _ct);

        await h.Executor.RunAsync(task, _ct);

        Assert.Equal(AgentEndReason.TimeLimit, (await h.Tasks.GetAsync(task.Id, _ct))!.EndReason);
    }
}
