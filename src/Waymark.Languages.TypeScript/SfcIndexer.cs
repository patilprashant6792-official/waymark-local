using Microsoft.Extensions.Logging;
using Waymark.Core.Code;
using Waymark.Core.Text;

namespace Waymark.Languages.TypeScript;

/// <summary>
/// Indexes Vue (.vue) and Svelte (.svelte) single-file components with the TypeScript and JavaScript parser: the declarations of their scripts, and a
/// <c>template</c> member per markup region whose calls are the handlers and expressions of the markup (see <see cref="SfcProjector"/>). Every
/// top-level name of a script is public, because the template uses it. Syntax only; nothing is compiled or run.
/// </summary>
public sealed class SfcIndexer(CodeIndexLimits limits, ILogger<SfcIndexer> logger) : ILanguageIndexer
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase) { EmbeddedFormats.Vue, EmbeddedFormats.Svelte };

    private int _reportedUnavailable;

    /// <summary>A component is stored as TypeScript or JavaScript, after the lang of its scripts.</summary>
    public CodeLanguage Language => CodeLanguage.TypeScript;

    public IReadOnlySet<string> Extensions => SupportedExtensions;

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
        var svelte = relativePath.EndsWith(EmbeddedFormats.Svelte, StringComparison.OrdinalIgnoreCase);
        if (lineCount == 0)
        {
            return new SyntaxIndexResult(SyntaxIndexOutcome.Indexed, new CodeFileIndex(stamp, 0, CodeFileClassification.Component, [], [], [], [], CodeLanguage.JavaScript, notice), false);
        }

        SfcProjection projection;
        TypeScriptExtraction extraction;
        try
        {
            try
            {
                projection = SfcProjector.Project(text, svelte, includeMarkup: true);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or GrammarUnavailableException))
            {
                // A markup construct the projector does not handle must not cost the component its script.
                logger.LogWarning(ex, "The markup of {Path} could not be read; only its scripts are indexed", relativePath);
                projection = SfcProjector.Project(text, svelte, includeMarkup: false);
            }

            extraction = Parse(projection, relativePath, lineCount, ct);
        }
        catch (GrammarUnavailableException ex)
        {
            if (Interlocked.Exchange(ref _reportedUnavailable, 1) == 0)
            {
                logger.LogWarning(ex, "Vue and Svelte components cannot be indexed on this computer: the tree-sitter library did not load. Other languages are not affected.");
            }

            return new SyntaxIndexResult(SyntaxIndexOutcome.Unavailable, null, false);
        }

        var calls = svelte ? extraction.CallSites.Where(call => !IsRune(call)).ToList() : extraction.CallSites.ToList();
        if (projection.MarkupDropped)
        {
            notice += " Some markup could not be read as code and is not in the template member; read it with code_read.";
        }

        var file = new CodeFileIndex(
            stamp,
            lineCount,
            CodeFileClassification.Component,
            extraction.Imports,
            extraction.Types,
            extraction.Members,
            calls,
            projection.IsJavaScript ? CodeLanguage.JavaScript : CodeLanguage.TypeScript,
            notice);
        file = MemberTerms.Annotate(file, projection.TermsText, limits);
        return new SyntaxIndexResult(SyntaxIndexOutcome.Indexed, file, extraction.Truncated);
    }

    private TypeScriptExtraction Parse(SfcProjection projection, string relativePath, int lineCount, CancellationToken ct)
    {
        using var parser = TypeScriptGrammars.CreateParser(projection.Grammar);
        using var tree = parser.Parse(projection.ParseText) ?? throw new InvalidDataException("The parser returned no tree.");
        var extractor = new TypeScriptExtractor(TypeScriptModuleNames.FromPath(relativePath), lineCount, limits, ct)
        {
            SfcComponentName = EmbeddedFormats.ComponentName(relativePath),
        };
        return extractor.Extract(tree.RootNode);
    }

    /// <summary>Svelte 5 runes ($state, $derived, $effect, $props, $derived.by ...) are compiler markers, not calls of the component's code.</summary>
    private static bool IsRune(CodeCallSiteEntry call) =>
        call.CalleeName.StartsWith('$') || (call.Receiver is not null && call.Receiver.StartsWith('$'));
}
