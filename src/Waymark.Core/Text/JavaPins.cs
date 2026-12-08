namespace Waymark.Core.Text;

/// <summary>The resolved versions of an approved <c>java_deps</c> run per build root, while no build file has changed since.</summary>
public interface IJavaDepsCache
{
    /// <summary><c>group:artifact</c> to version, or null when there is no result or a build file changed since.</summary>
    IReadOnlyDictionary<string, string>? TryGet(string buildRoot);
}

/// <summary>No cached results: the pins come from files only.</summary>
public sealed class NullJavaDepsCache : IJavaDepsCache
{
    public IReadOnlyDictionary<string, string>? TryGet(string buildRoot) => null;
}

/// <param name="Source"><c>java_deps</c>, <c>lock</c>, <c>pom</c>, <c>property</c>, <c>parent</c>, <c>bom</c>, <c>catalog</c>, <c>literal</c>, <c>module</c> or <c>unresolved</c>.</param>
/// <param name="ModulePath">For a sibling module of the build: its folder or Gradle path.</param>
public sealed record JavaDependency(string Group, string Artifact, string? Version, string Scope, string Source, string? Detail, string? ModulePath)
{
    public string Id => $"{Group}:{Artifact}";
}

/// <param name="Tool"><c>maven</c> or <c>gradle</c> (an Ant project has no pins).</param>
/// <param name="BuildFile">The project's build file, relative to the workspace folder.</param>
/// <param name="BuildRoot">The folder a build command runs from, absolute.</param>
/// <param name="All">Every pinned coordinate, the declared ones and those a lock file or a <c>java_deps</c> result adds, keyed by <c>group:artifact</c>.</param>
/// <param name="ToolVersion">The wrapper's Maven or Gradle version; null means the installed tool.</param>
public sealed record JavaProjectPins(
    string Tool,
    string BuildFile,
    string BuildRoot,
    string? Group,
    string? Artifact,
    string? Version,
    string? Packaging,
    string? Parent,
    IReadOnlyList<string> Modules,
    string? JavaRelease,
    string? ToolVersion,
    string? Framework,
    IReadOnlyList<JavaDependency> Dependencies,
    IReadOnlyDictionary<string, JavaDependency> All,
    IReadOnlyList<string> Plugins,
    IReadOnlyList<string> Processors,
    string? LockState,
    IReadOnlyList<string> MissingPoms,
    IReadOnlyList<string> Notes)
{
    /// <summary>
    /// Versions the build manages but does not declare (Maven dependencyManagement of the POM, its parents and imported BOMs), keyed by
    /// <c>group:artifact</c>. A lookup falls back to them when <see cref="All"/> has no answer, so a BOM-managed transitive dependency resolves
    /// before any java_deps run.
    /// </summary>
    public IReadOnlyDictionary<string, JavaDependency> Managed { get; init; } = new Dictionary<string, JavaDependency>(StringComparer.Ordinal);
}

/// <summary>
/// The versions a Java project uses, from files only. Per dependency the first exact answer wins: a cached <c>java_deps</c> result, the Gradle lock
/// file, Maven static resolution, Gradle static reading (catalog, literal coordinates, platforms, the Spring Boot plugin's BOM), else unresolved.
/// </summary>
public static class JavaPins
{
    private static readonly string[] GradleBuildNames = ["build.gradle.kts", "build.gradle", "settings.gradle.kts", "settings.gradle"];

    public static Task<JavaProjectPins?> ReadAsync(string root, string projectFolder, IPomSource poms, IJavaDepsCache cache, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectFolder);
        ArgumentNullException.ThrowIfNull(poms);
        ArgumentNullException.ThrowIfNull(cache);
        return Task.Run(() => Read(root, projectFolder, poms, cache, ct), ct);
    }

    public static JavaProjectPins? Read(string root, string projectFolder, IPomSource poms, IJavaDepsCache cache, CancellationToken ct)
    {
        var top = Path.GetFullPath(root);
        var folder = Path.GetFullPath(projectFolder);
        if (File.Exists(folder))
        {
            folder = Path.GetDirectoryName(folder)!;
        }

        var tool = Directory.Exists(folder) ? JavaBuildFiles.ToolOf(folder) : null;
        if (tool is null or JavaBuildFiles.Ant)
        {
            return null;
        }

        var buildRoot = FindBuildRoot(top, folder, tool);
        var cached = cache.TryGet(buildRoot);
        return tool == JavaBuildFiles.Maven
            ? ReadMaven(top, folder, buildRoot, poms, cached, ct)
            : ReadGradle(top, folder, buildRoot, poms, cached, ct);
    }

    /// <summary>
    /// Gradle: the nearest folder up to the workspace with a <c>settings.gradle*</c>. Maven: the highest ancestor whose POM lists the path as a module,
    /// or that has a <c>.mvn</c> folder. Else the folder itself.
    /// </summary>
    public static string FindBuildRoot(string root, string folder, string tool)
    {
        var top = Path.GetFullPath(root);
        var start = Path.GetFullPath(folder);
        if (tool == JavaBuildFiles.Gradle)
        {
            for (var current = start; current is not null && JavaBuildFiles.IsInside(top, current); current = Path.GetDirectoryName(current))
            {
                if (File.Exists(Path.Combine(current, "settings.gradle")) || File.Exists(Path.Combine(current, "settings.gradle.kts")))
                {
                    return current;
                }
            }

            return start;
        }

        if (tool != JavaBuildFiles.Maven)
        {
            return start;
        }

        var best = start;
        var child = start;
        for (var current = start; current is not null && JavaBuildFiles.IsInside(top, current); current = Path.GetDirectoryName(current))
        {
            if (!string.Equals(current, start, Platform.PathComparisons.Comparison))
            {
                var text = JavaBuildFiles.ReadText(Path.Combine(current, "pom.xml"));
                var pom = text is null ? null : MavenPom.Parse(text);
                var relative = Path.GetRelativePath(current, child).Replace('\\', '/');
                var modules = pom is null ? [] : pom.Modules.Concat(pom.Profiles.SelectMany(p => p.Modules)).Select(m => m.Trim('/').Replace('\\', '/'));
                if (pom is null || !modules.Contains(relative, StringComparer.Ordinal))
                {
                    break;
                }

                best = current;
            }

            if (Directory.Exists(Path.Combine(current, ".mvn")))
            {
                return current;
            }

            child = current;
        }

        return best;
    }

    /// <summary>The Maven or Gradle version the wrapper of the build root names in its <c>distributionUrl</c>; null means the installed tool.</summary>
    public static string? ToolVersion(string buildRoot, string tool)
    {
        var path = tool == JavaBuildFiles.Gradle
            ? Path.Combine(buildRoot, "gradle", "wrapper", "gradle-wrapper.properties")
            : Path.Combine(buildRoot, ".mvn", "wrapper", "maven-wrapper.properties");
        var text = JavaBuildFiles.ReadText(path, 100_000);
        var url = text is null ? null : JavaProperties.Parse(text).GetValueOrDefault("distributionUrl");
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var file = url[(url.LastIndexOf('/') + 1)..];
        foreach (var prefix in new[] { "gradle-", "apache-maven-" })
        {
            if (file.StartsWith(prefix, StringComparison.Ordinal))
            {
                var rest = file[prefix.Length..];
                var end = rest.IndexOf("-bin", StringComparison.Ordinal) is var bin and >= 0 ? bin : rest.IndexOf("-all", StringComparison.Ordinal);
                return end > 0 ? rest[..end] : rest;
            }
        }

        return null;
    }

    /// <summary>
    /// The coordinates and version the project pins for <paramref name="packageId"/>: <c>group:artifact</c>, or a bare artifact when exactly one pinned
    /// coordinate has that name.
    /// </summary>
    /// <exception cref="ArgumentException">Not a dependency of the project, several candidates, or the version is unresolved.</exception>
    public static (string PackageId, string Version) Find(JavaProjectPins pins, string packageId)
    {
        ArgumentNullException.ThrowIfNull(pins);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        JavaDependency? found;
        if (packageId.Contains(':', StringComparison.Ordinal))
        {
            found = pins.All.GetValueOrDefault(packageId) ?? pins.Managed.GetValueOrDefault(packageId);
        }
        else
        {
            found = UniqueByArtifact(pins, pins.All.Values, packageId) ?? UniqueByArtifact(pins, pins.Managed.Values, packageId);
        }

        if (found is null)
        {
            throw new ArgumentException(
                $"'{packageId}' is not a dependency of {pins.BuildFile}, and no parent or imported BOM manages it. If it comes in transitively, run java_deps once so the build tool resolves it; otherwise pass version to read another artifact, or check the coordinates with code_skeleton.",
                nameof(packageId));
        }

        if (found.Source == "module")
        {
            throw new ArgumentException($"'{found.Id}' is a module of this build ({found.ModulePath}); read it with the code tools.", nameof(packageId));
        }

        if (found.Version is null)
        {
            throw new ArgumentException(
                $"The version of '{found.Id}' in {pins.BuildFile} is unresolved ({found.Detail ?? "not set"}). Pass version, or run java_deps once so the build tool resolves it.",
                nameof(packageId));
        }

        return (found.Id, found.Version);
    }

    private static JavaDependency? UniqueByArtifact(JavaProjectPins pins, IEnumerable<JavaDependency> dependencies, string artifact)
    {
        var candidates = dependencies.Where(d => d.Artifact == artifact).ToList();
        if (candidates.Count > 1)
        {
            throw new ArgumentException(
                $"Several dependencies of {pins.BuildFile} are named '{artifact}': {string.Join(", ", candidates.Select(c => c.Id).Order(StringComparer.Ordinal))}. Pass packageId as group:artifact.",
                "packageId");
        }

        return candidates.SingleOrDefault();
    }

    private static JavaProjectPins ReadMaven(string top, string folder, string buildRoot, IPomSource poms, IReadOnlyDictionary<string, string>? cached, CancellationToken ct)
    {
        var pomPath = Path.Combine(folder, "pom.xml");
        var project = MavenResolver.Resolve(pomPath, top, poms, new MavenLimits(), ct);
        var reactor = ReactorModules(buildRoot);
        var dependencies = new List<JavaDependency>();
        foreach (var dependency in project.Dependencies)
        {
            var id = $"{dependency.GroupId}:{dependency.ArtifactId}";
            if (reactor.TryGetValue(id, out var modulePath))
            {
                dependencies.Add(new JavaDependency(dependency.GroupId, dependency.ArtifactId, null, dependency.Scope, "module", null, modulePath));
                continue;
            }

            dependencies.Add(Prefer(cached, null, new JavaDependency(dependency.GroupId, dependency.ArtifactId, dependency.Version, dependency.Scope, dependency.Source, dependency.Detail, null)));
        }

        var pom = project.Pom;
        var notes = new List<string>();
        if (pom.Profiles.Count > 0)
        {
            notes.Add("profiles: " + string.Join(", ", pom.Profiles.Select(p => p.Id + (p.ActiveByDefault ? " (active by default)" : string.Empty))));
        }

        return new JavaProjectPins(
            JavaBuildFiles.Maven,
            Relative(top, pomPath),
            buildRoot,
            project.GroupId,
            project.ArtifactId,
            project.Version,
            pom.Packaging ?? "jar",
            pom.Parent is null ? null : $"{pom.Parent.GroupId}:{pom.Parent.ArtifactId}:{MavenResolver.Interpolate(pom.Parent.Version, project.Properties)}",
            pom.Modules,
            project.JavaRelease,
            ToolVersion(buildRoot, JavaBuildFiles.Maven),
            project.Framework,
            dependencies,
            AllOf(dependencies, cached, null),
            pom.Plugins.Select(p => $"{p.GroupId}:{p.ArtifactId}" + (p.Version is null ? string.Empty : ":" + MavenResolver.Interpolate(p.Version, project.Properties))).ToList(),
            pom.AnnotationProcessors.Select(p => $"{p.GroupId}:{p.ArtifactId}" + (p.Version is null ? string.Empty : ":" + MavenResolver.Interpolate(p.Version, project.Properties))).ToList(),
            null,
            project.MissingPoms,
            notes)
        {
            Managed = ManagedOf(project.Managed, reactor),
        };
    }

    /// <summary>
    /// The plain jar entries of the merged dependencyManagement (the POM's own, its parents' and every imported BOM's), keyed by <c>group:artifact</c>.
    /// Entries with a type or classifier and this build's own modules are left out.
    /// </summary>
    private static Dictionary<string, JavaDependency> ManagedOf(IReadOnlyDictionary<string, ResolvedDependency> managed, IReadOnlyDictionary<string, string> reactor)
    {
        var result = new Dictionary<string, JavaDependency>(StringComparer.Ordinal);
        foreach (var (key, entry) in managed)
        {
            var id = $"{entry.GroupId}:{entry.ArtifactId}";
            if (!string.Equals(key, id, StringComparison.Ordinal) || reactor.ContainsKey(id))
            {
                continue;
            }

            result[id] = new JavaDependency(entry.GroupId, entry.ArtifactId, entry.Version, "managed", entry.Source, entry.Detail, null);
        }

        return result;
    }

    private static JavaProjectPins ReadGradle(string top, string folder, string buildRoot, IPomSource poms, IReadOnlyDictionary<string, string>? cached, CancellationToken ct)
    {
        var buildFile = GradleBuildNames.Select(n => Path.Combine(folder, n)).FirstOrDefault(File.Exists) ?? Path.Combine(folder, "build.gradle");
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var location in new[] { buildRoot, folder }.Distinct(StringComparer.Ordinal))
        {
            var text = JavaBuildFiles.ReadText(Path.Combine(location, "gradle.properties"), 1_000_000);
            foreach (var (key, value) in text is null ? new Dictionary<string, string>() : JavaProperties.Parse(text))
            {
                properties[key] = value;
            }
        }

        var buildText = File.Exists(buildFile) && !Path.GetFileName(buildFile).StartsWith("settings", StringComparison.Ordinal) ? JavaBuildFiles.ReadText(buildFile) ?? string.Empty : string.Empty;
        var build = GradleBuildText.ReadBuild(buildText, properties);
        if (build.JavaRelease is null && !string.Equals(folder, buildRoot, Platform.PathComparisons.Comparison))
        {
            // A subproject usually takes its toolchain from the root build's allprojects or subprojects block (known lab finding 7).
            var rootFile = GradleBuildNames.Take(2).Select(n => Path.Combine(buildRoot, n)).FirstOrDefault(File.Exists);
            var rootRelease = rootFile is null ? null : GradleBuildText.ReadBuild(JavaBuildFiles.ReadText(rootFile) ?? string.Empty, properties).JavaRelease;
            if (rootRelease is not null)
            {
                build = build with { JavaRelease = rootRelease };
            }
        }
        var settingsPath = new[] { "settings.gradle.kts", "settings.gradle" }.Select(n => Path.Combine(buildRoot, n)).FirstOrDefault(File.Exists);
        var settings = settingsPath is null ? null : GradleBuildText.ReadSettings(JavaBuildFiles.ReadText(settingsPath) ?? string.Empty);
        var catalog = ReadCatalog(buildRoot);
        var locks = GradleLockFiles.Read(top, folder, ct);
        var notes = new List<string>();
        var missing = new List<string>();

        // Platforms and the Spring Boot plugin's BOM manage versions the build file leaves out.
        var managed = new Dictionary<string, (string Version, string Bom)>(StringComparer.Ordinal);
        var platforms = new List<(string Group, string Artifact, string Version)>();
        string? framework = null;
        foreach (var plugin in build.Plugins)
        {
            var version = plugin.Version ?? (plugin.CatalogAccessor is not null ? catalog.Plugins.GetValueOrDefault(plugin.CatalogAccessor)?.Version : null);
            var id = plugin.CatalogAccessor is not null ? catalog.Plugins.GetValueOrDefault(plugin.CatalogAccessor)?.Id ?? plugin.Id : plugin.Id;
            if (id == "org.springframework.boot" && version is not null)
            {
                platforms.Add(("org.springframework.boot", "spring-boot-dependencies", version));
                framework = "Spring Boot " + version;
            }
            else if (id == "io.quarkus")
            {
                framework ??= "Quarkus" + (version is null ? string.Empty : " " + version);
            }
            else if (id.StartsWith("io.micronaut.", StringComparison.Ordinal))
            {
                framework ??= "Micronaut" + (version is null ? string.Empty : " " + version);
            }
            else if (id.StartsWith("com.android.", StringComparison.Ordinal))
            {
                // An Android library or app (known lab finding 8): named so the reader does not take it for a plain Java library.
                framework ??= "Android Gradle Plugin" + (version is null ? string.Empty : " " + version) + (id == "com.android.application" ? " (app)" : id == "com.android.library" ? " (library)" : string.Empty);
            }
        }

        foreach (var platform in build.Dependencies.Where(d => d.IsPlatform))
        {
            var coordinates = Coordinates(platform, catalog);
            if (coordinates is { Version: not null } c)
            {
                platforms.Add((c.Group, c.Artifact, c.Version));
            }
        }

        foreach (var (group, artifact, version) in platforms)
        {
            var (bom, absent) = MavenResolver.ResolveBom(group, artifact, version, poms, new MavenLimits(), ct);
            missing.AddRange(absent);
            foreach (var entry in bom.Values.Where(e => e.Version is not null))
            {
                managed.TryAdd($"{entry.GroupId}:{entry.ArtifactId}", (entry.Version!, $"{artifact} {version}"));
            }
        }

        var dependencies = new List<JavaDependency>();
        foreach (var declared in build.Dependencies.Where(d => !d.IsPlatform))
        {
            if (declared.ProjectPath is not null)
            {
                dependencies.Add(new JavaDependency("project", declared.ProjectPath, null, declared.Configuration, "module", null, declared.ProjectPath));
                continue;
            }

            var coordinates = Coordinates(declared, catalog);
            if (coordinates is null)
            {
                if (declared.CatalogAccessor is not null)
                {
                    dependencies.Add(new JavaDependency("libs", declared.CatalogAccessor, null, declared.Configuration, "unresolved", "not in the version catalog", null));
                }

                continue;
            }

            var (group, artifact, version, source) = coordinates.Value;
            JavaDependency dependency;
            if (version is not null)
            {
                dependency = new JavaDependency(group, artifact, version, declared.Configuration, source, source == "property" ? declared.VersionVariable : null, null);
            }
            else if (managed.TryGetValue($"{group}:{artifact}", out var fromBom))
            {
                dependency = new JavaDependency(group, artifact, fromBom.Version, declared.Configuration, "bom", fromBom.Bom, null);
            }
            else
            {
                var reason = declared.VersionVariable is not null ? $"the variable {declared.VersionVariable} is not set as plain text in the build files"
                    : declared.Version is null && declared.CatalogAccessor is null
                        // A platform whose BOM is not fetched yet may well manage it (known lab finding 6): say that, not that nothing manages it.
                        ? missing.Count > 0 ? "its BOM is not on this computer yet (the first pkg_* call fetches it)" : "no version and no managing BOM"
                        : "computed in the build script";
                dependency = new JavaDependency(group, artifact, null, declared.Configuration, "unresolved", reason, null);
            }

            dependencies.Add(Prefer(cached, locks?.Versions, dependency));
        }

        if (locks is not null)
        {
            notes.Add(locks.BuildFileNewer ? $"{locks.LockFile} (a build file is newer than the lock file)" : locks.LockFile);
        }

        if (File.Exists(Path.Combine(buildRoot, "gradle", "verification-metadata.xml")))
        {
            notes.Add("gradle/verification-metadata.xml");
        }

        if (build.UsesMavenLocal)
        {
            notes.Add("mavenLocal() is a repository");
        }

        var modules = settings?.Includes ?? [];
        return new JavaProjectPins(
            JavaBuildFiles.Gradle,
            Relative(top, buildFile),
            buildRoot,
            build.Group,
            string.Equals(folder, buildRoot, Platform.PathComparisons.Comparison) ? settings?.RootProjectName ?? Path.GetFileName(folder) : Path.GetFileName(folder),
            build.Version,
            null,
            null,
            modules,
            build.JavaRelease,
            ToolVersion(buildRoot, JavaBuildFiles.Gradle),
            framework,
            dependencies,
            AllOf(dependencies, cached, locks?.Versions),
            build.Plugins.Select(p => p.Id + (p.Version is null ? string.Empty : " " + p.Version)).ToList(),
            dependencies.Where(d => d.Scope is "annotationProcessor" or "kapt" or "ksp").Select(d => d.Id).ToList(),
            locks is null ? null : locks.BuildFileNewer ? "lock file older than the build file" : "locked",
            missing.Distinct(StringComparer.Ordinal).ToList(),
            notes);
    }

    private static (string Group, string Artifact, string? Version, string Source)? Coordinates(GradleDependency dependency, GradleCatalog catalog)
    {
        if (dependency.CatalogAccessor is not null)
        {
            var library = catalog.Libraries.GetValueOrDefault(dependency.CatalogAccessor);
            return library is null ? null : (library.Group, library.Name, library.Version, "catalog");
        }

        if (dependency.Group is null || dependency.Name is null)
        {
            return null;
        }

        var version = dependency.Version is not null && MavenVersions.IsExact(dependency.Version) ? dependency.Version : null;
        // A version taken from ext, def or gradle.properties is tagged like a Maven property, so a reader knows where to change it.
        return (dependency.Group, dependency.Name, version, dependency.VersionVariable is null ? "literal" : "property");
    }

    /// <summary>A cached <c>java_deps</c> result wins, then the lock file, then what the files say.</summary>
    private static JavaDependency Prefer(IReadOnlyDictionary<string, string>? cached, IReadOnlyDictionary<string, string>? locked, JavaDependency dependency)
    {
        if (cached is not null && cached.TryGetValue(dependency.Id, out var fromCache))
        {
            return dependency with { Version = fromCache, Source = "java_deps", Detail = null };
        }

        return locked is not null && locked.TryGetValue(dependency.Id, out var fromLock)
            ? dependency with { Version = fromLock, Source = "lock", Detail = null }
            : dependency;
    }

    private static Dictionary<string, JavaDependency> AllOf(
        IReadOnlyList<JavaDependency> dependencies, IReadOnlyDictionary<string, string>? cached, IReadOnlyDictionary<string, string>? locked)
    {
        var all = new Dictionary<string, JavaDependency>(StringComparer.Ordinal);
        foreach (var dependency in dependencies.Where(d => d.Source != "module" && d.Group != "libs"))
        {
            all.TryAdd(dependency.Id, dependency);
        }

        foreach (var (source, versions) in new[] { ("java_deps", cached), ("lock", locked) })
        {
            foreach (var (id, version) in versions ?? new Dictionary<string, string>())
            {
                var colon = id.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0 && !all.ContainsKey(id))
                {
                    all[id] = new JavaDependency(id[..colon], id[(colon + 1)..], version, "transitive", source, null, null);
                }
            }
        }

        foreach (var dependency in dependencies.Where(d => d.Source == "module"))
        {
            all.TryAdd(dependency.Id, dependency);
        }

        return all;
    }

    /// <summary>The coordinates of each Maven module below the build root, so a dependency on a sibling module is reported as a module.</summary>
    private static Dictionary<string, string> ReactorModules(string buildRoot)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var pending = new Queue<(string Folder, int Depth)>();
        pending.Enqueue((buildRoot, 0));
        while (pending.Count > 0 && result.Count < 500)
        {
            var (folder, depth) = pending.Dequeue();
            var text = JavaBuildFiles.ReadText(Path.Combine(folder, "pom.xml"));
            var pom = text is null ? null : MavenPom.Parse(text);
            if (pom is null)
            {
                continue;
            }

            if (pom.EffectiveGroupId is not null && pom.ArtifactId is not null)
            {
                result.TryAdd($"{pom.EffectiveGroupId}:{pom.ArtifactId}", Path.GetRelativePath(buildRoot, folder).Replace('\\', '/'));
            }

            if (depth >= 6)
            {
                continue;
            }

            foreach (var module in pom.Modules.Concat(pom.Profiles.SelectMany(p => p.Modules)))
            {
                var child = Path.GetFullPath(Path.Combine(folder, module));
                if (JavaBuildFiles.IsInside(buildRoot, child) && Directory.Exists(child))
                {
                    pending.Enqueue((child, depth + 1));
                }
            }
        }

        return result;
    }

    private static GradleCatalog ReadCatalog(string buildRoot)
    {
        var text = JavaBuildFiles.ReadText(Path.Combine(buildRoot, "gradle", "libs.versions.toml"), 2_000_000);
        return text is null ? GradleCatalog.Empty : GradleVersionCatalog.Parse(text);
    }

    private static string Relative(string top, string path) => Path.GetRelativePath(top, path).Replace('\\', '/');
}
