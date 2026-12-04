using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>
/// The owner's custom rules file: valid rules are used, and each kind of bad rule is refused with a reason. Only the internal parser is used, so no
/// test changes the rules of the running process.
/// </summary>
public sealed class CustomRedactionRulesTests
{
    [Fact]
    public void AValidRuleHidesWhatItMatches()
    {
        const string Json = """{ "rules": [ { "id": "Corp Token", "pattern": "corp_[A-Za-z0-9]{32}", "keywords": ["CORP_"] } ] }""";
        var value = "corp_" + RedactionSamples.Mixed(32, 41);

        var rules = CustomRedactionRules.Parse(Json, out var problems);
        var result = SensitiveDataScanner.Redact("use " + value + " now", default, KnownValueSet.Empty, new RedactionCatalog(rules));

        Assert.Empty(problems);
        Assert.Single(rules);
        Assert.Equal("use " + SensitiveDataScanner.Marker("corp-token") + " now", result.Text);
    }

    [Fact]
    public void ASecretGroupHidesOnlyThatPart()
    {
        const string Json = """{ "rules": [ { "id": "corp", "pattern": "corp_id=([A-Za-z0-9]{24})", "keywords": ["corp_id"], "secretGroup": 1 } ] }""";
        var value = RedactionSamples.Mixed(24, 42);

        var rules = CustomRedactionRules.Parse(Json, out _);
        var result = SensitiveDataScanner.Redact("corp_id=" + value, default, KnownValueSet.Empty, new RedactionCatalog(rules));

        Assert.Equal("corp_id=" + SensitiveDataScanner.Marker("corp"), result.Text);
    }

    [Fact]
    public void TheEntropyFloorLeavesAPlainValueAlone()
    {
        const string Json = """{ "rules": [ { "id": "corp", "pattern": "corp_([A-Za-z0-9]{32})", "secretGroup": 1, "minEntropy": 3.0 } ] }""";
        var plain = "corp_" + string.Concat(Enumerable.Repeat("ab", 16));

        var rules = CustomRedactionRules.Parse(Json, out _);
        var result = SensitiveDataScanner.Redact(plain, default, KnownValueSet.Empty, new RedactionCatalog(rules));

        Assert.Equal(plain, result.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoFileMeansNoRulesAndNoProblems(string? json)
    {
        var rules = CustomRedactionRules.Parse(json, out var problems);

        Assert.Empty(rules);
        Assert.Empty(problems);
    }

    [Theory]
    [InlineData("{", "not valid JSON")]
    [InlineData("[]", "\"rules\" array")]
    [InlineData("""{ "rules": {} }""", "\"rules\" array")]
    [InlineData("""{ "rules": [ 1 ] }""", "not an object")]
    [InlineData("""{ "rules": [ { "pattern": "corp_[a-z]{8}" } ] }""", "needs an \"id\"")]
    [InlineData("""{ "rules": [ { "id": "---", "pattern": "corp_[a-z]{8}" } ] }""", "needs an \"id\"")]
    [InlineData("""{ "rules": [ { "id": "corp" } ] }""", "needs a \"pattern\"")]
    [InlineData("""{ "rules": [ { "id": "corp", "pattern": "corp_[" } ] }""", "does not compile")]
    [InlineData("""{ "rules": [ { "id": "corp", "pattern": "corp_(?=x)[a-z]{8}" } ] }""", "backtracking")]
    [InlineData("""{ "rules": [ { "id": "corp", "pattern": "(a)\\1" } ] }""", "backtracking")]
    [InlineData("""{ "rules": [ { "id": "corp", "pattern": "[a-z]*" } ] }""", "matches empty text")]
    [InlineData("""{ "rules": [ { "id": "corp", "pattern": "corp_([a-z]{8})", "secretGroup": 2 } ] }""", "secretGroup")]
    [InlineData("""{ "rules": [ { "id": "corp", "pattern": "corp_[a-z]{8}", "secretGroup": 1.5 } ] }""", "secretGroup")]
    [InlineData("""{ "rules": [ { "id": "corp", "pattern": "corp_[a-z]{8}", "minEntropy": 9 } ] }""", "minEntropy")]
    [InlineData("""{ "rules": [ { "id": "corp", "pattern": "corp_[a-z]{8}", "keywords": "corp" } ] }""", "array of words")]
    [InlineData("""{ "rules": [ { "id": "corp", "pattern": "corp_[a-z]{8}", "keywords": ["caf\u00e9"] } ] }""", "ASCII")]
    public void ABadRuleIsRefusedWithAReason(string json, string reason)
    {
        var rules = CustomRedactionRules.Parse(json, out var problems);

        Assert.Empty(rules);
        Assert.Contains(reason, Assert.Single(problems), StringComparison.Ordinal);
    }

    [Fact]
    public void ABadRuleDoesNotStopTheGoodOnes()
    {
        const string Json = """
            {
              // comments and trailing commas are allowed
              "rules": [
                { "id": "bad", "pattern": "[" },
                { "id": "good", "pattern": "corp_[A-Za-z0-9]{32}" },
              ]
            }
            """;

        var rules = CustomRedactionRules.Parse(Json, out var problems);

        Assert.Single(rules);
        Assert.Contains("'bad'", Assert.Single(problems), StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyTheFirstRulesUpToTheLimitAreUsed()
    {
        var items = Enumerable.Range(0, CustomRedactionRules.MaxRules + 1)
            .Select(i => "{ \"id\": \"r" + i + "\", \"pattern\": \"corp" + i + "_[a-z]{8}\" }");
        var json = "{ \"rules\": [" + string.Join(",", items) + "] }";

        var rules = CustomRedactionRules.Parse(json, out var problems);

        Assert.Equal(CustomRedactionRules.MaxRules, rules.Count);
        Assert.Contains("Only the first", Assert.Single(problems), StringComparison.Ordinal);
    }
}
