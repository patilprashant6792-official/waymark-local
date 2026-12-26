namespace Waymark.Host.Ui;

/// <summary>Which entry the Ctrl K palette shows first: one whose name was typed comes before one that only mentions the words.</summary>
public static class PaletteOrder
{
    /// <summary>0 when the title begins with the first word, 1 when it holds every word, 2 when only the hint or the keywords do.</summary>
    public static int Rank(string title, IReadOnlyList<string> terms)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(terms);
        if (!terms.All(term => title.Contains(term, StringComparison.OrdinalIgnoreCase)))
        {
            return 2;
        }

        return terms.Count > 0 && title.StartsWith(terms[0], StringComparison.OrdinalIgnoreCase) ? 0 : 1;
    }
}
