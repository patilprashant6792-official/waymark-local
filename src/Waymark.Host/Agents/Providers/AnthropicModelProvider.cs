using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// </summary>
public sealed class AnthropicModelProvider(IHttpClientFactory http, AnthropicOptions options, ILogger<AnthropicModelProvider> logger) : IAgentModelProvider
{
    public const string ProviderId = "anthropic";
    public const string HttpClientName = "Waymark.Agents.Anthropic";

    private const int MaxErrorChars = 300;
    private const int MaxModels = 100;
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(60);

    public string Id => ProviderId;

    public string DisplayName => "Anthropic (Claude)";

    public string DefaultModel => "claude-haiku-5-5";

    public IReadOnlyList<string> SuggestedModels { get; } = ["claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5"];

    public string KeyUrl => "https://platform.claude.com/settings/keys";

    public async Task<ModelKeyCheck> CheckKeyAsync(string apiKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new ModelKeyCheck(false, "No key is saved.", [], KeyRejected: true);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(options.BaseUrl, $"v1/models?limit={MaxModels}"));
        AddHeaders(request, apiKey);
        HttpResponseMessage response;
        try
        {
            response = await http.CreateClient(HttpClientName).SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return new ModelKeyCheck(false, $"Anthropic could not be reached ({ex.HttpRequestError}).", []);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ModelKeyCheck(false, "Anthropic did not answer in time.", []);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new ModelKeyCheck(false, $"Anthropic rejected the key ({(int)response.StatusCode}). Create a new one in the Claude Console and save it here.", [], KeyRejected: true);
            }

            if (!response.IsSuccessStatusCode)
            {
                var detail = await ErrorDetailAsync(response, ct).ConfigureAwait(false);
                return new ModelKeyCheck(false, $"Anthropic answered {(int)response.StatusCode}{(detail is null ? string.Empty : ": " + detail)}", []);
            }

            var models = new List<string>();
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    models.AddRange(data.EnumerateArray()
                        .Select(item => item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null)
                        .OfType<string>());
                }
            }
            catch (JsonException)
            {
                // The key works; the list is only a convenience for the editor.
            }

            return new ModelKeyCheck(true, models.Count == 0 ? "The key works." : $"The key works: {models.Count} models available.", models);
        }
    }

    public async Task<ModelTurn> CompleteAsync(ModelRequest request, string apiKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ModelProviderException(ModelFailure.Unauthorized, "No Anthropic key is saved. Add one on the Setup page.");
        }

        var body = BuildBody(request).ToJsonString();
        var client = http.CreateClient(HttpClientName);
        for (var attempt = 1; ; attempt++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(options.BaseUrl, "v1/messages"))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            AddHeaders(message, apiKey);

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
                    return await ParseAsync(response, ct).ConfigureAwait(false);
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
    public static JsonObject BuildBody(ModelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["max_tokens"] = request.MaxOutputTokens,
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
                }
            }

            // The API refuses an empty content list and an empty text block; a message is never dropped, so turns keep alternating.
            if (content.Count == 0)
            {
                content.Add(new JsonObject { ["type"] = "text", ["text"] = "(no text)" });
            }

            messages.Add(new JsonObject { ["role"] = message.Role == ModelRole.User ? "user" : "assistant", ["content"] = content });
        }

        // The newest message closes the cached prefix, so the next turn reads everything before it from the cache.
        if (messages.Count > 0 && ((JsonObject)messages[^1]!)["content"] is JsonArray last && last.Count > 0)
        {
            ((JsonObject)last[^1]!)["cache_control"] = Ephemeral();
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

                // Thinking and server-tool blocks are not used by Waymark's agents and are left out.
            }
        }

        var raw = root.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.String ? stop.GetString() : null;
        var usage = AgentUsage.Zero;
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            usage = new AgentUsage(Long(u, "input_tokens"), Long(u, "output_tokens"), Long(u, "cache_read_input_tokens"), Long(u, "cache_creation_input_tokens"));
        }

        return new ModelTurn(parts, StopOf(raw), usage, raw);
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

    private void AddHeaders(HttpRequestMessage request, string apiKey)
    {
        request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", options.ApiVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static async Task<ModelTurn> ParseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            return ParseTurn(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ModelProviderException(ModelFailure.Transient, "Anthropic sent an answer of an unexpected shape.", null, ex);
        }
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
            if (document.RootElement.TryGetProperty("error", out var error)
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
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException)
        {
            return null;
        }
    }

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
