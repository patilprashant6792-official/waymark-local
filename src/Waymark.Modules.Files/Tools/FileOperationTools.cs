using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Memory;
using Waymark.Core.Tools;

namespace Waymark.Modules.Files.Tools;

[McpServerToolType]
public sealed class FileOperationTools(IFileManager manager, ToolPipelineOptions pipeline, IFlowEditAdvisor advisor)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    [McpServerTool(Name = "folder_create", ReadOnly = false, Destructive = false, Idempotent = true)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Creates one or more empty folders in a workspace, with any missing parent folders, in one call.\n" +
        "USE: only for folders that must exist before any file is in them (a layout to fill later, an output folder a tool expects). file_write and file_move already create the folders they need, so do not call this first. " +
        "Not for renaming or moving (→ folder_move) or removal (→ folder_delete).\n" +
        "PARAMS: pathsJson: list only the deepest folder of each branch, since a nested path creates every level; workspace: the one to create them in.\n" +
        "BEHAVIOR: each path is handled on its own: a path that is already a file, outside the workspace or blocked by the access rules fails alone and the others are still created. A folder that already exists is not an error, so a retry is safe. At most 50 paths per call.\n" +
        "RETURNS: one line per path: created, already existed, or the error.")]
    public async Task<string> CreateFolder(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("JSON array of folder paths relative to the workspace root, '/' as separator. A nested path creates every level, so [\"Features/Orders/Models\"] alone is enough for three folders.")]
        string pathsJson,
        CancellationToken cancellationToken = default)
    {
        var paths = Parse<string?>(pathsJson, "pathsJson");
        var results = await RunAsync(() => manager.CreateFoldersAsync(workspace, paths, cancellationToken)).ConfigureAwait(false);
        return Format("folder_create", results);
    }

    [McpServerTool(Name = "file_move", ReadOnly = false, Destructive = false, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Moves or renames one or more files inside one workspace: a destination in the same folder renames, one in another folder moves.\n" +
        "USE: renaming or reorganising files. Not for a whole folder (→ folder_move) or a copy (→ file_write with a copy entry).\n" +
        "PARAMS: movesJson takes up to 50 moves; each 'to' is the full new file path, never just a folder, and a missing folder on the way is created. No two entries may share a destination. " +
        "guide: true once, on your first files call, puts the files guide first; it changes nothing else.\n" +
        "BEHAVIOR: changes the owner's disk; undo is moving back or git (cmd_git). Every entry is checked before anything moves: the source exists and is a file, the destination is free, and both paths pass the access rules " +
        "(.git, .ssh, secret files and blocked folders such as bin, obj and node_modules are refused). If any check fails, nothing moves and each problem is listed. " +
        "An existing destination is never overwritten: delete it first with file_delete if it must be replaced. File changes run one call at a time. " +
        "If the operating system refuses a move after the checks passed (a file open elsewhere), the moves before it stay done and the reply gives each file's result. " +
        "Contents are not changed: C# namespaces, imports and references to the old path stay as they were, so fix them afterwards (file_replace) and build. The code index follows the move, and saved flows whose steps lived in a moved file are named in the reply, to update with memory_save.\n" +
        "RETURNS: one line per file with its new path or its error, or the reasons nothing was moved; a 🧭 line for the flows to update.")]
    public async Task<string> MoveFile(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("JSON array of moves, paths relative to the workspace root: [ { \"from\": \"Services/OldName.cs\", \"to\": \"Core/Services/NewName.cs\" } ]. 'to' is the full new file path, not a folder.")]
        string movesJson,
        CancellationToken cancellationToken = default)
    {
        var moves = Parse<MoveEntry>(movesJson, "movesJson");
        var results = await RunAsync(() => manager.MoveFilesAsync(workspace, moves, cancellationToken)).ConfigureAwait(false);
        return await WithAdviceAsync(workspace, Format("file_move", results), results, FlowEditKind.Moved, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "file_delete", ReadOnly = false, Destructive = true, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Deletes one or more files of a workspace. There is no backup or recycle bin: only git can bring back a tracked file.\n" +
        "USE: removing files nothing uses any more, after code_callers or code_grep shows that. Not for a rename or move (→ file_move), emptying a file (→ file_write) or folders (→ folder_delete).\n" +
        "PARAMS: pathsJson: the exact files, listed one by one; workspace: the one that holds them.\n" +
        "BEHAVIOR: each file is handled on its own, so some can succeed while others fail; a retry is safe, since a file already deleted only reports as missing. At most 50 paths per call. " +
        "Refused: a folder path, files in restricted folders (bin, obj, .git and the like), files that hold secrets, keys or databases, and anything the workspace's access rules hide. " +
        "Saved flows whose steps lived in a deleted file are named in the reply, to update with memory_save.\n" +
        "RETURNS: one line per file: deleted, or the error.")]
    public async Task<string> DeleteFile(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("JSON array of file paths relative to the workspace root: [\"Services/OldService.cs\", \"Services/IOldService.cs\"]. Files only, no folders or wildcards.")]
        string pathsJson,
        CancellationToken cancellationToken = default)
    {
        var paths = Parse<string?>(pathsJson, "pathsJson");
        var results = await RunAsync(() => manager.DeleteFilesAsync(workspace, paths, cancellationToken)).ConfigureAwait(false);
        return await WithAdviceAsync(workspace, Format("file_delete", results), results, FlowEditKind.Deleted, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "folder_move", ReadOnly = false, Destructive = false, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Moves or renames one folder with everything in it, inside one workspace: a new name under the same parent renames it, another parent moves it.\n" +
        "USE: reorganising a feature or project folder. Not for single files (→ file_move, many per call) or removal (→ folder_delete).\n" +
        "PARAMS: from: the folder as it is now; to: its full new path, not the parent to move into; missing parent folders are created; a change of letter case only is a valid rename.\n" +
        "BEHAVIOR: one folder per call on purpose, since a folder move touches many files at once. The destination must not exist (it is never overwritten or merged) and a folder cannot move into itself. " +
        "Contents are not changed: C# namespaces, imports and project references to the old path stay as they were, so fix them afterwards (file_replace) and build. The code index follows the move, but the reply names no affected flows: check them with memory_recall list.\n" +
        "RETURNS: the new path, or the error.")]
    public async Task<string> MoveFolder(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("The folder to move, relative to the workspace root (e.g. 'Services'). Must exist.")]
        string from,
        [Description("The full new folder path, relative to the workspace root (e.g. 'Core/Services'), not the parent to move into. Must not exist.")]
        string to,
        CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(async () => (IReadOnlyList<FileOperationResult>)[await manager.MoveFolderAsync(workspace, from, to, cancellationToken).ConfigureAwait(false)]).ConfigureAwait(false);
        return Format("folder_move", result);
    }

    [McpServerTool(Name = "folder_delete", ReadOnly = false, Destructive = true, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Deletes one or more folders of a workspace with everything in them. There is no backup or recycle bin: only git can bring back tracked files.\n" +
        "USE: removing a feature, test or sample folder that is no longer needed. Not for keeping the contents under another name (→ folder_move) or single files (→ file_delete).\n" +
        "PARAMS: pathsJson: a parent and its child may both be listed, since folders go deepest first; workspace: the one that holds them.\n" +
        "BEHAVIOR: each folder is handled on its own, so some can succeed while others fail; a folder already gone is reported as such, not as an error, which makes a retry safe. " +
        "Refused: a file path (→ file_delete), the workspace root, a folder that contains a link (it could reach outside the workspace), a folder with more than 20,000 entries (delete its subfolders one at a time), " +
        "and restricted folders (bin, obj, .git, .vs, .ssh, node_modules, backups, logs, packages and anything the workspace's access rules hide).\n" +
        "RETURNS: one line per folder: deleted, already gone, or the error.")]
    public async Task<string> DeleteFolder(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("JSON array of folder paths relative to the workspace root: [\"Features/OldFeature\", \"Features/OldFeature/Models\"]. Folders only, no wildcards.")]
        string pathsJson,
        CancellationToken cancellationToken = default)
    {
        var paths = Parse<string?>(pathsJson, "pathsJson");
        var results = await RunAsync(() => manager.DeleteFoldersAsync(workspace, paths, cancellationToken)).ConfigureAwait(false);
        return Format("folder_delete", results);
    }

    // A moved or deleted file takes its steps out of the flows that name it: tell the agent which flows, once, after the result. The paths are the ones the operation took (the old place of a move).
    private async Task<string> WithAdviceAsync(string workspace, string text, IReadOnlyList<FileOperationResult> results, FlowEditKind kind, CancellationToken ct)
    {
        var paths = results.Where(r => r.Success).Select(r => r.Path).ToList();
        var advice = await advisor.AdviseAsync(workspace, paths, kind, ct).ConfigureAwait(false);
        return advice is null ? text : $"{text}\n{advice}";
    }

    private static async Task<IReadOnlyList<FileOperationResult>> RunAsync(Func<Task<IReadOnlyList<FileOperationResult>>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }
    }

    private static List<T> Parse<T>(string? json, string argumentName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new McpException($"{argumentName} is required: a JSON array.");
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<T>>(json, JsonOptions);
            return items is { Count: > 0 }
                ? items
                : throw new McpException($"{argumentName} must be a non-empty JSON array.");
        }
        catch (JsonException ex)
        {
            throw new McpException($"{argumentName} is not valid: {ex.Message}");
        }
    }

    private string Format(string tool, IReadOnlyList<FileOperationResult> results)
    {
        var succeeded = results.Count(r => r.Success);
        var failed = results.Count - succeeded;
        var output = new OutputBudget(pipeline.MaxOutputChars);
        output.TryAppendLine(failed == 0
            ? $"✅ {tool} - {succeeded} succeeded"
            : $"⚠️ {tool} - {succeeded} succeeded, {failed} failed");
        foreach (var r in results)
        {
            output.TryAppendLine(r.Success
                ? $"   ✅ {r.Path}{(r.Note is null ? string.Empty : $" ({r.Note})")}"
                : $"   ❌ {r.Path} - {r.Error}");
        }

        return output.Build().TrimEnd();
    }
}
