using System.Collections.Concurrent;
using System.Text.Json;
using Waymark.Core.Agents;
using Waymark.Core.Settings;

namespace Waymark.Host.Agents.Pricing;

/// <summary>What a provider's models cost, and how current that is.</summary>
/// <param name="Own">Prices the owner set, for models no list has. A listed price goes before one of these.</param>
/// <param name="ReadUtc">When the prices were last read; null when they never were.</param>
/// <param name="Source">Who they were read from.</param>
/// <param name="Problem">What was wrong the last time they were read; null when nothing was.</param>
/// <param name="Changes">The prices that changed lately, the newest first.</param>
public sealed record ModelPriceList(
    string Provider,
    IReadOnlyList<ModelPrice> Listed,
    IReadOnlyList<ModelPrice> Own,
    DateTimeOffset? ReadUtc,
    string? Source,
    string? Problem,
    IReadOnlyList<ModelPriceChange> Changes)
{
    public static ModelPriceList Empty(string provider) => new(provider, [], [], null, null, null, []);

    /// <summary>What a model costs, whether it is named with its date or without; null when nobody says.</summary>
    public ModelPrice? Find(string? model)
    {
        var id = ModelIds.Canonical(model);
        return Listed.FirstOrDefault(price => price.Model == id) ?? Own.FirstOrDefault(price => price.Model == id);
    }

    /// <summary>The price of this model is the owner's own.</summary>
    public bool IsOwn(string? model)
    {
        var id = ModelIds.Canonical(model);
        return Own.Any(price => price.Model == id) && Listed.All(price => price.Model != id);
    }

    public ModelPriceChange? ChangeOf(string? model)
    {
        var id = ModelIds.Canonical(model);
        return Changes.FirstOrDefault(change => change.Model == id);
    }
}

/// <summary>
/// The prices, read from the provider's own list and, when that fails, from the next source. The last ones are kept as a setting, so they are there at
/// once after a restart and while no source answers. Waymark ships no prices of its own: old ones would look as good as live ones. A price that jumps
/// more than tenfold is more likely a page read wrongly, so it counts only once a second source says the same.
/// </summary>
public sealed class ModelPriceCatalog(IEnumerable<IModelPriceSource> sources, IConfigStore config, TimeProvider time, ILogger<ModelPriceCatalog> logger)
{
    /// <summary>Prices younger than this are not read again only because a page opened.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);

    /// <summary>How long a change of price is worth telling.</summary>
    public static readonly TimeSpan ChangeShown = TimeSpan.FromDays(14);

    private const string SettingPrefix = "agents.prices.";
    private const string Actor = "system";
    private const decimal Leap = 10m;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20), SaveAgain = TimeSpan.FromHours(12);

    private readonly IReadOnlyList<IModelPriceSource> _sources = [.. sources];
    private readonly ConcurrentDictionary<string, ModelPriceList> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _one = new(1, 1);

    public static string SettingOf(string provider) => SettingPrefix + provider;

    /// <summary>Whether anybody can be asked what this provider's models cost.</summary>
    public bool HasSource(string provider) => SourcesOf(provider).Any();

    /// <summary>What is known now, without asking anybody.</summary>
    public async Task<ModelPriceList> GetAsync(string provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return _known.TryGetValue(provider, out var known) ? known : _known.GetOrAdd(provider, await SavedAsync(provider, ct).ConfigureAwait(false) ?? ModelPriceList.Empty(provider));
    }

    /// <summary>The prices read again, unless they are fresh. When no source can be read the last ones stay, with the reason.</summary>
    /// <param name="force">The owner asked for it, or its time has come.</param>
    public async Task<ModelPriceList> RefreshAsync(string provider, bool force, CancellationToken ct)
    {
        var known = await GetAsync(provider, ct).ConfigureAwait(false);
        if (!HasSource(provider) || (!force && IsFresh(known)))
        {
            return known;
        }

        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another page may have read them while this one waited.
            known = await GetAsync(provider, ct).ConfigureAwait(false);
            if (!force && IsFresh(known))
            {
                return known;
            }

            var (read, next, problem) = await ReadFirstAsync([.. SourcesOf(provider)], ct).ConfigureAwait(false);
            if (read is not var (source, prices))
            {
                return _known[provider] = known with { Problem = problem };
            }

            var (sure, doubt) = await ConfirmAsync(known, prices, next, ct).ConfigureAwait(false);
            return await KeepAsync(known, sure, source, doubt, ct).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Sets what a model costs that no list has, or takes that price away again.</summary>
    public async Task<ModelPriceList> SetOwnAsync(string provider, string model, ModelRates? rates, string actor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var known = await GetAsync(provider, ct).ConfigureAwait(false);
            var id = ModelIds.Canonical(model);
            var others = known.Own.Where(price => price.Model != id);
            var next = known with { Own = rates is null ? [.. others] : [.. others, new ModelPrice(id, rates)] };
            // Saved first: a price the owner set must not be gone after a restart.
            await SaveAsync(next, actor, ct).ConfigureAwait(false);
            return _known[provider] = next;
        }
        finally
        {
            _one.Release();
        }
    }

    private IEnumerable<IModelPriceSource> SourcesOf(string provider) => _sources.Where(source => string.Equals(source.Provider, provider, StringComparison.OrdinalIgnoreCase));

    private bool IsFresh(ModelPriceList list) => list.ReadUtc is { } read && list.Problem is null && time.GetUtcNow() - read < Fresh;

    /// <summary>The first source that answers, and those behind it.</summary>
    private async Task<((IModelPriceSource Source, IReadOnlyList<ModelPrice> Prices)? Read, IReadOnlyList<IModelPriceSource> Next, string? Problem)> ReadFirstAsync(IReadOnlyList<IModelPriceSource> all, CancellationToken ct)
    {
        string? problem = null;
        for (var index = 0; index < all.Count; index++)
        {
            var (prices, why) = await TryReadAsync(all[index], ct).ConfigureAwait(false);
            if (prices is not null)
            {
                return ((all[index], prices), [.. all.Skip(index + 1)], null);
            }

            // The provider's own list is the one that matters: what it said is what the owner is told.
            problem ??= why;
        }

        return (null, [], problem);
    }

    private async Task<(IReadOnlyList<ModelPrice>? Prices, string? Problem)> TryReadAsync(IModelPriceSource source, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            return (await source.ReadAsync(limit.Token).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("{Source} gave no prices within {Seconds} s", source.Name, Patience.TotalSeconds);
            return (null, $"{source.Name} did not answer in time.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The prices could not be read from {Source}", source.Name);
            return (null, ex is ModelPriceException ? ex.Message : $"{source.Name} could not be read.");
        }
    }

    /// <summary>The prices that can be used: of one that leapt, the last one stays unless another source says the same.</summary>
    private async Task<(IReadOnlyList<ModelPrice> Sure, string? Doubt)> ConfirmAsync(ModelPriceList known, IReadOnlyList<ModelPrice> read, IReadOnlyList<IModelPriceSource> others, CancellationToken ct)
    {
        var before = known.Listed.ToDictionary(price => price.Model, StringComparer.Ordinal);
        var leaps = read.Where(price => before.TryGetValue(price.Model, out var last) && Leapt(last.Rates, price.Rates)).ToList();
        if (leaps.Count == 0)
        {
            return (read, null);
        }

        var second = (await ReadFirstAsync(others, ct).ConfigureAwait(false)).Read?.Prices ?? [];
        var doubted = leaps.Where(leap => !second.Any(price => price.Model == leap.Model && price.Rates == leap.Rates)).Select(price => price.Model).ToHashSet(StringComparer.Ordinal);
        if (doubted.Count == 0)
        {
            return (read, null);
        }

        logger.LogWarning("A price of {Models} changed more than tenfold and no second source confirms it; the last one still counts", string.Join(", ", doubted));
        return (
            [.. read.Select(price => doubted.Contains(price.Model) ? before[price.Model] : price)],
            $"The new price of {string.Join(", ", doubted)} looks wrong and could not be confirmed, so the last one still counts.");
    }

    private static bool Leapt(ModelRates before, ModelRates after)
    {
        return Far(before.Input, after.Input) || Far(before.Output, after.Output) || Far(before.CacheWrite, after.CacheWrite) || Far(before.CacheRead, after.CacheRead);

        static bool Far(decimal one, decimal other) => one > other * Leap || other > one * Leap;
    }

    private async Task<ModelPriceList> KeepAsync(ModelPriceList known, IReadOnlyList<ModelPrice> read, IModelPriceSource source, string? doubt, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var before = known.Listed.ToDictionary(price => price.Model, StringComparer.Ordinal);
        var fresh = read.Select(price => price.Model).ToHashSet(StringComparer.Ordinal);
        // A model that leaves the list can still be one an agent runs on: its last price stays.
        IReadOnlyList<ModelPrice> listed = [.. read, .. known.Listed.Where(price => !fresh.Contains(price.Model))];
        IReadOnlyList<ModelPriceChange> changes =
        [
            .. read.Where(price => before.TryGetValue(price.Model, out var last) && last != price).Select(price => new ModelPriceChange(price.Model, before[price.Model], price, now)),
            .. known.Changes.Where(change => now - change.SeenUtc < ChangeShown),
        ];
        foreach (var change in changes.Where(change => change.SeenUtc == now))
        {
            logger.LogInformation("The price of {Model} changed from {Before} to {After} ({Source})", change.Model, change.Before.Rates, change.After.Rates, source.Name);
        }

        var list = known with { Listed = listed, ReadUtc = now, Source = source.Name, Problem = doubt, Changes = changes };
        _known[known.Provider] = list;
        try
        {
            // Each write of a setting is kept in its history, so the same prices are not written again only for their time.
            if (await SavedAsync(known.Provider, ct).ConfigureAwait(false) is not { ReadUtc: { } saved } kept || now - saved >= SaveAgain || !kept.Listed.SequenceEqual(listed) || kept.Changes.Count != changes.Count)
            {
                await SaveAsync(list, Actor, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The prices work without it until the next restart.
            logger.LogError(ex, "The prices of {Provider} could not be saved", known.Provider);
        }

        return list;
    }

    private Task<SettingValue> SaveAsync(ModelPriceList list, string actor, CancellationToken ct) =>
        config.SetAsync(SettingScope.Global, SettingOf(list.Provider), JsonSerializer.Serialize(new Saved(list.Listed, list.Own, list.ReadUtc, list.Source, list.Changes)), actor, ct);

    private async Task<ModelPriceList?> SavedAsync(string provider, CancellationToken ct)
    {
        if (await config.GetAsync(SettingScope.Global, SettingOf(provider), ct).ConfigureAwait(false) is not { } setting)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Saved>(setting.ValueJson) is { Listed: { } listed } saved
                ? new ModelPriceList(provider, listed, saved.Own ?? [], saved.ReadUtc, saved.Source, null, saved.Changes ?? [])
                : null;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "The saved prices of {Provider} cannot be read; they are asked for again", provider);
            return null;
        }
    }

    private sealed record Saved(IReadOnlyList<ModelPrice> Listed, IReadOnlyList<ModelPrice>? Own, DateTimeOffset? ReadUtc, string? Source, IReadOnlyList<ModelPriceChange>? Changes);
}
