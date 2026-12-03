using System.Text.Json;
using System.Text.Json.Nodes;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Logging;

namespace Waymark.Host.Mcp;

/// <summary>
/// Keeps the input and output of every tool call for its details page and the Home line, for <see cref="ToolPayloadLimits.KeepDays"/> days. The input is
/// what the AI sent (every text value passes the secret hiding, and a value under a name like password or token is replaced outright); the output is what
/// the AI received. Both are cut to a limit and flagged when cut. The owner can clear them. Nothing leaves this computer.
/// </summary>
public sealed class ToolPayloadService(IAuditStore audit, ToolResultGuard guard, TimeProvider time)
{
    private static readonly JsonSerializerOptions OutputOptions = new() { WriteIndented = true };

    /// <summary>Deletes every kept input and output. The audit rows stay.</summary>
    public async Task<int> ClearAsync(CancellationToken ct)
    {
        var removed = await audit.ClearPayloadsAsync(ct);
        await audit.AppendAsync(
            AuditEntries.Create(time, AuditCategory.Config, "config.audit_payloads_cleared", AuthDefaults.AdminActor, "audit.payloads", args: removed.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ct);
        return removed;
    }

    /// <summary>Removes the kept inputs and outputs older than <see cref="ToolPayloadLimits.KeepDays"/> days. Called by the retention service.</summary>
    public Task<int> PruneAsync(CancellationToken ct) =>
        audit.PrunePayloadsAsync(time.GetUtcNow() - TimeSpan.FromDays(ToolPayloadLimits.KeepDays), ct);

    /// <summary>
    /// The payload to keep for a call. <paramref name="output"/> is the text the AI received. A failure here is the caller's to absorb: a call is never
    /// lost because its details could not be kept.
    /// </summary>
    public async Task<ToolPayload> BuildAsync(IDictionary<string, JsonElement>? arguments, string output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(output);
        var input = arguments is null || arguments.Count == 0 ? "{}" : await CleanInputAsync(arguments, ct);
        var (inputText, inputCut) = Cut(input, ToolPayloadLimits.MaxInputChars);
        var (outputText, outputCut) = Cut(output, ToolPayloadLimits.MaxOutputChars);
        return new ToolPayload(inputText, inputCut, input.Length, outputText, outputCut, output.Length);
    }

    private async Task<string> CleanInputAsync(IDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        var clean = new JsonObject();
        foreach (var pair in arguments.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            clean[pair.Key] = LogScrubber.IsSensitiveKey(pair.Key)
                ? JsonValue.Create(LogScrubber.Hidden)
                : await CleanAsync(JsonNode.Parse(pair.Value.GetRawText()), ct);
        }

        return clean.ToJsonString(OutputOptions);
    }

    // Every text value goes through the same hiding as a result; a nested property with a sensitive name is replaced as a whole.
    private async Task<JsonNode?> CleanAsync(JsonNode? node, CancellationToken ct)
    {
        switch (node)
        {
            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(await guard.CleanTextAsync(text, ct));
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var pair in obj.ToList())
                {
                    copy[pair.Key] = LogScrubber.IsSensitiveKey(pair.Key) ? JsonValue.Create(LogScrubber.Hidden) : await CleanAsync(pair.Value?.DeepClone(), ct);
                }

                return copy;
            case JsonArray array:
                var items = new JsonArray();
                foreach (var item in array.ToList())
                {
                    items.Add(await CleanAsync(item?.DeepClone(), ct));
                }

                return items;
            default:
                return node?.DeepClone();
        }
    }

    private static (string Text, bool Cut) Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return (text, false);
        }

        var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return (text[..cut], true);
    }
}
