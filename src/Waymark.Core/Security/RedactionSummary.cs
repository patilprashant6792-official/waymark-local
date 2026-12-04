using System.Globalization;

namespace Waymark.Core.Security;

/// <summary>
/// Reads back the text <see cref="SensitiveDataScanner.Summarize"/> writes ("github-token, json-secret x3"), so what was hidden can be counted
/// and grouped by kind from stored audit rows. Never holds a value, only kinds and counts.
/// </summary>
public static class RedactionSummary
{
    /// <summary>The kinds and counts in a summary. Parts that are not a kind (or a kind and a count) are left out.</summary>
    public static IReadOnlyList<RedactionFinding> Parse(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return [];
        }

        var findings = new List<RedactionFinding>();
        foreach (var part in summary.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kind = part;
            var count = 1;
            var space = part.LastIndexOf(" x", StringComparison.Ordinal);
            if (space > 0 && int.TryParse(part.AsSpan(space + 2), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                kind = part[..space].Trim();
                count = parsed;
            }

            if (IsKind(kind))
            {
                SensitiveDataScanner.Add(findings, kind, count);
            }
        }

        return findings;
    }

    /// <summary>How many secrets were hidden. A check that could not finish is not a secret, so it is not counted.</summary>
    public static int Count(IEnumerable<RedactionFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return findings.Where(f => !string.Equals(f.Kind, SensitiveDataScanner.IncompleteKind, StringComparison.Ordinal)).Sum(f => Math.Max(0, f.Count));
    }

    /// <summary>The findings without the unfinished-check marker, for a summary of what was hidden.</summary>
    public static IReadOnlyList<RedactionFinding> Hidden(IEnumerable<RedactionFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return findings.Where(f => f.Count > 0 && !string.Equals(f.Kind, SensitiveDataScanner.IncompleteKind, StringComparison.Ordinal)).ToList();
    }
    /// <summary>The count and summary of the secrets hidden in one result; null when none was (an unfinished check alone is not a secret).</summary>
    public static HiddenSecrets? Of(IEnumerable<RedactionFinding> findings)
    {
        var hidden = Hidden(findings);
        var count = Count(hidden);
        return count == 0 ? null : new HiddenSecrets(count, SensitiveDataScanner.Summarize(hidden));
    }

    // Waymark's kinds ("json-secret") and the provider rules' kinds, some of which start with a digit ("1password-secret-key").
    private static bool IsKind(string text) =>
        text.Length is > 0 and <= SensitiveDataScanner.MaxKindLength && char.IsAsciiLetterOrDigit(text[0])
        && text.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
}

/// <summary>How many secrets were hidden in one result, and their kinds as summary text ("github-token, json-secret x3"). Never a value.</summary>
public sealed record HiddenSecrets(int Count, string Kinds);
