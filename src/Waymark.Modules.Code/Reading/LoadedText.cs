using System.Security.Cryptography;
using Microsoft.CodeAnalysis.Text;
using Waymark.Core.Code;
using Waymark.Core.Code.Notebooks;

namespace Waymark.Modules.Code.Reading;

/// <summary>
/// One file read as text. Lines are split exactly as the indexer splits them, so line numbers agree with the index. A Jupyter notebook is read as its
/// view (<see cref="NotebookView"/>): the decoded cells in the lines of the file, never its JSON, outputs included.
/// </summary>
internal sealed class LoadedText
{
    private LoadedText(SourceText text, string hash, int lineCount, bool isNotebookView)
    {
        Text = text;
        Hash = hash;
        LineCount = lineCount;
        IsNotebookView = isNotebookView;
    }

    public SourceText Text { get; }

    /// <summary>SHA-256 of the bytes read, lower-case hex; equals the hash the indexer stores.</summary>
    public string Hash { get; }

    public int LineCount { get; }

    /// <summary>True when <see cref="Text"/> is the view of a notebook rather than the bytes of the file.</summary>
    public bool IsNotebookView { get; }

    /// <summary>The line without its line break; <paramref name="number"/> is 1-based and must be at most <see cref="LineCount"/>.</summary>
    public string Line(int number) => Text.Lines[number - 1].ToString();

    /// <param name="maxBytes">The size limit; a notebook may be up to <see cref="NotebookView.MaxBytes"/>, because its outputs are not shown.</param>
    /// <exception cref="InvalidDataException">The file is bigger than the limit or looks binary.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static async Task<LoadedText> LoadAsync(string absolutePath, int maxBytes, CancellationToken ct)
    {
        var notebook = EmbeddedFormats.IsNotebook(absolutePath);
        var limit = notebook ? Math.Max(maxBytes, NotebookView.MaxBytes) : maxBytes;
        byte[] content;
        await using (var stream = new FileStream(
            absolutePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (stream.Length > limit)
            {
                // A notebook is read whole (its cells are found in its JSON), so a range does not help; its size is almost always outputs.
                throw new InvalidDataException(notebook
                    ? $"The notebook is larger than {limit} bytes, almost always because of its outputs. Clear its outputs in Jupyter or VS Code to read it here."
                    : $"The file is larger than {limit} bytes. Read a range of it (startLine and endLine) or the lines that hold a word (query): both stream the file.");
            }

            content = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(content, ct).ConfigureAwait(false);
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        if (notebook && NotebookView.TryParse(content) is { IsAligned: true } view)
        {
            // The view keeps one line per line of the file, so its count is the file's; a last empty line is still a line here.
            return new LoadedText(SourceText.From(view.Text), hash, view.Lines.Count, isNotebookView: true);
        }

        if (notebook && content.Length > maxBytes)
        {
            // A notebook that cannot be shown as cells is shown as JSON, outputs included, so the ordinary limit applies to it.
            throw new InvalidDataException($"The notebook is larger than {maxBytes} bytes and cannot be shown as cells; open it in Jupyter.");
        }

        SourceText text;
        try
        {
            text = SourceText.From(content, content.Length, encoding: null, checksumAlgorithm: SourceHashAlgorithm.Sha256, throwIfBinaryDetected: true);
        }
        catch (InvalidDataException)
        {
            throw new InvalidDataException("The file looks binary and cannot be shown as text.");
        }

        return new LoadedText(text, hash, Indexing.SourceLines.Count(text), isNotebookView: false);
    }
}
