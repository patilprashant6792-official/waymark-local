using System.Text;
using System.Text.RegularExpressions;
using TreeSitter;

namespace Waymark.Languages.Java;

/// <summary>Finds the Javadoc of a declaration and reduces it to its first sentence.</summary>
internal static partial class JavadocReader
{
    /// <summary>
    /// The doc comment written right before <paramref name="declaration"/>: a <c>/** */</c> block comment, or a run of adjacent <c>///</c> line
    /// comments (Markdown doc comments) that ends on the line above it. Null when there is none.
    /// </summary>
    public static string? For(Node declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var previous = declaration.PreviousSibling;
        if (previous is null)
        {
            return null;
        }

        if (previous.Type == "block_comment")
        {
            var text = previous.Text;
            return text.StartsWith("/**", StringComparison.Ordinal) && !text.StartsWith("/**/", StringComparison.Ordinal) ? text : null;
        }

        if (previous.Type != "line_comment" || !IsMarkdownDoc(previous))
        {
            return null;
        }

        var lines = new List<string>();
        var expectedRow = declaration.StartPosition.Row - 1;
        Node? current = previous;
        while (current is not null && current.Type == "line_comment" && IsMarkdownDoc(current) && current.StartPosition.Row == expectedRow)
        {
            lines.Add(current.Text);
            expectedRow--;
            current = current.PreviousSibling;
        }

        if (lines.Count == 0)
        {
            return null;
        }

        lines.Reverse();
        return string.Join('\n', lines);
    }

    /// <summary>
    /// The first sentence of a doc comment: comment marks and leading <c>*</c> stripped, block tags (<c>@param</c> ...) and what follows dropped,
    /// inline tags reduced to their text, HTML tags dropped, the three common entities decoded, white space collapsed. Null when nothing is left.
    /// </summary>
    public static string? Summary(string? commentText, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(commentText))
        {
            return null;
        }

        var body = new StringBuilder();
        var markdown = commentText.TrimStart().StartsWith("///", StringComparison.Ordinal);
        var text = commentText.Trim();
        if (!markdown)
        {
            if (text.StartsWith("/**", StringComparison.Ordinal))
            {
                text = text[3..];
            }

            if (text.EndsWith("*/", StringComparison.Ordinal))
            {
                text = text[..^2];
            }
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (markdown)
            {
                line = line.StartsWith("///", StringComparison.Ordinal) ? line[3..].Trim() : line;
            }
            else
            {
                line = line.TrimStart('*').Trim();
            }

            if (line.StartsWith('@'))
            {
                break;
            }

            body.Append(line).Append(' ');
        }

        var result = body.ToString();
        try
        {
            result = LinkTag().Replace(result, match =>
            {
                var label = match.Groups["label"].Value.Trim();
                if (label.Length > 0)
                {
                    return label;
                }

                var target = match.Groups["target"].Value.Replace('#', '.');
                return target.TrimStart('.');
            });
            result = InheritDocTag().Replace(result, string.Empty);
            result = InlineTag().Replace(result, match => match.Groups["text"].Value);
            result = HtmlTag().Replace(result, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological comment keeps its raw text; it is still cut to one sentence and capped below.
        }

        result = result
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
        result = JavaText.Squash(result, int.MaxValue);
        var end = FirstSentenceEnd(result);
        if (end > 0)
        {
            result = result[..end];
        }

        result = JavaText.Squash(result, maxChars);
        return result.Length == 0 ? null : result;
    }

    private static bool IsMarkdownDoc(Node comment) => comment.Text.StartsWith("///", StringComparison.Ordinal);

    /// <summary>The length up to and including the first full stop that is followed by white space or the end; 0 when there is none.</summary>
    private static int FirstSentenceEnd(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '.' && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1])))
            {
                return i + 1;
            }
        }

        return 0;
    }

    [GeneratedRegex(@"\{@(?:link|linkplain)\s+(?<target>[^\s}]+)(?:\s+(?<label>[^}]*))?\}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex LinkTag();

    [GeneratedRegex(@"\{@inheritDoc\s*\}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex InheritDocTag();

    [GeneratedRegex(@"\{@[a-zA-Z]+\s*(?<text>[^}]*)\}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex InlineTag();

    [GeneratedRegex(@"</?[a-zA-Z][^>]*>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex HtmlTag();
}
