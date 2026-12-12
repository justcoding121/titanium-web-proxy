using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic;

namespace Titanium.Web.Proxy.Masque;

/// <summary>
///     Long-header QUIC starts a terminated connection. Short-header packets stay on that connection.
///     Anything else, including ordinary UDP, stays on the socket relay.
/// </summary>
internal static class QuicDatagramShape
{
    internal static bool Owns(ReadOnlySpan<byte> payload, bool connectionStarted)
    {
        if (payload.IsEmpty)
        {
            return false;
        }

        var first = payload[0];
        if ((first & 0x80) != 0)
        {
            return connectionStarted || payload.Length >= 1200;
        }

        return connectionStarted && (first & 0xC0) == 0x40;
    }
}

/// <summary>
///     Managed-stack switch for one CONNECT-UDP relay. Null keeps every datagram on the socket.
///     <see cref="TargetHost" /> is the CONNECT-UDP path hostname, not the resolved address.
/// </summary>
internal sealed class ConnectUdpQuicSetup
{
    internal ConnectUdpQuicSetup(
        ProxyServer server,
        Models.ProxyEndPoint endPoint,
        string targetHost,
        int targetPort,
        bool allowManagedStackUnderFips)
    {
        Server = server;
        EndPoint = endPoint;
        TargetHost = targetHost;
        TargetPort = targetPort;
        AllowManagedStackUnderFips = allowManagedStackUnderFips;
    }

    internal ProxyServer Server { get; }

    internal Models.ProxyEndPoint EndPoint { get; }

    internal string TargetHost { get; }

    internal int TargetPort { get; }

    internal bool AllowManagedStackUnderFips { get; }
}

/// <summary>Denied CONNECT-UDP, or the optional inner-QUIC terminator for an admitted tunnel.</summary>
internal readonly struct ConnectUdpMitmChoice
{
    internal bool Denied { get; init; }

    internal ConnectUdpQuicSetup? Setup { get; init; }
}

/// <summary>One injected listener for the target of a CONNECT-UDP tunnel.</summary>
internal sealed class ConnectUdpQuic : IAsyncDisposable
{
    private readonly IPEndPoint _target;
    private readonly ConnectUdpQuicSetup _setup;
    private readonly IPEndPoint _remote = new(IPAddress.Loopback, 1);
    private InjectedQuicMitm? _mitm;

    internal ConnectUdpQuic(IPEndPoint target, ConnectUdpQuicSetup setup)
    {
        _target = target;
        _setup = setup;
    }

    internal bool Owns(ReadOnlySpan<byte> payload) => QuicDatagramShape.Owns(payload, _mitm is not null);

    internal async ValueTask HandleAsync(ReadOnlyMemory<byte> payload, Action<ReadOnlyMemory<byte>> reply, CancellationToken cancellationToken)
    {
        if (_mitm is null)
        {
            _mitm = new InjectedQuicMitm(
                _setup.Server,
                _setup.EndPoint,
                _target,
                _setup.TargetHost,
                _setup.TargetPort,
                _setup.AllowManagedStackUnderFips,
                (datagram, _, _) =>
                {
                    reply(datagram);
                    return ValueTask.CompletedTask;
                });
        }

        await _mitm.Listener.HandleDatagramAsync(payload, _remote, cancellationToken).ConfigureAwait(false);
        await _mitm.Listener.DriveAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_mitm is not null)
        {
            await _mitm.DisposeAsync().ConfigureAwait(false);
        }
    }
}
