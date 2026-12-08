using Waymark.Core.NuGetIndex;

namespace Waymark.Modules.NuGet.Indexing;

/// <param name="PackageId">A NuGet or npm id, a PyPI project name, or Maven coordinates <c>group:artifact</c>.</param>
/// <param name="Version">Exact version, or null for the latest.</param>
/// <param name="TargetFramework">Short framework name, or null for the configured default. A PyPI, npm or Maven request has none: its target is the ecosystem's (<see cref="PackageEcosystems.TargetOf"/>).</param>
/// <param name="IncludePrerelease">Only matters when <paramref name="Version"/> is null.</param>
/// <param name="AdditionalPackageIds">Resolver packages, set after a missing-assembly error (NuGet only).</param>
/// <param name="Ecosystem">nuget, pypi, npm or maven; see <see cref="PackageEcosystems"/>.</param>
public sealed record PackageIndexRequest(
    string PackageId,
    string? Version = null,
    string? TargetFramework = null,
    bool IncludePrerelease = false,
    IReadOnlyList<string>? AdditionalPackageIds = null,
    string Ecosystem = PackageEcosystems.NuGet);

/// <summary>Makes sure a package is indexed (downloading and reading it when it is not) and returns the ready index.</summary>
internal interface IPackageIndexer
{
    /// <param name="refresh">Rebuild even when a usable index exists (and bypass the cached reflection result).</param>
    Task<NuGetPackageIndex> EnsureIndexedAsync(PackageIndexRequest request, bool refresh, CancellationToken cancellationToken);
}
