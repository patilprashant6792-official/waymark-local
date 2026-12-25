using Microsoft.AspNetCore.Components;
using Waymark.Core.Connectors;
using Waymark.Host.Components.Shared;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>Connects one shipped app, or signs in again to any connected one: what its agent may do, the sign-in or what is installed, then how it goes.</summary>
public partial class ConnectorSetup : LiveComponentBase
{
    private readonly Dictionary<string, string> _fields = new(StringComparer.Ordinal);
    private ConnectorManifest? _manifest;
    private Connector? _existing;
    private ConnectorAttempt? _attempt;
    private ConnectorAccess _access = ConnectorAccess.Look;
    private IReadOnlyList<string> _errors = [];
    private string? _failure;
    private string? _loadError;
    private string? _shown;
    private string? _token;
    private string? _clientId;
    private string? _clientSecret;
    private bool _loaded;
    private bool _busy;

    [Parameter]
    public string Slug { get; set; } = string.Empty;

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;

    [Inject]
    private ILogger<ConnectorSetup> Logger { get; set; } = default!;

    /// <summary>It is connected or signed out: the owner's choices about it stay, only the sign-in is new.</summary>
    private bool Again => _existing is { State: not ConnectorState.Disconnected };

    /// <summary>Set for an app that is installed here.</summary>
    private LocalApp? App => _manifest?.Local;

    private string Title => App is not null ? Again ? $"Install {Name} again" : $"Install {Name}" : Again ? $"Sign in to {Name} again" : $"Connect {Name}";
    /// <summary>Where the owner came from: the app's own page when only the sign-in is new.</summary>
    private string BackTo => Again && _existing is { } existing ? ConnectorLinks.Item(existing.Id) : ConnectorLinks.All;
    private string Name => _manifest?.Name ?? _existing?.Name ?? Slug;

    private string AgentName => ConnectorRules.AgentNameOf(Slug, _manifest is null ? ConnectorSource.Address : ConnectorSource.Shipped);

    private string ModelName => _manifest?.Agent?.Model ?? ConnectorManifests.DefaultModel;

    private long DailyTokens => _manifest?.Agent?.DailyTokens ?? ConnectorManifests.DefaultDailyTokens;

    private ConnectorSignIn SignIn => _manifest?.SignInKind ?? _existing?.SignIn ?? ConnectorSignIn.None;

    private string? KeepText => Again ? "Leave empty to keep the one that is stored" : null;

    protected override async Task OnParametersSetAsync()
    {
        if (_shown == Slug)
        {
            return;
        }

        _shown = Slug;
        _loaded = false;
        _attempt = null;
        _errors = [];
        _failure = null;
        _access = ConnectorAccess.Look;
        ForgetTyped();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            _manifest = Connect.Catalog.Find(Slug);
            _existing = Slug.Length == 0 ? null : await Connect.FindAsync(Slug, Cancel);
            _loadError = null;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The connector {Connector} could not be read", Slug);
            _loadError = "The connector could not be read. The Live page has the details.";
        }

        _loaded = true;
    }

    private async Task StartAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _failure = null;
        try
        {
            var started = await Connect.StartAsync(
                new ConnectRequest(Slug, _access, _token, _clientId, _clientSecret, new Dictionary<string, string>(_fields)), Cancel);
            _errors = started.Errors;
            _attempt = started.Attempt;
            if (_attempt is not null)
            {
                ForgetTyped();
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Connecting {Connector} could not start", Slug);
            _failure = "That did not work. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task BackToForm()
    {
        if (_attempt is { } attempt)
        {
            Connect.Cancel(attempt.Id);
            _attempt = null;
        }

        await LoadAsync();
    }

    // A secret stays on the page no longer than it takes to send it.
    private void ForgetTyped()
    {
        _token = _clientId = _clientSecret = null;
        _fields.Clear();
    }
}
