using System.Globalization;
using System.Text.RegularExpressions;

namespace Waymark.Core.Security;

/// <summary>One kind of secret found in a text and how many times.</summary>
public sealed record RedactionFinding(string Kind, int Count);

/// <summary>The text with every found secret replaced by a marker, and what was found.</summary>
public sealed record RedactionResult(string Text, IReadOnlyList<RedactionFinding> Findings)
{
    public bool HasFindings => Findings.Count > 0;

    /// <summary>
    /// False when a rule could not finish. Unless the caller allowed partial output, <see cref="Text"/> is then
    /// <see cref="SensitiveDataScanner.UncheckedText"/> instead of text that was only partly checked.
    /// </summary>
    public bool Complete => !Findings.Any(finding => string.Equals(finding.Kind, SensitiveDataScanner.IncompleteKind, StringComparison.Ordinal));
}

/// <summary>How <see cref="SensitiveDataScanner.Redact(string, RedactOptions)"/> treats line breaks and an unfinished check.</summary>
/// <param name="KeepLineBreaks">A secret that spans lines leaves as many line breaks after its marker as it had, so line numbers stay valid.</param>
/// <param name="AllowPartial">
/// When a rule cannot finish, keep what was hidden so far instead of replacing the whole text. Only for text that stays on this computer
/// and is checked again before it is shown (stored run logs); never for text about to be shown or sent.
/// </param>
public readonly record struct RedactOptions(bool KeepLineBreaks = false, bool AllowPartial = false);

/// <summary>
/// Hides secrets before text leaves this computer or is kept. Three layers, in this order: values Waymark knows are secret (found on this
/// computer, see <see cref="KnownValues"/>), credentials with a recognisable shape (Waymark's own rules, then the provider rules generated from
/// Betterleaks, then generic name=value and random-token rules), and the owner's custom rules. Each is replaced by a marker made of
/// <see cref="MarkerPrefix"/>, the kind and a closing bracket. A rule that cannot finish makes the whole text
/// <see cref="UncheckedText"/> (fail closed), unless the caller allowed partial output.
/// It is a safety net for output that is about to leave this computer, not a promise that nothing sensitive is left.
/// </summary>
public static partial class SensitiveDataScanner
{
    /// <summary>Every marker starts with this. Output that carries a finished marker was produced by Waymark, so a write that contains one is refused.</summary>
    public const string MarkerPrefix = "[redacted:";

    /// <summary>Reported when a rule ran out of time or could not run, so the text could not be fully checked.</summary>
    public const string IncompleteKind = "scan-incomplete";

    /// <summary>What a text becomes when it could not be fully checked and partial output was not allowed.</summary>
    public const string UncheckedText = "[could not be checked for secrets]";

    /// <summary>The longest kind a marker carries; longer rule names are cut to this length.</summary>
    public const int MaxKindLength = 40;

    private const int TimeoutMilliseconds = 200;

    public static string Marker(string kind) => MarkerPrefix + kind + "]";

    /// <summary>
    /// True when the text contains a finished marker (the prefix, a kind and the closing bracket). The bare prefix, as written in this very source file,
    /// does not count, so Waymark can still be used to edit its own code. A pattern that runs out of time counts as a marker: the write is refused.
    /// </summary>
    public static bool ContainsMarker(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            return FinishedMarker().IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    // Kinds are lower-case letters, digits and hyphens: Waymark's own ("json-secret") and the provider rules' ("1password-secret-key").
    [GeneratedRegex(@"\[redacted:[a-z0-9][a-z0-9\-]*\]", RegexOptions.None, TimeoutMilliseconds)]
    private static partial Regex FinishedMarker();

    public static RedactionResult Redact(string text) => Redact(text, default(RedactOptions));

    /// <summary>
    /// As <see cref="Redact(string)"/>; with <paramref name="keepLineBreaks"/> a secret that spans lines (a private key block) leaves as many line
    /// breaks after its marker as it had, so the text keeps its line count and a line number read before still points at the same line.
    /// </summary>
    public static RedactionResult Redact(string text, bool keepLineBreaks) => Redact(text, new RedactOptions(KeepLineBreaks: keepLineBreaks));

    /// <summary>Hides what the current known values and rules find. See <see cref="RedactOptions"/>.</summary>
    public static RedactionResult Redact(string text, RedactOptions options) => Redact(text, options, KnownValues.Current, RedactionCatalog.Current);

    /// <summary>The same with a chosen value set and rule catalog: tests use it so they never change what the rest of the process hides.</summary>
    internal static RedactionResult Redact(string text, RedactOptions options, KnownValueSet known, RedactionCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(known);
        ArgumentNullException.ThrowIfNull(catalog);
        if (text.Length == 0)
        {
            return new RedactionResult(text, []);
        }

        var findings = new List<RedactionFinding>();
        var current = known.Mask(text, findings, options.KeepLineBreaks);
        var present = catalog.Keywords.Find(current);
        var incomplete = false;
        for (var index = 0; index < catalog.Rules.Count; index++)
        {
            if (!catalog.ShouldRun(index, present))
            {
                continue;
            }

            var rule = catalog.Rules[index];
            int count;
            try
            {
                current = rule.Apply(current, options.KeepLineBreaks, out count);
            }
            catch (RegexMatchTimeoutException)
            {
                incomplete = true;
                continue;
            }
            catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException)
            {
                // A rule that cannot be built or run is a check that did not happen: treated like a timeout, never skipped silently.
                incomplete = true;
                continue;
            }

            if (count > 0)
            {
                Add(findings, rule.Kind, count);
            }
        }

        if (incomplete)
        {
            Add(findings, IncompleteKind, 1);
            if (!options.AllowPartial)
            {
                current = options.KeepLineBreaks ? UncheckedText + new string('\n', text.Count(c => c == '\n')) : UncheckedText;
            }
        }

        return new RedactionResult(current, findings);
    }

    /// <summary>Adds a finding to a list, merging it with an earlier finding of the same kind.</summary>
    public static void Add(List<RedactionFinding> findings, string kind, int count)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var index = findings.FindIndex(f => string.Equals(f.Kind, kind, StringComparison.Ordinal));
        if (index < 0)
        {
            findings.Add(new RedactionFinding(kind, count));
        }
        else
        {
            findings[index] = findings[index] with { Count = findings[index].Count + count };
        }
    }

    /// <summary>For example "github-token, json-secret x3". Contains kinds and counts only, never a value.</summary>
    public static string Summarize(IEnumerable<RedactionFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return string.Join(
            ", ",
            findings.Select(f => f.Count > 1 ? string.Create(CultureInfo.InvariantCulture, $"{f.Kind} x{f.Count}") : f.Kind));
    }

    /// <summary>
    /// A rule name as a marker kind: lower case, every run of other characters one hyphen, at most <see cref="MaxKindLength"/> characters.
    /// "abuseipdb-api-key.1" becomes "abuseipdb-api-key-1". Throws when nothing is left.
    /// </summary>
    public static string KindOf(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var builder = new System.Text.StringBuilder(name.Length);
        var hyphen = false;
        foreach (var raw in name)
        {
            var c = char.ToLowerInvariant(raw);
            if (char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))
            {
                if (hyphen && builder.Length > 0)
                {
                    builder.Append('-');
                }

                hyphen = false;
                builder.Append(c);
            }
            else
            {
                hyphen = true;
            }
        }

        var kind = builder.Length > MaxKindLength ? builder.ToString(0, MaxKindLength).TrimEnd('-') : builder.ToString();
        return kind.Length == 0 ? throw new ArgumentException($"'{name}' gives no marker kind.", nameof(name)) : kind;
    }
}
