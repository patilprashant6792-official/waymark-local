using System.Collections.Concurrent;
using Waymark.Core.Events;
using Waymark.Core.Workspaces;

namespace Waymark.Core.Security;

/// <summary>
/// The build-output folders of each workspace (decision J8): <c>target</c> beside a <c>pom.xml</c>, <c>build</c> beside a Gradle build file, <c>out</c>
/// beside IDE files. Derived from the files on disk and never stored, so a rule cannot go stale; the file watcher drops a workspace's entry when a build
/// file appears or goes.
/// </summary>
public interface IBuildOutputFolders
{
    /// <summary>The folders, relative with '/'; empty for an unknown or disabled workspace.</summary>
    IReadOnlyList<string> Get(long workspaceId);

    /// <summary>Drops the workspace's entry; the next lookup scans again.</summary>
    void Invalidate(long workspaceId);
}

public sealed class BuildOutputFolders : IBuildOutputFolders, IDisposable
{
    private readonly ConcurrentDictionary<long, IReadOnlyList<string>> _entries = new();
    private readonly IWorkspaceStore _workspaces;
    private readonly WorkspaceOptions _options;
    private readonly IDisposable _subscription;
    private long _generation;

    public BuildOutputFolders(IWorkspaceStore workspaces, WorkspaceOptions options, IEventBus events)
    {
        ArgumentNullException.ThrowIfNull(workspaces);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(events);
        _workspaces = workspaces;
        _options = options;
        _subscription = events.Subscribe<WorkspaceChanged>(change =>
        {
            Invalidate(change.WorkspaceId);
            return ValueTask.CompletedTask;
        });
    }

    // Task.Run keeps a caller with a synchronisation context (a Blazor circuit) from deadlocking, as AccessRuleCache.Get does.
    public IReadOnlyList<string> Get(long workspaceId) =>
        _entries.TryGetValue(workspaceId, out var cached)
            ? cached
            : Task.Run(() => LoadAsync(workspaceId, CancellationToken.None)).GetAwaiter().GetResult();

    public void Invalidate(long workspaceId)
    {
        Interlocked.Increment(ref _generation);
        _entries.TryRemove(workspaceId, out _);
    }

    public void Dispose() => _subscription.Dispose();

    private async Task<IReadOnlyList<string>> LoadAsync(long workspaceId, CancellationToken ct)
    {
        var generation = Interlocked.Read(ref _generation);
        var workspace = (await _workspaces.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(w => w.Id == workspaceId);
        IReadOnlyList<string> folders = [];
        if (workspace is { Enabled: true } && Directory.Exists(workspace.Path))
        {
            try
            {
                folders = await WorkspaceScanner.FindBuildOutputFoldersAsync(workspace.Path, _options, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An unreadable workspace has no derived blocks; the built-in policy still applies.
            }
        }

        if (generation == Interlocked.Read(ref _generation))
        {
            _entries[workspaceId] = folders;
        }

        return folders;
    }
}
