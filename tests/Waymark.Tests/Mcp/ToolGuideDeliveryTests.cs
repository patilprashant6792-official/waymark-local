using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Waymark.Core.Events;
using Waymark.Core.Guides;
using Waymark.Core.Memory;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;
using Waymark.Host.Mcp;

namespace Waymark.Tests.Mcp;

/// <summary>
/// What a tool result carries about guides. A background agent gets only the group guide it asks for, or the notice about it; a client gets the
/// overview first, as before. The workspace services are proxies that record and refuse every call, so a test also shows what was never touched.
/// </summary>
public sealed class ToolGuideDeliveryTests : IDisposable
{
    private const string Agent = "agent:memory-curator";
    private const string Client = "claude-code";
    private const string CodeGuide = "How to use the code tools.";
    private const string OverviewGuide = "How Waymark works.";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly EventBus _events = new(NullLogger<EventBus>.Instance);
    private readonly GuideDeliveries _deliveries;
    private readonly List<string> _workspaceCalls = [];
    private readonly ToolGuideDelivery _delivery;

    public ToolGuideDeliveryTests()
    {
        _deliveries = new GuideDeliveries(new FakeGuideStore(), _events, TimeProvider.System);
        var catalog = new FakeGuideCatalog(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [HostPromptRules.StoreKey] = OverviewGuide,
            ["code"] = CodeGuide,
        });
        var workspaceGuides = Untouched<IWorkspaceGuides>();
        var pinned = Untouched<IPinnedNotes>();
        var renderer = new WorkspaceGuideRenderer(workspaceGuides, Untouched<IWorkspaceSetup>(), pinned, NullLogger<WorkspaceGuideRenderer>.Instance);
        _delivery = new ToolGuideDelivery(
            catalog,
            _deliveries,
            Untouched<IWorkspaceService>(),
            workspaceGuides,
            renderer,
            pinned,
            new LengthMeter(),
            NullLogger<ToolGuideDelivery>.Instance);
    }

    public void Dispose() => _deliveries.Dispose();

    [Fact]
    public async Task AnAgentThatAsksGetsTheGroupGuideAloneWithoutTheOverview()
    {
        var result = Result();

        var added = await _delivery.AttachAsync(result, "code", requested: true, Agent, "Shop", groupGuidesOnly: true, _ct);

        var text = TextOf(result);
        Assert.StartsWith("[Waymark guide: code tools]", text, StringComparison.Ordinal);
        Assert.Contains(CodeGuide, text, StringComparison.Ordinal);
        Assert.DoesNotContain(OverviewGuide, text, StringComparison.Ordinal);
        Assert.DoesNotContain(GuideRules.OverviewTool, text, StringComparison.Ordinal);
        Assert.True(added.Bytes > 0);
        Assert.Empty(_workspaceCalls);
    }

    [Fact]
    public async Task AnAgentThatDidNotAskGetsOnlyTheGroupNoticeAndNeverOneAboutWaymarkGuide()
    {
        var result = Result();

        await _delivery.AttachAsync(result, "code", requested: false, Agent, "Shop", groupGuidesOnly: true, _ct);

        var text = TextOf(result);
        Assert.Contains("usage guide for its code tools that you have not loaded", text, StringComparison.Ordinal);
        Assert.DoesNotContain(GuideRules.OverviewTool, text, StringComparison.Ordinal);
        Assert.DoesNotContain("overview", text, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_workspaceCalls);
    }

    [Fact]
    public async Task AnAgentHoldingTheGroupGuideGetsNoLineAtAll()
    {
        await _delivery.AttachAsync(Result(), "code", requested: true, Agent, "Shop", groupGuidesOnly: true, _ct);
        var result = Result();

        var added = await _delivery.AttachAsync(result, "code", requested: false, Agent, "Shop", groupGuidesOnly: true, _ct);

        Assert.Equal(default, added);
        Assert.Equal("ok", TextOf(result));
    }

    [Fact]
    public async Task AnAgentGetsNothingForTheOverviewModule()
    {
        var result = Result();

        var added = await _delivery.AttachAsync(result, HostPromptRules.StoreKey, requested: true, Agent, "Shop", groupGuidesOnly: true, _ct);

        Assert.Equal(default, added);
        Assert.Equal("ok", TextOf(result));
        Assert.Empty(_workspaceCalls);
    }

    [Fact]
    public async Task AClientIsStillToldAboutTheOverviewFirst()
    {
        var result = Result();

        await _delivery.AttachAsync(result, "code", requested: false, Client, workspaceName: null, groupGuidesOnly: false, _ct);

        Assert.Contains($"Call {GuideRules.OverviewTool} once to receive it.", TextOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AClientAskingForAGroupGuideStillGetsTheOverviewInFront()
    {
        var result = Result();

        await _delivery.AttachAsync(result, "code", requested: true, Client, workspaceName: null, groupGuidesOnly: false, _ct);

        var text = TextOf(result);
        Assert.StartsWith("[Waymark guide: overview]", text, StringComparison.Ordinal);
        Assert.Contains(CodeGuide, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAgentAndTheClientAreTrackedApart()
    {
        await _delivery.AttachAsync(Result(), "code", requested: true, Agent, "Shop", groupGuidesOnly: true, _ct);

        Assert.False(await _deliveries.HoldsAsync(Agent, HostPromptRules.StoreKey, "h-" + HostPromptRules.StoreKey, _ct));
        Assert.True(await _deliveries.HoldsAsync(Agent, "code", "h-code", _ct));
        Assert.False(await _deliveries.HoldsAsync(Client, "code", "h-code", _ct));
    }

    private static CallToolResult Result() => new() { Content = [new TextContentBlock { Text = "ok" }] };

    private static string TextOf(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private T Untouched<T>()
        where T : class
    {
        var proxy = DispatchProxy.Create<T, RecordingProxy>();
        ((RecordingProxy)(object)proxy).Calls = _workspaceCalls;
        return proxy;
    }

    /// <summary>Records each call and refuses it, so a test can show that a service was never used.</summary>
    public class RecordingProxy : DispatchProxy
    {
        public List<string> Calls { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod?.Name ?? "?");
            throw new InvalidOperationException($"{targetMethod?.Name} must not be called here.");
        }
    }

    private sealed class FakeGuideCatalog(IReadOnlyDictionary<string, string> guides) : IGuideCatalog
    {
        public IReadOnlyList<string> Modules => [.. guides.Keys.Order(StringComparer.Ordinal)];

        public bool Has(string module) => guides.ContainsKey(module);

        public Task<ToolGuide?> GetAsync(string module, CancellationToken ct) =>
            Task.FromResult(guides.TryGetValue(module, out var content) ? new ToolGuide(module, content, "h-" + module) : null);

        public Task<string?> GetHashAsync(string module, CancellationToken ct) =>
            Task.FromResult(guides.ContainsKey(module) ? "h-" + module : null);

        public Task<IReadOnlyList<ToolGuide>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ToolGuide>>([.. guides.Select(pair => new ToolGuide(pair.Key, pair.Value, "h-" + pair.Key))]);
    }

    private sealed class LengthMeter : IContextMeter
    {
        public int CountTokens(string? text) => (text?.Length ?? 0) / 4;
    }

    private sealed class FakeGuideStore : IGuideStore
    {
        public Task<IReadOnlyList<GuideOverride>> ListOverridesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<GuideOverride>>([]);

        public Task SetOverrideAsync(string module, string content, string changedBy, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> DeleteOverrideAsync(string module, CancellationToken ct) => Task.FromResult(false);

        public Task<IReadOnlyList<GuideDelivery>> ListDeliveriesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<GuideDelivery>>([]);

        public Task RecordDeliveryAsync(string clientId, string module, string contentHash, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
    }
}
