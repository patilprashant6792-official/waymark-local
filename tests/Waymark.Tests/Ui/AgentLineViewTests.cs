using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Ui;

/// <summary>Which agent work a line of Home is about, and how it says that this work stands.</summary>
public sealed class AgentLineViewTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<long, AgentNow> NoNow = [];
    private static readonly Dictionary<long, AgentHold> NoHolds = [];

    private static Dictionary<string, string> Args(params (string Name, string Value)[] values) => values.ToDictionary(pair => pair.Name, pair => pair.Value);

    private static AgentTask Task(long id, AgentTaskStatus status, string agent = "wm-memory-steward", AgentEndReason? reason = null) =>
        AgentSamples.Task(id, prompt: "# Record the settled points\nAll of them.", status: status) with
        {
            AgentName = agent,
            CreatedUtc = At.AddMinutes(-3),
            StartedUtc = status == AgentTaskStatus.Queued ? null : At.AddSeconds(-62),
            FinishedUtc = status is AgentTaskStatus.Queued or AgentTaskStatus.Running ? null : At,
            EndReason = reason,
            ToolCalls = 12,
            Usage = AgentUsage.Zero,
        };

    private static AgentLine Resolve(AgentLine line, params AgentTask[] tasks) => AgentLineView.Resolve(line, tasks.ToDictionary(task => task.Id), NoNow, NoHolds, At);

    [Fact]
    public void ARunIsReadFromItsArgumentsAndItsAnswer()
    {
        var line = AgentLineView.Of(
            Args(("action", "run"), ("agent", "wm-memory-steward"), ("prompt", "Record these points.\nMore.")),
            "Task #442 for wm-memory-steward: queued, next in line for this agent (priority 50). It starts when the agent is free.\nWait for it.");

        Assert.Equal(("wm-memory-steward", "Record these points."), (line!.Agent, line.Asked));
        Assert.Equal([442L], line.TaskIds);
        Assert.Equal("Queued, next in line for this agent (priority 50)", line.Doing);
    }

    [Fact]
    public void AStatusFindsItsAgentInTheAnswer()
    {
        var line = AgentLineView.Of(Args(("action", "status"), ("conversationId", "12")), "Task #7 for reviewer: running for 55 s, 10 turns and 36 tool calls so far.");

        Assert.Equal("reviewer", line!.Agent);
        Assert.Equal([7L], line.TaskIds);
    }

    [Fact]
    public void SeveralTasksComeFromTheArguments()
    {
        var line = AgentLineView.Of(Args(("action", "status"), ("taskIds", "12, 15,12,x,-3")), "Task #12 for a: done in 4 s.");

        Assert.Equal([12L, 15L], line!.TaskIds);
        Assert.Null(line.Doing);
    }

    [Fact]
    public void ATaskWithoutAnAnswerIsKnownByItsArgument() =>
        Assert.Equal([9L], AgentLineView.Of(Args(("action", "cancel"), ("taskId", "9")), null)!.TaskIds);

    [Theory]
    [InlineData("Agents, page 1 of 1 (3 in all):\nTask #5 for x: done")]
    [InlineData(" Task #5 for x: done")]
    [InlineData("")]
    [InlineData(null)]
    public void OnlyTheFirstLineOfAnAnswerNamesATask(string? answer) => Assert.Null(AgentLineView.Of(Args(("action", "list")), answer));

    [Fact]
    public void NothingIsKnownWithoutArgumentsOrAnswer() => Assert.Null(AgentLineView.Of(null, null));

    [Fact]
    public void ARunningTaskSaysWhatItDoesNowAndForHowLong()
    {
        var tasks = new Dictionary<long, AgentTask> { [442] = Task(442, AgentTaskStatus.Running) };
        var now = new Dictionary<long, AgentNow> { [442] = new(1, 442, "p", "code_read", "Read LineView.cs") };

        var line = AgentLineView.Resolve(new AgentLine(string.Empty, [442]), tasks, now, NoHolds, At);

        Assert.Equal(("wm-memory-steward", "Record the settled points", "Working: Read LineView.cs", "1 min 2 s"), (line.Agent, line.Asked, line.Doing, line.Running));
        Assert.Equal((StatusState.Working, true, false), (line.State, line.Live, line.Waits));
        Assert.Equal("Working: code_read", AgentLineView.Resolve(line, tasks, new Dictionary<long, AgentNow> { [442] = new(1, 442, "p", "code_read", null) }, NoHolds, At).Doing);
        Assert.Equal("Working: Microsoft learn docs search", AgentLineView.Resolve(line, tasks, new Dictionary<long, AgentNow> { [442] = new(1, 442, "p", "con_microsoft_learn_docs_search", null) }, NoHolds, At).Doing);
        Assert.Equal("Working", AgentLineView.Resolve(line, tasks, NoNow, NoHolds, At).Doing);
    }

    [Fact]
    public void AWaitingTaskSaysWhatItWaitsFor()
    {
        var task = Task(3, AgentTaskStatus.Queued);
        var holds = new Dictionary<long, AgentHold> { [task.AgentId] = new("No key.", "No key.", "No provider key", AgentHoldFix.AddKey) };

        var held = AgentLineView.Resolve(new AgentLine(string.Empty, [3]), new Dictionary<long, AgentTask> { [3] = task }, NoNow, holds, At);
        var free = Resolve(new AgentLine(string.Empty, [3]), task);

        Assert.Equal((StatusState.Attention, "Queued: No provider key", true, null), (held.State, held.Doing, held.Waits, held.Running));
        Assert.Equal((StatusState.Off, "Queued", true), (free.State, free.Doing, free.Waits));
    }

    [Theory]
    [InlineData(AgentTaskStatus.Succeeded, null, "Done · 1 min 2 s · 12 calls", StatusState.Healthy)]
    [InlineData(AgentTaskStatus.Failed, AgentEndReason.TurnLimit, "Stopped at the turn limit", StatusState.Failed)]
    [InlineData(AgentTaskStatus.Cancelled, AgentEndReason.CancelledByCaller, "Cancelled by whoever asked for it", StatusState.Off)]
    public void AnEndedTaskSaysHowItEnded(AgentTaskStatus status, AgentEndReason? reason, string doing, StatusState state)
    {
        var line = Resolve(new AgentLine(string.Empty, [3]), Task(3, status, reason: reason));

        Assert.Equal((state, doing, false, false, null), (line.State, line.Doing, line.Live, line.Waits, line.Running));
    }

    [Fact]
    public void SeveralTasksAreSummedUpAndWhatWorksSpeaksForAll()
    {
        var line = Resolve(
            new AgentLine(string.Empty, [1, 2, 3, 4]),
            Task(1, AgentTaskStatus.Succeeded, "a"), Task(2, AgentTaskStatus.Running, "b"), Task(3, AgentTaskStatus.Succeeded, "a"));

        Assert.Equal(("a, b", "3 tasks", "1 working, 2 done", StatusState.Working, true), (line.Agent, line.Asked, line.Doing, line.State, line.Live));
        Assert.Equal([1L, 2L, 3L], line.TaskIds);
    }

    [Fact]
    public void ATaskNoLongerKeptLeavesTheWordsOfTheCallAndNothingToOpen()
    {
        var line = Resolve(AgentLineView.Of(Args(("action", "status"), ("taskId", "5")), "Task #5 for reviewer: done in 14 s, 3 turns, 5 tool calls, 3k tokens.\nAnswer:")!);

        Assert.Equal(("reviewer", "Done in 14 s, 3 turns, 5 tool calls, 3k tokens"), (line.Agent, line.Doing));
        Assert.Empty(line.TaskIds);
    }

    [Theory]
    [InlineData(AgentTaskStatus.Queued, LineVerdict.Running)]
    [InlineData(AgentTaskStatus.Running, LineVerdict.Running)]
    [InlineData(AgentTaskStatus.Succeeded, LineVerdict.Passed)]
    [InlineData(AgentTaskStatus.Cancelled, LineVerdict.Passed)]
    [InlineData(AgentTaskStatus.Failed, LineVerdict.Failed)]
    public void ATaskHasALineOfItsOwn(AgentTaskStatus status, LineVerdict verdict)
    {
        var task = Task(8, status);
        var item = AgentLineView.ItemOf(task);

        Assert.Equal(("t8", verdict, "agents", (long?)null), (item.Key, item.Verdict, item.Tool, item.CallId));
        Assert.Equal([8L], item.Work!.TaskIds);
        Assert.Null(item.Work.ThreadId);
        Assert.Equal(task.IsOpen ? null : 62_000, item.DurationMs);
        // While it is open the time is when it began, afterwards when it ended.
        Assert.Equal(task.FinishedUtc ?? task.StartedUtc ?? task.CreatedUtc, item.AtUtc);
    }

    [Fact]
    public void AConversationKeepsItsKeyFromTurnToTurn()
    {
        var first = AgentLineView.ItemOf(Task(8, AgentTaskStatus.Succeeded) with { ThreadId = 3, ThreadTurn = 1 });
        var second = AgentLineView.ItemOf(Task(9, AgentTaskStatus.Running) with { ThreadId = 3, ThreadTurn = 2 });

        Assert.Equal(("h3", "h3"), (first.Key, second.Key));
        Assert.Equal((3L, 2), (second.Work!.ThreadId!.Value, second.Work.Turns));
        Assert.Equal([9L], second.Work.TaskIds);
    }

    [Theory]
    [InlineData("t8", true, null)]
    [InlineData("h8", true, 8L)]
    [InlineData("c8", false, null)]
    [InlineData("h", false, null)]
    [InlineData(null, false, null)]
    public void AKeySaysWhetherItIsAWholePieceOfWork(string? key, bool work, long? thread)
    {
        Assert.Equal(work, AgentLineView.IsWork(key));
        Assert.Equal(thread, AgentLineView.TalkOf(key));
    }

    [Theory]
    [InlineData("t8", 8L)]
    [InlineData("c8", null)]
    [InlineData("t", null)]
    [InlineData("tx", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void AKeyNamesItsTask(string? key, long? task) => Assert.Equal(task, AgentLineView.TaskOf(key));

    private static LineItem Line(string key, int seconds, long? callId, params long[] tasks) =>
        new(key, At.AddSeconds(seconds), callId is null ? LineVerdict.Running : LineVerdict.Passed, "agents", null, string.Empty, null, null, callId, null, 0, null, null, null)
        {
            Work = tasks.Length == 0 ? null : new AgentLine("a", tasks),
        };

    [Fact]
    public void AnOpenCallGoesOnInTheLineItGetsWhenItReturns()
    {
        var open = Line("a1", 0, null, 7);
        LineItem[] back = [Line("c9", 60, 9, 7), Line("c8", 30, 8, 7), Line("c7", 20, 7, 6), Line("c6", -5, 6, 7)];

        Assert.Equal("c8", AgentLineView.Successor(open, back));
        // Still on its way, or nothing returned yet: it stays as it is.
        Assert.Equal("a1", AgentLineView.Successor(open, [open, .. back]));
        Assert.Equal("a1", AgentLineView.Successor(open, [Line("c7", 20, 7, 6), Line("c5", 20, 5)]));
    }

    [Fact]
    public void OnlyACallOnItsWayWithAnAgentIsFollowed()
    {
        LineItem[] back = [Line("c8", 30, 8, 7)];

        Assert.Equal("a1", AgentLineView.Successor(Line("a1", 0, null), back));
        Assert.Equal("c3", AgentLineView.Successor(Line("c3", 0, 3, 7), back));
        Assert.Equal("t7", AgentLineView.Successor(Line("t7", 0, null, 7), back));
    }

    [Theory]
    [InlineData("list", null, null, null, "Which agents there are")]
    [InlineData("tasks", "reviewer", null, null, "The tasks of reviewer")]
    [InlineData("tasks", null, null, "12", "The turns of conversation 12")]
    [InlineData("tasks", null, null, null, "The tasks it asked for")]
    [InlineData("status", null, "3, 4", null, "How #3, #4 stands")]
    [InlineData("STATUS", null, null, "12", "How conversation 12 stands")]
    [InlineData("cancel", null, "3", null, "Stop #3")]
    [InlineData("cancel", null, null, null, "Stop a task")]
    [InlineData("run", "reviewer", null, null, "reviewer")]
    [InlineData("run", null, null, null, null)]
    public void ACallWithoutWorkOfItsOwnSaysWhatItAsked(string action, string? agent, string? tasks, string? conversation, string? expected)
    {
        var values = new Dictionary<string, string?> { ["action"] = action, ["agent"] = agent, ["taskIds"] = tasks, ["conversationId"] = conversation };

        Assert.Equal(expected, AgentLineView.Asks(name => values.GetValueOrDefault(name)));
    }

    [Fact]
    public void ACallOnItsWayNamesItsAgentAndTheQuestion()
    {
        Assert.Equal("reviewer: Check the last change", CallIntent.Describe("agents", Args(("action", "run"), ("agent", "reviewer"), ("prompt", "Check the last\nchange"), ("workspace", "Shop"))));
        Assert.Equal("conversation 12: And the tests?", CallIntent.Describe("agents", Args(("action", "ask"), ("conversationId", "12"), ("prompt", "And the tests?"))));
        Assert.Equal("Agents that match “shop”", CallIntent.Describe("agents", Args(("action", "list"), ("query", "shop"))));
        // Another tool with an argument of the same name is described as before.
        Assert.Null(CallIntent.Describe("code_read", Args(("agent", "reviewer"))));
    }
}
