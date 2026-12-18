namespace Waymark.Core.Security;

/// <summary>
/// What a workspace rule does. Most rules add to the built-in policy: they block more, or allow one more file type.
/// UnblockFolder and UnblockPath are the exceptions: they lift built-in blocks on what the owner chose, because a blocked name, word or type
/// (packages, credential_manager.py) can still be the owner's own code.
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

    /// <summary>
    /// One file or folder, by its exact path from the workspace root, that the owner opens although a built-in block covers it (a sensitive word such as
    /// credential in its path, a secret file type, a blocked folder name, build output, a file type off the list). It lifts every built-in block on that
    /// path and everything under it, except .git and .ssh. The owner's own block rules still apply. Values tools return are still redacted.
    /// </summary>
    UnblockPath,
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
