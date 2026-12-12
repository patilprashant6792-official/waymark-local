namespace Waymark.Core.Agents;

/// <summary>An agent was created, changed, switched on or off, or deleted. AgentId null: several changed.</summary>
public sealed record AgentsChanged(long? AgentId);

/// <summary>A task was queued, started, made progress, ended or was cancelled.</summary>
public sealed record AgentTaskChanged(long TaskId, long AgentId, AgentTaskStatus Status);

/// <summary>An agent call started or stopped waiting for the owner's approval.</summary>
public sealed record AgentApprovalsChanged;

/// <summary>A provider's key was saved, tested or removed, so what the worker may pick up can change.</summary>
public sealed record AgentProviderChanged(string Provider);
