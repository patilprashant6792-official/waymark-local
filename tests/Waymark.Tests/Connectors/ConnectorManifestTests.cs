using Waymark.Connectors;
using Waymark.Core.Connectors;

namespace Waymark.Tests.Connectors;

public sealed class ConnectorManifestTests
{
    private const string Good = """
        {"schemaVersion":1,"id":"tickets","version":1,"name":"Tickets","mark":"TI","line":"Find tickets","does":"Finds tickets.","changes":"Can comment.",
         "address":"https://mcp.example.com/mcp","signIn":{"kind":"browser"}}
        """;

    [Fact]
    public void EveryShippedConnectorReads()
    {
        var catalog = ShippedConnectors.Load();

        Assert.Empty(catalog.Problems);
        Assert.Equal(
            ["angular", "astro", "bun", "chrome-devtools", "cloudflare-docs", "context7", "deepwiki", "exa", "grep", "hugging-face", "mdn", "microsoft-learn", "mobile", "openai-docs", "playwright", "primer", "svelte"],
            catalog.Manifests.Select(manifest => manifest.Id).Order(StringComparer.Ordinal));
        Assert.All(catalog.Manifests, manifest => Assert.NotEmpty(manifest.TryAsking ?? []));
    }

    /// <summary>Owner decision: apps that need a sign-in wait for a design of their own (docs/design/connections-with-sign-in.md).</summary>
    [Fact]
    public void EveryShippedConnectorOnTheInternetIsOpenAndOnlyLooks() =>
        Assert.All(ShippedConnectors.Load().Manifests.Where(manifest => manifest.Local is null), manifest =>
        {
            Assert.Equal(ConnectorSignIn.None, manifest.SignInKind);
            Assert.False(manifest.CanChange, manifest.Id);
            // Several of these servers do not say that a tool only reads: without Waymark's word it would count as a change and stay hidden.
            Assert.NotEmpty(manifest.Tools!);
            Assert.All(manifest.Tools!, tool => Assert.Equal((ConnectorToolKind.Look, false), (tool.Value.KindOf(), string.IsNullOrWhiteSpace(tool.Value.Label))));
        });

    [Fact]
    public void EveryShippedAppThatRunsHereSaysWhatEachToolDoes() =>
        Assert.All(ShippedConnectors.Load().Manifests.Where(manifest => manifest.Local is not null), manifest =>
        {
            Assert.Equal(ConnectorSignIn.None, manifest.SignInKind);
            Assert.True(LocalAppRules.IsProgram(manifest.Address));
            Assert.All(manifest.Tools!, tool => Assert.True(tool.Value.Hide || (tool.Value.KindOf() is not null && !string.IsNullOrWhiteSpace(tool.Value.Label)), tool.Key));
            // The choice between looking and changing is offered exactly when there is something to change.
            Assert.Equal(manifest.Tools!.Any(tool => tool.Value.KindOf() == ConnectorToolKind.Change), manifest.CanChange);
        });

    [Fact]
    public void EveryShippedConnectorHasAMarkOfItsOwn()
    {
        var marks = ShippedConnectors.Load().Manifests.Select(manifest => manifest.Mark).ToList();

        Assert.Equal(marks.Count, marks.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void ABrokenManifestDropsOnlyItself()
    {
        var catalog = ConnectorManifests.Read(new Dictionary<string, string> { ["a.json"] = "{", ["b.json"] = Good, ["c.json"] = Good, ["d.json"] = Good.Replace("\"mark\"", "\"marc\"", StringComparison.Ordinal) });

        Assert.Equal("tickets", Assert.Single(catalog.Manifests).Id);
        Assert.Equal(3, catalog.Problems.Count);
        Assert.Contains(catalog.Problems, problem => problem.Contains("used twice", StringComparison.Ordinal));
        Assert.NotNull(catalog.Find("tickets"));
        Assert.Null(catalog.Find("nothing"));
        Assert.Null(catalog.Find(null));
    }

    [Theory]
    [InlineData("\"schemaVersion\":1", "\"schemaVersion\":2", "schema version")]
    [InlineData("\"version\":1,", "\"version\":0,", "version starts at 1")]
    [InlineData("\"id\":\"tickets\"", "\"id\":\"Tick ets\"", "the id must be")]
    [InlineData("\"does\":\"Finds tickets.\"", "\"does\":\"\"", "are required")]
    [InlineData("\"mark\":\"TI\"", "\"mark\":\"TIC\"", "two characters")]
    [InlineData("https://mcp", "http://mcp", "https://")]
    [InlineData("\"kind\":\"browser\"", "\"kind\":\"magic\"", "signIn.kind")]
    [InlineData("\"kind\":\"browser\"", "\"kind\":\"browser\",\"help\":\"javascript:x\"", "signIn.help")]
    public void AMistakeIsNamed(string find, string with, string expected) =>
        Assert.Contains(expected, Assert.Single(ConnectorManifests.Read(new Dictionary<string, string> { ["x.json"] = Good.Replace(find, with, StringComparison.Ordinal) }).Problems), StringComparison.Ordinal);

    [Fact]
    public void AManifestWithoutChangesOffersNoChoice()
    {
        Assert.False(ConnectorSamples.Manifest(changes: null).CanChange);
        Assert.True(ConnectorSamples.Manifest().CanChange);
    }
}
