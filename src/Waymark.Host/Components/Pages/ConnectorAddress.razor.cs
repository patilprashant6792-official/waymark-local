using Microsoft.AspNetCore.Components;
using Waymark.Core.Connectors;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Connectors;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// Connects an open app that is not on Waymark's list, by the address of its MCP server. Apps that need a sign-in are left out until that is
/// designed (docs/design/connections-with-sign-in.md).
/// </summary>
public partial class ConnectorAddress : LiveComponentBase
{
    private static IReadOnlyList<WmOption<bool>> Places { get; } = [new(false, "On the internet"), new(true, "On this computer")];
    private ConnectorAttempt? _attempt;
    private IReadOnlyList<string> _errors = [];
    private string? _failure;
    private ConnectorAccess _access = ConnectorAccess.Look;
    private string _address = string.Empty;
    private string _name = string.Empty;
    private string _does = string.Empty;
    private bool _local;
    private bool _busy;

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;

    [Inject]
    private ILogger<ConnectorAddress> Logger { get; set; } = default!;

    // What was wrong was said about the other place; the text already typed stays.
    private void ChoosePlace(bool local)
    {
        _local = local;
        _errors = [];
        _failure = null;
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
            var started = await Connect.StartAsync(new ConnectRequest(_name, _access, Address: new NewAddress(_address, _does, ConnectorSignIn.None, _local)), Cancel);
            _errors = started.Errors;
            _attempt = started.Attempt;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Connecting an app by its address could not start");
            _failure = "That did not work. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }

    private void BackToForm()
    {
        if (_attempt is { } attempt)
        {
            Connect.Cancel(attempt.Id);
            _attempt = null;
        }
    }
}
