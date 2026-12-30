using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentRulesTests
{
    [Theory]
    [InlineData("memory-curator", true)]
    [InlineData("a1", true)]
    [InlineData("x", false)]
    [InlineData("-lead", false)]
    [InlineData("trail-", false)]
    [InlineData("double--hyphen", false)]
    [InlineData("Upper", false)]
    [InlineData("has space", false)]
    [InlineData("under_score", false)]
    [InlineData(null, false)]
    public void NamesAreLowerCaseWordsJoinedBySingleHyphens(string? name, bool valid) =>
        Assert.Equal(valid, AgentRules.IsValidName(name));

    [Fact]
    public void ANameLongerThanFortyCharactersIsRefused() =>
        Assert.False(AgentRules.IsValidName(new string('a', AgentRules.MaxNameLength + 1)));

    [Fact]
    public void NormalizeCleansTheInput()
    {
        var input = AgentSamples.Settings(name: "  Memory-Curator ", tools: ["Code_Read", "memory_recall", "code_read", " "], workspaces: ["Shop", "shop", " Api "]) with
        {
            Provider = " Anthropic ",
            Model = " claude-haiku-5-5 ",
            Instructions = "  Work.  ",
            Description = "line\u0007 one ",
        };

        var errors = AgentRules.Normalize(input, out var clean);

        Assert.Empty(errors);
        Assert.Equal("memory-curator", clean.Name);
        Assert.Equal("anthropic", clean.Provider);
        Assert.Equal("claude-haiku-5-5", clean.Model);
        Assert.Equal("Work.", clean.Instructions);
        Assert.Equal("line one", clean.Description);
        Assert.Equal(["code_read", "memory_recall"], clean.Tools);
        Assert.Equal(["Shop", "Api"], clean.Workspaces);
    }

    [Fact]
    public void EveryProblemIsListedAtOnce()
    {
        var input = new AgentSettings("X", new string('d', 301), "", "has space", "", [], ["*"], AgentApprovalMode.Auto, new AgentLimits(0, 5, -1), [.. Enumerable.Range(1, AgentRules.MaxDelegates + 1).Select(i => (long)i)], true);

        var errors = AgentRules.Normalize(input, out _);

        Assert.Contains(errors, e => e.Contains("name", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("description", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("provider", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("model", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("instructions", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("tool", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("workspaces by name", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("Max turns", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("time limit", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("budget", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains($"at most {AgentRules.MaxDelegates} other agents", StringComparison.Ordinal));
    }

    [Fact]
    public void TheAgentsItMayCallAreSortedWithoutDuplicatesOrNonIds()
    {
        var errors = AgentRules.Normalize(AgentSamples.Settings(delegates: [9, 3, 9, 0, -2]), out var clean);

        Assert.Empty(errors);
        Assert.Equal([3L, 9L], clean.Delegates);
    }

    [Fact]
    public void AnUnknownToolNameShapeIsRefused()
    {
        var errors = AgentRules.Normalize(AgentSamples.Settings(tools: ["code-read!"]), out _);

        Assert.Contains(errors, e => e.Contains("is not a tool name", StringComparison.Ordinal));
    }

    [Fact]
    public void WaymarkGuideIsDroppedFromTheSavedTools()
    {
        var errors = AgentRules.Normalize(AgentSamples.Settings(tools: ["code_read", "WAYMARK_GUIDE", " waymark_guide "]), out var clean);

        Assert.Empty(errors);
        Assert.Equal(["code_read"], clean.Tools);
    }

    [Fact]
    public void WaymarkGuideAloneLeavesNoTool()
    {
        var errors = AgentRules.Normalize(AgentSamples.Settings(tools: ["waymark_guide"]), out _);

        Assert.Contains(errors, e => e.Contains("at least one tool", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "Say what the agent should do.")]
    [InlineData("   ", "Say what the agent should do.")]
    [InlineData("Do it.", null)]
    public void PromptsMustSaySomething(string? prompt, string? error) => Assert.Equal(error, AgentRules.PromptError(prompt));

    [Fact]
    public void APromptOverTheLimitIsRefused() =>
        Assert.NotNull(AgentRules.PromptError(new string('p', AgentRules.MaxPromptLength + 1)));

    [Fact]
    public void AnEmptyWorkspaceListAllowsEveryWorkspace()
    {
        Assert.True(AgentRules.AllowsWorkspace([], "Anything"));
        Assert.True(AgentRules.AllowsWorkspace(["Shop"], "SHOP"));
        Assert.False(AgentRules.AllowsWorkspace(["Shop"], "Api"));
    }

    [Theory]
    [InlineData("first\nsecond", "first second")]
    [InlineData("first \r\n\t second", "first second")]
    [InlineData("\u0007 bell\n", "bell")]
    [InlineData("two  spaces stay", "two  spaces stay")]
    [InlineData(null, "")]
    public void ALineBreakNeverGluesTwoWordsTogether(string? text, string line)
    {
        Assert.Equal(line, AgentRules.OneLine(text));
        _ = AgentRules.Normalize(AgentSamples.Settings() with { Description = text! }, out var clean);
        Assert.Equal(line, clean.Description);
        _ = AgentJobRules.Normalize(AgentSamples.Job(name: text!), [], DateTimeOffset.UnixEpoch, out var job);
        Assert.Equal(line, job.Name);
    }
    [Fact]
    public void TheClientIdNamesTheAgent() => Assert.Equal("agent:memory-curator", AgentSamples.Definition().ClientId);

    [Fact]
    public void UsageAddsUpAndTotalsEveryKind()
    {
        var sum = new AgentUsage(1, 2, 3, 4).Add(new AgentUsage(10, 20, 30, 40));

        Assert.Equal(new AgentUsage(11, 22, 33, 44), sum);
        Assert.Equal(110, sum.Total);
    }
}
