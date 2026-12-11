using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Security;
using Waymark.Modules.Code.Content;

namespace Waymark.Modules.Code.Tools;

[McpServerToolType]
public sealed class CodeGrepTools(ITextSearchService grep)
{
    [McpServerTool(Name = "code_grep", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Finds literal text in any readable file of a workspace: config keys, routes, log messages, SQL, JSON, YAML, Razor, scripts, Markdown and code. Unlike code_search it matches raw text, not symbol names.\n" +
        "USE: the text is not a type or member name, across many files. Not for names (→ code_search), a word in one known file (→ code_read with query, a shorter answer) or a whole file (→ code_read).\n" +
        "PARAMS: workspace: one name, or '*' to search every enabled workspace at once; query: one line of plain text, no regex; pathGlob: narrow to a folder or file type before paging through a broad match; " +
        "caseSensitive: true only when letter case tells matches apart; countOnly: true when the question is how many or which files (usages to count, the size of a rename), not what the lines say; page/pageSize: continue a long result.\n" +
        "BEHAVIOR: files are read from disk on every call, so results are never stale and line numbers are real (valid for code_read and file_edit_lines until the file changes). " +
        "Not searched: files the access policy blocks, vendored folders (wwwroot/lib, dist, vendor), *.min.* and minified files, binary files and files over about 1 MB. A search too broad to finish says its results are partial: narrow it.\n" +
        "RETURNS: matching lines grouped by file in path order, with line numbers and the match counts, a long line cut to a window around the match; with countOnly one 'path: N' line per file and the same totals, no line text; " +
        "the page count when there is more than one page; the files left out when they could hide a match; no match returns 'No matches.'.")]
    public Task<string> Grep(
        [Description("Workspace name as shown in Waymark, or '*' for ALL enabled workspaces")]
        string workspace,
        [Description("Literal text to find on one line (not a pattern, no line breaks)")]
        string query,
        [Description("Optional: limit to workspace-relative paths. '*' stays inside a folder, '**' crosses folders, '?' is one character. Without '/' it matches the file name in any folder: '*.json', 'src/Orders/**', '**/appsettings*.yml'")]
        string? pathGlob = null,
        [Description("Optional: case-sensitive match (default false)")]
        bool caseSensitive = false,
        [Description("Optional: matching lines per page, or files per page with countOnly (default 50, max 200). Use with 'page' to read further.")]
        int? pageSize = null,
        [Description("Optional: page number, 1-based (default 1).")]
        int? page = null,
        [Description("Optional: true returns only the number of matching lines per file (default false)")]
        bool countOnly = false,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => grep.GrepAsync(workspace, query, caseSensitive, pathGlob, pageSize, page, countOnly, cancellationToken));

    private static async Task<string> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileAccessDeniedException or ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            throw new McpException(Waymark.Core.Calls.CallFacts.NoteRefusal(ex));
        }
    }
}
