namespace Waymark.Host.Updates;

/// <summary>Whether Waymark asks GitHub if main has moved on. On by default; Waymark:Updates:Check=false stops the calls and the notice.</summary>
public sealed record UpdateOptions(bool Check)
{
    public const string CheckKey = "Waymark:Updates:Check";

    public static UpdateOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var value = configuration[CheckKey];
        if (string.IsNullOrWhiteSpace(value))
        {
            return new UpdateOptions(true);
        }

        return bool.TryParse(value, out var check)
            ? new UpdateOptions(check)
            : throw new InvalidOperationException($"{CheckKey} must be true or false.");
    }
}
