using System.Text.Json;
using Waymark.Connectors;
using Waymark.Core.Connectors;

namespace Waymark.Tests.Connectors;

/// <summary>The rules of apps Waymark installs: which package exactly, which Node.js, and what a manifest may say.</summary>
public sealed class LocalAppRulesTests
{
    // The lock npm writes for Chrome DevTools, shortened to what counts. Its digest was also computed outside Waymark, with npm 9 to 12.
    private const string DevToolsLock = """
        {"lockfileVersion":3,"packages":{"":{"dependencies":{"chrome-devtools-mcp":"1.17.0"}},
         "node_modules/chrome-devtools-mcp":{"version":"1.17.0","resolved":"https://registry.npmjs.org/chrome-devtools-mcp/-/chrome-devtools-mcp-1.17.0.tgz",
         "integrity":"sha512-ak40ip3Q5hp9U45Dta4nKM1rmG1PhKO66JoQvR1jCdfqK8m/HWPxEhXC9LZT4VVenAUkNjkfnYCjrisX53rHPg=="}}}
        """;

    private static LocalApp App => ConnectorSamples.Installed().Local!;

    [Fact]
    public void TheAddressSaysWhichPackageVersionAndTree()
    {
        var address = LocalAppRules.AddressOf(App with { Package = "@playwright/mcp", Version = "0.0.88" });

        Assert.Equal("npm:@playwright/mcp@0.0.88#aaaaaaaa", address);
        Assert.Equal("@playwright/mcp 0.0.88", LocalAppRules.TextOf(address));
        Assert.Equal("0.0.88-aaaaaaaa", LocalAppRules.FolderOf(address));
        Assert.True(LocalAppRules.IsProgram(address));
        Assert.True(new Uri(address).IsAbsoluteUri);
        Assert.False(ConnectorRules.IsLocal(new Uri(address)));
    }

    [Theory]
    [InlineData("https://mcp.example.com/mcp")]
    [InlineData("npm:../../etc@1.0.0#aaaaaaaa")]
    [InlineData("npm:x@1.0.0/../..#aaaaaaaa")]
    [InlineData("npm:x@latest#aaaaaaaa")]
    [InlineData("npm:x@1.0.0")]
    [InlineData("")]
    [InlineData(null)]
    public void AnythingElseNamesNoFolder(string? address) => Assert.Null(LocalAppRules.FolderOf(address));

    [Theory]
    [InlineData("22.22.3", true)]
    [InlineData("22.22.2", false)]
    [InlineData("24.15.0", true)]
    [InlineData("24.14.9", false)]
    [InlineData("25.9.0", false)]
    [InlineData("26.0.0", true)]
    [InlineData("27.1.0", true)]
    [InlineData("20.19.0", false)]
    public void OnlyANodeTheAppSupportsFits(string node, bool fits) => Assert.Equal(fits, LocalAppRules.NodeFits(["22.22.3", "24.15.0", "26.0.0"], Version.Parse(node)));

    [Theory]
    [InlineData("v22.24.0\n", "22.24.0")]
    [InlineData("v27.0.0-nightly2026", "27.0.0")]
    [InlineData("command not found", null)]
    [InlineData(null, null)]
    public void NodesOwnWordIsRead(string? printed, string? expected) => Assert.Equal(expected, LocalAppRules.NodeVersion(printed)?.ToString());

    [Fact]
    public void TheDigestIsTheTestedOne() =>
        Assert.Equal(ShippedConnectors.Load().Find("chrome-devtools")!.Local!.Digest, LocalAppRules.DigestOf(DevToolsLock));

    [Fact]
    public void TheDigestIgnoresOrderAndCopiesAndNoticesAnyOtherPackage()
    {
        static string Lock(params string[] entries) => "{\"packages\":{\"\":{}," + string.Join(',', entries) + "}}";
        static string Entry(string path, string version = "1.0.0", string sum = "sha512-x", string from = "https://registry.npmjs.org/a.tgz") =>
            $"\"{path}\":{{\"version\":\"{version}\",\"resolved\":\"{from}\",\"integrity\":\"{sum}\"}}";
        var digest = LocalAppRules.DigestOf(Lock(Entry("node_modules/a"), Entry("node_modules/@s/b")));

        Assert.Matches("^[0-9a-f]{64}$", digest);
        Assert.Equal(digest, LocalAppRules.DigestOf(Lock(Entry("node_modules/@s/b"), Entry("node_modules/a"), Entry("node_modules/@s/b/node_modules/a"))));
        Assert.NotEqual(digest, LocalAppRules.DigestOf(Lock(Entry("node_modules/a", "1.0.1"), Entry("node_modules/@s/b"))));
        Assert.NotEqual(digest, LocalAppRules.DigestOf(Lock(Entry("node_modules/a", sum: "sha512-y"), Entry("node_modules/@s/b"))));
        Assert.Null(LocalAppRules.DigestOf(Lock(Entry("node_modules/a", from: "https://evil.example/a.tgz"))));
        Assert.Null(LocalAppRules.DigestOf(Lock(Entry("node_modules/a", sum: "sha1-x"))));
        Assert.Null(LocalAppRules.DigestOf("{\"packages\":{\"\":{}}}"));
        Assert.Null(LocalAppRules.DigestOf("{}"));
        Assert.Null(LocalAppRules.DigestOf("not json"));
    }

    [Fact]
    public void AMistakeInTheLocalPartIsNamed()
    {
        Assert.Empty(LocalAppRules.Errors(App));
        var config = JsonSerializer.SerializeToElement(new { a = 1 });
        Assert.Empty(LocalAppRules.Errors(App with { Args = ["--config", "{config}", "{files}", "{blockWaymark}"], Config = config }));
        (LocalApp App, string Says)[] wrong =
        [
            (App with { Package = "../x" }, "exact npm package"),
            (App with { Version = "latest" }, "exact npm package"),
            (App with { Version = "^1.0.0" }, "exact npm package"),
            (App with { Page = "http://x" }, "https page"),
            (App with { SizeMb = 0 }, "sizeMb"),
            (App with { Entry = "node_modules/../../x.js" }, "entry"),
            (App with { Entry = "/bin/sh" }, "entry"),
            (App with { Node = [] }, "node must"),
            (App with { Node = ["20"] }, "node must"),
            (App with { ResolvedOn = "yesterday" }, "resolvedOn"),
            (App with { Digest = "abc" }, "digest"),
            (App with { Args = ["{home}"] }, "args know"),
            (App with { Args = ["{config}"] }, "go together"),
            (App with { Config = config }, "go together"),
        ];
        Assert.All(wrong, item => Assert.Contains(item.Says, Assert.Single(LocalAppRules.Errors(item.App)), StringComparison.Ordinal));
    }

    [Fact]
    public void AManifestOfAnInstalledAppHasNoAddressOrSignInOfItsOwn()
    {
        const string text = """
            {"schemaVersion":1,"id":"browser","version":1,"name":"Browser","mark":"BR","line":"Use a page","does":"Opens pages.","signIn":{"kind":"none"},
             "local":{"package":"@acme/browser","version":"1.2.3","publisher":"Acme","page":"https://example.com","entry":"node_modules/@acme/browser/cli.js","node":["20.0.0"],
             "sizeMb":5,"resolvedOn":"2026-12-25","digest":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}
            """;
        ConnectorCatalog Read(string json) => ConnectorManifests.Read(new Dictionary<string, string> { ["x.json"] = json });

        Assert.Equal("npm:@acme/browser@1.2.3#aaaaaaaa", Assert.Single(Read(text).Manifests).Address);
        Assert.Contains("no address of its own", Assert.Single(Read(text.Replace("\"signIn\"", "\"address\":\"https://mcp.example.com\",\"signIn\"", StringComparison.Ordinal)).Problems), StringComparison.Ordinal);
        Assert.Contains("no sign-in", Assert.Single(Read(text.Replace("\"none\"", "\"token\"", StringComparison.Ordinal)).Problems), StringComparison.Ordinal);
        Assert.Contains("local: entry", Assert.Single(Read(text.Replace("node_modules/@acme", "@acme", StringComparison.Ordinal)).Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void AHiddenToolIsNeverStored()
    {
        var told = new Dictionary<string, ConnectorManifestTool> { ["add_comment"] = new(Hide: true) };

        var tools = ConnectorRules.Merge(0, "browser", ConnectorAccess.Change, [ConnectorSamples.Find, ConnectorSamples.Comment], null, told);

        Assert.Equal("find_tickets", Assert.Single(tools).RemoteName);
    }

    [Fact]
    public void ABrowserIsKeptFromWaymarksPortsUnderEveryName() =>
        Assert.Equal("--host-resolver-rules=MAP *:47100 ~NOTFOUND,MAP *:47101 ~NOTFOUND", LocalAppRules.BlockArgument([47100, 47101]));

    /// <summary>An agent that could open the page where its calls are approved could approve them: every shipped browser must have the block.</summary>
    [Theory]
    [InlineData("playwright")]
    [InlineData("chrome-devtools")]
    public void EveryShippedBrowserHasTheBlock(string id)
    {
        var app = ShippedConnectors.Load().Find(id)!.Local!;

        Assert.Contains(LocalAppRules.BlockWord, string.Join(' ', app.Args!) + app.Config?.GetRawText(), StringComparison.Ordinal);
        Assert.True(app.SessionPerAgent);
    }

    [Theory]
    [InlineData("playwright")]
    [InlineData("chrome-devtools")]
    public void AShippedBrowserCanShowItsWindowAndKeepsEverythingElse(string id)
    {
        var app = ShippedConnectors.Load().Find(id)!.Local!;
        var shown = LocalAppRules.WithWindow(app);

        Assert.True(LocalAppRules.HidesWindow(app));
        Assert.False(LocalAppRules.HidesWindow(shown));
        static string All(LocalApp of) => string.Join(' ', of.Args!) + of.Config?.GetRawText().Replace(" ", string.Empty, StringComparison.Ordinal).ReplaceLineEndings(string.Empty);
        Assert.Equal(All(app).Replace("--headless ", string.Empty, StringComparison.Ordinal).Replace("\"headless\":true", "\"headless\":false", StringComparison.Ordinal), All(shown));
        Assert.Contains(LocalAppRules.BlockWord, All(shown), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAppWithoutAWindowStaysAsItIs()
    {
        var config = JsonSerializer.SerializeToElement(new { headless = false, note = "headless", list = new[] { 1 } });
        var app = App with { Args = ["--config", "{config}"], Config = config };

        Assert.False(LocalAppRules.HidesWindow(App));
        Assert.False(LocalAppRules.HidesWindow(app));
        Assert.Null(LocalAppRules.WithWindow(App).Args);
        Assert.Equal(config.GetRawText(), LocalAppRules.WithWindow(app).Config!.Value.GetRawText());
    }

    [Theory]
    [InlineData("net::ERR_NAME_NOT_RESOLVED at http://localhost:47100/x", "", true)]
    [InlineData("net::ERR_NAME_NOT_RESOLVED", "\"http://[::1]:47101/\"", true)]
    [InlineData("net::ERR_NAME_NOT_RESOLVED", "\"http://localhost:471001/\"", false)]
    [InlineData("net::ERR_CONNECTION_REFUSED", "\"http://localhost:47100/\"", false)]
    public void OnlyABlockedPageOfWaymarkIsExplained(string answer, string sent, bool explained) =>
        Assert.Equal(explained, LocalAppRules.BlockedNote([47100, 47101], answer, [sent]) is not null);
}
