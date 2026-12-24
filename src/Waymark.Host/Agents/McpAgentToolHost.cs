using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Waymark.Core.Agents;
using Waymark.Host.Edge;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <summary>Opens the tools of one task. Replaceable so the executor can be tested without a server.</summary>
public interface IAgentToolHostFactory
{
    /// <param name="bearer">The task's own bearer value from <see cref="AgentGrants"/>.</param>
    Task<IAgentToolHost> ConnectAsync(string bearer, string clientName, CancellationToken ct);
}

/// <summary>Connects to this Waymark's own MCP listener on loopback, so agent calls take the same path as any client's.</summary>
public sealed class McpAgentToolHostFactory(EdgeOptions edge, ILoggerFactory loggers) : IAgentToolHostFactory
{
    public Uri Endpoint => new($"http://127.0.0.1:{edge.McpPort}/mcp");

    public async Task<IAgentToolHost> ConnectAsync(string bearer, string clientName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bearer);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = Endpoint,
                Name = clientName,
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + bearer },
            },
            loggers);
        try
        {
            var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions { ClientInfo = new Implementation { Name = clientName, Version = AppInfo.Version } },
                loggers,
                ct).ConfigureAwait(false);
            return new McpAgentToolHost(client, transport);
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>
/// How a result tells an agent's own run which audit row its call became, so the transcript can open the whole input and output. Only Waymark's
/// agents get it: another client has no use for the number.
/// </summary>
public static class AgentCallMeta
{
    public const string Key = "waymark/callId";

    /// <summary>Puts the call's number on the result when an agent made the call and the audit row was written.</summary>
    public static void Stamp(AgentGrants grants, ClaimsPrincipal? user, CallToolResult result, long? callId)
    {
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(result);
        if (callId is not { } id || grants.FromUser(user).Grant is null)
        {
            return;
        }

        result.Meta ??= new JsonObject();
        result.Meta[Key] = id;
    }

    public static long? Read(CallToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Meta?[Key] is JsonValue value && value.TryGetValue<long>(out var id) && id > 0 ? id : null;
    }
}
/// <summary>The tools of one task over MCP. A tool's failure comes back as an error result for the model; only cancellation throws.</summary>
public sealed class McpAgentToolHost(McpClient client, IAsyncDisposable transport) : IAgentToolHost
{
    private const int MaxErrorChars = 1_000;

    public async Task<IReadOnlyList<ModelToolSpec>> ListToolsAsync(CancellationToken ct)
    {
        var tools = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
        return [.. tools.Select(tool => new ModelToolSpec(tool.ProtocolTool.Name, tool.ProtocolTool.Description ?? string.Empty, tool.ProtocolTool.InputSchema.Clone()))];
    }

    public async Task<AgentToolOutput> CallAsync(string name, JsonElement arguments, CancellationToken ct)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in arguments.EnumerateObject())
            {
                values[property.Name] = property.Value.Clone();
            }
        }

        try
        {
            var result = await client.CallToolAsync(name, values, cancellationToken: ct).ConfigureAwait(false);
            return new AgentToolOutput(TextOf(result), result.IsError == true, AgentCallMeta.Read(result));
        }
        catch (McpException ex)
        {
            return new AgentToolOutput(Cut(ex.Message), true);
        }
        catch (HttpRequestException ex)
        {
            return new AgentToolOutput($"Waymark's MCP endpoint could not be reached ({ex.HttpRequestError}).", true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await client.DisposeAsync().ConfigureAwait(false);
        await transport.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Every text block, in order; other content is named, not dropped silently.</summary>
    public static string TextOf(CallToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var text = new StringBuilder();
        foreach (var block in result.Content)
        {
            if (text.Length > 0)
            {
                text.Append("\n\n");
            }

            text.Append(block is TextContentBlock textBlock ? textBlock.Text : $"[{block.GetType().Name.Replace("ContentBlock", string.Empty, StringComparison.Ordinal).ToLowerInvariant()} content left out]");
        }

        return text.ToString();
    }

    private static string Cut(string message) => message.Length <= MaxErrorChars ? message : message[..MaxErrorChars];
}
