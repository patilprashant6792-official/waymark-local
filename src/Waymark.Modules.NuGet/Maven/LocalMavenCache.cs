using System.Security.Cryptography;
using Waymark.Core.Text;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>
/// Finds an artifact's file in the caches already on this computer, so nothing is downloaded twice: the Maven local repository (<c>~/.m2/repository</c>),
/// accepted when its <c>.sha1</c> sidecar matches, and the Gradle module cache, whose folder name is the file's SHA-1. A file with no sidecar is
/// returned as not verified. A <c>-SNAPSHOT</c> version is only ever looked up here.
/// </summary>
internal sealed class LocalMavenCache(MavenOptions options)
{
    private const long MaxHashedBytes = 500_000_000;

    /// <param name="verified">True when a checksum on disk matched; false for an ~/.m2 file with no sidecar.</param>
    public string? Find(MavenCoordinates coordinates, string version, string fileName, out bool verified)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        verified = false;
        if (!options.UseLocalCaches || !LocalRepositoryPomSource.IsSafeCoordinate(version) || !LocalRepositoryPomSource.IsSafeCoordinate(fileName))
        {
            return null;
        }

        var m2 = Path.Combine(options.LocalRepository, Path.Combine(coordinates.Group.Split('.')), coordinates.Artifact, version, fileName);
        if (File.Exists(m2))
        {
            var sidecar = m2 + ".sha1";
            if (!File.Exists(sidecar))
            {
                return m2;
            }

            var expected = FirstToken(ReadSmall(sidecar));
            if (expected is not null && string.Equals(expected, Sha1(m2), StringComparison.OrdinalIgnoreCase))
            {
                verified = true;
                return m2;
            }
        }

        var gradle = Path.Combine(options.GradleCache, coordinates.Group, coordinates.Artifact, version);
        try
        {
            if (Directory.Exists(gradle))
            {
                foreach (var folder in Directory.EnumerateDirectories(gradle).Take(50))
                {
                    var candidate = Path.Combine(folder, fileName);
                    if (File.Exists(candidate) && string.Equals(Path.GetFileName(folder), Sha1(candidate)?.TrimStart('0'), StringComparison.OrdinalIgnoreCase))
                    {
                        verified = true;
                        return candidate;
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

    internal static string? Sha1(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxHashedBytes)
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA1.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadSmall(string path)
    {
        try
        {
            return new FileInfo(path).Length > 4_096 ? null : File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FirstToken(string? text) =>
        text?.Trim().Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
}
