using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentToolProfilesTests
{
    private static readonly IReadOnlyList<Waymark.Core.Tools.ToolDescriptor> Tools = AgentSamples.Registry;

    [Fact]
    public void MemoryIsCodeReadingAndMemoryTools() =>
        Assert.Equal(["code_grep", "code_read", "memory_recall", "memory_save"], AgentToolProfiles.Resolve(AgentToolProfiles.Memory, Tools));

    [Fact]
    public void ReaderIsEveryReadingTool() =>
        Assert.Equal(["code_grep", "code_read", "memory_recall", "memory_save", "pkg_find"], AgentToolProfiles.Resolve(AgentToolProfiles.Reader, Tools));

    [Fact]
    public void EditorAddsFileChangesButNeverDeletesOrCommands()
    {
        var editor = AgentToolProfiles.Resolve(AgentToolProfiles.Editor, Tools);

        Assert.Contains("file_write", editor);
        Assert.DoesNotContain("file_delete", editor);
        Assert.DoesNotContain("cmd_shell", editor);
        Assert.Contains("pkg_find", editor);
    }

    [Fact]
    public void OrchestratorIsReaderPlusTheAgentsTool()
    {
        var orchestrator = AgentToolProfiles.Resolve(AgentToolProfiles.Orchestrator, Tools);

        Assert.Equal(["agents", "code_grep", "code_read", "memory_recall", "memory_save", "pkg_find"], orchestrator);
        Assert.Equal(AgentToolProfiles.Orchestrator, AgentToolProfiles.Match(orchestrator.ToList(), Tools));
    }

    [Theory]
    [InlineData(AgentToolProfiles.Memory)]
    [InlineData(AgentToolProfiles.Reader)]
    [InlineData(AgentToolProfiles.Editor)]
    public void OnlyTheOrchestratorPresetCallsOtherAgents(string preset) =>
        Assert.DoesNotContain("agents", AgentToolProfiles.Resolve(preset, Tools));

    [Theory]
    [InlineData(AgentToolProfiles.Memory)]
    [InlineData(AgentToolProfiles.Reader)]
    [InlineData(AgentToolProfiles.Editor)]
    [InlineData(AgentToolProfiles.Orchestrator)]
    public void NoPresetHandsOutCommandToolsEvenReadGateOnes(string preset) =>
        Assert.DoesNotContain(AgentToolProfiles.Resolve(preset, Tools), tool => tool.StartsWith("cmd_", StringComparison.Ordinal));

    [Fact]
    public void AnUnknownPresetSelectsNothing() => Assert.Empty(AgentToolProfiles.Resolve("everything", Tools));

    [Fact]
    public void MatchFindsThePresetOfAnExactSelection()
    {
        Assert.Equal(AgentToolProfiles.Memory, AgentToolProfiles.Match(AgentToolProfiles.Resolve(AgentToolProfiles.Memory, Tools).ToList(), Tools));
        Assert.Null(AgentToolProfiles.Match(["code_read"], Tools));
    }

    [Theory]
    [InlineData(AgentToolProfiles.Memory)]
    [InlineData(AgentToolProfiles.Reader)]
    [InlineData(AgentToolProfiles.Editor)]
    [InlineData(AgentToolProfiles.Orchestrator)]
    public void NoPresetHandsOutWaymarkGuide(string preset) =>
        Assert.DoesNotContain("waymark_guide", AgentToolProfiles.Resolve(preset, Tools));

    [Fact]
    public void OnlyWaymarkGuideIsWithheld()
    {
        Assert.True(AgentToolProfiles.IsWithheld("waymark_guide"));
        Assert.False(AgentToolProfiles.IsWithheld("code_read"));
        Assert.False(AgentToolProfiles.IsWithheld("agents"));
    }

    [Fact]
    public void OfferedIsTheRegistryLessWaymarkGuideAndTheWallInRegistryOrder()
    {
        var offered = AgentToolProfiles.Offered(Tools).Select(tool => tool.Name).ToList();

        Assert.DoesNotContain("waymark_guide", offered);
        Assert.Equal(Tools.Where(tool => tool.Name != "waymark_guide" && !WallRules.IsWallTool(tool.Name)).Select(tool => tool.Name), offered);
    }

    [Fact]
    public void AnOlderSelectionThatStillHoldsWaymarkGuideMatchesItsPreset()
    {
        var saved = AgentToolProfiles.Resolve(AgentToolProfiles.Memory, Tools).Append("waymark_guide").ToList();

        Assert.Equal(AgentToolProfiles.Memory, AgentToolProfiles.Match(saved, Tools));
    }
}
