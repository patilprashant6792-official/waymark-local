using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Waymark.Core.Audit;
using Waymark.Core.Calls;
using Waymark.Core.Events;
using Waymark.Core.Guides;
using Waymark.Core.LiveFeed;
using Waymark.Core.Security;
using Waymark.Core.Settings;
using Waymark.Core.Tools;
using Waymark.Host.Auth;
using Waymark.Core.Connectors;
using Waymark.Host.Connectors;

namespace Waymark.Host.Mcp;

/// <summary>
/// Wraps every tool call: refuses it while Waymark is paused, the tool is switched off, or (for a background agent) the tool or workspace is not
/// in the agent's grant; applies the time and output limits, then writes one audit row and one live-log line. The list filter hides switched-off
/// tools, and for an agent every tool outside its grant.
/// </summary>
public sealed class ToolPipeline(
    IToolRegistry registry,
    IToolSettingsStore settings,
    IConfigStore config,
    IAuditStore audit,
    TimeProvider time,
    ToolPipelineOptions options,
    ToolResultGuard guard,
    LiveActivity activity,
    IContextMeter meter,
    ToolGuideDelivery guideDelivery,
    ToolPayloadService payloads,
    CallerContext callers,
    Waymark.Host.Memory.MemoryRepairNotices repairNotices,
    TerminalNotices terminalNotices,
    IEventBus events,
    Waymark.Host.Agents.AgentGrants agentGrants,
    Waymark.Host.Agents.AgentCallerContext agentCallers,
    ILogger<ToolPipeline> logger,
    ConnectorHub? connectors = null,
    ConnectorTelling? connectorTelling = null,
    ConnectorNotices? connectorNotices = null)
{
    private const string UnknownClient = "unknown";
    private const string WorkspaceArgument = "workspace";
    private const string AlwaysLoadKey = "anthropic/alwaysLoad";
    private const int MaxTargetChars = 128;

    public async ValueTask<ListToolsResult> ListAsync(
        RequestContext<ListToolsRequestParams> context,
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next,
        CancellationToken ct)
    {
        var result = await next(context, ct);
        var rows = await settings.ListAsync(ct);
        result.Tools = result.Tools.Where(tool => !registry.TryGet(tool.Name, out var d) || IsEnabled(d, rows)).ToList();

        // A background agent sees only the tools the owner gave it. A grant that has ended sees none.
        result.Tools = Waymark.Host.Agents.AgentToolAccess.Filter(agentGrants, context.User, result.Tools);
        await AddConnectorsAsync(result, context.User, ct);
        foreach (var tool in result.Tools)
        {
            if (!registry.TryGet(tool.Name, out var descriptor))
            {
                continue;
            }

            if (string.Equals(tool.Name, GuideRules.OverviewTool, StringComparison.Ordinal))
            {
                // The way in: listed upfront, so a client that defers tool definitions still sees it before it has used any other Waymark tool.
                tool.Meta ??= new JsonObject();
                tool.Meta[AlwaysLoadKey] = true;
            }
            // The overview tool takes no guide flag: calling it is the request.
            else if (!GuideRules.IsOverview(descriptor.Module) && guideDelivery.IsGuided(descriptor.Module))
            {
                tool.InputSchema = GuideSchema.WithGuideProperty(tool.InputSchema, descriptor.Module);
            }
        }
        return result;
    }

    public async ValueTask<CallToolResult> CallAsync(
        RequestContext<CallToolRequestParams> context,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        CancellationToken ct)
    {
        var tool = context.Params?.Name ?? UnknownClient;
        var isConnector = ConnectorRules.IsConnectorTool(tool);
        if (context.MatchedPrimitive is McpServerTool matched)
        {
            ToolArguments.Unwrap(matched.ProtocolTool.InputSchema, context.Params?.Arguments);
        }
        // The client id comes from the bearer token over HTTP; over stdio there is no token, so the name the client gave at connection is used.
        // The same value is the audit row's client and the author of the notes the call writes.
        var client = CallerContext.ClientOf(context.User?.FindFirst(BearerAuthHandler.ClientClaim)?.Value, context.Server?.ClientInfo?.Name);
        var started = Stopwatch.GetTimestamp();
        var purpose = ToolPurpose.From(context.Params?.Arguments);
        // The live item shows the call on the Home line from the moment it arrives; it learns the command run as soon as the tool creates one.
        // A call without a reason is described from its arguments instead.
        using var running = activity.BeginCall(
            tool,
            purpose,
            isConnector ? null : WorkspaceNameOf(context.Params?.Arguments),
            purpose is null && !isConnector ? Waymark.Host.Ui.CallIntent.Describe(tool, context.Params?.Arguments) : null,
            client);
        var outcome = AuditOutcome.Ok;
        string? error = null;
        var bytes = 0;
        var tokens = 0;
        CallToolResult result;

        // Every tool of a module with a guide accepts guide: true. The flag is removed here, so the tool never sees it.
        // The overview tool needs no flag: calling it is the request. With a workspace it asks for that workspace's guide instead.
        var guideModule = GuideModuleOf(tool);
        var isOverviewTool = string.Equals(tool, GuideRules.OverviewTool, StringComparison.Ordinal);
        var guideRequested = guideModule is not null
            && (ToolGuideDelivery.TakeFlag(context.Params?.Arguments) || isOverviewTool);
        // What an app calls a workspace is not one of Waymark's.
        var workspaceName = isConnector ? null : WorkspaceNameOf(context.Params?.Arguments);
        var refused = false;
        HiddenSecrets? hidden = null;
        // How long the text was, when it was cut: whoever cuts it again or counts it must not take what is left for the whole.
        long? fullChars = null;

        // What the tool reports about its own call (a refusal by a rule, what it read, the command run it started, the agent it works with) while it runs.
        using var facts = CallFacts.Begin(running.AttachRun, running.AttachAgentTask);

        try
        {
            var refusal = await RefusalReasonAsync(tool, context.Params?.Arguments, context.User, ct);
            if (refusal is null && isOverviewTool && workspaceName is not null)
            {
                refusal = await guideDelivery.WorkspaceRefusalAsync(workspaceName, ct);
            }

            if (refusal is not null)
            {
                refused = true;
                outcome = AuditOutcome.Denied;
                error = refusal;
                result = Failure(refusal);
            }
            else
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(options.CallTimeout);
                // The agent behind the call, when it is one: the agents tool needs its task to chain delegated work.
                using (callers.Enter(client))
                using (agentCallers.Enter(agentGrants.FromUser(context.User).Grant))
                {
                    result = isConnector ? await CallConnectorAsync(context, tool, limit.Token) : await next(context, limit.Token);
                }

                if (result.IsError == true)
                {
                    outcome = AuditOutcome.Error;
                    error = ToolCallOutcome.ToolReportedError;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            outcome = AuditOutcome.Error;
            error = $"Timed out after {options.CallTimeout.TotalSeconds:0} seconds.";
            result = Failure(error);
        }
        catch (OperationCanceledException)
        {
            await RecordAsync(context, tool, client, started, AuditOutcome.Error, 0, 0, "Cancelled by the client.", string.Empty, null, facts, running);
            throw;
        }
        catch (ModelContextProtocol.McpException ex)
        {
            // The tool says in plain words why it refused or failed; the client gets that message as it is.
            outcome = AuditOutcome.Error;
            error = ex.Message;
            result = Failure(error);
        }
        catch (JsonException ex) when (IsArgumentBindingFailure(ex))
        {
            // The client sent a value of the wrong type (a single text where the tool takes a list, say). That is the caller's to fix, so it gets the reason and the
            // remedy instead of a reference code, and it is not an unexpected failure of Waymark.
            outcome = AuditOutcome.Error;
            error = $"The arguments of '{tool}' do not match its schema: {WithoutPath(ex.Message)} Send a list as a JSON array (for example [\"id1\"]), and a number or true or false without quotes.";
            result = Failure(error);
        }
        catch (Exception ex)
        {
            var reference = Guid.NewGuid().ToString("N")[..8];
            logger.LogError(ex, "Tool {Tool} failed unexpectedly (reference {Reference})", tool, reference);
            outcome = AuditOutcome.Error;
            error = $"Unexpected failure, reference {reference}.";
            result = Failure(error);
        }

        // Every result, error messages included, passes the guard: secrets are hidden, one safety line is added, and what was hidden is kept for the audit row.
        // If the check itself fails, the output is withheld rather than sent unchecked.
        try
        {
            var findings = await guard.RedactAsync(result, ct);
            (bytes, fullChars) = Bound(result, options.MaxOutputChars);
            bytes += guard.AppendNotice(result, findings, fromApp: isConnector);
            tokens = CountTokens(result);
            hidden = guard.Record(findings, tool);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Tool {Tool}: the output could not be checked for secrets and was withheld", tool);
            outcome = AuditOutcome.Error;
            error = "The output could not be checked for secrets, so it was withheld.";
            result = Failure(error);
            bytes = 0;
            tokens = 0;
            hidden = null;
            fullChars = null;
        }

        // A rule inside the tool refused the call or an entry of it (a blocked path, an operation switched off): the row says Refused, not Error.
        if (!refused)
        {
            (outcome, error) = ToolCallOutcome.WithRefusal(outcome, error, facts.RefusedReason);
        }

        // What a connected app returned is the owner's private content: the audit trail says how much came back, not what.
        var outputText = isConnector && outcome == AuditOutcome.Ok ? $"{fullChars ?? ReadOutput(result).Length:N0} characters from the connected app. The content is not kept." : ReadOutput(result);

        // The guide is Waymark's own text and goes in after the secret check and the size limit, so neither can cut or alter it.
        // A refused call gets neither guide nor notice. A background agent gets group guides only: it never calls waymark_guide.
        if (!refused && guideModule is not null)
        {
            var isAgent = agentGrants.FromUser(context.User).Grant is not null;
            var added = await guideDelivery.AttachAsync(result, guideModule, guideRequested, client, workspaceName, isAgent, ct);
            bytes += added.Bytes;
            tokens += added.Tokens;
        }

        // Memory drift in the workspace this call works in: at most one 🔧 line, also Waymark's own text. It also notes what the call read or repaired.
        if (!refused)
        {
            var repairLine = await repairNotices.AfterCallAsync(result, tool, client, workspaceName, context.Params?.Arguments, outcome == AuditOutcome.Ok, ct);
            if (repairLine is not null)
            {
                bytes += Encoding.UTF8.GetByteCount(repairLine);
                tokens += meter.CountTokens(repairLine);
            }

            // A terminal event Claude was not told about yet (a crash, the owner's stop, a prompt): at most one 🖥 line.
            var terminalLine = await terminalNotices.AfterCallAsync(result, client, workspaceName, ct);
            if (terminalLine is not null)
            {
                bytes += Encoding.UTF8.GetByteCount(terminalLine);
                tokens += meter.CountTokens(terminalLine);
            }

            // A connected app that came, went or was signed out since this client's last call: at most one 🔌 line, and none for a background agent.
            var connectorLine = agentGrants.FromUser(context.User).Grant is null ? connectorNotices?.AfterCall(result, client) : null;
            if (connectorLine is not null)
            {
                bytes += Encoding.UTF8.GetByteCount(connectorLine);
                tokens += meter.CountTokens(connectorLine);
            }
        }

        var callId = await RecordAsync(context, tool, client, started, outcome, bytes, tokens, error, outputText, hidden, facts, running);
        Waymark.Host.Agents.AgentCallMeta.Stamp(agentGrants, context.User, result, callId, fullChars);

        return result;
    }

    /// <summary>
    /// Adds what the registry does not know: to a connected app's agent, that app's tools; to everyone who has the agents tool, which apps are
    /// connected. The tool objects are shared between requests, so a changed one is a copy.
    /// </summary>
    private async Task AddConnectorsAsync(ListToolsResult result, System.Security.Claims.ClaimsPrincipal? user, CancellationToken ct)
    {
        var grant = agentGrants.FromUser(user).Grant;
        if (grant is not null && connectors is not null)
        {
            foreach (var tool in await connectors.ToolsOfAsync(grant.AgentId, ct))
            {
                if (grant.Tools.Contains(tool.Name))
                {
                    using var schema = JsonDocument.Parse(tool.SchemaJson);
                    result.Tools.Add(new Tool { Name = tool.Name, Description = tool.Description, InputSchema = schema.RootElement.Clone() });
                }
            }
        }

        if (connectorTelling is null || result.Tools.FirstOrDefault(tool => string.Equals(tool.Name, Waymark.Core.Agents.AgentPrompt.AgentToolName, StringComparison.Ordinal)) is not { } agentsTool)
        {
            return;
        }

        if (await connectorTelling.SentenceAsync(ct) is { Length: > 0 } sentence
            && JsonSerializer.Deserialize<Tool>(JsonSerializer.Serialize(agentsTool, ModelContextProtocol.McpJsonUtilities.DefaultOptions), ModelContextProtocol.McpJsonUtilities.DefaultOptions) is { } copy)
        {
            copy.Description += sentence;
            result.Tools = [.. result.Tools.Select(tool => ReferenceEquals(tool, agentsTool) ? copy : tool)];
        }
    }

    private async Task<CallToolResult> CallConnectorAsync(RequestContext<CallToolRequestParams> context, string tool, CancellationToken ct)
    {
        // The refusal check has let only an agent with this connector through.
        if (connectors is null || agentGrants.FromUser(context.User).Grant is not { } grant)
        {
            return Failure($"There is no tool named '{tool}'.");
        }

        var answer = await connectors.CallAsync(grant.AgentId, tool, context.Params?.Arguments, ct);
        return new CallToolResult { IsError = answer.IsError, Content = [new TextContentBlock { Text = answer.Text }] };
    }
    // The module whose guide covers this tool; null for tools without one (Waymark's own).
    private string? GuideModuleOf(string tool) =>
        registry.TryGet(tool, out var descriptor) && guideDelivery.IsGuided(descriptor.Module) ? descriptor.Module : null;

    private async Task<string?> RefusalReasonAsync(string tool, IDictionary<string, JsonElement>? arguments, System.Security.Claims.ClaimsPrincipal? user, CancellationToken ct)
    {
        if (await IsPausedAsync(ct))
        {
            return "Waymark is paused. Resume it in the admin UI to use tools.";
        }

        // A background agent may call only the tools and name only the workspaces of its grant, whatever its prompt says.
        if (Waymark.Host.Agents.AgentToolAccess.Refusal(agentGrants, user, tool, arguments) is { } agentRefusal)
        {
            return agentRefusal;
        }

        // A connected app's tool belongs to that app's agent alone. It is in no registry, so it is judged here for every caller.
        if (ConnectorRules.IsConnectorTool(tool))
        {
            if (connectors is null)
            {
                return $"There is no tool named '{tool}'.";
            }

            return await connectors.RefusalAsync(agentGrants.FromUser(user).Grant?.AgentId, tool, ct)
                ?? (CarriesRedactionMarker(arguments) ? "The input carries the mark of a hidden secret. The app would receive the mark, not the secret: leave it out." : null);
        }

        if (!registry.TryGet(tool, out var descriptor))
        {
            return null;
        }

        var rows = await settings.ListAsync(ct);
        if (!IsEnabled(descriptor, rows))
        {
            return $"The tool '{tool}' is switched off in Waymark.";
        }

        // Waymark hides secrets in what it returns. A marker inside something about to be written or run would put the marker, not the secret, into the file.
        return descriptor.Gate == ToolGate.Confirm && CarriesRedactionMarker(arguments)
            ? "The input contains a [redacted:...] marker. Waymark hides secrets in what it returns; never write a marker into a file or command. Refer to a vault secret by name, or ask the user for the real value."
            : null;
    }

    private static bool CarriesRedactionMarker(IDictionary<string, JsonElement>? arguments) =>
        arguments is not null
        && arguments.Values.Any(value => SensitiveDataScanner.ContainsMarker(value.GetRawText()));

    // The workspace a call names, trimmed; null when it names none, and for '*', which names every workspace and so no single guide.
    private static string? WorkspaceNameOf(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || !arguments.TryGetValue(WorkspaceArgument, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var name = value.GetString()?.Trim();
        return string.IsNullOrEmpty(name) || name == "*" ? null : name;
    }

    // A value that cannot be read counts as paused: the switch fails closed.
    private async Task<bool> IsPausedAsync(CancellationToken ct)
    {
        var setting = await config.GetAsync(SettingScope.Global, SettingKeys.Paused, ct);
        if (setting is null)
        {
            return false;
        }

        try
        {
            return JsonSerializer.Deserialize<bool>(setting.ValueJson);
        }
        catch (JsonException)
        {
            return true;
        }
    }

    // A tool with no saved row follows ToolDefaults: every tool starts on, Confirm tools included; the owner switches off what they do not want.
    private static bool IsEnabled(ToolDescriptor descriptor, IReadOnlyList<ToolSetting> rows)
    {
        var row = rows.FirstOrDefault(r => string.Equals(r.ToolName, descriptor.Name, StringComparison.OrdinalIgnoreCase));
        return ToolDefaults.IsEnabled(descriptor, row?.Enabled);
    }

    /// <summary>Cuts text beyond the output limit. Returns the size of what is sent and, when it was cut, how many characters there were.</summary>
    internal static (int Bytes, long? FullChars) Bound(CallToolResult result, int maxChars)
    {
        var blocks = result.Content.OfType<TextContentBlock>().ToList();
        var length = blocks.Sum(block => (long)(block.Text?.Length ?? 0));
        var remaining = maxChars;
        var bytes = 0;
        foreach (var block in blocks)
        {
            var text = block.Text ?? string.Empty;
            if (text.Length > remaining)
            {
                var cut = Math.Max(remaining, 0);
                if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
                {
                    cut--;
                }

                block.Text = text[..cut] + $"\n[Output cut at {maxChars} of {length} characters. Narrow the request to see the rest.]";
                remaining = 0;
            }
            else
            {
                remaining -= text.Length;
            }

            bytes += Encoding.UTF8.GetByteCount(block.Text ?? string.Empty);
        }

        return (bytes, length > maxChars ? length : null);
    }

    // The tokens the AI will read: every text block as it is finally sent, the safety line included.
    private int CountTokens(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Sum(block => meter.CountTokens(block.Text));
    // A JsonException thrown while the SDK turns the call's arguments into the tool's parameters; one thrown inside a tool is a bug of ours and stays an unexpected failure.
    private static bool IsArgumentBindingFailure(JsonException ex) =>
        ex.StackTrace is { } trace && trace.Contains("ParameterMarshaller", StringComparison.Ordinal);

    // "The JSON value could not be converted to System.String[]. Path: $ | LineNumber: 0 ..." without the position noise.
    private static string WithoutPath(string message)
    {
        var cut = message.IndexOf(" Path:", StringComparison.Ordinal);
        return (cut < 0 ? message : message[..cut]).TrimEnd();
    }

    // The text the AI received: every text block as it is finally sent (secrets hidden, size limit applied, closing note added), without the guide text Waymark attaches afterwards.
    private static string ReadOutput(CallToolResult result) =>
        string.Join("\n\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text ?? string.Empty).Where(text => text.Length > 0));

    /// <summary>The id of the call's audit row, or null when it could not be written.</summary>
    private async Task<long?> RecordAsync(
        RequestContext<CallToolRequestParams> context,
        string tool,
        string client,
        long started,
        AuditOutcome outcome,
        int bytes,
        int tokens,
        string? error,
        string outputText,
        HiddenSecrets? hidden,
        CallFactsRecorder facts,
        ActivityScope running)
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
        var arguments = context.Params?.Arguments;
        var argumentNames = arguments is null ? null : JsonSerializer.Serialize(arguments.Keys.Order(StringComparer.Ordinal));
        var purpose = ToolPurpose.From(arguments);
        string? target = null;
        if (!ConnectorRules.IsConnectorTool(tool) && arguments is not null && arguments.TryGetValue(WorkspaceArgument, out var workspace) && workspace.ValueKind == JsonValueKind.String)
        {
            var name = workspace.GetString();
            target = name is { Length: > MaxTargetChars } ? name[..MaxTargetChars] : name;
        }

        var runId = facts.RunId;
        var source = facts.Source ?? ToolCallOutcome.SourceOf(arguments);

        // The audit row is written first, so that the live line can carry its reference and link to the call's details.
        var entry = new AuditEntry(
            time.GetUtcNow(),
            AuditCategory.Tool,
            client,
            tool,
            target,
            argumentNames,
            (int)elapsed.TotalMilliseconds,
            bytes,
            outcome,
            error,
            tokens,
            purpose,
            hidden?.Count,
            hidden?.Kinds,
            source,
            runId,
            facts.AgentTask);
        long? callId = null;
        try
        {
            callId = await audit.AppendToolCallAsync(entry, await BuildPayloadAsync(arguments, outputText), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not write the audit row for tool {Tool}", tool);
            try
            {
                // The call is never lost because its input and output could not be kept.
                callId = await audit.AppendToolCallAsync(entry, null, CancellationToken.None);
            }
            catch (Exception retry)
            {
                logger.LogError(retry, "Could not write the audit row for tool {Tool} without its details either", tool);
            }
        }

        // The call is stored: its live item ends before the Home line hears of the row, so the line never shows the call twice.
        running.Dispose();

        logger.LogToolCall(
            outcome switch
            {
                AuditOutcome.Ok => LogLevel.Information,
                AuditOutcome.Denied => LogLevel.Warning,
                _ => LogLevel.Error
            },
            tool,
            target,
            error is null ? "ok" : outcome.ToString().ToLowerInvariant() + ": " + error,
            (long)elapsed.TotalMilliseconds,
            tokens,
            ToolArgumentSummary.Build(arguments),
            purpose,
            callId);

        if (callId is { } id)
        {
            // The Home line draws the new call; a failing listener is logged by the bus and never fails the call.
            await events.PublishAsync(new ToolCallRecorded(id, tool, target, outcome, runId, hidden?.Count ?? 0));
        }

        return callId;
    }

    // The input and output kept for the call's details page: null when preparing it failed.
    private async Task<ToolPayload?> BuildPayloadAsync(IDictionary<string, JsonElement>? arguments, string outputText)
    {
        try
        {
            return await payloads.BuildAsync(arguments, outputText, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The input and output of a tool call could not be prepared for keeping");
            return null;
        }
    }

    private static CallToolResult Failure(string message) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}
