using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Waymark.Host.Agents.Providers;

/// <summary>
/// Puts a streamed Messages API reply back together: feed it each event, and once <see cref="IsComplete"/> it is the message a request without
/// streaming would have returned, so one parser reads both. Events and deltas it does not know are left out, as the API asks of its clients.
/// Not thread-safe: one instance reads one reply.
/// </summary>
public sealed class AnthropicStreamMessage
{
    private const string ToolInput = "input";

    private readonly SortedDictionary<int, Block> _blocks = [];
    private JsonObject _message = [];

    /// <summary>The API said the reply is whole. A stream that ends before that was broken off.</summary>
    public bool IsComplete { get; private set; }

    /// <exception cref="KeyNotFoundException">The event lacks a field it must have, or belongs to a block that never started.</exception>
    public void Add(JsonElement data)
    {
        switch (data.GetProperty("type").GetString())
        {
            case "message_start":
                _message = Copy(data.GetProperty("message"));
                break;
            case "content_block_start":
                _blocks[data.GetProperty("index").GetInt32()] = new Block(Copy(data.GetProperty("content_block")));
                break;
            case "content_block_delta":
                _blocks[data.GetProperty("index").GetInt32()].Add(data.GetProperty("delta"));
                break;
            case "message_delta":
                Merge(_message, data.GetProperty("delta"));
                if (data.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    // Its counts are totals, not steps, so they replace the ones the reply started with.
                    if (_message["usage"] is not JsonObject totals)
                    {
                        totals = [];
                        _message["usage"] = totals;
                    }

                    Merge(totals, usage);
                }

                break;
            case "message_stop":
                IsComplete = true;
                break;
        }
    }

    /// <summary>The whole message, in the shape of a reply without streaming.</summary>
    /// <exception cref="JsonException">The arguments of a tool call the model wants run are not valid JSON.</exception>
    public JsonElement ToMessage()
    {
        // Only a reply that was cut off may end inside a tool call. That call never runs, so its arguments do not matter.
        var mustBeWhole = (string?)_message["stop_reason"] == "tool_use";
        _message["content"] = new JsonArray([.. _blocks.Values.Select(block => (JsonNode?)block.Build(mustBeWhole))]);
        using var document = JsonDocument.Parse(_message.ToJsonString());
        return document.RootElement.Clone();
    }

    private static JsonObject Copy(JsonElement element) => JsonNode.Parse(element.GetRawText())!.AsObject();

    private static void Merge(JsonObject into, JsonElement from)
    {
        foreach (var field in from.EnumerateObject().Where(field => field.Value.ValueKind != JsonValueKind.Null))
        {
            into[field.Name] = JsonNode.Parse(field.Value.GetRawText());
        }
    }

    private sealed class Block(JsonObject start)
    {
        // A long answer comes in thousands of pieces: they are collected here and joined once.
        private readonly Dictionary<string, StringBuilder> _pieces = new(StringComparer.Ordinal);

        public void Add(JsonElement delta)
        {
            switch (delta.GetProperty("type").GetString())
            {
                case "text_delta":
                    Append("text", delta.GetProperty("text"));
                    break;
                case "thinking_delta":
                    Append("thinking", delta.GetProperty("thinking"));
                    break;
                case "signature_delta":
                    Append("signature", delta.GetProperty("signature"));
                    break;
                case "input_json_delta":
                    Append(ToolInput, delta.GetProperty("partial_json"));
                    break;
                case "compaction_delta":
                    // A summary comes whole in one delta; every field goes back to the API as it came.
                    foreach (var field in delta.EnumerateObject().Where(field => field.Name != "type"))
                    {
                        start[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                    }

                    break;
            }
        }

        public JsonObject Build(bool mustBeWhole)
        {
            foreach (var (field, pieces) in _pieces)
            {
                if (field == ToolInput)
                {
                    start[field] = Arguments(pieces.ToString(), mustBeWhole);
                }
                else
                {
                    start[field] = pieces.ToString();
                }
            }

            return start;
        }

        private static JsonNode? Arguments(string json, bool mustBeWhole)
        {
            if (json.Length == 0)
            {
                return new JsonObject();
            }

            try
            {
                return JsonNode.Parse(json);
            }
            catch (JsonException) when (!mustBeWhole)
            {
                return new JsonObject();
            }
        }

        private void Append(string field, JsonElement piece)
        {
            if (!_pieces.TryGetValue(field, out var pieces))
            {
                pieces = new StringBuilder(field == ToolInput ? null : (string?)start[field]);
                _pieces[field] = pieces;
            }

            pieces.Append(piece.GetString());
        }
    }
}
