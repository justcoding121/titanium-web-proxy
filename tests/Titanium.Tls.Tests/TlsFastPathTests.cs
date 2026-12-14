using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class TlsFastPathTests
{
    [TestMethod]
    public async Task WriteAsyncYieldsAndCancelsWithoutASynchronousWrite()
    {
        using X509Certificate2 certificate = Certificate();
        using TcpListener listener = Listen();
        Task<TcpClient> accepted = listener.AcceptTcpClientAsync();
        using var clientTcp = new TcpClient();
        await clientTcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using TcpClient serverTcp = await accepted;
        await using var transport = new HoldingStream(clientTcp.GetStream());
        await using var client = new TlsStream(transport);
        await using var server = new TlsStream(serverTcp.GetStream());
        Task serverAuth = server.AuthenticateAsServerAsync(ServerOptions(certificate));
        await client.AuthenticateAsClientAsync(ClientOptions());
        await serverAuth;
        Assert.IsFalse(transport.SyncWriteCalled);

        transport.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        ValueTask write = client.WriteAsync(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, cancel.Token);
        Assert.IsFalse(write.IsCompleted);
        Assert.IsFalse(transport.SyncWriteCalled);
        cancel.Cancel();
        try
        {
            await write;
            Assert.Fail("The write completed after cancellation.");
        }
        catch (OperationCanceledException)
        {
        }

        Assert.IsFalse(transport.SyncWriteCalled);
    }

    [TestMethod]
    public async Task BulkWritesRentAndReturnOneCiphertextBatchPerWrite()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 0);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        Assert.AreEqual(0, client.CiphertextSlabRents);
        Assert.IsFalse(client.CiphertextBatchOutstanding);

        byte[] tiny = new byte[8];
        await client.WriteAsync(tiny);
        Assert.AreEqual(0, client.CiphertextSlabRents);
        CollectionAssert.AreEqual(tiny, await ReadExact(server, tiny.Length));

        byte[] bulk = Random(80 * 1024);
        Task<byte[]> reading = ReadExact(server, bulk.Length);
        await client.WriteAsync(bulk);
        CollectionAssert.AreEqual(bulk, await reading);
        Assert.AreEqual(1, client.CiphertextSlabRents);

        // The slab goes back to the pool with the write that rented it, so an idle connection holds no
        // 64 KiB buffer between writes — the difference that kept 64 connections on `early64k` from
        // pinning 4 MiB of ciphertext slabs.
        Assert.IsFalse(client.CiphertextBatchOutstanding);

        reading = ReadExact(server, bulk.Length);
        await client.WriteAsync(bulk);
        CollectionAssert.AreEqual(bulk, await reading);
        Assert.AreEqual(2, client.CiphertextSlabRents);
        Assert.IsFalse(client.CiphertextBatchOutstanding);
    }

    [TestMethod]
    public async Task AFailedBulkWriteStillReturnsItsCiphertextBatch()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 0);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;

        await client.WriteAsync(new byte[1]);
        CollectionAssert.AreEqual(new byte[1], await ReadExact(server, 1));
        await server.DisposeAsync();

        byte[] bulk = Random(80 * 1024);
        try
        {
            // The peer is gone, so the transport write faults inside the batch.
            await client.WriteAsync(bulk);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
        }

        Assert.AreEqual(1, client.CiphertextSlabRents);
        Assert.IsFalse(client.CiphertextBatchOutstanding);
    }

    [TestMethod]
    public async Task FragmentedRecordsStillDeliverThePayload()
    {
        byte[] payload = Random(4096);
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 7);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        await client.WriteAsync(payload);
        CollectionAssert.AreEqual(payload, await ReadExact(server, payload.Length));
    }

    [TestMethod]
    public async Task BulkReadReturnsEveryRecordAlreadyInTheSocketBuffer()
    {
        using X509Certificate2 certificate = Certificate();
        using var clientInner = new MemoryDuplex();
        using var serverInner = new MemoryDuplex();
        clientInner.Peer = serverInner;
        serverInner.Peer = clientInner;
        await using var client = new TlsStream(clientInner);
        await using var server = new TlsStream(serverInner);
        Task serverAuth = server.AuthenticateAsServerAsync(ServerOptions(certificate));
        await client.AuthenticateAsClientAsync(ClientOptions());
        await serverAuth;

        byte[] first = Random(2000);
        byte[] second = Random(2000);
        await client.WriteAsync(first);
        await client.WriteAsync(second);
        var got = new byte[TlsRecordProtector.MaxPlaintext + 64];
        int read = await server.ReadAsync(got);
        Assert.AreEqual(first.Length + second.Length, read);
        Assert.IsTrue(got.AsSpan(0, first.Length).SequenceEqual(first));
        Assert.IsTrue(got.AsSpan(first.Length, second.Length).SequenceEqual(second));
    }

    [TestMethod]
    public async Task BulkReadPullsQueuedRecordsThatDoNotFitInOneSocketRead()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream client, TlsStream server) = await Pair(certificate, serverChunk: 0);
        await using var _ = client;
        await using var __ = server;
        byte[][] parts = [Random(12000), Random(12000), Random(12000), Random(12000)];
        foreach (byte[] part in parts)
        {
            await client.WriteAsync(part);
        }

        var got = new byte[parts.Length * 12000];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int read = await server.ReadAsync(got, timeout.Token);
        Assert.IsTrue(read > parts[0].Length, "one read should decrypt more than a single record, got " + read);
        int total = read;
        while (total < got.Length)
        {
            int n = await server.ReadAsync(got.AsMemory(total), timeout.Token);
            Assert.AreNotEqual(0, n);
            total += n;
        }

        Assert.AreEqual(got.Length, total);
        int offset = 0;
        foreach (byte[] part in parts)
        {
            Assert.IsTrue(got.AsSpan(offset, part.Length).SequenceEqual(part));
            offset += part.Length;
        }
    }

    [TestMethod]
    public async Task BulkReadStopsWhenTheTransportCannotReportQueuedBytes()
    {
        using X509Certificate2 certificate = Certificate();
        using var clientInner = new MemoryDuplex();
        using var serverInner = new MemoryDuplex { MaxRead = 4096 };
        clientInner.Peer = serverInner;
        serverInner.Peer = clientInner;
        await using var client = new TlsStream(clientInner);
        await using var server = new TlsStream(serverInner);
        Task serverAuth = server.AuthenticateAsServerAsync(ServerOptions(certificate));
        await client.AuthenticateAsClientAsync(ClientOptions());
        await serverAuth;

        byte[] first = Random(12000);
        byte[] second = Random(12000);
        await client.WriteAsync(first);
        await client.WriteAsync(second);
        var got = new byte[first.Length + second.Length];
        int read = await server.ReadAsync(got);
        Assert.IsTrue(read > 0 && read < got.Length, "a transport that cannot report queued bytes stops before the next record, got " + read);
        int total = read;
        while (total < got.Length)
        {
            int n = await server.ReadAsync(got.AsMemory(total));
            Assert.AreNotEqual(0, n);
            total += n;
        }

        Assert.IsTrue(got.AsSpan(0, first.Length).SequenceEqual(first));
        Assert.IsTrue(got.AsSpan(first.Length, second.Length).SequenceEqual(second));
    }

    [TestMethod]
    public async Task TwoRecordsInOneSocketReadBothArrive()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 0);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        await client.WriteAsync(new byte[] { 1, 2, 3, 4 });
        await client.WriteAsync(new byte[] { 5, 6, 7, 8 });
        byte[] got = await ReadExact(server, 8);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, got);
    }

    [TestMethod]
    public async Task SmallReadsSpanAFullRecord()
    {
        byte[] payload = Random(4096);
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 0);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        await client.WriteAsync(payload);
        var got = new byte[payload.Length];
        int offset = 0;
        while (offset < got.Length)
        {
            int count = Math.Min(16, got.Length - offset);
            int read = await server.ReadAsync(got.AsMemory(offset, count));
            Assert.IsTrue(read > 0 && read <= count);
            offset += read;
        }

        CollectionAssert.AreEqual(payload, got);
    }

    [TestMethod]
    public async Task BulkPayloadRoundTrips()
    {
        byte[] payload = Random((64 * 1024) + 100);
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 0);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        Task<byte[]> reading = ReadExact(server, payload.Length);
        await client.WriteAsync(payload);
        CollectionAssert.AreEqual(SHA256.HashData(payload), SHA256.HashData(await reading));
    }

    [TestMethod]
    public async Task CloseNotifyAfterApplicationDataReturnsZero()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 0);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        await client.WriteAsync(new byte[] { 9, 8, 7 });
        await client.ShutdownAsync();
        byte[] got = new byte[3];
        Assert.AreEqual(3, await server.ReadAsync(got));
        Assert.AreEqual(0, await server.ReadAsync(got));
    }

    [TestMethod]
    public async Task TicketThenApplicationDataStaysIntact()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 0, new TlsStreamOptions { Tickets = tickets });
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        byte[] payload = [4, 4, 4, 4];
        await client.WriteAsync(payload);
        CollectionAssert.AreEqual(payload, await ReadExact(server, payload.Length));
    }

    [TestMethod]
    public async Task FullDuplexReadsAndWrites()
    {
        byte[] left = Random(256 * 1024);
        byte[] right = Random(256 * 1024);
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 0);
        await using TlsStream client = pair.Client;
        await using TlsStream server = pair.Server;
        Task<byte[]> readLeft = ReadExact(server, left.Length);
        Task<byte[]> readRight = ReadExact(client, right.Length);
        await Task.WhenAll(client.WriteAsync(left).AsTask(), server.WriteAsync(right).AsTask(), readLeft, readRight);
        CollectionAssert.AreEqual(SHA256.HashData(left), SHA256.HashData(await readLeft));
        CollectionAssert.AreEqual(SHA256.HashData(right), SHA256.HashData(await readRight));
    }

    [TestMethod]
    public async Task DisposeDuringABlockedReadCompletes()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream Client, TlsStream Server) pair = await Pair(certificate, serverChunk: 0);
        await using TlsStream server = pair.Server;
        TlsStream client = pair.Client;
        Task<int> reading = client.ReadAsync(new byte[8]).AsTask();
        await Task.Delay(50);
        Task disposing = client.DisposeAsync().AsTask();
        _ = await Task.WhenAny(Task.WhenAll(reading, disposing), Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(reading.IsCompleted, "dispose did not unblock the read");
        await disposing;
    }

    [TestMethod]
    [TestCategory("Perf")]
    public async Task IdleAfterIoDoesNotKeepARecordBufferPerConnection()
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("SslStream TLS 1.3 does not complete a loopback handshake on this runtime.");
        }

        const int count = 8;
        using X509Certificate2 certificate = Certificate();
        long platform = await IdleAfterIo(managed: false, certificate, count);
        long managed = await IdleAfterIo(managed: true, certificate, count);
        Assert.IsTrue(managed <= platform + 4096, "managed " + managed + " bytes per idle connection after I/O, platform " + platform);
    }

    [TestMethod]
    public void PaddedRecordDecryptsStraightIntoTheCaller()
    {
        using HandshakePair pair = HandshakePair.Run();
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] record = new byte[64];
        int written = pair.Client.ProtectApplication(payload, record, padding: 9);
        var output = new TlsOutput();
        byte[] destination = new byte[payload.Length];
        DirectRecordKind kind = pair.Server.TryDirectRecord(record.AsSpan(0, written), destination, output, out int produced, out int consumed);
        Assert.AreEqual(DirectRecordKind.Application, kind);
        Assert.AreEqual(payload.Length, produced);
        Assert.AreEqual(written, consumed);
        CollectionAssert.AreEqual(payload, destination);
        for (int i = TlsRecordProtector.HeaderLength; i < written; i++)
        {
            Assert.AreEqual(0, record[i]);
        }
    }

    [TestMethod]
    public void SmallDestinationKeepsTheTailWithoutDecryptingTwice()
    {
        using HandshakePair pair = HandshakePair.Run();
        byte[] payload = new byte[100];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)i;
        }

        byte[] record = new byte[160];
        int written = pair.Client.ProtectApplication(payload, record);
        var output = new TlsOutput();
        byte[] head = new byte[16];
        DirectRecordKind kind = pair.Server.TryDirectRecord(record.AsSpan(0, written), head, output, out int produced, out int consumed);
        Assert.AreEqual(DirectRecordKind.Application, kind);
        Assert.AreEqual(16, produced);
        Assert.AreEqual(written, consumed);
        Assert.AreEqual(84, pair.Server.PlaintextAvailable);
        DirectRecordKind again = pair.Server.TryDirectRecord(record.AsSpan(0, written), head, output, out int producedAgain, out int consumedAgain);
        Assert.AreEqual(DirectRecordKind.Skip, again);
        Assert.AreEqual(0, producedAgain);
        Assert.AreEqual(0, consumedAgain);
        byte[] tail = new byte[84];
        Assert.AreEqual(84, pair.Server.ReadPlaintext(tail));
        for (int i = 0; i < 16; i++)
        {
            Assert.AreEqual(payload[i], head[i]);
        }

        for (int i = 0; i < 84; i++)
        {
            Assert.AreEqual(payload[16 + i], tail[i]);
        }
    }

    [TestMethod]
    public void EmptyRecordsStopAtTheSameLimit()
    {
        using HandshakePair pair = HandshakePair.Run();
        byte[] record = new byte[64];
        var output = new TlsOutput();
        for (int i = 0; i < TlsEngine.MaxEmptyRecords; i++)
        {
            int written = pair.Client.ProtectApplication([], record);
            DirectRecordKind kind = pair.Server.TryDirectRecord(record.AsSpan(0, written), [], output, out _, out _);
            Assert.AreEqual(DirectRecordKind.Control, kind, i.ToString());
            Assert.AreEqual(TlsEngineState.Connected, pair.Server.State);
        }

        int last = pair.Client.ProtectApplication([], record);
        pair.Server.TryDirectRecord(record.AsSpan(0, last), [], output, out _, out _);
        Assert.AreEqual(TlsEngineState.Closed, pair.Server.State);
        Assert.AreEqual((byte)TlsRecordAlert.UnexpectedMessage, pair.Server.LastLocalAlert);
    }

    [TestMethod]
    public void PartialHeaderDoesNotConsumeOrAdvanceTheSequence()
    {
        using HandshakePair pair = HandshakePair.Run();
        byte[] payload = [9, 8, 7];
        byte[] record = new byte[64];
        int written = pair.Client.ProtectApplication(payload, record);
        var output = new TlsOutput();
        DirectRecordKind partial = pair.Server.TryDirectRecord(record.AsSpan(0, 3), new byte[8], output, out int produced, out int consumed);
        Assert.AreEqual(DirectRecordKind.Skip, partial);
        Assert.AreEqual(0, produced);
        Assert.AreEqual(0, consumed);
        byte[] destination = new byte[3];
        DirectRecordKind kind = pair.Server.TryDirectRecord(record.AsSpan(0, written), destination, output, out produced, out consumed);
        Assert.AreEqual(DirectRecordKind.Application, kind);
        Assert.AreEqual(3, produced);
        CollectionAssert.AreEqual(payload, destination);
    }

    [TestMethod]
    public void TwoRecordsInOneBufferAreDecryptedOneAtATime()
    {
        using HandshakePair pair = HandshakePair.Run();
        byte[] record = new byte[128];
        int first = pair.Client.ProtectApplication([1, 2], record);
        int second = pair.Client.ProtectApplication([3, 4], record.AsSpan(first));
        var output = new TlsOutput();
        byte[] destination = new byte[2];
        DirectRecordKind kind = pair.Server.TryDirectRecord(record.AsSpan(0, first + second), destination, output, out int produced, out int consumed);
        Assert.AreEqual(DirectRecordKind.Application, kind);
        Assert.AreEqual(2, produced);
        Assert.AreEqual(first, consumed);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, destination);
        kind = pair.Server.TryDirectRecord(record.AsSpan(first, second), destination, output, out produced, out consumed);
        Assert.AreEqual(DirectRecordKind.Application, kind);
        Assert.AreEqual(second, consumed);
        CollectionAssert.AreEqual(new byte[] { 3, 4 }, destination);
    }

    [TestMethod]
    public void BadMacClosesOnce()
    {
        using HandshakePair pair = HandshakePair.Run();
        byte[] record = new byte[64];
        int written = pair.Client.ProtectApplication([1, 2, 3, 4], record);
        record[written - 1] ^= 0x01;
        var output = new TlsOutput();
        DirectRecordKind kind = pair.Server.TryDirectRecord(record.AsSpan(0, written), new byte[4], output, out _, out int consumed);
        Assert.AreEqual(DirectRecordKind.Control, kind);
        Assert.AreEqual(written, consumed);
        Assert.AreEqual(TlsEngineState.Closed, pair.Server.State);
        Assert.AreEqual((byte)TlsRecordAlert.BadRecordMac, pair.Server.LastLocalAlert);
        DirectRecordKind again = pair.Server.TryDirectRecord(record.AsSpan(0, written), new byte[4], output, out _, out int consumedAgain);
        Assert.AreEqual(DirectRecordKind.Skip, again);
        Assert.AreEqual(0, consumedAgain);
    }

    [TestMethod]
    public void KeyUpdateThenApplicationDataUsesTheNextGeneration()
    {
        using HandshakePair pair = HandshakePair.Run();
        byte[] record = new byte[128];
        int update = pair.Client.ProtectKeyUpdate(1, record);
        var output = new TlsOutput();
        DirectRecordKind kind = pair.Server.TryDirectRecord(record.AsSpan(0, update), [], output, out int produced, out _);
        Assert.AreEqual(DirectRecordKind.Control, kind);
        Assert.AreEqual(0, produced);
        Assert.IsTrue(pair.Server.KeyUpdateResponseNeeded);
        Assert.AreEqual(TlsEngineState.Connected, pair.Server.State);
        byte[] payload = [7, 7, 7, 7];
        int written = pair.Client.ProtectApplication(payload, record);
        byte[] destination = new byte[4];
        kind = pair.Server.TryDirectRecord(record.AsSpan(0, written), destination, output, out produced, out _);
        Assert.AreEqual(DirectRecordKind.Application, kind);
        Assert.AreEqual(4, produced);
        CollectionAssert.AreEqual(payload, destination);
    }

    [TestMethod]
    public void CloseNotifyIsAControlRecord()
    {
        using HandshakePair pair = HandshakePair.Run();
        byte[] record = new byte[64];
        int written = pair.Client.ProtectAlert(1, 0, record);
        var output = new TlsOutput();
        DirectRecordKind kind = pair.Server.TryDirectRecord(record.AsSpan(0, written), [], output, out int produced, out _);
        Assert.AreEqual(DirectRecordKind.Control, kind);
        Assert.AreEqual(0, produced);
        Assert.AreEqual(TlsEngineState.Closed, pair.Server.State);
        Assert.AreEqual(1, output.EventCount);
        Assert.AreEqual(TlsEventKind.PeerAlert, output.Event(0).Kind);
        Assert.AreEqual(0, output.Event(0).Alert);
    }

    private static async Task<long> IdleAfterIo(bool managed, X509Certificate2 certificate, int count)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetTotalMemory(forceFullCollection: true);
        var held = new System.Collections.Generic.List<IDisposable>(count * 2);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            for (int i = 0; i < count; i++)
            {
                Task<TcpClient> accepted = listener.AcceptTcpClientAsync();
                var clientTcp = new TcpClient();
                await clientTcp.ConnectAsync(IPAddress.Loopback, port);
                TcpClient serverTcp = await accepted;
                held.Add(clientTcp);
                held.Add(serverTcp);
                Task<Stream> serverAuth = Task.Run(() => Authenticate(serverTcp.GetStream(), certificate, managed, server: true));
                Task<Stream> clientAuth = Authenticate(clientTcp.GetStream(), certificate, managed, server: false);
                await Task.WhenAll(serverAuth, clientAuth);
                Stream client = await clientAuth;
                Stream server = await serverAuth;
                held.Add(client);
                held.Add(server);
                await client.WriteAsync(new byte[] { 1 });
                Assert.AreEqual(1, await server.ReadAsync(new byte[1]));
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long after = GC.GetTotalMemory(forceFullCollection: true);
            return (after - before) / count;
        }
        finally
        {
            listener.Stop();
            foreach (IDisposable item in held)
            {
                item.Dispose();
            }
        }
    }

    private static async Task<Stream> Authenticate(Stream inner, X509Certificate2 certificate, bool managed, bool server)
    {
        if (!managed)
        {
            var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
            if (server)
            {
                await ssl.AuthenticateAsServerAsync(ServerOptions(certificate));
            }
            else
            {
                await ssl.AuthenticateAsClientAsync(ClientOptions());
            }

            return ssl;
        }

        var stream = new TlsStream(inner);
        if (server)
        {
            await stream.AuthenticateAsServerAsync(ServerOptions(certificate));
        }
        else
        {
            await stream.AuthenticateAsClientAsync(ClientOptions());
        }

        return stream;
    }

    private static async Task<(TlsStream Client, TlsStream Server)> Pair(X509Certificate2 certificate, int serverChunk, TlsStreamOptions? serverOptions = null)
    {
        TcpListener listener = Listen();
        Task<TcpClient> accepted = listener.AcceptTcpClientAsync();
        var clientTcp = new TcpClient();
        await clientTcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        TcpClient serverTcp = await accepted;
        listener.Stop();
        Stream serverInner = serverTcp.GetStream();
        if (serverChunk > 0)
        {
            serverInner = new ChunkedStream(serverInner, serverChunk);
        }

        var client = new TlsStream(clientTcp.GetStream());
        var server = new TlsStream(serverInner, serverOptions);
        Task serverAuth = server.AuthenticateAsServerAsync(ServerOptions(certificate));
        await client.AuthenticateAsClientAsync(ClientOptions());
        await serverAuth;
        return (client, server);
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static SslClientAuthenticationOptions ClientOptions() => new()
    {
        TargetHost = "localhost",
        EnabledSslProtocols = SslProtocols.Tls13,
        RemoteCertificateValidationCallback = static (_, _, _, _) => true,
    };

    private static SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate) => new()
    {
        ServerCertificate = certificate,
        EnabledSslProtocols = SslProtocols.Tls13,
    };

    private static async Task<byte[]> ReadExact(Stream stream, int count)
    {
        var buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset));
            if (read == 0)
            {
                throw new IOException("The stream ended after " + offset + " bytes.");
            }

            offset += read;
        }

        return buffer;
    }

    private static byte[] Random(int count)
    {
        byte[] buffer = new byte[count];
        RandomNumberGenerator.Fill(buffer);
        return buffer;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private sealed class HoldingStream : Stream
    {
        private readonly Stream _inner;

        internal HoldingStream(Stream inner) => _inner = inner;

        internal bool SyncWriteCalled { get; private set; }

        internal TaskCompletionSource? Hold { get; set; }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            SyncWriteCalled = true;
            throw new InvalidOperationException("synchronous write");
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            SyncWriteCalled = true;
            throw new InvalidOperationException("synchronous write");
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource? hold = Hold;
            if (hold is null)
            {
                return _inner.WriteAsync(buffer, cancellationToken);
            }

            cancellationToken.Register(() => hold.TrySetCanceled(cancellationToken));
            return new ValueTask(hold.Task);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class ChunkedStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _limit;

        internal ChunkedStream(Stream inner, int limit)
        {
            _inner = inner;
            _limit = limit;
        }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, _limit));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length > _limit)
            {
                buffer = buffer[.._limit];
            }

            return _inner.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length > _limit)
            {
                buffer = buffer[.._limit];
            }

            return _inner.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>In-memory duplex. A read returns every byte already queued, and waits when the queue is empty.</summary>
    private sealed class MemoryDuplex : Stream
    {
        private readonly object _gate = new();
        private byte[] _pending = new byte[64 * 1024];
        private int _count;
        private TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal MemoryDuplex? Peer { get; set; }

        internal int MaxRead { get; set; } = int.MaxValue;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            lock (_gate)
            {
                while (_count == 0)
                {
                    Monitor.Wait(_gate);
                }

                return Take(buffer);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                Task ready;
                lock (_gate)
                {
                    if (_count > 0)
                    {
                        return Take(buffer.Span);
                    }

                    ready = _ready.Task;
                }

                await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer) => Peer!.Append(buffer);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Peer!.Append(buffer.Span);
            return default;
        }

        private void Append(ReadOnlySpan<byte> buffer)
        {
            lock (_gate)
            {
                if (_count + buffer.Length > _pending.Length)
                {
                    var grown = new byte[Math.Max(_pending.Length * 2, _count + buffer.Length)];
                    _pending.AsSpan(0, _count).CopyTo(grown);
                    _pending = grown;
                }

                buffer.CopyTo(_pending.AsSpan(_count));
                _count += buffer.Length;
                _ready.TrySetResult(true);
                _ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Monitor.PulseAll(_gate);
            }
        }

        private int Take(Span<byte> buffer)
        {
            int n = Math.Min(buffer.Length, Math.Min(_count, MaxRead));
            _pending.AsSpan(0, n).CopyTo(buffer);
            _pending.AsSpan(n, _count - n).CopyTo(_pending);
            _count -= n;
            return n;
        }
    }
}
