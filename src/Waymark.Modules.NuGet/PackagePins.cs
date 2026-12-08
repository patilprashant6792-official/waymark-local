using Microsoft.Extensions.Logging;
using Waymark.Core.NuGetIndex;
using Waymark.Core.Security;
using Waymark.Core.Text;
using Waymark.Modules.NuGet.Maven;

namespace Waymark.Modules.NuGet;

/// <summary>Looks up the version a project pins for a package, so a lookup shows the API the project really runs.</summary>
public interface IPackagePins
{
    /// <summary>
    /// The version the lock file of the project pins for <paramref name="packageId"/> in the given ecosystem (pypi: uv.lock, poetry.lock, pdm.lock, pylock.toml;
    /// npm: package-lock.json, pnpm-lock.yaml, yarn.lock); null when no workspace was named (the caller then falls back to the latest).
    /// </summary>
    /// <exception cref="ArgumentException">The workspace or the project folder is unknown, no lock file exists, or the package is not in it.</exception>
    Task<string?> FindAsync(string ecosystem, string? workspace, string? project, string packageId, CancellationToken ct);

    /// <summary>
    /// The package id to look up and the version the project pins for it. For nuget, pypi and npm the id is unchanged and the version is
    /// <see cref="FindAsync"/>'s. For maven the build decides (a POM, a Gradle build, a lock file or a kept java_deps result), and a bare artifact id
    /// becomes <c>group:artifact</c> when exactly one dependency has that name.
    /// </summary>
    /// <exception cref="ArgumentException">As <see cref="FindAsync"/>; for maven also a bare artifact without a workspace, or a version that is unresolved.</exception>
    Task<(string PackageId, string? Version)> ResolveAsync(string ecosystem, string? workspace, string? project, string packageId, CancellationToken ct);
}

internal sealed class PackagePins(
    IPathGuard guard,
    IJavaDepsCache javaDeps,
    MavenRepositoryClient maven,
    MavenOptions mavenOptions,
    ILogger<PackagePins> logger) : IPackagePins
{
    private const int MaxFetchedPoms = 20;
    private const long MaxPomBytes = 4_000_000;

    public async Task<(string PackageId, string? Version)> ResolveAsync(string ecosystem, string? workspace, string? project, string packageId, CancellationToken ct)
    {
        if (ecosystem != PackageEcosystems.Maven)
        {
            return (packageId, await FindAsync(ecosystem, workspace, project, packageId, ct).ConfigureAwait(false));
        }

        var id = packageId?.Trim() ?? string.Empty;
        if (JdkPackageIndexer.IsJdk(id))
        {
            return (JdkPackageIndexer.PackageId, await JdkReleaseAsync(workspace, project, ct).ConfigureAwait(false));
        }
        if (string.IsNullOrWhiteSpace(workspace))
        {
            if (MavenNames.IsBareArtifact(id))
            {
                throw new ArgumentException(
                    $"'{id}' is only an artifact id. Pass packageId as 'group:artifact', or name the workspace so the project's build tells which '{id}' it uses.",
                    nameof(packageId));
            }

            return (id, null);
        }

        var (root, folder, where) = await LocateAsync(workspace, project, ct).ConfigureAwait(false);
        var pins = await JavaPins.ReadAsync(root, folder, Poms(), javaDeps, ct).ConfigureAwait(false)
            ?? throw new ArgumentException($"No pom.xml or Gradle build was found for {where}. Pass 'version' yourself, as code_skeleton shows it.");
        if (pins.MissingPoms.Count > 0 && await FetchMissingAsync(pins.MissingPoms, ct).ConfigureAwait(false) > 0)
        {
            pins = await JavaPins.ReadAsync(root, folder, Poms(), javaDeps, ct).ConfigureAwait(false) ?? pins;
        }

        var (found, version) = JavaPins.Find(pins, id);
        return (found, version);
    }

    public async Task<string?> FindAsync(string ecosystem, string? workspace, string? project, string packageId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return null;
        }

        if (ecosystem == PackageEcosystems.Maven)
        {
            return (await ResolveAsync(ecosystem, workspace, project, packageId, ct).ConfigureAwait(false)).Version;
        }

        var (root, folder, where) = await LocateAsync(workspace, project, ct).ConfigureAwait(false);
        if (ecosystem == PackageEcosystems.Npm)
        {
            var pins = await NodeLockFiles.ReadAsync(root, folder, ct).ConfigureAwait(false)
                ?? throw new ArgumentException($"No lock file (package-lock.json, pnpm-lock.yaml or yarn.lock) was found for {where}. Pass 'version' yourself, as code_skeleton shows it.");
            return pins.Versions.TryGetValue(packageId, out var npmVersion)
                ? npmVersion
                : throw new ArgumentException($"'{packageId}' is not in {pins.LockFile}, so this project does not install it. Pass 'version' to look at a release anyway.");
        }

        var python = await PythonLockFiles.ReadAsync(root, folder, ct).ConfigureAwait(false)
            ?? throw new ArgumentException($"No lock file (uv.lock, poetry.lock, pdm.lock or pylock.toml) was found for {where}. Pass 'version' yourself, as code_skeleton shows it.");
        return python.Versions.TryGetValue(PythonLockFiles.Normalize(packageId), out var version)
            ? version
            : throw new ArgumentException($"'{packageId}' is not in {python.LockFile}, so this project does not install it. Pass 'version' to look at a release anyway.");
    }

    private async Task<(string Root, string Folder, string Where)> LocateAsync(string workspace, string? project, CancellationToken ct)
    {
        var found = await guard.GetWorkspaceAsync(workspace, ct).ConfigureAwait(false);
        var root = Path.GetFullPath(found.Path);
        var folder = root;
        if (!string.IsNullOrWhiteSpace(project))
        {
            var target = guard.Resolve(found, project.Trim()).AbsolutePath;
            folder = Directory.Exists(target) ? target : Path.GetDirectoryName(target) ?? root;
        }

        return (root, folder, string.IsNullOrWhiteSpace(project) ? "the workspace" : $"'{project}'");
    }

    /// <summary>The Java release the project compiles for (a major such as "21"), so the JDK of that release is read; null without a workspace or a release.</summary>
    private async Task<string?> JdkReleaseAsync(string? workspace, string? project, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return null;
        }

        var (root, folder, _) = await LocateAsync(workspace, project, ct).ConfigureAwait(false);
        var pins = await JavaPins.ReadAsync(root, folder, Poms(), javaDeps, ct).ConfigureAwait(false);
        return Waymark.Core.Platform.JdkHomes.MajorOf(pins?.JavaRelease)?.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private IPomSource Poms() =>
        new CompositePomSource(new LocalRepositoryPomSource(mavenOptions.LocalRepository), new FolderPomSource(mavenOptions.PomCacheDirectory));

    /// <summary>Fetches up to 20 POMs static resolution missed into the POM cache; returns how many arrived.</summary>
    private async Task<int> FetchMissingAsync(IReadOnlyList<string> missing, CancellationToken ct)
    {
        var fetched = 0;
        foreach (var entry in missing.Take(MaxFetchedPoms))
        {
            var parts = entry.Split(' ')[0].Split(':');
            if (parts.Length != 3 || !parts.All(LocalRepositoryPomSource.IsSafeCoordinate) || MavenVersions.IsSnapshot(parts[2]))
            {
                continue;
            }

            var coordinates = new MavenCoordinates(parts[0], parts[1]);
            var fileName = MavenNames.FileName(parts[1], parts[2], null, "pom");
            var path = Path.Combine(mavenOptions.PomCacheDirectory, Path.Combine(parts[0].Split('.')), parts[1], parts[2], fileName);
            if (File.Exists(path))
            {
                continue;
            }

            try
            {
                var text = await maven.GetTextAsync(coordinates, parts[2], fileName, MaxPomBytes, ct).ConfigureAwait(false);
                if (text is null)
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, text, ct).ConfigureAwait(false);
                fetched++;
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                logger.LogInformation(ex, "The POM {Coordinates} could not be fetched for static resolution", entry);
            }
        }

        return fetched;
    }
}
