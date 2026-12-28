using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;
using Waymark.Host.Edge;

namespace Waymark.Host.Cli;

/// <summary>
/// waymark mcp: for a client that can only start a program (stdio). It connects that client to the Waymark that already runs on this computer, so several
/// clients share one Waymark, its approvals and its agents. It signs in with an access key, like every other client that cannot open a browser.
/// </summary>
public static class BridgeProgram
{
    public const string KeyVariable = "WAYMARK_ACCESS_KEY";

    // A tool call answers within a minute; this only ends a call to a Waymark that hangs.
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <returns>False when Waymark's side ended by itself, so the client should start a new bridge.</returns>
    public static async Task<bool> RunAsync(EdgeOptions edge, string? accessKey, TextWriter error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edge);
        var key = accessKey?.Trim();

        // Never through a proxy: the address is this computer, and the request carries the key.
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = ConnectTimeout }) { Timeout = AnswerTimeout };
        await using var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri($"http://127.0.0.1:{edge.McpPort}/mcp"),
                Name = PackageLayout.CommandName,
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false,
                AdditionalHeaders = string.IsNullOrEmpty(key) ? null : new Dictionary<string, string> { ["Authorization"] = "Bearer " + key }
            },
            http,
            NullLoggerFactory.Instance,
            ownsHttpClient: false);
        await using var waymark = await transport.ConnectAsync(ct);
        await using var client = new StdioServerTransport(PackageLayout.CommandName, NullLoggerFactory.Instance);

        var refusal = string.IsNullOrEmpty(key) ? MissingKey(edge) : null;
        return await new StdioBridge(client, waymark, refusal, failure => Explain(failure, edge), error).RunAsync(ct);
    }

    internal static string MissingKey(EdgeOptions edge) =>
        $"Waymark needs an access key. Install Waymark first if you have not (dotnet tool install -g {PackageLayout.PackageId}, then waymark install). Then create a key at {KeyPage(edge)} and set it as {KeyVariable} for this server in your MCP client.";

    /// <summary>What a failed call means for the person who reads it in the client. The key is never part of it.</summary>
    internal static string Explain(Exception failure, EdgeOptions edge) => failure switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
            $"Waymark refused the access key: it is wrong, expired or revoked. Create a new one at {KeyPage(edge)} and set it as {KeyVariable}.",
        HttpRequestException { StatusCode: { } status } => $"Waymark answered with an error (HTTP {(int)status}). Its Live page may say why.",
        HttpRequestException => $"Waymark is not running on this computer (port {edge.McpPort}). Run 'waymark start', or 'waymark install' if it is not installed yet.",
        OperationCanceledException => "Waymark did not answer in time.",
        _ => $"Waymark could not be asked ({failure.GetType().Name})."
    };

    private static string KeyPage(EdgeOptions edge) => $"http://localhost:{edge.AdminPort}/access-keys";
}
