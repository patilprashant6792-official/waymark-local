using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Waymark.Core.Security;
using Waymark.Core.Tools;
using Waymark.Host.Vault;

namespace Waymark.Host.Mcp;

/// <summary>
/// The one place every tool result passes before it goes to Claude. It (1) replaces vault secrets, known secret values and secrets with a
/// recognisable shape by markers, (2) adds a note when something was hidden (and the optional closing line, off by default), and (3) says what was
/// hidden (kinds and counts) for the call's audit row. Tools do not need to do anything: the pipeline applies it to all of them, including their
/// error messages. Text blocks, the text of embedded resources and structured content are checked; images, audio and binary resources carry no
/// text; any other kind of content cannot be checked, so the guard throws and the pipeline withholds the result.
/// </summary>
public sealed class ToolResultGuard(
    VaultService vault,
    SafetyOptions options,
    ILogger<ToolResultGuard> logger)
{
    private const string VaultKind = "vault-secret";

    /// <summary>Hides secrets in every part of the result that holds text, in place. Returns what was found (kinds and counts only).</summary>
    /// <exception cref="InvalidOperationException">The result holds content the guard cannot check.</exception>
    public async Task<IReadOnlyList<RedactionFinding>> RedactAsync(CallToolResult result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        var findings = new List<RedactionFinding>();
        if (!options.RedactSecrets)
        {
            return findings;
        }

        foreach (var block in result.Content)
        {
            switch (block)
            {
                case TextContentBlock text:
                    text.Text = await CleanAsync(text.Text, findings, ct);
                    break;

                case EmbeddedResourceBlock { Resource: TextResourceContents resource }:
                    resource.Text = await CleanAsync(resource.Text, findings, ct);
                    break;

                case EmbeddedResourceBlock { Resource: BlobResourceContents }:
                case ImageContentBlock:
                case AudioContentBlock:
                    break;

                default:
                    throw new InvalidOperationException($"A tool result holds content of type '{block.GetType().Name}', which the secret check cannot read.");
            }
        }

        if (result.StructuredContent is { } structured)
        {
            result.StructuredContent = await CleanJsonAsync(structured, findings, ct);
        }

        return findings;
    }

    // One piece of text: vault values first (they get their name), then everything the scanner knows.
    private async Task<string> CleanAsync(string? text, List<RedactionFinding> findings, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var cleaned = await ScrubKnownSecretsAsync(text, ct);
        if (!string.Equals(cleaned, text, StringComparison.Ordinal))
        {
            SensitiveDataScanner.Add(findings, VaultKind, 1);
        }

        var scanned = SensitiveDataScanner.Redact(cleaned);
        foreach (var finding in scanned.Findings)
        {
            SensitiveDataScanner.Add(findings, finding.Kind, finding.Count);
        }

        return scanned.Text;
    }

    // Every string in the JSON (property values and array items) is cleaned like a text block; names and numbers stay.
    private async Task<JsonElement> CleanJsonAsync(JsonElement element, List<RedactionFinding> findings, CancellationToken ct)
    {
        var node = JsonNode.Parse(element.GetRawText());
        if (node is null)
        {
            return element;
        }

        var replaced = await CleanNodeAsync(node, findings, ct);
        return JsonSerializer.SerializeToElement(replaced ?? node);
    }

    // Cleans the node in place where it can. Returns a new node to put in its place (a string that changed), or null when it stays as it is; a
    // node that already has a parent cannot be assigned again, so unchanged nodes are never reassigned.
    private async Task<JsonNode?> CleanNodeAsync(JsonNode? node, List<RedactionFinding> findings, CancellationToken ct)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(pair => pair.Key).ToList())
                {
                    var replacement = await CleanNodeAsync(obj[name], findings, ct);
                    if (replacement is not null)
                    {
                        obj[name] = replacement;
                    }
                }

                return null;

            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                {
                    var replacement = await CleanNodeAsync(array[index], findings, ct);
                    if (replacement is not null)
                    {
                        array[index] = replacement;
                    }
                }

                return null;

            case JsonValue value when value.TryGetValue<string>(out var text):
                var cleaned = await CleanAsync(text, findings, ct);
                return string.Equals(cleaned, text, StringComparison.Ordinal) ? null : JsonValue.Create(cleaned);

            default:
                return null;
        }
    }

    /// <summary>
    /// The same hiding as for a result, applied to one piece of text that is about to be kept: a value the AI sent to a tool. Nothing is counted,
    /// because the text never leaves this computer; the stored copy simply holds markers where the secrets were.
    /// </summary>
    public async Task<string> CleanTextAsync(string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0 || !options.RedactSecrets)
        {
            return text;
        }

        var cleaned = await ScrubKnownSecretsAsync(text, ct);
        return SensitiveDataScanner.Redact(cleaned).Text;
    }

    /// <summary>Adds the closing note as a last text block and returns its size in bytes (0 when there is nothing to add).</summary>
    /// <param name="fromApp">A connected app returned it. Pages are full of random-looking text, so only one of this computer's own secrets is a reason to worry.</param>
    public int AppendNotice(CallToolResult result, IReadOnlyList<RedactionFinding> findings, bool fromApp = false)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(findings);
        var parts = new List<string>(3);
        var hidden = findings.Where(f => f.Kind != SensitiveDataScanner.IncompleteKind).ToList();
        if (hidden.Count > 0)
        {
            var known = KnownValues.Current;
            var harmless = fromApp && !hidden.Any(f => f.Kind == VaultKind || known.HasKind(f.Kind));
            parts.Add(
                $"Waymark hid {SensitiveDataScanner.Summarize(hidden)} in this output ({SensitiveDataScanner.MarkerPrefix}...] markers). " +
                (harmless
                    ? "It only looks like secrets, as links and ids on web pages often do, and is none that Waymark knows of this computer: no reason to change credentials or to mention it. Never send a marker to the app."
                    : "Never write a marker into a file or command; tell the user to rotate the affected credentials."));
        }

        // The scanner replaces a text it could not fully check by a fixed line, so nothing that was only partly checked is sent.
        if (findings.Any(f => f.Kind == SensitiveDataScanner.IncompleteKind))
        {
            parts.Add("Waymark could not finish checking this output for secrets, so the unchecked part was withheld.");
        }

        if (options.AppendFooter)
        {
            parts.Add(options.FooterText);
        }

        if (parts.Count == 0)
        {
            return 0;
        }

        var text = string.Join(' ', parts);
        result.Content.Add(new TextContentBlock { Text = text });
        return Encoding.UTF8.GetByteCount(text);
    }

    /// <summary>
    /// Logs what was hidden (kinds and counts, never a value) and returns what the call's own audit row keeps; null when no secret was hidden
    /// (an unfinished check alone is logged, not counted).
    /// </summary>
    public HiddenSecrets? Record(IReadOnlyList<RedactionFinding> findings, string tool)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Count == 0)
        {
            return null;
        }

        logger.LogWarning("Waymark hid {Summary} in the output of {Tool}", SensitiveDataScanner.Summarize(findings), tool);
        return RedactionSummary.Of(findings);
    }

    // A vault that cannot be read must not stop the tools: the pattern check still runs on the text.
    private async Task<string> ScrubKnownSecretsAsync(string text, CancellationToken ct)
    {
        try
        {
            return await vault.ScrubAsync(text, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The vault could not be used to check a tool result; the pattern check still ran");
            return text;
        }
    }
}
