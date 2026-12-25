using System.Collections.Concurrent;
using Microsoft.AspNetCore.WebUtilities;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;

namespace Waymark.Host.Connectors;

public enum ConnectorAttemptStatus
{
    /// <summary>Waymark talks to the app.</summary>
    Working,

    /// <summary>The app's sign-in page is ready and waits for the owner.</summary>
    WaitingForOwner,
    Connected,
    Failed
}

/// <summary>
/// One try to connect an app, kept in memory until it ends. What the owner typed and what the app hands out stay here and reach the database only
/// when the connection works, so a try that fails leaves nothing behind.
/// </summary>
public sealed class ConnectorAttempt(Func<ConnectorAttempt, Task> changed, DateTimeOffset expiresUtc) : IConnectorSignInPage, IConnectorSecrets
{
    private readonly ConcurrentDictionary<string, string> _secrets = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<ConnectorSignInAnswer> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Guid Id { get; } = Guid.NewGuid();

    public DateTimeOffset ExpiresUtc { get; } = expiresUtc;

    public ConnectorAttemptStatus Status { get; private set; } = ConnectorAttemptStatus.Working;

    /// <summary>What it does now, for the owner, when that takes longer than a moment.</summary>
    public string? Step { get; private set; }
    /// <summary>The app's sign-in page, once it is known.</summary>
    public Uri? Page { get; private set; }

    /// <summary>The one-time value the app has to send back with the owner; it tells whose sign-in an answer belongs to.</summary>
    public string? State { get; private set; }

    public string? Error { get; private set; }

    public long? ConnectorId { get; private set; }

    public bool IsOver => Status is ConnectorAttemptStatus.Connected or ConnectorAttemptStatus.Failed;

    internal CancellationTokenSource Cancellation { get; } = new();

    internal IReadOnlyDictionary<string, string> Secrets => _secrets;

    public async Task<ConnectorSignInAnswer> ShowAsync(Uri page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Scheme != Uri.UriSchemeHttps)
        {
            throw new ConnectorUnavailableException("The app's sign-in page is not a secure (https) page.");
        }

        // Without a state nothing would tie an answer to this try, and anyone's link could end it.
        if (QueryHelpers.ParseQuery(page.Query).GetValueOrDefault("state").ToString() is not { Length: > 0 } state)
        {
            throw new ConnectorUnavailableException("The app's sign-in page carries no state, so its answer could not be trusted.");
        }

        Page = page;
        State = state;
        Status = ConnectorAttemptStatus.WaitingForOwner;
        await changed(this).ConfigureAwait(false);
        var answer = await _answer.Task.WaitAsync(ct).ConfigureAwait(false);
        Status = ConnectorAttemptStatus.Working;
        await changed(this).ConfigureAwait(false);
        return answer;
    }

    Task<string?> IConnectorSecrets.ReadAsync(string kind, CancellationToken ct) => Task.FromResult(_secrets.GetValueOrDefault(kind));

    Task IConnectorSecrets.WriteAsync(string kind, string value, CancellationToken ct)
    {
        _secrets[kind] = value;
        return Task.CompletedTask;
    }

    internal void Keep(string kind, string value) => _secrets[kind] = value;

    /// <summary>The owner came back. False when this try no longer waits (a link used twice).</summary>
    internal bool Answer(ConnectorSignInAnswer answer) => Status == ConnectorAttemptStatus.WaitingForOwner && _answer.TrySetResult(answer);

    internal bool Refuse(string reason) => Status == ConnectorAttemptStatus.WaitingForOwner && _answer.TrySetException(new ConnectorUnavailableException(reason));

    internal Task StepAsync(string step)
    {
        Step = step;
        return changed(this);
    }
    internal Task ConnectedAsync(long connectorId)
    {
        ConnectorId = connectorId;
        Status = ConnectorAttemptStatus.Connected;
        _secrets.Clear();
        return changed(this);
    }

    internal Task FailedAsync(string error)
    {
        Error = error;
        Status = ConnectorAttemptStatus.Failed;
        _secrets.Clear();
        return changed(this);
    }
}
