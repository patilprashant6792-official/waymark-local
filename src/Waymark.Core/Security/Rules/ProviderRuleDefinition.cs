namespace Waymark.Core.Security.Rules;

/// <summary>
/// One rule as generated from the Betterleaks catalog (see tools/redaction-rules/generate_provider_rules.py and ProviderRules.g.cs).
/// </summary>
/// <param name="Id">The rule's id in Betterleaks, for tracing a finding back to its source.</param>
/// <param name="Pattern">The pattern in .NET syntax; group numbers are those of the original.</param>
/// <param name="Keywords">Lower-case words, sorted, one of which must occur for the rule to run.</param>
/// <param name="SecretGroup">The group holding the secret, or 0 for the first group that matched.</param>
/// <param name="EntropyFloor">A value with less entropy than this is not a secret (null: no floor).</param>
/// <param name="EntropyFloorInclusive">A value with exactly that entropy is not a secret either.</param>
internal sealed record ProviderRuleDefinition(
    string Id,
    string Pattern,
    string[] Keywords,
    int SecretGroup,
    double? EntropyFloor,
    bool EntropyFloorInclusive)
{
    /// <summary>The marker kind: the id made safe for a marker ("abuseipdb-api-key.1" becomes "abuseipdb-api-key-1").</summary>
    public string Kind { get; } = SensitiveDataScanner.KindOf(Id);
}
