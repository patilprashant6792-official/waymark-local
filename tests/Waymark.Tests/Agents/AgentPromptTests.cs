using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentPromptTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public void ThePromptSaysWhoWhereAndTheOwnersInstructions()
    {
        var prompt = AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(workspace: "Shop"), Now);

        Assert.Contains("'memory-curator'", prompt, StringComparison.Ordinal);
        Assert.Contains("Keeps memory current.", prompt, StringComparison.Ordinal);
        Assert.Contains("unattended", prompt, StringComparison.Ordinal);
        Assert.Contains("guide: true", prompt, StringComparison.Ordinal);
        Assert.Contains("Work in the workspace 'Shop' only.", prompt, StringComparison.Ordinal);
        Assert.Contains("Task #7, from manual, at 2026-12-12 09:30 UTC.", prompt, StringComparison.Ordinal);
        Assert.EndsWith("Keep flows accurate.", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutATaskWorkspaceTheAgentsListIsNamed()
    {
        var agent = AgentSamples.Definition(settings: AgentSamples.Settings(workspaces: ["Shop", "Api"]));

        var prompt = AgentPrompt.Compose(agent, AgentSamples.Task(workspace: null), Now);

        Assert.Contains("You may work in these workspaces: Shop, Api.", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void WithNoLimitEveryWorkspaceIsAllowed()
    {
        var prompt = AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(workspace: null), Now);

        Assert.Contains("You may work in any workspace.", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Shop")]
    [InlineData(null)]
    public void ThePromptNeverSendsTheAgentToWaymarkGuide(string? workspace)
    {
        var prompt = AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(workspace: workspace), Now);

        Assert.DoesNotContain("waymark_guide", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("overview", prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DelegatedWorkSaysWhoAskedAndThatTheAnswerGoesBack()
    {
        var task = AgentSamples.Task(source: AgentTaskSources.Agent, parentTaskId: 41, requestedBy: "agent:planner", depth: 1);

        var prompt = AgentPrompt.Compose(AgentSamples.Definition(), task, Now);

        Assert.Contains("Asked by agent:planner from its task #41.", prompt, StringComparison.Ordinal);
        Assert.Contains("returned to it as the answer", prompt, StringComparison.Ordinal);
        Assert.EndsWith("Keep flows accurate.", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkFromAClientWithoutATaskNamesOnlyTheClient()
    {
        var prompt = AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(source: AgentTaskSources.Api, requestedBy: "claude-code"), Now);

        Assert.Contains("Asked by claude-code. Your final message", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyAnAgentWithTheAgentsToolIsToldHowToCallOthers()
    {
        var without = AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(), Now);
        var with = AgentPrompt.Compose(AgentSamples.Definition(settings: AgentSamples.Settings(tools: ["code_read", AgentPrompt.AgentToolName])), AgentSamples.Task(), Now);

        Assert.DoesNotContain("give work to other agents", without, StringComparison.Ordinal);
        Assert.DoesNotContain("Asked by", without, StringComparison.Ordinal);
        Assert.Contains("give work to other agents with the agents tool", with, StringComparison.Ordinal);
    }
}
