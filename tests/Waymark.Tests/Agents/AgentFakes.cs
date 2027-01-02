using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using System.Text.Json;
using Waymark.Core.Agents;
using Waymark.Core.Tools;

namespace Waymark.Tests.Agents;

internal static class AgentSamples
{
    public static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public static AgentSettings Settings(
        string name = "memory-curator",
        IReadOnlyList<string>? tools = null,
        IReadOnlyList<string>? workspaces = null,
        AgentApprovalMode mode = AgentApprovalMode.Auto,
        AgentLimits? limits = null,
        IReadOnlyList<long>? delegates = null,
        bool enabled = true,
        string provider = "fake",
        string model = "fake-model") =>
        new(name, "Keeps memory current.", provider, model, "Keep flows accurate.", tools ?? ["code_read", "memory_recall", "waymark_guide"], workspaces ?? [], mode, limits ?? AgentRules.DefaultLimits, delegates ?? [], enabled);

    public static AgentDefinition Definition(long id = 1, AgentSettings? settings = null) =>
        new(id, settings ?? Settings(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "test");

    public static AgentTask Task(
        long id = 7,
        string prompt = "Refresh the flows.",
        string? workspace = "Shop",
        string source = AgentTaskSources.Manual,
        AgentTaskStatus status = AgentTaskStatus.Running,
        long? parentTaskId = null,
        string? requestedBy = null,
        int depth = 0) =>
        new(id, 1, "memory-curator", prompt, workspace, source, null, 0, status, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, null, AgentUsage.Zero, 0, 0, null, parentTaskId, requestedBy, depth);

    public static AgentRunPlan Plan(
        AgentApprovalMode mode = AgentApprovalMode.Auto,
        int maxTurns = 10,
        IReadOnlySet<string>? confirmTools = null) =>
        new(7, 1, "memory-curator", "fake-model", "key", "system", "Refresh the flows.", "Shop", mode, confirmTools ?? new HashSet<string> { "file_write" }, maxTurns);

    public static ModelToolSpec Spec(string name) => new(name, name + " description", Json("{\"type\":\"object\",\"properties\":{}}"));

    public static ModelTurn TextTurn(string text, ModelStop stop = ModelStop.EndTurn, long input = 10, long output = 5) =>
        new([new ModelText(text)], stop, new AgentUsage(input, output, 0, 0), stop.ToString());

    public static ModelTurn CallTurn(params (string Id, string Name, string Args)[] calls) =>
        new([.. calls.Select(call => (ModelPart)new ModelToolCall(call.Id, call.Name, Json(call.Args)))], ModelStop.ToolUse, new AgentUsage(10, 5, 2, 1), "tool_use");

    public static ToolDescriptor Tool(string name, ToolGate gate = ToolGate.Read, bool isInternal = false) =>
        new(name, "test", gate, 10, isInternal);

    public static IReadOnlyList<ToolDescriptor> Registry { get; } =
    [
        Tool("waymark_guide", isInternal: true),
        Tool("code_read"),
        Tool("code_grep"),
        Tool("memory_recall"),
        Tool("memory_save"),
        Tool("pkg_find"),
        Tool("file_write", ToolGate.Confirm),
        Tool("file_delete", ToolGate.Confirm),
        Tool("cmd_shell", ToolGate.Confirm),
        Tool("cmd_stop"),
        Tool("agents"),
        Tool(WallRules.ToolName, isInternal: true),
        Tool(WallRules.ReviewTool, isInternal: true),
        Tool(WallRules.DecideTool, isInternal: true),
    ];

    public static AgentJobSettings Job(
        string name = "nightly",
        string? cron = "0 2 * * *",
        int? every = null,
        string timeZone = "UTC",
        string prompt = "Refresh the flows.",
        string? workspace = null,
        bool enabled = true) =>
        new(name, cron, every, timeZone, prompt, workspace, enabled);
}

/// <summary>A provider that answers with scripted turns (or throws) and remembers every request it got.</summary>
internal sealed class ScriptedProvider(params Func<ModelRequest, ModelTurn>[] script) : IAgentModelProvider
{
    private readonly Queue<Func<ModelRequest, ModelTurn>> _script = new(script);

    public List<ModelRequest> Requests { get; } = [];

    public string Id => "fake";

    public string DisplayName => "Fake";

    public string DefaultModel => "fake-model";

    public IReadOnlyList<string> SuggestedModels => ["fake-model"];

    public string KeyUrl => "https://example.test/keys";

    /// <summary>Whether it summarizes long conversations itself, as Anthropic does for its newer models.</summary>
    public bool Compacts { get; set; }

    public bool CompactsConversations(string model) => Compacts;
    public ModelKeyCheck Check { get; set; } = new(true, "ok", ["fake-model"]);

    /// <summary>Runs before every answer: a test uses it to cancel or wait.</summary>
    public Func<CancellationToken, Task>? Before { get; set; }

    public static ScriptedProvider Of(params ModelTurn[] turns) => new([.. turns.Select(turn => (Func<ModelRequest, ModelTurn>)(_ => turn))]);

    public Task<ModelKeyCheck> CheckKeyAsync(string apiKey, CancellationToken ct) => Task.FromResult(Check);

    public async Task<ModelTurn> CompleteAsync(ModelRequest request, string apiKey, CancellationToken ct)
    {
        // A snapshot: the runner keeps adding to the same list.
        Requests.Add(request with { Messages = [.. request.Messages] });
        if (Before is not null)
        {
            await Before(ct);
        }

        ct.ThrowIfCancellationRequested();
        if (_script.Count == 0)
        {
            throw new InvalidOperationException("The script ran out of turns.");
        }

        return _script.Dequeue()(request);
    }
}

internal sealed class FakeToolHost(IReadOnlyList<ModelToolSpec> specs, Func<string, JsonElement, AgentToolOutput>? handler = null) : IAgentToolHost
{
    public List<(string Name, string Arguments)> Calls { get; } = [];

    public bool Disposed { get; private set; }

    public static FakeToolHost With(params string[] tools) => new([.. tools.Select(AgentSamples.Spec)]);

    public Task<IReadOnlyList<ModelToolSpec>> ListToolsAsync(CancellationToken ct) => System.Threading.Tasks.Task.FromResult(specs);

    public Task<AgentToolOutput> CallAsync(string name, JsonElement arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Calls.Add((name, arguments.GetRawText()));
        return System.Threading.Tasks.Task.FromResult(handler?.Invoke(name, arguments) ?? new AgentToolOutput($"{name} result", false));
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeApprovalGate(AgentApprovalDecision decision = AgentApprovalDecision.Approved) : IAgentApprovalGate
{
    public List<AgentApprovalRequest> Requests { get; } = [];

    public Task<AgentApprovalDecision> RequestAsync(AgentApprovalRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(decision);
    }
}

/// <summary>A price list that says what a test gives it, or throws.</summary>
internal sealed class FakePrices(string name, Func<IReadOnlyList<ModelPrice>> answer, string provider = "fake") : IModelPriceSource
{
    public Func<IReadOnlyList<ModelPrice>> Answer { get; set; } = answer;

    public int Asked { get; private set; }

    public string Provider => provider;

    public string Name => name;

    /// <summary>One price for one model: in, out, stored in the cache, read from it.</summary>
    public static ModelPrice Price(string model = "fake-model", decimal input = 1m, decimal output = 5m, decimal write = 1.25m, decimal read = 0.10m) => new(model, new ModelRates(input, output, write, read));

    public static FakePrices Of(params ModelPrice[] prices) => new("Fake's price list", () => prices);

    public Task<IReadOnlyList<ModelPrice>> ReadAsync(CancellationToken ct)
    {
        Asked++;
        return Task.FromResult(Answer());
    }
}

internal sealed class RecordingObserver : IAgentRunObserver
{
    public List<AgentStep> Steps { get; } = [];

    public List<(AgentUsage Usage, int Turns, int ToolCalls)> Progress { get; } = [];

    public Task StepAsync(AgentStep step, CancellationToken ct)
    {
        Steps.Add(step);
        return Task.CompletedTask;
    }

    public Task ProgressAsync(AgentUsage usage, int turns, int toolCalls, CancellationToken ct)
    {
        Progress.Add((usage, turns, toolCalls));
        return Task.CompletedTask;
    }

    public List<AgentHistory> Checkpoints { get; } = [];

    public void Checkpoint(AgentHistory history) => Checkpoints.Add(history);

    /// <summary>What each reply was paid for, and how much progress had been reported by then.</summary>
    public List<(IReadOnlyList<AgentUsage> Requests, int Progress)> Spent { get; } = [];

    public Task SpentAsync(IReadOnlyList<AgentUsage> requests, CancellationToken ct)
    {
        Spent.Add((requests, Progress.Count));
        return Task.CompletedTask;
    }
}

internal sealed class FakeToolRegistry(IReadOnlyList<ToolDescriptor> tools) : IToolRegistry
{
    public IReadOnlyList<ToolDescriptor> Tools => tools;

    public bool TryGet(string name, [NotNullWhen(true)] out ToolDescriptor? descriptor)
    {
        descriptor = tools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase));
        return descriptor is not null;
    }
}

/// <summary>An HTTP handler that answers from a script and keeps each request with its body read.</summary>
internal sealed class StubHttpHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] script) : HttpMessageHandler
{
    private readonly ConcurrentQueue<Func<HttpRequestMessage, HttpResponseMessage>> _script = new(script);

    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = [];

    public static HttpResponseMessage Json(HttpStatusCode status, string json, Action<HttpResponseMessage>? headers = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        headers?.Invoke(response);
        return response;
    }

    /// <summary>What the provider hears when it asks how much a model can write; those requests are counted, not kept among the others.</summary>
    public Func<HttpResponseMessage> ModelAnswer { get; set; } = () => Json(HttpStatusCode.OK, "{\"id\":\"m\",\"max_tokens\":128000}");

    public int ModelLookups { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/v1/models/", StringComparison.Ordinal))
        {
            ModelLookups++;
            return ModelAnswer();
        }

        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        if (!_script.TryDequeue(out var next))
        {
            throw new InvalidOperationException("No more scripted responses.");
        }

        return next(request);
    }
}

internal sealed class StubHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}
