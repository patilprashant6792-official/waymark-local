using System.Globalization;
using Microsoft.Extensions.Logging;
using Waymark.Core.Code;
using Waymark.Core.NuGetIndex;
using Waymark.Core.Platform;
using Waymark.Languages.Java;
using Waymark.Modules.NuGet.Indexing;
using Waymark.Modules.NuGet.Loading;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>
/// The Java platform API as a package: <c>packageId "jdk"</c> with ecosystem maven. An installed JDK is chosen (the major asked for, else the
/// highest), its <c>lib/src.zip</c> (<c>src.zip</c> on Java 8) is unpacked for the <c>java.*</c> modules only and read with the Java indexer.
/// Nothing is downloaded and nothing is run. Builds run one at a time.
/// </summary>
internal sealed class JdkPackageIndexer : IPackageIndexer, IDisposable
{
    public const string PackageId = "jdk";

    /// <summary>Apart from the Maven artifacts (3001), so a change to how the JDK is read rebuilds only the JDK.</summary>
    internal const int SchemaVersion = 3_101;

    private static readonly TimeSpan TakeoverPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan TakeoverPollLimit = TimeSpan.FromSeconds(120);

    private readonly JavaIndexer _java;
    private readonly MavenOptions _mavenOptions;
    private readonly INuGetIndexStore _store;
    private readonly NuGetIndexOptions _options;
    private readonly MavenSymbolFactory _factory;
    private readonly TimeProvider _time;
    private readonly ILogger<JdkPackageIndexer> _logger;
    private readonly SemaphoreSlim _buildGate = new(1, 1);

    public JdkPackageIndexer(
        JavaIndexer java,
        MavenOptions mavenOptions,
        INuGetIndexStore store,
        NuGetIndexOptions options,
        TimeProvider time,
        ILogger<JdkPackageIndexer> logger)
    {
        _java = java;
        _mavenOptions = mavenOptions;
        _store = store;
        _options = options;
        _factory = new MavenSymbolFactory(options);
        _time = time;
        _logger = logger;
    }

    /// <summary>The JDKs on this computer; tests replace it with a fake folder.</summary>
    internal Func<IReadOnlyList<JdkInfo>> FindJdks { get; init; } = () => JdkHomes.Find(null, Environment.GetEnvironmentVariable);

    /// <summary>True for a Maven lookup of the JDK itself.</summary>
    public static bool Handles(PackageIndexRequest request) =>
        request is not null
        && string.Equals(request.Ecosystem, PackageEcosystems.Maven, StringComparison.OrdinalIgnoreCase)
        && IsJdk(request.PackageId);

    public static bool IsJdk(string? packageId) => string.Equals(packageId?.Trim(), PackageId, StringComparison.OrdinalIgnoreCase);

    public async Task<NuGetPackageIndex> EnsureIndexedAsync(PackageIndexRequest request, bool refresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var jdk = Choose(FindJdks(), request.Version);
        var key = new NuGetPackageKey(PackageId, jdk.Version, PackageEcosystems.MavenTarget);
        if (!refresh && await TryGetUsableAsync(key, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        var archive = SourceArchive(jdk) ?? throw new NuGetLoadException(
            $"The JDK {jdk.Version} at '{jdk.Home}' has no lib/src.zip, so its API cannot be read. Install the JDK's sources (on Linux the openjdk-<n>-source package, or a full JDK build), then try again.",
            PackageId,
            jdk.Version);

        await _buildGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!refresh && await TryGetUsableAsync(key, cancellationToken).ConfigureAwait(false) is { } finished)
            {
                return finished;
            }

            return await BuildAsync(key, archive, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _buildGate.Release();
        }
    }

    public void Dispose() => _buildGate.Dispose();

    /// <summary>The JDK whose major equals <paramref name="version"/> (the newest such), or the highest installed when no version is given.</summary>
    /// <exception cref="NuGetLoadException">No JDK is installed, the version is not a Java version, or no JDK of that major is installed.</exception>
    internal static JdkInfo Choose(IReadOnlyList<JdkInfo> found, string? version)
    {
        if (found.Count == 0)
        {
            throw new NuGetLoadException(
                "No JDK was found on this computer (JAVA_HOME, PATH and the usual install folders were searched), so the Java platform API cannot be read. Install a JDK, then try again.",
                PackageId,
                version);
        }

        var newest = found
            .OrderByDescending(j => j.Major)
            .ThenByDescending(j => j.Version, Comparer<string>.Create(CompareVersions))
            .ToList();
        if (string.IsNullOrWhiteSpace(version))
        {
            return newest[0];
        }

        var major = JdkHomes.MajorOf(version)
            ?? throw new NuGetLoadException($"'{version}' is not a Java version. Pass the major release, such as 21.", PackageId, version);
        return newest.FirstOrDefault(j => j.Major == major)
            ?? throw new NuGetLoadException(
                $"No JDK {major} is installed. Installed: {string.Join(", ", newest.Select(j => j.Major.ToString(CultureInfo.InvariantCulture)).Distinct())}. Pass one of these as version, or install JDK {major}.",
                PackageId,
                version);
    }

    /// <summary>The JDK's source archive: <c>lib/src.zip</c>, or <c>src.zip</c> in the home folder (Java 8); null when it has none.</summary>
    internal static string? SourceArchive(JdkInfo jdk)
    {
        foreach (var candidate in new[] { Path.Combine(jdk.Home, "lib", "src.zip"), Path.Combine(jdk.Home, "src.zip") })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>A <c>java.*</c> module folder (<c>java.base/java/lang/String.java</c>), or the <c>java/</c> tree of a Java 8 archive.</summary>
    internal static bool IsPlatformSource(string entryName) =>
        entryName.StartsWith("java.", StringComparison.Ordinal) ? entryName.Contains('/', StringComparison.Ordinal) : entryName.StartsWith("java/", StringComparison.Ordinal);

    private async Task<NuGetPackageIndex> BuildAsync(NuGetPackageKey key, string archive, CancellationToken ct)
    {
        var rowId = await _store
            .TryBeginBuildAsync(key, SchemaVersion, _time.GetUtcNow(), TimeSpan.FromMinutes(_options.BuildStaleMinutes), ct)
            .ConfigureAwait(false);
        if (rowId is null)
        {
            return await WaitForOtherBuildAsync(key, ct).ConfigureAwait(false);
        }

        var work = Path.Combine(_mavenOptions.WorkDirectory, "jdk-" + Guid.NewGuid().ToString("N"));
        try
        {
            JarContents contents;
            try
            {
                contents = JarReader.ExtractSources(archive, work, _mavenOptions, IsPlatformSource, ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw new NuGetLoadException($"Could not read '{archive}': {ex.Message}", ex, key.PackageId, key.Version);
            }

            var indexed = new List<CodeFileIndex>(contents.Files.Count);
            var exports = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in contents.Files)
            {
                ct.ThrowIfCancellationRequested();
                var path = Path.Combine(work, name.Replace('/', Path.DirectorySeparatorChar));
                if (name.EndsWith("/module-info.java", StringComparison.Ordinal))
                {
                    exports.UnionWith(JavaApiModel.ReadExports(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)));
                    continue;
                }

                var result = await _java.IndexFileAsync(path, name, null, ct).ConfigureAwait(false);
                if (result.Outcome == SyntaxIndexOutcome.Unavailable)
                {
                    throw new NuGetLoadException("The Java parser did not load on this computer, so the JDK cannot be read from its sources.", key.PackageId, key.Version);
                }

                if (result.Outcome == SyntaxIndexOutcome.Indexed && result.File is not null)
                {
                    indexed.Add(result.File);
                }
            }

            // A Java 8 archive has no module descriptors: every public type of java.* counts.
            var types = JavaApiModel.FromSources(indexed, exports.Count == 0 ? null : exports);
            var build = _factory.Build(key, types, LoadedMavenPackage.FromSources);
            if (build.Symbols.Count == 0)
            {
                throw new NuGetLoadException($"The sources of JDK {key.Version} hold no public java.* types.", key.PackageId, key.Version);
            }

            foreach (var batch in build.Symbols.Chunk(_options.WriteBatchSize))
            {
                await _store.AddSymbolsAsync(rowId.Value, batch, ct).ConfigureAwait(false);
            }

            await _store.CompleteBuildAsync(rowId.Value, build.TypesPerNamespace, _time.GetUtcNow(), ct).ConfigureAwait(false);
            _logger.LogInformation(
                "Indexed JDK {Version} from {Archive}: {Symbols} symbols in {Packages} packages",
                key.Version,
                archive,
                build.Symbols.Count,
                build.TypesPerNamespace.Count);
        }
        catch (Exception ex)
        {
            await FailQuietlyAsync(rowId.Value, ex).ConfigureAwait(false);
            throw;
        }
        finally
        {
            TryDelete(work);
        }

        return await TryGetUsableAsync(key, ct).ConfigureAwait(false)
            ?? throw new NuGetLoadException($"Indexing JDK {key.Version} finished but the index is not readable.", key.PackageId, key.Version);
    }

    private async Task<NuGetPackageIndex?> TryGetUsableAsync(NuGetPackageKey key, CancellationToken ct)
    {
        var package = await _store.GetPackageAsync(key, ct).ConfigureAwait(false);
        return package is { State: NuGetIndexState.Ready, SymbolCount: > 0 } && package.SchemaVersion == SchemaVersion ? package : null;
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

        throw new NuGetLoadException($"JDK {key.Version} is still being indexed by another request. Try again in a minute.", key.PackageId, key.Version);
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
            _logger.LogError(ex, "Could not mark JDK index build {RowId} as failed", rowId);
        }
    }

    private void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove the JDK work folder {Folder}", folder);
        }
    }

    // 21.0.10 after 21.0.9: number by number, text last.
    private static int CompareVersions(string? left, string? right)
    {
        var a = (left ?? string.Empty).Split('.', '_', '-', '+');
        var b = (right ?? string.Empty).Split('.', '_', '-', '+');
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length && int.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out var xn) ? xn : -1;
            var y = i < b.Length && int.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out var yn) ? yn : -1;
            if (x != y)
            {
                return x.CompareTo(y);
            }
        }

        return 0;
    }
}
