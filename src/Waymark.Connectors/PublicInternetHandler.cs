using System.Net;
using System.Net.Sockets;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;

namespace Waymark.Connectors;

/// <summary>
/// An HTTP handler that connects to public addresses only. The check is made on the address the socket really uses, for every connection, so
/// neither a name that resolves to this network nor a redirect to it gets through.
/// </summary>
public static class PublicInternetHandler
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    public static SocketsHttpHandler Create() => new()
    {
        ConnectTimeout = ConnectTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        MaxAutomaticRedirections = 5,
        // A proxy would make the check see the proxy's address instead of the app's.
        UseProxy = false,
        ConnectCallback = ConnectAsync,
    };

    /// <summary>The addresses that may be connected to.</summary>
    /// <exception cref="ConnectorUnavailableException">The name has no public address.</exception>
    public static IReadOnlyList<IPAddress> Allowed(string host, IReadOnlyList<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        var allowed = addresses.Where(ConnectorRules.IsPublic).ToList();
        return allowed.Count > 0 ? allowed : throw new ConnectorUnavailableException($"'{host}' is not on the public internet, so Waymark does not connect to it.", notCarriedOut: true);
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var allowed = Allowed(host, await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false));
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync([.. allowed], context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
