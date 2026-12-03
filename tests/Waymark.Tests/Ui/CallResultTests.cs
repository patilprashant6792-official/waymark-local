using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

/// <summary>What came back from a call is summed up from the counts its output states.</summary>
public sealed class CallResultTests
{
    [Fact]
    public void BoldCountsOfASearchAreRead()
    {
        const string Output = "# Text search: \"AKIA\"\n\n**Workspaces searched:** Waymark | **Files with matches:** 6 | **Matching lines:** 10 | **Page:** 1 of 2 (5 per page)";

        Assert.Equal("6 files · 10 matching lines", CallResult.Summarize(Output));
    }

    [Fact]
    public void ASliceOfAFileSaysWhichLines()
    {
        Assert.Equal("lines 1–40 of 198", CallResult.Summarize("// Lines 1-40 of 198 - src/Waymark.Host/Ui/LineView.cs\n   1 | using System;"));
    }

    [Fact]
    public void ErrorsAndWarningsComeFirst()
    {
        const string Output = "Waymark.Host -> bin/Waymark.Host.dll\n  Build succeeded.\n      0 Warning(s)\n      0 Error(s)\n  Time Elapsed 00:00:08.47";

        Assert.Equal("0 errors · 0 warnings", CallResult.Summarize(Output));
    }

    [Fact]
    public void RangesHeadingsAndPhrasesAreRead()
    {
        Assert.Equal("82 results", CallResult.Summarize("# Memory search\n...\nResults 1-3 of 82. Next: page=2"));
        Assert.Equal("2 types · 8 methods", CallResult.Summarize("## Types (2)\n### LineView\n#### Methods (8)"));
        Assert.Equal("2 matches", CallResult.Summarize("# MudBlazor 9.14.0 (net10.0) — 2 match(es)"));
        Assert.Equal("1 match", CallResult.Summarize("1 match in one file"));
    }


    [Fact]
    public void CountsInsideTheContentAreNotTheResult()
    {
        const string Outline = "# C# File Analysis: `CallResult.cs`\n\n**Workspace:** Waymark\n**Lines:** 151 | **Classification:** source\n\n## Types (1)\n\n_What came back: \"0 errors · 0 warnings\", \"82 results\"._";
        const string Package = "# requests 2.34.2 (pypi) — 27 match(es)\n\n- `d019` class requests.sessions.SessionRedirectMixin — 0 ctor, 7 methods, 3 props";

        Assert.Equal("1 type · 151 lines", CallResult.Summarize(Outline));
        Assert.Equal("27 matches", CallResult.Summarize(Package));
        Assert.Equal("6 files", CallResult.Summarize("✅ Run #609 git.read succeeded (exit code 0) in 0.2s\ncommand: git diff --stat\nfolder: /x\npurpose: test\n\n a.cs | 2 +-\n 6 files changed, 48 insertions(+), 341 deletions(-)"));
    }

    [Fact]
    public void ACommandIsShownByItsGist()
    {
        Assert.Equal("git diff Ui", LineView.CommandGist("git --no-pager -c core.fsmonitor=false -c core.quotepath=false diff --no-ext-diff --stat -- src/Waymark.Host/Ui"));
        Assert.Equal("dotnet build Waymark.Core.csproj", LineView.CommandGist("dotnet build --no-incremental /Users/me/waymark/src/Waymark.Core/Waymark.Core.csproj -v minimal -nodeReuse:false -tl:off"));
    }
    [Fact]
    public void AnOutputWithoutCountsSaysNothing()
    {
        Assert.Null(CallResult.Summarize("Saved note #165, the new revision of #161."));
        Assert.Null(CallResult.Summarize(string.Empty));
        Assert.Null(CallResult.Summarize("**Page:** 1 of 1"));
    }
}
