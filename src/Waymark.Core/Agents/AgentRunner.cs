using System.Text.Json;

namespace Waymark.Core.Agents;

/// <summary>
/// The tool loop of one task, the same for every provider: ask the model, run the tool calls it asks for (holding Confirm tools for the owner
/// when the agent asks first), send the results back, and repeat until it ends its turn or a limit is reached. It reports every step to the
/// observer. Cancellation (the owner, the time limit, shutdown) is the caller's to tell apart: it is thrown, never turned into a result.
/// </summary>
public sealed class AgentRunner(IAgentModelProvider provider, AgentRunnerOptions options)
{
    private const int ArgumentPreviewChars = 600;

    public async Task<AgentRunResult> RunAsync(
        AgentRunPlan plan,
        IAgentToolHost tools,
        IAgentApprovalGate approvals,
        IAgentRunObserver observer,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(approvals);
        ArgumentNullException.ThrowIfNull(observer);

        var specs = await tools.ListToolsAsync(ct).ConfigureAwait(false);
        if (specs.Count == 0)
        {
            // The caller writes the error line of every failed run, so it is not written here.
            const string none = "No tools are available to this agent: its tools are switched off in Waymark or not allowed for it.";
            return new AgentRunResult(AgentTaskStatus.Failed, null, none, AgentUsage.Zero, 0, 0, EndReason: AgentEndReason.NoTools);
        }

        var known = specs.Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);
        var messages = new List<ModelMessage> { new(ModelRole.User, [new ModelText(plan.Prompt)]) };
        var usage = AgentUsage.Zero;
        var turns = 0;
        var toolCalls = 0;
        string? lastText = null;

        while (turns < plan.MaxTurns)
        {
            ct.ThrowIfCancellationRequested();
            var shortened = AgentConversation.Trim(messages, options.ContextBudgetChars, options.KeepRecentToolResults);
            if (shortened > 0)
            {
                await observer.StepAsync(new AgentStep(AgentStepKind.Note, $"Shortened {shortened} older tool result(s) to stay inside the context budget."), ct).ConfigureAwait(false);
            }

            turns++;
            ModelTurn turn;
            try
            {
                turn = await provider.CompleteAsync(
                    new ModelRequest(plan.Model, plan.System, messages, specs, plan.MaxOutputTokens),
                    plan.ApiKey,
                    ct).ConfigureAwait(false);
            }
            catch (ModelProviderException ex)
            {
                await observer.StepAsync(new AgentStep(AgentStepKind.Error, ex.Message), ct).ConfigureAwait(false);
                return new AgentRunResult(AgentTaskStatus.Failed, lastText, ex.Message, usage, turns, toolCalls, ex.Failure, ex.RetryAfter, AgentEndReason.ProviderFailed);
            }

            usage = usage.Add(turn.Usage);
            var text = string.Join("\n", turn.Parts.OfType<ModelText>().Select(part => part.Text).Where(part => !string.IsNullOrWhiteSpace(part))).Trim();
            if (text.Length > 0)
            {
                lastText = text;
                await observer.StepAsync(new AgentStep(AgentStepKind.Text, AgentConversation.Cut(text, options.StepTextChars)), ct).ConfigureAwait(false);
            }

            var calls = turn.Parts.OfType<ModelToolCall>().ToList();
            if (turn.Parts.Count > 0)
            {
                messages.Add(new ModelMessage(ModelRole.Assistant, turn.Parts));
            }

            await observer.ProgressAsync(usage, turns, toolCalls, ct).ConfigureAwait(false);

            switch (turn.Stop)
            {
                case ModelStop.MaxTokens:
                    return Failed($"A reply hit the limit of {plan.MaxOutputTokens:N0} output tokens before it was complete. Raise 'Max output tokens' for this agent.", AgentEndReason.OutputLimit);
                case ModelStop.Refusal:
                    return Failed("The model declined to continue this task.", AgentEndReason.ModelRefused);
                case ModelStop.ContextExceeded:
                    return Failed("The conversation outgrew the model's context window. Split the task into smaller ones.", AgentEndReason.ContextFull);
                case ModelStop.Paused:
                    continue;
                case ModelStop.ToolUse:
                case ModelStop.EndTurn when calls.Count > 0:
                    break;
                case ModelStop.EndTurn:
                    return new AgentRunResult(AgentTaskStatus.Succeeded, lastText ?? "Finished without a summary.", null, usage, turns, toolCalls, EndReason: AgentEndReason.Done);
                default:
                    return Failed($"The model stopped unexpectedly ({turn.RawStop ?? turn.Stop.ToString()}).", AgentEndReason.ModelError);
            }

            if (calls.Count == 0)
            {
                return Failed("The model said it would use a tool but asked for none.", AgentEndReason.ModelError);
            }

            var results = new List<ModelPart>(calls.Count);
            foreach (var call in calls)
            {
                toolCalls++;
                var preview = Preview(call.Arguments);
                await observer.StepAsync(new AgentStep(AgentStepKind.ToolCall, preview, call.Name), ct).ConfigureAwait(false);
                var output = await ExecuteAsync(plan, call, known, preview, tools, approvals, ct).ConfigureAwait(false);
                var forModel = AgentConversation.Cut(output.Text.Length == 0 ? "(no output)" : output.Text, options.MaxToolResultChars);
                await observer.StepAsync(new AgentStep(AgentStepKind.ToolResult, AgentConversation.Cut(forModel, options.StepTextChars), call.Name, output.IsError), ct).ConfigureAwait(false);
                results.Add(new ModelToolResult(call.Id, forModel, output.IsError));
            }

            messages.Add(new ModelMessage(ModelRole.User, results));
            await observer.ProgressAsync(usage, turns, toolCalls, ct).ConfigureAwait(false);
        }

        return Failed($"Reached the limit of {plan.MaxTurns} turns before finishing. Raise 'Max turns' or split the task.", AgentEndReason.TurnLimit);

        AgentRunResult Failed(string error, AgentEndReason reason) => new(AgentTaskStatus.Failed, lastText, error, usage, turns, toolCalls, EndReason: reason);
    }

    private static async Task<AgentToolOutput> ExecuteAsync(
        AgentRunPlan plan,
        ModelToolCall call,
        IReadOnlySet<string> known,
        string preview,
        IAgentToolHost tools,
        IAgentApprovalGate approvals,
        CancellationToken ct)
    {
        if (!known.Contains(call.Name))
        {
            return new AgentToolOutput($"There is no tool named '{call.Name}' for this agent. Use one of the tools you were given.", true);
        }

        if (call.Arguments.ValueKind != JsonValueKind.Object)
        {
            return new AgentToolOutput("Tool arguments must be a JSON object.", true);
        }

        if (plan.ApprovalMode == AgentApprovalMode.Ask && plan.ConfirmTools.Contains(call.Name))
        {
            var decision = await approvals.RequestAsync(
                new AgentApprovalRequest(plan.TaskId, plan.AgentId, plan.AgentName, call.Name, preview, WorkspaceOf(call.Arguments) ?? plan.Workspace),
                ct).ConfigureAwait(false);
            switch (decision)
            {
                case AgentApprovalDecision.Denied:
                    return new AgentToolOutput("The owner denied this call. Do not try it again; continue without it or finish.", true);
                case AgentApprovalDecision.TimedOut:
                    return new AgentToolOutput("The owner did not decide on this call in time, so it was not run. Do not try it again; continue without it or finish.", true);
            }
        }

        return await tools.CallAsync(call.Name, call.Arguments, ct).ConfigureAwait(false);
    }

    private static string Preview(JsonElement arguments) => AgentConversation.Cut(arguments.GetRawText(), ArgumentPreviewChars);

    private static string? WorkspaceOf(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(AgentAccessPolicy.WorkspaceArgument, out var workspace)
        && workspace.ValueKind == JsonValueKind.String
            ? workspace.GetString()
            : null;
}
