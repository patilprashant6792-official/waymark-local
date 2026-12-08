using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Waymark.Core.Text;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>A file fetched from a repository and checked against the strongest checksum the repository publishes beside it.</summary>
/// <param name="VerifiedBy"><c>sha512</c>, <c>sha256</c>, <c>sha1</c>, or <c>none</c> when the repository publishes no checksum.</param>
internal sealed record MavenDownload(string Path, long Bytes, string VerifiedBy, Uri Source);

/// <summary>
/// Reads Maven repositories over HTTPS: an artifact's versions, its POM or Gradle module text, and its jars. Repositories are tried in order and a 404
/// moves to the next. Redirects are not followed (a repository that redirects elsewhere is not trusted with the file), every address must be https on a
/// configured host, every file is checked against its published checksum, and a timeout or a 5xx answer is retried twice.
/// </summary>
internal sealed class MavenRepositoryClient : IDisposable
{
    private const int CopyBufferBytes = 81_920;
    private const long MaxMetadataBytes = 4_000_000;
    private const int MaxRetries = 2;

    private static readonly (string Name, HashAlgorithmName Algorithm)[] Sidecars =
    [
        ("sha512", HashAlgorithmName.SHA512), ("sha256", HashAlgorithmName.SHA256), ("sha1", HashAlgorithmName.SHA1),
    ];

    private readonly MavenOptions _options;
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly TimeSpan _retryDelay;

    public MavenRepositoryClient(MavenOptions options, ILogger<MavenRepositoryClient> logger)
        : this(
            options,
            new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All },
            logger,
            TimeSpan.FromMilliseconds(500))
    {
    }

    internal MavenRepositoryClient(MavenOptions options, HttpMessageHandler handler, ILogger logger, TimeSpan retryDelay)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _retryDelay = retryDelay;
        _http = new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler))) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Waymark-package-lookup");
    }

    /// <summary>The versions <c>maven-metadata.xml</c> lists, from the first repository that has it; null when none has.</summary>
    public async Task<IReadOnlyList<string>?> GetVersionsAsync(MavenCoordinates coordinates, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        foreach (var repository in _options.RepositoryUrls)
        {
            var address = new Uri(repository, MavenNames.MetadataPath(coordinates));
            var bytes = await TryGetBytesAsync(address, MaxMetadataBytes, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                continue;
            }

            return ParseVersions(bytes);
        }

        return null;
    }

    /// <summary>A POM or <c>.module</c> file as text, checksum verified; null when no repository has it.</summary>
    /// <exception cref="InvalidDataException">The file does not match its checksum, or is bigger than <paramref name="maxBytes"/>.</exception>
    public async Task<string?> GetTextAsync(MavenCoordinates coordinates, string version, string fileName, long maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        foreach (var repository in _options.RepositoryUrls)
        {
            var address = new Uri(repository, MavenNames.RepositoryPath(coordinates, version, fileName));
            var bytes = await TryGetBytesAsync(address, maxBytes, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                continue;
            }

            await VerifyAsync(address, Hashes(bytes), ct).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes);
        }

        return null;
    }

    /// <summary>Downloads a jar to <paramref name="destination"/>, limited in size and checked; null when no repository has it.</summary>
    /// <exception cref="InvalidDataException">The file is too big or does not match its checksum; nothing is left at the destination.</exception>
    public async Task<MavenDownload?> DownloadAsync(MavenCoordinates coordinates, string version, string fileName, string destination, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        foreach (var repository in _options.RepositoryUrls)
        {
            var address = new Uri(repository, MavenNames.RepositoryPath(coordinates, version, fileName));
            EnsureTrusted(address);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(_options.DownloadTimeoutSeconds));
            using var response = await SendAsync(HttpMethod.Get, address, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsMissing(response))
            {
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > _options.MaxArchiveBytes)
            {
                throw new InvalidDataException(TooBig(fileName));
            }

            Dictionary<string, string> hashes;
            long total = 0;
            try
            {
                using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
                await using (var source = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false))
                await using (var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferBytes, useAsync: true))
                {
                    var buffer = new byte[CopyBufferBytes];
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(), limit.Token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > _options.MaxArchiveBytes)
                        {
                            throw new InvalidDataException(TooBig(fileName));
                        }

                        sha1.AppendData(buffer, 0, read);
                        sha256.AppendData(buffer, 0, read);
                        sha512.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), limit.Token).ConfigureAwait(false);
                    }
                }

                hashes = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sha1"] = Convert.ToHexStringLower(sha1.GetHashAndReset()),
                    ["sha256"] = Convert.ToHexStringLower(sha256.GetHashAndReset()),
                    ["sha512"] = Convert.ToHexStringLower(sha512.GetHashAndReset()),
                };
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                TryDelete(destination);
                throw new TimeoutException($"Timeout while downloading '{fileName}'.");
            }
            catch
            {
                TryDelete(destination);
                throw;
            }

            try
            {
                var verifiedBy = await VerifyAsync(address, hashes, ct).ConfigureAwait(false);
                _logger.LogDebug("Downloaded {File} ({Bytes} bytes), checked with {Checksum}", fileName, total, verifiedBy);
                return new MavenDownload(destination, total, verifiedBy, address);
            }
            catch
            {
                TryDelete(destination);
                throw;
            }
        }

        return null;
    }

    /// <summary>Whether any repository has the file (a HEAD request).</summary>
    public async Task<bool> ExistsAsync(MavenCoordinates coordinates, string version, string fileName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        foreach (var repository in _options.RepositoryUrls)
        {
            var address = new Uri(repository, MavenNames.RepositoryPath(coordinates, version, fileName));
            using var response = await SendAsync(HttpMethod.Head, address, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }
        }

        return false;
    }

    public void Dispose() => _http.Dispose();

    /// <summary>An address must be https and on the host of a configured repository.</summary>
    /// <exception cref="InvalidDataException">It is not.</exception>
    internal void EnsureTrusted(Uri address)
    {
        var trusted = address.Scheme == Uri.UriSchemeHttps
            && _options.RepositoryUrls.Any(r => string.Equals(r.Host, address.Host, StringComparison.OrdinalIgnoreCase) && r.Port == address.Port);
        if (!trusted)
        {
            throw new InvalidDataException($"'{address.GetLeftPart(UriPartial.Authority)}' is not a repository Waymark downloads from.");
        }
    }

    internal static IReadOnlyList<string> ParseVersions(byte[] metadata)
    {
        try
        {
            using var stream = new MemoryStream(metadata);
            using var reader = XmlReader.Create(stream, MavenPom.SafeSettings(MaxMetadataBytes));
            var document = XDocument.Load(reader);
            return document.Descendants().Where(e => e.Name.LocalName == "version" && e.Parent?.Name.LocalName == "versions")
                .Select(e => e.Value.Trim())
                .Where(v => v.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"The repository's maven-metadata.xml could not be read: {ex.Message}", ex);
        }
    }

    private async Task<byte[]?> TryGetBytesAsync(Uri address, long maxBytes, CancellationToken ct)
    {
        EnsureTrusted(address);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(_options.LookupTimeoutSeconds));
        using var response = await SendAsync(HttpMethod.Get, address, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (IsMissing(response))
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using var memory = new MemoryStream();
            var buffer = new byte[CopyBufferBytes];
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(), limit.Token).ConfigureAwait(false)) > 0)
            {
                if (memory.Length + read > maxBytes)
                {
                    throw new InvalidDataException($"'{address.AbsolutePath}' is bigger than {maxBytes / 1_000_000.0:0.#} MB, so it was not read.");
                }

                memory.Write(buffer, 0, read);
            }

            return memory.ToArray();
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timeout while reading '{address.AbsolutePath}'.");
        }
    }

    /// <summary>Compares the file with the strongest checksum published beside it; returns which one, or <c>none</c>.</summary>
    private async Task<string> VerifyAsync(Uri address, IReadOnlyDictionary<string, string> actual, CancellationToken ct)
    {
        foreach (var (name, _) in Sidecars)
        {
            var sidecar = new Uri(address + "." + name);
            var bytes = await TryGetBytesAsync(sidecar, 4_096, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                continue;
            }

            var expected = FirstHexToken(Encoding.ASCII.GetString(bytes));
            if (expected is null)
            {
                continue;
            }

            return string.Equals(expected, actual[name], StringComparison.OrdinalIgnoreCase)
                ? name
                : throw new InvalidDataException($"'{Path.GetFileName(address.AbsolutePath)}' does not match the {name} its repository publishes, so it was not used.");
        }

        _logger.LogInformation("The repository publishes no checksum for {Address}", address);
        return "none";
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri address, HttpCompletionOption completion, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(_options.LookupTimeoutSeconds));
            try
            {
                using var request = new HttpRequestMessage(method, address);
                var response = await _http.SendAsync(request, completion, limit.Token).ConfigureAwait(false);
                if ((int)response.StatusCode >= 500 && attempt < MaxRetries)
                {
                    response.Dispose();
                    await Task.Delay(_retryDelay * (attempt + 1), ct).ConfigureAwait(false);
                    continue;
                }

                return response;
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                if (attempt >= MaxRetries)
                {
                    throw new TimeoutException($"Timeout while reading '{address.GetLeftPart(UriPartial.Path)}'.");
                }

                await Task.Delay(_retryDelay * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
    }

    // A 404 or a redirect (not followed) means this repository does not serve the file.
    private bool IsMissing(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return true;
        }

        if ((int)response.StatusCode is >= 300 and < 400)
        {
            _logger.LogInformation("A repository redirected {Address}; redirects are not followed", response.RequestMessage?.RequestUri);
            return true;
        }

        return false;
    }

    private static Dictionary<string, string> Hashes(byte[] bytes) => new(StringComparer.Ordinal)
    {
        ["sha1"] = Convert.ToHexStringLower(SHA1.HashData(bytes)),
        ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)),
        ["sha512"] = Convert.ToHexStringLower(SHA512.HashData(bytes)),
    };

    private static string? FirstHexToken(string text)
    {
        var first = text.Trim().Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is { Length: 40 or 64 or 128 } && first.All(Uri.IsHexDigit) ? first : null;
    }

    private string TooBig(string fileName) =>
        $"'{fileName}' is bigger than the limit of {_options.MaxArchiveBytes / 1_000_000} MB (Waymark:Maven:MaxArchiveBytes).";

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next clean-up of the work folder.
        }
    }
}
