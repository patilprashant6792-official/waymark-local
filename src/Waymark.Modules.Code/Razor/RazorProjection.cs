namespace Waymark.Modules.Code.Razor;

/// <summary>
/// A Razor file turned into C# with the same lines (see <see cref="RazorProjector"/>), plus what the directives say about the generated class. The
/// directives are read here, not by Roslyn: a <c>@using</c> on line 3 cannot be a using directive inside the class that line 1 opens.
/// </summary>
/// <param name="ParseText">The C# text Roslyn parses: one class named after the file, its members in their own lines, one render member per markup region.</param>
/// <param name="TermsText">The text body words are taken from: code, markup expressions, visible text and component tag names, in their lines.</param>
/// <param name="HasClass">False for _Imports.razor and _ViewImports.cshtml, which only carry directives for their folder.</param>
/// <param name="Namespace">The namespace of the @namespace directive; null when the file has none.</param>
/// <param name="Usings">The @using directives, in the form the C# indexer stores (<c>System.Text</c>, <c>static System.Math</c>, <c>Json = System.Text.Json</c>).</param>
/// <param name="Attributes">The class attributes the directives give, without brackets (<c>Route("/counter")</c>).</param>
/// <param name="Bases">The base class and interfaces (@inherits, @implements, @model).</param>
/// <param name="TypeParameters">The @typeparam names, for example <c>&lt;TItem&gt;</c>; empty when there are none.</param>
/// <param name="MarkupDropped">True when some markup could not be read as C# and was left out (the members are still indexed).</param>
internal sealed record RazorProjection(
    string ParseText,
    string TermsText,
    string ClassName,
    bool HasClass,
    string? Namespace,
    IReadOnlyList<string> Usings,
    IReadOnlyList<string> Attributes,
    IReadOnlyList<string> Bases,
    string TypeParameters,
    bool IsPage,
    bool IsView,
    bool IsImports,
    bool MarkupDropped);
