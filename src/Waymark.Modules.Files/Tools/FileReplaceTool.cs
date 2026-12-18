using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Memory;
using Waymark.Core.Tools;
using Waymark.Modules.Files.Replace;

namespace Waymark.Modules.Files.Tools;

[McpServerToolType]
public sealed class FileReplaceTool(IReplaceService replacer, ToolPipelineOptions pipeline, IFlowEditAdvisor advisor)
{
    private const string LiteralMode = "literal";
    private const string CSharpMode = "csharp";
    private const string JavaMode = "java";
    private const int MaxCountedFiles = 30;

    [McpServerTool(Name = "file_replace", ReadOnly = false, Destructive = true, Idempotent = false)]
    [ToolGate(ToolGate.Confirm)]
    [Description(
        "Finds and replaces text, or renames a C# or Java identifier, across the files of one workspace, in two calls: a preview that writes nothing, then an apply that writes exactly the previewed matches in every file, or nothing.\n" +
        "USE: the same text or identifier changes in many places or files. Not for edits at known lines of one file (→ file_edit_lines) or whole files (→ file_write).\n" +
        "STEPS: 1. preview without planId: every match with its line, the count and a planId. 2. apply: the same arguments plus planId and confirmCount, the count after exclusions.\n" +
        "PARAMS: mode decides what find means. 'literal' matches it as plain text on one line, and only there do caseSensitive and wholeWord apply. 'csharp' and 'java' rename every identifier token named find in .cs or .java files by syntax, " +
        "never in strings, text blocks or comments, so same-named members of other types change too: drop those with excludeJson. " +
        "The scope is exactly one of pathGlob or pathsJson (such as the files code_grep found). excludeJson lowers the count, so confirmCount is the preview's count minus the excluded matches. An empty with deletes the matches.\n" +
        "BEHAVIOR: changes files on the owner's disk with no backup. Apply writes every planned file or, if one write fails, restores them all; only the matched characters change, and encoding, byte order mark and line endings stay. " +
        "Left out and counted: files the access rules block, vendored, minified, binary and files over 1 MB. Refused: a with that holds a secret, and a file that would grow past 2 MB. " +
        "A plan lives in memory for 10 minutes, is used once, and a restart forgets it. A wrong confirmCount or changed arguments are refused and the plan stays usable; " +
        "a planned file that changed after the preview (another editor, git, an agent) is refused and uses the plan up: preview again. An unsaved editor buffer saved later overwrites the change, so ask the user to save open files first. " +
        "A scan past 200 files, 5,000 matches or 20 seconds is partial: counts per file and no planId, so narrow the scope.\n" +
        "RETURNS: the preview's marked lines (up to 20 per file), the total and the planId; or the apply's replacements per file and the paths to restore with cmd_git if it must be undone; a 🧭 line when a change broke a step of a saved flow.")]
    public async Task<string> Replace(
        [Description("Workspace name as shown in Waymark (a single workspace; '*' is not accepted)")]
        string workspace,
        [Description("Text to find: one line, at most 200 characters. In mode 'csharp' or 'java', an identifier.")]
        string find,
        [Description("Replacement: one line, at most 1000 characters; an empty string deletes the matches. In mode 'csharp' or 'java', an identifier.")]
        string with,
        [Description("Files to search, relative to the workspace: '**/*.cs', 'src/Orders/**', '*.json', '**' for all. Give this or pathsJson.")]
        string? pathGlob = null,
        [Description("JSON array of exact workspace-relative file paths, at most 200: [\"src/A.cs\",\"docs/a.md\"]. Give this or pathGlob.")]
        string? pathsJson = null,
        [Description("'literal' (default), 'csharp' or 'java'")]
        string? mode = null,
        [Description("Literal mode: match letter case exactly (default true).")]
        bool caseSensitive = true,
        [Description("Literal mode: a match must not touch a letter, digit or '_' (default false).")]
        bool wholeWord = false,
        [Description("Leave out to preview. To apply: the planId the preview returned.")]
        string? planId = null,
        [Description("Apply only, required: the number of replacements after exclusions, as the preview counted them.")]
        int? confirmCount = null,
        [Description("Apply only: JSON array of matches to leave alone: \"path\" (the whole file) or \"path#L12\" (every match on line 12).")]
        string? excludeJson = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ReplaceRequest(
            workspace,
            find,
            with,
            pathGlob,
            ParseList(pathsJson, nameof(pathsJson)),
            ParseMode(mode),
            caseSensitive,
            wholeWord);

        try
        {
            if (string.IsNullOrWhiteSpace(planId))
            {
                if (confirmCount is not null || !string.IsNullOrWhiteSpace(excludeJson))
                {
                    throw new McpException("confirmCount and excludeJson belong to the apply call, which also needs planId. Preview first without them.");
                }

                var started = Stopwatch.GetTimestamp();
                var preview = await replacer.PreviewAsync(request, cancellationToken).ConfigureAwait(false);
                return FormatPreview(request, preview, Stopwatch.GetElapsedTime(started));
            }

            if (confirmCount is not { } count)
            {
                throw new McpException("confirmCount is required with planId: the number of replacements the preview showed, after exclusions.");
            }

            var exclusions = ParseList(excludeJson, nameof(excludeJson)) ?? [];
            var result = await replacer.ApplyAsync(request, planId, count, exclusions, cancellationToken).ConfigureAwait(false);
            var text = FormatApply(result);
            if (!result.Applied)
            {
                return text;
            }

            // Tells the agent when the change touched a step of a saved flow and a link no longer holds. Silent for almost every change.
            var advice = await advisor.AdviseAsync(workspace, [.. result.Files.Select(file => file.RelativePath)], FlowEditKind.Edited, cancellationToken).ConfigureAwait(false);
            return advice is null ? text : $"{text}\n{advice}";
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }
    }

    private static ReplaceMode ParseMode(string? mode)
    {
        var value = mode?.Trim();
        if (string.IsNullOrEmpty(value) || string.Equals(value, LiteralMode, StringComparison.OrdinalIgnoreCase))
        {
            return ReplaceMode.Literal;
        }

        if (string.Equals(value, CSharpMode, StringComparison.OrdinalIgnoreCase))
        {
            return ReplaceMode.CSharp;
        }

        return string.Equals(value, JavaMode, StringComparison.OrdinalIgnoreCase)
            ? ReplaceMode.Java
            : throw new McpException($"mode must be '{LiteralMode}', '{CSharpMode}' or '{JavaMode}'.");
    }

    private static List<string>? ParseList(string? json, string name)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(json);
            return items is { Count: > 0 } && items.TrueForAll(item => item is not null)
                ? items
                : throw new McpException($"{name} must be a non-empty JSON array of strings.");
        }
        catch (JsonException ex)
        {
            throw new McpException($"{name} is not valid: {ex.Message}");
        }
    }

    private string FormatPreview(ReplaceRequest request, ReplacePreview preview, TimeSpan elapsed)
    {
        var output = new OutputBudget(pipeline.MaxOutputChars);
        output.TryAppendLine("🔍 file_replace preview - nothing was written");
        output.TryAppendLine(Describe(request));
        var took = elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
        if (preview.Summary.Read == 0 && preview.Files.Count == 0 && preview.Refused.Count > 0)
        {
            output.TryAppendLine($"Nothing was read: none of the named files can be used (listed below). Took {took} s.");
        }
        else
        {
            output.TryAppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{preview.MatchCount} match(es) in {preview.Files.Count} file(s). {Coverage(preview.Summary)} Took {took} s."));
        }

        if (preview.PlanId is { } id)
        {
            var until = preview.ExpiresUtc?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "?";
            output.TryAppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"✅ Plan {id}, valid until {until} UTC, single use. To apply: the same arguments plus planId='{id}' and confirmCount={preview.MatchCount} (lower it by the matches you exclude with excludeJson)."));
        }
        else
        {
            output.TryAppendLine("⛔ No plan, nothing can be applied:");
            foreach (var blocker in preview.Blockers)
            {
                output.TryAppendLine($"   - {blocker}");
            }
        }

        foreach (var refused in preview.Refused)
        {
            output.TryAppendLine($"   ❌ {refused.RelativePath}: {refused.Reason}");
        }

        if (preview.PlanId is null)
        {
            // Without a plan nothing can be applied, so the lines would only fill the context; the counts show where to narrow the scope.
            AppendCounts(output, preview.Files);
            return output.Build().TrimEnd();
        }

        foreach (var file in preview.Files)
        {
            output.TryAppendLine();
            var errors = file.SyntaxErrors > 0
                ? string.Create(CultureInfo.InvariantCulture, $", {file.SyntaxErrors} syntax error(s) already in the file")
                : string.Empty;
            if (!output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"{file.RelativePath} ({file.Matches}{errors})")))
            {
                break;
            }

            foreach (var line in file.Lines)
            {
                output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"  {line.Number}: {line.Text}"));
            }

            if (file.MoreLines > 0)
            {
                output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"  … and {file.MoreLines} more line(s) with matches"));
            }
        }

        return output.Build().TrimEnd();
    }

    private static void AppendCounts(OutputBudget output, IReadOnlyList<PreviewFile> files)
    {
        if (files.Count == 0)
        {
            return;
        }

        output.TryAppendLine();
        output.TryAppendLine("Matches per file, most first (lines are shown once a preview gives a plan):");
        foreach (var file in files.OrderByDescending(f => f.Matches).ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).Take(MaxCountedFiles))
        {
            output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"   {file.RelativePath} ({file.Matches})"));
        }

        if (files.Count > MaxCountedFiles)
        {
            output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"   … and {files.Count - MaxCountedFiles} more file(s)"));
        }
    }

    private string FormatApply(ReplaceApplyResult result)
    {
        var output = new OutputBudget(pipeline.MaxOutputChars);
        if (!result.Applied)
        {
            output.TryAppendLine("⚠️ file_replace refused - nothing was written");
            output.TryAppendLine($"   ❌ {result.Refusal}");
            return output.Build().TrimEnd();
        }

        var total = result.Files.Sum(file => file.Replacements);
        var excluded = result.Excluded > 0 ? string.Create(CultureInfo.InvariantCulture, $", {result.Excluded} excluded") : string.Empty;
        output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"✅ file_replace - {total} replacement(s) in {result.Files.Count} file(s){excluded}"));
        foreach (var file in result.Files)
        {
            output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"   ✅ {file.RelativePath} ({file.Replacements})"));
        }

        output.TryAppendLine("Undo: cmd_git restore with these paths, if the workspace is a git repository.");
        return output.Build().TrimEnd();
    }

    private static string Describe(ReplaceRequest request)
    {
        var parts = new List<string> { $"'{request.Find}' → '{request.With}'" };
        if (request.Mode == ReplaceMode.CSharp)
        {
            parts.Add("C# identifiers");
        }
        else if (request.Mode == ReplaceMode.Java)
        {
            parts.Add("Java identifiers");
        }
        else
        {
            parts.Add("literal");
            parts.Add(request.CaseSensitive ? "case-sensitive" : "any case");
            if (request.WholeWord)
            {
                parts.Add("whole word");
            }
        }

        parts.Add(request.PathGlob is { Length: > 0 } glob
            ? $"glob '{glob.Trim()}'"
            : string.Create(CultureInfo.InvariantCulture, $"{request.Paths?.Count ?? 0} named file(s)"));
        return string.Join(" · ", parts);
    }

    private static string Coverage(ScanSummary summary)
    {
        var left = new List<string>();
        Add(left, summary.TooLarge, "too large");
        Add(left, summary.VendoredOrMinified, "vendored or minified");
        Add(left, summary.NotText, "not UTF-8/UTF-16 text");
        Add(left, summary.Unreadable, "unreadable");
        Add(left, summary.NotCSharp, "not C#");
        Add(left, summary.NotJava, "not Java");
        Add(left, summary.Unscanned, "not read in time");
        var notRead = left.Count == 0 ? "nothing" : string.Join(", ", left);
        return string.Create(CultureInfo.InvariantCulture, $"Read {summary.Read} file(s); left out: {notRead}.");
    }

    private static void Add(List<string> parts, int count, string reason)
    {
        if (count > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{count} {reason}"));
        }
    }
}
