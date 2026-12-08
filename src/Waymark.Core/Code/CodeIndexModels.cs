namespace Waymark.Core.Code;

/// <summary>The language of an indexed file. Stored as its lower-case name; the CHECK on code_files.language mirrors it.</summary>
public enum CodeLanguage
{
    CSharp,
    Python,

    /// <summary>A .ts, .tsx, .mts or .cts file, read by the TypeScript indexer.</summary>
    TypeScript,

    /// <summary>A .js, .jsx, .mjs or .cjs file, read by the TypeScript indexer.</summary>
    JavaScript,

    /// <summary>A .java file (and, from phase J6, JSP pages projected into Java), read by the Java indexer. Appended so the stored names of the others stay.</summary>
    Java
}

public enum CodeTypeKind
{
    Class,
    Interface,
    Struct,
    Record,
    RecordStruct,
    Enum,
    Delegate,
    TypeAlias,

    /// <summary>A TypeScript namespace or module block: it groups declarations and has no instances.</summary>
    Namespace
}

public enum CodeMemberKind
{
    Method,
    Constructor,
    Property,
    Field,
    Event,
    Indexer,
    Operator,
    EnumMember,

    /// <summary>A function that is not inside a type (a module-level Python function).</summary>
    Function,

    /// <summary>A variable that is not inside a type (a module-level Python assignment).</summary>
    Variable
}

/// <summary>What the indexer saw on disk for one file; used to decide whether the file must be parsed again.</summary>
public sealed record CodeFileStamp(string RelativePath, string Hash, long Size, DateTimeOffset ModifiedUtc);

public sealed record CodeTypeEntry(
    CodeTypeKind Kind,
    string Name,
    string FullName,
    string? Namespace,
    string? BaseList,
    string? Modifiers,
    string? Attributes,
    string? DocSummary,
    int StartLine,
    int EndLine)
{
    /// <summary>
    /// The type parameters as written (<c>&lt;K extends Comparable&lt;? super K&gt;, V&gt;</c>), for the outline's type header; set by a fresh parse only and
    /// not kept in the index, so <see cref="Name"/> stays the plain name every lookup uses.
    /// </summary>
    public string? TypeParameters { get; init; }
}

/// <param name="TypeIndex">Position of the owning type in <see cref="CodeFileIndex.Types"/>; null for a member outside any type.</param>
/// <param name="Modifiers">Space-separated modifier words; <see cref="LocalMembers.Modifier"/> marks a member declared inside another member's body.</param>
/// <param name="Terms">The words of the member's body, space-separated, for content search; null when none were taken or body terms are off.</param>
public sealed record CodeMemberEntry(
    int? TypeIndex,
    CodeMemberKind Kind,
    string Name,
    string Signature,
    string? ReturnType,
    string? Modifiers,
    string? Attributes,
    string? DocSummary,
    int StartLine,
    int EndLine,
    string? Terms = null);

/// <summary>
/// An invocation found by name; the callee is not resolved to a symbol. <paramref name="ReceiverType"/> is the simple name
/// of the receiver's declared type when this file alone tells it, null when it is unknown.
/// </summary>
/// <param name="ReceiverTypeGuessed">True when the type is only a guess: a capitalised name that no declaration explains, taken for a static type.</param>
public sealed record CodeCallSiteEntry(
    string? CallerType,
    string? CallerMember,
    string CalleeName,
    string? Receiver,
    int Line,
    string? ReceiverType = null,
    bool ReceiverTypeGuessed = false);

/// <summary>Everything the index keeps about one source file. Replaced as a unit.</summary>
/// <param name="Usings">The using directives of a C# file, or the import statements of a Python file, one text per entry.</param>
/// <param name="Language">Which indexer produced the entry. C# when not said, so older callers keep working.</param>
/// <param name="Notice">A line for the outline about how the file was read (an embedded format, a notebook that could not be read by line). Shown when the
/// file is parsed for a reader; never stored, so an entry read back from the index has none.</param>
public sealed record CodeFileIndex(
    CodeFileStamp Stamp,
    int LineCount,
    string Classification,
    IReadOnlyList<string> Usings,
    IReadOnlyList<CodeTypeEntry> Types,
    IReadOnlyList<CodeMemberEntry> Members,
    IReadOnlyList<CodeCallSiteEntry> CallSites,
    CodeLanguage Language = CodeLanguage.CSharp,
    string? Notice = null);

/// <param name="FilesByLanguage">Indexed files per language; null when the store did not count them.</param>
public sealed record CodeIndexStats(
    int Files,
    int Types,
    int Members,
    int CallSites,
    IReadOnlyDictionary<CodeLanguage, int>? FilesByLanguage = null);

/// <summary>A file a batch write could not store. It was rolled back on its own; the index keeps its earlier version.</summary>
public sealed record CodeBatchFailure(string RelativePath, string Message);

/// <param name="Replaced">Files stored.</param>
/// <param name="Removed">Files that were indexed and are now removed.</param>
/// <param name="Failed">Files that could not be stored.</param>
public sealed record CodeBatchResult(int Replaced, int Removed, IReadOnlyList<CodeBatchFailure> Failed);
