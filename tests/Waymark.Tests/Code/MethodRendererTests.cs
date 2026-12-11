using Waymark.Core.Code;
using Waymark.Core.Tools;
using Waymark.Modules.Code;
using Waymark.Modules.Code.Reading;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>
/// code_method names the file once and gives each member one heading line (name, kind, line range): no property table, no workspace line, since the
/// signature line and the numbered body already carry the return type, modifiers and lines.
/// </summary>
public sealed class MethodRendererTests : IDisposable
{
    private const string Source = """
        namespace Demo.Orders;

        public sealed class OrderService
        {
            /// <summary>Places one order.</summary>
            public Task<int> PlaceAsync(string id, CancellationToken ct) => Task.FromResult(1);

            public int Count() => 2;
        }

        """;

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task OneMemberHasAFileHeadingAndAOneLineMemberHeading()
    {
        var (file, source) = await IndexAndLoadAsync();

        var text = Render(file, source, [Member(file, "PlaceAsync")], [], []);
        var lines = text.Split('\n');

        Assert.Equal("# `src/Orders/OrderService.cs`", lines[0]);
        Assert.Equal(string.Empty, lines[1]);
        Assert.Equal("## `OrderService.PlaceAsync` (Method, line 6)", lines[2]);
        Assert.Contains("_Places one order._", text, StringComparison.Ordinal);
        Assert.Contains("   6 |     public Task<int> PlaceAsync(string id, CancellationToken ct) => Task.FromResult(1);", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SeveralMembersAreCountedInTheHeading()
    {
        var (file, source) = await IndexAndLoadAsync();

        var text = Render(file, source, [Member(file, "PlaceAsync"), Member(file, "Count")], [], []);

        Assert.StartsWith("# `src/Orders/OrderService.cs` · 2 members\n", text, StringComparison.Ordinal);
        Assert.Contains("## `OrderService.Count` (Method, line 8)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOldPropertyTableAndWorkspaceLineAreGone()
    {
        var (file, source) = await IndexAndLoadAsync();

        var text = Render(file, source, [Member(file, "PlaceAsync")], [], []);

        Assert.DoesNotContain("| Property | Value |", text, StringComparison.Ordinal);
        Assert.DoesNotContain("**Workspace:**", text, StringComparison.Ordinal);
        Assert.DoesNotContain("**Return Type**", text, StringComparison.Ordinal);
        Assert.DoesNotContain("**Namespace**", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingNamesStillListWhatTheFileHas()
    {
        var (file, source) = await IndexAndLoadAsync();

        var text = Render(file, source, [Member(file, "Count")], ["Nope"], ["PlaceAsync", "Count"]);

        Assert.Contains("**Not found:** `Nope`", text, StringComparison.Ordinal);
        Assert.Contains("**Members in this file:** `PlaceAsync`, `Count`", text, StringComparison.Ordinal);
    }

    private static string Render(CodeFileIndex file, LoadedText source, IReadOnlyList<CodeMemberEntry> found, IReadOnlyList<string> notFound, IReadOnlyList<string> available)
    {
        var output = new OutputBudget(100_000);
        MethodRenderer.Render(output, file, source, found, notFound, available, 100_000);
        return output.Build().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static CodeMemberEntry Member(CodeFileIndex file, string name) => Assert.Single(file.Members, m => m.Name == name);

    private async Task<(CodeFileIndex File, LoadedText Source)> IndexAndLoadAsync()
    {
        const string relativePath = "src/Orders/OrderService.cs";
        var absolutePath = _temp.Write(relativePath, Source);
        var indexer = new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration()));
        var result = await indexer.IndexFileAsync(absolutePath, relativePath, null, _ct);
        Assert.Equal(SyntaxIndexOutcome.Indexed, result.Outcome);
        return (result.File!, await LoadedText.LoadAsync(absolutePath, 1_000_000, _ct));
    }
}
