using System.Text;
using Waymark.Core.Tools;

namespace Waymark.Modules.Code.Reading;

/// <summary>
/// code_read's range and query modes for a text file over the whole-file limit (lab finding N13: a 3 MB generated Java file could not be read at
/// all). The file is streamed line by line, never loaded whole; the output looks exactly like <see cref="LineReader"/>'s. A range read stops at its
/// last line, so reading the top of a huge file is cheap; a query reads to the end, up to <see cref="MaxStreamBytes"/>.
/// </summary>
internal static class LargeFileReader
{
    /// <summary>The largest file streamed: beyond it even a stream takes too long for one tool call.</summary>
    public const long MaxStreamBytes = 64L * 1024 * 1024;

    private const int BinaryProbeBytes = 8000;

    /// <exception cref="InvalidDataException">The file is over <see cref="MaxStreamBytes"/> or looks binary.</exception>
    public static async Task AppendRangeAsync(OutputBudget output, string absolutePath, string path, int start, int end, CancellationToken ct)
    {
        if (start < 1 || end < 1)
        {
            throw new ArgumentException("'startLine' and 'endLine' must be >= 1.");
        }

        if (start > end)
        {
            throw new ArgumentException($"'startLine' ({start}) must be <= 'endLine' ({end}).");
        }

        using var reader = Open(absolutePath);
        var lines = new List<string>();
        var number = 0;
        while (number < end && await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            number++;
            if (number >= start)
            {
                lines.Add($"{number,4} | {line}");
            }
        }

        if (lines.Count == 0)
        {
            throw new ArgumentException($"'startLine' ({start}) exceeds the file length ({number} lines).");
        }

        var more = reader.Peek() >= 0;
        output.TryAppendLine($"// Lines {start}-{number} of {(more ? "more than " + number : number.ToString(System.Globalization.CultureInfo.InvariantCulture))} - {path} (a large file, read as a stream)");
        foreach (var line in lines)
        {
            if (!output.TryAppendLine(line))
            {
                return;
            }
        }
    }

    /// <exception cref="InvalidDataException">The file is over <see cref="MaxStreamBytes"/> or looks binary.</exception>
    public static async Task AppendMatchesAsync(OutputBudget output, string absolutePath, string path, string query, int maxMatches, CancellationToken ct)
    {
        using var reader = Open(absolutePath);
        var lines = new List<string>();
        var total = 0;
        var number = 0;
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            number++;
            if (!line.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            total++;
            if (lines.Count < maxMatches)
            {
                lines.Add($"{number,4} | {line}");
            }
        }

        if (total == 0)
        {
            output.TryAppendLine($"No lines found matching '{query}' in {path} ({number} lines searched).");
            return;
        }

        output.TryAppendLine($"// {total} match(es) for '{query}' in {path}");
        foreach (var line in lines)
        {
            output.TryAppendLine(line);
        }

        if (total > lines.Count)
        {
            output.TryAppendLine($"// Showing the first {lines.Count} matches. Use a more specific query.");
        }
    }

    private static StreamReader Open(string absolutePath)
    {
        var stream = new FileStream(absolutePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        try
        {
            if (stream.Length > MaxStreamBytes)
            {
                throw new InvalidDataException($"The file is larger than {MaxStreamBytes} bytes, too large to read even as a stream. Search it with code_grep or open it in an editor.");
            }

            var probe = new byte[(int)Math.Min(BinaryProbeBytes, stream.Length)];
            stream.ReadExactly(probe);
            if (Array.IndexOf(probe, (byte)0) >= 0)
            {
                throw new InvalidDataException("The file looks binary and cannot be shown as text.");
            }

            stream.Position = 0;
            return new StreamReader(stream, new UTF8Encoding(false, false), detectEncodingFromByteOrderMarks: true);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
