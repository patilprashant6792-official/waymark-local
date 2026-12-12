namespace Waymark.Core.Agents;

/// <summary>
/// Keeps a long tool loop inside the model's context: when the conversation outgrows the budget, the oldest tool results are shortened to a
/// stub that says so. Messages are never removed, because every tool call must keep its result. Pure, so it is tested on its own.
/// </summary>
public static class AgentConversation
{
    public const int StubChars = 300;
    public const string TrimmedNote = "\n[Earlier tool result shortened to save context. Call the tool again if you need it.]";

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
                _ => 0,
            };
        }

        return size;
    }

    /// <summary>Shortens the oldest tool results, oldest first, until the conversation fits or only the newest ones are left. Returns how many it shortened.</summary>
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

        return trimmed;
    }

    /// <summary>Cuts text to a length, saying how much was left out.</summary>
    public static string Cut(string? text, int maxChars)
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

        return value[..keep] + $"\n[Cut: {value.Length - keep:N0} more characters.]";
    }
}
