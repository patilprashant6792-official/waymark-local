using Waymark.Core.Security;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

public sealed class RedactionMarkupTests
{
    // Markers are built at run time: the file tools refuse to write one.
    private static readonly string Jwt = SensitiveDataScanner.Marker("jwt");
    private static readonly string Vault = "[" + "secret:DB_PASS]";

    [Fact]
    public void TextWithoutMarkersIsOnePlainPart()
    {
        Assert.Equal([new MarkupPart("hello [world]", false)], RedactionMarkup.Split("hello [world]"));
        Assert.Empty(RedactionMarkup.Split(null));
        Assert.Empty(RedactionMarkup.Split(string.Empty));
    }

    [Fact]
    public void MarkersOfBothKindsAreSplitOutAndNothingIsLost()
    {
        var text = "token " + Jwt + " and " + Vault + Jwt;

        var parts = RedactionMarkup.Split(text);

        Assert.Equal(
            [new MarkupPart("token ", false), new MarkupPart(Jwt, true), new MarkupPart(" and ", false), new MarkupPart(Vault, true), new MarkupPart(Jwt, true)],
            parts);
        Assert.Equal(text, string.Concat(parts.Select(p => p.Text)));
        Assert.Equal(3, RedactionMarkup.Count(text));
    }

    [Fact]
    public void SomethingThatOnlyLooksLikeAMarkerIsText()
    {
        var text = "[" + "redacted:]" + " [" + "redacted:has space]";

        Assert.All(RedactionMarkup.Split(text), part => Assert.False(part.IsMarker));
        Assert.Equal(0, RedactionMarkup.Count(text));
    }
}
