using System.Globalization;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// Creates an agent in three steps: a starting shape (tools, approvals and example instructions), what it is (name checked as it is typed,
/// model, instructions), and where and how far (workspaces, file changes, who it may hand work to, budget, an optional first job). A live
/// sentence says what will be created. <see cref="AgentAdminService.CreateAsync"/> saves the agent and its first job together, or neither.
/// </summary>
public partial class AgentNew : LiveComponentBase
{
    private const string AnyWorkspace = "";

    private AgentForm? _form;
    private AgentTemplate _template = AgentTemplates.All[0];
    private IReadOnlyList<string> _workspaces = [];
    private IReadOnlyList<AgentDefinition> _agents = [];
    private IReadOnlyDictionary<long, string> _slugs = new Dictionary<long, string>();
    private AgentNameStatus _nameStatus = AgentNameStatus.Empty;
    private bool _scheduled;
    private AgentJobForm? _jobForm;
    private IReadOnlyList<string> _errors = [];
    private AgentForm? _refused;
    private AgentJobForm? _refusedJob;
    private IReadOnlyList<string> _jobErrors = [];
    private bool _showTools;
    private bool _showLimits;
    private bool _busy;
    private int _nameCheck;

    /// <summary>The template to start from (memory, reader, editor, orchestrator, blank); the first when missing or unknown.</summary>
    [SupplyParameterFromQuery(Name = "from")]
    public string? From { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;
    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentNew> Logger { get; set; } = default!;

    private IReadOnlyList<WmOption<string>> ProviderOptions =>
        [.. Admin.Providers.Select(provider => new WmOption<string>(provider.Id, provider.DisplayName))];

    private static IReadOnlyList<WmOption<AgentApprovalMode>> ApprovalOptions { get; } =
    [
        new(AgentApprovalMode.Ask, "Ask me first"),
        new(AgentApprovalMode.Auto, "Run at once"),
    ];

    private static IReadOnlyList<WmOption<AgentKind>> KindOptions { get; } =
    [
        new(AgentKind.Task, "Single tasks"),
        new(AgentKind.Conversation, "Conversations"),
    ];
    private static IReadOnlyList<WmOption<bool>> WhenOptions { get; } =
    [
        new(false, "Only when asked"),
        new(true, "On a schedule too"),
    ];

    private IReadOnlyList<WmOption<string>> JobWorkspaceOptions
    {
        get
        {
            IEnumerable<string> names = _form is { Workspaces.Count: > 0 } form ? form.Workspaces.Order(StringComparer.Ordinal) : _workspaces;
            return [new WmOption<string>(AnyWorkspace, "Any (the agent picks)"), .. names.Select(name => new WmOption<string>(name, name))];
        }
    }

    private bool ChangesFiles => _form is { } form && form.Tools.Any(tool => tool.StartsWith("file_", StringComparison.Ordinal) || tool.StartsWith("folder_", StringComparison.Ordinal));

    private long? BudgetValue => _form is { } form && long.TryParse(form.DailyTokenBudget.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>What went wrong: the page did not load, or what the last Create refused while the fields are still as they were then.</summary>
    private IReadOnlyList<string> Errors => _refused is null || (_form?.SameAs(_refused) == true && _jobForm == _refusedJob) ? _errors : [];

    private IReadOnlyList<SentencePart> Sentence
    {
        get
        {
            if (_form is not { } form)
            {
                return [];
            }

            // A job saved switched off starts nothing, so the sentence leaves it out.
            var when = "you or another agent asks";
            if (_jobForm is { Enabled: true } && _jobForm.ToSettings().Settings is { } job)
            {
                when = $"its schedule comes round ({AgentJobRules.ShortDescribe(job)}) or someone asks";
            }

            var names = _agents.Where(agent => form.Delegates.Contains(agent.Id)).Select(agent => agent.Name).ToList();
            return AgentsView.Sentence(form, when, AgentsView.DoesText(form.Tools), names);
        }
    }

    protected override async Task OnInitializedAsync()
    {
        try
        {
            _workspaces = [.. (await Admin.WorkspacesAsync(Cancel)).Select(workspace => workspace.Name)];
            _agents = [.. (await Admin.OverviewAsync(Cancel)).Select(row => row.Agent).Where(agent => agent.BuiltIn is not { Retired: true }).OrderBy(agent => agent.Name, StringComparer.Ordinal)];
            _slugs = await Connect.SlugsAsync(Cancel);
            _form = AgentForm.From(Admin.NewSettings());
            UseTemplate(AgentTemplates.Find(From));
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The new agent page could not be loaded");
            _errors = ["The page could not be loaded. The Live page has the details."];
        }
    }

    /// <summary>Takes a template's tools and approvals; its instructions and its news replace a field only while the owner has not written their own.</summary>
    private void UseTemplate(AgentTemplate template)
    {
        if (_form is not { } form)
        {
            return;
        }

        var untouched = form.Instructions.Length == 0 || form.Instructions == _template.ExampleInstructions;
        var newsUntouched = form.News.Length == 0 || form.News == _template.ExampleNews;
        _template = template;
        // A blank start has no tools: the owner picks each one.
        form.Tools.Clear();
        if (template.Profile is { } profile)
        {
            form.Tools.UnionWith(AgentToolProfiles.Resolve(profile, Admin.Tools));
        }

        form.ApprovalMode = template.ApprovalMode;
        if (untouched)
        {
            form.Instructions = template.ExampleInstructions;
        }

        if (newsUntouched)
        {
            form.News = template.ExampleNews;
        }

        // The open tool list follows the shape; a blank start opens it, as it has nothing picked to show.
        _showTools = template.Profile is null;
    }

    private void ChangeProvider(string provider)
    {
        if (_form is null || _form.Provider == provider)
        {
            return;
        }

        _form.Provider = provider;
        _form.Model = Admin.Providers.FirstOrDefault(p => p.Id == provider)?.DefaultModel ?? string.Empty;
    }

    private async Task NameChangedAsync(string name)
    {
        if (_form is null)
        {
            return;
        }

        _form.Name = name;
        var check = ++_nameCheck;
        try
        {
            var status = await Admin.NameStatusAsync(name, null, Cancel);

            // Typing on while an earlier check ran: only the latest answer counts.
            if (check == _nameCheck)
            {
                _nameStatus = status;
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The agent name could not be checked");
        }
    }

    private void SetScheduled(bool scheduled)
    {
        _scheduled = scheduled;
        _jobErrors = [];
        _jobForm = scheduled
            ? new AgentJobForm { Name = "daily-pass", Cron = "0 9 * * 1-5", Kind = AgentJobForm.CronKind, TimeZone = AgentJobRules.DefaultTimeZone, Enabled = true }
            : null;
    }

    private static void Toggle<T>(HashSet<T> set, T value)
    {
        if (!set.Remove(value))
        {
            set.Add(value);
        }
    }

    // What Create found wrong stays until the owner changes something: then it may no longer be true.
    private void Refuse(IReadOnlyList<string> errors)
    {
        _errors = errors;
        _refused = _form?.Copy();
        _refusedJob = _jobForm is { } job ? job with { } : null;
    }

    private async Task CreateAsync(bool giveWork)
    {
        if (_form is not { } form)
        {
            return;
        }

        var (settings, formErrors) = form.ToSettings();
        AgentJobSettings? job = null;
        var errors = new List<string>(formErrors);
        if (_jobForm is { } jobForm)
        {
            var (jobSettings, jobErrors) = jobForm.ToSettings();
            job = jobSettings;
            _jobErrors = jobErrors;
            errors.AddRange(jobErrors.Select(error => $"Schedule: {error}"));
        }

        if (settings is null || errors.Count > 0)
        {
            Refuse(errors);
            return;
        }

        _busy = true;
        _errors = [];
        try
        {
            var result = await Admin.CreateAsync(settings, job, Cancel);
            if (!result.Created)
            {
                Refuse(result.Errors);
                return;
            }

            var agent = result.Agent!;
            Snackbar.Add(result.Job is { } saved ? $"Created {agent.Name} with the job {saved.Settings.Name}." : $"Created {agent.Name}.", Severity.Success);
            Navigation.NavigateTo(giveWork && agent.Settings.Enabled
                ? $"agents?give={agent.Id.ToString(CultureInfo.InvariantCulture)}"
            : AgentSections.Work.Href(agent.Id));
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The agent could not be created");
            Refuse(["The agent could not be created. The Live page has the details."]);
        }
        finally
        {
            _busy = false;
        }
    }
}
