using Waymark.Core.Code;

namespace Waymark.Languages.Java;

/// <summary>
/// Picks the <see cref="CodeFileClassification"/> of a Java file from its path and what was extracted. The first matching rule wins: generated, tests,
/// tools, entry-point, dependency-injection, controller, entity, configuration, interfaces, source.
/// </summary>
internal static class JavaFileClassifier
{
    private static readonly string[] GeneratedFolders = ["/target/generated-sources/", "/target/generated-test-sources/", "/build/generated/"];

    private static readonly HashSet<string> TestSourceSets = new(StringComparer.Ordinal) { "test", "it", "integrationTest", "androidTest", "functionalTest" };

    private static readonly string[] TestAnnotations = ["Test", "ParameterizedTest", "RepeatedTest", "TestFactory", "TestTemplate"];

    public static string Classify(
        string relativePath,
        IReadOnlyList<string> imports,
        IReadOnlyList<CodeTypeEntry> types,
        IReadOnlyList<CodeMemberEntry> members)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(imports);
        ArgumentNullException.ThrowIfNull(types);
        ArgumentNullException.ThrowIfNull(members);
        var path = "/" + relativePath.Replace('\\', '/').TrimStart('/');
        var fileName = path[(path.LastIndexOf('/') + 1)..];

        if (GeneratedFolders.Any(folder => path.Contains(folder, StringComparison.OrdinalIgnoreCase)))
        {
            return CodeFileClassification.Generated;
        }

        if (IsTestPath(path) || IsTestFileName(fileName) || members.Any(m => HasAnnotation(m.Attributes, TestAnnotations)))
        {
            return CodeFileClassification.Tests;
        }

        if (members.Any(m => HasAnnotation(m.Attributes, "Tool", "McpTool")))
        {
            return CodeFileClassification.Tools;
        }

        if (types.Any(t => HasAnnotation(t.Attributes, "SpringBootApplication", "QuarkusMain")) || HasMain(members))
        {
            return CodeFileClassification.EntryPoint;
        }

        if (types.Any(t => HasAnnotation(t.Attributes, "Configuration", "AutoConfiguration", "TestConfiguration", "Factory", "Module")
                || HasBase(t.BaseList, b => b == "AbstractModule"))
            || members.Any(m => HasAnnotation(m.Attributes, "Bean", "Provides", "Produces")))
        {
            return CodeFileClassification.DependencyInjection;
        }

        if (types.Any(t => HasAnnotation(t.Attributes, "RestController", "Controller", "ControllerAdvice", "RestControllerAdvice", "Path", "WebServlet", "GrpcService")
                || HasBase(t.BaseList, b => b.EndsWith("HttpServlet", StringComparison.Ordinal) || b.EndsWith("ImplBase", StringComparison.Ordinal))))
        {
            return CodeFileClassification.Controller;
        }

        if (types.Any(t => HasAnnotation(t.Attributes, "Entity", "Table", "MappedSuperclass", "Embeddable", "Document", "Node")))
        {
            return CodeFileClassification.Entity;
        }

        if (fileName.Equals("module-info.java", StringComparison.OrdinalIgnoreCase)
            || types.Any(t => HasAnnotation(t.Attributes, "ConfigurationProperties", "ConfigMapping")))
        {
            return CodeFileClassification.Configuration;
        }

        if (types.Count > 0 && types.All(t => t.Kind == CodeTypeKind.Interface))
        {
            return CodeFileClassification.Interfaces;
        }

        return CodeFileClassification.Source;
    }

    /// <summary>An annotation whose last name segment is one of <paramref name="simpleNames"/>; its arguments and package do not matter.</summary>
    public static bool HasAnnotation(string? attributes, params string[] simpleNames)
    {
        if (string.IsNullOrEmpty(attributes))
        {
            return false;
        }

        foreach (var line in attributes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = JavaText.AnnotationName(line);
            if (simpleNames.Contains(name, StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A file under <c>src/test</c>, <c>src/it</c>, <c>src/integrationTest</c>, <c>src/androidTest</c> or <c>src/functionalTest</c>.</summary>
    public static bool IsTestPath(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < segments.Length - 1; i++)
        {
            if (segments[i].Equals("src", StringComparison.OrdinalIgnoreCase) && TestSourceSets.Contains(segments[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>*Test</c>, <c>*Tests</c>, <c>*TestCase</c>, <c>*ITCase</c>, and <c>*IT</c> when <c>IT</c> follows a lower-case letter or a digit (<c>OrderIT</c>, not <c>COMMIT</c>).</summary>
    public static bool IsTestFileName(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        var stem = dot > 0 ? fileName[..dot] : fileName;
        if (stem.EndsWith("Test", StringComparison.Ordinal)
            || stem.EndsWith("Tests", StringComparison.Ordinal)
            || stem.EndsWith("TestCase", StringComparison.Ordinal)
            || stem.EndsWith("ITCase", StringComparison.Ordinal))
        {
            return stem.Length > 4 || stem == "Test";
        }

        return stem.Length > 2
            && stem.EndsWith("IT", StringComparison.Ordinal)
            && (char.IsLower(stem[^3]) || char.IsDigit(stem[^3]));
    }

    /// <summary>A <c>main</c> method that returns <c>void</c>, in a type or as a top-level function of a compact source file.</summary>
    public static bool HasMain(IReadOnlyList<CodeMemberEntry> members) =>
        members.Any(m => m.Name == "main"
            && m.Kind is CodeMemberKind.Method or CodeMemberKind.Function
            && m.Signature.Contains("void main(", StringComparison.Ordinal));

    private static bool HasBase(string? baseList, Func<string, bool> predicate) =>
        baseList is not null
        && baseList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(JavaText.SimpleName)
            .Any(b => b is not null && predicate(b));
}
