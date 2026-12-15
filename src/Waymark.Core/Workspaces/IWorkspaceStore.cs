namespace Waymark.Core.Workspaces;

/// <param name="WaymarkAgents">Waymark's built-in agents may work here. Off until the owner opts the workspace in.</param>
public sealed record Workspace(
    long Id,
    string Name,
    string Path,
    bool Enabled,
    DateTimeOffset AddedUtc,
    DateTimeOffset? LastIndexedUtc,
    bool WaymarkAgents = false);

public interface IWorkspaceStore
{
    /// <summary>Stores a new enabled workspace, with Waymark's agents off. Null when the name or the path is already registered (compared ignoring case).</summary>
    Task<Workspace?> AddAsync(string name, string path, DateTimeOffset now, CancellationToken ct);

    Task<Workspace?> GetByNameAsync(string name, CancellationToken ct);

    Task<IReadOnlyList<Workspace>> ListAsync(CancellationToken ct);

    /// <summary>False when the workspace does not exist.</summary>
    Task<bool> SetEnabledAsync(long id, bool enabled, CancellationToken ct);

    /// <summary>Lets Waymark's built-in agents work in the workspace, or stops them. False when the workspace does not exist.</summary>
    Task<bool> SetWaymarkAgentsAsync(long id, bool allowed, CancellationToken ct);

    /// <summary>False when the workspace does not exist.</summary>
    Task<bool> MarkIndexedAsync(long id, DateTimeOffset at, CancellationToken ct);

    /// <summary>False when the workspace does not exist.</summary>
    Task<bool> RemoveAsync(long id, CancellationToken ct);
}
