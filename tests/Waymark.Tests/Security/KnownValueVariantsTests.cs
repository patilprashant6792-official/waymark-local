using System.Text;
using Waymark.Core.Security;

namespace Waymark.Tests.Security;

public sealed class KnownValueVariantsTests
{
    [Fact]
    public void AShortValueHasNoVariants() => Assert.Empty(KnownValueVariants.Of("abc1234"));

    [Fact]
    public void TheVariantsAreTheEncodedFormsAndNotTheValueItself()
    {
        const string Value = "pa ss+word/val\"ue";

        var forms = KnownValueVariants.Of(Value);

        Assert.DoesNotContain(Value, forms);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(Value)), forms);
        Assert.Contains(Uri.EscapeDataString(Value), forms);
        Assert.Contains(System.Text.Json.JsonEncodedText.Encode(Value).Value, forms);
        Assert.Equal(forms.Count, forms.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void SomeVariantIsInsideTheBase64OfAnyTextThatHoldsTheValue(int prefix)
    {
        var value = RedactionSamples.Mixed(20, 9);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(new string('p', prefix) + value + "tail"));

        var forms = KnownValueVariants.Of(value);

        Assert.Contains(forms, form => encoded.Contains(form, StringComparison.Ordinal));
    }

    [Fact]
    public void UrlSafeBase64IsIncluded()
    {
        var value = "\u00ff\u00fe-binary-ish>>??";
        var standard = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

        var forms = KnownValueVariants.Of(value);

        Assert.Contains(standard.Replace('+', '-').Replace('/', '_').TrimEnd('='), forms);
    }
}
