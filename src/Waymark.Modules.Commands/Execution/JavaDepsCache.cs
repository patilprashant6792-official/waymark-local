using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Waymark.Core.Platform;
using Waymark.Core.Text;

namespace Waymark.Modules.Commands.Execution;

/// <summary>
/// Keeps the versions an approved <c>java_deps</c> run resolved, one JSON file per build root, with a hash of every build file under that root. The
/// pins use them while no build file changed since; any change (a POM, a Gradle script, the catalog, the wrapper) makes them stale and unused.
/// </summary>
public sealed partial class JavaDepsCache : IJavaDepsCache
{
    private const int MaxEntries = 20_000;
    private const int MaxWalkedFiles = 20_000;
    private const int MaxOutputChars = 8_000_000;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", ".gradle", ".idea", "node_modules", ".mvn-cache" };

    private readonly string _folder;
    private readonly ILogger<JavaDepsCache> _logger;
    private readonly ConcurrentDictionary<string, Entry> _memory = new(PathComparisons.Comparer);

    public JavaDepsCache(CommandsOptions options, ILogger<JavaDepsCache> logger)
        : this(Path.Combine((options ?? throw new ArgumentNullException(nameof(options))).JavaDirectory, "deps"), logger)
    {
    }

    public JavaDepsCache(string folder, ILogger<JavaDepsCache> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = folder;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public IReadOnlyDictionary<string, string>? TryGet(string buildRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(buildRoot);
        var root = Path.GetFullPath(buildRoot);
        var entry = _memory.TryGetValue(root, out var known) ? known : Load(root);
        if (entry is null)
        {
            return null;
        }

        _memory[root] = entry;
        return string.Equals(entry.Hash, HashBuildFiles(root), StringComparison.Ordinal) ? entry.Versions : null;
    }

    /// <summary>Keeps the versions a successful run printed; a failed run or an empty tree keeps nothing. Never throws for a bad cache folder.</summary>
    public async Task StoreAsync(string buildRoot, string tool, int exitCode, string output, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(buildRoot);
        if (exitCode != 0 || string.IsNullOrEmpty(output))
        {
            return;
        }

        var text = output.Length > MaxOutputChars ? output[..MaxOutputChars] : output;
        var versions = tool == JavaBuildFiles.Gradle ? ParseGradleTree(text) : ParseMavenTree(text);
        if (versions.Count == 0)
        {
            return;
        }

        var root = Path.GetFullPath(buildRoot);
        var entry = new Entry(root, HashBuildFiles(root), DateTimeOffset.UtcNow, versions);
        _memory[root] = entry;
        try
        {
            Directory.CreateDirectory(_folder);
            await File.WriteAllTextAsync(FileOf(root), JsonSerializer.Serialize(entry, Json), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The resolved Java versions of {Root} could not be kept", root);
        }
    }

    /// <summary><c>group:artifact:type[:classifier]:version:scope</c> lines of <c>mvn dependency:tree</c>.</summary>
    public static IReadOnlyDictionary<string, string> ParseMavenTree(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var match = SafeMatch(MavenLineRegex(), line);
            if (match is { Success: true } && versions.Count < MaxEntries)
            {
                versions.TryAdd($"{match.Groups["g"].Value}:{match.Groups["a"].Value}", match.Groups["v"].Value);
            }
        }

        return versions;
    }

    /// <summary>
    /// <c>group:artifact:version</c> lines of <c>gradle dependencies</c>; the right side of <c>-&gt;</c> is the version used. Constraints <c>(c)</c> and
    /// configurations that are not resolved <c>(n)</c> are not dependencies; a repeated subtree <c>(*)</c> is.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseGradleTree(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var match = SafeMatch(GradleLineRegex(), line.TrimEnd('\r'));
            if (match is not { Success: true } || match.Groups["mark"].Value is "c" or "n" || versions.Count >= MaxEntries)
            {
                continue;
            }

            var version = match.Groups["r"].Success ? match.Groups["r"].Value : match.Groups["v"].Value;
            if (version.Length > 0)
            {
                versions.TryAdd($"{match.Groups["g"].Value}:{match.Groups["a"].Value}", version);
            }
        }

        return versions;
    }

    /// <summary>A hash of the path and content of every Java build file under the root, output folders and tool caches left out.</summary>
    public static string HashBuildFiles(string root)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = new List<string>();
        Walk(root, root, files);
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file).Replace('\\', '/') + "\n"));
            try
            {
                hash.AppendData(File.ReadAllBytes(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                hash.AppendData("unreadable"u8);
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void Walk(string root, string folder, List<string> files)
    {
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(folder).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var hasPom = File.Exists(Path.Combine(folder, "pom.xml"));
        var hasGradle = File.Exists(Path.Combine(folder, "build.gradle")) || File.Exists(Path.Combine(folder, "build.gradle.kts"));
        foreach (var entry in entries)
        {
            if (files.Count >= MaxWalkedFiles)
            {
                return;
            }

            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                var isOutput = (hasPom && name == "target") || (hasGradle && name == "build");
                if (!SkippedFolders.Contains(name) && !isOutput && (File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0)
                {
                    Walk(root, entry, files);
                }
            }
            else if (JavaBuildFiles.IsBuildFile(Path.GetRelativePath(root, entry)))
            {
                files.Add(entry);
            }
        }
    }

    private Entry? Load(string root)
    {
        var path = FileOf(root);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(path), Json);
            return entry is not null && PathComparisons.Comparer.Equals(entry.Root, root) ? entry : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogDebug(ex, "The kept Java versions at {File} could not be read", path);
            return null;
        }
    }

    private string FileOf(string root) =>
        Path.Combine(_folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root))) + ".json");

    private static Match? SafeMatch(Regex regex, string line)
    {
        try
        {
            return line.Length > 1000 ? null : regex.Match(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    public sealed record Entry(string Root, string Hash, DateTimeOffset CreatedUtc, IReadOnlyDictionary<string, string> Versions);

    [GeneratedRegex(@"(?:^|[\s|+\\-])(?<g>[A-Za-z0-9_.\-]+):(?<a>[A-Za-z0-9_.\-]+):(?<t>[A-Za-z0-9_.\-]+)(?::(?<c>[A-Za-z0-9_.\-]+))?:(?<v>[A-Za-z0-9_.+\-]+):(?<s>compile|runtime|test|provided|system|import)\b", RegexOptions.None, 100)]
    private static partial Regex MavenLineRegex();

    [GeneratedRegex(@"^[\s|+\\`-]*(?<g>[A-Za-z0-9_.\-]+):(?<a>[A-Za-z0-9_.\-]+)(?::(?<v>[A-Za-z0-9_.+\-]+))?(?:\s*->\s*(?<r>[A-Za-z0-9_.+\-]+))?(?:\s*\((?<mark>\*|c|n)\))?\s*$", RegexOptions.None, 100)]
    private static partial Regex GradleLineRegex();
}
