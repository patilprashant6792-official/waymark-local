using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Waymark.Core.Text;
using Waymark.Modules.NuGet.Loading;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>
/// Searches Maven Central with its search service (<c>solrsearch/select?q=...&amp;rows=...&amp;wt=json</c>, from the Central REST API guide). Plain words
/// become the search text; <c>g:</c> and <c>a:</c> terms pass through, so <c>g:com.google.inject a:guice</c> asks for exactly that artifact. A hit is
/// <c>group:artifact</c> with its latest version and packaging. The search index lags behind the repository (often by whole major versions), so the
/// version shown is taken from each hit's <c>maven-metadata.xml</c>, as <c>pkg_find</c> does; the index's version is kept only when that lookup fails.
/// </summary>
internal sealed class MavenSearch : IDisposable
{
    private const int MaxQueryChars = 200;
    private const int MaxParallelVersionLookups = 6;

    private readonly MavenOptions _options;
    private readonly MavenRepositoryClient _repository;
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public MavenSearch(MavenOptions options, MavenRepositoryClient repository, ILogger<MavenSearch> logger)
        : this(options, repository, new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All }, logger)
    {
    }

    internal MavenSearch(MavenOptions options, MavenRepositoryClient repository, HttpMessageHandler handler, ILogger logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _http = new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler))) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Waymark-package-lookup");
    }

    /// <exception cref="InvalidOperationException">The search service failed; the message says to pass coordinates instead.</exception>
    public async Task<IReadOnlyList<PackageSearchHit>> SearchAsync(string query, int take, bool includePrerelease, CancellationToken ct)
    {
        var text = BuildQuery(query);
        if (text.Length == 0)
        {
            return [];
        }

        var rows = Math.Clamp(take, 1, 50);
        var address = new Uri($"{_options.SearchUrl}?q={Uri.EscapeDataString(text)}&rows={rows}&wt=json");
        IReadOnlyList<PackageSearchHit> hits;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(_options.LookupTimeoutSeconds));
            try
            {
                using var response = await _http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: limit.Token).ConfigureAwait(false);
                hits = ReadHits(document.RootElement, rows);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && limit.IsCancellationRequested && !ct.IsCancellationRequested))
            {
                _logger.LogInformation(ex, "The Maven Central search failed for {Query}", text);
                throw new InvalidOperationException(
                    "The Maven Central search service did not answer. Pass the coordinates instead (packageId 'group:artifact', for example 'org.springframework:spring-core').",
                    ex);
            }
        }

        return await WithRepositoryVersionsAsync(hits, includePrerelease, ct).ConfigureAwait(false);
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// Replaces each hit's version with the newest release (or pre-release when asked) its <c>maven-metadata.xml</c> lists. A hit whose metadata cannot
    /// be read, or lists no usable version, keeps the search index's version, so one slow or missing artifact never fails the whole search.
    /// </summary>
    internal async Task<IReadOnlyList<PackageSearchHit>> WithRepositoryVersionsAsync(IReadOnlyList<PackageSearchHit> hits, bool includePrerelease, CancellationToken ct)
    {
        if (hits.Count == 0)
        {
            return hits;
        }

        var result = hits.ToArray();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = MaxParallelVersionLookups, CancellationToken = ct };
        await Parallel.ForEachAsync(Enumerable.Range(0, result.Length), parallel, async (index, token) =>
        {
            var hit = result[index];
            var latest = await TryLatestAsync(hit.Id, includePrerelease, token).ConfigureAwait(false);
            if (latest is not null && !string.Equals(latest, hit.Version, StringComparison.Ordinal))
            {
                result[index] = hit with { Version = latest };
            }
        }).ConfigureAwait(false);

        return result;
    }

    private async Task<string?> TryLatestAsync(string id, bool includePrerelease, CancellationToken ct)
    {
        MavenCoordinates coordinates;
        try
        {
            coordinates = MavenNames.RequireCoordinates(id, "packageId");
        }
        catch (ArgumentException)
        {
            return null;
        }

        try
        {
            var versions = await _repository.GetVersionsAsync(coordinates, ct).ConfigureAwait(false);
            return MavenVersions.LatestStable(versions, includePrerelease);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException or InvalidOperationException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogInformation(ex, "The latest version of {Artifact} could not be read from maven-metadata.xml; the search index's version is shown", id);
            return null;
        }
    }

    /// <summary>Words joined by spaces; <c>g:</c>, <c>a:</c> and <c>group:artifact</c> become field terms joined with AND.</summary>
    internal static string BuildQuery(string query)
    {
        var words = (query ?? string.Empty).Split((char[])[' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(w => w.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':' or '*'))
            .Take(8)
            .ToList();
        var terms = new List<string>();
        foreach (var word in words)
        {
            if (word.StartsWith("g:", StringComparison.Ordinal) || word.StartsWith("a:", StringComparison.Ordinal))
            {
                terms.Add(word);
            }
            else if (word.Count(c => c == ':') == 1 && !word.StartsWith(':') && !word.EndsWith(':'))
            {
                var parts = word.Split(':');
                terms.Add($"g:{parts[0]}");
                terms.Add($"a:{parts[1]}");
            }
            else if (!word.Contains(':', StringComparison.Ordinal))
            {
                terms.Add(word);
            }
        }

        var text = terms.Any(t => t.Contains(':', StringComparison.Ordinal)) ? string.Join(" AND ", terms) : string.Join(' ', terms);
        return text.Length > MaxQueryChars ? text[..MaxQueryChars] : text;
    }

    internal static IReadOnlyList<PackageSearchHit> ReadHits(JsonElement root, int take)
    {
        if (!root.TryGetProperty("response", out var response) || !response.TryGetProperty("docs", out var docs) || docs.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("The search answer has no response.docs list.");
        }

        var hits = new List<PackageSearchHit>();
        foreach (var doc in docs.EnumerateArray())
        {
            var group = Text(doc, "g");
            var artifact = Text(doc, "a");
            if (group is null || artifact is null)
            {
                continue;
            }

            var version = Text(doc, "latestVersion") ?? Text(doc, "v") ?? string.Empty;
            var packaging = Text(doc, "p");
            hits.Add(new PackageSearchHit($"{group}:{artifact}", version, null, packaging is null ? string.Empty : $"packaging {packaging}"));
            if (hits.Count >= take)
            {
                break;
            }
        }

        return hits;
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
