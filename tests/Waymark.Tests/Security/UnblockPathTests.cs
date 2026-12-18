using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>An UnblockPath rule opens one file or folder past every built-in block, but never .git or .ssh, and never past the owner's own block rules.</summary>
public sealed class UnblockPathTests
{
    private readonly FileAccessPolicy _policy = new();

    private static AccessRule Rule(AccessRuleKind kind, string pattern, bool enabled = true) =>
        new(1, 1, kind, pattern, enabled, string.Empty, DateTimeOffset.UnixEpoch);

    private static WorkspaceAccessRules Unblock(params string[] paths) =>
        new(paths.Select(path => Rule(AccessRuleKind.UnblockPath, path)));

    private static string[] Segments(string path) => path.Split('/');

    [Fact]
    public void AFileBlockedByASensitiveWordOpensWhenUnblocked()
    {
        const string Path = "src/auth/credential_manager.py";
        Assert.Contains("'credential'", _policy.Evaluate(Path), StringComparison.Ordinal);

        Assert.Null(_policy.Evaluate(Path, Unblock(Path)));
    }

    [Fact]
    public void OnlyThatFileOpensNotItsSiblings()
    {
        var rules = Unblock("src/auth/credential_manager.py");

        Assert.NotNull(_policy.Evaluate("src/auth/credential_store.py", rules));
        Assert.NotNull(_policy.Evaluate("src/auth/credential_manager.py.bak", rules));
        Assert.NotNull(_policy.Evaluate("other/src/auth/credential_manager.py", rules));
    }

    [Theory]
    [InlineData("src/credentials/a.py", true)]
    [InlineData("src/credentials/deep/b.txt", true)]
    [InlineData("src/credentials/.env", true)]
    [InlineData("src/credentialsx/a.py", false)]
    [InlineData("src/credential/a.py", false)]
    public void AFolderOpensEverythingUnderItByWholeSegments(string path, bool allowed)
    {
        Assert.Equal(allowed, _policy.Evaluate(path, Unblock("src/credentials")) is null);
    }

    [Theory]
    [InlineData("config/appsettings.Production.json")]
    [InlineData("certs/server.pem")]
    [InlineData("data/app.sqlite")]
    [InlineData(".env")]
    [InlineData("tools/payload.bin")]
    [InlineData("node_modules/lib/index.js")]
    [InlineData("logs/today.log")]
    public void EveryOtherBuiltInBlockIsLiftedForThatPath(string path)
    {
        Assert.NotNull(_policy.Evaluate(path));

        Assert.Null(_policy.Evaluate(path, Unblock(path)));
    }

    [Fact]
    public void BuildOutputIsLiftedForThatPath()
    {
        var blocked = new WorkspaceAccessRules([], ["target"]);
        var open = new WorkspaceAccessRules([Rule(AccessRuleKind.UnblockPath, "target/report.txt")], ["target"]);

        Assert.Contains("build output", _policy.Evaluate("target/report.txt", blocked), StringComparison.Ordinal);
        Assert.Null(_policy.Evaluate("target/report.txt", open));
        Assert.NotNull(_policy.Evaluate("target/other.txt", open));
    }

    [Fact]
    public void MatchingIgnoresLetterCase()
    {
        Assert.Null(_policy.Evaluate("SRC/Auth/Credential_Manager.py", Unblock("src/auth/credential_manager.py")));
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".ssh/id_ed25519")]
    [InlineData("src/.git/hooks/pre-commit")]
    public void GitAndSshStayLockedEvenUnderAnUnblockedFolderOrAStoredRule(string path)
    {
        var rules = Unblock("src", ".git", ".ssh", path);

        Assert.Contains("cannot be unblocked", _policy.Evaluate(path, rules), StringComparison.Ordinal);
    }

    [Fact]
    public void TheOwnersBlockRulesStillWin()
    {
        var rules = new WorkspaceAccessRules([
            Rule(AccessRuleKind.UnblockPath, "legacy/credential_manager.py"),
            Rule(AccessRuleKind.BlockFolder, "legacy"),
        ]);

        Assert.Contains("workspace rule", _policy.Evaluate("legacy/credential_manager.py", rules), StringComparison.Ordinal);
    }

    [Fact]
    public void ADisabledRuleOpensNothing()
    {
        var rules = new WorkspaceAccessRules([Rule(AccessRuleKind.UnblockPath, "src/auth/credential_manager.py", enabled: false)]);

        Assert.NotNull(_policy.Evaluate("src/auth/credential_manager.py", rules));
    }

    // A folder blocked by its name (logs) is not entered at all by default; with the word rule, walkers already enter and judge each file.
    [Fact]
    public void WalkersMayEnterTheFoldersAboveAnUnblockedFileAndOnlyThatFileOpens()
    {
        var rules = Unblock("logs/tools/manager.py");

        Assert.NotNull(_policy.EvaluateWalkFolder("logs", WorkspaceAccessRules.Empty));
        Assert.Null(_policy.EvaluateWalkFolder("logs", rules));
        Assert.Null(_policy.EvaluateWalkFolder("logs/tools", rules));
        Assert.Null(_policy.Evaluate("logs/tools/manager.py", rules));
        Assert.NotNull(_policy.Evaluate("logs/tools/other.py", rules));
        Assert.NotNull(_policy.Evaluate("logs/today.txt", rules));
        Assert.NotNull(_policy.EvaluateWalkFolder("logs/archive", rules));
        Assert.NotNull(_policy.EvaluateWalkFolder("logs/tools/nested", rules));
    }

    [Fact]
    public void WalkersStillNeverEnterGitOrSsh()
    {
        var rules = Unblock(".git/hooks/pre-commit", ".ssh/config");

        Assert.NotNull(_policy.EvaluateWalkFolder(".git", rules));
        Assert.NotNull(_policy.EvaluateWalkFolder(".git/hooks", rules));
        Assert.NotNull(_policy.EvaluateWalkFolder(".ssh", rules));
    }

    [Fact]
    public void TheIndexSeesUnblockedPathsButNotTheOwnersBlocks()
    {
        var rules = new WorkspaceAccessRules([
            Rule(AccessRuleKind.UnblockPath, "src/auth/credential_manager.py"),
            Rule(AccessRuleKind.BlockFolder, "Legacy"),
        ]);

        Assert.Null(_policy.Evaluate("src/auth/credential_manager.py", rules.UnblocksOnly));
        Assert.Null(rules.UnblocksOnly.EvaluateBlocks(Segments("Legacy/a.cs")));
    }

    [Fact]
    public void UnblocksOnlyIsTheSameObjectWhenEveryRuleUnblocks()
    {
        var rules = new WorkspaceAccessRules([Rule(AccessRuleKind.UnblockPath, "a.py"), Rule(AccessRuleKind.UnblockFolder, "packages")]);

        Assert.Same(rules, rules.UnblocksOnly);
    }

    [Theory]
    [InlineData("src/credentials/a.py", true)]
    [InlineData("src/credentials", true)]
    [InlineData("src", false)]
    [InlineData("src/cred", false)]
    public void UnblocksPathMatchesThePathAndEverythingBelowIt(string path, bool expected)
    {
        Assert.Equal(expected, Unblock("src/credentials").UnblocksPath(Segments(path)));
    }

    [Theory]
    [InlineData("src", true)]
    [InlineData("src/credentials", true)]
    [InlineData("src/credentials/manager.py", false)]
    [InlineData("lib", false)]
    [InlineData("src/cred", false)]
    public void LeadsToUnblockedPathIsTrueOnlyForFoldersAboveIt(string folder, bool expected)
    {
        Assert.Equal(expected, Unblock("src/credentials/manager.py").LeadsToUnblockedPath(Segments(folder)));
    }

    [Fact]
    public void WithUnblockedPathAddsOneRuleAndLeavesTheOriginalAlone()
    {
        var original = new WorkspaceAccessRules([Rule(AccessRuleKind.BlockKeyword, "legacy")], ["target"]);

        var widened = original.WithUnblockedPath("src/auth/credential_manager.py");

        Assert.Null(_policy.Evaluate("src/auth/credential_manager.py", widened));
        Assert.NotNull(_policy.Evaluate("src/auth/credential_manager.py", original));
        Assert.NotNull(_policy.Evaluate("legacy/a.cs", widened));
        Assert.Equal(["target"], widened.OutputFolders);
        Assert.Throws<ArgumentException>(() => original.WithUnblockedPath(" "));
    }

    [Fact]
    public void NullArgumentsAreRefused()
    {
        Assert.Throws<ArgumentNullException>(() => WorkspaceAccessRules.Empty.UnblocksPath(null!));
        Assert.Throws<ArgumentNullException>(() => WorkspaceAccessRules.Empty.LeadsToUnblockedPath(null!));
        Assert.Throws<ArgumentNullException>(() => _policy.EvaluateWalkFolder("src", null!));
    }

    [Theory]
    [InlineData(" src\\auth\\credential_manager.py ", "src/auth/credential_manager.py")]
    [InlineData("/config/appsettings.json/", "config/appsettings.json")]
    [InlineData("docs/notes (old)+v2@x.md", "docs/notes (old)+v2@x.md")]
    [InlineData("src // credentials", "src/credentials")]
    public void ValidPathIsAcceptedAndNormalised(string pattern, string expected)
    {
        Assert.True(AccessRuleRules.TryNormalize(AccessRuleKind.UnblockPath, pattern, out var normalized, out var error), error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("", "Enter a pattern.")]
    [InlineData("/", "Enter the path")]
    [InlineData("src/../secret.txt", "not allowed")]
    [InlineData("src/./a.py", "not allowed")]
    [InlineData("src/*.py", "wildcards")]
    [InlineData("a?b", "wildcards")]
    [InlineData("a:b", "wildcards")]
    [InlineData("a|b", "wildcards")]
    [InlineData("a<b", "wildcards")]
    [InlineData("src/.git/config", "always stays blocked")]
    [InlineData(".SSH", "always stays blocked")]
    public void InvalidPathIsRefusedWithAReason(string pattern, string fragment)
    {
        Assert.False(AccessRuleRules.TryNormalize(AccessRuleKind.UnblockPath, pattern, out var normalized, out var error));
        Assert.Equal(string.Empty, normalized);
        Assert.Contains(fragment, error, StringComparison.Ordinal);
    }

    [Fact]
    public void APathMayBeLongerThanOtherPatterns()
    {
        var longest = string.Join('/', Enumerable.Repeat(new string('a', 9), AccessRuleRules.MaxPathLength / 10)) + "/a.py";
        longest = longest[..AccessRuleRules.MaxPathLength];
        var tooLong = longest + "x";

        Assert.Equal(AccessRuleRules.MaxPathLength, AccessRuleRules.MaxLength(AccessRuleKind.UnblockPath));
        Assert.Equal(AccessRuleRules.MaxPatternLength, AccessRuleRules.MaxLength(AccessRuleKind.BlockFolder));
        Assert.True(AccessRuleRules.TryNormalize(AccessRuleKind.UnblockPath, longest, out _, out var error), error);
        Assert.False(AccessRuleRules.TryNormalize(AccessRuleKind.UnblockPath, tooLong, out _, out error));
        Assert.Equal($"Use at most {AccessRuleRules.MaxPathLength} characters.", error);
        Assert.False(AccessRuleRules.TryNormalize(AccessRuleKind.BlockFolder, new string('a', AccessRuleRules.MaxPatternLength + 1), out _, out _));
    }
}
