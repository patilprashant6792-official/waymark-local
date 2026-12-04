using System.Text;
using Microsoft.Extensions.Logging;
using Waymark.Core.Security;

namespace Waymark.Modules.Commands.Execution;

/// <summary>
/// The files that hold a run's stored output: the output file itself and, for a terminal run, its rotated files and line index. Deleting them is
/// shared by the retention clean-up and by the owner deleting history. Only files inside the runs folder are ever deleted, whatever a stored path
/// says, so a damaged or edited database row cannot point the delete elsewhere.
/// </summary>
public static class RunOutputFiles
{
    // A terminal log is cleaned a part at a time (a file may hold 20 MB, and each pattern has a short time limit). A part ends at a line break,
    // and grows while a private key block is open in it, so a key is never cut in two.
    private const int PartChars = 512 * 1024;
    private const int MaxPartChars = 4 * 1024 * 1024;
    private const int ReadChars = 64 * 1024;
    private const string KeyBegin = "-----BEGIN ";
    private const string KeyEnd = "-----END ";
    private const string WorkSuffix = ".hiding";
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Deletes the stored output of one run. A file that is gone is skipped; one that cannot be deleted is logged and left. Returns how many were deleted.</summary>
    public static int Delete(string outputPath, string runsDirectory, int terminalLogFiles, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(runsDirectory);
        ArgumentNullException.ThrowIfNull(logger);
        var root = RootOf(runsDirectory);
        var deleted = 0;
        foreach (var file in TerminalLog.CompanionPaths(outputPath, terminalLogFiles).Prepend(outputPath).Append(outputPath + WorkSuffix))
        {
            if (DeleteInside(file, root, logger))
            {
                deleted++;
            }
        }

        return deleted;
    }

    /// <summary>
    /// Hides recognisable secrets in the stored log of a terminal run that has ended: the log and its rotated files (the line index is only numbers).
    /// The live Console showed the output exactly; what stays on disk until the retention time does not keep the secrets. Every line keeps its
    /// number. A file is replaced only when something was hidden, by writing a copy beside it and moving it over the original, so a reader never sees
    /// half a file. Returns how many secrets were hidden; a file that cannot be read or replaced is logged and left as it was.
    /// </summary>
    public static int HideSecrets(string outputPath, string runsDirectory, int terminalLogFiles, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(runsDirectory);
        ArgumentNullException.ThrowIfNull(logger);
        var root = RootOf(runsDirectory);
        var hidden = 0;
        foreach (var file in TerminalLog.RotatedPaths(outputPath, terminalLogFiles).Prepend(outputPath))
        {
            hidden += HideInside(file, root, logger);
        }

        return hidden;
    }

    private static int HideInside(string file, string runsRoot, ILogger logger)
    {
        var work = file + WorkSuffix;
        try
        {
            if (!Path.GetFullPath(file).StartsWith(runsRoot, Waymark.Core.Platform.PathComparisons.Comparison) || !File.Exists(file))
            {
                return 0;
            }

            var findings = new List<RedactionFinding>();
            using (var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false))
            using (var writer = new StreamWriter(work, append: false, Utf8))
            {
                foreach (var part in Parts(reader))
                {
                    // A part that cannot be fully checked keeps what was hidden so far: the log stays on this computer, and anything read from it
                    // later passes the result guard again.
                    var result = SensitiveDataScanner.Redact(part, new RedactOptions(KeepLineBreaks: true, AllowPartial: true));
                    foreach (var finding in result.Findings)
                    {
                        SensitiveDataScanner.Add(findings, finding.Kind, finding.Count);
                    }

                    writer.Write(result.Text);
                }
            }

            if (findings.Any(f => f.Kind == SensitiveDataScanner.IncompleteKind))
            {
                logger.LogWarning("The stored output '{File}' could not be fully checked for secrets in time; what was found is hidden.", file);
            }

            var count = findings.Where(f => f.Kind != SensitiveDataScanner.IncompleteKind).Sum(f => f.Count);
            if (count == 0)
            {
                File.Delete(work);
                return 0;
            }

            File.Move(work, file, overwrite: true);
            return count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(ex, "Secrets could not be hidden in the stored output '{File}'.", file);
            TryDelete(work);
            return 0;
        }
    }

    // The file read a part at a time, each part ending at a line break (the last one may not), with the exact characters of the file. A part never
    // grows past MaxPartChars, even without a line break or with a key block that does not close.
    private static IEnumerable<string> Parts(TextReader reader)
    {
        var buffer = new StringBuilder();
        var chunk = new char[ReadChars];
        int read;
        while ((read = reader.Read(chunk, 0, chunk.Length)) > 0)
        {
            buffer.Append(chunk, 0, read);
            if (buffer.Length < PartChars)
            {
                continue;
            }

            var text = buffer.ToString();
            var cut = text.LastIndexOf('\n') + 1;
            if (text.Length < MaxPartChars && (cut == 0 || KeyOpenBefore(text, cut)))
            {
                continue;
            }

            cut = cut == 0 ? text.Length : cut;

            yield return text[..cut];
            buffer.Clear().Append(text, cut, text.Length - cut);
        }

        if (buffer.Length > 0)
        {
            yield return buffer.ToString();
        }
    }

    private static bool KeyOpenBefore(string text, int end)
    {
        var begin = text.LastIndexOf(KeyBegin, end - 1, end, StringComparison.Ordinal);
        return begin >= 0 && text.IndexOf(KeyEnd, begin, end - begin, StringComparison.Ordinal) < 0;
    }

    private static string RootOf(string runsDirectory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(runsDirectory)) + Path.DirectorySeparatorChar;

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A copy left behind is deleted with the run's other files.
        }
    }

    private static bool DeleteInside(string file, string runsRoot, ILogger logger)
    {
        try
        {
            var comparison = Waymark.Core.Platform.PathComparisons.Comparison;
            if (!Path.GetFullPath(file).StartsWith(runsRoot, comparison) || !File.Exists(file))
            {
                return false;
            }

            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning(ex, "The stored output '{File}' could not be deleted.", file);
            return false;
        }
    }
}
