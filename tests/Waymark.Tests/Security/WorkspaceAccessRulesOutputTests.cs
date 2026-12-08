using Waymark.Core.Security;

namespace Waymark.Tests.Security;

public sealed class WorkspaceAccessRulesOutputTests
{
    private static readonly FileAccessPolicy Policy = new();

    private static AccessRule Unblock(string pattern) => new(1, 1, AccessRuleKind.UnblockFolder, pattern, true, string.Empty, DateTimeOffset.UnixEpoch);

    [Theory]
    [InlineData("svc/target/classes/A.class")]
    [InlineData("svc/target/app.jar")]
    [InlineData("SVC/Target/x.txt")]
    public void AFileUnderAnOutputFolderIsRefused(string path)
    {
        var rules = new WorkspaceAccessRules([], ["svc/target"]);

        Assert.Contains("'svc/target' is build output", Policy.Evaluate(path, rules), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("svc/target/generated-sources/annotations/A_.java")]
    [InlineData("svc/target/generated-test-sources/B.java")]
    [InlineData("svc/target/generated/C.java")]
    [InlineData("svc/target/waymark-folder-probe")]
    public void GeneratedCodeAndTheProbeStayOpen(string path) =>
        Assert.Null(new WorkspaceAccessRules([], ["svc/target"]).EvaluateOutput(path.Split('/')));

    [Fact]
    public void TheProbeIsOpenOnlyDirectlyInTheOutputFolder() =>
        Assert.NotNull(new WorkspaceAccessRules([], ["target"]).EvaluateOutput(["target", "classes", FileAccessPolicy.FolderProbeName]));

    [Fact]
    public void AnUnblockFolderRuleLiftsIt()
    {
        Assert.Null(new WorkspaceAccessRules([Unblock("svc/target")], ["svc/target"]).EvaluateOutput(["svc", "target", "a.txt"]));
        Assert.Null(new WorkspaceAccessRules([Unblock("target")], ["svc/target"]).EvaluateOutput(["svc", "target", "a.txt"]));
    }

    [Fact]
    public void UnblocksOnlyKeepsTheOutputFolders()
    {
        var rules = new WorkspaceAccessRules([new AccessRule(2, 1, AccessRuleKind.BlockFolder, "legacy", true, string.Empty, DateTimeOffset.UnixEpoch)], ["target"]);

        Assert.Equal(["target"], rules.UnblocksOnly.OutputFolders);
        Assert.NotNull(rules.UnblocksOnly.EvaluateOutput(["target", "x.jar"]));
    }

    [Fact]
    public void ARootOutputFolderDoesNotBlockANestedFolderOfTheSameName()
    {
        var rules = new WorkspaceAccessRules([], ["target"]);

        Assert.Null(Policy.Evaluate("src/main/java/com/acme/target/Target.java", rules));
        Assert.Null(Policy.Evaluate("README.md", rules));
    }

    [Fact]
    public void NoOutputFoldersBlockNothing() => Assert.Null(WorkspaceAccessRules.Empty.EvaluateOutput(["target", "a.jar"]));
}
