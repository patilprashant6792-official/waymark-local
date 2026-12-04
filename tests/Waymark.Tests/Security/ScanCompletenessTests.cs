using System.Text.RegularExpressions;
using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>A scan that cannot finish never lets partly checked text through, unless the caller keeps the text on this computer.</summary>
public sealed class ScanCompletenessTests
{
    private static readonly string Stuck = new string('a', 40) + "!";

    // Catastrophic backtracking on a run of a's without a b, with a 1 ms limit: it always runs out of time.
    private static RedactionRule SlowRule() =>
        new("slow-rule", () => new Regex("(a+)+b", RegexOptions.None, TimeSpan.FromMilliseconds(1)), RedactionTarget.Whole);

    private static RedactionRule DemoRule() =>
        new("demo-value", () => new Regex("demo-[0-9]{4}", RegexOptions.None, TimeSpan.FromSeconds(1)), RedactionTarget.Whole);

    private static RedactionResult Scan(string text, RedactOptions options, params RedactionRule[] rules) =>
        SensitiveDataScanner.Redact(text, options, KnownValueSet.Empty, new RedactionCatalog(rules));

    [Fact]
    public void ARuleThatRunsOutOfTimeWithholdsTheWholeText()
    {
        var result = Scan("demo-1234 " + Stuck, default, DemoRule(), SlowRule());

        Assert.Equal(SensitiveDataScanner.UncheckedText, result.Text);
        Assert.False(result.Complete);
        Assert.Contains(result.Findings, f => f.Kind == SensitiveDataScanner.IncompleteKind);
        Assert.Contains(result.Findings, f => f.Kind == "demo-value");
    }

    [Fact]
    public void PartialOutputKeepsWhatWasHiddenSoFar()
    {
        var result = Scan("demo-1234 " + Stuck, new RedactOptions(AllowPartial: true), DemoRule(), SlowRule());

        Assert.Equal(SensitiveDataScanner.Marker("demo-value") + " " + Stuck, result.Text);
        Assert.False(result.Complete);
    }

    [Fact]
    public void WithheldTextKeepsItsLineCountWhenAskedTo()
    {
        var result = Scan("one\ntwo\n" + Stuck, new RedactOptions(KeepLineBreaks: true), SlowRule());

        Assert.Equal(SensitiveDataScanner.UncheckedText + "\n\n", result.Text);
    }

    [Fact]
    public void ARuleThatCannotBeBuiltCountsAsAnUnfinishedCheck()
    {
        var broken = new RedactionRule("broken", () => throw new NotSupportedException("no"), RedactionTarget.Whole);

        var result = Scan("anything at all", default, broken);

        Assert.Equal(SensitiveDataScanner.UncheckedText, result.Text);
        Assert.False(result.Complete);
    }

    [Fact]
    public void AFinishedScanIsComplete()
    {
        var result = Scan("demo-1234 and more", default, DemoRule());

        Assert.True(result.Complete);
        Assert.Equal(SensitiveDataScanner.Marker("demo-value") + " and more", result.Text);
    }

    [Fact]
    public void TheBuiltInRulesFinishOnALargeMixedText()
    {
        var lines = new List<string>();
        for (var i = 0; i < 4000; i++)
        {
            lines.Add($"[{i}] info: request {RedactionSamples.From(RedactionSamples.Hex, 32, i)} took {i % 97} ms; key=value path=/api/v1/items password policy ok");
        }

        var text = string.Join('\n', lines);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = RedactionSamples.Redact(text);

        Assert.True(result.Complete);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("github-token", "github-token")]
    [InlineData("abuseipdb-api-key.1", "abuseipdb-api-key-1")]
    [InlineData("1password-secret-key", "1password-secret-key")]
    [InlineData("  Odd__Name!! ", "odd-name")]
    public void KindsAreLowerCaseLettersDigitsAndSingleHyphens(string name, string kind) =>
        Assert.Equal(kind, SensitiveDataScanner.KindOf(name));

    [Fact]
    public void ALongKindIsCutToTheMarkerLimit()
    {
        var kind = SensitiveDataScanner.KindOf("azure-app-configuration-connection-string-extra");

        Assert.True(kind.Length <= SensitiveDataScanner.MaxKindLength);
        Assert.False(kind.EndsWith('-'));
    }

    [Fact]
    public void ANameWithoutLettersOrDigitsGivesNoKind() => Assert.Throws<ArgumentException>(() => SensitiveDataScanner.KindOf("--!!"));

    [Fact]
    public void AMarkerWhoseKindStartsWithADigitIsRecognised() =>
        Assert.True(SensitiveDataScanner.ContainsMarker("x " + SensitiveDataScanner.Marker("1password-secret-key") + " y"));
}
