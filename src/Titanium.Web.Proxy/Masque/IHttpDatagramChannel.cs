using System;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Masque;

/// <summary>
///     One UDP flow inside an HTTP tunnel. <see cref="CapsuleDatagramChannel" /> speaks capsules.
///     <c>Http3QuicDatagramChannel</c> speaks RFC 9297 HTTP datagrams on QUIC DATAGRAM frames.
/// </summary>
internal interface IHttpDatagramChannel
{
    ValueTask RunClientToTargetAsync(DatagramSend send, CancellationToken cancellationToken);

    ValueTask RunClientToTargetAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send, CancellationToken cancellationToken);

    bool TryQueueToClient(ReadOnlySpan<byte> payload);

    ValueTask WriteQueuedAsync(CancellationToken cancellationToken);
}
