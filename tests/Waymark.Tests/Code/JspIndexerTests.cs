using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Code;
using Waymark.Languages.Java;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>JSP pages read as their Java: imports, declarations, scriptlets and expressions on the page's own lines.</summary>
public sealed class JspIndexerTests
{
    private const string Page = """
        <%@ page contentType="text/html" import="java.util.List, com.acme.OrderService" %>
        <%-- a comment with <% fake(); %> inside --%>
        <html><body>
        <%! private OrderService service = new OrderService(); %>
        <%! int count() { return service.size(); } %>
        <% List<String> names = service.names(); %>
        <ul>
        <% for (String name : names) { %>
          <li><%= name.toUpperCase() %></li>
        <% } %>
        </ul>
        ${order.total}
        </body></html>
        """;

    [Fact]
    public async Task ScriptletCallsKeepTheirLines()
    {
        var file = await IndexAsync(Page);

        var names = JavaTestSupport.Call(file, "names");
        var upper = JavaTestSupport.Call(file, "toUpperCase");

        Assert.Equal(6, names.Line);
        Assert.Equal(JspProjector.ServiceMethod, names.CallerMember);
        Assert.Equal("OrderService", names.ReceiverType);
        Assert.Equal(9, upper.Line);
        Assert.Equal(JspProjector.ServiceMethod, upper.CallerMember);
    }

    [Fact]
    public async Task DeclarationsAreMembersOfAClassNamedAfterTheFile()
    {
        var file = await IndexAsync(Page, "src/main/webapp/order-list.jsp");

        var type = JavaTestSupport.Type(file, "OrderList");
        var count = JavaTestSupport.Member(file, "OrderList", "count");

        Assert.Equal(CodeMemberKind.Method, count.Kind);
        Assert.Equal(5, count.StartLine);
        Assert.Equal(4, JavaTestSupport.Member(file, "OrderList", "service").StartLine);
        Assert.Equal(CodeFileClassification.View, file.Classification);
        Assert.Equal(CodeLanguage.Java, file.Language);
        Assert.NotNull(file.Notice);
        Assert.True(type.StartLine >= 1);
    }

    [Fact]
    public async Task PageImportsAreImportsAndCommentsAndElAreNotCalls()
    {
        var file = await IndexAsync(Page);

        Assert.Contains("import java.util.List", file.Usings);
        Assert.Contains("import com.acme.OrderService", file.Usings);
        Assert.DoesNotContain(file.CallSites, call => call.CalleeName == "fake");
        Assert.DoesNotContain(file.CallSites, call => call.CalleeName == "total");
    }

    [Fact]
    public async Task ADeclarationBetweenScriptletsClosesAndReopensTheServiceMethod()
    {
        const string page = """
            <% start(); %>
            <%! void helper() { inner(); } %>
            <% finish(); %>
            """;

        var file = await IndexAsync(page);

        Assert.Equal(JspProjector.ServiceMethod, JavaTestSupport.Call(file, "start").CallerMember);
        Assert.Equal("helper", JavaTestSupport.Call(file, "inner").CallerMember);
        Assert.Equal(JspProjector.ServiceMethod, JavaTestSupport.Call(file, "finish").CallerMember);
        Assert.Equal(3, JavaTestSupport.Call(file, "finish").Line);
    }

    [Fact]
    public async Task JspxFormsMapTheSameWay()
    {
        const string page = """
            <jsp:root xmlns:jsp="http://java.sun.com/JSP/Page" version="2.0">
            <jsp:directive.page import="java.time.Clock"/>
            <jsp:declaration>Clock clock = Clock.systemUTC();</jsp:declaration>
            <jsp:scriptlet><![CDATA[ if (a &lt; b) { run(); } ]]></jsp:scriptlet>
            <p><jsp:expression>clock.millis()</jsp:expression></p>
            </jsp:root>
            """;

        var file = await IndexAsync(page, "WEB-INF/views/home.jspx");

        Assert.Contains("import java.time.Clock", file.Usings);
        Assert.Equal(3, JavaTestSupport.Member(file, "Home", "clock").StartLine);
        Assert.Equal(4, JavaTestSupport.Call(file, "run").Line);
        Assert.Equal(5, JavaTestSupport.Call(file, "millis").Line);
    }

    [Fact]
    public async Task BrokenMarkupNeverLosesTheScriptlets()
    {
        const string page = """
            <div class="unterminated <% first(); %>
            <p <b> <% second(); %> </i>
            <jsp:scriptlet>never closed
            <% also never closed
            """;

        var file = await IndexAsync(page);

        Assert.Equal(1, JavaTestSupport.Call(file, "first").Line);
        Assert.Equal(2, JavaTestSupport.Call(file, "second").Line);
        Assert.Equal(4, file.LineCount);
    }

    [Theory]
    [InlineData(Page)]
    [InlineData("<p>only markup</p>\n<p>and more</p>\n")]
    [InlineData("<% a(); %>\n\n\n")]
    [InlineData("")]
    public async Task TheLineCountIsThePagesAndTheProjectionKeepsIt(string page)
    {
        var file = await IndexAsync(page);
        var projection = JspProjector.Project(page, "P");

        Assert.Equal(SourceTextReader.CountLines(page), file.LineCount);
        Assert.Equal(page.Count(c => c == '\n'), projection.Text.Count(c => c == '\n'));
    }

    [Theory]
    [InlineData(" page import=\"a.B, c.*\" ", new[] { "a.B", "c.*" })]
    [InlineData(" page import='x.Y' session=\"false\" ", new[] { "x.Y" })]
    [InlineData(" include file=\"a.jsp\" ", new string[0])]
    [InlineData(" page import=\"a.B; evil()\" ", new string[0])]
    public void ReadsOnlyValidPageImports(string directive, string[] expected) =>
        Assert.Equal(expected, JspProjector.ReadImports(directive).ToArray());

    private static async Task<CodeFileIndex> IndexAsync(string page, string relativePath = "src/main/webapp/index.jsp")
    {
        using var temp = new TempDirectory();
        var absolutePath = temp.Write(relativePath, page);
        var result = await new JspIndexer(JavaTestSupport.Limits, NullLogger<JspIndexer>.Instance)
            .IndexFileAsync(absolutePath, relativePath, null, TestContext.Current.CancellationToken);
        Assert.Equal(SyntaxIndexOutcome.Indexed, result.Outcome);
        return result.File!;
    }
}
