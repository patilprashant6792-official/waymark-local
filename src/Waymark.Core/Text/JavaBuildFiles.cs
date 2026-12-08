namespace Waymark.Core.Text;

/// <summary>Names of the files that describe a Java build, shared by the build fingerprint, the pins cache, the scanner and the skeleton.</summary>
public static class JavaBuildFiles
{
    public const string Maven = "maven";
    public const string Gradle = "gradle";
    public const string Ant = "ant";

    public const long MaxBuildFileChars = 4_000_000;

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "pom.xml", "build.xml", "settings.gradle", "settings.gradle.kts", "build.gradle", "build.gradle.kts", "gradle.properties", "gradle.lockfile",
        "buildscript-gradle.lockfile", "libs.versions.toml", "verification-metadata.xml", "gradle-wrapper.properties", "maven-wrapper.properties",
        "gradle-wrapper.jar", "maven-wrapper.jar", "gradlew", "gradlew.bat", "mvnw", "mvnw.cmd", "extensions.xml", "maven.config", "jvm.config",
        "toolchains.xml", "lombok.config", ".java-version", ".sdkmanrc", ".tool-versions",
    };

    private static readonly string[] MarkerNames = ["pom.xml", "settings.gradle.kts", "settings.gradle", "build.gradle.kts", "build.gradle", "build.xml"];

    private static readonly FileStreamOptions ReadOptions = new()
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.ReadWrite | FileShare.Delete,
    };

    /// <summary>A file whose change can change what a Java build runs; <paramref name="relativePath"/> is relative to the workspace or build root.</summary>
    public static bool IsBuildFile(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var path = relativePath.Replace('\\', '/');
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var name = segments[^1];
        if (Names.Contains(name)
            || name.EndsWith(".gradle", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".gradle.kts", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".versions.toml", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return segments.Take(segments.Length - 1).Any(s => s.Equals("buildSrc", StringComparison.OrdinalIgnoreCase) || s.Equals("build-logic", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Which file marks a Java project folder best: lower wins; <see cref="int.MaxValue"/> means the file is no marker.</summary>
    public static int MarkerRank(string fileName)
    {
        for (var i = 0; i < MarkerNames.Length; i++)
        {
            if (MarkerNames[i].Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    /// <summary>
    /// The build tool of a folder: Gradle when it has a Gradle build file and either no <c>pom.xml</c>, or a <c>settings.gradle*</c> or <c>gradlew</c>;
    /// Maven for a <c>pom.xml</c>; Ant for a <c>build.xml</c>; else null.
    /// </summary>
    public static string? ToolOf(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var hasPom = File.Exists(Path.Combine(folder, "pom.xml"));
        var hasSettings = File.Exists(Path.Combine(folder, "settings.gradle")) || File.Exists(Path.Combine(folder, "settings.gradle.kts"));
        var hasGradle = hasSettings || File.Exists(Path.Combine(folder, "build.gradle")) || File.Exists(Path.Combine(folder, "build.gradle.kts"));
        if (hasGradle && (!hasPom || hasSettings || File.Exists(Path.Combine(folder, "gradlew"))))
        {
            return Gradle;
        }

        if (hasPom)
        {
            return Maven;
        }

        return File.Exists(Path.Combine(folder, "build.xml")) ? Ant : null;
    }

    /// <summary>The text of a file read with shared access, cut at <paramref name="maxChars"/>; null when it is missing, a link, or cannot be read.</summary>
    public static string? ReadText(string path, long maxChars = MaxBuildFileChars)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null)
            {
                return null;
            }

            using var stream = new FileStream(path, ReadOptions);
            using var reader = new StreamReader(stream);
            var limit = (int)Math.Min(maxChars, int.MaxValue - 1);
            var buffer = new char[Math.Min(limit + 1, Math.Max(16, (int)Math.Min(info.Length + 1, limit + 1)))];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            return new string(buffer, 0, Math.Min(read, limit));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or lies below it.</summary>
    public static bool IsInside(string root, string path)
    {
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = Waymark.Core.Platform.PathComparisons.Comparison;
        return full.Equals(top, comparison) || full.StartsWith(top + Path.DirectorySeparatorChar, comparison);
    }
}
