using Waymark.Core.Security;
using Waymark.Modules.Code;
using Waymark.Modules.Code.Scheduling;
using Waymark.Tests.Replace;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>The code index walks into blocked folders only to reach a path the owner unblocked, and indexes nothing else there.</summary>
public sealed class UnblockedPathIndexingTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly FileAccessPolicy _policy = new();
    private readonly LanguageIndexers _languages = new([new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration()))]);

    public void Dispose() => _workspace.Dispose();

    private List<string> Indexed(WorkspaceAccessRules rules) =>
        CodeFileWalker.Enumerate(_workspace.Root, null, _policy, rules.UnblocksOnly, 1000, _languages, TestContext.Current.CancellationToken)
            .Files.Select(file => file.RelativePath).Order(StringComparer.Ordinal).ToList();

    private void Write(string relative) => _workspace.Write(relative, System.Text.Encoding.UTF8.GetBytes("class A { }\n"));

    [Fact]
    public void AnUnblockedFileInsideAWordBlockedFolderIsIndexedAndItsSiblingsAreNot()
    {
        Write("src/App.cs");
        Write("src/Credentials/CredentialManager.cs");
        Write("src/Credentials/Other.cs");
        var rules = new WorkspaceAccessRules([new AccessRule(1, 1, AccessRuleKind.UnblockPath, "src/Credentials/CredentialManager.cs", true, string.Empty, DateTimeOffset.UnixEpoch)]);

        Assert.Equal(["src/App.cs"], Indexed(WorkspaceAccessRules.Empty));
        Assert.Equal(["src/App.cs", "src/Credentials/CredentialManager.cs"], Indexed(rules));
    }

    [Fact]
    public void AnUnblockedFolderIsIndexedWhole()
    {
        Write("node_modules/lib/A.cs");
        Write("node_modules/lib/deep/B.cs");
        Write("node_modules/other/C.cs");
        var rules = new WorkspaceAccessRules([new AccessRule(1, 1, AccessRuleKind.UnblockPath, "node_modules/lib", true, string.Empty, DateTimeOffset.UnixEpoch)]);

        Assert.Equal(["node_modules/lib/A.cs", "node_modules/lib/deep/B.cs"], Indexed(rules));
    }
}
