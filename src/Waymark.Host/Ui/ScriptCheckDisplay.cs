using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;

namespace Waymark.Host.Ui;

/// <summary>How a script check reads on the approval card: the words and the status of each verdict, kept apart from the markup so they can be tested.</summary>
public static class ScriptCheckDisplay
{
    /// <summary>Under every verdict: what it is worth, and whose decision the run stays.</summary>
    public const string AdviceLine = "Advice from a model that read only this text. Approving or denying stays yours.";

    public const string EditedLine = "This was said about the script before your edit, not about the text shown now.";

    /// <summary>Beside the verdict, also while its reasons are folded.</summary>
    public const string AdviceShort = "Advice only, you decide";

    /// <summary>Beside the button, before anything was asked: what pressing it does, and what leaves this computer.</summary>
    public static string Lead { get; } =
        $"{ScriptCheckRules.AgentName} says whether it looks safe. The script goes to your model provider, known secrets hidden.";

    public static string SwitchedOffLine { get; } = $"{ScriptCheckRules.AgentName} can read this script for you, but it is switched off.";

    public static string CheckingLine { get; } = $"{ScriptCheckRules.AgentName} is reading the script";

    /// <summary>Status is never colour alone: safe is healthy, caution asks for attention, dangerous is the failed look, and 'could not tell' is neither good nor bad.</summary>
    public static StatusState StateOf(ScriptVerdictLevel level) => level switch
    {
        ScriptVerdictLevel.Safe => StatusState.Healthy,
        ScriptVerdictLevel.Caution => StatusState.Attention,
        ScriptVerdictLevel.Dangerous => StatusState.Failed,
        _ => StatusState.Off,
    };

    /// <summary>
    /// How the stated reason compares with the script: a reason that fits is the healthy look, one that says less asks for attention, one that does
    /// not fit is the failed look, and 'none given' or 'could not tell' is neither good nor bad.
    /// </summary>
    public static StatusState StateOf(ScriptPurposeMatch match) => match switch
    {
        ScriptPurposeMatch.Matches => StatusState.Healthy,
        ScriptPurposeMatch.Partly => StatusState.Attention,
        ScriptPurposeMatch.Differs => StatusState.Failed,
        _ => StatusState.Off,
    };

    /// <summary>
    /// Whether the card shows at once what the verdict rests on. Only a safe script whose reason fits is folded to its verdict and one sentence; everything
    /// else is something to read before deciding.
    /// </summary>
    public static bool OpensReasons(ScriptVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        return verdict.Level != ScriptVerdictLevel.Safe || verdict.Purpose != ScriptPurposeMatch.Matches;
    }

    /// <summary>Whether the card offers to ask (again): nothing was asked, the last check failed, or the text changed since the last one and none runs.</summary>
    public static bool OffersCheck(ScriptCheckView view, string? script)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view.State switch
        {
            ScriptCheckState.Ready or ScriptCheckState.Failed => true,
            ScriptCheckState.Done => !view.IsFor(script),
            _ => false,
        };
    }

    /// <summary>The words on the button for that offer.</summary>
    public static string CheckLabel(ScriptCheckView view, string? script)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view.State switch
        {
            ScriptCheckState.Done when !view.IsFor(script) => "Check the edited script",
            ScriptCheckState.Failed => "Check again",
            _ => "Check this script",
        };
    }
}
