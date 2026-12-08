using System.Globalization;
using Microsoft.Extensions.Configuration;
using Waymark.Core.Text;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>The repositories, the folders and the limits for reading a Maven artifact. Set under <c>Waymark:Maven:*</c>.</summary>
/// <param name="RepositoryUrls">The repositories tried in order, each an https base address; a 404 moves to the next. Default: Maven Central, then
/// Google Maven for Android and AndroidX artifacts, which are not on Central.</param>
/// <param name="SearchUrl">The Central search service (<c>solrsearch/select</c>).</param>
/// <param name="WorkDirectory">Where an artifact is unpacked while it is indexed; it is removed afterwards.</param>
/// <param name="PomCacheDirectory">POMs fetched for static resolution, in the repository layout; read by the pins too.</param>
/// <param name="MaxArchiveBytes">The largest jar that is downloaded or opened.</param>
/// <param name="MaxExtractedBytes">The most source text that is unpacked from one jar.</param>
/// <param name="MaxCompressionRatio">An entry that grows more than this from its compressed size is refused (a zip bomb).</param>
/// <param name="LocalRepository">The Maven local repository read before the network (default <c>~/.m2/repository</c>).</param>
/// <param name="UseLocalCaches">Read <c>~/.m2</c> and the Gradle cache before the network.</param>
public sealed record MavenOptions(
    IReadOnlyList<Uri> RepositoryUrls,
    Uri SearchUrl,
    string WorkDirectory,
    string PomCacheDirectory,
    int LookupTimeoutSeconds,
    int DownloadTimeoutSeconds,
    long MaxArchiveBytes,
    long MaxExtractedBytes,
    int MaxFiles,
    long MaxFileBytes,
    int MaxCompressionRatio,
    string LocalRepository,
    bool UseLocalCaches)
{
    public const string DefaultRepositoryUrl = "https://repo.maven.apache.org/maven2/";
    public const string GoogleRepositoryUrl = "https://dl.google.com/android/maven2/";
    public const string DefaultSearchUrl = "https://search.maven.org/solrsearch/select";

    private const string Prefix = "Waymark:Maven:";

    /// <summary>The Gradle module cache (<c>~/.gradle/caches/modules-2/files-2.1</c>), honouring GRADLE_USER_HOME.</summary>
    public string GradleCache { get; init; } = Path.Combine(
        Environment.GetEnvironmentVariable("GRADLE_USER_HOME") is { Length: > 0 } gradleHome
            ? gradleHome
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gradle"),
        "caches",
        "modules-2",
        "files-2.1");

    public static MavenOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var repositories = ReadText(configuration, "RepositoryUrls", DefaultRepositoryUrl + " " + GoogleRepositoryUrl)
            .Split((char[])[',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(url => RequireHttps(url.EndsWith('/') ? url : url + "/", "RepositoryUrls"))
            .ToList();
        if (repositories.Count == 0)
        {
            throw new InvalidOperationException($"{Prefix}RepositoryUrls must name at least one https repository.");
        }

        var work = RequireAbsolute(ReadText(configuration, "WorkDirectory", Path.Combine(Path.GetTempPath(), "Waymark", "maven-work")), "WorkDirectory");
        var poms = RequireAbsolute(ReadText(configuration, "PomCacheDirectory", MavenLocations.DefaultPomCache), "PomCacheDirectory");
        var local = RequireAbsolute(ReadText(configuration, "LocalRepository", MavenLocations.UserRepository), "LocalRepository");
        return new MavenOptions(
            repositories,
            RequireHttps(ReadText(configuration, "SearchUrl", DefaultSearchUrl), "SearchUrl"),
            work,
            poms,
            ReadInt(configuration, "LookupTimeoutSeconds", 30),
            ReadInt(configuration, "DownloadTimeoutSeconds", 180),
            ReadLong(configuration, "MaxArchiveBytes", 150_000_000),
            ReadLong(configuration, "MaxExtractedBytes", 300_000_000),
            ReadInt(configuration, "MaxFiles", 40_000),
            ReadLong(configuration, "MaxFileBytes", 2_000_000),
            ReadInt(configuration, "MaxCompressionRatio", 200),
            local,
            !string.Equals(configuration[Prefix + "UseLocalCaches"], "false", StringComparison.OrdinalIgnoreCase));
    }

    private static Uri RequireHttps(string text, string key) =>
        Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
            ? url
            : throw new InvalidOperationException($"{Prefix}{key} must hold absolute https URLs.");

    private static string RequireAbsolute(string path, string key) =>
        Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : throw new InvalidOperationException($"{Prefix}{key} must be an absolute path.");

    private static string ReadText(IConfiguration configuration, string key, string fallback)
    {
        var value = configuration[Prefix + key];
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    private static long ReadLong(IConfiguration configuration, string key, long fallback)
    {
        var name = Prefix + key;
        var value = configuration[name];
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1
            ? number
            : throw new InvalidOperationException($"{name} must be a positive whole number.");
    }

    private static int ReadInt(IConfiguration configuration, string key, int fallback)
    {
        var number = ReadLong(configuration, key, fallback);
        return number <= int.MaxValue ? (int)number : throw new InvalidOperationException($"{Prefix}{key} is too large.");
    }
}
