using System.Text.Json;
using Waymark.Core.Connectors;

namespace Waymark.Connectors.Abstractions;

/// <summary>
/// Opens a session with one connected app. Vendor apps are reached over the internet; a connector Waymark builds itself (a database, later) is
/// another implementation. Everything else about a connector is shared: its agent, its tools' switches, approvals, audit and what Claude is told.
/// </summary>
public interface IConnectorGateway
{
    /// <exception cref="ConnectorSignedOutException">The app does not accept the sign-in.</exception>
    /// <exception cref="ConnectorUnavailableException">The app could not be reached or did not answer as an MCP server does.</exception>
    Task<IConnectorSession> OpenAsync(ConnectorTarget target, CancellationToken ct);
}

/// <summary>An open connection to one app. Safe to use from several calls at once.</summary>
public interface IConnectorSession : IAsyncDisposable
{
    Task<IReadOnlyList<RemoteConnectorTool>> ListToolsAsync(CancellationToken ct);

    /// <summary>A tool that fails returns IsError with the app's own words; only a broken connection throws.</summary>
    Task<ConnectorCallResult> CallAsync(string remoteName, IDictionary<string, JsonElement>? arguments, CancellationToken ct);
}

public sealed record ConnectorCallResult(string Text, bool IsError);

/// <summary>Where a connector is and how to sign in to it.</summary>
/// <param name="Headers">Sent with every request; they may hold a token, so they are never logged.</param>
/// <param name="Page">Shows the app's sign-in page to the owner. Null when nobody is there to sign in: then a needed sign-in ends the call.</param>
/// <param name="Local">The owner connected an app on this computer: only then may the address be a loopback one, and then nothing else is reached.</param>
/// <param name="Program">Set for an app Waymark installed: the session starts this program instead of reaching the address.</param>
public sealed record ConnectorTarget(
    Uri Address,
    ConnectorSignIn SignIn,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<string> Scopes,
    IReadOnlyDictionary<string, string> SignInParameters,
    Uri RedirectAddress,
    IConnectorSecrets Secrets,
    IConnectorSignInPage? Page = null,
    bool Local = false,
    ConnectorProgram? Program = null);

/// <summary>Where one connector's sign-in is kept: encrypted in the database, or in memory until a new connection has succeeded.</summary>
public interface IConnectorSecrets
{
    Task<string?> ReadAsync(string kind, CancellationToken ct);

    Task WriteAsync(string kind, string value, CancellationToken ct);
}

/// <summary>Shows the app's sign-in page to the owner and waits until the app sends them back.</summary>
public interface IConnectorSignInPage
{
    Task<ConnectorSignInAnswer> ShowAsync(Uri page, CancellationToken ct);
}

/// <summary>What the app sent back with the owner.</summary>
public sealed record ConnectorSignInAnswer(string Code, string? State, string? Issuer);

public sealed class ConnectorSignedOutException(string message, Exception? inner = null) : Exception(message, inner);

/// <param name="notCarriedOut">The app cannot have done what was asked: it was never reached, or it answered with a refusal.</param>
public sealed class ConnectorUnavailableException(string message, Exception? inner = null, bool notCarriedOut = false) : Exception(message, inner)
{
    public bool NotCarriedOut { get; } = notCarriedOut;
}
