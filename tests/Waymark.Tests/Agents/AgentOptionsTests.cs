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
        Assert.Equal(2, options.MaxConcurrent);
        Assert.Equal(TimeSpan.FromMinutes(10), options.ApprovalTimeout);
    }

    [Fact]
    public void ConfigurationChangesTheLimits()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Waymark:Agents:Enabled"] = "false",
                ["Waymark:Agents:MaxConcurrent"] = "4",
                ["Waymark:Agents:RetentionDays"] = "7",
                ["Waymark:Agents:ApprovalTimeoutMinutes"] = "3",
            })
            .Build();

        var options = AgentOptions.FromConfiguration(configuration, mcpAvailable: true);

        Assert.False(options.CanRun);
        Assert.Equal((4, 7), (options.MaxConcurrent, options.RetentionDays));
        Assert.Equal(TimeSpan.FromMinutes(3), options.ApprovalTimeout);
    }

    [Theory]
    [InlineData("MaxConcurrent", "0")]
    [InlineData("MaxConcurrent", "99")]
    [InlineData("RetentionDays", "lots")]
    [InlineData("Enabled", "maybe")]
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
