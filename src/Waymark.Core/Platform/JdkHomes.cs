using System.Globalization;

namespace Waymark.Core.Platform;

/// <param name="Home">The JDK folder (the one that holds bin and release).</param>
/// <param name="Major">The feature release: 8 for 1.8.0_392, 21 for 21.0.2.</param>
public sealed record JdkInfo(string Home, int Major, string Version, string? Vendor)
{
    public string JavaPath => Path.Combine(Home, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java");
}

/// <summary>
/// Finds installed JDKs from folders and their <c>release</c> files; it starts no program. Shared by the commands module (which JDK runs a build)
/// and the packages module (the JDK's own sources), so it lives in Core.
/// </summary>
public static class JdkHomes
{
    private const int MaxCandidates = 200;

    /// <summary>The JDK at <paramref name="home"/>: it needs a java launcher and a <c>release</c> file with <c>JAVA_VERSION</c>; null otherwise.</summary>
    public static JdkInfo? Read(string home)
    {
        if (string.IsNullOrWhiteSpace(home))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(home);
            var launcher = Path.Combine(full, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java");
            var release = Path.Combine(full, "release");
            if (!File.Exists(launcher) || !File.Exists(release))
            {
                return null;
            }

            var values = Text.JavaProperties.Parse(File.ReadAllText(release));
            var version = Unquote(values.GetValueOrDefault("JAVA_VERSION"));
            var major = MajorOf(version);
            return version is null || major is null ? null : new JdkInfo(full, major.Value, version, Unquote(values.GetValueOrDefault("IMPLEMENTOR")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary><c>1.8.0_392</c> is 8, <c>21.0.2</c> is 21, <c>17</c> is 17; null when the text is no version.</summary>
    public static int? MajorOf(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var parts = version.Trim().Split('.', '_', '-', '+');
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first))
        {
            return null;
        }

        if (first == 1 && parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var second))
        {
            return second;
        }

        return first;
    }

    /// <summary>
    /// The JDKs on this computer, de-duplicated by real path, in this order: <c>JAVA_HOME</c>; the parent of each <c>java</c> on <c>PATH</c> (never
    /// <c>/usr/bin/java</c> on macOS, a stub that opens a dialog); the Gradle, SDKMAN, asdf and IntelliJ download folders under the home folder;
    /// then the usual install folders of the platform.
    /// </summary>
    /// <param name="home">The user's home folder; null reads it from the system.</param>
    /// <param name="environment">Reads an environment variable; tests pass their own.</param>
    public static IReadOnlyList<JdkInfo> Find(string? home, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var userHome = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>();
        if (environment("JAVA_HOME") is { Length: > 0 } javaHome)
        {
            candidates.Add(javaHome);
        }

        foreach (var folder in (environment("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (OperatingSystem.IsMacOS() && folder.TrimEnd('/') == "/usr/bin")
            {
                continue;
            }

            var launcher = Path.Combine(folder, OperatingSystem.IsWindows() ? "java.exe" : "java");
            if (File.Exists(launcher))
            {
                var real = RealPath(launcher);
                var bin = Path.GetDirectoryName(real);
                if (bin is not null && Path.GetDirectoryName(bin) is { } jdk)
                {
                    candidates.Add(jdk);
                }
            }
        }

        if (!string.IsNullOrEmpty(userHome))
        {
            foreach (var relative in new[] { ".gradle/jdks", ".sdkman/candidates/java", ".asdf/installs/java", ".jdks" })
            {
                candidates.AddRange(Children(Path.Combine(userHome, relative)).SelectMany(MacHomeOrSelf));
            }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { environment("ProgramFiles"), environment("ProgramW6432") }.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var vendor in new[] { "Java", "Eclipse Adoptium", "Microsoft", "Amazon Corretto", "Zulu", "BellSoft" })
                {
                    candidates.AddRange(Children(Path.Combine(root!, vendor)));
                }
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates.AddRange(Children("/Library/Java/JavaVirtualMachines").SelectMany(MacHomeOrSelf));
            if (!string.IsNullOrEmpty(userHome))
            {
                candidates.AddRange(Children(Path.Combine(userHome, "Library", "Java", "JavaVirtualMachines")).SelectMany(MacHomeOrSelf));
            }

            foreach (var brew in new[] { "/opt/homebrew/opt", "/usr/local/opt" })
            {
                candidates.AddRange(Children(brew).Where(c => Path.GetFileName(c).StartsWith("openjdk", StringComparison.Ordinal))
                    .Select(c => Path.Combine(c, "libexec", "openjdk.jdk", "Contents", "Home")));
            }
        }
        else
        {
            candidates.AddRange(Children("/usr/lib/jvm"));
        }

        var seen = new HashSet<string>(PathComparisons.Comparer);
        var found = new List<JdkInfo>();
        foreach (var candidate in candidates.Take(MaxCandidates))
        {
            var jdk = Read(candidate);
            if (jdk is not null && seen.Add(RealPath(jdk.Home)))
            {
                found.Add(jdk);
            }
        }

        return found;
    }

    /// <summary>
    /// The lowest installed major that is at least the project's release and the build tool's minimum, and at most its maximum; a requested major
    /// must be installed and fit. The error names the versions found and what was needed.
    /// </summary>
    public static (JdkInfo? Jdk, string? Error) Choose(IReadOnlyList<JdkInfo> found, int? projectRelease, int toolMinimum, int? toolMaximum, int? requested)
    {
        ArgumentNullException.ThrowIfNull(found);
        var installed = found.Count == 0 ? "none" : string.Join(", ", found.Select(j => j.Major).Distinct().Order());
        if (found.Count == 0)
        {
            return (null, "No JDK was found (JAVA_HOME, PATH, ~/.gradle/jdks, ~/.sdkman, ~/.asdf, ~/.jdks and the usual install folders were searched). Install a JDK or set JAVA_HOME.");
        }

        var minimum = Math.Max(projectRelease ?? 0, toolMinimum);
        var range = toolMaximum is null ? $"{minimum} or newer" : $"{minimum} to {toolMaximum}";
        if (requested is not null)
        {
            var exact = found.Where(j => j.Major == requested).OrderBy(j => j.Version, StringComparer.Ordinal).LastOrDefault();
            if (exact is null)
            {
                return (null, $"JDK {requested} is not installed (found: {installed}).");
            }

            return exact.Major < minimum || (toolMaximum is not null && exact.Major > toolMaximum)
                ? (null, $"JDK {requested} does not fit: this build needs Java {range} (found: {installed}).")
                : (exact, null);
        }

        var fit = found
            .Where(j => j.Major >= minimum && (toolMaximum is null || j.Major <= toolMaximum))
            .OrderBy(j => j.Major)
            .FirstOrDefault();
        return fit is null ? (null, $"No installed JDK fits: this build needs Java {range} (found: {installed}).") : (fit, null);
    }

    private static IEnumerable<string> Children(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateDirectories(folder).Take(MaxCandidates).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>A macOS JDK bundle keeps its home in <c>Contents/Home</c>; other folders are their own home.</summary>
    private static IEnumerable<string> MacHomeOrSelf(string folder)
    {
        var bundled = Path.Combine(folder, "Contents", "Home");
        return Directory.Exists(bundled) ? [bundled, folder] : [folder];
    }

    private static string RealPath(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                return target.FullName;
            }

            var directory = new DirectoryInfo(path);
            return directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static string? Unquote(string? value) => value?.Trim().Trim('"');
}
