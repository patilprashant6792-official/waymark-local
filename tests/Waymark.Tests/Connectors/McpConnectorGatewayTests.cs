using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Protocol;
using Waymark.Connectors;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;

namespace Waymark.Tests.Connectors;

/// <summary>
/// The way to a vendor's app, against a real MCP server on this computer. Its one tool is in no registry: a filter lists and answers it, which is
/// also how Waymark's own pipeline offers connector tools, so this proves the SDK lets a filter do that.
/// </summary>
public sealed class McpConnectorGatewayTests : IAsyncLifetime
{
    private WebApplication? _app;
    private Uri? _address;
    private string? _authorization;
    private string? _header;

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Services.AddMcpServer(options => options.Capabilities = new ServerCapabilities { Tools = new ToolsCapability() })
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<Placeholder>()
            .WithRequestFilters(filters => filters
                .AddListToolsFilter(next => async (context, ct) =>
                {
                    var result = await next(context, ct);
                    result.Tools =
                    [
                        new Tool
                        {
                            Name = "find_tickets",
                            Description = "Finds tickets.",
                            InputSchema = JsonSerializer.Deserialize<JsonElement>(ConnectorSamples.ReadOnlyJson),
                            Annotations = new ToolAnnotations { ReadOnlyHint = true, Title = "Find" },
                        },
                    ];
                    return result;
                })
                .AddCallToolFilter(next => (context, ct) => context.Params!.Name == "find_tickets"
                    ? ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "found " + context.Params.Arguments!["query"].GetString() }] })
                    : next(context, ct)));
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            _authorization = context.Request.Headers.Authorization;
            _header = context.Request.Headers["X-Org"];
            if (context.Request.Path == "/moved")
            {
                context.Response.Redirect("/mcp", permanent: false, preserveMethod: true);
                return;
            }

            if (_authorization == "Bearer wrong")
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next(context);
        });
        _app.MapMcp("/mcp");
        await _app.StartAsync(Ct);
        _address = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/mcp");
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ItListsAndCallsTheAppsToolsWithTheOwnersSignIn()
    {
        await using var session = await Gateway().OpenAsync(Target("right"), Ct);

        var tool = Assert.Single(await session.ListToolsAsync(Ct));
        var answer = await session.CallAsync("find_tickets", new Dictionary<string, JsonElement> { ["query"] = JsonSerializer.SerializeToElement("login") }, Ct);

        Assert.Equal(("find_tickets", "Find", true), (tool.Name, tool.Title, tool.ReadOnly));
        Assert.Equal(new ConnectorCallResult("found login", false), answer);
        Assert.Equal(("Bearer right", "acme"), (_authorization, _header));
    }

    [Fact]
    public async Task ASignInTheAppDoesNotAcceptIsSaidAsThat() =>
        await Assert.ThrowsAsync<ConnectorSignedOutException>(() => Gateway().OpenAsync(Target("wrong"), Ct));

    [Fact]
    public async Task AMissingTokenIsASignOutBeforeAnyCall()
    {
        await Assert.ThrowsAsync<ConnectorSignedOutException>(() => Gateway().OpenAsync(Target(null), Ct));
        Assert.Null(_authorization);
    }

    [Fact]
    public async Task AnAddressOnThisComputerIsNotReachedWithTheRealHandler()
    {
        var gateway = new McpConnectorGateway("1.0", NullLoggerFactory.Instance);

        await Assert.ThrowsAsync<ConnectorUnavailableException>(() => gateway.OpenAsync(Target("right"), Ct));
        Assert.Null(_authorization);
    }

    [Fact]
    public async Task AnAppOnThisComputerIsUsedWhenTheOwnerChoseThat()
    {
        // By name and by number: the server listens on 127.0.0.1 only.
        foreach (var address in new[] { _address!, new UriBuilder(_address!) { Host = "localhost" }.Uri })
        {
            await using var session = await RealGateway().OpenAsync(Local(address), Ct);
            var answer = await session.CallAsync("find_tickets", new Dictionary<string, JsonElement> { ["query"] = JsonSerializer.SerializeToElement("login") }, Ct);

            Assert.Equal("found login", answer.Text);
        }
    }

    [Fact]
    public async Task WaymarksOwnPortsAreNeverAnApp()
    {
        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => RealGateway(_address!.Port).OpenAsync(Local(_address!), Ct));

        Assert.Contains("Waymark's own", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAppThatDoesNotRunIsSaidWithItsPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var error = await Assert.ThrowsAsync<ConnectorUnavailableException>(() => RealGateway().OpenAsync(Local(new Uri($"http://localhost:{port}/mcp")), Ct));

        Assert.Contains($"Nothing answers on port {port}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAppOnThisComputerCannotSendWaymarkElsewhere() =>
        await Assert.ThrowsAsync<ConnectorUnavailableException>(() => RealGateway().OpenAsync(Local(new Uri(_address!, "/moved")), Ct));

    [Fact]
    public async Task AnInternetAddressIsNotAnAppOnThisComputer() =>
        await Assert.ThrowsAsync<ConnectorUnavailableException>(() => RealGateway().OpenAsync(Local(new Uri("https://mcp.example.com/mcp")), Ct));

    [Fact]
    public void AFailureIsEitherASignOutOrUnavailable()
    {
        var signedOut = new ConnectorSignedOutException("out");

        Assert.Same(signedOut, McpConnectorGateway.Translate(new InvalidOperationException("wrapped", signedOut)));
        Assert.IsType<ConnectorSignedOutException>(McpConnectorGateway.Translate(new HttpRequestException("x", null, HttpStatusCode.Unauthorized)));
        Assert.IsType<ConnectorUnavailableException>(McpConnectorGateway.Translate(new HttpRequestException("x", null, HttpStatusCode.BadGateway)));
        Assert.Equal("The app did not answer in time.", McpConnectorGateway.Translate(new TimeoutException()).Message);
    }

    [Fact]
    public void AResultKeepsItsTextAndNamesWhatIsLeftOut()
    {
        Assert.Equal(
            "a\n\nb",
            McpConnectorGateway.TextOf(new CallToolResult { Content = [new TextContentBlock { Text = "a" }, new EmbeddedResourceBlock { Resource = new TextResourceContents { Uri = "x:y", Text = "b" } }] }));
        Assert.Equal("{\"n\":1}", McpConnectorGateway.TextOf(new CallToolResult { StructuredContent = JsonSerializer.Deserialize<JsonElement>("{\"n\":1}") }));
        Assert.Equal(string.Empty, McpConnectorGateway.TextOf(new CallToolResult()));
    }

    [Fact]
    public void OnlyPublicAddressesOfANameAreUsed()
    {
        IPAddress inside = IPAddress.Parse("10.0.0.1"), outside = IPAddress.Parse("8.8.8.8");

        Assert.Equal([outside], PublicInternetHandler.Allowed("x", [inside, outside]));
        Assert.Throws<HttpRequestException>(() => PublicInternetHandler.Allowed("x", [inside]));
        Assert.Throws<HttpRequestException>(() => PublicInternetHandler.Allowed("x", []));
    }

    [Fact]
    public async Task TheKeptSignInSurvivesAndRubbishCountsAsNone()
    {
        var secrets = new MemorySecrets();
        var cache = new ConnectorSignInCache(secrets);
        Assert.Null(await cache.GetTokensAsync(Ct));

        await cache.StoreTokensAsync(new TokenContainer { AccessToken = "first", TokenType = "Bearer", RefreshToken = "again", ExpiresIn = 60, ObtainedAt = DateTimeOffset.UnixEpoch, Scope = "read" }, Ct);
        var back = await cache.GetTokensAsync(Ct);

        Assert.Equal(("first", "again", 60, DateTimeOffset.UnixEpoch, "read"), (back!.AccessToken, back.RefreshToken, back.ExpiresIn, back.ObtainedAt, back.Scope));
        secrets.Values[ConnectorSecrets.Tokens] = "not json";
        Assert.Null(await cache.GetTokensAsync(Ct));
        secrets.Values[ConnectorSecrets.Tokens] = "{}";
        Assert.Null(await cache.GetTokensAsync(Ct));
    }

    private static McpConnectorGateway Gateway() => new("1.0", NullLoggerFactory.Instance, () => new SocketsHttpHandler());

    private static McpConnectorGateway RealGateway(params int[] ownPorts) => new("1.0", NullLoggerFactory.Instance, ownPorts: ownPorts);

    private ConnectorTarget Local(Uri address) => Target(null) with { Address = address, SignIn = ConnectorSignIn.None, Local = true };

    private ConnectorTarget Target(string? value)
    {
        var secrets = new MemorySecrets();
        if (value is not null)
        {
            secrets.Values[ConnectorSecrets.Token] = value;
        }

        return new ConnectorTarget(_address!, ConnectorSignIn.Token, new Dictionary<string, string> { ["X-Org"] = "acme" }, [], new Dictionary<string, string>(), new Uri("http://localhost/x"), secrets);
    }

    [ModelContextProtocol.Server.McpServerToolType]
    public sealed class Placeholder
    {
        [ModelContextProtocol.Server.McpServerTool(Name = "registered")]
        public static string Registered() => "registered";
    }

    private sealed class MemorySecrets : IConnectorSecrets
    {
        public Dictionary<string, string> Values { get; } = [];

        public Task<string?> ReadAsync(string kind, CancellationToken ct) => Task.FromResult(Values.GetValueOrDefault(kind));

        public Task WriteAsync(string kind, string value, CancellationToken ct)
        {
            Values[kind] = value;
            return Task.CompletedTask;
        }
    }
}
