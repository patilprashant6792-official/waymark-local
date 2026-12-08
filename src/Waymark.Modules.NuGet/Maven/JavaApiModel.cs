using System.Text.RegularExpressions;
using Waymark.Core.Code;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>One public or protected type of a Java library, from its sources or its class files.</summary>
/// <param name="Kind"><c>class</c>, <c>interface</c>, <c>enum</c>, <c>record</c> or <c>annotation</c>.</param>
/// <param name="Name">The simple name; a nested type is <c>Outer.Inner</c>.</param>
/// <param name="Header">The declaration line: modifiers, keyword, full name, and what it extends or implements.</param>
/// <param name="Internal">In a package named internal or impl, or one the module does not export: usable, but not meant for callers.</param>
internal sealed record JavaApiType(
    string Package,
    string Name,
    string FullName,
    string Kind,
    string Header,
    string? BaseList,
    string? Doc,
    bool Deprecated,
    bool Internal,
    IReadOnlyList<JavaApiMember> Members);

/// <param name="Kind"><c>constructor</c>, <c>method</c>, <c>field</c>, <c>constant</c> (an enum constant) or <c>component</c> (a record component).</param>
internal sealed record JavaApiMember(string Kind, string Name, string Signature, string? Doc, bool Static);

/// <summary>
/// The one shape both sources of a Java library feed: the public and protected API only, shaded copies of other libraries left out, internal packages
/// marked. Members Lombok, records and enums generate are part of the API and are kept.
/// </summary>
internal static partial class JavaApiModel
{
    public const string Constructor = "constructor";
    public const string Method = "method";
    public const string Field = "field";
    public const string Constant = "constant";
    public const string Component = "component";

    private static readonly HashSet<string> ShadedSegments = new(StringComparer.Ordinal) { "shaded", "repackaged", "relocated" };
    private static readonly HashSet<string> InternalSegments = new(StringComparer.Ordinal) { "internal", "impl" };
    private static readonly HashSet<string> HiddenModifiers = new(StringComparer.Ordinal) { "generated", "annotation", "default" };

    /// <param name="exportedPackages">The packages <c>module-info.java</c> exports to everyone; null when the library has no module descriptor.</param>
    public static IReadOnlyList<JavaApiType> FromSources(IReadOnlyList<CodeFileIndex> files, IReadOnlySet<string>? exportedPackages)
    {
        ArgumentNullException.ThrowIfNull(files);
        var result = new List<JavaApiType>();
        foreach (var file in files.OrderBy(f => f.Stamp.RelativePath, StringComparer.Ordinal))
        {
            var visible = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < file.Types.Count; index++)
            {
                var type = file.Types[index];
                var package = type.Namespace ?? string.Empty;
                if (type.Kind == CodeTypeKind.Namespace || IsShaded(package) || !IsVisible(type.Modifiers))
                {
                    continue;
                }

                var relative = package.Length > 0 && type.FullName.StartsWith(package + ".", StringComparison.Ordinal) ? type.FullName[(package.Length + 1)..] : type.FullName;
                var outer = relative.Contains('.', StringComparison.Ordinal) ? type.FullName[..type.FullName.LastIndexOf('.')] : null;
                if (outer is not null && !visible.Contains(outer))
                {
                    continue;
                }

                visible.Add(type.FullName);
                var kind = KindOf(type);
                var implicitPublic = kind is "interface" or "annotation";
                var members = file.Members
                    .Where(m => m.TypeIndex == index && (implicitPublic || IsVisible(m.Modifiers)))
                    .Select(m => ToMember(m, kind))
                    .OfType<JavaApiMember>()
                    .ToList();
                result.Add(new JavaApiType(
                    package,
                    relative,
                    type.FullName,
                    kind,
                    Header(type.Modifiers, kind, type.FullName, type.BaseList),
                    type.BaseList,
                    type.DocSummary,
                    (type.Attributes ?? string.Empty).Contains("Deprecated", StringComparison.Ordinal),
                    IsInternal(package, exportedPackages),
                    members));
            }
        }

        return result;
    }

    /// <summary>The packages a module descriptor exports to everyone (<c>exports a.b;</c>); a qualified export (<c>exports a.b to c;</c>) is not.</summary>
    public static IReadOnlySet<string> ReadExports(string moduleInfoText)
    {
        ArgumentNullException.ThrowIfNull(moduleInfoText);
        var exports = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (Match match in ExportsRegex().Matches(StripComments(moduleInfoText)))
            {
                exports.Add(match.Groups["package"].Value);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Keep what was read.
        }

        return exports;
    }

    public static bool IsShaded(string package) => package.Split('.').Any(ShadedSegments.Contains);

    public static bool IsInternal(string package, IReadOnlySet<string>? exportedPackages) =>
        package.Split('.').Any(InternalSegments.Contains) || (exportedPackages is not null && !exportedPackages.Contains(package));

    /// <summary>The declaration line: <c>public abstract class org.x.Foo extends Bar implements Baz</c>, without the words Waymark adds itself.</summary>
    public static string Header(string? modifiers, string kind, string fullName, string? baseList)
    {
        var words = (modifiers ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !HiddenModifiers.Contains(w));
        var keyword = kind == "annotation" ? "@interface" : kind;
        var head = string.Join(' ', words.Append(keyword).Append(fullName));
        return baseList is null ? head : $"{head} : {baseList}";
    }

    private static JavaApiMember? ToMember(CodeMemberEntry member, string typeKind)
    {
        var kind = member.Kind switch
        {
            CodeMemberKind.Constructor => Constructor,
            CodeMemberKind.Method => Method,
            CodeMemberKind.EnumMember => Constant,
            CodeMemberKind.Field or CodeMemberKind.Property => typeKind == "record" && !IsStatic(member.Modifiers) ? Component : Field,
            _ => null,
        };
        return kind is null ? null : new JavaApiMember(kind, member.Name, member.Signature, member.DocSummary, IsStatic(member.Modifiers));
    }

    private static string KindOf(CodeTypeEntry type) => type.Kind switch
    {
        CodeTypeKind.Interface when (type.Modifiers ?? string.Empty).Split(' ').Contains("annotation", StringComparer.Ordinal) => "annotation",
        CodeTypeKind.Interface => "interface",
        CodeTypeKind.Enum => "enum",
        CodeTypeKind.Record => "record",
        _ => "class",
    };

    private static bool IsVisible(string? modifiers)
    {
        var words = (modifiers ?? string.Empty).Split(' ');
        return words.Contains("public", StringComparer.Ordinal) || words.Contains("protected", StringComparer.Ordinal);
    }

    private static bool IsStatic(string? modifiers) => (modifiers ?? string.Empty).Split(' ').Contains("static", StringComparer.Ordinal);

    private static string StripComments(string text) => CommentRegex().Replace(text, " ");

    [GeneratedRegex(@"\bexports\s+(?<package>[A-Za-z_$][\w$]*(?:\.[A-Za-z_$][\w$]*)*)\s*;", RegexOptions.None, 200)]
    private static partial Regex ExportsRegex();

    [GeneratedRegex(@"/\*[\s\S]*?\*/|//[^\n]*", RegexOptions.None, 200)]
    private static partial Regex CommentRegex();
}
