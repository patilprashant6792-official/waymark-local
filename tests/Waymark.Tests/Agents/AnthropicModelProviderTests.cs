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
        [AgentSamples.Spec("code_read"), AgentSamples.Spec("memory_save")]);

    private static StubHttpHandler Handler(params Func<HttpRequestMessage, HttpResponseMessage>[] script) => new(script);

    private static Func<HttpRequestMessage, HttpResponseMessage> Answer(HttpStatusCode status, string json, Action<HttpResponseMessage>? headers = null) =>
        _ => StubHttpHandler.Json(status, json, headers);

    private static string Error(string type, string message) => $"{{\"type\":\"error\",\"error\":{{\"type\":\"{type}\",\"message\":\"{message}\"}}}}";

    [Fact]
    public void TheBodyCachesTheSystemPromptTheToolsAndTheNewestMessage()
    {
        var body = AnthropicModelProvider.BuildBody(Request(), 2048);

        Assert.Equal("claude-haiku-5-5", (string?)body["model"]);
        Assert.Equal(2048, (int?)body["max_tokens"]);
        Assert.True((bool?)body["stream"]);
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
    public void ThinkingIsKeptAndUnknownBlocksAreLeftOut()
    {
        using var document = JsonDocument.Parse(
            "{\"content\":[{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"sig==\"},{\"type\":\"redacted_thinking\",\"data\":\"x\"},{\"type\":\"server_tool_use\"},{\"type\":\"text\",\"text\":\"hi\"}],\"stop_reason\":\"end_turn\"}");

        var turn = AnthropicModelProvider.ParseTurn(document.RootElement);

        Assert.Equal(["thinking", "redacted_thinking"], turn.Parts.OfType<ModelOpaque>().Select(part => part.Kind));
        Assert.All(turn.Parts.OfType<ModelOpaque>(), part => Assert.Equal(ModelOpaqueUse.Reasoning, part.Use));
        Assert.Equal("hi", Assert.Single(turn.Parts.OfType<ModelText>()).Text);
        Assert.Equal(3, turn.Parts.Count);
        Assert.Equal(AgentUsage.Zero, turn.Usage);
    }

    [Fact]
    public void ThinkingGoesBackUnchangedInItsPlace()
    {
        const string Thinking = "{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"a+b/c==\"}";
        var body = AnthropicModelProvider.BuildBody(Request(
            new ModelMessage(ModelRole.User, [new ModelText("Go.")]),
            new ModelMessage(ModelRole.Assistant, [new ModelOpaque("thinking", ModelOpaqueUse.Reasoning, AgentSamples.Json(Thinking)), new ModelToolCall("t1", "code_read", AgentSamples.Json("{}"))]),
            new ModelMessage(ModelRole.User, [new ModelToolResult("t1", "ok", false)])));

        var reply = body["messages"]!.AsArray()[1]!["content"]!.AsArray();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Thinking), reply[0]));
        Assert.Equal("tool_use", (string?)reply[1]!["type"]);
    }

    [Fact]
    public void TheCacheMarkNeverSitsOnThinking()
    {
        // A paused turn is sent back as it is, so the newest message can be the model's own and end on thinking.
        var body = AnthropicModelProvider.BuildBody(Request(
            new ModelMessage(ModelRole.User, [new ModelText("Go.")]),
            new ModelMessage(ModelRole.Assistant, [new ModelText("Hm."), new ModelOpaque("thinking", ModelOpaqueUse.Reasoning, AgentSamples.Json("{\"type\":\"thinking\",\"signature\":\"s\"}"))])));

        var last = body["messages"]!.AsArray()[^1]!["content"]!.AsArray();
        Assert.NotNull(last[0]!["cache_control"]);
        Assert.Null(last[1]!["cache_control"]);
    }

    [Fact]
    public async Task AConversationAsksForCompactionWithItsBetaHeader()
    {
        var handler = Handler(Answer(HttpStatusCode.OK, OkTurn), Answer(HttpStatusCode.OK, OkTurn));
        var provider = Provider(handler);

        await provider.CompleteAsync(Request() with { CompactionTriggerTokens = 80_000 }, "k", _ct);
        await provider.CompleteAsync(Request(), "k", _ct);

        Assert.Equal(AnthropicModelProvider.CompactionBeta, handler.Requests[0].Request.Headers.GetValues("anthropic-beta").Single());
        var edit = JsonNode.Parse(handler.Requests[0].Body!)!["context_management"]!["edits"]!.AsArray()[0]!;
        Assert.Equal("compact_20260112", (string?)edit["type"]);
        Assert.Equal(80_000, (int?)edit["trigger"]!["value"]);
        Assert.Contains("<summary>", (string?)edit["instructions"], StringComparison.Ordinal);
        Assert.Contains("Do not call any tools", (string?)edit["instructions"], StringComparison.Ordinal);
        Assert.Contains("never a file name alone", (string?)edit["instructions"], StringComparison.Ordinal);
        Assert.False(handler.Requests[1].Request.Headers.Contains("anthropic-beta"));
        Assert.DoesNotContain("context_management", handler.Requests[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void ASummaryIsKeptAndItsTokensAreCounted()
    {
        using var document = JsonDocument.Parse(
            "{\"content\":[{\"type\":\"compaction\",\"content\":\"<summary>so far</summary>\"},{\"type\":\"text\",\"text\":\"hi\"}],\"stop_reason\":\"end_turn\"," +
            "\"usage\":{\"input_tokens\":23,\"output_tokens\":10,\"iterations\":[{\"type\":\"compaction\",\"input_tokens\":180,\"output_tokens\":35},{\"type\":\"message\",\"input_tokens\":23,\"output_tokens\":10}]}}");

        var turn = AnthropicModelProvider.ParseTurn(document.RootElement);

        Assert.Equal(ModelOpaqueUse.Summary, Assert.Single(turn.Parts.OfType<ModelOpaque>()).Use);
        Assert.Equal(new AgentUsage(203, 45, 0, 0), turn.Usage);
        // The summary was a request of its own, and a price can depend on how long a request was.
        Assert.Equal([new AgentUsage(23, 10, 0, 0), new AgentUsage(180, 35, 0, 0)], turn.Requests!.OrderBy(request => request.InputTokens));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void AFailedSummaryIsIgnoredSoTheMessagesStay(string content)
    {
        using var document = JsonDocument.Parse($"{{\"content\":[{{\"type\":\"compaction\",\"content\":{content}}},{{\"type\":\"text\",\"text\":\"hi\"}}],\"stop_reason\":\"end_turn\"}}");

        Assert.IsType<ModelText>(Assert.Single(AnthropicModelProvider.ParseTurn(document.RootElement).Parts));
    }

    [Fact]
    public void AModelThatCannotReadASummaryBlockGetsItAsText()
    {
        var summary = new ModelOpaque("compaction", ModelOpaqueUse.Summary, AgentSamples.Json("{\"type\":\"compaction\",\"content\":\"Six places.\"}"));
        var messages = new[] { new ModelMessage(ModelRole.Assistant, [summary]), new ModelMessage(ModelRole.User, [new ModelText("And tests?")]) };

        var old = AnthropicModelProvider.BuildBody(Request(messages) with { Model = "claude-haiku-4-5", CompactionTriggerTokens = 80_000 });
        var current = AnthropicModelProvider.BuildBody(Request(messages));

        Assert.False(old.ContainsKey("context_management"));
        Assert.Equal(["user", "assistant", "user"], old["messages"]!.AsArray().Select(m => (string?)m!["role"]));
        Assert.Contains("Six places.", (string?)old["messages"]!.AsArray()[1]!["content"]!.AsArray()[0]!["text"], StringComparison.Ordinal);
        Assert.Equal("compaction", (string?)current["messages"]!.AsArray()[0]!["content"]!.AsArray()[0]!["type"]);
    }

    [Theory]
    [InlineData("claude-haiku-5-5", true)]
    [InlineData("claude-sonnet-5-6", true)]
    [InlineData("claude-opus-5", true)]
    [InlineData("claude-opus-4-8", true)]
    [InlineData("claude-sonnet-4-6", true)]
    [InlineData("claude-haiku-4-5", false)]
    [InlineData("claude-haiku-4-5-20251001", false)]
    [InlineData("claude-sonnet-4-20250514", false)]
    [InlineData("claude-3-5-haiku-20241022", false)]
    [InlineData("some-gateway-model", false)]
    [InlineData("", false)]
    public void OnlyModelsTheApiCompactsAreAsked(string model, bool supported) => Assert.Equal(supported, AnthropicModelProvider.SupportsCompaction(model));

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
    public async Task AListedModelKeepsWhatTheProviderSaysAboutIt()
    {
        var handler = Handler(Answer(HttpStatusCode.OK,
            "{\"data\":[{\"id\":\"claude-haiku-5-5\",\"display_name\":\"Claude Haiku 5.5\",\"line\":\"haiku\",\"created_at\":\"2026-08-01T00:00:00Z\",\"max_input_tokens\":1000000,\"max_tokens\":128000,\"lifecycle\":\"deprecated\",\"retires_at\":\"2027-03-01T00:00:00Z\"},{\"id\":\"plain\"},{\"display_name\":\"No id\"},7],\"has_more\":false}"));

        var listing = await Provider(handler).ListModelsAsync("key", _ct);

        Assert.Null(listing.Problem);
        Assert.Equal(
            new AgentModelInfo("claude-haiku-5-5", "Claude Haiku 5.5", "haiku", new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero), 1_000_000, 128_000, true, new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero)),
            listing.Models[0]);
        Assert.Equal(new AgentModelInfo("plain", "plain"), listing.Models[1]);
        Assert.Equal(2, listing.Models.Count);
    }

    [Fact]
    public async Task EveryPageOfTheListIsRead()
    {
        var handler = Handler(
            Answer(HttpStatusCode.OK, "{\"data\":[{\"id\":\"a\"},{\"id\":\"b\"}],\"has_more\":true,\"last_id\":\"b\"}"),
            Answer(HttpStatusCode.OK, "{\"data\":[{\"id\":\"b\"},{\"id\":\"c\"}],\"has_more\":false}"));

        var listing = await Provider(handler).ListModelsAsync("key", _ct);

        Assert.Equal(["a", "b", "c"], listing.Models.Select(model => model.Id));
        Assert.Contains("after_id=b", handler.Requests[1].Request.RequestUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AListThatNeverMovesOnEnds()
    {
        var page = Answer(HttpStatusCode.OK, "{\"data\":[{\"id\":\"a\"}],\"has_more\":true,\"last_id\":\"a\"}");

        Assert.Equal("a", Assert.Single((await Provider(Handler(page, page)).ListModelsAsync("key", _ct)).Models).Id);
    }

    [Fact]
    public async Task APageThatFailsGivesNoHalfList()
    {
        var handler = Handler(Answer(HttpStatusCode.OK, "{\"data\":[{\"id\":\"a\"}],\"has_more\":true,\"last_id\":\"a\"}"), Answer(HttpStatusCode.InternalServerError, Error("api_error", "boom")));

        var listing = await Provider(handler).ListModelsAsync("key", _ct);

        Assert.Empty(listing.Models);
        Assert.Contains("500", listing.Problem, StringComparison.Ordinal);
        Assert.False(listing.KeyRejected);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("{\"data\":{}}")]
    public async Task AnAnswerThatIsNoListIsAnEmptyOne(string body)
    {
        var listing = await Provider(Handler(Answer(HttpStatusCode.OK, body))).ListModelsAsync("key", _ct);

        Assert.Empty(listing.Models);
        Assert.Null(listing.Problem);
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
