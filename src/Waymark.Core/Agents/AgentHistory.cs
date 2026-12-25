using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Waymark.Core.Agents;

/// <summary>
/// The messages of a conversation as its next turn needs them. Fingerprint identifies the model, system prompt and tools they were made with: a
/// provider may refuse a model's stored reasoning once any of those changed, so the runner drops the reasoning when it no longer matches.
/// </summary>
public sealed record AgentHistory(string Fingerprint, IReadOnlyList<ModelMessage> Messages);

/// <summary>
/// Writes a conversation as JSON and reads it back, provider-neutral like the messages themselves. The format carries a version; text of another
/// version, or damaged text, reads as null, so a turn fails with a clear reason instead of running on half a conversation.
/// </summary>
public static class AgentHistoryJson
{
    public const int Version = 1;

    private const string TextPart = "text";
    private const string CallPart = "call";
    private const string ResultPart = "result";
    private const string OpaquePart = "opaque";

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Write(AgentHistory history)
    {
        ArgumentNullException.ThrowIfNull(history);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            writer.WriteString("fingerprint", history.Fingerprint);
            writer.WriteStartArray("messages");
            foreach (var message in history.Messages)
            {
                writer.WriteStartObject();
                writer.WriteString("role", message.Role == ModelRole.User ? "user" : "assistant");
                writer.WriteStartArray("parts");
                foreach (var part in message.Parts)
                {
                    WritePart(writer, part);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>The conversation, or null when the text is of another version or damaged.</summary>
    public static AgentHistory? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.GetProperty("v").GetInt32() != Version)
            {
                return null;
            }

            var messages = root.GetProperty("messages").EnumerateArray().Select(ReadMessage).ToList();
            return new AgentHistory(root.GetProperty("fingerprint").GetString() ?? string.Empty, messages);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static void WritePart(Utf8JsonWriter writer, ModelPart part)
    {
        writer.WriteStartObject();
        switch (part)
        {
            case ModelText text:
                writer.WriteString("type", TextPart);
                writer.WriteString("text", text.Text);
                break;
            case ModelToolCall call:
                writer.WriteString("type", CallPart);
                writer.WriteString("id", call.Id);
                writer.WriteString("name", call.Name);
                writer.WritePropertyName("arguments");
                WriteElement(writer, call.Arguments);
                break;
            case ModelToolResult result:
                writer.WriteString("type", ResultPart);
                writer.WriteString("id", result.CallId);
                writer.WriteString("text", result.Text);
                writer.WriteBoolean("error", result.IsError);
                break;
            case ModelOpaque opaque:
                writer.WriteString("type", OpaquePart);
                writer.WriteString("kind", opaque.Kind);
                writer.WriteBoolean("summary", opaque.Use == ModelOpaqueUse.Summary);
                writer.WritePropertyName("json");
                WriteElement(writer, opaque.Json);
                break;
            default:
                throw new InvalidOperationException($"A message part of type {part.GetType().Name} cannot be saved.");
        }

        writer.WriteEndObject();
    }

    private static void WriteElement(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        element.WriteTo(writer);
    }

    private static ModelMessage ReadMessage(JsonElement message) => new(
        message.GetProperty("role").GetString() switch
        {
            "user" => ModelRole.User,
            "assistant" => ModelRole.Assistant,
            var other => throw new FormatException($"Unknown role '{other}'."),
        },
        [.. message.GetProperty("parts").EnumerateArray().Select(ReadPart)]);

    private static ModelPart ReadPart(JsonElement part) => part.GetProperty("type").GetString() switch
    {
        TextPart => new ModelText(Text(part, "text")),
        CallPart => new ModelToolCall(Text(part, "id"), Text(part, "name"), part.GetProperty("arguments").Clone()),
        ResultPart => new ModelToolResult(Text(part, "id"), Text(part, "text"), part.GetProperty("error").GetBoolean()),
        OpaquePart => new ModelOpaque(Text(part, "kind"), part.GetProperty("summary").GetBoolean() ? ModelOpaqueUse.Summary : ModelOpaqueUse.Reasoning, part.GetProperty("json").Clone()),
        var other => throw new FormatException($"Unknown part '{other}'."),
    };

    private static string Text(JsonElement element, string name) =>
        element.GetProperty(name).GetString() ?? throw new FormatException($"'{name}' is missing.");
}
