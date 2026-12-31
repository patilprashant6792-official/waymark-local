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
        Assert.Contains("The owner's instructions for you:" + Environment.NewLine + "Keep flows accurate.", prompt, StringComparison.Ordinal);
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
        Assert.Contains("The owner's instructions for you:" + Environment.NewLine + "Keep flows accurate.", prompt, StringComparison.Ordinal);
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

    [Fact]
    public void EveryAgentIsToldHowToReachTheOwner()
    {
        foreach (var prompt in new[]
        {
            AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(), Now),
            AgentPrompt.Compose(AgentSamples.Definition() with { IdleMinutes = 60 }, AgentSamples.Task(), Now),
            AgentPrompt.ComposeConversation(AgentSamples.Definition(), "Shop"),
        })
        {
            Assert.Contains($"You reach the owner with the tool {WallRules.ToolName}", prompt, StringComparison.Ordinal);
            Assert.Contains(WallRules.HeraldName, prompt, StringComparison.Ordinal);
            Assert.DoesNotContain(AgentReportRules.OwnerHeading + "'", prompt, StringComparison.Ordinal);
        }

        // The one that keeps the wall has nobody to hand its news to.
        var herald = AgentPrompt.Compose(AgentSamples.Definition() with { Settings = AgentSamples.Settings(WallRules.HeraldName) }, AgentSamples.Task(), Now);
        Assert.Contains($"under the heading '{AgentReportRules.OwnerHeading}'", herald, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatIsNewsFromAnAgentIsToldToItAndToNobodyElse()
    {
        var agent = AgentSamples.Definition(settings: AgentSamples.Settings() with { News = "News: a failing build.\r\nRoutine: a build that passed." });

        foreach (var prompt in new[] { AgentPrompt.Compose(agent, AgentSamples.Task(), Now), AgentPrompt.ComposeConversation(agent, "Shop") })
        {
            Assert.Contains("What counts as news from you. This goes before the general rule:\n    News: a failing build.\n    Routine: a build that passed.", prompt, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("What counts as news from you", AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(), Now), StringComparison.Ordinal);
        Assert.DoesNotContain("What counts as news from you", AgentPrompt.Compose(agent with { Settings = agent.Settings with { Name = WallRules.HeraldName } }, AgentSamples.Task(), Now), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AgentTaskSources.Schedule, true)]
    [InlineData(AgentTaskSources.Event, true)]
    [InlineData(AgentTaskSources.Manual, false)]
    [InlineData(AgentTaskSources.Api, false)]
    public void HandingInIsTheLastThingSaidAndOnlyACheckMayStayQuiet(string source, bool quiet)
    {
        const string Last = "Not when the task tells you not to post.";
        const string Quiet = "changed nothing and found nothing.";
        var prompt = AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(source: source), Now);

        Assert.EndsWith(quiet ? Quiet : Last, prompt, StringComparison.Ordinal);
        Assert.True(prompt.IndexOf("Keep flows accurate.", StringComparison.Ordinal) < prompt.IndexOf(Last, StringComparison.Ordinal));
        Assert.EndsWith(Last, AgentPrompt.ComposeConversation(AgentSamples.Definition(), "Shop"), StringComparison.Ordinal);

        var herald = AgentSamples.Definition(settings: AgentSamples.Settings(WallRules.HeraldName));
        Assert.EndsWith("Keep flows accurate.", AgentPrompt.Compose(herald, AgentSamples.Task(source: source), Now), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AgentTaskSources.Schedule, true)]
    [InlineData(AgentTaskSources.Event, true)]
    [InlineData(AgentTaskSources.Manual, false)]
    [InlineData(AgentTaskSources.Agent, false)]
    [InlineData(AgentTaskSources.Api, false)]
    public void OnlyWorkThatStartedByItselfMaySayNothingNew(string source, bool told) =>
        Assert.Equal(told, AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(source: source), Now).Contains(AgentReportRules.QuietLine, StringComparison.Ordinal));

    [Fact]
    public void WhatWaitsForTheOwnerAndWhatTheySaidIsTold()
    {
        var wall = new WallBrief([Question(12, "Pick a name.", null), Question(13, new string('x', 500), null)], [Question(9, "May I delete it?", "Yes, always.")], 0);

        var prompt = AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(), Now, wall);
        var turn = AgentPrompt.ComposeTurn(AgentSamples.Task(prompt: "And tests?") with { ThreadId = 1, ThreadTurn = 2 }, [], 1, Now, wall);

        foreach (var text in new[] { prompt, turn })
        {
            Assert.Contains("Waiting for the owner already", text, StringComparison.Ordinal);
            Assert.Contains("  - 12: Pick a name.", text, StringComparison.Ordinal);
            Assert.DoesNotContain(new string('x', WallRules.BriefChars + 1), text, StringComparison.Ordinal);
            Assert.Contains("  - May I delete it? → Yes, always.", text, StringComparison.Ordinal);
        }

        Assert.EndsWith("And tests?", turn, StringComparison.Ordinal);
        Assert.DoesNotContain("Waiting for the owner already", AgentPrompt.Compose(AgentSamples.Definition(), AgentSamples.Task(), Now, WallBrief.Empty), StringComparison.Ordinal);
    }

    private static WallQuestion Question(long id, string text, string? answer) =>
        new(id, "Shop", text, answer is null ? WallQuestionStatus.Open : WallQuestionStatus.Resolved, false, [], 1, 0, answer, null, null, null, null, null, Now, Now, null);
}
