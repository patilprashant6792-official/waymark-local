using Waymark.Core.Code;
using Waymark.Languages.Java;

namespace Waymark.Tests.Code;

/// <summary>Phase J1: one test per classification rule, and one per neighbouring pair to prove the order.</summary>
public sealed class JavaFileClassifierTests
{
    private const string Source = "src/main/java/com/acme/A.java";

    private static CodeTypeEntry TypeWith(string? attributes = null, string? bases = null, CodeTypeKind kind = CodeTypeKind.Class) =>
        new(kind, "A", "com.acme.A", "com.acme", bases, "public", attributes, null, 1, 10);

    private static CodeMemberEntry MemberWith(string name, string signature, string? attributes = null, CodeMemberKind kind = CodeMemberKind.Method) =>
        new(0, kind, name, signature, null, "public", attributes, null, 2, 3);

    private static string Classify(string path, IReadOnlyList<CodeTypeEntry>? types = null, IReadOnlyList<CodeMemberEntry>? members = null) =>
        JavaFileClassifier.Classify(path, [], types ?? [TypeWith()], members ?? []);

    [Theory]
    [InlineData("target/generated-sources/annotations/com/acme/A_.java")]
    [InlineData("svc/target/generated-test-sources/x/B.java")]
    [InlineData("app/build/generated/source/proto/main/java/C.java")]
    public void GeneratedOutputIsGenerated(string path) => Assert.Equal(CodeFileClassification.Generated, Classify(path));

    [Theory]
    [InlineData("src/test/java/com/acme/Helper.java")]
    [InlineData("src/it/java/com/acme/Helper.java")]
    [InlineData("src/integrationTest/java/Helper.java")]
    [InlineData("src/androidTest/java/Helper.java")]
    [InlineData("src/functionalTest/java/Helper.java")]
    [InlineData("src/main/java/com/acme/OrderTest.java")]
    [InlineData("src/main/java/com/acme/OrderTests.java")]
    [InlineData("src/main/java/com/acme/OrderIT.java")]
    [InlineData("src/main/java/com/acme/Order2IT.java")]
    [InlineData("src/main/java/com/acme/OrderITCase.java")]
    [InlineData("src/main/java/com/acme/OrderTestCase.java")]
    public void TestPathsAndNamesAreTests(string path) => Assert.Equal(CodeFileClassification.Tests, Classify(path));

    [Theory]
    [InlineData("COMMIT.java")]
    [InlineData("Contest.java")]
    [InlineData("src/main/java/Audit.java")]
    public void NamesThatOnlyLookLikeTestsAreNot(string path) => Assert.NotEqual(CodeFileClassification.Tests, Classify(path));

    [Theory]
    [InlineData("Test")]
    [InlineData("org.junit.jupiter.api.Test")]
    [InlineData("ParameterizedTest")]
    [InlineData("RepeatedTest")]
    [InlineData("TestFactory")]
    [InlineData("TestTemplate")]
    public void ATestAnnotationMakesTests(string annotation) =>
        Assert.Equal(CodeFileClassification.Tests, Classify(Source, members: [MemberWith("works", "void works()", annotation)]));

    [Fact]
    public void ToolAnnotationsAreTools() =>
        Assert.Equal(CodeFileClassification.Tools, Classify(Source, members: [MemberWith("weather", "String weather()", "Tool(description = \"x\")")]));

    [Theory]
    [InlineData("SpringBootApplication", null)]
    [InlineData("QuarkusMain", null)]
    [InlineData(null, "static void main(String[] args)")]
    public void EntryPointsAreEntryPoints(string? typeAnnotation, string? mainSignature)
    {
        var members = mainSignature is null ? [] : new[] { MemberWith("main", mainSignature) };
        Assert.Equal(CodeFileClassification.EntryPoint, Classify(Source, [TypeWith(typeAnnotation)], members));
    }

    [Theory]
    [InlineData("Configuration", null, null)]
    [InlineData("AutoConfiguration", null, null)]
    [InlineData("TestConfiguration", null, null)]
    [InlineData("Factory", null, null)]
    [InlineData("Module", null, null)]
    [InlineData(null, "AbstractModule", null)]
    [InlineData(null, null, "Bean")]
    [InlineData(null, null, "Provides")]
    [InlineData(null, null, "Produces")]
    public void WiringIsDependencyInjection(string? typeAnnotation, string? bases, string? memberAnnotation)
    {
        var members = memberAnnotation is null ? [] : new[] { MemberWith("clock", "Clock clock()", memberAnnotation) };
        Assert.Equal(CodeFileClassification.DependencyInjection, Classify(Source, [TypeWith(typeAnnotation, bases)], members));
    }

    [Theory]
    [InlineData("RestController", null)]
    [InlineData("Controller", null)]
    [InlineData("ControllerAdvice", null)]
    [InlineData("Path(\"/orders\")", null)]
    [InlineData("WebServlet", null)]
    [InlineData("GrpcService", null)]
    [InlineData(null, "HttpServlet")]
    [InlineData(null, "OrdersGrpc.OrdersImplBase")]
    public void ControllersAreControllers(string? typeAnnotation, string? bases) =>
        Assert.Equal(CodeFileClassification.Controller, Classify(Source, [TypeWith(typeAnnotation, bases)]));

    [Theory]
    [InlineData("Entity")]
    [InlineData("jakarta.persistence.Table(name = \"orders\")")]
    [InlineData("MappedSuperclass")]
    [InlineData("Embeddable")]
    [InlineData("Document")]
    [InlineData("Node")]
    public void PersistedTypesAreEntities(string annotation) =>
        Assert.Equal(CodeFileClassification.Entity, Classify(Source, [TypeWith(annotation)]));

    [Fact]
    public void ConfigurationPropertiesAndModuleInfoAreConfiguration()
    {
        Assert.Equal(CodeFileClassification.Configuration, Classify(Source, [TypeWith("ConfigurationProperties(prefix = \"app\")")]));
        Assert.Equal(CodeFileClassification.Configuration, Classify(Source, [TypeWith("ConfigMapping")]));
        Assert.Equal(CodeFileClassification.Configuration, Classify("src/main/java/module-info.java", [TypeWith(kind: CodeTypeKind.Namespace)]));
    }

    [Fact]
    public void OnlyInterfacesAreInterfaces() =>
        Assert.Equal(CodeFileClassification.Interfaces, Classify(Source, [TypeWith(kind: CodeTypeKind.Interface)]));

    [Fact]
    public void AnythingElseIsSource()
    {
        Assert.Equal(CodeFileClassification.Source, Classify(Source));
        Assert.Equal(CodeFileClassification.Source, Classify(Source, []));
    }

    [Fact]
    public void GeneratedWinsOverTests() =>
        Assert.Equal(CodeFileClassification.Generated, Classify("target/generated-test-sources/x/OrderTest.java"));

    [Fact]
    public void TestsWinOverTools() =>
        Assert.Equal(CodeFileClassification.Tests, Classify("src/test/java/A.java", members: [MemberWith("t", "void t()", "Tool")]));

    [Fact]
    public void ToolsWinOverEntryPoints() =>
        Assert.Equal(CodeFileClassification.Tools, Classify(Source, [TypeWith("SpringBootApplication")], [MemberWith("t", "void t()", "McpTool")]));

    [Fact]
    public void EntryPointsWinOverDependencyInjection() =>
        Assert.Equal(CodeFileClassification.EntryPoint, Classify(Source, [TypeWith("SpringBootApplication")], [MemberWith("clock", "Clock clock()", "Bean")]));

    [Fact]
    public void DependencyInjectionWinsOverControllers() =>
        Assert.Equal(CodeFileClassification.DependencyInjection, Classify(Source, [TypeWith("RestController")], [MemberWith("clock", "Clock clock()", "Bean")]));

    [Fact]
    public void ControllersWinOverEntities() =>
        Assert.Equal(CodeFileClassification.Controller, Classify(Source, [TypeWith("Controller\nEntity")]));

    [Fact]
    public void EntitiesWinOverConfiguration() =>
        Assert.Equal(CodeFileClassification.Entity, Classify(Source, [TypeWith("Entity\nConfigurationProperties")]));

    [Fact]
    public void ConfigurationWinsOverInterfaces() =>
        Assert.Equal(CodeFileClassification.Configuration, Classify(Source, [TypeWith("ConfigMapping", kind: CodeTypeKind.Interface)]));

    [Fact]
    public void InterfacesWinOverSource() =>
        Assert.Equal(CodeFileClassification.Interfaces, Classify(Source, [TypeWith(kind: CodeTypeKind.Interface), TypeWith(kind: CodeTypeKind.Interface)]));

    [Theory]
    [InlineData("Bean\nPrimary", true)]
    [InlineData("org.springframework.context.annotation.Bean(name = \"x\")", true)]
    [InlineData("Beans", false)]
    [InlineData(null, false)]
    public void HasAnnotationComparesTheLastNameSegment(string? attributes, bool expected) =>
        Assert.Equal(expected, JavaFileClassifier.HasAnnotation(attributes, "Bean"));
}
