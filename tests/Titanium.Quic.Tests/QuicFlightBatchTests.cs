using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicFlightBatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([10, 0, 0, 1], 443, [10, 0, 0, 2], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestMethod]
    public async Task AFullFlightLeavesContiguouslyAndTheNextPassReusesTheFlight()
    {
        using X509Certificate2 certificate = Certificate();
        var controller = new FixedWindowController { Window = 1 << 20 };
        using var client = new QuicConnectionCore(controller);
        using var server = new QuicConnectionCore();
        Connect(client, server, certificate);
        Pump(client, server);

        byte[] body = new byte[64 * 1024];
        RandomNumberGenerator.Fill(body);
        Assert.AreEqual(body.Length, client.SendStream(0, body, completeWrites: true));

        var transport = new RecordingTransport(client);
        using var session = new QuicConnectionSession(
            client,
            transport,
            new IPEndPoint(IPAddress.Loopback, 9),
            new IPEndPoint(IPAddress.Loopback, 10),
            ownsTransport: false);
        await session.FlushAsync();

        Assert.IsTrue(transport.Batches.Count >= 2, "the body took " + transport.Batches.Count + " send batches");
        BatchRecord first = transport.Batches[0];
        Assert.IsTrue(first.Count >= QuicConnectionCore.MaxSealsPerStage, "the first batch carries the full flight, count=" + first.Count);
        Assert.IsTrue(first.Count <= QuicConnectionSession.MaxPacketsPerDrain, "the first batch stays within the drain cap");
        Assert.IsTrue(first.Contiguous, "the first batch is one contiguous flight slice run");

        int total = 0;
        for (int i = 0; i < transport.Batches.Count; i++)
        {
            BatchRecord batch = transport.Batches[i];
            total += batch.Count;
            Assert.IsTrue(batch.Contiguous, "batch " + i + " of " + transport.Batches.Count + " was not contiguous, count=" + batch.Count);
        }

        Assert.IsTrue(total > QuicConnectionCore.MaxSealsPerStage, "64 KiB needs more than one flight of packets");
    }

    private static void Connect(QuicConnectionCore client, QuicConnectionCore server, X509Certificate2 certificate)
    {
        client.StartClient(Path, ClientId, ServerId, Parameters(client: true));
        server.StartServer(ServerId, certificate, Parameters(client: false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close {0}", client.CloseError);
        Assert.IsTrue(server.HandshakeComplete, "server handshake close {0}", server.CloseError);
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 16; i++)
        {
            int count = left.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                right.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = right.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 4,
            InitialMaxStreamsUni = 4,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed record BatchRecord(int Count, bool Contiguous, Array? Backing, int Holds, int Used, int Shared, int MinLen, int MaxLen);

    private sealed class FixedWindowController : ICongestionController
    {
        internal long Window { get; set; } = 12000;

        public long CongestionWindow => Window;

        public long BytesInFlight { get; private set; }

        public long MinimumWindow => Window;

        public bool InSlowStart => true;

        public void OnSent(int bytes) => BytesInFlight += bytes;

        public void OnAcked(int bytes, DateTimeOffset sent, DateTimeOffset now, bool grow) => Subtract(bytes);

        public void OnLost(int bytes, DateTimeOffset sent, DateTimeOffset now, bool persistentCongestion) => Subtract(bytes);

        public void OnDiscarded(int bytes) => Subtract(bytes);

        private void Subtract(int bytes)
        {
            BytesInFlight -= bytes;
            if (BytesInFlight < 0)
            {
                BytesInFlight = 0;
            }
        }
    }

    private sealed class RecordingTransport : IUdpPacketTransport
    {
        private readonly QuicConnectionCore _core;

        internal RecordingTransport(QuicConnectionCore core) => _core = core;

        internal readonly List<BatchRecord> Batches = [];

        public IPEndPoint LocalEndpoint { get; } = new(IPAddress.Loopback, 9);

        public int MaximumDatagramSize => 1200;

        public bool DatagramPending => false;

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken)
        {
            Batches.Add(Record(new[] { datagram }));
            return ValueTask.FromResult(datagram.Length);
        }

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken)
        {
            Batches.Add(Record(datagrams.Span));
            return ValueTask.FromResult(datagrams.Length);
        }

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            new(new UdpReceived(0, LocalEndpoint));

        public void Dispose()
        {
        }

        private BatchRecord Record(ReadOnlySpan<ReadOnlyMemory<byte>> datagrams)
        {
            bool contiguous = datagrams.Length > 0;
            Array? backing = null;
            int end = 0;
            for (int i = 0; i < datagrams.Length; i++)
            {
                if (!MemoryMarshal.TryGetArray(datagrams[i], out ArraySegment<byte> part) || part.Array is null)
                {
                    contiguous = false;
                    continue;
                }

                if (backing is null)
                {
                    backing = part.Array;
                    end = part.Offset + part.Count;
                    continue;
                }

                if (!ReferenceEquals(backing, part.Array) || part.Offset != end)
                {
                    contiguous = false;
                }

                end = part.Offset + part.Count;
            }

            int min = int.MaxValue; int max = 0; for (int i = 0; i < datagrams.Length; i++) { int len = datagrams[i].Length; if (len < min) min = len; if (len > max) max = len; } return new BatchRecord(datagrams.Length, contiguous, backing, _core.FlightHoldsForTest, _core.FlightUsedForTest, _core.StagedSharedForTest, min, max);
        }
    }
}
