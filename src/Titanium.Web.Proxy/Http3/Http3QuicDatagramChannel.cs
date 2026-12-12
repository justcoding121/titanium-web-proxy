using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Titanium.Http3;
using Titanium.Web.Proxy.Masque;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     One HTTP/3 request stream's RFC 9297 datagrams on the QUIC connection.
///     The wire payload is <c>[varint quarterStreamId][varint contextId=0][udpPayload]</c>.
/// </summary>
internal sealed class Http3QuicDatagramChannel : IHttpDatagramChannel
{
    private readonly IHttp3QuicConnection _connection;
    private readonly long _streamId;
    private readonly Channel<byte[]> _fromPeer;
    private readonly Channel<byte[]> _toPeer;

    internal Http3QuicDatagramChannel(IHttp3QuicConnection connection, long streamId)
    {
        _connection = connection;
        _streamId = streamId;
        _fromPeer = Bounded();
        _toPeer = Bounded();
    }

    public async ValueTask RunClientToTargetAsync(DatagramSend send, CancellationToken cancellationToken)
    {
        while (await _fromPeer.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_fromPeer.Reader.TryRead(out byte[]? payload))
            {
                send(payload);
            }
        }
    }

    public async ValueTask RunClientToTargetAsync(
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send, CancellationToken cancellationToken)
    {
        while (await _fromPeer.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_fromPeer.Reader.TryRead(out byte[]? payload))
            {
                await send(payload, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public bool TryQueueToClient(ReadOnlySpan<byte> payload)
    {
        var copy = new byte[payload.Length];
        payload.CopyTo(copy);
        return _toPeer.Writer.TryWrite(copy);
    }

    public async ValueTask WriteQueuedAsync(CancellationToken cancellationToken)
    {
        while (await _toPeer.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_toPeer.Reader.TryRead(out byte[]? payload))
            {
                byte[] encoded = Encode(_streamId, payload);
                try
                {
                    await _connection.SendDatagramAsync(encoded, cancellationToken).ConfigureAwait(false);
                }
                catch (ArgumentOutOfRangeException)
                {
                    // This datagram does not fit the path. It is not retransmitted.
                }
                catch (InvalidOperationException)
                {
                    return;
                }
            }
        }
    }

    internal void Deliver(ReadOnlySpan<byte> udpPayload)
    {
        var copy = new byte[udpPayload.Length];
        udpPayload.CopyTo(copy);
        _fromPeer.Writer.TryWrite(copy);
    }

    internal void Complete()
    {
        _fromPeer.Writer.TryComplete();
        _toPeer.Writer.TryComplete();
    }

    internal static byte[] Encode(long streamId, ReadOnlySpan<byte> udpPayload)
    {
        if (streamId < 0 || streamId % 4 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(streamId));
        }

        ulong quarter = (ulong)(streamId / 4);
        var buffer = new byte[Http3VarInt.GetByteCount(quarter) + 1 + udpPayload.Length];
        int offset = Http3VarInt.Write(buffer, quarter);
        offset += Http3VarInt.Write(buffer.AsSpan(offset), 0);
        udpPayload.CopyTo(buffer.AsSpan(offset));
        return buffer;
    }

    internal static bool TryDecode(ReadOnlySpan<byte> datagram, out long streamId, out ReadOnlySpan<byte> udpPayload)
    {
        streamId = 0;
        udpPayload = default;
        if (!Http3VarInt.TryRead(datagram, out ulong quarter, out int quarterLen))
        {
            return false;
        }

        ReadOnlySpan<byte> rest = datagram[quarterLen..];
        if (!Http3VarInt.TryRead(rest, out ulong contextId, out int contextLen) || contextId != 0)
        {
            return false;
        }

        if (quarter > long.MaxValue / 4)
        {
            return false;
        }

        streamId = (long)quarter * 4;
        udpPayload = rest[contextLen..];
        return true;
    }

    private static Channel<byte[]> Bounded() =>
        Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
}

/// <summary>Connection-level RFC 9297 demux from QUIC datagrams onto request streams.</summary>
internal sealed class Http3DatagramRelay
{
    private readonly IHttp3QuicConnection _connection;
    private readonly ConcurrentDictionary<long, Http3QuicDatagramChannel> _channels = new();
    private readonly TaskCompletionSource _settings =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _peerSupports;

    internal Http3DatagramRelay(IHttp3QuicConnection connection) => _connection = connection;

    internal bool PeerSupportsH3Datagrams => Volatile.Read(ref _peerSupports) == 2;

    internal bool UseQuicDatagrams =>
        _connection.SupportsDatagrams && PeerSupportsH3Datagrams && _connection.PeerMaxDatagramFrameSize > 0;

    internal void NotePeerSettings(Http3Settings settings)
    {
        Volatile.Write(ref _peerSupports, settings.EnableH3Datagram ? 2 : 1);
        _settings.TrySetResult();
    }

    internal void FailSettings() =>
        _settings.TrySetException(new OperationCanceledException("HTTP/3 settings were not accepted."));

    internal Task WaitForPeerSettingsAsync(CancellationToken cancellationToken) =>
        _settings.Task.WaitAsync(cancellationToken);

    internal Http3QuicDatagramChannel Open(long streamId)
    {
        var channel = new Http3QuicDatagramChannel(_connection, streamId);
        _channels[streamId] = channel;
        return channel;
    }

    internal void Close(long streamId)
    {
        if (_channels.TryRemove(streamId, out Http3QuicDatagramChannel? channel))
        {
            channel.Complete();
        }
    }

    internal async Task DemuxAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ReadOnlyMemory<byte> datagram;
            try
            {
                datagram = await _connection.ReceiveDatagramAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                return;
            }

            if (!Http3QuicDatagramChannel.TryDecode(datagram.Span, out long streamId, out ReadOnlySpan<byte> payload))
            {
                continue;
            }

            if (_channels.TryGetValue(streamId, out Http3QuicDatagramChannel? channel))
            {
                channel.Deliver(payload);
            }
        }
    }
}
