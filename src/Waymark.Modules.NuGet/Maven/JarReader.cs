using System.IO.Compression;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>What was unpacked from a sources jar.</summary>
/// <param name="Files">The .java files now under the target folder, relative to it, with '/' separators.</param>
/// <param name="HasKotlinOrScala">The jar also holds .kt or .scala sources, which are not read.</param>
/// <param name="HasModuleInfo">A <c>module-info.java</c> was found (its exports decide which packages are internal).</param>
internal sealed record JarContents(IReadOnlyList<string> Files, bool HasKotlinOrScala, bool HasModuleInfo);

/// <summary>One compiled class of a jar.</summary>
internal sealed record ClassEntry(string Name, byte[] Bytes);

/// <summary>
/// Reads jars without running anything. Every entry name is checked before a byte is written (no '..', no rooted path, no drive letter, no ':'), links
/// and folders are ignored, the number of entries, the total and single sizes and the compression ratio are limited, and a jar inside a jar is never
/// opened except the one named <c>classes.jar</c> of an Android archive.
/// </summary>
internal static class JarReader
{
    private const int CopyBufferBytes = 81_920;
    private const long MaxClassBytes = 5_000_000;
    private const string VersionedPrefix = "META-INF/versions/";

    public static JarContents ExtractSources(string jarPath, string targetFolder, MavenOptions options, CancellationToken ct) =>
        ExtractSources(jarPath, targetFolder, options, null, ct);

    /// <param name="include">Null for every .java entry; otherwise only entries (safe names, '/' separated) it accepts, such as the java.* modules of a JDK's src.zip.</param>
    public static JarContents ExtractSources(string jarPath, string targetFolder, MavenOptions options, Func<string, bool>? include, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        var root = Path.GetFullPath(targetFolder) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        var files = new List<string>();
        var otherLanguages = false;
        var moduleInfo = false;
        long total = 0;
        using var archive = ZipFile.OpenRead(jarPath);
        CheckEntryCount(archive, options);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = SafeName(entry.FullName);
            if (name is null || entry.Name.Length == 0 || name.StartsWith(VersionedPrefix, StringComparison.Ordinal) || (include is not null && !include(name)))
            {
                continue;
            }

            if (name.EndsWith(".kt", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".scala", StringComparison.OrdinalIgnoreCase))
            {
                otherLanguages = true;
                continue;
            }

            if (!name.EndsWith(".java", StringComparison.OrdinalIgnoreCase) || entry.Length > options.MaxFileBytes)
            {
                continue;
            }

            CheckRatio(entry, options);
            total += entry.Length;
            if (total > options.MaxExtractedBytes)
            {
                throw new InvalidDataException($"The sources of the jar are bigger than {options.MaxExtractedBytes / 1_000_000} MB (Waymark:Maven:MaxExtractedBytes).");
            }

            var destination = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (CopyLimited(entry, destination, options.MaxFileBytes))
            {
                files.Add(name);
                moduleInfo |= name.EndsWith("module-info.java", StringComparison.Ordinal);
            }
        }

        return new JarContents(files, otherLanguages, moduleInfo);
    }

    /// <summary>The <c>.class</c> entries outside <c>META-INF/versions/</c>, each read into memory with the size limits.</summary>
    public static IEnumerable<ClassEntry> ReadClasses(string jarPath, MavenOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var archive = ZipFile.OpenRead(jarPath);
        CheckEntryCount(archive, options);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = SafeName(entry.FullName);
            if (name is null || !name.EndsWith(".class", StringComparison.Ordinal) || name.StartsWith(VersionedPrefix, StringComparison.Ordinal) || entry.Length > MaxClassBytes)
            {
                continue;
            }

            CheckRatio(entry, options);
            total += entry.Length;
            if (total > options.MaxExtractedBytes)
            {
                throw new InvalidDataException($"The classes of the jar are bigger than {options.MaxExtractedBytes / 1_000_000} MB (Waymark:Maven:MaxExtractedBytes).");
            }

            var bytes = ReadLimited(entry, MaxClassBytes);
            if (bytes is not null)
            {
                yield return new ClassEntry(name, bytes);
            }
        }
    }

    /// <summary>Writes one named entry (the <c>classes.jar</c> of an <c>aar</c>) to the folder; null when the archive has none.</summary>
    public static string? ExtractInner(string archivePath, string entryName, string targetFolder, MavenOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (SafeName(entryName) is null)
        {
            throw new ArgumentException("The inner entry name is not safe.", nameof(entryName));
        }

        using var archive = ZipFile.OpenRead(archivePath);
        CheckEntryCount(archive, options);
        var entry = archive.Entries.FirstOrDefault(e => string.Equals(SafeName(e.FullName), entryName, StringComparison.Ordinal));
        if (entry is null)
        {
            return null;
        }

        if (entry.Length > options.MaxArchiveBytes)
        {
            throw new InvalidDataException($"'{entryName}' is bigger than the limit of {options.MaxArchiveBytes / 1_000_000} MB (Waymark:Maven:MaxArchiveBytes).");
        }

        CheckRatio(entry, options);
        Directory.CreateDirectory(targetFolder);
        var destination = Path.Combine(Path.GetFullPath(targetFolder), "inner-" + Guid.NewGuid().ToString("N") + ".jar");
        return CopyLimited(entry, destination, options.MaxArchiveBytes)
            ? destination
            : throw new InvalidDataException($"'{entryName}' is bigger than it said, so it was not used.");
    }

    /// <summary>The entry name with '/' separators, or null when it is not safe to write: '..', a rooted path, a drive letter or a ':'.</summary>
    internal static string? SafeName(string fullName)
    {
        if (string.IsNullOrEmpty(fullName) || fullName.Length > 1_000)
        {
            return null;
        }

        var name = fullName.Replace('\\', '/');
        if (name.StartsWith('/') || name.Contains(':', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        var parts = name.Split('/');
        return parts.Any(p => p is ".." or ".") ? null : name;
    }

    private static void CheckEntryCount(ZipArchive archive, MavenOptions options)
    {
        if (archive.Entries.Count > options.MaxFiles)
        {
            throw new InvalidDataException($"The jar holds more than {options.MaxFiles} entries (Waymark:Maven:MaxFiles).");
        }
    }

    private static void CheckRatio(ZipArchiveEntry entry, MavenOptions options)
    {
        if (entry.Length > 1_000_000 && entry.CompressedLength > 0 && entry.Length / entry.CompressedLength > options.MaxCompressionRatio)
        {
            throw new InvalidDataException($"'{entry.FullName}' grows more than {options.MaxCompressionRatio} times when unpacked, so the jar was not read (Waymark:Maven:MaxCompressionRatio).");
        }
    }

    private static bool CopyLimited(ZipArchiveEntry entry, string destination, long maxBytes)
    {
        using (var source = entry.Open())
        using (var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[CopyBufferBytes];
            long total = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    break;
                }

                target.Write(buffer, 0, read);
            }

            if (total <= maxBytes)
            {
                return true;
            }
        }

        File.Delete(destination);
        return false;
    }

    private static byte[]? ReadLimited(ZipArchiveEntry entry, long maxBytes)
    {
        using var source = entry.Open();
        using var memory = new MemoryStream();
        var buffer = new byte[CopyBufferBytes];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (memory.Length + read > maxBytes)
            {
                return null;
            }

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }
}
