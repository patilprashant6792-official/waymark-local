namespace Waymark.Core.Commands;

/// <summary>The short form of a command line Waymark built, for a reader who asked for the action and does not need its options.</summary>
public static class CommandWords
{
    private const int MaxWords = 5;

    /// <summary>
    /// The words of a command that say what it does, without its options and with paths by their last part:
    /// "git --no-pager -c core.fsmonitor=false diff --stat -- src/Waymark.Host/Ui" → "git diff Ui",
    /// "dotnet build --no-incremental /Users/me/x/Waymark.Core.csproj -v minimal" → "dotnet build Waymark.Core.csproj".
    /// Empty when the first line holds nothing but options.
    /// </summary>
    public static string Gist(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var firstLine = commandLine.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        var words = new List<string>();
        var skipNext = false;
        foreach (var raw in firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim('"', '\'');
            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            if (token.StartsWith('-'))
            {
                // "-v minimal", "-c key=value": a one-letter option takes the next word as its value.
                skipNext = token.Length == 2 && char.IsAsciiLetter(token[1]);
                continue;
            }

            if (token.Length == 0 || token.Contains('=', StringComparison.Ordinal))
            {
                continue;
            }

            var trimmed = token.TrimEnd('/', '\\');
            var cut = trimmed.LastIndexOfAny(['/', '\\']);
            words.Add(cut >= 0 && cut < trimmed.Length - 1 ? trimmed[(cut + 1)..] : trimmed);
            if (words.Count == MaxWords)
            {
                break;
            }
        }

        return string.Join(' ', words);
    }
}
