using Waymark.Core.Security;
using Waymark.Host.Security;

namespace Waymark.Tests.Security;

/// <summary>Which rule the Access page's Unblock button adds for a blocked entry, if any.</summary>
public sealed class AccessBrowserUnblockTests
{
    private static readonly FileAccessPolicy Policy = new();

    // UnblockWith reads only the policy and the rules it is given; the stores are never touched.
    private static readonly AccessBrowser Browser = new(null!, null!, Policy);

    private static AccessRule Rule(AccessRuleKind kind, string pattern) => new(1, 1, kind, pattern, true, string.Empty, DateTimeOffset.UnixEpoch);

    [Fact]
    public void AFileBlockedByAWordGetsAPathUnblock()
    {
        Assert.Equal(AccessRuleKind.UnblockPath, Browser.UnblockWith("src/auth/credential_manager.py", "credential_manager.py", isFolder: false, WorkspaceAccessRules.Empty));
    }

    [Fact]
    public void ASecretFileTypeGetsAPathUnblock()
    {
        Assert.Equal(AccessRuleKind.UnblockPath, Browser.UnblockWith("config/appsettings.json", "appsettings.json", isFolder: false, WorkspaceAccessRules.Empty));
    }

    [Fact]
    public void AFolderBlockedOnlyByItsBuiltInNameKeepsTheNarrowerFolderUnblock()
    {
        Assert.Equal(AccessRuleKind.UnblockFolder, Browser.UnblockWith("src/packages", "packages", isFolder: true, WorkspaceAccessRules.Empty));
    }

    [Fact]
    public void AFolderBlockedByAWordGetsAPathUnblock()
    {
        Assert.Equal(AccessRuleKind.UnblockPath, Browser.UnblockWith("src/credentials", "credentials", isFolder: true, WorkspaceAccessRules.Empty));
    }

    [Fact]
    public void ANamedFolderInsideABlockedFolderGetsAPathUnblock()
    {
        Assert.Equal(AccessRuleKind.UnblockPath, Browser.UnblockWith("secrets/packages", "packages", isFolder: true, WorkspaceAccessRules.Empty));
    }

    [Theory]
    [InlineData(".git/config", "config", false)]
    [InlineData(".git", ".git", true)]
    [InlineData("src/.ssh/id_rsa", "id_rsa", false)]
    public void GitAndSshOfferNoUnblock(string relative, string name, bool isFolder)
    {
        Assert.Null(Browser.UnblockWith(relative, name, isFolder, WorkspaceAccessRules.Empty));
    }

    [Fact]
    public void AnEntryBlockedByTheOwnersOwnRuleOffersNoUnblock()
    {
        var rules = new WorkspaceAccessRules([Rule(AccessRuleKind.BlockFolder, "legacy")]);

        Assert.Null(Browser.UnblockWith("legacy/credential_manager.py", "credential_manager.py", isFolder: false, rules));
    }

    [Fact]
    public void TheEntryKnowsWhetherItCanBeUnblocked()
    {
        Assert.True(new AccessEntry("a", "a", false, false, "x", AccessRuleKind.UnblockPath).CanUnblock);
        Assert.False(new AccessEntry("a", "a", false, false, "x").CanUnblock);
    }
}
