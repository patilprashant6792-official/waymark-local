using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Events;
using Waymark.Core.Security;
using Waymark.Core.Text;
using Waymark.Core.Tools;
using Waymark.Modules.Code.Content;
using Waymark.Tests.Replace;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>
/// code_grep with countOnly answers "how many, and in which files" with one short line per file and the usual totals, paged over files. Without
/// it the matching lines are listed as before, a long one cut to a window around the match.
/// </summary>
public sealed class GrepCountOnlyTests : IDisposable
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TempWorkspace _temp = new();
    private readonly AccessRuleCache _cache;
    private readonly TextSearchService _grep;

    public GrepCountOnlyTests()
    {
        _cache = new AccessRuleCache(new InMemoryAccessRuleStore(), new EventBus(NullLogger<EventBus>.Instance));
        var store = new InMemoryWorkspaceStore(_temp.Workspace);
        var policy = new FileAccessPolicy();
        _grep = new TextSearchService(
            new PathGuard(store, policy, _cache),
            store,
            _cache,
            policy,
            ContentOptions.Defaults,
            new ToolPipelineOptions(TimeSpan.FromSeconds(30), 100_000));
    }

    public void Dispose()
    {
        _cache.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task CountsArePerFileWithTheTotalsAndNoLineText()
    {
        Write("src/a.txt", "needle one\nnothing\nneedle two\nNEEDLE three\n");
        Write("src/deep/b.txt", "the needle\n");
        Write("src/c.txt", "hay only\n");

        var result = Lines(await _grep.GrepAsync("test", "needle", false, null, null, null, countOnly: true, _ct));

        Assert.Equal(
            [
                "# Text search: \"needle\" (counts per file)",
                string.Empty,
                "**Files with matches:** 2 | **Matching lines:** 4",
                string.Empty,
                "src/a.txt: 3",
                "src/deep/b.txt: 1",
            ],
            result);
    }

    [Fact]
    public async Task ZeroMatchesSaysSo()
    {
        Write("src/a.txt", "hay only\n");

        var result = await _grep.GrepAsync("test", "needle", false, null, null, null, countOnly: true, _ct);

        Assert.Contains("**Files with matches:** 0 | **Matching lines:** 0", result, StringComparison.Ordinal);
        Assert.EndsWith("No matches.", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManyFilesArePagedByFile()
    {
        for (var i = 1; i <= 5; i++)
        {
            Write($"src/f{i}.txt", string.Concat(Enumerable.Repeat("needle\n", i)));
        }

        var first = await _grep.GrepAsync("test", "needle", false, null, 2, 1, countOnly: true, _ct);
        var last = await _grep.GrepAsync("test", "needle", false, null, 2, 3, countOnly: true, _ct);
        var beyond = await _grep.GrepAsync("test", "needle", false, null, 2, 99, countOnly: true, _ct);

        Assert.Contains("**Files with matches:** 5 | **Matching lines:** 15 | **Page:** 1 of 3 (2 files per page)", first, StringComparison.Ordinal);
        Assert.Contains("src/f1.txt: 1\nsrc/f2.txt: 2", first.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("src/f3.txt", first, StringComparison.Ordinal);
        Assert.EndsWith("More files: call again with page=2.", first, StringComparison.Ordinal);

        Assert.Contains("**Page:** 3 of 3 (2 files per page)", last, StringComparison.Ordinal);
        Assert.EndsWith("src/f5.txt: 5", last, StringComparison.Ordinal);
        Assert.DoesNotContain("More files", last, StringComparison.Ordinal);
        Assert.Equal(last, beyond);
    }

    [Fact]
    public async Task AFileWithMoreMatchesThanAreListedIsStillCountedInFull()
    {
        var many = ContentOptions.Defaults.MaxLinesPerFile + 15;
        Write("src/a.txt", string.Concat(Enumerable.Repeat("needle\n", many)));

        var result = await _grep.GrepAsync("test", "needle", false, null, null, null, countOnly: true, _ct);

        Assert.EndsWith($"src/a.txt: {many}", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheGlobAndLetterCaseStillApply()
    {
        Write("src/a.txt", "Needle\nneedle\n");
        Write("docs/b.md", "needle\n");

        var result = await _grep.GrepAsync("test", "needle", true, "src/**", null, null, countOnly: true, _ct);

        Assert.StartsWith("# Text search: \"needle\" (case-sensitive, counts per file)", result, StringComparison.Ordinal);
        Assert.EndsWith("src/a.txt: 1", result, StringComparison.Ordinal);
        Assert.DoesNotContain("docs/b.md", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutCountOnlyTheLinesAreListedAsBefore()
    {
        Write("src/a.txt", "needle one\nnothing\n  needle two\n");

        var result = await _grep.GrepAsync("test", "needle", false, null, null, null, countOnly: false, _ct);

        Assert.StartsWith("# Text search: \"needle\"\n", result.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("**src/a.txt** (2 matching lines)\n  1: needle one\n  3: needle two", result.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongMatchingLineIsCutToAWindowAroundTheMatch()
    {
        Write("src/a.txt", new string('a', 900) + "needle" + new string('b', 900) + "\n");

        var result = await _grep.GrepAsync("test", "needle", false, null, null, null, countOnly: false, _ct);

        var line = Lines(result).Single(l => l.StartsWith("  1: ", StringComparison.Ordinal));
        Assert.Contains("needle", line, StringComparison.Ordinal);
        Assert.Equal("  1: ".Length + LineCut.DefaultChars + (2 * LineCut.Ellipsis.Length), line.Length);
    }

    private static string[] Lines(string result) => result.ReplaceLineEndings("\n").Split('\n');

    private void Write(string path, string text) => _temp.Write(path, Encoding.UTF8.GetBytes(text));
}
