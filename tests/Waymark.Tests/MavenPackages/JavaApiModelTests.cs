using Microsoft.Extensions.Configuration;
using Waymark.Core.NuGetIndex;
using Waymark.Modules.NuGet.Indexing;
using Waymark.Modules.NuGet.Maven;
using Waymark.Tests.Code;
using static Waymark.Tests.MavenPackages.ClassFileBuilder;

namespace Waymark.Tests.MavenPackages;

/// <summary>The API both sources feed: visibility, shaded and internal packages, and the same names from sources and from class files.</summary>
public sealed class JavaApiModelTests
{
    [Fact]
    public async Task OnlyPublicAndProtectedApiFromSources()
    {
        var file = await JavaTestSupport.IndexAsync("""
            package org.x;
            /** Says hello. */
            public class Greeter {
                public Greeter(String name) {}
                public String greet(int times) { return ""; }
                protected void hook() {}
                void packagePrivate() {}
                private void secret() {}
                public static final int MAX = 3;
                private int hidden;
                public static class Nested { public void run() {} }
                private static class Hidden { public void run() {} }
            }
            class NotPublic {}
            """, "org/x/Greeter.java");

        var types = JavaApiModel.FromSources([file], null);

        var greeter = Assert.Single(types, t => t.Name == "Greeter");
        Assert.Equal(("org.x", "class", "Says hello."), (greeter.Package, greeter.Kind, greeter.Doc));
        Assert.Equal(["Greeter", "MAX", "greet", "hook"], greeter.Members.Select(m => m.Name).Order(StringComparer.Ordinal));
        Assert.Contains(types, t => t.Name == "Greeter.Nested");
        Assert.DoesNotContain(types, t => t.Name.Contains("Hidden", StringComparison.Ordinal) || t.Name == "NotPublic");
        Assert.False(greeter.Internal);
    }

    [Fact]
    public async Task ShadedPackagesAreLeftOutAndInternalOnesMarked()
    {
        var shaded = await JavaTestSupport.IndexAsync("package org.x.shaded.guava;\npublic class Lists {}", "org/x/shaded/guava/Lists.java");
        var internalOne = await JavaTestSupport.IndexAsync("package org.x.internal;\npublic class Engine {}", "org/x/internal/Engine.java");
        var notExported = await JavaTestSupport.IndexAsync("package org.x.spi;\npublic class Hook {}", "org/x/spi/Hook.java");
        var exported = await JavaTestSupport.IndexAsync("package org.x.api;\npublic class Client {}", "org/x/api/Client.java");

        var types = JavaApiModel.FromSources([shaded, internalOne, notExported, exported], new HashSet<string> { "org.x.api", "org.x.internal" });

        Assert.DoesNotContain(types, t => t.Name == "Lists");
        Assert.True(types.Single(t => t.Name == "Engine").Internal);
        Assert.True(types.Single(t => t.Name == "Hook").Internal);
        Assert.False(types.Single(t => t.Name == "Client").Internal);
    }

    [Fact]
    public void ModuleExportsAreRead()
    {
        var exports = JavaApiModel.ReadExports("""
            module org.x {
                exports org.x.api;
                // exports org.x.commented;
                exports org.x.friends to org.y;
                exports org.x.more;
            }
            """);

        Assert.Equal(["org.x.api", "org.x.more"], exports.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task SourcesAndClassesOfTheSameClassGiveTheSameNames()
    {
        var source = await JavaTestSupport.IndexAsync("""
            package org.x;
            public class Greeter {
                public Greeter(String name) {}
                public String greet(int times) { return ""; }
                public static final int MAX = 3;
            }
            """, "org/x/Greeter.java");
        var b = new ClassFileBuilder("org/x/Greeter");
        b.Method("<init>", "(Ljava/lang/String;)V", Public, b.MethodParameters("name"))
            .Method("greet", "(I)Ljava/lang/String;", Public, b.MethodParameters("times"))
            .Field("MAX", "I", Public | Static | Final, b.ConstantValue(b.Integer(3)));
        var compiled = ClassFileReader.Read(b.Build())!;

        var fromSources = Assert.Single(JavaApiModel.FromSources([source], null));
        var fromClasses = Assert.Single(JavaApiModel.FromClasses([compiled]));

        Assert.Equal((fromSources.FullName, fromSources.Kind), (fromClasses.FullName, fromClasses.Kind));
        Assert.Equal(
            fromSources.Members.Select(m => (m.Kind, m.Name)).Order(),
            fromClasses.Members.Select(m => (m.Kind, m.Name)).Order());
        Assert.Contains(fromClasses.Members, m => m.Signature == "public String greet(int times)");
        Assert.Contains(fromClasses.Members, m => m.Signature == "public static final int MAX = 3");
    }

    [Fact]
    public void ClassesGetKindsHeadersAndFallbackParameterNames()
    {
        var generic = new ClassFileBuilder("org/x/Box", Public | Final | Super);
        generic.Attribute(generic.Signature("<T::Ljava/lang/Comparable<TT;>;>Ljava/lang/Object;Ljava/lang/Iterable<TT;>;"))
            .Method("put", "(Ljava/lang/Object;)V", Public, generic.Signature("(TT;)V"))
            .Method("<init>", "()V", Private);
        var sealedShape = new ClassFileBuilder("org/x/Shape", Public | Interface | Abstract);
        sealedShape.Attribute(sealedShape.PermittedSubclasses("org/x/Circle")).Method("area", "()D", Public | Abstract).Method("unit", "()Ljava/lang/String;", Public);
        var color = new ClassFileBuilder("org/x/Color", Public | Final | Super | EnumFlag, "java/lang/Enum");
        color.Field("RED", "Lorg/x/Color;", Public | Static | Final | EnumFlag);
        var outer = new ClassFileBuilder("org/x/Outer");
        var inner = new ClassFileBuilder("org/x/Outer$Inner");
        inner.Attribute(inner.InnerClasses(("org/x/Outer$Inner", "org/x/Outer", "Inner", Public | Static)));
        var hiddenOuter = new ClassFileBuilder("org/x/Secret", Super);
        var hiddenInner = new ClassFileBuilder("org/x/Secret$Inner");
        hiddenInner.Attribute(hiddenInner.InnerClasses(("org/x/Secret$Inner", "org/x/Secret", "Inner", Public | Static)));
        var shaded = new ClassFileBuilder("org/x/shaded/Util");
        var models = new[] { generic, sealedShape, color, outer, inner, hiddenOuter, hiddenInner, shaded }.Select(m => ClassFileReader.Read(m.Build())!).ToList();

        var types = JavaApiModel.FromClasses(models);

        var box = types.Single(t => t.Name == "Box");
        Assert.Equal("public final class org.x.Box<T extends Comparable<T>> : Iterable<T>", box.Header);
        Assert.Equal("public void put(T arg0)", Assert.Single(box.Members).Signature);
        var shape = types.Single(t => t.Name == "Shape");
        Assert.StartsWith("public sealed interface", shape.Header, StringComparison.Ordinal);
        Assert.Contains(shape.Members, m => m.Signature == "default String unit()");
        Assert.Equal("constant", Assert.Single(types.Single(t => t.Name == "Color").Members).Kind);
        Assert.Contains(types, t => t.FullName == "org.x.Outer.Inner");
        Assert.DoesNotContain(types, t => t.FullName.StartsWith("org.x.Secret", StringComparison.Ordinal));
        Assert.DoesNotContain(types, t => t.Package.Contains("shaded", StringComparison.Ordinal));
    }
}

/// <summary>Index entries of a Java library: deterministic ids, the source line, method groups, and internal types ranked last.</summary>
public sealed class MavenSymbolFactoryTests
{
    private static readonly NuGetPackageKey Key = new("org.x:lib", "1.0", PackageEcosystems.MavenTarget);

    private static readonly IReadOnlyList<JavaApiType> Types =
    [
        new("org.x", "Client", "org.x.Client", "class", "public class org.x.Client", null, "Talks to the server.", false, false,
        [
            new(JavaApiModel.Constructor, "Client", "public Client(String url)", null, false),
            new(JavaApiModel.Method, "send", "public void send(String body)", "Sends it.", false),
            new(JavaApiModel.Method, "send", "public void send(byte[] body)", null, false),
            new(JavaApiModel.Field, "TIMEOUT", "public static final int TIMEOUT = 5", null, true),
        ]),
        new("org.x.internal", "Engine", "org.x.internal.Engine", "class", "public class org.x.internal.Engine", null, null, false, true,
        [
            new(JavaApiModel.Method, "start", "public void start()", null, false),
        ]),
        new("org.x", "Mode", "org.x.Mode", "enum", "public enum org.x.Mode", null, null, false, false,
        [
            new(JavaApiModel.Constant, "FAST", "FAST", null, true),
        ]),
    ];

    private static MavenSymbolFactory Factory() => new(NuGetIndexOptions.FromConfiguration(new ConfigurationBuilder().Build()));

    [Fact]
    public void TheSameInputGivesTheSameIds()
    {
        var first = Factory().Build(Key, Types, "sources").Symbols.Select(s => s.Sid).ToList();
        var second = Factory().Build(Key, Types.Reverse().ToList(), "sources").Symbols.Select(s => s.Sid).ToList();

        Assert.Equal(first.Order(StringComparer.Ordinal), second.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TypesAndMethodGroups()
    {
        var build = Factory().Build(Key, Types, "sources");

        var client = build.Symbols.Single(s => s.FullName == "org.x.Client");
        var send = build.Symbols.Single(s => s.FullName == "org.x.Client.send");
        Assert.Equal(NuGetSymbolKind.MethodGroup, send.Kind);
        Assert.Equal("Client", send.DeclaringType);
        Assert.Contains("public void send(byte[] body)", send.SignatureSection, StringComparison.Ordinal);
        Assert.StartsWith(MavenSymbolFactory.FromSourcesLine, client.SignatureSection, StringComparison.Ordinal);
        Assert.Contains("public Client(String url)", client.SignatureSection, StringComparison.Ordinal);
        Assert.Contains("TIMEOUT", client.PropertiesSection, StringComparison.Ordinal);
        Assert.Equal("FAST", build.Symbols.Single(s => s.FullName == "org.x.Mode").DataSection);
        Assert.Equal(2, build.TypesPerNamespace["org.x"]);
    }

    [Fact]
    public void ClassFilesSayTheyHaveNoDocs() =>
        Assert.StartsWith(MavenSymbolFactory.FromClassesLine, Factory().Build(Key, Types, "classes").Symbols.First(s => s.Kind != NuGetSymbolKind.MethodGroup).SignatureSection, StringComparison.Ordinal);

    [Fact]
    public void InternalTypesRankLastAndSaySo()
    {
        var build = Factory().Build(Key, Types, "sources");

        var engine = build.Symbols.Single(s => s.FullName == "org.x.internal.Engine");
        var client = build.Symbols.Single(s => s.FullName == "org.x.Client");
        Assert.True(engine.Prominence < client.Prominence / 3);
        Assert.Contains("internal", engine.Card, StringComparison.Ordinal);
    }
}
