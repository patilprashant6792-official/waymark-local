using Waymark.Core.Code;
using static Waymark.Tests.Code.JavaTestSupport;

namespace Waymark.Tests.Code;

/// <summary>Phase J1: methods, constructors, fields, enum constants, annotation elements, annotations, Javadoc and visibility.</summary>
public sealed class JavaExtractorMembersTests
{
    [Fact]
    public async Task AMethodSignatureKeepsTypeParametersVarargsAndThrows()
    {
        var file = await IndexAsync("""
            class Loader {
                public <T> List<T> load(String key, Object... args) throws IOException, SQLException {
                    return null;
                }
            }
            """);

        var load = Member(file, "load");
        Assert.Equal(CodeMemberKind.Method, load.Kind);
        Assert.Equal("<T> List<T> load(String key, Object... args) throws IOException, SQLException", load.Signature);
        Assert.Equal("List<T>", load.ReturnType);
        Assert.Equal("public", load.Modifiers);
        Assert.Equal((2, 4), (load.StartLine, load.EndLine));
    }

    [Fact]
    public async Task AConstructorIsNamedAfterItsClass()
    {
        var file = await IndexAsync("public class Order { public Order(int id) throws Invalid { } }");

        var constructor = Assert.Single(file.Members, m => m.Kind == CodeMemberKind.Constructor);
        Assert.Equal("Order", constructor.Name);
        Assert.Equal("Order(int id) throws Invalid", constructor.Signature);
        Assert.Null(constructor.ReturnType);
    }

    [Fact]
    public async Task ACompactConstructorTakesTheRecordComponentsAndStopsTheGeneratedOne()
    {
        var file = await IndexAsync("""
            record Range(int low, int high) {
                Range {
                    if (low > high) throw new IllegalArgumentException();
                }
            }
            """);

        var constructor = Assert.Single(file.Members, m => m.Kind == CodeMemberKind.Constructor);
        Assert.Equal("Range(int low, int high)", constructor.Signature);
        Assert.False(IsGenerated(constructor));
        Assert.True(IsGenerated(Member(file, "low")));
    }

    [Fact]
    public async Task EveryDeclaratorIsItsOwnField()
    {
        var file = await IndexAsync("class Grid { int a, b[] = {1}, c; }");

        Assert.Equal(["a", "b", "c"], file.Members.Where(m => m.Kind == CodeMemberKind.Field).Select(m => m.Name));
        Assert.Equal("int b[]", Member(file, "b").Signature);
        Assert.Equal("int[]", Member(file, "b").ReturnType);
        Assert.Equal("int a", Member(file, "a").Signature);
    }

    [Fact]
    public async Task AShortLiteralValueIsShownAndALongOneIsNot()
    {
        var file = await IndexAsync("class Limits { static final int MAX = 10; static final String NAME = compute(); }");

        Assert.Equal("int MAX = 10", Member(file, "MAX").Signature);
        Assert.Equal("String NAME", Member(file, "NAME").Signature);
        Assert.Equal("Limits", Call(file, "compute").CallerType);
        Assert.Null(Call(file, "compute").CallerMember);
    }

    [Fact]
    public async Task AnInterfaceConstantIsPublicStaticFinal()
    {
        var file = await IndexAsync("interface Limits { int MAX = 10; }");

        var max = Member(file, "MAX");
        Assert.Equal(CodeMemberKind.Field, max.Kind);
        Assert.Equal("public static final", max.Modifiers);
    }

    [Fact]
    public async Task AnEnumConstantKeepsItsArgumentsAndItsBodyStaysInside()
    {
        var file = await IndexAsync("""
            enum Op {
                PLUS("+") {
                    int apply(int a, int b) { return add(a, b); }
                };
                Op(String symbol) { }
                abstract int apply(int a, int b);
            }
            """);

        var plus = Member(file, "PLUS");
        Assert.Equal("PLUS(\"+\")", plus.Signature);
        Assert.Equal(CodeMemberKind.Method, Assert.Single(file.Members, m => m.Name == "apply").Kind);
        Assert.Equal("PLUS", Call(file, "add").CallerMember);
    }

    [Fact]
    public async Task AnnotationsAreAttributesAndNotPartOfTheSignature()
    {
        var file = await IndexAsync("""
            class Api {
                @GetMapping("/orders")
                @Transactional
                public String list() { return ""; }
            }
            """);

        var list = Member(file, "list");
        Assert.Equal("GetMapping(\"/orders\")\nTransactional", list.Attributes);
        Assert.Equal("String list()", list.Signature);
        Assert.Equal((2, 4), (list.StartLine, list.EndLine));
    }

    [Fact]
    public async Task TheJavadocFirstSentenceIsTheSummary()
    {
        var file = await IndexAsync("""
            class Service {
                /**
                 * Places the {@link Order} for {@code user}. Then more.
                 * @param user who orders
                 */
                void place(String user) {}
            }
            """);

        Assert.Equal("Places the Order for user.", Member(file, "place").DocSummary);
    }

    [Fact]
    public async Task VisibilityIsStoredAsWrittenAndInterfaceMembersAreImplicitlyPublic()
    {
        var file = await IndexAsync("""
            class Handler { void handle() {} protected void hook() {} }
            interface Port { void send(); private void helper() {} default void ping() {} }
            """);

        Assert.Null(Member(file, "handle").Modifiers);
        Assert.Equal("protected", Member(file, "hook").Modifiers);
        Assert.Equal("public", Member(file, "send").Modifiers);
        Assert.Equal("private", Member(file, "helper").Modifiers);
        Assert.Equal("public default", Member(file, "ping").Modifiers);
    }

    [Fact]
    public async Task AnArrayReturnTypeKeepsItsDimensions()
    {
        var file = await IndexAsync("class Legacy { int values()[] { return null; } }");

        Assert.Equal("int values()[]", Member(file, "values").Signature);
    }
}
