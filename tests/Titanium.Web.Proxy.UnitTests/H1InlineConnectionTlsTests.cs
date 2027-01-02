using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Drives the inline TLS relay state machine directly through <see cref="IH1InlineKernel" /> so the
///     failure and staging branches that a healthy socket exchange never reaches are exercised deterministically.
///     The tests that only hand off or stage bytes never call <see cref="H1InlineConnection.Close" />, so they run
///     on every host; the tests that drop a pair close a descriptor through libc and are gated to the inline hosts.
/// </summary>
[TestClass]
[DoNotParallelize]
public class H1InlineConnectionTlsTests
{
    private const int ClientDescriptor = 10;
    private const int OriginDescriptor = 11;

    private static bool IsInlineHost => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    private static void RequireInlineHost()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
        }
    }

    private static (ProxyServer Proxy, H1InlineRelayTarget Target) CreateTarget(byte[]? hostOverride)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(hostOverride, null, null);
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, 8080, lane);
        var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => OriginDescriptor);
        return (proxy, target);
    }

    private static (TlsRecordProtector Read, TlsRecordProtector Write, TlsRecordProtector Sender, byte[] Key,
        byte[] Iv) CreateKeys()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 31;
        iv[0] = 32;
        var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var sender = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        return (read, write, sender, key, iv);
    }

    private static byte[] ProtectRecords(TlsRecordProtector sender, byte contentType, params byte[][] plaintexts)
    {
        var output = new List<byte>();
        byte[] buffer = new byte[TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext];
        foreach (byte[] plaintext in plaintexts)
        {
            int written = sender.Protect(contentType, plaintext, buffer);
            output.AddRange(buffer.AsSpan(0, written).ToArray());
        }

        return output.ToArray();
    }

    private static H1InlineTlsHandoff Handoff(TlsRecordProtector read, TlsRecordProtector write, byte[] ciphertext) =>
        new(new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm), ciphertext, Array.Empty<byte>(),
            SslProtocols.Tls13, TlsCipherSuite.TLS_AES_128_GCM_SHA256);

    [TestMethod]
    public void TlsPipelinedRequest_WithoutHostOverride_StagesVerbatimRequestForOrigin()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                const string first = "GET /a HTTP/1.1\r\nHost: h\r\n\r\n";
                const string second = "GET /b HTTP/1.1\r\nHost: h\r\n\r\n";
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(first + second));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.AreEqual(1, kernel.SentToOrigin.Count);
                Assert.AreEqual(first, Encoding.ASCII.GetString(kernel.SentToOrigin[0]),
                    "a pipelined request with no Host rewrite is staged verbatim for the origin");
                CompletePipelinedExchanges(connection, kernel);
            }
        }
    }

    [TestMethod]
    public void TlsPipelinedRequest_WithEqualLengthHostOverride_StagesRewrittenRequestForOrigin()
    {
        byte[] hostOverride = Encoding.ASCII.GetBytes("127.0.0.1:8080");
        var (proxy, target) = CreateTarget(hostOverride);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                const string first = "GET /a HTTP/1.1\r\nHost: localhost:8080\r\n\r\n";
                const string second = "GET /b HTTP/1.1\r\nHost: localhost:8080\r\n\r\n";
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(first + second));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(1, kernel.SentToOrigin.Count);
                Assert.AreEqual("GET /a HTTP/1.1\r\nHost: 127.0.0.1:8080\r\n\r\n",
                    Encoding.ASCII.GetString(kernel.SentToOrigin[0]),
                    "an equal-length Host substitution is applied in place in the staged copy");
                CompletePipelinedExchanges(connection, kernel);
            }
        }
    }

    [TestMethod]
    public void TlsClient_NonApplicationDataRecord_HandsOffToSessionPath()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                // A post-handshake control record (inner content type 22) is not application data; the session
                // path owns that state machine, so the pair must be handed back untouched.
                byte[] ciphertext = ProtectRecords(sender, 22, "handshake"u8.ToArray());
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(1, kernel.DetachCount, "the non-application record must hand the pair off");
                Assert.AreEqual(1, kernel.ReleaseCount, "the client descriptor is released to the session path");
                Assert.AreEqual(0, kernel.SentToOrigin.Count, "nothing is relayed inline");
            }
        }
    }

    [TestMethod]
    public void Tls12Client_CoalescedRequestAndCloseNotify_DropsWithoutHandoff()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            byte[] key = new byte[16];
            byte[] iv = new byte[4];
            key[0] = 31;
            iv[0] = 32;
            using var read = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, iv);
            using var write = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, iv);
            using var sender = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, iv);

            const string partialRequest =
                "POST /echo HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100000\r\n\r\npartial";
            byte[] requestRecord = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(partialRequest));
            byte[] closeNotifyRecord = ProtectRecords(sender, 21, new byte[] { 1, 0 });
            byte[] coalesced = new byte[requestRecord.Length + closeNotifyRecord.Length];
            requestRecord.CopyTo(coalesced, 0);
            closeNotifyRecord.CopyTo(coalesced, requestRecord.Length);

            var kernel = new ScriptedInlineKernel();
            var handoff = new H1InlineTlsHandoff(
                new TlsTrafficKeys(read, write, isTls12: true, TlsAeadSuite.Aes128Gcm),
                coalesced, Array.Empty<byte>(), SslProtocols.Tls12,
                TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256);
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor, handoff);

            Assert.IsTrue(connection.Register());
            Assert.AreEqual(H1InlineHandoffReason.None, connection.LastHandoffReason,
                "a coalesced request record and close_notify must not hand the pair off");
            Assert.AreEqual(0, kernel.ReleaseCount,
                "the client descriptor must not be released to the session path");
            Assert.AreEqual(1, kernel.CloseCount, "the client descriptor is closed when the pair is dropped");
            Assert.AreEqual(0, kernel.SentToOrigin.Count, "nothing is relayed inline after the alert");
        }
    }

    [TestMethod]
    public void TlsClient_PlaintextOverflow_HandsOffToSessionPath()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                byte[] chunk = new byte[TlsRecordProtector.MaxPlaintext];
                for (int i = 0; i < chunk.Length; i++)
                {
                    chunk[i] = (byte)(i * 7 + 3);
                }

                // Five full records decrypt to more plaintext than the relay buffer can hold.
                byte[] ciphertext = ProtectRecords(sender, 23, chunk, chunk, chunk, chunk, chunk);
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(1, kernel.DetachCount, "plaintext beyond the relay buffer must hand off");
                Assert.AreEqual(1, kernel.ReleaseCount);
                Assert.AreEqual(0, kernel.SentToOrigin.Count);
            }
        }
    }

    [TestMethod]
    public void TlsClient_OversizedIncompleteHead_HandsOffToSessionPath()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                // An incomplete request head (no CRLFCRLF) that fills the plaintext buffer past
                // ReadBufferBytes - MaxPlaintext. The decrypt guard refuses the trailing full record, so the relay
                // must hand off instead of stalling while holding its fixed buffers.
                byte[] full = new byte[TlsRecordProtector.MaxPlaintext];
                Array.Fill(full, (byte)'a');
                byte[] tail = new byte[100];
                Array.Fill(tail, (byte)'b');

                // 3 * 16384 + 100 = 49252 bytes: above 49152 (ReadBufferBytes - MaxPlaintext) but below 65536.
                // The trailing full record is the one the decrypt guard refuses to append.
                byte[] ciphertext = ProtectRecords(sender, 23, full, full, full, tail, full);
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(1, kernel.DetachCount,
                    "an oversized incomplete head must hand off instead of stalling");
                Assert.AreEqual(1, kernel.ReleaseCount, "the client descriptor is released to the session path");
                Assert.AreEqual(0, kernel.SentToOrigin.Count, "nothing is relayed inline");
            }
        }
    }

    [TestMethod]
    public void TlsClient_CompleteLargeHeadSplitAcrossReads_StaysInline()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                // A complete head larger than ReadBufferBytes - MaxPlaintext, delivered in two reads. The first read
                // fills the plaintext buffer to the threshold while the head is still incomplete; the second read
                // completes it. The relay must wait for the rest instead of handing off a complete large head.
                var pad = new string('p', 50_000);
                var head = $"GET /large HTTP/1.1\r\nHost: h\r\nX-Pad: {pad}\r\n\r\n";
                byte[] headBytes = Encoding.ASCII.GetBytes(head);
                var chunks = new List<byte[]>();
                for (int offset = 0; offset < headBytes.Length; offset += TlsRecordProtector.MaxPlaintext)
                {
                    int count = Math.Min(TlsRecordProtector.MaxPlaintext, headBytes.Length - offset);
                    chunks.Add(headBytes.AsSpan(offset, count).ToArray());
                }

                // Three full records (49152 bytes) leave the head incomplete at the handoff threshold.
                byte[] firstRead = ProtectRecords(sender, 23, chunks[0], chunks[1], chunks[2]);
                byte[] secondRead = ProtectRecords(sender, 23, chunks[3]);
                var kernel = new ScriptedInlineKernel();
                kernel.EnqueueRecv(ClientDescriptor, secondRead);
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, firstRead));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(0, kernel.DetachCount,
                    "an incomplete head at the threshold must not hand off while more data is coming");
                Assert.AreEqual(0, kernel.SentToOrigin.Count, "nothing is staged until the head is complete");

                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(0, kernel.DetachCount, "the complete large head stays inline");
                Assert.AreEqual(1, kernel.SentToOrigin.Count, "the complete head is staged for the origin");
                Assert.AreEqual(head, Encoding.ASCII.GetString(kernel.SentToOrigin[0]));

                kernel.EnqueueRecv(OriginDescriptor,
                    Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            }
        }
    }

    [TestMethod]
    public void TlsClient_ResponseSendRetry_ArmsWriteInterestAndResumes()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, key, iv) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            using (var receiver = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
            {
                const string request = "GET /a HTTP/1.1\r\nHost: h\r\n\r\n";
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(request));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.AreEqual(1, kernel.SentToOrigin.Count);

                // The origin answers; the first client send hits EAGAIN and must arm a write interest.
                kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(OriginDescriptor,
                    Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi"));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                Assert.IsTrue(kernel.LastClientWriteWanted, "a retried send must arm a writable interest");
                Assert.AreEqual(0, kernel.SentToClient.Count, "nothing reached the client while the send was retried");

                // The writable event resumes the pending ciphertext.
                connection.OnEvent(ClientDescriptor, H1InlineReady.Write);

                Assert.AreEqual(1, kernel.SentToClient.Count);
                RecordResult result = receiver.TryUnprotect(kernel.SentToClient[0]);
                Assert.IsTrue(result.Success, "the resumed send must be a valid TLS record");
                Assert.AreEqual(23, result.ContentType);
                Assert.AreEqual("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi",
                    Encoding.ASCII.GetString(kernel.SentToClient[0], result.ContentOffset, result.ContentLength));
            }
        }
    }

    [TestMethod]
    public void TlsClient_ResponseSendFatal_DropsConnection()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (sender)
            {
                const string request = "GET /a HTTP/1.1\r\nHost: h\r\n\r\n";
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(request));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());

                // A non-retry send error is fatal for the pair; the connection closes both descriptors.
                kernel.EnqueueSendError(ClientDescriptor, 32);
                kernel.EnqueueRecv(OriginDescriptor,
                    Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi"));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                Assert.AreEqual(1, kernel.DetachCount, "a fatal send drops the pair");
                Assert.AreEqual(2, kernel.CloseCount, "both descriptors are closed");
            }
        }
    }

    [TestMethod]
    public void TlsClient_PendingClientWriteThenSecondSend_FailsAndDrops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (sender)
            {
                const string request = "GET /a HTTP/1.1\r\nHost: h\r\n\r\n";
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(request));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());

                // First origin read: head plus half the body; the client send is retried and stays pending.
                kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(OriginDescriptor,
                    Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n12345"));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.IsTrue(kernel.LastClientWriteWanted);

                // Second origin read: the rest of the body. SendTls sees the pending write, retries it,
                // still cannot drain it, and fails the pair rather than reordering bytes.
                kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("67890"));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                Assert.AreEqual(1, kernel.DetachCount, "the pair is dropped after the second blocked send");
                Assert.AreEqual(2, kernel.CloseCount, "both descriptors are closed");
            }
        }
    }

    [TestMethod]
    public void TlsClient_StreamingBodyReadWhileOriginWritePending_ReturnsUntilWritable()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                const string head = "POST /x HTTP/1.1\r\nHost: h\r\nContent-Length: 100\r\n\r\npartial";
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(head));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                // The initial head+prefix send hits EAGAIN, so the request body is still streaming while the
                // origin write is pending.
                kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                Assert.IsTrue(connection.Register());
                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.AreEqual(0, kernel.SentToOrigin.Count, "the initial send is pending");

                // A client read while the origin write is pending must not consume the body record.
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 23, "0123456789"u8.ToArray()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(0, kernel.SentToOrigin.Count, "the pump returns while the origin write is pending");

                // Once the origin drains, the pump resumes and forwards the buffered body record.
                connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
                Assert.AreEqual(1, kernel.SentToOrigin.Count, "the pending head+prefix drains on writable");
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(2, kernel.SentToOrigin.Count, "the buffered body record is forwarded after the drain");
                Assert.AreEqual("0123456789", Encoding.ASCII.GetString(kernel.SentToOrigin[1]));
            }
        }
    }

    [TestMethod]
    public void TlsClient_StreamingBodyPrefixForwardPending_ReturnsUntilWritable()
    {
        byte[] hostOverride = Encoding.ASCII.GetBytes("127.0.0.1:8080");
        var (proxy, target) = CreateTarget(hostOverride);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                // A head large enough that the Host override growth caps the initial body prefix, leaving a small
                // plaintext remainder for the pump to forward.
                var pad = new string('p', 50_000);
                var head = $"POST /x HTTP/1.1\r\nHost: h\r\nContent-Length: 16000\r\nX-Pad: {pad}\r\n\r\n";
                byte[] headBytes = Encoding.ASCII.GetBytes(head);
                int bodySent = 65536 - headBytes.Length - 5;
                var plaintext = new byte[headBytes.Length + bodySent];
                headBytes.CopyTo(plaintext, 0);
                plaintext.AsSpan(headBytes.Length).Fill((byte)'B');

                var chunks = new List<byte[]>();
                for (int offset = 0; offset < plaintext.Length; offset += 16000)
                {
                    int count = Math.Min(16000, plaintext.Length - offset);
                    chunks.Add(plaintext.AsSpan(offset, count).ToArray());
                }

                byte[] ciphertext = ProtectRecords(sender, 23, chunks.ToArray());
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.AreEqual(1, kernel.SentToOrigin.Count, "the head and capped prefix leave in one send");

                // The pump's forward of the leftover plaintext hits EAGAIN and must park until the origin is writable.
                kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.SentToOrigin.Count, "the leftover prefix is pending, not lost");

                connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
                Assert.AreEqual(2, kernel.SentToOrigin.Count, "the pending prefix drains on writable");
                Assert.AreEqual(8, kernel.SentToOrigin[1].Length, "the leftover plaintext is forwarded");
            }
        }
    }

    [TestMethod]
    public void PlainClient_TruncatedStreamingBody_IsAnsweredWith502()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            const string head = "POST /x HTTP/1.1\r\nHost: h\r\nContent-Length: 100\r\n\r\n";
            var kernel = new ScriptedInlineKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            Assert.IsTrue(connection.Register());

            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes(head + "partial"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.SentToOrigin.Count, "the head and body prefix leave for the origin");

            // The client half-closes before sending the rest of the announced body and the origin has not answered,
            // so the truncation is a request error and the relay answers 502.
            kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

            Assert.AreEqual(1, kernel.SentToClient.Count, "the relay answers the truncated body");
            Assert.IsTrue(Encoding.ASCII.GetString(kernel.SentToClient[0]).StartsWith("HTTP/1.1 502 Bad Gateway"),
                "a truncated streaming body with no early response is a 502");
            Assert.AreEqual(1, kernel.DetachCount, "the pair is dropped after the 502");
        }
    }

    [TestMethod]
    public void PlainClient_StreamingBodyCompletesWithPendingOriginWrite_ClearsStreamingOnNextRead()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            const string head = "POST /x HTTP/1.1\r\nHost: h\r\nContent-Length: 20\r\n\r\n";
            var kernel = new ScriptedInlineKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            Assert.IsTrue(connection.Register());

            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes(head + "0123456"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.SentToOrigin.Count, "the head and body prefix leave for the origin");

            // The last body chunk is read, but the origin send hits EAGAIN, so the body is complete while the
            // streaming flag is still set. A further client read must clear the flag and return without sending.
            kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("7890123456789"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.SentToOrigin.Count, "the last chunk is pending toward the origin");

            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.SentToOrigin.Count, "a read with no body remaining sends nothing");
            Assert.AreEqual(0, kernel.DetachCount, "the pair is not dropped");
        }
    }

    [TestMethod]
    public void TlsClient_StreamingBodyCoalescedRecords_FlushesBeforeOverflow()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                const int recordPlaintext = TlsRecordProtector.MaxPlaintext;
                const int bodyRecords = 8;
                const int contentLength = recordPlaintext * bodyRecords;
                var head = $"POST /x HTTP/1.1\r\nHost: h\r\nContent-Length: {contentLength}\r\n\r\n";
                byte[] headRecord = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(head));
                var bodyChunks = new byte[bodyRecords][];
                for (int i = 0; i < bodyRecords; i++)
                {
                    bodyChunks[i] = new byte[recordPlaintext];
                    Array.Fill(bodyChunks[i], (byte)('a' + (i % 26)));
                }

                byte[] bodyRecordsCipher = ProtectRecords(sender, 23, bodyChunks);
                byte[] handoffCipher = new byte[headRecord.Length + bodyRecordsCipher.Length];
                headRecord.CopyTo(handoffCipher, 0);
                bodyRecordsCipher.CopyTo(handoffCipher, headRecord.Length);

                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, handoffCipher));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.AreEqual(1, kernel.SentToOrigin.Count, "the head and the first three records leave in one send");
                Assert.AreEqual(head.Length + 3 * recordPlaintext, kernel.SentToOrigin[0].Length);

                // The remaining five records are buffered in the ciphertext slab. Decrypting them coalesces four
                // records (65536 bytes) before the fifth would overflow the plaintext buffer, so the pump flushes
                // the accumulated plaintext and then forwards the last record.
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

                Assert.AreEqual(3, kernel.SentToOrigin.Count, "the coalesced body leaves in two sends");
                Assert.AreEqual(H1InlineConnection.ReadBufferBytes, kernel.SentToOrigin[1].Length,
                    "the full plaintext buffer is flushed");
                Assert.AreEqual(recordPlaintext, kernel.SentToOrigin[2].Length,
                    "the last record is flushed after the overflow guard");
                Assert.AreEqual(0, kernel.DetachCount, "the pair is not dropped");
            }
        }
    }

    [TestMethod]
    public void TlsClient_StreamingBodyCoalescedFlushFails_DropsPair()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                const int recordPlaintext = TlsRecordProtector.MaxPlaintext;
                const int bodyRecords = 8;
                const int contentLength = recordPlaintext * bodyRecords;
                var head = $"POST /x HTTP/1.1\r\nHost: h\r\nContent-Length: {contentLength}\r\n\r\n";
                byte[] headRecord = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(head));
                var bodyChunks = new byte[bodyRecords][];
                for (int i = 0; i < bodyRecords; i++)
                {
                    bodyChunks[i] = new byte[recordPlaintext];
                }

                byte[] bodyRecordsCipher = ProtectRecords(sender, 23, bodyChunks);
                byte[] handoffCipher = new byte[headRecord.Length + bodyRecordsCipher.Length];
                headRecord.CopyTo(handoffCipher, 0);
                bodyRecordsCipher.CopyTo(handoffCipher, headRecord.Length);

                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, handoffCipher));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(1, kernel.SentToOrigin.Count, "the head and the first three records leave in one send");

                // The coalesced flush hits a fatal origin send error, so the pump drops the pair instead of
                // continuing to decrypt the remaining records.
                kernel.EnqueueSendError(OriginDescriptor, 32);
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

                Assert.AreEqual(1, kernel.DetachCount, "a fatal flush drops the pair");
                Assert.AreEqual(2, kernel.CloseCount, "both descriptors are closed");
            }
        }
    }
    [TestMethod]
    public void TlsClient_LargeResponseSendRetry_StagesRemainingPlaintextAndResumes()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, key, iv) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            using (var receiver = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
            {
                const string request = "GET /a HTTP/1.1\r\nHost: h\r\n\r\n";
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(request));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.IsFalse(connection.ClientWriteRented,
                    "no client write staging slab is rented before a short client write");

                // A response larger than the ciphertext staging buffer: the first client send hits EAGAIN after
                // sealing three records, so the unsealed plaintext must be staged into the client write buffer.
                const int bodyLength = 100_000;
                byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bodyLength}\r\n\r\n");
                var response = new byte[head.Length + bodyLength];
                head.CopyTo(response, 0);
                for (int i = head.Length; i < response.Length; i++)
                {
                    response[i] = (byte)('a' + (i % 26));
                }

                kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(OriginDescriptor, response);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                Assert.IsTrue(kernel.LastClientWriteWanted, "a retried send must arm a writable interest");
                Assert.AreEqual(0, kernel.SentToClient.Count, "nothing reached the client while the send was retried");
                Assert.IsTrue(connection.ClientWriteRented,
                    "a short client write rents the client write slab before staging the unsealed plaintext");

                // The writable event resumes the pending ciphertext and then seals the staged plaintext.
                connection.OnEvent(ClientDescriptor, H1InlineReady.Write);
                Assert.AreEqual(2, kernel.SentToClient.Count,
                    "the pending ciphertext and the staged plaintext leave in two sends");

                var received = new List<byte>();
                foreach (byte[] chunk in kernel.SentToClient)
                {
                    int offset = 0;
                    while (offset + TlsRecordProtector.HeaderLength <= chunk.Length)
                    {
                        int recordLength = (chunk[offset + 3] << 8) | chunk[offset + 4];
                        int total = TlsRecordProtector.HeaderLength + recordLength;
                        RecordResult result = receiver.TryUnprotect(chunk.AsSpan(offset, total));
                        Assert.IsTrue(result.Success, "each client record must decrypt");
                        received.AddRange(chunk.AsSpan(offset + result.ContentOffset, result.ContentLength).ToArray());
                        offset += total;
                    }
                }

                Assert.AreEqual(H1InlineConnection.ReadBufferBytes, received.Count,
                    "the first origin read is delivered in full after the retry");
                Assert.IsTrue(received.GetRange(0, head.Length).ToArray().AsSpan().SequenceEqual(head),
                    "the response head is intact");
            }
        }
    }
    private static (ProxyServer Proxy, H1InlineRelayTarget Target) CreateOriginTlsTarget()
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, 443, lane);
        var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => -1);
        return (proxy, target);
    }

    [TestMethod]
    public void OriginTls_HttpPhase_EncryptsRequestAndDecrypts101Response()
    {
        var (proxy, target) = CreateOriginTlsTarget();
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, clientKey, clientIv) = CreateKeys();
            var (originRead, originWrite, originSender, originKey, originIv) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            using (originRead)
            using (originWrite)
            using (originSender)
            using (var originVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, originKey, originIv))
            using (var clientVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, clientKey, clientIv))
            {
                const string request =
                    "GET /ws HTTP/1.1\r\nHost: origin.example\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\r\n";
                byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(request));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead, clientWrite, clientCiphertext));

                var originHandoff = new H1InlineOriginTlsHandoff(
                    new TlsTrafficKeys(originRead, originWrite, false, TlsAeadSuite.Aes128Gcm),
                    Array.Empty<byte>(), Array.Empty<byte>(), SslProtocols.Tls13,
                    TlsCipherSuite.TLS_AES_128_GCM_SHA256);

                connection.AttachOriginTls(OriginDescriptor, originHandoff);

                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.AreEqual(1, kernel.SentToOrigin.Count, "the request is encrypted to the origin");
                var sent = kernel.SentToOrigin[0];
                var recordLength = (sent[3] << 8) | sent[4];
                var unprotected = originVerifier.TryUnprotect(
                    sent.AsSpan(0, TlsRecordProtector.HeaderLength + recordLength));
                Assert.IsTrue(unprotected.Success);
                Assert.AreEqual(request,
                    Encoding.ASCII.GetString(sent, unprotected.ContentOffset, unprotected.ContentLength));

                const string response =
                    "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n";
                kernel.EnqueueRecv(OriginDescriptor,
                    ProtectRecords(originSender, 23, Encoding.ASCII.GetBytes(response)));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                Assert.AreEqual(1, kernel.SentToClient.Count, "the 101 head is encrypted to the client");
                var toClient = kernel.SentToClient[0];
                var clientRecordLength = (toClient[3] << 8) | toClient[4];
                var clientPlain = clientVerifier.TryUnprotect(
                    toClient.AsSpan(0, TlsRecordProtector.HeaderLength + clientRecordLength));
                Assert.IsTrue(clientPlain.Success);
                Assert.AreEqual(response,
                    Encoding.ASCII.GetString(toClient, clientPlain.ContentOffset, clientPlain.ContentLength));
            }
        }
    }

    /// <summary>
    ///     Completes the two pipelined exchanges this directly-constructed pair staged, so the process-wide in-flight
    ///     counter returns to zero for later tests. The pair is not closed here because <see cref="H1InlineConnection.Close" />
    ///     touches libc and these tests run on every host.
    /// </summary>
    [TestMethod]
    public void CleartextConnection_RentsSlabsLazilyAndReleasesOnlyRentedOnClose()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var kernel = new ScriptedInlineKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor, handoff: null);

            Assert.IsFalse(connection.ClientReadRented, "the constructor must not rent the client read slab");
            Assert.IsFalse(connection.OriginReadRented, "the constructor must not rent the origin read slab");
            Assert.IsFalse(connection.OriginWriteRented, "the constructor must not rent the origin write slab");
            Assert.IsFalse(connection.ClientWriteRented, "the constructor must not rent the client write slab");
            Assert.IsFalse(connection.ClientCipherRented);
            Assert.IsFalse(connection.TlsCipherOutRented);

            Assert.IsTrue(connection.Register());
            Assert.IsFalse(connection.ClientReadRented, "Register must not rent the read slab for an idle connection");

            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("GET /a HTTP/1.1\r\nHost: h\r\n\r\n"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            Assert.IsTrue(connection.ClientReadRented, "the first client read rents the read slab");
            Assert.IsFalse(connection.OriginWriteRented, "a verbatim request needs no staging slab");
            Assert.IsFalse(connection.ClientWriteRented, "a complete client send needs no write staging slab");
            Assert.AreEqual(1, kernel.SentToOrigin.Count);

            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            Assert.IsTrue(connection.OriginReadRented, "the origin read rents the response slab");
            Assert.IsFalse(connection.OriginWriteRented);
            Assert.IsFalse(connection.ClientWriteRented);

            connection.Close();
            Assert.IsFalse(connection.ClientReadRented, "Close returns the rented client read slab");
            Assert.IsFalse(connection.OriginReadRented, "Close returns the rented origin read slab");
            Assert.IsFalse(connection.OriginWriteRented, "an unrented staging slab is never returned");
            Assert.IsFalse(connection.ClientWriteRented, "an unrented write slab is never returned");
            Assert.IsFalse(connection.ClientCipherRented);
            Assert.IsFalse(connection.TlsCipherOutRented);
        }
    }

    [TestMethod]
    public void HostRewrite_RentsOriginWriteBeforeStaging()
    {
        byte[] hostOverride = Encoding.ASCII.GetBytes("127.0.0.1:8080");
        var (proxy, target) = CreateTarget(hostOverride);
        using (proxy)
        {
            var kernel = new ScriptedInlineKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor, handoff: null);
            Assert.IsFalse(connection.OriginWriteRented, "no staging slab is rented before the request arrives");
            Assert.IsTrue(connection.Register());

            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("GET /a HTTP/1.1\r\nHost: h\r\n\r\n"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

            Assert.IsTrue(connection.OriginWriteRented,
                "a Host rewrite rents the staging slab before writing the edited head");
            Assert.AreEqual("GET /a HTTP/1.1\r\nHost: 127.0.0.1:8080\r\n\r\n",
                Encoding.ASCII.GetString(kernel.SentToOrigin[0]));
            connection.Close();
        }
    }

    [TestMethod]
    public void ConnectionCloseResponseRewrite_RentsOriginWriteAndClientWriteBeforeStaging()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (connection, kernel) = StartCleartextRequest(proxy, target,
                "GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");
            Assert.IsFalse(connection.OriginWriteRented, "no staging slab is rented before the response rewrite");

            kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.IsTrue(connection.OriginWriteRented,
                "rewriting the response head to Connection: close rents the staging slab");
            Assert.IsTrue(connection.ClientWriteRented,
                "a short client write stages the rewritten response in the client write slab");
            Assert.AreEqual(0, kernel.SentToClient.Count, "the response is pending until the client is writable");

            connection.OnEvent(ClientDescriptor, H1InlineReady.Write);
            Assert.AreEqual(
                "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nhi",
                JoinBytes(kernel.SentToClient));
            Assert.IsFalse(connection.OriginWriteRented, "Close releases the staging slab");
            Assert.IsFalse(connection.ClientWriteRented, "Close releases the write slab");
        }
    }

    [TestMethod]
    public void TlsClient_FirstTouchRentsCipherReadAndOutputSlabsLazily()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                const string request = "GET /a HTTP/1.1\r\nHost: h\r\n\r\n";
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(request));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.ClientCipherRented, "the handoff ciphertext rents the cipher slab");
                Assert.IsFalse(connection.ClientReadRented, "the plaintext slab waits for the first decrypted byte");
                Assert.IsFalse(connection.OriginReadRented);
                Assert.IsFalse(connection.OriginWriteRented);
                Assert.IsFalse(connection.ClientWriteRented);
                Assert.IsFalse(connection.TlsCipherOutRented, "the client ciphertext slab waits for the first send");

                Assert.IsTrue(connection.Register());
                Assert.IsTrue(connection.ClientReadRented, "decrypting the request rents the plaintext slab");
                Assert.IsFalse(connection.OriginReadRented, "no origin response has arrived yet");
                Assert.IsFalse(connection.OriginWriteRented, "the verbatim request needs no staging slab");
                Assert.IsFalse(connection.TlsCipherOutRented, "no client record has been sealed yet");

                kernel.EnqueueRecv(OriginDescriptor,
                    Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi"));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.IsTrue(connection.OriginReadRented, "the origin response rents the origin read slab");
                Assert.IsTrue(connection.TlsCipherOutRented, "sealing the response rents the client ciphertext slab");
                Assert.IsFalse(connection.OriginWriteRented);
                Assert.IsFalse(connection.ClientWriteRented, "a complete client send needs no write staging slab");
            }
        }
    }

    [TestMethod]
    public void TlsClient_StreamingBodyCappedPrefix_RentsOriginWriteBeforeForwarding()
    {
        byte[] hostOverride = Encoding.ASCII.GetBytes("127.0.0.1:8080");
        var (proxy, target) = CreateTarget(hostOverride);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                const int contentLength = 65450;
                var prefix = $"POST /x HTTP/1.1\r\nHost: h\r\nContent-Length: {contentLength}\r\n";
                const string suffix = "\r\n";
                const int headLength = 100;
                var pad = new string('p', headLength - prefix.Length - "X-Pad: \r\n".Length - suffix.Length);
                var head = prefix + "X-Pad: " + pad + "\r\n" + suffix;
                Assert.AreEqual(headLength, head.Length);

                // The head growth caps the initial body prefix below the decrypted plaintext, leaving a leftover
                // prefix that the pump forwards while the remaining Content-Length bytes arrive as a later record.
                byte[] plaintext = new byte[head.Length + 65436];
                Encoding.ASCII.GetBytes(head).CopyTo(plaintext, 0);
                plaintext.AsSpan(head.Length).Fill((byte)'B');
                var handoff = new H1InlineTlsHandoff(
                    new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
                    Array.Empty<byte>(), plaintext, SslProtocols.Tls13, TlsCipherSuite.TLS_AES_128_GCM_SHA256);
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor, handoff);

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.IsTrue(connection.OriginWriteRented,
                    "the grown Host head stages into the origin write slab");
                Assert.AreEqual(1, kernel.SentToOrigin.Count);
                Assert.AreEqual(H1InlineConnection.ReadBufferBytes, kernel.SentToOrigin[0].Length,
                    "the edited head and the capped body prefix fill the staging slab");
                Assert.AreEqual(113, Array.IndexOf(kernel.SentToOrigin[0], (byte)'B'),
                    "the edited head is the original head grown by the Host override");

                kernel.EnqueueRecv(ClientDescriptor,
                    ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(new string('C', 14))));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(3, kernel.SentToOrigin.Count,
                    "the leftover prefix and the remaining record are both forwarded");
                Assert.AreEqual(new string('B', 13), Encoding.ASCII.GetString(kernel.SentToOrigin[1]),
                    "the leftover plaintext prefix is forwarded in full");
                Assert.AreEqual(new string('C', 14), Encoding.ASCII.GetString(kernel.SentToOrigin[2]),
                    "the remaining Content-Length bytes are forwarded");
            }
        }
    }

    [TestMethod]
    public void CleartextConnection_CloseIsIdempotentAndReleasesBuffersOnce()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var kernel = new ScriptedInlineKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                handoff: null);

            connection.Close();
            connection.Close();

            Assert.AreEqual(1, kernel.CloseCount, "a repeated Close must not close the descriptor twice");
            Assert.AreEqual(-1, connection.Client);
        }
    }

    [TestMethod]
    public void ConnectionCloseResponse_ArmsLingerAndDrainsUnreadClientBytesBeforeDrop()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var kernel = new ScriptedInlineKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                handoff: null);
            Assert.IsTrue(connection.Register());

            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("GET /a HTTP/1.1\r\nHost: h\r\n\r\n"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.SentToOrigin.Count, "the request must be relayed to the origin");
            Assert.AreEqual(OriginDescriptor, connection.Origin);

            for (int i = 0; i < 10; i++)
            {
                kernel.EnqueueRecv(ClientDescriptor, [1, 2, 3, 4]);
            }

            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            CollectionAssert.Contains(kernel.Lingered, ClientDescriptor,
                "the graceful close must arm the one-second linger before the write shutdown");
            CollectionAssert.Contains(kernel.ShutdownWrites, ClientDescriptor,
                "the graceful close must shut the write side down after arming the linger");
            int drained = kernel.ClientRecvCounts.FindAll(count => count == 4).Count;
            Assert.AreEqual(8, drained,
                "the drain loop consumes at most eight unread client chunks before dropping");
            Assert.IsTrue(kernel.CloseCount >= 1);
            Assert.AreEqual(-1, connection.Client);
        }
    }

    [TestMethod]
    public void HandedOffTlsConnection_CloseAfterHandoffReleasesBuffersOnceAndSkipsDescriptorClose()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                byte[] ciphertext = ProtectRecords(sender, 22, "handshake"u8.ToArray());
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                Assert.IsTrue(connection.ClientCipherRented, "the handoff ciphertext rents the cipher slab");
                Assert.IsFalse(connection.ClientReadRented);
                Assert.IsFalse(connection.OriginReadRented);
                Assert.IsFalse(connection.OriginWriteRented);
                Assert.IsFalse(connection.ClientWriteRented);
                Assert.IsFalse(connection.TlsCipherOutRented);

                Assert.IsTrue(connection.Register());
                Assert.AreEqual(1, kernel.DetachCount);
                Assert.AreEqual(-1, connection.Client, "the handoff clears the client descriptor");
                Assert.IsFalse(connection.ClientCipherRented, "the handoff releases the rented cipher slab");
                Assert.IsFalse(connection.ClientReadRented);
                Assert.IsFalse(connection.OriginReadRented);
                Assert.IsFalse(connection.OriginWriteRented);
                Assert.IsFalse(connection.ClientWriteRented);
                Assert.IsFalse(connection.TlsCipherOutRented);

                connection.Close();
                Assert.AreEqual(0, kernel.CloseCount,
                    "a connection already handed off must not close the released descriptor");
                Assert.IsFalse(connection.ClientCipherRented, "a repeated release never double-returns a slab");
            }
        }
    }

    private static (H1InlineConnection Connection, ScriptedInlineKernel Kernel) StartCleartextRequest(
        ProxyServer proxy, H1InlineRelayTarget target, string request)
    {
        var kernel = new ScriptedInlineKernel();
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor, handoff: null);
        Assert.IsTrue(connection.Register());
        kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes(request));
        connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
        Assert.AreEqual(1, kernel.SentToOrigin.Count, "the client request is relayed to the origin");
        return (connection, kernel);
    }

    private static string JoinBytes(List<byte[]> parts)
    {
        var builder = new StringBuilder();
        foreach (byte[] part in parts)
        {
            builder.Append(Encoding.ASCII.GetString(part));
        }

        return builder.ToString();
    }

    [TestMethod]
    public void ConnectionCloseResponse_NoConnectionHeader_AppendsCloseAndKeepsBody()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (connection, kernel) = StartCleartextRequest(proxy, target,
                "GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");
            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.AreEqual(
                "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nhi",
                JoinBytes(kernel.SentToClient));
        }
    }

    [TestMethod]
    public void ConnectionCloseResponse_SingleLongConnectionHeader_IsRewrittenInPlaceWithPadding()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (connection, kernel) = StartCleartextRequest(proxy, target,
                "GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");
            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nConnection: keep-alive\r\nContent-Length: 2\r\n\r\nhi"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.AreEqual(
                "HTTP/1.1 200 OK\r\nConnection: close     \r\nContent-Length: 2\r\n\r\nhi",
                JoinBytes(kernel.SentToClient));
        }
    }

    [TestMethod]
    public void ConnectionCloseResponse_SingleShortConnectionHeader_IsReplacedByStaging()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (connection, kernel) = StartCleartextRequest(proxy, target,
                "GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");
            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nConnection: x\r\nContent-Length: 2\r\n\r\nhi"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.AreEqual(
                "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 2\r\n\r\nhi",
                JoinBytes(kernel.SentToClient));
        }
    }

    [TestMethod]
    public void ConnectionCloseResponse_MultipleConnectionHeaders_RemovesEveryVariationAndReorders()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (connection, kernel) = StartCleartextRequest(proxy, target,
                "GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");
            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Connection: keep-alive\r\n" +
                "X: y\r\n" +
                "connectionX: z\r\n" +
                "Content-Length: 0\r\n" +
                "CONNECTION: keep-alive\r\n" +
                "\r\n"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.AreEqual(
                "HTTP/1.1 200 OK\r\nX: y\r\nconnectionX: z\r\nContent-Length: 0\r\n" +
                "Connection: close\r\n\r\n",
                JoinBytes(kernel.SentToClient));
        }
    }

    [TestMethod]
    public void ChunkedResponseHeadWithBodyBytes_ForwardsHeadThenConsumesChunks()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (connection, kernel) = StartCleartextRequest(proxy, target,
                "GET /a HTTP/1.1\r\nHost: h\r\n\r\n");
            const string response =
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n";
            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes(response));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.AreEqual(response, JoinBytes(kernel.SentToClient));
        }
    }

    [TestMethod]
    public void ConnectionCloseResponse_LargeHeadWithoutConnectionLine_RentsStagingBufferAndReturnsIt()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (connection, kernel) = StartCleartextRequest(proxy, target,
                "GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");

            const int headLength = 65530;
            var status = "HTTP/1.1 200 OK\r\n";
            var tail = "Content-Length: 0\r\n\r\n";
            var payload = new string('p', headLength - status.Length - "X-Pad: ".Length - 2 - tail.Length);
            var response = status + "X-Pad: " + payload + "\r\n" + tail;
            Assert.AreEqual(headLength, response.Length);

            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes(response));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            string expected = response[..^2] + "Connection: close\r\n\r\n";
            Assert.AreEqual(expected, JoinBytes(kernel.SentToClient));
        }
    }

    [TestMethod]
    public void ConnectionCloseResponse_LargeHeadWithBody_SendsRewrittenHeadThenBodySeparately()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (connection, kernel) = StartCleartextRequest(proxy, target,
                "GET /a HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n");

            const int headLength = 65500;
            const int bodyLength = 36;
            var status = "HTTP/1.1 200 OK\r\n";
            var tail = $"Content-Length: {bodyLength}\r\n\r\n";
            var payload = new string('p', headLength - status.Length - "X-Pad: ".Length - 2 - tail.Length);
            var head = status + "X-Pad: " + payload + "\r\n" + tail;
            Assert.AreEqual(headLength, head.Length);
            var body = new string('b', bodyLength);
            Assert.AreEqual(H1InlineConnection.ReadBufferBytes, head.Length + body.Length);

            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes(head + body));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.AreEqual(2, kernel.SentToClient.Count,
                "the rewritten head and the body leave in separate sends when the stage cannot hold both");
            Assert.AreEqual(head[..^2] + "Connection: close\r\n\r\n",
                Encoding.ASCII.GetString(kernel.SentToClient[0]));
            Assert.AreEqual(body, Encoding.ASCII.GetString(kernel.SentToClient[1]));
        }
    }

    [TestMethod]
    public void ConnectionClose_MidFramingOriginIsNotReturnedToIdlePool()
    {
        var (proxy, target) = CreateTarget(hostOverride: null);
        using (proxy)
        {
            var (connection, kernel) = StartCleartextRequest(proxy, target,
                "GET /a HTTP/1.1\r\nHost: h\r\n\r\n");
            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            Assert.AreEqual(0, target.IdleOriginCount, "the origin stays attached while the exchange is active");

            typeof(H1InlineConnection)
                .GetField("_bodyMode", System.Reflection.BindingFlags.Instance |
                                       System.Reflection.BindingFlags.NonPublic)!
                .SetValue(connection, H1InlineBodyMode.ContentLength);

            connection.Close();

            Assert.AreEqual(0, target.IdleOriginCount,
                "a response body still pending prevents returning the origin to the idle pool");
            Assert.AreEqual(2, kernel.CloseCount, "both descriptors are closed instead of pooling the origin");
        }
    }

    private static void CompletePipelinedExchanges(H1InlineConnection connection, ScriptedInlineKernel kernel)
    {
        for (int i = 0; i < 2; i++)
        {
            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
        }
    }

    private sealed class ScriptedInlineKernel : IH1InlineKernel
    {
        private readonly Dictionary<int, Queue<RecvStep>> _recv = new();
        private readonly Dictionary<int, Queue<SendStep>> _send = new();

        internal readonly List<byte[]> SentToOrigin = new();
        internal readonly List<byte[]> SentToClient = new();
        internal readonly List<int> ShutdownWrites = new();
        internal readonly List<int> Lingered = new();
        internal readonly List<int> ClientRecvCounts = new();
        internal int DetachCount;
        internal int ReleaseCount;
        internal int CloseCount;
        internal bool LastClientWriteWanted;

        public bool WriteInterestIsOneShot => false;

        public int SendFlags => 0;

        public int PeekFlags => 0x02;

        public int RecvFlags => 0;

        internal void EnqueueRecv(int descriptor, byte[] data)
        {
            if (!_recv.TryGetValue(descriptor, out Queue<RecvStep>? queue))
            {
                queue = new Queue<RecvStep>();
                _recv[descriptor] = queue;
            }

            queue.Enqueue(new RecvStep { Data = data });
        }

        internal void EnqueueSendError(int descriptor, int error)
        {
            if (!_send.TryGetValue(descriptor, out Queue<SendStep>? queue))
            {
                queue = new Queue<SendStep>();
                _send[descriptor] = queue;
            }

            queue.Enqueue(new SendStep { Error = error });
        }

        public bool RegisterRead(int descriptor) => true;

        public void PrepareDescriptor(int descriptor)
        {
        }

        public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted)
        {
            if (descriptor == ClientDescriptor)
            {
                LastClientWriteWanted = writeWanted;
            }

            return true;
        }

        public void Detach(H1InlineConnection connection, int client, int origin) => DetachCount++;

        public void Release(int descriptor) => ReleaseCount++;

        public void ShutdownWrite(int descriptor) => ShutdownWrites.Add(descriptor);

        public bool SetLinger(int descriptor, int seconds)
        {
            Lingered.Add(descriptor);
            return true;
        }

        public void Attach(H1InlineConnection connection, int client, int origin)
        {
        }

        public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff) =>
            true;

        public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags)
        {
            H1InlineIoResult result = RecvCore(descriptor, buffer, flags);
            if (descriptor == ClientDescriptor)
            {
                ClientRecvCounts.Add((int)result.Count);
            }

            return result;
        }

        private H1InlineIoResult RecvCore(int descriptor, Span<byte> buffer, int flags)
        {
            if (_recv.TryGetValue(descriptor, out Queue<RecvStep>? queue) && queue.Count > 0)
            {
                RecvStep step = queue.Peek();
                int remaining = step.Data.Length - step.Offset;
                if (remaining <= 0)
                {
                    queue.Dequeue();
                    return new H1InlineIoResult(0, 0);
                }

                int count = Math.Min(remaining, buffer.Length);
                if ((flags & PeekFlags) != 0)
                {
                    // A peek must not consume the buffered bytes; the following read sees them again.
                    step.Data.AsSpan(step.Offset, count).CopyTo(buffer);
                    return new H1InlineIoResult(count, 0);
                }

                step.Data.AsSpan(step.Offset, count).CopyTo(buffer);
                step.Offset += count;
                if (step.Offset >= step.Data.Length)
                {
                    queue.Dequeue();
                }

                return new H1InlineIoResult(count, 0);
            }

            return new H1InlineIoResult(0, 0);
        }
        public H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags)
        {
            if (_send.TryGetValue(descriptor, out Queue<SendStep>? queue) && queue.Count > 0)
            {
                SendStep step = queue.Dequeue();
                return new H1InlineIoResult(-1, step.Error);
            }

            Capture(descriptor, buffer);
            return new H1InlineIoResult(buffer.Length, 0);
        }

        public int Close(int descriptor)
        {
            CloseCount++;
            return 0;
        }

        private void Capture(int descriptor, ReadOnlySpan<byte> buffer)
        {
            if (descriptor == OriginDescriptor)
            {
                SentToOrigin.Add(buffer.ToArray());
            }
            else if (descriptor == ClientDescriptor)
            {
                SentToClient.Add(buffer.ToArray());
            }
        }

        private sealed class RecvStep
        {
            internal byte[] Data = Array.Empty<byte>();
            internal int Offset;
        }

        private sealed class SendStep
        {
            internal int Error;
        }
    }
}
