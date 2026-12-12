using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Host.Agents.Providers;

namespace Waymark.Tests.Agents;

public sealed class AnthropicModelProviderTests
{
    private const string OkTurn =
        "{\"content\":[{\"type\":\"text\",\"text\":\"Looking.\"},{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"code_read\",\"input\":{\"workspace\":\"Shop\"}}]," +
        "\"stop_reason\":\"tool_use\",\"usage\":{\"input_tokens\":100,\"output_tokens\":20,\"cache_read_input_tokens\":50,\"cache_creation_input_tokens\":7}}";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly List<TimeSpan> _waits = [];

    private AnthropicModelProvider Provider(StubHttpHandler handler) =>
        new(new StubHttpFactory(handler), AnthropicOptions.Default with { Delay = (wait, _) => { _waits.Add(wait); return Task.CompletedTask; } }, NullLogger<AnthropicModelProvider>.Instance);

    private static ModelRequest Request(params ModelMessage[] messages) => new(
        "claude-haiku-5-5",
        "You are an agent.",
        messages.Length == 0 ? [new ModelMessage(ModelRole.User, [new ModelText("Go.")])] : messages,
        [AgentSamples.Spec("code_read"), AgentSamples.Spec("memory_save")],
        2048);

    private static StubHttpHandler Handler(params Func<HttpRequestMessage, HttpResponseMessage>[] script) => new(script);

    private static Func<HttpRequestMessage, HttpResponseMessage> Answer(HttpStatusCode status, string json, Action<HttpResponseMessage>? headers = null) =>
        _ => StubHttpHandler.Json(status, json, headers);

    private static string Error(string type, string message) => $"{{\"type\":\"error\",\"error\":{{\"type\":\"{type}\",\"message\":\"{message}\"}}}}";

    [Fact]
    public void TheBodyCachesTheSystemPromptTheToolsAndTheNewestMessage()
    {
        var body = AnthropicModelProvider.BuildBody(Request());

        Assert.Equal("claude-haiku-5-5", (string?)body["model"]);
        Assert.Equal(2048, (int?)body["max_tokens"]);
        var system = Assert.Single(body["system"]!.AsArray())!;
        Assert.Equal("You are an agent.", (string?)system["text"]);
        Assert.Equal("ephemeral", (string?)system["cache_control"]!["type"]);

        var tools = body["tools"]!.AsArray();
        Assert.Equal(2, tools.Count);
        Assert.Null(tools[0]!["cache_control"]);
        Assert.Equal("ephemeral", (string?)tools[1]!["cache_control"]!["type"]);
        Assert.Equal("object", (string?)tools[0]!["input_schema"]!["type"]);

        var last = body["messages"]!.AsArray()[^1]!["content"]!.AsArray()[^1]!;
        Assert.Equal("ephemeral", (string?)last["cache_control"]!["type"]);
        Assert.False(body.ContainsKey("temperature"));
    }

    [Fact]
    public void ToolCallsAndResultsMapToTheMessagesFormat()
    {
        var body = AnthropicModelProvider.BuildBody(Request(
            new ModelMessage(ModelRole.User, [new ModelText("Go.")]),
            new ModelMessage(ModelRole.Assistant, [new ModelText("Reading."), new ModelToolCall("toolu_1", "code_read", AgentSamples.Json("{\"workspace\":\"Shop\"}"))]),
            new ModelMessage(ModelRole.User, [new ModelToolResult("toolu_1", "file text", true)])));

        var messages = body["messages"]!.AsArray();
        Assert.Equal(["user", "assistant", "user"], messages.Select(m => (string?)m!["role"]));
        var use = messages[1]!["content"]!.AsArray()[1]!;
        Assert.Equal("tool_use", (string?)use["type"]);
        Assert.Equal("toolu_1", (string?)use["id"]);
        Assert.Equal("Shop", (string?)use["input"]!["workspace"]);
        var result = messages[2]!["content"]!.AsArray()[0]!;
        Assert.Equal("tool_result", (string?)result["type"]);
        Assert.Equal("toolu_1", (string?)result["tool_use_id"]);
        Assert.True((bool?)result["is_error"]);
        Assert.Equal("file text", (string?)result["content"]!.AsArray()[0]!["text"]);
    }

    [Fact]
    public void EmptyTextNeverReachesTheApi()
    {
        var body = AnthropicModelProvider.BuildBody(Request(
            new ModelMessage(ModelRole.User, [new ModelText("Go.")]),
            new ModelMessage(ModelRole.Assistant, [new ModelText("  ")]),
            new ModelMessage(ModelRole.User, [new ModelToolResult("t", string.Empty, false)])));

        var messages = body["messages"]!.AsArray();
        Assert.Equal("(no text)", (string?)messages[1]!["content"]!.AsArray()[0]!["text"]);
        Assert.Equal("(no output)", (string?)messages[2]!["content"]!.AsArray()[0]!["content"]!.AsArray()[0]!["text"]);
    }

    [Fact]
    public void ASchemaWithoutATypeGetsObject()
    {
        var request = Request() with { Tools = [new ModelToolSpec("x", "d", AgentSamples.Json("{\"properties\":{}}")), new ModelToolSpec("y", "d", AgentSamples.Json("[]"))] };

        var tools = AnthropicModelProvider.BuildBody(request)["tools"]!.AsArray();

        Assert.Equal("object", (string?)tools[0]!["input_schema"]!["type"]);
        Assert.Equal("object", (string?)tools[1]!["input_schema"]!["type"]);
    }

    [Fact]
    public void NoToolsMeansNoToolsKey() =>
        Assert.False(AnthropicModelProvider.BuildBody(Request() with { Tools = [] }).ContainsKey("tools"));

    [Fact]
    public void AResponseBecomesTextToolCallsUsageAndStop()
    {
        using var document = JsonDocument.Parse(OkTurn);

        var turn = AnthropicModelProvider.ParseTurn(document.RootElement);

        Assert.Equal(ModelStop.ToolUse, turn.Stop);
        Assert.Equal("tool_use", turn.RawStop);
        Assert.Equal("Looking.", Assert.IsType<ModelText>(turn.Parts[0]).Text);
        var call = Assert.IsType<ModelToolCall>(turn.Parts[1]);
        Assert.Equal(("toolu_1", "code_read"), (call.Id, call.Name));
        Assert.Equal("Shop", call.Arguments.GetProperty("workspace").GetString());
        Assert.Equal(new AgentUsage(100, 20, 50, 7), turn.Usage);
    }

    [Fact]
    public void UnknownBlocksAreLeftOut()
    {
        using var document = JsonDocument.Parse("{\"content\":[{\"type\":\"thinking\",\"thinking\":\"x\"},{\"type\":\"text\",\"text\":\"hi\"}],\"stop_reason\":\"end_turn\"}");

        var turn = AnthropicModelProvider.ParseTurn(document.RootElement);

        Assert.Equal("hi", Assert.IsType<ModelText>(Assert.Single(turn.Parts)).Text);
        Assert.Equal(AgentUsage.Zero, turn.Usage);
    }

    [Theory]
    [InlineData("end_turn", ModelStop.EndTurn)]
    [InlineData("stop_sequence", ModelStop.EndTurn)]
    [InlineData("tool_use", ModelStop.ToolUse)]
    [InlineData("max_tokens", ModelStop.MaxTokens)]
    [InlineData("pause_turn", ModelStop.Paused)]
    [InlineData("refusal", ModelStop.Refusal)]
    [InlineData("model_context_window_exceeded", ModelStop.ContextExceeded)]
    [InlineData("something_new", ModelStop.Other)]
    [InlineData(null, ModelStop.Other)]
    public void StopReasonsMap(string? raw, ModelStop stop) => Assert.Equal(stop, AnthropicModelProvider.StopOf(raw));

    [Fact]
    public async Task ATurnIsPostedWithTheKeyAndVersionHeaders()
    {
        var handler = Handler(Answer(HttpStatusCode.OK, OkTurn));

        var turn = await Provider(handler).CompleteAsync(Request(), "sk-test-key", _ct);

        Assert.Equal(ModelStop.ToolUse, turn.Stop);
        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.anthropic.com/v1/messages", request.RequestUri!.ToString());
        Assert.Equal("sk-test-key", request.Headers.GetValues("x-api-key").Single());
        Assert.Equal(AnthropicOptions.DefaultApiVersion, request.Headers.GetValues("anthropic-version").Single());
        Assert.Equal("claude-haiku-5-5", (string?)JsonNode.Parse(body!)!["model"]);
        Assert.DoesNotContain("sk-test-key", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARejectedKeyIsNotRetried()
    {
        var handler = Handler(Answer(HttpStatusCode.Unauthorized, Error("authentication_error", "invalid x-api-key")));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "bad", _ct));

        Assert.Equal(ModelFailure.Unauthorized, failure.Failure);
        Assert.Contains("invalid x-api-key", failure.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task OverloadedIsRetriedThenWorks()
    {
        var handler = Handler(Answer((HttpStatusCode)529, Error("overloaded_error", "Overloaded")), Answer(HttpStatusCode.OK, OkTurn));

        var turn = await Provider(handler).CompleteAsync(Request(), "key", _ct);

        Assert.Equal(ModelStop.ToolUse, turn.Stop);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Single(_waits);
    }

    [Fact]
    public async Task RetryAfterIsHonoured()
    {
        var handler = Handler(
            Answer(HttpStatusCode.TooManyRequests, Error("rate_limit_error", "slow"), r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3))),
            Answer(HttpStatusCode.OK, OkTurn));

        await Provider(handler).CompleteAsync(Request(), "key", _ct);

        Assert.Equal([TimeSpan.FromSeconds(3)], _waits);
    }

    [Fact]
    public async Task ASpendLimitWithoutRetryAfterIsNotRetried()
    {
        var handler = Handler(Answer(HttpStatusCode.TooManyRequests, Error("rate_limit_error", "spend limit reached")));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "key", _ct));

        Assert.Equal(ModelFailure.RateLimited, failure.Failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AWaitLongerThanAMinuteIsNotSpentInsideTheRun()
    {
        var handler = Handler(Answer(HttpStatusCode.TooManyRequests, Error("rate_limit_error", "slow"), r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5))));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "key", _ct));

        Assert.Equal(TimeSpan.FromMinutes(5), failure.RetryAfter);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ShouldRetryFalseStopsARetry()
    {
        var handler = Handler(Answer(HttpStatusCode.InternalServerError, Error("api_error", "boom"), r => r.Headers.TryAddWithoutValidation("x-should-retry", "false")));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "key", _ct));

        Assert.Equal(ModelFailure.Transient, failure.Failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ABadRequestSaysWhatTheProviderSaid()
    {
        var handler = Handler(Answer(HttpStatusCode.NotFound, Error("not_found_error", "model: claude-nope")));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "key", _ct));

        Assert.Equal(ModelFailure.BadRequest, failure.Failure);
        Assert.Contains("404", failure.Message, StringComparison.Ordinal);
        Assert.Contains("model: claude-nope", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetriesStopAfterTheLastAttempt()
    {
        var handler = Handler(
            Answer(HttpStatusCode.ServiceUnavailable, "{}"),
            Answer(HttpStatusCode.ServiceUnavailable, "{}"),
            Answer(HttpStatusCode.ServiceUnavailable, "{}"));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "key", _ct));

        Assert.Equal(ModelFailure.Transient, failure.Failure);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(2, _waits.Count);
    }

    [Fact]
    public async Task ANetworkErrorIsRetried()
    {
        var handler = Handler(_ => throw new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable), Answer(HttpStatusCode.OK, OkTurn));

        var turn = await Provider(handler).CompleteAsync(Request(), "key", _ct);

        Assert.Equal(ModelStop.ToolUse, turn.Stop);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AnAnswerOfTheWrongShapeIsATransientFailure()
    {
        var handler = Handler(Answer(HttpStatusCode.OK, "not json"));

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), "key", _ct));

        Assert.Equal(ModelFailure.Transient, failure.Failure);
    }

    [Fact]
    public async Task NoKeyFailsWithoutARequest()
    {
        var handler = Handler();

        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => Provider(handler).CompleteAsync(Request(), " ", _ct));

        Assert.Equal(ModelFailure.Unauthorized, failure.Failure);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AWorkingKeyListsItsModels()
    {
        var handler = Handler(Answer(HttpStatusCode.OK, "{\"data\":[{\"id\":\"claude-haiku-5-5\"},{\"id\":\"claude-sonnet-5-5\"}],\"has_more\":false}"));

        var check = await Provider(handler).CheckKeyAsync("key", _ct);

        Assert.True(check.Ok);
        Assert.False(check.KeyRejected);
        Assert.Equal(["claude-haiku-5-5", "claude-sonnet-5-5"], check.Models);
        Assert.Contains("2 models", check.Message, StringComparison.Ordinal);
        var (request, _) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.StartsWith("https://api.anthropic.com/v1/models", request.RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARejectedKeyCheckSaysTheKeyIsTheProblem()
    {
        var check = await Provider(Handler(Answer(HttpStatusCode.Unauthorized, Error("authentication_error", "bad")))).CheckKeyAsync("key", _ct);

        Assert.False(check.Ok);
        Assert.True(check.KeyRejected);
    }

    [Fact]
    public async Task AnOutageDuringACheckIsNotARejectedKey()
    {
        var check = await Provider(Handler(Answer(HttpStatusCode.InternalServerError, Error("api_error", "boom")))).CheckKeyAsync("key", _ct);

        Assert.False(check.Ok);
        Assert.False(check.KeyRejected);
        Assert.Contains("500", check.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnreachableProviderIsNotARejectedKey()
    {
        var check = await Provider(Handler(_ => throw new HttpRequestException("down"))).CheckKeyAsync("key", _ct);

        Assert.False(check.Ok);
        Assert.False(check.KeyRejected);
    }

    [Fact]
    public async Task NoKeyCannotBeChecked()
    {
        var check = await Provider(Handler()).CheckKeyAsync("", _ct);

        Assert.False(check.Ok);
        Assert.True(check.KeyRejected);
    }

    [Fact]
    public void TheBaseUrlMustBeHttps()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Waymark:Agents:Anthropic:BaseUrl"] = "http://proxy.local" })
            .Build();

        Assert.Throws<InvalidOperationException>(() => AnthropicOptions.FromConfiguration(configuration));
    }

    [Fact]
    public void ConfigurationCanPointAtAnotherHostAndVersion()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Waymark:Agents:Anthropic:BaseUrl"] = "https://gateway.example/anthropic",
                ["Waymark:Agents:Anthropic:ApiVersion"] = "2023-06-01",
            })
            .Build();

        var options = AnthropicOptions.FromConfiguration(configuration);

        Assert.Equal("https://gateway.example/anthropic/", options.BaseUrl.ToString());
        Assert.Equal("2023-06-01", options.ApiVersion);
    }
}
