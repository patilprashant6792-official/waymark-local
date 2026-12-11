using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Code;
using Waymark.Core.Events;
using Waymark.Core.Security;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;
using Waymark.Data.Stores;
using Waymark.Modules.Code;
using Waymark.Modules.Code.Search;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>
/// code_callers with countOnly answers "how many call sites, and where" with one line per calling file and member; without it every call site
/// and the calls the method makes are listed as before.
/// </summary>
public sealed class CallersCountOnlyTests
{
    private const string Service = "src/Auth/RotationService.cs";
    private const string Controller = "src/Api/AuthController.cs";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task CallSitesAreCountedPerCallingFileAndMember()
    {
        await using var fixture = await Fixture.CreateAsync(_ct);

        var result = await fixture.Callers.CallersAsync("ws", Service, "Rotate", null, false, true, null, null, countOnly: true, _ct);

        var lines = result.ReplaceLineEndings("\n").Split('\n');
        Assert.Equal("# Callers of `RotationService.Rotate` (counts per calling member)", lines[0]);
        Assert.Contains("**Callers:** 5", lines[2], StringComparison.Ordinal);
        Assert.Contains("**Page:** 1 of 1", lines[2], StringComparison.Ordinal);
        Assert.Equal(
            [
                $"- `{Controller}` `AuthController.Logout`: 2",
                $"- `{Controller}` `AuthController.Refresh`: 1",
                $"- `{Service}` `RotationService.Issue`: 2",
            ],
            lines.Where(l => l.StartsWith("- ", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task NoCallSiteLinesAndNoOutgoingCallsAreListed()
    {
        await using var fixture = await Fixture.CreateAsync(_ct);

        var result = await fixture.Callers.CallersAsync("ws", Service, "Rotate", null, false, true, null, null, countOnly: true, _ct);

        Assert.DoesNotContain($"{Service}:25", result, StringComparison.Ordinal);
        Assert.DoesNotContain($"{Controller}:12", result, StringComparison.Ordinal);
        Assert.DoesNotContain("## Calls made by this method", result, StringComparison.Ordinal);
        Assert.DoesNotContain("sorted by the declared type of their receiver", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ZeroCallersSaysSo()
    {
        await using var fixture = await Fixture.CreateAsync(_ct);

        var result = await fixture.Callers.CallersAsync("ws", Service, "Issue", null, false, true, null, null, countOnly: true, _ct);

        Assert.Contains("**Callers:** 0", result, StringComparison.Ordinal);
        Assert.EndsWith("No callers found.", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManyCallingMembersArePagedByMember()
    {
        await using var fixture = await Fixture.CreateAsync(_ct);

        var first = await fixture.Callers.CallersAsync("ws", Service, "Rotate", null, false, true, 1, 1, countOnly: true, _ct);
        var last = await fixture.Callers.CallersAsync("ws", Service, "Rotate", null, false, true, 1, 3, countOnly: true, _ct);

        Assert.Contains("**Page:** 1 of 3 (1 per page)", first, StringComparison.Ordinal);
        Assert.Single(first.Split('\n'), l => l.StartsWith("- ", StringComparison.Ordinal));
        Assert.EndsWith("More callers: call again with page=2.", first, StringComparison.Ordinal);
        Assert.Contains("**Page:** 3 of 3 (1 per page)", last, StringComparison.Ordinal);
        Assert.Single(last.Split('\n'), l => l.StartsWith("- ", StringComparison.Ordinal));
        Assert.DoesNotContain("More callers", last, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallsInTestFoldersAreLeftOutOfTheCountsUnlessAskedFor()
    {
        await using var fixture = await Fixture.CreateAsync(_ct);

        var without = await fixture.Callers.CallersAsync("ws", Service, "Rotate", null, false, true, null, null, countOnly: true, _ct);
        var with = await fixture.Callers.CallersAsync("ws", Service, "Rotate", null, true, true, null, null, countOnly: true, _ct);

        Assert.Contains("1 calls in test folders are not listed", without, StringComparison.Ordinal);
        Assert.DoesNotContain("RotationServiceTests", without, StringComparison.Ordinal);
        Assert.Contains("**Callers:** 6", with, StringComparison.Ordinal);
        Assert.Contains("- `tests/Auth/RotationServiceTests.cs` `RotationServiceTests.Rotates`: 1", with, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutCountOnlyEveryCallSiteAndTheOutgoingCallsAreListedAsBefore()
    {
        await using var fixture = await Fixture.CreateAsync(_ct);

        var result = await fixture.Callers.CallersAsync("ws", Service, "Rotate", null, false, true, null, null, countOnly: false, _ct);

        Assert.StartsWith("# Callers of `RotationService.Rotate`\n", result.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains($"- `{Service}:25` `RotationService.Issue`", result, StringComparison.Ordinal);
        Assert.Contains($"- `{Controller}:12` `AuthController.Refresh`", result, StringComparison.Ordinal);
        Assert.Contains("## Calls made by this method", result, StringComparison.Ordinal);
        Assert.Contains("- line 15: `Revoke`", result, StringComparison.Ordinal);
    }

    /// <summary>A real code index over a throw-away database: a service whose Rotate is called from itself, from a controller and from a test.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TestDatabase _db;
        private readonly TempDirectory _folder;
        private readonly AccessRuleCache _cache;

        private Fixture(TestDatabase db, TempDirectory folder, AccessRuleCache cache, CodeCallersService callers)
        {
            _db = db;
            _folder = folder;
            _cache = cache;
            Callers = callers;
        }

        public CodeCallersService Callers { get; }

        public static async Task<Fixture> CreateAsync(CancellationToken ct)
        {
            var db = await TestDatabase.CreateAsync(ct);
            var folder = new TempDirectory();
            await db.ExecuteAsync("INSERT INTO workspaces (name, path, enabled, added_utc) VALUES ('ws', 'C:/ws', 1, '2026-01-01T00:00:00.000Z')", ct);
            var workspaceId = await db.ScalarLongAsync("SELECT id FROM workspaces WHERE name = 'ws'", ct);
            var index = new CodeIndexStore(db.Connections, db.Writes);
            foreach (var file in Files())
            {
                folder.Write(file.Stamp.RelativePath, "// indexed by the test\n");
                await index.ReplaceFileAsync(workspaceId, file, DateTimeOffset.UnixEpoch, ct);
            }

            var cache = new AccessRuleCache(new InMemoryAccessRuleStore(), new EventBus(NullLogger<EventBus>.Instance));
            var workspace = new Workspace(workspaceId, "ws", folder.Root, true, DateTimeOffset.UnixEpoch, null);
            var callers = new CodeCallersService(
                new PathGuard(new InMemoryWorkspaceStore(workspace), new FileAccessPolicy(), cache),
                index,
                new CodeSearchStore(db.Connections),
                new LanguageIndexers([new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration()))]),
                CodeSearchOptions.FromConfiguration(new TestConfiguration()),
                new ToolPipelineOptions(TimeSpan.FromSeconds(30), 100_000));
            return new Fixture(db, folder, cache, callers);
        }

        public async ValueTask DisposeAsync()
        {
            _cache.Dispose();
            _folder.Dispose();
            await _db.DisposeAsync();
        }

        private static CodeFileIndex[] Files() =>
        [
            new(
                new CodeFileStamp(Service, "hash1", 100, DateTimeOffset.UnixEpoch),
                40,
                "source",
                [],
                [new CodeTypeEntry(CodeTypeKind.Class, "RotationService", "Acme.Auth.RotationService", "Acme.Auth", null, "public", null, null, 1, 40)],
                [
                    new CodeMemberEntry(0, CodeMemberKind.Method, "Rotate", "Task Rotate(string refreshToken)", "Task", "public", null, null, 10, 20, null),
                    new CodeMemberEntry(0, CodeMemberKind.Method, "Issue", "Task Issue(string userId)", "Task", "public", null, null, 22, 30, null),
                ],
                [
                    new CodeCallSiteEntry("RotationService", "Rotate", "Revoke", null, 15),
                    new CodeCallSiteEntry("RotationService", "Issue", "Rotate", null, 25),
                    new CodeCallSiteEntry("RotationService", "Issue", "Rotate", "this", 27),
                ]),
            new(
                new CodeFileStamp(Controller, "hash2", 100, DateTimeOffset.UnixEpoch),
                40,
                "source",
                [],
                [new CodeTypeEntry(CodeTypeKind.Class, "AuthController", "Acme.Api.AuthController", "Acme.Api", null, "public", null, null, 1, 40)],
                [
                    new CodeMemberEntry(0, CodeMemberKind.Method, "Refresh", "Task Refresh()", "Task", "public", null, null, 10, 14, null),
                    new CodeMemberEntry(0, CodeMemberKind.Method, "Logout", "Task Logout()", "Task", "public", null, null, 16, 24, null),
                ],
                [
                    new CodeCallSiteEntry("AuthController", "Refresh", "Rotate", "tokens", 12),
                    new CodeCallSiteEntry("AuthController", "Logout", "Rotate", "tokens", 18),
                    new CodeCallSiteEntry("AuthController", "Logout", "Rotate", "tokens", 21),
                ]),
            new(
                new CodeFileStamp("tests/Auth/RotationServiceTests.cs", "hash3", 100, DateTimeOffset.UnixEpoch),
                20,
                "tests",
                [],
                [new CodeTypeEntry(CodeTypeKind.Class, "RotationServiceTests", "Acme.Tests.RotationServiceTests", "Acme.Tests", null, "public", null, null, 1, 20)],
                [new CodeMemberEntry(0, CodeMemberKind.Method, "Rotates", "Task Rotates()", "Task", "public", null, null, 5, 12, null)],
                [new CodeCallSiteEntry("RotationServiceTests", "Rotates", "Rotate", "service", 8)]),
        ];
    }
}
