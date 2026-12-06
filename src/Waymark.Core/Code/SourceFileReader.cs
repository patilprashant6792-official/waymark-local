using System.Security.Cryptography;

namespace Waymark.Core.Code;

/// <summary>What <see cref="SourceFileReader"/> read: either an outcome that ends the work early, or the bytes with their hash.</summary>
/// <param name="Early">TooLarge or Unchanged when nothing more is to be done; null when <paramref name="Content"/> is set.</param>
public sealed record SourceFileRead(SyntaxIndexOutcome? Early, byte[] Content, string Hash, DateTimeOffset ModifiedUtc)
{
    public static SourceFileRead Stop(SyntaxIndexOutcome outcome, DateTimeOffset modifiedUtc) => new(outcome, [], string.Empty, modifiedUtc);
}

/// <summary>
/// The first steps every indexer takes: read the file without blocking editors that keep it open, refuse it when it is too large, and skip it when its
/// hash is the one already indexed. The hash is SHA-256 of the bytes, lower-case hex, the same hash the readers compute.
/// </summary>
public static class SourceFileReader
{
    /// <exception cref="IOException">The file cannot be read (missing, locked exclusively, removed while reading).</exception>
    public static async Task<SourceFileRead> ReadAsync(string absolutePath, long maxBytes, string? knownHash, DateTimeOffset? modifiedUtc, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        var modified = modifiedUtc ?? new DateTimeOffset(File.GetLastWriteTimeUtc(absolutePath), TimeSpan.Zero);
        byte[] content;
        await using (var stream = new FileStream(
            absolutePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (stream.Length > maxBytes)
            {
                return SourceFileRead.Stop(SyntaxIndexOutcome.TooLarge, modified);
            }

            content = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(content, ct).ConfigureAwait(false);
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        return string.Equals(hash, knownHash, StringComparison.OrdinalIgnoreCase)
            ? SourceFileRead.Stop(SyntaxIndexOutcome.Unchanged, modified)
            : new SourceFileRead(null, content, hash, modified);
    }
}
