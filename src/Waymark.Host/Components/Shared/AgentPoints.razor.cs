using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// Left for you: the points agents could not settle. An answer becomes work for the agent that left the point, and the point goes until that work
/// ends; if it fails, the point comes back with the owner's words still in the box.
/// </summary>
public partial class AgentPoints
{
    private const int AtFirst = 3;
    private const string Field = "point-answer";

    private AgentPoint? _settled;
    private long? _answering;
    private string _draft = string.Empty;
    private string? _refused;
    private bool _all;
    private bool _busy;

    /// <summary>The open points, the ones left last first.</summary>
    [Parameter, EditorRequired]
    public IReadOnlyList<AgentPoint> Points { get; set; } = [];

    /// <summary>How many there are in all, also those too many to list.</summary>
    [Parameter]
    public int Count { get; set; }

    [Inject]
    private AgentTrailService Trail { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ILogger<AgentPoints> Logger { get; set; } = default!;

    // The one being answered stays on the page when newer points push it down.
    private IEnumerable<AgentPoint> Shown => _all ? Points : Points.Where((point, index) => index < AtFirst || point.Id == _answering);

    private async Task OpenAsync(AgentPoint point)
    {
        if (_answering == point.Id)
        {
            Close();
            return;
        }

        _answering = point.Id;
        _draft = point.Answer ?? string.Empty;
        _refused = null;
        await TypedText.FocusAsync(Js, Field, Logger);
    }

    private void Close()
    {
        _answering = null;
        _draft = string.Empty;
        _refused = null;
    }

    private Task KeyAsync(KeyboardEventArgs key) => key is { Key: "Enter", ShiftKey: false } ? SendAsync() : Task.CompletedTask;

    private Task SendAsync() =>
        ActAsync(async () =>
        {
            if (_answering is not { } id)
            {
                return;
            }

            if (await TypedText.ReadAsync(Js, Field, _draft, Logger) is not { } typed)
            {
                _refused = TypedText.Unreadable;
                return;
            }

            _draft = typed;
            var outcome = await Trail.AnswerAsync(id, typed, CancellationToken.None);
            if (outcome.Taken)
            {
                Close();
                Snackbar.Add(outcome.Message, Severity.Success);
            }
            else
            {
                _refused = outcome.Message;
            }
        });

    private Task SettleAsync(AgentPoint point) =>
        ActAsync(async () =>
        {
            if (await Trail.SettleAsync(point.Id, CancellationToken.None))
            {
                _settled = point;
                if (_answering == point.Id)
                {
                    Close();
                }
            }
        });

    private Task UndoAsync() =>
        ActAsync(async () =>
        {
            if (_settled is { } point)
            {
                await Trail.ReopenAsync(point.Id, CancellationToken.None);
                _settled = null;
            }
        });

    // Not cancelled with the page: what the owner pressed is done, even when they leave at once.
    private async Task ActAsync(Func<Task> work)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A point agents left for the owner could not be changed");
            Snackbar.Add("That did not work. The Live page has the details.", Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }
}
