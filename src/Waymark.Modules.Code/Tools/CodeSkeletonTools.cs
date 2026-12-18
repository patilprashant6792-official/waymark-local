using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Security;
using Waymark.Modules.Code.Skeleton;

namespace Waymark.Modules.Code.Tools;

[McpServerToolType]
public sealed class CodeSkeletonTools(ISkeletonService skeleton, ILogger<CodeSkeletonTools> logger)
{
    [McpServerTool(Name = "code_skeleton", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Shows the folder tree of a workspace, or of one folder in it, with file sizes and line counts, solution files and, per project, its pinned packages, SDK and target framework; for a Maven or Gradle project also its modules, Java release, build tool and each dependency's version tagged with where it came from. Unlike code_folder_files it covers many levels in one answer.\n" +
        "USE: first, before any change, to learn the layout. Not for every file of one crowded folder (→ code_folder_files) or what changed lately (→ code_changes_since).\n" +
        "PARAMS: workspace: '*' lists every registered workspace instead of a tree; path: a folder to open, such as one marked ▸ in an earlier answer; " +
        "depth: leave it out for the overview, or set an exact number of levels (a large depth shows the whole tree); page: the next entries of a folder too wide for one answer.\n" +
        "BEHAVIOR: the overview opens folders level by level until a size budget is used and closes the rest as ▸ with a one-line summary (folders, files, size, large files, main extensions, project file), so even a very large workspace fits. " +
        "Folders with many files are collapsed. Files the tools may not open (build output, .git, secrets, keys, the workspace's access rules) are neither listed nor counted.\n" +
        "RETURNS: the tree with a legend (✓ small file, ⚠️ large file, ▸ closed folder) and the call that opens the largest closed folders.")]
    public Task<string> Skeleton(
        [Description("Workspace name as shown in Waymark. Use '*' to list all workspaces.")]
        string workspace,
        [Description("Optional: folder to show, relative to the workspace root (e.g. 'src/Orders'). Leave empty for the root.")]
        string? path = null,
        [Description("Optional: levels below the folder to show (1 = its direct entries). Leave empty for the overview, which opens folders until its size budget is used.")]
        int? depth = null,
        [Description("Optional: page of the folder's own entries when it has more than fit at once, starting at 1 (default 1)")]
        int page = 1,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => skeleton.BuildSkeletonAsync(workspace, new SkeletonRequest(path, depth, page), cancellationToken));

    [McpServerTool(Name = "code_folder_files", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Lists the files directly inside one folder of a workspace (not its subfolders), sorted by name and paged, each with path, size, line count and a mark: small (read it with code_read) or large (use code_outline + code_method).\n" +
        "USE: code_skeleton showed the folder collapsed or too big, or you need every file of one folder, such as all '*Transaction*' files in Entities/Exchange. " +
        "Not for the folder tree (→ code_skeleton), a type or member anywhere (→ code_search) or text inside files (→ code_grep).\n" +
        "PARAMS: folderPath: '.' for the workspace root; searchPattern: part of a file name, matched anywhere in the name and in any letter case, never a glob; page/pageSize: walk a folder with more files than one page.\n" +
        "BEHAVIOR: files the tools may not open (build output, .git, secrets, keys, the workspace's access rules) are not listed. A folder that does not exist is an error.\n" +
        "RETURNS: 'Showing N of M file(s) - page p/q', the files, and the exact call for the next page.")]
    public Task<string> FolderFiles(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("Folder path relative to the workspace root (e.g. 'Entities/Exchange', 'Controllers'). '.' is the root.")]
        string folderPath,
        [Description("Optional: text the file NAME must contain, any letter case, e.g. 'Company' or '.cs'. Plain text, not a glob ('*' is not a wildcard). Leave empty to list all.")]
        string? searchPattern = null,
        [Description("Optional: page number, starting at 1 (default 1)")]
        int page = 1,
        [Description("Optional: files per page (default 50, at most 200)")]
        int pageSize = 50,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => skeleton.ListFolderFilesAsync(workspace, folderPath, searchPattern, page, pageSize, cancellationToken));

    [McpServerTool(Name = "code_changes_since", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Lists every file in a workspace, in all folders, whose last-modified time on disk is after a point in time, with its modified time (UTC), size and line count. Unlike cmd_git it reads file times, not commits.\n" +
        "USE: resuming work after a break, or checking what you, the owner or a tool changed since a moment. Not for changes against the last commit (→ cmd_git status or diff) or the folder layout (→ code_skeleton).\n" +
        "PARAMS: sinceTimestamp is compared with each file's time in UTC, so a local time needs the owner's offset (a time without one is read as UTC); " +
        "the later the time, the shorter the list, which is how to get past the limit. guide: true once, on your first code call, puts the code guide first; it changes nothing else.\n" +
        "BEHAVIOR: read-only; the folders are walked on every call, so the answer is never stale. Sorted by path, letter case ignored, not by time. " +
        "At most 500 files are listed and at most 100,000 are looked at; past either limit the list is cut, and the files kept are the first ones the walk found, not the newest, so narrow with a later time rather than trusting the list as complete. " +
        "Files the tools may not open (build output, .git, secrets, the workspace's access rules) are left out, and so are folders the operating system refuses. Lines are counted only in files up to 1 MB. " +
        "Deleted files are not listed (they have no time on disk); cmd_git status shows them.\n" +
        "RETURNS: the cutoff in UTC, the total, then each file with time, size and line count; a note when the list was cut; 'No files changed' when none did.")]
    public Task<string> ChangesSince(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("The point in time: Unix seconds ('1705449600') or ISO 8601 ('2026-01-17T09:30:00Z', '2026-01-17T15:00:00+05:30'). A date or time without an offset is read as UTC, so add the owner's offset for a local time.")]
        string sinceTimestamp,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => skeleton.ChangesSinceAsync(workspace, sinceTimestamp, cancellationToken));

    private async Task<string> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileAccessDeniedException or ArgumentException or KeyNotFoundException or InvalidOperationException or DirectoryNotFoundException)
        {
            throw new McpException(Waymark.Core.Calls.CallFacts.NoteRefusal(ex));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "A workspace overview tool could not read the file system.");
            throw new McpException("The folder could not be read. See the Waymark log for details.");
        }
    }
}
