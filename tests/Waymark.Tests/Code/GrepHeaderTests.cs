using Waymark.Modules.Code.Content;

namespace Waymark.Tests.Code;

/// <summary>
/// The head of a code_grep result carries only what changes how it reads: the counts, the page when there are several, and the files left out when
/// they could hide a match. The fixed lines that said the same on every call are gone.
/// </summary>
public sealed class GrepHeaderTests
{
    private static readonly ContentOptions Options = ContentOptions.Defaults;

    [Fact]
    public void AOnePageSearchInOneWorkspaceIsThreeLines()
    {
        var report = Report("AKIA", caseSensitive: false, "Waymark");
        report.Matches.Add(new FileHits("Waymark", "src/a.cs", 2, [new MatchedLine(3, "x"), new MatchedLine(9, "y")]));
        report.Coverage.Scanned = 900;
        report.Coverage.VendoredOrMinified = 22;

        var lines = GrepHeader.Lines(report, page: 1, pages: 1, pageSize: 50, Options).ToList();

        Assert.Equal(["# Text search: \"AKIA\"", string.Empty, "**Files with matches:** 1 | **Matching lines:** 2"], lines);
    }

    [Fact]
    public void CaseSensitivityIsNamedInTheTitle()
    {
        var lines = GrepHeader.Lines(Report("Order", caseSensitive: true, "Waymark"), 1, 1, 50, Options).ToList();

        Assert.Equal("# Text search: \"Order\" (case-sensitive)", lines[0]);
    }

    [Fact]
    public void SeveralPagesAndWorkspacesAreNamed()
    {
        var report = Report("x", caseSensitive: false, "A", "B");
        report.Matches.Add(new FileHits("A", "a.cs", 1, [new MatchedLine(1, "x")]));

        var counts = GrepHeader.Lines(report, page: 2, pages: 3, pageSize: 5, Options).ElementAt(2);

        Assert.Equal("**Workspaces searched:** A, B | **Files with matches:** 1 | **Matching lines:** 1 | **Page:** 2 of 3 (5 per page)", counts);
    }

    [Fact]
    public void ACountsOnlyResultSaysSoAndPagesByFile()
    {
        var report = Report("x", caseSensitive: false, "Waymark");
        report.Matches.Add(new FileHits("Waymark", "a.cs", 4, [new MatchedLine(1, "x")]));

        var lines = GrepHeader.Lines(report, page: 2, pages: 3, pageSize: 5, Options, countOnly: true).ToList();

        Assert.Equal("# Text search: \"x\" (counts per file)", lines[0]);
        Assert.Equal("**Files with matches:** 1 | **Matching lines:** 4 | **Page:** 2 of 3 (5 files per page)", lines[2]);
    }

    [Fact]
    public void ACaseSensitiveCountsOnlyResultNamesBoth()
    {
        var lines = GrepHeader.Lines(Report("Order", caseSensitive: true, "Waymark"), 1, 1, 50, Options, countOnly: true).ToList();

        Assert.Equal(["# Text search: \"Order\" (case-sensitive, counts per file)", string.Empty, "**Files with matches:** 0 | **Matching lines:** 0"], lines);
    }

    [Fact]
    public void VendoredFilesAreNamedOnlyWhenNothingWasFound()
    {
        var report = Report("x", caseSensitive: false, "W");
        report.Coverage.VendoredOrMinified = 22;

        var lines = GrepHeader.Lines(report, 1, 1, 50, Options).ToList();

        Assert.Contains("_Not read: 22 vendored or minified._", lines);
    }

    [Fact]
    public void FilesThatCouldHideAMatchAreAlwaysNamed()
    {
        var report = Report("x", caseSensitive: false, "W");
        report.Matches.Add(new FileHits("W", "a.cs", 1, [new MatchedLine(1, "x")]));
        report.Coverage.TooLarge = 2;
        report.Coverage.Binary = 1;
        report.Coverage.VendoredOrMinified = 5;

        var lines = GrepHeader.Lines(report, 1, 1, 50, Options).ToList();

        Assert.Contains("_Not read: 2 over 1 MB, 1 binary._", lines);
        Assert.DoesNotContain(lines, line => line.Contains("vendored", StringComparison.Ordinal));
    }

    [Fact]
    public void LimitsThatMakeAResultPartialAreStillReported()
    {
        var report = Report("x", caseSensitive: false, "W");
        report.BudgetExceeded = true;
        report.UnscannedFiles = 40;
        report.UnreachableWorkspaces.Add("Gone");

        var lines = GrepHeader.Lines(report, 1, 1, 50, Options).ToList();

        Assert.Contains(lines, line => line.StartsWith("_Stopped after 20 seconds; 40 files were not read", StringComparison.Ordinal));
        Assert.Contains("_Workspace 'Gone' folder was not found on disk and was not searched._", lines);
    }

    [Fact]
    public void TheFixedLinesOfEveryCallAreGone()
    {
        var report = Report("x", caseSensitive: false, "W");
        report.Matches.Add(new FileHits("W", "a.cs", 1, [new MatchedLine(1, "x")]));

        var text = string.Join('\n', GrepHeader.Lines(report, 1, 1, 50, Options));

        Assert.DoesNotContain("Read from disk just now", text, StringComparison.Ordinal);
        Assert.DoesNotContain("access policy", text, StringComparison.Ordinal);
        Assert.DoesNotContain("**Page:**", text, StringComparison.Ordinal);
    }

    private static TextSearchReport Report(string query, bool caseSensitive, params string[] workspaces) => new(query, caseSensitive, workspaces);
}
