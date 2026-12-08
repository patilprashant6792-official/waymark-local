using Waymark.Core.Workspaces;
using Waymark.Tests.Support;

namespace Waymark.Tests.Workspaces;

public sealed class WorkspaceScannerJavaTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly WorkspaceOptions _options = WorkspaceOptions.FromConfiguration(new TestConfiguration());

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task JavaProjectsSourcesAndOutputFoldersAreFound()
    {
        _temp.Write("maven/pom.xml", "<project/>");
        _temp.Write("maven/src/main/java/A.java", "class A {}");
        _temp.Write("maven/target/classes/A.class", "x");
        _temp.Write("maven/target/generated-sources/B.java", "class B {}");
        _temp.Write("gradle/settings.gradle.kts", string.Empty);
        _temp.Write("gradle/build.gradle.kts", string.Empty);
        _temp.Write("gradle/build/libs/x.jar", "x");
        _temp.Write("ide/App.iml", string.Empty);
        _temp.Write("ide/out/production/A.class", "x");
        _temp.Write("web/build/index.html", "x");
        _temp.Write("web/package.json", "{}");

        var metadata = await WorkspaceScanner.ScanAsync(_temp.Root, _options, TestContext.Current.CancellationToken);

        Assert.Equal([Path.Combine("gradle", "settings.gradle.kts"), Path.Combine("maven", "pom.xml")], metadata.JavaProjectFiles);
        Assert.Equal("gradle", metadata.JavaBuildTool);
        Assert.Equal(1, metadata.JavaSourceFiles);
        Assert.Equal(["gradle/build", "ide/out", "maven/target"], metadata.BuildOutputFolders);
    }

    [Fact]
    public async Task OutputFoldersAreNotWalked()
    {
        _temp.Write("pom.xml", "<project/>");
        _temp.Write("target/nested/pom.xml", "<project/>");

        var folders = await WorkspaceScanner.FindBuildOutputFoldersAsync(_temp.Root, _options, TestContext.Current.CancellationToken);
        var metadata = await WorkspaceScanner.ScanAsync(_temp.Root, _options, TestContext.Current.CancellationToken);

        Assert.Equal(["target"], folders);
        Assert.Equal(["pom.xml"], metadata.JavaProjectFiles);
    }

    [Fact]
    public async Task ABuildFolderWithoutABuildFileBesideItIsNotOutput()
    {
        _temp.Write("build/script.sh", "echo");
        _temp.Write("src/target/Target.java", "class Target {}");

        var folders = await WorkspaceScanner.FindBuildOutputFoldersAsync(_temp.Root, _options, TestContext.Current.CancellationToken);

        Assert.Empty(folders);
    }
}
