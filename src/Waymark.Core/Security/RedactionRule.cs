using System.Text.RegularExpressions;

namespace Waymark.Core.Security;

/// <summary>Which part of a match a rule replaces by its marker.</summary>
internal enum RedactionTarget
{
    /// <summary>The whole match.</summary>
    Whole,

    /// <summary>The group named "keep" stays (a name such as "Password="), everything after it in the match becomes the marker.</summary>
    KeepPrefix,

    /// <summary>
    /// Only the secret group: the explicit group number, or else the first group that matched something (the Betterleaks convention), or the whole
    /// match when the pattern has no groups. What the match holds before and after that group stays.
    /// </summary>
    SecretGroup,
}

/// <summary>
/// One detection rule: a pattern, the words that must appear in a text for it to run at all, which part of a match is the secret, and the checks
/// that tell a real value from a placeholder. Immutable and safe to share between threads; the pattern is built on first use.
/// </summary>
internal sealed class RedactionRule
{
    private readonly Lazy<Regex> _pattern;
    private readonly int _secretGroup;
    private readonly double? _entropyFloor;
    private readonly bool _entropyFloorInclusive;
    private readonly bool _filterValues;
    private readonly Func<string, Match, string, bool>? _exclude;

    /// <param name="kind">The marker kind (see <see cref="SensitiveDataScanner.KindOf"/>).</param>
    /// <param name="pattern">Builds the pattern; called once, on first use.</param>
    /// <param name="target">Which part of a match is hidden.</param>
    /// <param name="keywords">Lower-case words, one of which must be in the text (ignoring case) for the rule to run; none means always.</param>
    /// <param name="secretGroup">For <see cref="RedactionTarget.SecretGroup"/>: the group number, or 0 for the first group that matched.</param>
    /// <param name="entropyFloor">A secret whose Shannon entropy (bits per character) is below this is left alone.</param>
    /// <param name="entropyFloorInclusive">An entropy equal to the floor is left alone too.</param>
    /// <param name="filterValues">Leave placeholders (${NAME}, &lt;your-key&gt;, true, null and the like) alone.</param>
    /// <param name="exclude">Further reasons to leave a match alone: the whole input, the match and the secret.</param>
    public RedactionRule(
        string kind,
        Func<Regex> pattern,
        RedactionTarget target,
        IReadOnlyList<string>? keywords = null,
        int secretGroup = 0,
        double? entropyFloor = null,
        bool entropyFloorInclusive = false,
        bool filterValues = false,
        Func<string, Match, string, bool>? exclude = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentOutOfRangeException.ThrowIfNegative(secretGroup);
        Kind = kind;
        Target = target;
        Keywords = keywords ?? [];
        _pattern = new Lazy<Regex>(pattern, LazyThreadSafetyMode.ExecutionAndPublication);
        _secretGroup = secretGroup;
        _entropyFloor = entropyFloor;
        _entropyFloorInclusive = entropyFloorInclusive;
        _filterValues = filterValues;
        _exclude = exclude;
    }

    public string Kind { get; }

    public RedactionTarget Target { get; }

    public IReadOnlyList<string> Keywords { get; }

    /// <summary>The pattern, built on first use. Throws when it cannot be built (the scanner treats that as an unfinished check).</summary>
    public Regex Pattern => _pattern.Value;

    /// <summary>Replaces every secret this rule finds by its marker and says how many it replaced.</summary>
    public string Apply(string input, bool keepLineBreaks, out int count)
    {
        ArgumentNullException.ThrowIfNull(input);
        var hidden = 0;
        var marker = SensitiveDataScanner.Marker(Kind);
        var output = Pattern.Replace(input, match =>
        {
            var replacement = ReplacementOf(input, match, marker);

            // A match that comes out the same (a rule that finds its own marker again) hid nothing, so it is not counted.
            if (replacement is null || string.Equals(replacement, match.Value, StringComparison.Ordinal))
            {
                return match.Value;
            }

            hidden++;
            return keepLineBreaks ? replacement + new string('\n', LineBreaksLost(match.Value, replacement)) : replacement;
        });
        count = hidden;
        return output;
    }

    // The text that takes the place of the match, or null to leave the match as it is.
    private string? ReplacementOf(string input, Match match, string marker)
    {
        switch (Target)
        {
            case RedactionTarget.Whole:
                return IsLeftAlone(input, match, match.Index, match.Value) ? null : marker;

            case RedactionTarget.KeepPrefix:
                var keep = match.Groups["keep"].Value;
                return IsLeftAlone(input, match, match.Index + keep.Length, match.Value[keep.Length..]) ? null : keep + marker;

            default:
                var group = SecretGroupOf(match);
                if (group is null)
                {
                    return null;
                }

                if (IsLeftAlone(input, match, group.Index, group.Value))
                {
                    return null;
                }

                var start = group.Index - match.Index;
                return string.Concat(match.Value.AsSpan(0, start), marker, match.Value.AsSpan(start + group.Length));
        }
    }

    // The group that holds the secret; the whole match when the pattern has no groups. Null when the named group did not match.
    private Group? SecretGroupOf(Match match)
    {
        if (match.Groups.Count <= 1)
        {
            return match;
        }

        if (_secretGroup > 0)
        {
            if (_secretGroup >= match.Groups.Count)
            {
                return null;
            }

            var chosen = match.Groups[_secretGroup];
            return chosen.Success && chosen.Length > 0 ? chosen : null;
        }

        for (var index = 1; index < match.Groups.Count; index++)
        {
            var group = match.Groups[index];
            if (group.Success && group.Length > 0)
            {
                return group;
            }
        }

        return null;
    }

    private bool IsLeftAlone(string input, Match match, int secretIndex, string secret)
    {
        if (secret.Length == 0)
        {
            return true;
        }

        // Rules that filter values skip what an earlier rule (or an earlier run) already hid, so redacting twice changes nothing, and leave
        // placeholders and references in code (process.env.API_KEY) readable. A secret that only touches part of a marker counts too: a marker
        // has a colon, so a user:password@ pattern can match inside one. Waymark's own older rules keep their exact behaviour: their patterns
        // skip a marker at the value's start, and a value that only contains one later is still hidden whole.
        if (_filterValues
            && (RedactionValueFilters.HoldsMarker(secret)
                || RedactionValueFilters.OverlapsMarker(input, secretIndex, secret.Length)
                || RedactionValueFilters.IsPlaceholder(secret)
                || RedactionValueFilters.IsCodeReference(secret)))
        {
            return true;
        }

        if (_entropyFloor is { } floor)
        {
            var entropy = RedactionValueFilters.Entropy(secret);
            if (entropy < floor || (_entropyFloorInclusive && entropy <= floor))
            {
                return true;
            }
        }

        return _exclude is not null && _exclude(input, match, secret);
    }

    // The line breaks the match had that its replacement (which may keep the match's start) no longer has.
    private static int LineBreaksLost(string matched, string replacement) =>
        Math.Max(0, matched.Count(c => c == '\n') - replacement.Count(c => c == '\n'));
}

/// <summary>How the rules build their patterns.</summary>
internal static class RedactionRegex
{
    /// <summary>Timeout of a rule that has to backtrack (lookarounds); the linear engine needs far less.</summary>
    public static readonly TimeSpan BacktrackingTimeout = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan LinearTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A pattern run by the linear-time engine (no catastrophic backtracking, whatever the text). A pattern that engine cannot run (a
    /// lookaround, or too large to unfold) falls back to the backtracking engine with a short timeout, which the scanner treats as unfinished.
    /// </summary>
    public static Regex Linear(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        try
        {
            return new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, LinearTimeout);
        }
        catch (NotSupportedException)
        {
            return new Regex(pattern, RegexOptions.CultureInvariant, BacktrackingTimeout);
        }
    }
}
