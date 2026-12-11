namespace Waymark.Modules.Code.Reading;

/// <summary>Reads code on behalf of code_outline, code_method and code_read. Every path goes through the path guard.</summary>
public interface ICodeReadService
{
    /// <summary>Structure of one or more source files (comma separated paths, any indexed language), parsed from the disk so it is never stale.
    /// The usings or imports are listed only when <paramref name="includeImports"/> is true.</summary>
    /// <exception cref="ArgumentException">No path, too many paths, or no file could be analyzed.</exception>
    Task<string> OutlineAsync(string? workspace, string? relativeFilePaths, bool includePrivateMembers, bool includeImports, CancellationToken ct);

    /// <summary>Source of one or more members (comma separated names) of a source file, with line numbers.</summary>
    /// <exception cref="ArgumentException">Missing or invalid input, or the file is not a readable source file.</exception>
    Task<string> MethodsAsync(string? workspace, string? relativeFilePath, string? methodNames, string? className, CancellationToken ct);

    /// <summary>Numbered lines of a text file: whole, a line range, or the lines containing a text. A whole read of a code file over the large-file
    /// limit returns its outline instead, unless <paramref name="whole"/> is true; <paramref name="whole"/> changes nothing in the other modes.</summary>
    /// <exception cref="ArgumentException">Missing or invalid input, or the file is not readable text.</exception>
    Task<string> ReadAsync(string? workspace, string? relativeFilePath, int? startLine, int? endLine, string? query, bool whole, CancellationToken ct);
}
