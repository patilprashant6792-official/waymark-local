using Waymark.Core.Calls;
using Waymark.Core.Security;

namespace Waymark.Tests.Calls;

public sealed class CallFactsTests
{
    [Fact]
    public void OutsideACallEveryReportIsIgnored()
    {
        CallFacts.MarkRefused("no");
        CallFacts.SetSource("a.cs");
        CallFacts.SetRunId(5);

        using var facts = CallFacts.Begin();

        Assert.Null(facts.RefusedReason);
        Assert.Null(facts.Source);
        Assert.Null(facts.RunId);
    }

    [Fact]
    public void TheFirstReportOfEachKindIsKept()
    {
        using var facts = CallFacts.Begin();

        CallFacts.MarkRefused("  blocked folder  ");
        CallFacts.MarkRefused("second");
        CallFacts.SetSource("src/A.cs");
        CallFacts.SetSource("src/B.cs");
        CallFacts.SetRunId(7);
        CallFacts.SetRunId(8);

        Assert.Equal("blocked folder", facts.RefusedReason);
        Assert.Equal("src/A.cs", facts.Source);
        Assert.Equal(7, facts.RunId);
    }

    [Fact]
    public void EmptyAndInvalidReportsAreIgnored()
    {
        using var facts = CallFacts.Begin();

        CallFacts.MarkRefused(" ");
        CallFacts.SetSource("");
        CallFacts.SetRunId(0);
        CallFacts.SetRunId(-3);

        Assert.Null(facts.RefusedReason);
        Assert.Null(facts.Source);
        Assert.Null(facts.RunId);
    }

    [Fact]
    public async Task ReportsFromAwaitedCodeAndTasksStartedInTheCallReachIt()
    {
        using var facts = CallFacts.Begin();

        await Task.Yield();
        await Task.Run(() => CallFacts.SetRunId(11), TestContext.Current.CancellationToken);
        await DeepAsync();

        Assert.Equal(11, facts.RunId);
        Assert.Equal("deep.cs", facts.Source);

        static async Task DeepAsync()
        {
            await Task.Delay(1, TestContext.Current.CancellationToken);
            CallFacts.SetSource("deep.cs");
        }
    }

    [Fact]
    public void ReportsAfterTheCallEndedAreIgnored()
    {
        var facts = CallFacts.Begin();
        facts.Dispose();
        facts.Dispose();

        CallFacts.SetSource("late.cs");

        Assert.Null(facts.Source);
    }

    [Fact]
    public void ABackgroundTaskThatOutlivesTheCallCannotChangeItsFacts()
    {
        var facts = CallFacts.Begin();
        Action report = () => CallFacts.SetRunId(99);
        var captured = ExecutionContext.Capture()!;
        facts.Dispose();

        ExecutionContext.Run(captured, _ => report(), null);

        Assert.Null(facts.RunId);
    }

    [Fact]
    public void ANestedCallRestoresTheOuterOneWhenItEnds()
    {
        using var outer = CallFacts.Begin();
        using (var inner = CallFacts.Begin())
        {
            CallFacts.SetSource("inner.cs");
            Assert.Equal("inner.cs", inner.Source);
        }

        CallFacts.SetSource("outer.cs");

        Assert.Equal("outer.cs", outer.Source);
    }

    [Fact]
    public void EveryAgentTaskIsHeardAtOnceUntilTheCallEnds()
    {
        var heard = new List<long>();
        var facts = CallFacts.Begin(onAgentTask: heard.Add);

        CallFacts.AddAgentTask(4);
        CallFacts.AddAgentTask(0);
        CallFacts.AddAgentTask(5);
        Assert.Equal([4L, 5L], heard);

        facts.Dispose();
        CallFacts.AddAgentTask(6);
        Assert.Equal([4L, 5L], heard);
        // The audit row keeps the first one.
        Assert.Equal(4L, facts.AgentTask);
    }

    [Fact]
    public void AListenerThatFailsDoesNotFailTheTool()
    {
        using var facts = CallFacts.Begin(_ => throw new InvalidOperationException("run"), _ => throw new InvalidOperationException("task"));

        CallFacts.AddAgentTask(4);
        CallFacts.SetRunId(3);

        Assert.Equal(3, facts.RunId);
    }

    [Fact]
    public void ALiveCallKeepsEachAgentTaskOnce()
    {
        var activity = new Waymark.Core.LiveFeed.LiveActivity(TimeProvider.System);
        var changes = 0;
        var call = activity.BeginCall("agents", null, null);
        activity.Changed += () => changes++;

        call.AttachAgentTask(4);
        call.AttachAgentTask(4);
        call.AttachAgentTask(-1);
        call.AttachAgentTask(5);

        Assert.Equal([4L, 5L], Assert.Single(activity.Current()).AgentTasks);
        Assert.Equal(2, changes);
        call.Dispose();
        call.AttachAgentTask(6);
        Assert.Empty(activity.Current());
    }

    [Fact]
    public void OnlyAnAccessRefusalMarksTheCall()
    {
        using var facts = CallFacts.Begin();

        Assert.Equal("bad argument", CallFacts.NoteRefusal(new ArgumentException("bad argument")));
        Assert.Null(facts.RefusedReason);

        var denied = new FileAccessDeniedException(".env", "The file holds secrets.");
        Assert.Equal(denied.Message, CallFacts.NoteRefusal(denied));
        Assert.Equal(denied.Message, facts.RefusedReason);
    }

    [Fact]
    public void ASourceIsKeptOnOneLineAndCut()
    {
        Assert.Null(CallFactsRecorder.Cut(null));
        Assert.Null(CallFactsRecorder.Cut("  "));
        Assert.Equal("a b", CallFactsRecorder.Cut(" a\nb "));
        Assert.Equal(CallFactsRecorder.MaxSourceChars, CallFactsRecorder.Cut(new string('x', 500))!.Length);

        // A surrogate pair is never split at the cut.
        var emoji = new string('x', CallFactsRecorder.MaxSourceChars - 1) + "😀";
        Assert.Equal(CallFactsRecorder.MaxSourceChars - 1, CallFactsRecorder.Cut(emoji)!.Length);
    }

    [Fact]
    public void ALongRefusalReasonIsCut()
    {
        using var facts = CallFacts.Begin();

        CallFacts.MarkRefused(new string('r', 2000));

        Assert.Equal(CallFactsRecorder.MaxReasonChars, facts.RefusedReason!.Length);
    }
}
