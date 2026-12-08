using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Audit;
using Waymark.Core.Security;
using Waymark.Core.Workspaces;
using Waymark.Data.Stores;
using Waymark.Host.Ui;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

public sealed class StatsServiceTests
{
    private static readonly TimeZoneInfo India = TimeZoneInfo.CreateCustomTimeZone("test+0530", TimeSpan.FromMinutes(330), "test+0530", "test+0530");

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public void APeriodStartsAtLocalMidnight()
    {
        // 02:00 UTC is 07:30 in a +05:30 zone, so today began at 18:30 UTC the day before.
        var now = new DateTimeOffset(2026, 3, 4, 2, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateTimeOffset(2026, 3, 3, 18, 30, 0, TimeSpan.Zero), StatsService.SinceOf(StatsPeriod.Today, now, India));
        Assert.Equal(new DateTimeOffset(2026, 2, 25, 18, 30, 0, TimeSpan.Zero), StatsService.SinceOf(StatsPeriod.Week, now, India));
        Assert.Equal(new DateTimeOffset(2026, 2, 2, 18, 30, 0, TimeSpan.Zero), StatsService.SinceOf(StatsPeriod.Month, now, India));
    }

    [Fact]
    public void TodayHasTwentyFourLocalHoursAndHalfHourZonesLandInTheRightHour()
    {
        var now = new DateTimeOffset(2026, 3, 4, 2, 0, 0, TimeSpan.Zero);
        UsageSlot[] slots =
        [
            new(new DateTimeOffset(2026, 3, 3, 18, 30, 0, TimeSpan.Zero), new ToolUsage(1, 10)), // 00:00 local
            new(new DateTimeOffset(2026, 3, 3, 19, 15, 0, TimeSpan.Zero), new ToolUsage(2, 20)), // 00:45 local
            new(new DateTimeOffset(2026, 3, 4, 1, 45, 0, TimeSpan.Zero), new ToolUsage(3, 30)),  // 07:15 local
            new(new DateTimeOffset(2026, 3, 3, 18, 15, 0, TimeSpan.Zero), new ToolUsage(9, 90)), // yesterday 23:45 local
        ];

        var bars = StatsService.Fold(slots, StatsPeriod.Today, now, India);

        Assert.Equal(24, bars.Count);
        Assert.Equal(new ToolUsage(3, 30), bars[0].Usage);
        Assert.Equal(new ToolUsage(3, 30), bars[7].Usage);
        Assert.Equal(6, bars.Sum(b => b.Usage.Calls));
        Assert.Equal("00", bars[0].Label);
        Assert.Equal("23", bars[23].Label);
    }

    [Fact]
    public void APeriodOfDaysHasOneBarPerDayEndingToday()
    {
        var now = new DateTimeOffset(2026, 3, 4, 2, 0, 0, TimeSpan.Zero);
        UsageSlot[] slots =
        [
            new(new DateTimeOffset(2026, 3, 3, 19, 0, 0, TimeSpan.Zero), new ToolUsage(1, 5)),  // 4 March local, today
            new(new DateTimeOffset(2026, 2, 26, 5, 0, 0, TimeSpan.Zero), new ToolUsage(2, 7)),  // 26 February, the first day
            new(new DateTimeOffset(2026, 2, 20, 5, 0, 0, TimeSpan.Zero), new ToolUsage(4, 9)),  // before the period
        ];

        var week = StatsService.Fold(slots, StatsPeriod.Week, now, India);
        var month = StatsService.Fold(slots, StatsPeriod.Month, now, India);

        Assert.Equal(7, week.Count);
        Assert.Equal(new ToolUsage(2, 7), week[0].Usage);
        Assert.Equal(new ToolUsage(1, 5), week[^1].Usage);
        Assert.Equal(30, month.Count);
        Assert.Equal(7, month.Sum(b => b.Usage.Calls));
    }

    [Fact]
    public void KindsAreCountedPerCallAndAnUnfinishedCheckIsLeftOut()
    {
        RedactionGroup[] groups =
        [
            new("jwt x2, github-token", "code_read", "api", "a.json", 3, DateTimeOffset.UnixEpoch),
            new("github-token, " + SensitiveDataScanner.IncompleteKind, "cmd_shell", null, null, 1, DateTimeOffset.UnixEpoch),
        ];

        var kinds = StatsService.KindsOf(groups);

        Assert.Equal([new KindCount("jwt", 6), new KindCount("github-token", 4)], kinds);
    }

    [Fact]
    public void ReachCountsOnlyCallsThatHidASecretAndKeepsTheLatest()
    {
        var old = DateTimeOffset.UnixEpoch;
        RedactionGroup[] groups =
        [
            new("jwt x2", "code_read", "api", "a.json", 3, old.AddDays(1)),
            new("github-token", "cmd_shell", null, null, 1, old),
            new(SensitiveDataScanner.IncompleteKind, "code_read", "web", "big.log", 4, old.AddDays(5)),
        ];

        Assert.Equal(new SecretReach(4, old.AddDays(1)), StatsService.ReachOf(groups));
        Assert.Equal(new SecretReach(0, null), StatsService.ReachOf([]));
    }

    [Fact]
    public void SourcesAreGroupedByWhatWasReadOrTheToolAndRankedByHiddenSecrets()
    {
        var old = DateTimeOffset.UnixEpoch;
        RedactionGroup[] groups =
        [
            new("jwt", "code_read", "api", "appsettings.json", 2, old.AddDays(1)),
            new("jwt x3", "code_grep", "api", "appsettings.json", 1, old.AddDays(2)),
            new("github-token", "cmd_shell", null, null, 1, old),
            new(SensitiveDataScanner.IncompleteKind, "code_read", "web", "big.log", 4, old),
        ];

        var sources = StatsService.SourcesOf(groups, 5);

        Assert.Equal(2, sources.Count);
        Assert.Equal(new SecretSource("appsettings.json", "api", 3, 5, old.AddDays(2)), sources[0]);
        Assert.Equal(new SecretSource("cmd_shell", null, 1, 1, old), sources[1]);
    }

    [Fact]
    public void LedgerRowsComeFromCallsAndFromTheOldLedger()
    {
        var at = DateTimeOffset.UnixEpoch;
        var call = new StoredAuditEntry(5, new AuditEntry(at, AuditCategory.Tool, "claude", "code_read", "api", null, 1, 1, AuditOutcome.Ok, null, 1, null, 2, "jwt x2", "a.json", null));
        var old = new StoredAuditEntry(6, new AuditEntry(at, AuditCategory.Config, "claude", ExposureLedger.Action, "cmd_shell", "github-token", null, null, AuditOutcome.Ok, null));

        var fromCall = StatsService.LedgerRowOf(call);
        var fromOld = StatsService.LedgerRowOf(old);

        Assert.Equal(("code_read", "api", "a.json", 5L), (fromCall.Tool, fromCall.Workspace, fromCall.Source, fromCall.CallId!.Value));
        Assert.Equal([new RedactionFinding("jwt", 2)], fromCall.Findings);
        Assert.Equal(("cmd_shell", (string?)null, (long?)null), (fromOld.Tool, fromOld.Workspace, fromOld.CallId));
        Assert.Equal([new RedactionFinding("github-token", 1)], fromOld.Findings);
    }

    [Theory]
    [InlineData("nuget:Polly@8.4.0", "nuget", "Polly", "8.4.0")]
    [InlineData("npm:@tanstack/react-query@5.1.0", "npm", "@tanstack/react-query", "5.1.0")]
    [InlineData("pypi:requests@latest", "pypi", "requests", "latest")]
    [InlineData("maven:org.x:lib@1.2", "maven", "org.x:lib", "1.2")]
    [InlineData("maven:com.google.guava:guava@33.4.0-jre", "maven", "com.google.guava:guava", "33.4.0-jre")]
    [InlineData("maven:jdk@21.0.2", "maven", "jdk", "21.0.2")]
    public void PackageSourcesAreRead(string source, string ecosystem, string id, string version) =>
        Assert.Equal((ecosystem, id, version), StatsService.ParsePackage(source));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("src/A.cs")]
    [InlineData("nuget:Polly")]
    [InlineData("nuget:@")]
    [InlineData("nuget:Polly@")]
    [InlineData(":Polly@1")]
    public void AnythingElseIsNotAPackage(string? source) => Assert.Null(StatsService.ParsePackage(source));

    [Fact]
    public void PackagesAreGroupedByIdWithTheirVersionsAndWorkspaces()
    {
        var at = DateTimeOffset.UnixEpoch;
        SourceUsage[] sources =
        [
            new("nuget:Polly@8.4.0", 3, at.AddDays(1), ["api"]),
            new("nuget:polly@latest", 1, at.AddDays(2), ["web", "api"]),
            new("npm:zod@3.0.0", 5, at, []),
            new("src/A.cs", 9, at, []),
        ];

        var rows = StatsService.PackagesOf(sources);

        Assert.Equal(["zod", "Polly"], rows.Select(r => r.Id));
        var polly = rows[1];
        Assert.Equal(4, polly.Calls);
        Assert.Equal(["8.4.0", "latest"], polly.Versions);
        Assert.Equal(["api", "web"], polly.Workspaces);
        Assert.Equal(at.AddDays(2), polly.LastUtc);
    }

    [Fact]
    public async Task ASnapshotReadsEveryFigureForThePeriod()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var audit = new AuditStore(db.Connections, db.Writes, NullLogger<AuditStore>.Instance);
        var now = new DateTimeOffset(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);
        // The owner's time zone is fixed, so the test does not depend on the zone of the machine that runs it.
        var clock = new ZoneClock(now, TimeZoneInfo.Utc);
        await audit.AppendBatchAsync(
        [
            new AuditEntry(now.AddMinutes(-5), AuditCategory.Tool, "claude", "pkg_find", "api", null, 5, 10, AuditOutcome.Ok, null, 40, null, null, null, "nuget:Polly@8.4.0"),
            new AuditEntry(now.AddMinutes(-4), AuditCategory.Tool, "claude", "code_read", "api", null, 5, 10, AuditOutcome.Ok, null, 60, null, 1, "jwt", "a.json"),
            new AuditEntry(now.AddMinutes(-3), AuditCategory.Tool, "claude", "code_read", "gone", null, 5, 10, AuditOutcome.Denied, "blocked", 1),
            new AuditEntry(now.AddDays(-3), AuditCategory.Tool, "claude", "code_read", "api", null, 5, 10, AuditOutcome.Ok, null, 500),
        ], _ct);
        var runs = new FakeCommandRuns();
        runs.Runs.Add(FakeCommandRuns.Run(1, Waymark.Core.Commands.CommandRunStatus.WaitingApproval, now));
        var service = new StatsService(audit, runs, new FakeWorkspaceService(new Workspace(7, "API", "/api", true, now, null)), clock);

        var today = await service.LoadAsync(StatsPeriod.Today, _ct);
        var week = await service.LoadAsync(StatsPeriod.Week, _ct);

        Assert.Equal(new ToolUsage(3, 101), today.Usage);
        Assert.Equal(101, today.Bars.Sum(b => b.Usage.Tokens));
        Assert.Equal(1, today.SecretsHidden);
        Assert.Equal(1, today.SecretsHidden);
        Assert.Equal(new SecretReach(1, now.AddMinutes(-4)), today.Reach);
        Assert.Equal("code_read", Assert.Single(today.Ledger).Tool);
        Assert.Equal([("api", (long?)7), ("gone", (long?)null)], today.Workspaces.Select(w => (w.Name, w.WorkspaceId)));
        Assert.Equal("Polly", Assert.Single(today.Packages).Id);
        Assert.Equal(601, week.Usage.Tokens);
    }

    private sealed class ZoneClock(DateTimeOffset now, TimeZoneInfo zone) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => zone;
    }
}
