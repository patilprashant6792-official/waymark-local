using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

/// <summary>A run as one turn of a conversation: what it starts from, what it leaves, and what it does when the provider refuses the past.</summary>
public sealed class AgentRunnerConversationTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly RecordingObserver _observer = new();

    private static ModelOpaque Thinking => new("thinking", ModelOpaqueUse.Reasoning, AgentSamples.Json("{\"type\":\"thinking\",\"signature\":\"s\"}"));

    private static ModelTurn ThinkingTurn(string text) => new([Thinking, new ModelText(text)], ModelStop.EndTurn, new AgentUsage(1, 1, 0, 0));

    private static AgentRunPlan Turn(AgentHistory? history, string prompt = "More?", int maxTurns = 10, string system = "system") =>
        AgentSamples.Plan(maxTurns: maxTurns) with { Prompt = prompt, System = system, Conversation = new AgentConversationPlan(history, 80_000) };

    private Task<AgentRunResult> RunAsync(ScriptedProvider provider, AgentRunPlan plan) =>
        new AgentRunner(provider, new AgentRunnerOptions()).RunAsync(plan, FakeToolHost.With("code_read"), new FakeApprovalGate(), _observer, _ct);

    [Fact]
    public async Task TheNextTurnStartsFromEverythingBefore()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), ThinkingTurn("Six places."), AgentSamples.TextTurn("Line 40."));

        var first = await RunAsync(provider, Turn(null, "Where?"));
        var second = await RunAsync(provider, Turn(AgentHistoryJson.Read(AgentHistoryJson.Write(first.History!)), "And the installer?"));

        Assert.Equal(4, first.History!.Messages.Count);
        var sent = provider.Requests[2].Messages;
        Assert.Equal([ModelRole.User, ModelRole.Assistant, ModelRole.User, ModelRole.Assistant, ModelRole.User], sent.Select(message => message.Role));
        Assert.Equal("Where?", Assert.IsType<ModelText>(sent[0].Parts[0]).Text);
        Assert.IsType<ModelToolResult>(sent[2].Parts[0]);
        Assert.IsType<ModelOpaque>(sent[3].Parts[0]);
        Assert.Equal("And the installer?", Assert.IsType<ModelText>(sent[4].Parts[0]).Text);
        Assert.Equal(6, second.History!.Messages.Count);
    }

    [Fact]
    public async Task ATaskAloneLeavesNoHistory()
    {
        var result = await RunAsync(ScriptedProvider.Of(AgentSamples.TextTurn("done")), AgentSamples.Plan());

        Assert.Null(result.History);
    }

    [Fact]
    public async Task ATurnStoppedAtItsLimitKeepsItsWorkAndCanGoOn()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("done"));

        var stopped = await RunAsync(provider, Turn(null, "Where?", maxTurns: 1));
        await RunAsync(provider, Turn(stopped.History, "Go on."));

        Assert.Equal((AgentTaskStatus.Failed, AgentEndReason.TurnLimit), (stopped.Status, stopped.EndReason));
        var last = provider.Requests[1].Messages[^1];
        Assert.Equal(3, provider.Requests[1].Messages.Count);
        Assert.IsType<ModelToolResult>(last.Parts[0]);
        Assert.Equal("Go on.", Assert.IsType<ModelText>(last.Parts[1]).Text);
    }

    [Fact]
    public async Task ACutOffAnswerKeepsWhatWasReadAndWritten()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), new ModelTurn([Thinking, new ModelText("Six places: ")], ModelStop.MaxTokens, AgentUsage.Zero), AgentSamples.TextTurn("done"));

        var cut = await RunAsync(provider, Turn(null, "Where?"));
        await RunAsync(provider, Turn(AgentHistoryJson.Read(AgentHistoryJson.Write(cut.History!)), "The rest?"));

        Assert.Equal((AgentTaskStatus.Failed, AgentEndReason.OutputLimit, "Six places:"), (cut.Status, cut.EndReason, cut.Summary));
        var sent = provider.Requests[2].Messages;
        Assert.Equal([ModelRole.User, ModelRole.Assistant, ModelRole.User, ModelRole.Assistant, ModelRole.User], sent.Select(message => message.Role));
        Assert.Equal("code_read result", Assert.IsType<ModelToolResult>(sent[2].Parts[0]).Text);
        Assert.Equal("Six places: ", Assert.IsType<ModelText>(Assert.Single(sent[3].Parts)).Text);
        Assert.False(AgentConversation.HasReasoning(sent));
    }

    [Fact]
    public async Task ACallInsideACutOffReplyIsNeitherRunNorKept()
    {
        var tools = FakeToolHost.With("code_read");
        var provider = ScriptedProvider.Of(new ModelTurn([Thinking, new ModelToolCall("c1", "code_read", AgentSamples.Json("{}"))], ModelStop.MaxTokens, AgentUsage.Zero));

        var cut = await new AgentRunner(provider, new AgentRunnerOptions()).RunAsync(Turn(null), tools, new FakeApprovalGate(), _observer, _ct);

        Assert.Empty(tools.Calls);
        Assert.Null(cut.Summary);
        Assert.Equal(AgentConversation.NoAnswer, Assert.IsType<ModelText>(Assert.Single(cut.History!.Messages[^1].Parts)).Text);
    }

    [Fact]
    public async Task ASummaryInACutOffReplyStays()
    {
        var summary = new ModelOpaque("compaction", ModelOpaqueUse.Summary, AgentSamples.Json("{\"type\":\"compaction\",\"content\":\"x\"}"));
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), new ModelTurn([summary, new ModelText("part")], ModelStop.MaxTokens, AgentUsage.Zero));
        provider.Compacts = true;

        var cut = await RunAsync(provider, Turn(null));

        Assert.Equal([summary, new ModelText("part")], Assert.Single(cut.History!.Messages).Parts);
    }

    [Fact]
    public async Task EveryFinishedStepIsAWholeConversationToGoOnFrom()
    {
        var provider = new ScriptedProvider(
            _ => AgentSamples.CallTurn(("c1", "code_read", "{}")),
            _ => AgentSamples.CallTurn(("c2", "code_read", "{}")),
            _ => throw new ModelProviderException(ModelFailure.Transient, "down"));

        var failed = await RunAsync(provider, Turn(null));

        Assert.Null(failed.History);
        Assert.Equal([3, 5], _observer.Checkpoints.Select(history => history.Messages.Count));
        Assert.All(_observer.Checkpoints, history => Assert.IsType<ModelToolResult>(history.Messages[^1].Parts[^1]));
    }

    [Theory]
    [InlineData(ModelStop.Refusal)]
    [InlineData(ModelStop.ContextExceeded)]
    [InlineData(ModelStop.Other)]
    public async Task ATurnThatWouldFailAgainLeavesNoHistoryToSave(ModelStop stop) =>
        Assert.Null((await RunAsync(ScriptedProvider.Of(AgentSamples.TextTurn("x", stop)), Turn(null))).History);

    [Fact]
    public async Task ATaskAloneHasNothingToGoOnFrom()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("cut", ModelStop.MaxTokens));

        Assert.Null((await RunAsync(provider, AgentSamples.Plan())).History);
        Assert.Empty(_observer.Checkpoints);
    }

    [Fact]
    public async Task AReplyWithoutAnyPartStillLetsTurnsAlternate()
    {
        var provider = ScriptedProvider.Of(new ModelTurn([], ModelStop.EndTurn, AgentUsage.Zero));

        var result = await RunAsync(provider, Turn(null));

        Assert.Equal(ModelRole.Assistant, result.History!.Messages[^1].Role);
    }

    [Fact]
    public async Task ReasoningIsLeftOutOnceTheInstructionsChanged()
    {
        var provider = ScriptedProvider.Of(ThinkingTurn("a"), AgentSamples.TextTurn("b"), AgentSamples.TextTurn("c"));
        var first = await RunAsync(provider, Turn(null));

        await RunAsync(provider, Turn(first.History));
        await RunAsync(provider, Turn(first.History, system: "other instructions"));

        Assert.True(AgentConversation.HasReasoning(provider.Requests[1].Messages));
        Assert.False(AgentConversation.HasReasoning(provider.Requests[2].Messages));
    }

    [Fact]
    public async Task ARefusedRequestIsTriedOnceMoreWithoutTheReasoning()
    {
        var history = (await RunAsync(ScriptedProvider.Of(ThinkingTurn("a")), Turn(null))).History;
        var provider = new ScriptedProvider(_ => throw new ModelProviderException(ModelFailure.BadRequest, "thinking blocks cannot be modified"), _ => AgentSamples.TextTurn("b"));

        var result = await RunAsync(provider, Turn(history));

        Assert.Equal((AgentTaskStatus.Succeeded, 1), (result.Status, result.Turns));
        Assert.False(AgentConversation.HasReasoning(provider.Requests[1].Messages));
        Assert.Contains(_observer.Steps, step => step.Kind == AgentStepKind.Note && step.Text.Contains("without the model's earlier reasoning", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARequestThatIsWrongForAnotherReasonFailsAtOnce()
    {
        var history = (await RunAsync(ScriptedProvider.Of(ThinkingTurn("a")), Turn(null))).History;
        var twice = new ScriptedProvider(_ => throw new ModelProviderException(ModelFailure.BadRequest, "no"), _ => throw new ModelProviderException(ModelFailure.BadRequest, "no"));
        var plain = new ScriptedProvider(_ => throw new ModelProviderException(ModelFailure.BadRequest, "no"));

        Assert.Equal(AgentEndReason.RequestRejected, (await RunAsync(twice, Turn(history))).EndReason);
        Assert.Equal(2, twice.Requests.Count);
        Assert.Equal(AgentEndReason.RequestRejected, (await RunAsync(plain, Turn(null))).EndReason);
        Assert.Single(plain.Requests);
    }

    [Fact]
    public async Task TheProvidersSummaryReplacesTheOlderPart()
    {
        var summary = new ModelOpaque("compaction", ModelOpaqueUse.Summary, AgentSamples.Json("{\"type\":\"compaction\",\"content\":\"x\"}"));
        var provider = ScriptedProvider.Of(
            AgentSamples.CallTurn(("c1", "code_read", "{}")),
            new ModelTurn([summary, Thinking, new ModelToolCall("c2", "code_read", AgentSamples.Json("{}"))], ModelStop.ToolUse, AgentUsage.Zero),
            AgentSamples.TextTurn("done"));
        provider.Compacts = true;

        var result = await RunAsync(provider, Turn(null));

        Assert.All(provider.Requests, request => Assert.Equal(80_000, request.CompactionTriggerTokens));
        Assert.Equal(2, provider.Requests[2].Messages.Count);
        Assert.Same(summary, provider.Requests[2].Messages[0].Parts[0]);
        Assert.Equal(3, result.History!.Messages.Count);
        Assert.Contains(_observer.Steps, step => step.Kind == AgentStepKind.Note && step.Text.Contains("summary", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnlyAConversationWithAProviderThatCanIsSummarized()
    {
        var cannot = ScriptedProvider.Of(AgentSamples.TextTurn("a"));
        var alone = ScriptedProvider.Of(AgentSamples.TextTurn("a"));
        alone.Compacts = true;

        await RunAsync(cannot, Turn(null));
        await RunAsync(alone, AgentSamples.Plan());

        Assert.Null(cannot.Requests[0].CompactionTriggerTokens);
        Assert.Null(alone.Requests[0].CompactionTriggerTokens);
    }
}
