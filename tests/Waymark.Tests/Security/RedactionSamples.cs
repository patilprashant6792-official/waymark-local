using System.Text;
using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>
/// Values for redaction tests, built at run time so no secret-shaped literal sits in the repository. The generator is a fixed linear
/// congruential sequence: the same seed always gives the same text, so a failing test can be read again.
/// </summary>
internal static class RedactionSamples
{
    public const string Upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    public const string Lower = "abcdefghijklmnopqrstuvwxyz";
    public const string Digits = "0123456789";
    public const string Hex = "0123456789abcdef";
    public const string Base62 = Upper + Lower + Digits;

    /// <summary><paramref name="length"/> characters of <paramref name="alphabet"/>.</summary>
    public static string From(string alphabet, int length, int seed)
    {
        var builder = new StringBuilder(length);
        var state = (uint)seed * 2654435761u + 1u;
        while (builder.Length < length)
        {
            state = (state * 1664525u) + 1013904223u;
            builder.Append(alphabet[(int)((state >> 8) % (uint)alphabet.Length)]);
        }

        return builder.ToString();
    }

    /// <summary>A machine-made value: letters of both cases and digits, starting with an upper-case letter, a lower-case letter and a digit.</summary>
    public static string Mixed(int length, int seed) => "Q" + "z" + "7" + From(Base62, length - 3, seed);

    /// <summary>The scanner with only the given known values and the built-in rules, never the process-wide ones.</summary>
    public static RedactionResult Redact(string text, KnownValueSet? known = null, RedactOptions options = default) =>
        SensitiveDataScanner.Redact(text, options, known ?? KnownValueSet.Empty, RedactionCatalog.BuiltIn);

    /// <summary>Only the given known values, no rules at all.</summary>
    public static RedactionResult RedactKnown(string text, KnownValueSet known, RedactOptions options = default) =>
        SensitiveDataScanner.Redact(text, options, known, new RedactionCatalog([]));
}
