using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Waymark.Core.Agents;

/// <summary>
/// Keeps a long tool loop inside the model's context: when the conversation outgrows the budget, the oldest tool results are shortened to a
/// stub that says so. Messages are never removed, because every tool call must keep its result; only a provider's own summary replaces what came
/// before it. A model's reasoning is bound to the exact messages before it, so whatever changes those also drops the reasoning. Pure, so it is
/// tested on its own.
/// </summary>
public static class AgentConversation
{
    public const int StubChars = 300;
    public const string TrimmedNote = "\n[Earlier tool result shortened to save context. Call the tool again if you need it.]";

    /// <summary>Stands for a reply without any text, so that turns keep alternating.</summary>
    public const string NoAnswer = "(no answer)";

    private const string CutStart = "\n[Cut: ";
    private const string CutEnd = " more characters.]";

    /// <summary>A rough size of everything sent: text, tool arguments and tool results.</summary>
    public static long SizeOf(IReadOnlyList<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        long size = 0;
        foreach (var part in messages.SelectMany(message => message.Parts))
        {
            size += part switch
            {
                ModelText text => text.Text.Length,
                ModelToolCall call => call.Name.Length + call.Arguments.GetRawText().Length,
                ModelToolResult result => result.Text.Length,
                ModelOpaque opaque => opaque.Json.GetRawText().Length,
                _ => 0,
            };
        }

        return size;
    }

    /// <summary>
    /// Shortens the oldest tool results, oldest first, until the conversation fits or only the newest ones are left. Returns how many it shortened;
    /// when it shortened any, the reasoning is dropped too.
    /// </summary>
    public static int Trim(List<ModelMessage> messages, int budgetChars, int keepRecent)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (SizeOf(messages) <= budgetChars)
        {
            return 0;
        }

        var withResults = messages
            .Select((message, index) => (message, index))
            .Where(entry => entry.message.Parts.Any(part => part is ModelToolResult))
            .Select(entry => entry.index)
            .ToList();
        var candidates = withResults.Take(Math.Max(0, withResults.Count - Math.Max(0, keepRecent))).ToList();

        var trimmed = 0;
        foreach (var index in candidates)
        {
            var message = messages[index];
            var changed = false;
            var parts = message.Parts.Select(part =>
            {
                if (part is ModelToolResult result && result.Text.Length > StubChars + TrimmedNote.Length && !result.Text.EndsWith(TrimmedNote, StringComparison.Ordinal))
                {
                    changed = true;
                    return result with { Text = result.Text[..StubChars] + TrimmedNote };
                }

                return part;
            }).ToList();

            if (changed)
            {
                messages[index] = message with { Parts = parts };
                trimmed++;
                if (SizeOf(messages) <= budgetChars)
                {
                    break;
                }
            }
        }

        if (trimmed > 0)
        {
            DropReasoning(messages);
        }

        return trimmed;
    }

    public static bool HasReasoning(IReadOnlyList<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return messages.Any(message => message.Parts.Any(IsReasoning));
    }

    /// <summary>Takes out all of the model's reasoning. A provider accepts none, but not some. Returns whether there was any.</summary>
    public static bool DropReasoning(List<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var dropped = false;
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Parts.Any(IsReasoning))
            {
                messages[i] = messages[i] with { Parts = [.. messages[i].Parts.Where(part => !IsReasoning(part))] };
                dropped = true;
            }
        }

        return dropped;
    }

    /// <summary>
    /// Removes what the provider's newest summary replaced: every message and part before it, and the reasoning after it (it was bound to what is
    /// gone). Returns false, changing nothing, when there is no summary or nothing comes before it.
    /// </summary>
    public static bool StartAtSummary(List<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var parts = messages[i].Parts;
            for (var p = parts.Count - 1; p >= 0; p--)
            {
                if (parts[p] is not ModelOpaque { Use: ModelOpaqueUse.Summary })
                {
                    continue;
                }

                if (i == 0 && p == 0)
                {
                    return false;
                }

                messages[i] = messages[i] with { Parts = [.. parts.Skip(p)] };
                messages.RemoveRange(0, i);
                DropReasoning(messages);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Makes a conversation whose last reply was cut off fit to go on from. What the model wrote stays; its tool calls go, because they never ran and
    /// a call without its result is refused; so does all reasoning, because the last of it may be cut too and a provider accepts none, but not some.
    /// </summary>
    public static void KeepCutReply(List<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0 || messages[^1].Role != ModelRole.Assistant)
        {
            return;
        }

        DropReasoning(messages);
        List<ModelPart> kept = [.. messages[^1].Parts.Where(part => part is ModelOpaque || part is ModelText { Text: var text } && !string.IsNullOrWhiteSpace(text))];
        messages[^1] = messages[^1] with { Parts = kept.Count > 0 ? kept : [new ModelText(NoAnswer)] };
    }
    /// <summary>
    /// Adds what the asker says. A turn that stopped at its limit ends on tool results, which are a user message: the text then joins them, because
    /// a tool call must be followed by its results and turns must alternate.
    /// </summary>
    public static void AddUserText(List<ModelMessage> messages, string text)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(text);
        if (messages.Count > 0 && messages[^1] is { Role: ModelRole.User } last)
        {
            messages[^1] = last with { Parts = [.. last.Parts, new ModelText(text)] };
            return;
        }

        messages.Add(new ModelMessage(ModelRole.User, [new ModelText(text)]));
    }

    /// <summary>Identifies what the model's reasoning is bound to besides the messages: the model, the system prompt and the tools.</summary>
    public static string Fingerprint(string model, string system, IReadOnlyList<ModelToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var text = new StringBuilder(model).Append('\0').Append(system);
        foreach (var tool in tools)
        {
            text.Append('\0').Append(tool.Name).Append('\0').Append(tool.Description).Append('\0').Append(tool.InputSchema.GetRawText());
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    private static bool IsReasoning(ModelPart part) => part is ModelOpaque { Use: ModelOpaqueUse.Reasoning };

    /// <summary>Cuts text to a length, saying how much was left out.</summary>
    /// <param name="fullChars">How long the text was before something else had cut it already; null when nothing had.</param>
    public static string Cut(string? text, int maxChars, long? fullChars = null)
    {
        var value = text ?? string.Empty;
        if (value.Length <= maxChars)
        {
            return value;
        }

        var keep = Math.Max(0, maxChars);
        if (keep > 0 && char.IsHighSurrogate(value[keep - 1]))
        {
            keep--;
        }

        // Read by a model, wherever this computer is: 3,190,023 and not 31,90,023.
        return value[..keep] + CutStart + (Math.Max(value.Length, fullChars ?? 0) - keep).ToString("N0", CultureInfo.InvariantCulture) + CutEnd;
    }

    /// <summary>Whether <see cref="Cut"/> shortened the text.</summary>
    public static bool IsCut(string? text) =>
        text is not null && text.EndsWith(CutEnd, StringComparison.Ordinal) && text.Contains(CutStart, StringComparison.Ordinal);
}
