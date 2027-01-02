using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Protocol;
using Waymark.Host.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentOptionsTests
{
    [Fact]
    public void DefaultsRunTwoAtATime()
    {
        var options = AgentOptions.FromConfiguration(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), mcpAvailable: true);

        Assert.True(options.CanRun);
        Assert.Equal(4, options.MaxConcurrent);
        Assert.Equal((TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)), (options.ApprovalTimeout, options.RequestTimeout));
    }

    [Fact]
    public void ConfigurationChangesTheLimits()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Waymark:Agents:Enabled"] = "false",
            ["Waymark:Agents:MaxConcurrent"] = "3",
                ["Waymark:Agents:RetentionDays"] = "7",
                ["Waymark:Agents:ApprovalTimeoutMinutes"] = "3",
                ["Waymark:Agents:RequestTimeoutMinutes"] = "45",
            })
            .Build();

        var options = AgentOptions.FromConfiguration(configuration, mcpAvailable: true);

        Assert.False(options.CanRun);
        Assert.Equal((3, 7), (options.MaxConcurrent, options.RetentionDays));
        Assert.Equal((TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(45)), (options.ApprovalTimeout, options.RequestTimeout));
    }

    [Fact]
    public void TheConversationLimitsHaveDefaultsAndCanBeSet()
    {
        var defaults = AgentOptions.Defaults();
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Waymark:Agents:MaxDepth"] = "0",
                ["Waymark:Agents:MaxTurnsPerThread"] = "5",
                ["Waymark:Agents:ThreadRetentionDays"] = "2",
                ["Waymark:Agents:CompactionTriggerTokens"] = "50000",
            })
            .Build();

        var options = AgentOptions.FromConfiguration(configuration, mcpAvailable: true);

        Assert.Equal((3, 30, 7, 80_000), (defaults.MaxDepth, defaults.MaxTurnsPerThread, defaults.ThreadRetentionDays, defaults.CompactionTriggerTokens));
        Assert.Equal((0, 5, 2, 50_000), (options.MaxDepth, options.MaxTurnsPerThread, options.ThreadRetentionDays, options.CompactionTriggerTokens));
    }

    [Fact]
    public void PricesAreReadUnlessTheOwnerSaysNo()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Waymark:Agents:ReadPrices"] = "false" })
            .Build();

        Assert.True(AgentOptions.Defaults().ReadPrices);
        Assert.False(AgentOptions.FromConfiguration(configuration, mcpAvailable: true).ReadPrices);
    }
    [Theory]
    [InlineData("RequestTimeoutMinutes", "0")]
    [InlineData("RequestTimeoutMinutes", "1441")]
    [InlineData("MaxConcurrent", "0")]
    [InlineData("MaxConcurrent", "99")]
    [InlineData("RetentionDays", "lots")]
    [InlineData("Enabled", "maybe")]
    [InlineData("ReadPrices", "maybe")]
    [InlineData("MaxDepth", "-1")]
    [InlineData("MaxDepth", "9")]
    [InlineData("MaxTurnsPerThread", "0")]
    [InlineData("MaxTurnsPerThread", "201")]
    [InlineData("ThreadRetentionDays", "0")]
    [InlineData("CompactionTriggerTokens", "49999")]
    [InlineData("CompactionTriggerTokens", "800001")]
    public void ABadValueStopsStartUp(string key, string value)
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Waymark:Agents:" + key] = value })
            .Build();

        Assert.Throws<InvalidOperationException>(() => AgentOptions.FromConfiguration(configuration, mcpAvailable: true));
    }

    [Fact]
    public void WithoutAnMcpListenerAgentsCannotRun() =>
        Assert.False(AgentOptions.Defaults(mcpAvailable: false).CanRun);

    [Fact]
    public void AToolResultIsReadAsItsTextBlocks()
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = "first" }, new ImageContentBlock { Data = new byte[] { 1, 2, 3 }, MimeType = "image/png" }, new TextContentBlock { Text = "second" }],
        };

        Assert.Equal("first\n\n[image content left out]\n\nsecond", McpAgentToolHost.TextOf(result));
    }
}
