using System.Text.Encodings.Web;
using System.Text.Json;

namespace Waymark.Host.Ui;

/// <summary>One argument of a call that waits for the owner: its name in words and its whole value.</summary>
public sealed record CallField(string Name, string Value);

/// <summary>
/// A waiting call's arguments as the owner reads them before approving: one field per argument, text with its real line breaks, nothing cut. Pure,
/// so it is tested alone.
/// </summary>
public static class CallFields
{
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IReadOnlyList<CallField> Of(string argumentsJson)
    {
        ArgumentNullException.ThrowIfNull(argumentsJson);
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return [.. document.RootElement.EnumerateObject().Select(property => new CallField(Words(property.Name), TextOf(property.Value)))];
            }
        }
        catch (JsonException)
        {
            // Not JSON after all: shown as it is.
        }

        return [new CallField("Arguments", argumentsJson)];
    }

    private static string TextOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Object or JsonValueKind.Array => JsonSerializer.Serialize(value, Readable),
        _ => value.GetRawText(),
    };

    // issueKey, issue_key → Issue key
    private static string Words(string name)
    {
        var words = string.Concat(name.Select((c, index) => c is '_' or '-' ? " " : index > 0 && char.IsUpper(c) && char.IsLower(name[index - 1]) ? " " + char.ToLowerInvariant(c) : c.ToString())).Trim();
        return words.Length == 0 ? name : char.ToUpperInvariant(words[0]) + words[1..];
    }
}
