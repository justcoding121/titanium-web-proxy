using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Quic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Masque;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     RFC 9297 datagram framing on one HTTP/3 request stream: bounds, context id, and a send
///     that the QUIC connection refuses.
/// </summary>
[TestClass]
public class Http3QuicDatagramChannelTests
{
    [TestMethod]
    public void Encode_RejectsAStreamIdThatIsNotANonNegativeMultipleOfFour()
    {
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => Http3QuicDatagramChannel.Encode(-4, [1]));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => Http3QuicDatagramChannel.Encode(2, [1]));
    }

    [TestMethod]
    public void TryDecode_RejectsTruncation_ANonZeroContext_AndAnOversizedQuarterStreamId()
    {
        Assert.IsFalse(Http3QuicDatagramChannel.TryDecode(ReadOnlySpan<byte>.Empty, out _, out _));

        var nonzeroContext = new byte[2];
        Http3VarInt.Write(nonzeroContext, 0);
        Http3VarInt.Write(nonzeroContext.AsSpan(1), 1);
        Assert.IsFalse(Http3QuicDatagramChannel.TryDecode(nonzeroContext, out _, out _));

        ulong tooBig = ((ulong)long.MaxValue / 4) + 1;
        var oversized = new byte[Http3VarInt.GetByteCount(tooBig) + 1];
        var written = Http3VarInt.Write(oversized, tooBig);
        Http3VarInt.Write(oversized.AsSpan(written), 0);
        Assert.IsFalse(Http3QuicDatagramChannel.TryDecode(oversized, out _, out _));
    }

    [TestMethod]
    public void Encode_RoundTripsTheUdpPayload()
    {
        var encoded = Http3QuicDatagramChannel.Encode(8, "udp"u8);
        Assert.IsTrue(Http3QuicDatagramChannel.TryDecode(encoded, out var streamId, out var payload));
        Assert.AreEqual(8, streamId);
        Assert.IsTrue(payload.SequenceEqual("udp"u8));
    }

    [TestMethod]
    public async Task RunClientToTarget_DeliversQueuedPayloads_ThenStopsWhenTheChannelCompletes()
    {
        var channel = new Http3QuicDatagramChannel(new FakeQuic(), 0);
        channel.Deliver(new byte[] { 1, 2 });
        channel.Deliver(new byte[] { 3 });
        channel.Complete();

        var spans = new List<byte[]>();
        await channel.RunClientToTargetAsync(payload => spans.Add(payload.ToArray()), CancellationToken.None);

        var memories = new List<byte[]>();
        var second = new Http3QuicDatagramChannel(new FakeQuic(), 4);
        second.Deliver(new byte[] { 9 });
        second.Complete();
        await second.RunClientToTargetAsync(
            (payload, _) =>
            {
                memories.Add(payload.ToArray());
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        CollectionAssert.AreEqual(new byte[] { 1, 2 }, spans[0]);
        CollectionAssert.AreEqual(new byte[] { 3 }, spans[1]);
        CollectionAssert.AreEqual(new byte[] { 9 }, memories[0]);
    }

    [TestMethod]
    public async Task WriteQueued_SkipsADatagramThePathRejects_AndStopsWhenTheConnectionCloses()
    {
        var once = new FakeQuic { FailNext = new ArgumentOutOfRangeException("payload") };
        var channel = new Http3QuicDatagramChannel(once, 0);
        Assert.IsTrue(channel.TryQueueToClient(new byte[] { 1 }));
        Assert.IsTrue(channel.TryQueueToClient(new byte[] { 2 }));
        channel.Complete();
        await channel.WriteQueuedAsync(CancellationToken.None);
        Assert.AreEqual(1, once.Sent.Count);
        Assert.AreEqual(2, once.Sent[0][^1]);

        var closed = new FakeQuic { FailNext = new InvalidOperationException("closed") };
        var stopping = new Http3QuicDatagramChannel(closed, 4);
        Assert.IsTrue(stopping.TryQueueToClient(new byte[] { 7 }));
        Assert.IsTrue(stopping.TryQueueToClient(new byte[] { 8 }));
        stopping.Complete();
        await stopping.WriteQueuedAsync(CancellationToken.None);
        Assert.AreEqual(0, closed.Sent.Count);
    }

    private sealed class FakeQuic : IHttp3QuicConnection
    {
        public List<byte[]> Sent { get; } = [];

        public Exception? FailNext { get; set; }

        public IPEndPoint LocalEndPoint => new(IPAddress.Loopback, 1);

        public IPEndPoint RemoteEndPoint => new(IPAddress.Loopback, 2);

        public bool SupportsDatagrams => true;

        public long PeerMaxDatagramFrameSize => 1200;

        public object? OneThreadLoop => null;

        public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            if (FailNext is not null)
            {
                var error = FailNext;
                FailNext = null;
                throw error;
            }

            Sent.Add(payload.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
