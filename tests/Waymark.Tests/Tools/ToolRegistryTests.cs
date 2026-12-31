using Waymark.Core.Agents;
using Waymark.Core.Guides;
using Waymark.Core.Tools;
using Waymark.Host.Mcp;

namespace Waymark.Tests.Tools;

public sealed class ToolRegistryTests
{
    private static readonly ToolRegistry Registry = new([typeof(WaymarkTools).Assembly]);

    [Fact]
    public void TheHostToolsAreTheOverviewAndTheWallBothInternalAndTheSwitchableAgentsTool()
    {
        var host = Registry.Tools.Where(t => t.Module == ToolRegistry.HostModule).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

        Assert.Equal([AgentTools.ToolName, WallRules.ToolName, WallRules.DecideTool, WallRules.ReviewTool, GuideRules.OverviewTool], host.Select(t => t.Name));
        Assert.All(host.Where(t => t.Name != AgentTools.ToolName), t => Assert.True(t.Internal));
        var agents = host.Single(t => t.Name == AgentTools.ToolName);
        Assert.False(agents.Internal);
        Assert.Equal(ToolGate.Read, agents.Gate);
    }

    [Theory]
    [InlineData("waymark_ping")]
    [InlineData("util_datetime")]
    public void RemovedToolsAreNotRegistered(string name) =>
        Assert.False(Registry.TryGet(name, out _));

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void AnInternalToolIsOnWhateverWasSaved(bool? saved)
    {
        var tool = new ToolDescriptor("x", "host", ToolGate.Read, 1, Internal: true);

        Assert.True(ToolDefaults.IsEnabled(tool, saved));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void AnOrdinaryToolFollowsItsSavedSwitch(bool? saved, bool expected)
    {
        var tool = new ToolDescriptor("x", "code", ToolGate.Read, 1);

        Assert.Equal(expected, ToolDefaults.IsEnabled(tool, saved));
    }
}
