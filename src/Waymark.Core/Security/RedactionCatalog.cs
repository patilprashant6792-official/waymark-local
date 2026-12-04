using Waymark.Core.Security.Rules;

namespace Waymark.Core.Security;

/// <summary>
/// The ordered rules the scanner runs and the keyword index that decides which of them a text needs. Immutable: the owner's custom rules are
/// added by publishing a new catalog (<see cref="UseCustomRules"/>), so a scan always sees one consistent set.
/// </summary>
internal sealed class RedactionCatalog
{
    private static readonly Lazy<IReadOnlyList<RedactionRule>> BuiltInRules = new(BuildBuiltIn, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<RedactionCatalog> BuiltInCatalog = new(() => new RedactionCatalog(BuiltInRules.Value), LazyThreadSafetyMode.ExecutionAndPublication);

    private static RedactionCatalog? _current;

    // For each rule, the ids of its keywords in Keywords; empty means the rule always runs.
    private readonly int[][] _keywordIds;

    public RedactionCatalog(IReadOnlyList<RedactionRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        Rules = rules;
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var words = new List<string>();
        _keywordIds = new int[rules.Count][];
        for (var index = 0; index < rules.Count; index++)
        {
            var keywords = rules[index].Keywords;

            // A rule with a keyword the index cannot hold (empty or not ASCII) is simply always run.
            if (keywords.Count == 0 || keywords.Any(keyword => string.IsNullOrEmpty(keyword) || !KeywordIndex.IsAscii(keyword)))
            {
                _keywordIds[index] = [];
                continue;
            }

            _keywordIds[index] = [.. keywords.Select(keyword =>
            {
                var folded = keyword.ToLowerInvariant();
                if (!ids.TryGetValue(folded, out var id))
                {
                    id = words.Count;
                    ids.Add(folded, id);
                    words.Add(folded);
                }

                return id;
            }).Distinct()];
        }

        Keywords = new KeywordIndex(words);
    }

    /// <summary>The catalog every scan uses: the built-in rules and, once loaded, the owner's custom rules.</summary>
    public static RedactionCatalog Current => Volatile.Read(ref _current) ?? BuiltInCatalog.Value;

    /// <summary>The built-in rules only, without custom rules.</summary>
    public static RedactionCatalog BuiltIn => BuiltInCatalog.Value;

    /// <summary>Waymark's leading rules, Waymark's specific rules, the provider rules and Waymark's trailing rules, in that order.</summary>
    public static IReadOnlyList<RedactionRule> BuiltInRuleList => BuiltInRules.Value;

    public IReadOnlyList<RedactionRule> Rules { get; }

    public KeywordIndex Keywords { get; }

    /// <summary>Makes every later scan use the built-in rules followed by these custom rules (none: back to the built-in rules only).</summary>
    public static void UseCustomRules(IReadOnlyList<RedactionRule> customRules)
    {
        ArgumentNullException.ThrowIfNull(customRules);
        var catalog = customRules.Count == 0 ? BuiltInCatalog.Value : WithCustomRules(customRules);
        Volatile.Write(ref _current, catalog);
    }

    /// <summary>A catalog of the built-in rules followed by <paramref name="customRules"/>. Publishes nothing.</summary>
    public static RedactionCatalog WithCustomRules(IReadOnlyList<RedactionRule> customRules)
    {
        ArgumentNullException.ThrowIfNull(customRules);
        return new RedactionCatalog([.. BuiltInRules.Value, .. customRules]);
    }

    /// <summary>True when the rule at <paramref name="index"/> has no keywords or one of them is <paramref name="present"/>.</summary>
    public bool ShouldRun(int index, bool[] present)
    {
        ArgumentNullException.ThrowIfNull(present);
        var ids = _keywordIds[index];
        if (ids.Length == 0)
        {
            return true;
        }

        foreach (var id in ids)
        {
            if (present[id])
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<RedactionRule> BuildBuiltIn() =>
    [
        .. WaymarkRules.Leading,
        .. WaymarkRules.Specific,
        .. ProviderRules.All.Select(WaymarkRules.FromProvider),
        .. WaymarkRules.Trailing,
    ];
}
