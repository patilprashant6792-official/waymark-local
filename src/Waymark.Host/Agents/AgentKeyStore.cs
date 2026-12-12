using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Waymark.Core.Settings;

namespace Waymark.Host.Agents;

/// <param name="LastFour">The last four characters, shown to tell keys apart; null for a very short key.</param>
/// <param name="Unreadable">A key is saved but can no longer be decrypted here (the key ring changed): it must be entered again.</param>
public sealed record AgentKeyInfo(string Provider, bool Saved, string? LastFour, bool Unreadable);

/// <summary>
/// The model providers' API keys, one setting per provider ('agents.key.anthropic'), each encrypted with ASP.NET Data Protection under its own purpose,
/// like the embedding keys and the ngrok authtoken. The plain key is only ever handed to the provider's client; it is never logged or shown.
/// </summary>
public sealed class AgentKeyStore(IConfigStore config, IDataProtectionProvider protection, ILogger<AgentKeyStore> logger)
{
    public const string SettingPrefix = "agents.key.";
    private const int HintLength = 4;
    private const int MaxKeyChars = 512;

    public static string SettingOf(string provider) => SettingPrefix + provider;

    public async Task<string?> GetAsync(string provider, CancellationToken ct)
    {
        var (value, _) = await ReadAsync(provider, ct);
        return value;
    }

    public async Task<AgentKeyInfo> GetInfoAsync(string provider, CancellationToken ct)
    {
        var (value, unreadable) = await ReadAsync(provider, ct);
        return value is null
            ? new AgentKeyInfo(provider, false, null, unreadable)
            : new AgentKeyInfo(provider, true, value.Length > HintLength * 2 ? value[^HintLength..] : null, false);
    }

    /// <exception cref="ArgumentException">Empty, too long, or holding white space or control characters.</exception>
    public async Task SetAsync(string provider, string key, string changedBy, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        var clean = (key ?? string.Empty).Trim();
        if (clean.Length == 0 || clean.Length > MaxKeyChars || clean.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new ArgumentException("Paste the API key as one piece of text, without spaces or line breaks.", nameof(key));
        }

        var json = JsonSerializer.Serialize<string?>(Protector(provider).Protect(clean));
        await config.SetAsync(SettingScope.Global, SettingOf(provider), json, changedBy, ct);
    }

    public Task ClearAsync(string provider, string changedBy, CancellationToken ct) =>
        config.SetAsync(SettingScope.Global, SettingOf(provider), JsonSerializer.Serialize<string?>(null), changedBy, ct);

    private async Task<(string? Value, bool Unreadable)> ReadAsync(string provider, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        var setting = await config.GetAsync(SettingScope.Global, SettingOf(provider), ct);
        string? protectedValue;
        try
        {
            protectedValue = setting is null ? null : JsonSerializer.Deserialize<string?>(setting.ValueJson);
        }
        catch (JsonException)
        {
            return (null, true);
        }

        if (string.IsNullOrEmpty(protectedValue))
        {
            return (null, false);
        }

        try
        {
            return (Protector(provider).Unprotect(protectedValue), false);
        }
        catch (CryptographicException ex)
        {
            logger.LogWarning(ex, "The saved {Provider} key for agents cannot be decrypted (the key ring changed); it must be entered again.", provider);
            return (null, true);
        }
    }

    private IDataProtector Protector(string provider) => protection.CreateProtector($"Waymark.Agents.Key.{provider}.v1");
}
