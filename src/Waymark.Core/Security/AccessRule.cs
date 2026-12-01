namespace Waymark.Core.Security;

/// <summary>
/// What a workspace rule does. Most rules add to the built-in policy: they block more, or allow one more file type.
/// UnblockFolder is the one exception: it lifts the built-in block of one folder the owner chose, because a folder can carry a blocked name
/// (packages, logs, bin) and still hold source code.
/// </summary>
public enum AccessRuleKind
{
    /// <summary>A folder name (may use * and ?) anywhere in the path, or a path from the workspace root such as src/Legacy.</summary>
    BlockFolder,

    /// <summary>A file name or pattern such as *.sql or notes-*.txt.</summary>
    BlockFileName,

    /// <summary>A word that, found anywhere in a path, blocks it.</summary>
    BlockKeyword,

    /// <summary>A file type (for example .proto) that tools may open in this workspace. The built-in blocks still win.</summary>
    AllowExtension,

    /// <summary>
    /// A folder the built-in policy blocks by name (packages, logs, bin...) that the owner opens anyway: a bare name such as packages lifts it everywhere,
    /// a path from the workspace root such as src/packages lifts only that folder. .git and .ssh can never be unblocked; every other built-in block
    /// (secret file names, sensitive words, file types) and the owner's own block rules still apply inside it.
    /// </summary>
    UnblockFolder,
}

/// <summary>One rule the owner saved for a workspace in the admin UI.</summary>
public sealed record AccessRule(
    long Id,
    long WorkspaceId,
    AccessRuleKind Kind,
    string Pattern,
    bool Enabled,
    string Note,
    DateTimeOffset CreatedUtc);
