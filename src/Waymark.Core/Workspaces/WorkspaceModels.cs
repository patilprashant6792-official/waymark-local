namespace Waymark.Core.Workspaces;

/// <summary>What the folder scan found. File names are relative to the workspace folder.</summary>
/// <param name="PythonProjects">One marker file per Python project folder: pyproject.toml, else setup.py, else Pipfile, else a requirements file.</param>
/// <param name="PythonTool">The tool that manages the first Python project: uv, poetry, pdm, pipenv, pylock or pip.</param>
/// <param name="PythonSourceFiles">How many .py, .pyi and .ipynb files the scan saw; a folder of plain scripts has these and no project file.</param>
/// <param name="NodeProjects">The package.json of every Node project folder.</param>
/// <param name="PackageManager">The package manager of the first Node project: npm, pnpm, yarn or bun.</param>
/// <param name="NodeSourceFiles">How many JavaScript and TypeScript files (Vue and Svelte components included) the scan saw.</param>
/// <param name="JavaProjects">One build file per Java project folder: pom.xml, else settings.gradle(.kts), else build.gradle(.kts), else build.xml.</param>
/// <param name="JavaBuildTool">The build tool of the first Java project: maven, gradle or ant.</param>
/// <param name="JavaSourceFiles">How many .java files the scan saw.</param>
/// <param name="BuildOutputFolders">Build output marked by a build file beside it (target beside a pom.xml, build beside a Gradle build file, out beside IDE files), relative with '/'.</param>
public sealed record WorkspaceMetadata(
    IReadOnlyList<string> SolutionFiles,
    IReadOnlyList<string> ProjectFiles,
    string? DetectedFramework,
    bool ProjectListTruncated,
    IReadOnlyList<string>? PythonProjects = null,
    string? PythonTool = null,
    int PythonSourceFiles = 0,
    IReadOnlyList<string>? NodeProjects = null,
    string? PackageManager = null,
    int NodeSourceFiles = 0,
    IReadOnlyList<string>? JavaProjects = null,
    string? JavaBuildTool = null,
    int JavaSourceFiles = 0,
    IReadOnlyList<string>? BuildOutputFolders = null)
{
    /// <summary>The Python project marker files; empty when there are none.</summary>
    public IReadOnlyList<string> PythonProjectFiles => PythonProjects ?? [];

    /// <summary>The package.json files; empty when there are none.</summary>
    public IReadOnlyList<string> NodeProjectFiles => NodeProjects ?? [];

    /// <summary>The Java project build files; empty when there are none.</summary>
    public IReadOnlyList<string> JavaProjectFiles => JavaProjects ?? [];
}

/// <summary>Result of checking a folder. NormalizedPath is the canonical full path and is set only when IsValid.</summary>
public sealed record WorkspaceValidation(bool IsValid, string? Error, string? NormalizedPath, WorkspaceMetadata? Metadata)
{
    public static WorkspaceValidation Invalid(string error) => new(false, error, null, null);

    public static WorkspaceValidation Valid(string normalizedPath, WorkspaceMetadata metadata) =>
        new(true, null, normalizedPath, metadata);
}

/// <summary>Result of adding a workspace. Workspace is set only when IsSuccess.</summary>
public sealed record WorkspaceAddResult(bool IsSuccess, string? Error, Workspace? Workspace, WorkspaceMetadata? Metadata)
{
    public static WorkspaceAddResult Failure(string error) => new(false, error, null, null);

    public static WorkspaceAddResult Success(Workspace workspace, WorkspaceMetadata metadata) =>
        new(true, null, workspace, metadata);
}

public enum WorkspaceChangeKind
{
    Added,
    Removed,
    Enabled,
    Disabled,

    /// <summary>Waymark's built-in agents were allowed to work in the workspace.</summary>
    WaymarkAgentsOn,

    /// <summary>Waymark's built-in agents were stopped from working in the workspace.</summary>
    WaymarkAgentsOff,
}
