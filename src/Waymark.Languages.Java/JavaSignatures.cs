using TreeSitter;

namespace Waymark.Languages.Java;

/// <summary>The one-line texts the index keeps for Java declarations: modifiers, annotations and signatures, each squashed and capped.</summary>
internal static class JavaSignatures
{
    public const int MaxSignatureChars = 4000;
    public const int MaxAttributeChars = 500;
    public const int MaxImportChars = 300;
    public const int MaxSummaryChars = 500;
    public const int MaxValueChars = 80;

    private static readonly HashSet<string> VisibilityWords = new(StringComparer.Ordinal) { "public", "protected", "private" };

    private static readonly HashSet<string> LiteralTypes = new(StringComparer.Ordinal)
    {
        "decimal_integer_literal", "hex_integer_literal", "octal_integer_literal", "binary_integer_literal",
        "decimal_floating_point_literal", "hex_floating_point_literal", "true", "false", "null_literal", "character_literal", "string_literal",
    };

    /// <summary>
    /// The keyword modifiers in written order and the annotations, one per entry without the leading <c>@</c>. <paramref name="implicitPublic"/>
    /// prepends <c>public</c> when no visibility is written (interface members, enum constants, annotation elements); <paramref name="extra"/>
    /// appends implicit words such as <c>static final</c> that are not written already.
    /// </summary>
    public static (string? Modifiers, string? Attributes) Modifiers(Node? modifiers, bool implicitPublic, string? extra)
    {
        var words = new List<string>();
        var attributes = new List<string>();
        if (modifiers is not null)
        {
            foreach (var child in modifiers.Children)
            {
                switch (child.Type)
                {
                    case "marker_annotation":
                    case "annotation":
                        var text = JavaText.Squash(child.Text, MaxAttributeChars).TrimStart('@').Trim();
                        if (text.Length > 0)
                        {
                            attributes.Add(text);
                        }

                        break;
                    case "line_comment":
                    case "block_comment":
                        break;
                    default:
                        var word = child.Text.Trim();
                        if (word.Length > 0 && !word.Contains(' ', StringComparison.Ordinal) && !words.Contains(word, StringComparer.Ordinal))
                        {
                            words.Add(word);
                        }

                        break;
                }
            }
        }

        if (implicitPublic && !words.Any(VisibilityWords.Contains))
        {
            words.Insert(0, "public");
        }

        foreach (var word in (extra ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!words.Contains(word, StringComparer.Ordinal))
            {
                words.Add(word);
            }
        }

        return (words.Count == 0 ? null : string.Join(' ', words), attributes.Count == 0 ? null : string.Join('\n', attributes));
    }

    /// <summary>The first child of <paramref name="declaration"/> of type <c>modifiers</c>; null when nothing is written before the declaration.</summary>
    public static Node? ModifiersOf(Node declaration)
    {
        foreach (var child in declaration.NamedChildren)
        {
            if (child.Type == "modifiers")
            {
                return child;
            }
        }

        return null;
    }

    /// <summary><c>&lt;T&gt; ReturnType name(params)[] throws A, B</c> as written.</summary>
    public static string Method(Node declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var typeParameters = declaration.GetChildForField("type_parameters");
        var type = declaration.GetChildForField("type");
        var name = declaration.GetChildForField("name");
        var parameters = declaration.GetChildForField("parameters");
        var dimensions = declaration.GetChildForField("dimensions");
        var text = string.Concat(
            typeParameters is null ? string.Empty : typeParameters.Text + " ",
            type is null ? string.Empty : type.Text + " ",
            name?.Text ?? string.Empty,
            parameters?.Text ?? "()",
            dimensions?.Text ?? string.Empty,
            Throws(declaration));
        return JavaText.Squash(text, MaxSignatureChars);
    }

    /// <summary><c>&lt;T&gt; ClassName(params) throws A</c>: a constructor is named after its class.</summary>
    public static string Constructor(Node declaration, string className)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var typeParameters = declaration.GetChildForField("type_parameters");
        var parameters = declaration.GetChildForField("parameters");
        var text = string.Concat(
            typeParameters is null ? string.Empty : typeParameters.Text + " ",
            className,
            parameters?.Text ?? "()",
            Throws(declaration));
        return JavaText.Squash(text, MaxSignatureChars);
    }

    /// <summary><c>ClassName(components)</c>: a compact canonical constructor takes the record's components.</summary>
    public static string CompactConstructor(string className, string recordParameters) =>
        JavaText.Squash(className + recordParameters, MaxSignatureChars);

    /// <summary>Type name plus the declarator's own dimensions, and = value for a short literal.</summary>
    /// <remarks>C-style dimensions move to the type: <c>int a, b[]</c> gives <c>int[] b</c>, the field's real type (N8).</remarks>
    public static string Field(string typeText, Node declarator, bool withValue)
    {
        ArgumentNullException.ThrowIfNull(declarator);
        var name = declarator.GetChildForField("name")?.Text ?? string.Empty;
        var dimensions = (declarator.GetChildForField("dimensions")?.Text ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal);
        var text = $"{typeText}{dimensions} {name}";
        var value = declarator.GetChildForField("value");
        if (withValue && value is not null && IsShortLiteral(value))
        {
            text += " = " + value.Text;
        }

        return JavaText.Squash(text, MaxSignatureChars);
    }

    /// <summary><c>NAME(arguments)</c>.</summary>
    public static string EnumConstant(Node constant)
    {
        ArgumentNullException.ThrowIfNull(constant);
        var name = constant.GetChildForField("name")?.Text ?? string.Empty;
        var arguments = constant.GetChildForField("arguments")?.Text ?? string.Empty;
        return JavaText.Squash(name + arguments, MaxSignatureChars);
    }

    /// <summary><c>Type name()</c> plus <c> default value</c>.</summary>
    public static string AnnotationElement(Node element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var type = element.GetChildForField("type")?.Text ?? string.Empty;
        var name = element.GetChildForField("name")?.Text ?? string.Empty;
        var dimensions = element.GetChildForField("dimensions")?.Text ?? string.Empty;
        var value = element.GetChildForField("value");
        var text = $"{type} {name}(){dimensions}" + (value is null ? string.Empty : " default " + value.Text);
        return JavaText.Squash(text, MaxSignatureChars);
    }

    /// <summary><c>Type name()</c>: the accessor a record component gives.</summary>
    public static string RecordAccessor(string typeText, string name) => JavaText.Squash($"{typeText} {name}()", MaxSignatureChars);

    /// <summary>How many parameters a <c>formal_parameters</c> node declares (a receiver parameter <c>Foo this</c> does not count).</summary>
    public static int ParameterCount(Node? parameters)
    {
        if (parameters is null)
        {
            return 0;
        }

        var count = 0;
        foreach (var child in parameters.NamedChildren)
        {
            if (child.Type is "formal_parameter" or "spread_parameter")
            {
                count++;
            }
        }

        return count;
    }

    private static string Throws(Node declaration)
    {
        foreach (var child in declaration.NamedChildren)
        {
            if (child.Type == "throws")
            {
                return " " + child.Text;
            }
        }

        return string.Empty;
    }

    private static bool IsShortLiteral(Node value) =>
        LiteralTypes.Contains(value.Type) && value.Text.Length <= MaxValueChars && !value.Text.Contains('\n', StringComparison.Ordinal);
}
