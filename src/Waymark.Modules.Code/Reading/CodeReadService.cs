using System.Globalization;
using Waymark.Core.Code;
using Waymark.Core.Security;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;

namespace Waymark.Modules.Code.Reading;

internal sealed class CodeReadService(
    IPathGuard guard,
    LanguageIndexers languages,
    CodeReadOptions options,
    Skeleton.SkeletonOptions skeleton,
    ToolPipelineOptions pipeline) : ICodeReadService
{
    private const char ListSeparator = ',';
    private const int MaxListedMemberNames = 40;

    public async Task<string> OutlineAsync(string? workspace, string? relativeFilePaths, bool includePrivateMembers, bool includeImports, CancellationToken ct)
    {
        var paths = SplitList(relativeFilePaths, "relativeFilePath", options.MaxOutlineFiles);
        var found = await guard.GetWorkspaceAsync(workspace, ct).ConfigureAwait(false);
        var parsed = new List<(CodeFileIndex File, bool Truncated)>();
        var warnings = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                parsed.Add(await ParseAsync(found, path, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is FileAccessDeniedException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{path}: {ex.Message}");
            }
        }

        if (parsed.Count == 0)
        {
            throw new ArgumentException($"No file could be analyzed.\n{string.Join('\n', warnings.Select(w => "- " + w))}");
        }

        var output = new OutputBudget(pipeline.MaxOutputChars);
        if (paths.Count > 1)
        {
            AppendBatchHeader(output, parsed.Count, warnings);
        }

        for (var i = 0; i < parsed.Count; i++)
        {
            if (i > 0)
            {
                output.TryAppendLine("---");
                output.TryAppendLine();
            }

            OutlineRenderer.Render(output, parsed[i].File, includePrivateMembers, parsed[i].Truncated, includeImports);
        }

        return output.Build().TrimEnd();
    }

    public async Task<string> MethodsAsync(string? workspace, string? relativeFilePath, string? methodNames, string? className, CancellationToken ct)
    {
        var names = SplitList(methodNames, "methodName", options.MaxMethodsPerCall);
        var found = await guard.GetWorkspaceAsync(workspace, ct).ConfigureAwait(false);
        var (file, _) = await ParseAsync(found, relativeFilePath, ct).ConfigureAwait(false);
        var source = await LoadMatchingAsync(found, file, ct).ConfigureAwait(false);

        // className names a type, or, when no type has that name, a function whose local members are wanted (a React component, a hook).
        var wantedClass = string.IsNullOrWhiteSpace(className) ? null : className.Trim();
        var members = file.Members;
        var classIsType = wantedClass is not null && file.Types.Any(t => TypeMatches(t, wantedClass));
        var owners = wantedClass is not null && !classIsType ? LocalMembers.OwnerIndexes(members) : null;
        var candidates = Enumerable.Range(0, members.Count)
            .Where(i => wantedClass is null
                || (classIsType
                    ? members[i].TypeIndex is { } owner && TypeMatches(file.Types[owner], wantedClass)
                    : LocalMembers.IsInside(members, i, wantedClass, owners)))
            .Select(i => members[i])
            .ToList();

        var selected = new List<CodeMemberEntry>();
        var notFound = new List<string>();
        foreach (var name in names)
        {
            var matches = candidates
                .Where(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase) || IsConstructorAlias(m, name))
                .ToList();
            if (matches.Count == 0)
            {
                notFound.Add(name);
            }

            selected.AddRange(matches.Where(m => !selected.Contains(m)));
        }

        // Callable members first: they are what is usually asked for, and a component's handlers would otherwise be crowded out by property names.
        var available = candidates
            .OrderBy(m => m.Kind is CodeMemberKind.Method or CodeMemberKind.Function or CodeMemberKind.Constructor ? 0 : 1)
            .ThenBy(m => m.StartLine)
            .Select(m => m.Name)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxListedMemberNames)
            .ToList();
        if (selected.Count == 0)
        {
            var scope = wantedClass is null
                ? "the file"
                : classIsType ? $"class '{wantedClass}'" : $"'{wantedClass}' (no type has that name, so the members declared inside a function of that name were searched)";
            throw new ArgumentException(
                $"Not found in {scope}: {string.Join(", ", notFound)}. Members available: {(available.Count == 0 ? "(none)" : string.Join(", ", available))}.");
        }

        var output = new OutputBudget(pipeline.MaxOutputChars);
        MethodRenderer.Render(output, file, source, selected, notFound, available, pipeline.MaxOutputChars);
        return output.Build().TrimEnd();
    }

    public async Task<string> ReadAsync(string? workspace, string? relativeFilePath, int? startLine, int? endLine, string? query, bool whole, CancellationToken ct)
    {
        var hasQuery = !string.IsNullOrEmpty(query);
        if (hasQuery && (startLine is not null || endLine is not null))
        {
            throw new ArgumentException("'query' and 'startLine'/'endLine' are mutually exclusive. Use one mode at a time.");
        }

        if ((startLine is null) != (endLine is null))
        {
            throw new ArgumentException("'startLine' and 'endLine' must both be provided together.");
        }

        var space = await guard.GetWorkspaceAsync(workspace, ct).ConfigureAwait(false);
        GuardedPath target;
        try
        {
            target = guard.Resolve(space, relativeFilePath);
        }
        catch (FileAccessDeniedException) when (SettingsKeyView.Applies(relativeFilePath))
        {
            // A settings file refused only by its name: its keys are shown, never a value. Any other refusal still stands.
            return await ReadKeysAsync(guard.ResolveKeysView(space, relativeFilePath), ct).ConfigureAwait(false);
        }

        var output = new OutputBudget(pipeline.MaxOutputChars);
        if ((hasQuery || startLine is not null) && IsOverReadLimit(target.AbsolutePath))
        {
            // Over the whole-file limit: a range or a query is streamed instead of refused (N13).
            try
            {
                if (hasQuery)
                {
                    await LargeFileReader.AppendMatchesAsync(output, target.AbsolutePath, target.RelativePath, query!, options.MaxMatchLines, ct).ConfigureAwait(false);
                }
                else
                {
                    await LargeFileReader.AppendRangeAsync(output, target.AbsolutePath, target.RelativePath, startLine!.Value, endLine!.Value, ct).ConfigureAwait(false);
                }
            }
            catch (InvalidDataException ex)
            {
                throw new ArgumentException($"'{target.RelativePath}': {ex.Message}");
            }

            return output.Build().TrimEnd();
        }

        if (!hasQuery && startLine is null && !whole && await TryAppendOutlineAsync(space, target, output, ct).ConfigureAwait(false))
        {
            return output.Build().TrimEnd();
        }
        var source = await LoadAsync(target, ct).ConfigureAwait(false);
        if (hasQuery)
        {
            LineReader.AppendMatches(output, source, target.RelativePath, query!, options.MaxMatchLines);
        }
        else if (startLine is { } start)
        {
            LineReader.AppendRange(output, source, target.RelativePath, start, endLine!.Value);
        }
        else
        {
            LineReader.AppendAll(output, source, target.RelativePath);
        }

        return output.Build().TrimEnd();
    }

    private async Task<string> ReadKeysAsync(GuardedPath target, CancellationToken ct)
    {
        var source = await LoadAsync(target, ct).ConfigureAwait(false);
        string keys;
        try
        {
            keys = SettingsKeyView.Render(target.RelativePath, source.Text.ToString());
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"'{target.RelativePath}': {ex.Message}");
        }

        var output = new OutputBudget(pipeline.MaxOutputChars);
        output.TryAppendLine($"// {target.RelativePath} - values are hidden: this is a settings file, so only its keys are shown (no line numbers).");
        foreach (var line in keys.Split('\n'))
        {
            if (!output.TryAppendLine(line.TrimEnd('\r')))
            {
                break;
            }
        }

        return output.Build().TrimEnd();
    }

    // Each file's own section names its path and counts, so a batch adds only how many files it holds and which could not be read.
    private static void AppendBatchHeader(OutputBudget output, int fileCount, List<string> warnings)
    {
        output.TryAppendLine(fileCount == 1 ? "# Outline of 1 file" : $"# Outline of {fileCount} files");
        if (warnings.Count > 0)
        {
            output.TryAppendLine("⚠️ **Not analyzed:**");
            foreach (var warning in warnings)
            {
                output.TryAppendLine($"- {warning}");
            }
        }

        output.TryAppendLine();
    }

    private static bool TypeMatches(CodeTypeEntry type, string wanted) =>
        string.Equals(type.Name, wanted, StringComparison.OrdinalIgnoreCase)
        || string.Equals(type.FullName, wanted, StringComparison.OrdinalIgnoreCase);

    /// <summary>A Python class is created through <c>__init__</c>, so that name also reaches the constructor, which the index names after its class.</summary>
    private static bool IsConstructorAlias(CodeMemberEntry member, string name) =>
        member.Kind == CodeMemberKind.Constructor && string.Equals(name, "__init__", StringComparison.Ordinal);

    private static List<string> SplitList(string? value, string parameter, int max)
    {
        var items = (value ?? string.Empty)
            .Split(ListSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (items.Count == 0)
        {
            throw new ArgumentException($"{parameter} is required.");
        }

        return items.Count <= max
            ? items
            : throw new ArgumentException($"{parameter} accepts at most {max} comma-separated entries per call.");
    }

    private async Task<(CodeFileIndex File, bool Truncated)> ParseAsync(Workspace workspace, string? relativePath, CancellationToken ct)
    {
        var target = guard.Resolve(workspace, relativePath);
        var indexer = languages.For(target.RelativePath);

        if (!File.Exists(target.AbsolutePath))
        {
            throw new ArgumentException($"File not found: {target.RelativePath}. Use code_skeleton or code_folder_files to find it.");
        }

        var result = await indexer.IndexFileAsync(target.AbsolutePath, target.RelativePath, null, ct).ConfigureAwait(false);
        return result.Outcome switch
        {
            SyntaxIndexOutcome.Indexed => (result.File!, result.Truncated),
            SyntaxIndexOutcome.TooLarge => throw new ArgumentException(Waymark.Core.Code.EmbeddedFormats.IsNotebook(target.RelativePath)
                ? $"'{target.RelativePath}' is a notebook too large to read, almost always because of its outputs. Clear its outputs in Jupyter or VS Code to read it here."
                : $"'{target.RelativePath}' is too large to analyze. Read a range of it with code_read."),
            SyntaxIndexOutcome.NotText => throw new ArgumentException($"'{target.RelativePath}' looks binary and cannot be analyzed."),
            SyntaxIndexOutcome.Unavailable => throw new ArgumentException(
                $"'{target.RelativePath}' cannot be analyzed on this computer: the {CodeLanguages.DisplayName(indexer.Language)} parser did not load. Use code_read."),
            _ => throw new InvalidOperationException("The indexer returned an unexpected outcome."),
        };
    }

    // The parsed line numbers are only valid for the exact bytes that were parsed, so a file edited in between is refused.
    private async Task<LoadedText> LoadMatchingAsync(Workspace workspace, CodeFileIndex file, CancellationToken ct)
    {
        var target = guard.Resolve(workspace, file.Stamp.RelativePath);
        var source = await LoadAsync(target, ct).ConfigureAwait(false);
        return string.Equals(source.Hash, file.Stamp.Hash, StringComparison.Ordinal)
            ? source
            : throw new InvalidOperationException($"'{file.Stamp.RelativePath}' changed while it was being read. Try again.");
    }

    private async Task<LoadedText> LoadAsync(GuardedPath target, CancellationToken ct)
    {
        if (!File.Exists(target.AbsolutePath))
        {
            throw new ArgumentException($"File not found: {target.RelativePath}. Use code_skeleton or code_folder_files to find it.");
        }

        try
        {
            return await LoadedText.LoadAsync(target.AbsolutePath, options.MaxReadBytes, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            throw new ArgumentException($"'{target.RelativePath}': {ex.Message}");
        }
    }

    private bool IsOverReadLimit(string absolutePath)
    {
        if (Waymark.Core.Code.EmbeddedFormats.IsNotebook(absolutePath))
        {
            return false;
        }

        try
        {
            var file = new FileInfo(absolutePath);
            return file.Exists && file.Length > options.MaxReadBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// A whole read of a code file over the large-file limit (the ⚠️ mark of code_skeleton) is answered with the file's outline, all members
    /// with their line ranges, and one line on how to read more: the members a task needs cost a fraction of the file. False leaves the plain
    /// read to answer: another kind of file, a notebook, a small file, a file with nothing to outline, or one the parser cannot read.
    /// </summary>
    private async Task<bool> TryAppendOutlineAsync(Workspace workspace, GuardedPath target, OutputBudget output, CancellationToken ct)
    {
        if (!languages.Handles(target.RelativePath) || Waymark.Core.Code.EmbeddedFormats.IsNotebook(target.RelativePath))
        {
            return false;
        }

        long size;
        try
        {
            var info = new FileInfo(target.AbsolutePath);
            if (!info.Exists || info.Length <= skeleton.LargeFileBytes)
            {
                return false;
            }

            size = info.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        CodeFileIndex file;
        bool truncated;
        try
        {
            (file, truncated) = await ParseAsync(workspace, target.RelativePath, ct).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            // Too large, binary or no parser on this computer: the plain read works, or says what is wrong.
            return false;
        }

        if (file.Types.Count == 0 && file.Members.Count == 0)
        {
            return false;
        }

        output.TryAppendLine(OutlineInsteadNote(size, skeleton.LargeFileBytes));
        output.TryAppendLine();
        OutlineRenderer.Render(output, file, includePrivate: OutlineInsteadShowsPrivate, truncated);
        return true;
    }

    /// <summary>The outline that stands in for a whole read lists private members too: the reader asked for everything, so every member must be reachable by name.</summary>
    internal const bool OutlineInsteadShowsPrivate = true;

    internal static string OutlineInsteadNote(long sizeBytes, int limitBytes) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"_Outline, not the text: this code file is {sizeBytes / 1024.0:0.#} KB (over {limitBytes / 1024.0:0.#} KB). Read members with code_method, a region with startLine + endLine, or all of it with whole: true._");
}
