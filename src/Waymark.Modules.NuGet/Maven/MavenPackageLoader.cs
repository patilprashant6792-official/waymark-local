using System.Text.Json;
using Microsoft.Extensions.Logging;
using Waymark.Core.Text;
using Waymark.Modules.NuGet.Loading;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>One .java file of a sources jar, ready to be read.</summary>
/// <param name="RelativePath">The path inside the jar (<c>org/x/Foo.java</c>), which names the package.</param>
internal sealed record MavenSourceFile(string AbsolutePath, string RelativePath);

/// <summary>An artifact unpacked into a work folder, which is removed when the object is disposed.</summary>
internal sealed class LoadedMavenPackage(string folder) : IDisposable
{
    public const string FromSources = "sources";
    public const string FromClasses = "classes";
    public const string FromNothing = "none";

    public IReadOnlyList<MavenSourceFile> Files { get; init; } = [];

    /// <summary>The jar whose class files describe the API when there are no sources; null otherwise.</summary>
    public string? ClassJar { get; init; }

    /// <summary><see cref="FromSources"/>, <see cref="FromClasses"/> or <see cref="FromNothing"/> (a BOM or parent POM).</summary>
    public string ReadFrom { get; init; } = FromNothing;

    /// <summary>The coordinates finally read, after a relocation or a Gradle module redirect.</summary>
    public required MavenCoordinates Resolved { get; init; }

    public required string ResolvedVersion { get; init; }

    /// <summary>The coordinates the request named, when a relocation or redirect moved it; null otherwise.</summary>
    public string? RelocatedFrom { get; init; }

    /// <summary>The packages module-info.java exports to everyone; null when the sources have no module descriptor.</summary>
    public IReadOnlySet<string>? ExportedPackages { get; init; }

    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>
    /// For a BOM or parent POM: what it manages, resolved through its parents and imported BOMs with properties interpolated, ordered by
    /// <c>group:artifact</c>. A version that cannot be known statically is null with the reason in the entry's detail.
    /// </summary>
    public IReadOnlyList<ResolvedDependency> Managed { get; init; } = [];

    /// <summary>For a BOM or parent POM: POMs needed to resolve <see cref="Managed"/> that could not be read.</summary>
    public IReadOnlyList<string> MissingPoms { get; init; } = [];

    /// <summary>For a BOM or parent POM: its own parent, <c>group:artifact:version</c>; null when it has none.</summary>
    public string? Parent { get; init; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file that is still open is removed with the next clean-up of the work folder.
        }
    }
}

/// <summary>
/// Fetches what describes one artifact's API and unpacks it: the POM (kept in the POM cache for the pins), a relocation followed once, a Gradle
/// module redirect followed once, then the <c>-sources.jar</c>; with no Java sources, the main jar (or an Android archive's <c>classes.jar</c>) for its
/// class files. The caches on this computer are read first; a <c>-SNAPSHOT</c> version is read from them only.
/// </summary>
internal sealed class MavenPackageLoader(MavenRepositoryClient client, LocalMavenCache local, MavenOptions options, ILogger<MavenPackageLoader> logger)
{
    private const long MaxPomBytes = 4_000_000;
    private const int MaxPomFetchRounds = 12;

    /// <exception cref="NuGetLoadException">The artifact or its POM is not found, a file is too big or does not match its checksum.</exception>
    public async Task<LoadedMavenPackage> LoadAsync(MavenCoordinates coordinates, string version, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        Directory.CreateDirectory(options.WorkDirectory);
        RemoveStale();
        var work = Path.Combine(options.WorkDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            return await LoadInto(work, coordinates, version, ct).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(work);
            throw;
        }
    }

    private async Task<LoadedMavenPackage> LoadInto(string work, MavenCoordinates requested, string requestedVersion, CancellationToken ct)
    {
        var notes = new List<string>();
        var current = requested;
        var version = requestedVersion;
        var pom = await ReadPomAsync(current, version, ct).ConfigureAwait(false)
            ?? throw new NuGetLoadException($"'{current.Id}' {version} was not found in the configured repositories (Waymark:Maven:RepositoryUrls) or the caches of this computer.", current.Id, version);

        if (pom.Relocation is { } relocation)
        {
            var target = new MavenCoordinates(relocation.GroupId ?? current.Group, relocation.ArtifactId ?? current.Artifact);
            var targetVersion = relocation.Version ?? version;
            if (target != current || targetVersion != version)
            {
                notes.Add($"{current.Id} {version} is relocated to {target.Id} {targetVersion}; the relocated artifact is shown.");
                current = target;
                version = targetVersion;
                pom = await ReadPomAsync(current, version, ct).ConfigureAwait(false)
                    ?? throw new NuGetLoadException($"'{requested.Id}' is relocated to '{current.Id}' {version}, which was not found.", requested.Id, requestedVersion);
                if (pom.Relocation is not null)
                {
                    notes.Add($"{current.Id} is relocated again; that second relocation was not followed.");
                }
            }
        }

        if (string.Equals(pom.Packaging, "pom", StringComparison.Ordinal))
        {
            var (managed, missing) = await ResolveManagedAsync(current, version, ct).ConfigureAwait(false);
            return new LoadedMavenPackage(work)
            {
                Resolved = current,
                ResolvedVersion = version,
                RelocatedFrom = current == requested ? null : requested.Id,
                ReadFrom = LoadedMavenPackage.FromNothing,
                Notes = notes,
                Managed = managed,
                MissingPoms = missing,
                Parent = pom.Parent is { GroupId: { } parentGroup, ArtifactId: { } parentArtifact } parent
                    ? $"{parentGroup}:{parentArtifact}" + (parent.Version is null ? string.Empty : ":" + parent.Version)
                    : null,
            };
        }

        var extension = string.Equals(pom.Packaging, "aar", StringComparison.Ordinal) ? "aar" : "jar";
        if (!await HasFileAsync(current, version, MavenNames.FileName(current.Artifact, version, null, extension), ct).ConfigureAwait(false)
            && await RedirectAsync(current, version, ct).ConfigureAwait(false) is { } redirect)
        {
            notes.Add($"{current.Id} {version} publishes its JVM code as {redirect.Coordinates.Id} {redirect.Version} (Gradle module metadata).");
            current = redirect.Coordinates;
            version = redirect.Version;
            extension = "jar";
        }

        var sourcesName = MavenNames.FileName(current.Artifact, version, "sources", "jar");
        var sourcesJar = await FetchAsync(current, version, sourcesName, work, ct).ConfigureAwait(false);
        if (sourcesJar is not null)
        {
            var contents = Unpack(() => JarReader.ExtractSources(sourcesJar, Path.Combine(work, "src"), options, ct), current, version);
            if (contents.HasKotlinOrScala)
            {
                notes.Add("The sources jar also holds Kotlin or Scala files, which are not read.");
            }

            var javaFiles = contents.Files.Where(f => !f.EndsWith("module-info.java", StringComparison.Ordinal) && !f.EndsWith("package-info.java", StringComparison.Ordinal)).ToList();
            if (javaFiles.Count > 0)
            {
                IReadOnlySet<string>? exports = null;
                if (contents.HasModuleInfo)
                {
                    var moduleInfo = contents.Files.First(f => f.EndsWith("module-info.java", StringComparison.Ordinal));
                    exports = JavaApiModel.ReadExports(File.ReadAllText(Path.Combine(work, "src", moduleInfo.Replace('/', Path.DirectorySeparatorChar))));
                }

                return new LoadedMavenPackage(work)
                {
                    Files = javaFiles.Select(f => new MavenSourceFile(Path.Combine(work, "src", f.Replace('/', Path.DirectorySeparatorChar)), f)).ToList(),
                    ReadFrom = LoadedMavenPackage.FromSources,
                    Resolved = current,
                    ResolvedVersion = version,
                    RelocatedFrom = current == requested ? null : requested.Id,
                    ExportedPackages = exports,
                    Notes = notes,
                };
            }

            notes.Add("The sources jar holds no Java files, so the class files are read instead.");
        }
        else
        {
            notes.Add("The artifact publishes no sources jar, so its class files are read: no Javadoc, and parameter names only when it was compiled with them.");
        }

        var main = await FetchAsync(current, version, MavenNames.FileName(current.Artifact, version, null, extension), work, ct).ConfigureAwait(false)
            ?? throw new NuGetLoadException($"'{current.Id}' {version} has neither a sources jar nor a {extension} in the repositories, so there is nothing Waymark can read.", requested.Id, requestedVersion);
        if (extension == "aar")
        {
            main = Unpack(() => JarReader.ExtractInner(main, "classes.jar", work, options), current, version)
                ?? throw new NuGetLoadException($"The Android archive of '{current.Id}' {version} has no classes.jar.", requested.Id, requestedVersion);
        }

        return new LoadedMavenPackage(work)
        {
            ClassJar = main,
            ReadFrom = LoadedMavenPackage.FromClasses,
            Resolved = current,
            ResolvedVersion = version,
            RelocatedFrom = current == requested ? null : requested.Id,
            Notes = notes,
        };
    }

    /// <summary>The POM from the caches or the repositories, also written to the POM cache for static resolution.</summary>
    private async Task<PomModel?> ReadPomAsync(MavenCoordinates coordinates, string version, CancellationToken ct)
    {
        var fileName = MavenNames.FileName(coordinates.Artifact, version, null, "pom");
        var cached = local.Find(coordinates, version, fileName, out _);
        var text = cached is not null ? JavaBuildFiles.ReadText(cached, MaxPomBytes) : null;
        if (text is null && !MavenVersions.IsSnapshot(version))
        {
            text = await Network(() => client.GetTextAsync(coordinates, version, fileName, MaxPomBytes, ct), coordinates, version).ConfigureAwait(false);
        }

        if (text is null)
        {
            return null;
        }

        KeepPom(coordinates, version, fileName, text);
        return MavenPom.Parse(text) ?? throw new NuGetLoadException($"The POM of '{coordinates.Id}' {version} could not be read.", coordinates.Id, version);
    }

    /// <summary>
    /// What a POM-packaged artifact manages, resolved as Maven would: its own dependencyManagement, its parents' and every imported BOM's, with
    /// properties interpolated. The POMs this needs are fetched first (each kept in the POM cache), round by round, because each one read can name
    /// further parents or imports; a POM that cannot be fetched is listed in the missing POMs and its versions stay unresolved.
    /// </summary>
    internal async Task<(IReadOnlyList<ResolvedDependency> Managed, IReadOnlyList<string> MissingPoms)> ResolveManagedAsync(
        MavenCoordinates coordinates, string version, CancellationToken ct)
    {
        var source = new FolderPomSource(options.PomCacheDirectory);
        var limits = new MavenLimits();
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, ResolvedDependency> managed;
        IReadOnlyList<string> missing;
        var round = 0;
        while (true)
        {
            (managed, missing) = MavenResolver.ResolveBom(coordinates.Group, coordinates.Artifact, version, source, limits, ct);
            var toFetch = missing.Select(ParseMissingPom).OfType<(MavenCoordinates Coordinates, string Version)>()
                .Where(m => attempted.Add($"{m.Coordinates.Id}:{m.Version}"))
                .ToList();
            if (toFetch.Count == 0 || round++ >= MaxPomFetchRounds)
            {
                break;
            }

            foreach (var (pomCoordinates, pomVersion) in toFetch)
            {
                try
                {
                    await ReadPomAsync(pomCoordinates, pomVersion, ct).ConfigureAwait(false);
                }
                catch (NuGetLoadException ex)
                {
                    logger.LogInformation(ex, "The POM {Id} {Version}, needed to resolve what {Bom} manages, could not be read", pomCoordinates.Id, pomVersion, coordinates.Id);
                }
            }
        }

        var ordered = managed.Values
            .OrderBy(m => m.GroupId, StringComparer.Ordinal)
            .ThenBy(m => m.ArtifactId, StringComparer.Ordinal)
            .ToList();
        return (ordered, missing);
    }

    /// <summary><c>group:artifact:version</c> from a missing-POM entry; null for entries with a note (a limit reached, a parent without a version).</summary>
    internal static (MavenCoordinates Coordinates, string Version)? ParseMissingPom(string entry)
    {
        var parts = (entry ?? string.Empty).Split(':');
        return parts.Length == 3 && parts.All(LocalRepositoryPomSource.IsSafeCoordinate)
            ? (new MavenCoordinates(parts[0], parts[1]), parts[2])
            : null;
    }

    private void KeepPom(MavenCoordinates coordinates, string version, string fileName, string text)
    {
        try
        {
            var path = Path.Combine(options.PomCacheDirectory, Path.Combine(coordinates.Group.Split('.')), coordinates.Artifact, version, fileName);
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "The POM of {Id} {Version} could not be kept", coordinates.Id, version);
        }
    }

    private async Task<bool> HasFileAsync(MavenCoordinates coordinates, string version, string fileName, CancellationToken ct) =>
        local.Find(coordinates, version, fileName, out _) is not null
        || (!MavenVersions.IsSnapshot(version) && await Network(() => client.ExistsAsync(coordinates, version, fileName, ct), coordinates, version).ConfigureAwait(false));

    /// <summary>A Gradle <c>.module</c> whose variant says the code is <c>available-at</c> another artifact (a Kotlin multiplatform root, for one).</summary>
    private async Task<(MavenCoordinates Coordinates, string Version)?> RedirectAsync(MavenCoordinates coordinates, string version, CancellationToken ct)
    {
        if (MavenVersions.IsSnapshot(version))
        {
            return null;
        }

        var text = await Network(() => client.GetTextAsync(coordinates, version, MavenNames.FileName(coordinates.Artifact, version, null, "module"), MaxPomBytes, ct), coordinates, version)
            .ConfigureAwait(false);
        return text is null ? null : ReadAvailableAt(text);
    }

    internal static (MavenCoordinates Coordinates, string Version)? ReadAvailableAt(string moduleJson)
    {
        try
        {
            using var document = JsonDocument.Parse(moduleJson);
            if (!document.RootElement.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var candidates = variants.EnumerateArray()
                .Where(v => v.TryGetProperty("available-at", out var at) && at.ValueKind == JsonValueKind.Object)
                .Select(v => (Name: v.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty, At: v.GetProperty("available-at")))
                .OrderBy(v => v.Name.Contains("jvm", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(v => v.Name.Contains("Api", StringComparison.Ordinal) ? 0 : 1)
                .ToList();
            foreach (var (_, at) in candidates)
            {
                var group = at.TryGetProperty("group", out var g) ? g.GetString() : null;
                var module = at.TryGetProperty("module", out var m) ? m.GetString() : null;
                var target = at.TryGetProperty("version", out var v) ? v.GetString() : null;
                if (group is not null && module is not null && target is not null
                    && LocalRepositoryPomSource.IsSafeCoordinate(group) && LocalRepositoryPomSource.IsSafeCoordinate(module) && LocalRepositoryPomSource.IsSafeCoordinate(target))
                {
                    return (new MavenCoordinates(group, module), target);
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    /// <summary>A file from the caches, or downloaded into the work folder; null when neither has it.</summary>
    private async Task<string?> FetchAsync(MavenCoordinates coordinates, string version, string fileName, string work, CancellationToken ct)
    {
        var cached = local.Find(coordinates, version, fileName, out var verified);
        if (cached is not null && (verified || MavenVersions.IsSnapshot(version)))
        {
            return Size(cached) > options.MaxArchiveBytes
                ? throw new NuGetLoadException($"'{fileName}' is bigger than the limit of {options.MaxArchiveBytes / 1_000_000} MB (Waymark:Maven:MaxArchiveBytes).", coordinates.Id, version)
                : cached;
        }

        if (MavenVersions.IsSnapshot(version))
        {
            return null;
        }

        var destination = Path.Combine(work, "download-" + Guid.NewGuid().ToString("N") + Path.GetExtension(fileName));
        MavenDownload? download;
        try
        {
            download = await client.DownloadAsync(coordinates, version, fileName, destination, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or TimeoutException)
        {
            throw new PackageDownloadException($"Could not download '{fileName}': {ex.Message}", coordinates.Id, version, ex);
        }

        // An ~/.m2 file with no checksum beside it is used only when no repository has the artifact (a library built on this computer).
        return download?.Path ?? cached;
    }

    private static async Task<T> Network<T>(Func<Task<T>> call, MavenCoordinates coordinates, string version)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or TimeoutException)
        {
            throw new NuGetLoadException($"Could not read '{coordinates.Id}' {version} from the repositories: {ex.Message}", ex, coordinates.Id, version);
        }
    }

    private static T Unpack<T>(Func<T> unpack, MavenCoordinates coordinates, string version)
    {
        try
        {
            return unpack();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new NuGetLoadException($"Could not unpack '{coordinates.Id}' {version}: {ex.Message}", ex, coordinates.Id, version);
        }
    }

    private static long Size(string path) => new FileInfo(path).Length;

    private void RemoveStale()
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(options.WorkDirectory))
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) > TimeSpan.FromHours(6))
                {
                    TryDelete(folder);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "The work folder {Folder} could not be tidied", options.WorkDirectory);
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next clean-up.
        }
    }
}
