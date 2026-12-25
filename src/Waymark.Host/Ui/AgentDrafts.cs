namespace Waymark.Host.Ui;

/// <summary>What the owner typed to an agent and has not sent yet, with the workspace picked for it.</summary>
public sealed class AgentDraft
{
    public string Text { get; set; } = string.Empty;

    /// <summary>Null until the owner or the box picked one; empty means any.</summary>
    public string? Workspace { get; set; }
}

/// <summary>
/// One draft per conversation, and one per agent for something new. The chat keeps them, not the message box: the box leaves the page while a turn
/// runs or the agent is off, and a half-typed question must survive that without ending up in another conversation.
/// </summary>
public sealed class AgentDrafts
{
    private readonly Dictionary<(long Agent, long? Thread), AgentDraft> _drafts = [];

    public AgentDraft Of(long agentId, long? threadId)
    {
        if (!_drafts.TryGetValue((agentId, threadId), out var draft))
        {
            _drafts[(agentId, threadId)] = draft = new AgentDraft();
        }

        return draft;
    }
}
