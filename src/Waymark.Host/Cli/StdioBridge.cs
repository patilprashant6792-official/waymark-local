using System.Collections.Concurrent;
using ModelContextProtocol.Protocol;

namespace Waymark.Host.Cli;

/// <summary>
/// Passes MCP messages between a client and Waymark without reading them, so it never has to know a tool or a new part of the protocol. A request that
/// cannot be delivered is answered here with an error the client can show, so it never waits for nothing.
/// </summary>
/// <param name="refusal">When set, nothing is sent to Waymark and every request gets this answer.</param>
/// <param name="explain">Turns a failed delivery into a message for the user.</param>
public sealed class StdioBridge(ITransport client, ITransport waymark, string? refusal, Func<Exception, string> explain, TextWriter error)
{
    // The first code of the range JSON-RPC leaves to servers.
    internal const int ErrorCode = -32000;

    private readonly ConcurrentDictionary<Task, byte> _open = new();

    /// <summary>Runs until the client closes its side, which is how a client ends a server, or <paramref name="ct"/> is cancelled.</summary>
    /// <returns>False when Waymark's side ended by itself: this process is of no use any more, and the client should start a new one.</returns>
    public async Task<bool> RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var requests = PassRequestsAsync(stop.Token);
        var answers = PassAnswersAsync(stop.Token);
        var clientEnded = await Task.WhenAny(requests, answers) == requests || ct.IsCancellationRequested;
        if (!clientEnded)
        {
            await error.WriteLineAsync("Waymark: the connection to Waymark ended.");
        }

        // Nobody is left to read an answer, so calls that are still open are given up.
        await stop.CancelAsync();
        await Task.WhenAll([requests, answers, .. _open.Keys]);
        return clientEnded;
    }

    private async Task PassRequestsAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var message in client.MessageReader.ReadAllAsync(ct))
            {
                // Not awaited: a cancel notice must overtake the call it cancels.
                var delivery = DeliverAsync(message, ct);
                _open.TryAdd(delivery, 0);
                _ = delivery.ContinueWith(done => _open.TryRemove(done, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The bridge is closing.
        }
    }

    private async Task DeliverAsync(JsonRpcMessage message, CancellationToken ct)
    {
        // Leaves the reader's loop at once, also when the transport does its first part synchronously.
        await Task.Yield();
        var problem = refusal;
        if (problem is null)
        {
            try
            {
                await waymark.SendMessageAsync(message, ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                problem = explain(ex);
            }
        }

        // Clients keep what a server writes to stderr in their log.
        await error.WriteLineAsync("Waymark: " + problem);

        // Only a request has someone waiting for an answer.
        if (message is JsonRpcRequest request)
        {
            await AnswerAsync(new JsonRpcError { Id = request.Id, Error = new JsonRpcErrorDetail { Code = ErrorCode, Message = problem } }, ct);
        }
    }

    private async Task PassAnswersAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var message in waymark.MessageReader.ReadAllAsync(ct))
            {
                await AnswerAsync(message, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The bridge is closing.
        }
        catch (IOException)
        {
            // How the SDK says that this side was closed; RunAsync reports it.
        }
    }

    private async Task AnswerAsync(JsonRpcMessage message, CancellationToken ct)
    {
        try
        {
            await client.SendMessageAsync(message, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The bridge is closing.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The client closed its side while its answer was on the way.
            await error.WriteLineAsync($"Waymark: the client is gone ({ex.GetType().Name}); an answer was dropped.");
        }
    }
}
