using System.Net;
using System.Text.Json;
using NuGet.Versioning;
using Waymark.Host.Cli;

namespace Waymark.Host.Updates;

/// <summary>
/// The update check of a copy that was installed from the package: asks nuget.org whether a newer version is published. Commits on main do not count here,
/// because this owner can only get what is published. Nothing about the user is sent.
/// </summary>
/// <param name="installed">The version that is installed.</param>
public sealed class PackageUpdateChecker(IHttpClientFactory clients, string installed, ILogger<PackageUpdateChecker> logger) : IUpdateChecker
{
    public const string HttpClientName = "waymark-package-updates";

    // nuget.org wants the id in lower case here.
    internal static readonly string VersionsPath = $"v3-flatcontainer/{PackageLayout.PackageId.ToLowerInvariant()}/index.json";

    /// <param name="source">Not used: a package is known by its version, not by the commit it was built from.</param>
    public async Task<UpdateAnswer> CheckAsync(BuildSource source, CancellationToken ct)
    {
        if (!NuGetVersion.TryParse(installed, out var current))
        {
            logger.LogDebug("The installed package version {Version} cannot be read, so it cannot be compared", installed);
            return UpdateAnswer.Unknown;
        }

        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var response = await client.GetAsync(VersionsPath, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Not published (yet): a package that was built and installed by hand.
                return UpdateAnswer.Current;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("nuget.org answered the update check with {Status}; it will be tried again", (int)response.StatusCode);
                return UpdateAnswer.Unknown;
            }

            if (Newest(await response.Content.ReadAsByteArrayAsync(ct), current.IsPrerelease) is not { } newest)
            {
                logger.LogDebug("nuget.org's answer had no versions; the update check will be tried again");
                return UpdateAnswer.Unknown;
            }

            return newest > current ? UpdateAnswer.Newer : UpdateAnswer.Current;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Offline, slow or an answer that is not JSON: normal for a computer, so it is not an error in the owner's log.
            logger.LogDebug(ex, "nuget.org could not be asked for updates; it will be tried again");
            return UpdateAnswer.Unknown;
        }
    }

    /// <summary>A preview is offered only to someone who runs one; the install scripts then ask for previews too.</summary>
    private static NuGetVersion? Newest(byte[] body, bool previews)
    {
        using var json = JsonDocument.Parse(body);
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return versions.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => NuGetVersion.TryParse(item.GetString(), out var version) ? version : null)
            .Where(version => version is not null && (previews || !version.IsPrerelease))
            .Max();
    }
}
