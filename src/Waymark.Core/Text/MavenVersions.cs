namespace Waymark.Core.Text;

/// <summary>
/// Maven's version ordering and the checks the pins need. Versions split at <c>.</c>, <c>-</c>, <c>_</c> and at digit-to-letter changes; numbers compare as
/// numbers; qualifiers rank alpha &lt; beta &lt; milestone &lt; rc = cr &lt; snapshot &lt; release (empty, ga, final, release) &lt; sp, and unknown qualifiers
/// sort after the known ones by their text; trailing zero parts and release qualifiers do not count, so <c>1.0</c> equals <c>1.0.0</c>.
/// </summary>
public static class MavenVersions
{
    private const int ReleaseRank = 5;
    private const int UnknownRank = 7;

    private static readonly Dictionary<string, int> QualifierRanks = new(StringComparer.Ordinal)
    {
        ["alpha"] = 0, ["a"] = 0, ["beta"] = 1, ["b"] = 1, ["milestone"] = 2, ["m"] = 2, ["rc"] = 3, ["cr"] = 3, ["snapshot"] = 4,
        [""] = ReleaseRank, ["ga"] = ReleaseRank, ["final"] = ReleaseRank, ["release"] = ReleaseRank, ["sp"] = 6,
    };

    public static int Compare(string? a, string? b)
    {
        var left = Items(a ?? string.Empty);
        var right = Items(b ?? string.Empty);
        var count = Math.Max(left.Count, right.Count);
        for (var i = 0; i < count; i++)
        {
            var result = CompareItem(i < left.Count ? left[i] : null, i < right.Count ? right[i] : null);
            if (result != 0)
            {
                return result;
            }
        }

        return 0;
    }

    /// <summary>False for a range, <c>LATEST</c>, <c>RELEASE</c>, a dynamic <c>+</c> version, an unresolved <c>${...}</c>, or nothing at all.</summary>
    public static bool IsExact(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return false;
        }

        var text = spec.Trim();
        return text.IndexOfAny(['[', ']', '(', ')', ',', '+', '*']) < 0
            && !text.Contains("${", StringComparison.Ordinal)
            && !text.Equals("LATEST", StringComparison.OrdinalIgnoreCase)
            && !text.Equals("RELEASE", StringComparison.OrdinalIgnoreCase)
            && !text.Any(char.IsWhiteSpace);
    }

    /// <summary><c>[1.2]</c> pins exactly 1.2; any other range gives null.</summary>
    public static string? ExactFromRange(string? spec)
    {
        var text = spec?.Trim();
        if (text is null || text.Length < 3 || text[0] != '[' || text[^1] != ']')
        {
            return null;
        }

        var inner = text[1..^1].Trim();
        return IsExact(inner) ? inner : null;
    }

    /// <summary>A snapshot, or an alpha, beta, milestone (<c>M1</c>), release candidate or <c>cr</c> version.</summary>
    public static bool IsPrerelease(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        return Items(version).Any(item => item.Rank is >= 0 and < ReleaseRank && item.Number is null);
    }

    public static bool IsSnapshot(string? version) =>
        version is not null && version.EndsWith("-SNAPSHOT", StringComparison.OrdinalIgnoreCase);

    /// <summary>The highest version that is not a snapshot and, unless <paramref name="includePrerelease"/>, not a prerelease; null when none is left.</summary>
    public static string? LatestStable(IEnumerable<string>? versions, bool includePrerelease)
    {
        string? best = null;
        foreach (var version in versions ?? [])
        {
            if (string.IsNullOrWhiteSpace(version) || IsSnapshot(version) || (!includePrerelease && IsPrerelease(version)))
            {
                continue;
            }

            if (best is null || Compare(version, best) > 0)
            {
                best = version;
            }
        }

        return best;
    }

    private sealed record Item(string? Number, int Rank, string Text);

    private static List<Item> Items(string version)
    {
        var raw = new List<string>();
        var current = new System.Text.StringBuilder();
        var lastWasDigit = (bool?)null;
        foreach (var c in version.Trim().ToLowerInvariant())
        {
            if (c is '.' or '-' or '_')
            {
                Flush();
                lastWasDigit = null;
                continue;
            }

            var isDigit = char.IsAsciiDigit(c);
            if (lastWasDigit is not null && lastWasDigit != isDigit)
            {
                Flush();
            }

            current.Append(c);
            lastWasDigit = isDigit;
        }

        Flush();
        var items = raw.Select(ToItem).ToList();

        // Trailing zeros and release words do not change a version: 1.0 = 1.0.0 = 1-ga.
        while (items.Count > 0 && ((items[^1].Number is { } n && n == "0") || (items[^1].Number is null && items[^1].Rank == ReleaseRank)))
        {
            items.RemoveAt(items.Count - 1);
        }

        return items;

        void Flush()
        {
            if (current.Length > 0)
            {
                raw.Add(current.ToString());
                current.Clear();
            }
        }
    }

    private static Item ToItem(string token)
    {
        if (token.All(char.IsAsciiDigit))
        {
            var trimmed = token.TrimStart('0');
            return new Item(trimmed.Length == 0 ? "0" : trimmed, 0, token);
        }

        return QualifierRanks.TryGetValue(token, out var rank) ? new Item(null, rank, token) : new Item(null, UnknownRank, token);
    }

    /// <summary>A missing item stands for "release": a number beats it, a prerelease qualifier loses to it, sp and unknown words beat it.</summary>
    private static int CompareItem(Item? left, Item? right)
    {
        if (left is null && right is null)
        {
            return 0;
        }

        if (left is null)
        {
            return -CompareItem(right, null);
        }

        if (right is null)
        {
            return left.Number is not null ? (left.Number == "0" ? 0 : 1) : left.Rank.CompareTo(ReleaseRank);
        }

        if (left.Number is not null && right.Number is not null)
        {
            var byLength = left.Number.Length.CompareTo(right.Number.Length);
            return byLength != 0 ? byLength : string.CompareOrdinal(left.Number, right.Number) switch { < 0 => -1, > 0 => 1, _ => 0 };
        }

        if (left.Number is not null)
        {
            return 1;
        }

        if (right.Number is not null)
        {
            return -1;
        }

        var byRank = left.Rank.CompareTo(right.Rank);
        if (byRank != 0)
        {
            return byRank;
        }

        return left.Rank == UnknownRank ? Math.Sign(string.CompareOrdinal(left.Text, right.Text)) : 0;
    }
}
