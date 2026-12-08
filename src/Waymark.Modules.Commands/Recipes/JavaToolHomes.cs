using Waymark.Core.Text;

namespace Waymark.Modules.Commands.Recipes;

/// <summary>
/// Finds an installed Maven or Gradle home (the folder with <c>bin</c>, <c>lib</c> and, for Maven, <c>boot</c>) from files: the tool's home variable,
/// the program on PATH with its links followed, Homebrew and SDKMAN. Nothing is started.
/// </summary>
public static class JavaToolHomes
{
    /// <param name="findOnPath">Finds a program on PATH by name, absolute, or null.</param>
    public static string? Find(string tool, string? userHome, Func<string, string?> environment, Func<string, string?> findOnPath)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(findOnPath);
        var isGradle = tool == JavaBuildFiles.Gradle;
        var candidates = new List<string?>();
        if (isGradle)
        {
            candidates.Add(environment("GRADLE_HOME"));
        }
        else
        {
            candidates.Add(environment("MAVEN_HOME"));
            candidates.Add(environment("M2_HOME"));
        }

        candidates.AddRange(FromProgram(findOnPath(isGradle ? "gradle" : "mvn")));
        var name = isGradle ? "gradle" : "maven";
        candidates.Add($"/opt/homebrew/opt/{name}/libexec");
        candidates.Add($"/usr/local/opt/{name}/libexec");
        if (!string.IsNullOrEmpty(userHome))
        {
            candidates.Add(Path.Combine(userHome, ".sdkman", "candidates", name, "current"));
        }

        return candidates.OfType<string>().Where(c => c.Length > 0).Select(SafeFull).OfType<string>().FirstOrDefault(home => IsHome(home, isGradle));
    }

    /// <summary>
    /// The Maven home a wrapper of kind <c>only-script</c> already unpacked under <c>~/.m2/wrapper/dists/&lt;distribution&gt;/&lt;hash&gt;/</c>, or null when
    /// the wrapper never ran on this computer.
    /// </summary>
    public static string? FindWrapperDistribution(string? userHome, string? distributionUrl)
    {
        if (string.IsNullOrEmpty(userHome) || string.IsNullOrEmpty(distributionUrl))
        {
            return null;
        }

        var file = distributionUrl[(distributionUrl.LastIndexOf('/') + 1)..];
        if (!file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var stem = file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file[..^7];
        if (!LocalRepositoryPomSource.IsSafeCoordinate(stem))
        {
            return null;
        }

        var dists = Path.Combine(userHome, ".m2", "wrapper", "dists", stem);
        if (!Directory.Exists(dists))
        {
            return null;
        }

        try
        {
            foreach (var hash in Directory.EnumerateDirectories(dists).Take(20))
            {
                foreach (var home in Directory.EnumerateDirectories(hash).Take(20))
                {
                    if (IsHome(home, isGradle: false))
                    {
                        return home;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }


    /// <summary>
    /// Which build tool a Java action starts, decided the way <see cref="JavaLaunch"/> decides it: a Gradle wrapper or a Maven wrapper with its jar runs
    /// the wrapper's version; a script-only Maven wrapper runs the distribution it already unpacked, else the installed Maven; no wrapper runs the
    /// installed tool. The approval card, java_info and the JDK choice all read this, so none of them names a tool that does not run.
    /// </summary>
    /// <param name="installedHome">The installed tool home (<see cref="Find"/>), or null when none was found.</param>
    public static JavaToolRun Resolve(JavaBuildInfo info, string? userHome, string? installedHome)
    {
        ArgumentNullException.ThrowIfNull(info);
        switch (info.Wrapper)
        {
            case { Kind: WrapperInfo.GradleKind } or { Kind: WrapperInfo.MavenJarKind, JarPath: not null }:
                return new JavaToolRun(null, info.Wrapper.Version, true);
            case { Kind: WrapperInfo.MavenScriptKind } scriptOnly when FindWrapperDistribution(userHome, scriptOnly.DistributionUrl) is { } unpacked:
                return new JavaToolRun(unpacked, scriptOnly.Version ?? VersionOf(info.Tool, unpacked), true);
            default:
                return new JavaToolRun(installedHome, VersionOf(info.Tool, installedHome), false);
        }
    }

    /// <summary>
    /// The version of an installed Maven or Gradle home, read from the names of its own jars (<c>lib/maven-core-3.9.11.jar</c>,
    /// <c>lib/gradle-launcher-9.9.3.jar</c>, <c>lib/gradle-gradle-cli-main-9.9.3.jar</c>); null when the home is unknown or not recognised.
    /// </summary>
    public static string? VersionOf(string tool, string? home)
    {
        if (string.IsNullOrEmpty(home))
        {
            return null;
        }

        var prefixes = tool == JavaBuildFiles.Gradle ? new[] { "gradle-gradle-cli-main-", "gradle-launcher-", "gradle-core-" } : new[] { "maven-core-" };
        try
        {
            var lib = Path.Combine(home, "lib");
            if (!Directory.Exists(lib))
            {
                return null;
            }

            foreach (var prefix in prefixes)
            {
                var jar = Directory.EnumerateFiles(lib, prefix + "*.jar").Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).FirstOrDefault();
                var version = jar?[prefix.Length..^4];
                if (version is { Length: > 0 } && char.IsAsciiDigit(version[0]))
                {
                    return version;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }
    public static bool IsHome(string home, bool isGradle) =>
        isGradle
            ? Directory.Exists(Path.Combine(home, "lib")) && File.Exists(Path.Combine(home, "bin", "gradle"))
            : File.Exists(Path.Combine(home, "bin", "m2.conf")) && Directory.Exists(Path.Combine(home, "boot"));

    // bin/mvn or bin/gradle, links followed: the home is the folder above bin. Homebrew's bin script sits beside a libexec home.
    private static IEnumerable<string?> FromProgram(string? program)
    {
        if (program is null)
        {
            yield break;
        }

        string? target = program;
        try
        {
            target = new FileInfo(program).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? program;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the path as found.
        }

        var home = Path.GetDirectoryName(Path.GetDirectoryName(target));
        yield return home;
        if (home is not null)
        {
            yield return Path.Combine(home, "libexec");
        }
    }

    private static string? SafeFull(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

/// <summary>The build tool a Java action starts: its home when it is an installed tool or an unpacked distribution, its version, and whether a wrapper chose it.</summary>
public sealed record JavaToolRun(string? Home, string? Version, bool FromWrapper);
