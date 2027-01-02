using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentRunnerTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AgentRunner Runner(IAgentModelProvider provider, AgentRunnerOptions? options = null) => new(provider, options ?? new AgentRunnerOptions());

    [Fact]
    public async Task EndsWithTheModelsSummaryWhenItEndsItsTurn()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("All flows are current."));
        var observer = new RecordingObserver();

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), observer, _ct);

        Assert.Equal(AgentTaskStatus.Succeeded, result.Status);
        Assert.Equal("All flows are current.", result.Summary);
        Assert.Null(result.Error);
        Assert.Equal(1, result.Turns);
        Assert.Equal(0, result.ToolCalls);
        Assert.Equal(new AgentUsage(10, 5, 0, 0), result.Usage);
        Assert.Contains(observer.Steps, step => step.Kind == AgentStepKind.Text && step.Text == "All flows are current.");
    }

    [Fact]
    public async Task TheFirstRequestCarriesTheSystemPromptTaskAndTools()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("done"));

        await Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read", "memory_save"), new FakeApprovalGate(), new RecordingObserver(), _ct);

        var request = Assert.Single(provider.Requests);
        Assert.Equal("fake-model", request.Model);
        Assert.Equal("system", request.System);
        Assert.Equal(["code_read", "memory_save"], request.Tools.Select(tool => tool.Name));
        var first = Assert.Single(request.Messages);
        Assert.Equal(ModelRole.User, first.Role);
        Assert.Equal("Refresh the flows.", Assert.IsType<ModelText>(Assert.Single(first.Parts)).Text);
    }

    [Fact]
    public async Task RunsEachToolCallAndSendsTheResultsBack()
    {
        var provider = ScriptedProvider.Of(
            AgentSamples.CallTurn(("c1", "code_read", "{\"workspace\":\"Shop\"}"), ("c2", "memory_recall", "{}")),
            AgentSamples.TextTurn("Updated 2 flows."));
        var tools = new FakeToolHost([AgentSamples.Spec("code_read"), AgentSamples.Spec("memory_recall")], (name, _) => new AgentToolOutput(name + " ok", false));
        var observer = new RecordingObserver();

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), observer, _ct);

        Assert.Equal(AgentTaskStatus.Succeeded, result.Status);
        Assert.Equal(2, result.ToolCalls);
        Assert.Equal(2, result.Turns);
        Assert.Equal([("code_read", "{\"workspace\":\"Shop\"}"), ("memory_recall", "{}")], tools.Calls);

        var second = provider.Requests[1].Messages;
        Assert.Equal(3, second.Count);
        Assert.Equal(ModelRole.Assistant, second[1].Role);
        var results = second[2].Parts.Cast<ModelToolResult>().ToList();
        Assert.Equal(["c1", "c2"], results.Select(r => r.CallId));
        Assert.Equal(["code_read ok", "memory_recall ok"], results.Select(r => r.Text));
        Assert.All(results, r => Assert.False(r.IsError));

        Assert.Equal(2, observer.Steps.Count(step => step.Kind == AgentStepKind.ToolCall));
        Assert.Equal(2, observer.Steps.Count(step => step.Kind == AgentStepKind.ToolResult));
        Assert.Equal(new AgentUsage(20, 10, 2, 1), result.Usage);
    }

    [Fact]
    public async Task EachReplyIsPaidForByItsOwnRequests()
    {
        var requests = new[] { new AgentUsage(180, 35, 0, 0), new AgentUsage(20, 10, 0, 0) };
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("done", input: 200, output: 45) with { Requests = requests });
        var observer = new RecordingObserver();

        await Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), observer, _ct);

        Assert.Equal(2, observer.Spent.Count);
        Assert.Equal([new AgentUsage(10, 5, 2, 1)], observer.Spent[0].Requests);
        Assert.Equal(requests, observer.Spent[1].Requests);
    }

    [Fact]
    public async Task AToolErrorIsSentBackAsAnErrorResult()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("done"));
        var tools = new FakeToolHost([AgentSamples.Spec("code_read")], (_, _) => new AgentToolOutput("The file is blocked.", true));
        var observer = new RecordingObserver();

        await Runner(provider).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), observer, _ct);

        var result = Assert.IsType<ModelToolResult>(provider.Requests[1].Messages[2].Parts[0]);
        Assert.True(result.IsError);
        Assert.Equal("The file is blocked.", result.Text);
        Assert.Contains(observer.Steps, step => step.Kind == AgentStepKind.ToolResult && step.IsError);
    }

    [Fact]
    public async Task AnUnknownToolIsAnsweredWithoutCallingTheHost()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "cmd_shell", "{}")), AgentSamples.TextTurn("done"));
        var tools = FakeToolHost.With("code_read");

        await Runner(provider).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Empty(tools.Calls);
        var result = Assert.IsType<ModelToolResult>(provider.Requests[1].Messages[2].Parts[0]);
        Assert.True(result.IsError);
        Assert.Contains("no tool named 'cmd_shell'", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArgumentsThatAreNotAnObjectAreRefused()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "[1]")), AgentSamples.TextTurn("done"));
        var tools = FakeToolHost.With("code_read");

        await Runner(provider).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Empty(tools.Calls);
        Assert.True(Assert.IsType<ModelToolResult>(provider.Requests[1].Messages[2].Parts[0]).IsError);
    }

    [Fact]
    public async Task AskModeHoldsAConfirmToolAndADenialRunsNothing()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "file_write", "{\"workspace\":\"Api\"}")), AgentSamples.TextTurn("done"));
        var tools = FakeToolHost.With("file_write");
        var gate = new FakeApprovalGate(AgentApprovalDecision.Denied);

        await Runner(provider).RunAsync(AgentSamples.Plan(AgentApprovalMode.Ask), tools, gate, new RecordingObserver(), _ct);

        var request = Assert.Single(gate.Requests);
        Assert.Equal("file_write", request.Tool);
        Assert.Equal("Api", request.Workspace);
        Assert.Equal(7, request.TaskId);
        Assert.Empty(tools.Calls);
        var result = Assert.IsType<ModelToolResult>(provider.Requests[1].Messages[2].Parts[0]);
        Assert.True(result.IsError);
        Assert.Contains("denied", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnApprovalThatTimesOutRunsNothing()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "file_write", "{}")), AgentSamples.TextTurn("done"));
        var tools = FakeToolHost.With("file_write");

        await Runner(provider).RunAsync(AgentSamples.Plan(AgentApprovalMode.Ask), tools, new FakeApprovalGate(AgentApprovalDecision.TimedOut), new RecordingObserver(), _ct);

        Assert.Empty(tools.Calls);
        Assert.Contains("in time", Assert.IsType<ModelToolResult>(provider.Requests[1].Messages[2].Parts[0]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskModeRunsAnApprovedCallWithTheTasksWorkspaceWhenTheCallNamesNone()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "file_write", "{}")), AgentSamples.TextTurn("done"));
        var tools = FakeToolHost.With("file_write");
        var gate = new FakeApprovalGate(AgentApprovalDecision.Approved);

        await Runner(provider).RunAsync(AgentSamples.Plan(AgentApprovalMode.Ask), tools, gate, new RecordingObserver(), _ct);

        Assert.Equal("Shop", Assert.Single(gate.Requests).Workspace);
        Assert.Single(tools.Calls);
    }

    [Fact]
    public async Task ReadingToolsNeverAskEvenInAskMode()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("done"));
        var gate = new FakeApprovalGate();

        await Runner(provider).RunAsync(AgentSamples.Plan(AgentApprovalMode.Ask), FakeToolHost.With("code_read"), gate, new RecordingObserver(), _ct);

        Assert.Empty(gate.Requests);
    }

    [Fact]
    public async Task AutoModeNeverAsks()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "file_write", "{}")), AgentSamples.TextTurn("done"));
        var gate = new FakeApprovalGate();
        var tools = FakeToolHost.With("file_write");

        await Runner(provider).RunAsync(AgentSamples.Plan(AgentApprovalMode.Auto), tools, gate, new RecordingObserver(), _ct);

        Assert.Empty(gate.Requests);
        Assert.Single(tools.Calls);
    }

    [Fact]
    public async Task StopsAtTheTurnLimitAndSaysSo()
    {
        var provider = ScriptedProvider.Of(
            AgentSamples.CallTurn(("c1", "code_read", "{}")),
            AgentSamples.CallTurn(("c2", "code_read", "{}")),
            AgentSamples.CallTurn(("c3", "code_read", "{}")));

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(maxTurns: 2), FakeToolHost.With("code_read"), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentTaskStatus.Failed, result.Status);
        Assert.Equal(2, result.Turns);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Contains("limit of 2 turns", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ModelStop.MaxTokens, "output tokens")]
    [InlineData(ModelStop.Refusal, "declined")]
    [InlineData(ModelStop.ContextExceeded, "context window")]
    [InlineData(ModelStop.Other, "unexpectedly")]
    public async Task StopsThatAreNotTheEndFail(ModelStop stop, string words)
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("partial", stop));

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentTaskStatus.Failed, result.Status);
        Assert.Contains(words, result.Error, StringComparison.Ordinal);
        Assert.Equal("partial", result.Summary);
    }

    [Fact]
    public async Task APausedTurnIsSentBackToContinue()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("thinking", ModelStop.Paused), AgentSamples.TextTurn("done"));

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentTaskStatus.Succeeded, result.Status);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(ModelRole.Assistant, provider.Requests[1].Messages[^1].Role);
    }

    [Fact]
    public async Task AToolUseStopWithoutCallsFails()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("I will look", ModelStop.ToolUse));

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentTaskStatus.Failed, result.Status);
        Assert.Contains("asked for none", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EndTurnWithCallsStillRunsTheCalls()
    {
        var calls = new ModelTurn([new ModelToolCall("c1", "code_read", AgentSamples.Json("{}"))], ModelStop.EndTurn, AgentUsage.Zero);
        var provider = ScriptedProvider.Of(calls, AgentSamples.TextTurn("done"));
        var tools = FakeToolHost.With("code_read");

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentTaskStatus.Succeeded, result.Status);
        Assert.Single(tools.Calls);
    }

    [Fact]
    public async Task AProviderFailureEndsTheRunWithItsKind()
    {
        var provider = new ScriptedProvider(_ => throw new ModelProviderException(ModelFailure.RateLimited, "Slow down.", TimeSpan.FromSeconds(9)));
        var observer = new RecordingObserver();

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), observer, _ct);

        Assert.Equal(AgentTaskStatus.Failed, result.Status);
        Assert.Equal(ModelFailure.RateLimited, result.ProviderFailure);
        Assert.Equal(TimeSpan.FromSeconds(9), result.RetryAfter);
        Assert.Equal("Slow down.", result.Error);
        Assert.Contains(observer.Steps, step => step.Kind == AgentStepKind.Error && step.Text == "Slow down.");
    }

    [Fact]
    public async Task NoToolsMeansNoRun()
    {
        var provider = ScriptedProvider.Of();

        var result = await Runner(provider).RunAsync(AgentSamples.Plan(), new FakeToolHost([]), new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal(AgentTaskStatus.Failed, result.Status);
        Assert.Contains("No tools", result.Error, StringComparison.Ordinal);
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task CancellationIsThrownNotTurnedIntoAResult()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("never"));
        provider.Before = _ =>
        {
            cancel.Cancel();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), new RecordingObserver(), cancel.Token));
    }

    [Fact]
    public async Task ALongToolResultIsCutBeforeTheModelSeesIt()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("done"));
        var tools = new FakeToolHost([AgentSamples.Spec("code_read")], (_, _) => new AgentToolOutput(new string('x', 500), false));

        await Runner(provider, new AgentRunnerOptions(MaxToolResultChars: 100)).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), new RecordingObserver(), _ct);

        var text = Assert.IsType<ModelToolResult>(provider.Requests[1].Messages[2].Parts[0]).Text;
        Assert.StartsWith(new string('x', 100), text, StringComparison.Ordinal);
        Assert.Contains("400 more characters", text, StringComparison.Ordinal);
    }

    // Waymark's pipeline had cut it already: counting only the second cut told the agent that a few thousand of three million were missing.
    [Fact]
    public async Task AResultCutTwiceSaysHowMuchIsMissingOfTheWhole()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("done"));
        var tools = new FakeToolHost([AgentSamples.Spec("code_read")], (_, _) => new AgentToolOutput(new string('x', 500), false, FullChars: 3_190_023));

        await Runner(provider, new AgentRunnerOptions(MaxToolResultChars: 100)).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.EndsWith("[Cut: 3,189,923 more characters.]", Assert.IsType<ModelToolResult>(provider.Requests[1].Messages[2].Parts[0]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherAgentsWholeAnswerReachesTheAgentThatAsked()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "agents", "{}"), ("c2", "code_read", "{}")), AgentSamples.TextTurn("done"));
        var answer = new string('x', AgentRules.MaxAnswerChars);
        var tools = new FakeToolHost([AgentSamples.Spec("agents"), AgentSamples.Spec("code_read")], (_, _) => new AgentToolOutput(answer, false));

        await Runner(provider).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), new RecordingObserver(), _ct);

        var results = provider.Requests[1].Messages[2].Parts.Cast<ModelToolResult>().ToList();
        Assert.Equal(answer, results[0].Text);
        Assert.True(AgentConversation.IsCut(results[1].Text));
    }

    [Fact]
    public async Task AnAgentsToolResultPastItsOwnLimitIsCutAndSaysSo()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "agents", "{}")), AgentSamples.TextTurn("done"));
        var tools = new FakeToolHost([AgentSamples.Spec("agents")], (_, _) => new AgentToolOutput(new string('x', 500), false));

        await Runner(provider, new AgentRunnerOptions(MaxAgentAnswerChars: 200)).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.EndsWith("[Cut: 300 more characters.]", Assert.IsType<ModelToolResult>(provider.Requests[1].Messages[2].Parts[0]).Text, StringComparison.Ordinal);
    }
    [Fact]
    public async Task AnEmptyToolResultIsSaidToBeEmpty()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("done"));
        var tools = new FakeToolHost([AgentSamples.Spec("code_read")], (_, _) => new AgentToolOutput(string.Empty, false));

        await Runner(provider).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), new RecordingObserver(), _ct);

        Assert.Equal("(no output)", Assert.IsType<ModelToolResult>(provider.Requests[1].Messages[2].Parts[0]).Text);
    }

    [Fact]
    public async Task OldResultsAreShortenedWhenTheConversationOutgrowsTheBudget()
    {
        var provider = ScriptedProvider.Of(
            AgentSamples.CallTurn(("c1", "code_read", "{}")),
            AgentSamples.CallTurn(("c2", "code_read", "{}")),
            AgentSamples.TextTurn("done"));
        var tools = new FakeToolHost([AgentSamples.Spec("code_read")], (_, _) => new AgentToolOutput(new string('y', 5_000), false));
        var observer = new RecordingObserver();

        await Runner(provider, new AgentRunnerOptions(ContextBudgetChars: 6_000, KeepRecentToolResults: 1)).RunAsync(AgentSamples.Plan(), tools, new FakeApprovalGate(), observer, _ct);

        var first = Assert.IsType<ModelToolResult>(provider.Requests[2].Messages[2].Parts[0]);
        Assert.EndsWith(AgentConversation.TrimmedNote, first.Text, StringComparison.Ordinal);
        Assert.Contains(observer.Steps, step => step.Kind == AgentStepKind.Note && step.Text.Contains("Shortened 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProgressIsReportedEveryTurn()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("done"));
        var observer = new RecordingObserver();

        await Runner(provider).RunAsync(AgentSamples.Plan(), FakeToolHost.With("code_read"), new FakeApprovalGate(), observer, _ct);

        Assert.Equal((1, 1), (observer.Progress[^2].Turns, observer.Progress[^2].ToolCalls));
        Assert.Equal((2, 1), (observer.Progress[^1].Turns, observer.Progress[^1].ToolCalls));
    }
}
