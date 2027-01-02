using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Waymark.Core.Agents;
using Waymark.Core.Security;

namespace Waymark.Host.Agents.Providers;

/// <summary>
/// Where and how the Anthropic client talks to the Messages API. Delay is the wait between retries, replaceable so tests do not sleep.
/// </summary>
public sealed record AnthropicOptions(Uri BaseUrl, string ApiVersion, int MaxAttempts, Func<TimeSpan, CancellationToken, Task> Delay)
{
    public const string DefaultBaseUrl = "https://api.anthropic.com/";

    /// <summary>The newest API version (docs, Dec 2026). Waymark sends no parameter it removed (temperature, top_p, top_k).</summary>
    public const string DefaultApiVersion = "2026-10-21";

    /// <summary>A stream that sends nothing for this long, not even a ping, is given up.</summary>
    public TimeSpan MaxSilence { get; init; } = TimeSpan.FromMinutes(5);
    public static AnthropicOptions Default { get; } = new(new Uri(DefaultBaseUrl), DefaultApiVersion, 3, (delay, ct) => Task.Delay(delay, ct));

    public static AnthropicOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("Waymark:Agents:Anthropic");
        var baseUrl = section["BaseUrl"];
        var version = section["ApiVersion"];
        var options = Default;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            if (!Uri.TryCreate(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException("Waymark:Agents:Anthropic:BaseUrl must be an https address.");
            }

            options = options with { BaseUrl = parsed };
        }

        return string.IsNullOrWhiteSpace(version) ? options : options with { ApiVersion = version.Trim() };
    }
}

/// <summary>
/// Claude through the Anthropic Messages API, over plain HTTP so Waymark controls every byte: the key goes in the x-api-key header only, the
/// system prompt, the tool list and the newest message carry cache breakpoints (a tool loop resends the same prefix every turn), and failures are
/// retried as the API documents: x-should-retry first, then retry-after, else back-off for 408, 409, 429 and 5xx. A 429 without retry-after is a
/// spend limit and is not retried. Neither the key nor the request is ever logged or put in an error.
/// <para>
/// The model's thinking blocks go back exactly as they came, as the API requires for tool loops; without them the model loses its reasoning. In a
/// conversation the API summarizes the older part itself (compaction, a beta) once the input passes the request's trigger.
/// </para>
/// <para>
/// Replies are streamed and may be as long as the model can make them: a set limit would cut off an answer after all its reading was paid for.
/// </para>
/// </summary>
public sealed partial class AnthropicModelProvider(IHttpClientFactory http, AnthropicOptions options, ILogger<AnthropicModelProvider> logger) : IAgentModelProvider
{
    public const string ProviderId = "anthropic";
    public const string HttpClientName = "Waymark.Agents.Anthropic";

    /// <summary>The beta that lets the API summarize a long conversation at a token threshold.</summary>
    public const string CompactionBeta = "compact-2026-01-12";

    /// <summary>
    /// How the API writes the summary. It replaces the API's own instructions, so it says everything: the frame the API expects, no tool calls (a
    /// model that calls one leaves no summary), and what an agent needs to go on answering.
    /// </summary>
    public const string CompactionInstructions =
        "Summarize the conversation so far inside <summary></summary> tags, for yourself: afterwards you see only this summary. Do not call any tools while writing it; answer with text only. " +
        "Keep, in this order: what the asker wants and every question asked, with the answer you gave; decisions, constraints and corrections, in the asker's words where they matter; " +
        "facts you established, each with its exact file path, member, line, id, name, number or time range, and the call or query that showed it; " +
        "what you changed; what you checked and what you did not; what is still open and the next step. " +
        "Copy identifiers, counts and times exactly, and write every path in full from the workspace root, never a file name alone: you would guess its folder later. Leave out raw tool output, but say how to get it again.";

    /// <summary>Asked for when the API does not say what a model's most is: below the most of every current model, so none refuses it.</summary>
    public const int FallbackMaxOutputTokens = 32_000;

    private const string EventStream = "text/event-stream";
    private const string ThinkingBlock = "thinking";
    private const string RedactedThinkingBlock = "redacted_thinking";
    private const string CompactionBlock = "compaction";
    private const int MaxErrorChars = 300;

    /// <summary>The most the API gives on one page, and how many pages are read: far more than there are models.</summary>
    private const int ModelsPerPage = 1_000;
    private const int MaxModelPages = 5;
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LookupWait = TimeSpan.FromSeconds(15);
    private readonly ConcurrentDictionary<string, int> _maxOutputTokens = new(StringComparer.Ordinal);

    public string Id => ProviderId;

    public string DisplayName => "Anthropic (Claude)";

    public string DefaultModel => "claude-haiku-5-5";

    public IReadOnlyList<string> SuggestedModels { get; } = ["claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5"];

    public string KeyUrl => "https://platform.claude.com/settings/keys";

    public bool CompactsConversations(string model) => SupportsCompaction(model);

    /// <summary>
    /// Whether the API can compact for this model: the fifth generation and newer, and 4.6 to 4.8. The API refuses the request on an older one.
    /// </summary>
    public static bool SupportsCompaction(string model)
    {
        var match = ModelVersion().Match(model ?? string.Empty);
        if (!match.Success)
        {
            return false;
        }

        var major = int.Parse(match.Groups["major"].ValueSpan, CultureInfo.InvariantCulture);
        var minor = match.Groups["minor"].Success ? int.Parse(match.Groups["minor"].ValueSpan, CultureInfo.InvariantCulture) : 0;
        return major >= 5 || (major == 4 && minor >= 6);
    }

    public async Task<ModelKeyCheck> CheckKeyAsync(string apiKey, CancellationToken ct)
    {
        var listing = await ListModelsAsync(apiKey, ct).ConfigureAwait(false);
        return listing.Problem is { } problem
            ? new ModelKeyCheck(false, problem, [], listing.KeyRejected)
            : new ModelKeyCheck(true, listing.Models.Count == 0 ? "The key works." : $"The key works: {listing.Models.Count} models available.", [.. listing.Models.Select(model => model.Id)], Details: listing.Models);
    }

    public async Task<AgentModelListing> ListModelsAsync(string apiKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new AgentModelListing([], "No key is saved.", KeyRejected: true);
        }

        var models = new List<AgentModelInfo>();
        string? after = null;
        for (var page = 0; page < MaxModelPages; page++)
        {
            var (more, problem) = await ReadModelPageAsync(apiKey, after, models, ct).ConfigureAwait(false);
            if (problem is not null)
            {
                return problem;
            }

            // The same place twice would never end.
            if (more is null || more == after)
            {
                break;
            }

            after = more;
        }

        return new AgentModelListing([.. models.DistinctBy(model => model.Id, StringComparer.Ordinal)]);
    }

    /// <summary>Reads one page of the list into <paramref name="models"/>.</summary>
    /// <returns>Where the next page starts, or null when this was the last; or why there is no list.</returns>
    private async Task<(string? After, AgentModelListing? Problem)> ReadModelPageAsync(string apiKey, string? after, List<AgentModelInfo> models, CancellationToken ct)
    {
        var address = $"v1/models?limit={ModelsPerPage}" + (after is null ? string.Empty : "&after_id=" + Uri.EscapeDataString(after));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(options.BaseUrl, address));
        AddHeaders(request, apiKey);
        HttpResponseMessage response;
        try
        {
            response = await http.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            logger.LogInformation(ex, "Anthropic could not be asked for its models");
            return (null, new AgentModelListing([], $"Anthropic could not be reached ({ex.HttpRequestError})."));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, new AgentModelListing([], "Anthropic did not answer in time."));
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return (null, new AgentModelListing([], $"Anthropic rejected the key ({(int)response.StatusCode}). Create a new one in the Claude Console and save it here.", KeyRejected: true));
            }

            if (!response.IsSuccessStatusCode)
            {
                var detail = await ErrorDetailAsync(response, ct).ConfigureAwait(false);
                return (null, new AgentModelListing([], $"Anthropic answered {(int)response.StatusCode}{(detail is null ? string.Empty : ": " + detail)}"));
            }

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return (null, null);
                }

                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    models.AddRange(data.EnumerateArray().Select(ModelOf).OfType<AgentModelInfo>());
                }

                var more = root.TryGetProperty("has_more", out var has) && has.ValueKind == JsonValueKind.True;
                return (more ? Text(root, "last_id") : null, null);
            }
            catch (JsonException ex)
            {
                // The key works; what was read so far is still a list.
                logger.LogInformation(ex, "Anthropic sent a list of models that could not be read");
                return (null, null);
            }
        }
    }

    /// <summary>One entry of the list; null for one without an id.</summary>
    private static AgentModelInfo? ModelOf(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || Text(item, "id") is not { Length: > 0 } id)
        {
            return null;
        }

        return new AgentModelInfo(
            id,
            Text(item, "display_name") is { Length: > 0 } name ? name : id,
            Text(item, "line"),
            Moment(item, "created_at"),
            Long(item, "max_input_tokens"),
            Long(item, "max_tokens"),
            Text(item, "lifecycle") == "deprecated",
            Moment(item, "retires_at"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Moment(JsonElement element, string name) =>
        DateTimeOffset.TryParse(Text(element, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var moment) ? moment : null;

    public async Task<ModelTurn> CompleteAsync(ModelRequest request, string apiKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ModelProviderException(ModelFailure.Unauthorized, "No Anthropic key is saved. Add one on the Setup page.");
        }

        var body = BuildBody(request, await MaxOutputTokensAsync(request.Model, apiKey, ct).ConfigureAwait(false)).ToJsonString();
        var client = http.CreateClient(HttpClientName);
        for (var attempt = 1; ; attempt++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(options.BaseUrl, "v1/messages"))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            AddHeaders(message, apiKey);
            if (UsesCompaction(request))
            {
                message.Headers.TryAddWithoutValidation("anthropic-beta", CompactionBeta);
            }

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                var what = ex is HttpRequestException requestError ? $"Anthropic could not be reached ({requestError.HttpRequestError})." : "Anthropic did not answer in time.";
                if (attempt < options.MaxAttempts)
                {
                    await options.Delay(Backoff(attempt), ct).ConfigureAwait(false);
                    continue;
                }

                throw new ModelProviderException(ModelFailure.Transient, what, null, ex);
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        return await ReadTurnAsync(response, ct).ConfigureAwait(false);
                    }
                    catch (BrokenReplyException ex) when (attempt < options.MaxAttempts)
                    {
                        logger.LogInformation(ex, "{What} Trying again (attempt {Attempt} of {Max}).", ex.Message, attempt + 1, options.MaxAttempts);
                        await options.Delay(Backoff(attempt), ct).ConfigureAwait(false);
                        continue;
                    }
                    catch (BrokenReplyException ex)
                    {
                        throw new ModelProviderException(ModelFailure.Transient, ex.Message, null, ex);
                    }
                }

                var failure = await FailureAsync(response, ct).ConfigureAwait(false);
                if (attempt < options.MaxAttempts && ShouldRetry(response, attempt) is { } wait)
                {
                    logger.LogInformation("Anthropic answered {Status}; trying again in {Seconds:0.0} s (attempt {Attempt} of {Max}).", (int)response.StatusCode, wait.TotalSeconds, attempt + 1, options.MaxAttempts);
                    await options.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }

                throw failure;
            }
        }
    }

    /// <summary>The Messages API body for a provider-neutral request. Public for tests: the mapping is the part most likely to drift.</summary>
    /// <param name="maxOutputTokens">The most the model can write in one reply.</param>
    public static JsonObject BuildBody(ModelRequest request, int maxOutputTokens = FallbackMaxOutputTokens)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["max_tokens"] = maxOutputTokens,
            ["stream"] = true,
            ["system"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request.System, ["cache_control"] = Ephemeral() }),
        };

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                tools.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = Schema(tool.InputSchema),
                });
            }

            ((JsonObject)tools[^1]!)["cache_control"] = Ephemeral();
            body["tools"] = tools;
        }

        var compacts = SupportsCompaction(request.Model);
        if (compacts && request.CompactionTriggerTokens is { } trigger)
        {
            body["context_management"] = new JsonObject
            {
                ["edits"] = new JsonArray(new JsonObject
                {
                    ["type"] = "compact_20260112",
                    ["trigger"] = new JsonObject { ["type"] = "input_tokens", ["value"] = trigger },
                    ["instructions"] = CompactionInstructions,
                }),
            };
        }
        var messages = new JsonArray();
        foreach (var message in request.Messages)
        {
            var content = new JsonArray();
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case ModelText text when !string.IsNullOrWhiteSpace(text.Text):
                        content.Add(new JsonObject { ["type"] = "text", ["text"] = text.Text });
                        break;
                    case ModelToolCall call:
                        content.Add(new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = call.Id,
                            ["name"] = call.Name,
                            ["input"] = call.Arguments.ValueKind == JsonValueKind.Object ? JsonNode.Parse(call.Arguments.GetRawText()) : new JsonObject(),
                        });
                        break;
                    case ModelToolResult result:
                        content.Add(new JsonObject
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = result.CallId,
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.Text.Length == 0 ? "(no output)" : result.Text }),
                            ["is_error"] = result.IsError,
                        });
                        break;
                    case ModelOpaque { Use: ModelOpaqueUse.Summary } summary when !compacts:
                        // The owner moved the agent to a model that cannot read the block: the summary itself still counts.
                        content.Add(new JsonObject { ["type"] = "text", ["text"] = "Summary of this conversation so far:\n" + SummaryText(summary.Json) });
                        break;
                    case ModelOpaque opaque:
                        content.Add(JsonNode.Parse(opaque.Json.GetRawText()));
                        break;
                }
            }

            // The API refuses an empty content list and an empty text block; a message is never dropped, so turns keep alternating.
            if (content.Count == 0)
            {
                content.Add(new JsonObject { ["type"] = "text", ["text"] = "(no text)" });
            }

            messages.Add(new JsonObject { ["role"] = message.Role == ModelRole.User ? "user" : "assistant", ["content"] = content });
        }

        // Without compaction a conversation must open with a user message; one that starts at a summary starts with a reply.
        if (!compacts && messages.Count > 0 && (string?)messages[0]!["role"] == "assistant")
        {
            messages.Insert(0, new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Go on from your summary of our conversation." }) });
        }

        // The newest message closes the cached prefix, so the next turn reads everything before it from the cache. A thinking block cannot carry the mark.
        if (messages.Count > 0
            && ((JsonObject)messages[^1]!)["content"] is JsonArray last
            && last.LastOrDefault(block => (string?)block!["type"] is not (ThinkingBlock or RedactedThinkingBlock)) is JsonObject closing)
        {
            closing["cache_control"] = Ephemeral();
        }

        body["messages"] = messages;
        return body;
    }

    /// <summary>A Messages API response as a provider-neutral turn. Public for tests.</summary>
    public static ModelTurn ParseTurn(JsonElement root)
    {
        var parts = new List<ModelPart>();
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "text" && block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    parts.Add(new ModelText(text.GetString()!));
                }
                else if (type == "tool_use")
                {
                    var input = block.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object ? i.Clone() : EmptyObject();
                    parts.Add(new ModelToolCall(block.GetProperty("id").GetString()!, block.GetProperty("name").GetString()!, input));
                }

                else if (type is ThinkingBlock or RedactedThinkingBlock)
                {
                    parts.Add(new ModelOpaque(type, ModelOpaqueUse.Reasoning, block.Clone()));
                }
                else if (type == CompactionBlock && SummaryText(block).Length > 0)
                {
                    // Without text the summary failed; the API then ignores the block and the messages before it still count.
                    parts.Add(new ModelOpaque(type, ModelOpaqueUse.Summary, block.Clone()));
                }

                // Server-tool blocks are not used by Waymark's agents and are left out.
            }
        }

        var raw = root.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.String ? stop.GetString() : null;
        var usage = AgentUsage.Zero;
        List<AgentUsage>? requests = null;
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            usage = UsageOf(u);

            // The totals leave out what writing a summary took, though it is billed; it is only in the list of iterations.
            if (u.TryGetProperty("iterations", out var iterations) && iterations.ValueKind == JsonValueKind.Array)
            {
                var summaries = iterations.EnumerateArray()
                    .Where(iteration => iteration.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == CompactionBlock)
                    .Select(UsageOf)
                    .ToList();
                if (summaries.Count > 0)
                {
                    // Each is billed by its own length: added up, two short prompts could pass for one long, dearer one.
                    requests = [.. summaries, usage];
                    usage = summaries.Aggregate(usage, (total, summary) => total.Add(summary));
                }
            }
        }

        return new ModelTurn(parts, StopOf(raw), usage, raw, requests);
    }

    public static ModelStop StopOf(string? raw) => raw switch
    {
        "end_turn" or "stop_sequence" => ModelStop.EndTurn,
        "tool_use" => ModelStop.ToolUse,
        "max_tokens" => ModelStop.MaxTokens,
        "pause_turn" => ModelStop.Paused,
        "refusal" => ModelStop.Refusal,
        "model_context_window_exceeded" => ModelStop.ContextExceeded,
        _ => ModelStop.Other,
    };

    private static AgentUsage UsageOf(JsonElement usage) =>
        new(Long(usage, "input_tokens"), Long(usage, "output_tokens"), Long(usage, "cache_read_input_tokens"), Long(usage, "cache_creation_input_tokens"));

    private static string SummaryText(JsonElement block) =>
        block.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() ?? string.Empty : string.Empty;

    /// <summary>The beta header is needed to ask for a summary, and to send one back.</summary>
    private static bool UsesCompaction(ModelRequest request) =>
        SupportsCompaction(request.Model)
        && (request.CompactionTriggerTokens is not null || request.Messages.Any(message => message.Parts.Any(part => part is ModelOpaque { Use: ModelOpaqueUse.Summary })));

    // claude-haiku-5-5, claude-opus-5, claude-opus-4-8, also with a date behind it (claude-haiku-4-5-20251001): a date is no minor version.
    [GeneratedRegex("^claude-[a-z]+-(?<major>[0-9]{1,2})(?:-(?<minor>[0-9]{1,2}))?(?:-|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ModelVersion();
    private void AddHeaders(HttpRequestMessage request, string apiKey)
    {
        request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", options.ApiVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private async Task<ModelTurn> ReadTurnAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            // A gateway in between may answer with the whole message at once although a stream was asked for.
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStream, StringComparison.OrdinalIgnoreCase))
            {
                await using var whole = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(whole, cancellationToken: ct).ConfigureAwait(false);
                return ParseTurn(document.RootElement);
            }

            return ParseTurn(await ReadStreamAsync(response, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ModelProviderException(ModelFailure.Transient, "Anthropic sent an answer of an unexpected shape.", null, ex);
        }
    }

    // A long reply may take many minutes, so only silence is a failure: the wait starts again with every event, and the API sends pings in between.
    private async Task<JsonElement> ReadStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        silence.CancelAfter(options.MaxSilence);
        var message = new AnthropicStreamMessage();
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(silence.Token).ConfigureAwait(false);
            await foreach (var item in SseParser.Create(stream).EnumerateAsync(silence.Token).ConfigureAwait(false))
            {
                silence.CancelAfter(options.MaxSilence);
                using var data = JsonDocument.Parse(item.Data);
                if (item.EventType == "error" || (string?)data.RootElement.GetProperty("type").GetString() == "error")
                {
                    throw StreamFailure(data.RootElement);
                }

                message.Add(data.RootElement);
                if (message.IsComplete)
                {
                    return message.ToMessage();
                }
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BrokenReplyException("Anthropic stopped sending in the middle of a reply.", ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new BrokenReplyException("The connection to Anthropic broke in the middle of a reply.", ex);
        }

        throw new BrokenReplyException("Anthropic ended a reply before it was whole.");
    }

    // An error after the reply began: the status was 200 already, so its type says what it is.
    private static Exception StreamFailure(JsonElement root)
    {
        var type = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("type", out var kind) ? kind.GetString() : null;
        var text = $"Anthropic stopped a reply{(DetailOf(root) is { } detail ? ": " + detail : ".")}";
        return type switch
        {
            "authentication_error" or "permission_error" => new ModelProviderException(ModelFailure.Unauthorized, text + " (check the key on the Setup page)"),
            "rate_limit_error" => new ModelProviderException(ModelFailure.RateLimited, text),
            "invalid_request_error" or "not_found_error" or "request_too_large" => new ModelProviderException(ModelFailure.BadRequest, text),
            _ => new BrokenReplyException(text),
        };
    }

    /// <summary>
    /// The most this model can write in one reply, as the API itself says, asked once per model. The Messages API wants a number in every request,
    /// and any lower one would cut answers off. Without an answer the request goes out with a number every current model takes.
    /// </summary>
    private async Task<int> MaxOutputTokensAsync(string model, string apiKey, CancellationToken ct)
    {
        if (_maxOutputTokens.TryGetValue(model, out var known))
        {
            return known;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LookupWait);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(options.BaseUrl, "v1/models/" + Uri.EscapeDataString(model)));
            AddHeaders(request, apiKey);
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, limit.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // A gateway without this list, or a model id nobody knows: asking again would not help.
                return _maxOutputTokens.GetOrAdd(model, FallbackMaxOutputTokens);
            }

            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: limit.Token).ConfigureAwait(false);
                var most = document.RootElement.ValueKind == JsonValueKind.Object ? Long(document.RootElement, "max_tokens") : 0;
                return _maxOutputTokens.GetOrAdd(model, most is > 0 and <= int.MaxValue ? (int)most : FallbackMaxOutputTokens);
            }

            logger.LogInformation("Anthropic answered {Status} when asked how much {Model} can write; using {Tokens} tokens for this reply.", (int)response.StatusCode, model, FallbackMaxOutputTokens);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogInformation(ex, "Anthropic did not say how much {Model} can write; using {Tokens} tokens for this reply.", model, FallbackMaxOutputTokens);
        }

        return FallbackMaxOutputTokens;
    }

    // Null: do not retry. Otherwise how long to wait first.
    private static TimeSpan? ShouldRetry(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.TryGetValues("x-should-retry", out var values) && bool.TryParse(values.FirstOrDefault(), out var told) && !told)
        {
            return null;
        }

        var status = (int)response.StatusCode;
        var retryAfter = RetryAfter(response);
        if (status == 429 && retryAfter is null)
        {
            // A spend limit: it has no retry-after and keeps failing until access resumes.
            return null;
        }

        var retryable = status is 408 or 409 or 429 or >= 500
            || (response.Headers.TryGetValues("x-should-retry", out var again) && bool.TryParse(again.FirstOrDefault(), out var yes) && yes);
        if (!retryable)
        {
            return null;
        }

        var wait = retryAfter ?? Backoff(attempt);
        return wait > MaxRetryWait ? null : wait;
    }

    private static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(8_000, 500 * Math.Pow(2, attempt - 1)) * (0.8 + Random.Shared.NextDouble() * 0.4));

    private static async Task<ModelProviderException> FailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var detail = await ErrorDetailAsync(response, ct).ConfigureAwait(false);
        var text = string.Create(CultureInfo.InvariantCulture, $"Anthropic answered {status}{(detail is null ? string.Empty : ": " + detail)}");
        return status switch
        {
            401 or 403 => new ModelProviderException(ModelFailure.Unauthorized, text + ". Check the key on the Setup page."),
            429 => new ModelProviderException(ModelFailure.RateLimited, text, RetryAfter(response)),
            408 or 409 or >= 500 => new ModelProviderException(ModelFailure.Transient, text, RetryAfter(response)),
            _ => new ModelProviderException(ModelFailure.BadRequest, text),
        };
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        return header?.Date is { } date ? date - DateTimeOffset.UtcNow : null;
    }

    // The provider's own message ("model: not found"), short and checked for secrets. Never the request.
    private static async Task<string?> ErrorDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            return DetailOf(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException)
        {
            return null;
        }
    }

    private static string? DetailOf(JsonElement root)
    {
        if (root.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(message.GetString()))
        {
            var flat = SensitiveDataScanner.Redact(message.GetString()!.Replace('\n', ' ').Replace('\r', ' ').Trim()).Text;
            return flat.Length <= MaxErrorChars ? flat : flat[..MaxErrorChars] + "…";
        }

        return null;
    }

    /// <summary>The reply broke off before it was whole. Nothing of it was used, so the same request may be sent again.</summary>
    private sealed class BrokenReplyException(string message, Exception? inner = null) : Exception(message, inner);

    // The API wants an object schema. An MCP tool always has one; a missing type is filled in rather than failing the whole request.
    private static JsonNode Schema(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
        }

        var node = JsonNode.Parse(schema.GetRawText())!.AsObject();
        node.TryAdd("type", "object");
        return node;
    }

    private static JsonObject Ephemeral() => new() { ["type"] = "ephemeral" };

    private static JsonElement EmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    private static long Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;
}
