using Microsoft.Extensions.Logging;
using Waymark.Core.Code;
using Waymark.Core.Code.Notebooks;
using Waymark.Core.Text;

namespace Waymark.Languages.Python;

/// <summary>
/// Indexes Jupyter notebooks (.ipynb) with the Python parser. The notebook is read as its view (<see cref="NotebookView"/>): the code of its code cells
/// in the lines of the file, so every line number is the one code_read, code_method and file_edit_lines show. The cells run top to bottom in one
/// namespace, which is what a Python module is. Outputs are never read. Notebooks of other kernels, and notebooks not stored one source line per line,
/// are kept in the index without members, with a notice that says why.
/// </summary>
public sealed class NotebookIndexer(CodeIndexLimits limits, ILogger<NotebookIndexer> logger) : ILanguageIndexer
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase) { EmbeddedFormats.Notebook };

    private int _reportedUnavailable;

    public CodeLanguage Language => CodeLanguage.Python;

    public IReadOnlySet<string> Extensions => SupportedExtensions;

    public Task<SyntaxIndexResult> IndexFileAsync(string absolutePath, string relativePath, string? knownHash, CancellationToken ct) =>
        IndexFileAsync(absolutePath, relativePath, knownHash, null, ct);

    public async Task<SyntaxIndexResult> IndexFileAsync(string absolutePath, string relativePath, string? knownHash, DateTimeOffset? modifiedUtc, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        // Outputs (images, tables) make notebooks far larger than their code, so the notebook limit applies, not the source file limit.
        var read = await SourceFileReader.ReadAsync(absolutePath, Math.Max(limits.MaxFileBytes, NotebookView.MaxBytes), knownHash, modifiedUtc, ct).ConfigureAwait(false);
        if (read.Early is { } early)
        {
            return new SyntaxIndexResult(early, null, false);
        }

        var stamp = new CodeFileStamp(relativePath, read.Hash, read.Content.Length, read.ModifiedUtc);
        var view = NotebookView.TryParse(read.Content);
        if (view is null)
        {
            return new SyntaxIndexResult(SyntaxIndexOutcome.NotText, null, false);
        }

        if (!view.IsAligned)
        {
            var rawLines = SourceTextReader.TryDecode(read.Content, out var decoded) ? SourceTextReader.CountLines(SourceTextReader.NormalizeLineBreaks(decoded)) : 0;
            return Empty(stamp, rawLines, $"Jupyter notebook that cannot be read as cells ({view.Problem}); it is read as JSON. Saving it in Jupyter or VS Code writes the usual layout.");
        }

        if (!view.IsPython)
        {
            return Empty(stamp, view.Lines.Count, $"Jupyter notebook with a {view.Language} kernel: its cells are shown, but only Python notebooks are indexed.");
        }

        var lineCount = view.Lines.Count;
        PythonExtraction extraction;
        try
        {
            extraction = Parse(view.ParseText(), PythonModuleNames.FromPath(relativePath), lineCount, ct);
        }
        catch (GrammarUnavailableException ex)
        {
            if (Interlocked.Exchange(ref _reportedUnavailable, 1) == 0)
            {
                logger.LogWarning(ex, "Notebooks cannot be indexed on this computer: the tree-sitter library did not load. Other languages are not affected.");
            }

            return new SyntaxIndexResult(SyntaxIndexOutcome.Unavailable, null, false);
        }

        var file = new CodeFileIndex(
            stamp,
            lineCount,
            CodeFileClassification.Notebook,
            extraction.Imports,
            extraction.Types,
            extraction.Members,
            extraction.CallSites,
            CodeLanguage.Python,
            EmbeddedFormats.Describe(relativePath));
        file = MemberTerms.Annotate(file, view.Text, limits);
        return new SyntaxIndexResult(SyntaxIndexOutcome.Indexed, file, extraction.Truncated);
    }

    private static SyntaxIndexResult Empty(CodeFileStamp stamp, int lineCount, string notice) =>
        new(SyntaxIndexOutcome.Indexed, new CodeFileIndex(stamp, lineCount, CodeFileClassification.Notebook, [], [], [], [], CodeLanguage.Python, notice), false);

    private PythonExtraction Parse(string text, string moduleName, int lineCount, CancellationToken ct)
    {
        using var lease = PythonGrammar.RentParser();
        using var tree = lease.Parser.Parse(text) ?? throw new InvalidDataException("The parser returned no tree.");
        return new PythonExtractor(moduleName, lineCount, limits, ct).Extract(tree.RootNode);
    }
}
