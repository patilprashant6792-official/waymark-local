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
public sealed class FileEditLinesTool(IFileEditor editor, ToolPipelineOptions pipeline, IFlowEditAdvisor advisor)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    [McpServerTool(Name = "file_edit_lines", ReadOnly = false, Destructive = true, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Applies one or more line edits to a single existing text file in one atomic operation: every patch is checked first, then all are applied, or none.\n" +
        "USE: changes at known lines of one file. Not for whole files or new ones (→ file_write) or the same change across many files (→ file_replace).\n" +
        "ACTIONS (per patch; lines 1-based, inclusive):\n" +
        "  patch: replace startLine..endLine with content; insert: content after startLine (0 prepends); delete: remove startLine..endLine; append: content at the end, lines ignored\n" +
        "PARAMS: patchesJson holds every change to this file, up to 200, numbered against the file as you last read it: they are applied bottom-up so one patch never shifts another, while a second call would land on shifted lines. " +
        "Ranges must not overlap. content is lines joined by line breaks; a final line break adds no empty line. dryRun: true runs every check and copy and reports the result without writing, worth it before a cut or a large copy.\n" +
        "COPY, DO NOT RETYPE: patch, insert and append may carry \"from\" instead of content, and the server copies the lines (this file, another file or another workspace). Use it for more than about 10 lines that stay mostly the same; take line numbers from code_outline or code_method. Keys of from:\n" +
        "  file (default this file), workspace (default this one), startLine + endLine (the source as it is now; both out = the whole file)\n" +
        "  expectFirstLine, expectLastLine: compared trimmed; the copy is refused if the lines moved\n" +
        "  remove: true cuts the lines from their file too (needs both expect lines); a cut changes both files or neither\n" +
        "  replace: [{find, with, count}] literal, the match count must equal count; csharp: {namespaces: {old: new}, identifiers: {old: new}}, C# only, by syntax, strings and comments untouched\n" +
        "  indent: shift every line (negative removes leading spaces or tabs)\n" +
        "BEHAVIOR: changes the file on the owner's disk with no backup; undo is git (cmd_git). The new text is written beside the file and moved over it, so a failure never leaves it half-written; encoding, line endings and file permissions stay. " +
        "Edits run one at a time. Line numbers are not checked against your read: read again after any other change to the file, or copy with from and expect lines, which are checked. " +
        "Refused without writing: a missing file, a folder, a link, a file that is not valid text, a result over 2 MB, and copied text that holds a secret. Saved flows and notes on the file are re-checked after the change.\n" +
        "RETURNS: final line count, size in bytes, last-modified time, lines affected and, for copies, where the text came from; a failure gives the reason; a 🧭 line when the edit broke a step of a saved flow.")]
    public async Task<string> EditLines(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("Relative file path from the workspace root (e.g. 'Services/OrderService.cs')")]
        string relativeFilePath,
        [Description(
            "JSON array of patch operations. Each entry:\n" +
            "  { \"action\": \"patch|insert|delete|append\",\n" +
            "    \"startLine\": 45,\n" +
            "    \"endLine\": 89,\n" +
            "    \"content\": \"<new content>\" }\n" +
            "or, to copy lines instead of typing them, replace content by \"from\": { ... } (see the tool description).\n" +
            "startLine/endLine are 1-based. content is ignored for delete.")]
        string patchesJson,
        [Description("true: check and report only, write nothing (default false)")]
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var patches = ParsePatches(patchesJson);
        FileWriteResult result;
        try
        {
            result = await editor.EditLinesAsync(workspace, relativeFilePath, patches, dryRun, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }

        var text = Format(result, dryRun);
        if (!result.Success || dryRun)
        {
            return text;
        }

        // Tells the agent when the edit touched a step of a saved flow and a link no longer holds. Silent for almost every edit.
        var advice = await advisor.AdviseAsync(workspace, [result.RelativeFilePath], FlowEditKind.Edited, cancellationToken).ConfigureAwait(false);
        return advice is null ? text : $"{text}\n{advice}";
    }

    private static List<PatchOperation> ParsePatches(string? patchesJson)
    {
        if (string.IsNullOrWhiteSpace(patchesJson))
        {
            throw new McpException("patchesJson is required: a JSON array of patch operations.");
        }

        try
        {
            var patches = JsonSerializer.Deserialize<List<PatchOperation>>(patchesJson, JsonOptions);
            return patches is { Count: > 0 } && patches.TrueForAll(p => p is not null)
                ? patches
                : throw new McpException("patchesJson must be a non-empty JSON array of patch operations.");
        }
        catch (JsonException ex)
        {
            throw new McpException($"patchesJson is not valid: {ex.Message}");
        }
    }

    private string Format(FileWriteResult result, bool dryRun)
    {
        var output = new OutputBudget(pipeline.MaxOutputChars);
        if (result.Success)
        {
            output.TryAppendLine(dryRun ? "🔍 file_edit_lines dry run - nothing was written" : "✅ file_edit_lines - 1 succeeded");
            var modified = result.ModifiedUtc is { } time ? $", modified: {time.ToString("O", CultureInfo.InvariantCulture)}" : string.Empty;
            output.TryAppendLine($"   ✅ {result.RelativeFilePath} ({result.LineCount} lines, {result.SizeBytes} bytes, {result.LinesAffected} lines affected{modified})");
            if (result.Note is not null)
            {
                output.TryAppendLine($"      copy: {result.Note}");
            }
        }
        else
        {
            output.TryAppendLine("⚠️ file_edit_lines - 1 failed, nothing changed");
            output.TryAppendLine($"   ❌ {result.RelativeFilePath} - {result.Error}");
        }

        return output.Build().TrimEnd();
    }
}
