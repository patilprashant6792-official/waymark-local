using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Events;
using Waymark.Core.Security;
using Waymark.Core.Workspaces;
using Waymark.Tests.Support;

namespace Waymark.Tests.Security;

/// <summary>
/// The derived build-output folders (decision J8): scanned once per workspace, kept until the workspace or its build files change, empty for an unknown,
/// disabled or missing workspace, and carried by the access-rule cache into each workspace's rules.
/// </summary>
public sealed class BuildOutputFoldersTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempDirectory _temp = new();
    private readonly EventBus _events = new(NullLogger<EventBus>.Instance);
    private readonly WorkspaceOptions _options = WorkspaceOptions.FromConfiguration(new TestConfiguration());

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void TheFoldersAreScannedOnceAndThenServedFromMemory()
    {
        _temp.Write("api/pom.xml", "<project/>");
        _temp.Write("api/target/classes/A.class", "x");
        using var outputs = Create(Workspace(1, _temp.Root));

        var first = outputs.Get(1);
        _temp.Write("web/build.gradle", string.Empty);
        _temp.Write("web/build/libs/web.jar", "x");
        var second = outputs.Get(1);

        Assert.Equal(["api/target"], first);
        Assert.Same(first, second);
    }

    [Fact]
    public void InvalidateMakesTheNextLookupScanAgain()
    {
        _temp.Write("api/pom.xml", "<project/>");
        _temp.Write("api/target/classes/A.class", "x");
        using var outputs = Create(Workspace(1, _temp.Root));
        outputs.Get(1);

        _temp.Write("web/build.gradle", string.Empty);
        _temp.Write("web/build/libs/web.jar", "x");
        outputs.Invalidate(1);

        Assert.Equal(["api/target", "web/build"], outputs.Get(1));
    }

    [Fact]
    public async Task AWorkspaceChangeDropsOnlyThatWorkspacesEntry()
    {
        var second = Path.Combine(_temp.Root, "second");
        _temp.Write("first/pom.xml", "<project/>");
        _temp.Write("first/target/x.class", "x");
        _temp.Write("second/pom.xml", "<project/>");
        _temp.Write("second/target/x.class", "x");
        using var outputs = Create(Workspace(1, Path.Combine(_temp.Root, "first")), Workspace(2, second));
        var keptBefore = outputs.Get(2);
        outputs.Get(1);

        _temp.Write("first/out/x.class", "x");
        _temp.Write("first/App.iml", string.Empty);
        await _events.PublishAsync(new WorkspaceChanged(1, "first", WorkspaceChangeKind.Enabled));

        Assert.Equal(["out", "target"], outputs.Get(1));
        Assert.Same(keptBefore, outputs.Get(2));
    }

    [Fact]
    public void AnUnknownWorkspaceHasNone()
    {
        using var outputs = Create(Workspace(1, _temp.Root));

        Assert.Empty(outputs.Get(42));
    }

    [Fact]
    public void ADisabledWorkspaceIsNotScanned()
    {
        _temp.Write("pom.xml", "<project/>");
        _temp.Write("target/x.class", "x");
        using var outputs = Create(Workspace(1, _temp.Root) with { Enabled = false });

        Assert.Empty(outputs.Get(1));
    }

    [Fact]
    public void AWorkspaceWhoseFolderIsGoneHasNone()
    {
        using var outputs = Create(Workspace(1, Path.Combine(_temp.Root, "missing")));

        Assert.Empty(outputs.Get(1));
    }

    [Fact]
    public async Task AfterDisposeEventsNoLongerDropEntries()
    {
        _temp.Write("pom.xml", "<project/>");
        _temp.Write("target/x.class", "x");
        var outputs = Create(Workspace(1, _temp.Root));
        var before = outputs.Get(1);

        outputs.Dispose();
        await _events.PublishAsync(new WorkspaceChanged(1, "w", WorkspaceChangeKind.Enabled));

        Assert.Same(before, outputs.Get(1));
    }

    [Fact]
    public void ConstructorRefusesNulls()
    {
        var store = new InMemoryWorkspaceStore();

        Assert.Throws<ArgumentNullException>(() => new BuildOutputFolders(null!, _options, _events));
        Assert.Throws<ArgumentNullException>(() => new BuildOutputFolders(store, null!, _events));
        Assert.Throws<ArgumentNullException>(() => new BuildOutputFolders(store, _options, null!));
    }

    [Fact]
    public async Task TheAccessRuleCacheCarriesTheOutputFoldersIntoTheRules()
    {
        _temp.Write("pom.xml", "<project/>");
        _temp.Write("target/classes/A.class", "x");
        _temp.Write("target/generated-sources/annotations/B.java", "class B {}");
        using var outputs = Create(Workspace(1, _temp.Root));
        using var cache = new AccessRuleCache(new InMemoryAccessRuleStore(), _events, outputs);

        var rules = await cache.GetAsync(1, _ct);

        Assert.Equal(["target"], rules.OutputFolders);
        Assert.NotNull(rules.EvaluateOutput(["target", "classes", "A.class"]));
        Assert.Null(rules.EvaluateOutput(["target", "generated-sources", "annotations", "B.java"]));
        Assert.Null(rules.EvaluateOutput(["src", "main", "java", "A.java"]));
        Assert.Equal(["target"], rules.UnblocksOnly.OutputFolders);
    }

    [Fact]
    public async Task WithoutOutputFoldersTheCacheBuildsRulesWithNone()
    {
        _temp.Write("pom.xml", "<project/>");
        _temp.Write("target/classes/A.class", "x");
        using var cache = new AccessRuleCache(new InMemoryAccessRuleStore(), _events);

        var rules = await cache.GetAsync(1, _ct);

        Assert.Empty(rules.OutputFolders);
        Assert.Null(rules.EvaluateOutput(["target", "classes", "A.class"]));
    }

    private BuildOutputFolders Create(params Workspace[] workspaces) => new(new InMemoryWorkspaceStore(workspaces), _options, _events);

    private static Workspace Workspace(long id, string path) => new(id, "w" + id, path, true, DateTimeOffset.UnixEpoch, null);
}
