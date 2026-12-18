using System.IO.Enumeration;

namespace Waymark.Core.Security;

/// <summary>
/// The enabled rules of one workspace, ready to match paths. Immutable. Folder rules with a '/' are paths from the workspace root;
/// the others match any single folder name. Matching ignores case.
/// </summary>
public sealed class WorkspaceAccessRules
{
    private readonly string[] _folders;
    private readonly string[] _fileNames;
    private readonly string[] _keywords;
    private readonly string[] _unblockedFolders;
    private readonly string[][] _unblockedPaths;
    private readonly string[][] _outputFolders;
    private readonly List<AccessRule> _active;

    private static readonly HashSet<string> OpenOutputFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "generated-sources", "generated-test-sources", "generated",
    };

    /// <param name="rules">The workspace's stored rules.</param>
    /// <param name="outputFolders">
    /// Build-output folders found from the build files beside them (paths from the workspace root with '/'). They are derived, never stored, and act as
    /// block rules that an UnblockFolder rule can lift.
    /// </param>
    public WorkspaceAccessRules(IEnumerable<AccessRule> rules, IEnumerable<string>? outputFolders = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var active = rules.Where(rule => rule.Enabled).ToList();
        _active = active;
        _folders = Patterns(active, AccessRuleKind.BlockFolder);
        _fileNames = Patterns(active, AccessRuleKind.BlockFileName);
        _keywords = Patterns(active, AccessRuleKind.BlockKeyword);
        _unblockedFolders = Patterns(active, AccessRuleKind.UnblockFolder);
        _unblockedPaths = Patterns(active, AccessRuleKind.UnblockPath)
            .Select(path => path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            .Where(segments => segments.Length > 0)
            .ToArray();
        OutputFolders = (outputFolders ?? [])
            .Select(folder => folder.Replace('\\', '/').Trim('/'))
            .Where(folder => folder.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _outputFolders = OutputFolders.Select(folder => folder.Split('/', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        AllowedExtensions = new HashSet<string>(Patterns(active, AccessRuleKind.AllowExtension), StringComparer.OrdinalIgnoreCase);
        UnblocksOnly = active.TrueForAll(rule => IsUnblock(rule.Kind))
            ? this
            : new WorkspaceAccessRules(active.Where(rule => IsUnblock(rule.Kind)), OutputFolders);
    }

    private static bool IsUnblock(AccessRuleKind kind) => kind is AccessRuleKind.UnblockFolder or AccessRuleKind.UnblockPath;

    public static WorkspaceAccessRules Empty { get; } = new([]);

    /// <summary>Extra file types tools may open. The built-in blocks are checked first, so these never reach a secret.</summary>
    public IReadOnlySet<string> AllowedExtensions { get; }

    /// <summary>The derived build-output folders of the workspace (shown on the Access rules page).</summary>
    public IReadOnlyList<string> OutputFolders { get; }

    /// <summary>
    /// Only the UnblockFolder and UnblockPath rules of this workspace, with its build-output folders. The code index judges files by the built-in policy
    /// alone (the owner's block rules are applied when a tool opens a file); it still has to enter what the owner unblocked, or that code would never
    /// be found, and it must keep out of build output like every tool.
    /// </summary>
    public WorkspaceAccessRules UnblocksOnly { get; }

    /// <summary>
    /// Null unless the path lies under a build-output folder P. Open inside P: <c>generated-sources</c>, <c>generated-test-sources</c> and <c>generated</c>
    /// (annotation processor and code generator output), and the folder probe <c>P/waymark-folder-probe</c>, so a walker can enter P to reach them.
    /// An UnblockFolder rule that names P lifts the block. Otherwise the reason names P and how to unblock it.
    /// </summary>
    public string? EvaluateOutput(IReadOnlyList<string> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        foreach (var output in _outputFolders)
        {
            if (segments.Count < output.Length || !IsPrefix(output, segments))
            {
                continue;
            }

            if (segments.Count > output.Length)
            {
                var next = segments[output.Length];
                if (OpenOutputFolders.Contains(next))
                {
                    return null;
                }

                if (segments.Count == output.Length + 1 && next.Equals(FileAccessPolicy.FolderProbeName, StringComparison.Ordinal))
                {
                    return null;
                }
            }

            if (UnblocksFolder(segments, output.Length - 1))
            {
                return null;
            }

            var path = string.Join('/', output);
            return $"'{path}' is build output ({MarkerText(output[^1])} beside it marks it). If it holds code you need, unblock '{path}' under Workspaces, Access rules.";
        }

        return null;
    }

    /// <summary>What marks a folder of this name as build output, as the workspace scan decides it (N22: <c>out/</c> is marked by IntelliJ files).</summary>
    public static string MarkerText(string folderName) => folderName.ToLowerInvariant() switch
    {
        "out" => "an IntelliJ module file (.iml) or .idea folder",
        "target" => "a pom.xml or an sbt build",
        "build" => "a Gradle build file",
        "bin" or "obj" => "a .NET project file",
        _ => "a build file",
    };

    private static bool IsPrefix(string[] prefix, IReadOnlyList<string> segments)
    {
        for (var i = 0; i < prefix.Length; i++)
        {
            if (!prefix[i].Equals(segments[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when an UnblockFolder rule lifts the built-in block of the folder at <paramref name="index"/> of <paramref name="segments"/>.
    /// A rule without '/' names the folder anywhere; a rule with '/' is the folder's exact path from the workspace root.
    /// </summary>
    public bool UnblocksFolder(IReadOnlyList<string> segments, int index)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, segments.Count);
        if (_unblockedFolders.Length == 0)
        {
            return false;
        }

        string? folderPath = null;
        foreach (var pattern in _unblockedFolders)
        {
            if (!pattern.Contains('/'))
            {
                if (pattern.Equals(segments[index], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            folderPath ??= string.Join('/', segments.Take(index + 1));
            if (pattern.Equals(folderPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when an UnblockPath rule names <paramref name="segments"/> or a folder above it: every built-in block on the path is lifted
    /// (but never .git or .ssh, which no rule can name). <paramref name="segments"/> are the path parts without '.' entries.
    /// </summary>
    public bool UnblocksPath(IReadOnlyList<string> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        foreach (var path in _unblockedPaths)
        {
            if (path.Length <= segments.Count && IsPrefix(path, segments))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when an UnblockPath rule names something below the folder <paramref name="folderSegments"/>. A folder walker (the code index, code_grep,
    /// the skeleton) may then enter the folder to reach it; every other file and folder inside is still judged on its own.
    /// </summary>
    public bool LeadsToUnblockedPath(IReadOnlyList<string> folderSegments)
    {
        ArgumentNullException.ThrowIfNull(folderSegments);
        foreach (var path in _unblockedPaths)
        {
            if (path.Length > folderSegments.Count && IsPrefix([.. folderSegments], path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>These rules plus one enabled UnblockPath rule for <paramref name="path"/>: what an Unblock button would make of them.</summary>
    public WorkspaceAccessRules WithUnblockedPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new WorkspaceAccessRules([.. _active, new AccessRule(0, 0, AccessRuleKind.UnblockPath, path, true, string.Empty, DateTimeOffset.MinValue)], OutputFolders);
    }

    /// <summary>Null when no block rule matches, otherwise the reason. <paramref name="segments"/> are the path parts without '.' entries.</summary>
    public string? EvaluateBlocks(IReadOnlyList<string> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0)
        {
            return null;
        }

        var joined = string.Join('/', segments);
        foreach (var folder in _folders)
        {
            var matches = folder.Contains('/')
                ? joined.Equals(folder, StringComparison.OrdinalIgnoreCase) || joined.StartsWith(folder + '/', StringComparison.OrdinalIgnoreCase)
                : segments.Any(segment => FileSystemName.MatchesSimpleExpression(folder, segment, ignoreCase: true));
            if (matches)
            {
                return Reason("folder", folder);
            }
        }

        var fileName = segments[^1];
        foreach (var pattern in _fileNames)
        {
            if (FileSystemName.MatchesSimpleExpression(pattern, fileName, ignoreCase: true))
            {
                return Reason("file name", pattern);
            }
        }

        foreach (var keyword in _keywords)
        {
            if (joined.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return Reason("word", keyword);
            }
        }

        return null;
    }

    private static string Reason(string what, string pattern) =>
        $"Blocked by your workspace rule ({what} '{pattern}'). Change it under Workspaces, Access rules.";

    private static string[] Patterns(List<AccessRule> rules, AccessRuleKind kind) =>
        rules.Where(rule => rule.Kind == kind).Select(rule => rule.Pattern).ToArray();
}
