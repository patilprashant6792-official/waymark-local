using System.Text;
using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>Known values are hidden exactly, in every encoded form, whatever their shape, and the process-wide set is never touched here.</summary>
public sealed class KnownValueSetTests
{
    private static readonly string Value = RedactionSamples.Mixed(24, 1);

    private static KnownValueSet SetOf(params KnownValue[] values) => KnownValueSet.Create(values);

    [Fact]
    public void TheSetKnowsWhichKindsItCanFind()
    {
        var set = SetOf(new KnownValue(Value, "aws-credentials"), new KnownValue("x", "netrc"));

        Assert.True(set.HasKind("aws-credentials"));
        Assert.False(set.HasKind("netrc"));
        Assert.False(KnownValueSet.Empty.HasKind("aws-credentials"));
    }
    [Fact]
    public void AKnownValueIsReplacedByTheMarkerOfItsKind()
    {
        var set = SetOf(new KnownValue(Value, "aws-credentials"));

        var result = RedactionSamples.RedactKnown("before " + Value + " after " + Value, set);

        var marker = SensitiveDataScanner.Marker("aws-credentials");
        Assert.Equal("before " + marker + " after " + marker, result.Text);
        Assert.Equal(new RedactionFinding("aws-credentials", 2), Assert.Single(result.Findings));
    }

    [Fact]
    public void ItsBase64UrlAndJsonFormsAreHiddenToo()
    {
        const string Value = "pa ss+word/with\"quote";
        var set = SetOf(new KnownValue(Value, "env-file"));
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Value));
        var url = Uri.EscapeDataString(Value);
        var json = System.Text.Json.JsonEncodedText.Encode(Value).Value;

        var result = RedactionSamples.RedactKnown($"a={base64} b={url} c={json}", set);

        Assert.DoesNotContain(base64, result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(url, result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(json, result.Text, StringComparison.Ordinal);
        Assert.Equal(3, Assert.Single(result.Findings).Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public void TheValueIsFoundInsideALongerBase64TextAtAnyAlignment(int prefixBytes)
    {
        var set = SetOf(new KnownValue(Value, "settings-file"));
        var bytes = Encoding.UTF8.GetBytes(new string('x', prefixBytes) + "{\"user\":\"" + Value + "\",\"more\":true}");
        var encoded = Convert.ToBase64String(bytes);

        var result = RedactionSamples.RedactKnown("blob " + encoded, set);

        Assert.True(result.HasFindings);
        Assert.Contains(SensitiveDataScanner.Marker("settings-file"), result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLongestValueWinsWhereOneContainsAnother()
    {
        var shorter = RedactionSamples.Mixed(10, 2);
        var longer = shorter + RedactionSamples.Mixed(12, 3);
        var set = SetOf(new KnownValue(shorter, "short-one"), new KnownValue(longer, "long-one"));

        var result = RedactionSamples.RedactKnown("x " + longer + " y " + shorter, set);

        Assert.Equal("x " + SensitiveDataScanner.Marker("long-one") + " y " + SensitiveDataScanner.Marker("short-one"), result.Text);
    }

    [Fact]
    public void AValueThatSpansLinesKeepsTheLineCountWhenAskedTo()
    {
        var value = "first-line-part\nsecond-line-part";
        var set = SetOf(new KnownValue(value, "pgpass"));

        var kept = RedactionSamples.RedactKnown("a\n" + value + "\nb", set, new RedactOptions(KeepLineBreaks: true));
        var plain = RedactionSamples.RedactKnown("a\n" + value + "\nb", set);

        Assert.Equal("a\n" + SensitiveDataScanner.Marker("pgpass") + "\n\nb", kept.Text);
        Assert.Equal("a\n" + SensitiveDataScanner.Marker("pgpass") + "\nb", plain.Text);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("${DB_PASSWORD}")]
    [InlineData("<your-key>")]
    [InlineData("true")]
    [InlineData("       ")]
    public void ShortValuesAndPlaceholdersAreNotKept(string value)
    {
        var set = SetOf(new KnownValue(value, "env-file"));

        Assert.Equal(0, set.Count);
        Assert.False(RedactionSamples.RedactKnown("x " + value + " y", set).HasFindings);
    }

    [Fact]
    public void AValueTooLongIsNotKept()
    {
        var set = SetOf(new KnownValue(new string('k', KnownValueSet.MaxLength) + "z", "env-file"));

        Assert.Equal(0, set.Count);
    }

    [Fact]
    public void AValueGivenTwiceKeepsItsFirstKind()
    {
        var set = SetOf(new KnownValue(Value, "first-kind"), new KnownValue(Value, "second-kind"));

        var result = RedactionSamples.RedactKnown(Value, set);

        Assert.Equal(SensitiveDataScanner.Marker("first-kind"), result.Text);
    }

    [Fact]
    public void TheEmptySetChangesNothing()
    {
        var result = RedactionSamples.RedactKnown("nothing " + Value, KnownValueSet.Empty);

        Assert.Equal("nothing " + Value, result.Text);
        Assert.False(result.HasFindings);
        Assert.Equal(0, KnownValueSet.Empty.Count);
    }

    [Fact]
    public void KnownValuesAreHiddenBeforeTheRulesRun()
    {
        var set = SetOf(new KnownValue(Value, "user-secrets"));

        var result = RedactionSamples.Redact("password: " + Value, set);

        Assert.Equal("password: " + SensitiveDataScanner.Marker("user-secrets"), result.Text);
        Assert.Equal(new RedactionFinding("user-secrets", 1), Assert.Single(result.Findings));
    }

    [Fact]
    public void APublishedSetIsWhatTheProcessUses()
    {
        var before = KnownValues.Current;

        Assert.NotNull(before);
        Assert.Throws<ArgumentNullException>(() => KnownValues.Publish(null!));
        Assert.Same(before, KnownValues.Current);
    }
}
