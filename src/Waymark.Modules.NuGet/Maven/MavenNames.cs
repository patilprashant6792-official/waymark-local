using System.Text.RegularExpressions;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>Maven coordinates without a version: <c>org.springframework:spring-core</c>.</summary>
internal sealed record MavenCoordinates(string Group, string Artifact)
{
    public string Id => $"{Group}:{Artifact}";

    public override string ToString() => Id;
}

/// <summary>Allow-list checks for the values that become cache keys, repository paths and web addresses.</summary>
internal static partial class MavenNames
{
    private const int MaxPartChars = 200;

    /// <summary><c>group:artifact</c>: exactly one ':', each side letters, digits, '.', '_' and '-', letter case kept.</summary>
    /// <exception cref="ArgumentException">The text is not coordinates; the message says how to write them.</exception>
    public static MavenCoordinates RequireCoordinates(string? packageId, string parameter)
    {
        var trimmed = packageId?.Trim() ?? string.Empty;
        var parts = trimmed.Split(':');
        if (parts.Length != 2 || !IsPart(parts[0]) || !IsPart(parts[1]))
        {
            throw new ArgumentException(
                IsBareArtifact(trimmed)
                    ? $"'{trimmed}' is only an artifact id. A Maven package is named by group and artifact, such as 'org.springframework:spring-core'; pkg_search with ecosystem 'maven' finds the group."
                    : "A Maven package id is 'group:artifact' (for example 'com.fasterxml.jackson.core:jackson-databind'): letters, digits, '.', '_' and '-' on both sides of one ':'.",
                parameter);
        }

        return new MavenCoordinates(parts[0], parts[1]);
    }

    /// <summary>True when the text has no ':' but could be an artifact id on its own.</summary>
    public static bool IsBareArtifact(string? packageId)
    {
        var trimmed = packageId?.Trim();
        return !string.IsNullOrEmpty(trimmed) && !trimmed.Contains(':', StringComparison.Ordinal) && IsPart(trimmed);
    }

    /// <summary>An exact version, or null when empty. Ranges, LATEST, RELEASE, a '+' and white space are refused.</summary>
    public static string? RequireVersion(string? version)
    {
        var trimmed = version?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (trimmed is "LATEST" or "RELEASE" || !VersionPattern().IsMatch(trimmed))
        {
            throw new ArgumentException(
                $"'{trimmed}' is not an exact Maven version such as 6.1.8 or 2.17.1. Ranges, '+', LATEST and RELEASE are not looked up; leave 'version' out for the latest release.",
                nameof(version));
        }

        return trimmed;
    }

    /// <summary>The path of a file in a repository: <c>org/springframework/spring-core/6.1.8/spring-core-6.1.8.pom</c>.</summary>
    public static string RepositoryPath(MavenCoordinates coordinates, string version, string fileName)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        return $"{coordinates.Group.Replace('.', '/')}/{coordinates.Artifact}/{version}/{fileName}";
    }

    /// <summary>The path of an artifact's <c>maven-metadata.xml</c>.</summary>
    public static string MetadataPath(MavenCoordinates coordinates)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        return $"{coordinates.Group.Replace('.', '/')}/{coordinates.Artifact}/maven-metadata.xml";
    }

    /// <summary><c>spring-core-6.1.8-sources.jar</c>.</summary>
    public static string FileName(string artifact, string version, string? classifier, string extension) =>
        classifier is null ? $"{artifact}-{version}.{extension}" : $"{artifact}-{version}-{classifier}.{extension}";

    private static bool IsPart(string part) => part.Length is > 0 and <= MaxPartChars && PartPattern().IsMatch(part);

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PartPattern();

    // Starts with a letter or digit, no '..', no '+', no white space or brackets: never a range, never a path.
    [GeneratedRegex(@"^[0-9A-Za-z](?:[0-9A-Za-z_-]|\.(?!\.)){0,99}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VersionPattern();
}
