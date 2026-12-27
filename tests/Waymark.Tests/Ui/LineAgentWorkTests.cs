using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Commands;
using Waymark.Core.LiveFeed;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

/// <summary>
/// Home shows a piece of an agent's work as one line, however many calls gave it, asked more and looked how it stands: pinned while it is open, among
/// the calls at the time it ended afterwards, and still while the owner reads it.
/// </summary>
public sealed class LineAgentWorkTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow.AddHours(-1);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed record Page(AgentHarness H, AuditStore Audit, FakeCommandRuns Runs, AgentApprovals Approvals, LineService Lines) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    private async Task<Page> CreateAsync()
    {
        var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var audit = new AuditStore(h.Db.Connections, h.Db.Writes, NullLogger<AuditStore>.Instance);
        var runs = new FakeCommandRuns();
        var approvals = new AgentApprovals(h.Events, h.Audit, TimeProvider.System, h.Options, NullLogger<AgentApprovals>.Instance);
        var agents = new AgentLines(h.Tasks, h.Agents, h.Readiness, TimeProvider.System);
        return new Page(h, audit, runs, approvals, new LineService(audit, runs, new FakeNoticeFeed(), TimeProvider.System, new LiveActivity(TimeProvider.System), agents, approvals));
    }

    private static DateTimeOffset Minute(int minute) => Start.AddMinutes(minute);

    private Task<long> CallAsync(Page page, string tool, int minute, long? task = null, AuditOutcome outcome = AuditOutcome.Ok) =>
        page.Audit.AppendToolCallAsync(new AuditEntry(Minute(minute), AuditCategory.Tool, "claude", tool, null, null, 20, 400, outcome, null, 100, AgentTaskId: task), null, _ct);

    /// <summary>Asks a new conversation, or an open one more, and starts it.</summary>
    private async Task<AgentTask> AskAsync(Page page, long agentId, string prompt, int minute, long? thread = null, string source = AgentTaskSources.Api, bool talk = true)
    {
        await page.H.Tasks.EnqueueAsync(new NewAgentTask(agentId, prompt, null, source, ThreadId: thread, OpensThread: talk && thread is null), Minute(minute), _ct);
        return (await page.H.Tasks.ClaimNextAsync([], Minute(minute), _ct))!;
    }

    private Task AnswerAsync(Page page, AgentTask task, int minute, AgentTaskStatus status = AgentTaskStatus.Succeeded) =>
        page.H.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(status, "All good.", null, AgentUsage.Zero, 1, 2, "fake-model", AgentEndReason.Done), Minute(minute), _ct);

    private Task<LinePage> LoadAsync(Page page, LineFilter filter = LineFilter.All, int limit = 20, WatchedLine? watched = null) => page.Lines.LoadAsync(filter, limit, _ct, watched);

    private static string[] Tools(LinePage page) => [.. page.Items.Select(item => AgentLineView.IsWork(item.Key) ? "work" : item.Tool)];

    [Fact]
    public async Task AConversationOfSixCallsIsOneLineOnBothTabs()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct, AgentSamples.Settings(name: "reader"));
        var first = await AskAsync(page, agent.Id, "What is new?", 1);
        await CallAsync(page, "agents", 1, first.Id);
        await AnswerAsync(page, first, 2);
        await CallAsync(page, "agents", 3, first.Id);
        var second = await AskAsync(page, agent.Id, "Two follow-ups.", 4, first.ThreadId);
        await CallAsync(page, "agents", 4, second.Id);
        await CallAsync(page, "agents", 5, second.Id);
        await CallAsync(page, "agents", 6, second.Id);
        await AnswerAsync(page, second, 7);
        await CallAsync(page, "agents", 8, second.Id);

        foreach (var filter in new[] { LineFilter.All, LineFilter.Agents })
        {
            var loaded = await LoadAsync(page, filter);
            var line = Assert.Single(loaded.Items);
            Assert.Empty(loaded.AtWork.Items);
            Assert.Equal(("h" + first.ThreadId, "reader", "Two follow-ups.", 2), (line.Key, line.Work!.Agent, line.Intent, line.Work.Turns));
            Assert.Equal([second.Id], line.Work.TaskIds);
        }
    }

    [Fact]
    public async Task WorkIsPinnedWhileItIsOpenAndSettlesWhereItEnded()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        await CallAsync(page, "code_read", 1);
        var task = await AskAsync(page, agent.Id, "What is new?", 2);
        await CallAsync(page, "code_grep", 3);

        var open = await LoadAsync(page);
        Assert.Equal(["code_grep", "code_read"], Tools(open));
        Assert.True(Assert.Single(open.AtWork.Items).Work!.Live);

        await AnswerAsync(page, task, 4);
        await CallAsync(page, "code_method", 5);
        var settled = await LoadAsync(page);
        Assert.Empty(settled.AtWork.Items);
        Assert.Equal(["code_method", "work", "code_grep", "code_read"], Tools(settled));

        // Looking how it stands is no news: nothing moves.
        await CallAsync(page, "agents", 6, task.Id);
        Assert.Equal(Tools(settled), Tools(await LoadAsync(page)));

        // Asked more, the same line is pinned again.
        await AskAsync(page, agent.Id, "And the tests?", 7, task.ThreadId);
        var again = await LoadAsync(page);
        Assert.Equal(["code_method", "code_grep", "code_read"], Tools(again));
        Assert.Equal(("h" + task.ThreadId, 2), (Assert.Single(again.AtWork.Items).Key, again.AtWork.Items[0].Work!.Turns));
    }

    [Fact]
    public async Task EachTaskThatStandsAloneHasItsOwnLine()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        var one = await AskAsync(page, agent.Id, "One.", 1, talk: false);
        await AnswerAsync(page, one, 2);
        var two = await AskAsync(page, agent.Id, "Two.", 3, talk: false);
        await AnswerAsync(page, two, 4, AgentTaskStatus.Failed);

        var items = (await LoadAsync(page)).Items;

        Assert.Equal([AgentLineView.KeyOf(two.Id), AgentLineView.KeyOf(one.Id)], items.Select(item => item.Key));
        Assert.Equal([LineVerdict.Failed, LineVerdict.Passed], items.Select(item => item.Verdict));
    }

    [Fact]
    public async Task CallsThatNoLineSpeaksForKeepTheirOwn()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        var owners = await AskAsync(page, agent.Id, "The owner's.", 1, source: AgentTaskSources.Manual, talk: false);
        await AnswerAsync(page, owners, 2);
        var clients = await AskAsync(page, agent.Id, "The client's.", 3, talk: false);
        await AnswerAsync(page, clients, 4);
        var list = await CallAsync(page, "agents", 5);
        var refused = await CallAsync(page, "agents", 6, clients.Id, AuditOutcome.Error);
        var looked = await CallAsync(page, "agents", 7, owners.Id);
        var hidden = await CallAsync(page, "agents", 8, clients.Id);

        var items = (await LoadAsync(page)).Items;
        Assert.Equal([refused, list, null, null], items.Select(item => item.CallId));
        Assert.Equal([AgentLineView.KeyOf(clients.Id), AgentLineView.KeyOf(owners.Id)], items.Skip(2).Select(item => item.Key));
        Assert.Contains(hidden, (await page.Lines.ForCallsAsync([hidden], _ct)).Keys);

        // Without the agent there is no work to show: its calls stand for themselves again.
        await page.H.Agents.DeleteAsync(agent.Id, _ct);
        Assert.Equal([hidden, looked, refused, list], (await LoadAsync(page)).Items.Select(item => item.CallId!.Value));
    }

    [Theory]
    [InlineData(AgentTaskSources.Manual)]
    [InlineData(AgentTaskSources.Schedule)]
    public async Task WorkAClientOnlyLookedAtIsOneLineToo(string source)
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        var task = await AskAsync(page, agent.Id, "Keep the flows current.", 1, source: source);
        Assert.Empty((await LoadAsync(page)).AtWork.Items);

        // Another agent's call, and one that failed, do not make it a client's.
        await page.Audit.AppendToolCallAsync(new AuditEntry(Minute(2), AuditCategory.Tool, "agent:other", "agents", null, null, 20, 400, AuditOutcome.Ok, null, 100, AgentTaskId: task.Id), null, _ct);
        await CallAsync(page, "agents", 2, task.Id, AuditOutcome.Error);
        Assert.Empty((await LoadAsync(page)).AtWork.Items);

        await CallAsync(page, "agents", 3, task.Id);
        await CallAsync(page, "agents", 4, task.Id);
        var open = await LoadAsync(page);
        Assert.Equal("h" + task.ThreadId, Assert.Single(open.AtWork.Items).Key);
        Assert.Equal(LineVerdict.Failed, Assert.Single(open.Items).Verdict);

        await AnswerAsync(page, task, 5);
        // Gone on with by its owner, it is still the same piece of work.
        await AnswerAsync(page, await AskAsync(page, agent.Id, "And the notes.", 6, task.ThreadId, source), 7);
        var ended = await LoadAsync(page);
        Assert.Empty(ended.AtWork.Items);
        Assert.Equal(["work", "agents"], Tools(ended));
    }

    [Fact]
    public async Task HiddenCallsLeaveThePageFullAndOlderWorkIsAnnounced()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        await CallAsync(page, "code_read", 1);
        await CallAsync(page, "code_grep", 2);
        var task = await AskAsync(page, agent.Id, "What is new?", 3);
        for (var i = 0; i < 10; i++)
        {
            await CallAsync(page, "agents", 4 + i, task.Id);
        }

        await AnswerAsync(page, task, 20);

        var all = await LoadAsync(page, limit: 3);
        Assert.Equal((false, 3), (all.HasOlder, all.Items.Count));
        var two = await LoadAsync(page, limit: 2);
        Assert.Equal(["work", "code_grep"], Tools(two));
        Assert.True(two.HasOlder);
    }

    [Fact]
    public async Task OnlyTheFirstFewArePinnedAboveEveryCall()
    {
        await using var page = await CreateAsync();
        for (var i = 0; i < LineService.MaxPinned + 2; i++)
        {
            var agent = await page.H.AgentAsync(_ct, AgentSamples.Settings(name: $"agent-{i}"));
            await AskAsync(page, agent.Id, $"Task {i}", i, talk: false);
        }

        var all = (await LoadAsync(page)).AtWork;
        Assert.Equal((LineService.MaxPinned, 2), (all.Items.Count, all.More));
        Assert.Equal("Task 0", all.Items[0].Intent);
        var family = (await LoadAsync(page, LineFilter.Agents)).AtWork;
        Assert.Equal((LineService.MaxPinned + 2, 0), (family.Items.Count, family.More));

        // The open line is among them, whatever its place.
        var watched = new WatchedLine(family.Items[^1].Key, true, family.Items[^1].AtUtc);
        Assert.Contains((await LoadAsync(page, watched: watched)).AtWork.Items, item => item.Key == watched.Key);
    }

    [Fact]
    public async Task WhatWaitsForTheOwnerIsAskedOnTheLineOfItsWork()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct, AgentSamples.Settings(name: "fixer"));
        var task = await AskAsync(page, agent.Id, "Fix it.", 1);
        var waiting = page.Approvals.RequestAsync(new AgentApprovalRequest(task.Id, agent.Id, "fixer", "file_write", "{\"path\":\"a.cs\"}", "Shop"), _ct);

        var held = await LoadAsync(page);
        Assert.Empty(held.Items);
        var line = Assert.Single(held.AtWork.Items);
        Assert.Equal((LineVerdict.Held, "h" + task.ThreadId), (line.Verdict, line.Key));
        Assert.StartsWith("Waits for you: ", line.Intent, StringComparison.Ordinal);
        // Where the work has no line, the request keeps its own.
        Assert.Equal(LineVerdict.Held, Assert.Single((await LoadAsync(page, LineFilter.Held)).Items).Verdict);

        Assert.True(await page.Approvals.DecideAsync(line.AgentCall!.Id, true, _ct));
        await waiting;
        Assert.Equal(LineVerdict.Running, Assert.Single((await LoadAsync(page)).AtWork.Items).Verdict);
    }

    [Fact]
    public async Task AnAgentsWaitingCommandIsAskedOnItsWorkAndAnotherOnesOnItsOwnLine()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct, AgentSamples.Settings(name: "fixer"));
        await AskAsync(page, agent.Id, "Fix it.", 1);
        page.Runs.Runs.Add(FakeCommandRuns.Run(3, CommandRunStatus.WaitingApproval, Minute(2)) with { Actor = "agent:fixer" });
        page.Runs.Runs.Add(FakeCommandRuns.Run(4, CommandRunStatus.WaitingApproval, Minute(3)) with { Actor = "agent:other" });

        var loaded = await LoadAsync(page);

        Assert.Empty(loaded.Items);
        Assert.Equal("r4", loaded.AtWork.Items[0].Key);
        var line = loaded.AtWork.Items[1];
        Assert.Equal(2, loaded.AtWork.Items.Count);
        Assert.Equal((LineVerdict.Held, 3L, "Waits for you: Check the tests"), (line.Verdict, line.HeldRun!.Id, line.Intent));
    }

    [Fact]
    public async Task AnOpenPinnedLineStaysPinnedAfterItsAnswer()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        var task = await AskAsync(page, agent.Id, "What is new?", 1);
        var line = Assert.Single((await LoadAsync(page)).AtWork.Items);
        await AnswerAsync(page, task, 2);

        var read = await LoadAsync(page, watched: new WatchedLine(line.Key, true, line.AtUtc));

        Assert.StartsWith("Done", Assert.Single(read.AtWork.Items).Work!.Doing, StringComparison.Ordinal);
        Assert.Empty(read.Items);
        Assert.Equal(["work"], Tools(await LoadAsync(page)));
    }

    [Fact]
    public async Task AnOpenLineAmongTheCallsStaysThereWhenItIsAskedMore()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        var first = await AskAsync(page, agent.Id, "What is new?", 1);
        await AnswerAsync(page, first, 2);
        await CallAsync(page, "code_read", 3);
        var line = (await LoadAsync(page)).Items[^1];
        var watched = new WatchedLine(line.Key, false, line.AtUtc);
        var second = await AskAsync(page, agent.Id, "And the tests?", 4, first.ThreadId);

        var asked = await LoadAsync(page, watched: watched);
        Assert.Equal(["code_read", "work"], Tools(asked));
        Assert.Empty(asked.AtWork.Items);
        Assert.Equal((true, 2, line.AtUtc), (asked.Items[1].Work!.Live, asked.Items[1].Work!.Turns, asked.Items[1].AtUtc));
        // It holds its place, but says when this turn began, not when the one before it ended.
        Assert.Equal(second.StartedUtc, asked.Items[1].WhenUtc);

        await AnswerAsync(page, second, 5);
        Assert.Equal(["code_read", "work"], Tools(await LoadAsync(page, watched: watched)));
        // Closed, it goes to where it ended.
        Assert.Equal(["work", "code_read"], Tools(await LoadAsync(page)));
    }

    [Fact]
    public async Task WorkIsListedByItsNewestTaskWithoutTheAnswer()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        var first = await AskAsync(page, agent.Id, "One.", 1);
        await AnswerAsync(page, first, 2);
        // The owner goes on in a client's conversation: it is still the client's piece of work.
        var second = await AskAsync(page, agent.Id, "Two.", 3, first.ThreadId, AgentTaskSources.Manual);
        var tasks = page.H.Tasks;

        Assert.Equal(second.Id, Assert.Single(await tasks.ListWorkAsync(new AgentWorkQuery(true, true, 10), _ct)).Id);
        Assert.Empty(await tasks.ListWorkAsync(new AgentWorkQuery(false, true, 10), _ct));

        await AnswerAsync(page, second, 4);
        var ended = Assert.Single(await tasks.ListWorkAsync(new AgentWorkQuery(false, true, 10), _ct));
        Assert.Equal((second.Id, null), (ended.Id, ended.Summary));
        Assert.Equal("All good.", (await tasks.GetAsync(second.Id, _ct))!.Summary);
        Assert.Empty(await tasks.ListWorkAsync(new AgentWorkQuery(true, false, 10), _ct));
    }

    [Fact]
    public async Task TheMigrationReadsTheTaskOfOlderCallsFromTheirAnswer()
    {
        await using var page = await CreateAsync();
        async Task<long> OldAsync(string tool, string answer, AuditOutcome outcome = AuditOutcome.Ok) => await page.Audit.AppendToolCallAsync(
            new AuditEntry(Minute(1), AuditCategory.Tool, "claude", tool, null, null, 20, 400, outcome, null, 100),
            new ToolPayload("{}", false, 2, answer, false, answer.Length),
            _ct);
        var run = await OldAsync("agents", "Task #442 for reader: done in 4 s.\nAnswer:\nTask #9");
        var list = await OldAsync("agents", "Agents, page 1 of 1 (3 in all):\nTask #5");
        var odd = await OldAsync("agents", "Task #x for reader");
        var failed = await OldAsync("agents", "Task #7 for reader", AuditOutcome.Error);
        var other = await OldAsync("code_read", "Task #8 in a file");
        var bare = await CallAsync(page, "agents", 2);

        await page.H.Db.UndoAuditAgentTaskMigrationAsync(_ct);
        await page.H.Db.CreateMigrator().MigrateAsync(_ct);

        var read = (await page.Audit.ListByIdsAsync([run, list, odd, failed, other, bare], _ct)).ToDictionary(row => row.Id, row => row.Entry.AgentTaskId);
        Assert.Equal(442, read[run]);
        Assert.All(new[] { list, odd, failed, other, bare }, id => Assert.Null(read[id]));
    }
}
