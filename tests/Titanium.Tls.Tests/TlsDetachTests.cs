using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class TlsDetachTests
{
    [TestMethod]
    public void DetachTrafficReturnsNullBeforeConnected()
    {
        using var client = new TlsEngine(TlsRole.Client);
        using var server = new TlsEngine(TlsRole.Server);
        Assert.IsNull(client.DetachTraffic());
        Assert.IsNull(server.DetachTraffic());
    }

    [TestMethod]
    public void TryDetachReturnsNullBeforeAuthentication()
    {
        using var transport = new MemoryStream();
        using var stream = new TlsStream(transport);
        Assert.IsNull(stream.TryDetach());
    }

    [TestMethod]
    public async Task TryDetachReturnsNullWhenKeyUpdatePending()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream client, TlsStream server, TrackingStream tracking) = await PairWithTracking(certificate);
        try
        {
            client.UpdateKeys();
            Assert.IsNull(client.TryDetach());
        }
        finally
        {
            client.Dispose();
            server.Dispose();
            tracking.Dispose();
        }
    }

    [TestMethod]
    public async Task TryDetachReturnsNullAfterShutdown()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream client, TlsStream server, TrackingStream tracking) = await PairWithTracking(certificate);
        try
        {
            await client.ShutdownAsync();
            Assert.IsNull(client.TryDetach());
        }
        finally
        {
            client.Dispose();
            server.Dispose();
            tracking.Dispose();
        }
    }

    [TestMethod]
    public async Task TryDetachWithoutBufferedDataReturnsEmptyTails()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream client, TlsStream server, TrackingStream tracking) = await PairWithTracking(certificate);
        try
        {
            TlsStreamDetach? detach = client.TryDetach();
            Assert.IsNotNull(detach);
            Assert.IsTrue(detach.CiphertextTail.IsEmpty);
            Assert.IsTrue(detach.PlaintextTail.IsEmpty);
            Assert.IsNull(client.TryDetach());
            detach.Dispose();
        }
        finally
        {
            client.Dispose();
            server.Dispose();
            tracking.Dispose();
        }
    }

    [TestMethod]
    public async Task TryDetachTransfersTailsAndLeavesTransportOpen()
    {
        using X509Certificate2 certificate = Certificate();
        (TlsStream client, TlsStream server, TrackingStream tracking) = await PairWithTracking(certificate);
        try
        {
            byte[] payload = new byte[2 * TlsRecordProtector.MaxPlaintext];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(i * 31 + 7);
            }

            await server.WriteAsync(payload);
            byte[] first = new byte[10];
            Assert.AreEqual(first.Length, client.Read(first));
            CollectionAssert.AreEqual(payload[..first.Length], first);

            TlsStreamDetach? detach = client.TryDetach();
            Assert.IsNotNull(detach);
            Assert.IsNotNull(detach.Keys.Read);
            Assert.IsNotNull(detach.Keys.Write);
            Assert.IsFalse(detach.Keys.IsTls12);
            Assert.AreEqual(TlsAeadSuite.Aes128Gcm, detach.Keys.Suite);
            Assert.AreEqual(SslProtocols.Tls13, detach.Protocol);
            Assert.AreEqual(TlsCipherSuite.TLS_AES_128_GCM_SHA256, detach.CipherSuite);
            Assert.IsFalse(detach.LeaveTransportOpen);
            Assert.IsTrue(detach.PlaintextTail.Length > 0);
            Assert.IsTrue(detach.CiphertextTail.Length > 0);
            CollectionAssert.AreEqual(
                payload.AsSpan(first.Length, detach.PlaintextTail.Length).ToArray(),
                detach.PlaintextTail.ToArray());

            client.Dispose();
            Assert.IsFalse(tracking.Disposed);

            using (var fallback = new TlsRecordLayerStream(detach))
            {
                byte[] rest = new byte[payload.Length - first.Length];
                int offset = 0;
                while (offset < rest.Length)
                {
                    int read = fallback.Read(rest.AsSpan(offset));
                    Assert.AreNotEqual(0, read);
                    offset += read;
                }

                CollectionAssert.AreEqual(payload[first.Length..], rest);
            }

            Assert.IsTrue(tracking.Disposed);
        }
        finally
        {
            client.Dispose();
            server.Dispose();
            tracking.Dispose();
        }
    }

    [TestMethod]
    public async Task TlsRecordLayerStreamRoundTripsRecords()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 1;
        iv[0] = 2;
        using var clientWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var clientRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var serverWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var serverRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var wire = new MemoryStream();
        var clientDetach = new TlsStreamDetach(
            new TlsTrafficKeys(clientRead, clientWrite, false, TlsAeadSuite.Aes128Gcm),
            wire,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var client = new TlsRecordLayerStream(clientDetach);
        var serverDetach = new TlsStreamDetach(
            new TlsTrafficKeys(serverRead, serverWrite, false, TlsAeadSuite.Aes128Gcm),
            wire,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var server = new TlsRecordLayerStream(serverDetach);

        byte[] payload = new byte[100];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)i;
        }

        client.Write(payload, 0, payload.Length);
        Assert.IsTrue(wire.Length > payload.Length);
        wire.Position = 0;
        byte[] received = new byte[payload.Length];
        Assert.AreEqual(payload.Length, server.Read(received, 0, received.Length));
        CollectionAssert.AreEqual(payload, received);

        wire.SetLength(0);
        wire.Position = 0;
        byte[] asyncPayload = new byte[64];
        for (int i = 0; i < asyncPayload.Length; i++)
        {
            asyncPayload[i] = (byte)(255 - i);
        }

        await client.WriteAsync(asyncPayload);
        wire.Position = 0;
        byte[] asyncReceived = new byte[asyncPayload.Length];
        Assert.AreEqual(asyncPayload.Length, await server.ReadAsync(asyncReceived));
        CollectionAssert.AreEqual(asyncPayload, asyncReceived);
    }

    [TestMethod]
    public async Task TlsRecordLayerStreamShutdownSendsCloseNotifyOnce()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 21;
        iv[0] = 22;
        using var clientWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var clientRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var serverWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var serverRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var wire = new MemoryStream();
        var clientDetach = new TlsStreamDetach(
            new TlsTrafficKeys(clientRead, clientWrite, false, TlsAeadSuite.Aes128Gcm),
            wire,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var client = new TlsRecordLayerStream(clientDetach);
        var serverDetach = new TlsStreamDetach(
            new TlsTrafficKeys(serverRead, serverWrite, false, TlsAeadSuite.Aes128Gcm),
            wire,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var server = new TlsRecordLayerStream(serverDetach);

        await client.ShutdownAsync();
        Assert.AreSame(wire, client.Transport);
        wire.Position = 0;
        Assert.AreEqual(0, await server.ReadAsync(new byte[1]));

        long afterFirst = wire.Length;
        await client.ShutdownAsync();
        Assert.AreEqual(afterFirst, wire.Length, "a second shutdown must not emit another close_notify");
    }

    [TestMethod]
    public void TlsRecordLayerStreamDrainsTailsAndSkipsControlRecords()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 3;
        iv[0] = 4;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);

        byte[] alert = new byte[64];
        int alertLength = write.Protect(21, [1, 0], alert);
        byte[] empty = new byte[64];
        int emptyLength = write.Protect(23, ReadOnlySpan<byte>.Empty, empty);
        byte[] app = new byte[64];
        int appLength = write.Protect(23, "hello"u8, app);

        byte[] ciphertext = InboundBufferPool.Rent();
        int offset = 0;
        alert.AsSpan(0, alertLength).CopyTo(ciphertext.AsSpan(offset));
        offset += alertLength;
        empty.AsSpan(0, emptyLength).CopyTo(ciphertext.AsSpan(offset));
        offset += emptyLength;
        app.AsSpan(0, appLength).CopyTo(ciphertext.AsSpan(offset));
        offset += appLength;

        byte[] plaintext = ArrayPool<byte>.Shared.Rent(16);
        "tail"u8.CopyTo(plaintext);
        var detach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            new MemoryStream(),
            leaveTransportOpen: true,
            ciphertext,
            0,
            offset,
            plaintext,
            0,
            4,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var stream = new TlsRecordLayerStream(detach);

        byte[] buffer = new byte[2];
        Assert.AreEqual(2, stream.Read(buffer));
        CollectionAssert.AreEqual("ta"u8.ToArray(), buffer);
        Assert.AreEqual(2, stream.Read(buffer));
        CollectionAssert.AreEqual("il"u8.ToArray(), buffer);
        byte[] hello = new byte[5];
        Assert.AreEqual(5, stream.Read(hello));
        CollectionAssert.AreEqual("hello"u8.ToArray(), hello);
        Assert.AreEqual(0, stream.Read(hello));
    }

    [TestMethod]
    public void TakeKeys_ReturnsDefaultOnSecondCall()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var detach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            new MemoryStream(),
            leaveTransportOpen: true,
            Array.Empty<byte>(),
            0,
            0,
            Array.Empty<byte>(),
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        var first = detach.TakeKeys();
        Assert.IsNotNull(first.Read);
        Assert.IsNotNull(first.Write);
        var second = detach.TakeKeys();
        Assert.IsNull((object?)second.Read);
        Assert.IsNull((object?)second.Write);
        detach.Dispose();
    }

    [TestMethod]
    public async Task TlsRecordLayerStreamSplitsLargeWritesAndStashesRemainders()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 5;
        iv[0] = 6;
        using var clientWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var clientRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var serverWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var serverRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var wire = new MemoryStream();
        var clientDetach = new TlsStreamDetach(
            new TlsTrafficKeys(clientRead, clientWrite, false, TlsAeadSuite.Aes128Gcm),
            wire,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var client = new TlsRecordLayerStream(clientDetach);
        var serverDetach = new TlsStreamDetach(
            new TlsTrafficKeys(serverRead, serverWrite, false, TlsAeadSuite.Aes128Gcm),
            wire,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var server = new TlsRecordLayerStream(serverDetach);

        byte[] payload = new byte[TlsRecordProtector.MaxPlaintext + 10];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 17 + 3);
        }

        client.Write(payload);
        wire.Position = 0;
        byte[] received = new byte[payload.Length];
        int offset = 0;
        while (offset < received.Length)
        {
            int read = server.Read(received.AsSpan(offset, Math.Min(50, received.Length - offset)));
            Assert.AreNotEqual(0, read);
            offset += read;
        }

        CollectionAssert.AreEqual(payload, received);

        wire.SetLength(0);
        wire.Position = 0;
        await client.WriteAsync(payload);
        wire.Position = 0;
        byte[] asyncReceived = new byte[payload.Length];
        offset = 0;
        while (offset < asyncReceived.Length)
        {
            int read = await server.ReadAsync(asyncReceived.AsMemory(offset, Math.Min(50, asyncReceived.Length - offset)));
            Assert.AreNotEqual(0, read);
            offset += read;
        }

        CollectionAssert.AreEqual(payload, asyncReceived);
    }

    [TestMethod]
    public void TlsRecordLayerStreamRejectsMalformedRecords()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 7;
        iv[0] = 8;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);

        byte[] record = new byte[64];
        int written = write.Protect(23, "data"u8, record);
        record[written - 1] ^= 1;
        byte[] tampered = InboundBufferPool.Rent();
        record.AsSpan(0, written).CopyTo(tampered);
        var tamperedDetach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            new MemoryStream(),
            leaveTransportOpen: true,
            tampered,
            0,
            written,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using (var stream = new TlsRecordLayerStream(tamperedDetach))
        {
            InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() => stream.Read(new byte[16]));
            Assert.AreEqual(nameof(TlsRecordAlert.BadRecordMac), error.Message);
        }

        byte[] overflow = InboundBufferPool.Rent();
        overflow[0] = 23;
        overflow[1] = 3;
        overflow[2] = 3;
        overflow[3] = 0xFF;
        overflow[4] = 0xFF;
        using var overflowRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var overflowWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var overflowDetach = new TlsStreamDetach(
            new TlsTrafficKeys(overflowRead, overflowWrite, false, TlsAeadSuite.Aes128Gcm),
            new MemoryStream(),
            leaveTransportOpen: true,
            overflow,
            0,
            5,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using (var stream = new TlsRecordLayerStream(overflowDetach))
        {
            InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() => stream.Read(new byte[16]));
            Assert.AreEqual(nameof(TlsRecordAlert.RecordOverflow), error.Message);
        }
    }

    [TestMethod]
    public async Task TlsRecordLayerStreamHandlesEmptyAndUnsupportedOperations()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 9;
        iv[0] = 10;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var wire = new MemoryStream();
        var detach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            wire,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        var stream = new TlsRecordLayerStream(detach);

        Assert.IsTrue(stream.CanRead);
        Assert.IsTrue(stream.CanWrite);
        Assert.IsFalse(stream.CanSeek);
        Assert.ThrowsExactly<NotSupportedException>(() => _ = stream.Length);
        Assert.ThrowsExactly<NotSupportedException>(() => _ = stream.Position);
        Assert.ThrowsExactly<NotSupportedException>(() => stream.Position = 0);
        Assert.ThrowsExactly<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.ThrowsExactly<NotSupportedException>(() => stream.SetLength(0));
        Assert.AreEqual(0, stream.Read(Span<byte>.Empty));
        Assert.AreEqual(0, await stream.ReadAsync(Memory<byte>.Empty));
        stream.Write(ReadOnlySpan<byte>.Empty);
        await stream.WriteAsync(ReadOnlyMemory<byte>.Empty);
        stream.Flush();
        await stream.FlushAsync();

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => _ = await stream.ReadAsync(new byte[1], cancelled.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await stream.WriteAsync(new byte[1], cancelled.Token));

        stream.Dispose();
        Assert.IsFalse(stream.CanRead);
        Assert.IsFalse(stream.CanWrite);
        Assert.ThrowsExactly<ObjectDisposedException>(() => stream.Read(new byte[1]));
        Assert.ThrowsExactly<ObjectDisposedException>(() => stream.Write(new byte[1]));
        Assert.ThrowsExactly<ObjectDisposedException>(() => stream.Flush());
        Assert.ThrowsExactly<ObjectDisposedException>(() => stream.FlushAsync());
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = stream.ReadAsync(new byte[1]).AsTask());
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = stream.WriteAsync(new byte[1]).AsTask());
    }

    [TestMethod]
    public void TlsStreamDetachDisposeHonorsLeaveTransportOpen()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 11;
        iv[0] = 12;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var openTransport = new TrackingStream(new MemoryStream());
        var openDetach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            openTransport,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        openDetach.Dispose();
        openDetach.Dispose();
        Assert.IsFalse(openTransport.Disposed);

        using var write2 = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read2 = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var closedTransport = new TrackingStream(new MemoryStream());
        var closedDetach = new TlsStreamDetach(
            new TlsTrafficKeys(read2, write2, false, TlsAeadSuite.Aes128Gcm),
            closedTransport,
            leaveTransportOpen: false,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        closedDetach.Dispose();
        Assert.IsTrue(closedTransport.Disposed);
    }

    [TestMethod]
    public void TlsStreamDetachDisposeSkipsBuffersItDoesNotOwn()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 25;
        iv[0] = 26;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        byte[] ciphertext = new byte[13];
        byte[] plaintext = new byte[39];
        for (int i = 0; i < plaintext.Length; i++)
        {
            plaintext[i] = (byte)(i + 1);
        }

        var transport = new TrackingStream(new MemoryStream());
        var detach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            transport,
            leaveTransportOpen: false,
            ciphertext,
            0,
            ciphertext.Length,
            plaintext,
            0,
            plaintext.Length,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256,
            ownsCiphertextBuffer: false,
            ownsPlaintextBuffer: false);

        detach.Dispose();

        Assert.IsTrue(transport.Disposed);
        CollectionAssert.AreEqual(new byte[13], ciphertext);
        CollectionAssert.AreEqual(Enumerable.Range(1, plaintext.Length).Select(i => (byte)i).ToArray(), plaintext);
    }

    [TestMethod]
    public void TlsRecordLayerStreamReadsPartialHeaderAndCompacts()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 13;
        iv[0] = 14;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        byte[] record = new byte[64];
        int written = write.Protect(23, "abc"u8, record);
        using var wire = new MemoryStream(record, 0, written);
        var detach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            wire,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var stream = new TlsRecordLayerStream(detach);
        byte[] buffer = new byte[3];
        Assert.AreEqual(3, stream.Read(buffer));
        CollectionAssert.AreEqual("abc"u8.ToArray(), buffer);
        Assert.AreEqual(0, stream.Read(buffer));
    }

    [TestMethod]
    public async Task TlsRecordLayerStreamAsyncDrainsTailAndReturnsZeroAtEof()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 17;
        iv[0] = 18;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        byte[] plaintext = ArrayPool<byte>.Shared.Rent(16);
        "tail"u8.CopyTo(plaintext);
        var detach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            new MemoryStream(),
            leaveTransportOpen: true,
            null,
            0,
            0,
            plaintext,
            0,
            4,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var stream = new TlsRecordLayerStream(detach);
        byte[] buffer = new byte[4];
        Assert.AreEqual(4, await stream.ReadAsync(buffer));
        CollectionAssert.AreEqual("tail"u8.ToArray(), buffer);
        Assert.AreEqual(0, await stream.ReadAsync(buffer));
    }

    [TestMethod]
    public void TlsRecordLayerStreamCompactsPartialRecord()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 15;
        iv[0] = 16;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        byte[] first = new byte[64];
        int firstLength = write.Protect(23, "one"u8, first);
        byte[] second = new byte[64];
        int secondLength = write.Protect(23, "two"u8, second);
        byte[] wireBytes = new byte[firstLength + secondLength];
        first.AsSpan(0, firstLength).CopyTo(wireBytes);
        second.AsSpan(0, secondLength).CopyTo(wireBytes.AsSpan(firstLength));
        using var wire = new ChunkedStream(wireBytes, firstLength + 3);
        var detach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            wire,
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var stream = new TlsRecordLayerStream(detach);
        byte[] buffer = new byte[3];
        Assert.AreEqual(3, stream.Read(buffer));
        CollectionAssert.AreEqual("one"u8.ToArray(), buffer);
        Assert.AreEqual(3, stream.Read(buffer));
        CollectionAssert.AreEqual("two"u8.ToArray(), buffer);
    }

    [TestMethod]
    public void TlsStreamDetach_ReplaceTransportAndPrependCiphertext()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 19;
        iv[0] = 20;
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);

        byte[] pooled = InboundBufferPool.Rent();
        "tail"u8.CopyTo(pooled);
        var detach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            new MemoryStream(),
            leaveTransportOpen: true,
            pooled,
            0,
            4,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);

        var replacement = new MemoryStream();
        detach.ReplaceTransport(replacement);
        Assert.AreSame(replacement, detach.Transport);

        detach.PrependCiphertext(ReadOnlySpan<byte>.Empty);
        CollectionAssert.AreEqual("tail"u8.ToArray(), detach.CiphertextTail.ToArray());

        detach.PrependCiphertext([5, 6, 7]);
        CollectionAssert.AreEqual(
            new byte[] { (byte)'t', (byte)'a', (byte)'i', (byte)'l', 5, 6, 7 },
            detach.CiphertextTail.ToArray());
        detach.Dispose();

        using var read2 = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var write2 = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var emptyDetach = new TlsStreamDetach(
            new TlsTrafficKeys(read2, write2, false, TlsAeadSuite.Aes128Gcm),
            new MemoryStream(),
            leaveTransportOpen: true,
            null,
            0,
            0,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        emptyDetach.PrependCiphertext([9, 8]);
        CollectionAssert.AreEqual(new byte[] { 9, 8 }, emptyDetach.CiphertextTail.ToArray());
        emptyDetach.Dispose();
    }

    [TestMethod]
    public void TlsRecordLayerStream_SizesBufferForTailAboveOneRecord()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 21;
        iv[0] = 22;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);

        byte[] plaintext = new byte[10_000];
        for (int i = 0; i < plaintext.Length; i++)
        {
            plaintext[i] = (byte)(i * 13 + 5);
        }

        byte[] first = new byte[plaintext.Length + 64];
        int firstLength = write.Protect(23, plaintext, first);
        byte[] second = new byte[plaintext.Length + 64];
        int secondLength = write.Protect(23, plaintext, second);
        byte[] combined = new byte[firstLength + secondLength];
        first.AsSpan(0, firstLength).CopyTo(combined);
        second.AsSpan(0, secondLength).CopyTo(combined.AsSpan(firstLength));
        Assert.IsTrue(combined.Length > InboundBufferPool.BufferLength);
        Assert.IsTrue(combined.Length <= 65_536);

        var detach = new TlsStreamDetach(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            new MemoryStream(),
            leaveTransportOpen: true,
            combined,
            0,
            combined.Length,
            null,
            0,
            0,
            SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        using var stream = new TlsRecordLayerStream(detach);
        byte[] received = new byte[plaintext.Length * 2];
        int offset = 0;
        while (offset < received.Length)
        {
            int n = stream.Read(received.AsSpan(offset, Math.Min(4096, received.Length - offset)));
            Assert.AreNotEqual(0, n);
            offset += n;
        }

        CollectionAssert.AreEqual(plaintext, received.AsSpan(0, plaintext.Length).ToArray());
        CollectionAssert.AreEqual(plaintext, received.AsSpan(plaintext.Length).ToArray());
    }

    [TestMethod]
    public async Task TlsRecordLayerStream_StreamsTailAboveTheSohCeiling()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 23;
        iv[0] = 24;

        byte[] plaintext = new byte[16_000];
        for (int i = 0; i < plaintext.Length; i++)
        {
            plaintext[i] = (byte)(i * 7 + 1);
        }

        byte[] combined;
        using (var writer = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
        {
            var parts = new List<byte[]>();
            int total = 0;
            for (int i = 0; i < 5; i++)
            {
                byte[] record = new byte[plaintext.Length + 64];
                int length = writer.Protect(23, plaintext, record);
                parts.Add(record.AsSpan(0, length).ToArray());
                total += length;
            }

            combined = new byte[total];
            int offset = 0;
            foreach (byte[] part in parts)
            {
                part.CopyTo(combined, offset);
                offset += part.Length;
            }
        }

        Assert.IsTrue(combined.Length > 65_536);

        using (var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
        using (var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
        {
            var detach = new TlsStreamDetach(
                new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
                new MemoryStream(),
                leaveTransportOpen: true,
                combined,
                0,
                combined.Length,
                null,
                0,
                0,
                SslProtocols.Tls13,
                TlsCipherSuite.TLS_AES_128_GCM_SHA256);
            using var stream = new TlsRecordLayerStream(detach);
            byte[] received = new byte[plaintext.Length * 5];
            int offset = 0;
            while (offset < received.Length)
            {
                int n = stream.Read(received.AsSpan(offset, Math.Min(1000, received.Length - offset)));
                Assert.AreNotEqual(0, n);
                offset += n;
            }

            for (int i = 0; i < 5; i++)
            {
                CollectionAssert.AreEqual(plaintext, received.AsSpan(i * plaintext.Length, plaintext.Length).ToArray());
            }
        }

        using (var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
        using (var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
        {
            var detach = new TlsStreamDetach(
                new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
                new MemoryStream(),
                leaveTransportOpen: true,
                combined,
                0,
                combined.Length,
                null,
                0,
                0,
                SslProtocols.Tls13,
                TlsCipherSuite.TLS_AES_128_GCM_SHA256);
            using var stream = new TlsRecordLayerStream(detach);
            byte[] received = new byte[plaintext.Length * 5];
            int offset = 0;
            while (offset < received.Length)
            {
                int n = await stream.ReadAsync(received.AsMemory(offset, Math.Min(1000, received.Length - offset)));
                Assert.AreNotEqual(0, n);
                offset += n;
            }

            for (int i = 0; i < 5; i++)
            {
                CollectionAssert.AreEqual(plaintext, received.AsSpan(i * plaintext.Length, plaintext.Length).ToArray());
            }
        }
    }

    private static async Task<(TlsStream Client, TlsStream Server, TrackingStream ClientTransport)> PairWithTracking(X509Certificate2 certificate)
    {
        TcpListener listener = Listen();
        Task<TlsStream> accepted = Task.Run(async () =>
        {
            TcpClient acceptedTcp = await listener.AcceptTcpClientAsync();
            var server = new TlsStream(acceptedTcp.GetStream());
            await server.AuthenticateAsServerAsync(ServerOptions(certificate));
            return server;
        });
        TcpClient clientTcp = Connect(listener);
        var tracking = new TrackingStream(clientTcp.GetStream());
        var client = new TlsStream(tracking);
        await client.AuthenticateAsClientAsync(ClientOptions());
        TlsStream server = await accepted;
        listener.Stop();
        return (client, server, tracking);
    }

    private sealed class ChunkedStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunkSize;
        private int _position;

        internal ChunkedStream(byte[] data, int chunkSize)
        {
            _data = data;
            _chunkSize = chunkSize;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = _data.Length - _position;
            int take = Math.Min(Math.Min(count, _chunkSize), remaining);
            if (take <= 0)
            {
                return 0;
            }

            Buffer.BlockCopy(_data, _position, buffer, offset, take);
            _position += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int remaining = _data.Length - _position;
            int take = Math.Min(Math.Min(buffer.Length, _chunkSize), remaining);
            if (take <= 0)
            {
                return new ValueTask<int>(0);
            }

            _data.AsSpan(_position, take).CopyTo(buffer.Span);
            _position += take;
            return new ValueTask<int>(take);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TrackingStream : Stream
    {
        private readonly Stream _inner;

        internal TrackingStream(Stream inner) => _inner = inner;

        internal bool Disposed { get; private set; }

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

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposed = true;
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static TcpClient Connect(TcpListener listener)
    {
        var client = new TcpClient();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        return client;
    }

    private static SslClientAuthenticationOptions ClientOptions() => new()
    {
        TargetHost = "localhost",
        EnabledSslProtocols = SslProtocols.Tls13,
        RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        ApplicationProtocols = [SslApplicationProtocol.Http2],
    };

    private static SslServerAuthenticationOptions ServerOptions(X509Certificate2 certificate) => new()
    {
        ServerCertificate = certificate,
        EnabledSslProtocols = SslProtocols.Tls13,
        ApplicationProtocols = [SslApplicationProtocol.Http2],
    };

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
