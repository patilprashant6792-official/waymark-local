using Waymark.Core.NuGetIndex;
using Waymark.Modules.NuGet.Loading;
using Waymark.Modules.NuGet.Maven;
using Waymark.Modules.NuGet.Npm;
using Waymark.Modules.NuGet.Pypi;

namespace Waymark.Modules.NuGet.Indexing;

internal sealed class NuGetSymbolService(
    IPackageIndexer indexer,
    INuGetIndexStore store,
    PackageFeed feed,
    PypiPackageSearch pypiSearch,
    NpmPackageSearch npmSearch,
    MavenSearch mavenSearch,
    NuGetIndexOptions options,
    TimeProvider time) : INuGetSymbolService
{
    private const int DefaultPackageResults = 5;
    private const int MaxCandidates = 200;
    private const int NamePartsLimit = 2;
    private const double MinimumRelevance = 0.0001;

    public async Task<string> PackagesAsync(string ecosystem, string query, int? take, bool includePrerelease, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var count = Math.Clamp(take ?? DefaultPackageResults, 1, options.MaxPackageResults);
        var kind = PackageEcosystems.Parse(ecosystem);
        IReadOnlyList<PackageSearchHit> hits;
        try
        {
            hits = kind switch
            {
                PackageEcosystems.PyPI => await pypiSearch.SearchAsync(query.Trim(), count, cancellationToken).ConfigureAwait(false),
                PackageEcosystems.Npm => await npmSearch.SearchAsync(query.Trim(), count, cancellationToken).ConfigureAwait(false),
                PackageEcosystems.Maven => await mavenSearch.SearchAsync(query.Trim(), count, includePrerelease, cancellationToken).ConfigureAwait(false),
                _ => await feed.SearchPackagesAsync(query.Trim(), count, includePrerelease, cancellationToken).ConfigureAwait(false),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or HttpRequestException)
        {
            throw new NuGetLoadException(ex.Message, ex);
        }

        return SymbolMarkdown.Packages(kind, query.Trim(), hits, options.MaxPackagesOutputChars);
    }

    public async Task<string> OutlineAsync(PackageIndexRequest package, string? namespacePrefix, bool refresh, CancellationToken cancellationToken)
    {
        NuGetPackageIndex index;
        try
        {
            index = await indexer.EnsureIndexedAsync(package, refresh, cancellationToken).ConfigureAwait(false);
        }
        catch (MavenPomPackageException pom)
        {
            return MavenPomMarkdown.Render(pom, namespacePrefix, MavenPomMarkdown.MaxEntries, options.MaxOutlineOutputChars);
        }
        var outline = await store.GetOutlineAsync(index.Key, cancellationToken).ConfigureAwait(false)
            ?? throw new NuGetLoadException($"The index of '{index.Key.PackageId}' {index.Key.Version} is not available. Try `pkg_outline` with refresh=true.", index.Key.PackageId, index.Key.Version);

        var prefix = namespacePrefix?.Trim();
        var matching = string.IsNullOrEmpty(prefix)
            ? outline.Namespaces
            : outline.Namespaces.Where(n => n.Namespace.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var shown = matching.Take(options.MaxOutlineNamespaces).ToList();
        var age = time.GetUtcNow() - (index.IndexedUtc ?? index.StartedUtc);
        return SymbolMarkdown.Outline(outline, shown, matching.Count, prefix, age, options.MaxOutlineOutputChars);
    }

    public async Task<string> FindAsync(
        PackageIndexRequest package,
        string? query,
        string? kind,
        string? namespaceName,
        string? declaringType,
        int? limit,
        CancellationToken cancellationToken)
    {
        var parsedKind = QueryParsing.ParseKind(kind);
        var wanted = Math.Clamp(limit ?? options.DefaultFindResults, 1, options.MaxFindResults);
        NuGetPackageIndex index;
        try
        {
            index = await indexer.EnsureIndexedAsync(package, false, cancellationToken).ConfigureAwait(false);
        }
        catch (MavenPomPackageException pom)
        {
            return MavenPomMarkdown.Render(pom, query, wanted, options.MaxFindOutputChars);
        }

        var tokens = SymbolText.Tokenize(query).ToList();
        var candidates = Math.Min(MaxCandidates, wanted * options.CandidateMultiplier);
        var result = await store.SearchAsync(
            new NuGetSymbolQuery(index.Id, tokens, parsedKind, namespaceName, declaringType, candidates),
            [],
            cancellationToken).ConfigureAwait(false);

        var hits = result.Hits;
        if (parsedKind is null && IsTypeNameQuery(query))
        {
            // A type's own methods carry its name too and can fill every candidate slot, so the type itself is looked up by kind as well (retest of N26).
            var byKind = new List<IReadOnlyList<NuGetSymbolHit>>();
            foreach (var typeKind in TypeKinds)
            {
                var found = await store.SearchAsync(
                    new NuGetSymbolQuery(index.Id, tokens, typeKind, namespaceName, declaringType, TypeCandidates),
                    [],
                    cancellationToken).ConfigureAwait(false);
                byKind.Add(found.Hits);
            }

            hits = MergeTypeHits(hits, byKind);
        }

        var ranked = tokens.Count == 0 ? hits.Take(wanted).ToList() : Rank(hits, query).Take(wanted).ToList();
        return SymbolMarkdown.Find(index.Key, ranked, result.TotalMatches, options.MaxFindOutputChars);
    }

    /// <summary>The candidates plus the types found by kind, each symbol once.</summary>
    internal static IReadOnlyList<NuGetSymbolHit> MergeTypeHits(IReadOnlyList<NuGetSymbolHit> hits, IEnumerable<IReadOnlyList<NuGetSymbolHit>> byKind)
    {
        var merged = new List<NuGetSymbolHit>(hits);
        var seen = new HashSet<string>(hits.Select(h => h.Sid), StringComparer.Ordinal);
        foreach (var hit in byKind.SelectMany(h => h))
        {
            if (seen.Add(hit.Sid))
            {
                merged.Add(hit);
            }
        }

        return merged;
    }

    private const int TypeCandidates = 10;

    private static readonly NuGetSymbolKind[] TypeKinds = [NuGetSymbolKind.Class, NuGetSymbolKind.Interface, NuGetSymbolKind.Enum, NuGetSymbolKind.Struct];

    /// <summary>One identifier (ImmutableList, HttpClient): the query that names a type.</summary>
    internal static bool IsTypeNameQuery(string? query)
    {
        var text = query?.Trim() ?? string.Empty;
        return text.Length > 0 && char.IsLetter(text[0]) && text.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    /// <summary>
    /// Relevance times prominence, except that a type whose own name is the query comes first (N26: 'ImmutableList' listed the type's methods above
    /// the type).
    /// </summary>
    internal static IEnumerable<NuGetSymbolHit> Rank(IEnumerable<NuGetSymbolHit> hits, string? query)
    {
        var wantedName = query?.Trim() ?? string.Empty;
        return hits
            .OrderByDescending(h => h.Kind != NuGetSymbolKind.MethodGroup && string.Equals(SimpleName(h.FullName), wantedName, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(h => Math.Max(h.Relevance, MinimumRelevance) * (1 + (h.Prominence / 100)));
    }

    // com.google.common.collect.ImmutableList<E> or System.Collections.Generic.List`1 → ImmutableList, List.
    private static string SimpleName(string fullName)
    {
        var end = fullName.IndexOfAny(['<', '`', '(']);
        var name = end < 0 ? fullName : fullName[..end];
        var dot = Math.Max(name.LastIndexOf('.'), name.LastIndexOf('$'));
        return dot < 0 ? name : name[(dot + 1)..];
    }

    public async Task<string> ExpandAsync(
        PackageIndexRequest package, IReadOnlyList<string> identifiers, string? sections, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identifiers);
        var ids = identifiers.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            throw new ArgumentException("Pass at least one symbol id (from `pkg_find`) or a type name.", nameof(identifiers));
        }

        if (ids.Count > options.MaxExpandSymbols)
        {
            throw new ArgumentException($"Expand at most {options.MaxExpandSymbols} symbols per call; split the list.", nameof(identifiers));
        }

        var requested = QueryParsing.ParseSections(sections);
        NuGetPackageIndex index;
        try
        {
            index = await indexer.EnsureIndexedAsync(package, false, cancellationToken).ConfigureAwait(false);
        }
        catch (MavenPomPackageException pom)
        {
            return MavenPomMarkdown.Render(pom, null, MavenPomMarkdown.MaxEntries, options.MaxExpandOutputChars);
        }

        var sids = ids.Where(QueryParsing.IsSid).ToList();
        var bySid = sids.Count == 0
            ? new Dictionary<string, NuGetSymbolHit>(StringComparer.Ordinal)
            : (await store.GetBySidsAsync(index.Id, sids, NuGetSections.Everything, cancellationToken).ConfigureAwait(false))
                .ToDictionary(h => h.Sid, StringComparer.Ordinal);

        var items = new List<ExpandItem>(ids.Count);
        foreach (var id in ids)
        {
            var hit = QueryParsing.IsSid(id)
                ? bySid.GetValueOrDefault(id)
                : (await store.ResolveByNameAsync(index.Id, id, NamePartsLimit, NuGetSections.Everything, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            items.Add(new ExpandItem(id, hit, requested ?? QueryParsing.DefaultSections(hit?.Kind ?? NuGetSymbolKind.Class)));
        }

        return SymbolMarkdown.Expand(index.Key, items, options.MaxExpandOutputChars);
    }
}
