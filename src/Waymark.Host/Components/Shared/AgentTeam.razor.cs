using Microsoft.AspNetCore.Components;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The Team side of Base camp. What is shown comes from the page; which agent is picked, which are ticked and what is folded is kept here, so a
/// refresh of the page never closes or moves anything.
/// </summary>
public partial class AgentTeam
{
    private const int RowCairns = 5;

    // "Ends in 21 min" and "22 min ago" go on by themselves.
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(20);

    private readonly HashSet<long> _picks = [];
    private readonly HashSet<string> _folded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unfolded = new(StringComparer.Ordinal);
    private AgentTeamGroup? _group;
    private AgentTeamSort _sort;
    private long? _picked;
    private long? _linked;
    private ITimer? _timer;

    /// <summary>Every agent there is.</summary>
    [Parameter, EditorRequired]
    public IReadOnlyList<AgentTeamMember> Members { get; set; } = [];

    /// <summary>The agents the search found; null without a search.</summary>
    [Parameter]
    public IReadOnlySet<long>? Matching { get; set; }

    /// <summary>What the owner typed into the search.</summary>
    [Parameter]
    public string? Query { get; set; }

    [Parameter]
    public AgentTeamFilter Filter { get; set; }

    /// <summary>The agent a link names.</summary>
    [Parameter]
    public long? Who { get; set; }

    /// <summary>The last day of each agent, by its id.</summary>
    [Parameter]
    public IReadOnlyDictionary<long, IReadOnlyList<CairnDrawing?>> Cairns { get; set; } = new Dictionary<long, IReadOnlyList<CairnDrawing?>>();

    /// <summary>The newest report of each agent on the wall.</summary>
    [Parameter]
    public IReadOnlyDictionary<long, WallPost> LastPosts { get; set; } = new Dictionary<long, WallPost>();

    [Parameter]
    public IReadOnlyList<AgentJob> Jobs { get; set; } = [];

    /// <summary>The workspaces that let Waymark's own agents in.</summary>
    [Parameter]
    public IReadOnlyList<string> WaymarkWorkspaces { get; set; } = [];

    /// <summary>The models offered for several agents at once.</summary>
    [Parameter]
    public IReadOnlyList<AgentModelInfo> Models { get; set; } = [];

    /// <summary>What all temporary agents spent today, and the budget they share.</summary>
    [Parameter]
    public (long Spent, long Limit) Shared { get; set; }

    /// <summary>The names of the clients that made agents, by their id.</summary>
    [Parameter]
    public IReadOnlyDictionary<string, string> Makers { get; set; } = new Dictionary<string, string>();

    /// <summary>What each agent cost lately; an agent that did nothing has none.</summary>
    [Parameter]
    public IReadOnlyDictionary<long, SpendOfAgent> Spend { get; set; } = new Dictionary<long, SpendOfAgent>();
    [Parameter]
    public bool Busy { get; set; }

    [Parameter]
    public EventCallback<AgentTeamFilter> OnFilter { get; set; }

    /// <summary>The owner wants everyone back: no search and no filter.</summary>
    [Parameter]
    public EventCallback OnEveryone { get; set; }

    [Parameter]
    public EventCallback<(AgentDefinition Agent, bool On)> OnEnabled { get; set; }

    [Parameter]
    public EventCallback<AgentDefinition> OnDuplicate { get; set; }

    [Parameter]
    public EventCallback<AgentDefinition> OnDelete { get; set; }

    [Parameter]
    public EventCallback<AgentDefinition> OnKeep { get; set; }

    [Parameter]
    public EventCallback<(IReadOnlyCollection<long> Ids, AgentManyChange Change)> OnMany { get; set; }

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    /// <summary>What the chips count: the group and the search narrow it, the chips themselves do not.</summary>
    private IReadOnlyList<AgentTeamMember> InScope => [.. Members.Where(member => (_group is null || member.Group == _group) && (Matching is null || Matching.Contains(member.Id)))];

    private IReadOnlyList<AgentTeamSection> Sections => AgentTeamView.Sections(InScope, null, Filter, _sort);

    protected override void OnInitialized() => _timer = Time.CreateTimer(_ => Redraw(), null, Every, Every);

    protected override void OnParametersSet()
    {
        if (Who != _linked)
        {
            // Taken once per link, so the owner's next click stays.
            _linked = Who;
            _picked = Who ?? _picked;
        }

        // One that was deleted cannot be changed any more.
        _picks.IntersectWith(Members.Select(member => member.Id));
        if (_group is { } group && Members.All(member => member.Group != group))
        {
            _group = null;
        }
    }

    private bool IsShown(AgentTeamMember member) => (Matching is null || Matching.Contains(member.Id)) && AgentTeamView.Fits(member, Filter);

    private static AgentTeamMode ModeOf(AgentTeamFilter filter) => filter switch
    {
        AgentTeamFilter.NeedsYou => AgentTeamMode.NeedsYou,
        AgentTeamFilter.Working => AgentTeamMode.Working,
        AgentTeamFilter.Off => AgentTeamMode.Off,
        _ => AgentTeamMode.Idle,
    };

    private string? MakerOf(AgentDefinition agent) => agent.MadeBy is { } maker ? AgentRequestView.Who(maker, Makers) : null;

    private async Task ChangeAsync(AgentManyChange change)
    {
        // The first line of a list only names it.
        if (change is { On: null, DailyTokens: null } && string.IsNullOrEmpty(change.Model))
        {
            return;
        }

        await OnMany.InvokeAsync(([.. _picks], change));
    }

    private async Task ShowEveryoneAsync()
    {
        _group = null;
        await OnEveryone.InvokeAsync();
    }

    private static void Toggle<T>(HashSet<T> set, T value)
    {
        if (!set.Remove(value))
        {
            set.Add(value);
        }
    }

    private void Redraw()
    {
        try
        {
            _ = InvokeAsync(StateHasChanged);
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        GC.SuppressFinalize(this);
    }
}
