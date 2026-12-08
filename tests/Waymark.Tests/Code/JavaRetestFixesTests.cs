using Waymark.Core.Code;
using Waymark.Languages.Java;
using Waymark.Modules.Code.Scheduling;
using static Waymark.Tests.Code.JavaTestSupport;

namespace Waymark.Tests.Code;

/// <summary>
/// Retest findings: the code index re-reads files written by an older extraction (RN1), and a call on a JDK container's element has a known
/// receiver (known 11: <c>accounts.get(number).bookings()</c>).
/// </summary>
public sealed class JavaRetestFixesTests
{
    private const string Sha = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";

    [Fact]
    public void AStoredHashCarriesTheExtractionVersion()
    {
        var stored = CodeIndexVersion.Tag(Sha);

        Assert.Equal(Sha + "~x" + CodeIndexVersion.Current, stored);
        Assert.True(CodeIndexVersion.IsCurrent(stored));
        Assert.Equal(Sha, CodeIndexVersion.Untag(stored));
        Assert.Equal(stored, CodeIndexVersion.Tag(stored));
    }

    [Theory]
    [InlineData(Sha)]
    [InlineData(Sha + "~x1")]
    [InlineData(null)]
    public void AHashOfAnotherOrNoVersionIsNotCurrentAndIsNotComparedSoTheFileIsReadAgain(string? stored)
    {
        Assert.False(CodeIndexVersion.IsCurrent(stored));
        Assert.Null(CodeIndexVersion.Untag(stored));
    }

    [Theory]
    [InlineData("Map<String, Account>", "get", "Account")]
    [InlineData("java.util.HashMap<String, com.acme.Account>", "getOrDefault", "Account")]
    [InlineData("Map<String, List<Account>>", "get", "List")]
    [InlineData("List<Transaction>", "get", "Transaction")]
    [InlineData("Deque<Job>", "peekFirst", "Job")]
    [InlineData("Optional<? extends Pet>", "orElseThrow", "Pet")]
    [InlineData("CompletableFuture<Order>", "join", "Order")]
    [InlineData("Iterator<Item>", "next", "Item")]
    public void AContainerMethodReturnsItsElementType(string declared, string method, string expected) =>
        Assert.Equal(expected, JavaGenericReturns.ReturnOf(declared, method));

    [Theory]
    [InlineData("Map<String, Account>", "size")]
    [InlineData("Map<String, Account>", "keySet")]
    [InlineData("Map<K, V>", "get")]
    [InlineData("List<?>", "get")]
    [InlineData("List<int[]>", "get")]
    [InlineData("Repository<Pet>", "get")]
    [InlineData("Map", "get")]
    [InlineData(null, "get")]
    public void AnythingElseStaysUnknown(string? declared, string method) => Assert.Null(JavaGenericReturns.ReturnOf(declared, method));

    [Fact]
    public async Task ACallOnAMapElementHasTheElementAsItsReceiver()
    {
        var file = await IndexAsync("""
            import java.util.*;
            class Ledger {
                private final Map<String, Account> accounts = new HashMap<>();
                java.math.BigDecimal balance(String number) {
                    return accounts.get(number).bookings().size() > 0 ? null : null;
                }
                void each(List<Account> list, Optional<Account> maybe) {
                    list.get(0).close();
                    maybe.orElseThrow().open();
                    this.accounts.get("a").reopen();
                    Map<String, Account> accounts = new HashMap<>();
                    accounts.size();
                }
            }
            """);

        Assert.Equal(("Account", false), (Call(file, "bookings").ReceiverType, Call(file, "bookings").ReceiverTypeGuessed));
        Assert.Equal("Account", Call(file, "close").ReceiverType);
        Assert.Equal("Account", Call(file, "open").ReceiverType);
        Assert.Equal("Account", Call(file, "reopen").ReceiverType);

        // bookings().size(): a call on a method result that is not a container stays unknown; the local map hides the field.
        var sizes = file.CallSites.Where(c => c.CalleeName == "size").OrderBy(c => c.Line).ToList();
        Assert.Equal([null, "Map"], sizes.Select(c => c.ReceiverType));
    }

    [Fact]
    public async Task AJspLocalDeclaredBeforeADeclarationBlockIsKnownAfterIt()
    {
        var result = await new JspIndexer(Limits, Microsoft.Extensions.Logging.Abstractions.NullLogger<JspIndexer>.Instance)
            .IndexFileAsync(WriteTemp("<%@ page import=\"com.acme.shop.Cart\" %>\n<% Cart cart = new Cart(); %>\n<%! private int visits; %>\n<p><%= cart.total() %></p>\n<% String cart2 = \"x\"; cart2.trim(); %>\n"), "src/main/webapp/index.jsp", null, CancellationToken.None);

        var total = Assert.Single(result.File!.CallSites, c => c.CalleeName == "total");
        Assert.Equal(("Cart", 4), (total.ReceiverType, total.Line));
        Assert.Equal("String", Assert.Single(result.File.CallSites, c => c.CalleeName == "trim").ReceiverType);
    }

    private static string WriteTemp(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), "waymark-jsp-" + Guid.NewGuid().ToString("N") + ".jsp");
        File.WriteAllText(path, text);
        return path;
    }
}
