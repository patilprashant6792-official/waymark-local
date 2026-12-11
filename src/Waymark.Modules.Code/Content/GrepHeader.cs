using System.Globalization;

namespace Waymark.Modules.Code.Content;

/// <summary>
/// The head of a code_grep result: the query, the counts and only the notes that change how the result reads. What every search does the same
/// way (literal text, read from disk, the access policy) is in the tool description, so it is not repeated on each call. The bold
/// "Files with matches" and "Matching lines" labels stay, because the Console sums a call up from them.
/// </summary>
internal static class GrepHeader
{
    /// <param name="countOnly">True for a result that lists a count per file: the title says so and the page size is in files, not lines.</param>
    public static IEnumerable<string> Lines(TextSearchReport report, int page, int pages, int pageSize, ContentOptions options, bool countOnly = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(options);
        var totalLines = report.Matches.Sum(m => m.MatchingLines);
        var mode = (report.CaseSensitive, countOnly) switch
        {
            (true, true) => " (case-sensitive, counts per file)",
            (true, false) => " (case-sensitive)",
            (false, true) => " (counts per file)",
            _ => string.Empty,
        };
        yield return $"# Text search: \"{report.Query}\"{mode}";
        yield return string.Empty;

        var workspaces = report.Workspaces.Count > 1 ? $"**Workspaces searched:** {string.Join(", ", report.Workspaces)} | " : string.Empty;
        var unit = countOnly ? " files" : string.Empty;
        var paging = pages > 1 ? string.Create(CultureInfo.InvariantCulture, $" | **Page:** {page} of {pages} ({pageSize}{unit} per page)") : string.Empty;
        yield return string.Create(CultureInfo.InvariantCulture, $"{workspaces}**Files with matches:** {report.Matches.Count} | **Matching lines:** {totalLines}{paging}");

        foreach (var note in Notes(report, options))
        {
            yield return note;
        }
    }

    private static IEnumerable<string> Notes(TextSearchReport report, ContentOptions options)
    {
        // Vendored and minified files are left out by design on nearly every search; they are worth naming only when nothing was found.
        // Files too large, binary or unreadable may hold a match the result does not show, so they are always named.
        var coverage = report.Coverage;
        var left = new List<string>();
        AddIf(left, coverage.TooLarge, $"over {FormatSize(options.MaxFileBytes)}");
        if (report.Matches.Count == 0)
        {
            AddIf(left, coverage.VendoredOrMinified, "vendored or minified");
        }

        AddIf(left, coverage.Binary, "binary");
        AddIf(left, coverage.Unreadable, "unreadable");
        if (left.Count > 0)
        {
            yield return $"_Not read: {string.Join(", ", left)}._";
        }

        foreach (var name in report.UnreachableWorkspaces)
        {
            yield return $"_Workspace '{name}' folder was not found on disk and was not searched._";
        }

        foreach (var name in report.TruncatedWorkspaces)
        {
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"_Workspace '{name}' has more than {options.MaxFilesPerWorkspace} searchable files; only part of it was searched. Use pathGlob to target a folder._");
        }

        if (report.BudgetExceeded)
        {
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"_Stopped after {options.ScanBudgetSeconds} seconds; {report.UnscannedFiles} files were not read, so results are partial. Narrow with pathGlob or a single workspace._");
        }

        if (report.MatchLimitReached)
        {
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"_Stopped after {options.MaxMatchingFiles} files with matches; {report.UnscannedFiles} files were not read. Use a longer query or pathGlob._");
        }
    }

    private static void AddIf(List<string> target, int count, string reason)
    {
        if (count > 0)
        {
            target.Add(string.Create(CultureInfo.InvariantCulture, $"{count} {reason}"));
        }
    }

    private static string FormatSize(int bytes) =>
        bytes >= 1_048_576
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_048_576.0:0.##} MB")
            : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB");
}
