using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

public sealed class ApprovalTrayStateTests
{
    private static readonly DecisionRef CommandOne = new(DecisionKind.Command, 1);
    private static readonly DecisionRef CommandTwo = new(DecisionKind.Command, 2);
    private static readonly DecisionRef PairingOne = new(DecisionKind.Pairing, 1);

    [Fact]
    public void WhatWaitsWhenTheTabOpensMakesNoToasts()
    {
        var state = new ApprovalTrayState();

        var changed = state.Observe([CommandOne, PairingOne]);

        Assert.False(changed);
        Assert.Empty(state.Toasts);
    }

    [Fact]
    public void ARequestThatArrivesLaterBecomesAToast()
    {
        var state = new ApprovalTrayState();
        state.Observe([CommandOne]);

        var changed = state.Observe([CommandOne, CommandTwo]);

        Assert.True(changed);
        Assert.Equal([CommandTwo], state.Toasts);
    }

    [Fact]
    public void ACommandAndAPairingWithTheSameIdAreDifferentRequests()
    {
        var state = new ApprovalTrayState();
        state.Observe([CommandOne]);

        state.Observe([CommandOne, PairingOne]);

        Assert.Equal([PairingOne], state.Toasts);
    }

    [Fact]
    public void AToastGoesWhenItsRequestNoLongerWaits()
    {
        var state = new ApprovalTrayState();
        state.Observe([]);
        state.Observe([CommandOne]);

        var changed = state.Observe([]);

        Assert.True(changed);
        Assert.Empty(state.Toasts);
    }

    [Fact]
    public void NoToastWhileTheTrayIsOpenAndOpeningItClearsThem()
    {
        var state = new ApprovalTrayState();
        state.Observe([]);
        state.Observe([CommandOne]);

        state.OpenTray();
        state.Observe([CommandOne, CommandTwo]);

        Assert.True(state.TrayOpen);
        Assert.Empty(state.Toasts);
    }

    [Fact]
    public void ADismissedToastStaysGoneButTheRequestIsNotForgotten()
    {
        var state = new ApprovalTrayState();
        state.Observe([]);
        state.Observe([CommandOne]);

        state.Dismiss(CommandOne);
        state.Observe([CommandOne]);

        Assert.Empty(state.Toasts);
    }

    [Fact]
    public void OpeningDetailsClosesTheTrayAndItsToast()
    {
        var state = new ApprovalTrayState();
        state.Observe([]);
        state.Observe([CommandOne]);
        state.OpenTray();
        state.CloseTray();
        state.Observe([CommandOne, CommandTwo]);

        state.OpenDetails(CommandTwo);

        Assert.False(state.TrayOpen);
        Assert.Equal(CommandTwo, state.Details);
        Assert.Empty(state.Toasts);
    }

    [Fact]
    public void OpeningTheTrayClosesTheDetails()
    {
        var state = new ApprovalTrayState();
        state.OpenDetails(CommandOne);

        state.OpenTray();

        Assert.True(state.TrayOpen);
        Assert.Null(state.Details);
    }

    [Fact]
    public void TheRequestThePageShowsInFullGetsNoToastUntilThePageLetsGo()
    {
        var state = new ApprovalTrayState();
        state.Observe([]);
        state.SetShownInPage(CommandOne);
        state.Observe([CommandOne, CommandTwo]);

        Assert.Equal([CommandTwo], state.Toasts);

        state.SetShownInPage(null);

        Assert.Equal([CommandOne, CommandTwo], state.Toasts);
    }

    [Fact]
    public void APageThatShowsEveryHeldCommandHidesCommandToastsButNotAppRequests()
    {
        var state = new ApprovalTrayState();
        state.Observe([]);
        state.SetCommandsShownInPage(true);
        state.Observe([CommandOne, PairingOne]);

        Assert.Equal([PairingOne], state.Toasts);

        state.SetCommandsShownInPage(false);

        Assert.Equal([CommandOne, PairingOne], state.Toasts);
    }

    [Fact]
    public void NeighbourStepsThroughTheOrderAndStopsAtTheEnds()
    {
        var state = new ApprovalTrayState();
        DecisionRef[] order = [CommandOne, CommandTwo, PairingOne];
        state.OpenDetails(CommandTwo);

        Assert.Equal(PairingOne, state.Neighbour(order, 1));
        Assert.Equal(CommandOne, state.Neighbour(order, -1));

        state.Move(order, 1);

        Assert.Equal(PairingOne, state.Details);
        Assert.Null(state.Neighbour(order, 1));
    }

    [Fact]
    public void AfterADecisionTheNextRequestTakesItsPlace()
    {
        var state = new ApprovalTrayState();
        DecisionRef[] order = [CommandOne, CommandTwo, PairingOne];
        state.OpenDetails(CommandTwo);

        state.AdvanceAfterDecision(order, CommandTwo);

        Assert.Equal(PairingOne, state.Details);
    }

    [Fact]
    public void AfterDecidingTheLastRequestThePreviousOneIsShown()
    {
        var state = new ApprovalTrayState();
        DecisionRef[] order = [CommandOne, CommandTwo];
        state.OpenDetails(CommandTwo);

        state.AdvanceAfterDecision(order, CommandTwo);

        Assert.Equal(CommandOne, state.Details);
    }

    [Fact]
    public void AfterDecidingTheOnlyRequestTheDialogCloses()
    {
        var state = new ApprovalTrayState();
        state.OpenDetails(CommandOne);

        state.AdvanceAfterDecision([CommandOne], CommandOne);

        Assert.Null(state.Details);
    }

    [Fact]
    public void OutcomesShowForAFewSecondsNewestFirst()
    {
        var state = new ApprovalTrayState();
        var start = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        state.RecordOutcome(new DecisionOutcome(CommandOne, "Run tests", true, start));
        state.RecordOutcome(new DecisionOutcome(PairingOne, "App wants to connect", false, start.AddSeconds(2)));

        var shown = state.Outcomes(start.AddSeconds(3));
        Assert.Equal([PairingOne, CommandOne], shown.Select(outcome => outcome.Ref));

        var later = state.Outcomes(start.AddSeconds(6));
        Assert.Equal([PairingOne], later.Select(outcome => outcome.Ref));

        Assert.Empty(state.Outcomes(start.AddSeconds(8)));
    }

    [Fact]
    public void ChangedIsRaisedOnlyWhenSomethingChanged()
    {
        var state = new ApprovalTrayState();
        var raised = 0;
        state.Changed += () => raised++;

        state.CloseTray();
        state.CloseDetails();
        state.Dismiss(CommandOne);
        Assert.Equal(0, raised);

        state.ToggleTray();
        state.ToggleTray();
        Assert.Equal(2, raised);
    }
}
