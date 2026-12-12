using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Masque;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    private readonly Dictionary<string, InjectedQuicMitm> _transparentQuic = new(StringComparer.Ordinal);

    private readonly System.Threading.Lock _transparentQuicGate = new();

    /// <summary>
    /// Feeds one redirected datagram to an injected listener. The local address is the origin the client addressed.
    /// The reply is handed to <paramref name="send"/>. The listener does not open a socket.
    /// Accepted connections run on the shared injected HTTP/3 loop, aimed at <paramref name="originalDestination"/>.
    /// </summary>
    internal async ValueTask HandleTransparentQuicDatagramAsync(
        ReadOnlyMemory<byte> datagram,
        IPEndPoint client,
        IPEndPoint originalDestination,
        Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask> send,
        CancellationToken cancellationToken = default)
    {
        if (!UseManagedQuicStack)
        {
            throw new ManagedStackRequiredException("Transparent UDP interception", nameof(UseManagedQuicStack));
        }

        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(originalDestination);
        ArgumentNullException.ThrowIfNull(send);
        InjectedQuicMitm mitm = TransparentMitm(originalDestination, send);
        await mitm.Listener.HandleDatagramAsync(datagram, client, cancellationToken).ConfigureAwait(false);
        await mitm.Listener.DriveAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One injected listener per original destination. The accept loop is
    /// <see cref="InjectedQuicMitm"/>, which runs <c>Http3Connection.RunAsync</c> at that destination.
    /// The leaf certificate uses client SNI, then <c>originalDestination</c> address text.
    /// </summary>
    private InjectedQuicMitm TransparentMitm(
        IPEndPoint originalDestination,
        Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask> send)
    {
        string key = originalDestination.ToString();
        lock (_transparentQuicGate)
        {
            if (_transparentQuic.TryGetValue(key, out InjectedQuicMitm? existing))
            {
                return existing;
            }

            string targetHost = originalDestination.Address.ToString();
            var endPoint = new TransparentQuicProxyEndPoint(originalDestination.Address, originalDestination.Port)
            {
                ForwardHost = targetHost,
                ForwardPort = originalDestination.Port,
            };
            var created = new InjectedQuicMitm(
                this,
                endPoint,
                originalDestination,
                targetHost,
                originalDestination.Port,
                AllowManagedStackUnderFips,
                send);
            _transparentQuic.Add(key, created);
            return created;
        }
    }

    private void DisposeTransparentQuic()
    {
        InjectedQuicMitm[] listeners;
        lock (_transparentQuicGate)
        {
            listeners = new InjectedQuicMitm[_transparentQuic.Count];
            _transparentQuic.Values.CopyTo(listeners, 0);
            _transparentQuic.Clear();
        }

        foreach (InjectedQuicMitm listener in listeners)
        {
            listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
