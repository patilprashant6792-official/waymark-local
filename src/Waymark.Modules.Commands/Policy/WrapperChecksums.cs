using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Waymark.Core.Text;
using Waymark.Modules.Commands.Recipes;

namespace Waymark.Modules.Commands.Policy;

/// <summary>
/// Says whether a project's wrapper jar is the one its build tool publishes. Gradle publishes the checksum of each version's wrapper jar on
/// services.gradle.org (<c>gradle-&lt;version&gt;-wrapper.jar.sha256</c>); the Maven wrapper is an artifact on Maven Central, which publishes a
/// <c>.sha1</c> beside each jar. An answer is fetched once over HTTPS with a five-second limit and kept in Waymark's data folder.
/// </summary>
public class WrapperChecksums : IDisposable
{
    public const string GradleBase = "https://services.gradle.org/distributions/";
    public const string MavenBase = "https://repo.maven.apache.org/maven2/org/apache/maven/wrapper/maven-wrapper/";
    private const string MissingMark = "missing";
    private static readonly TimeSpan FetchLimit = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly string _cacheFolder;
    private readonly ILogger _logger;

    public WrapperChecksums(CommandsOptions options, ILogger<WrapperChecksums> logger)
        : this(
            new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 3, AutomaticDecompression = DecompressionMethods.All },
            Path.Combine((options ?? throw new ArgumentNullException(nameof(options))).JavaDirectory, "wrapper-checksums"),
            logger)
    {
    }

    public WrapperChecksums(HttpMessageHandler handler, string cacheFolder, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheFolder);
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Waymark-wrapper-check");
        _cacheFolder = cacheFolder;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>True or false when it could decide; null when there is nothing to compare against (no version, no published checksum, offline).</summary>
    public virtual async Task<bool?> IsKnownAsync(WrapperInfo wrapper, string jarSha256, string jarSha1, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(wrapper);
        var (key, address, actual) = wrapper.Kind == WrapperInfo.GradleKind
            ? ($"gradle-{wrapper.Version}", wrapper.Version is { } g && IsSafe(g) ? new Uri($"{GradleBase}gradle-{g}-wrapper.jar.sha256") : null, jarSha256)
            : ($"maven-wrapper-{wrapper.WrapperVersion}", wrapper.WrapperVersion is { } m && IsSafe(m) ? new Uri($"{MavenBase}{m}/maven-wrapper-{m}.jar.sha1") : null, jarSha1);
        if (address is null || string.IsNullOrEmpty(actual))
        {
            return null;
        }

        var expected = await PublishedAsync(key, address, ct).ConfigureAwait(false);
        return expected is null ? null : string.Equals(expected, actual.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The SHA-256 and SHA-1 of a jar, as lower-case hex; null when it cannot be read.</summary>
    public static (string Sha256, string Sha1)? HashJar(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 20_000_000)
            {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            return (Convert.ToHexStringLower(SHA256.HashData(bytes)), Convert.ToHexStringLower(SHA1.HashData(bytes)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<string?> PublishedAsync(string key, Uri address, CancellationToken ct)
    {
        var cacheFile = Path.Combine(_cacheFolder, key + ".txt");
        try
        {
            if (File.Exists(cacheFile))
            {
                var cached = (await File.ReadAllTextAsync(cacheFile, ct).ConfigureAwait(false)).Trim();
                return cached == MissingMark ? null : cached;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "The wrapper checksum cache {File} could not be read", cacheFile);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(FetchLimit);
        string? value;
        try
        {
            using var response = await _http.GetAsync(address, limit.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                value = MissingMark;
            }
            else
            {
                response.EnsureSuccessStatusCode();
                var text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
                value = FirstHex(text);
                if (value is null)
                {
                    return null;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "The published wrapper checksum at {Address} could not be fetched", address);
            return null;
        }

        try
        {
            Directory.CreateDirectory(_cacheFolder);
            await File.WriteAllTextAsync(cacheFile, value, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "The wrapper checksum cache {File} could not be written", cacheFile);
        }

        return value == MissingMark ? null : value;
    }

    // A checksum file holds the hex digest, sometimes followed by a file name.
    private static string? FirstHex(string text)
    {
        var first = text.Trim().Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is { Length: 40 or 64 } && first.All(Uri.IsHexDigit) ? first.ToLowerInvariant() : null;
    }

    private static bool IsSafe(string version) => LocalRepositoryPomSource.IsSafeCoordinate(version) && version.Length <= 50;
}
