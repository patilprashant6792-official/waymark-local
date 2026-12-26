using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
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
/// <param name="openTimeout">How long starting a session and reading the tool list may take, each; tests shorten it.</param>
public sealed class McpConnectorGateway(
    string version, ILoggerFactory loggers, Func<HttpMessageHandler>? handler = null, IReadOnlyCollection<int>? ownPorts = null, TimeSpan? openTimeout = null) : IConnectorGateway
{
    private const string ClientName = "Waymark";
    private const int MaxErrorChars = 300;
    private const string CheckAddress = "Check the address: the app's documentation names it, and it often ends in /mcp.";

    /// <summary>An app that answers at all does so within seconds.</summary>
    private readonly TimeSpan _openTimeout = openTimeout ?? TimeSpan.FromSeconds(30);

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
        // Only a sign-in on the app's own page waits for the owner; an open app has nothing to wait for.
        var limit = target is { Page: not null, SignIn: ConnectorSignIn.Browser or ConnectorSignIn.OwnApp } ? SignInTimeout + _openTimeout : _openTimeout;
        HttpClientTransport? transport = null;
        try
        {
            transport = new HttpClientTransport(await OptionsAsync(target, limit, ct).ConfigureAwait(false), http, loggers, ownsHttpClient: true);
            var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions { ClientInfo = new Implementation { Name = ClientName, Version = version }, InitializationTimeout = limit },
                loggers,
                ct).ConfigureAwait(false);
            return new Session(client, transport, _openTimeout);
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

            throw Translate(ex, opening: true);
        }
    }

    // The program lives as long as the session: closing its input ends it, and what does not end is stopped with everything it started.
    private async Task<Session> StartAsync(ConnectorProgram program, CancellationToken ct)
    {
        var log = loggers.CreateLogger<McpConnectorGateway>();
        // What it said about its end: the line that names an error, which Node.js follows with a stack and its own version.
        string? said = null;
        var running = AppProcess.Start(
            program,
            line =>
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    said = said?.Contains("Error", StringComparison.Ordinal) == true && !line.Contains("Error", StringComparison.Ordinal) ? said : line;
                    log.LogDebug("{Program}: {Line}", Path.GetFileName(program.Arguments.FirstOrDefault()), line);
                }
            },
            ProgramEnd);
        try
        {
            var client = await McpClient.CreateAsync(
                new StreamClientTransport(running.Input, running.Output, loggers),
                new McpClientOptions { ClientInfo = new Implementation { Name = ClientName, Version = version }, InitializationTimeout = _openTimeout },
                loggers,
                ct).ConfigureAwait(false);
            return new Session(client, null, _openTimeout, running);
        }
        catch (Exception ex)
        {
            // Ended before its reason is read, so that all of it has arrived.
            await running.DisposeAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                throw;
            }

            throw said is null ? Translate(ex) : new ConnectorUnavailableException("Its program did not start: " + ConnectorRules.OneLine(said, MaxErrorChars), ex);
        }
    }

    /// <summary>
    /// What went wrong, as one of the two things a caller can act on: sign in again, or try later. The owner reads the message, so it says what is wrong
    /// and what to do; the technical words stay in the inner exception, which is logged.
    /// </summary>
    /// <param name="opening">No session was open yet: an answer that is none of MCP's then means that the address is a wrong one.</param>
    internal static Exception Translate(Exception ex, bool opening = false)
    {
        var causes = new List<Exception>();
        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            causes.Add(cause);
        }

        if (causes.Find(cause => cause is ConnectorSignedOutException or ConnectorUnavailableException) is { } own)
        {
            return own;
        }

        var requests = causes.OfType<HttpRequestException>().ToList();
        if (requests.Select(request => request.StatusCode).FirstOrDefault(status => status is not null) is { } answered)
        {
            return answered == HttpStatusCode.Unauthorized
                ? new ConnectorSignedOutException("The app does not accept the sign-in any more.", ex)
                : new ConnectorUnavailableException(StatusText((int)answered, opening), ex, IsRefusal((int)answered));
        }

        if (causes.Exists(cause => cause is AuthenticationException) || requests.Exists(request => request.HttpRequestError == HttpRequestError.SecureConnectionError))
        {
            return new ConnectorUnavailableException(
                "No secure connection could be made: the app's certificate is not valid, or it does not use https on this port. For an app on this computer without https, begin the address with http://.", ex, true);
        }

        var sockets = causes.OfType<SocketException>().Select(socket => socket.SocketErrorCode).ToList();
        if (sockets.Exists(code => code is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain) || requests.Exists(request => request.HttpRequestError == HttpRequestError.NameResolutionError))
        {
            return new ConnectorUnavailableException("The name in the address is not known. Check it for a typing mistake, and check this computer's internet connection.", ex, true);
        }

        if (ex is OperationCanceledException or TimeoutException)
        {
            return new ConnectorUnavailableException("The app did not answer in time.", ex);
        }

        if (requests.Exists(request => request.HttpRequestError == HttpRequestError.ConnectionError))
        {
            return new ConnectorUnavailableException("The app could not be reached: nothing takes connections at its address. It may be down, or the address is wrong.", ex, true);
        }

        if (causes.OfType<McpProtocolException>().FirstOrDefault() is { } refusal)
        {
            return new ConnectorUnavailableException("The app answered with an error: " + ConnectorRules.OneLine(refusal.Message, MaxErrorChars), ex);
        }

        if (opening)
        {
            return new ConnectorUnavailableException("Something answers at this address, but not as an MCP server does. " + CheckAddress, ex, true);
        }

        return new ConnectorUnavailableException(
            causes.Exists(cause => cause is McpException or IOException or HttpRequestException)
                ? "The app broke off without an answer."
                : "The app could not be used: " + ConnectorRules.OneLine(ex.Message, MaxErrorChars),
            ex);
    }

    // The number stays: it is what the app's maker asks for. The app's own page of HTML does not.
    private static string StatusText(int status, bool opening) => status switch
    {
        < 400 => $"The address sends Waymark on to another one ({status}), which it does not follow. Use the address the app's documentation names.",
        (int)HttpStatusCode.Forbidden => $"The app refuses Waymark ({status}). It may not be open to everyone.",
        (int)HttpStatusCode.TooManyRequests => $"The app is asked too often just now ({status}). Try again in a few minutes.",
        >= 500 => $"The app has a problem of its own ({status}). Try again later.",
        _ when opening => $"No MCP server answers at this address ({status}). {CheckAddress}",
        (int)HttpStatusCode.NotFound => $"The app no longer knows this session ({status}). The next call starts a new one.",
        _ => $"The app refused the call ({status}).",
    };

    // A redirect or a refusal is an answer instead of the work. After a time-out or a failure of its own, the app may have done it all the same.
    private static bool IsRefusal(int status) => status is >= 300 and < 500 and not (int)HttpStatusCode.RequestTimeout;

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

    private sealed class Session(McpClient client, HttpClientTransport? transport, TimeSpan listTimeout, AppProcess? program = null) : IConnectorSession
    {
        public async Task<IReadOnlyList<RemoteConnectorTool>> ListToolsAsync(CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(listTimeout);
            try
            {
                var tools = await client.ListToolsAsync(cancellationToken: limit.Token).ConfigureAwait(false);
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
            // The program first: its end is what lets the client finish reading.
            if (program is not null)
            {
                await program.DisposeAsync().ConfigureAwait(false);
            }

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
