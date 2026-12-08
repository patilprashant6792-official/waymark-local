using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Languages.Java;
using Waymark.Modules.Code.Rewriting;
using Waymark.Modules.Files;
using Waymark.Modules.Files.Replace;
using Waymark.Tests.Code;

namespace Waymark.Tests.Replace;

/// <summary>file_replace with mode 'java': identifiers only, never strings, text blocks or comments, and only in .java files.</summary>
public sealed class JavaReplaceTests : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly TempWorkspace _workspace = new();
    private readonly RecordingEventBus _events = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task AClassRenameLeavesStringsTextBlocksAndCommentsAlone()
    {
        const string source = """"
            package com.acme;

            import com.acme.model.Order;

            /** Makes an {@link Order}. */
            @OrderMarker
            public class OrderFactory {
                // Order in a comment
                private final String label = "Order";
                private final String block = """
                    Order in a text block
                    """;
                public Order make(Order template) {
                    java.util.function.Supplier<Order> s = Order::new;
                    return new Order(template);
                }
            }
            """";
        WriteText("src/main/java/com/acme/OrderFactory.java", source);
        WriteText("src/main/resources/orders.txt", "Order\n");
        var service = CreateService();
        var request = Glob("Order", "Invoice");

        var preview = await service.PreviewAsync(request, _ct);
        var result = await service.ApplyAsync(request, preview.PlanId!, preview.MatchCount, [], _ct);
        var text = ReadText("src/main/java/com/acme/OrderFactory.java");

        Assert.True(result.Applied, result.Refusal);
        Assert.Equal(6, preview.MatchCount);
        Assert.Equal(1, preview.Summary.NotJava);
        Assert.Contains("import com.acme.model.Invoice;", text, StringComparison.Ordinal);
        Assert.Contains("public Invoice make(Invoice template)", text, StringComparison.Ordinal);
        Assert.Contains("Supplier<Invoice> s = Invoice::new;", text, StringComparison.Ordinal);
        Assert.Contains("return new Invoice(template);", text, StringComparison.Ordinal);
        Assert.Contains("/** Makes an {@link Order}. */", text, StringComparison.Ordinal);
        Assert.Contains("// Order in a comment", text, StringComparison.Ordinal);
        Assert.Contains("= \"Order\";", text, StringComparison.Ordinal);
        Assert.Contains("Order in a text block", text, StringComparison.Ordinal);
        Assert.Contains("@OrderMarker", text, StringComparison.Ordinal);
        Assert.Contains("class OrderFactory", text, StringComparison.Ordinal);
        Assert.Equal("Order\n", ReadText("src/main/resources/orders.txt"));
    }

    [Fact]
    public async Task ANameInsideAnotherIdentifierIsNotMatched()
    {
        WriteText("A.java", "class A { int id; int idCount; int myId; void f() { id = idCount + myId; } }\n");
        var service = CreateService();

        var preview = await service.PreviewAsync(Glob("id", "key"), _ct);
        await service.ApplyAsync(Glob("id", "key"), preview.PlanId!, preview.MatchCount, [], _ct);

        Assert.Equal(2, preview.MatchCount);
        Assert.Equal("class A { int key; int idCount; int myId; void f() { key = idCount + myId; } }\n", ReadText("A.java"));
    }

    [Fact]
    public async Task AFileWithTextOtherThanAsciiIsEditedAtTheRightPlaces()
    {
        const string source = "/* Grüße, 日本語, 😀 */\nclass Größe { String s = \"ä😀\"; Größe next; Größe copy() { return next; } }\n";
        WriteText("src/Größe.java", source);
        var service = CreateService();

        var preview = await service.PreviewAsync(Glob("Größe", "Size"), _ct);
        await service.ApplyAsync(Glob("Größe", "Size"), preview.PlanId!, preview.MatchCount, [], _ct);

        Assert.Equal(3, preview.MatchCount);
        Assert.Equal("/* Grüße, 日本語, 😀 */\nclass Size { String s = \"ä😀\"; Size next; Size copy() { return next; } }\n", ReadText("src/Größe.java"));
    }

    [Fact]
    public async Task ANonJavaFileNamedExplicitlyIsLeftOut()
    {
        WriteText("notes.md", "Order\n");
        var service = CreateService();

        var preview = await service.PreviewAsync(new ReplaceRequest("test", "Order", "Invoice", null, ["notes.md"], ReplaceMode.Java), _ct);

        Assert.Equal(0, preview.MatchCount);
        Assert.Null(preview.PlanId);
        Assert.Equal(1, preview.Summary.NotJava);
        Assert.Equal("Order\n", ReadText("notes.md"));
    }

    [Theory]
    [InlineData("Order", "class")]
    [InlineData("Order", "2nd")]
    [InlineData("null", "Order")]
    public async Task AReservedWordOrNonIdentifierIsRefused(string find, string with) =>
        await Assert.ThrowsAsync<ArgumentException>(() => CreateService().PreviewAsync(Glob(find, with), _ct));

    [Fact]
    public async Task CaseInsensitiveIsRefused() =>
        await Assert.ThrowsAsync<ArgumentException>(() => CreateService().PreviewAsync(Glob("Order", "Invoice", caseSensitive: false), _ct));

    private ReplaceService CreateService()
    {
        var limits = ReplaceOptions.Defaults;
        var guard = new FolderPathGuard(_workspace.Workspace);
        var inspector = new KeyInspector();
        var filesOptions = new FilesOptions(2_000_000, 50, 200, 20_000, 10_000_000, 50, 500);
        return new ReplaceService(
            guard,
            new ReplacePlanner(new FolderCatalog(guard), limits, new CSharpRewriter(), new JavaRewriter()),
            new ReplacePlanStore(limits, TimeProvider.System),
            new ReplaceApplier(guard, inspector, _events, filesOptions, NullLogger<ReplaceApplier>.Instance),
            new FileWriteGate(),
            inspector,
            limits,
            NullLogger<ReplaceService>.Instance);
    }

    private static ReplaceRequest Glob(string find, string with, bool caseSensitive = true) =>
        new("test", find, with, "**", null, ReplaceMode.Java, caseSensitive);

    private void WriteText(string relative, string text) => _workspace.Write(relative, Utf8.GetBytes(text));

    private string ReadText(string relative) => Utf8.GetString(_workspace.Read(relative));
}

/// <summary>The rewriter itself, and what the grammar binding's offsets count.</summary>
public sealed class JavaRewriterTests
{
    private readonly JavaRewriter _rewriter = new();

    [Fact]
    public void TheBindingsOffsetIsOneOfTheUnitsTheRewriterHandles()
    {
        const string source = "/* é😀 */ class Thing {}";
        var charIndex = source.IndexOf("Thing", StringComparison.Ordinal);
        var utf8Index = Encoding.UTF8.GetByteCount(source[..charIndex]);

        JavaTestSupport.WithNode(source, "identifier", node =>
            Assert.Contains(node.StartIndex, new[] { charIndex, utf8Index, charIndex * 2 }));
    }

    [Fact]
    public void RewriteRenamesSeveralNamesAndCountsThem()
    {
        var result = _rewriter.Rewrite("class A extends B { B b; A a; }", new Dictionary<string, string> { ["A"] = "X", ["B"] = "Y" });

        Assert.Equal("class X extends Y { Y b; X a; }", result.Text);
        Assert.Equal(4, result.IdentifierHits);
        Assert.Equal(0, result.SyntaxErrors);
    }

    [Fact]
    public void SyntaxErrorsAreCountedNotFatal()
    {
        var search = _rewriter.FindIdentifier("class A { void f( { A x; }", "A");

        Assert.True(search.SyntaxErrors > 0);
        Assert.NotEmpty(search.Spans);
    }

    [Theory]
    [InlineData("var", true)]
    [InlineData("record", true)]
    [InlineData("$x_1", true)]
    [InlineData("größe", true)]
    [InlineData("int", false)]
    [InlineData("_", false)]
    [InlineData("9a", false)]
    [InlineData("a-b", false)]
    [InlineData("", false)]
    public void IdentifierRules(string name, bool expected) =>
        Assert.Equal(expected, JavaRewriter.IsValidIdentifier(name));
}
