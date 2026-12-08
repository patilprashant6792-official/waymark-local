using Waymark.Core.Code;
using static Waymark.Tests.Code.JavaTestSupport;

namespace Waymark.Tests.Code;

/// <summary>Phase J1: what each Java type construct becomes in the index (the design's "What each Java construct becomes").</summary>
public sealed class JavaExtractorTypesTests
{
    [Fact]
    public async Task AClassKeepsItsModifiersPackageBasesAndDoc()
    {
        var file = await IndexAsync("""
            package com.acme.shapes;

            /** A closed set of shapes. More text. */
            public abstract sealed class Shape extends Base implements Comparable<Shape>, Serializable permits Circle, Square {
            }
            """);

        var shape = Type(file, "Shape");
        Assert.Equal(CodeTypeKind.Class, shape.Kind);
        Assert.Equal("public abstract sealed", shape.Modifiers);
        Assert.Equal("com.acme.shapes", shape.Namespace);
        Assert.Equal("com.acme.shapes.Shape", shape.FullName);
        Assert.Equal("Base, Comparable<Shape>, Serializable", shape.BaseList);
        Assert.Equal("A closed set of shapes.", shape.DocSummary);
        Assert.Equal((4, 5), (shape.StartLine, shape.EndLine));
        Assert.Equal(CodeLanguage.Java, file.Language);
    }

    [Fact]
    public async Task PermitsIsNotPartOfTheBaseList()
    {
        var file = await IndexAsync("sealed interface Vehicle permits Car, Truck {}");

        Assert.Null(Type(file, "Vehicle").BaseList);
    }

    [Fact]
    public async Task AnInterfaceListsTheInterfacesItExtends()
    {
        var file = await IndexAsync("public interface Repo<T> extends Reader<T>, Writer {}");

        var repo = Type(file, "Repo");
        Assert.Equal(CodeTypeKind.Interface, repo.Kind);
        Assert.Equal("Reader<T>, Writer", repo.BaseList);
    }

    [Fact]
    public async Task AnEnumIsAnEnumWithItsConstantsAsEnumMembers()
    {
        var file = await IndexAsync("public enum Color implements Paint { RED, GREEN; void mix() {} }");

        var color = Type(file, "Color");
        Assert.Equal(CodeTypeKind.Enum, color.Kind);
        Assert.Equal("Paint", color.BaseList);
        var red = Member(file, "RED");
        Assert.Equal(CodeMemberKind.EnumMember, red.Kind);
        Assert.Equal("public static final", red.Modifiers);
        Assert.Equal(CodeMemberKind.Method, Member(file, "mix").Kind);
    }

    [Fact]
    public async Task ARecordIsARecord()
    {
        var file = await IndexAsync("public record Point(int x, int y) implements Shape {}");

        var point = Type(file, "Point");
        Assert.Equal(CodeTypeKind.Record, point.Kind);
        Assert.Equal("Shape", point.BaseList);
    }

    [Fact]
    public async Task AnAnnotationTypeIsAnInterfaceMarkedAnnotation()
    {
        var file = await IndexAsync("""
            public @interface Audited {
                String value() default "";
                int level();
            }
            """);

        var audited = Type(file, "Audited");
        Assert.Equal(CodeTypeKind.Interface, audited.Kind);
        Assert.Contains("annotation", audited.Modifiers!.Split(' '));
        var value = Member(file, "value");
        Assert.Equal(CodeMemberKind.Method, value.Kind);
        Assert.Equal("String value() default \"\"", value.Signature);
        Assert.Contains("public", value.Modifiers!.Split(' '));
    }

    [Fact]
    public async Task NestedTypesFollowTheirOuterTypeWithFullNames()
    {
        var file = await IndexAsync("""
            package com.acme;
            class A {
                class B {
                    static class C {
                        interface D {}
                    }
                }
            }
            """);

        Assert.Equal(["A", "B", "C", "D"], file.Types.Select(t => t.Name));
        Assert.Equal("com.acme.A.B.C.D", Type(file, "D").FullName);
        Assert.Equal("com.acme.A.B", Type(file, "B").FullName);
    }

    [Fact]
    public async Task ATypeNestedInAnInterfaceIsImplicitlyPublicAndStatic()
    {
        var file = await IndexAsync("interface Outer { class Inner {} }");

        var modifiers = Type(file, "Inner").Modifiers!.Split(' ');
        Assert.Contains("public", modifiers);
        Assert.Contains("static", modifiers);
    }

    [Fact]
    public async Task SeveralTopLevelTypesAreAllIndexed()
    {
        var file = await IndexAsync("public class Main {}\nclass Helper {}\ninterface Port {}");

        Assert.Equal(["Main", "Helper", "Port"], file.Types.Select(t => t.Name));
        Assert.Null(Type(file, "Helper").Modifiers);
    }

    [Fact]
    public async Task AFileWithoutAPackageHasNoNamespace()
    {
        var file = await IndexAsync("class Lonely {}");

        var lonely = Type(file, "Lonely");
        Assert.Null(lonely.Namespace);
        Assert.Equal("Lonely", lonely.FullName);
    }

    [Fact]
    public async Task ModuleInfoIsOneNamespaceTypeWithItsDirectivesAsImports()
    {
        var file = await IndexAsync(
            "open module com.acme.app {\n    requires java.sql;\n    exports com.acme.api;\n    provides com.acme.Spi with com.acme.Impl;\n}\n",
            "src/main/java/module-info.java");

        var module = Assert.Single(file.Types);
        Assert.Equal(CodeTypeKind.Namespace, module.Kind);
        Assert.Equal("com.acme.app", module.Name);
        Assert.Equal("open", module.Modifiers);
        Assert.Contains("requires java.sql", file.Usings);
        Assert.Contains("exports com.acme.api", file.Usings);
        Assert.Contains("provides com.acme.Spi with com.acme.Impl", file.Usings);
        Assert.Equal(CodeFileClassification.Configuration, file.Classification);
    }

    [Fact]
    public async Task PackageInfoGivesANoticeWithThePackageItsAnnotationsAndDoc()
    {
        var file = await IndexAsync(
            "/** The orders domain. It owns placing. */\n@Deprecated\npackage com.acme.orders;\n",
            "src/main/java/com/acme/orders/package-info.java");

        Assert.Empty(file.Types);
        Assert.NotNull(file.Notice);
        Assert.Contains("package com.acme.orders", file.Notice, StringComparison.Ordinal);
        Assert.Contains("@Deprecated", file.Notice, StringComparison.Ordinal);
        Assert.Contains("The orders domain.", file.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportsAreKeptAsWrittenWithoutTheSemicolon()
    {
        var file = await IndexAsync("""
            package com.acme;
            import java.util.List;
            import static org.mockito.Mockito.when;
            import java.util.concurrent.*;
            class A {}
            """);

        Assert.Equal(["import java.util.List", "import static org.mockito.Mockito.when", "import java.util.concurrent.*"], file.Usings);
    }

    [Fact]
    public async Task ACompactSourceFileGivesFunctionsWithoutAType()
    {
        var file = await IndexAsync("void main() {\n    System.out.println(greet());\n}\n\nString greet() { return \"hi\"; }\n", "Hello.java");

        var main = Member(file, "main");
        Assert.Equal(CodeMemberKind.Function, main.Kind);
        Assert.Null(main.TypeIndex);
        Assert.Equal(CodeMemberKind.Function, Member(file, "greet").Kind);
        Assert.Equal(CodeFileClassification.EntryPoint, file.Classification);
        Assert.Equal("main", Call(file, "greet").CallerMember);
    }
}
