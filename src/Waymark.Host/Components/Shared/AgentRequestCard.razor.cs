using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>Decides one request to create or change agents. An approval that cannot be carried out says why, and the request goes on waiting when it still can.</summary>
public partial class AgentRequestCard : LiveComponentBase
{
    private readonly HashSet<int> _picked = [];
    private readonly Dictionary<string, AgentWeekSpend> _spend = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<long, string> _names = new Dictionary<long, string>();
    private long _sharedLimit;
    private string _who = AgentChatView.UnknownClient;
    private string? _problem;
    private long? _shown;
    private bool _busy;

    [Parameter, EditorRequired]
    public AgentRequest Request { get; set; } = default!;

    /// <summary>Drawn inside the details dialog: no card frame of its own.</summary>
    [Parameter]
    public bool Embedded { get; set; }

    /// <summary>Raised after a decision, or when the request turned out to be over, so the page can reload.</summary>
    [Parameter]
    public EventCallback OnDecided { get; set; }

    /// <summary>Raised with the decision when it was recorded.</summary>
    [Parameter]
    public EventCallback<bool> OnDecision { get; set; }

    [Inject]
    private AgentRequests Requests { get; set; } = default!;

    [Inject]
    private IAgentStore Agents { get; set; } = default!;

    [Inject]
    private HomeFactsService Facts { get; set; } = default!;

    [Inject]
    private AgentSpending Spending { get; set; } = default!;

    [Inject]
    private AgentTemporaryBudget Temporary { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentRequestCard> Logger { get; set; } = default!;

    private bool IsChange => Request.Kind == AgentRequestKind.Update;

    protected override async Task OnParametersSetAsync()
    {
        if (_shown == Request.Id)
        {
            return;
        }

        // Another request in the same card: what was picked or said belongs to the one before.
        _shown = Request.Id;
        _problem = null;
        _picked.Clear();
        _picked.UnionWith(Request.Items.Select(item => item.Position));
        _who = AgentRequestView.Who(Request.RequestedBy);
        try
        {
            _names = (await Agents.ListAsync(Cancel)).ToDictionary(agent => agent.Id, agent => agent.Name);
            if (Request.MakerAgentId is null && await Facts.ClientNameAsync(Request.RequestedBy, Cancel) is var name && name != HomeFactsService.UnknownClient)
            {
                _who = name;
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The names for agent request {RequestId} could not be read", Request.Id);
        }

        await LoadSpendAsync();
    }

    // What a model costs, going by what the agents that are there do.
    private async Task LoadSpendAsync()
    {
        try
        {
            _sharedLimit = (await Temporary.TodayAsync(Cancel)).Limit;
            foreach (var provider in Request.Items.Select(item => item.Plan.Settings.Provider).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _spend[provider] = await AgentWeekSpend.LoadAsync(Spending, null, provider, Cancel);
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            // The request can be decided without it.
            Logger.LogWarning(ex, "What the agents of request {RequestId} would cost could not be worked out", Request.Id);
        }
    }

    private string? CostOf(AgentPlan plan) => AgentRequestView.CostText(plan, _spend.GetValueOrDefault(plan.Settings.Provider), _sharedLimit);

    private string? NameOf(long id) => _names.GetValueOrDefault(id);

    private void Pick(int position, bool on)
    {
        if (on)
        {
            _picked.Add(position);
        }
        else
        {
            _picked.Remove(position);
        }
    }

    private async Task DecideAsync(bool approve)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _problem = null;
        try
        {
            // The decision is the owner's and must not be lost because the page was closed: no page token here.
            var result = approve
                ? await Requests.ApproveAsync(Request.Id, IsChange ? null : _picked, CancellationToken.None)
                : new AgentDecisionResult(await Requests.DenyAsync(Request.Id, CancellationToken.None), "This request no longer waited.");
            if (result.Done)
            {
                await OnDecision.InvokeAsync(approve);
            }
            else if (result.StillWaits)
            {
                _problem = result.Problem;
                return;
            }
            else
            {
                Snackbar.Add(result.Problem ?? "This request no longer waited.", Severity.Warning);
            }

            await OnDecided.InvokeAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(ex, "The decision on agent request {RequestId} could not be carried out", Request.Id);
            _problem = "That did not work, and nothing was created or changed. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }
}
