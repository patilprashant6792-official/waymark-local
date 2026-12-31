using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Agents;
using Waymark.Core.Calls;
using Waymark.Core.Tools;
using Waymark.Host.Agents;
using Waymark.Host.Agents.Wall;

namespace Waymark.Host.Mcp;

/// <summary>
/// The wall, for Waymark's own background agents only: every one of them reports with wall, and the one that keeps the wall sorts it with the other two.
/// Internal, so there is no switch for them: no other client sees them, and the owner does not have to give them to an agent.
/// </summary>
[McpServerToolType]
public sealed class WallTools(WallIntake intake, WallReviewDesk desk, AgentCallerContext agentCaller)
{
    [McpServerTool(Name = WallRules.ToolName, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [InternalTool]
    [Description(
        "Reaches the owner through the wall that wm-herald keeps: a question only they can settle, or the update on what your run did.\n" +
        "USE: ask as soon as you meet the question, not at the end: when it was asked before you get the answer at once. post once, when your work is done and just before your final message. News is what changes what the owner does, decides or relies on; everything else is routine, and you post it as that: wm-herald reads both, compares them with what is on the wall and decides what the owner sees. No post only from a check that started by itself, changed nothing and found nothing, and when your task says not to.\n" +
        "ACTIONS: ask (needs text) → its number, or what the owner said about it before; post (needs title and kind) → it goes to wm-herald when your run has ended well; open → what waits for the owner and what they answered lately.\n" +
        "PARAMS: the owner has read neither the code nor your work: write as a colleague tells someone who was away, in plain words, without file paths, line numbers, note, flow or task numbers, or names from the code. News that has one of these is sent back to you. A question is one line that makes sense without your other words: name the thing, say what hangs on it, ask one thing. Give options when the answer is one of a few. When a listed question is yours too, pass sameAs instead of new words: it counts that you need it. why is for a question the owner settled before.\n" +
        "BEHAVIOR: nothing waits. The owner answers in their own time and the answer comes to you as a new task, so go on with what does not depend on it. The same question from several agents is one question to the owner. At most 10 asks and 2 posts a run. Neither can be taken back; replaces corrects an ask of this run that has not been reviewed yet.\n" +
        "RETURNS: one or two lines: the number it is filed under, the open question it counts for, or the owner's answer to act on.")]
    public Task<string> Wall(
        [Description("'ask', 'post' or 'open'")]
        string action,
        [Description("ask: the question, one line, at most 1,000 characters. post: what it means for the owner, what happens next or that nothing is needed from them, and what you have not confirmed, in one to four short sentences, at most 2,000 characters")]
        string? text = null,
        [Description("post: the news itself, in one line about the project and not about your run, at most 160 characters")]
        string? title = null,
        [Description("post: 'done' for work that made a difference to the owner, 'found' for something they should know, 'warning' for a risk; 'routine' for all else, such as upkeep and checks that passed")]
        string? kind = null,
        [Description("ask: the number of a question you were told about, when yours is the same")]
        long? sameAs = null,
        [Description("ask: 2 to 4 short answers to choose from, at most 60 characters each")]
        IReadOnlyList<string>? options = null,
        [Description("ask: true only when a piece of your work cannot go on without the answer (default false)")]
        bool blocking = false,
        [Description("ask: what is new, when the owner settled this question before")]
        string? why = null,
        [Description("ask: the number of an ask of this run that this one takes the place of")]
        long? replaces = null,
        [Description("The workspace it is about. Only needed when your task is not in one workspace")]
        string? workspace = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(async () => (action ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "ask" => await intake.AskAsync(agentCaller.Grant, text, workspace, sameAs, blocking, options, why, replaces, cancellationToken).ConfigureAwait(false),
            "post" => await intake.PostAsync(agentCaller.Grant, kind, title, text, workspace, cancellationToken).ConfigureAwait(false),
            "open" => await intake.OpenAsync(agentCaller.Grant, workspace, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unknown action '{action}'. wall accepts: ask, post, open."),
        });

    [McpServerTool(Name = WallRules.ReviewTool, ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [InternalTool]
    [Description(
        "Shows what agents asked and reported and nobody has sorted yet, at most 20 asks and 20 reports at a time, with the questions and reports they may belong to and the owner's own rules.\n" +
        "USE: first in every run, and again after each wall_decide until nothing waits.\n" +
        "RETURNS: asks (a…) by workspace under the questions there are (q…), then reports (p…) with what is on the wall already, what counts as news from each agent, and whether the agent calls its report news or routine.")]
    public Task<string> Review(CancellationToken cancellationToken = default) =>
        RunAsync(() => desk.ReviewAsync(agentCaller.Grant, cancellationToken));

    [McpServerTool(Name = WallRules.DecideTool, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [InternalTool]
    [Description(
        "Records your verdicts on what wall_review showed, all of them in one call.\n" +
        "BEHAVIOR: each verdict stands on its own, so one that is refused does not stop the others; new ones are recorded first, so another entry may name them. A verdict is final for you: only the owner can overrule it.\n" +
        "RETURNS: one line for each item, the question number a new one got, and how many still wait.")]
    public Task<string> Decide(
        [Description("One entry for every item shown")]
        IReadOnlyList<WallDecision> decisions,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => desk.DecideAsync(agentCaller.Grant, decisions, cancellationToken));

    private static async Task<string> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (AgentRefusedException ex)
        {
            // A rule said no: the audit row says Refused.
            CallFacts.MarkRefused(ex.Message);
            throw new McpException(ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            // The reason is written for the model; the pipeline records the call as failed with it.
            throw new McpException(ex.Message);
        }
    }
}
