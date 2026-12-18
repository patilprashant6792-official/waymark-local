using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Calls;
using Waymark.Core.NuGetIndex;
using Waymark.Modules.NuGet.Indexing;
using Waymark.Modules.NuGet.Loading;
using Waymark.Modules.NuGet.Pypi;

namespace Waymark.Modules.NuGet.Tools;

/// <summary>
/// The four package lookups. One set of tools serves every ecosystem (NuGet, PyPI, npm and Maven): the ecosystem is an argument, so the tool count stays the
/// same when a language is added.
/// </summary>
[McpServerToolType]
public sealed class PackageTools(INuGetSymbolService symbols, IPackagePins pins, ILogger<PackageTools> logger)
{
    private const string EcosystemHelp = "Optional: 'nuget' (default), 'pypi' (a Python package), 'npm' (a JavaScript or TypeScript package) or 'maven' (a Java library, packageId 'group:artifact'; packageId 'jdk' is the Java platform API of an installed JDK, version its major such as 21).";
    private const string WorkspaceHelp = "Optional, pypi, npm and maven only: workspace name. With it, and no version, the version comes from the project: its lock file (uv.lock, poetry.lock, pdm.lock, pylock.toml; package-lock.json, pnpm-lock.yaml, yarn.lock) or for maven its pom.xml or Gradle build, where a bare artifact id is enough.";
    private const string ProjectHelp = "Optional, pypi, npm and maven only: the project folder (or its pyproject.toml, package.json, pom.xml or build.gradle) inside the workspace whose files decide the version; default the workspace folder.";

    [McpServerTool(Name = "pkg_search", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Finds a package in its public registry when you do not know its exact id: NuGet, npm and Maven Central by keyword, PyPI by project name.\n" +
        "USE: only to discover or confirm an id. Skip it when the id is in the project's package list, lock file or build and go straight to pkg_find; for the namespaces, modules or packages of a known package use pkg_outline.\n" +
        "PARAMS: query: keywords for NuGet, npm and Maven (for Maven also g:group, a:artifact or group:artifact); for PyPI the project name as in 'pip install name'; ecosystem: nuget unless the package is PyPI, npm or Maven; take: raise it when the first hits miss; " +
        "includePrerelease: NuGet only, when you need a preview package.\n" +
        "BEHAVIOR: PyPI has no search, so the query is tried as project names: the words joined with '-', then each word alone; only projects that exist come back, and none means no project has that name. NuGet, npm and Maven hits come in the registry's own relevance order.\n" +
        "RETURNS: per hit the id (group:artifact for Maven), latest version, download count when the registry gives one and a one-line description, then the pkg_find call to make next.")]
    public Task<string> Search(
        [Description("NuGet, npm and Maven: keywords or a name ('polly retry', 'react query', 'jackson databind', 'g:com.google.guava'). PyPI: the project name as in 'pip install name' ('requests'); words are joined with '-' ('scikit learn' tries scikit-learn).")]
        string query,
        [Description(EcosystemHelp)]
        string? ecosystem = null,
        [Description("Optional: number of packages to return (default 5, max 8)")]
        int take = 5,
        [Description("Optional: include prerelease versions (default false; NuGet only)")]
        bool includePrerelease = false,
        CancellationToken cancellationToken = default) =>
        RunAsync(null, null, () => symbols.PackagesAsync(PackageEcosystems.Parse(ecosystem), query, take, includePrerelease, cancellationToken));

    [McpServerTool(Name = "pkg_outline", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Shows the map of one package: its namespaces (NuGet), modules (PyPI, npm) or Java packages (Maven), each with a count, never a listing of types.\n" +
        "USE: for a completely unfamiliar package, or with refresh after a version bump; otherwise go straight to pkg_find. Not for finding a package id (→ pkg_search).\n" +
        "PARAMS: version, or workspace (+ project) for PyPI, npm and Maven so the lock file or build decides, and targetFramework for NuGet: pin what the project runs against, so the map matches its API; namespace: only the part that starts with it; " +
        "refresh: rebuild the index from the package, after a bump or a broken index; additionalPackageIds: only after an error that names a missing assembly; ecosystem: nuget unless the package is PyPI, npm or Maven.\n" +
        "BEHAVIOR: the first call for a package version downloads and indexes it, which can take a few seconds; later calls are instant. PyPI packages are read from their wheel, npm packages from their declaration files and Maven artifacts from their sources jar (or their class files when there is none), without installing, importing or running anything. " +
        "A package that cannot be resolved is an error that names it and points to pkg_search.\n" +
        "RETURNS: the package's namespaces, modules or Java packages with their counts.")]
    public Task<string> Outline(
        [Description("Package id (NuGet, e.g. 'Polly'), project name (PyPI, e.g. 'requests') package name (npm, e.g. 'zod' or '@tanstack/react-query') or group:artifact (Maven, e.g. 'org.springframework:spring-core')")]
        string packageId,
        [Description(EcosystemHelp)]
        string? ecosystem = null,
        [Description("Optional: only namespaces (modules) that start with this text")]
        string? @namespace = null,
        [Description("Optional: rebuild the index from the package instead of reading the stored one (default false)")]
        bool refresh = false,
        [Description("Optional: exact package version, from the project's package list or lock file. Omit for the latest stable.")]
        string? version = null,
        [Description("Optional, NuGet only: target framework such as 'net10.0' (default: the configured default)")]
        string? targetFramework = null,
        [Description("Optional: allow prerelease when no version is given (default false; NuGet only)")]
        bool includePrerelease = false,
        [Description("Optional, NuGet only: extra package ids whose assemblies the reflection needs, only after an error that names a missing assembly")]
        string[]? additionalPackageIds = null,
        [Description(WorkspaceHelp)]
        string? workspace = null,
        [Description(ProjectHelp)]
        string? project = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(packageId, version, async () => await symbols.OutlineAsync(
            await RequestAsync(packageId, ecosystem, version, targetFramework, includePrerelease, additionalPackageIds, workspace, project, cancellationToken).ConfigureAwait(false),
            @namespace,
            refresh,
            cancellationToken).ConfigureAwait(false));

    [McpServerTool(Name = "pkg_find", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Finds types, classes, functions and methods inside one package by name or by describing what you need ('chat completion', 'retry policy'), ranked by relevance and then by how prominent each symbol is in the package.\n" +
        "USE: the usual first call for a known package. Before it, pkg_search only when the id is unknown and pkg_outline only for a completely unfamiliar package; next, pkg_expand with up to 5 of the ids for exact signatures. Not for code in the workspace (→ code_search).\n" +
        "PARAMS: pin the version, or the answer describes the latest stable release, which may not be what the project compiles against. For PyPI, npm and Maven give workspace (+ project) and leave version out, so the lock file or build decides; " +
        "an explicit version wins. NuGet reads no lock file: pass the version and targetFramework that code_skeleton shows. " +
        "kind, namespace and declaringType narrow any query; with an empty query, declaringType lists one type's methods (or a module's functions) and nothing at all lists the most prominent symbols. " +
        "Raise limit only when the total shows more you need. additionalPackageIds only after an error that names a missing assembly.\n" +
        "BEHAVIOR: read-only for the workspace, and the package's code is never run. The first call for a package version downloads it from its registry and indexes it (a few seconds); the index is kept, so later calls for that version are instant. " +
        "Nothing matched gives hints, not an error. A package or version that cannot be resolved is an error that names it and points to pkg_search; a package with no public API of its own (a starter or meta-package) says to look up the packages it depends on.\n" +
        "RETURNS: symbol ids, each with a one-line card (a type: kind, full name, member counts and summary; a method: parameter and return types), then the total and the next call.")]
    public Task<string> Find(
        [Description("Package id (NuGet, e.g. 'Polly'), project name (PyPI, e.g. 'requests') package name (npm, e.g. 'zod' or '@tanstack/react-query') or group:artifact (Maven, e.g. 'org.springframework:spring-core')")]
        string packageId,
        [Description("What you are looking for: a name, camel-case or snake_case words, or a description. Empty browses.")]
        string query = "",
        [Description(EcosystemHelp)]
        string? ecosystem = null,
        [Description("Optional: class, interface, enum, struct, delegate or method (a PyPI or npm function is a method; an npm type alias is a struct)")]
        string? kind = null,
        [Description("Optional: exact namespace to search in (the module for PyPI and npm: a dotted module, or a path inside the package; the Java package for Maven)")]
        string? @namespace = null,
        [Description("Optional: exact type name; lists that type's methods (for PyPI and npm a module name lists its functions; for Maven a nested type is Outer.Inner)")]
        string? declaringType = null,
        [Description("Optional: results to return (default 10, max 25)")]
        int limit = 10,
        [Description("Optional: exact package version, from the project's package list or lock file. Omit for the latest stable.")]
        string? version = null,
        [Description("Optional, NuGet only: target framework such as 'net10.0' (default: the configured default)")]
        string? targetFramework = null,
        [Description("Optional: allow prerelease when no version is given (default false; NuGet only)")]
        bool includePrerelease = false,
        [Description("Optional, NuGet only: extra package ids whose assemblies the reflection needs, only after an error that names a missing assembly")]
        string[]? additionalPackageIds = null,
        [Description(WorkspaceHelp)]
        string? workspace = null,
        [Description(ProjectHelp)]
        string? project = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(packageId, version, async () => await symbols.FindAsync(
            await RequestAsync(packageId, ecosystem, version, targetFramework, includePrerelease, additionalPackageIds, workspace, project, cancellationToken).ConfigureAwait(false),
            query,
            kind,
            @namespace,
            declaringType,
            limit,
            cancellationToken).ConfigureAwait(false));

    [McpServerTool(Name = "pkg_expand", ReadOnly = true, Destructive = false, Idempotent = true)]
    [Description(
        "Shows the exact API of up to 5 symbols of a package: constructors and overload signatures, methods, properties, enum values, documentation (XML comments, docstrings, JSDoc or Javadoc) and the ids of related types. " +
        "It is read from the package itself (the compiled assembly, the wheel or its stub package, the declaration files or their @types package, the sources jar or the class files), so it is the source of truth for what exists: write calls from it, not from memory.\n" +
        "USE: after pkg_find gave you ids, before you write code that calls them. Not for locating symbols (→ pkg_find), the namespace map (→ pkg_outline) or a package id (→ pkg_search).\n" +
        "PARAMS: identifiers: ids from pkg_find, or from a 'rel' section to follow a parameter or return type; sections: ask for one section of a large type, such as 'methods'; " +
        "version, or workspace (+ project) for PyPI, npm and Maven so the lock file or build decides, and targetFramework for NuGet: pin what the project runs against, or the signatures may not match its code; ecosystem: nuget unless the package is PyPI, npm or Maven.\n" +
        "BEHAVIOR: the first call for a package version downloads and indexes it (a few seconds); later calls are instant. An id that is not in the package is reported as not found while the others are still shown; more than 5 ids is an error. " +
        "A package that cannot be resolved is an error that names it and points to pkg_search.\n" +
        "RETURNS: one block per symbol with the sections asked for (by default a type gets sig, methods, props, doc and rel; a method sig, doc and rel; an enum data and doc).")]
    public Task<string> Expand(
        [Description("Package id (NuGet), project name (PyPI), package name (npm) or group:artifact (Maven)")]
        string packageId,
        [Description("Up to 5 symbol ids from pkg_find or from a 'rel' section; a full or trailing type name ('Polly.ResiliencePipeline' or 'ResiliencePipeline') also works.")]
        string[] identifiers,
        [Description(EcosystemHelp)]
        string? ecosystem = null,
        [Description("Optional: comma separated sections. sig = signatures and constructors, methods, props, data = enum values, doc, rel = related type ids, or all. " +
            "Default: a type gets sig, methods, props, doc, rel; a method gets sig, doc, rel; an enum gets data, doc. Unknown names are ignored. Ask for one section of a large type, e.g. 'methods'.")]
        string? sections = null,
        [Description("Optional: exact package version, from the project's package list or lock file. Omit for the latest stable.")]
        string? version = null,
        [Description("Optional, NuGet only: target framework such as 'net10.0' (default: the configured default)")]
        string? targetFramework = null,
        [Description("Optional: allow prerelease when no version is given (default false; NuGet only)")]
        bool includePrerelease = false,
        [Description(WorkspaceHelp)]
        string? workspace = null,
        [Description(ProjectHelp)]
        string? project = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(packageId, version, async () => await symbols.ExpandAsync(
            await RequestAsync(packageId, ecosystem, version, targetFramework, includePrerelease, null, workspace, project, cancellationToken).ConfigureAwait(false),
            identifiers ?? [],
            sections,
            cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// The request for the lookup. A PyPI, npm or Maven request has no framework; when it names a workspace and no version, the version is the one the project pins
    /// (a lock file, or for Maven the POM or Gradle build), and a bare Maven artifact id becomes the project's <c>group:artifact</c>.
    /// </summary>
    private async Task<PackageIndexRequest> RequestAsync(
        string packageId,
        string? ecosystem,
        string? version,
        string? targetFramework,
        bool includePrerelease,
        string[]? additionalPackageIds,
        string? workspace,
        string? project,
        CancellationToken ct)
    {
        var kind = PackageEcosystems.Parse(ecosystem);
        if (kind == PackageEcosystems.NuGet)
        {
            CallFacts.SetSource(SourceOf(kind, packageId, version));
            return new PackageIndexRequest(packageId, version, targetFramework, includePrerelease, additionalPackageIds);
        }

        var (id, pinned) = string.IsNullOrWhiteSpace(version)
            ? await pins.ResolveAsync(kind, workspace, project, packageId, ct).ConfigureAwait(false)
            : (packageId, version);
        CallFacts.SetSource(SourceOf(kind, id, pinned));
        return new PackageIndexRequest(id, pinned, PackageEcosystems.TargetOf(kind), includePrerelease, null, kind);
    }

    // What the Stats page counts as one package: 'nuget:Polly@8.4.0', or '@latest' when no version was pinned.
    private static string SourceOf(string kind, string packageId, string? version) =>
        $"{kind}:{packageId?.Trim()}@{(string.IsNullOrWhiteSpace(version) ? "latest" : version.Trim())}";

    private async Task<string> RunAsync(string? packageId, string? version, Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (MissingSiblingAssembliesException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (NuGetLoadException ex)
        {
            throw new McpException(LoadFailureMessage(packageId, version, ex.Message));
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Package lookup for {PackageId} failed unexpectedly", packageId);
            throw new McpException(
                $"Indexing '{packageId}' failed unexpectedly: {ex.Message} Try `pkg_outline(refresh: true)`, or pin `version`.");
        }
    }

    /// <summary>
    /// The message of a failed package load. A search names no package, so it never reads "Could not resolve :" (known lab finding 3); a package that
    /// was found but has nothing to show (a Spring Boot starter with no public Java types) is not called unresolved (known lab finding 2).
    /// </summary>
    internal static string LoadFailureMessage(string? packageId, string? version, string reason)
    {
        var detail = (reason ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(packageId))
        {
            return $"The package lookup failed: {detail} Try again, or name the package with group:artifact (Maven) or its id.";
        }

        var subject = $"'{packageId.Trim()}' version '{(string.IsNullOrWhiteSpace(version) ? "latest" : version.Trim())}'";
        return detail.Contains("no public", StringComparison.OrdinalIgnoreCase)
            ? $"Found {subject}, but {char.ToLowerInvariant(detail[0])}{detail[1..]} Its API is in the packages it depends on; look those up instead."
            : $"Could not resolve {subject}: {detail} Check the package id (nuget.org, pypi.org, npmjs.com or Maven Central as group:artifact), or use `pkg_search` to look it up.";
    }
}
