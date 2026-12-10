using System.Text.Json;
using Waymark.Host.Edge;

namespace Waymark.Tests.Edge;

public sealed class LocalAgentSnippetsTests
{
    private const string Url = "http://localhost:47101/mcp";

    [Fact]
    public void McpUrlIsTheLoopbackAddress()
    {
        Assert.Equal(Url, LocalAgentSnippets.McpUrl(47101));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void McpUrlRefusesAPortOutOfRange(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalAgentSnippets.McpUrl(port));
    }

    [Fact]
    public void AddCommandUsesTheKeyForEveryFolder()
    {
        Assert.Equal(
            "claude mcp add --transport http --scope user waymark http://localhost:47101/mcp --header \"Authorization: Bearer YOUR_ACCESS_KEY\"",
            LocalAgentSnippets.ClaudeCodeAdd(Url));
    }

    [Fact]
    public void WaymarkOnlyCommandSwitchesOffEveryBuiltInTool()
    {
        Assert.Equal("claude --tools \"\"", LocalAgentSnippets.ClaudeCodeWaymarkOnly);
        Assert.DoesNotContain("mcp__", LocalAgentSnippets.ClaudeCodeWaymarkOnly);
    }

    [Fact]
    public void HttpConfigIsValidJsonWithTheKeyHeader()
    {
        using var doc = JsonDocument.Parse(LocalAgentSnippets.HttpConfigWithKey(Url));
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("waymark");

        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal(Url, server.GetProperty("url").GetString());
        Assert.Equal("Bearer YOUR_ACCESS_KEY", server.GetProperty("headers").GetProperty("Authorization").GetString());
    }

    [Fact]
    public void ClaudeDesktopConfigIsValidJsonBridgedThroughMcpRemote()
    {
        using var doc = JsonDocument.Parse(LocalAgentSnippets.ClaudeDesktopConfig(Url));
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("waymark");
        var args = server.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToList();

        Assert.Equal("npx", server.GetProperty("command").GetString());
        Assert.Contains("mcp-remote", args);
        Assert.Contains(Url, args);
        Assert.Contains("Authorization:${WAYMARK_AUTH}", args);
        Assert.Equal("Bearer YOUR_ACCESS_KEY", server.GetProperty("env").GetProperty("WAYMARK_AUTH").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EverySnippetRefusesAMissingAddress(string? url)
    {
        Assert.ThrowsAny<ArgumentException>(() => LocalAgentSnippets.ClaudeCodeAdd(url!));
        Assert.ThrowsAny<ArgumentException>(() => LocalAgentSnippets.HttpConfigWithKey(url!));
        Assert.ThrowsAny<ArgumentException>(() => LocalAgentSnippets.ClaudeDesktopConfig(url!));
    }

    [Fact]
    public void NoSnippetCarriesARealKey()
    {
        string[] all =
        [
            LocalAgentSnippets.ClaudeCodeAdd(Url),
            LocalAgentSnippets.ClaudeCodeWaymarkOnly,
            LocalAgentSnippets.HttpConfigWithKey(Url),
            LocalAgentSnippets.ClaudeDesktopConfig(Url),
        ];

        Assert.All(all, s => Assert.DoesNotContain("smk_", s));
    }
}
