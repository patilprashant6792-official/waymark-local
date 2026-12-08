using System.Globalization;
using Waymark.Core.Security;
using Waymark.Core.Text;
using Waymark.Core.Tools;

namespace Waymark.Modules.Code.Skeleton;

/// <summary>
/// Renders the Java projects under the viewed folder: coordinates, parent and modules, Java release, build tool and wrapper version, framework, and each
/// dependency's version tagged with where it came from (<see cref="JavaPins"/>). Read from files only: no build tool runs and nothing is downloaded.
/// One project per folder: its <c>pom.xml</c>, else <c>settings.gradle(.kts)</c>, else <c>build.gradle(.kts)</c>, else <c>build.xml</c>.
/// </summary>
internal sealed class JavaProjectSummarizer(FileAccessPolicy policy, SkeletonOptions options, IPomSource poms, IJavaDepsCache cache)
{
    private const int MaxProjectsParsed = 40;

    private sealed record JavaFacts(string RelativePath, JavaProjectPins? Pins, string? Note);

    /// <summary>Markdown for the Java projects below the folder; empty when there are none.</summary>
    public async Task<string> RenderAsync(
        string root,
        string scopeAbsolute,
        string scopeRelative,
        string workspaceName,
        WorkspaceAccessRules rules,
        bool overview,
        int maxChars,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var (markers, truncated) = VisibleEntries.Scan(
            root, scopeAbsolute, policy, rules, file => JavaBuildFiles.MarkerRank(file.Name) < int.MaxValue, options.MaxScanEntries, options.MaxListedFiles, ct);
        var chosen = markers
            .GroupBy(m => m.Info.DirectoryName ?? root, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(m => JavaBuildFiles.MarkerRank(m.Info.Name)).First())
            .OrderBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (chosen.Count == 0)
        {
            return string.Empty;
        }

        var facts = new List<JavaFacts>(Math.Min(chosen.Count, MaxProjectsParsed));
        foreach (var marker in chosen.Take(MaxProjectsParsed))
        {
            ct.ThrowIfCancellationRequested();
            facts.Add(await ParseAsync(root, marker, ct).ConfigureAwait(false));
        }

        var output = new OutputBudget(maxChars);
        if (!overview || facts.Count <= options.MaxProjectsInline)
        {
            foreach (var project in facts)
            {
                AppendProject(project, output);
            }
        }
        else
        {
            AppendSummary(facts, scopeRelative, workspaceName, output);
        }

        if (truncated || chosen.Count > MaxProjectsParsed)
        {
            output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"_More Java projects exist than are summarised here (at most {MaxProjectsParsed}). Open a subfolder to see the rest._"));
        }

        return output.Build().TrimEnd();
    }

    private async Task<JavaFacts> ParseAsync(string root, VisibleFile marker, CancellationToken ct)
    {
        if (marker.Info.Name.Equals("build.xml", StringComparison.OrdinalIgnoreCase))
        {
            return new JavaFacts(marker.RelativePath, null, "An Ant build: recognised and listed; there are no typed commands or pins for it. Read build.xml with code_read.");
        }

        try
        {
            var pins = await JavaPins.ReadAsync(root, marker.Info.DirectoryName ?? root, poms, cache, ct).ConfigureAwait(false);
            return new JavaFacts(marker.RelativePath, pins, pins is null ? "No Maven or Gradle build file could be read here." : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new JavaFacts(marker.RelativePath, null, "The build files cannot be read.");
        }
    }

    private static void AppendProject(JavaFacts project, OutputBudget output)
    {
        output.TryAppendLine($"## Java Dependencies: {Heading(project)}");
        output.TryAppendLine();
        if (project.Pins is not { } pins)
        {
            output.TryAppendLine($"*{project.Note}*");
            output.TryAppendLine();
            return;
        }

        var coordinates = string.Join(':', new[] { pins.Group, pins.Artifact, pins.Version }.Where(p => !string.IsNullOrEmpty(p)));
        if (coordinates.Length > 0)
        {
            output.TryAppendLine($"**Coordinates:** {coordinates}{(pins.Packaging is null ? string.Empty : $" ({pins.Packaging})")}");
        }

        if (pins.Parent is not null)
        {
            output.TryAppendLine($"**Parent:** {pins.Parent}");
        }

        if (pins.Modules.Count > 0)
        {
            output.TryAppendLine($"**Modules ({pins.Modules.Count}):** {string.Join(", ", pins.Modules.Take(30))}{(pins.Modules.Count > 30 ? ", ..." : string.Empty)}");
        }

        output.TryAppendLine($"**Build tool:** {Tool(pins)}");
        output.TryAppendLine($"**Java release:** {pins.JavaRelease ?? "not set in the build files"}");
        if (pins.Framework is not null)
        {
            output.TryAppendLine($"**Framework:** {pins.Framework}");
        }

        if (pins.LockState is not null)
        {
            output.TryAppendLine($"**Lock:** {pins.LockState}");
        }

        foreach (var note in pins.Notes)
        {
            output.TryAppendLine($"*{note}*");
        }

        output.TryAppendLine();
        if (pins.Dependencies.Count == 0)
        {
            output.TryAppendLine("*No dependencies read*");
        }
        else
        {
            output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"**Dependencies ({pins.Dependencies.Count}):**"));
            foreach (var dependency in pins.Dependencies)
            {
                output.TryAppendLine($"• {Describe(dependency)}");
            }
        }

        if (pins.Plugins.Count > 0)
        {
            output.TryAppendLine($"**Plugins:** {string.Join(", ", pins.Plugins.Take(30))}");
        }

        if (pins.Processors.Count > 0)
        {
            output.TryAppendLine($"**Annotation processors:** {string.Join(", ", pins.Processors)}");
        }

        // Missing POMs matter only when a version could not be read without them; nested BOMs no dependency uses are left out (N27).
        if (pins.MissingPoms.Count > 0 && pins.Dependencies.Any(d => d.Source == "unresolved"))
        {
            output.TryAppendLine($"_POMs not on this computer yet (the first pkg_* call fetches them): {string.Join(", ", pins.MissingPoms.Take(10))}{(pins.MissingPoms.Count > 10 ? ", ..." : string.Empty)}_");
        }

        output.TryAppendLine();
    }

    /// <summary>
    /// The file a project's section is headed by: the marker found (pom.xml, settings.gradle), except that a Gradle build with no subprojects is headed
    /// by the build file that declares its dependencies, not by its settings file (N4).
    /// </summary>
    internal static string Heading(string markerPath, JavaProjectPins? pins) =>
        pins is not null && pins.Tool == JavaBuildFiles.Gradle && pins.Modules.Count == 0
        && Path.GetFileName(pins.BuildFile).StartsWith("build.gradle", StringComparison.Ordinal)
            ? pins.BuildFile
            : markerPath;

    private static string Heading(JavaFacts project) => Heading(project.RelativePath, project.Pins);

    private static void AppendSummary(List<JavaFacts> projects, string scopeRelative, string workspaceName, OutputBudget output)
    {
        var scope = scopeRelative.Length == 0 ? "the workspace" : $"`{scopeRelative}`";
        output.TryAppendLine(string.Create(CultureInfo.InvariantCulture, $"## Java Dependencies: {projects.Count} projects in {scope}"));
        output.TryAppendLine();
        foreach (var project in projects)
        {
            if (project.Pins is not { } pins)
            {
                output.TryAppendLine($"• `{project.RelativePath}` - {project.Note}");
                continue;
            }

            var unresolved = pins.Dependencies.Count(d => d.Source == "unresolved");
            output.TryAppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"• `{project.RelativePath}` - {Tool(pins)}, Java {pins.JavaRelease ?? "?"}, {pins.Dependencies.Count} dependencies ({unresolved} unresolved){(pins.Framework is null ? string.Empty : ", " + pins.Framework)}"));
        }

        output.TryAppendLine();
        output.TryAppendLine($"_One project's own pins: code_skeleton(\"{workspaceName}\", path=\"<project folder>\")._");
        output.TryAppendLine();
    }

    private static string Tool(JavaProjectPins pins) =>
        pins.Tool + (pins.ToolVersion is null ? " (installed, no wrapper)" : $" {pins.ToolVersion} (wrapper)");

    /// <summary>One dependency line, ending with where its version came from, which tells whether pkg_find can use it as it stands.</summary>
    internal static string Describe(JavaDependency dependency)
    {
        if (dependency.Source == "module")
        {
            return $"module {dependency.ModulePath ?? dependency.Artifact} (read it with the code tools)";
        }

        var scope = dependency.Scope is "compile" or "implementation" ? string.Empty : $" [{dependency.Scope}]";
        var version = dependency.Version is null ? "`?`" : $"`{dependency.Version}`";
        var tag = dependency.Source switch
        {
            "bom" => $"(BOM {dependency.Detail})",
            "parent" => dependency.Detail is null ? "(parent)" : $"(parent {dependency.Detail})",
            "property" => dependency.Detail is null ? "(property)" : $"(property {dependency.Detail})",
            "unresolved" => $"(unresolved: {dependency.Detail ?? "unknown"})",
            _ => $"({dependency.Source})",
        };
        return $"{dependency.Group}:{dependency.Artifact} {version}{scope} {tag}";
    }
}
