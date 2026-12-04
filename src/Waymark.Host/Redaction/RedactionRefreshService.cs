using Waymark.Core.Events;
using Waymark.Core.Security;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;
using Waymark.Data.Sqlite;

namespace Waymark.Host.Redaction;

/// <summary>
/// Keeps the scanner's two changeable inputs current. (1) The known values: the secret values of this computer's credential files (cloud CLIs,
/// package managers, git, databases), the .NET user-secrets folders, the enabled workspaces' settings files (.env, appsettings*.json, web.config
/// and the like) and Waymark's own environment, read into memory only and published as one <see cref="KnownValueSet"/>. (2) The owner's custom
/// rules in custom-redaction-rules.json in the data folder. Both are read at start, after a workspace or settings file changes, and every minute
/// for files changed by other programs; unchanged files are not read again, and workspace folders are walked again every ten minutes.
/// Nothing is logged but counts and file names, never a value.
/// </summary>
public sealed class RedactionRefreshService(
    IWorkspaceService workspaces,
    IEventBus events,
    SafetyOptions safety,
    WaymarkDataOptions data,
    TimeProvider time,
    ILogger<RedactionRefreshService> logger) : BackgroundService
{
    /// <summary>A settings file larger than this is not read: real credential files are a few kilobytes.</summary>
    public const long MaxFileBytes = 1024 * 1024;

    private const int MaxUserSecretsFolders = 200;
    private const int MaxWalkDepth = 8;
    private const int MaxWalkEntries = 50_000;

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan WalkInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(500);

    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Dictionary<string, CachedFile> _files = new(StringComparer.Ordinal);
    private IReadOnlyList<KnownValueFile> _workspaceFiles = [];
    private DateTimeOffset _lastWalk = DateTimeOffset.MinValue;
    private bool _walkRequested = true;
    private CachedFile? _customRules;
    private int _lastCount = -1;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!safety.RedactSecrets)
        {
            return;
        }

        using var fileChanges = events.Subscribe<FileChanged>(change =>
        {
            if (KnownValueLocations.IsWorkspaceSettingsFile(change.RelativePath))
            {
                _walkRequested = true;
                Signal();
            }

            return ValueTask.CompletedTask;
        });
        using var codeChanges = events.Subscribe<CodeFilesChanged>(change =>
        {
            if (change.Whole || change.Paths.Any(KnownValueLocations.IsWorkspaceSettingsFile))
            {
                _walkRequested = true;
                Signal();
            }

            return ValueTask.CompletedTask;
        });
        using var workspaceChanges = events.Subscribe<WorkspaceChanged>(_ =>
        {
            _walkRequested = true;
            Signal();
            return ValueTask.CompletedTask;
        });

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Refreshing the values and rules used to hide secrets failed; it will be tried again");
            }

            try
            {
                if (await _signal.WaitAsync(Interval, stoppingToken))
                {
                    // Several changes in a row (a checkout, a save-all) become one refresh.
                    await Task.Delay(Debounce, stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public override void Dispose()
    {
        _signal.Dispose();
        base.Dispose();
    }

    private void Signal()
    {
        try
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // A refresh is already pending.
        }
        catch (ObjectDisposedException)
        {
            // Stopping.
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        await RefreshCustomRulesAsync(ct);
        if (!safety.HarvestKnownValues)
        {
            return;
        }

        var values = new List<KnownValue>();
        foreach (var value in KnownValueExtractor.FromEnvironment(Environment.GetEnvironmentVariables()))
        {
            values.Add(new KnownValue(value, "process-env"));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roaming = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) : null;
        var sources = new List<KnownValueFile>();
        if (!string.IsNullOrWhiteSpace(home))
        {
            sources.AddRange(KnownValueLocations.MachineFiles(home, roaming));
            sources.AddRange(UserSecretsFiles(KnownValueLocations.UserSecretsRoots(home, roaming)));
        }

        if (_walkRequested || time.GetUtcNow() - _lastWalk >= WalkInterval)
        {
            _walkRequested = false;
            _lastWalk = time.GetUtcNow();
            _workspaceFiles = await FindWorkspaceFilesAsync(ct);
        }

        sources.AddRange(_workspaceFiles);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (!seenPaths.Add(source.Path))
            {
                continue;
            }

            var file = await ReadAsync(source.Path, ct);
            if (file is null)
            {
                continue;
            }

            foreach (var value in file.Values)
            {
                values.Add(new KnownValue(value, source.Kind));
            }
        }

        // Files that are gone are forgotten, so their values stop being hidden too.
        foreach (var stale in _files.Keys.Where(path => !seenPaths.Contains(path)).ToList())
        {
            _files.Remove(stale);
        }

        var set = KnownValueSet.Create(values);
        KnownValues.Publish(set);
        if (set.Count != _lastCount)
        {
            _lastCount = set.Count;
            logger.LogInformation(
                "Hiding {Count} known secret values and their encoded forms, read from {Files} files on this computer and Waymark's environment",
                set.Count,
                _files.Count(entry => entry.Value.Values.Count > 0));
        }
    }

    private async Task RefreshCustomRulesAsync(CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(data.DatabasePath);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        var path = Path.Combine(directory, CustomRedactionRules.FileName);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            if (_customRules is not null)
            {
                _customRules = null;
                CustomRedactionRules.Clear();
                logger.LogInformation("The custom redaction rules file was removed; only the built-in rules are used");
            }

            return;
        }

        if (_customRules is { } known && known.Length == info.Length && known.WrittenUtc == info.LastWriteTimeUtc)
        {
            return;
        }

        _customRules = new CachedFile(info.Length, info.LastWriteTimeUtc, []);
        if (info.Length > MaxFileBytes)
        {
            CustomRedactionRules.Clear();
            logger.LogWarning("The custom redaction rules file {Path} is larger than {Max} bytes and was not read", path, MaxFileBytes);
            return;
        }

        string json;
        try
        {
            json = await File.ReadAllTextAsync(path, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The custom redaction rules file {Path} could not be read", path);
            return;
        }

        var load = CustomRedactionRules.Apply(json);
        logger.LogInformation("Using {Count} custom redaction rules from {Path}", load.Loaded, path);
        foreach (var problem in load.Problems)
        {
            logger.LogWarning("Custom redaction rule refused: {Problem}", problem);
        }
    }

    // The values of one file, read again only when its size or time changed. Null when the file is missing, too large or unreadable.
    private async Task<CachedFile?> ReadAsync(string path, CancellationToken ct)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        if (_files.TryGetValue(path, out var cached) && cached.Length == info.Length && cached.WrittenUtc == info.LastWriteTimeUtc)
        {
            return cached;
        }

        if (info.Length > MaxFileBytes)
        {
            logger.LogDebug("{Path} is larger than {Max} bytes; its values are not read", path, MaxFileBytes);
            return null;
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, ct);
            var file = new CachedFile(info.Length, info.LastWriteTimeUtc, KnownValueExtractor.FromFile(path, text));
            _files[path] = file;
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "{Path} could not be read for known secret values", path);
            return null;
        }
    }

    private static IEnumerable<KnownValueFile> UserSecretsFiles(IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            IEnumerable<string> folders;
            try
            {
                folders = Directory.Exists(root)
                    ? Directory.EnumerateDirectories(root).Take(MaxUserSecretsFolders).ToList()
                    : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                folders = [];
            }

            foreach (var folder in folders)
            {
                yield return new KnownValueFile(Path.Combine(folder, "secrets.json"), "user-secrets");
            }
        }
    }

    private async Task<IReadOnlyList<KnownValueFile>> FindWorkspaceFilesAsync(CancellationToken ct)
    {
        var found = new List<KnownValueFile>();
        foreach (var workspace in await workspaces.ListAsync(ct))
        {
            if (!workspace.Enabled || !Directory.Exists(workspace.Path))
            {
                continue;
            }

            foreach (var path in Walk(workspace.Path, ct))
            {
                found.Add(new KnownValueFile(path, KnownValueLocations.KindOfWorkspaceFile(path)));
            }
        }

        return found;
    }

    // The settings files of a workspace: build output, dependencies, version control and links are not entered; depth and size are bounded.
    private static List<string> Walk(string root, CancellationToken ct)
    {
        var found = new List<string>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = false };
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((root, 0));
        var visited = 0;
        while (pending.Count > 0 && visited < MaxWalkEntries)
        {
            ct.ThrowIfCancellationRequested();
            var (folder, depth) = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", options))
                {
                    visited++;
                    if (KnownValueLocations.IsWorkspaceSettingsFile(file))
                    {
                        found.Add(file);
                    }
                }

                if (depth >= MaxWalkDepth)
                {
                    continue;
                }

                foreach (var child in Directory.EnumerateDirectories(folder, "*", options))
                {
                    visited++;
                    if (!FileAccessPolicy.BaselineFolders.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
                    {
                        pending.Push((child, depth + 1));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be listed is skipped.
            }
        }

        return found;
    }

    private sealed record CachedFile(long Length, DateTime WrittenUtc, IReadOnlyList<string> Values);
}
