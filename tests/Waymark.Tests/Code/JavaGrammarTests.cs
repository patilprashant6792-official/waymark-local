using TreeSitter;
using Waymark.Languages.Java;

namespace Waymark.Tests.Code;

/// <summary>
/// Phase J0: the Java grammar bundled with TreeSitter.DotNet 1.3.0 loads, and the node and field names every later Java step is written against
/// are the ones it produces. A failing assertion prints the real S-expression: correct the name here and in the extractor together.
/// </summary>
/// <remarks>
/// Grammar coverage recorded for steps J1.15 and J1.17 (both handle either outcome, so the extractor does not depend on it):
/// <list type="bullet">
/// <item><c>import module java.base;</c> may parse as an ERROR node; declarations after it must still be present.</item>
/// <item>A compact source file (<c>void main() {}</c> at the top level) may parse as a top-level <c>method_declaration</c> or inside an ERROR node;
/// the extractor walks ERROR children once, so both shapes give a function member.</item>
/// </list>
/// </remarks>
public sealed class JavaGrammarTests
{
    [Fact]
    public void TheGrammarLoadsAndParses()
    {
        var expression = Parse("class A {}");

        AssertNames(expression, "program", "class_declaration", "class_body");
    }

    [Fact]
    public void PackageAndImports()
    {
        var expression = Parse("""
            package com.acme.orders;
            import java.util.List;
            import static org.mockito.Mockito.when;
            import java.util.concurrent.*;
            class A {}
            """);

        AssertNames(expression, "package_declaration", "import_declaration", "asterisk", "scoped_identifier");
    }

    [Fact]
    public void TypeDeclarations()
    {
        var expression = Parse("""
            sealed class Shape extends Base implements Comparable<Shape>, Serializable permits Circle, Square {}
            interface Repo extends Reader, Writer {}
            enum Color { RED, GREEN; void paint() {} }
            record Point(int x, int y) {}
            @interface Marker { String value() default ""; }
            """);

        AssertNames(
            expression,
            "superclass",
            "super_interfaces",
            "type_list",
            "permits",
            "interface_declaration",
            "extends_interfaces",
            "enum_declaration",
            "enum_body",
            "enum_constant",
            "enum_body_declarations",
            "record_declaration",
            "formal_parameters",
            "annotation_type_declaration",
            "annotation_type_element_declaration");
    }

    [Fact]
    public void Members()
    {
        var expression = Parse("""
            class A {
                public <T> List<T> load(String key, Object... args) throws IOException, SQLException { return null; }
                A(int a) { }
                int a, b[] = {1}, c;
                static { init(); }
                { setup(); }
            }
            record R(int x) { R { check(x); } }
            interface I { int MAX = 10; }
            """);

        AssertNames(
            expression,
            "method_declaration",
            "type_parameters",
            "throws",
            "spread_parameter",
            "constructor_declaration",
            "constructor_body",
            "compact_constructor_declaration",
            "field_declaration",
            "variable_declarator",
            "dimensions",
            "constant_declaration",
            "static_initializer",
            "block");
    }

    [Fact]
    public void ModifiersAndAnnotations()
    {
        var expression = Parse("class A { @A @B(x = 1) public static final int X = 1; }");

        AssertNames(expression, "modifiers", "marker_annotation", "annotation", "annotation_argument_list");
    }

    [Fact]
    public void Calls()
    {
        var expression = Parse("""
            class A extends B {
                A() { this(1); }
                A(int x) { super(x); }
                void m() {
                    a.b(x);
                    new Foo(x);
                    new Foo() {};
                    Runnable r = Foo::bar;
                    Supplier<Foo> s = Foo::new;
                    this.r.save();
                }
            }
            """);

        AssertNames(
            expression,
            "method_invocation",
            "object_creation_expression",
            "explicit_constructor_invocation",
            "method_reference",
            "field_access",
            "argument_list");
    }

    [Fact]
    public void LocalsAndPatterns()
    {
        var expression = Parse("""
            class A {
                void m(Object o) {
                    String s = "x";
                    var v = new Foo();
                    for (String item : items) { }
                    try (InputStream in = open()) { } catch (IOException e) { }
                    if (o instanceof String str) { }
                    switch (o) { case Point(int x, int y) -> use(x); case String t -> use(t); default -> { } }
                    items.forEach((a, b) -> use(a));
                }
            }
            """);

        AssertNames(
            expression,
            "local_variable_declaration",
            "enhanced_for_statement",
            "resource",
            "catch_formal_parameter",
            "instanceof_expression",
            "record_pattern",
            "type_pattern",
            "lambda_expression",
            "inferred_parameters");
    }

    [Fact]
    public void Comments()
    {
        var expression = Parse("""
            /** doc */
            class A {
                /* x */
                // x
                /// x
                void m() {}
            }
            """);

        AssertNames(expression, "block_comment", "line_comment");
    }

    [Fact]
    public void ModuleInfo()
    {
        var expression = Parse("module a.b { requires x; exports y; opens z; uses S; provides S with I; }");

        AssertNames(
            expression,
            "module_declaration",
            "module_body",
            "requires_module_directive",
            "exports_module_directive",
            "opens_module_directive",
            "uses_module_directive",
            "provides_module_directive");
    }

    [Fact]
    public void FieldNames()
    {
        using var lease = JavaGrammar.RentParser();

        using (var tree = ParseTree(lease, "class A extends B implements C { int[] f = new int[1]; void m(int p) { o.call(1); } }"))
        {
            var type = Single(tree.RootNode, "class_declaration");
            AssertField(type, "name");
            AssertField(type, "body");
            AssertField(type, "superclass");
            AssertField(type, "interfaces");

            var field = Single(tree.RootNode, "field_declaration");
            AssertField(field, "type");
            AssertField(field, "declarator");
            AssertField(Single(field, "variable_declarator"), "value");

            var method = Single(tree.RootNode, "method_declaration");
            AssertField(method, "parameters");

            var call = Single(tree.RootNode, "method_invocation");
            AssertField(call, "object");
            AssertField(call, "arguments");
        }

        using (var tree = ParseTree(lease, "class A { int b[]; }"))
        {
            AssertField(Single(tree.RootNode, "variable_declarator"), "dimensions");
        }
    }

    [Fact]
    public void NewerSyntaxDoesNotThrow()
    {
        using var lease = JavaGrammar.RentParser();

        using (var tree = ParseTree(lease, "import module java.base;\nclass After { void kept() {} }"))
        {
            Assert.NotNull(tree.RootNode);
            Assert.Contains("class_declaration", tree.RootNode.Expression, StringComparison.Ordinal);
        }

        using (var tree = ParseTree(lease, "void main() { System.out.println(1); }"))
        {
            Assert.Contains("method_declaration", tree.RootNode.Expression, StringComparison.Ordinal);
        }

        using (var tree = ParseTree(lease, "class T { String s = \"\"\"\n  class Fake { void no() {} }\n  \"\"\"; }"))
        {
            Assert.False(tree.RootNode.HasError);
            Assert.Single(All(tree.RootNode, "class_declaration"));
        }

        using (var tree = ParseTree(lease, "class S { int m(Object o) { return switch (o) { case Integer i when i > 0 -> i; default -> 0; }; } }"))
        {
            Assert.Contains("method_declaration", tree.RootNode.Expression, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ParsersAreReusedAndReset()
    {
        for (var i = 0; i < 3; i++)
        {
            using var lease = JavaGrammar.RentParser();
            using var tree = ParseTree(lease, $"class A{i} {{ void m() {{}} }}");

            Assert.Contains("class_declaration", tree.RootNode.Expression, StringComparison.Ordinal);
        }
    }

    private static string Parse(string source)
    {
        using var lease = JavaGrammar.RentParser();
        using var tree = ParseTree(lease, source);
        return tree.RootNode.Expression;
    }

    private static Tree ParseTree(ParserLease lease, string source) =>
        lease.Parser.Parse(source) ?? throw new InvalidOperationException("The parser returned no tree.");
    private static void AssertNames(string expression, params string[] names)
    {
        foreach (var name in names)
        {
            Assert.True(
                expression.Contains("(" + name + " ", StringComparison.Ordinal) || expression.Contains("(" + name + ")", StringComparison.Ordinal),
                $"Node '{name}' not found in: {expression}");
        }
    }

    private static void AssertField(Node node, string field) =>
        Assert.True(node.GetChildForField(field) is not null, $"Field '{field}' missing on {node.Type}: {node.Expression}");

    private static Node Single(Node root, string type)
    {
        var found = All(root, type);
        Assert.True(found.Count > 0, $"No '{type}' in: {root.Expression}");
        return found[0];
    }

    private static List<Node> All(Node root, string type)
    {
        var result = new List<Node>();
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.Type == type)
            {
                result.Add(node);
            }

            for (var i = node.NamedChildren.Count - 1; i >= 0; i--)
            {
                stack.Push(node.NamedChildren[i]);
            }
        }

        return result;
    }
}
