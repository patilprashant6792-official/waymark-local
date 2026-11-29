using Waymark.Core.Approvals;
using Waymark.Core.Commands;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

public sealed class PendingDecisionListTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    [Fact]
    public void CommandsComeFirstThenPairingsEachOldestFirst()
    {
        var list = PendingDecisionList.Build(
            [Shell(2, "echo b", Now.AddMinutes(-1)), Shell(1, "echo a", Now.AddMinutes(-2))],
            [Pairing(7, Now.AddMinutes(-3))],
            Timeout,
            Now);

        Assert.Equal(
            [new DecisionRef(DecisionKind.Command, 1), new DecisionRef(DecisionKind.Command, 2), new DecisionRef(DecisionKind.Pairing, 7)],
            list.Select(decision => decision.Ref));
    }

    [Fact]
    public void ExpiredRequestsAndOnesThatNoLongerWaitAreLeftOut()
    {
        var expiredCommand = Shell(1, "echo a", Now - Timeout - TimeSpan.FromSeconds(1));
        var runningCommand = Shell(2, "echo b", Now) with { Status = CommandRunStatus.Running };
        var expiredPairing = Pairing(3, Now.AddMinutes(-10)) with { ExpiresUtc = Now.AddSeconds(-1) };

        var list = PendingDecisionList.Build([expiredCommand, runningCommand], [expiredPairing], Timeout, Now);

        Assert.Empty(list);
    }

    [Fact]
    public void AOneLineShellCommandCanBeApprovedFromTheRow()
    {
        var decision = PendingDecisionList.FromRun(Shell(1, "gh run list --limit 3", Now), Timeout);

        Assert.False(decision.NeedsReview);
        // A shell starts code like the approval card warns; saying so does not stop a quick approve.
        Assert.Equal("Starts code with your user rights", decision.Caution);
        Assert.Equal("gh run list --limit 3", decision.Preview);
        Assert.Equal(Now + Timeout, decision.ExpiresUtc);
    }

    [Fact]
    public void AScriptOfSeveralLinesNeedsReview()
    {
        var decision = PendingDecisionList.FromRun(Shell(1, "set -e\ncd ~/x\n\nrm -rf build", Now), Timeout);

        Assert.True(decision.NeedsReview);
        Assert.Contains("3-line script", decision.Caution, StringComparison.Ordinal);
    }

    [Fact]
    public void FlaggedRisksNeedReviewAndAreNamed()
    {
        var run = Shell(1, "rm -rf ./artifacts", Now) with { Risks = ["Deletes files"] };

        var decision = PendingDecisionList.FromRun(run, Timeout);

        Assert.True(decision.NeedsReview);
        Assert.StartsWith("Deletes files", decision.Caution, StringComparison.Ordinal);
    }

    [Fact]
    public void AVeryLongShellLineNeedsReview()
    {
        var line = "echo " + new string('x', PendingDecisionList.QuickApproveMaxChars);

        var decision = PendingDecisionList.FromRun(Shell(1, line, Now), Timeout);

        Assert.True(decision.NeedsReview);
        Assert.EndsWith("...", decision.Preview, StringComparison.Ordinal);
    }

    [Fact]
    public void APairingShowsItsCodeAndTheAccessItAsksFor()
    {
        var decision = PendingDecisionList.FromPairing(Pairing(5, Now));

        Assert.Equal(DecisionKind.Pairing, decision.Ref.Kind);
        Assert.False(decision.NeedsReview);
        Assert.NotNull(decision.PairingCode);
        Assert.Equal("Asks to use your Waymark tools, stay signed in for 30 days", decision.Purpose);
        Assert.Contains("claude.ai", decision.Where, StringComparison.Ordinal);
    }

    [Fact]
    public void UrgentBelowOneMinute()
    {
        var decision = PendingDecisionList.FromRun(Shell(1, "echo a", Now - Timeout + TimeSpan.FromSeconds(30)), Timeout);

        Assert.True(decision.IsUrgent(Now));
        Assert.False(decision.IsUrgent(Now - TimeSpan.FromMinutes(2)));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(59.2, "1:00")]
    [InlineData(61, "1:01")]
    [InlineData(600, "10:00")]
    public void LeftTextIsMinutesAndSeconds(double seconds, string expected)
    {
        Assert.Equal(expected, PendingDecisionList.LeftText(TimeSpan.FromSeconds(seconds)));
    }

    private static CommandRun Shell(long id, string commandLine, DateTimeOffset requested) => new(
        id,
        null,
        "system",
        CommandTier.Shell,
        CommandCatalog.ShellRun,
        "zsh",
        commandLine,
        null,
        "/Users/someone",
        "Look at something",
        CommandRunStatus.WaitingApproval,
        null,
        requested,
        null,
        null,
        null,
        "claude",
        null,
        "Shell commands always need your approval.",
        null,
        [],
        0,
        null);

    private static Approval Pairing(long id, DateTimeOffset requested) => new(
        id,
        "UEB24A",
        "client-1",
        "Claude",
        "https://claude.ai/api/mcp/auth_callback",
        "claude.ai",
        null,
        "challenge",
        "mcp offline_access",
        "http://localhost:47101/mcp",
        requested,
        requested.AddMinutes(5),
        ApprovalStatus.Pending,
        null,
        null,
        null,
        null);
}
