using System.Collections.Concurrent;
using System.Text.Json;
using Waymark.Core.Agents;
using Waymark.Core.Settings;

namespace Waymark.Host.Agents;

/// <summary>The models the owner can pick from, and how current that list is.</summary>
/// <param name="ReadUtc">When the provider gave this list; null for the few names Waymark knows without asking.</param>
/// <param name="Problem">Why the last try to read it again failed; null when it worked or was not tried.</param>
public sealed record AgentModelChoices(string Provider, IReadOnlyList<AgentModelInfo> Models, DateTimeOffset? ReadUtc, string? Problem = null)
{
    public AgentModelInfo? Find(string? id) => Models.FirstOrDefault(model => string.Equals(model.Id, id, StringComparison.Ordinal));
}

/// <summary>
/// The models each provider offers, read from the provider itself. The last answer is kept as a setting, so the whole list is there after a restart and
/// while the provider cannot be reached. Listing costs no tokens.
/// </summary>
public sealed class AgentModelCatalog(IAgentProviders providers, AgentKeyStore keys, IConfigStore config, TimeProvider time, ILogger<AgentModelCatalog> logger)
{
    /// <summary>A list younger than this is not read again only because a page opened.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);

    private const string SettingPrefix = "agents.models.";
    private const string Actor = "system";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20), SaveAgain = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<string, AgentModelChoices> _read = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, byte> _stale = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _one = new(1, 1);

    public static string SettingOf(string provider) => SettingPrefix + provider;

    /// <summary>What is known now, without asking the provider.</summary>
    public async Task<AgentModelChoices> GetAsync(string provider, CancellationToken ct)
    {
        if (providers.Find(provider) is not { } found)
        {
            return new AgentModelChoices(provider, [], null);
        }

        if (_read.TryGetValue(found.Id, out var known))
        {
            return known;
        }

        var saved = await SavedAsync(found.Id, ct).ConfigureAwait(false);
        return saved is null ? Suggested(found) : _read.GetOrAdd(found.Id, saved);
    }

    /// <summary>The list read from the provider again, unless it is fresh. When that fails the last one stays, with the reason.</summary>
    /// <param name="force">The owner asked for it.</param>
    public async Task<AgentModelChoices> RefreshAsync(string provider, bool force, CancellationToken ct)
    {
        var known = await GetAsync(provider, ct).ConfigureAwait(false);
        if (providers.Find(provider) is not { } found || (!force && IsFresh(known)))
        {
            return known;
        }

        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another page may have read it while this one waited.
            known = await GetAsync(provider, ct).ConfigureAwait(false);
            if (!force && IsFresh(known))
            {
                return known;
            }

            if (await keys.GetAsync(found.Id, ct).ConfigureAwait(false) is not { } key)
            {
                return known with { Problem = $"No {found.DisplayName} key is saved." };
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Patience);
            try
            {
                var listing = await found.ListModelsAsync(key, limit.Token).ConfigureAwait(false);
                if (listing.Problem is null && listing.Models.Count > 0)
                {
                    return await KeepAsync(found.Id, listing.Models, ct).ConfigureAwait(false);
                }

                logger.LogInformation("The models of {Provider} could not be read: {Problem}", found.Id, listing.Problem ?? "the list was empty");
                return known with { Problem = listing.Problem ?? $"{found.DisplayName} listed no models." };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogInformation("{Provider} did not list its models within {Seconds} s", found.Id, Patience.TotalSeconds);
                return known with { Problem = $"{found.DisplayName} did not answer in time." };
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or ModelProviderException)
            {
                logger.LogWarning(ex, "The models of {Provider} could not be read", found.Id);
                return known with { Problem = $"{found.DisplayName} could not be reached." };
            }
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Takes over a list the provider just gave, such as with a key check.</summary>
    public async Task<AgentModelChoices> KeepAsync(string provider, IReadOnlyList<AgentModelInfo> models, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(models);
        var now = time.GetUtcNow();
        var list = new AgentModelChoices(provider, models, now);
        _read[provider] = list;
        _stale.TryRemove(provider, out _);
        try
        {
            // Each write of a setting is kept in its history, so the same list is not written again only for its time.
            if (await SavedAsync(provider, ct).ConfigureAwait(false) is not { ReadUtc: { } saved } before || now - saved >= SaveAgain || !before.Models.SequenceEqual(models))
            {
                await config.SetAsync(SettingScope.Global, SettingOf(provider), JsonSerializer.Serialize(new Saved(models, now)), Actor, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The list works without it until the next restart.
            logger.LogError(ex, "The models of {Provider} could not be saved", provider);
        }

        return list;
    }

    /// <summary>The key changed: another key may use other models, so the next page asks again.</summary>
    public void Expire(string provider) => _stale[provider] = 0;

    private bool IsFresh(AgentModelChoices list) => list.ReadUtc is { } read && !_stale.ContainsKey(list.Provider) && time.GetUtcNow() - read < Fresh;

    private async Task<AgentModelChoices?> SavedAsync(string provider, CancellationToken ct)
    {
        if (await config.GetAsync(SettingScope.Global, SettingOf(provider), ct).ConfigureAwait(false) is not { } setting)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Saved>(setting.ValueJson) is { Models: { Count: > 0 } models } saved ? new AgentModelChoices(provider, models, saved.ReadUtc) : null;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "The saved models of {Provider} cannot be read; they are asked for again", provider);
            return null;
        }
    }

    private static AgentModelChoices Suggested(IAgentModelProvider provider) => new(provider.Id, [.. provider.SuggestedModels.Select(id => new AgentModelInfo(id, id))], null);

    private sealed record Saved(IReadOnlyList<AgentModelInfo> Models, DateTimeOffset ReadUtc);
}
