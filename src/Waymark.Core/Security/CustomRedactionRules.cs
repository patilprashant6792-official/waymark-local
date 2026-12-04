using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Waymark.Core.Security;

/// <summary>What loading the owner's custom rules gave: how many rules are in use and why the others were refused.</summary>
public sealed record CustomRuleLoad(int Loaded, IReadOnlyList<string> Problems);

/// <summary>
/// The owner's own detection rules, kept in custom-redaction-rules.json in Waymark's data folder and run after the built-in rules. A rule is
/// refused (and named in <see cref="CustomRuleLoad.Problems"/>) when its pattern does not compile, needs backtracking (a lookaround or
/// backreference), can match empty text, or is too slow on a probe text. The file:
/// <code>
/// { "rules": [ { "id": "corp-token", "pattern": "corp_[A-Za-z0-9]{32}", "keywords": ["corp_"], "secretGroup": 0, "minEntropy": 3.0 } ] }
/// </code>
/// </summary>
public static class CustomRedactionRules
{
    public const string FileName = "custom-redaction-rules.json";

    public const int MaxRules = 200;

    public const int MaxPatternLength = 2000;

    /// <summary>A rule that takes longer than this on the probe text is refused.</summary>
    public static readonly TimeSpan ProbeBudget = TimeSpan.FromMilliseconds(100);

    private static readonly Lazy<string> Probe = new(BuildProbe);

    /// <summary>Loads the rules from the file's text (null or empty: no custom rules) and makes every later scan use them.</summary>
    public static CustomRuleLoad Apply(string? json)
    {
        var rules = Parse(json, out var problems);
        RedactionCatalog.UseCustomRules(rules);
        return new CustomRuleLoad(rules.Count, problems);
    }

    /// <summary>Removes the custom rules from every later scan.</summary>
    public static void Clear() => RedactionCatalog.UseCustomRules([]);

    /// <summary>The valid rules of the file; the reasons the others were refused go to <paramref name="problems"/>. Publishes nothing.</summary>
    internal static IReadOnlyList<RedactionRule> Parse(string? json, out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        problems = found;
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            found.Add($"The file is not valid JSON: {ex.Message}");
            return [];
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("rules", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                found.Add("The file must be an object with a \"rules\" array.");
                return [];
            }

            var rules = new List<RedactionRule>();
            var index = 0;
            foreach (var item in list.EnumerateArray())
            {
                index++;
                if (rules.Count >= MaxRules)
                {
                    found.Add(string.Create(CultureInfo.InvariantCulture, $"Only the first {MaxRules} rules are used."));
                    break;
                }

                var rule = ParseRule(item, index, out var problem);
                if (rule is null)
                {
                    found.Add(problem!);
                }
                else
                {
                    rules.Add(rule);
                }
            }

            return rules;
        }
    }

    private static RedactionRule? ParseRule(JsonElement item, int index, out string? problem)
    {
        var label = string.Create(CultureInfo.InvariantCulture, $"Rule {index}");
        problem = null;
        if (item.ValueKind != JsonValueKind.Object)
        {
            problem = $"{label} is not an object.";
            return null;
        }

        var id = Text(item, "id");
        string kind;
        try
        {
            kind = string.IsNullOrWhiteSpace(id) ? string.Empty : SensitiveDataScanner.KindOf(id);
        }
        catch (ArgumentException)
        {
            kind = string.Empty;
        }

        if (kind.Length == 0)
        {
            problem = $"{label} needs an \"id\" with letters or digits.";
            return null;
        }

        label = $"Rule '{id}'";
        var pattern = Text(item, "pattern");
        if (string.IsNullOrEmpty(pattern) || pattern.Length > MaxPatternLength)
        {
            problem = string.Create(CultureInfo.InvariantCulture, $"{label} needs a \"pattern\" of 1 to {MaxPatternLength} characters.");
            return null;
        }

        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, RedactionRegex.LinearTimeout);
        }
        catch (NotSupportedException)
        {
            problem = $"{label} uses a lookaround, a backreference or another feature that needs backtracking; write it without one.";
            return null;
        }
        catch (ArgumentException ex)
        {
            problem = $"{label} has a pattern that does not compile: {ex.Message}";
            return null;
        }

        var keywords = new List<string>();
        if (item.TryGetProperty("keywords", out var words))
        {
            if (words.ValueKind != JsonValueKind.Array)
            {
                problem = $"{label}: \"keywords\" must be an array of words.";
                return null;
            }

            foreach (var word in words.EnumerateArray())
            {
                var text = word.ValueKind == JsonValueKind.String ? word.GetString() : null;
                if (string.IsNullOrWhiteSpace(text) || text.Length > 64 || !KeywordIndex.IsAscii(text))
                {
                    problem = $"{label}: every keyword must be 1 to 64 ASCII characters.";
                    return null;
                }

                keywords.Add(text.ToLowerInvariant());
            }
        }

        var group = Number(item, "secretGroup") ?? 0;
        if (group < 0 || group > 99 || group != Math.Floor(group) || (group > 0 && group >= regex.GetGroupNumbers().Length))
        {
            problem = $"{label}: \"secretGroup\" must be 0 or the number of a group in the pattern.";
            return null;
        }

        var entropy = Number(item, "minEntropy");
        if (entropy is < 0 or > 8)
        {
            problem = $"{label}: \"minEntropy\" must be between 0 and 8 bits per character.";
            return null;
        }

        if (regex.IsMatch(string.Empty))
        {
            problem = $"{label} matches empty text, so it would hide nothing useful and slow every scan.";
            return null;
        }

        var watch = Stopwatch.StartNew();
        try
        {
            _ = regex.Matches(Probe.Value).Count;
        }
        catch (RegexMatchTimeoutException)
        {
            problem = $"{label} ran out of time on a test text.";
            return null;
        }

        if (watch.Elapsed > ProbeBudget)
        {
            problem = string.Create(CultureInfo.InvariantCulture, $"{label} took {watch.ElapsedMilliseconds} ms on a 64 KB test text; at most {ProbeBudget.TotalMilliseconds} ms is allowed.");
            return null;
        }

        return new RedactionRule(
            kind,
            () => regex,
            RedactionTarget.SecretGroup,
            keywords,
            (int)group,
            entropy,
            entropyFloorInclusive: false,
            filterValues: true);
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    // 64 KB of mixed text: code-like words, punctuation and base64-like runs, the same every time.
    private static string BuildProbe()
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+/=_-.:;\"' \n";
        var builder = new StringBuilder(64 * 1024);
        var state = 12345u;
        while (builder.Length < 64 * 1024)
        {
            state = (state * 1103515245u) + 12345u;
            builder.Append(alphabet[(int)((state >> 16) % (uint)alphabet.Length)]);
            if (state % 97 == 0)
            {
                builder.Append(" password = \"value\"; token: abc ");
            }
        }

        return builder.ToString();
    }
}
