using System.IO.Enumeration;
using Microsoft.Extensions.Configuration;

namespace Waymark.Core.Security;

/// <summary>
/// Decides which workspace-relative paths tools may read or change. Pure: no file system access.
/// Order of checks: restricted folders (the owner may unblock all but .git and .ssh), restricted file names, sensitive keywords anywhere in the path,
/// the owner's block rules, extension allow-list. A path the owner unblocked (UnblockPath) skips every built-in check but the .git and .ssh lock.
/// </summary>
public sealed class FileAccessPolicy
{
    public const string AdditionalExtensionsKey = "Waymark:Files:AdditionalAllowedExtensions";

    /// <summary>Source extensions to which the sensitive-word path rule does not apply (comma separated). Unset means <c>.java</c>; an empty value means none.</summary>
    public const string KeywordExemptExtensionsKey = "Waymark:Files:KeywordExemptExtensions";

    /// <summary>
    /// The name of the file a folder walk asks about to learn whether a folder may be entered at all. Every walker uses this one name, so a rule that
    /// opens a folder only for that probe (the build-output folders) is seen the same way everywhere.
    /// </summary>
    public const string FolderProbeName = "waymark-folder-probe";

    private const int MaxExtensionLength = 16;

    private static readonly HashSet<string> BlockedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".ssh", "node_modules", "bin", "obj", "packages", ".vs", ".idea", "backups", "logs",
        ".venv", "venv", "__pycache__", "site-packages", ".tox", ".nox", ".eggs", ".mypy_cache", ".pytest_cache", ".ruff_cache", ".ipynb_checkpoints",
        ".next", ".nuxt", ".svelte-kit", ".turbo", ".parcel-cache", ".angular", ".nx", "coverage",
        ".gradle", ".m2", ".kotlin",
    };

    // Version control (hooks run code, config can hold credentials) and SSH keys: no workspace rule can open these.
    private static readonly HashSet<string> LockedDirectories = new(StringComparer.OrdinalIgnoreCase) { ".git", ".ssh" };

    private static readonly HashSet<string> BlockedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", "connectionstrings.config", "web.config", "app.config", "id_rsa", "id_rsa.pub", "gcp-key.json",
        ".npmrc", ".yarnrc", ".yarnrc.yml", ".pypirc", ".netrc", "pip.conf", "pip.ini",
        "settings.xml", "settings-security.xml", "local.properties", "keystore.properties", "signing.properties",
    };

    private static readonly string[] BlockedNameGlobs =
    [
        "appsettings*.json", ".env.*", "*.pem", "*.pfx", "*.p12", "*.key", "*.cert",
        "*.db", "*.sqlite", "*.mdf", "*.ldf",
        "*.jks", "*.keystore", "*.truststore", "*.bks", "*.p8", "*.gpg", "*.asc", "secring.*",
        "application*.properties", "application*.yml", "application*.yaml", "bootstrap*.properties", "bootstrap*.yml", "bootstrap*.yaml",
    ];

    private static readonly string[] SensitiveKeywords = ["secret", "password", "credential", "apikey", "token", "private"];

    private static readonly string[] DefaultAllowedExtensions =
    [
        ".cs", ".vb", ".fs", ".csx",
        ".py", ".pyi", ".ipynb",
        ".csproj", ".vbproj", ".fsproj", ".sln", ".slnx", ".props", ".targets", ".config",
        ".md", ".txt", ".rst",
        ".html", ".htm", ".css", ".scss", ".less", ".js", ".ts", ".jsx", ".tsx", ".mjs", ".cjs", ".mts", ".cts", ".vue", ".svelte", ".razor", ".cshtml",
        ".ps1", ".sh", ".bat", ".cmd",
        ".xml", ".yml", ".yaml", ".toml", ".json", ".sql", ".resx", ".xaml",
        ".cfg", ".ini", ".in", ".lock",
        ".dockerignore", ".editorconfig", ".gitignore", ".gitattributes",
        ".java", ".jsp", ".jspx", ".jspf", ".tag", ".tagx",
        ".gradle", ".kts", ".properties",
        ".kt", ".groovy", ".scala",
        ".ftl", ".ftlh", ".vm", ".mustache", ".xhtml",
        ".proto", ".avsc", ".graphqls", ".graphql", ".xsd", ".wsdl", ".tld",
        ".mf", ".factories", ".imports", ".pro", ".lockfile",
    ];

    private static readonly string[] DefaultKeywordExemptExtensions = [".java"];

    private readonly HashSet<string> _allowedExtensions;
    private readonly HashSet<string> _keywordExemptExtensions;

    /// <param name="additionalExtensions">Extra extensions to allow, each like ".abc". Blocked folders, names and keywords still win.</param>
    /// <param name="keywordExemptExtensions">
    /// Source extensions the sensitive-word path rule skips, because their paths are package and class names (<c>auth/token/JwtTokenProvider.java</c>).
    /// Null means the default (<c>.java</c>); an empty list means none. Blocked folders, blocked names and the owner's rules still apply to them.
    /// </param>
    public FileAccessPolicy(IEnumerable<string>? additionalExtensions = null, IEnumerable<string>? keywordExemptExtensions = null)
    {
        _allowedExtensions = new HashSet<string>(DefaultAllowedExtensions, StringComparer.OrdinalIgnoreCase);
        foreach (var extension in additionalExtensions ?? [])
        {
            _allowedExtensions.Add(NormalizeExtension(extension));
        }

        _keywordExemptExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extension in keywordExemptExtensions ?? DefaultKeywordExemptExtensions)
        {
            _keywordExemptExtensions.Add(NormalizeExtension(extension));
        }
    }

    public static FileAccessPolicy FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var exempt = configuration[KeywordExemptExtensionsKey];
        return new FileAccessPolicy(
            SplitList(configuration[AdditionalExtensionsKey]),
            exempt is null ? null : SplitList(exempt));
    }

    private static string[] SplitList(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? [] : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The built-in blocked folder names. Shown in the admin UI; all but <see cref="LockedFolders"/> can be unblocked per workspace.</summary>
    public static IReadOnlyCollection<string> BaselineFolders => BlockedDirectories;

    /// <summary>The built-in blocked folders no workspace rule can unblock.</summary>
    public static IReadOnlyCollection<string> LockedFolders => LockedDirectories;

    /// <summary>The built-in blocked folders the owner may unblock with an <see cref="AccessRuleKind.UnblockFolder"/> rule.</summary>
    public static IReadOnlyCollection<string> UnblockableFolders { get; } =
        BlockedDirectories.Where(name => !LockedDirectories.Contains(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="folderName"/> is blocked by default and an owner rule may open it.</summary>
    public static bool IsUnblockableFolder(string? folderName) =>
        folderName is not null && BlockedDirectories.Contains(folderName) && !LockedDirectories.Contains(folderName);

    /// <summary>The built-in blocked file names and patterns.</summary>
    public static IReadOnlyCollection<string> BaselineFileNames => [.. BlockedFileNames, .. BlockedNameGlobs];

    /// <summary>The built-in words that block a path.</summary>
    public static IReadOnlyCollection<string> BaselineKeywords => SensitiveKeywords;

    /// <summary>The file types allowed everywhere (built in plus the configured extras).</summary>
    public IReadOnlyCollection<string> AllowedExtensions => _allowedExtensions;

    /// <summary>The source extensions the sensitive-word path rule skips (shown on the Access rules page).</summary>
    public IReadOnlyCollection<string> KeywordExemptExtensions => _keywordExemptExtensions;

    /// <summary>Null when the path is allowed, otherwise the reason it is refused. An empty path is the workspace root and is allowed.</summary>
    public string? Evaluate(string? relativePath) => Evaluate(relativePath, WorkspaceAccessRules.Empty);

    /// <summary>
    /// Like <see cref="Evaluate(string?)"/> with one workspace's rules. The built-in blocks are checked first. An UnblockFolder rule lifts a built-in
    /// folder-name block; an UnblockPath rule lifts every built-in block on its path and below it. Neither ever opens .git or .ssh. The owner's block
    /// rules then block more, or AllowExtension rules allow one more file type.
    /// </summary>
    public string? Evaluate(string? relativePath, WorkspaceAccessRules rules) => Evaluate(relativePath, rules, keysView: false);

    /// <summary>
    /// Null when <paramref name="relativePath"/> may be shown as keys only (<see cref="SettingsKeyView"/>): its name is a blocked settings name the
    /// view applies to, and every other check (folders, build output, sensitive words, the owner's rules) passes. Otherwise the reason it is refused.
    /// Only <c>code_read</c> uses this; every other tool stays refused.
    /// </summary>
    public string? EvaluateKeysView(string? relativePath, WorkspaceAccessRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var fileName = Path.GetFileName((relativePath ?? string.Empty).Replace('\\', '/').TrimEnd('/'));
        return SettingsKeyView.Applies(fileName)
            ? Evaluate(relativePath, rules, keysView: true)
            : Evaluate(relativePath, rules, keysView: false) ?? "Only a settings file (appsettings*.json, .env, application*.properties or .yml) can be shown as keys.";
    }

    /// <summary>
    /// Null when a folder walker (the index, code_grep, the skeleton) may enter <paramref name="relativeFolder"/>. Like the probe every walker uses,
    /// except that a sensitive word in the folder path does not stop the walk while some source extension is exempt from that rule
    /// (<c>com/acme/auth/token/</c> holds Java packages): each file inside is still judged on its own, so <c>token/notes.txt</c> stays hidden.
    /// A folder above a path the owner unblocked may be entered too, so that path is found; everything else inside is still judged on its own.
    /// Folder operations that change files (delete, move) keep using <see cref="Evaluate(string?, WorkspaceAccessRules)"/>.
    /// </summary>
    public string? EvaluateWalkFolder(string? relativeFolder, WorkspaceAccessRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var folder = (relativeFolder ?? string.Empty).Replace('\\', '/').TrimEnd('/');
        if (folder.Length == 0)
        {
            return null;
        }

        var reason = Evaluate($"{folder}/{FolderProbeName}", rules, keysView: false, walkFolder: true);
        if (reason is null)
        {
            return null;
        }

        // .git and .ssh are never on the way to an unblocked path: no rule can name a path through them.
        var segments = folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != ".").ToArray();
        return rules.LeadsToUnblockedPath(segments) && !segments.Any(LockedDirectories.Contains) ? null : reason;
    }

    // keysView: the blocked-name check and the extension list are skipped for a settings file whose keys alone will be shown.
    // walkFolder: the path is a walker's folder probe; the sensitive-word rule is left to the files inside when an extension is exempt from it.
    private string? Evaluate(string? relativePath, WorkspaceAccessRules rules, bool keysView, bool walkFolder = false)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var segments = (relativePath ?? string.Empty)
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => segment != ".")
            .ToArray();
        if (segments.Length == 0)
        {
            return null;
        }

        // An UnblockPath rule on this path or a folder above it lifts every built-in block below, except .git and .ssh; the owner's own block rules still apply.
        var unblocked = rules.UnblocksPath(segments);
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (!BlockedDirectories.Contains(segment))
            {
                continue;
            }

            if (LockedDirectories.Contains(segment))
            {
                return $"'{segment}' is a restricted folder (version control or private keys) and cannot be unblocked.";
            }

            if (!unblocked && !rules.UnblocksFolder(segments, index))
            {
                return $"'{segment}' is a restricted folder (build output, dependencies or logs). If it holds your code, unblock it under Workspaces, Access rules.";
            }
        }

        // Build output is blocked by where it is (target beside a pom.xml ...), which only the workspace's scan knows; the rules carry it.
        var outputReason = unblocked ? null : rules.EvaluateOutput(segments);
        if (outputReason is not null)
        {
            return outputReason;
        }

        var fileName = segments[^1];
        if (!keysView && !unblocked && (BlockedFileNames.Contains(fileName) || BlockedNameGlobs.Any(glob => FileSystemName.MatchesSimpleExpression(glob, fileName, ignoreCase: true))))
        {
            return "This file type holds configuration secrets, keys or databases. If this one is yours to open, unblock it under Workspaces, Access rules.";
        }

        var extension = Path.GetExtension(fileName);
        var keywordExempt = unblocked || _keywordExemptExtensions.Contains(extension) || (walkFolder && _keywordExemptExtensions.Count > 0);
        if (!keywordExempt)
        {
            var joined = string.Join('/', segments);
            foreach (var keyword in SensitiveKeywords)
            {
                if (joined.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return $"The path contains '{keyword}', which marks sensitive content. If it is your code, unblock it under Workspaces, Access rules.";
                }
            }
        }

        var ruleReason = rules.EvaluateBlocks(segments);
        if (ruleReason is not null)
        {
            return ruleReason;
        }

        if (!keysView && !unblocked && extension.Length > 0 && !IsServiceFile(segments) && !_allowedExtensions.Contains(extension) && !rules.AllowedExtensions.Contains(extension))
        {
            return $"The extension '{extension}' is not on the allowed list.";
        }

        return null;
    }

    /// <exception cref="FileAccessDeniedException">The path is refused.</exception>
    public void EnsureAllowed(string? relativePath) => EnsureAllowed(relativePath, WorkspaceAccessRules.Empty);

    /// <exception cref="FileAccessDeniedException">The path is refused.</exception>
    public void EnsureAllowed(string? relativePath, WorkspaceAccessRules rules)
    {
        var reason = Evaluate(relativePath, rules);
        if (reason is not null)
        {
            throw new FileAccessDeniedException(relativePath ?? string.Empty, reason);
        }
    }

    /// <summary>A Java service-loader file (<c>META-INF/services/com.acme.spi.Provider</c>): named after an interface, so its "extension" is a class name. It is text.</summary>
    private static bool IsServiceFile(string[] segments) =>
        segments.Length >= 3
        && segments[^3].Equals("META-INF", StringComparison.OrdinalIgnoreCase)
        && segments[^2].Equals("services", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeExtension(string? extension)
    {
        var value = extension?.Trim() ?? string.Empty;
        if (value.Length < 2 || value.Length > MaxExtensionLength || value[0] != '.' || !value.Skip(1).All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException($"'{value}' is not a valid extension. Use a dot followed by letters or digits, for example .proto.", nameof(extension));
        }

        return value.ToLowerInvariant();
    }
}
