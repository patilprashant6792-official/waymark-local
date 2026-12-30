using System.Globalization;

namespace Waymark.Host.Notifications;

/// <summary>
/// The words of the approval notification. It says only how many requests wait and where to decide, never what they are: a
/// notification can show on the lock screen and stays in the notification history.
/// </summary>
public static class ApprovalNoticeText
{
    public const string Title = "Waymark needs your approval";

    /// <summary>The query that makes the admin UI open its approvals tray (ApprovalBell reads it).</summary>
    public const string OpenTrayQuery = "approvals=open";

    /// <summary>The notice for what waits, or null when nothing waits.</summary>
    public static DesktopNotice? For(PendingDecisions pending, int adminPort)
    {
        if (pending.Total <= 0)
        {
            return null;
        }

        var parts = new List<string>(3);
        if (pending.Commands > 0)
        {
            parts.Add(Count(pending.Commands, "command", "commands"));
        }

        if (pending.Pairings > 0)
        {
            parts.Add(Count(pending.Pairings, "app connection", "app connections"));
        }

        if (pending.AgentRequests > 0)
        {
            parts.Add(Count(pending.AgentRequests, "request for agents", "requests for agents"));
        }

        // Commands first: they hold up the agent that is working right now. The link also opens the approvals tray over that page.
        var (path, page) = pending.Commands > 0 ? ("console", "Console") : ("approvals", "Approvals");
        var verb = pending.Total == 1 ? "is" : "are";
        var host = Host(adminPort);
        var what = parts.Count < 3 ? string.Join(" and ", parts) : $"{parts[0]}, {parts[1]} and {parts[2]}";
        var message = $"{what} {verb} waiting. Open the {page} page of Waymark at {host} to decide.";
        return new DesktopNotice(Title, message, new Uri($"http://{host}/{path}?{OpenTrayQuery}"));
    }

    /// <summary>The notice the Setup page sends to check that notifications reach the desktop.</summary>
    public static DesktopNotice Test(int adminPort)
    {
        var host = Host(adminPort);
        return new DesktopNotice(
            "Waymark test notification",
            $"Notifications work. When something waits for your approval, a notice like this tells you to open Waymark at {host}.",
            new Uri($"http://{host}/setup"));
    }

    private static string Host(int adminPort) => "localhost:" + adminPort.ToString(CultureInfo.InvariantCulture);

    private static string Count(int count, string one, string many) =>
        count.ToString(CultureInfo.InvariantCulture) + " " + (count == 1 ? one : many);
}
