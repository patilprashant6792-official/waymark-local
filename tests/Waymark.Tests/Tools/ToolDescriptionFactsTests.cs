using System.ComponentModel;
using Waymark.Core.Commands;
using Waymark.Core.Tools;
using Waymark.Modules.Code.Skeleton;
using Waymark.Modules.Commands;
using Waymark.Modules.Commands.Reporting;
using Waymark.Modules.Commands.Tools;
using System.Globalization;
using System.Reflection;
using ModelContextProtocol.Server;
using Waymark.Core.Agents;
using Waymark.Host.Mcp;
using Waymark.Modules.Code.Content;
using Waymark.Modules.Code.Search;
using Waymark.Modules.Code.Tools;
using Waymark.Modules.Files;
using Waymark.Modules.Files.Replace;
using Waymark.Modules.Files.Tools;
using Waymark.Modules.NuGet.Tools;

namespace Waymark.Tests.Tools;

/// <summary>
/// The tool descriptions state limits and behavior as plain numbers, because that is what directory scorers and models read.
/// These tests tie every number to the constant it comes from, so a changed default fails here instead of leaving the text wrong.
/// </summary>
public sealed class ToolDescriptionFactsTests
{
    public static TheoryData<Type, string> RewrittenTools => new()
    {
        { typeof(AgentTools), "agents" },
        { typeof(CodeSearchTools), "code_types" },
        { typeof(CodeGrepTools), "code_grep" },
        { typeof(FileEditLinesTool), "file_edit_lines" },
        { typeof(FileReplaceTool), "file_replace" },
        { typeof(PackageTools), "pkg_find" },
    };

    [Theory]
    [MemberData(nameof(RewrittenTools))]
    public void TheSectionsComeInTheOrderAgentsScanFor(Type toolType, string toolName)
    {
        var text = DescriptionOf(toolType, toolName);
        var use = text.IndexOf("\nUSE: ", StringComparison.Ordinal);
        var parameters = text.IndexOf("\nPARAMS: ", StringComparison.Ordinal);
        var behavior = text.IndexOf("\nBEHAVIOR: ", StringComparison.Ordinal);
        var returns = text.IndexOf("\nRETURNS: ", StringComparison.Ordinal);
        Assert.True(use > 0, $"{toolName}: the purpose must come before USE.");
        Assert.True(use < parameters && parameters < behavior && behavior < returns, $"{toolName}: expected USE, PARAMS, BEHAVIOR, RETURNS in that order.");
    }

    [Theory]
    [MemberData(nameof(RewrittenTools))]
    public void BehaviorStatesTheEffectOnTheWorld(Type toolType, string toolName)
    {
        var method = ToolMethod(toolType, toolName);
        var tool = method.GetCustomAttribute<McpServerToolAttribute>()!;
        var behavior = Section(DescriptionOf(toolType, toolName), "BEHAVIOR");
        if (tool.ReadOnly)
        {
            Assert.Contains("read-only", behavior, StringComparison.Ordinal);
        }
        else if (tool.Destructive)
        {
            Assert.Contains("no backup", behavior, StringComparison.Ordinal);
            Assert.Contains("owner's disk", behavior, StringComparison.Ordinal);
        }
        else
        {
            // agents: not read-only and not destructive by itself, so it must say what the work it starts can do and what it costs.
            Assert.Contains("spends tokens", behavior, StringComparison.Ordinal);
            Assert.Contains("can change files", behavior, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(RewrittenTools))]
    public void ParamsExplainRelationsInsteadOfRepeatingTheSchema(Type toolType, string toolName)
    {
        // A PARAMS line of the form 'name: <schema text>' for every parameter is what scorers mark down; the rewritten ones lead with how parameters interact.
        var parameters = Section(DescriptionOf(toolType, toolName), "PARAMS");
        var restated = ToolMethod(toolType, toolName).GetParameters()
            .Where(p => p.GetCustomAttribute<DescriptionAttribute>() is not null)
            .Count(p => parameters.Contains(p.Name + ": ", StringComparison.Ordinal));
        Assert.True(restated <= 1, $"{toolName}: {restated} parameters are restated as 'name: ...' in PARAMS.");
    }

    [Fact]
    public void CodeGrepLimitsMatchItsDefaults()
    {
        var text = DescriptionOf(typeof(CodeGrepTools), "code_grep");
        var defaults = ContentOptions.Defaults;
        Assert.Contains($"after {defaults.ScanBudgetSeconds} seconds", text, StringComparison.Ordinal);
        Assert.Contains($"at {N(defaults.MaxMatchingFiles)} matching files", text, StringComparison.Ordinal);
        Assert.Contains($"past {N(defaults.MaxFilesPerWorkspace)} files in a workspace", text, StringComparison.Ordinal);
        Assert.Contains($"at most {defaults.MaxLinesPerFile} per file", text, StringComparison.Ordinal);
        Assert.Equal(1_048_576, defaults.MaxFileBytes);
        Assert.Contains("files over 1 MB", text, StringComparison.Ordinal);
        Assert.Equal(["wwwroot/lib", "dist", "vendor"], defaults.VendoredFolders);
        Assert.Contains("(wwwroot/lib, dist, vendor)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CodeTypesWalkLimitsMatchTheHierarchy()
    {
        var text = DescriptionOf(typeof(CodeSearchTools), "code_types");
        Assert.Contains($"stops at {N(TypeHierarchy.DisplaySteps)} types or {TypeHierarchy.DisplayDepth} levels", text, StringComparison.Ordinal);
    }

    [Fact]
    public void FileEditLinesLimitsMatchTheFileOptions()
    {
        var text = DescriptionOf(typeof(FileEditLinesTool), "file_edit_lines");
        Assert.Contains($"up to {FilesOptions.DefaultMaxPatchesPerCall}", text, StringComparison.Ordinal);
        Assert.Equal(2_000_000, FilesOptions.DefaultMaxWriteBytes);
        Assert.Contains("a result over 2 MB", text, StringComparison.Ordinal);
    }

    [Fact]
    public void FileReplaceLimitsMatchItsDefaults()
    {
        var text = DescriptionOf(typeof(FileReplaceTool), "file_replace");
        var defaults = ReplaceOptions.Defaults;
        Assert.Contains($"in memory for {defaults.PlanMinutes} minutes", text, StringComparison.Ordinal);
        Assert.Contains($"past {defaults.MaxFiles} files, {N(defaults.MaxMatches)} matches or {defaults.ScanBudgetSeconds} seconds", text, StringComparison.Ordinal);
        Assert.Contains($"up to {defaults.MaxPreviewLinesPerFile} per file", text, StringComparison.Ordinal);
        Assert.Equal(2_000_000, FilesOptions.DefaultMaxWriteBytes);
        Assert.Contains("grow past 2 MB", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentsLimitsMatchTheDelegationRules()
    {
        var text = DescriptionOf(typeof(AgentTools), "agents");
        Assert.Contains($"clamped to 0-{AgentDelegation.MaxWaitSeconds}", text, StringComparison.Ordinal);
        Assert.Contains($"a {Ordinal(AgentDelegation.MaxOpenPerClient + 1)} open task of one client", text, StringComparison.Ordinal);
        Assert.Contains($"({Ordinal(AgentDelegation.MaxOpenPerTask + 1)} of one agent task)", text, StringComparison.Ordinal);
        // The number of levels is the owner's setting, so the text names the limit, never a number that could be wrong here.
        Assert.Contains("deeper than the owner's limit of levels", text, StringComparison.Ordinal);
        Assert.DoesNotContain("fourth level", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentsTeachesTheWholeConversationLoop()
    {
        var text = DescriptionOf(typeof(AgentTools), "agents");
        Assert.Contains("conversationId", text, StringComparison.Ordinal);
        Assert.Contains("Judge the answer", text, StringComparison.Ordinal);
        Assert.Contains("instead of a new run", text, StringComparison.Ordinal);
        Assert.Contains("Stop when you can act", text, StringComparison.Ordinal);
        Assert.Contains(ToolMethod(typeof(AgentTools), "agents").GetParameters(), parameter => parameter.Name == "conversationId");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(null, 0)]
    [InlineData(30, 30)]
    [InlineData(45, 45)]
    [InlineData(500, 45)]
    public void AgentsWaitIsClampedAsTheDescriptionSays(int? asked, int expected) =>
        Assert.Equal(expected, AgentDelegation.WaitSecondsOf(asked));

    [Fact]
    public void PkgFindWarnsThatAnUnpinnedLookupIsTheLatestRelease()
    {
        var parameters = Section(DescriptionOf(typeof(PackageTools), "pkg_find"), "PARAMS");
        Assert.StartsWith("pin the version", parameters, StringComparison.Ordinal);
        Assert.Contains("NuGet reads no lock file", parameters, StringComparison.Ordinal);
        Assert.Contains("an explicit version wins", parameters, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownToolNameFailsLoudly() =>
        Assert.Throws<InvalidOperationException>(() => ToolMethod(typeof(CodeGrepTools), "code_types"));

    /// <summary>The second round: tools Glama marked down for leaving the injected guide flag, ordering or concurrency unexplained.</summary>
    public static TheoryData<Type, string> SecondRoundTools => new()
    {
        { typeof(CommandReadTools), "cmd_output" },
        { typeof(CommandReadTools), "cmd_list" },
        { typeof(CommandReadTools), "cmd_stop" },
        { typeof(CommandTerminalTools), "cmd_terminal" },
        { typeof(CodeSkeletonTools), "code_changes_since" },
        { typeof(FileOperationTools), "file_move" },
        { typeof(MemoryTools), "memory_recall" },
        { typeof(MemoryTools), "memory_save" },
    };

    [Theory]
    [MemberData(nameof(SecondRoundTools))]
    public void TheGuideFlagIsExplainedInParams(Type toolType, string toolName)
    {
        // The pipeline adds 'guide' to every tool's schema, so the description is the only place that can say it is a one-time switch.
        var parameters = Section(DescriptionOf(toolType, toolName), "PARAMS");
        Assert.Contains("guide: true once, on your first", parameters, StringComparison.Ordinal);
        Assert.Contains("it changes nothing else", parameters, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(SecondRoundTools))]
    public void SecondRoundParamsDoNotRestateTheSchema(Type toolType, string toolName)
    {
        var parameters = Section(DescriptionOf(toolType, toolName), "PARAMS");
        var restated = ToolMethod(toolType, toolName).GetParameters()
            .Where(p => p.GetCustomAttribute<DescriptionAttribute>() is not null)
            .Count(p => parameters.Contains(p.Name + ": ", StringComparison.Ordinal));
        Assert.True(restated == 0, $"{toolName}: {restated} parameters are restated as 'name: ...' in PARAMS.");
    }

    [Theory]
    [MemberData(nameof(SecondRoundTools))]
    public void EverySecondRoundToolHasABehaviorSection(Type toolType, string toolName) =>
        Assert.False(string.IsNullOrWhiteSpace(Section(DescriptionOf(toolType, toolName), "BEHAVIOR")));

    [Fact]
    public void CmdOutputLimitsMatchTheReportLimits()
    {
        var text = DescriptionOf(typeof(CommandReadTools), "cmd_output");
        Assert.Contains($"the last {ReportLimits.OutputLines} lines", text, StringComparison.Ordinal);
        Assert.Contains($"{ReportLimits.OutputGrepLines} by default", text, StringComparison.Ordinal);
        Assert.Contains($"tops out at {ReportLimits.MaxOutputLines}", text, StringComparison.Ordinal);
        Assert.Contains($"about {N(ToolPipelineOptions.DefaultMaxOutputChars)} characters", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, false, 40)]
    [InlineData(null, true, 30)]
    [InlineData(10_000, false, 500)]
    [InlineData(0, false, 1)]
    public void CmdOutputLineCountsBehaveAsDescribed(int? asked, bool grep, int expected) =>
        Assert.Equal(expected, OutputView.Count(asked, grep));

    [Fact]
    public void CmdListLimitMatchesTheService()
    {
        var text = DescriptionOf(typeof(CommandReadTools), "cmd_list");
        Assert.Contains($"at most {CommandService.MaxListed}, with no paging", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CmdTerminalNamesEveryStateAndTheSendLimit()
    {
        var text = DescriptionOf(typeof(CommandTerminalTools), "cmd_terminal");
        foreach (var state in Enum.GetValues<TerminalState>())
        {
            Assert.Contains(state.Word(), text, StringComparison.Ordinal);
        }

        Assert.Contains($"up to {N(CommandService.MaxInputChars)} characters", text, StringComparison.Ordinal);
        Assert.Contains($"at most {ReportLimits.MaxOutputLines})", text, StringComparison.Ordinal);
        Assert.Contains("'*' works with list only", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CodeChangesSinceLimitsMatchTheSkeletonOptions()
    {
        var text = DescriptionOf(typeof(CodeSkeletonTools), "code_changes_since");
        Assert.Contains($"At most {SkeletonOptions.DefaultMaxListedFiles} files are listed and at most {N(SkeletonOptions.DefaultMaxScanEntries)} are looked at", text, StringComparison.Ordinal);
        Assert.Equal(1_000_000, SkeletonOptions.DefaultMaxLineCountBytes);
        Assert.Contains("files up to 1 MB", text, StringComparison.Ordinal);
        Assert.Contains("not the newest", text, StringComparison.Ordinal);
    }

    [Fact]
    public void FileMoveDoesNotPromiseARollbackItDoesNotHave()
    {
        // The checks are all-or-nothing; the moves themselves are not undone when the operating system refuses one halfway.
        var text = DescriptionOf(typeof(FileOperationTools), "file_move");
        Assert.DoesNotContain("all or nothing", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("the moves before it stay done", text, StringComparison.Ordinal);
        Assert.Contains($"up to {FilesOptions.DefaultMaxBatchEntries} moves", text, StringComparison.Ordinal);
    }

    [Fact]
    public void MemoryToolsSayWhereMemoryLives()
    {
        Assert.Contains("not in the repository", DescriptionOf(typeof(MemoryTools), "memory_recall"), StringComparison.Ordinal);
        Assert.Contains("not the repository", DescriptionOf(typeof(MemoryTools), "memory_save"), StringComparison.Ordinal);
    }

    private static string N(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string Ordinal(int value) => (value % 100) switch
    {
        11 or 12 or 13 => $"{value}th",
        _ => (value % 10) switch { 1 => $"{value}st", 2 => $"{value}nd", 3 => $"{value}rd", _ => $"{value}th" },
    };

    private static MethodInfo ToolMethod(Type toolType, string toolName) =>
        toolType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == toolName)
        ?? throw new InvalidOperationException($"{toolType.Name} has no tool named {toolName}.");

    private static string DescriptionOf(Type toolType, string toolName) =>
        ToolMethod(toolType, toolName).GetCustomAttribute<DescriptionAttribute>()?.Description
        ?? throw new InvalidOperationException($"{toolName} has no description.");

    private static string Section(string description, string name)
    {
        var start = description.IndexOf("\n" + name + ": ", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No {name} section.");
        start += name.Length + 3;
        var end = description.IndexOf('\n', start);
        return end < 0 ? description[start..] : description[start..end];
    }
}
