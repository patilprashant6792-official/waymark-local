using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;

namespace Waymark.Connectors;

/// <summary>
/// Apps with an MCP server: a client to the vendor's on the internet, to one the owner runs on this computer, or to a program Waymark installed and
/// starts for the session.
/// </summary>
/// <param name="handler">Makes the HTTP handler of one session; tests replace it.</param>
/// <param name="ownPorts">Waymark's own ports, which no app on this computer may be.</param>
public sealed class McpConnectorGateway(string version, ILoggerFactory loggers, Func<HttpMessageHandler>? handler = null, IReadOnlyCollection<int>? ownPorts = null) : IConnectorGateway
{
    private const string ClientName = "Waymark";
    private const int MaxErrorChars = 300;
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The owner may be waiting for it (disconnecting closes the program first), and the shipped ones end at once.</summary>
    private static readonly TimeSpan ProgramEnd = TimeSpan.FromSeconds(2);

    /// <summary>How long the owner has to finish the app's sign-in page.</summary>
    public static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

    public async Task<IConnectorSession> OpenAsync(ConnectorTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Program is { } program)
        {
            return await StartAsync(program, ct).ConfigureAwait(false);
        }
        // The client's own limits (per call, per open) bound every request; a response that streams must not be cut by the HttpClient.
        var http = new HttpClient(handler?.Invoke() ?? (target.Local ? ThisComputerHandler.Create(target.Address, ownPorts ?? []) : PublicInternetHandler.Create())) { Timeout = Timeout.InfiniteTimeSpan };
        var limit = target.Page is null ? OpenTimeout : SignInTimeout + OpenTimeout;
        HttpClientTransport? transport = null;
        try
        {
            transport = new HttpClientTransport(await OptionsAsync(target, limit, ct).ConfigureAwait(false), http, loggers, ownsHttpClient: true);
            var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions { ClientInfo = new Implementation { Name = ClientName, Version = version }, InitializationTimeout = limit },
                loggers,
                ct).ConfigureAwait(false);
            return new Session(client, transport);
        }
        catch (Exception ex)
        {
            if (transport is null)
            {
                http.Dispose();
            }
            else
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }

            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                throw;
            }

            throw Translate(ex);
        }
    }

    // The program lives as long as the session: closing its input ends it, and what does not end is stopped with everything it started.
    private async Task<Session> StartAsync(ConnectorProgram program, CancellationToken ct)
    {
        var log = loggers.CreateLogger<McpConnectorGateway>();
        // What it said about its end: the line that names an error, which Node.js follows with a stack and its own version.
        string? said = null;
        var transport = new StdioClientTransport(
            new StdioClientTransportOptions
            {
                Name = ClientName,
                Command = program.File,
                Arguments = [.. program.Arguments],
                WorkingDirectory = program.Folder,
                InheritEnvironmentVariables = false,
                EnvironmentVariables = program.Environment.ToDictionary(pair => pair.Key, pair => (string?)pair.Value),
                ShutdownTimeout = ProgramEnd,
                StandardErrorLines = line =>
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        said = said?.Contains("Error", StringComparison.Ordinal) == true && !line.Contains("Error", StringComparison.Ordinal) ? said : line;
                        log.LogDebug("{Program}: {Line}", Path.GetFileName(program.Arguments.FirstOrDefault()), line);
                    }
                },
            },
            loggers);
        try
        {
            var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions { ClientInfo = new Implementation { Name = ClientName, Version = version }, InitializationTimeout = OpenTimeout },
                loggers,
                ct).ConfigureAwait(false);
            return new Session(client, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw said is null ? Translate(ex) : new ConnectorUnavailableException("Its program did not start: " + ConnectorRules.OneLine(said, MaxErrorChars), ex);
        }
    }
    /// <summary>What went wrong, as one of the two things a caller can act on: sign in again, or try later.</summary>
    internal static Exception Translate(Exception ex)
    {
        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause is ConnectorSignedOutException or ConnectorUnavailableException)
            {
                return cause;
            }

            if (cause is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
            {
                return new ConnectorSignedOutException("The app does not accept the sign-in any more.", ex);
            }
        }

        var message = ex is OperationCanceledException or TimeoutException
            ? "The app did not answer in time."
            : "The app could not be used: " + ConnectorRules.OneLine(ex.Message, MaxErrorChars);
        return new ConnectorUnavailableException(message, ex);
    }

    private static async Task<HttpClientTransportOptions> OptionsAsync(ConnectorTarget target, TimeSpan limit, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(target.Headers, StringComparer.OrdinalIgnoreCase);
        if (target.SignIn == ConnectorSignIn.Token)
        {
            var token = await target.Secrets.ReadAsync(ConnectorSecrets.Token, ct).ConfigureAwait(false)
                ?? throw new ConnectorSignedOutException("The access token is missing or can no longer be read on this computer.");
            headers["Authorization"] = "Bearer " + token;
        }

        return new HttpClientTransportOptions
        {
            Endpoint = target.Address,
            Name = ClientName,
            TransportMode = HttpTransportMode.StreamableHttp,
            ConnectionTimeout = limit,
            // Waymark reads the tool list itself, so a vendor's app does not need to call it back. One on this computer may: Playwright's server, for
            // example, ends a session (and closes its browser) when its pings, which come over this stream, are not answered.
            EnableStandaloneGetStream = target.Local,
            AdditionalHeaders = headers,
            OAuth = target.SignIn is ConnectorSignIn.Browser or ConnectorSignIn.OwnApp ? await OAuthAsync(target, ct).ConfigureAwait(false) : null,
        };
    }

    private static async Task<ClientOAuthOptions> OAuthAsync(ConnectorTarget target, CancellationToken ct)
    {
        var options = new ClientOAuthOptions
        {
            RedirectUri = target.RedirectAddress,
            TokenCache = new ConnectorSignInCache(target.Secrets),
            AuthorizationCallbackHandler = async (context, cancel) =>
            {
                if (target.Page is null)
                {
                    throw new ConnectorSignedOutException("The sign-in has ended.");
                }

                var answer = await target.Page.ShowAsync(context.AuthorizationUri, cancel).ConfigureAwait(false);
                return new AuthorizationResult { Code = answer.Code, State = answer.State, Iss = answer.Issuer };
            },
        };
        if (target.Scopes.Count > 0)
        {
            options.Scopes = target.Scopes;
        }

        foreach (var (name, value) in target.SignInParameters)
        {
            options.AdditionalAuthorizationParameters[name] = value;
        }

        if (target.SignIn == ConnectorSignIn.OwnApp)
        {
            options.ClientId = await target.Secrets.ReadAsync(ConnectorSecrets.ClientId, ct).ConfigureAwait(false)
                ?? throw new ConnectorSignedOutException("The client ID is missing or can no longer be read on this computer.");
            options.ClientSecret = await target.Secrets.ReadAsync(ConnectorSecrets.ClientSecret, ct).ConfigureAwait(false);
        }
        else
        {
            options.DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = ClientName };
        }

        return options;
    }

    private sealed class Session(McpClient client, HttpClientTransport? transport) : IConnectorSession
    {
        public async Task<IReadOnlyList<RemoteConnectorTool>> ListToolsAsync(CancellationToken ct)
        {
            try
            {
                var tools = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
                return [.. tools.Select(tool => ToRemote(tool.ProtocolTool))];
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw Translate(ex);
            }
        }

        public async Task<ConnectorCallResult> CallAsync(string remoteName, IDictionary<string, JsonElement>? arguments, CancellationToken ct)
        {
            var values = (arguments ?? new Dictionary<string, JsonElement>()).ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal);
            try
            {
                var result = await client.CallToolAsync(remoteName, values, cancellationToken: ct).ConfigureAwait(false);
                return new ConnectorCallResult(TextOf(result), result.IsError == true);
            }
            catch (McpProtocolException ex)
            {
                // The app answered, with a refusal of its own (unknown tool, bad arguments): the agent can act on it.
                return new ConnectorCallResult(ConnectorRules.OneLine(ex.Message, MaxErrorChars), true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw Translate(ex);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync().ConfigureAwait(false);
            if (transport is not null)
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static RemoteConnectorTool ToRemote(Tool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return new RemoteConnectorTool(tool.Name, tool.Title ?? tool.Annotations?.Title, tool.Description ?? string.Empty, tool.InputSchema.GetRawText(), tool.Annotations?.ReadOnlyHint);
    }

    /// <summary>Every text block in order; other content is named, not dropped silently. A result with data only is given as its JSON.</summary>
    internal static string TextOf(CallToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var text = new StringBuilder();
        foreach (var block in result.Content)
        {
            if (text.Length > 0)
            {
                text.Append("\n\n");
            }

            text.Append(block switch
            {
                TextContentBlock words => words.Text,
                EmbeddedResourceBlock { Resource: TextResourceContents resource } => resource.Text,
                _ => $"[{block.Type} left out]",
            });
        }

        return text.Length == 0 && result.StructuredContent is { } data ? data.GetRawText() : text.ToString();
    }
}
