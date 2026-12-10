namespace Waymark.Host.Edge;

/// <summary>
/// The commands and config entries the Setup page shows for agents on this computer.
/// The access key is always <see cref="KeyPlaceholder"/>: a real key is never put into the page, so nothing secret can be copied from it.
/// </summary>
public static class LocalAgentSnippets
{
    public const string KeyPlaceholder = "YOUR_ACCESS_KEY";
    public const string ServerName = "waymark";

    /// <summary>
    /// Starts Claude Code with every built-in tool switched off (its own file, shell and search tools), so all work goes through Waymark.
    /// MCP tools are not affected by --tools.
    /// </summary>
    public const string ClaudeCodeWaymarkOnly = "claude --tools \"\"";

    /// <summary>The loopback MCP address. Only this computer can reach it.</summary>
    public static string McpUrl(int port)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        return $"http://localhost:{port}/mcp";
    }

    /// <summary>Adds Waymark to Claude Code once, for every folder, with an access key: no browser sign-in, and it works for claude -p.</summary>
    public static string ClaudeCodeAdd(string mcpUrl) =>
        $"claude mcp add --transport http --scope user {ServerName} {Require(mcpUrl)} --header \"Authorization: Bearer {KeyPlaceholder}\"";

    /// <summary>A generic mcpServers entry with the key header.</summary>
    public static string HttpConfigWithKey(string mcpUrl) => $$"""
        {
          "mcpServers": {
            "{{ServerName}}": {
              "type": "http",
              "url": "{{Require(mcpUrl)}}",
              "headers": {
                "Authorization": "Bearer {{KeyPlaceholder}}"
              }
            }
          }
        }
        """;

    /// <summary>Claude Desktop reads only stdio servers, so mcp-remote bridges to the HTTP address and sends the key as a Bearer header.</summary>
    public static string ClaudeDesktopConfig(string mcpUrl) => $$"""
        {
          "mcpServers": {
            "{{ServerName}}": {
              "command": "npx",
              "args": [
                "-y",
                "mcp-remote",
                "{{Require(mcpUrl)}}",
                "--allow-http",
                "--transport",
                "http-only",
                "--header",
                "Authorization:${WAYMARK_AUTH}"
              ],
              "env": {
                "WAYMARK_AUTH": "Bearer {{KeyPlaceholder}}"
              }
            }
          }
        }
        """;

    private static string Require(string mcpUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mcpUrl);
        return mcpUrl;
    }
}
