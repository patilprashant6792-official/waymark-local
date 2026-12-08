using Waymark.Core.Security;
using Waymark.Core.Tools;
using Waymark.Modules.Code;
using Waymark.Modules.Code.Scheduling;
using Waymark.Tests.Replace;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>
/// N19 of the Java lab: a source file exempt from the sensitive-word rule (auth/token/JwtTokenParser.java) was readable but never indexed, because
/// the walker refused its folder. The walker now enters the folder and judges each file on its own.
/// </summary>
public sealed class WalkSensitiveFolderTests : IDisposable
{
    private readonly TempWorkspace _temp = new();
    private readonly LanguageIndexers _languages = new([new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration()))]);

    public void Dispose() => _temp.Dispose();

    private List<string> Walk(FileAccessPolicy policy, string? start = null) =>
        CodeFileWalker.Enumerate(_temp.Root, start, policy, WorkspaceAccessRules.Empty, 1000, _languages, CancellationToken.None).Files.Select(f => f.RelativePath).ToList();

    [Fact]
    public void AnExemptSourceInASensitivelyNamedFolderIsWalkedAndOthersAreNot()
    {
        _temp.Write("src/auth/token/JwtTokenParser.cs", "class JwtTokenParser {}"u8.ToArray());
        _temp.Write("src/security/password/Rules.cs", "class Rules {}"u8.ToArray());
        _temp.Write("src/App.cs", "class App {}"u8.ToArray());
        _temp.Write("bin/Gen.cs", "class Gen {}"u8.ToArray());

        var exempt = Walk(new FileAccessPolicy(null, [".cs"]));
        var strict = Walk(new FileAccessPolicy(null, []));

        Assert.Equal(["src/App.cs", "src/auth/token/JwtTokenParser.cs", "src/security/password/Rules.cs"], exempt.Order(StringComparer.Ordinal));
        Assert.Equal(["src/App.cs"], strict);
    }

    [Fact]
    public void AWalkThatStartsInsideTheFolderFindsTheFileToo()
    {
        _temp.Write("src/auth/token/JwtTokenParser.cs", "class JwtTokenParser {}"u8.ToArray());

        Assert.Equal(["src/auth/token/JwtTokenParser.cs"], Walk(new FileAccessPolicy(null, [".cs"]), "src/auth/token"));
    }
}
