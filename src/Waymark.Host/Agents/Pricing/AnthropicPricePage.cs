using System.Globalization;
using System.Text.RegularExpressions;
using Waymark.Core.Agents;

namespace Waymark.Host.Agents.Pricing;

/// <summary>
/// Anthropic's own price list, which its documentation also gives as Markdown. Its Models API names no prices. Nothing is sent but the request: no key,
/// and nothing about the agents. The page has other tables with the same models (batches, fast mode), so the right one is known by its columns.
/// </summary>
public sealed partial class AnthropicPricePage(IHttpClientFactory http) : IModelPriceSource
{
    public const string HttpClientName = "prices-anthropic";
    public const string Address = "https://platform.claude.com/docs/en/about-claude/pricing.md";
    private const string Who = "Anthropic's price list";

    public string Provider => Providers.AnthropicModelProvider.ProviderId;

    public string Name => Who;

    public async Task<IReadOnlyList<ModelPrice>> ReadAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address);
        return await PriceReading.AskAsync(
            http.CreateClient(HttpClientName),
            request,
            Who,
            async (response, token) =>
            {
                PriceReading.Check(response, Who);
                return Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>The prices in the page's text.</summary>
    /// <exception cref="ModelPriceException">No table of it has the columns of the price list, or none of its rows could be read.</exception>
    internal static IReadOnlyList<ModelPrice> Parse(string page)
    {
        ArgumentNullException.ThrowIfNull(page);
        Columns? columns = null;
        var found = new Dictionary<string, Found>(StringComparer.Ordinal);
        foreach (var line in page.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('|'))
            {
                if (columns is not null)
                {
                    break;
                }

                continue;
            }

            var cells = line.Trim('|').Split('|', StringSplitOptions.TrimEntries);
            if (columns is null)
            {
                columns = Columns.Of(cells);
            }
            else
            {
                Take(cells, columns, found);
            }
        }

        var prices = found.Where(pair => pair.Value.Base is not null && pair.Value.Known)
            .Select(pair => new ModelPrice(pair.Key, pair.Value.Base!, pair.Value.Long is null ? null : pair.Value.Above, pair.Value.Long))
            .ToList();
        return prices.Count > 0 ? prices : throw new ModelPriceException($"{Who} has changed its form, and Waymark cannot read it.");
    }

    private static void Take(string[] cells, Columns columns, Dictionary<string, Found> found)
    {
        if (cells.Length <= columns.Last || Dollars(cells[columns.Input]) is not { } input || Dollars(cells[columns.Output]) is not { } output
            || Dollars(cells[columns.Write]) is not { } write || Dollars(cells[columns.Read]) is not { } read)
        {
            return;
        }

        // "[deprecated](/docs/...)" is a link behind the name: only its words count.
        var name = Link().Replace(cells[0], "$1");
        var model = ModelIds.Canonical(Aside().Replace(Tag().Replace(name, string.Empty), string.Empty).Replace("*", string.Empty, StringComparison.Ordinal));
        if (!Model().IsMatch(model))
        {
            return;
        }

        var rates = new ModelRates(input, output, write, read);
        var price = found.GetValueOrDefault(model) ?? new Found();
        if (!name.Contains("tokens", StringComparison.OrdinalIgnoreCase))
        {
            price = price with { Base = rates };
        }
        else if (Length().Match(name) is { Success: true } length && long.TryParse(length.Groups["tokens"].Value.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.None, CultureInfo.InvariantCulture, out var tokens))
        {
            price = length.Groups["side"].Value.Equals("over", StringComparison.OrdinalIgnoreCase) ? price with { Long = rates, Above = tokens } : price with { Base = rates };
        }
        else
        {
            // A price for a length that is written in some other way: no price is better than a wrong one.
            price = price with { Known = false };
        }

        found[model] = price;
    }

    private static decimal? Dollars(string cell) =>
        Price().Match(cell) is { Success: true } match && decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dollars) && dollars > 0 ? dollars : null;

    [GeneratedRegex(@"^\$(\d+(?:\.\d+)?)\s*/\s*MTok", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Price();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex Aside();

    [GeneratedRegex(@"<(?<tag>\w+)[^>]*>.*?</\k<tag>>|<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"(?<side>up to|over)\s+(?<tokens>\d[\d,]*)\s+tokens", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Length();

    [GeneratedRegex(@"^claude-[a-z]+-\d{1,2}(?:-\d{1,2})?$", RegexOptions.CultureInvariant)]
    private static partial Regex Model();

    private sealed record Found(ModelRates? Base = null, ModelRates? Long = null, long Above = 0, bool Known = true);

    private sealed record Columns(int Input, int Write, int Read, int Output)
    {
        public int Last => Math.Max(Math.Max(Input, Output), Math.Max(Write, Read));

        public static Columns? Of(string[] cells)
        {
            var columns = new Columns(At("base input"), At("5m cache write"), At("cache hit"), At("output"));
            return cells[0].Equals("Model", StringComparison.OrdinalIgnoreCase) && columns is { Input: > 0, Write: > 0, Read: > 0, Output: > 0 } ? columns : null;

            int At(string title) => Array.FindIndex(cells, cell => cell.StartsWith(title, StringComparison.OrdinalIgnoreCase));
        }
    }
}
