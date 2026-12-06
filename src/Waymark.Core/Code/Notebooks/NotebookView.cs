using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Waymark.Core.Code.Notebooks;

public enum NotebookCellKind
{
    Code,
    Markdown,
    Raw,
}

/// <summary>
/// One cell of a notebook as the view shows it. Lines are lines of the notebook file (1-based); <see cref="Source"/> holds the cell's lines without
/// their line breaks. <see cref="ValueStart"/> and <see cref="ValueEnd"/> are the byte offsets (inclusive, after any byte order mark) of the JSON value
/// of its <c>source</c>: the array from '[' to ']', or the string from quote to quote.
/// </summary>
public sealed record NotebookCell(
    int Number,
    NotebookCellKind Kind,
    int MarkerLine,
    IReadOnlyList<int> SourceLines,
    IReadOnlyList<string> Source,
    int ValueStart,
    int ValueEnd,
    string KeyIndent,
    string? ElementIndent)
{
    public int FirstSourceLine => SourceLines.Count == 0 ? 0 : SourceLines[0];

    public int LastSourceLine => SourceLines.Count == 0 ? 0 : SourceLines[^1];
}

public enum NotebookEditKind
{
    /// <summary>Replace lines StartLine..EndLine with the new lines.</summary>
    Replace,

    /// <summary>Insert the new lines after StartLine.</summary>
    Insert,

    /// <summary>Remove lines StartLine..EndLine.</summary>
    Delete,
}

/// <summary>A line edit on the view of a notebook; line numbers are those of the view before any edit of the call.</summary>
public sealed record NotebookEdit(NotebookEditKind Kind, int StartLine, int EndLine, IReadOnlyList<string> Lines);

/// <summary>A notebook edit that cannot be applied; nothing was changed.</summary>
public sealed class NotebookEditException(string message) : Exception(message);

/// <summary>
/// A Jupyter notebook read as text, the way every Waymark tool shows it. The view has one line per line of the file, so a line number is the same in
/// the view and in the file: a code cell's line holds its code, a markdown or raw cell's line holds <c># </c> and its text, the line of each
/// <c>"source"</c> key holds <c># %% [code] cell 3</c>, and every other line (JSON punctuation, metadata, outputs) is empty. This works for the layout
/// Jupyter, VS Code and Colab write (one source line per JSON line); for any other layout <see cref="IsAligned"/> is false and <see cref="Problem"/>
/// says why, and the notebook is then read as plain JSON and not edited by line.
/// </summary>
public sealed class NotebookView
{
    /// <summary>The largest notebook read: outputs with embedded images make notebooks much larger than source files.</summary>
    public const int MaxBytes = 25_000_000;

    private const string MarkdownPrefix = "# ";

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static readonly JsonSerializerOptions StringOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Cell magics whose body is still Python: only their first line is left out of the parse.
    private static readonly HashSet<string> PythonCellMagics = new(StringComparer.Ordinal) { "time", "timeit", "capture", "prun", "debug" };

    private NotebookView(IReadOnlyList<string> lines, IReadOnlyList<NotebookCell> cells, string? language, string? problem)
    {
        Lines = lines;
        Cells = cells;
        Language = language;
        Problem = problem;
    }

    /// <summary>The view, one entry per line of the file. Empty when <see cref="IsAligned"/> is false.</summary>
    public IReadOnlyList<string> Lines { get; }

    public IReadOnlyList<NotebookCell> Cells { get; }

    /// <summary>The kernel language from the notebook's metadata; null when it does not say.</summary>
    public string? Language { get; }

    /// <summary>Why the notebook cannot be shown as a view; null when it can.</summary>
    public string? Problem { get; }

    public bool IsAligned => Problem is null;

    /// <summary>A Python kernel, or a notebook that names none (most do name one).</summary>
    public bool IsPython => Language is null || Language.StartsWith("python", StringComparison.OrdinalIgnoreCase) || Language.Equals("ipython", StringComparison.OrdinalIgnoreCase);

    /// <summary>The view as one text, lines joined by '\n' with none after the last, so it has exactly <see cref="Lines"/>.Count lines.</summary>
    public string Text => string.Join('\n', Lines);

    /// <summary>
    /// The text the Python parser reads: the code of code cells in their lines, and every other line empty. IPython lines that are not Python
    /// (line magics, shell commands, help requests) are left out, and so is every line of a cell that starts with a non-Python cell magic (%%bash).
    /// </summary>
    public string ParseText()
    {
        var parse = new string[Lines.Count];
        Array.Fill(parse, string.Empty);
        foreach (var cell in Cells.Where(c => c.Kind == NotebookCellKind.Code && c.Source.Count > 0))
        {
            var first = cell.Source[0].TrimStart();
            var skipWholeCell = false;
            var skipFirstLine = false;
            if (first.StartsWith("%%", StringComparison.Ordinal))
            {
                var magic = first[2..].Split(' ', 2)[0];
                skipFirstLine = PythonCellMagics.Contains(magic);
                skipWholeCell = !skipFirstLine;
            }

            for (var i = 0; i < cell.Source.Count; i++)
            {
                if (skipWholeCell || (skipFirstLine && i == 0) || IsIPythonOnly(cell.Source[i]))
                {
                    continue;
                }

                parse[cell.SourceLines[i] - 1] = cell.Source[i];
            }
        }

        return string.Join('\n', parse);
    }

    /// <summary>True when the path names a notebook and the bytes parse as one (aligned or not).</summary>
    public static bool LooksLikeNotebook(ReadOnlySpan<byte> raw) => TryParse(raw) is not null;

    /// <summary>
    /// The notebook JSON in <paramref name="json"/> without its embedded binary payloads: the base64 images, audio, video and PDFs of outputs
    /// and of markdown attachments. Secret scans read this, because base64 looks like a random token; text outputs and everything else stay in.
    /// Returns <paramref name="json"/> unchanged when it is not a notebook.
    /// </summary>
    public static string WithoutBinaryPayloads(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return json;
        }

        if (root is not JsonObject notebook || notebook["cells"] is not JsonArray cells)
        {
            return json;
        }

        foreach (var cell in cells.OfType<JsonObject>())
        {
            if (cell["outputs"] is JsonArray outputs)
            {
                foreach (var output in outputs.OfType<JsonObject>())
                {
                    RemoveBinary(output["data"] as JsonObject);
                }
            }

            if (cell["attachments"] is JsonObject attachments)
            {
                foreach (var attachment in attachments)
                {
                    RemoveBinary(attachment.Value as JsonObject);
                }
            }
        }

        // Relaxed escaping, so a token with '+' or '&' reads the same to the scanner as in the file.
        return notebook.ToJsonString(StringOptions);
    }

    private static void RemoveBinary(JsonObject? bundle)
    {
        if (bundle is null)
        {
            return;
        }

        foreach (var mime in bundle.Select(entry => entry.Key).Where(IsBinaryMime).ToList())
        {
            bundle.Remove(mime);
        }
    }

    private static bool IsBinaryMime(string mime) =>
        (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && !mime.Equals("image/svg+xml", StringComparison.OrdinalIgnoreCase))
        || mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
        || mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
        || mime.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);

    /// <summary>The notebook in <paramref name="raw"/>, or null when the bytes are not a notebook (not JSON, or no cells array).</summary>
    public static NotebookView? TryParse(ReadOnlySpan<byte> raw)
    {
        var bom = raw.StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
        var body = raw[bom..];
        var starts = LineStarts(body);
        var lineCount = body.Length == 0 ? 0 : starts.Length;
        List<RawCell> cells = [];
        string? language = null;
        var sawCells = false;
        try
        {
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 512 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return null;
                }

                if (reader.ValueTextEquals("cells"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.StartArray)
                    {
                        return null;
                    }

                    sawCells = true;
                    ReadCells(ref reader, cells);
                }
                else if (reader.ValueTextEquals("metadata"u8))
                {
                    reader.Read();
                    language = ReadLanguage(ref reader) ?? language;
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return sawCells ? Build(body, starts, lineCount, cells, language) : null;
    }

    /// <summary>
    /// Applies line edits to the cells and returns the new bytes of the notebook. Every edit must stay inside the source lines of one cell (an insert may
    /// also follow the cell's <c># %%</c> line, which inserts at the top of the cell). Markdown and raw lines lose the <c># </c> the view adds. Only the
    /// <c>source</c> arrays change: outputs, metadata and the rest of the JSON keep their bytes.
    /// </summary>
    /// <exception cref="NotebookEditException">An edit reaches outside a cell, edits overlap, or the result would not be a notebook.</exception>
    public byte[] ApplyEdits(byte[] raw, IReadOnlyList<NotebookEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(edits);
        if (!IsAligned)
        {
            throw new NotebookEditException($"This notebook cannot be edited by line: {Problem}");
        }

        var byCell = new Dictionary<int, List<(int Start, int End, NotebookEdit Edit)>>();
        foreach (var edit in edits)
        {
            var (cell, start, end) = Locate(edit);
            if (!byCell.TryGetValue(cell.Number, out var list))
            {
                list = [];
                byCell[cell.Number] = list;
            }

            list.Add((start, end, edit));
        }

        var bom = raw.AsSpan().StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
        var newline = raw.AsSpan().IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";
        var output = new List<byte>(raw.Length + 256);
        var position = 0;
        foreach (var cell in Cells.Where(c => byCell.ContainsKey(c.Number)).OrderBy(c => c.ValueStart))
        {
            var lines = ApplyToCell(cell, byCell[cell.Number]);
            var valueStart = bom + cell.ValueStart;
            var valueEnd = bom + cell.ValueEnd;
            output.AddRange(raw.AsSpan(position, valueStart - position).ToArray());
            output.AddRange(Encoding.UTF8.GetBytes(SourceArray(cell, lines, newline)));
            position = valueEnd + 1;
        }

        output.AddRange(raw.AsSpan(position).ToArray());
        var result = output.ToArray();
        var check = TryParse(result);
        if (check is null || !check.IsAligned)
        {
            throw new NotebookEditException($"The edit would not leave a notebook that can be read by line ({check?.Problem ?? "not valid JSON"}); nothing was changed.");
        }

        return result;
    }

    private (NotebookCell Cell, int Start, int End) Locate(NotebookEdit edit)
    {
        if (edit.Kind == NotebookEditKind.Insert)
        {
            foreach (var cell in Cells)
            {
                if (cell.MarkerLine == edit.StartLine)
                {
                    return (cell, 0, -1);
                }

                if (cell.SourceLines.Count > 0 && edit.StartLine >= cell.FirstSourceLine && edit.StartLine <= cell.LastSourceLine)
                {
                    var at = edit.StartLine - cell.FirstSourceLine + 1;
                    return (cell, at, at - 1);
                }
            }

            throw new NotebookEditException(string.Create(CultureInfo.InvariantCulture,
                $"Insert after line {edit.StartLine}: in a notebook, insert after a line of a cell or after its '# %%' line."));
        }

        foreach (var cell in Cells)
        {
            if (cell.SourceLines.Count > 0 && edit.StartLine >= cell.FirstSourceLine && edit.EndLine <= cell.LastSourceLine && edit.StartLine <= edit.EndLine)
            {
                return (cell, edit.StartLine - cell.FirstSourceLine, edit.EndLine - cell.FirstSourceLine);
            }
        }

        throw new NotebookEditException(string.Create(CultureInfo.InvariantCulture,
            $"Lines {edit.StartLine}-{edit.EndLine} are not all lines of one cell. In a notebook, edit inside one cell at a time; the '# %%' lines and the empty lines are the notebook's JSON."));
    }

    private static List<string> ApplyToCell(NotebookCell cell, List<(int Start, int End, NotebookEdit Edit)> edits)
    {
        // An insert at index i sits on the point i, so it conflicts with an edit that covers index i (the same rule the line patcher uses).
        var ordered = edits.OrderBy(e => e.Start).ThenBy(e => e.Edit.Kind == NotebookEditKind.Insert ? 0 : 1).ToList();
        for (var i = 0; i < ordered.Count - 1; i++)
        {
            var current = ordered[i];
            var next = ordered[i + 1];
            var currentEnd = current.Edit.Kind == NotebookEditKind.Insert ? current.Start : current.End;
            if (currentEnd >= next.Start && !(current.Edit.Kind == NotebookEditKind.Insert && next.Edit.Kind == NotebookEditKind.Insert && current.Start != next.Start))
            {
                throw new NotebookEditException(string.Create(CultureInfo.InvariantCulture, $"Edits overlap in cell {cell.Number}."));
            }
        }

        var lines = cell.Source.ToList();
        foreach (var (start, end, edit) in Enumerable.Reverse(ordered))
        {
            var added = edit.Lines.Select(line => cell.Kind == NotebookCellKind.Code ? line : StripMarkdownPrefix(line)).ToList();
            switch (edit.Kind)
            {
                case NotebookEditKind.Insert:
                    lines.InsertRange(start, added);
                    break;
                case NotebookEditKind.Delete:
                    lines.RemoveRange(start, end - start + 1);
                    break;
                default:
                    lines.RemoveRange(start, end - start + 1);
                    lines.InsertRange(start, added);
                    break;
            }
        }

        return lines;
    }

    private static string StripMarkdownPrefix(string line)
    {
        if (line.StartsWith(MarkdownPrefix, StringComparison.Ordinal))
        {
            return line[MarkdownPrefix.Length..];
        }

        return line == "#" ? string.Empty : line;
    }

    private static string SourceArray(NotebookCell cell, List<string> lines, string newline)
    {
        if (lines.Count == 0)
        {
            return "[]";
        }

        var indent = cell.ElementIndent ?? cell.KeyIndent + " ";
        var builder = new StringBuilder("[").Append(newline);
        for (var i = 0; i < lines.Count; i++)
        {
            var value = i < lines.Count - 1 ? lines[i] + "\n" : lines[i];
            builder.Append(indent).Append(JsonSerializer.Serialize(value, StringOptions));
            if (i < lines.Count - 1)
            {
                builder.Append(',');
            }

            builder.Append(newline);
        }

        return builder.Append(cell.KeyIndent).Append(']').ToString();
    }

    private static bool IsIPythonOnly(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith('%') || trimmed.StartsWith('!') || (trimmed.Length > 1 && trimmed.EndsWith('?') && !trimmed.StartsWith('#'));
    }

    private sealed record RawElement(int Start, int End, string Value);

    private sealed record RawCell(string? Type, int KeyStart, bool IsArray, int ValueStart, int ValueEnd, List<RawElement> Elements, bool HasSource, bool Malformed);

    private static void ReadCells(ref Utf8JsonReader reader, List<RawCell> cells)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.StartObject)
            {
                cells.Add(ReadCell(ref reader));
            }
            else
            {
                reader.Skip();
            }
        }
    }

    private static RawCell ReadCell(ref Utf8JsonReader reader)
    {
        string? type = null;
        var keyStart = -1;
        var isArray = false;
        var valueStart = -1;
        var valueEnd = -1;
        var malformed = false;
        var hasSource = false;
        List<RawElement> elements = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                reader.Skip();
                continue;
            }

            if (reader.ValueTextEquals("cell_type"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.String)
                {
                    type = reader.GetString();
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("source"u8))
            {
                hasSource = true;
                keyStart = (int)reader.TokenStartIndex;
                reader.Read();
                if (reader.TokenType == JsonTokenType.String)
                {
                    valueStart = (int)reader.TokenStartIndex;
                    valueEnd = (int)reader.BytesConsumed - 1;
                    elements.Add(new RawElement(valueStart, valueEnd, reader.GetString() ?? string.Empty));
                }
                else if (reader.TokenType == JsonTokenType.StartArray)
                {
                    isArray = true;
                    valueStart = (int)reader.TokenStartIndex;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            elements.Add(new RawElement((int)reader.TokenStartIndex, (int)reader.BytesConsumed - 1, reader.GetString() ?? string.Empty));
                        }
                        else
                        {
                            malformed = true;
                            reader.Skip();
                        }
                    }

                    valueEnd = (int)reader.TokenStartIndex;
                }
                else
                {
                    malformed = true;
                    reader.Skip();
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return new RawCell(type, keyStart, isArray, valueStart, valueEnd, elements, hasSource, malformed);
    }

    private static string? ReadLanguage(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

        string? fromKernel = null;
        string? fromInfo = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                reader.Skip();
                continue;
            }

            if (reader.ValueTextEquals("kernelspec"u8))
            {
                reader.Read();
                fromKernel = ReadStringProperty(ref reader, "language"u8);
            }
            else if (reader.ValueTextEquals("language_info"u8))
            {
                reader.Read();
                fromInfo = ReadStringProperty(ref reader, "name"u8);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return fromKernel ?? fromInfo;
    }

    private static string? ReadStringProperty(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

        string? value = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                reader.Skip();
                continue;
            }

            var wanted = reader.ValueTextEquals(name);
            reader.Read();
            if (wanted && reader.TokenType == JsonTokenType.String)
            {
                value = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        return value;
    }

    private static NotebookView Build(ReadOnlySpan<byte> body, int[] starts, int lineCount, List<RawCell> rawCells, string? language)
    {
        var cells = new List<NotebookCell>(rawCells.Count);
        string? problem = null;
        var number = 0;
        foreach (var raw in rawCells)
        {
            number++;
            if (!raw.HasSource)
            {
                continue;
            }

            var kind = raw.Type switch
            {
                "code" => NotebookCellKind.Code,
                "markdown" => NotebookCellKind.Markdown,
                _ => NotebookCellKind.Raw,
            };
            var markerLine = LineOf(starts, raw.KeyStart);
            var sourceLines = new List<int>();
            var source = new List<string>();
            string? elementIndent = null;
            if (raw.Malformed)
            {
                problem ??= Describe(number, "has a source that is not a list of strings");
            }
            else if (!raw.IsArray)
            {
                if (raw.Elements.Count == 1 && raw.Elements[0].Value.Length > 0)
                {
                    problem ??= Describe(number, "keeps its source as one string instead of a list of lines");
                }
            }
            else
            {
                for (var i = 0; i < raw.Elements.Count; i++)
                {
                    var element = raw.Elements[i];
                    var line = LineOf(starts, element.Start);
                    var last = i == raw.Elements.Count - 1;
                    var text = last || !element.Value.EndsWith('\n') ? element.Value : element.Value[..^1];
                    if (line != LineOf(starts, element.End))
                    {
                        problem ??= Describe(number, "has a source line that spans several lines of the file");
                    }
                    else if (line <= markerLine || (sourceLines.Count > 0 && line != sourceLines[^1] + 1))
                    {
                        problem ??= Describe(number, "does not keep one source line per line of the file");
                    }
                    else if ((!last && !element.Value.EndsWith('\n')) || HasLineBreak(text))
                    {
                        problem ??= Describe(number, "has a source entry that is not exactly one line");
                    }

                    sourceLines.Add(line);
                    source.Add(text);
                    elementIndent ??= IndentOf(body, starts, line);
                }
            }

            cells.Add(new NotebookCell(number, kind, markerLine, sourceLines, source, raw.ValueStart, raw.ValueEnd, IndentOf(body, starts, markerLine), elementIndent));
        }

        if (problem is not null)
        {
            return new NotebookView([], cells, language, problem);
        }

        var lines = new string[lineCount];
        Array.Fill(lines, string.Empty);
        foreach (var cell in cells)
        {
            if (cell.MarkerLine >= 1 && cell.MarkerLine <= lineCount)
            {
                lines[cell.MarkerLine - 1] = string.Create(CultureInfo.InvariantCulture, $"# %% [{KindWord(cell.Kind)}] cell {cell.Number}");
            }

            for (var i = 0; i < cell.Source.Count; i++)
            {
                lines[cell.SourceLines[i] - 1] = cell.Kind == NotebookCellKind.Code
                    ? cell.Source[i]
                    : cell.Source[i].Length == 0 ? "#" : MarkdownPrefix + cell.Source[i];
            }
        }

        return new NotebookView(lines, cells, language, null);
    }

    private static string KindWord(NotebookCellKind kind) => kind switch
    {
        NotebookCellKind.Code => "code",
        NotebookCellKind.Markdown => "markdown",
        _ => "raw",
    };

    private static string Describe(int number, string what) => string.Create(CultureInfo.InvariantCulture, $"cell {number} {what}");

    private static bool HasLineBreak(string text) =>
        text.AsSpan().IndexOfAny("\n\r\u0085\u2028\u2029") >= 0;

    /// <summary>
    /// The offset of the first byte of every line, split the way the readers split text (\n, \r\n, \r, NEL, LS, PS). A final line break does not start
    /// another line.
    /// </summary>
    private static int[] LineStarts(ReadOnlySpan<byte> body)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < body.Length; i++)
        {
            var next = -1;
            var b = body[i];
            if (b == (byte)'\n')
            {
                next = i + 1;
            }
            else if (b == (byte)'\r')
            {
                if (i + 1 < body.Length && body[i + 1] == (byte)'\n')
                {
                    i++;
                }

                next = i + 1;
            }
            else if (b == 0xC2 && i + 1 < body.Length && body[i + 1] == 0x85)
            {
                i++;
                next = i + 1;
            }
            else if (b == 0xE2 && i + 2 < body.Length && body[i + 1] == 0x80 && (body[i + 2] == 0xA8 || body[i + 2] == 0xA9))
            {
                i += 2;
                next = i + 1;
            }

            if (next > 0 && next < body.Length)
            {
                starts.Add(next);
            }
        }

        return [.. starts];
    }

    private static int LineOf(int[] starts, int offset)
    {
        if (offset < 0)
        {
            return 0;
        }

        var index = Array.BinarySearch(starts, offset);
        return index >= 0 ? index + 1 : ~index;
    }

    private static string IndentOf(ReadOnlySpan<byte> body, int[] starts, int line)
    {
        if (line < 1 || line > starts.Length)
        {
            return string.Empty;
        }

        var start = starts[line - 1];
        var end = start;
        while (end < body.Length && (body[end] == (byte)' ' || body[end] == (byte)'\t'))
        {
            end++;
        }

        return Encoding.ASCII.GetString(body[start..end]);
    }
}
