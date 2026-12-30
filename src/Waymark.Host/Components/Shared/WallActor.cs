using Microsoft.AspNetCore.Components;
using MudBlazor;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// Something on the wall the owner acts on. One act at a time, and not cancelled with the page: what they pressed is done, even when they leave at once.
/// </summary>
public abstract class WallActor : ComponentBase
{
    [Inject]
    protected ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private ILoggerFactory Loggers { get; set; } = default!;

    protected bool Busy { get; private set; }

    protected ILogger Logger => field ??= Loggers.CreateLogger(GetType());

    protected async Task ActAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (Busy)
        {
            return;
        }

        Busy = true;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An action on the wall failed");
            Snackbar.Add("That did not work. The Live page has the details.", Severity.Error);
        }
        finally
        {
            Busy = false;
        }
    }
}
