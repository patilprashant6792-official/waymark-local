using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>The constant pool, the modified UTF-8 decoder and the bounds-checked cursor of the class-file reader.</summary>
internal static partial class ClassFileReader
{
    /// <summary>The internal names of the annotation types; their values are walked only to find where the next annotation starts.</summary>
    private static bool ReadAnnotationTypes(ref Cursor attribute, Pool pool, List<string> names)
    {
        if (!attribute.TryU2(out var count))
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!attribute.TryU2(out var typeIndex) || !SkipAnnotationBody(ref attribute, 0))
            {
                return false;
            }

            var descriptor = pool.Utf8(typeIndex);
            if (descriptor is { Length: > 2 } && descriptor[0] == 'L' && descriptor[^1] == ';')
            {
                names.Add(descriptor[1..^1]);
            }
        }

        return true;
    }

    private static bool SkipAnnotationBody(ref Cursor c, int depth)
    {
        if (depth > MaxAnnotationDepth || !c.TryU2(out var pairs))
        {
            return false;
        }

        for (var i = 0; i < pairs; i++)
        {
            if (!c.TrySkip(2) || !SkipElementValue(ref c, depth + 1))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SkipElementValue(ref Cursor c, int depth)
    {
        if (depth > MaxAnnotationDepth || !c.TryU1(out var tag))
        {
            return false;
        }

        switch ((char)tag)
        {
            case 'B' or 'C' or 'D' or 'F' or 'I' or 'J' or 'S' or 'Z' or 's' or 'c':
                return c.TrySkip(2);
            case 'e':
                return c.TrySkip(4);
            case '@':
                return c.TrySkip(2) && SkipAnnotationBody(ref c, depth + 1);
            case '[':
                if (!c.TryU2(out var count))
                {
                    return false;
                }

                for (var i = 0; i < count; i++)
                {
                    if (!SkipElementValue(ref c, depth + 1))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return false;
        }
    }

    /// <summary>Java's modified UTF-8 (JVMS 4.4.7): no zero bytes, a null character as C0 80, supplementary characters as two three-byte surrogates.</summary>
    internal static string? DecodeModifiedUtf8(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder(bytes.Length);
        var i = 0;
        while (i < bytes.Length)
        {
            int b = bytes[i];
            if (b == 0)
            {
                return null;
            }

            if (b < 0x80)
            {
                text.Append((char)b);
                i++;
            }
            else if ((b & 0xE0) == 0xC0 && i + 1 < bytes.Length && (bytes[i + 1] & 0xC0) == 0x80)
            {
                text.Append((char)(((b & 0x1F) << 6) | (bytes[i + 1] & 0x3F)));
                i += 2;
            }
            else if ((b & 0xF0) == 0xE0 && i + 2 < bytes.Length && (bytes[i + 1] & 0xC0) == 0x80 && (bytes[i + 2] & 0xC0) == 0x80)
            {
                text.Append((char)(((b & 0x0F) << 12) | ((bytes[i + 1] & 0x3F) << 6) | (bytes[i + 2] & 0x3F)));
                i += 3;
            }
            else
            {
                return null;
            }
        }

        return text.ToString();
    }

    /// <summary>The constant pool: the strings, class references and constant values the declarations point at.</summary>
    private sealed class Pool(int count)
    {
        private readonly byte[] _tags = new byte[count];
        private readonly string?[] _utf8 = new string?[count];
        private readonly int[] _reference = new int[count];
        private readonly string?[] _constant = new string?[count];

        public bool ReadEntry(ref Cursor c, int index, byte tag, out bool wide)
        {
            wide = false;
            _tags[index] = tag;
            switch (tag)
            {
                case 1:
                    if (!c.TryU2(out var length) || !c.TrySlice((uint)length, out var text))
                    {
                        return false;
                    }

                    _utf8[index] = DecodeModifiedUtf8(text);
                    return _utf8[index] is not null;
                case 3:
                    if (!c.TryU4(out var integer))
                    {
                        return false;
                    }

                    _constant[index] = ((int)integer).ToString(CultureInfo.InvariantCulture);
                    return true;
                case 4:
                    if (!c.TryU4(out var single))
                    {
                        return false;
                    }

                    _constant[index] = BitConverter.Int32BitsToSingle((int)single).ToString("R", CultureInfo.InvariantCulture) + "f";
                    return true;
                case 5:
                case 6:
                    if (!c.TryU4(out var high) || !c.TryU4(out var low) || index + 1 >= _tags.Length)
                    {
                        return false;
                    }

                    var bits = ((long)high << 32) | low;
                    _constant[index] = tag == 5
                        ? bits.ToString(CultureInfo.InvariantCulture) + "L"
                        : BitConverter.Int64BitsToDouble(bits).ToString("R", CultureInfo.InvariantCulture);
                    wide = true;
                    return true;
                case 7:
                case 8:
                case 16:
                case 19:
                case 20:
                    if (!c.TryU2(out var reference))
                    {
                        return false;
                    }

                    _reference[index] = reference;
                    return true;
                case 9:
                case 10:
                case 11:
                case 12:
                case 17:
                case 18:
                    return c.TrySkip(4);
                case 15:
                    return c.TrySkip(3);
                default:
                    return false;
            }
        }

        public string? Utf8(int index) => index > 0 && index < _tags.Length && _tags[index] == 1 ? _utf8[index] : null;

        public string? ClassName(int index) => index > 0 && index < _tags.Length && _tags[index] == 7 ? Utf8(_reference[index]) : null;

        /// <summary>A ConstantValue as Java writes it: a number, or a string in quotes.</summary>
        public string? Constant(int index)
        {
            if (index <= 0 || index >= _tags.Length)
            {
                return null;
            }

            return _tags[index] switch
            {
                3 or 4 or 5 or 6 => _constant[index],
                8 => Utf8(_reference[index]) is { } text ? Quote(text) : null,
                _ => null,
            };
        }

        private static string Quote(string text)
        {
            var shown = text.Length > 80 ? text[..80] + "..." : text;
            return "\"" + shown.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "\"";
        }
    }

    /// <summary>A bounds-checked reader over the bytes: a read past the end returns false and moves nothing.</summary>
    private ref struct Cursor(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _position;

        public bool TryU1(out byte value)
        {
            value = 0;
            if (_position + 1 > _bytes.Length)
            {
                return false;
            }

            value = _bytes[_position++];
            return true;
        }

        public bool TryU2(out int value)
        {
            value = 0;
            if (_position + 2 > _bytes.Length)
            {
                return false;
            }

            value = BinaryPrimitives.ReadUInt16BigEndian(_bytes.Slice(_position, 2));
            _position += 2;
            return true;
        }

        public bool TryU4(out uint value)
        {
            value = 0;
            if (_position + 4 > _bytes.Length)
            {
                return false;
            }

            value = BinaryPrimitives.ReadUInt32BigEndian(_bytes.Slice(_position, 4));
            _position += 4;
            return true;
        }

        public bool TrySkip(long count)
        {
            if (count < 0 || _position + count > _bytes.Length)
            {
                return false;
            }

            _position += (int)count;
            return true;
        }

        public bool TrySlice(uint length, out ReadOnlySpan<byte> slice)
        {
            slice = default;
            if (_position + (long)length > _bytes.Length)
            {
                return false;
            }

            slice = _bytes.Slice(_position, (int)length);
            _position += (int)length;
            return true;
        }
    }
}
