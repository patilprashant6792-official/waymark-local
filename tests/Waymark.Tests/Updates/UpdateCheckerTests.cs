using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Host.Updates;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Updates;

public sealed class UpdateCheckerTests
{
    private static readonly BuildSource Source = new("octo", "waymark", new string('a', 40));
    private const string Ahead = """{"status":"ahead","ahead_by":3}""";

    private static async Task<(UpdateAnswer Answer, List<string> Paths)> CheckAsync(params Func<HttpRequestMessage, HttpResponseMessage>[] script)
    {
        using var handler = new StubHttpHandler(script);
        var answer = await new UpdateChecker(new Factory(handler), NullLogger<UpdateChecker>.Instance).CheckAsync(Source, TestContext.Current.CancellationToken);
        return (answer, handler.Requests.Select(sent => sent.Request.RequestUri!.PathAndQuery).ToList());
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        _ => StubHttpHandler.Json(status, body);

    [Fact]
    public async Task MainAheadWithAPassedBuildIsNewer()
    {
        var (answer, paths) = await CheckAsync(
            Json(Ahead),
            Json("""{"check_runs":[{"status":"completed","conclusion":"success"},{"status":"completed","conclusion":"skipped"},{"status":"completed","conclusion":"neutral"}]}"""));

        Assert.Equal(UpdateAnswer.Newer, answer);
        Assert.Equal(
            [$"/repos/octo/waymark/compare/{Source.Commit}...main?per_page=1&page=2", "/repos/octo/waymark/commits/main/check-runs?per_page=100"],
            paths);
    }

    // GitHub sometimes starts no build for a merge; that commit must still reach the users.
    [Fact]
    public async Task MainAheadWithoutAnyBuildIsNewer() =>
        Assert.Equal(UpdateAnswer.Newer, (await CheckAsync(Json(Ahead), Json("""{"total_count":0,"check_runs":[]}"""))).Answer);

    [Theory]
    [InlineData("""{"check_runs":[{"status":"in_progress","conclusion":null}]}""")]
    [InlineData("""{"check_runs":[{"status":"completed","conclusion":"success"},{"status":"completed","conclusion":"failure"}]}""")]
    [InlineData("""{"check_runs":[{"status":"completed","conclusion":"cancelled"}]}""")]
    [InlineData("""{"check_runs":[1]}""")]
    [InlineData("""{"check_runs":5}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task ABuildThatHasNotPassedIsNotAnnounced(string checks) =>
        Assert.Equal(UpdateAnswer.Unknown, (await CheckAsync(Json(Ahead), Json(checks))).Answer);

    [Theory]
    [InlineData("identical")]
    [InlineData("behind")]
    [InlineData("diverged")]
    public async Task NothingNewOnMainIsCurrentAfterOneCall(string status)
    {
        var (answer, paths) = await CheckAsync(Json($$"""{"status":"{{status}}"}"""));

        Assert.Equal(UpdateAnswer.Current, answer);
        Assert.Single(paths);
    }

    [Fact]
    public async Task ACommitGitHubDoesNotHaveIsCurrent() =>
        Assert.Equal(UpdateAnswer.Current, (await CheckAsync(Json("""{"message":"Not Found"}""", HttpStatusCode.NotFound))).Answer);

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ARefusedCallIsUnknown(HttpStatusCode status)
    {
        Assert.Equal(UpdateAnswer.Unknown, (await CheckAsync(Json("{}", status))).Answer);
        Assert.Equal(UpdateAnswer.Unknown, (await CheckAsync(Json(Ahead), Json("{}", status))).Answer);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"status":7}""")]
    public async Task AComparisonThatCannotBeReadIsUnknown(string body) =>
        Assert.Equal(UpdateAnswer.Unknown, (await CheckAsync(Json(body))).Answer);

    [Fact]
    public async Task OfflineAndTimeoutsAreUnknown()
    {
        Assert.Equal(UpdateAnswer.Unknown, (await CheckAsync(_ => throw new HttpRequestException("offline"))).Answer);
        Assert.Equal(UpdateAnswer.Unknown, (await CheckAsync(_ => throw new TaskCanceledException("timeout"))).Answer);
    }

    [Fact]
    public async Task StoppingIsNotTakenForATimeout()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        // The real handler gives up when its token is cancelled; the stub does not look at it, so its script does.
        using var handler = new StubHttpHandler(_ => throw new OperationCanceledException(cancel.Token));
        var checker = new UpdateChecker(new Factory(handler), NullLogger<UpdateChecker>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checker.CheckAsync(Source, cancel.Token));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(UpdateChecker.HttpClientName, name);
            return new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.github.com/") };
        }
    }
}
