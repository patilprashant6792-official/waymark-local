using System.Xml.Linq;
using Waymark.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Tests.Connectors;

/// <summary>Every app on the list is recognised by a picture of its own; an app added by address keeps its letters.</summary>
public sealed class ConnectorIconsTests
{
    [Fact]
    public void EveryShippedAppHasAnIconOfItsOwn()
    {
        var icons = ShippedConnectors.Load().Manifests.ToDictionary(manifest => manifest.Id, manifest => ConnectorIcons.Of(manifest.Id));

        Assert.All(icons, icon => Assert.False(string.IsNullOrWhiteSpace(icon.Value), $"{icon.Key} has no icon: add one to ConnectorIcons or tools/connector-logos."));
        Assert.Equal(icons.Count, icons.Values.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>The logos are written into the page as they are, so nothing but one path may be in them.</summary>
    [Fact]
    public void ALogoIsOnePathAndNothingElse()
    {
        var shipped = ShippedConnectors.Load();

        Assert.NotEmpty(ConnectorLogos.All);
        Assert.All(ConnectorLogos.All, logo =>
        {
            Assert.NotNull(shipped.Find(logo.Key));
            var path = XElement.Parse(logo.Value);
            Assert.Equal("path", path.Name.LocalName);
            Assert.Equal("d", Assert.Single(path.Attributes()).Name.LocalName);
            Assert.Empty(path.Nodes());
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("playwright-test")]
    public void AnAppWaymarkDoesNotKnowKeepsItsLetters(string? slug) => Assert.Null(ConnectorIcons.Of(slug));
}
