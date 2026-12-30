using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2OriginRelayPoolGoAwayTests
{
    [TestMethod]
    [Timeout(20000)]
    public async Task OriginGoAway_NoError_UnprocessedStreamIsRetriedOnFreshLeg_AndClientIsNotGoingAway()
    {
        var limits = ProxyResourceLimits.Default.WithMaxOriginHttp2ConnectionsPerAuthority(4);
        var (primaryConnection, primaryPeer) = await CreateLoopbackPairAsync();
        var opened = new TaskCompletionSource<TcpServerConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var openedCount = 0;

        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        using var clientOutput = new MemoryStream();
        state.ClientFrameWriter = new Http2FrameWriter(clientOutput, state.ClientWriteLock);
        state.ServerFrameWriter = null;

        var pool = new Http2OriginRelayPool(
            primaryConnection,
            async _ =>
            {
                Interlocked.Increment(ref openedCount);
                var (connection, _) = await CreateLoopbackPairAsync();
                opened.TrySetResult(connection);
                return connection;
            },
            limits,
            NullLogger.Instance,
            state.ServerWriteLock);
        state.OriginRelayPool = pool;
        using var peerLifetime = primaryPeer;

        try
        {
            var primaryLeg = pool.PrimaryLeg;
            var initial = await pool.AssignStreamAsync(1, CancellationToken.None);
            Assert.AreSame(primaryLeg, initial.Leg);
            Assert.AreEqual(1, initial.OriginStreamId);
            state.RegisterCompressedRelayStream(1);

            // Origin processed stream 0 only, then gracefully drains with GOAWAY(NO_ERROR): stream 1
            // (origin id 1 > last-stream-id 0) was never processed and must be safely retryable.
            var goAway = new byte[17];
            goAway[0] = 0;
            goAway[1] = 0;
            goAway[2] = 8;
            goAway[3] = (byte)Http2FrameType.GoAway;
            goAway[4] = 0;
            BinaryPrimitives.WriteInt32BigEndian(goAway.AsSpan(9, 4), 0);
            BinaryPrimitives.WriteInt32BigEndian(goAway.AsSpan(13, 4), (int)Http2ErrorCode.NoError);
            using var originInput = new MemoryStream(goAway, writable: false);

            await Http2Helper.CopyHttp2FrameAsync(
                originInput,
                clientOutput,
                state,
                static () => throw new InvalidOperationException("compressed relay must not build a session"),
                static (_, _) => Task.CompletedTask,
                static _ => Task.CompletedTask,
                null,
                false,
                CancellationToken.None,
                NullLogger.Instance,
                httpInterceptionEnabled: false,
                originReceiveLeg: primaryLeg).WaitAsync(TimeSpan.FromSeconds(10));

            await state.ClientFrameWriter.DisposeAsync();
            state.ClientFrameWriter = null;

            var clientFrames = ParseFrames(clientOutput.ToArray());
            Assert.IsFalse(clientFrames.AnyGoAway,
                "An internal origin leg GOAWAY must not tear down the client H2 connection.");
            Assert.AreEqual(1, clientFrames.RstStreamId, "the unprocessed client stream must be reset");
            Assert.AreEqual((int)Http2ErrorCode.RefusedStream, clientFrames.RstErrorCode,
                "RFC 9113 ?6.8: unprocessed streams are safely retryable with REFUSED_STREAM");
            Assert.AreEqual(1, clientFrames.RstCount);

            Assert.IsFalse(pool.TryGetAssignment(1, out _), "origin mapping must be released");
            Assert.AreEqual(0, primaryLeg.OriginToClient.Count, "no origin stream mapping may leak");
            Assert.AreEqual(0, primaryLeg.ActiveStreams, "no active stream may leak on the retired leg");
            Assert.IsFalse(state.Streams.ContainsKey(1), "the client stream state must be finalized");

            // A subsequent client stream must move to a fresh origin connection, not the drained leg.
            var retry = await pool.AssignStreamAsync(3, CancellationToken.None);
            Assert.AreNotSame(primaryLeg, retry.Leg);
            Assert.AreEqual(1, retry.OriginStreamId);
            Assert.AreEqual(1, Volatile.Read(ref openedCount));
            pool.ReleaseStream(3);
            Assert.IsTrue(primaryLeg.IsDraining);
        }
        finally
        {
            await pool.DisposeAsync();
            primaryPeer.Dispose();
            if (opened.Task.IsCompletedSuccessfully)
                opened.Task.Result.Dispose();
        }
    }

    private static (bool AnyGoAway, int RstCount, int RstStreamId, int RstErrorCode) ParseFrames(byte[] wire)
    {
        var anyGoAway = false;
        var rstCount = 0;
        var rstStreamId = 0;
        var rstError = 0;
        for (var i = 0; i + 9 <= wire.Length;)
        {
            var length = (wire[i] << 16) | (wire[i + 1] << 8) | wire[i + 2];
            var type = (Http2FrameType)wire[i + 3];
            var streamId = ((wire[i + 5] & 0x7f) << 24) | (wire[i + 6] << 16) | (wire[i + 7] << 8) | wire[i + 8];
            if (type == Http2FrameType.GoAway)
                anyGoAway = true;
            else if (type == Http2FrameType.RstStream)
            {
                rstCount++;
                rstStreamId = streamId;
                rstError = BinaryPrimitives.ReadInt32BigEndian(wire.AsSpan(i + 9, 4));
            }

            i += 9 + length;
        }

        return (anyGoAway, rstCount, rstStreamId, rstError);
    }

    private static async Task<(TcpServerConnection Connection, NetworkStream Peer)> CreateLoopbackPairAsync()
    {
        var proxy = new ProxyServer(false, false, false);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptSocketAsync();
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(IPAddress.Loopback, port);
            var accepted = await accept;

            var peer = new NetworkStream(accepted, ownsSocket: true);
            var stream = new HttpServerStream(proxy, new NetworkStream(client, ownsSocket: true),
                new DefaultBufferPool(), CancellationToken.None);
            var connection = new TcpServerConnection(proxy, client, stream, "origin.test", 80, false,
                default, HttpHeader.Version20, null, null, "h2-origin-goaway-test");
            return (connection, peer);
        }
        finally
        {
            listener.Stop();
        }
    }
}
