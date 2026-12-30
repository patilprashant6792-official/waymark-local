using System.Globalization;
using System.Text;
using Waymark.Core.Agents;

namespace Waymark.Host.Agents;

/// <summary>What the agents tool answers about a request to create or change agents, in plain text for a model. Pure, so it is tested on its own.</summary>
public static class AgentRequestText
{
    /// <summary>"create tmp-a, tmp-b" or "change reviewer", for one line.</summary>
    public static string Short(AgentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return $"{(request.Kind == AgentRequestKind.Create ? "create" : "change")} {string.Join(", ", request.Items.Select(item => item.Plan.Settings.Name))}";
    }

    public static string Report(AgentRequest request, TimeSpan left, AgentCreationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);
        var creates = request.Kind == AgentRequestKind.Create;
        var nothing = creates ? "Nothing was created." : "Nothing was changed.";
        return request.Status switch
        {
            AgentRequestStatus.Waiting => Waiting(request, left),
            AgentRequestStatus.Approved when creates => Created(request),
            AgentRequestStatus.Approved => $"Request {request.Id}: the owner approved it and {Name(request)} was changed. A task it was running then still ends with the old settings.",
            AgentRequestStatus.Denied => $"Request {request.Id}: the owner said no. {nothing} Do not send it again unless the owner asks for it.",
            AgentRequestStatus.Expired => $"Request {request.Id}: nobody decided in time. {nothing} Tell the owner, and ask again when they are there.",
            AgentRequestStatus.Withdrawn when request.Outcome is { Length: > 0 } reason => $"Request {request.Id} ended before the owner decided: {reason}. {nothing}",
            AgentRequestStatus.Withdrawn => $"Request {request.Id} was taken back. {nothing}",
            AgentRequestStatus.Outdated => $"Request {request.Id}: {Name(request)} was changed or deleted since you asked. {nothing} Look at it again (action list) before you ask anew.",
            _ => $"Request {request.Id}: {request.Status}.",
        };
    }

    private static string Name(AgentRequest request) => request.Items.Count > 0 ? $"'{request.Items[0].Plan.Settings.Name}'" : "the agent";

    private static string Waiting(AgentRequest request, TimeSpan left)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Request {request.Id} waits for the owner ({minutes} min left): {Short(request)}. {(request.Kind == AgentRequestKind.Create ? "No agent exists yet, so do not give them work." : "Nothing has changed yet.")}");
        text.AppendLine("Tell the owner it waits in Waymark under the approvals bell, then go on with other work.");
        text.Append(CultureInfo.InvariantCulture, $"Follow it: agents(action='status', requestId={request.Id}, waitSeconds={AgentDelegation.MaxWaitSeconds}). Take it back: agents(action='cancel', requestId={request.Id}).");
        return text.ToString();
    }

    private static string Created(AgentRequest request)
    {
        var made = request.Items.Where(item => item is { Picked: true, AgentId: not null }).ToList();
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Request {request.Id}: {AgentWords.Count(made.Count, "agent")} created.");
        foreach (var item in made)
        {
            var settings = item.Plan.Settings;
            var life = item.Plan.IdleMinutes is { } minutes
                ? $"temporary, deleted with its work {minutes} min after its last work ended"
                : "permanent";
            text.AppendLine(CultureInfo.InvariantCulture, $"- {settings.Name}: {life}; {settings.Model}. {(item.TaskId is { } task ? $"Its first task is #{task}." : "It has no work yet: agents(action='run', agent='" + settings.Name + "', prompt='...').")}");
        }

        if (request.Items.Where(item => !item.Picked).Select(item => item.Plan.Settings.Name).ToList() is { Count: > 0 } left)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"The owner left out: {string.Join(", ", left)}. Do not ask for them again unless the owner wants it.");
        }

        var tasks = made.Select(item => item.TaskId).OfType<long>().ToList();
        if (tasks.Count > 0)
        {
            text.AppendLine(tasks.Count == 1
                ? $"Wait for it: agents(action='status', taskId={tasks[0]}, waitSeconds={AgentDelegation.MaxWaitSeconds})."
                : $"Wait for them: agents(action='status', taskIds='{string.Join(',', tasks)}', waitSeconds={AgentDelegation.MaxWaitSeconds}).");
        }

        if (made.Any(item => item.Plan.IsTemporary))
        {
            text.AppendLine("Take what you need from a temporary agent's answers in time: they are deleted with it. Only the owner can keep one, with Keep on its page.");
        }

        return text.ToString().TrimEnd();
    }
}
