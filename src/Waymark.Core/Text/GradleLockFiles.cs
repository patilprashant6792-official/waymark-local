namespace Waymark.Core.Text;

/// <param name="LockFile">The lock file, relative to the workspace folder, with '/' separators.</param>
/// <param name="Versions"><c>group:artifact</c> to the version the lock pins.</param>
/// <param name="BuildFileNewer">True when a build file beside the lock was changed after it, so the lock may be stale.</param>
public sealed record GradlePins(string LockFile, IReadOnlyDictionary<string, string> Versions, bool BuildFileNewer);

/// <summary>
/// Reads Gradle dependency lock files: <c>gradle.lockfile</c>, <c>buildscript-gradle.lockfile</c> and the older <c>gradle/dependency-locks/*.lockfile</c>
/// of the nearest folder from the project folder up to the workspace folder. A line is <c>group:artifact:version=conf1,conf2</c>.
/// </summary>
public static class GradleLockFiles
{
    private const int MaxLockChars = 4_000_000;

    public static Task<GradlePins?> ReadAsync(string root, string folder, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        return Task.Run(() => Read(root, folder, ct), ct);
    }

    public static GradlePins? Read(string root, string folder, CancellationToken ct)
    {
        var top = Path.GetFullPath(root);
        var current = Path.GetFullPath(folder);
        while (current is not null && JavaBuildFiles.IsInside(top, current))
        {
            ct.ThrowIfCancellationRequested();
            var files = LockFilesIn(current);
            if (files.Count > 0)
            {
                var entries = new Dictionary<string, List<(string Version, string[] Configurations)>>(StringComparer.Ordinal);
                foreach (var file in files)
                {
                    Parse(JavaBuildFiles.ReadText(file, MaxLockChars) ?? string.Empty, entries);
                }

                var versions = entries.ToDictionary(e => e.Key, e => Choose(e.Value), StringComparer.Ordinal);
                var lockTime = files.Max(File.GetLastWriteTimeUtc);
                var buildNewer = new[] { "build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts" }
                    .Select(name => Path.Combine(current, name))
                    .Where(File.Exists)
                    .Any(path => File.GetLastWriteTimeUtc(path) > lockTime);
                return new GradlePins(Path.GetRelativePath(top, files[0]).Replace('\\', '/'), versions, buildNewer);
            }

            if (string.Equals(current, top, Waymark.Core.Platform.PathComparisons.Comparison))
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    /// <summary>The lines of one lock file added to <paramref name="entries"/>; <c>#</c> comments and the <c>empty=</c> line are skipped.</summary>
    public static void Parse(string text, Dictionary<string, List<(string Version, string[] Configurations)>> entries)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line.StartsWith("empty=", StringComparison.Ordinal))
            {
                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            var coordinates = (equals < 0 ? line : line[..equals]).Split(':');
            if (coordinates.Length < 3)
            {
                continue;
            }

            var configurations = equals < 0 ? [] : line[(equals + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var key = $"{coordinates[0]}:{coordinates[1]}";
            if (!entries.TryGetValue(key, out var list))
            {
                list = [];
                entries[key] = list;
            }

            list.Add((coordinates[2], configurations));
        }
    }

    /// <summary>The version in <c>runtimeClasspath</c>, else in <c>compileClasspath</c>, else the highest.</summary>
    public static string Choose(IReadOnlyList<(string Version, string[] Configurations)> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        foreach (var configuration in new[] { "runtimeClasspath", "compileClasspath" })
        {
            var hit = candidates.FirstOrDefault(c => c.Configurations.Contains(configuration, StringComparer.Ordinal));
            if (hit.Version is not null)
            {
                return hit.Version;
            }
        }

        return candidates.Select(c => c.Version).Aggregate((best, next) => MavenVersions.Compare(next, best) > 0 ? next : best);
    }

    private static List<string> LockFilesIn(string folder)
    {
        var files = new List<string>();
        foreach (var name in new[] { "gradle.lockfile", "buildscript-gradle.lockfile" })
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path))
            {
                files.Add(path);
            }
        }

        var older = Path.Combine(folder, "gradle", "dependency-locks");
        if (Directory.Exists(older))
        {
            files.AddRange(Directory.EnumerateFiles(older, "*.lockfile").Order(StringComparer.Ordinal).Take(200));
        }

        return files;
    }
}
