namespace Waymark.Host.Updates;

/// <summary>Whether a newer Waymark is known to exist. One for the whole process; the header of every open page follows it.</summary>
public sealed class UpdateStatus
{
    private volatile bool _available;

    public event Action? Changed;

    public bool Available => _available;

    /// <summary>Takes in one answer. An unknown one changes nothing, so a notice does not come and go with the network.</summary>
    public void Apply(UpdateAnswer answer)
    {
        if (answer == UpdateAnswer.Unknown || _available == (answer == UpdateAnswer.Newer))
        {
            return;
        }

        _available = answer == UpdateAnswer.Newer;
        Changed?.Invoke();
    }
}
