namespace Waymark.Core.Code;

/// <summary>The rewritten text, how many identifiers were renamed, and how many syntax errors the input already had.</summary>
public sealed record JavaRewriteResult(string Text, int IdentifierHits, int SyntaxErrors);

/// <summary>Where one identifier stands in the text: its first character (a UTF-16 index) and its length.</summary>
public sealed record JavaTokenSpan(int Start, int Length);

/// <summary>Every identifier with the searched name, in text order, and how many syntax errors the text already had.</summary>
public sealed record JavaIdentifierSearch(IReadOnlyList<JavaTokenSpan> Spans, int SyntaxErrors);

/// <summary>
/// Renames in Java source by syntax, not by meaning, the way <see cref="ICSharpRewriter"/> does for C#: every identifier and type identifier with
/// the name (declarations, uses, imports, annotations, method references), never text in strings, text blocks or comments.
/// </summary>
public interface IJavaRewriter
{
    /// <summary>Renames every identifier named by a key of <paramref name="identifiers"/> to its value.</summary>
    /// <exception cref="ArgumentException">A name is not a valid Java identifier, or is a reserved word.</exception>
    JavaRewriteResult Rewrite(string text, IReadOnlyDictionary<string, string> identifiers);

    /// <summary>Finds every identifier named <paramref name="identifier"/>, the same ones <see cref="Rewrite"/> renames. Syntax only.</summary>
    /// <exception cref="ArgumentException">The name is not a valid Java identifier, or is a reserved word.</exception>
    JavaIdentifierSearch FindIdentifier(string text, string identifier);
}
