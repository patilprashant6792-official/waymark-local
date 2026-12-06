using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Code;
using Waymark.Core.Tools;
using Waymark.Modules.Code;
using Waymark.Modules.Code.Razor;
using Waymark.Modules.Code.Reading;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>
/// A Razor file is indexed as the class Razor generates: named after the file, with its directives, the members of @code / @functions in their own
/// lines, and a render member per markup region whose calls are the markup's handlers and expressions. Every line number is a line of the file.
/// </summary>
public sealed class RazorIndexerTests : IDisposable
{
    private const string Component = """
        @page "/counter"
        @using Shop.Models
        @inject ILogger<Counter> Log

        <h1>@Title</h1>
        <button class="btn" @onclick="Increment">Click</button>
        <p>@Format(count)</p>

        @code {
            private int count;

            [Parameter] public string Title { get; set; } = "";

            private void Increment()
            {
                count++;
                Log.LogInformation("clicked");
            }

            private string Format(int value) => value.ToString();
        }

        """;

    private const string View = """
        @page
        @model IndexModel
        @{
            ViewData["Title"] = "Home";
            var items = Model.Load();
        }
        <h1>@ViewData["Title"]</h1>
        @foreach (var item in items)
        {
            <p>@Render(item)</p>
        }
        @functions {
            string Render(object item) => item.ToString();
        }

        """;

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task TheComponentIsAClassNamedAfterTheFileWithItsDirectives()
    {
        var file = await IndexAsync("Components/Pages/Counter.razor", Component);

        var type = Assert.Single(file.Types);
        Assert.Equal("Counter", type.Name);
        Assert.Equal("Components.Pages.Counter", type.FullName);
        Assert.Equal(1, type.StartLine);
        Assert.Equal(file.LineCount, type.EndLine);
        Assert.Equal("ComponentBase", type.BaseList);
        Assert.Contains("Route(\"/counter\")", type.Attributes!.Split('\n'));
        Assert.Contains("Shop.Models", file.Usings);
        Assert.Equal(CodeFileClassification.Page, file.Classification);
        Assert.Equal(CodeLanguage.CSharp, file.Language);
    }

    [Fact]
    public async Task MembersKeepTheirOwnLines()
    {
        var file = await IndexAsync("Components/Pages/Counter.razor", Component);

        var log = Member(file, "Log");
        Assert.Equal(CodeMemberKind.Property, log.Kind);
        Assert.Equal(3, log.StartLine);
        Assert.Equal("Inject", log.Attributes);

        var increment = Member(file, "Increment");
        Assert.Equal(CodeMemberKind.Method, increment.Kind);
        Assert.Equal(14, increment.StartLine);
        Assert.Equal(18, increment.EndLine);
        Assert.Equal(20, Member(file, "Format").StartLine);
        Assert.Equal(10, Member(file, "count").StartLine);
    }

    [Fact]
    public async Task TheMarkupIsARenderMemberWhoseCallsAreItsHandlersAndExpressions()
    {
        var file = await IndexAsync("Components/Pages/Counter.razor", Component);

        var render = Member(file, "BuildRenderTree");
        Assert.Equal(5, render.StartLine);
        Assert.Equal(7, render.EndLine);

        var handler = Assert.Single(file.CallSites, site => site.CalleeName == "Increment");
        Assert.Equal("BuildRenderTree", handler.CallerMember);
        Assert.Equal("Counter", handler.CallerType);
        Assert.Equal(6, handler.Line);
        Assert.Equal(7, Assert.Single(file.CallSites, site => site.CalleeName == "Format").Line);
        Assert.Equal("Increment", Assert.Single(file.CallSites, site => site.CalleeName == "LogInformation").CallerMember);
    }

    [Fact]
    public async Task AViewHasItsCodeBlocksAndExpressionsInExecuteAsync()
    {
        var file = await IndexAsync("Pages/Index.cshtml", View);

        var type = Assert.Single(file.Types);
        Assert.Equal("Index", type.Name);
        Assert.Equal("Page", type.BaseList);
        Assert.Equal(CodeFileClassification.Page, file.Classification);

        var execute = Member(file, "ExecuteAsync");
        Assert.Equal(3, execute.StartLine);
        Assert.Equal(11, execute.EndLine);
        var load = Assert.Single(file.CallSites, site => site.CalleeName == "Load");
        Assert.Equal(("ExecuteAsync", 5), (load.CallerMember, load.Line));
        Assert.Equal(("IndexModel", false), (load.ReceiverType, load.ReceiverTypeGuessed));
        Assert.Equal(2, Member(file, "Model").StartLine);
        var render = Assert.Single(file.CallSites, site => site.CalleeName == "Render");
        Assert.Equal(("ExecuteAsync", 10), (render.CallerMember, render.Line));
        Assert.Equal(13, Member(file, "Render").StartLine);
    }

    [Fact]
    public async Task BrokenMarkupNeverSwallowsTheMembers()
    {
        const string broken = """
            <p>@(Unclosed(</p>
            <div @onclick="() => {">x</div>
            @code {
                void Kept() { }
            }

            """;
        var file = await IndexAsync("Shared/Broken.razor", broken);

        Assert.Equal(4, Member(file, "Kept").StartLine);
        Assert.Equal(CodeFileClassification.Component, file.Classification);
    }

    [Fact]
    public async Task AnImportsFileHasUsingsAndNoClass()
    {
        var file = await IndexAsync("_Imports.razor", "@using System.Net.Http\n@using static System.Math\n");

        Assert.Empty(file.Types);
        Assert.Equal(["System.Net.Http", "static System.Math"], file.Usings);
    }

    [Fact]
    public void EveryProjectionHasTheLinesOfTheFile()
    {
        foreach (var (path, text) in new[] { ("A.razor", Component), ("B.cshtml", View) })
        {
            var projection = RazorProjector.Project(text, path, includeMarkup: true);
            Assert.Equal(SourceTextReader.CountLines(text), projection.ParseText.Split('\n').Length);
            Assert.Equal(text.Length, projection.TermsText.Length);
        }
    }

    [Fact]
    public async Task TheOutlineSaysHowTheFileWasRead()
    {
        var file = await IndexAsync("Components/Pages/Counter.razor", Component);
        var output = new OutputBudget(100_000);

        OutlineRenderer.Render(output, "ws", file, includePrivate: true, truncated: false);
        var text = output.Build();

        Assert.Contains("Razor component", text, StringComparison.Ordinal);
        Assert.Contains("BuildRenderTree", text, StringComparison.Ordinal);
        Assert.Contains("Increment", text, StringComparison.Ordinal);
    }

    private static CodeMemberEntry Member(CodeFileIndex file, string name) => Assert.Single(file.Members, member => member.Name == name);

    private async Task<CodeFileIndex> IndexAsync(string relativePath, string text)
    {
        var absolutePath = _temp.Write(relativePath, text);
        var options = new CodeIndexOptions(2_000_000, 20_000, 20_000, 300, 50_000, 2_000, 50);
        var indexer = new RazorIndexer(options, NullLogger<RazorIndexer>.Instance);
        var result = await indexer.IndexFileAsync(absolutePath, relativePath, null, _ct);
        Assert.Equal(SyntaxIndexOutcome.Indexed, result.Outcome);
        return result.File!;
    }
}
