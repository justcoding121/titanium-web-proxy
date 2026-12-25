using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Quic.Tests;

internal sealed class FaultOnceTransport : IUdpPacketTransport, IBatchReceiveUdpTransport
{
    private readonly IUdpPacketTransport _inner;

    private readonly IBatchReceiveUdpTransport? _batch;

    private readonly ConcurrentDictionary<IPEndPoint, int> _sentByDestination = new();

    private int _datagramsSent;

    private int _failNextSend;

    private int _failNextSendMinCount = 1;

    private int _sendFaults;

    private Exception? _nextSendError;

    public FaultOnceTransport(IUdpPacketTransport inner)
    {
        _inner = inner;
        _batch = inner as IBatchReceiveUdpTransport;
    }

    public int DatagramsSent => Volatile.Read(ref _datagramsSent);

    public int SendFaults => Volatile.Read(ref _sendFaults);

    public IPEndPoint LocalEndpoint => _inner.LocalEndpoint;

    public int MaximumDatagramSize => _inner.MaximumDatagramSize;

    public bool DatagramPending => _inner.DatagramPending;

    public int ReceiveBufferBytes => _inner.ReceiveBufferBytes;

    public int SendBufferBytes => _inner.SendBufferBytes;

    public int PathProbeLimit => _inner.PathProbeLimit;

    public bool HasBufferedDatagrams => _batch?.HasBufferedDatagrams ?? false;

    public int DatagramsSentTo(IPEndPoint destination) =>
        _sentByDestination.TryGetValue(destination, out int count) ? count : 0;

    public void FailNextSend() => FailNextSend(new SocketException((int)SocketError.NetworkUnreachable));

    public void FailNextSend(Exception exception, int minimumDatagrams = 1)
    {
        ArgumentNullException.ThrowIfNull(exception);
        _nextSendError = exception;
        Volatile.Write(ref _failNextSendMinCount, minimumDatagrams);
        Volatile.Write(ref _failNextSend, 1);
    }

    public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
    {
        CountAndThrow(destination, 1);
        return _inner.SendAsync(datagram, destination, cancellationToken);
    }

    public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
    {
        CountAndThrow(destination, datagrams.Length);
        return _inner.SendBatchAsync(datagrams, destination, cancellationToken);
    }

    public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        _inner.ReceiveAsync(buffer, cancellationToken);

    public int ReceiveQueued(int limit) => _inner.ReceiveQueued(limit);

    public void ReleaseQueued() => _inner.ReleaseQueued();

    public ReadOnlySpan<byte> QueuedDatagram(int index) => _inner.QueuedDatagram(index);

    public IPEndPoint QueuedRemote(int index) => _inner.QueuedRemote(index);

    public void Dispose() => _inner.Dispose();

    private void CountAndThrow(IPEndPoint destination, int count)
    {
        Interlocked.Add(ref _datagramsSent, count);
        _sentByDestination.AddOrUpdate(destination, count, (_, existing) => existing + count);
        if (count >= Volatile.Read(ref _failNextSendMinCount)
            && Interlocked.Exchange(ref _failNextSend, 0) != 0)
        {
            Interlocked.Increment(ref _sendFaults);
            Exception error = _nextSendError ?? new SocketException((int)SocketError.NetworkUnreachable);
            _nextSendError = null;
            throw error;
        }
    }
}
