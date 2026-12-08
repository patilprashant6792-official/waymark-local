using Waymark.Core.Platform;
using Waymark.Core.Text;
using Waymark.Modules.Commands.Recipes;

namespace Waymark.Modules.Commands.Policy;

/// <summary>
/// The plain sentences the approval card shows for a Java build: what in the project can change what runs (the wrapper jar, the distribution it
/// downloads, Maven core extensions and arguments, JVM options, build logic, repositories, build scans) and which JDK and tool run it.
/// </summary>
public static class JavaRiskFlags
{
    public static readonly IReadOnlyList<string> OfficialHosts = ["services.gradle.org", "repo.maven.apache.org", "archive.apache.org", "repo1.maven.org"];

    /// <param name="run">The tool that really runs (<see cref="JavaToolHomes.Resolve"/>); null reads it from the wrapper alone.</param>
    public static async Task<IReadOnlyList<string>> ForAsync(
        JavaBuildInfo info,
        JavaLaunch launch,
        JdkInfo jdk,
        WrapperChecksums checksums,
        string? userHome,
        CancellationToken ct,
        JavaToolRun? run = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(jdk);
        ArgumentNullException.ThrowIfNull(checksums);
        var flags = new List<string>();
        var toolName = info.Tool == JavaBuildFiles.Gradle ? "Gradle" : "Maven";
        // A script-only Maven wrapper that never ran is not used: the installed Maven runs, so nothing is downloaded and its URL changes nothing.
        var wrapperRuns = run?.FromWrapper ?? true;
        if (info.Wrapper is { } wrapper && wrapperRuns)
        {
            await AddWrapperJarAsync(flags, wrapper, toolName, checksums, ct).ConfigureAwait(false);
            AddDistribution(flags, wrapper, toolName, userHome);
        }

        if (info.Extensions.Count > 0)
        {
            flags.Add($"Maven core extensions run inside Maven: {string.Join(", ", info.Extensions)}.");
        }

        if (info.MavenConfigLines.Count > 0)
        {
            flags.Add($"Maven adds these arguments from .mvn/maven.config: {string.Join(" ", info.MavenConfigLines)}.");
        }

        if (launch.DroppedJvmOptions.Count > 0)
        {
            flags.Add($"Left out of .mvn/jvm.config (they could load code into Maven): {string.Join(" ", launch.DroppedJvmOptions)}.");
        }

        if (info.Tool == JavaBuildFiles.Gradle && JvmConfigFilter.Filter(info.JvmConfigTokens).Dropped is { Count: > 0 } gradleJvm)
        {
            flags.Add($"gradle.properties gives the build JVM options that Gradle applies itself and Waymark cannot remove: {string.Join(" ", gradleJvm)}.");
        }

        if (info.HasBuildLogic)
        {
            flags.Add("The build runs build logic kept in the workspace (buildSrc, an included build, an applied script or a Maven plugin module).");
        }

        if (info.UsesMavenLocal)
        {
            flags.Add("The build reads dependencies from a local folder (mavenLocal or a file: repository), which anything on this computer can change.");
        }

        if (info.HasInsecureRepository)
        {
            flags.Add("The build declares a repository over plain http, so a download can be changed on the way.");
        }

        if (info.HasBuildScan)
        {
            flags.Add("A build-scan plugin is applied: data about this build may be sent to a Develocity server.");
        }

        flags.Add($"Runs with JDK {jdk.Version}{(jdk.Vendor is null ? string.Empty : " (" + jdk.Vendor + ")")} at {jdk.Home} and {ToolPhrase(info, run, toolName)}.");
        return flags;
    }

    private static string ToolPhrase(JavaBuildInfo info, JavaToolRun? run, string toolName)
    {
        if (run is null)
        {
            return info.Wrapper?.Version is { } version ? $"{toolName} {version}" : $"the installed {toolName}";
        }

        var named = run.Version is null ? toolName : $"{toolName} {run.Version}";
        return run.FromWrapper ? $"{named} (from the wrapper)" : run.Home is null ? $"the installed {toolName}" : $"the installed {named}";
    }

    private static async Task AddWrapperJarAsync(List<string> flags, WrapperInfo wrapper, string toolName, WrapperChecksums checksums, CancellationToken ct)
    {
        if (wrapper.JarPath is null)
        {
            return;
        }

        var hashes = WrapperChecksums.HashJar(wrapper.JarPath);
        var known = hashes is { } h ? await checksums.IsKnownAsync(wrapper, h.Sha256, h.Sha1, ct).ConfigureAwait(false) : null;
        if (known == false)
        {
            flags.Add($"The {toolName} wrapper jar does not match the checksum {toolName} publishes for its version: it may have been changed. It runs first.");
        }
        else if (known is null)
        {
            flags.Add($"The {toolName} wrapper jar could not be checked against a published checksum. It runs first.");
        }
    }

    private static void AddDistribution(List<string> flags, WrapperInfo wrapper, string toolName, string? userHome)
    {
        if (string.IsNullOrEmpty(wrapper.DistributionUrl))
        {
            return;
        }

        var host = Uri.TryCreate(wrapper.DistributionUrl, UriKind.Absolute, out var uri) ? uri.Host : wrapper.DistributionUrl;
        var official = uri is not null && uri.Scheme == Uri.UriSchemeHttps && OfficialHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);
        if (!official)
        {
            flags.Add($"The wrapper downloads {toolName} from {host}, not from the official site over https.");
        }

        if (string.IsNullOrEmpty(wrapper.DistributionSha256))
        {
            flags.Add($"The wrapper's {toolName} download is not pinned by a checksum (distributionSha256Sum).");
        }

        if (!IsDownloaded(wrapper, userHome))
        {
            flags.Add($"The first run downloads {toolName}{(wrapper.Version is null ? string.Empty : " " + wrapper.Version)} from {host}.");
        }
    }

    /// <summary>Whether the wrapper's distribution is already unpacked under <c>~/.gradle/wrapper/dists</c> or <c>~/.m2/wrapper/dists</c>.</summary>
    public static bool IsDownloaded(WrapperInfo wrapper, string? userHome)
    {
        ArgumentNullException.ThrowIfNull(wrapper);
        if (string.IsNullOrEmpty(userHome) || string.IsNullOrEmpty(wrapper.DistributionUrl))
        {
            return false;
        }

        var file = wrapper.DistributionUrl[(wrapper.DistributionUrl.LastIndexOf('/') + 1)..];
        var stem = file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
        if (!LocalRepositoryPomSource.IsSafeCoordinate(stem))
        {
            return false;
        }

        var dists = wrapper.Kind == WrapperInfo.GradleKind
            ? Path.Combine(userHome, ".gradle", "wrapper", "dists", stem)
            : Path.Combine(userHome, ".m2", "wrapper", "dists", stem);
        return Directory.Exists(dists);
    }
}
