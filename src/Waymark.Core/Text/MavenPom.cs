using System.Xml;
using System.Xml.Linq;

namespace Waymark.Core.Text;

public sealed record PomParent(string? GroupId, string? ArtifactId, string? Version, string? RelativePath);

public sealed record PomDependency(string? GroupId, string? ArtifactId, string? Version, string? Scope, string? Type, string? Classifier, bool Optional);

public sealed record PomPlugin(string? GroupId, string? ArtifactId, string? Version);

public sealed record PomProfile(
    string? Id,
    bool ActiveByDefault,
    IReadOnlyDictionary<string, string> Properties,
    IReadOnlyList<PomDependency> Dependencies,
    IReadOnlyList<PomDependency> Managed,
    IReadOnlyList<string> Modules);

public sealed record PomRelocation(string? GroupId, string? ArtifactId, string? Version);

/// <summary>The part of a <c>pom.xml</c> Waymark reads. Values are as written: properties are not interpolated and nothing is inherited.</summary>
public sealed record PomModel(
    string? GroupId,
    string? ArtifactId,
    string? Version,
    string? Packaging,
    PomParent? Parent,
    IReadOnlyDictionary<string, string> Properties,
    IReadOnlyList<string> Modules,
    IReadOnlyList<PomDependency> Dependencies,
    IReadOnlyList<PomDependency> Managed,
    IReadOnlyList<PomPlugin> Plugins,
    IReadOnlyList<PomDependency> AnnotationProcessors,
    IReadOnlyList<PomProfile> Profiles,
    PomRelocation? Relocation)
{
    public static PomModel Empty { get; } = new(null, null, null, null, null, new Dictionary<string, string>(), [], [], [], [], [], [], null);

    /// <summary>The group id, inherited from the parent when the POM does not set it.</summary>
    public string? EffectiveGroupId => GroupId ?? Parent?.GroupId;

    /// <summary>The version, inherited from the parent when the POM does not set it.</summary>
    public string? EffectiveVersion => Version ?? Parent?.Version;
}

/// <summary>
/// A bounded, DTD-free reader of the POM subset Waymark needs. Elements are matched by local name, so a POM with or without the Maven namespace
/// reads the same. A document with a DTD, an entity, nesting deeper than 64 or more characters than allowed gives null.
/// </summary>
public static class MavenPom
{
    public const long DefaultMaxChars = 4_000_000;
    private const int MaxDepth = 64;

    /// <summary>Reader settings for every XML file Waymark reads from a project or a repository: no DTD, no resolver, a size cap.</summary>
    public static XmlReaderSettings SafeSettings(long maxChars) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = maxChars,
        MaxCharactersFromEntities = 0,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        CloseInput = true,
    };

    /// <summary>Loads an XML document with <see cref="SafeSettings"/>; null when it is malformed, too large, too deep or declares a DTD.</summary>
    public static XDocument? LoadSafe(string xml, long maxChars = DefaultMaxChars)
    {
        ArgumentNullException.ThrowIfNull(xml);
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), SafeSettings(maxChars));
            var document = XDocument.Load(reader, LoadOptions.None);
            return document.Root is null || DepthOf(document.Root) > MaxDepth ? null : document;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    public static PomModel? Parse(string xml)
    {
        var document = LoadSafe(xml);
        var project = document?.Root;
        if (project is null || project.Name.LocalName != "project")
        {
            return null;
        }

        var parent = Child(project, "parent");
        var build = Child(project, "build");
        var plugins = Children(Child(build, "plugins"), "plugin").ToList();
        var processors = plugins
            .Where(p => Text(p, "artifactId") == "maven-compiler-plugin")
            .SelectMany(p => Children(Child(Child(p, "configuration"), "annotationProcessorPaths"), "path"))
            .Select(ReadDependency)
            .ToList();
        var relocation = Child(Child(project, "distributionManagement"), "relocation");
        return new PomModel(
            Text(project, "groupId"),
            Text(project, "artifactId"),
            Text(project, "version"),
            Text(project, "packaging"),
            parent is null ? null : new PomParent(Text(parent, "groupId"), Text(parent, "artifactId"), Text(parent, "version"), RawText(parent, "relativePath")),
            ReadProperties(Child(project, "properties")),
            ReadModules(project),
            Children(Child(project, "dependencies"), "dependency").Select(ReadDependency).ToList(),
            Children(Child(Child(project, "dependencyManagement"), "dependencies"), "dependency").Select(ReadDependency).ToList(),
            plugins.Select(p => new PomPlugin(Text(p, "groupId") ?? "org.apache.maven.plugins", Text(p, "artifactId"), Text(p, "version"))).ToList(),
            processors,
            Children(Child(project, "profiles"), "profile").Select(ReadProfile).ToList(),
            relocation is null ? null : new PomRelocation(Text(relocation, "groupId"), Text(relocation, "artifactId"), Text(relocation, "version")));
    }

    internal static XElement? Child(XElement? element, string localName) =>
        element?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);

    internal static IEnumerable<XElement> Children(XElement? element, string localName) =>
        element?.Elements().Where(e => e.Name.LocalName == localName) ?? [];

    /// <summary>The trimmed text of a child element; null when it is missing or empty.</summary>
    internal static string? Text(XElement? element, string localName)
    {
        var value = Child(element, localName)?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    // relativePath keeps an empty value: <relativePath/> means "do not look on disk".
    private static string? RawText(XElement element, string localName) => Child(element, localName)?.Value.Trim();

    private static PomDependency ReadDependency(XElement dependency) => new(
        Text(dependency, "groupId"),
        Text(dependency, "artifactId"),
        Text(dependency, "version"),
        Text(dependency, "scope"),
        Text(dependency, "type"),
        Text(dependency, "classifier"),
        string.Equals(Text(dependency, "optional"), "true", StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyDictionary<string, string> ReadProperties(XElement? properties)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in properties?.Elements() ?? [])
        {
            result[property.Name.LocalName] = property.Value.Trim();
        }

        return result;
    }

    private static IReadOnlyList<string> ReadModules(XElement owner) =>
        Children(Child(owner, "modules"), "module")
            .Concat(Children(Child(owner, "subprojects"), "subproject"))
            .Select(m => m.Value.Trim())
            .Where(m => m.Length > 0)
            .ToList();

    private static PomProfile ReadProfile(XElement profile) => new(
        Text(profile, "id"),
        string.Equals(Text(Child(profile, "activation"), "activeByDefault"), "true", StringComparison.OrdinalIgnoreCase),
        ReadProperties(Child(profile, "properties")),
        Children(Child(profile, "dependencies"), "dependency").Select(ReadDependency).ToList(),
        Children(Child(Child(profile, "dependencyManagement"), "dependencies"), "dependency").Select(ReadDependency).ToList(),
        ReadModules(profile));

    private static int DepthOf(XElement root)
    {
        var deepest = 0;
        var pending = new Stack<(XElement Element, int Depth)>();
        pending.Push((root, 1));
        while (pending.Count > 0)
        {
            var (element, depth) = pending.Pop();
            if (depth > deepest)
            {
                deepest = depth;
                if (deepest > MaxDepth)
                {
                    return deepest;
                }
            }

            foreach (var child in element.Elements())
            {
                pending.Push((child, depth + 1));
            }
        }

        return deepest;
    }
}
