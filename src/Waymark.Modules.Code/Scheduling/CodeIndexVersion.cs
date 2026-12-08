namespace Waymark.Modules.Code.Scheduling;

/// <summary>
/// The version of what the indexers extract from a file. The code index skips a file whose size, time and content hash it already has, so a Waymark
/// upgrade that reads files differently (Unicode escapes, Latin-1 files, an unclosed JSP scriptlet) would otherwise keep the old entries of every
/// unchanged file (Java lab finding RN1). The stored hash therefore ends with this version: an entry of another version counts as not indexed and
/// is read once again, with no schema change. Raise <see cref="Current"/> whenever an extractor's output changes for the same file.
/// </summary>
internal static class CodeIndexVersion
{
    /// <summary>1 was every index before the tag existed (no suffix); 2 the Java lab fixes of December 2026; 3 JSP locals across scriptlet parts.</summary>
    public const int Current = 3;

    private const string Separator = "~x";

    private static readonly string Suffix = Separator + Current.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The hash to store for a file just read: its content hash plus the current version.</summary>
    public static string Tag(string contentHash)
    {
        ArgumentException.ThrowIfNullOrEmpty(contentHash);
        var raw = contentHash.Split(Separator)[0];
        return raw + Suffix;
    }

    /// <summary>True when a stored hash was written by this version.</summary>
    public static bool IsCurrent(string? storedHash) => storedHash is not null && storedHash.EndsWith(Suffix, StringComparison.Ordinal);

    /// <summary>
    /// The content hash to compare a file with, so an unchanged file of this version is not parsed again; null for a hash of another version, so
    /// the file is.
    /// </summary>
    public static string? Untag(string? storedHash) => IsCurrent(storedHash) ? storedHash![..^Suffix.Length] : null;
}
