using System.Text.Json;

namespace Waymark.Core.Agents;

/// <summary>
/// The tool loop of one task, the same for every provider: ask the model, run the tool calls it asks for (holding Confirm tools for the owner
/// when the agent asks first), send the results back, and repeat until it ends its turn or a limit is reached. It reports every step to the
/// observer. Cancellation (the owner, the time limit, shutdown) is the caller's to tell apart: it is thrown, never turned into a result.
/// <para>
/// A turn of a conversation starts from the messages before it and, when it ends whole, returns them with its own for the next turn. A provider
/// that can summarizes the older part of a long conversation; the oldest tool results are shortened only where it cannot.
/// </para>
/// </summary>
public sealed class AgentRunner(IAgentModelProvider provider, AgentRunnerOptions options)
{
    private const int ArgumentPreviewChars = 600;

    /// <summary>
    /// Characters per trigger token at which a conversation the provider should have summarized is shortened after all (about three times the
    /// trigger): a summary can fail, and the conversation must not grow without bound.
    /// </summary>
    private const int UnsummarizedCharsPerToken = 12;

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
        if (specs.Count == 0 && !plan.WorksWithoutTools)
        {
            // The caller writes the error line of every failed run, so it is not written here.
            const string none = "No tools are available to this agent: its tools are switched off in Waymark or not allowed for it.";
            return new AgentRunResult(AgentTaskStatus.Failed, null, none, AgentUsage.Zero, 0, 0, EndReason: AgentEndReason.NoTools);
        }

        var known = specs.Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);
        var fingerprint = AgentConversation.Fingerprint(plan.Model, plan.System, specs);
        var messages = new List<ModelMessage>(plan.Conversation?.History?.Messages ?? []);
        if (plan.Conversation?.History is { } earlier && earlier.Fingerprint != fingerprint)
        {
            // The agent's instructions, model or tools changed since: reasoning made under the old ones would be refused.
            AgentConversation.DropReasoning(messages);
        }

        AgentConversation.AddUserText(messages, plan.Prompt);
        var compactAt = plan.Conversation is { } conversation && provider.CompactsConversations(plan.Model) ? conversation.CompactionTriggerTokens : (int?)null;
        var budgetChars = compactAt is { } tokens ? Math.Max(options.ContextBudgetChars, tokens * UnsummarizedCharsPerToken) : options.ContextBudgetChars;
        var retriedWithoutReasoning = false;
        var usage = AgentUsage.Zero;
        var turns = 0;
        var toolCalls = 0;
        string? lastText = null;

        while (turns < plan.MaxTurns)
        {
            ct.ThrowIfCancellationRequested();
            var shortened = AgentConversation.Trim(messages, budgetChars, options.KeepRecentToolResults);
            if (shortened > 0)
            {
                await observer.StepAsync(new AgentStep(AgentStepKind.Note, $"Shortened {shortened} older tool result(s) to stay inside the context budget."), ct).ConfigureAwait(false);
            }

            turns++;
            ModelTurn turn;
            try
            {
                turn = await provider.CompleteAsync(
                    new ModelRequest(plan.Model, plan.System, messages, specs, compactAt),
                    plan.ApiKey,
                    ct).ConfigureAwait(false);
            }
            catch (ModelProviderException ex) when (ex.Failure == ModelFailure.BadRequest && !retriedWithoutReasoning && AgentConversation.HasReasoning(messages))
            {
                // Stored reasoning the provider no longer accepts makes every later request fail the same way; without it the work goes on.
                retriedWithoutReasoning = true;
                turns--;
                AgentConversation.DropReasoning(messages);
                await observer.StepAsync(new AgentStep(AgentStepKind.Note, "The provider refused the request; trying once more without the model's earlier reasoning."), ct).ConfigureAwait(false);
                continue;
            }
            catch (ModelProviderException ex)
            {
                await observer.StepAsync(new AgentStep(AgentStepKind.Error, ex.Message), ct).ConfigureAwait(false);
                return new AgentRunResult(AgentTaskStatus.Failed, lastText, ex.Message, usage, turns, toolCalls, ex.Failure, ex.RetryAfter, AgentEndReasons.OfFailure(ex.Failure));
            }

            usage = usage.Add(turn.Usage);
            await observer.SpentAsync(turn.Requests ?? [turn.Usage], ct).ConfigureAwait(false);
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
                if (AgentConversation.StartAtSummary(messages))
                {
                    await observer.StepAsync(new AgentStep(AgentStepKind.Note, "The conversation grew long: its older part is now a summary."), ct).ConfigureAwait(false);
                }
            }

            await observer.ProgressAsync(usage, turns, toolCalls, ct).ConfigureAwait(false);

            switch (turn.Stop)
            {
                case ModelStop.MaxTokens:
                    // Everything it read is worth keeping: the next turn can finish the answer without reading it again.
                    AgentConversation.KeepCutReply(messages);
                    return Failed("The answer was cut off: it reached the most output tokens the model can write in one reply. Ask for the rest, or for one part at a time.", AgentEndReason.OutputLimit) with
                    {
                        Summary = text.Length > 0 ? text : null,
                        History = HistoryNow(),
                    };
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
                    return new AgentRunResult(AgentTaskStatus.Succeeded, lastText ?? "Finished without a summary.", null, usage, turns, toolCalls, EndReason: AgentEndReason.Done, History: HistoryNow());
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
                await observer.StepAsync(new AgentStep(AgentStepKind.ToolCall, preview, call.Name, Intent: plan.DescribeCall?.Invoke(call.Name, call.Arguments)), ct).ConfigureAwait(false);
                var output = await ExecuteAsync(plan, call, known, tools, approvals, ct).ConfigureAwait(false);
                var limit = string.Equals(call.Name, AgentPrompt.AgentToolName, StringComparison.Ordinal) ? options.MaxAgentAnswerChars : options.MaxToolResultChars;
                var forModel = AgentConversation.Cut(output.Text.Length == 0 ? "(no output)" : output.Text, limit, output.FullChars);
                await observer.StepAsync(new AgentStep(AgentStepKind.ToolResult, StepTextOf(plan, call.Name, output, forModel), call.Name, output.IsError, output.CallId), ct).ConfigureAwait(false);
                results.Add(new ModelToolResult(call.Id, forModel, output.IsError));
            }

            messages.Add(new ModelMessage(ModelRole.User, results));
            if (HistoryNow() is { } checkpoint)
            {
                observer.Checkpoint(checkpoint);
            }

            await observer.ProgressAsync(usage, turns, toolCalls, ct).ConfigureAwait(false);
        }

        return Failed($"Reached the limit of {AgentWords.Count(plan.MaxTurns, "turn")} before finishing. Raise 'Max turns' or split the task.", AgentEndReason.TurnLimit) with { History = HistoryNow() };

        AgentRunResult Failed(string error, AgentEndReason reason) => new(AgentTaskStatus.Failed, lastText, error, usage, turns, toolCalls, EndReason: reason);

        AgentHistory? HistoryNow()
        {
            if (plan.Conversation is null)
            {
                return null;
            }

            // A reply without any part added no message; the next turn's text must still follow a reply.
            return new AgentHistory(fingerprint, messages[^1].Role == ModelRole.Assistant || messages[^1].Parts.Any(part => part is ModelToolResult)
                ? [.. messages]
                : [.. messages, new ModelMessage(ModelRole.Assistant, [new ModelText(AgentConversation.NoAnswer)])]);
        }
    }

    private static async Task<AgentToolOutput> ExecuteAsync(
        AgentRunPlan plan,
        ModelToolCall call,
        IReadOnlySet<string> known,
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
            // What an app calls a workspace is not one of Waymark's.
            var label = plan.AppTools?.GetValueOrDefault(call.Name);
            var decision = await approvals.RequestAsync(
                new AgentApprovalRequest(plan.TaskId, plan.AgentId, plan.AgentName, call.Name, call.Arguments.GetRawText(), label is null ? WorkspaceOf(call.Arguments) ?? plan.Workspace : null, label),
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

    private string StepTextOf(AgentRunPlan plan, string tool, AgentToolOutput output, string forModel) =>
        !output.IsError && plan.AppTools?.GetValueOrDefault(tool) is { } label
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{output.FullChars ?? output.Text.Length:N0} characters from {label.App}. The content is not kept here.")
            : AgentConversation.Cut(forModel, options.StepTextChars);

    private static string Preview(JsonElement arguments) => AgentConversation.Cut(arguments.GetRawText(), ArgumentPreviewChars);

    private static string? WorkspaceOf(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(AgentAccessPolicy.WorkspaceArgument, out var workspace)
        && workspace.ValueKind == JsonValueKind.String
            ? workspace.GetString()
            : null;
}
