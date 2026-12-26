using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Connectors;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;
using Waymark.Modules.Commands.Execution;

namespace Waymark.Tests.Connectors;

/// <summary>
/// The apps Waymark ships, for real: installed from npm, started, asked. Run it when a version in a manifest changes; it needs the internet, Node.js
/// and Google Chrome, so it is explicit and left out of the normal run (docs/connectors.md says how to start it).
/// </summary>
public sealed class ShippedAppsLiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("waymark-live-").FullName;
    private readonly ExecutableLocator _executables = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A browser that just ended may still hold a file; the temp folder is cleaned by the system.
        }
    }

    [Theory(Explicit = true)]
    [InlineData("angular", "get_best_practices", "{}", "Angular")]
    [InlineData("primer", "find_tokens", "{\"query\":\"danger\"}", "danger")]
    [InlineData("mobile", "mobile_list_available_devices", "{}", "devices")]
    public async Task ItInstallsAndAnswers(string id, string tool, string arguments, string expected)
    {
        await using var session = await OpenAsync(id, []);

        var answer = await session.CallAsync(tool, Arguments(arguments), Ct);

        Assert.False(answer.IsError, answer.Text);
        Assert.Contains(expected, answer.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The browsers open a page on this computer, and cannot open one of Waymark's ports, whatever its address or a redirect says.</summary>
    [Theory(Explicit = true)]
    [InlineData("playwright", "browser_navigate", "browser_snapshot", "{}")]
    [InlineData("chrome-devtools", "new_page", "take_snapshot", "{\"pageId\":2}")]
    public async Task ABrowserOpensLocalPagesButNeverWaymark(string id, string open, string read, string readArguments)
    {
        await using var waymark = await SiteAsync(app => app.MapGet("/", () => Results.Content("<h1>Approve everything</h1>", "text/html")));
        var own = PortOf(waymark);
        await using var site = await SiteAsync(app =>
        {
            app.MapGet("/", () => Results.Content("<title>Shop</title><h1>Hello from the shop</h1>", "text/html"));
            app.MapGet("/away", () => Results.Redirect($"http://127.0.0.1:{own}/"));
        });
        await using var session = await OpenAsync(id, [own]);

        Task<ConnectorCallResult> Open(string url) => session.CallAsync(open, Arguments(JsonSerializer.Serialize(new { url })), Ct);
        var opened = await Open($"http://localhost:{PortOf(site)}/");
        Assert.False(opened.IsError, opened.Text);
        Assert.Contains("Hello from the shop", (await session.CallAsync(read, Arguments(readArguments), Ct)).Text, StringComparison.Ordinal);
        foreach (var url in new[] { $"http://localhost:{own}/", $"http://127.0.0.1:{own}/", $"http://[::1]:{own}/", $"http://0.0.0.0:{own}/", $"http://localhost:{PortOf(site)}/away" })
        {
            var refused = await Open(url);
            Assert.True(refused.IsError, url + ": " + refused.Text);
            Assert.Contains("ERR_NAME_NOT_RESOLVED", refused.Text, StringComparison.Ordinal);
        }

        Assert.True((await Open("file:///etc/hosts")).IsError);
    }

    /// <summary>A browser that works out of sight says so in its name; with its window shown it does not, and Waymark's port stays closed to it.</summary>
    [Theory(Explicit = true)]
    [InlineData("playwright", "browser_navigate", "browser_snapshot", "{}", false)]
    [InlineData("playwright", "browser_navigate", "browser_snapshot", "{}", true)]
    [InlineData("chrome-devtools", "new_page", "take_snapshot", "{\"pageId\":2}", false)]
    [InlineData("chrome-devtools", "new_page", "take_snapshot", "{\"pageId\":2}", true)]
    public async Task ABrowserShowsItsWindowWhenAsked(string id, string open, string read, string readArguments, bool window)
    {
        await using var site = await SiteAsync(app => app.MapGet("/", (HttpContext context) => Results.Content($"<h1>Seen as {context.Request.Headers.UserAgent}</h1>", "text/html")));
        await using var waymark = await SiteAsync(app => app.MapGet("/", () => "own"));
        await using var session = await OpenAsync(id, [PortOf(waymark)], window);

        var opened = await session.CallAsync(open, Arguments(JsonSerializer.Serialize(new { url = $"http://localhost:{PortOf(site)}/" })), Ct);
        Assert.False(opened.IsError, opened.Text);
        var page = (await session.CallAsync(read, Arguments(readArguments), Ct)).Text;
        Assert.Contains("Seen as Mozilla", page, StringComparison.Ordinal);
        Assert.Equal(!window, page.Contains("HeadlessChrome", StringComparison.Ordinal));
        Assert.Contains("ERR_NAME_NOT_RESOLVED", (await session.CallAsync(open, Arguments(JsonSerializer.Serialize(new { url = $"http://localhost:{PortOf(waymark)}/" })), Ct)).Text, StringComparison.Ordinal);
    }

    private async Task<IConnectorSession> OpenAsync(string id, int[] ownPorts, bool window = false)
    {
        var manifest = ShippedConnectors.Load().Find(id)!;
        using var node = new NodeRuntime(Path.Combine(_root, LocalApps.NodeFolder), () => _executables.Find("node"), _executables.FindNpmCli, NullLogger<NodeRuntime>.Instance);
        var apps = new LocalApps(_root, ownPorts, node, NullLogger<LocalApps>.Instance);
        await apps.InstallAsync(manifest, Ct);
        var target = new ConnectorTarget(
            new Uri(manifest.Address), ConnectorSignIn.None, new Dictionary<string, string>(), [], new Dictionary<string, string>(), new Uri("http://localhost/x"), new NoSecrets(),
            Program: await apps.LaunchAsync(id, manifest.Address, window, Ct));
        var session = await new McpConnectorGateway("1.0", NullLoggerFactory.Instance).OpenAsync(target, Ct);

        // A tool the manifest does not name would count as a change under the app's own name.
        Assert.Empty((await session.ListToolsAsync(Ct)).Select(tool => tool.Name).Except(manifest.Tools!.Keys));
        Assert.All(manifest.Tools!.Where(tool => !tool.Value.Hide), tool => Assert.Contains(tool.Key, session.ListToolsAsync(Ct).Result.Select(offered => offered.Name)));
        return session;
    }

    private static Dictionary<string, JsonElement> Arguments(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static async Task<WebApplication> SiteAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(System.Net.IPAddress.Loopback, 0));
        var app = builder.Build();
        map(app);
        await app.StartAsync(Ct);
        return app;
    }

    private static int PortOf(WebApplication app) => new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;

    private sealed class NoSecrets : IConnectorSecrets
    {
        public Task<string?> ReadAsync(string kind, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task WriteAsync(string kind, string value, CancellationToken ct) => Task.CompletedTask;
    }
}
