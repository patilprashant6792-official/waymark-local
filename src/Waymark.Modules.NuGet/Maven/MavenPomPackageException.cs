using Waymark.Core.Text;
using Waymark.Modules.NuGet.Loading;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>
/// The artifact is POM-packaged (a BOM or a parent), so it has no API to index. It carries what the POM manages, resolved through its parents and
/// imported BOMs, so the pkg_* tools answer with that list as a normal result; callers that only know <see cref="NuGetLoadException"/> still get a
/// message that names what it manages.
/// </summary>
internal sealed class MavenPomPackageException : NuGetLoadException
{
    private const int MessageEntries = 40;

    public MavenPomPackageException(string packageId, string version, IReadOnlyList<ResolvedDependency> managed, string? parent, IReadOnlyList<string> missingPoms)
        : base(BuildMessage(packageId, version, managed, parent), packageId, version)
    {
        ArtifactId = packageId;
        ArtifactVersion = version;
        Managed = managed ?? [];
        Parent = parent;
        MissingPoms = missingPoms ?? [];
    }

    /// <summary><c>group:artifact</c> of the POM.</summary>
    public string ArtifactId { get; }

    public string ArtifactVersion { get; }

    /// <summary>What the POM manages, ordered by <c>group:artifact</c>.</summary>
    public IReadOnlyList<ResolvedDependency> Managed { get; }

    /// <summary>The POM's own parent, <c>group:artifact:version</c>; null when it has none.</summary>
    public string? Parent { get; }

    /// <summary>POMs that could not be read, so some versions may be missing or unresolved.</summary>
    public IReadOnlyList<string> MissingPoms { get; }

    /// <summary><c>group:artifact:version</c> of one managed entry, the version written as <c>?</c> when it is unresolved.</summary>
    public static string Coordinates(ResolvedDependency entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return $"{entry.GroupId}:{entry.ArtifactId}:{entry.Version ?? "?"}";
    }

    private static string BuildMessage(string packageId, string version, IReadOnlyList<ResolvedDependency>? managed, string? parent)
    {
        var count = managed?.Count ?? 0;
        if (count == 0)
        {
            return $"'{packageId}' {version} is a POM (a BOM or a parent), not a library, so it has no API, and it manages no artifacts"
                + (parent is null ? "." : $"; look up its parent {parent}.");
        }

        return $"'{packageId}' {version} is a POM (a BOM or a parent), not a library, so it has no API. It manages {count} artifact(s): "
            + string.Join(", ", managed!.Take(MessageEntries).Select(Coordinates))
            + (count > MessageEntries ? " ..." : string.Empty);
    }
}
