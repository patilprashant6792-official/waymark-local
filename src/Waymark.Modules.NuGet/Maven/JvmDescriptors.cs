using System.Text;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>A class's generic signature: type parameters (with their angle brackets, or empty), superclass and interfaces, written as Java.</summary>
internal sealed record ClassSignatureText(string TypeParameters, string? SuperClass, IReadOnlyList<string> Interfaces);

/// <summary>A method's generic signature written as Java.</summary>
internal sealed record MethodSignatureText(string TypeParameters, IReadOnlyList<string> Parameters, string Return, IReadOnlyList<string> Throws);

/// <summary>
/// Turns JVM descriptors (<c>(ILjava/lang/String;)V</c>) and generic signatures (<c>&lt;T::Ljava/lang/Comparable&lt;TT;&gt;;&gt;Ljava/lang/Object;</c>)
/// into the Java a reader knows, with simple class names. A signature that does not parse gives null, and the caller falls back to the descriptor.
/// </summary>
internal static class JvmDescriptors
{
    private const int MaxDepth = 32;

    /// <summary><c>[Ljava/lang/String;</c> is <c>String[]</c>, <c>I</c> is <c>int</c>.</summary>
    public static string TypeName(string descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var position = 0;
        var name = ReadDescriptor(descriptor, ref position);
        return name is not null && position == descriptor.Length ? name : descriptor;
    }

    /// <summary>The parameter types and return type of a method descriptor; the descriptor itself as the return when it does not parse.</summary>
    public static (IReadOnlyList<string> Parameters, string Return) ParseMethod(string descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.Length < 3 || descriptor[0] != '(')
        {
            return ([], descriptor);
        }

        var parameters = new List<string>();
        var position = 1;
        while (position < descriptor.Length && descriptor[position] != ')')
        {
            var parameter = ReadDescriptor(descriptor, ref position);
            if (parameter is null)
            {
                return ([], descriptor);
            }

            parameters.Add(parameter);
        }

        position++;
        var result = ReadDescriptor(descriptor, ref position);
        return result is null || position != descriptor.Length ? ([], descriptor) : (parameters, result);
    }

    /// <summary>The number of local-variable slots each parameter takes (long and double take two).</summary>
    public static IReadOnlyList<int> ParameterSlots(string descriptor)
    {
        var slots = new List<int>();
        if (descriptor.Length < 2 || descriptor[0] != '(')
        {
            return slots;
        }

        var position = 1;
        while (position < descriptor.Length && descriptor[position] != ')')
        {
            var start = position;
            if (ReadDescriptor(descriptor, ref position) is null)
            {
                return [];
            }

            slots.Add(descriptor[start] is 'J' or 'D' ? 2 : 1);
        }

        return slots;
    }

    public static ClassSignatureText? ParseClassSignature(string signature)
    {
        var parser = new SignatureParser(signature);
        try
        {
            var typeParameters = parser.TypeParameters();
            var superClass = parser.ReferenceType();
            var interfaces = new List<string>();
            while (!parser.AtEnd)
            {
                interfaces.Add(parser.ReferenceType());
            }

            return new ClassSignatureText(typeParameters, superClass, interfaces);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static MethodSignatureText? ParseMethodSignature(string signature)
    {
        var parser = new SignatureParser(signature);
        try
        {
            var typeParameters = parser.TypeParameters();
            parser.Expect('(');
            var parameters = new List<string>();
            while (parser.Peek != ')')
            {
                parameters.Add(parser.JavaType());
            }

            parser.Expect(')');
            var result = parser.Peek == 'V' ? parser.Void() : parser.JavaType();
            var throws = new List<string>();
            while (!parser.AtEnd)
            {
                parser.Expect('^');
                throws.Add(parser.ReferenceType());
            }

            return new MethodSignatureText(typeParameters, parameters, result, throws);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string? ParseFieldSignature(string signature)
    {
        var parser = new SignatureParser(signature);
        try
        {
            var type = parser.ReferenceType();
            return parser.AtEnd ? type : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary><c>org/x/Outer$Inner</c> is <c>Outer.Inner</c>; <c>java/lang/String</c> is <c>String</c>.</summary>
    public static string SimpleName(string internalName)
    {
        ArgumentNullException.ThrowIfNull(internalName);
        return internalName[(internalName.LastIndexOf('/') + 1)..].Replace('$', '.');
    }

    private static string? ReadDescriptor(string text, ref int position)
    {
        var dimensions = 0;
        while (position < text.Length && text[position] == '[')
        {
            dimensions++;
            position++;
            if (dimensions > 255)
            {
                return null;
            }
        }

        if (position >= text.Length)
        {
            return null;
        }

        string? name = text[position] switch
        {
            'B' => "byte",
            'C' => "char",
            'D' => "double",
            'F' => "float",
            'I' => "int",
            'J' => "long",
            'S' => "short",
            'Z' => "boolean",
            'V' => "void",
            _ => null,
        };
        if (name is not null)
        {
            position++;
        }
        else if (text[position] == 'L')
        {
            var end = text.IndexOf(';', position);
            if (end < 0)
            {
                return null;
            }

            name = SimpleName(text[(position + 1)..end]);
            position = end + 1;
        }
        else
        {
            return null;
        }

        return dimensions == 0 ? name : name + string.Concat(Enumerable.Repeat("[]", dimensions));
    }

    /// <summary>Recursive descent over the signature grammar of JVMS 4.7.9.1; every error is a FormatException.</summary>
    private sealed class SignatureParser(string text)
    {
        private int _position;
        private int _depth;

        public bool AtEnd => _position >= text.Length;

        public char Peek => AtEnd ? '\0' : text[_position];

        public void Expect(char c)
        {
            if (Peek != c)
            {
                throw new FormatException($"Expected '{c}' at {_position}.");
            }

            _position++;
        }

        public string Void()
        {
            Expect('V');
            return "void";
        }

        public string TypeParameters()
        {
            if (Peek != '<')
            {
                return string.Empty;
            }

            _position++;
            var parameters = new List<string>();
            while (Peek != '>')
            {
                var name = Identifier(':');
                Expect(':');
                var bounds = new List<string>();
                if (Peek is 'L' or 'T' or '[')
                {
                    bounds.Add(ReferenceType());
                }

                while (Peek == ':')
                {
                    _position++;
                    bounds.Add(ReferenceType());
                }

                var shown = bounds.Where(b => b != "Object").ToList();
                parameters.Add(shown.Count == 0 ? name : $"{name} extends {string.Join(" & ", shown)}");
            }

            Expect('>');
            return $"<{string.Join(", ", parameters)}>";
        }

        public string JavaType()
        {
            var primitive = Peek switch
            {
                'B' => "byte",
                'C' => "char",
                'D' => "double",
                'F' => "float",
                'I' => "int",
                'J' => "long",
                'S' => "short",
                'Z' => "boolean",
                _ => null,
            };
            if (primitive is not null)
            {
                _position++;
                return primitive;
            }

            return ReferenceType();
        }

        public string ReferenceType()
        {
            if (++_depth > MaxDepth)
            {
                throw new FormatException("The signature nests too deeply.");
            }

            try
            {
                switch (Peek)
                {
                    case 'T':
                        _position++;
                        var variable = Identifier(';');
                        Expect(';');
                        return variable;
                    case '[':
                        _position++;
                        return JavaType() + "[]";
                    case 'L':
                        _position++;
                        return ClassType();
                    default:
                        throw new FormatException($"Unexpected '{Peek}' at {_position}.");
                }
            }
            finally
            {
                _depth--;
            }
        }

        private string ClassType()
        {
            var name = new StringBuilder();
            var simple = new StringBuilder();
            while (true)
            {
                var c = Peek;
                if (c is '<' or ';' or '.' or '\0')
                {
                    break;
                }

                _position++;
                if (c == '/')
                {
                    simple.Clear();
                    continue;
                }

                simple.Append(c == '$' ? '.' : c);
            }

            name.Append(simple);
            if (Peek == '<')
            {
                name.Append(TypeArguments());
            }

            while (Peek == '.')
            {
                _position++;
                name.Append('.').Append(Identifier('<', ';', '.'));
                if (Peek == '<')
                {
                    name.Append(TypeArguments());
                }
            }

            Expect(';');
            return name.Length == 0 ? throw new FormatException("Empty class name.") : name.ToString();
        }

        private string TypeArguments()
        {
            Expect('<');
            var arguments = new List<string>();
            while (Peek != '>')
            {
                switch (Peek)
                {
                    case '*':
                        _position++;
                        arguments.Add("?");
                        break;
                    case '+':
                        _position++;
                        arguments.Add("? extends " + ReferenceType());
                        break;
                    case '-':
                        _position++;
                        arguments.Add("? super " + ReferenceType());
                        break;
                    default:
                        arguments.Add(ReferenceType());
                        break;
                }
            }

            Expect('>');
            return $"<{string.Join(", ", arguments)}>";
        }

        private string Identifier(params char[] stops)
        {
            var start = _position;
            while (!AtEnd && Array.IndexOf(stops, text[_position]) < 0 && text[_position] is not ('<' or '>' or ';' or ':' or '/' or '.' or '['))
            {
                _position++;
            }

            return _position == start ? throw new FormatException($"Expected a name at {start}.") : text[start.._position];
        }
    }
}
