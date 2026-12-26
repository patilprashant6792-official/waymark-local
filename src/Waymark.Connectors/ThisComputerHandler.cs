using System.Net;
using System.Net.Sockets;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;

namespace Waymark.Connectors;

/// <summary>
/// An HTTP handler for one app that runs on this computer: it connects to that app's port on the loopback addresses and to nothing else. It follows
/// no redirect, asks no name server ("localhost" is the loopback addresses here, whatever a hosts file says), and refuses Waymark's own ports, or
/// an agent could reach the page where its own calls are approved.
/// </summary>
public static class ThisComputerHandler
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <param name="refusedPorts">Waymark's own ports. Checked for every session, because they may have changed since the app was connected.</param>
    /// <exception cref="ConnectorUnavailableException">The address is not on this computer, or is Waymark itself.</exception>
    public static SocketsHttpHandler Create(Uri app, IReadOnlyCollection<int> refusedPorts)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(refusedPorts);
        if (ConnectorRules.LocalAddressError(app.AbsoluteUri, refusedPorts) is { } problem)
        {
            throw new ConnectorUnavailableException(problem);
        }

        return new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout,
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectCallback = (context, ct) => ConnectAsync(app, context.DnsEndPoint, ct),
        };
    }

    private static async ValueTask<Stream> ConnectAsync(Uri app, DnsEndPoint wanted, CancellationToken ct)
    {
        // Every request goes to the app's own address; this holds should the client ever be sent to another one.
        if (wanted.Port != app.Port || !ConnectorRules.IsLocalHost(wanted.Host))
        {
            throw new ConnectorUnavailableException($"'{wanted.Host}:{wanted.Port}' is not the app that was connected, so Waymark does not connect to it.", notCarriedOut: true);
        }

        // An app often listens on one of the two only.
        IReadOnlyList<IPAddress> addresses = IPAddress.TryParse(wanted.Host.Trim('[', ']'), out var ip) ? [ip] : [IPAddress.Loopback, IPAddress.IPv6Loopback];
        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, wanted.Port, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                last = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new ConnectorUnavailableException($"Nothing answers on port {wanted.Port} of this computer. Is the app running?", last, notCarriedOut: true);
    }
}
