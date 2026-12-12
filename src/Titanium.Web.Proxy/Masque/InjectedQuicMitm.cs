using System;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.Masque;

/// <summary>
///     Injected managed QUIC listener plus the HTTP/3 accept loop.
///     SOCKS UDP ASSOCIATE and CONNECT-UDP share this. A later transparent inject path can too.
///     <see cref="DisposeAsync" /> cancels the accept loop and closes the listener.
/// </summary>
internal sealed class InjectedQuicMitm : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    private readonly ConditionalWeakTable<ManagedQuicConnection, BeforeQuicAuthenticateEventArgs> _pending = new();

    internal InjectedQuicMitm(
        ProxyServer server,
        ProxyEndPoint endPoint,
        IPEndPoint virtualLocal,
        string targetHost,
        int targetPort,
        bool allowManagedStackUnderFips,
        Func<ReadOnlyMemory<byte>, IPEndPoint, CancellationToken, ValueTask> send)
    {
        var handshake = endPoint is IQuicInboundEndPoint inbound
            ? inbound.HandshakeTimeout
            : TimeSpan.FromSeconds(10);
        Listener = ManagedQuicListener.CreateInjected(
            new ManagedQuicListenerOptions
            {
                ListenEndPoint = virtualLocal,
                AllowManagedStackUnderFips = allowManagedStackUnderFips,
                HandshakeTimeout = handshake,
                ConnectionOptionsCallback = (connection, hello, token) =>
                    server.CreateInjectedQuicOptionsAsync(
                        connection, endPoint, targetHost, targetPort, hello, token, _pending),
            },
            virtualLocal,
            send,
            maximumDatagramSize: 2000);
        _accept = server.AcceptInjectedQuicConnectionsAsync(Listener, endPoint, _pending, _stop.Token);
    }

    internal ManagedQuicListener Listener { get; }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await Listener.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _accept.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The accept loop ends when the listener closes.
        }

        _stop.Dispose();
    }
}
