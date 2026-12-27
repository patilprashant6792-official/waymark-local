using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Audit;
using Waymark.Core.Commands;
using Waymark.Data.Stores;
using Waymark.Host.Ui;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

public sealed class LineServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed class Harness(TestDatabase db, AuditStore audit, FakeCommandRuns runs, FakeNoticeFeed notices, LineService lines) : IAsyncDisposable
    {
        public AuditStore Audit => audit;

        public FakeCommandRuns Runs => runs;

        public FakeNoticeFeed Notices => notices;

        public LineService Lines => lines;

        public ValueTask DisposeAsync() => db.DisposeAsync();
    }

    private async Task<Harness> CreateAsync()
    {
        var db = await TestDatabase.CreateAsync(_ct);
        var audit = new AuditStore(db.Connections, db.Writes, NullLogger<AuditStore>.Instance);
        var runs = new FakeCommandRuns();
        var notices = new FakeNoticeFeed();
        return new Harness(db, audit, runs, notices, new LineService(audit, runs, notices, new StepClock(Now)));
    }

    private static AuditEntry Call(string tool, int minutesAgo, AuditOutcome outcome = AuditOutcome.Ok, long? runId = null, int? hidden = null, string? source = null, string? error = null) =>
        new(Now.AddMinutes(-minutesAgo), AuditCategory.Tool, "claude", tool, "ws", null, 20, 400, outcome, error, 100, "why", hidden, hidden is null ? null : "jwt", source, runId);

    private static TerminalNotice Notice(long seq, int minutesAgo) =>
        new(7, 1, "api", TerminalNoticeKind.Crashed, "terminal api crashed (exit 1)", seq, Now.AddMinutes(-minutesAgo));

    [Fact]
    public async Task CallsAndNoticesAreMergedNewestFirstUnderAWaitingCommand()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendBatchAsync([Call("code_read", 10, source: "src/A.cs"), Call("cmd_project", 5)], _ct);
        h.Notices.Notices.Add(Notice(1, 7));
        h.Runs.Runs.Add(FakeCommandRuns.Run(3, CommandRunStatus.WaitingApproval, Now.AddMinutes(-1)));

        var page = await h.Lines.LoadAsync(LineFilter.All, 10, _ct);

        Assert.Equal(LineVerdict.Held, Assert.Single(page.AtWork.Items).Verdict);
        Assert.Equal([LineVerdict.Passed, LineVerdict.Notice, LineVerdict.Passed], page.Items.Select(i => i.Verdict));
        Assert.Equal(("A.cs", "why"), (page.Items[^1].Subject, page.Items[^1].What));
        Assert.Equal(("api", "terminal api crashed (exit 1)"), (page.Items[1].Subject, page.Items[1].What));
        Assert.Equal(1, page.HeldCount);
        Assert.False(page.HasOlder);
    }

    [Fact]
    public async Task AWaitingCommandShowsOnItsCallOnceTheCallHasReturned()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(FakeCommandRuns.Run(3, CommandRunStatus.WaitingApproval, Now.AddMinutes(-2)));
        await h.Audit.AppendAsync(Call("cmd_project", 1, runId: 3), _ct);

        var page = await h.Lines.LoadAsync(LineFilter.All, 10, _ct);

        Assert.Empty(page.Items);
        var line = Assert.Single(page.AtWork.Items);
        Assert.Equal(LineVerdict.Held, line.Verdict);
        Assert.NotNull(line.CallId);
        Assert.Equal(3, line.Run!.Id);
        Assert.Equal(TerminalView.ShortCommand(line.Run.CommandLine, 90), line.What);
    }

    [Fact]
    public async Task DecidedCommandsSayWhatTheOwnerDidAndOldRunsAreReadOneByOne()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(FakeCommandRuns.Run(1, CommandRunStatus.Succeeded, Now.AddMinutes(-9), decidedBy: "owner"));
        h.Runs.Runs.Add(FakeCommandRuns.Run(2, CommandRunStatus.Denied, Now.AddMinutes(-8), decidedBy: "owner"));
        h.Runs.Runs.Add(FakeCommandRuns.Run(4, CommandRunStatus.Failed, Now.AddMinutes(-7), exitCode: 2));
        await h.Audit.AppendBatchAsync([Call("cmd_project", 9, runId: 1), Call("cmd_project", 8, runId: 2), Call("cmd_project", 7, runId: 4), Call("cmd_project", 6, runId: 99)], _ct);

        var page = await h.Lines.LoadAsync(LineFilter.All, 10, _ct);

        Assert.Equal([LineVerdict.Passed, LineVerdict.Passed, LineVerdict.Denied, LineVerdict.Approved], page.Items.Select(i => i.Verdict));
        Assert.Equal("why · failed, exit 2", page.Items[1].What);
        Assert.Equal("denied by you, Claude is told", page.Items[2].What);
        Assert.Equal("approved by you, done · why", page.Items[3].What);
        Assert.Equal("why", page.Items[0].What);
        Assert.Null(page.Items[0].Run);
        Assert.Equal(1, h.Runs.Gets);
    }

    [Fact]
    public async Task RefusalsAndFailuresShowTheirReason()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendBatchAsync([Call("code_read", 2, AuditOutcome.Denied, error: "The file holds secrets."), Call("code_grep", 1, AuditOutcome.Error)], _ct);

        var page = await h.Lines.LoadAsync(LineFilter.All, 10, _ct);

        Assert.Equal((LineVerdict.Failed, "failed"), (page.Items[0].Verdict, page.Items[0].What));
        Assert.Equal((LineVerdict.Refused, "The file holds secrets."), (page.Items[1].Verdict, page.Items[1].What));
    }

    [Fact]
    public async Task ChosenCallsAreDrawnAsTheLineDrawsThem()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(FakeCommandRuns.Run(4, CommandRunStatus.Failed, Now.AddMinutes(-7), exitCode: 2));
        const string Input = "{\"relativeFilePath\":\"src/A.cs\"}";
        var read = await h.Audit.AppendToolCallAsync(Call("code_read", 9, source: "src/A.cs") with { Purpose = null }, new ToolPayload(Input, false, Input.Length, "text", false, 4), _ct);
        await h.Audit.AppendToolCallAsync(Call("code_grep", 8), null, _ct);
        var run = await h.Audit.AppendToolCallAsync(Call("cmd_project", 7, runId: 4), null, _ct);

        var lines = await h.Lines.ForCallsAsync([read, run, run, 9_999], _ct);

        Assert.Equal(new[] { read, run }.Order(), lines.Keys.Order());
        Assert.Equal(("code_read", read), (lines[read].Tool, lines[read].CallId));
        Assert.Contains("A.cs", lines[read].Intent, StringComparison.Ordinal);
        Assert.Equal(4, lines[run].Run!.Id);
        Assert.Null(lines[run].Intent);
        var line = (await h.Lines.LoadAsync(LineFilter.Code, 10, _ct)).Items.Single(item => item.CallId == read);
        Assert.Equal((line.Key, line.What, line.Intent, line.Result), (lines[read].Key, lines[read].What, lines[read].Intent, lines[read].Result));
    }

    [Fact]
    public async Task ManyChosenCallsAreReadInParts()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendBatchAsync([.. Enumerable.Range(0, 620).Select(_ => Call("code_read", 1))], _ct);
        var ids = (await h.Audit.QueryAsync(new AuditQuery(AuditCategory.Tool, Limit: 500), _ct)).Select(call => call.Id).ToList();
        var all = Enumerable.Range(0, 620).Select(i => ids[0] - i).ToList();

        Assert.Equal(620, (await h.Lines.ForCallsAsync(all, _ct)).Count);
        Assert.Empty(await h.Lines.ForCallsAsync([], _ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => h.Audit.ListByIdsAsync(all, _ct));
        Assert.Empty(await h.Audit.ListByIdsAsync([], _ct));
    }
    [Fact]
    public async Task TheFiltersKeepTheirLines()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendBatchAsync(
        [
            Call("waymark_guide", 10),
            Call("code_read", 9),
            Call("file_write", 8),
            Call("folder_create", 8),
            Call("cmd_git", 7),
            Call("pkg_find", 6),
            Call("memory_save", 5),
            Call("code_grep", 4, AuditOutcome.Denied, error: "blocked"),
            Call("cmd_terminal", 3, hidden: 2),
        ], _ct);
        h.Notices.Notices.Add(Notice(1, 2));
        h.Runs.Runs.Add(FakeCommandRuns.Run(5, CommandRunStatus.WaitingApproval, Now.AddMinutes(-1)));

        async Task<string[]> Tools(LineFilter filter) => await h.Lines.LoadAsync(filter, 20, _ct) is var page ? [.. page.AtWork.Items.Concat(page.Items).Select(i => i.Tool)] : [];

        Assert.Equal(["code_grep", "code_read"], await Tools(LineFilter.Code));
        Assert.Equal(["folder_create", "file_write"], await Tools(LineFilter.Files));
        Assert.Equal(["waymark_guide"], await Tools(LineFilter.Guide));
        Assert.Equal(["dotnet.test", "cmd_terminal", "cmd_git"], await Tools(LineFilter.Commands));
        Assert.Equal(["pkg_find"], await Tools(LineFilter.Packages));
        Assert.Equal(["memory_save"], await Tools(LineFilter.Memory));
        Assert.Equal(["code_grep"], await Tools(LineFilter.Refused));
        Assert.Equal(["cmd_terminal"], await Tools(LineFilter.Secrets));
        Assert.Equal([string.Empty], await Tools(LineFilter.Notices));
        Assert.Equal(["dotnet.test"], await Tools(LineFilter.Held));
    }

    [Fact]
    public async Task HeldShowsTheCallThatAskedOnceItHasReturned()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(FakeCommandRuns.Run(5, CommandRunStatus.WaitingApproval, Now.AddMinutes(-3)));
        h.Runs.Runs.Add(FakeCommandRuns.Run(6, CommandRunStatus.WaitingApproval, Now.AddMinutes(-1)));
        await h.Audit.AppendBatchAsync([Call("cmd_project", 2, runId: 5), Call("code_read", 1)], _ct);

        var page = await h.Lines.LoadAsync(LineFilter.Held, 20, _ct);

        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, item => Assert.Equal(LineVerdict.Held, item.Verdict));
        Assert.Equal("r6", page.Items[0].Key);
        Assert.Equal(5, page.Items[1].Run!.Id);
        Assert.NotNull(page.Items[1].CallId);
    }

    [Fact]
    public async Task APageSaysWhenOlderCallsExistAndNoticesStartAtTheOldestCallShown()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendBatchAsync([Call("a", 30), Call("b", 20), Call("c", 10)], _ct);
        h.Notices.Notices.Add(Notice(1, 25));

        var page = await h.Lines.LoadAsync(LineFilter.All, 2, _ct);

        Assert.True(page.HasOlder);
        Assert.Equal(["c", "b"], page.Items.Select(i => i.Tool));
        Assert.Equal(Now.AddMinutes(-20), h.Notices.AskedSince);
    }

    [Fact]
    public async Task WithoutOlderCallsNoticesOfTheLastDayAreShown()
    {
        await using var h = await CreateAsync();

        await h.Lines.LoadAsync(LineFilter.All, 10, _ct);

        Assert.Equal(Now - LineService.NoticeWindow, h.Notices.AskedSince);
    }

    [Fact]
    public async Task HiddenSecretsAndTokensComeFromTheCallRow()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendAsync(Call("cmd_terminal", 1, hidden: 2), _ct);
        await h.Audit.AppendAsync(new AuditEntry(Now, AuditCategory.Tool, "claude", "old_call", null, null, null, 9, AuditOutcome.Ok, null), _ct);

        var page = await h.Lines.LoadAsync(LineFilter.All, 10, _ct);

        Assert.Equal((0, 3), (page.Items[0].Hidden, page.Items[0].Tokens!.Value));
        Assert.Equal("3 tokens", page.Items[0].What);
        Assert.Equal("why", page.Items[1].What);
        Assert.Equal((2, "jwt", 100), (page.Items[1].Hidden, page.Items[1].HiddenKinds, page.Items[1].Tokens!.Value));
    }

    [Fact]
    public async Task TheActionOfAKeptInputNamesTheOperation()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendToolCallAsync(Call("cmd_project", 2), new ToolPayload("{\"action\":\"build\"}", false, 18, "ok", false, 2), _ct);
        await h.Audit.AppendToolCallAsync(Call("code_read", 1), new ToolPayload("{\"workspace\":\"ws\"}", false, 16, "ok", false, 2), _ct);

        var page = await h.Lines.LoadAsync(LineFilter.All, 10, _ct);

        Assert.Equal(["code_read", "cmd_project build"], page.Items.Select(i => LineService.ToolLabel(i.Tool, i.Operation)));
    }

    [Theory]
    [InlineData("nuget:Dapper@2.1.35", "Dapper 2.1.35")]
    [InlineData("npm:@scope/pkg@latest", "@scope/pkg")]
    [InlineData("src/Orders/OrderService.cs", "OrderService.cs")]
    [InlineData("src/Orders/", "Orders")]
    public void TheSubjectOfASourceIsItsShortName(string source, string subject) =>
        Assert.Equal(subject, LineService.SubjectOf(source, null, "ws"));

    [Fact]
    public void WithoutASourceTheSubjectIsTheRunsWorkspaceOrTheTarget()
    {
        Assert.Equal("ws", LineService.SubjectOf(null, null, "ws"));
        Assert.Equal(string.Empty, LineService.SubjectOf(null, null, null));
        Assert.Equal("this computer", LineService.SubjectOf(null, FakeCommandRuns.Run(1, CommandRunStatus.Running, Now) with { WorkspaceId = null }, "ws"));
    }

    [Fact]
    public void TheWordsAfterTheSubjectPreferTheReason()
    {
        var timedOut = FakeCommandRuns.Run(1, CommandRunStatus.TimedOut, Now);
        var running = FakeCommandRuns.Run(2, CommandRunStatus.Running, Now, decidedBy: "owner");

        Assert.Equal("build the app", LineService.WhatOf(LineVerdict.Passed, null, "build the app", null, 40));
        Assert.Equal("build the app · timed out", LineService.WhatOf(LineVerdict.Passed, null, "build the app", timedOut, 40));
        Assert.Equal("approved by you, running", LineService.WhatOf(LineVerdict.Approved, null, null, running, null));
        Assert.Equal("1,200 tokens", LineService.WhatOf(LineVerdict.Passed, null, "  ", null, 1200));
        Assert.Equal("done", LineService.WhatOf(LineVerdict.Passed, null, null, null, 0));
        Assert.Equal("blocked", LineService.WhatOf(LineVerdict.Refused, "blocked", "why", null, 10));
        Assert.Equal("refused", LineService.WhatOf(LineVerdict.Refused, null, "why", null, 10));
    }

    [Theory]
    [InlineData("memory_save", null, "memory_save")]
    [InlineData("cmd_project", " run ", "cmd_project run")]
    [InlineData("cmd_git", "", "cmd_git")]
    public void TheToolLabelAddsTheOperation(string tool, string? operation, string label) =>
        Assert.Equal(label, LineService.ToolLabel(tool, operation));

    [Theory]
    [InlineData(0)]
    [InlineData(LineService.MaxLimit + 1)]
    public async Task ALimitOutsideTheRangeIsRefused(int limit)
    {
        await using var h = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => h.Lines.LoadAsync(LineFilter.All, limit, _ct));
    }
}
