using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Code;
using Waymark.Core.Events;
using Waymark.Core.Security;
using Waymark.Core.Tools;
using Waymark.Languages.Python;
using Waymark.Modules.Code;
using Waymark.Modules.Code.Reading;
using Waymark.Modules.Code.Skeleton;
using Waymark.Tests.Replace;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>
/// code_read of a whole code file over the large-file limit returns the file's outline and one line on how to read more; whole: true returns
/// the text. Everything else reads as before: a query, a range, a small code file, a file that is not code, a notebook, a file with no members.
/// </summary>
public sealed class CodeReadOutlineInsteadTests : IDisposable
{
    private const string OutlineMark = "_Outline, not the text:";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempWorkspace _temp = new();
    private readonly AccessRuleCache _cache;

    public CodeReadOutlineInsteadTests()
    {
        _cache = new AccessRuleCache(new InMemoryAccessRuleStore(), new EventBus(NullLogger<EventBus>.Instance));
    }

    public void Dispose()
    {
        _cache.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task ALargeCodeFileComesBackAsItsOutline()
    {
        Write("src/Big.cs", BigClass());

        var result = await Reader().ReadAsync("test", "src/Big.cs", null, null, null, false, _ct);

        var lines = result.ReplaceLineEndings("\n").Split('\n');
        Assert.StartsWith(OutlineMark, lines[0], StringComparison.Ordinal);
        Assert.Contains("code_method", lines[0], StringComparison.Ordinal);
        Assert.Contains("startLine + endLine", lines[0], StringComparison.Ordinal);
        Assert.Contains("whole: true", lines[0], StringComparison.Ordinal);
        Assert.Equal(string.Empty, lines[1]);
        Assert.Equal("# `src/Big.cs`", lines[2]);
        Assert.Contains("public int Method7(int value) // Lines", result, StringComparison.Ordinal);
        Assert.DoesNotContain("   1 | ", result, StringComparison.Ordinal);
        Assert.DoesNotContain("return value + 7;", result, StringComparison.Ordinal);
        Assert.True(result.Length < BigClass().Length / 2, "The outline must cost far less than the file.");
    }

    [Fact]
    public async Task TheOutlineListsPrivateMembersBecauseTheReaderAskedForEverything()
    {
        Write("src/Big.cs", BigClass());

        var result = await Reader().ReadAsync("test", "src/Big.cs", null, null, null, false, _ct);

        Assert.Contains("private int Hidden(int value)", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Public members only", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WholeTrueReturnsTheTextOfALargeCodeFile()
    {
        Write("src/Big.cs", BigClass());

        var result = await Reader().ReadAsync("test", "src/Big.cs", null, null, null, true, _ct);

        Assert.StartsWith("// src/Big.cs - ", result, StringComparison.Ordinal);
        Assert.Contains("   1 | namespace Demo;", result, StringComparison.Ordinal);
        Assert.Contains("return value + 7;", result, StringComparison.Ordinal);
        Assert.DoesNotContain(OutlineMark, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASmallCodeFileIsReadWholeWithOrWithoutTheFlag()
    {
        Write("src/Small.cs", "namespace Demo;\n\npublic sealed class Small\n{\n    public int One() => 1;\n}\n");

        var plain = await Reader().ReadAsync("test", "src/Small.cs", null, null, null, false, _ct);
        var whole = await Reader().ReadAsync("test", "src/Small.cs", null, null, null, true, _ct);

        Assert.Contains("   5 |     public int One() => 1;", plain, StringComparison.Ordinal);
        Assert.Equal(plain, whole);
    }

    [Fact]
    public async Task TheLimitIsExclusiveAFileOfExactlyTheLimitIsReadWhole()
    {
        Write("src/AtLimit.cs", PaddedClass(SkeletonOptions.DefaultLargeFileBytes));
        Write("src/OverLimit.cs", PaddedClass(SkeletonOptions.DefaultLargeFileBytes + 1));

        var atLimit = await Reader().ReadAsync("test", "src/AtLimit.cs", null, null, null, false, _ct);
        var overLimit = await Reader().ReadAsync("test", "src/OverLimit.cs", null, null, null, false, _ct);

        Assert.StartsWith("// src/AtLimit.cs - ", atLimit, StringComparison.Ordinal);
        Assert.StartsWith(OutlineMark, overLimit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLimitIsTheSkeletonsLargeFileLimit()
    {
        Write("src/Big.cs", BigClass());
        var skeleton = SkeletonOptions.FromConfiguration(new TestConfiguration(("Waymark:Code:Skeleton:LargeFileBytes", "1000000")));

        var result = await Reader(skeleton).ReadAsync("test", "src/Big.cs", null, null, null, false, _ct);

        Assert.StartsWith("// src/Big.cs - ", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARangeOfALargeCodeFileIsUnchanged()
    {
        Write("src/Big.cs", BigClass());

        var result = await Reader().ReadAsync("test", "src/Big.cs", 1, 3, null, false, _ct);

        Assert.StartsWith("// Lines 1-3 of ", result, StringComparison.Ordinal);
        Assert.Contains("   1 | namespace Demo;", result, StringComparison.Ordinal);
        Assert.DoesNotContain(OutlineMark, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AQueryInALargeCodeFileIsUnchanged()
    {
        Write("src/Big.cs", BigClass());

        var result = await Reader().ReadAsync("test", "src/Big.cs", null, null, "method7(", false, _ct);

        Assert.StartsWith("// 1 match(es) for 'method7(' in src/Big.cs", result, StringComparison.Ordinal);
        Assert.DoesNotContain(OutlineMark, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WholeIsIgnoredWithAQueryOrARange()
    {
        Write("src/Big.cs", BigClass());

        var range = await Reader().ReadAsync("test", "src/Big.cs", 1, 2, null, true, _ct);
        var query = await Reader().ReadAsync("test", "src/Big.cs", null, null, "Method7(", true, _ct);

        Assert.StartsWith("// Lines 1-2 of ", range, StringComparison.Ordinal);
        Assert.StartsWith("// 1 match(es)", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALargeFileThatIsNotCodeIsReadWhole()
    {
        Write("docs/guide.md", "# Guide\n" + string.Concat(Enumerable.Repeat("A line of prose that the outline cannot read.\n", 200)));

        var result = await Reader().ReadAsync("test", "docs/guide.md", null, null, null, false, _ct);

        Assert.StartsWith("// docs/guide.md - 201 lines", result, StringComparison.Ordinal);
        Assert.Contains("   1 | # Guide", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALargeCodeFileWithNothingToOutlineIsReadWhole()
    {
        Write("src/Notes.cs", string.Concat(Enumerable.Repeat("// Only comments here, so an outline would say nothing.\n", 120)));

        var result = await Reader().ReadAsync("test", "src/Notes.cs", null, null, null, false, _ct);

        Assert.StartsWith("// src/Notes.cs - 120 lines", result, StringComparison.Ordinal);
        Assert.DoesNotContain(OutlineMark, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALargeNotebookIsNeverTurnedIntoAnOutline()
    {
        var cell = string.Join(",\n", Enumerable.Range(0, 200).Select(i => $"    \"value_{i} = {i}  # a line of a code cell\\n\""));
        Write("analysis.ipynb", "{\n \"cells\": [\n  {\n   \"cell_type\": \"code\",\n   \"execution_count\": null,\n   \"metadata\": {},\n   \"outputs\": [],\n   \"source\": [\n" + cell + "\n   ]\n  }\n ],\n \"metadata\": {},\n \"nbformat\": 4,\n \"nbformat_minor\": 5\n}\n");

        var result = await Reader().ReadAsync("test", "analysis.ipynb", null, null, null, false, _ct);

        Assert.DoesNotContain(OutlineMark, result, StringComparison.Ordinal);
        Assert.Contains("value_199 = 199", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingFileIsStillReportedAsMissing()
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Reader().ReadAsync("test", "src/Gone.cs", null, null, null, false, _ct));

        Assert.Contains("File not found: src/Gone.cs", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNoteStatesBothSizesAndEveryWayToReadMore()
    {
        Assert.Equal(
            "_Outline, not the text: this code file is 12.3 KB (over 4 KB). Read members with code_method, a region with startLine + endLine, or all of it with whole: true._",
            CodeReadService.OutlineInsteadNote(12_595, 4096));
        Assert.True(CodeReadService.OutlineInsteadShowsPrivate);
    }

    private CodeReadService Reader(SkeletonOptions? skeleton = null)
    {
        var guard = new PathGuard(new InMemoryWorkspaceStore(_temp.Workspace), new FileAccessPolicy(), _cache);
        var limits = new CodeIndexLimits(1_000_000, 20_000, 50_000);
        return new CodeReadService(
            guard,
            new LanguageIndexers([new CSharpIndexer(CodeIndexOptions.FromConfiguration(new TestConfiguration())), new NotebookIndexer(limits, NullLogger<NotebookIndexer>.Instance)]),
            new CodeReadOptions(10, 5, 1_000_000, 100),
            skeleton ?? SkeletonOptions.FromConfiguration(new TestConfiguration()),
            new ToolPipelineOptions(TimeSpan.FromSeconds(30), 100_000));
    }

    private void Write(string path, string text) => _temp.Write(path, Encoding.UTF8.GetBytes(text));

    // About 9 KB: sixty public methods and one private one, each with a body the outline must not show.
    private static string BigClass()
    {
        var text = new StringBuilder("namespace Demo;\n\npublic sealed class Big\n{\n");
        for (var i = 0; i < 60; i++)
        {
            text.Append("    /// <summary>Adds a fixed number to the value it is given.</summary>\n");
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"    public int Method{i}(int value)\n    {{\n        return value + {i};\n    }}\n\n");
        }

        text.Append("    private int Hidden(int value)\n    {\n        return value - 1;\n    }\n}\n");
        return text.ToString();
    }

    // A class with one member, padded with a comment line to an exact size in bytes.
    private static string PaddedClass(int bytes)
    {
        const string code = "namespace Demo;\n\npublic sealed class Padded\n{\n    public int One() => 1;\n}\n";
        return code + "// " + new string('x', bytes - code.Length - 4) + "\n";
    }
}
