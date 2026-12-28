using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Host.Updates;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Updates;

public sealed class PackageUpdateCheckerTests
{
    private static readonly BuildSource Source = new("octo", "waymark", new string('a', 40));

    private static async Task<UpdateAnswer> CheckAsync(string installed, Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        using var handler = new StubHttpHandler(answer);
        var result = await new PackageUpdateChecker(new Factory(handler), installed, NullLogger<PackageUpdateChecker>.Instance)
            .CheckAsync(Source, TestContext.Current.CancellationToken);
        Assert.All(handler.Requests, sent => Assert.Equal("/v3-flatcontainer/waymark.local/index.json", sent.Request.RequestUri!.PathAndQuery));
        return result;
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Versions(params string[] versions) =>
        _ => StubHttpHandler.Json(HttpStatusCode.OK, $$"""{"versions":[{{string.Join(',', versions.Select(version => $"\"{version}\""))}}]}""");

    [Theory]
    [InlineData("0.8.0", UpdateAnswer.Newer)]
    [InlineData("0.7.1", UpdateAnswer.Newer)]
    // Numbers, not text: 0.10 is newer than 0.7.
    [InlineData("0.10.0", UpdateAnswer.Newer)]
    [InlineData("0.7.0", UpdateAnswer.Current)]
    [InlineData("0.6.0", UpdateAnswer.Current)]
    // Someone who runs a release is not sent to a preview.
    [InlineData("0.8.0-preview.1", UpdateAnswer.Current)]
    public async Task APublishedVersionIsCompared(string published, UpdateAnswer expected) =>
        Assert.Equal(expected, await CheckAsync("0.7.0", Versions("0.7.0", published)));

    [Fact]
    public async Task APreviewIsFollowedByNewerPreviewsAndItsRelease()
    {
        Assert.Equal(UpdateAnswer.Newer, await CheckAsync("0.8.0-preview.1", Versions("0.8.0-preview.2")));
        Assert.Equal(UpdateAnswer.Newer, await CheckAsync("0.8.0-preview.1", Versions("0.8.0")));
        Assert.Equal(UpdateAnswer.Current, await CheckAsync("0.8.0-preview.1", Versions("0.7.0")));
    }

    [Fact]
    public async Task APackageThatIsNotPublishedIsCurrent() =>
        Assert.Equal(UpdateAnswer.Current, await CheckAsync("0.7.0", _ => StubHttpHandler.Json(HttpStatusCode.NotFound, "")));

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"versions":7}""")]
    [InlineData("""{"versions":[]}""")]
    [InlineData("""{"versions":[7,"not a version"]}""")]
    public async Task AnAnswerThatCannotBeReadIsUnknown(string body) =>
        Assert.Equal(UpdateAnswer.Unknown, await CheckAsync("0.7.0", _ => StubHttpHandler.Json(HttpStatusCode.OK, body)));

    [Fact]
    public async Task ARefusedCallOfflineAndTimeoutsAreUnknown()
    {
        Assert.Equal(UpdateAnswer.Unknown, await CheckAsync("0.7.0", _ => StubHttpHandler.Json(HttpStatusCode.ServiceUnavailable, "")));
        Assert.Equal(UpdateAnswer.Unknown, await CheckAsync("0.7.0", _ => throw new HttpRequestException("offline")));
        Assert.Equal(UpdateAnswer.Unknown, await CheckAsync("0.7.0", _ => throw new TaskCanceledException("timeout")));
    }

    [Fact]
    public async Task AnInstalledVersionThatCannotBeReadAsksNothing() =>
        Assert.Equal(UpdateAnswer.Unknown, await CheckAsync("unknown", _ => throw new InvalidOperationException("nothing should be sent")));

    [Fact]
    public async Task StoppingIsNotTakenForATimeout()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        using var handler = new StubHttpHandler(_ => throw new OperationCanceledException(cancel.Token));
        var checker = new PackageUpdateChecker(new Factory(handler), "0.7.0", NullLogger<PackageUpdateChecker>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checker.CheckAsync(Source, cancel.Token));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(PackageUpdateChecker.HttpClientName, name);
            return new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.nuget.org/") };
        }
    }
}
