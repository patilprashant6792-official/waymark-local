using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Waymark.Core.Code;
using Waymark.Core.NuGetIndex;
using Waymark.Core.Text;
using Waymark.Languages.Java;
using Waymark.Modules.NuGet.Indexing;
using Waymark.Modules.NuGet.Loading;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>
/// Builds the symbol index of a Maven artifact on first use, into the same tables as the NuGet index. The sources jar is read with the Java indexer
/// (syntax only, nothing is compiled or run); an artifact without sources is read from its class files. Builds run one at a time.
/// </summary>
internal sealed class MavenPackageIndexer : IPackageIndexer, IDisposable
{
    /// <summary>Kept apart from the other ecosystems (NuGet its own, PyPI 1001, npm 2001): a change to a Maven index rebuilds only Maven artifacts.</summary>
    internal const int SchemaVersion = 3_001;

    private static readonly TimeSpan TakeoverPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan TakeoverPollLimit = TimeSpan.FromSeconds(60);

    private readonly MavenRepositoryClient _client;
    private readonly MavenPackageLoader _loader;
    private readonly MavenSymbolFactory _factory;
    private readonly JavaIndexer _java;
    private readonly MavenOptions _mavenOptions;
    private readonly INuGetIndexStore _store;
    private readonly NuGetIndexOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<MavenPackageIndexer> _logger;
    private readonly SemaphoreSlim _buildGate = new(1, 1);
    private readonly ConcurrentDictionary<string, LatestVersion> _latest = new(StringComparer.Ordinal);

    public MavenPackageIndexer(
        MavenRepositoryClient client,
        MavenPackageLoader loader,
        JavaIndexer java,
        MavenOptions mavenOptions,
        INuGetIndexStore store,
        NuGetIndexOptions options,
        TimeProvider time,
        ILogger<MavenPackageIndexer> logger)
    {
        _client = client;
        _loader = loader;
        _java = java;
        _mavenOptions = mavenOptions;
        _store = store;
        _options = options;
        _factory = new MavenSymbolFactory(options);
        _time = time;
        _logger = logger;
    }

    public async Task<NuGetPackageIndex> EnsureIndexedAsync(PackageIndexRequest request, bool refresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var coordinates = MavenNames.RequireCoordinates(request.PackageId, nameof(request.PackageId));
        var version = MavenNames.RequireVersion(request.Version)
            ?? await ResolveLatestAsync(coordinates, request.IncludePrerelease, refresh, cancellationToken).ConfigureAwait(false);

        var key = new NuGetPackageKey(coordinates.Id, version, PackageEcosystems.MavenTarget);
        if (!refresh && await TryGetUsableAsync(key, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        await _buildGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!refresh && await TryGetUsableAsync(key, cancellationToken).ConfigureAwait(false) is { } finished)
            {
                return finished;
            }

            return await BuildAsync(key, coordinates, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _buildGate.Release();
        }
    }

    public void Dispose() => _buildGate.Dispose();

    /// <summary>The newest release (or pre-release when asked) that maven-metadata.xml lists; a snapshot never.</summary>
    private async Task<string> ResolveLatestAsync(MavenCoordinates coordinates, bool includePrerelease, bool refresh, CancellationToken ct)
    {
        var cacheKey = $"{coordinates.Id}|{includePrerelease}";
        var now = _time.GetUtcNow();
        if (!refresh && _latest.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > now)
        {
            return cached.Version;
        }

        IReadOnlyList<string>? versions;
        try
        {
            versions = await _client.GetVersionsAsync(coordinates, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException)
        {
            throw new NuGetLoadException(ex.Message, ex, coordinates.Id, null);
        }

        if (versions is null)
        {
            throw new NuGetLoadException(
                $"There is no artifact '{coordinates.Id}' in the configured repositories. Check the group and the artifact (pkg_search with ecosystem 'maven' finds them); private repositories are not read.",
                coordinates.Id,
                null);
        }

        var latest = MavenVersions.LatestStable(versions, includePrerelease)
            ?? throw new NuGetLoadException($"'{coordinates.Id}' has no {(includePrerelease ? string.Empty : "stable ")}release in the repositories. Pass 'version' to read a given one.", coordinates.Id, null);
        _latest[cacheKey] = new LatestVersion(latest, now.AddMinutes(_options.LatestVersionMinutes));
        return latest;
    }

    private async Task<NuGetPackageIndex?> TryGetUsableAsync(NuGetPackageKey key, CancellationToken ct)
    {
        var package = await _store.GetPackageAsync(key, ct).ConfigureAwait(false);
        return package is { State: NuGetIndexState.Ready, SymbolCount: > 0 } && package.SchemaVersion == SchemaVersion ? package : null;
    }

    private async Task<NuGetPackageIndex> BuildAsync(NuGetPackageKey key, MavenCoordinates coordinates, CancellationToken ct)
    {
        var rowId = await _store
            .TryBeginBuildAsync(key, SchemaVersion, _time.GetUtcNow(), TimeSpan.FromMinutes(_options.BuildStaleMinutes), ct)
            .ConfigureAwait(false);
        if (rowId is null)
        {
            return await WaitForOtherBuildAsync(key, ct).ConfigureAwait(false);
        }

        LoadedMavenPackage? loaded = null;
        try
        {
            loaded = await _loader.LoadAsync(coordinates, key.Version, ct).ConfigureAwait(false);
            var types = loaded.ReadFrom switch
            {
                LoadedMavenPackage.FromSources => await FromSourcesAsync(key, loaded, ct).ConfigureAwait(false),
                LoadedMavenPackage.FromClasses => FromClasses(key, loaded, ct),
                _ => throw new NuGetLoadException(
                    $"'{key.PackageId}' {key.Version} is a POM (a BOM or a parent), not a library, so it has no API. It manages: "
                    + (loaded.Managed.Count == 0 ? "nothing" : string.Join(", ", loaded.Managed.Take(40)) + (loaded.Managed.Count > 40 ? " ..." : string.Empty)),
                    key.PackageId,
                    key.Version),
            };

            var build = _factory.Build(key, types, loaded.ReadFrom);
            if (build.Symbols.Count == 0)
            {
                throw new NuGetLoadException($"'{key.PackageId}' {key.Version} exposes no public Java types.", key.PackageId, key.Version);
            }

            foreach (var batch in build.Symbols.Chunk(_options.WriteBatchSize))
            {
                await _store.AddSymbolsAsync(rowId.Value, batch, ct).ConfigureAwait(false);
            }

            await _store.CompleteBuildAsync(rowId.Value, build.TypesPerNamespace, _time.GetUtcNow(), ct).ConfigureAwait(false);
            _logger.LogInformation(
                "Indexed {Package}@{Version} (Maven, from {ReadFrom}): {Symbols} symbols in {Packages} packages{Notes}",
                key.PackageId,
                key.Version,
                loaded.ReadFrom,
                build.Symbols.Count,
                build.TypesPerNamespace.Count,
                loaded.Notes.Count == 0 ? string.Empty : "; " + string.Join(" ", loaded.Notes));
        }
        catch (Exception ex)
        {
            await FailQuietlyAsync(rowId.Value, ex).ConfigureAwait(false);
            throw;
        }
        finally
        {
            loaded?.Dispose();
        }

        return await TryGetUsableAsync(key, ct).ConfigureAwait(false)
            ?? throw new NuGetLoadException($"Indexing '{key.PackageId}' {key.Version} finished but the index is not readable.", key.PackageId, key.Version);
    }

    private async Task<IReadOnlyList<JavaApiType>> FromSourcesAsync(NuGetPackageKey key, LoadedMavenPackage loaded, CancellationToken ct)
    {
        var indexed = new List<CodeFileIndex>(loaded.Files.Count);
        foreach (var source in loaded.Files)
        {
            ct.ThrowIfCancellationRequested();
            var result = await _java.IndexFileAsync(source.AbsolutePath, source.RelativePath, null, ct).ConfigureAwait(false);
            if (result.Outcome == SyntaxIndexOutcome.Unavailable)
            {
                throw new NuGetLoadException("The Java parser did not load on this computer, so a Java library cannot be read from its sources.", key.PackageId, key.Version);
            }

            if (result.Outcome == SyntaxIndexOutcome.Indexed && result.File is not null)
            {
                indexed.Add(result.File);
            }
        }

        return JavaApiModel.FromSources(indexed, loaded.ExportedPackages);
    }

    private List<JavaApiType> FromClasses(NuGetPackageKey key, LoadedMavenPackage loaded, CancellationToken ct)
    {
        var jar = loaded.ClassJar ?? throw new NuGetLoadException($"'{key.PackageId}' {key.Version} has no jar to read.", key.PackageId, key.Version);
        var models = new List<ClassFileModel>();
        var unreadable = 0;
        try
        {
            foreach (var entry in JarReader.ReadClasses(jar, _mavenOptions, ct))
            {
                if (ClassFileReader.Read(entry.Bytes) is { } model)
                {
                    models.Add(model);
                }
                else if (!entry.Name.EndsWith("module-info.class", StringComparison.Ordinal) && !entry.Name.EndsWith("package-info.class", StringComparison.Ordinal))
                {
                    unreadable++;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new NuGetLoadException($"Could not read the classes of '{key.PackageId}' {key.Version}: {ex.Message}", ex, key.PackageId, key.Version);
        }

        if (unreadable > 0)
        {
            _logger.LogInformation("{Count} class files of {Package}@{Version} were left out (local, anonymous, synthetic or unreadable)", unreadable, key.PackageId, key.Version);
        }

        if (models.Any(m => m.Annotations.Contains("kotlin/Metadata", StringComparer.Ordinal)))
        {
            _logger.LogInformation("{Package}@{Version} is a Kotlin library; it is shown as its JVM API", key.PackageId, key.Version);
        }

        return JavaApiModel.FromClasses(models).ToList();
    }

    private async Task<NuGetPackageIndex> WaitForOtherBuildAsync(NuGetPackageKey key, CancellationToken ct)
    {
        var waited = TimeSpan.Zero;
        while (waited < TakeoverPollLimit)
        {
            await Task.Delay(TakeoverPollInterval, _time, ct).ConfigureAwait(false);
            waited += TakeoverPollInterval;
            if (await TryGetUsableAsync(key, ct).ConfigureAwait(false) is { } ready)
            {
                return ready;
            }
        }

        throw new NuGetLoadException($"'{key.PackageId}' {key.Version} is still being indexed by another request. Try again in a minute.", key.PackageId, key.Version);
    }

    private async Task FailQuietlyAsync(long rowId, Exception cause)
    {
        try
        {
            var message = cause.Message.Length <= 500 ? cause.Message : cause.Message[..500];
            await _store.FailBuildAsync(rowId, message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not mark Maven package index build {RowId} as failed", rowId);
        }
    }

    private sealed record LatestVersion(string Version, DateTimeOffset ExpiresUtc);
}
