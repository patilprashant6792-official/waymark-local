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
        "PARAMS: narrow, then page: pathGlob cuts the files scanned (and the time), while page only walks a result already found. " +
        "countOnly changes the unit of pageSize from lines to files and drops the line text: size a change with it, then ask for lines only in the files you will open. " +
        "workspace '*' searches every enabled workspace in name order and prefixes each path with its workspace. Matching ignores letter case unless caseSensitive is true.\n" +
        "BEHAVIOR: read-only. Files are read from disk on every call, in path order, so results are never stale, pages stay stable between calls, and line numbers are valid for code_read and file_edit_lines until the file changes. " +
        "Not searched: files the access policy blocks, vendored folders (wwwroot/lib, dist, vendor), minified, binary and files over 1 MB. " +
        "By default a search stops after 20 seconds, at 1,000 matching files or past 50,000 files in a workspace, then says its results are partial and how many files went unread: narrow with pathGlob or one workspace rather than paging.\n" +
        "RETURNS: matching lines grouped by file with line numbers, at most 20 per file plus a count of the rest, a long line cut to a window around the match; with countOnly one 'path: N' line per file; " +
        "then the page count and the next page to ask for, the files left out when they could hide a match, or 'No matches.'.")]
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
