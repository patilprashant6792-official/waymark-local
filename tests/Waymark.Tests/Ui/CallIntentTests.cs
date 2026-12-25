using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

/// <summary>A call without a reason is described from its tool name and arguments.</summary>
public sealed class CallIntentTests
{
    private static string? Describe(string tool, params (string Name, string Value)[] arguments) =>
        CallIntent.Describe(tool, arguments.ToDictionary(pair => pair.Name, pair => pair.Value));

    [Fact]
    public void CodeToolsSayWhatTheyReadOrLookFor()
    {
        Assert.Equal("Read LineView.cs lines 1–40", Describe("code_read", ("workspace", "Waymark"), ("relativeFilePath", "src/Waymark.Host/Ui/LineView.cs"), ("startLine", "1"), ("endLine", "40")));
        Assert.Equal("Find “AKIA” in tests/**", Describe("code_grep", ("workspace", "Waymark"), ("query", "AKIA"), ("pathGlob", "tests/**")));
        Assert.Equal("Read CallAsync in ToolPipeline.cs", Describe("code_method", ("relativeFilePath", "src/Waymark.Host/Mcp/ToolPipeline.cs"), ("methodName", "CallAsync")));
        Assert.Equal("Outline A.cs, B.cs, C.cs +1", Describe("code_outline", ("relativeFilePath", "x/A.cs,x/B.cs,y/C.cs,D.cs")));
        Assert.Equal("Search “LineRow”", Describe("code_search", ("query", "LineRow")));
    }

    [Fact]
    public void ActionsPackagesAndReferencesAreNamed()
    {
        Assert.Equal("Recall list “home live line”", Describe("memory_recall", ("action", "list"), ("query", "home live line")));
        Assert.Equal("Recall get #49", Describe("memory_recall", ("action", "get"), ("ids", "49")));
        Assert.Equal("Look up “MudIcon” in MudBlazor 9.14.0", Describe("pkg_find", ("packageId", "MudBlazor"), ("version", "9.14.0"), ("query", "MudIcon")));
        Assert.Equal("Wait for run 598", Describe("cmd_wait", ("runId", "598")));
        Assert.Equal("Replace “old” → “new”", Describe("file_replace", ("find", "old"), ("with", "new")));
    }

    [Fact]
    public void NothingBeyondTheToolGivesNothingAndUnknownToolsStillReadWell()
    {
        Assert.Null(Describe("cmd_git", ("action", "log")));
        Assert.Null(Describe("cmd_list"));
        Assert.Equal("Read the guide Waymark", Describe("waymark_guide", ("workspace", "Waymark")));
        Assert.Equal("Frobnicate widgets “x”", Describe("thing_frobnicate_widgets", ("query", "x")));
    }

    [Fact]
    public void FilesGivenAsJsonAreNamedAlsoFromACutCopy()
    {
        Assert.Equal("Write held.txt", Describe("file_write", ("workspace", "Lab"), ("filesJson", "[{\"relativeFilePath\":\"notes/held.txt\",\"content\":\"hello\"}]")));
        Assert.Equal("Write a.cs, b.cs", Describe("file_write", ("filesJson", "[{\"relativeFilePath\": \"x/a.cs\",\"content\":\"\"},{\"relativeFilePath\":\"b.cs\",\"content\":\"cut he")));
        Assert.Equal("Write Lab", Describe("file_write", ("workspace", "Lab"), ("filesJson", "[]")));
    }

    [Fact]
    public void SecretsNeverReachTheWords()
    {
        Assert.Null(Describe("code_read", ("api_key", "sk-123")));
        var said = Describe("code_search", ("query", "Authorization: Bearer abc.def.ghi"));
        Assert.NotNull(said);
        Assert.DoesNotContain("abc.def.ghi", said, StringComparison.Ordinal);
    }
}
