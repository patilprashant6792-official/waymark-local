using Waymark.Core.Code;
using Waymark.Languages.Java;
using static Waymark.Tests.Code.JavaTestSupport;

namespace Waymark.Tests.Code;

/// <summary>Phase J1: members that exist only after compilation (the design's "Generated members (J2)").</summary>
public sealed class JavaGeneratedMembersTests
{
    [Fact]
    public async Task GetterAndSetterFollowTheBeanNames()
    {
        var file = await IndexAsync("""
            import lombok.Getter;
            import lombok.Setter;
            @Getter @Setter
            class User {
                private String name;
                private boolean active;
                private boolean isAdmin;
                private final long id = 1;
                private static int count;
            }
            """);

        Assert.Equal("String getName()", Member(file, "getName").Signature);
        Assert.Equal("void setName(String name)", Member(file, "setName").Signature);
        Assert.Equal("boolean isActive()", Member(file, "isActive").Signature);
        // The field is also named isAdmin, so the getter is picked out by kind.
        Assert.Equal("boolean isAdmin()", Assert.Single(file.Members, m => m.Name == "isAdmin" && m.Kind == CodeMemberKind.Method).Signature);
        Assert.Equal("void setAdmin(boolean isAdmin)", Member(file, "setAdmin").Signature);
        Assert.Single(file.Members, m => m.Name == "getId");
        Assert.DoesNotContain(file.Members, m => m.Name == "setId");
        Assert.DoesNotContain(file.Members, m => m.Name == "getCount");
        var getter = Member(file, "getName");
        Assert.True(IsGenerated(getter));
        Assert.Equal("public generated", getter.Modifiers);
        Assert.Equal("Getter", getter.Attributes);
        Assert.Equal(5, getter.StartLine);
        Assert.Contains("name", getter.DocSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutTheLombokImportNothingIsGenerated()
    {
        var file = await IndexAsync("@Getter class User { private String name; }");

        Assert.DoesNotContain(file.Members, m => m.Name == "getName");
    }

    [Fact]
    public async Task AFullyQualifiedLombokAnnotationNeedsNoImport()
    {
        var file = await IndexAsync("@lombok.Getter class User { private String name; }");

        Assert.True(IsGenerated(Member(file, "getName")));
    }

    [Fact]
    public async Task SpringsValueAnnotationIsNotLombok()
    {
        var file = await IndexAsync("""
            import org.springframework.beans.factory.annotation.Value;
            class Config {
                @Value("${port}") private int port;
            }
            """);

        Assert.DoesNotContain(file.Members, IsGenerated);
    }

    [Fact]
    public async Task AnExplicitMemberWinsOverAGeneratedOne()
    {
        var file = await IndexAsync("""
            import lombok.Getter;
            @Getter class User {
                private String name;
                public String getName() { return name.trim(); }
            }
            """);

        Assert.False(IsGenerated(Member(file, "getName")));
    }

    [Fact]
    public async Task AccessLevelNoneSkipsAndOtherLevelsSetTheVisibility()
    {
        var file = await IndexAsync("""
            import lombok.*;
            @Getter class User {
                @Getter(AccessLevel.NONE) private String secretHash;
                @Getter(AccessLevel.PROTECTED) private String email;
                private String name;
            }
            """);

        Assert.DoesNotContain(file.Members, m => m.Name == "getSecretHash");
        Assert.Equal("protected generated", Member(file, "getEmail").Modifiers);
        Assert.Equal("public generated", Member(file, "getName").Modifiers);
    }

    [Fact]
    public async Task FluentAccessorsUseTheBareNameAndPrefixesAreStripped()
    {
        var file = await IndexAsync("""
            import lombok.Getter;
            import lombok.Setter;
            import lombok.experimental.Accessors;
            @Getter @Setter @Accessors(fluent = true, prefix = "m")
            class Point {
                private int mX;
                private int other;
            }
            """);

        var accessors = file.Members.Where(m => m.Name == "x").ToList();
        Assert.Equal(2, accessors.Count);
        Assert.Contains(accessors, m => m.Signature == "int x()");
        Assert.Contains(accessors, m => m.Signature == "Point x(int mX)");
        Assert.DoesNotContain(file.Members, m => m.Name is "other" && IsGenerated(m));
    }

    [Fact]
    public async Task DataGivesAccessorsTheRequiredConstructorAndObjectMethods()
    {
        var file = await IndexAsync("""
            import lombok.Data;
            import lombok.NonNull;
            @Data class Order {
                private final String id;
                @NonNull private String owner;
                private int qty;
            }
            """);

        var constructor = Assert.Single(file.Members, m => m.Kind == CodeMemberKind.Constructor);
        Assert.Equal("Order(String id, String owner)", constructor.Signature);
        Assert.True(IsGenerated(Member(file, "equals")));
        Assert.True(IsGenerated(Member(file, "hashCode")));
        Assert.True(IsGenerated(Member(file, "toString")));
        Assert.True(IsGenerated(Member(file, "setQty")));
        Assert.DoesNotContain(file.Members, m => m.Name == "setId");
    }

    [Fact]
    public async Task ValueGivesGettersAndTheAllArgumentsConstructor()
    {
        var file = await IndexAsync("""
            import lombok.Value;
            @Value class Money {
                String currency;
                long cents;
            }
            """);

        Assert.Equal("Money(String currency, long cents)", Assert.Single(file.Members, m => m.Kind == CodeMemberKind.Constructor).Signature);
        Assert.True(IsGenerated(Member(file, "getCurrency")));
        Assert.DoesNotContain(file.Members, m => m.Name == "setCurrency");
    }

    [Fact]
    public async Task ARequiredArgumentsConstructorWithAStaticNameIsAFactory()
    {
        var file = await IndexAsync("""
            import lombok.RequiredArgsConstructor;
            @RequiredArgsConstructor(staticName = "of")
            class Pair { private final String left; private final String right; }
            """);

        Assert.Equal("static Pair of(String left, String right)", Member(file, "of").Signature);
        Assert.Equal("public static generated", Member(file, "of").Modifiers);
        Assert.Equal("private generated", Assert.Single(file.Members, m => m.Kind == CodeMemberKind.Constructor).Modifiers);
    }

    [Fact]
    public async Task RequiredArgumentsConstructorShowsConstructorInjection()
    {
        var file = await IndexAsync("""
            import lombok.RequiredArgsConstructor;
            @RequiredArgsConstructor
            class OrderController { private final OrderService service; private final Clock clock; }
            """);

        Assert.Equal("OrderController(OrderService service, Clock clock)", Assert.Single(file.Members, m => m.Kind == CodeMemberKind.Constructor).Signature);
    }

    [Fact]
    public async Task BuilderAddsAFactoryAndANestedBuilderType()
    {
        var file = await IndexAsync("""
            package com.acme;
            import lombok.Builder;
            @Builder(toBuilder = true)
            public class Order {
                private String id;
                private int qty;
            }
            """);

        Assert.Equal("static OrderBuilder builder()", Member(file, "Order", "builder").Signature);
        Assert.True(IsGenerated(Member(file, "Order", "toBuilder")));
        var builder = Type(file, "OrderBuilder");
        Assert.Equal("com.acme.Order.OrderBuilder", builder.FullName);
        Assert.Contains("generated", builder.Modifiers!.Split(' '));
        Assert.Equal("OrderBuilder id(String id)", Member(file, "OrderBuilder", "id").Signature);
        Assert.Equal("Order build()", Member(file, "OrderBuilder", "build").Signature);
        Assert.Equal(file.Types.Count - 1, TypeIndex(file, "OrderBuilder"));
    }

    [Fact]
    public async Task BuilderNamesFollowTheAnnotationArguments()
    {
        var file = await IndexAsync("""
            import lombok.Builder;
            @Builder(builderClassName = "Maker", builderMethodName = "make", buildMethodName = "done")
            class Car { private String model; }
            """);

        Assert.Equal("static Maker make()", Member(file, "make").Signature);
        Assert.Equal("Car done()", Member(file, "Maker", "done").Signature);
    }

    [Fact]
    public async Task WithGivesACopyMethod()
    {
        var file = await IndexAsync("import lombok.With;\nclass Point { @With private final int x; }");

        Assert.Equal("Point withX(int x)", Member(file, "withX").Signature);
    }

    [Fact]
    public async Task ALoggerAnnotationGivesLogAReceiverType()
    {
        var file = await IndexAsync("""
            import lombok.extern.slf4j.Slf4j;
            import lombok.extern.slf4j.*;
            @lombok.extern.slf4j.Slf4j
            class Worker { void run() { log.info("start"); } }
            """);

        Assert.Equal("Logger", Call(file, "info").ReceiverType);
        Assert.True(IsGenerated(Member(file, "log")));
    }

    [Fact]
    public async Task ARecordGetsAccessorsAndTheCanonicalConstructor()
    {
        var file = await IndexAsync("record Point(int x, int y) { public int x() { return x; } }");

        Assert.False(IsGenerated(Member(file, "x")));
        Assert.Equal("int y()", Member(file, "y").Signature);
        Assert.True(IsGenerated(Member(file, "y")));
        var constructor = Assert.Single(file.Members, m => m.Kind == CodeMemberKind.Constructor);
        Assert.Equal("Point(int x, int y)", constructor.Signature);
        Assert.True(IsGenerated(constructor));
        Assert.Null(constructor.Attributes);
    }

    [Fact]
    public async Task AnEnumGetsValuesAndValueOf()
    {
        var file = await IndexAsync("enum Color { RED }");

        Assert.Equal("static Color[] values()", Member(file, "values").Signature);
        Assert.Equal("static Color valueOf(String name)", Member(file, "valueOf").Signature);
        Assert.Equal("public static generated", Member(file, "valueOf").Modifiers);
    }

    [Fact]
    public async Task GeneratedMembersCarryNoBodyWords()
    {
        var file = await IndexAsync("""
            import lombok.Getter;
            @Getter class Cache {
                private final Map<String, String> entries = loadEverythingFromDisk();
                public void refresh() { entries.clear(); }
            }
            """);

        Assert.Null(Member(file, "getEntries").Terms);
        Assert.NotNull(Member(file, "refresh").Terms);
    }

    [Fact]
    public void ImportsAreReadForLombokNamesOnly()
    {
        var imports = JavaGeneratedMembers.ReadImports(["import lombok.Getter", "import static lombok.Lombok.sneakyThrow", "import java.util.List"]);

        Assert.True(imports.Has("Getter"));
        Assert.False(imports.Has("List"));
        Assert.False(imports.Has("sneakyThrow"));
        Assert.True(JavaGeneratedMembers.ReadImports(["import lombok.*"]).Has("Builder"));
        Assert.True(JavaGeneratedMembers.ReadImports([]).IsEmpty);
    }

    [Theory]
    [InlineData("Slf4j", "Logger")]
    [InlineData("Log4j2", "Logger")]
    [InlineData("CommonsLog", "Log")]
    [InlineData("Flogger", "FluentLogger")]
    public void TheLoggerTypeFollowsTheAnnotation(string annotation, string expected)
    {
        var imports = JavaGeneratedMembers.ReadImports(["import lombok.extern.slf4j." + annotation]);

        Assert.Equal(expected, JavaGeneratedMembers.LogFieldType([annotation], imports));
    }
}
