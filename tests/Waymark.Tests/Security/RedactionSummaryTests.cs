using Waymark.Core.Security;

namespace Waymark.Tests.Security;

public sealed class RedactionSummaryTests
{
    [Fact]
    public void ASummaryReadsBackAsTheFindingsItWasMadeFrom()
    {
        RedactionFinding[] findings = [new("github-token", 1), new("json-secret", 3), new("aws-key", 2)];

        var parsed = RedactionSummary.Parse(SensitiveDataScanner.Summarize(findings));

        Assert.Equal(findings.OrderBy(f => f.Kind), parsed.OrderBy(f => f.Kind));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptySummaryHasNoFindings(string? summary) => Assert.Empty(RedactionSummary.Parse(summary));

    [Fact]
    public void PartsThatAreNotKindsAreLeftOutAndRepeatedKindsAreAdded()
    {
        var parsed = RedactionSummary.Parse("jwt x2, Not A Kind, jwt, ok-kind x0, x3, vault-secret xx");

        Assert.Contains(new RedactionFinding("jwt", 3), parsed);
        Assert.DoesNotContain(parsed, f => f.Kind.Contains(' ', StringComparison.Ordinal) || f.Kind.Length == 0);
        Assert.DoesNotContain(parsed, f => f.Kind == "vault-secret");
    }

    [Fact]
    public void AnUnfinishedCheckIsNotCountedAsASecret()
    {
        RedactionFinding[] findings = [new("jwt", 2), new(SensitiveDataScanner.IncompleteKind, 1)];

        Assert.Equal(2, RedactionSummary.Count(findings));
        Assert.Equal([new RedactionFinding("jwt", 2)], RedactionSummary.Hidden(findings));
    }

    [Fact]
    public void OfGivesTheCountAndSummaryOrNullWhenNothingWasHidden()
    {
        Assert.Null(RedactionSummary.Of([]));
        Assert.Null(RedactionSummary.Of([new RedactionFinding(SensitiveDataScanner.IncompleteKind, 1)]));
        Assert.Equal(new HiddenSecrets(3, "jwt x3"), RedactionSummary.Of([new RedactionFinding("jwt", 3)]));
    }

    [Fact]
    public void ProviderKindsThatStartWithADigitReadBack()
    {
        RedactionFinding[] findings = [new("1password-secret-key", 2), new("abuseipdb-api-key-1", 1)];

        var parsed = RedactionSummary.Parse(SensitiveDataScanner.Summarize(findings));

        Assert.Equal(findings.OrderBy(f => f.Kind), parsed.OrderBy(f => f.Kind));
    }

    [Fact]
    public void AKindLongerThanTheMarkerLimitIsNotAKind()
    {
        var tooLong = new string('a', SensitiveDataScanner.MaxKindLength + 1);

        Assert.Empty(RedactionSummary.Parse(tooLong + " x2"));
    }
}
