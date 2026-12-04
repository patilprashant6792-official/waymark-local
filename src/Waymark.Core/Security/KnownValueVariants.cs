using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Waymark.Core.Security;

/// <summary>
/// The forms a secret value takes when a program prints it encoded: JSON-escaped, URL-encoded, and base64 (standard and URL-safe). Base64 is
/// also produced for the value at each of the three byte alignments inside a longer base64 text (a value embedded in an encoded JSON or
/// basic-auth blob), without the edge characters that depend on the bytes around it.
/// </summary>
public static class KnownValueVariants
{
    /// <summary>Shorter values get no variants: their encoded forms would match too much.</summary>
    public const int MinLength = 8;

    /// <summary>The encoded forms of the value, without the value itself, each once.</summary>
    public static IReadOnlyList<string> Of(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length < MinLength)
        {
            return [];
        }

        var forms = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { value };
        void Add(string form)
        {
            if (form.Length >= MinLength && seen.Add(form))
            {
                forms.Add(form);
            }
        }

        Add(JsonEncodedText.Encode(value).Value);
        Add(JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).Value);
        Add(Uri.EscapeDataString(value));
        Add(WebUtility.UrlEncode(value));

        var bytes = Encoding.UTF8.GetBytes(value);
        for (var offset = 0; offset < 3; offset++)
        {
            var padded = new byte[offset + bytes.Length];
            bytes.CopyTo(padded, offset);
            var encoded = Convert.ToBase64String(padded);
            if (offset == 0)
            {
                Add(encoded);
                Add(UrlSafe(encoded));
            }

            // Characters of whole three-byte groups that hold only the value's bytes: the first group mixes in the bytes before the value, and a
            // last partial group depends on the bytes after it.
            var start = offset == 0 ? 0 : 4;
            var end = padded.Length / 3 * 4;
            if (end - start >= MinLength)
            {
                var stable = encoded[start..end];
                Add(stable);
                Add(UrlSafe(stable));
            }
        }

        return forms;
    }

    private static string UrlSafe(string base64) => base64.Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
