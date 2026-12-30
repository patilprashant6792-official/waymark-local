using System.ComponentModel;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Waymark.Core.Agents;
using Waymark.Core.Auth;
using Waymark.Core.Edge;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Host.Auth;
using Waymark.Host.Edge;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>
/// A real loopback server with Waymark's bearer handler, the MCP SDK's HTTP transport and the pipeline's agent filters, reached by the agents' own
/// MCP client with a real grant: the whole path an agent's tool call takes, except the model.
/// </summary>
public sealed class AgentEndToEndTests : IAsyncLifetime
{
    private readonly AgentGrants _grants = new(TimeProvider.System);
    private readonly AgentCallerContext _callers = new();
    private TestDatabase? _db;
    private WebApplication? _app;
    private McpAgentToolHostFactory? _factory;
    private long? _callId;

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync(TestContext.Current.CancellationToken);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(_grants);
        builder.Services.AddSingleton(_callers);
        builder.Services.AddSingleton<AuthCache>();
        builder.Services.AddSingleton<IPublicUrlProvider, NoPublicUrl>();
        builder.Services.AddSingleton<EdgeUrls>();
        builder.Services.AddSingleton<IGrantStore>(new GrantStore(_db.Connections, _db.Writes));
        builder.Services.AddSingleton<IAccessKeyStore>(new AccessKeyStore(_db.Connections, _db.Writes));
        builder.Services.AddSingleton<IOAuthClientStore>(new OAuthClientStore(_db.Connections, _db.Writes));
        builder.Services.AddWaymarkAuth();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<EndToEndTools>()
            .WithRequestFilters(filters => filters
                .AddListToolsFilter(next => async (context, ct) =>
                {
                    var result = await next(context, ct);
                    result.Tools = AgentToolAccess.Filter(_grants, context.User, result.Tools);
                    return result;
                })
                .AddCallToolFilter(next => async (context, ct) =>
                {
                    // As ToolPipeline does, before anything reads the arguments.
                    if (context.MatchedPrimitive is McpServerTool matched)
                    {
                        Waymark.Host.Mcp.ToolArguments.Unwrap(matched.ProtocolTool.InputSchema, context.Params?.Arguments);
                    }
                    if (AgentToolAccess.Refusal(_grants, context.User, context.Params!.Name, context.Params.Arguments) is { } refusal)
                    {
                        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = refusal }] };
                    }

                    // As ToolPipeline does: the agent behind the call is on the flow while the tool runs.
                    using (_callers.Enter(_grants.FromUser(context.User).Grant))
                    {
                        var result = await next(context, ct);
                        AgentCallMeta.Stamp(_grants, context.User, result, _callId);
                        return result;
                    }
                }));

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapMcp("/mcp").RequireAuthorization(AuthPolicies.Mcp);
        await _app.StartAsync(TestContext.Current.CancellationToken);

        var address = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        _factory = new McpAgentToolHostFactory(new EdgeOptions(1, address.Port), NullLoggerFactory.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }

        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task AnAgentSeesAndCallsOnlyItsOwnTools()
    {
        var (bearer, _) = _grants.Issue(1, "memory-curator", 7, ["echo_text"], null, TimeSpan.FromMinutes(5));

        await using var tools = await _factory!.ConnectAsync(bearer, "agent:memory-curator", Ct);

        Assert.Equal(["echo_text"], (await tools.ListToolsAsync(Ct)).Select(tool => tool.Name));
        var echo = await tools.CallAsync("echo_text", AgentSamples.Json("{\"text\":\"hi\"}"), Ct);
        Assert.False(echo.IsError);
        Assert.Equal("echo:hi:agent:memory-curator", echo.Text);

        var secret = await tools.CallAsync("secret_read", AgentSamples.Json("{}"), Ct);
        Assert.True(secret.IsError);
        Assert.Contains("may not use 'secret_read'", secret.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWorkspaceOutsideTheGrantIsRefusedOnTheServer()
    {
        var (bearer, _) = _grants.Issue(1, "memory-curator", 7, ["echo_text"], ["Shop"], TimeSpan.FromMinutes(5));
        await using var tools = await _factory!.ConnectAsync(bearer, "agent:memory-curator", Ct);

        var inside = await tools.CallAsync("echo_text", AgentSamples.Json("{\"text\":\"a\",\"workspace\":\"shop\"}"), Ct);
        var outside = await tools.CallAsync("echo_text", AgentSamples.Json("{\"text\":\"a\",\"workspace\":\"Api\"}"), Ct);

        Assert.False(inside.IsError);
        Assert.True(outside.IsError);
        Assert.Contains("may not work in 'Api'", outside.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARevokedGrantCannotConnect()
    {
        var (bearer, grant) = _grants.Issue(1, "memory-curator", 7, ["echo_text"], null, TimeSpan.FromMinutes(5));
        _grants.Revoke(grant.Id);

        await Assert.ThrowsAnyAsync<Exception>(() => _factory!.ConnectAsync(bearer, "agent:memory-curator", Ct));
    }

    [Fact]
    public async Task AGrantRevokedMidRunIsRefusedOnItsNextCall()
    {
        var (bearer, grant) = _grants.Issue(1, "memory-curator", 7, ["echo_text"], null, TimeSpan.FromMinutes(5));
        await using var tools = await _factory!.ConnectAsync(bearer, "agent:memory-curator", Ct);
        _grants.Revoke(grant.Id);

        var after = await tools.CallAsync("echo_text", AgentSamples.Json("{\"text\":\"a\"}"), Ct);

        Assert.True(after.IsError);
    }

    [Fact]
    public async Task AnUnknownAgentValueCannotConnect() =>
        await Assert.ThrowsAnyAsync<Exception>(() => _factory!.ConnectAsync(AgentGrants.Prefix + "not-a-real-grant-value-at-all", "agent:x", Ct));

    [Fact]
    public async Task TheToolSeesTheAgentAndTaskBehindTheCall()
    {
        var (bearer, _) = _grants.Issue(3, "planner", 41, ["caller_grant"], null, TimeSpan.FromMinutes(5));

        await using var tools = await _factory!.ConnectAsync(bearer, "agent:planner", Ct);
        var answer = await tools.CallAsync("caller_grant", AgentSamples.Json("{}"), Ct);

        Assert.False(answer.IsError);
        Assert.Equal("planner:41", answer.Text);
        // Outside the call the flow is clean again.
        Assert.Null(_callers.Grant);
    }

    [Fact]
    public async Task AnAgentLearnsTheAuditRowOfItsCallOverTheWire()
    {
        var (bearer, _) = _grants.Issue(1, "memory-curator", 7, ["echo_text"], null, TimeSpan.FromMinutes(5));
        await using var tools = await _factory!.ConnectAsync(bearer, "agent:memory-curator", Ct);

        _callId = 4_242_424_242;
        var recorded = await tools.CallAsync("echo_text", AgentSamples.Json("{\"text\":\"a\"}"), Ct);
        _callId = null;
        var unrecorded = await tools.CallAsync("echo_text", AgentSamples.Json("{\"text\":\"a\"}"), Ct);

        Assert.Equal(4_242_424_242, recorded.CallId);
        Assert.Equal("echo:a:agent:memory-curator", recorded.Text);
        Assert.Null(unrecorded.CallId);
    }

    [Fact]
    public async Task DescribedAgentsArriveWholeOverTheWireAndAnUnknownFieldIsSeen()
    {
        var (bearer, _) = _grants.Issue(1, "planner", 7, ["spec_echo"], null, TimeSpan.FromMinutes(5));
        await using var tools = await _factory!.ConnectAsync(bearer, "agent:planner", Ct);

        var schema = Assert.Single(await tools.ListToolsAsync(Ct)).InputSchema.GetRawText();
        var answer = await tools.CallAsync(
            "spec_echo", AgentSamples.Json("{\"specs\":[{\"name\":\"scan\",\"workspaces\":[\"Shop\"],\"mayCall\":[\"a\",\"b\"],\"minutes\":10,\"budget\":5}],\"requestId\":3}"), Ct);

        // The model sees every field with its text, and no field for what is the owner's to set.
        Assert.Contains("mayCall", schema, StringComparison.Ordinal);
        Assert.Contains("The workspaces it works in", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("unknown", schema, StringComparison.OrdinalIgnoreCase);
        Assert.False(answer.IsError);
        Assert.Equal("scan|Shop|a,b|10|budget|3", answer.Text);
    }

    [Fact]
    public async Task AChatWithTheOldToolDescriptionCanStillCreateAgents()
    {
        var (bearer, _) = _grants.Issue(1, "planner", 7, ["spec_echo"], null, TimeSpan.FromMinutes(5));
        await using var tools = await _factory!.ConnectAsync(bearer, "agent:planner", Ct);

        // What it does not know it sends as text.
        var answer = await tools.CallAsync("spec_echo", AgentSamples.Json("{\"specs\":\"[{\\\"name\\\":\\\"scan\\\",\\\"minutes\\\":5}]\",\"requestId\":\"3\"}"), Ct);

        Assert.False(answer.IsError, answer.Text);
        Assert.Equal("scan|||5||3", answer.Text);
    }

    [Fact]
    public void OnlyAnAgentsResultCarriesTheNumber()
    {
        var (_, grant) = _grants.Issue(1, "memory-curator", 7, ["echo_text"], null, TimeSpan.FromMinutes(5));
        var forAgent = new CallToolResult();
        var forClient = new CallToolResult();
        var nobody = new CallToolResult();

        AgentCallMeta.Stamp(_grants, AgentGrants.ToPrincipal(grant), forAgent, 9, 3_190_023);
        AgentCallMeta.Stamp(_grants, new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test")), forClient, 9, 3_190_023);
        AgentCallMeta.Stamp(_grants, null, nobody, 9);

        Assert.Equal((9L, 3_190_023L), (AgentCallMeta.Read(forAgent), AgentCallMeta.ReadFullChars(forAgent)));
        Assert.Null(forClient.Meta);
        Assert.Null(nobody.Meta);

        // The length matters also when the audit row could not be written; a whole text has none.
        var unrecorded = new CallToolResult();
        AgentCallMeta.Stamp(_grants, AgentGrants.ToPrincipal(grant), unrecorded, null, 70_000);
        Assert.Equal((null, 70_000L), (AgentCallMeta.Read(unrecorded), AgentCallMeta.ReadFullChars(unrecorded)));
        var whole = new CallToolResult();
        AgentCallMeta.Stamp(_grants, AgentGrants.ToPrincipal(grant), whole, 9);
        Assert.Null(AgentCallMeta.ReadFullChars(whole));
    }

    [Theory]
    [InlineData("{\"waymark/callId\":\"9\"}")]
    [InlineData("{\"waymark/callId\":0}")]
    [InlineData("{\"waymark/callId\":{}}")]
    [InlineData("{\"other\":9}")]
    public void ANumberThatIsNoneIsLeftOut(string meta) =>
        Assert.Null(AgentCallMeta.Read(new CallToolResult { Meta = System.Text.Json.Nodes.JsonNode.Parse(meta)!.AsObject() }));
    [McpServerToolType]
    public sealed class EndToEndTools
    {
        [McpServerTool(Name = "echo_text")]
        [Description("Echoes the text with the caller's client id.")]
        public static string Echo(
            [Description("Text to echo")] string text,
            Microsoft.AspNetCore.Http.IHttpContextAccessor accessor,
            [Description("A workspace")] string? workspace = null) =>
            $"echo:{text}:{accessor.HttpContext?.User.FindFirst(BearerAuthHandler.ClientClaim)?.Value}";

        [McpServerTool(Name = "secret_read")]
        [Description("Not for agents.")]
        public static string Secret() => "secret";

        // What the agents tool reads to chain delegated work: the grant the pipeline put on this call's flow.
        [McpServerTool(Name = "caller_grant")]
        [Description("Says which agent task the call runs for.")]
        public static string CallerGrant(AgentCallerContext callers) =>
            callers.Grant is { } grant ? $"{grant.AgentName}:{grant.TaskId}" : "none";

        // The agents tool takes agents to create like this.
        [McpServerTool(Name = "spec_echo")]
        [Description("Echoes described agents.")]
        public static string Specs([Description("Agents")] IReadOnlyList<AgentSpec>? specs = null, [Description("A request")] long? requestId = null) =>
            string.Join(';', (specs ?? []).Select(spec => $"{spec.Name}|{string.Join(',', spec.Workspaces ?? [])}|{string.Join(',', spec.MayCall ?? [])}|{spec.Minutes}|{string.Join(',', spec.Unknown?.Keys ?? [])}|{requestId}"));
    }

    private sealed class NoPublicUrl : IPublicUrlProvider
    {
        public string? Current => null;

        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
