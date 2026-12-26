using System.Buffers;
using System.Text;

namespace Waymark.Core.Security;

/// <summary>A value known to be secret (read from a credential file, a settings file or the environment) and the marker kind it gets.</summary>
public sealed record KnownValue(string Value, string Kind);

/// <summary>
/// An immutable set of known secret values and their encoded forms (see <see cref="KnownValueVariants"/>), found in a text in one pass. This is
/// the exact layer of redaction: a value on the list is hidden wherever it appears, whatever its shape. Values shorter than
/// <see cref="MinLength"/> or longer than <see cref="MaxLength"/>, and placeholders, are not kept.
/// </summary>
public sealed class KnownValueSet
{
    public const int MinLength = 6;

    public const int MaxLength = 4096;

    /// <summary>The most values (encoded forms included) a set keeps; the rest are dropped in the order given.</summary>
    public const int MaxEntries = 20_000;

    private readonly SearchValues<string>? _search;

    // Per first character, the values starting with it, longest first, so a value that contains another is hidden whole.
    private readonly Dictionary<char, Entry[]> _byFirst;
    private readonly HashSet<string> _kinds;

    private KnownValueSet(IReadOnlyList<Entry> entries)
    {
        Count = entries.Count;
        _kinds = entries.Select(entry => entry.Kind).ToHashSet(StringComparer.Ordinal);
        _byFirst = entries
            .GroupBy(entry => entry.Value[0])
            .ToDictionary(group => group.Key, group => group.OrderByDescending(entry => entry.Value.Length).ToArray());
        _search = entries.Count == 0 ? null : SearchValues.Create([.. entries.Select(entry => entry.Value)], StringComparison.Ordinal);
    }

    public static KnownValueSet Empty { get; } = new([]);

    /// <summary>How many values (encoded forms included) the set holds.</summary>
    public int Count { get; }

    /// <summary>Whether a finding of this kind can be one of these values: a real secret of this computer, not only something shaped like one.</summary>
    public bool HasKind(string kind) => _kinds.Contains(kind);
    /// <summary>
    /// A set of these values and their encoded forms. A value that appears twice keeps its first kind; values that are too short, too long or
    /// placeholders are skipped, and at most <see cref="MaxEntries"/> are kept.
    /// </summary>
    public static KnownValueSet Create(IEnumerable<KnownValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var entries = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var known in values)
        {
            if (known is null || !IsKeepable(known.Value) || string.IsNullOrWhiteSpace(known.Kind))
            {
                continue;
            }

            var kind = SensitiveDataScanner.KindOf(known.Kind);
            foreach (var form in KnownValueVariants.Of(known.Value).Prepend(known.Value))
            {
                if (entries.Count >= MaxEntries)
                {
                    return new KnownValueSet(entries);
                }

                if (form.Length >= MinLength && form.Length <= MaxLength * 2 && seen.Add(form))
                {
                    entries.Add(new Entry(form, kind));
                }
            }
        }

        return new KnownValueSet(entries);
    }

    /// <summary>True when the set would keep this value: long enough, not too long and not a placeholder.</summary>
    public static bool IsKeepable(string? value) =>
        value is not null
        && value.Length is >= MinLength and <= MaxLength
        && !string.IsNullOrWhiteSpace(value)
        && !RedactionValueFilters.IsPlaceholder(value)
        && !RedactionValueFilters.HoldsMarker(value);

    /// <summary>Replaces every known value in the text by its marker and adds what it hid to <paramref name="findings"/>.</summary>
    internal string Mask(string text, List<RedactionFinding> findings, bool keepLineBreaks)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(findings);
        if (_search is null || text.Length == 0)
        {
            return text;
        }

        StringBuilder? output = null;
        var copied = 0;
        var position = 0;
        while (position < text.Length)
        {
            var offset = text.AsSpan(position).IndexOfAny(_search);
            if (offset < 0)
            {
                break;
            }

            var at = position + offset;
            var entry = LongestAt(text, at);
            if (entry is null)
            {
                position = at + 1;
                continue;
            }

            output ??= new StringBuilder(text.Length);
            output.Append(text, copied, at - copied);
            output.Append(SensitiveDataScanner.Marker(entry.Value.Kind));
            if (keepLineBreaks)
            {
                output.Append('\n', entry.Value.Value.Count(c => c == '\n'));
            }

            SensitiveDataScanner.Add(findings, entry.Value.Kind, 1);
            copied = at + entry.Value.Value.Length;
            position = copied;
        }

        if (output is null)
        {
            return text;
        }

        output.Append(text, copied, text.Length - copied);
        return output.ToString();
    }

    private Entry? LongestAt(string text, int at)
    {
        if (!_byFirst.TryGetValue(text[at], out var candidates))
        {
            return null;
        }

        var rest = text.AsSpan(at);
        foreach (var candidate in candidates)
        {
            if (rest.StartsWith(candidate.Value, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private readonly record struct Entry(string Value, string Kind);
}

/// <summary>
/// The known values every scan uses. The host's refresh service publishes a new set when the files it reads change; tests build their own set and
/// pass it to the scanner directly, so they never change what the rest of the process hides.
/// </summary>
public static class KnownValues
{
    private static KnownValueSet _current = KnownValueSet.Empty;

    public static KnownValueSet Current => Volatile.Read(ref _current);

    public static void Publish(KnownValueSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        Volatile.Write(ref _current, set);
    }
}
