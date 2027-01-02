using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Waymark.Core.Agents;

namespace Waymark.Host.Agents.Pricing;

/// <summary>
/// models.dev, an open catalog of models and their prices. It is asked only when the provider's own list cannot be read, or to confirm a price there that
/// looks wrong. The whole catalog comes in one file, so an unchanged one is not sent again.
/// </summary>
public sealed class ModelsDevPrices(IHttpClientFactory http) : IModelPriceSource
{
    public const string HttpClientName = "prices-models-dev";
    public const string Address = "https://models.dev/api.json";
    private const string Who = "models.dev";

    private (EntityTagHeaderValue Tag, IReadOnlyList<ModelPrice> Prices)? _last;

    public string Provider => Providers.AnthropicModelProvider.ProviderId;

    public string Name => Who;

    public async Task<IReadOnlyList<ModelPrice>> ReadAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address);
        var last = _last;
        if (last is { } known)
        {
            request.Headers.IfNoneMatch.Add(known.Tag);
        }

        return await PriceReading.AskAsync(http.CreateClient(HttpClientName), request, Who, ReadAsync, ct).ConfigureAwait(false);

        async Task<IReadOnlyList<ModelPrice>> ReadAsync(HttpResponseMessage response, CancellationToken token)
        {
            if (response.StatusCode == HttpStatusCode.NotModified && last is { } same)
            {
                return same.Prices;
            }

            PriceReading.Check(response, Who);
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                var prices = Parse(document.RootElement, Provider);
                _last = response.Headers.ETag is { } tag ? (tag, prices) : null;
                return prices;
            }
            catch (JsonException ex)
            {
                throw new ModelPriceException($"{Who} sent something Waymark cannot read.", ex);
            }
        }
    }

    /// <exception cref="ModelPriceException">There is no model with a price for this provider.</exception>
    internal static IReadOnlyList<ModelPrice> Parse(JsonElement root, string provider)
    {
        var prices = new Dictionary<string, ModelPrice>(StringComparer.Ordinal);
        if (Child(Child(root, provider), "models") is { ValueKind: JsonValueKind.Object } models)
        {
            foreach (var model in models.EnumerateObject())
            {
                if (Child(model.Value, "cost") is not { } cost || Rates(cost) is not { } rates)
                {
                    continue;
                }

                var id = ModelIds.Canonical(model.Name);
                var (above, longer) = Tier(cost);
                prices.TryAdd(id, new ModelPrice(id, rates, above, longer));
            }
        }

        return prices.Count > 0 ? [.. prices.Values] : throw new ModelPriceException($"{Who} lists no prices for these models.");
    }

    private static (long? Above, ModelRates? Rates) Tier(JsonElement cost)
    {
        if (Child(cost, "tiers") is { ValueKind: JsonValueKind.Array } tiers)
        {
            foreach (var tier in tiers.EnumerateArray())
            {
                if (Child(tier, "tier") is { } when && Child(when, "type") is { ValueKind: JsonValueKind.String } type && type.ValueEquals("context")
                    && Child(when, "size") is { ValueKind: JsonValueKind.Number } size && size.TryGetInt64(out var above) && above > 0 && Rates(tier) is { } rates)
                {
                    return (above, rates);
                }
            }
        }

        return (null, null);
    }

    private static ModelRates? Rates(JsonElement cost) =>
        Dollars(cost, "input") is { } input && Dollars(cost, "output") is { } output && Dollars(cost, "cache_write") is { } write && Dollars(cost, "cache_read") is { } read
            ? new ModelRates(input, output, write, read)
            : null;

    private static decimal? Dollars(JsonElement cost, string name) =>
        Child(cost, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDecimal(out var dollars) && dollars > 0 ? dollars : null;

    private static JsonElement? Child(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var child) ? child : null;
}
