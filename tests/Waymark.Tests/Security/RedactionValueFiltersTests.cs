using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>The checks that tell a real value from a placeholder, a reference in code or ordinary text.</summary>
public sealed class RedactionValueFiltersTests
{
    [Theory]
    [InlineData("process.env.API_KEY")]
    [InlineData("settings.Password")]
    [InlineData("secrets.GH_TOKEN")]
    [InlineData("os.environ")]
    [InlineData("this.apiKey")]
    [InlineData("Configuration.GetValue()")]
    [InlineData("appConfig.Database.ConnectionString")]
    [InlineData("DbOptions.Password")]
    public void AReferenceInCodeIsNotAValue(string value) => Assert.True(RedactionValueFilters.IsCodeReference(value));

    [Theory]
    [InlineData("correct.horse.battery")]
    [InlineData("www.example.com")]
    [InlineData("1.2.3")]
    [InlineData("no-dot-here")]
    [InlineData("Qz7x9KpLQ.mN3vB8RtX")]
    [InlineData("process.")]
    [InlineData("")]
    public void AValueThatOnlyHasDotsIsStillAValue(string value) => Assert.False(RedactionValueFilters.IsCodeReference(value));

    [Fact]
    public void AVeryLongChainIsNotTakenForAReference() =>
        Assert.False(RedactionValueFilters.IsCodeReference("settings." + string.Join('.', Enumerable.Repeat("Name", 30))));

    [Theory]
    [InlineData("${DB_PASSWORD}")]
    [InlineData("$DB_PASSWORD")]
    [InlineData("{{ secrets.X }}")]
    [InlineData("%DB_PWD%")]
    [InlineData("<your-password>")]
    [InlineData("{password}")]
    [InlineData("@TOKEN@")]
    [InlineData("%s")]
    [InlineData("/Users/me/file.txt")]
    [InlineData("xxxxxxxx")]
    [InlineData("\"string\"")]
    [InlineData("null")]
    [InlineData("Placeholder")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123")]
    [InlineData("  ")]
    public void APlaceholderIsNotAValue(string value) => Assert.True(RedactionValueFilters.IsPlaceholder(value));

    [Theory]
    [InlineData("$ecret123")]
    [InlineData("hunter22x")]
    [InlineData("Qz7abc123")]
    public void AWrittenValueIsNotAPlaceholder(string value) => Assert.False(RedactionValueFilters.IsPlaceholder(value));

    [Theory]
    [InlineData("", 0)]
    [InlineData("aaaa", 0)]
    [InlineData("ab", 1)]
    [InlineData("abcd", 2)]
    public void EntropyIsBitsPerCharacter(string value, double expected) =>
        Assert.Equal(expected, RedactionValueFilters.Entropy(value), 6);

    [Fact]
    public void AMachineMadeTokenLooksRandom()
    {
        for (var seed = 1; seed <= 50; seed++)
        {
            Assert.True(RedactionValueFilters.LooksRandom(RedactionSamples.Mixed(40, seed)), seed.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Theory]
    [InlineData("ConfigureWaymarkToolPipelineExtensions2Async")]
    [InlineData("TerminalStoredCommandEncryptionV2Tests_RunsFine")]
    [InlineData("3f2504e04f8911d39a0c0305e82c3301deadbeef")]
    [InlineData("Short1Aa")]
    public void WrittenOrPlainTextDoesNotLookRandom(string value) => Assert.False(RedactionValueFilters.LooksRandom(value));

    [Fact]
    public void AMarkerIsRecognisedInsideAValue()
    {
        Assert.True(RedactionValueFilters.HoldsMarker("x" + SensitiveDataScanner.Marker("jwt")));
        Assert.True(RedactionValueFilters.HoldsMarker(SensitiveDataScanner.UncheckedText));
        Assert.False(RedactionValueFilters.HoldsMarker("plain value"));
    }

    [Fact]
    public void ASpanThatTouchesAnyPartOfAMarkerOverlapsIt()
    {
        var marker = SensitiveDataScanner.Marker("url-credentials");
        var text = "https://" + marker + "@example.com plain";
        var markerStart = text.IndexOf(marker, StringComparison.Ordinal);
        var colon = text.IndexOf(':', markerStart);

        // The halves a user:password@ pattern takes when it matches inside a marker.
        Assert.True(RedactionValueFilters.OverlapsMarker(text, markerStart, colon - markerStart));
        Assert.True(RedactionValueFilters.OverlapsMarker(text, colon + 1, marker.Length - (colon - markerStart) - 1));
        Assert.True(RedactionValueFilters.OverlapsMarker(text, 0, text.Length));

        Assert.False(RedactionValueFilters.OverlapsMarker(text, 0, markerStart));
        Assert.False(RedactionValueFilters.OverlapsMarker(text, markerStart + marker.Length, text.Length - markerStart - marker.Length));
    }

    [Fact]
    public void AVaultMarkerAndTheUncheckedTextCountAsMarkers()
    {
        const string Vault = "key [secret:DB] end";
        var withheld = "a " + SensitiveDataScanner.UncheckedText + " b";

        Assert.True(RedactionValueFilters.OverlapsMarker(Vault, Vault.IndexOf("DB", StringComparison.Ordinal), 2));
        Assert.True(RedactionValueFilters.OverlapsMarker(withheld, 5, 4));
        Assert.False(RedactionValueFilters.OverlapsMarker("no markers here", 0, 15));
    }
}
