using Waymark.Core.Text;

namespace Waymark.Modules.Commands.Recipes;

/// <summary>
/// The Java versions a Maven or Gradle version can run on, from the tools' compatibility pages (Gradle: "Compatibility Matrix", column "Support for
/// running Gradle", read for Gradle 9.9.3 in December 2026; Maven: the release notes of 3.9 and 4.0). A version newer than the newest row has no known
/// maximum, so a newer JDK is never refused on guesswork; Gradle itself says so when it cannot run on it.
/// </summary>
public static class JavaToolRequirements
{
    // (from version, minimum Java, maximum Java or null). The first row whose version is not newer than the tool's applies.
    // Gradle 9 needs Java 17 to run; Java 25 runs Gradle from 9.1.0, Java 26 from 9.4.0, Java 27 from 9.8.0.
    private static readonly (Version From, int Minimum, int? Maximum)[] Gradle =
    [
        (new Version(9, 8), 17, null),
        (new Version(9, 4), 17, 26),
        (new Version(9, 1), 17, 25),
        (new Version(9, 0), 17, 24),
        (new Version(8, 14), 8, 24),
        (new Version(8, 10), 8, 23),
        (new Version(8, 8), 8, 22),
        (new Version(8, 5), 8, 21),
        (new Version(8, 3), 8, 20),
        (new Version(7, 6), 8, 19),
        (new Version(7, 5), 8, 18),
        (new Version(7, 3), 8, 17),
        (new Version(7, 0), 8, 16),
        (new Version(6, 7), 8, 15),
        (new Version(0, 0), 8, 14),
    ];

    private static readonly (Version From, int Minimum, int? Maximum)[] Maven =
    [
        (new Version(4, 0), 17, null),
        (new Version(3, 9), 8, null),
        (new Version(0, 0), 7, null),
    ];

    /// <summary>The range for <paramref name="tool"/> at <paramref name="toolVersion"/>; an unknown version gets the newest row's minimum and no maximum.</summary>
    public static (int Minimum, int? Maximum) For(string tool, string? toolVersion)
    {
        var table = tool == JavaBuildFiles.Gradle ? Gradle : Maven;
        var version = Parse(toolVersion);
        if (version is null)
        {
            // The installed tool, version unknown from files: no bound beyond Java 8; the tool itself says so if the JDK is too old for it.
            return (8, null);
        }

        foreach (var (from, minimum, maximum) in table)
        {
            if (version >= from)
            {
                return (minimum, maximum);
            }
        }

        return (table[^1].Minimum, table[^1].Maximum);
    }

    /// <summary>
    /// The lowest JDK a framework named by the build supports ("Spring Boot 4.2.0" → 17), or null for a framework or major version not listed. Used
    /// when the project sets no release of its own, so the lowest installed JDK is never chosen for a build that cannot compile on it.
    /// </summary>
    public static int? FrameworkMinimum(string? framework)
    {
        if (string.IsNullOrWhiteSpace(framework))
        {
            return null;
        }

        foreach (var (name, fromMajor, minimum) in FrameworkRows)
        {
            if (framework.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase) && Parse(framework[(name.Length + 1)..]) is { } version && version.Major >= fromMajor)
            {
                return minimum;
            }
        }

        return null;
    }

    // (framework name, from this major version, lowest JDK), newest first per framework.
    private static readonly (string Name, int FromMajor, int Minimum)[] FrameworkRows =
    [
        ("Spring Boot", 3, 17),
        ("Spring Boot", 2, 8),
        ("Quarkus", 3, 17),
        ("Micronaut", 4, 17),
    ];

    private static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var digits = new string(text.TakeWhile(c => char.IsAsciiDigit(c) || c == '.').ToArray()).Trim('.');
        var parts = digits.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !int.TryParse(parts[0], out var major))
        {
            return null;
        }

        var minor = parts.Length > 1 && int.TryParse(parts[1], out var m) ? m : 0;
        return new Version(major, minor);
    }
}
