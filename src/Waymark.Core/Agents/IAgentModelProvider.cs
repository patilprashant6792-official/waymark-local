using System.Text.Json;

namespace Waymark.Core.Agents;

// The provider-neutral conversation every model provider maps to and from its own wire format. A new provider (OpenAI, Gemini) is one class
// implementing IAgentModelProvider; the runner, queue, credentials and pages do not change.

public enum ModelRole
{
    User,
    Assistant
}

public abstract record ModelPart;

public sealed record ModelText(string Text) : ModelPart;

/// <summary>A tool call the model asked for. Arguments is the JSON object it produced.</summary>
public sealed record ModelToolCall(string Id, string Name, JsonElement Arguments) : ModelPart;

/// <summary>What a tool returned, sent back in the next user message under the call's id.</summary>
public sealed record ModelToolResult(string CallId, string Text, bool IsError) : ModelPart;

/// <summary>What a part only its provider understands is for.</summary>
public enum ModelOpaqueUse
{
    /// <summary>The model's own reasoning. It may be left out (the model then goes on without it), but never changed.</summary>
    Reasoning,

    /// <summary>A summary the provider made of everything before it, which it replaces.</summary>
    Summary
}

/// <summary>A part of a reply only the provider understands, kept and sent back exactly as it came. Kind is the provider's own name for it.</summary>
public sealed record ModelOpaque(string Kind, ModelOpaqueUse Use, JsonElement Json) : ModelPart;
public sealed record ModelMessage(ModelRole Role, IReadOnlyList<ModelPart> Parts);

/// <summary>A tool as the model sees it: the name, the description and the JSON schema of its input, exactly as tools/list gave them.</summary>
public sealed record ModelToolSpec(string Name, string Description, JsonElement InputSchema);

/// <summary>One turn to complete. It names no length: the provider gives every reply the most its model can write.</summary>
/// <param name="CompactionTriggerTokens">Above this many input tokens the provider summarizes what came before; null for no summaries.</param>
public sealed record ModelRequest(
    string Model,
    string System,
    IReadOnlyList<ModelMessage> Messages,
    IReadOnlyList<ModelToolSpec> Tools,
    int? CompactionTriggerTokens = null);

/// <summary>Why the model stopped. Paused: a long turn the provider paused; send the conversation back as it is to let it continue.</summary>
public enum ModelStop
{
    EndTurn,
    ToolUse,
    MaxTokens,
    Refusal,
    ContextExceeded,
    Paused,
    Other
}

/// <param name="Requests">What each request the provider bills by itself used, when there was more than one behind this turn; they add up to <paramref name="Usage"/>. Null for one.</param>
public sealed record ModelTurn(IReadOnlyList<ModelPart> Parts, ModelStop Stop, AgentUsage Usage, string? RawStop = null, IReadOnlyList<AgentUsage>? Requests = null);

public enum ModelFailure
{
    /// <summary>The key is wrong, revoked or lacks permission: nothing will work until the owner fixes it.</summary>
    Unauthorized,

    /// <summary>Too many requests, or a spend limit; RetryAfter says when to try again when the provider said so.</summary>
    RateLimited,

    /// <summary>The provider is overloaded or failed on its side; trying again later may work.</summary>
    Transient,

    /// <summary>The request itself is wrong (an unknown model, a schema the provider rejects): the same request will fail again.</summary>
    BadRequest
}

/// <summary>A provider call failed. The message is safe to show and store: it never holds the key or the request.</summary>
public sealed class ModelProviderException : Exception
{
    public ModelProviderException(ModelFailure failure, string message, TimeSpan? retryAfter = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        RetryAfter = retryAfter;
    }

    public ModelFailure Failure { get; }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>Whether a key works, in words for the Setup page, and the models it can use (empty when unknown).</summary>
/// <param name="KeyRejected">The provider refused the key itself, as opposed to a check that could not be made (no network, an outage).</param>
/// <param name="Details">The same models with what the provider says about each; null when it only gave names.</param>
public sealed record ModelKeyCheck(bool Ok, string Message, IReadOnlyList<string> Models, bool KeyRejected = false, IReadOnlyList<AgentModelInfo>? Details = null)
{
    /// <summary>The models with what is known about each.</summary>
    public IReadOnlyList<AgentModelInfo> Listed => Details ?? [.. Models.Select(id => new AgentModelInfo(id, id))];
}

/// <summary>One model provider: checks a key and runs one turn of a conversation with tools.</summary>
public interface IAgentModelProvider
{
    /// <summary>Lower-case id stored on agents and in settings keys, such as anthropic.</summary>
    string Id { get; }

    string DisplayName { get; }

    string DefaultModel { get; }

    /// <summary>Models offered in the editor before a key check listed the real ones.</summary>
    IReadOnlyList<string> SuggestedModels { get; }

    /// <summary>Where the owner gets a key.</summary>
    string KeyUrl { get; }

    /// <summary>Whether the provider can summarize a long conversation of this model itself (<see cref="ModelRequest.CompactionTriggerTokens"/>).</summary>
    bool CompactsConversations(string model) => false;
    /// <summary>Checks the key without spending tokens where the provider allows it. Never throws for a rejected key: Ok is false.</summary>
    Task<ModelKeyCheck> CheckKeyAsync(string apiKey, CancellationToken ct);

    /// <summary>Every model the key can use, newest first. Never throws for a rejected key or an outage: Problem says what happened.</summary>
    async Task<AgentModelListing> ListModelsAsync(string apiKey, CancellationToken ct)
    {
        var check = await CheckKeyAsync(apiKey, ct).ConfigureAwait(false);
        return check.Ok ? new AgentModelListing(check.Listed) : new AgentModelListing([], check.Message, check.KeyRejected);
    }

    /// <exception cref="ModelProviderException">The provider refused or failed after the provider's own retries.</exception>
    Task<ModelTurn> CompleteAsync(ModelRequest request, string apiKey, CancellationToken ct);
}
