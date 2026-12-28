using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Host.Agents.Providers;

namespace Waymark.Tests.Agents;

/// <summary>Replies that come as a stream: put together piece by piece, given up only when they fall silent, and as long as the model can write.</summary>
public sealed class AnthropicStreamingTests
{
    private const string Start = "{\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"content\":[],\"stop_reason\":null,\"usage\":{\"input_tokens\":100,\"cache_read_input_tokens\":50,\"cache_creation_input_tokens\":7,\"output_tokens\":1}}}";
    private const string Stop = "{\"type\":\"message_stop\"}";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly List<TimeSpan> _waits = [];

    private AnthropicModelProvider Provider(StubHttpHandler handler, TimeSpan? silence = null) => new(
        new StubHttpFactory(handler),
        AnthropicOptions.Default with { Delay = (wait, _) => { _waits.Add(wait); return Task.CompletedTask; }, MaxSilence = silence ?? TimeSpan.FromSeconds(30) },
        NullLogger<AnthropicModelProvider>.Instance);

    private static ModelRequest Request(string model = "claude-haiku-5-5") => new(model, "s", [new ModelMessage(ModelRole.User, [new ModelText("Go.")])], [AgentSamples.Spec("code_read")]);

    private static string Block(int index, string block) => $"{{\"type\":\"content_block_start\",\"index\":{index},\"content_block\":{block}}}";

    private static string Delta(int index, string delta) => $"{{\"type\":\"content_block_delta\",\"index\":{index},\"delta\":{delta}}}";

    private static string End(string stop, string usage = "{\"output_tokens\":20}") => $"{{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"{stop}\",\"stop_sequence\":null}},\"usage\":{usage}}}";

    private static string Error(string type) => $"{{\"type\":\"error\",\"error\":{{\"type\":\"{type}\",\"message\":\"It said why\"}}}}";

    private static string[] Text(string text) => [Start, Block(0, "{\"type\":\"text\",\"text\":\"\"}"), Delta(0, $"{{\"type\":\"text_delta\",\"text\":\"{text}\"}}"), End("end_turn"), Stop];

    private static string Wire(IEnumerable<string> events) =>
        string.Concat(events.Select(data => $"event: {(string?)JsonNode.Parse(data)!["type"]}\ndata: {data}\n\n"));

    private static Func<HttpRequestMessage, HttpResponseMessage> Stream(params string[] events) => _ => Reply(new StringContent(Wire(events), Encoding.UTF8));

    private static HttpResponseMessage Reply(HttpContent content)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream") { CharSet = "utf-8" };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    // A connection that sends some events and then stays open, or breaks.
    private static async Task<HttpResponseMessage> OpenAsync(Exception? breaksWith, params string[] events)
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Wire(events)));
        if (breaksWith is not null)
        {
            await pipe.Writer.CompleteAsync(breaksWith);
        }

        return Reply(new StreamContent(pipe.Reader.AsStream()));
    }

    [Fact]
    public async Task AReplyIsPutTogetherFromItsPieces()
    {
        var handler = new StubHttpHandler(Stream(
            Start,
            "{\"type\":\"ping\"}",
            Block(0, "{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}"),
            Delta(0, "{\"type\":\"thinking_delta\",\"thinking\":\"Hm\"}"),
            Delta(0, "{\"type\":\"thinking_delta\",\"thinking\":\"m.\"}"),
            Delta(0, "{\"type\":\"signature_delta\",\"signature\":\"a+b/c==\"}"),
            "{\"type\":\"content_block_stop\",\"index\":0}",
            Block(1, "{\"type\":\"text\",\"text\":\"\"}"),
            Delta(1, "{\"type\":\"text_delta\",\"text\":\"Look\"}"),
            "{\"type\":\"something_new\",\"index\":1}",
            Delta(1, "{\"type\":\"new_delta\",\"x\":1}"),
            Delta(1, "{\"type\":\"text_delta\",\"text\":\"ing. é\"}"),
            Block(2, "{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"code_read\",\"input\":{}}"),
            Delta(2, "{\"type\":\"input_json_delta\",\"partial_json\":\"\"}"),
            Delta(2, "{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"workspace\\\":\"}"),
            Delta(2, "{\"type\":\"input_json_delta\",\"partial_json\":\"\\\"Shop\\\"}\"}"),
            Block(3, "{\"type\":\"tool_use\",\"id\":\"toolu_2\",\"name\":\"code_read\",\"input\":{}}"),
            End("tool_use"),
            Stop));

        var turn = await Provider(handler).CompleteAsync(Request(), "k", _ct);

        Assert.Equal(ModelStop.ToolUse, turn.Stop);
        var thinking = Assert.IsType<ModelOpaque>(turn.Parts[0]).Json;
        Assert.Equal(("Hmm.", "a+b/c=="), (thinking.GetProperty("thinking").GetString(), thinking.GetProperty("signature").GetString()));
        Assert.Equal("Looking. é", Assert.IsType<ModelText>(turn.Parts[1]).Text);
        Assert.Equal("Shop", Assert.IsType<ModelToolCall>(turn.Parts[2]).Arguments.GetProperty("workspace").GetString());
        Assert.Equal("{}", Assert.IsType<ModelToolCall>(turn.Parts[3]).Arguments.GetRawText());
        // The counts at the end are totals: they replace the first ones, and those only named at the start stay.
        Assert.Equal(new AgentUsage(100, 20, 50, 7), turn.Usage);
        Assert.True((bool?)JsonNode.Parse(handler.Requests[0].Body!)!["stream"]);
    }

    [Fact]
    public async Task ASummaryInAStreamIsKeptAndItsTokensAreCounted()
    {
        var handler = new StubHttpHandler(Stream(
            Start,
            Block(0, "{\"type\":\"compaction\",\"content\":null}"),
            Delta(0, "{\"type\":\"compaction_delta\",\"content\":\"<summary>so far</summary>\",\"encrypted_content\":\"e\"}"),
            Block(1, "{\"type\":\"text\",\"text\":\"hi\"}"),
            End("end_turn", "{\"input_tokens\":23,\"output_tokens\":10,\"cache_read_input_tokens\":0,\"cache_creation_input_tokens\":0,\"iterations\":[{\"type\":\"compaction\",\"input_tokens\":180,\"output_tokens\":35}]}"),
            Stop));

        var turn = await Provider(handler).CompleteAsync(Request(), "k", _ct);

        var summary = Assert.IsType<ModelOpaque>(turn.Parts[0]);
        Assert.Equal(ModelOpaqueUse.Summary, summary.Use);
        Assert.Equal(("compaction", "<summary>so far</summary>", "e"), (summary.Json.GetProperty("type").GetString(), summary.Json.GetProperty("content").GetString(), summary.Json.GetProperty("encrypted_content").GetString()));
        Assert.Equal("hi", Assert.IsType<ModelText>(turn.Parts[1]).Text);
        Assert.Equal(new AgentUsage(203, 45, 0, 0), turn.Usage);
    }

    [Fact]
    public async Task AReplyCutOffInsideACallIsStillRead()
    {
        var handler = new StubHttpHandler(Stream(
            Start, Block(0, "{\"type\":\"text\",\"text\":\"part\"}"), Block(1, "{\"type\":\"tool_use\",\"id\":\"t\",\"name\":\"code_read\",\"input\":{}}"),
            Delta(1, "{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"wo\"}"), End("max_tokens"), Stop));

        var turn = await Provider(handler).CompleteAsync(Request(), "k", _ct);

        Assert.Equal(ModelStop.MaxTokens, turn.Stop);
        Assert.Equal("part", Assert.IsType<ModelText>(turn.Parts[0]).Text);
    }

    [Fact]
    public async Task ACallTheModelWantsRunNeverRunsWithBrokenArguments()
    {
        var handler = new StubHttpHandler(Stream(
            Start, Block(0, "{\"type\":\"tool_use\",\"id\":\"t\",\"name\":\"code_read\",\"input\":{}}"),
            Delta(0, "{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"wo\"}"), End("tool_use"), Stop));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "k", _ct));

        Assert.Equal(ModelFailure.Transient, failure.Failure);
    }

    [Fact]
    public async Task AnEventForABlockThatNeverStartedIsAFailureNotACrash()
    {
        var handler = new StubHttpHandler(Stream(Start, Delta(4, "{\"type\":\"text_delta\",\"text\":\"x\"}"), Stop));

        Assert.Contains("unexpected shape", (await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "k", _ct))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReplyThatBreaksOffIsAskedForAgain()
    {
        var broken = await OpenAsync(new IOException("reset"), Start);
        var handler = new StubHttpHandler(_ => broken, Stream(Start), Stream(Text("whole")));

        var turn = await Provider(handler).CompleteAsync(Request(), "k", _ct);

        Assert.Equal("whole", Assert.IsType<ModelText>(Assert.Single(turn.Parts)).Text);
        Assert.Equal((3, 2), (handler.Requests.Count, _waits.Count));
    }

    [Fact]
    public async Task ABreakThatKeepsHappeningEndsInAFailure()
    {
        var handler = new StubHttpHandler(Stream(Start), Stream(Start), Stream(Start));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "k", _ct));

        Assert.Equal((ModelFailure.Transient, "Anthropic ended a reply before it was whole."), (failure.Failure, failure.Message));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task AStreamThatFallsSilentIsGivenUp()
    {
        var silent = await OpenAsync(null, Start);
        var handler = new StubHttpHandler(_ => silent, Stream(Text("whole")));

        var turn = await Provider(handler, TimeSpan.FromMilliseconds(100)).CompleteAsync(Request(), "k", _ct);

        Assert.Equal(ModelStop.EndTurn, turn.Stop);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task CancellingARunEndsItsStreamAtOnce()
    {
        var silent = await OpenAsync(null, Start);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var handler = new StubHttpHandler(_ => { stop.CancelAfter(50); return silent; });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider(handler).CompleteAsync(Request(), "k", stop.Token));

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("overloaded_error", ModelFailure.Transient, 3)]
    [InlineData("api_error", ModelFailure.Transient, 3)]
    [InlineData("something_new", ModelFailure.Transient, 3)]
    [InlineData("rate_limit_error", ModelFailure.RateLimited, 1)]
    [InlineData("authentication_error", ModelFailure.Unauthorized, 1)]
    [InlineData("invalid_request_error", ModelFailure.BadRequest, 1)]
    public async Task AnErrorInsideAStreamIsWhatItsTypeSays(string type, ModelFailure expected, int requests)
    {
        var handler = new StubHttpHandler(Stream(Start, Error(type)), Stream(Start, Error(type)), Stream(Start, Error(type)));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "k", _ct));

        Assert.Equal(expected, failure.Failure);
        Assert.Contains("It said why", failure.Message, StringComparison.Ordinal);
        Assert.Equal(requests, handler.Requests.Count);
    }

    [Fact]
    public async Task EveryReplyMayBeAsLongAsItsModelCanWriteAndThatIsAskedOnce()
    {
        var handler = new StubHttpHandler(Stream(Text("a")), Stream(Text("b")), Stream(Text("c")));
        var provider = Provider(handler);

        await provider.CompleteAsync(Request(), "k", _ct);
        await provider.CompleteAsync(Request(), "k", _ct);
        Assert.Equal(1, handler.ModelLookups);
        await provider.CompleteAsync(Request("claude-sonnet-5-6"), "k", _ct);

        Assert.Equal(2, handler.ModelLookups);
        Assert.All(handler.Requests, sent => Assert.Equal(128_000, (int?)JsonNode.Parse(sent.Body!)!["max_tokens"]));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}", 1)] // a gateway without the list: it is not asked again
    [InlineData(HttpStatusCode.OK, "{\"max_tokens\":null}", 1)]
    [InlineData(HttpStatusCode.OK, "[]", 1)]
    [InlineData(HttpStatusCode.OK, "not json", 2)]
    [InlineData(HttpStatusCode.InternalServerError, "{}", 2)]
    public async Task AModelWhoseMostIsUnknownStillAnswers(HttpStatusCode status, string json, int lookups)
    {
        var handler = new StubHttpHandler(Stream(Text("a")), Stream(Text("b"))) { ModelAnswer = () => StubHttpHandler.Json(status, json) };
        var provider = Provider(handler);

        await provider.CompleteAsync(Request(), "k", _ct);
        await provider.CompleteAsync(Request(), "k", _ct);

        Assert.Equal(lookups, handler.ModelLookups);
        Assert.All(handler.Requests, sent => Assert.Equal(AnthropicModelProvider.FallbackMaxOutputTokens, (int?)JsonNode.Parse(sent.Body!)!["max_tokens"]));
    }

    [Fact]
    public async Task ALookupThatCannotReachTheApiDoesNotStopTheRequest()
    {
        var handler = new StubHttpHandler(Stream(Text("a"))) { ModelAnswer = () => throw new HttpRequestException("down") };

        Assert.Equal(ModelStop.EndTurn, (await Provider(handler).CompleteAsync(Request(), "k", _ct)).Stop);
    }
}
