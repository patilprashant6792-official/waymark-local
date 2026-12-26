using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Waymark.Host.Edge;

namespace Waymark.Tests.Edge;

/// <summary>A mistyped address of the admin UI shows a page; OAuth and MCP clients keep what they had. Against a real server, because it is about routing.</summary>
public sealed class AdminErrorPagesTests : IAsyncLifetime
{
    private const string TunnelHeader = "X-Tunnel";
    private WebApplication? _app;
    private HttpClient? _http;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.UseAdminErrorPage(IsAdmin);
        _app.UseAdminNotFoundPage(IsAdmin);
        _app.MapGet(AdminErrorPages.NotFoundPath, () => "the not-found page");
        _app.MapGet(AdminErrorPages.ErrorPath, () => "the error page");
        _app.MapGet("/fine", () => "fine");
        _app.MapGet("/refused", () => Results.StatusCode(StatusCodes.Status403Forbidden));
        _app.MapGet("/own-words", () => Results.Text("gone for good", statusCode: StatusCodes.Status404NotFound));
        _app.MapGet("/fails", string () => throw new InvalidOperationException("broken"));
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()) };

        static bool IsAdmin(HttpContext context) => !context.Request.Headers.ContainsKey(TunnelHeader);
    }

    public async ValueTask DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("/nope")]
    [InlineData("/connectors/nonexistent")]
    [InlineData("/connectors/connect/")]
    public async Task AnAddressThatLeadsNowhereShowsThePageAndStaysA404(string path) =>
        Assert.Equal((HttpStatusCode.NotFound, "the not-found page"), await AskAsync(path));

    [Theory]
    [InlineData("/fine", HttpStatusCode.OK, "fine")]
    [InlineData("/refused", HttpStatusCode.Forbidden, "")]
    [InlineData("/own-words", HttpStatusCode.NotFound, "gone for good")]
    public async Task EveryOtherAnswerStaysAsItIs(string path, HttpStatusCode status, string body) => Assert.Equal((status, body), await AskAsync(path));

    [Fact]
    public async Task OnlyReadingAPageShowsIt() => Assert.Equal((HttpStatusCode.NotFound, string.Empty), await AskAsync("/nope", HttpMethod.Post));

    [Fact]
    public async Task AnMcpClientSeesThePlainStatus() => Assert.Equal((HttpStatusCode.NotFound, string.Empty), await AskAsync("/nope", tunnel: true));

    [Fact]
    public async Task AFailedRequestShowsTheErrorPageToTheOwnerAndJsonToTheRest()
    {
        Assert.Equal((HttpStatusCode.InternalServerError, "the error page"), await AskAsync("/fails"));
        Assert.Equal((HttpStatusCode.InternalServerError, "{\"error\":\"server_error\"}"), await AskAsync("/fails", tunnel: true));
    }

    private async Task<(HttpStatusCode Status, string Body)> AskAsync(string path, HttpMethod? method = null, bool tunnel = false)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (tunnel)
        {
            request.Headers.Add(TunnelHeader, "1");
        }

        using var response = await _http!.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }
}
