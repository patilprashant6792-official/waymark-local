using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Audit;
using Waymark.Core.Security;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Data;

/// <summary>The call facts kept on tool-call rows (hidden secrets, source, run) and the queries the Home line and Stats page read.</summary>
public sealed class AuditStoreCallFactsTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AuditStore NewStore(TestDatabase db) => new(db.Connections, db.Writes, NullLogger<AuditStore>.Instance);

    private static AuditEntry Call(
        string tool,
        DateTimeOffset? at = null,
        string? target = "ws",
        AuditOutcome outcome = AuditOutcome.Ok,
        int? tokens = 10,
        int? bytes = null,
        int? hiddenCount = null,
        string? hiddenKinds = null,
        string? source = null,
        long? runId = null) =>
        new(at ?? Now, AuditCategory.Tool, "claude", tool, target, null, 5, bytes, outcome, null, tokens, null, hiddenCount, hiddenKinds, source, runId);

    private static AuditEntry Ledger(string tool, string summary, DateTimeOffset? at = null) =>
        new(at ?? Now, AuditCategory.Config, "claude", ExposureLedger.Action, tool, summary, null, null, AuditOutcome.Ok, null);

    private static AuditEntry Decision(bool approve, DateTimeOffset? at = null) =>
        new(at ?? Now, AuditCategory.Approval, "owner", approve ? "command.approve" : "command.deny", "ws", "dotnet.test: dotnet test", null, null,
            approve ? AuditOutcome.Ok : AuditOutcome.Denied, null);

    [Fact]
    public async Task TheCallFactsComeBackFromEveryRead()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        var entry = Call("code_read", hiddenCount: 3, hiddenKinds: "github-token, jwt x2", source: "src/App.cs", runId: 42);

        var id = await store.AppendToolCallAsync(entry, null, _ct);

        Assert.Equal(entry, (await store.GetAsync(id, _ct))!.Entry);
        Assert.Equal(entry, (await store.QueryAsync(new AuditQuery(), _ct)).Single().Entry);
        Assert.Equal(entry, (await store.RedactionsAsync(Now.AddDays(-1), 10, _ct)).Single().Entry);
    }

    [Fact]
    public async Task RowsWithoutFactsKeepThemNull()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        await store.AppendAsync(Call("code_read"), _ct);

        var stored = (await store.QueryAsync(new AuditQuery(), _ct)).Single().Entry;

        Assert.Null(stored.RedactedCount);
        Assert.Null(stored.RedactedKinds);
        Assert.Null(stored.Source);
        Assert.Null(stored.RunId);
    }

    [Fact]
    public async Task RedactedOnlyKeepsTheCallsThatHidSecrets()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        await store.AppendBatchAsync([Call("code_read"), Call("cmd_project", hiddenCount: 1, hiddenKinds: "jwt"), Call("code_grep", hiddenCount: 0)], _ct);

        var query = new AuditQuery(RedactedOnly: true);
        var rows = await store.QueryAsync(query, _ct);

        Assert.Equal("cmd_project", Assert.Single(rows).Entry.Action);
        Assert.Equal(1, await store.CountAsync(query, _ct));
    }

    [Fact]
    public async Task ActionPrefixesKeepTheMatchingToolsAndTreatLikeCharactersAsText()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        await store.AppendBatchAsync([Call("code_read"), Call("cmd_project"), Call("pkg_find"), Call("codeXread"), Call("memory_save")], _ct);

        var rows = await store.QueryAsync(new AuditQuery(ActionPrefixes: ["code_", "pkg_", " "]), _ct);

        Assert.Equal(["pkg_find", "code_read"], rows.Select(r => r.Entry.Action));
        Assert.Equal(2, await store.CountAsync(new AuditQuery(ActionPrefixes: ["code_", "pkg_"]), _ct));
    }

    [Fact]
    public async Task TooManyActionPrefixesAreRefused()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var prefixes = Enumerable.Range(0, 11).Select(i => $"p{i}_").ToList();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => NewStore(db).QueryAsync(new AuditQuery(ActionPrefixes: prefixes), _ct));
    }

    [Fact]
    public async Task TheSearchTextAlsoMatchesTheSource()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        await store.AppendBatchAsync([Call("code_read", source: "src/Orders/Invoice.cs"), Call("code_read", source: "src/Other.cs")], _ct);

        var rows = await store.QueryAsync(new AuditQuery(Text: "invoice"), _ct);

        Assert.Equal("src/Orders/Invoice.cs", Assert.Single(rows).Entry.Source);
    }

    [Fact]
    public async Task UsageIsCountedPerFifteenMinuteSlot()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        var hour = new DateTimeOffset(2026, 3, 4, 5, 0, 0, TimeSpan.Zero);
        await store.AppendBatchAsync(
        [
            Call("a", hour.AddMinutes(1), tokens: 10),
            Call("b", hour.AddMinutes(14).AddSeconds(59), tokens: 5),
            Call("c", hour.AddMinutes(15), tokens: 7),
            Call("d", hour.AddMinutes(59), tokens: null, bytes: 8),
            Call("old", hour.AddDays(-2), tokens: 100),
        ], _ct);

        var slots = await store.UsageBySlotAsync(hour.AddHours(-1), _ct);

        Assert.Equal(
            [
                new UsageSlot(hour, new ToolUsage(2, 15)),
                new UsageSlot(hour.AddMinutes(15), new ToolUsage(1, 7)),
                new UsageSlot(hour.AddMinutes(45), new ToolUsage(1, 2)),
            ],
            slots);
    }

    [Fact]
    public async Task UsageByWorkspaceCountsRefusalsAndHiddenSecretsAndSkipsCallsWithoutAWorkspace()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        await store.AppendBatchAsync(
        [
            Call("code_read", target: "api", tokens: 100, hiddenCount: 2, hiddenKinds: "jwt x2"),
            Call("code_read", Now.AddMinutes(5), target: "api", tokens: 50, outcome: AuditOutcome.Denied),
            Call("code_read", target: "web", tokens: 500),
            Call("waymark_guide", target: null, tokens: 900),
            Call("code_read", Now.AddDays(-3), target: "old", tokens: 1),
        ], _ct);

        var rows = await store.UsageByTargetAsync(Now.AddDays(-1), 10, _ct);

        Assert.Equal(["web", "api"], rows.Select(r => r.Target));
        var api = rows[1];
        Assert.Equal(new ToolUsage(2, 150), api.Usage);
        Assert.Equal(1, api.Refused);
        Assert.Equal(2, api.Hidden);
        Assert.Equal(Now.AddMinutes(5), api.LastUtc);
    }

    [Fact]
    public async Task TheLargestCallIsTheOneThatSentTheMostTokens()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        Assert.Null(await store.LargestCallAsync(Now.AddDays(-1), _ct));

        await store.AppendBatchAsync([Call("small", tokens: 10), Call("estimated", tokens: null, bytes: 4000), Call("big", tokens: 900), Call("older", Now.AddDays(-2), tokens: 5000)], _ct);

        Assert.Equal("estimated", (await store.LargestCallAsync(Now.AddDays(-1), _ct))!.Entry.Action);
    }

    [Fact]
    public async Task DecisionsAreCountedFromTheOwnersApprovalsAndDenials()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        Assert.Equal(new DecisionCounts(0, 0), await store.DecisionCountsAsync(Now.AddDays(-1), _ct));

        await store.AppendBatchAsync([Decision(true), Decision(true), Decision(false), Decision(true, Now.AddDays(-2)), Call("command.approve")], _ct);

        Assert.Equal(new DecisionCounts(2, 1), await store.DecisionCountsAsync(Now.AddDays(-1), _ct));
    }

    [Fact]
    public async Task SourcesAreGroupedWithTheirWorkspacesTheMostUsedFirst()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        await store.AppendBatchAsync(
        [
            Call("pkg_find", target: "api", source: "nuget:Polly@8.4.0"),
            Call("pkg_expand", Now.AddMinutes(3), target: "web", source: "nuget:Polly@8.4.0"),
            Call("pkg_find", target: null, source: "nuget:Polly@8.4.0"),
            Call("pkg_find", target: "api", source: "npm:zod@3.0.0"),
            Call("pkg_search", target: "api"),
            Call("code_read", target: "api", source: "src/A.cs"),
            Call("pkg_find", Now.AddDays(-2), target: "api", source: "pypi:requests@2.0"),
        ], _ct);

        var rows = await store.SourcesAsync("pkg_", Now.AddDays(-1), 10, _ct);

        Assert.Equal(2, rows.Count);
        Assert.Equal(new SourceUsage("nuget:Polly@8.4.0", 3, Now.AddMinutes(3), ["api", "web"]), rows[0] with { Targets = rows[0].Targets.ToList() }, new SourceUsageComparer());
        Assert.Equal("npm:zod@3.0.0", rows[1].Source);
        Assert.Single(await store.SourcesAsync("pkg_", Now.AddDays(-1), 1, _ct));
    }

    [Fact]
    public async Task RedactionGroupsCountCallsAndTheOldLedgerRows()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        await store.AppendBatchAsync(
        [
            Call("code_read", target: "api", hiddenCount: 1, hiddenKinds: "jwt", source: "appsettings.json"),
            Call("code_read", Now.AddMinutes(2), target: "api", hiddenCount: 1, hiddenKinds: "jwt", source: "appsettings.json"),
            Call("code_read", target: "api"),
            Ledger("cmd_shell", "github-token x2"),
            Ledger("cmd_shell", "github-token x2", Now.AddDays(-5)),
        ], _ct);

        var groups = await store.RedactionGroupsAsync(Now.AddDays(-1), _ct);

        Assert.Equal(2, groups.Count);
        var call = Assert.Single(groups, g => g.Tool == "code_read");
        Assert.Equal(new RedactionGroup("jwt", "code_read", "api", "appsettings.json", 2, Now.AddMinutes(2)), call);
        var old = Assert.Single(groups, g => g.Tool == "cmd_shell");
        Assert.Equal(new RedactionGroup("github-token x2", "cmd_shell", null, null, 1, Now), old);
    }

    [Fact]
    public async Task TheRedactionListHoldsCallsAndOldLedgerRowsNewestFirst()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = NewStore(db);
        await store.AppendBatchAsync(
        [
            Ledger("cmd_shell", "jwt"),
            Call("code_read", hiddenCount: 1, hiddenKinds: "jwt"),
            Call("code_read"),
            new AuditEntry(Now, AuditCategory.Config, "owner", "setting.changed", "x", null, null, null, AuditOutcome.Ok, null),
        ], _ct);

        var rows = await store.RedactionsAsync(Now.AddDays(-1), 10, _ct);

        Assert.Equal([AuditCategory.Tool, AuditCategory.Config], rows.Select(r => r.Entry.Category));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.RedactionsAsync(Now, 0, _ct));
    }

    [Fact]
    public async Task MigrationTwentyNineAddsTheColumnsKeepsOldRowsAndDropsTheRetiredSettings()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);

        // Back to the shape of version 28, with a row and settings an older Waymark wrote, then migrate again as an existing database would.
        await db.UndoCallFactsMigrationAsync(_ct);
        await db.ExecuteAsync(
            "INSERT INTO audit_entries (ts_utc, category, actor, action, target, outcome) VALUES ('2026-03-04T05:06:07.000Z', 'tool', 'claude', 'code_read', 'ws', 'ok'); " +
            "INSERT INTO settings (scope_kind, scope_id, key, value_json, updated_utc) VALUES " +
            "('global', '', 'ui.dashboard_layout', '{}', '2026-01-01T00:00:00.000Z'), ('global', '', 'audit.payload_days', '7', '2026-01-01T00:00:00.000Z'), " +
            "('global', '', 'audit.payloads_enabled', 'false', '2026-01-01T00:00:00.000Z'), ('global', '', 'security.paused', 'false', '2026-01-01T00:00:00.000Z');",
            _ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal("security.paused", await db.ScalarTextAsync("SELECT group_concat(key) FROM settings", _ct));
        var old = (await NewStore(db).QueryAsync(new AuditQuery(), _ct)).Single().Entry;
        Assert.Equal("code_read", old.Action);
        Assert.Null(old.RedactedCount);
        Assert.Null(old.Source);
        Assert.Null(old.RunId);
    }

    private sealed class SourceUsageComparer : IEqualityComparer<SourceUsage>
    {
        public bool Equals(SourceUsage? x, SourceUsage? y) =>
            x is not null && y is not null && x.Source == y.Source && x.Calls == y.Calls && x.LastUtc == y.LastUtc && x.Targets.SequenceEqual(y.Targets);

        public int GetHashCode(SourceUsage obj) => obj.Source.GetHashCode(StringComparison.Ordinal);
    }
}
