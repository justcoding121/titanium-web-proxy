using System;
using System.Buffers.Binary;
using System.Collections.Generic;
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

    [TestMethod]
    [Timeout(20000)]
    public async Task RetireLeg_RemovesDrainedNonPrimaryLeg_AndRetiresDeadLegAfterRelease()
    {
        var limits = ProxyResourceLimits.Default
            .WithMaxOriginHttp2ConnectionsPerAuthority(4)
            .WithMaxConcurrentStreamsPerConnection(32);
        var (primaryConnection, primaryPeer) = await CreateLoopbackPairAsync();
        var openedPeers = new List<NetworkStream>();
        using var writeLock = new SemaphoreSlim(1, 1);
        var pool = new Http2OriginRelayPool(
            primaryConnection,
            async _ =>
            {
                var (connection, peer) = await CreateLoopbackPairAsync();
                openedPeers.Add(peer);
                return connection;
            },
            limits,
            NullLogger.Instance,
            writeLock);

        try
        {
            var primaryLeg = pool.PrimaryLeg;
            var s1 = await pool.AssignStreamAsync(1, CancellationToken.None);
            var s3 = await pool.AssignStreamAsync(3, CancellationToken.None);
            Assert.AreSame(primaryLeg, s1.Leg);
            Assert.AreSame(primaryLeg, s3.Leg);

            var s5 = await pool.AssignStreamAsync(5, CancellationToken.None);
            var s7 = await pool.AssignStreamAsync(7, CancellationToken.None);
            Assert.AreNotSame(primaryLeg, s5.Leg);
            Assert.AreSame(s5.Leg, s7.Leg);
            var leg2 = s5.Leg;

            var s9 = await pool.AssignStreamAsync(9, CancellationToken.None);
            Assert.AreNotSame(primaryLeg, s9.Leg);
            Assert.AreNotSame(leg2, s9.Leg);
            var leg3 = s9.Leg;

            pool.ReleaseStream(9);
            Assert.AreEqual(0, leg3.ActiveStreams);
            Assert.IsFalse(leg3.IsDead);

            pool.RetireLeg(leg3);
            Assert.IsTrue(leg3.IsDead);
            Assert.AreEqual(2, pool.LegCount);

            pool.RetireLeg(leg2);
            Assert.IsTrue(leg2.IsDead);
            Assert.AreEqual(2, pool.LegCount);

            pool.ReleaseStream(5);
            Assert.AreEqual(1, leg2.ActiveStreams);
            Assert.AreEqual(2, pool.LegCount);

            pool.ReleaseStream(7);
            Assert.AreEqual(0, leg2.ActiveStreams);
            Assert.AreEqual(1, pool.LegCount);

            pool.RetireLeg(primaryLeg);
            Assert.IsTrue(primaryLeg.IsDead);
            Assert.AreEqual(1, pool.LegCount);

            pool.ReleaseStream(1);
            pool.ReleaseStream(3);
        }
        finally
        {
            await pool.DisposeAsync();
            primaryPeer.Dispose();
            foreach (var peer in openedPeers)
                peer.Dispose();
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task OriginGoAway_WithoutClientWriter_StillReleasesUnprocessedStream()
    {
        var limits = ProxyResourceLimits.Default.WithMaxOriginHttp2ConnectionsPerAuthority(4);
        var (primaryConnection, primaryPeer) = await CreateLoopbackPairAsync();
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        state.ClientFrameWriter = null;
        state.ServerFrameWriter = null;

        var pool = new Http2OriginRelayPool(
            primaryConnection,
            static _ => throw new InvalidOperationException("no new leg expected"),
            limits,
            NullLogger.Instance,
            state.ServerWriteLock);
        state.OriginRelayPool = pool;
        using var peerLifetime = primaryPeer;

        try
        {
            var primaryLeg = pool.PrimaryLeg;
            var assignment = await pool.AssignStreamAsync(1, CancellationToken.None);
            Assert.AreSame(primaryLeg, assignment.Leg);
            state.RegisterCompressedRelayStream(1);

            var goAway = new byte[17];
            goAway[2] = 8;
            goAway[3] = (byte)Http2FrameType.GoAway;
            BinaryPrimitives.WriteInt32BigEndian(goAway.AsSpan(9, 4), 0);
            BinaryPrimitives.WriteInt32BigEndian(goAway.AsSpan(13, 4), (int)Http2ErrorCode.NoError);
            using var originInput = new MemoryStream(goAway, writable: false);

            await Http2Helper.CopyHttp2FrameAsync(
                originInput,
                new MemoryStream(),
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

            Assert.IsFalse(pool.TryGetAssignment(1, out _));
            Assert.AreEqual(0, primaryLeg.OriginToClient.Count);
            Assert.IsFalse(state.Streams.ContainsKey(1));
            Assert.IsTrue(primaryLeg.IsDead);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task OriginGoAway_WithoutRelayPool_RetiresLegWithoutThrowing()
    {
        var limits = ProxyResourceLimits.Default.WithMaxOriginHttp2ConnectionsPerAuthority(4);
        var (primaryConnection, primaryPeer) = await CreateLoopbackPairAsync();
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        state.ClientFrameWriter = null;
        state.ServerFrameWriter = null;

        var pool = new Http2OriginRelayPool(
            primaryConnection,
            static _ => throw new InvalidOperationException("no new leg expected"),
            limits,
            NullLogger.Instance,
            state.ServerWriteLock);
        using var peerLifetime = primaryPeer;

        try
        {
            var primaryLeg = pool.PrimaryLeg;
            var goAway = new byte[17];
            goAway[2] = 8;
            goAway[3] = (byte)Http2FrameType.GoAway;
            BinaryPrimitives.WriteInt32BigEndian(goAway.AsSpan(9, 4), 0);
            BinaryPrimitives.WriteInt32BigEndian(goAway.AsSpan(13, 4), (int)Http2ErrorCode.NoError);
            using var originInput = new MemoryStream(goAway, writable: false);

            await Http2Helper.CopyHttp2FrameAsync(
                originInput,
                new MemoryStream(),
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

            Assert.IsTrue(primaryLeg.IsDead);
            Assert.IsTrue(primaryLeg.ReceivedGoAway);
        }
        finally
        {
            await pool.DisposeAsync();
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
