using Microsoft.Extensions.Logging;
using Waymark.Core.Code;
using Waymark.Core.Text;

namespace Waymark.Languages.Java;

/// <summary>
/// Indexes JSP pages and tag files (<c>.jsp</c>, <c>.jspx</c>, <c>.jspf</c>, <c>.tag</c>, <c>.tagx</c>) with the Java parser, through
/// <see cref="JspProjector"/>: page imports, declarations as members of a class named after the file, and the scriptlets and expressions as
/// <c>_jspService</c>. Every line number is a line of the page. Syntax only; nothing is compiled or run.
/// </summary>
public sealed class JspIndexer(CodeIndexLimits limits, ILogger<JspIndexer> logger) : ILanguageIndexer
{
    private int _reportedUnavailable;

    public CodeLanguage Language => CodeLanguage.Java;

    public IReadOnlySet<string> Extensions => EmbeddedFormats.JspExtensions;

    public Task<SyntaxIndexResult> IndexFileAsync(string absolutePath, string relativePath, string? knownHash, CancellationToken ct) =>
        IndexFileAsync(absolutePath, relativePath, knownHash, null, ct);

    public async Task<SyntaxIndexResult> IndexFileAsync(string absolutePath, string relativePath, string? knownHash, DateTimeOffset? modifiedUtc, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var read = await SourceFileReader.ReadAsync(absolutePath, limits.MaxFileBytes, knownHash, modifiedUtc, ct).ConfigureAwait(false);
        if (read.Early is { } early)
        {
            return new SyntaxIndexResult(early, null, false);
        }

        if (!SourceTextReader.TryDecode(read.Content, out var decoded))
        {
            return new SyntaxIndexResult(SyntaxIndexOutcome.NotText, null, false);
        }

        var text = SourceTextReader.NormalizeLineBreaks(decoded);
        var lineCount = SourceTextReader.CountLines(text);
        var stamp = new CodeFileStamp(relativePath, read.Hash, read.Content.Length, read.ModifiedUtc);
        var notice = EmbeddedFormats.Describe(relativePath);
        var projection = JspProjector.Project(text, EmbeddedFormats.ComponentName(relativePath));
        if (lineCount == 0 || !projection.HasCode)
        {
            return new SyntaxIndexResult(
                SyntaxIndexOutcome.Indexed,
                new CodeFileIndex(stamp, lineCount, CodeFileClassification.View, [.. projection.Imports.Select(name => "import " + name)], [], [], [], CodeLanguage.Java, notice),
                false);
        }

        JavaExtraction extraction;
        try
        {
            using var lease = JavaGrammar.RentParser();
            using var tree = lease.Parser.Parse(projection.Text) ?? throw new InvalidDataException("The parser returned no tree.");
            extraction = new JavaExtractor(relativePath, lineCount, limits, ct).Extract(tree.RootNode);
        }
        catch (GrammarUnavailableException ex)
        {
            if (Interlocked.Exchange(ref _reportedUnavailable, 1) == 0)
            {
                logger.LogWarning(ex, "JSP pages cannot be indexed on this computer: the tree-sitter library did not load. Other languages are not affected.");
            }

            return new SyntaxIndexResult(SyntaxIndexOutcome.Unavailable, null, false);
        }

        var file = new CodeFileIndex(
            stamp,
            lineCount,
            CodeFileClassification.View,
            extraction.Imports,
            extraction.Types,
            extraction.Members,
            extraction.CallSites,
            CodeLanguage.Java,
            notice);
        file = MemberTerms.Annotate(file, projection.Text, limits);
        return new SyntaxIndexResult(SyntaxIndexOutcome.Indexed, file, extraction.Truncated);
    }
}
