using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Waymark.Core.Code;
using Waymark.Core.Text;

namespace Waymark.Languages.Java;

/// <summary>
/// Tree-sitter indexer for <c>.java</c> files: syntax only, nothing is compiled or run, and a file that does not parse still gives what could be read
/// (tree-sitter keeps going after an error). Members that exist only after compilation (records, enums, Lombok) are added after the body words are
/// taken, so they carry none.
/// </summary>
public sealed class JavaIndexer(CodeIndexLimits limits, ILogger<JavaIndexer> logger) : ILanguageIndexer
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".java" };

    private static readonly char[] LineBreaks = ['\r', '\u0085', '\u2028', '\u2029'];

    private int _reportedUnavailable;

    public CodeLanguage Language => CodeLanguage.Java;

    public IReadOnlySet<string> Extensions => SupportedExtensions;

    public Task<SyntaxIndexResult> IndexFileAsync(string absolutePath, string relativePath, string? knownHash, CancellationToken ct) =>
        IndexFileAsync(absolutePath, relativePath, knownHash, null, ct);

    public async Task<SyntaxIndexResult> IndexFileAsync(string absolutePath, string relativePath, string? knownHash, DateTimeOffset? modifiedUtc, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var modified = modifiedUtc ?? new DateTimeOffset(File.GetLastWriteTimeUtc(absolutePath), TimeSpan.Zero);
        byte[] content;
        await using (var stream = new FileStream(
            absolutePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (stream.Length > limits.MaxFileBytes)
            {
                return new SyntaxIndexResult(SyntaxIndexOutcome.TooLarge, null, false);
            }

            content = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(content, ct).ConfigureAwait(false);
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        if (string.Equals(hash, knownHash, StringComparison.OrdinalIgnoreCase))
        {
            return new SyntaxIndexResult(SyntaxIndexOutcome.Unchanged, null, false);
        }

        if (!TryDecode(content, out var decoded))
        {
            return new SyntaxIndexResult(SyntaxIndexOutcome.NotText, null, false);
        }

        // Every line break Roslyn's SourceText knows becomes \n, so the rows tree-sitter counts are the lines the readers show.
        var text = JavaUnicodeEscapes.DecodeIdentifierEscapes(NormalizeLineBreaks(decoded));
        var lineCount = CountLines(text);
        JavaExtraction extraction;
        try
        {
            extraction = Parse(text, relativePath, lineCount, ct);
        }
        catch (GrammarUnavailableException ex)
        {
            if (Interlocked.Exchange(ref _reportedUnavailable, 1) == 0)
            {
                logger.LogWarning(ex, "Java files cannot be indexed on this computer: the tree-sitter library did not load. Other languages are not affected.");
            }

            return new SyntaxIndexResult(SyntaxIndexOutcome.Unavailable, null, false);
        }

        var stamp = new CodeFileStamp(relativePath, hash, content.Length, modified);
        var file = new CodeFileIndex(
            stamp,
            lineCount,
            JavaFileClassifier.Classify(relativePath, extraction.Imports, extraction.Types, extraction.Members),
            extraction.Imports,
            extraction.Types,
            extraction.Members,
            extraction.CallSites,
            CodeLanguage.Java,
            extraction.PackageNotice);
        file = MemberTerms.Annotate(file, text, limits);

        // Generated members are appended after the body words are taken: their lines are those of the field or header that produces them, whose words
        // are not theirs. The generated types follow the declared ones, which is the order their members' type index already counts.
        if (extraction.GeneratedTypes.Count > 0 || extraction.GeneratedMembers.Count > 0)
        {
            file = file with
            {
                Types = [.. file.Types, .. extraction.GeneratedTypes],
                Members = [.. file.Members, .. extraction.GeneratedMembers],
            };
        }

        return new SyntaxIndexResult(SyntaxIndexOutcome.Indexed, file, extraction.Truncated);
    }

    private JavaExtraction Parse(string text, string relativePath, int lineCount, CancellationToken ct)
    {
        using var lease = JavaGrammar.RentParser();
        using var tree = lease.Parser.Parse(text) ?? throw new InvalidDataException("The parser returned no tree.");
        return new JavaExtractor(relativePath, lineCount, limits, ct).Extract(tree.RootNode);
    }

    /// <summary>
    /// UTF-8 (with or without a byte order mark) or UTF-16 with a mark. A file with NUL bytes and no UTF-16 mark is binary. A file that is not valid
    /// UTF-8 and has no mark is read as ISO-8859-1, the other encoding javac sources are commonly kept in, so <c>caf\xE9()</c> is indexed as
    /// <c>café()</c> instead of losing its last letter (N14), as the readers show it.
    /// </summary>
    internal static bool TryDecode(byte[] content, out string text)
    {
        text = string.Empty;
        var utf16 = content.Length >= 2 && ((content[0] == 0xFF && content[1] == 0xFE) || (content[0] == 0xFE && content[1] == 0xFF));
        if (!utf16 && Array.IndexOf(content, (byte)0) >= 0)
        {
            return false;
        }

        var utf8Bom = content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF;
        if (!utf16 && !utf8Bom)
        {
            try
            {
                text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content);
                return true;
            }
            catch (DecoderFallbackException)
            {
                text = Encoding.Latin1.GetString(content);
                return true;
            }
        }

        using var reader = new StreamReader(new MemoryStream(content, writable: false), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        text = reader.ReadToEnd();
        return true;
    }

    private static string NormalizeLineBreaks(string text)
    {
        if (text.IndexOfAny(LineBreaks) < 0)
        {
            return text;
        }

        return text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace('\u0085', '\n')
            .Replace('\u2028', '\n')
            .Replace('\u2029', '\n');
    }

    /// <summary>Lines as an editor shows them: a final line break does not start another line, an empty file has none.</summary>
    private static int CountLines(string text)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        var lines = 1;
        foreach (var c in text)
        {
            if (c == '\n')
            {
                lines++;
            }
        }

        return text[^1] == '\n' ? lines - 1 : lines;
    }
}
