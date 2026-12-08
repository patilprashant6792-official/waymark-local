namespace Waymark.Core.Text;

/// <summary>Where POMs that are not in the workspace come from: the local repository, Waymark's POM cache.</summary>
public interface IPomSource
{
    PomModel? Find(string groupId, string artifactId, string version);
}

/// <summary>Tries each source in order.</summary>
public sealed class CompositePomSource(params IPomSource[] sources) : IPomSource
{
    public PomModel? Find(string groupId, string artifactId, string version)
    {
        foreach (var source in sources)
        {
            var pom = source.Find(groupId, artifactId, version);
            if (pom is not null)
            {
                return pom;
            }
        }

        return null;
    }
}

/// <summary>A Maven repository layout on disk: <c>&lt;root&gt;/&lt;group as folders&gt;/&lt;artifact&gt;/&lt;version&gt;/&lt;artifact&gt;-&lt;version&gt;.pom</c>.</summary>
public class LocalRepositoryPomSource(string repositoryRoot) : IPomSource
{
    public PomModel? Find(string groupId, string artifactId, string version)
    {
        if (!IsSafeCoordinate(groupId) || !IsSafeCoordinate(artifactId) || !IsSafeCoordinate(version) || !Directory.Exists(repositoryRoot))
        {
            return null;
        }

        var path = Path.Combine(repositoryRoot, Path.Combine(groupId.Split('.')), artifactId, version, $"{artifactId}-{version}.pom");
        var text = JavaBuildFiles.ReadText(path);
        return text is null ? null : MavenPom.Parse(text);
    }

    /// <summary>Letters, digits and <c>. _ -</c> only, so a coordinate can never leave the repository folder.</summary>
    public static bool IsSafeCoordinate(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 200 && value != "." && value != ".." && !value.Contains("..", StringComparison.Ordinal)
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}

/// <summary>The POM cache of the packages module, which uses the repository layout.</summary>
public sealed class FolderPomSource(string cacheFolder) : LocalRepositoryPomSource(cacheFolder);

/// <param name="MaxDepth">Most parents and nested BOM imports followed from one POM.</param>
/// <param name="MaxPoms">Most POMs read for one project.</param>
public sealed record MavenLimits(int MaxDepth = 10, int MaxPoms = 200, long MaxPomChars = 4_000_000);

/// <param name="Source"><c>pom</c>, <c>property</c>, <c>parent</c>, <c>bom</c> or <c>unresolved</c>.</param>
/// <param name="Detail">The BOM or parent that managed the version (artifact and version), or why it is unresolved.</param>
/// <param name="Declared">The coordinates as written, <c>group:artifact:version</c> with the version text before interpolation.</param>
public sealed record ResolvedDependency(string GroupId, string ArtifactId, string? Version, string Scope, string Source, string? Detail, string Declared);

public sealed record MavenProject(
    PomModel Pom,
    string? GroupId,
    string? ArtifactId,
    string? Version,
    IReadOnlyDictionary<string, string> Properties,
    IReadOnlyList<ResolvedDependency> Dependencies,
    IReadOnlyDictionary<string, ResolvedDependency> Managed,
    IReadOnlyList<string> MissingPoms,
    string? JavaRelease,
    string? Framework);

/// <summary>
/// Static Maven resolution: the POM, its parent chain, merged properties, <c>dependencyManagement</c> and imported BOMs, and the version each dependency
/// gets, tagged with where it came from. Nothing is run and nothing is downloaded: a POM that is neither in the workspace nor in a source is listed in
/// <see cref="MavenProject.MissingPoms"/>, and a version that cannot be known statically is <c>unresolved</c>, never guessed.
/// </summary>
public static class MavenResolver
{
    private static readonly (string ArtifactId, string Name)[] Frameworks =
    [
        ("spring-boot-starter-parent", "Spring Boot"), ("spring-boot-dependencies", "Spring Boot"),
        ("quarkus-bom", "Quarkus"), ("quarkus-universe-bom", "Quarkus"),
        ("micronaut-platform", "Micronaut"), ("micronaut-parent", "Micronaut"),
    ];

    public static MavenProject Resolve(string pomPath, string workspaceRoot, IPomSource source, MavenLimits limits, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pomPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(limits);
        var context = new Context(source, limits, ct);
        var text = JavaBuildFiles.ReadText(pomPath, limits.MaxPomChars);
        var pom = text is null ? null : MavenPom.Parse(text);
        if (pom is null)
        {
            return new MavenProject(PomModel.Empty, null, null, null, new Dictionary<string, string>(), [], new Dictionary<string, ResolvedDependency>(), [pomPath], null, null);
        }

        var chain = LoadChain(pom, Path.GetDirectoryName(Path.GetFullPath(pomPath)), workspaceRoot, context);
        var mavenConfig = ReadMavenConfig(Path.GetDirectoryName(Path.GetFullPath(pomPath))!, workspaceRoot);
        return ResolveChain(chain, mavenConfig, context, 0);
    }

    /// <summary>The managed versions of one BOM, resolved with its own parents and properties; empty when it cannot be found.</summary>
    public static (IReadOnlyDictionary<string, ResolvedDependency> Managed, IReadOnlyList<string> MissingPoms) ResolveBom(
        string groupId, string artifactId, string version, IPomSource source, MavenLimits limits, CancellationToken ct)
    {
        var context = new Context(source, limits, ct);
        var managed = new Dictionary<string, ResolvedDependency>(StringComparer.Ordinal);
        ImportBom(groupId, artifactId, version, managed, context, 0);
        return (managed, context.Missing);
    }

    /// <summary><c>${name}</c> replaced from <paramref name="properties"/>, up to ten passes; a value that still holds <c>${</c> is unresolved.</summary>
    public static string? Interpolate(string? value, IReadOnlyDictionary<string, string> properties)
    {
        if (value is null)
        {
            return null;
        }

        var current = value;
        for (var pass = 0; pass < 10 && current.Contains("${", StringComparison.Ordinal); pass++)
        {
            var builder = new System.Text.StringBuilder();
            var index = 0;
            var changed = false;
            while (index < current.Length)
            {
                var open = current.IndexOf("${", index, StringComparison.Ordinal);
                var close = open < 0 ? -1 : current.IndexOf('}', open + 2);
                if (open < 0 || close < 0)
                {
                    builder.Append(current, index, current.Length - index);
                    break;
                }

                builder.Append(current, index, open - index);
                var name = current[(open + 2)..close];
                if (properties.TryGetValue(name, out var replacement))
                {
                    builder.Append(replacement);
                    changed = true;
                }
                else
                {
                    builder.Append(current, open, close - open + 1);
                }

                index = close + 1;
            }

            current = builder.ToString();
            if (!changed)
            {
                break;
            }
        }

        return current;
    }

    private sealed class Context(IPomSource source, MavenLimits limits, CancellationToken ct)
    {
        public IPomSource Source { get; } = source;

        public MavenLimits Limits { get; } = limits;

        public CancellationToken Token { get; } = ct;

        public List<string> Missing { get; } = [];

        public int PomsRead { get; set; }

        public PomModel? Find(string groupId, string artifactId, string version)
        {
            Token.ThrowIfCancellationRequested();
            if (PomsRead >= Limits.MaxPoms)
            {
                AddMissing($"{groupId}:{artifactId}:{version} (POM limit {Limits.MaxPoms} reached)");
                return null;
            }

            PomsRead++;
            var pom = Source.Find(groupId, artifactId, version);
            if (pom is null)
            {
                AddMissing($"{groupId}:{artifactId}:{version}");
            }

            return pom;
        }

        public void AddMissing(string coordinates)
        {
            if (!Missing.Contains(coordinates, StringComparer.Ordinal))
            {
                Missing.Add(coordinates);
            }
        }
    }

    /// <summary>The POM and each parent, child first. A parent is read from its <c>relativePath</c> inside the workspace when the coordinates match, else from the source.</summary>
    private static List<PomModel> LoadChain(PomModel pom, string? folder, string? workspaceRoot, Context context)
    {
        var chain = new List<PomModel> { pom };
        var seen = new HashSet<string>(StringComparer.Ordinal) { Key(pom.EffectiveGroupId, pom.ArtifactId, pom.EffectiveVersion) };
        var current = pom;
        var currentFolder = folder;
        while (current.Parent is { } parent && chain.Count <= context.Limits.MaxDepth)
        {
            context.Token.ThrowIfCancellationRequested();
            if (parent.GroupId is null || parent.ArtifactId is null || !seen.Add(Key(parent.GroupId, parent.ArtifactId, parent.Version)))
            {
                break;
            }

            PomModel? next = null;
            string? nextFolder = null;
            if (currentFolder is not null && workspaceRoot is not null && parent.RelativePath is not { Length: 0 })
            {
                var candidate = Path.GetFullPath(Path.Combine(currentFolder, parent.RelativePath ?? "../pom.xml"));
                if (Directory.Exists(candidate))
                {
                    candidate = Path.Combine(candidate, "pom.xml");
                }

                if (JavaBuildFiles.IsInside(workspaceRoot, candidate) && context.PomsRead < context.Limits.MaxPoms)
                {
                    var text = JavaBuildFiles.ReadText(candidate, context.Limits.MaxPomChars);
                    var local = text is null ? null : MavenPom.Parse(text);
                    if (local is not null
                        && local.ArtifactId == parent.ArtifactId
                        && local.EffectiveGroupId == parent.GroupId
                        && (parent.Version is null || local.EffectiveVersion == parent.Version))
                    {
                        context.PomsRead++;
                        next = local;
                        nextFolder = Path.GetDirectoryName(candidate);
                    }
                }
            }

            if (next is null && parent.Version is not null)
            {
                next = context.Find(parent.GroupId, parent.ArtifactId, parent.Version);
            }
            else if (next is null)
            {
                context.AddMissing($"{parent.GroupId}:{parent.ArtifactId} (parent without a version)");
            }

            if (next is null)
            {
                break;
            }

            chain.Add(next);
            current = next;
            currentFolder = nextFolder;
        }

        return chain;
    }

    private static MavenProject ResolveChain(List<PomModel> chain, IReadOnlyDictionary<string, string> mavenConfig, Context context, int depth)
    {
        var child = chain[0];
        var properties = MergeProperties(chain, mavenConfig);
        var managed = MergeManaged(chain, properties);
        ImportBoms(chain, properties, managed, context, depth);
        var dependencies = ResolveDependencies(chain, properties, managed);
        // spring-boot-starter-parent sets maven.compiler.release to ${java.version}: interpolate each candidate, and take the first that resolves.
        var javaRelease = new[] { "maven.compiler.release", "maven.compiler.target", "java.version" }
            .Select(name => Interpolate(properties.GetValueOrDefault(name), properties))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value) && !value.Contains("${", StringComparison.Ordinal));
        return new MavenProject(
            child,
            Interpolate(child.EffectiveGroupId, properties),
            Interpolate(child.ArtifactId, properties),
            Interpolate(child.EffectiveVersion, properties),
            properties,
            dependencies,
            managed,
            context.Missing,
            javaRelease?.Trim(),
            FindFramework(chain, properties));
    }

    private static Dictionary<string, string> MergeProperties(List<PomModel> chain, IReadOnlyDictionary<string, string> mavenConfig)
    {
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            foreach (var (key, value) in chain[i].Properties)
            {
                properties[key] = value;
            }
        }

        foreach (var name in new[] { "revision", "sha1", "changelist" })
        {
            if (!properties.ContainsKey(name) && mavenConfig.TryGetValue(name, out var configured))
            {
                properties[name] = configured;
            }
        }

        foreach (var profile in chain.SelectMany(p => p.Profiles).Where(p => p.ActiveByDefault).Reverse())
        {
            foreach (var (key, value) in profile.Properties)
            {
                properties[key] = value;
            }
        }

        var child = chain[0];
        AddProject("groupId", child.EffectiveGroupId);
        AddProject("artifactId", child.ArtifactId);
        AddProject("version", child.EffectiveVersion);
        AddProject("parent.version", child.Parent?.Version);
        AddProject("parent.groupId", child.Parent?.GroupId);
        return properties;

        void AddProject(string name, string? value)
        {
            if (value is not null)
            {
                properties["project." + name] = value;
                properties["pom." + name] = value;
            }
        }
    }

    /// <summary>dependencyManagement of the chain, parent to child, the child wins; versions are interpolated with the merged properties.</summary>
    private static Dictionary<string, ResolvedDependency> MergeManaged(List<PomModel> chain, IReadOnlyDictionary<string, string> properties)
    {
        var managed = new Dictionary<string, ResolvedDependency>(StringComparer.Ordinal);
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var owner = chain[i];
            var entries = owner.Managed.Concat(i == 0 ? owner.Profiles.Where(p => p.ActiveByDefault).SelectMany(p => p.Managed) : []);
            foreach (var entry in entries)
            {
                if (IsImport(entry))
                {
                    continue;
                }

                var groupId = Interpolate(entry.GroupId, properties);
                var artifactId = Interpolate(entry.ArtifactId, properties);
                if (groupId is null || artifactId is null)
                {
                    continue;
                }

                var (version, unresolved) = VersionOf(entry.Version, properties);
                var source = unresolved is not null ? "unresolved" : i == 0 ? "pom" : "parent";
                var detail = unresolved ?? (i == 0 ? null : $"{owner.ArtifactId} {Interpolate(owner.EffectiveVersion, properties)}" + PropertyNote(entry.Version));
                managed[ManagedKey(groupId, artifactId, entry.Type, entry.Classifier)] =
                    new ResolvedDependency(groupId, artifactId, version, entry.Scope ?? "compile", source, detail, Declared(entry));
            }
        }

        return managed;
    }

    /// <summary>Each <c>import</c>-scope BOM, child first then parents, in declaration order; the first BOM that names an artifact wins and nothing the chain manages is replaced.</summary>
    private static void ImportBoms(List<PomModel> chain, IReadOnlyDictionary<string, string> properties, Dictionary<string, ResolvedDependency> managed, Context context, int depth)
    {
        foreach (var owner in chain)
        {
            foreach (var entry in owner.Managed.Where(IsImport))
            {
                var groupId = Interpolate(entry.GroupId, properties);
                var artifactId = Interpolate(entry.ArtifactId, properties);
                var (version, unresolved) = VersionOf(entry.Version, properties);
                if (groupId is null || artifactId is null || version is null || unresolved is not null)
                {
                    context.AddMissing($"{entry.GroupId}:{entry.ArtifactId}:{entry.Version} (BOM version not known)");
                    continue;
                }

                ImportBom(groupId, artifactId, version, managed, context, depth + 1);
            }
        }
    }

    private static void ImportBom(string groupId, string artifactId, string version, Dictionary<string, ResolvedDependency> managed, Context context, int depth)
    {
        if (depth > context.Limits.MaxDepth)
        {
            context.AddMissing($"{groupId}:{artifactId}:{version} (depth limit {context.Limits.MaxDepth} reached)");
            return;
        }

        var bom = context.Find(groupId, artifactId, version);
        if (bom is null)
        {
            return;
        }

        // A BOM is resolved as its own project: its parents and its own properties; the importing project's properties do not reach into it.
        var chain = LoadChain(bom, null, null, context);
        var resolved = ResolveChain(chain, new Dictionary<string, string>(), context, depth);
        foreach (var (key, entry) in resolved.Managed)
        {
            if (!managed.ContainsKey(key))
            {
                managed[key] = entry with { Source = entry.Source == "unresolved" ? "unresolved" : "bom", Detail = entry.Source == "unresolved" ? entry.Detail : $"{artifactId} {version}" };
            }
        }
    }

    private static List<ResolvedDependency> ResolveDependencies(List<PomModel> chain, IReadOnlyDictionary<string, string> properties, Dictionary<string, ResolvedDependency> managed)
    {
        var byKey = new Dictionary<string, ResolvedDependency>(StringComparer.Ordinal);
        var order = new List<string>();
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var owner = chain[i];
            var entries = owner.Dependencies.Concat(owner.Profiles.Where(p => p.ActiveByDefault).SelectMany(p => p.Dependencies));
            foreach (var entry in entries)
            {
                var groupId = Interpolate(entry.GroupId, properties);
                var artifactId = Interpolate(entry.ArtifactId, properties);
                if (groupId is null || artifactId is null)
                {
                    continue;
                }

                var key = ManagedKey(groupId, artifactId, entry.Type, entry.Classifier);
                var scope = Interpolate(entry.Scope, properties) ?? managed.GetValueOrDefault(key)?.Scope ?? "compile";
                ResolvedDependency resolved;
                if (entry.Version is not null)
                {
                    var (version, unresolved) = VersionOf(entry.Version, properties);
                    var source = unresolved is not null ? "unresolved" : entry.Version.Contains("${", StringComparison.Ordinal) ? "property" : "pom";
                    resolved = new ResolvedDependency(groupId, artifactId, version, scope, source, unresolved, Declared(entry));
                }
                else if (managed.TryGetValue(key, out var fromManagement))
                {
                    resolved = new ResolvedDependency(groupId, artifactId, fromManagement.Version, scope, fromManagement.Source, fromManagement.Detail, Declared(entry));
                }
                else
                {
                    resolved = new ResolvedDependency(groupId, artifactId, null, scope, "unresolved", "no version and no managing BOM", Declared(entry));
                }

                if (!byKey.ContainsKey(key))
                {
                    order.Add(key);
                }

                byKey[key] = resolved;
            }
        }

        return order.Select(k => byKey[k]).ToList();
    }

    /// <summary>The interpolated version, or null and the reason it is unresolved (an unknown property, a range, LATEST).</summary>
    private static (string? Version, string? Unresolved) VersionOf(string? raw, IReadOnlyDictionary<string, string> properties)
    {
        if (raw is null)
        {
            return (null, "no version");
        }

        var value = Interpolate(raw, properties)!.Trim();
        if (value.Contains("${", StringComparison.Ordinal))
        {
            return (null, "property not set: " + value);
        }

        if (MavenVersions.IsExact(value))
        {
            return (value, null);
        }

        var fromRange = MavenVersions.ExactFromRange(value);
        return fromRange is not null ? (fromRange, null) : (null, value is "LATEST" or "RELEASE" ? value : "range");
    }

    /// <summary>", property name" when a managed version is written as one property (${commons-text.version}), so the tag says where to change it.</summary>
    private static string PropertyNote(string? rawVersion)
    {
        var raw = rawVersion?.Trim();
        return raw is { Length: > 3 } && raw.StartsWith("${", StringComparison.Ordinal) && raw.EndsWith('}') && raw.IndexOf('}') == raw.Length - 1
            ? ", property " + raw[2..^1]
            : string.Empty;
    }

    private static string? FindFramework(List<PomModel> chain, IReadOnlyDictionary<string, string> properties)
    {
        foreach (var pom in chain)
        {
            foreach (var (artifact, name) in Frameworks)
            {
                if (pom.ArtifactId == artifact)
                {
                    return $"{name} {Interpolate(pom.EffectiveVersion, properties)}".Trim();
                }

                if (pom.Parent?.ArtifactId == artifact)
                {
                    return $"{name} {pom.Parent.Version}".Trim();
                }

                var import = pom.Managed.FirstOrDefault(m => IsImport(m) && m.ArtifactId == artifact);
                if (import is not null)
                {
                    return $"{name} {Interpolate(import.Version, properties)}".Trim();
                }
            }
        }

        return null;
    }

    /// <summary><c>-Dname=value</c> lines of the nearest <c>.mvn/maven.config</c> from the POM's folder up to the workspace folder.</summary>
    private static Dictionary<string, string> ReadMavenConfig(string folder, string workspaceRoot)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var current = folder;
        while (current is not null && JavaBuildFiles.IsInside(workspaceRoot, current))
        {
            var text = JavaBuildFiles.ReadText(Path.Combine(current, ".mvn", "maven.config"), 100_000);
            if (text is not null)
            {
                foreach (var token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.StartsWith("-D", StringComparison.Ordinal) && token.IndexOf('=', StringComparison.Ordinal) is var equals and > 2)
                    {
                        result[token[2..equals]] = token[(equals + 1)..].Trim('"');
                    }
                }

                return result;
            }

            current = Path.GetDirectoryName(current);
        }

        return result;
    }

    private static bool IsImport(PomDependency entry) =>
        string.Equals(entry.Scope, "import", StringComparison.Ordinal) && string.Equals(entry.Type, "pom", StringComparison.Ordinal);

    public static string ManagedKey(string groupId, string artifactId, string? type = null, string? classifier = null)
    {
        var key = $"{groupId}:{artifactId}";
        if (!string.IsNullOrEmpty(type) && type != "jar")
        {
            key += ":" + type;
        }

        return string.IsNullOrEmpty(classifier) ? key : key + ":" + classifier;
    }

    private static string Declared(PomDependency entry) => $"{entry.GroupId}:{entry.ArtifactId}:{entry.Version ?? "(managed)"}";

    private static string Key(string? groupId, string? artifactId, string? version) => $"{groupId}:{artifactId}:{version}";
}
