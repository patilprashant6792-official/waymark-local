using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Waymark.Core.Code;
using Waymark.Core.Text;
using Waymark.Modules.Code.Indexing;

namespace Waymark.Modules.Code.Razor;

/// <summary>
/// Indexes .razor components and .cshtml views as the C# class Razor generates from them: the class named after the file with its directives
/// (route, injected services, base type), the members of <c>@code</c> and <c>@functions</c>, and one render member per markup region whose calls are
/// the handlers and expressions of the markup. Syntax only, never compiled (see <see cref="RazorProjector"/>).
/// </summary>
public sealed class RazorIndexer(CodeIndexOptions options, ILogger<RazorIndexer> logger) : ILanguageIndexer
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase) { EmbeddedFormats.Razor, EmbeddedFormats.Cshtml };

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest, DocumentationMode.Parse, SourceCodeKind.Regular);

    public CodeLanguage Language => CodeLanguage.CSharp;

    public IReadOnlySet<string> Extensions => SupportedExtensions;

    public Task<SyntaxIndexResult> IndexFileAsync(string absolutePath, string relativePath, string? knownHash, CancellationToken ct) =>
        IndexFileAsync(absolutePath, relativePath, knownHash, null, ct);

    public async Task<SyntaxIndexResult> IndexFileAsync(string absolutePath, string relativePath, string? knownHash, DateTimeOffset? modifiedUtc, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var read = await SourceFileReader.ReadAsync(absolutePath, options.MaxFileBytes, knownHash, modifiedUtc, ct).ConfigureAwait(false);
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
        if (lineCount == 0)
        {
            return new SyntaxIndexResult(SyntaxIndexOutcome.Indexed, Empty(stamp, notice), false);
        }

        RazorProjection projection;
        try
        {
            projection = RazorProjector.Project(text, relativePath, includeMarkup: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A markup construct the projector does not handle must not cost the file its members: read the code blocks only.
            logger.LogWarning(ex, "The markup of {Path} could not be read; only its code blocks are indexed", relativePath);
            projection = RazorProjector.Project(text, relativePath, includeMarkup: false);
        }

        var namespaceName = projection.Namespace ?? ProjectNamespace(absolutePath, relativePath);
        var sourceText = SourceText.From(projection.ParseText);
        var tree = CSharpSyntaxTree.ParseText(sourceText, ParseOptions, relativePath, ct);
        var extraction = new SyntaxExtractor(sourceText, options, ct).Extract(tree.GetCompilationUnitRoot(ct));
        var types = PatchTypes(extraction.Types, projection, namespaceName, lineCount);
        var members = extraction.Members.Where(member => member.EndLine <= lineCount).ToList();
        var calls = extraction.CallSites.Where(call => call.Line <= lineCount).ToList();
        var classification = projection.IsImports
            ? CodeFileClassification.Configuration
            : projection.IsPage ? CodeFileClassification.Page : projection.IsView ? CodeFileClassification.View : CodeFileClassification.Component;
        if (projection.MarkupDropped)
        {
            notice += " Some markup could not be read as C# and is not in the render member; read it with code_read.";
        }

        var file = new CodeFileIndex(stamp, lineCount, classification, projection.Usings, types, members, calls, CodeLanguage.CSharp, notice);
        file = MemberTerms.Annotate(file, projection.TermsText, options.Limits);
        return new SyntaxIndexResult(SyntaxIndexOutcome.Indexed, file, extraction.Truncated);
    }

    private static CodeFileIndex Empty(CodeFileStamp stamp, string? notice) =>
        new(stamp, 0, CodeFileClassification.Source, [], [], [], [], CodeLanguage.CSharp, notice);

    /// <summary>The generated class carries what the directives say; nested classes of @code blocks get the namespace too.</summary>
    private static List<CodeTypeEntry> PatchTypes(IReadOnlyList<CodeTypeEntry> types, RazorProjection projection, string? namespaceName, int lineCount)
    {
        var result = new List<CodeTypeEntry>(types.Count);
        var prefix = string.IsNullOrEmpty(namespaceName) ? string.Empty : namespaceName + ".";
        foreach (var type in types)
        {
            if (projection.HasClass && type.StartLine == 1 && type.Name == projection.ClassName && !type.FullName.Contains('.'))
            {
                result.Add(type with
                {
                    FullName = prefix + type.Name,
                    Namespace = string.IsNullOrEmpty(namespaceName) ? null : namespaceName,
                    BaseList = projection.Bases.Count == 0 ? null : DeclarationText.Squash(string.Join(", ", projection.Bases), DeclarationText.MaxSignatureChars),
                    Modifiers = "public partial",
                    Attributes = projection.Attributes.Count == 0
                        ? null
                        : string.Join('\n', projection.Attributes.Select(attribute => DeclarationText.Squash(attribute, DeclarationText.MaxAttributeChars))),
                    EndLine = lineCount,
                });
            }
            else
            {
                result.Add(type with
                {
                    FullName = prefix + type.FullName,
                    Namespace = string.IsNullOrEmpty(namespaceName) ? type.Namespace : namespaceName,
                });
            }
        }

        return result;
    }

    /// <summary>
    /// The namespace Razor gives a file without @namespace: the project's root namespace (the name of the nearest .csproj, best effort: a RootNamespace
    /// property is not read) followed by the folders below it. Never looks above the workspace.
    /// </summary>
    internal static string? ProjectNamespace(string absolutePath, string relativePath)
    {
        var folders = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).SkipLast(1).ToList();
        try
        {
            var directory = Path.GetDirectoryName(absolutePath);
            for (var up = 0; up <= folders.Count && directory is not null; up++)
            {
                var project = Directory.EnumerateFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).FirstOrDefault();
                if (project is not null)
                {
                    var parts = new List<string> { Path.GetFileNameWithoutExtension(project) };
                    parts.AddRange(folders.Skip(folders.Count - up));
                    return string.Join('.', parts.Select(Identifier));
                }

                directory = Path.GetDirectoryName(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder names below are still a usable namespace.
        }

        return folders.Count == 0 ? null : string.Join('.', folders.Select(Identifier));
    }

    private static string Identifier(string part)
    {
        var pieces = part.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(piece => new string(piece.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray()))
            .Select(piece => piece.Length > 0 && char.IsDigit(piece[0]) ? "_" + piece : piece);
        return string.Join('.', pieces);
    }
}
