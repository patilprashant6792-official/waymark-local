using System.Globalization;
using Waymark.Core.Text;
using Waymark.Core.Tools;
using Waymark.Modules.NuGet.Maven;

namespace Waymark.Modules.NuGet.Indexing;

/// <summary>
/// The answer of the pkg_* tools for a POM-packaged Maven artifact (a BOM or a parent): what it manages, filtered by the query, with versions resolved
/// through its parents and imported BOMs. It is a normal result, not an error: a BOM's API is the list of versions it manages.
/// </summary>
internal static class MavenPomMarkdown
{
    /// <summary>Lines shown at least, so a BOM's list is useful even when the caller's limit is small.</summary>
    internal const int MinEntries = 50;

    /// <summary>Lines shown at most.</summary>
    internal const int MaxEntries = 200;

    private const int MaxQueryWords = 8;
    private const int MaxMissingShown = 10;

    public static string Render(MavenPomPackageException pom, string? query, int limit, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(pom);
        var words = Words(query);
        var wordsText = string.Join(' ', words);
        var matching = pom.Managed.Where(entry => Matches(entry, words)).ToList();
        var shown = matching.Take(Math.Clamp(limit, MinEntries, MaxEntries)).ToList();

        var output = new OutputBudget(maxChars);
        var filter = words.Count == 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $", {matching.Count} match '{wordsText}'");
        output.TryAppendLine(string.Create(CultureInfo.InvariantCulture,
            $"# {pom.ArtifactId} {pom.ArtifactVersion} (maven) - a POM (BOM or parent): manages {pom.Managed.Count} artifact(s){filter}"));
        if (pom.Parent is not null)
        {
            output.TryAppendLine("Parent: " + pom.Parent);
        }

        output.TryAppendLine();
        if (pom.Managed.Count == 0)
        {
            output.TryAppendLine(pom.Parent is null
                ? "It manages no artifacts and has no parent, so there is nothing to look up here."
                : "It manages no artifacts itself. " + ParentHint(pom.Parent));
            AppendMissing(output, pom);
            return output.Build();
        }

        if (shown.Count == 0)
        {
            output.TryAppendLine(string.Create(CultureInfo.InvariantCulture,
                $"None of the {pom.Managed.Count} managed artifacts matches '{wordsText}'. Try another word of the group or artifact, or leave query out for the whole list."));
            AppendMissing(output, pom);
            return output.Build();
        }

        foreach (var entry in shown)
        {
            output.TryAppendLine(Line(entry));
        }

        output.TryAppendLine();
        if (matching.Count > shown.Count)
        {
            output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"Showing {shown.Count} of {matching.Count}; narrow with query (a word of the group or artifact)."));
        }

        AppendMissing(output, pom);
        output.TryAppendLine("This POM has no API of its own. Declare one of these artifacts (leave the version out when this POM is your parent or an imported BOM), then call pkg_find with that group:artifact and ecosystem maven for its classes.");
        return output.Build();
    }

    internal static IReadOnlyList<string> Words(string? query) =>
        (query ?? string.Empty)
            .Split((char[])[' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Take(MaxQueryWords)
            .ToList();

    /// <summary>Every word appears in <c>group:artifact</c>, any letter case.</summary>
    internal static bool Matches(ResolvedDependency entry, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (words.Count == 0)
        {
            return true;
        }

        var id = $"{entry.GroupId}:{entry.ArtifactId}".ToLowerInvariant();
        return words.All(word => id.Contains(word, StringComparison.Ordinal));
    }

    private static string Line(ResolvedDependency entry)
    {
        var id = $"{entry.GroupId}:{entry.ArtifactId}";
        return entry.Version is null
            ? $"- `{id}` version unresolved ({entry.Detail ?? "not set"})"
            : $"- `{id}` **{entry.Version}**";
    }

    private static void AppendMissing(OutputBudget output, MavenPomPackageException pom)
    {
        if (pom.MissingPoms.Count > 0)
        {
            output.TryAppendLine("Not read (versions they manage are missing or unresolved): "
                + string.Join(", ", pom.MissingPoms.Take(MaxMissingShown))
                + (pom.MissingPoms.Count > MaxMissingShown ? " ..." : string.Empty));
        }
    }

    /// <summary>The call that looks up the parent: pkg_find takes the coordinates and the version as separate parameters.</summary>
    internal static string ParentHint(string parent)
    {
        var parts = parent.Split(':');
        return parts.Length == 3
            ? $"Look up its parent instead: pkg_find with packageId {parts[0]}:{parts[1]}, version {parts[2]} and ecosystem maven."
            : $"Look up its parent {parent} instead.";
    }
}
