using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public sealed class H3OneThreadOriginTlsTests
{
    [TestMethod]
    public void TryAttach_ReturnsNullBeforeAuthentication()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var tls = new TlsStream(Stream.Null);
        using var stream = new HttpServerStream(proxy, tls, new DefaultBufferPool(), default);
        var connection = new TcpServerConnection(proxy, socket, stream, "origin.test", 443, true,
            SslApplicationProtocol.Http11, new Version(1, 1), null, null, "unauth");
        Assert.IsNull(H3OneThreadOriginTls.TryAttach(connection));
    }

    [TestMethod]
    public void TryAttach_ReturnsNullForPlainTransport()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var stream = new HttpServerStream(proxy, Stream.Null, new DefaultBufferPool(), default);
        var connection = new TcpServerConnection(proxy, socket, stream, "origin.test", 80, false,
            SslApplicationProtocol.Http11, new Version(1, 1), null, null, "plain");
        Assert.IsNull(H3OneThreadOriginTls.TryAttach(connection));
    }

    [TestMethod]
    public async Task ProtectAndRead_RoundTripsApplicationData()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        Assert.IsTrue(pair.Client.TryProtectRequest("GET / HTTP/1.1\r\nHost: h\r\n\r\n"u8));
        pair.SendPending();
        byte[] request = await pair.ReadServerPlainAsync();
        StringAssert.Contains(Encoding.ASCII.GetString(request), "GET / HTTP/1.1");

        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        byte[] response = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(response), "HTTP/1.1 200 OK");
        StringAssert.Contains(Encoding.ASCII.GetString(response), "ok");
    }

    [TestMethod]
    public async Task NewSessionTicket_IsSkippedAndIdleKeepSucceeds()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
        byte[] first = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(first), "200 OK");
        Assert.IsTrue(pair.Client.TryKeepIdle(pair.ClientSocket), "a post-handshake ticket must not close an idle origin");
        await pair.Server.WriteAsync("HTTP/1.1 204 No Content\r\n\r\n"u8.ToArray());
        byte[] second = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(second), "204 No Content");
    }

    [TestMethod]
    public async Task KeyUpdate_RotatesAndStillDecrypts()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.Server.UpdateKeys();
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        byte[] response = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(response), "ok");
        if (pair.Client.HasPendingWrite)
        {
            pair.SendPending();
        }

        Assert.IsTrue(pair.Client.TryProtectRequest("GET /next HTTP/1.1\r\nHost: h\r\n\r\n"u8));
        pair.SendPending();
        byte[] next = await pair.ReadServerPlainAsync();
        StringAssert.Contains(Encoding.ASCII.GetString(next), "GET /next");
    }

    [TestMethod]
    public async Task CloseNotify_EndsTheOriginRead()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        await pair.Server.ShutdownAsync();
        pair.ClientSocket.Blocking = false;
        var buffer = new byte[16];
        int read = 0;
        for (var i = 0; i < 50 && read == 0; i++)
        {
            read = pair.Client.ReadPlaintext(pair.ClientSocket, buffer);
            if (read == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(-1, read, "close_notify or EOF must end the origin read");
        Assert.IsTrue(pair.Client.IsClosed);
    }

    [TestMethod]
    public async Task CorruptRecord_FailsUnprotect()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.ServerSocket.Send([23, 3, 3, 0, 16, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        pair.ClientSocket.Blocking = false;
        var buffer = new byte[16];
        int read = 0;
        for (var i = 0; i < 50 && read == 0; i++)
        {
            read = pair.Client.ReadPlaintext(pair.ClientSocket, buffer);
            if (read == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(-1, read, "a bad record MAC must fail the origin read");
    }

    [TestMethod]
    public async Task Dispose_ReleasesProtectors()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.Client.Dispose();
        pair.Client.Dispose();
        Assert.IsFalse(pair.Client.TryProtectRequest("GET / HTTP/1.1\r\n\r\n"u8));
    }

    [TestMethod]
    public async Task TryAttach_ReturnsNullForTls12()
    {
        await using var pair = await OriginTlsPair.ConnectAsync(attach: false, protocol: SslProtocols.Tls12);
        Assert.IsNull(H3OneThreadOriginTls.TryAttach(pair.Connection), "TLS 1.2 cannot stay on the 1-RTT loop path");
    }

    [TestMethod]
    public async Task TryAttach_ReturnsNullWhenKeyUpdateIsPending()
    {
        await using var pair = await OriginTlsPair.ConnectAsync(attach: false);
        pair.ClientTls.UpdateKeys();
        Assert.IsNull(H3OneThreadOriginTls.TryAttach(pair.Connection), "a pending KeyUpdate must refuse detach");
    }

    [TestMethod]
    public async Task TryAttach_KeepsHandshakeTailsAndStillDecrypts()
    {
        await using var pair = await OriginTlsPair.ConnectAsync(attach: false);
        byte[] payload = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        await pair.Server.WriteAsync(payload);
        var scratch = new byte[1];
        int first = await pair.ClientTls.ReadAsync(scratch);
        Assert.AreEqual(1, first);
        var attached = H3OneThreadOriginTls.TryAttach(pair.Connection);
        Assert.IsNotNull(attached, "leftover TLS bytes must detach with the origin");
        pair.ReplaceClient(attached!);
        byte[] rest = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(rest), "ok");
        attached!.Dispose();
    }

    [TestMethod]
    public async Task PendingWrite_IsEmptyUntilARequestIsProtected()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        Assert.IsTrue(pair.Client.PendingWrite.IsEmpty);
        Assert.IsFalse(pair.Client.HasPendingWrite);
        pair.Client.AdvancePending(0);
        pair.Client.AdvancePending(-1);
        Assert.IsTrue(pair.Client.TryProtectRequest(ReadOnlySpan<byte>.Empty) || !pair.Client.HasPendingWrite);
        Assert.IsTrue(pair.Client.TryProtectRequest("GET / HTTP/1.1\r\nHost: h\r\n\r\n"u8));
        Assert.IsFalse(pair.Client.PendingWrite.IsEmpty);
        int half = Math.Max(1, pair.Client.PendingWrite.Length / 2);
        pair.Client.AdvancePending(half);
        Assert.IsTrue(pair.Client.HasPendingWrite);
        pair.SendPending();
        Assert.IsTrue(pair.Client.PendingWrite.IsEmpty);
    }

    [TestMethod]
    public async Task Protect_SplitsPlaintextLargerThanOneRecord()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        var payload = new byte[TlsRecordProtector.MaxPlaintext + 32];
        Array.Fill(payload, (byte)'A');
        Assert.IsTrue(pair.Client.TryProtectRequest(payload));
        pair.SendPending();
        var received = new byte[payload.Length + 64];
        int filled = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (filled < payload.Length && DateTime.UtcNow < deadline)
        {
            int n = await pair.Server.ReadAsync(received.AsMemory(filled));
            if (n == 0)
            {
                break;
            }

            filled += n;
        }

        Assert.AreEqual(payload.Length, filled);
        CollectionAssert.AreEqual(payload, received.AsSpan(0, filled).ToArray());
    }

    [TestMethod]
    public async Task ReadPlaintext_RejectsDisposedAndEmptyDestination()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        Assert.AreEqual(0, pair.Client.ReadPlaintext(pair.ClientSocket, Span<byte>.Empty));
        pair.Client.Dispose();
        Assert.AreEqual(0, pair.Client.ReadPlaintext(pair.ClientSocket, new byte[8]));
        Assert.IsFalse(pair.Client.TryKeepIdle(pair.ClientSocket));
        Assert.IsFalse(pair.Client.TryReattach(pair.ClientStream));
    }

    [TestMethod]
    public async Task PartialRecord_WaitsThenDecrypts()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        pair.ClientSocket.Blocking = false;
        var one = new byte[1];
        int first = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (first <= 0 && DateTime.UtcNow < deadline)
        {
            first = pair.Client.ReadPlaintext(pair.ClientSocket, one);
            if (first == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(1, first);
        byte[] rest = pair.ReadClientPlain();
        Assert.IsTrue(rest.Length > 0);
    }

    [TestMethod]
    public async Task OversizedRecord_FailsUnprotect()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.ServerSocket.Send([23, 3, 3, 0xFF, 0xFF]);
        pair.ClientSocket.Blocking = false;
        var buffer = new byte[16];
        int read = 0;
        for (var i = 0; i < 50 && read == 0; i++)
        {
            read = pair.Client.ReadPlaintext(pair.ClientSocket, buffer);
            if (read == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(-1, read, "a record longer than MaxCiphertext must fail the origin read");
    }

    [TestMethod]
    public async Task TryKeepIdle_RejectsApplicationDataAndClose()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        await Task.Delay(30);
        Assert.IsFalse(pair.Client.TryKeepIdle(pair.ClientSocket), "idle application data must not stay pooled");

        await using var closed = await OriginTlsPair.ConnectAsync();
        await closed.Server.ShutdownAsync();
        await Task.Delay(30);
        Assert.IsFalse(closed.Client.TryKeepIdle(closed.ClientSocket), "close_notify must drop an idle origin");
    }

    [TestMethod]
    public async Task TryReattach_PreservesUnreadCipherAndPlaintext()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        pair.ClientSocket.Blocking = false;
        var one = new byte[1];
        int first = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (first <= 0 && DateTime.UtcNow < deadline)
        {
            first = pair.Client.ReadPlaintext(pair.ClientSocket, one);
            if (first == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(1, first);
        Assert.IsTrue(pair.Client.TryReattach(pair.ClientStream));
        var buffer = new byte[128];
        int read = 0;
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (read <= 0 && DateTime.UtcNow < deadline)
        {
            try
            {
                read = pair.ClientStream.Transport.Read(buffer, 0, buffer.Length);
            }
            catch (IOException)
            {
                await Task.Delay(10);
            }
        }

        Assert.IsTrue(read > 0, "reattach must keep unread plaintext");
    }

    [TestMethod]
    public async Task ReadPlaintext_DecryptsBackToBackRecords()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        var first = new byte[TlsRecordProtector.MaxPlaintext];
        var second = new byte[64];
        Array.Fill(first, (byte)'A');
        Array.Fill(second, (byte)'B');
        await pair.Server.WriteAsync(first);
        await pair.Server.WriteAsync(second);
        pair.ClientSocket.Blocking = false;
        var buffer = new byte[first.Length + second.Length];
        int filled = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (filled < buffer.Length && DateTime.UtcNow < deadline)
        {
            int n = pair.Client.ReadPlaintext(pair.ClientSocket, buffer.AsSpan(filled));
            if (n > 0)
            {
                filled += n;
                continue;
            }

            if (n < 0)
            {
                break;
            }

            await Task.Delay(10);
        }

        Assert.AreEqual(buffer.Length, filled, "two TLS records must decrypt even when they arrive together");
        Assert.AreEqual((byte)'A', buffer[0]);
        Assert.AreEqual((byte)'B', buffer[^1]);
    }

    [TestMethod]
    public async Task KeyUpdate_WithoutResponse_StillDecrypts()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.Server.UpdateKeys();
        await pair.Server.WriteAsync("HTTP/1.1 204 No Content\r\n\r\n"u8.ToArray());
        byte[] response = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(response), "204 No Content");
    }

    [TestMethod]
    public async Task TryReattach_LetsTheStreamReadPlaintext()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        Assert.IsTrue(pair.Client.TryReattach(pair.ClientStream));
        var buffer = new byte[128];
        int read = 0;
        for (var i = 0; i < 50 && read == 0; i++)
        {
            try
            {
                read = pair.ClientStream.Transport.Read(buffer, 0, buffer.Length);
            }
            catch (IOException)
            {
                await Task.Delay(10);
            }

            if (read == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.IsTrue(read > 0, "reattached TLS must decrypt the origin response");
        StringAssert.Contains(Encoding.ASCII.GetString(buffer, 0, read), "200 OK");
    }

    [TestMethod]
    public async Task TryAttach_KeepsUnreadCiphertextWrittenBeforeDetach()
    {
        await using var pair = await OriginTlsPair.ConnectAsync(attach: false);
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        await Task.Delay(30);
        var attached = H3OneThreadOriginTls.TryAttach(pair.Connection);
        Assert.IsNotNull(attached, "ciphertext that arrived before detach must stay with the origin");
        pair.ReplaceClient(attached!);
        byte[] response = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(response), "ok");
        attached!.Dispose();
    }

    [TestMethod]
    public async Task TryAttach_KeepsACiphertextTailAfterAPartialTlsRead()
    {
        await using var pair = await OriginTlsPair.ConnectAsync(attach: false);
        var first = new byte[TlsRecordProtector.MaxPlaintext];
        Array.Fill(first, (byte)'A');
        await pair.Server.WriteAsync(first);
        pair.ServerSocket.Send([23, 3, 3, 0, 40, 1, 2, 3, 4, 5, 6, 7, 8]);
        await Task.Delay(30);
        pair.ClientSocket.Blocking = true;
        var scratch = new byte[1];
        Assert.AreEqual(1, await pair.ClientTls.ReadAsync(scratch));
        Assert.AreEqual((byte)'A', scratch[0]);
        if (pair.ClientSocket.Available > 0)
        {
            pair.ClientTls.GetType().GetMethod("FillSync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(pair.ClientTls, null);
        }

        var attached = H3OneThreadOriginTls.TryAttach(pair.Connection);
        Assert.IsNotNull(attached, "a ciphertext tail left in the TLS stream must detach with the origin");
        pair.ReplaceClient(attached!);
        attached!.Dispose();
    }

    [TestMethod]
    public async Task ReadPlaintext_CompactsAPartialPlaintextBuffer()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        var firstRecord = new byte[64];
        Array.Fill(firstRecord, (byte)'A');
        var second = new byte[64];
        Array.Fill(second, (byte)'B');
        await pair.Server.WriteAsync(firstRecord);
        await pair.Server.WriteAsync(second);
        await Task.Delay(200);
        pair.ClientSocket.Blocking = false;
        var one = new byte[1];
        int first = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (first <= 0 && DateTime.UtcNow < deadline)
        {
            first = pair.Client.ReadPlaintext(pair.ClientSocket, one);
            if (first == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(1, first);
        int cipherLeft = (int)typeof(H3OneThreadOriginTls).GetField("_cipherLength", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!
            - (int)typeof(H3OneThreadOriginTls).GetField("_cipherOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        int plainLeft = (int)typeof(H3OneThreadOriginTls).GetField("_plainLength", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!
            - (int)typeof(H3OneThreadOriginTls).GetField("_plainOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        int plainOffset = (int)typeof(H3OneThreadOriginTls).GetField("_plainOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        Assert.IsTrue(cipherLeft > 0, "the second record must still be buffered as ciphertext, cipherLeft=" + cipherLeft);
        Assert.IsTrue(plainLeft > 0, "the first record must still have unread plaintext, plainLeft=" + plainLeft);
        Assert.AreEqual(1, plainOffset, "a one-byte drain must leave the plaintext offset inside the first record");
        var cipher = (byte[])typeof(H3OneThreadOriginTls).GetField("_cipher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        int cipherOffset = (int)typeof(H3OneThreadOriginTls).GetField("_cipherOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        int recordLength = (cipher[cipherOffset + 3] << 8) | cipher[cipherOffset + 4];
        Assert.IsTrue(cipherLeft >= 5 + recordLength,
            "the buffered ciphertext must already hold the complete second record, cipherLeft=" + cipherLeft + " need=" + (5 + recordLength));
        var rest = new byte[1];
        int filled = 0;
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (filled < 8 && DateTime.UtcNow < deadline)
        {
            int n = pair.Client.ReadPlaintext(pair.ClientSocket, rest.AsSpan(filled));
            if (n > 0)
            {
                filled += n;
                continue;
            }

            if (n < 0)
            {
                break;
            }

            await Task.Delay(10);
        }

        Assert.IsTrue(filled > 0, "a second record must compact leftover plaintext and still decrypt");
    }

    [TestMethod]
    public async Task ReadPlaintext_ReturnsLeftoverPlaintextOnEof()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        pair.ClientSocket.Blocking = false;
        var one = new byte[1];
        int first = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (first <= 0 && DateTime.UtcNow < deadline)
        {
            first = pair.Client.ReadPlaintext(pair.ClientSocket, one);
            if (first == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(1, first);
        pair.ServerSocket.Shutdown(SocketShutdown.Send);
        var rest = new byte[64];
        int leftover = 0;
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (leftover <= 0 && DateTime.UtcNow < deadline)
        {
            leftover = pair.Client.ReadPlaintext(pair.ClientSocket, rest);
            if (leftover == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.IsTrue(leftover > 0, "EOF must still return plaintext that was already decrypted");
    }

    [TestMethod]
    public async Task ChangeCipherSpec_IsIgnored()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.ServerSocket.Send([20, 3, 3, 0, 1, 1]);
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        byte[] response = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(response), "ok");
        pair.ServerSocket.Send([20, 3, 3, 0, 1, 1]);
        await Task.Delay(20);
        Assert.IsTrue(pair.Client.TryKeepIdle(pair.ClientSocket), "a compatibility CCS must not drop an idle origin");
    }

    [TestMethod]
    public async Task ClosedOrigin_RejectsEmptyAndLaterReads()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        await pair.Server.ShutdownAsync();
        pair.ClientSocket.Blocking = false;
        var buffer = new byte[16];
        int read = 0;
        for (var i = 0; i < 50 && read == 0; i++)
        {
            read = pair.Client.ReadPlaintext(pair.ClientSocket, buffer);
            if (read == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(-1, read);
        Assert.AreEqual(-1, pair.Client.ReadPlaintext(pair.ClientSocket, Span<byte>.Empty));
        Assert.AreEqual(-1, pair.Client.ReadPlaintext(pair.ClientSocket, buffer));
        Assert.IsFalse(pair.Client.TryKeepIdle(pair.ClientSocket));
    }

    [TestMethod]
    public async Task TryKeepIdle_RejectsACorruptRecordAndATcpClose()
    {
        await using var corrupt = await OriginTlsPair.ConnectAsync();
        corrupt.ServerSocket.Send([23, 3, 3, 0, 16, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        await Task.Delay(30);
        Assert.IsFalse(corrupt.Client.TryKeepIdle(corrupt.ClientSocket), "a bad idle record must drop the origin");

        await using var closed = await OriginTlsPair.ConnectAsync();
        closed.ServerSocket.Shutdown(SocketShutdown.Both);
        closed.ServerSocket.Close();
        await Task.Delay(30);
        Assert.IsFalse(closed.Client.TryKeepIdle(closed.ClientSocket), "a TCP close must drop an idle origin");
    }

    [TestMethod]
    public async Task Protect_RejectsAWriteRekeyAndAnOversizedRequest()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        var huge = new byte[TlsRecordProtector.MaxPlaintext * 4];
        Array.Fill(huge, (byte)'A');
        Assert.IsFalse(pair.Client.TryProtectRequest(huge), "a request larger than the encrypt buffer must fail in one shot");
        Assert.IsTrue(pair.Client.HasPendingWrite, "the failed one-shot protect still leaves the first slice pending");
        pair.SendPending();
        int consumed = pair.Client.ProtectAvailable(huge);
        Assert.IsTrue(consumed > 0 && consumed < huge.Length, "a large request must protect one encrypt-buffer slice");
        Assert.AreEqual(0, pair.Client.ProtectAvailable(huge.AsSpan(consumed)),
            "ProtectAvailable must wait until the pending ciphertext is sent");
        pair.SendPending();
        int rest = pair.Client.ProtectAvailable(huge.AsSpan(consumed));
        Assert.IsTrue(rest > 0, "the next slice must protect after the previous ciphertext is sent");
        pair.SendPending();

        var write = (TlsRecordProtector)typeof(H3OneThreadOriginTls)
            .GetField("_write", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        write.SetSequence(1UL << 23);
        Assert.IsTrue(pair.Client.WriteKeyUpdateDue);
        Assert.IsFalse(pair.Client.TryProtectRequest("GET / HTTP/1.1\r\nHost: h\r\n\r\n"u8),
            "a write rekey that is due must refuse another protected request");
        Assert.AreEqual(-1, pair.Client.ProtectAvailable("GET / HTTP/1.1\r\nHost: h\r\n\r\n"u8),
            "ProtectAvailable must refuse a write rekey that is due");
    }

    [TestMethod]
    public async Task InjectedControlRecords_CoverKeyUpdateAndUnknownTypes()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.SendProtected(22, [24]);
        pair.ClientSocket.Blocking = false;
        var buffer = new byte[16];
        int shortUpdate = 0;
        for (var i = 0; i < 50 && shortUpdate == 0; i++)
        {
            shortUpdate = pair.Client.ReadPlaintext(pair.ClientSocket, buffer);
            if (shortUpdate == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(-1, shortUpdate, "a truncated KeyUpdate must fail the origin read");

        await using var requestless = await OriginTlsPair.ConnectAsync();
        requestless.SendProtected(22, [24, 0, 0, 1, 0]);
        requestless.RotateServerWrite();
        await requestless.Server.WriteAsync("HTTP/1.1 204 No Content\r\n\r\n"u8.ToArray());
        byte[] after = requestless.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(after), "204 No Content");

        await using var unknown = await OriginTlsPair.ConnectAsync();
        unknown.SendProtected(24, [1, 2, 3]);
        unknown.ClientSocket.Blocking = false;
        int bad = 0;
        for (var i = 0; i < 50 && bad == 0; i++)
        {
            bad = unknown.Client.ReadPlaintext(unknown.ClientSocket, buffer);
            if (bad == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(-1, bad, "an unknown TLS content type must fail the origin read");
    }

    [TestMethod]
    public async Task EmptyApplicationRecord_IsSkipped()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.SendProtected(23, ReadOnlySpan<byte>.Empty);
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        byte[] response = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(response), "ok");
    }

    [TestMethod]
    public async Task TryReattach_KeepsASecondUnreadRecord()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        var first = new byte[64];
        Array.Fill(first, (byte)'A');
        await pair.Server.WriteAsync(first);
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        await Task.Delay(200);
        pair.ClientSocket.Blocking = false;
        var one = new byte[1];
        int read = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (read <= 0 && DateTime.UtcNow < deadline)
        {
            read = pair.Client.ReadPlaintext(pair.ClientSocket, one);
            if (read == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(1, read);
        Assert.AreEqual((byte)'A', one[0]);
        Assert.IsTrue(pair.Client.TryReattach(pair.ClientStream));
        var buffer = new byte[64];
        int next = 0;
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (next <= 0 && DateTime.UtcNow < deadline)
        {
            try
            {
                next = pair.ClientStream.Transport.Read(buffer, 0, buffer.Length);
            }
            catch (IOException)
            {
                await Task.Delay(10);
            }
        }

        Assert.IsTrue(next > 0, "reattach must keep the unread second record");
    }

    [TestMethod]
    public async Task TryReattach_CopiesACipherTailLargerThanThePoolBuffer()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.GrowCipher(65_536);
        var payload = new byte[1024];
        Array.Fill(payload, (byte)'C');
        for (var i = 0; i < 20; i++)
        {
            await pair.Server.WriteAsync(payload);
        }

        await Task.Delay(200);
        pair.ClientSocket.Blocking = false;
        var one = new byte[1];
        int first = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (first <= 0 && DateTime.UtcNow < deadline)
        {
            first = pair.Client.ReadPlaintext(pair.ClientSocket, one);
            if (first == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(1, first);
        Assert.AreEqual((byte)'C', one[0]);
        int cipherLeft = pair.CipherLeft();
        Assert.IsTrue(cipherLeft > InboundBufferPool.BufferLength,
            "unread ciphertext must exceed one pool buffer, cipherLeft=" + cipherLeft);
        Assert.IsTrue(pair.Client.TryReattach(pair.ClientStream));
        var buffer = new byte[2048];
        int filled = 0;
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (filled < payload.Length && DateTime.UtcNow < deadline)
        {
            try
            {
                int n = pair.ClientStream.Transport.Read(buffer, filled, buffer.Length - filled);
                if (n > 0)
                {
                    filled += n;
                    continue;
                }
            }
            catch (IOException)
            {
            }

            await Task.Delay(10);
        }

        Assert.IsTrue(filled > 0, "reattach must decrypt a ciphertext tail larger than one pool buffer");
        Assert.AreEqual((byte)'C', buffer[0]);
    }

    [TestMethod]
    public async Task TryKeepIdle_CompactsLeftoverPlaintextWhenTheSecondRecordIsBuffered()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        var firstRecord = new byte[64];
        Array.Fill(firstRecord, (byte)'A');
        var second = new byte[64];
        Array.Fill(second, (byte)'B');
        await pair.Server.WriteAsync(firstRecord);
        await pair.Server.WriteAsync(second);
        await Task.Delay(200);
        pair.ClientSocket.Blocking = false;
        var one = new byte[1];
        int first = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (first <= 0 && DateTime.UtcNow < deadline)
        {
            first = pair.Client.ReadPlaintext(pair.ClientSocket, one);
            if (first == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(1, first);
        int cipherLeft = (int)typeof(H3OneThreadOriginTls).GetField("_cipherLength", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!
            - (int)typeof(H3OneThreadOriginTls).GetField("_cipherOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        int plainOffset = (int)typeof(H3OneThreadOriginTls).GetField("_plainOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        int plainLeft = (int)typeof(H3OneThreadOriginTls).GetField("_plainLength", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)! - plainOffset;
        Assert.AreEqual(1, plainOffset);
        Assert.IsTrue(plainLeft > 0, "the first record must still have unread plaintext");
        var cipher = (byte[])typeof(H3OneThreadOriginTls).GetField("_cipher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        int cipherOffset = (int)typeof(H3OneThreadOriginTls).GetField("_cipherOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pair.Client)!;
        int recordLength = (cipher[cipherOffset + 3] << 8) | cipher[cipherOffset + 4];
        Assert.IsTrue(cipherLeft >= 5 + recordLength,
            "the second record must already be buffered, cipherLeft=" + cipherLeft);
        Assert.IsFalse(pair.Client.TryKeepIdle(pair.ClientSocket),
            "idle application data after a partial drain must compact leftover plaintext and then drop the origin");
    }

    [TestMethod]
    public async Task TryKeepIdle_RejectsAPlaintextOverflowFromASecondRecord()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        var firstRecord = new byte[TlsRecordProtector.MaxPlaintext];
        Array.Fill(firstRecord, (byte)'A');
        await pair.Server.WriteAsync(firstRecord);
        await pair.Server.WriteAsync("overflow"u8.ToArray());
        await Task.Delay(200);
        pair.ClientSocket.Blocking = false;
        var one = new byte[1];
        int first = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (first <= 0 && DateTime.UtcNow < deadline)
        {
            first = pair.Client.ReadPlaintext(pair.ClientSocket, one);
            if (first == 0)
            {
                await Task.Delay(10);
            }
        }

        Assert.AreEqual(1, first);
        Assert.AreEqual((byte)'A', one[0]);
        Assert.IsFalse(pair.Client.TryKeepIdle(pair.ClientSocket),
            "a second record that would overflow leftover plaintext must drop the idle origin");
    }

    [TestMethod]
    public async Task EncryptedChangeCipherSpec_IsIgnored()
    {
        await using var pair = await OriginTlsPair.ConnectAsync();
        pair.SendProtected(20, [1]);
        await pair.Server.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
        byte[] response = pair.ReadClientPlain();
        StringAssert.Contains(Encoding.ASCII.GetString(response), "ok");
    }

    private sealed class OriginTlsPair : IAsyncDisposable
    {
        private readonly ProxyServer _proxy;
        private readonly TcpListener _listener;
        private readonly TcpClient _accepted;
        private readonly X509Certificate2 _certificate;
        private H3OneThreadOriginTls? _client;

        private OriginTlsPair(
            ProxyServer proxy,
            TcpListener listener,
            TcpClient accepted,
            X509Certificate2 certificate,
            Socket clientSocket,
            Socket serverSocket,
            TlsStream server,
            TlsStream clientTls,
            HttpServerStream clientStream,
            TcpServerConnection connection,
            H3OneThreadOriginTls? client)
        {
            _proxy = proxy;
            _listener = listener;
            _accepted = accepted;
            _certificate = certificate;
            ClientSocket = clientSocket;
            ServerSocket = serverSocket;
            Server = server;
            ClientTls = clientTls;
            ClientStream = clientStream;
            Connection = connection;
            _client = client;
        }

        internal Socket ClientSocket { get; }

        internal Socket ServerSocket { get; }

        internal TlsStream Server { get; }

        internal TlsStream ClientTls { get; }

        internal HttpServerStream ClientStream { get; }

        internal TcpServerConnection Connection { get; }

        internal H3OneThreadOriginTls Client =>
            _client ?? throw new InvalidOperationException("The origin TLS state is not attached.");

        internal void ReplaceClient(H3OneThreadOriginTls client) => _client = client;

        internal void GrowCipher(int capacity)
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var cipherField = typeof(H3OneThreadOriginTls).GetField("_cipher", flags)!;
            var old = (byte[])cipherField.GetValue(Client)!;
            int length = (int)typeof(H3OneThreadOriginTls).GetField("_cipherLength", flags)!.GetValue(Client)!;
            var grown = new byte[capacity];
            Buffer.BlockCopy(old, 0, grown, 0, length);
            cipherField.SetValue(Client, grown);
            InboundBufferPool.Return(old);
        }

        internal int CipherLeft()
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            int length = (int)typeof(H3OneThreadOriginTls).GetField("_cipherLength", flags)!.GetValue(Client)!;
            int offset = (int)typeof(H3OneThreadOriginTls).GetField("_cipherOffset", flags)!.GetValue(Client)!;
            return length - offset;
        }

        internal static Task<OriginTlsPair> ConnectAsync() =>
            ConnectAsync(attach: true, protocol: SslProtocols.Tls13);

        internal static async Task<OriginTlsPair> ConnectAsync(bool attach, SslProtocols protocol = SslProtocols.Tls13)
        {
            var certificate = Certificate();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var accept = listener.AcceptTcpClientAsync();
            var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            var accepted = await accept;

            var server = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: true);
            var clientTls = new TlsStream(clientTcp.GetStream(), leaveInnerStreamOpen: true);
            var serverAuth = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = protocol,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            });
            var clientAuth = clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = protocol,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            });
            await Task.WhenAll(serverAuth, clientAuth);

            var proxy = new ProxyServer(false, false, false);
            var clientStream = new HttpServerStream(proxy, clientTls, new DefaultBufferPool(), default);
            var connection = new TcpServerConnection(proxy, clientTcp.Client, clientStream, "localhost",
                ((IPEndPoint)listener.LocalEndpoint).Port, true, SslApplicationProtocol.Http11,
                new Version(1, 1), null, null, "h3-origin-tls");
            H3OneThreadOriginTls? attached = null;
            if (attach)
            {
                attached = H3OneThreadOriginTls.TryAttach(connection);
                Assert.IsNotNull(attached, "TLS 1.3 origin must detach onto the loop record state");
            }

            clientTcp.Client.Blocking = false;
            return new OriginTlsPair(proxy, listener, accepted, certificate, clientTcp.Client, accepted.Client,
                server, clientTls, clientStream, connection, attached);
        }

        internal void SendPending()
        {
            while (Client.HasPendingWrite)
            {
                int sent = ClientSocket.Send(Client.PendingWrite, SocketFlags.None, out var error);
                Assert.AreEqual(SocketError.Success, error);
                Assert.IsTrue(sent > 0);
                Client.AdvancePending(sent);
            }
        }

        internal void SendProtected(byte contentType, ReadOnlySpan<byte> plaintext)
        {
            var engine = typeof(TlsStream).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Server)!;
            var write = (TlsRecordProtector)engine.GetType()
                .GetField("_write", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(engine)!;
            var record = new byte[TlsRecordProtector.HeaderLength + plaintext.Length + 1 + TlsRecordProtector.TagLength];
            int written = write.Protect(contentType, plaintext, record);
            int sent = ServerSocket.Send(record.AsSpan(0, written), SocketFlags.None, out var error);
            Assert.AreEqual(SocketError.Success, error);
            Assert.AreEqual(written, sent);
        }

        internal void RotateServerWrite()
        {
            var engine = typeof(TlsStream).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Server)!;
            engine.GetType()
                .GetMethod("RotateTraffic", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(engine, [false]);
        }

        internal byte[] ReadClientPlain()
        {
            ClientSocket.Blocking = false;
            var buffer = new byte[512];
            var filled = 0;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                int read = Client.ReadPlaintext(ClientSocket, buffer.AsSpan(filled));
                if (read > 0)
                {
                    filled += read;
                    var text = Encoding.ASCII.GetString(buffer, 0, filled);
                    if (text.Contains("\r\n\r\n", StringComparison.Ordinal)
                        && (text.Contains("Content-Length: 0", StringComparison.Ordinal)
                            || text.Contains("204 No Content", StringComparison.Ordinal)
                            || text.EndsWith("ok", StringComparison.Ordinal)))
                    {
                        return buffer.AsSpan(0, filled).ToArray();
                    }

                    continue;
                }

                if (read < 0)
                {
                    break;
                }

                Task.Delay(10).GetAwaiter().GetResult();
            }

            Assert.Fail("timed out waiting for origin plaintext, filled=" + filled);
            return [];
        }

        internal async Task<byte[]> ReadServerPlainAsync()
        {
            var buffer = new byte[512];
            int read = await Server.ReadAsync(buffer);
            Assert.IsTrue(read > 0, "the origin must receive the protected request");
            return buffer.AsSpan(0, read).ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            await Server.DisposeAsync();
            await ClientTls.DisposeAsync();
            ClientStream.Dispose();
            _accepted.Dispose();
            _listener.Stop();
            _certificate.Dispose();
            _proxy.Dispose();
        }

        private static X509Certificate2 Certificate()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
            using X509Certificate2 created = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null,
                X509KeyStorageFlags.Exportable);
        }
    }
}
