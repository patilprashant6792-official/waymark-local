using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Core.Security;
using Waymark.Data.Stores;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>Conversations from the agents tool to the store and back: opening, asking more, what refuses, what survives and what is forgotten.</summary>
public sealed class AgentConversationFlowTests
{
    private const string Client = "claude-code";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AgentToolCaller McpClient => new(Client, null);

    private static AgentSettings Talker(string name = "mapper", IReadOnlyList<string>? tools = null) => AgentSamples.Settings(name: name, tools: tools) with { Kind = AgentKind.Conversation };

    private async Task<(AgentHarness H, AgentDefinition Agent)> StartAsync(AgentOptions? options = null, params ModelTurn[] turns)
    {
        var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(turns), _ct, options: options);
        return (h, await h.AgentAsync(_ct, Talker()));
    }

    private async Task<AgentTask> WorkAsync(AgentHarness h)
    {
        var task = (await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!;
        await h.Executor.RunAsync(task, _ct);
        return (await h.Tasks.GetAsync(task.Id, _ct))!;
    }

    private Task<string> OpenAsync(AgentHarness h, string prompt = "Where all must I change?") => h.Delegation().RunAsync(McpClient, "mapper", prompt, "Shop", null, 0, _ct);

    private Task<string> AskAsync(AgentHarness h, string prompt = "And the installer?", long conversation = 1, AgentToolCaller? caller = null) =>
        h.Delegation().AskAsync(caller ?? McpClient, conversation, null, prompt, null, 0, _ct);

    private static string TextOf(ModelMessage message) => string.Join("\n", message.Parts.OfType<ModelText>().Select(part => part.Text));

    [Fact]
    public async Task TheWholeLoopRunWaitJudgeAsk()
    {
        var (h, _) = await StartAsync(null, AgentSamples.TextTurn("Six places. I did not check the installer."), AgentSamples.TextTurn("The installer too, line 40."));
        await using var _h = h;
        await OpenAsync(h);
        var first = await WorkAsync(h);

        var answer = await h.Delegation().StatusAsync(McpClient, first.Id, null, _ct);
        Assert.Contains("Six places.", answer, StringComparison.Ordinal);
        Assert.Contains("agents(action='ask', conversationId=1,", answer, StringComparison.Ordinal);
        Assert.Contains("turn 1 of at most 30", answer, StringComparison.Ordinal);

        await AskAsync(h);
        var second = await WorkAsync(h);

        Assert.Equal((1L, 2, "Shop", 0, (long?)null), (second.ThreadId, second.ThreadTurn, second.Workspace, second.Depth, second.ParentTaskId));
        var sent = h.Provider.Requests[1].Messages;
        Assert.Equal(3, sent.Count);
        Assert.Contains("Where all must I change?", TextOf(sent[0]), StringComparison.Ordinal);
        Assert.Contains("Six places.", TextOf(sent[1]), StringComparison.Ordinal);
        Assert.EndsWith("And the installer?", TextOf(sent[2]), StringComparison.Ordinal);
        // One prefix for the provider's cache: nothing of a turn may be in the system prompt.
        Assert.Equal(h.Provider.Requests[0].System, h.Provider.Requests[1].System);

        var latest = await h.Delegation().StatusAsync(McpClient, await h.Delegation().TaskIdOfAsync(McpClient, null, 1, _ct), null, _ct);
        Assert.Contains("The installer too, line 40.", latest, StringComparison.Ordinal);
        var turns = await h.Delegation().ConversationAsync(McpClient, 1, _ct);
        Assert.True(turns.IndexOf("turn 1", StringComparison.Ordinal) < turns.IndexOf("turn 2", StringComparison.Ordinal));
        Assert.Contains("conversation 1, turn 2", await h.Delegation().TasksAsync(McpClient, null, null, null, null, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnyTurnsTaskNamesTheConversation()
    {
        var (h, _) = await StartAsync(null, AgentSamples.TextTurn("a"));
        await using var _h = h;
        await OpenAsync(h);
        var first = await WorkAsync(h);

        await h.Delegation().AskAsync(McpClient, null, first.Id, "More?", null, 0, _ct);

        Assert.Equal(2, (await h.Tasks.GetThreadAsync(1, _ct))!.Turns);
    }

    [Fact]
    public async Task ASingleTaskCannotBeAskedMoreAndSaysWhatToDo()
    {
        var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("done")), _ct);
        await using var _h = h;
        await h.AgentAsync(_ct, AgentSamples.Settings(name: "mapper"));
        await OpenAsync(h);
        var task = await WorkAsync(h);

        Assert.Null(task.ThreadId);
        Assert.DoesNotContain("conversation", await h.Delegation().StatusAsync(McpClient, task.Id, null, _ct), StringComparison.OrdinalIgnoreCase);
        var refusal = await Assert.ThrowsAsync<AgentRefusedException>(() => h.Delegation().AskAsync(McpClient, null, task.Id, "More?", null, 0, _ct));
        Assert.Contains("agents(action='run', agent='mapper'", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AgentTaskSources.Manual, true)]
    [InlineData(AgentTaskSources.Api, true)]
    [InlineData(AgentTaskSources.Agent, true)]
    [InlineData(AgentTaskSources.Schedule, false)]
    [InlineData(AgentTaskSources.Event, false)]
    public async Task OnlyWorkSomeoneWaitsForOpensAConversation(string source, bool opens)
    {
        var (h, agent) = await StartAsync();
        await using var _h = h;

        var outcome = await h.Queue.EnqueueAsync(new NewAgentTask(agent.Id, "x", "Shop", source), _ct);

        Assert.Equal(opens, outcome.Task!.ThreadId is not null);
    }

    [Fact]
    public async Task AFailedTurnIsNotSavedAndTheNextTurnHearsOfIt()
    {
        var h = await AgentHarness.CreateAsync(
            new ScriptedProvider(_ => AgentSamples.TextTurn("a"), _ => throw new ModelProviderException(ModelFailure.Transient, "The provider is down."), _ => AgentSamples.TextTurn("c")), _ct);
        await using var _h = h;
        await h.AgentAsync(_ct, Talker());
        await OpenAsync(h);
        await WorkAsync(h);
        await AskAsync(h, "Check the installer.");
        var failed = await WorkAsync(h);

        Assert.Equal((2, 1), await SavedAsync(h));
        Assert.Contains("is still open", await h.Delegation().StatusAsync(McpClient, failed.Id, null, _ct), StringComparison.Ordinal);
        await AskAsync(h, "Try again.");
        await WorkAsync(h);

        var sent = h.Provider.Requests[2].Messages;
        Assert.Equal(3, sent.Count);
        Assert.Contains("Turn 2 did not finish", TextOf(sent[2]), StringComparison.Ordinal);
        Assert.Contains("The provider is down.", TextOf(sent[2]), StringComparison.Ordinal);
        Assert.Contains("Check the installer.", TextOf(sent[2]), StringComparison.Ordinal);
        Assert.EndsWith("Try again.", TextOf(sent[2]), StringComparison.Ordinal);
        Assert.Equal((3, 3), await SavedAsync(h));
    }

    [Fact]
    public async Task AConversationWhoseFirstTurnFailedCanStillGoOn()
    {
        var h = await AgentHarness.CreateAsync(new ScriptedProvider(_ => throw new ModelProviderException(ModelFailure.Transient, "down"), _ => AgentSamples.TextTurn("b")), _ct);
        await using var _h = h;
        await h.AgentAsync(_ct, Talker());
        await OpenAsync(h);
        await WorkAsync(h);

        await AskAsync(h, "Again.");

        Assert.Equal(AgentTaskStatus.Succeeded, (await WorkAsync(h)).Status);
        Assert.Contains("Where all must I change?", TextOf(Assert.Single(h.Provider.Requests[1].Messages)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACutOffAnswerReachesTheAskerAndItsReadingReachesTheNextTurn()
    {
        var (h, _) = await StartAsync(null, AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("1. Read-only intent does not stop writes. 2. ", ModelStop.MaxTokens), AgentSamples.TextTurn("2. Yes."));
        await using var _h = h;
        await OpenAsync(h);
        var cut = await WorkAsync(h);

        Assert.Equal((AgentTaskStatus.Failed, AgentEndReason.OutputLimit), (cut.Status, cut.EndReason));
        Assert.Equal((1, 1), await SavedAsync(h));
        var report = await h.Delegation().StatusAsync(McpClient, cut.Id, null, _ct);
        Assert.Contains("1. Read-only intent does not stop writes.", report, StringComparison.Ordinal);
        Assert.Contains("still has what it read in this turn", report, StringComparison.Ordinal);
        Assert.Contains("still has what it read in this turn", await h.Delegation().ConversationAsync(McpClient, 1, _ct), StringComparison.Ordinal);
        Assert.StartsWith("It knows everything above", Waymark.Host.Ui.AgentChatView.AskMoreHint((await h.Admin().ConversationAsync(cut, _ct))!), StringComparison.Ordinal);

        await AskAsync(h, "The rest, from what you read.");
        await WorkAsync(h);

        var sent = h.Provider.Requests[2].Messages;
        Assert.Contains("Where all must I change?", TextOf(sent[0]), StringComparison.Ordinal);
        Assert.Equal("code_read result", Assert.IsType<ModelToolResult>(sent[2].Parts[0]).Text);
        Assert.Contains("1. Read-only intent", TextOf(sent[3]), StringComparison.Ordinal);
        Assert.Contains("Your answer to turn 1 was cut off", TextOf(sent[4]), StringComparison.Ordinal);
        Assert.DoesNotContain("is not in this conversation", TextOf(sent[4]), StringComparison.Ordinal);
        Assert.Equal((2, 2), await SavedAsync(h));
    }

    [Theory]
    [InlineData(ModelFailure.Transient)]
    [InlineData(ModelFailure.RateLimited)]
    [InlineData(ModelFailure.Unauthorized)]
    public async Task WhatWasReadBeforeTheProviderFailedIsKept(ModelFailure failure)
    {
        var h = await AgentHarness.CreateAsync(
            new ScriptedProvider(_ => AgentSamples.CallTurn(("c1", "code_read", "{}")), _ => throw new ModelProviderException(failure, "The provider is down."), _ => AgentSamples.TextTurn("done")), _ct);
        await using var _h = h;
        await h.AgentAsync(_ct, Talker());
        await OpenAsync(h);
        await WorkAsync(h);
        Assert.Equal((1, 1), await SavedAsync(h));

        await AskAsync(h, "Go on.");
        await WorkAsync(h);

        var last = h.Provider.Requests[2].Messages[^1];
        Assert.Equal(3, h.Provider.Requests[2].Messages.Count);
        Assert.IsType<ModelToolResult>(last.Parts[0]);
        Assert.Contains("Turn 1 ended early: The provider is down.", TextOf(last), StringComparison.Ordinal);
        Assert.EndsWith("Go on.", TextOf(last), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatWasReadBeforeTheTimeLimitIsKept()
    {
        var provider = ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}")), AgentSamples.TextTurn("done"));
        provider.Before = ct => provider.Requests.Count == 2 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
        var h = await AgentHarness.CreateAsync(provider, _ct);
        await using var _h = h;
        await h.AgentAsync(_ct, Talker() with { Limits = AgentRules.DefaultLimits with { TaskTimeoutSeconds = 2 } });
        await OpenAsync(h);

        Assert.Equal(AgentEndReason.TimeLimit, (await WorkAsync(h)).EndReason);
        Assert.Equal((1, 1), await SavedAsync(h));
        await AskAsync(h, "Go on.");
        await WorkAsync(h);

        Assert.IsType<ModelToolResult>(provider.Requests[2].Messages[^1].Parts[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelledOrRefusedTurnLeavesTheConversationAsItWas(bool cancelled)
    {
        var provider = new ScriptedProvider(
            _ => AgentSamples.TextTurn("a"),
            _ => AgentSamples.CallTurn(("c1", "code_read", "{}")),
            _ => throw new ModelProviderException(ModelFailure.BadRequest, "no"));
        var h = await AgentHarness.CreateAsync(provider, _ct);
        await using var _h = h;
        await h.AgentAsync(_ct, Talker());
        await OpenAsync(h);
        await WorkAsync(h);
        await AskAsync(h);
        provider.Before = _ =>
        {
            if (cancelled && provider.Requests.Count == 3)
            {
                h.Runs.Cancel(2, AgentStopReason.Owner);
            }

            return Task.CompletedTask;
        };

        var ended = await WorkAsync(h);

        Assert.Equal(cancelled ? AgentEndReason.CancelledByOwner : AgentEndReason.RequestRejected, ended.EndReason);
        Assert.Equal((2, 1), await SavedAsync(h));
        Assert.Contains("no longer has what it read in this turn", await h.Delegation().StatusAsync(McpClient, ended.Id, null, _ct), StringComparison.Ordinal);
        Assert.Contains("what it read is gone", Waymark.Host.Ui.AgentChatView.AskMoreHint((await h.Admin().ConversationAsync(ended, _ct))!), StringComparison.Ordinal);
    }
    [Fact]
    public async Task ATurnWithdrawnBeforeItStartedIsNotMentioned()
    {
        var (h, _) = await StartAsync(null, AgentSamples.TextTurn("a"), AgentSamples.TextTurn("b"));
        await using var _h = h;
        await OpenAsync(h);
        await WorkAsync(h);
        await AskAsync(h, "Never mind this.");
        var delegation = h.Delegation();
        await delegation.CancelAsync(McpClient, await delegation.TaskIdOfAsync(McpClient, null, 1, _ct), _ct);

        await AskAsync(h, "This instead.");
        await WorkAsync(h);

        Assert.DoesNotContain("Never mind this.", TextOf(h.Provider.Requests[1].Messages[^1]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATurnPutBackInTheQueueStartsAgainFromTheSavedConversation()
    {
        var (h, _) = await StartAsync(null, AgentSamples.TextTurn("a"), AgentSamples.TextTurn("b"));
        await using var _h = h;
        await OpenAsync(h);
        await WorkAsync(h);
        await AskAsync(h);
        await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct);

        // Waymark stopped while turn 2 ran; the next start puts it back.
        Assert.Equal(1, await h.Tasks.RecoverInterruptedAsync(2, DateTimeOffset.UtcNow, _ct));
        var second = await WorkAsync(h);

        Assert.Equal((AgentTaskStatus.Succeeded, 2), (second.Status, second.ThreadTurn));
        Assert.Equal(3, h.Provider.Requests[1].Messages.Count);
    }

    [Fact]
    public async Task OneTurnAtATimeEvenWhenTwoAskAtOnce()
    {
        var (h, _) = await StartAsync(null, AgentSamples.TextTurn("a"));
        await using var _h = h;
        await OpenAsync(h);
        await WorkAsync(h);

        var asks = await Task.WhenAll(Enumerable.Range(0, 5).Select(async i =>
        {
            try
            {
                await AskAsync(h, $"ask {i}");
                return null;
            }
            catch (AgentRefusedException ex)
            {
                return ex.Message;
            }
        }));

        Assert.Single(asks, message => message is null);
        Assert.All(asks.OfType<string>(), message =>
        {
            Assert.Contains("still works on turn 2", message, StringComparison.Ordinal);
            Assert.Contains("agents(action='status', taskId=", message, StringComparison.Ordinal);
        });
        Assert.Equal(2, (await h.Tasks.GetThreadAsync(1, _ct))!.Turns);
    }

    [Fact]
    public async Task TheOwnersTurnLimitEndsTheConversation()
    {
        var (h, _) = await StartAsync(AgentOptions.Defaults() with { MaxTurnsPerThread = 1 }, AgentSamples.TextTurn("a"));
        await using var _h = h;
        await OpenAsync(h);
        var task = await WorkAsync(h);

        Assert.Contains("has used its 1 turn", await h.Delegation().StatusAsync(McpClient, task.Id, null, _ct), StringComparison.Ordinal);
        var refused = (await Assert.ThrowsAsync<AgentRefusedException>(() => AskAsync(h))).Message;
        Assert.Contains("has used its 1 turn", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("1 turns", refused, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentSwitchedToSingleTasksOrOffRefuses()
    {
        var (h, agent) = await StartAsync(null, AgentSamples.TextTurn("a"));
        await using var _h = h;
        await OpenAsync(h);
        await WorkAsync(h);

        await h.Agents.UpdateAsync(agent.Id, agent.Settings with { Kind = AgentKind.Task }, "t", DateTimeOffset.UtcNow, _ct);
        Assert.Contains("no longer holds conversations", (await Assert.ThrowsAsync<AgentRefusedException>(() => AskAsync(h))).Message, StringComparison.Ordinal);
        await h.Agents.UpdateAsync(agent.Id, agent.Settings with { Enabled = false }, "t", DateTimeOffset.UtcNow, _ct);
        Assert.Contains("switched off", (await Assert.ThrowsAsync<AgentRefusedException>(() => AskAsync(h))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EachTurnHasTheToolsTheAgentHasNow()
    {
        var (h, agent) = await StartAsync(null, AgentSamples.TextTurn("a"), AgentSamples.TextTurn("b"));
        await using var _h = h;
        await OpenAsync(h);
        await WorkAsync(h);
        Assert.Contains("memory_recall", h.Factory.Grant!.Tools);

        await h.Agents.UpdateAsync(agent.Id, agent.Settings with { Tools = ["code_read"] }, "t", DateTimeOffset.UtcNow, _ct);
        await AskAsync(h);
        await WorkAsync(h);

        Assert.Equal(["code_read", WallRules.ToolName], h.Factory.Grant!.Tools);
        Assert.Equal(["Shop"], h.Factory.Grant.Workspaces!);
    }

    [Fact]
    public async Task AnAgentGoesOnOnlyInItsOwnConversationsInsideItsWorkspaces()
    {
        var (h, mapper) = await StartAsync(null, AgentSamples.TextTurn("a"), AgentSamples.TextTurn("b"));
        await using var _h = h;
        var planner = await h.AgentAsync(_ct, AgentSamples.Settings(name: "planner", tools: ["agents"], delegates: [mapper.Id]));
        await OpenAsync(h);
        await WorkAsync(h);
        await h.Tasks.EnqueueAsync(new NewAgentTask(planner.Id, "Plan.", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var own = (await h.Tasks.ClaimNextAsync([mapper.Id], DateTimeOffset.UtcNow, _ct))!;
        AgentToolCaller From(params string[]? workspaces) => new(planner.ClientId, h.Grants.Issue(planner.Id, planner.Name, own.Id, ["agents"], workspaces, TimeSpan.FromMinutes(5)).Grant);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => AskAsync(h, caller: From(null)));
        await h.Delegation().RunAsync(From(null), "mapper", "Mine.", "Shop", null, 0, _ct);
        await WorkAsync(h);

        // The owner has since limited the planner to another workspace: the conversation's id must not lead around that.
        var refusal = await Assert.ThrowsAsync<AgentRefusedException>(() => AskAsync(h, conversation: 2, caller: From("Api")));
        Assert.Contains("outside yours: Api", refusal.Message, StringComparison.Ordinal);
        await AskAsync(h, conversation: 2, caller: From("Shop"));
        var turn = (await h.Tasks.ListAsync(new AgentTaskQuery(ThreadId: 2, Limit: 1), _ct)).Single();
        Assert.Equal((own.Id, 1, 2), (turn.ParentTaskId, turn.Depth, turn.ThreadTurn));
    }

    [Fact]
    public async Task WithDepthZeroOnlyClientsReachAgents()
    {
        var (h, mapper) = await StartAsync(AgentOptions.Defaults() with { MaxDepth = 0 });
        await using var _h = h;
        var planner = await h.AgentAsync(_ct, AgentSamples.Settings(name: "planner", tools: ["agents"], delegates: [mapper.Id]));
        await h.Tasks.EnqueueAsync(new NewAgentTask(planner.Id, "Plan.", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var own = (await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!;
        var caller = new AgentToolCaller(planner.ClientId, h.Grants.Issue(planner.Id, planner.Name, own.Id, ["agents"], null, TimeSpan.FromMinutes(5)).Grant);

        await Assert.ThrowsAsync<AgentRefusedException>(() => h.Delegation().RunAsync(caller, "mapper", "x", "Shop", null, 0, _ct));
        Assert.StartsWith("Task #", await OpenAsync(h), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskNeedsAConversationAndAQuestion()
    {
        var (h, _) = await StartAsync();
        await using var _h = h;
        var delegation = h.Delegation();

        await Assert.ThrowsAsync<ArgumentException>(() => delegation.AskAsync(McpClient, null, null, "x", null, 0, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => delegation.AskAsync(McpClient, 1, null, " ", null, 0, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => delegation.AskAsync(McpClient, 1, null, "x", "urgent", 0, _ct));
        Assert.Contains("kept 7 days", (await Assert.ThrowsAsync<KeyNotFoundException>(() => delegation.AskAsync(McpClient, 99, null, "x", null, 0, _ct))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExpiredConversationsGoTheirTurnsStayAndIdsAreNeverReused()
    {
        var (h, _) = await StartAsync(null, AgentSamples.TextTurn("a"));
        await using var _h = h;
        await OpenAsync(h);
        var later = DateTimeOffset.UtcNow.AddDays(1);
        Assert.Equal(0, await h.Tasks.PruneThreadsAsync(later, _ct));
        var task = await WorkAsync(h);

        // While the conversation is kept, so are its turns, however old.
        Assert.Equal(0, await h.Tasks.PruneAsync(later, _ct));
        Assert.Equal(1, await h.Tasks.PruneThreadsAsync(later, _ct));
        Assert.NotNull(await h.Tasks.GetAsync(task.Id, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => AskAsync(h));

        await OpenAsync(h, "New.");
        Assert.NotNull(await h.Tasks.GetThreadAsync(2, _ct));
        Assert.Null(await h.Tasks.GetThreadAsync(1, _ct));
        Assert.Equal(1, await h.Tasks.PruneAsync(later, _ct));
    }

    [Fact]
    public async Task DeletingTheAgentDeletesItsConversations()
    {
        var (h, agent) = await StartAsync();
        await using var _h = h;
        await OpenAsync(h);

        await h.Agents.DeleteAsync(agent.Id, _ct);

        Assert.Null(await h.Tasks.GetThreadAsync(1, _ct));
    }

    [Fact]
    public async Task MessagesAreEncryptedAndALostKeyIsSaidPlainly()
    {
        var (h, agent) = await StartAsync(null, AgentSamples.TextTurn("unused"));
        await using var _h = h;
        var kept = new AgentTaskStore(h.Db.Connections, h.Db.Writes, new FakeProtector("key-1"));
        await kept.EnqueueAsync(new NewAgentTask(agent.Id, "x", "Shop", AgentTaskSources.Api, RequestedBy: Client, OpensThread: true), DateTimeOffset.UtcNow, _ct);
        var task = (await kept.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!;
        var json = AgentHistoryJson.Write(new AgentHistory("f", [new ModelMessage(ModelRole.User, [new ModelText("private words")])]));
        await kept.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "a", null, AgentUsage.Zero, 1, 0, "m", AgentEndReason.Done, new AgentThreadSave(1, 1, json)), DateTimeOffset.UtcNow, _ct);

        Assert.DoesNotContain("private words", await h.Db.ScalarTextAsync("SELECT history FROM agent_threads", _ct), StringComparison.Ordinal);
        Assert.Equal(new AgentThreadHistory(json, false), await kept.ReadThreadHistoryAsync(1, _ct));
        Assert.Equal(new AgentThreadHistory(null, true), await new AgentTaskStore(h.Db.Connections, h.Db.Writes, new FakeProtector("key-2")).ReadThreadHistoryAsync(1, _ct));

        // The harness's store has no key at all.
        await AskAsync(h);
        var lost = await WorkAsync(h);
        Assert.Equal((AgentTaskStatus.Failed, AgentEndReason.ConversationLost), (lost.Status, lost.EndReason));
        Assert.Empty(h.Provider.Requests);
        Assert.DoesNotContain("action='ask'", await h.Delegation().StatusAsync(McpClient, lost.Id, null, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATurnThatAlreadyEndedDoesNotOverwriteTheConversation()
    {
        var (h, _) = await StartAsync(null, AgentSamples.TextTurn("a"));
        await using var _h = h;
        await OpenAsync(h);
        var task = await WorkAsync(h);
        var before = await h.Tasks.ReadThreadHistoryAsync(1, _ct);

        Assert.False(await h.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "late", null, AgentUsage.Zero, 1, 0, "m", Thread: new AgentThreadSave(1, 1, "{}")), DateTimeOffset.UtcNow, _ct));

        Assert.Equal(before, await h.Tasks.ReadThreadHistoryAsync(1, _ct));
    }

    [Fact]
    public async Task TheDatabaseItselfAllowsOneOpenTurnAndNoUnknownKind()
    {
        var (h, agent) = await StartAsync();
        await using var _h = h;
        await OpenAsync(h);

        await Assert.ThrowsAsync<SqliteException>(() => h.Db.ExecuteAsync(
            $"INSERT INTO agent_tasks (agent_id, prompt, source, status, created_utc, thread_id, thread_turn) VALUES ({agent.Id}, 'x', 'api', 'queued', '2026-01-01T00:00:00.000Z', 1, 2)", _ct));
        await Assert.ThrowsAsync<SqliteException>(() => h.Db.ExecuteAsync($"UPDATE agents SET kind = 'chatty' WHERE id = {agent.Id}", _ct));
    }

    [Fact]
    public async Task TheMigrationLeavesExistingAgentsAsSingleTaskAgents()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        await h.AgentAsync(_ct);
        await h.Db.UndoConversationsMigrationAsync(_ct);

        await h.Db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal(AgentKind.Task, Assert.Single(await h.Agents.ListAsync(_ct)).Settings.Kind);
    }

    [Fact]
    public async Task TheOwnerCanJoinAnyConversation()
    {
        var (h, agent) = await StartAsync(null, AgentSamples.TextTurn("a"));
        await using var _h = h;
        await OpenAsync(h);
        var first = await WorkAsync(h);
        var admin = h.Admin();

        var open = (await admin.ConversationAsync(first, _ct))!;
        Assert.Null(AgentsViewClosed(open, agent, h.Options));
        var asked = await admin.AskAsync(1, "From me.", _ct);

        Assert.True(asked.Accepted);
        Assert.Equal((AgentTaskSources.Manual, AgentPriorities.Owner, 2), (asked.Task!.Source, asked.Task.Priority, asked.Task.ThreadTurn));
        Assert.Equal(EnqueueResult.ConversationBusy, (await admin.AskAsync(1, "Again.", _ct)).Result);
        var waiting = (await admin.ConversationAsync(first, _ct))!;
        Assert.Contains("is in the queue", AgentsViewClosed(waiting, agent, h.Options), StringComparison.Ordinal);
        Assert.Equal("The last question waits. No key.", Waymark.Host.Ui.AgentsView.ConversationClosed(waiting, agent, h.Options, "No key.", Waymark.Host.Agents.AgentHoldFix.AddKey));
        var working = waiting with { Turns = [.. waiting.Turns.Select(turn => turn.IsOpen ? turn with { Status = AgentTaskStatus.Running } : turn)] };
        Assert.Contains("working on a turn", Waymark.Host.Ui.AgentsView.ConversationClosed(working, agent, h.Options, "No key."), StringComparison.Ordinal);

        // Switching an agent on helps only while its app is connected.
        var off = agent with { Settings = agent.Settings with { Enabled = false } };
        Assert.Contains("Switch it on", AgentsViewClosed(open, off, h.Options), StringComparison.Ordinal);
        Assert.Equal("Docs is not connected.", Waymark.Host.Ui.AgentsView.ConversationClosed(open, off, h.Options, "Docs is not connected.", Waymark.Host.Agents.AgentHoldFix.ConnectApp));
        Assert.Equal(EnqueueResult.ConversationClosed, (await admin.AskAsync(77, "x", _ct)).Result);
    }

    [Fact]
    public async Task TheListSaysWhichAgentsCanBeAskedMore()
    {
        var (h, _) = await StartAsync();
        await using var _h = h;
        await h.AgentAsync(_ct, AgentSamples.Settings(name: "single"));

        var all = await h.Delegation().ListAsync(McpClient, null, null, null, _ct);
        var single = await h.Delegation().ListAsync(McpClient, "single", null, null, _ct);

        Assert.Contains(" · conversation · idle", all, StringComparison.Ordinal);
        Assert.Contains("action='ask'", all, StringComparison.Ordinal);
        Assert.DoesNotContain("action='ask'", single, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAnswerThatIsCutSaysSo()
    {
        var (h, _) = await StartAsync(null, AgentSamples.TextTurn(new string('x', AgentTaskStore.MaxSummaryChars + 500)));
        await using var _h = h;
        await OpenAsync(h);

        Assert.EndsWith("[Cut: 500 more characters.]", (await WorkAsync(h)).Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongAnswerIsKeptWholeAndFitsInOneToolResult()
    {
        var answer = new string('x', AgentRules.MaxAnswerChars);
        var (h, _) = await StartAsync(null, AgentSamples.TextTurn(answer));
        await using var _h = h;
        await OpenAsync(h);

        var task = await WorkAsync(h);
        var report = Waymark.Host.Agents.AgentToolText.Task(task, null, DateTimeOffset.UtcNow, null);

        Assert.Equal(answer, task.Summary);
        Assert.Contains(answer, report, StringComparison.Ordinal);
        Assert.True(report.Length <= Waymark.Core.Tools.ToolPipelineOptions.DefaultMaxOutputChars);
        Assert.True(report.Length <= new AgentRunnerOptions().MaxAgentAnswerChars);
    }

    private static string? AgentsViewClosed(AgentConversationView view, AgentDefinition agent, AgentOptions options) => Waymark.Host.Ui.AgentsView.ConversationClosed(view, agent, options);

    private async Task<(int Turns, int Saved)> SavedAsync(AgentHarness h)
    {
        var thread = (await h.Tasks.GetThreadAsync(1, _ct))!;
        return (thread.Turns, thread.SavedTurn);
    }

    private sealed class FakeProtector(string key) : IFieldProtector
    {
        public string Protect(string plaintext) => key + ":" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext));

        public string? Unprotect(string protectedText) =>
            protectedText.StartsWith(key + ":", StringComparison.Ordinal) ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[(key.Length + 1)..])) : null;
    }
}
