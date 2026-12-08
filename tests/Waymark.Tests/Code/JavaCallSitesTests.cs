using System.Text;
using Waymark.Core.Code;
using static Waymark.Tests.Code.JavaTestSupport;

namespace Waymark.Tests.Code;

/// <summary>Phase J1: one case per row of the design's "Call sites and receiver types", and the scope rules around them.</summary>
public sealed class JavaCallSitesTests
{
    private const string Service = """
        package com.acme;

        import static org.mockito.Mockito.when;

        class OrderService extends BaseService {
            private final OrderRepository repo;
            private Mailer mailer;

            static { Registry.register(); }

            OrderService(OrderRepository repo) { super(repo); }

            OrderService() { this(null); }

            void place(Order order, List<Item> items) {
                repo.save(order);
                this.mailer.send(order);
                order.validate();
                for (Item item : items) { item.check(); }
                var created = new Invoice(); created.issue();
                var fetched = repo.find(); fetched.touch();
                recordAudit();
                this.audit();
                super.flush();
                Collections.sort(items);
                when(repo);
                new Helper().run();
                Runnable r = this::onEvent;
                Supplier<Receipt> s = Receipt::new;
                Function<Order, String> f = Order::id;
                try (Stream in = open()) { in.close(); }
                try { } catch (IOException e) { e.printStackTrace(); }
                if (order instanceof Priority p) { p.boost(); }
                items.forEach(x -> x.ship());
                new Thread() { public void run() { this.go(); } };
            }

            void other(Draft mailer) { mailer.compose(); }
        }
        """;

    [Theory]
    [InlineData("save", "OrderRepository", false)]
    [InlineData("send", "Mailer", false)]
    [InlineData("validate", "Order", false)]
    [InlineData("check", "Item", false)]
    [InlineData("issue", "Invoice", false)]
    [InlineData("recordAudit", "OrderService", false)]
    [InlineData("audit", "OrderService", false)]
    [InlineData("flush", "BaseService", false)]
    [InlineData("sort", "Collections", true)]
    [InlineData("when", "Mockito", false)]
    [InlineData("run", "Helper", false)]
    [InlineData("onEvent", "OrderService", false)]
    [InlineData("Receipt", "Receipt", false)]
    [InlineData("id", "Order", true)]
    [InlineData("close", "Stream", false)]
    [InlineData("printStackTrace", "IOException", false)]
    [InlineData("boost", "Priority", false)]
    [InlineData("compose", "Draft", false)]
    [InlineData("Invoice", "Invoice", false)]
    [InlineData("Thread", "Thread", false)]
    public async Task TheReceiverTypeComesFromWhatTheFileDeclares(string callee, string expectedType, bool guessed)
    {
        var file = await IndexAsync(Service);

        var site = Call(file, callee);
        Assert.Equal(expectedType, site.ReceiverType);
        Assert.Equal(guessed, site.ReceiverTypeGuessed);
    }

    [Theory]
    [InlineData("touch")]
    [InlineData("ship")]
    [InlineData("go")]
    public async Task AReceiverTheFileCannotTypeIsUnknown(string callee)
    {
        var file = await IndexAsync(Service);

        Assert.Null(Call(file, callee).ReceiverType);
    }

    [Fact]
    public async Task ThisAndSuperConstructorCallsNameTheClassAndTheSuperclass()
    {
        var file = await IndexAsync(Service);

        var superCall = Call(file, "BaseService");
        Assert.Equal(("OrderService", "OrderService", "BaseService"), (superCall.CallerType, superCall.CallerMember, superCall.ReceiverType));
        var thisCall = Assert.Single(file.CallSites, site => site.CalleeName == "OrderService");
        Assert.Equal("OrderService", thisCall.ReceiverType);
    }

    [Fact]
    public async Task AnInitializerBlockCallsWithTheTypeAsCallerAndNoMember()
    {
        var file = await IndexAsync(Service);

        var register = Call(file, "register");
        Assert.Equal("OrderService", register.CallerType);
        Assert.Null(register.CallerMember);
        Assert.Equal(9, register.Line);
    }

    [Fact]
    public async Task CallsInsideAnAnonymousClassBelongToTheEnclosingMethod()
    {
        var file = await IndexAsync(Service);

        Assert.Equal("place", Call(file, "go").CallerMember);
        Assert.DoesNotContain(file.Members, member => member.Name == "run");
    }

    [Fact]
    public async Task TheReceiverIsTheLeftmostNameOfTheChain()
    {
        var file = await IndexAsync(Service);

        Assert.Equal("this", Call(file, "send").Receiver);
        Assert.Equal("repo", Call(file, "save").Receiver);
        Assert.Null(Call(file, "recordAudit").Receiver);
    }

    [Fact]
    public async Task ALocalHidesAFieldOfTheSameName()
    {
        var file = await IndexAsync("""
            class A {
                private Repo repo;
                void m() { Cache repo = cache(); repo.get(); }
            }
            """);

        Assert.Equal("Cache", Call(file, "get").ReceiverType);
    }

    [Fact]
    public async Task OuterThisNamesTheOuterClass()
    {
        var file = await IndexAsync("class Outer { class Inner { void m() { Outer.this.reset(); } } }");

        var reset = Call(file, "reset");
        Assert.Equal("Outer", reset.ReceiverType);
        Assert.Equal("Inner", reset.CallerType);
    }

    [Fact]
    public async Task AFieldOfAnOuterTypeIsFoundFromAnInnerType()
    {
        var file = await IndexAsync("class Outer { Clock clock; class Inner { void m() { clock.tick(); } } }");

        Assert.Equal("Clock", Call(file, "tick").ReceiverType);
    }

    [Fact]
    public async Task AFieldDeclaredBelowTheMethodIsStillKnown()
    {
        var file = await IndexAsync("class A { void m() { later.run(); } Worker later; }");

        Assert.Equal("Worker", Call(file, "run").ReceiverType);
    }

    [Fact]
    public async Task ACallInAChainSpreadOverLinesHasTheLineOfItsName()
    {
        var file = await IndexAsync("class A {\n  void m() {\n    builder\n      .name(\"x\")\n      .build();\n  }\n}\n");

        Assert.Equal(4, Call(file, "name").Line);
        Assert.Equal(5, Call(file, "build").Line);
    }

    [Fact]
    public async Task AThousandCallBuilderChainDoesNotOverflow()
    {
        var chain = new StringBuilder("class A { void m() { b");
        for (var i = 0; i < 1_000; i++)
        {
            chain.Append(".x()");
        }

        chain.Append("; } }");
        var file = await IndexAsync(chain.ToString());

        Assert.Equal(1_000, file.CallSites.Count(site => site.CalleeName == "x"));
    }

    [Fact]
    public async Task TheCallSiteLimitTruncatesTheFile()
    {
        var result = await IndexResultAsync("class A { void m() { a(); b(); c(); } }", limits: new CodeIndexLimits(1_000_000, 100, 2));

        Assert.True(result.Truncated);
        Assert.Equal(2, result.File!.CallSites.Count);
    }
}
