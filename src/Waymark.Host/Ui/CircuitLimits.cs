using Microsoft.AspNetCore.SignalR;

namespace Waymark.Host.Ui;

/// <summary>
/// What the admin pages may send in one message. SignalR's own limit is 32 KB: a pasted task near its 20,000 characters is larger, and the
/// connection then drops with the text lost. Only this computer reaches the admin pages, so the larger limit opens nothing to the outside.
/// </summary>
public static class CircuitLimits
{
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    public static void Apply(HubOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.MaximumReceiveMessageSize = MaxMessageBytes;
    }
}
