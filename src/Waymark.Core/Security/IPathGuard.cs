using Waymark.Core.Workspaces;

namespace Waymark.Core.Security;

/// <summary>A path that passed the guard. RelativePath uses '/' and is empty for the workspace root.</summary>
public sealed record GuardedPath(Workspace Workspace, string RelativePath, string AbsolutePath);

/// <summary>The single gate every tool passes a path through before touching the disk.</summary>
public interface IPathGuard
{
    /// <summary>Finds an enabled workspace by name. '*' is refused: use it only in tools that loop over workspaces themselves.</summary>
    /// <exception cref="ArgumentException">The name is empty or '*'.</exception>
    /// <exception cref="KeyNotFoundException">No workspace has that name.</exception>
    /// <exception cref="InvalidOperationException">The workspace is disabled.</exception>
    Task<Workspace> GetWorkspaceAsync(string? workspaceName, CancellationToken ct);

    /// <summary>Resolves a workspace-relative path to a canonical absolute path inside the workspace.</summary>
    /// <exception cref="FileAccessDeniedException">Outside the workspace, through a link that leaves it, or refused by the policy.</exception>
    GuardedPath Resolve(Workspace workspace, string? relativePath);

    /// <summary>GetWorkspaceAsync followed by Resolve.</summary>
    Task<GuardedPath> ResolveAsync(string? workspaceName, string? relativePath, CancellationToken ct);

    /// <summary>
    /// Like <see cref="Resolve"/> for a settings file refused only by its name (appsettings*.json, .env, application*.yml ...), whose keys alone
    /// <c>code_read</c> may show through <see cref="SettingsKeyView"/>. Every other check still applies. No other tool may call this.
    /// </summary>
    /// <exception cref="FileAccessDeniedException">Not such a settings file, or refused for another reason.</exception>
    GuardedPath ResolveKeysView(Workspace workspace, string? relativePath) =>
        throw new FileAccessDeniedException(relativePath ?? string.Empty, "This file cannot be shown as keys here.");
}
