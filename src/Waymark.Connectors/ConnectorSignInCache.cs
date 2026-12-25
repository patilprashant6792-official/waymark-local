using System.Text.Json;
using ModelContextProtocol.Authentication;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;

namespace Waymark.Connectors;

/// <summary>Keeps the MCP client's tokens where the connector keeps its sign-in, so they survive a restart and a renewed one replaces the old at once.</summary>
internal sealed class ConnectorSignInCache(IConnectorSecrets secrets) : ITokenCache
{
    public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
    {
        var json = await secrets.ReadAsync(ConnectorSecrets.Tokens, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        Stored? stored;
        try
        {
            stored = JsonSerializer.Deserialize<Stored>(json);
        }
        catch (JsonException)
        {
            // Unreadable tokens are no tokens: the owner signs in again.
            return null;
        }

        return stored?.AccessToken is null
            ? null
            : new TokenContainer
            {
                AccessToken = stored.AccessToken,
                TokenType = stored.TokenType ?? "Bearer",
                RefreshToken = stored.RefreshToken,
                ExpiresIn = stored.ExpiresIn,
                ObtainedAt = stored.ObtainedAt,
                Scope = stored.Scope,
                AuthorizationServer = stored.AuthorizationServer,
                ClientId = stored.ClientId,
                ClientSecret = stored.ClientSecret,
                TokenEndpointAuthMethod = stored.TokenEndpointAuthMethod,
            };
    }

    public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var json = JsonSerializer.Serialize(new Stored(
            tokens.AccessToken,
            tokens.TokenType,
            tokens.RefreshToken,
            tokens.ExpiresIn,
            tokens.ObtainedAt,
            tokens.Scope,
            tokens.AuthorizationServer,
            tokens.ClientId,
            tokens.ClientSecret,
            tokens.TokenEndpointAuthMethod));

        // Not cancellable: many apps accept a refresh token once, so a new pair that is not stored signs the owner out.
        await secrets.WriteAsync(ConnectorSecrets.Tokens, json, CancellationToken.None).ConfigureAwait(false);
    }

    private sealed record Stored(
        string? AccessToken,
        string? TokenType,
        string? RefreshToken,
        int? ExpiresIn,
        DateTimeOffset ObtainedAt,
        string? Scope,
        string? AuthorizationServer,
        string? ClientId,
        string? ClientSecret,
        string? TokenEndpointAuthMethod);
}
