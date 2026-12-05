using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Memory;
using Waymark.Core.Tools;

namespace Waymark.Modules.Files.Tools;

[McpServerToolType]
public sealed class FileWriteTool(IFileEditor editor, ToolPipelineOptions pipeline, IFlowEditAdvisor advisor)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    [McpServerTool(Name = "file_write", ReadOnly = false, Destructive = true, Idempotent = true)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Creates, overwrites or copies one or more files of a workspace in one call, including whole folder trees for migrations. Parent folders are created as needed.\n" +
        "USE: new files, full rewrites, copies and folder migrations. Not for edits at known lines (→ file_edit_lines), the same change across many files (→ file_replace) or a move or rename (→ file_move).\n" +
        "PARAMS: filesJson: one entry per file (several scaffold a feature in one call), each with a mode: create fails if the file exists (use it for new files and copies, so nothing is overwritten by accident), " +
        "overwrite fails if it does not exist, upsert does either; dryRun: true runs every check and copy and reports without writing; guide: true on your first files call adds the files guide.\n" +
        "COPY, DO NOT RETYPE: an entry may carry \"from\" instead of content, and the server copies a whole file or a line range from any enabled workspace, to duplicate, migrate or split files. Keys of from:\n" +
        "  file (required), workspace (default this one), startLine + endLine (both out = the whole file); expectFirstLine, expectLastLine: compared trimmed, the copy is refused if the lines moved\n" +
        "  replace: [{find, with, count}] literal, the match count must equal count; csharp: {namespaces: {old: new}, identifiers: {old: new}}, C# only, by syntax, strings and comments untouched; indent: shift every line\n" +
        "BULK: an entry {fromFolder: {folder, toFolder, workspace, glob (below folder), pathRename: [{find, with}] (literal, on the path below folder), replace / csharp / indent as above, mode (default create), confirmCount}} copies a folder tree, at most 500 files per call. " +
        "Run it with dryRun first: it lists every file and the count; then repeat without dryRun with that count as confirmCount (a tree that changed meanwhile is refused).\n" +
        "BEHAVIOR: each entry succeeds or fails on its own, so a retry needs only the failed ones. An existing file keeps its encoding and line endings; a new file is UTF-8, a copied one keeps its source's. " +
        "Copied text that holds a secret is refused; in a bulk copy, blocked folders, links and refused files (binary, a secret, an existing target) are left out and the rest are copied. Build after a copy: the build is the proof.\n" +
        "RETURNS: per file success or error, line count, size in bytes, last-modified time and, for copies, where the text came from; keep a bulk result as the migration record.")]
    public async Task<string> WriteFiles(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description(
            "JSON array of entries, at most 50 (a fromFolder entry counts as one). Three shapes:\n" +
            "  write: { \"relativeFilePath\": \"Services/OrderService.cs\", \"content\": \"<full file content>\", \"mode\": \"create|overwrite|upsert\" }\n" +
            "  copy:  { \"relativeFilePath\": \"Services/OrderService.cs\", \"from\": { \"file\": \"Services/InvoiceService.cs\", ... }, \"mode\": \"create\" }\n" +
            "  bulk:  { \"fromFolder\": { \"folder\": \"src/Billing\", \"toFolder\": \"src/Orders\", \"confirmCount\": 37, ... } }\n" +
            "The keys of from and fromFolder are listed in the tool description. mode defaults to upsert for write and copy, and to create for bulk.")]
        string filesJson,
        [Description("true: check and report only, write nothing (default false)")]
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var files = ParseFiles(filesJson);
        IReadOnlyList<FileWriteResult> results;
        try
        {
            results = await editor.WriteAsync(workspace, files, dryRun, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }

        var text = Format(results, dryRun);
        if (dryRun)
        {
            return text;
        }

        // Tells the agent when a written file held a step of a saved flow and a link no longer holds. Silent for almost every write.
        var written = results.Where(r => r is { Success: true, LineCount: not null }).Select(r => r.RelativeFilePath).ToList();
        var advice = await advisor.AdviseAsync(workspace, written, FlowEditKind.Edited, cancellationToken).ConfigureAwait(false);
        return advice is null ? text : $"{text}\n{advice}";
    }

    private List<WriteFileEntry> ParseFiles(string? filesJson)
    {
        if (string.IsNullOrWhiteSpace(filesJson))
        {
            throw new McpException("filesJson is required: a JSON array of files to write.");
        }

        try
        {
            var files = JsonSerializer.Deserialize<List<WriteFileEntry>>(filesJson, JsonOptions);
            return files is { Count: > 0 } && files.TrueForAll(f => f is not null)
                ? files
                : throw new McpException("filesJson must be a non-empty JSON array of file entries.");
        }
        catch (JsonException ex)
        {
            throw new McpException($"filesJson is not valid: {ex.Message}");
        }
    }

    private string Format(IReadOnlyList<FileWriteResult> results, bool dryRun)
    {
        // A result without a line count describes a whole folder copy; it is shown but not counted as a file.
        var files = results.Where(r => !(r.Success && r.LineCount is null)).ToList();
        var succeeded = files.Count(r => r.Success);
        var failed = files.Count - succeeded;
        var output = new OutputBudget(pipeline.MaxOutputChars);
        var verb = dryRun ? "file_write dry run (nothing was written)" : "file_write";
        output.TryAppendLine(failed == 0
            ? $"{(dryRun ? "🔍" : "✅")} {verb} - {succeeded} succeeded"
            : $"⚠️ {verb} - {succeeded} succeeded, {failed} failed");
        foreach (var r in results)
        {
            if (!r.Success)
            {
                output.TryAppendLine($"   ❌ {r.RelativeFilePath} - {r.Error}");
                continue;
            }

            var modified = r.ModifiedUtc is { } time ? $", modified: {time.ToString("O", CultureInfo.InvariantCulture)}" : string.Empty;
            output.TryAppendLine(r.LineCount is null
                ? $"   📁 {r.RelativeFilePath}"
                : $"   ✅ {r.RelativeFilePath} ({r.LineCount} lines, {r.SizeBytes} bytes{modified})");
            if (r.Note is not null)
            {
                output.TryAppendLine($"      copy: {r.Note}");
            }
        }

        return output.Build().TrimEnd();
    }
}
