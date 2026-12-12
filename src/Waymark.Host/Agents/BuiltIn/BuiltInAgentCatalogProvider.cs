using System.Reflection;
using Waymark.Core.Agents;
using Waymark.Core.Tools;

namespace Waymark.Host.Agents.BuiltIn;

/// <summary>
/// The built-in agents this Waymark carries: the manifests embedded in the program, or, when <see cref="FolderKey"/> is set (for the author's
/// Agent Studio, while it tests a draft), the *.json files of that folder instead. Read with the same rules an authoring tool uses
/// (<see cref="BuiltInCatalogReader"/>). A problem never stops Waymark: the catalog then holds the errors and no agents.
/// </summary>
public sealed class BuiltInAgentCatalogProvider(IConfiguration configuration, IToolRegistry registry, TimeProvider time, ILogger<BuiltInAgentCatalogProvider> logger)
{
    public const string ResourcePrefix = "Waymark.Host.Agents.BuiltIn.";

    /// <summary>A folder to read the manifests from instead of the program, for testing a draft team. Not for normal use.</summary>
    public const string FolderKey = "Waymark:Agents:BuiltInFolder";

    public const string EmbeddedSource = "built into Waymark";

    /// <summary>A manifest larger than this is refused unread: instructions are at most 20,000 characters.</summary>
    public const int MaxFileBytes = 256 * 1024;

    public const int MaxFiles = 100;

    private volatile BuiltInCatalog? _current;

    /// <summary>The catalog last loaded; loads it the first time.</summary>
    public BuiltInCatalog Current => _current ?? Load();

    /// <summary>Where the manifests come from now, as the Agents page names it.</summary>
    public string? Folder => configuration[FolderKey] is { Length: > 0 } folder ? folder.Trim() : null;

    public BuiltInCatalog Load()
    {
        var folder = Folder;
        var source = folder ?? EmbeddedSource;
        BuiltInCatalog catalog;
        try
        {
            var files = folder is null ? ReadEmbedded(typeof(BuiltInAgentCatalogProvider).Assembly) : ReadFolder(folder);
            catalog = BuiltInCatalogReader.Read(source, files, [.. registry.Tools.Select(tool => tool.Name)], time.GetUtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            catalog = new BuiltInCatalog(source, null, [], [ex.Message]);
        }

        if (folder is not null)
        {
            logger.LogWarning("Built-in agents are read from the folder {Folder} ({Setting}), not from the program", folder, FolderKey);
        }

        if (catalog.IsValid)
        {
            logger.LogInformation("Built-in agents: {Count} from {Source}", catalog.Agents.Count, source);
        }
        else
        {
            logger.LogError("The built-in agents from {Source} were not loaded: {Errors}", source, string.Join(" | ", catalog.Errors));
        }

        _current = catalog;
        return catalog;
    }

    /// <summary>The embedded manifests, by file name (the part of the resource name after <see cref="ResourcePrefix"/>).</summary>
    public static IReadOnlyList<(string FileName, string Json)> ReadEmbedded(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var files = new List<(string, string)>();
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name) ?? throw new IOException($"The resource {name} could not be opened.");
            using var reader = new StreamReader(stream);
            files.Add((name[ResourcePrefix.Length..], reader.ReadToEnd()));
        }

        return files;
    }

    /// <summary>The *.json files directly in <paramref name="folder"/> (not below it), each at most <see cref="MaxFileBytes"/>.</summary>
    public static IReadOnlyList<(string FileName, string Json)> ReadFolder(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (!Directory.Exists(folder))
        {
            throw new IOException($"The built-in agents folder {folder} does not exist ({FolderKey}).");
        }

        var paths = Directory.GetFiles(folder, "*" + BuiltInAgents.ManifestExtension, SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (paths.Count > MaxFiles)
        {
            throw new IOException($"The built-in agents folder {folder} has {paths.Count} manifests; at most {MaxFiles} are read.");
        }

        var files = new List<(string, string)>();
        foreach (var path in paths)
        {
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                throw new IOException($"{Path.GetFileName(path)} is larger than {MaxFileBytes / 1024} KB.");
            }

            files.Add((Path.GetFileName(path), File.ReadAllText(path)));
        }

        return files;
    }
}
