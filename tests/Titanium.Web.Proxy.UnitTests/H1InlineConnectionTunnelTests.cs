using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Drives the inline WebSocket tunnel state machine directly through <see cref="IH1InlineKernel" /> so the
///     half-close, backpressure, control-record, and drain branches are exercised deterministically on every host.
///     The cleartext tunnel never touches libc, so those tests run everywhere; the TLS tunnel tests that drop a pair
///     close a descriptor through libc and are gated to the inline hosts.
/// </summary>
[TestClass]
[DoNotParallelize]
public class H1InlineConnectionTunnelTests
{
    private const int ClientDescriptor = 10;
    private const int OriginDescriptor = 11;

    private const string WebSocketRequest =
        "GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
        "Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";

    private const string SwitchingProtocols =
        "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
        "Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n";

    private static bool IsInlineHost => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    private static void RequireInlineHost()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
        }
    }

    private static void ResetTunnelDrains() => H1InlineCounters.ResetTunnelDrains();

    /// <summary>
    ///     These tests drive the state machine directly and deliberately leave TLS pairs open on hosts where
    ///     <see cref="H1InlineConnection.Close" /> would call libc, so the process-wide in-flight and drain counters
    ///     are reset between tests instead of leaking into the reactor drain tests.
    /// </summary>
    [TestCleanup]
    public void CleanupCounters()
    {
        Interlocked.Exchange(ref H1InlineCounters.InFlightExchanges, 0);
        H1InlineCounters.ResetTunnelDrains();
    }

    private static (ProxyServer Proxy, H1InlineRelayTarget Target) CreateTarget()
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, StripsCloseConnection: true);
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

    private static H1InlineTlsHandoff Handoff(TlsRecordProtector read, TlsRecordProtector write, byte[] ciphertext,
        byte[]? plaintext = null) =>
        new(new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm), ciphertext,
            plaintext ?? Array.Empty<byte>(), SslProtocols.Tls13, TlsCipherSuite.TLS_AES_128_GCM_SHA256);

    private static H1InlineConnection EnterCleartextTunnel(TunnelKernel kernel, ProxyServer proxy,
        H1InlineRelayTarget target)
    {
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
        kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes(WebSocketRequest));
        Assert.IsTrue(connection.Register());
        connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
        Assert.AreEqual(OriginDescriptor, connection.Origin, "the upgrade request dials the origin");
        kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes(SwitchingProtocols));
        connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
        Assert.AreEqual(SwitchingProtocols, Encoding.ASCII.GetString(kernel.SentToClient[^1]),
            "the origin's 101 head reaches the client verbatim");
        return connection;
    }

    private static H1InlineConnection EnterTlsTunnel(TunnelKernel kernel, ProxyServer proxy,
        H1InlineRelayTarget target, TlsRecordProtector read, TlsRecordProtector write, TlsRecordProtector sender,
        byte[]? plaintextTail = null)
    {
        byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
            Handoff(read, write, ciphertext, plaintextTail));
        Assert.IsTrue(connection.Register());
        Assert.AreEqual(OriginDescriptor, connection.Origin, "the upgrade request dials the origin");
        kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes(SwitchingProtocols));
        connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
        return connection;
    }

    /// <summary>
    ///     Moves the tunnel drain deadline into the past so the expiry branch runs without a five-second sleep.
    /// </summary>
    private static void ExpireTunnelDrain(H1InlineConnection connection)
    {
        typeof(H1InlineConnection)
            .GetField("_tunnelDrainDeadline", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, Environment.TickCount64 - 1);
    }

    [TestMethod]
    public void CleartextTunnel_RelaysBytesBothWaysAndHalfCloses()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("hello"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            Assert.AreEqual("hello", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]),
                "client bytes cross the tunnel to the origin");

            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("world"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            Assert.AreEqual("world", Encoding.ASCII.GetString(kernel.SentToClient[^1]),
                "origin bytes cross the tunnel to the client");

            // Client half-closes: the origin's write side is shut down and a drain starts.
            kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            CollectionAssert.Contains(kernel.ShutdownWrites, OriginDescriptor,
                "a client EOF half-closes the origin's write side");
            Assert.AreEqual(1, H1InlineCounters.TunnelDrains,
                "a half-closed tunnel is counted as draining");
            connection.CheckTunnelDrainDeadline();
            Assert.AreEqual(0, kernel.DetachCount, "a drain that has not expired keeps the pair alive");

            // Origin half-closes: the client's write side is shut down and the pair finishes.
            kernel.EnqueueRecv(OriginDescriptor, Array.Empty<byte>());
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            CollectionAssert.Contains(kernel.ShutdownWrites, ClientDescriptor,
                "an origin EOF half-closes the client's write side");
            Assert.AreEqual(1, kernel.DetachCount, "both directions closed, so the pair is dropped");
            Assert.AreEqual(2, kernel.CloseCount, "both descriptors are closed");
            Assert.AreEqual(0, H1InlineCounters.TunnelDrains,
                "closing a draining tunnel releases its drain count");
        }
    }

    [TestMethod]
    public void CleartextTunnel_ClientSendBackpressure_ResumesOnWritable()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("world"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            Assert.IsTrue(kernel.LastClientWriteWanted, "a retried client send arms a writable interest");

            connection.OnEvent(ClientDescriptor, H1InlineReady.Write);
            Assert.AreEqual("world", Encoding.ASCII.GetString(kernel.SentToClient[^1]),
                "the writable event resumes the pending tunnel bytes");
        }
    }

    [TestMethod]
    public void CleartextTunnel_OneShotWriteInterest_ClearsTheBit()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel { OneShot = true };
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("world"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            connection.OnEvent(ClientDescriptor, H1InlineReady.Write);
            Assert.AreEqual("world", Encoding.ASCII.GetString(kernel.SentToClient[^1]));

            kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("hello"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
            Assert.AreEqual("hello", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]));
        }
    }

    [TestMethod]
    public void CleartextTunnel_OriginEofAfterClientWriteDrains_ShutsDownClient()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("world"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            connection.OnEvent(ClientDescriptor, H1InlineReady.Write);
            Assert.AreEqual("world", Encoding.ASCII.GetString(kernel.SentToClient[^1]));

            kernel.EnqueueRecv(OriginDescriptor, Array.Empty<byte>());
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            CollectionAssert.Contains(kernel.ShutdownWrites, OriginDescriptor,
                "an origin EOF half-closes the origin's write side");
            CollectionAssert.Contains(kernel.ShutdownWrites, ClientDescriptor,
                "an origin EOF half-closes the client's write side");
        }
    }

    [TestMethod]
    public void CleartextTunnel_ClientEofAfterOriginWriteDrains_ShutsDownOrigin()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("hello"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
            Assert.AreEqual("hello", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]));

            kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            CollectionAssert.Contains(kernel.ShutdownWrites, OriginDescriptor,
                "a client EOF half-closes the origin's write side");
        }
    }

    [TestMethod]
    public void CleartextTunnel_OriginSendFatal_Drops()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.EnqueueSendError(ClientDescriptor, LinuxEpollNative.EPipe);
            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("world"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.DetachCount, "a fatal tunnel send drops the pair");
            Assert.AreEqual(2, kernel.CloseCount);
        }
    }

    [TestMethod]
    public void CleartextTunnel_ClientRecvFatal_Drops()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.EnqueueRecvError(ClientDescriptor, LinuxEpollNative.EConnReset);
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.DetachCount, "a fatal client read drops the pair");
        }
    }

    [TestMethod]
    public void CleartextTunnel_OriginRecvFatal_Drops()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.EnqueueRecvError(OriginDescriptor, LinuxEpollNative.EConnReset);
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.DetachCount, "a fatal origin read drops the pair");
        }
    }

    [TestMethod]
    public void CleartextTunnel_ApplyInterestFailure_Drops()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.FailApplyInterestForClient = true;
            kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("world"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.DetachCount, "a failed interest update drops the pair");
        }
    }

    [TestMethod]
    public void CleartextTunnel_DrainDeadlineExpired_Drops()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);
            kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            ExpireTunnelDrain(connection);
            connection.CheckTunnelDrainDeadline();
            Assert.AreEqual(1, kernel.DetachCount, "the sweep drops a tunnel past its drain deadline");
        }
    }

    [TestMethod]
    public void CleartextTunnel_ExpiredDrainOnClientEvent_Drops()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);
            kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            ExpireTunnelDrain(connection);
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.DetachCount, "a client event past the drain deadline drops the pair");
        }
    }

    [TestMethod]
    public void CleartextTunnel_ExpiredDrainOnOriginEvent_Drops()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);
            kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            ExpireTunnelDrain(connection);
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.DetachCount, "an origin event past the drain deadline drops the pair");
        }
    }

    [TestMethod]
    public void CleartextTunnel_FatalSendOf101Head_DropsBeforeArmingTunnel()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes(WebSocketRequest));
            Assert.IsTrue(connection.Register());
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

            kernel.EnqueueSendError(ClientDescriptor, LinuxEpollNative.EPipe);
            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes(SwitchingProtocols));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            Assert.AreEqual(1, kernel.DetachCount, "a fatal 101 send drops the pair");
        }
    }

    [TestMethod]
    public void NonWebSocketUpgrade_HandsOffToSessionPath()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                byte[] ciphertext = ProtectRecords(sender, 23,
                    Encoding.ASCII.GetBytes(
                        "GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: h2c\r\nConnection: Upgrade\r\n\r\n"));
                var kernel = new TunnelKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));
                Assert.IsTrue(connection.Register());
                Assert.AreEqual(1, kernel.DetachCount, "a non-WebSocket upgrade hands the pair off");
                Assert.AreEqual(1, kernel.ReleaseCount);
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_RelaysApplicationDataAndIgnoresControlRecords()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, key, iv) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            using (var receiver = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                RecordResult head = receiver.TryUnprotect(kernel.SentToClient[^1]);
                Assert.IsTrue(head.Success, "the 101 head is encrypted for the client");
                Assert.AreEqual(SwitchingProtocols,
                    Encoding.ASCII.GetString(kernel.SentToClient[^1], head.ContentOffset, head.ContentLength));

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 23, "hello"u8.ToArray()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual("hello", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]),
                    "a tunnel application-data record is decrypted and forwarded");

                int originCount = kernel.SentToOrigin.Count;
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 20, new byte[] { 1 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(originCount, kernel.SentToOrigin.Count,
                    "a ChangeCipherSpec record carries no application data");

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, new byte[] { 4, 0, 0, 1, 0 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(originCount, kernel.SentToOrigin.Count,
                    "a NewSessionTicket record carries no application data");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_KeyUpdateRequestZero_RotatesReadKey()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                byte[] secret = new byte[32];
                secret[0] = 5;
                read.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                write.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                sender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);
                int clientCount = kernel.SentToClient.Count;

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, new byte[] { 24, 0, 0, 1, 0 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(clientCount, kernel.SentToClient.Count,
                    "a KeyUpdate with request=0 needs no answer");

                Assert.IsTrue(sender.TryRotateKey());
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 23, "after"u8.ToArray()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual("after", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]),
                    "the rotated read key decrypts the next application-data record");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_KeyUpdateRequestOne_AnswersAndRotatesWriteKey()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, key, iv) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            using (var receiver = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
            {
                byte[] secret = new byte[32];
                secret[0] = 9;
                read.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                write.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                sender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                receiver.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);
                Assert.IsTrue(receiver.TryUnprotect(kernel.SentToClient[^1]).Success,
                    "the receiver advances past the 101 head");

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

                RecordResult answer = receiver.TryUnprotect(kernel.SentToClient[^1]);
                Assert.IsTrue(answer.Success, "the KeyUpdate answer is encrypted under the old write key");
                Assert.AreEqual(22, answer.ContentType);
                CollectionAssert.AreEqual(new byte[] { 24, 0, 0, 1, 0 },
                    kernel.SentToClient[^1].AsSpan(answer.ContentOffset, answer.ContentLength).ToArray(),
                    "the answer is a KeyUpdate with request=0");

                Assert.IsTrue(sender.TryRotateKey());
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 23, "after"u8.ToArray()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual("after", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]));

                Assert.IsTrue(receiver.TryRotateKey());
                kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("reply"));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                RecordResult reply = receiver.TryUnprotect(kernel.SentToClient[^1]);
                Assert.IsTrue(reply.Success, "the rotated write key encrypts the next origin record");
                Assert.AreEqual("reply",
                    Encoding.ASCII.GetString(kernel.SentToClient[^1], reply.ContentOffset, reply.ContentLength));
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_ClientWriteBackpressure_ResumesAndReadsPendingCipher()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                // Origin data cannot reach the client yet, so the client write stays pending.
                kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("world"));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.IsTrue(kernel.LastClientWriteWanted);

                // A client record arrives while the client write is pending; it is buffered, not lost.
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 23, "hello"u8.ToArray()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

                // The writable event drains the client write and then decrypts the buffered record.
                connection.OnEvent(ClientDescriptor, H1InlineReady.Write);
                Assert.AreEqual("hello", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]),
                    "the buffered client record is decrypted once the client write drains");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_OriginWriteBackpressure_ResumesAndReadsPendingCipher()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                // Two records arrive in one read; the first send to the origin is retried, leaving the second
                // record buffered in the ciphertext buffer.
                kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(ClientDescriptor,
                    ProtectRecords(sender, 23, "first"u8.ToArray(), "second"u8.ToArray()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

                connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
                Assert.AreEqual("second", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]),
                    "the buffered second record is decrypted once the origin write drains");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_ClientSocketEof_FlushesAndHalfCloses()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 23, "bye"u8.ToArray()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual("bye", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]));

                kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                CollectionAssert.Contains(kernel.ShutdownWrites, OriginDescriptor,
                    "a client socket EOF half-closes the origin's write side");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_ClientSocketEofWithPendingClientWrite_RechecksOnWritable()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, key, iv) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            using (var receiver = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);
                Assert.IsTrue(receiver.TryUnprotect(kernel.SentToClient[^1]).Success,
                    "the receiver advances past the 101 head");

                kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

                kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("world"));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                connection.OnEvent(ClientDescriptor, H1InlineReady.Write);
                RecordResult world = receiver.TryUnprotect(kernel.SentToClient[^1]);
                Assert.IsTrue(world.Success, "the pending client write drains after the client socket EOF");
                Assert.AreEqual("world",
                    Encoding.ASCII.GetString(kernel.SentToClient[^1], world.ContentOffset, world.ContentLength));
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_HandoffPlaintextTail_FlushedToOriginOnBeginTunnel()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                byte[] plaintext = Encoding.ASCII.GetBytes(WebSocketRequest + "frame");
                var kernel = new TunnelKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, Array.Empty<byte>(), plaintext));
                Assert.IsTrue(connection.Register());
                Assert.AreEqual(OriginDescriptor, connection.Origin);
                kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes(SwitchingProtocols));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual("frame", Encoding.ASCII.GetString(kernel.SentToOrigin[^1]),
                    "plaintext already decrypted past the upgrade request is flushed to the origin");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_ClientRecvRetry_DoesNotDrop()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueRecvError(ClientDescriptor, H1InlineErrors.LinuxAgain);
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(0, kernel.DetachCount, "a retryable client read keeps the tunnel alive");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_OriginRecvRetry_DoesNotDrop()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueRecvError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(0, kernel.DetachCount, "a retryable origin read keeps the tunnel alive");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_AlertRecord_Drops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 21, new byte[] { 2, 40 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a TLS alert ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_MalformedKeyUpdate_Drops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, new byte[] { 24, 0, 0 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a truncated KeyUpdate ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_KeyUpdateWithoutRetainedSecret_Drops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, new byte[] { 24, 0, 0, 1, 0 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a KeyUpdate with no retained secret ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_KeyUpdateAnswerSendFatal_Drops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                byte[] secret = new byte[32];
                secret[0] = 3;
                read.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                write.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                sender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueSendError(ClientDescriptor, LinuxEpollNative.EPipe);
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a fatal KeyUpdate answer send ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_KeyUpdateWriteRotateFailure_Drops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                byte[] secret = new byte[32];
                secret[0] = 4;
                read.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                sender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount,
                    "a write protector with no retained secret cannot answer a KeyUpdate");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_OversizedRecordLength_Drops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueRecv(ClientDescriptor, new byte[] { 23, 3, 3, 0xFF, 0xFF });
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a record longer than the maximum ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_BadRecordMac_Drops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                byte[] record = ProtectRecords(sender, 23, "hello"u8.ToArray());
                record[^1] ^= 0xFF;
                kernel.EnqueueRecv(ClientDescriptor, record);
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a record that fails authentication ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_ClientRecvFatal_Drops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);

                kernel.EnqueueRecvError(ClientDescriptor, LinuxEpollNative.EConnReset);
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a fatal client read ends the TLS tunnel");
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_KeyUpdateAnswerPartialSend_StagesAndResumes()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, key, iv) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            using (var receiver = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
            {
                byte[] secret = new byte[32];
                secret[0] = 11;
                read.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                write.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                sender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                receiver.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);
                Assert.IsTrue(receiver.TryUnprotect(kernel.SentToClient[^1]).Success);

                kernel.EnqueueSendPartial(ClientDescriptor, 3);
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.IsTrue(kernel.LastClientWriteWanted, "a partial KeyUpdate answer arms a writable interest");

                connection.OnEvent(ClientDescriptor, H1InlineReady.Write);
                byte[] first = kernel.SentToClient[^2];
                byte[] second = kernel.SentToClient[^1];
                byte[] combined = new byte[first.Length + second.Length];
                first.CopyTo(combined, 0);
                second.CopyTo(combined, first.Length);
                RecordResult answer = receiver.TryUnprotect(combined);
                Assert.IsTrue(answer.Success, "the resumed KeyUpdate answer decrypts");
                Assert.AreEqual(22, answer.ContentType);
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_KeyUpdateAnswerRetry_StagesAndResumes()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, key, iv) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            using (var receiver = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
            {
                byte[] secret = new byte[32];
                secret[0] = 12;
                read.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                write.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                sender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                receiver.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);
                Assert.IsTrue(receiver.TryUnprotect(kernel.SentToClient[^1]).Success);

                kernel.EnqueueSendError(ClientDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.IsTrue(kernel.LastClientWriteWanted, "a retried KeyUpdate answer arms a writable interest");

                connection.OnEvent(ClientDescriptor, H1InlineReady.Write);
                RecordResult answer = receiver.TryUnprotect(kernel.SentToClient[^1]);
                Assert.IsTrue(answer.Success, "the resumed KeyUpdate answer decrypts");
                Assert.AreEqual(22, answer.ContentType);
            }
        }
    }

    [TestMethod]
    public void TlsTunnel_EmptyHandshakeRecord_IsIgnored()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender, _, _) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterTlsTunnel(kernel, proxy, target, read, write, sender);
                int originCount = kernel.SentToOrigin.Count;

                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(sender, 22, Array.Empty<byte>()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(originCount, kernel.SentToOrigin.Count,
                    "an empty handshake record carries no application data");
            }
        }
    }

    [TestMethod]
    public void CleartextTunnel_OriginEofWhileOriginWritePending_ShutsDownAfterFlush()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);

            kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("hello"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

            kernel.EnqueueRecv(OriginDescriptor, Array.Empty<byte>());
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
            CollectionAssert.DoesNotContain(kernel.ShutdownWrites, OriginDescriptor,
                "the origin write side waits for the pending bytes to leave");

            connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
            CollectionAssert.Contains(kernel.ShutdownWrites, OriginDescriptor,
                "the origin write side is shut down once the pending bytes flush");
        }
    }

    [TestMethod]
    public void ReactorSweepTunnelDrains_ChecksConnectionsOnlyWhileDraining()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var kernel = new TunnelKernel();
            H1InlineConnection connection = EnterCleartextTunnel(kernel, proxy, target);
            kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            ExpireTunnelDrain(connection);

            var endpoint = new H1InlineEndpoint(proxy, new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 8080,
                ForwardCleartext = true,
            }, IPAddress.Loopback, 8080, target.Lane);
            var ctor = typeof(H1InlineReactor).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
                [typeof(ProxyServer), typeof(H1InlineEndpoint), typeof(int)], null)!;
            var reactor = (H1InlineReactor)ctor.Invoke([proxy, endpoint, 1]);
            var shards = (Array)typeof(H1InlineReactor)
                .GetField("_shards", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reactor)!;
            object shard = shards.GetValue(0)!;
            var connections = (System.Collections.IDictionary)shard.GetType()
                .GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shard)!;
            connections[ClientDescriptor] = connection;
            var sweep = shard.GetType()
                .GetMethod("SweepTunnelDrains", BindingFlags.Instance | BindingFlags.NonPublic)!;

            H1InlineCounters.ResetTunnelDrains();
            sweep.Invoke(shard, null);
            Assert.AreEqual(0, kernel.DetachCount, "a sweep with no draining tunnels does nothing");

            H1InlineCounters.IncrementTunnelDrains();
            sweep.Invoke(shard, null);
            Assert.AreEqual(1, kernel.DetachCount, "the sweep drops a tunnel past its drain deadline");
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

    private static H1InlineConnection EnterDualTlsTunnel(
        TunnelKernel kernel, ProxyServer proxy, H1InlineRelayTarget target,
        TlsRecordProtector clientRead, TlsRecordProtector clientWrite, TlsRecordProtector clientSender,
        TlsRecordProtector originRead, TlsRecordProtector originWrite, TlsRecordProtector originSender)
    {
        byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
            Handoff(clientRead, clientWrite, clientCiphertext));
        var originHandoff = new H1InlineOriginTlsHandoff(
            new TlsTrafficKeys(originRead, originWrite, false, TlsAeadSuite.Aes128Gcm),
            Array.Empty<byte>(), Array.Empty<byte>(), SslProtocols.Tls13,
            TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        connection.AttachOriginTls(OriginDescriptor, originHandoff);
        Assert.AreEqual(OriginDescriptor, connection.Origin, "the origin TLS handoff installs the origin");
        kernel.EnqueueRecv(OriginDescriptor,
            ProtectRecords(originSender, 23, Encoding.ASCII.GetBytes(SwitchingProtocols)));
        connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
        return connection;
    }

    [TestMethod]
    public void DualTlsTunnel_RelaysMaskedFrameBothWays()
    {
        ResetTunnelDrains();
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
            using (var clientVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, clientKey, clientIv))
            using (var originVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, originKey, originIv))
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                // Advance the verifiers past the request and the 101 head.
                Assert.IsTrue(originVerifier.TryUnprotect(kernel.SentToOrigin[0]).Success,
                    "the request is encrypted to the origin");
                Assert.IsTrue(clientVerifier.TryUnprotect(kernel.SentToClient[0]).Success,
                    "the 101 head is encrypted to the client");

                // A masked WebSocket frame from the client crosses the client-TLS and origin-TLS legs.
                byte[] frame = { 0x81, 0x85, 0x01, 0x02, 0x03, 0x04, 0x69, 0x67, 0x6f, 0x68, 0x6e };
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(clientSender, 23, frame));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                RecordResult toOrigin = originVerifier.TryUnprotect(kernel.SentToOrigin[^1]);
                Assert.IsTrue(toOrigin.Success, "the client frame is re-encrypted to the origin");
                CollectionAssert.AreEqual(frame,
                    kernel.SentToOrigin[^1].AsSpan(toOrigin.ContentOffset, toOrigin.ContentLength).ToArray());

                // The origin echoes the frame back; it crosses the origin-TLS and client-TLS legs.
                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 23, frame));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                RecordResult toClient = clientVerifier.TryUnprotect(kernel.SentToClient[^1]);
                Assert.IsTrue(toClient.Success, "the origin frame is re-encrypted to the client");
                CollectionAssert.AreEqual(frame,
                    kernel.SentToClient[^1].AsSpan(toClient.ContentOffset, toClient.ContentLength).ToArray());
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginKeyUpdateRequestZero_RotatesReadKey()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateOriginTlsTarget();
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, clientKey, clientIv) = CreateKeys();
            var (originRead, originWrite, originSender, _, _) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            using (originRead)
            using (originWrite)
            using (originSender)
            using (var clientVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, clientKey, clientIv))
            {
                byte[] secret = new byte[32];
                secret[0] = 21;
                originRead.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originWrite.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originSender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);
                Assert.IsTrue(clientVerifier.TryUnprotect(kernel.SentToClient[0]).Success,
                    "the verifier advances past the 101 head");
                int clientCount = kernel.SentToClient.Count;

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 22, new byte[] { 24, 0, 0, 1, 0 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(clientCount, kernel.SentToClient.Count,
                    "a KeyUpdate with request=0 needs no answer");

                Assert.IsTrue(originSender.TryRotateKey());
                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 23, "after"u8.ToArray()));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                RecordResult after = clientVerifier.TryUnprotect(kernel.SentToClient[^1]);
                Assert.IsTrue(after.Success, "the rotated origin read key decrypts the next record");
                Assert.AreEqual("after",
                    Encoding.ASCII.GetString(kernel.SentToClient[^1], after.ContentOffset, after.ContentLength));
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginKeyUpdateRequestOne_AnswersAndRotatesWriteKey()
    {
        ResetTunnelDrains();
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
            using (var clientVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, clientKey, clientIv))
            using (var originVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, originKey, originIv))
            {
                byte[] secret = new byte[32];
                secret[0] = 22;
                originRead.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originWrite.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originSender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originVerifier.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);
                Assert.IsTrue(originVerifier.TryUnprotect(kernel.SentToOrigin[0]).Success,
                    "the verifier advances past the request");
                Assert.IsTrue(clientVerifier.TryUnprotect(kernel.SentToClient[0]).Success,
                    "the verifier advances past the 101 head");

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                RecordResult answer = originVerifier.TryUnprotect(kernel.SentToOrigin[^1]);
                Assert.IsTrue(answer.Success, "the KeyUpdate answer is encrypted under the old write key");
                Assert.AreEqual(22, answer.ContentType);
                CollectionAssert.AreEqual(new byte[] { 24, 0, 0, 1, 0 },
                    kernel.SentToOrigin[^1].AsSpan(answer.ContentOffset, answer.ContentLength).ToArray(),
                    "the answer is a KeyUpdate with request=0");

                Assert.IsTrue(originSender.TryRotateKey());
                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 23, "after"u8.ToArray()));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                RecordResult after = clientVerifier.TryUnprotect(kernel.SentToClient[^1]);
                Assert.IsTrue(after.Success, "the rotated origin read key decrypts the next record");
                Assert.AreEqual("after",
                    Encoding.ASCII.GetString(kernel.SentToClient[^1], after.ContentOffset, after.ContentLength));

                Assert.IsTrue(originVerifier.TryRotateKey());
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(clientSender, 23, "reply"u8.ToArray()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                RecordResult reply = originVerifier.TryUnprotect(kernel.SentToOrigin[^1]);
                Assert.IsTrue(reply.Success, "the rotated origin write key encrypts the next client record");
                Assert.AreEqual("reply",
                    Encoding.ASCII.GetString(kernel.SentToOrigin[^1], reply.ContentOffset, reply.ContentLength));
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginControlRecords_AreIgnored()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateOriginTlsTarget();
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            var (originRead, originWrite, originSender, _, _) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            using (originRead)
            using (originWrite)
            using (originSender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);
                int clientCount = kernel.SentToClient.Count;

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 20, new byte[] { 1 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(clientCount, kernel.SentToClient.Count,
                    "a ChangeCipherSpec record carries no application data");

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 22, new byte[] { 4, 0, 0, 1, 0 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(clientCount, kernel.SentToClient.Count,
                    "a NewSessionTicket record carries no application data");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginAlert_Drops()
    {
        RequireInlineHost();
        if (!IsInlineHost)
        {
            return;
        }

        ResetTunnelDrains();
        var (proxy, target) = CreateOriginTlsTarget();
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            var (originRead, originWrite, originSender, _, _) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            using (originRead)
            using (originWrite)
            using (originSender)
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 21, new byte[] { 2, 40 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a TLS alert from the origin ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_ClientEof_SendsOriginCloseNotify()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateOriginTlsTarget();
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            var (originRead, originWrite, originSender, originKey, originIv) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            using (originRead)
            using (originWrite)
            using (originSender)
            using (var originVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, originKey, originIv))
            {
                var kernel = new TunnelKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);
                Assert.IsTrue(originVerifier.TryUnprotect(kernel.SentToOrigin[0]).Success,
                    "the verifier advances past the request");

                kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

                RecordResult alert = originVerifier.TryUnprotect(kernel.SentToOrigin[^1]);
                Assert.IsTrue(alert.Success, "a client EOF sends a TLS close_notify to the origin");
                Assert.AreEqual(21, alert.ContentType);
                CollectionAssert.AreEqual(new byte[] { 1, 0 },
                    kernel.SentToOrigin[^1].AsSpan(alert.ContentOffset, alert.ContentLength).ToArray(),
                    "the alert is close_notify");
                CollectionAssert.Contains(kernel.ShutdownWrites, OriginDescriptor,
                    "the origin write side is shut down after the close_notify");
            }
        }
    }

    [TestMethod]
    public void OriginTlsLane_NonWebSocketRequest_StaysInlineAndEncryptsRequest()
    {
        ResetTunnelDrains();
        var (proxy, target) = CreateOriginTlsTarget();
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            var (originRead, originWrite, _, originKey, originIv) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            using (originRead)
            using (originWrite)
            using (var originVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, originKey, originIv))
            {
                const string request = "GET / HTTP/1.1\r\nHost: h\r\n\r\n";
                byte[] ciphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(request));
                var kernel = new TunnelKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead, clientWrite, ciphertext));
                var originHandoff = new H1InlineOriginTlsHandoff(
                    new TlsTrafficKeys(originRead, originWrite, false, TlsAeadSuite.Aes128Gcm),
                    Array.Empty<byte>(), Array.Empty<byte>(), SslProtocols.Tls13,
                    TlsCipherSuite.TLS_AES_128_GCM_SHA256);

                connection.AttachOriginTls(OriginDescriptor, originHandoff);

                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.AreEqual(0, kernel.DetachCount,
                    "a non-WebSocket request on an origin-TLS lane stays inline");
                Assert.AreEqual(1, kernel.SentToOrigin.Count,
                    "the request is sent encrypted to the origin");
                var sent = kernel.SentToOrigin[0];
                var recordLength = (sent[3] << 8) | sent[4];
                var result = originVerifier.TryUnprotect(sent.AsSpan(0, TlsRecordProtector.HeaderLength + recordLength));
                Assert.IsTrue(result.Success, "the origin request record decrypts");
                Assert.AreEqual(request,
                    Encoding.ASCII.GetString(sent, result.ContentOffset, result.ContentLength));
            }
        }
    }

    [TestMethod]
    public void InlineAccessLog_RecordsKeepAliveHttp10AndFailureWithParityFields()
    {
        ResetTunnelDrains();
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var records = new List<LiteAccessLogRecord>();
        proxy.LiteAccessLogSink = new RecordingSink(records);
        using (proxy)
        {
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 8080,
                ForwardCleartext = true,
            };
            var lane = new H1FlatWireRelay.InlineRelayLane(null, "route-1", "cluster-1",
                StripsCloseConnection: true, DestinationId: "dest-1");
            var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, 8080, lane);
            var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => OriginDescriptor);
            var kernel = new TunnelKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            Assert.IsTrue(connection.Register());

            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("GET /one?q=1 HTTP/1.1\r\nHost: h\r\n\r\n"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.AreEqual(1, records.Count, "a completed exchange records exactly once");
            var first = records[0];
            Assert.AreEqual("GET", first.Method);
            Assert.AreEqual("/one?q=1", first.Target);
            Assert.AreEqual("HTTP/1.1", first.Protocol);
            Assert.AreEqual(200, first.StatusCode);
            Assert.AreEqual("route-1", first.RouteId);
            Assert.AreEqual("cluster-1", first.ClusterId);
            Assert.AreEqual("dest-1", first.DestinationId);
            Assert.AreEqual(Encoding.ASCII.GetByteCount("GET /one?q=1 HTTP/1.1\r\nHost: h\r\n\r\n"), first.BytesIn);
            Assert.AreEqual(Encoding.ASCII.GetByteCount("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"),
                first.BytesOut);
            Assert.IsTrue(first.DurationMs > 0);
            Assert.IsNull(first.Error);

            kernel.EnqueueRecv(ClientDescriptor,
                Encoding.ASCII.GetBytes("GET /two HTTP/1.0\r\nHost: h\r\nConnection: keep-alive\r\n\r\n"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            kernel.EnqueueRecv(OriginDescriptor,
                Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\n\r\n"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.AreEqual(2, records.Count, "keep-alive does not lose or duplicate a record");
            Assert.AreEqual("GET", records[1].Method);
            Assert.AreEqual("/two", records[1].Target);
            Assert.AreEqual("HTTP/1.0", records[1].Protocol);
            Assert.AreEqual(204, records[1].StatusCode);

            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes("GET /bad HTTP/1.1\r\nHost: h\r\n\r\n"));
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
            kernel.EnqueueRecv(OriginDescriptor, Encoding.ASCII.GetBytes("not an http response\r\n\r\n"));
            connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

            Assert.AreEqual(3, records.Count, "the failed exchange is recorded once");
            Assert.AreEqual("/bad", records[2].Target);
            Assert.AreEqual(502, records[2].StatusCode);
            Assert.AreEqual("Other", records[2].Error);
        }
    }

    private sealed class RecordingSink : ILiteAccessLogSink
    {
        private readonly List<LiteAccessLogRecord> _records;

        internal RecordingSink(List<LiteAccessLogRecord> records) => _records = records;

        public void Record(in LiteAccessLogRecord record) => _records.Add(record);
    }

    private sealed class TunnelKernel : IH1InlineKernel
    {
        private readonly Dictionary<int, Queue<RecvStep>> _recv = new();
        private readonly Dictionary<int, Queue<SendStep>> _send = new();

        internal readonly List<byte[]> SentToOrigin = new();
        internal readonly List<byte[]> SentToClient = new();
        internal readonly List<int> ShutdownWrites = new();
        internal int DetachCount;
        internal int ReleaseCount;
        internal int CloseCount;
        internal bool LastClientWriteWanted;
        internal bool OneShot;
        internal bool FailApplyInterestForClient;

        public bool WriteInterestIsOneShot => OneShot;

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

        internal void EnqueueRecvError(int descriptor, int error)
        {
            if (!_recv.TryGetValue(descriptor, out Queue<RecvStep>? queue))
            {
                queue = new Queue<RecvStep>();
                _recv[descriptor] = queue;
            }

            queue.Enqueue(new RecvStep { Error = error });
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

        internal void EnqueueSendPartial(int descriptor, int count)
        {
            if (!_send.TryGetValue(descriptor, out Queue<SendStep>? queue))
            {
                queue = new Queue<SendStep>();
                _send[descriptor] = queue;
            }

            queue.Enqueue(new SendStep { PartialCount = count });
        }

        public bool RegisterRead(int descriptor) => true;

        public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff) =>
            true;

        public void PrepareDescriptor(int descriptor)
        {
        }

        public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted)
        {
            if (descriptor == ClientDescriptor)
            {
                LastClientWriteWanted = writeWanted;
                if (FailApplyInterestForClient)
                {
                    return false;
                }
            }

            return true;
        }

        public void Detach(H1InlineConnection connection, int client, int origin) => DetachCount++;

        public void Release(int descriptor) => ReleaseCount++;

        public void ShutdownWrite(int descriptor) => ShutdownWrites.Add(descriptor);

        public bool SetLinger(int descriptor, int seconds) => true;

        public void Attach(H1InlineConnection connection, int client, int origin)
        {
        }

        public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags)
        {
            if (_recv.TryGetValue(descriptor, out Queue<RecvStep>? queue) && queue.Count > 0)
            {
                RecvStep step = queue.Peek();
                if (step.Error != 0)
                {
                    queue.Dequeue();
                    return new H1InlineIoResult(-1, step.Error);
                }

                int remaining = step.Data.Length - step.Offset;
                if (remaining <= 0)
                {
                    queue.Dequeue();
                    return new H1InlineIoResult(0, 0);
                }

                int count = Math.Min(remaining, buffer.Length);
                step.Data.AsSpan(step.Offset, count).CopyTo(buffer);
                if ((flags & PeekFlags) == 0)
                {
                    step.Offset += count;
                    if (step.Offset >= step.Data.Length)
                    {
                        queue.Dequeue();
                    }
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
                if (step.Error != 0)
                {
                    return new H1InlineIoResult(-1, step.Error);
                }

                if (step.PartialCount >= 0)
                {
                    int sent = Math.Min(step.PartialCount, buffer.Length);
                    Capture(descriptor, buffer[..sent]);
                    return new H1InlineIoResult(sent, 0);
                }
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
            internal int Error;
        }

        private sealed class SendStep
        {
            internal int Error;
            internal int PartialCount = -1;
        }
    }
}
