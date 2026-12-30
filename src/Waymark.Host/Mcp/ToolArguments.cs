using System.Text.Json;

namespace Waymark.Host.Mcp;

/// <summary>
/// Reads arguments that came as text although the tool takes a list, an object, a number or true or false. A chat that was open while Waymark was
/// updated still has the old description of a tool and sends what it does not know as text; it could never learn better from an error.
/// </summary>
public static class ToolArguments
{
    /// <summary>Replaces each such text by what it says, when that is of a kind the schema takes. Everything else stays as it is and is judged by the tool.</summary>
    /// <param name="schema">The tool's input schema.</param>
    public static void Unwrap(JsonElement schema, IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is not { Count: > 0, IsReadOnly: false }
            || schema.ValueKind != JsonValueKind.Object
            || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var (name, value) in arguments.ToList())
        {
            if (value.ValueKind == JsonValueKind.String
                && properties.TryGetProperty(name, out var property)
                && TypesOf(property) is { Count: > 0 } types
                && !types.Contains("string")
                && Read(value.GetString()) is { } read
                && types.Contains(TypeOf(read)))
            {
                arguments[name] = read;
            }
        }
    }

    private static HashSet<string> TypesOf(JsonElement property)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        if (property.ValueKind == JsonValueKind.Object && property.TryGetProperty("type", out var type))
        {
            foreach (var item in type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().ToList() : [type])
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
                {
                    types.Add(text);
                }
            }
        }

        // A whole number is a number too.
        if (types.Contains("number"))
        {
            types.Add("integer");
        }

        return types;
    }

    private static string TypeOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Number => value.TryGetInt64(out _) ? "integer" : "number",
        JsonValueKind.Null => "null",
        _ => "string",
    };

    private static JsonElement? Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Plain words: the tool refuses them with its own message.
            return null;
        }
    }
}
