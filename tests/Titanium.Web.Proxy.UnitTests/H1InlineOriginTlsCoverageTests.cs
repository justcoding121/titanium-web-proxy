using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Drives the origin-TLS inline paths that a healthy socket exchange never reaches: the HTTP-phase origin
///     decryptor, the dual-TLS tunnel control records, the async origin dial handoff, and the shard origin intake.
///     The inline reactor only runs on Linux and macOS, so every test is gated to those hosts.
/// </summary>
[TestClass]
[DoNotParallelize]
public class H1InlineOriginTlsCoverageTests
{
    private const int ClientDescriptor = 10;
    private const int OriginDescriptor = 11;

    private const string WebSocketRequest =
        "GET /ws HTTP/1.1\r\nHost: h\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
        "Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";

    private const string SwitchingProtocols =
        "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
        "Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n";

    private const string OkResponse = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";

    private static bool IsInlineHost => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    private static void RequireInlineHost()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The inline reactor only starts on Linux and macOS.");
        }
    }

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The epoll shard and its descriptor helpers are Linux-only.");
        }
    }

    [TestCleanup]
    public void CleanupCounters()
    {
        Interlocked.Exchange(ref H1InlineCounters.InFlightExchanges, 0);
        H1InlineCounters.ResetTunnelDrains();
    }

    private static (ProxyServer Proxy, H1InlineRelayTarget Target) CreateTarget(bool originTls,
        byte[]? hostOverride = null, int forwardPort = 8080, bool decryptSsl = true)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = forwardPort,
            ForwardCleartext = !originTls,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(hostOverride, null, null, OriginHttps: originTls);
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, forwardPort, lane);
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

    private static H1InlineOriginTlsHandoff OriginHandoff(TlsRecordProtector read, TlsRecordProtector write,
        byte[]? ciphertext = null, byte[]? plaintext = null) =>
        new(new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm), ciphertext ?? Array.Empty<byte>(),
            plaintext ?? Array.Empty<byte>(), SslProtocols.Tls13, TlsCipherSuite.TLS_AES_128_GCM_SHA256);

    private static H1InlineConnection EnterOriginTlsHttp(OriginTlsKernel kernel, ProxyServer proxy,
        H1InlineRelayTarget target, TlsRecordProtector clientRead, TlsRecordProtector clientWrite,
        TlsRecordProtector clientSender, TlsRecordProtector originRead, TlsRecordProtector originWrite,
        byte[]? originCiphertext = null, byte[]? originPlaintext = null)
    {
        byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
            Handoff(clientRead, clientWrite, clientCiphertext));
        connection.AttachOriginTls(OriginDescriptor,
            OriginHandoff(originRead, originWrite, originCiphertext, originPlaintext));
        return connection;
    }

    private static H1InlineConnection EnterDualTlsTunnel(OriginTlsKernel kernel, ProxyServer proxy,
        H1InlineRelayTarget target, TlsRecordProtector clientRead, TlsRecordProtector clientWrite,
        TlsRecordProtector clientSender, TlsRecordProtector originRead, TlsRecordProtector originWrite,
        TlsRecordProtector originSender, byte[]? originCiphertext = null, byte[]? originPlaintext = null)
    {
        byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
            Handoff(clientRead, clientWrite, clientCiphertext));
        connection.AttachOriginTls(OriginDescriptor,
            OriginHandoff(originRead, originWrite, originCiphertext, originPlaintext));
        kernel.EnqueueRecv(OriginDescriptor,
            ProtectRecords(originSender, 23, Encoding.ASCII.GetBytes(SwitchingProtocols)));
        connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
        return connection;
    }

    private static T GetField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static void SetField(object target, string name, object? value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static object? InvokePrivate(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static void CopyToField(object target, string name, byte[] source)
    {
        var buffer = GetField<byte[]>(target, name);
        source.CopyTo(buffer, 0);
    }

    // ---- FinishOriginWriteShutdown -----------------------------------------

    [TestMethod]
    public void FinishOriginWriteShutdown_DeferredUntilPendingCloseNotifyFlushes()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

                CollectionAssert.DoesNotContain(kernel.ShutdownWrites, OriginDescriptor,
                    "the origin write side waits for the close_notify to leave");

                connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
                CollectionAssert.Contains(kernel.ShutdownWrites, OriginDescriptor,
                    "the origin write side is shut down once the close_notify flushes");
            }
        }
    }

    [TestMethod]
    public void FinishOriginWriteShutdown_FatalCloseNotifySend_DoesNotShutdownInvalidFd()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueSendError(OriginDescriptor, LinuxEpollNative.EPipe);
                kernel.EnqueueRecv(ClientDescriptor, Array.Empty<byte>());
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

                Assert.AreEqual(1, kernel.DetachCount, "a fatal close_notify send drops the pair");
                CollectionAssert.DoesNotContain(kernel.ShutdownWrites, -1,
                    "the shutdown guard must not call shutdown on the invalidated origin descriptor");
            }
        }
    }

    [TestMethod]
    public void FinishOriginWriteShutdown_WhenOriginAlreadyClosed_ReturnsWithoutShutdown()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            InvokePrivate(connection, "FinishOriginWriteShutdown");
            Assert.AreEqual(0, kernel.ShutdownWrites.Count,
                "a connection with no origin descriptor must not issue a shutdown");
        }
    }

    // ---- Dual-TLS tunnel origin read/control paths -------------------------

    [TestMethod]
    public void DualTlsTunnel_OriginSocketEof_FinishesAndRepeatedReadReturns()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueRecv(OriginDescriptor, Array.Empty<byte>());
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                CollectionAssert.Contains(kernel.ShutdownWrites, ClientDescriptor,
                    "an origin socket EOF half-closes the client write side");

                // A second read after the socket EOF returns without re-running the EOF path.
                InvokePrivate(connection, "TunnelReadOriginTls");
                Assert.AreEqual(1, kernel.ShutdownWrites.FindAll(d => d == ClientDescriptor).Count,
                    "a repeated origin read after EOF does not shut the client down twice");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginRecvFatal_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueRecvError(OriginDescriptor, LinuxEpollNative.EConnReset);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a fatal origin read ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginRecvRetry_DoesNotDrop()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueRecvError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(0, kernel.DetachCount, "a retryable origin read keeps the tunnel alive");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginOversizedRecord_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueRecv(OriginDescriptor, new byte[] { 23, 3, 3, 0xFF, 0xFF });
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "an oversized origin record ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginBadMac_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                byte[] record = ProtectRecords(originSender, 23, "hello"u8.ToArray());
                record[^1] ^= 0xFF;
                kernel.EnqueueRecv(OriginDescriptor, record);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "an origin record that fails authentication ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginKeyUpdateTruncated_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 22, new byte[] { 24, 0, 0 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a truncated origin KeyUpdate ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginKeyUpdateWithoutRetainedSecret_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueRecv(OriginDescriptor,
                    ProtectRecords(originSender, 22, new byte[] { 24, 0, 0, 1, 0 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount,
                    "an origin KeyUpdate with no retained secret ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginKeyUpdateAnswerPartialSend_StagesAndResumes()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                byte[] secret = new byte[32];
                secret[0] = 41;
                originRead.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originWrite.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originSender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originVerifier.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);
                Assert.IsTrue(originVerifier.TryUnprotect(kernel.SentToOrigin[0]).Success,
                    "the verifier advances past the request");

                kernel.EnqueueSendPartial(OriginDescriptor, 3);
                kernel.EnqueueRecv(OriginDescriptor,
                    ProtectRecords(originSender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.IsTrue(kernel.LastOriginWriteWanted,
                    "a partial origin KeyUpdate answer arms a writable interest");

                connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
                byte[] first = kernel.SentToOrigin[^2];
                byte[] second = kernel.SentToOrigin[^1];
                byte[] combined = new byte[first.Length + second.Length];
                first.CopyTo(combined, 0);
                second.CopyTo(combined, first.Length);
                RecordResult answer = originVerifier.TryUnprotect(combined);
                Assert.IsTrue(answer.Success, "the resumed origin KeyUpdate answer decrypts");
                Assert.AreEqual(22, answer.ContentType);
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginKeyUpdateAnswerRetry_StagesAndResumes()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                byte[] secret = new byte[32];
                secret[0] = 42;
                originRead.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originWrite.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originSender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originVerifier.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);
                Assert.IsTrue(originVerifier.TryUnprotect(kernel.SentToOrigin[0]).Success);

                kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(OriginDescriptor,
                    ProtectRecords(originSender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.IsTrue(kernel.LastOriginWriteWanted,
                    "a retried origin KeyUpdate answer arms a writable interest");

                connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
                RecordResult answer = originVerifier.TryUnprotect(kernel.SentToOrigin[^1]);
                Assert.IsTrue(answer.Success, "the resumed origin KeyUpdate answer decrypts");
                Assert.AreEqual(22, answer.ContentType);
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginKeyUpdateAnswerFatal_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                byte[] secret = new byte[32];
                secret[0] = 43;
                originRead.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originWrite.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originSender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueSendError(OriginDescriptor, LinuxEpollNative.EPipe);
                kernel.EnqueueRecv(OriginDescriptor,
                    ProtectRecords(originSender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a fatal origin KeyUpdate answer send ends the tunnel");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginKeyUpdateWriteRotateFailure_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                byte[] secret = new byte[32];
                secret[0] = 44;
                originRead.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
                originSender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                kernel.EnqueueRecv(OriginDescriptor,
                    ProtectRecords(originSender, 22, new byte[] { 24, 0, 0, 1, 1 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount,
                    "an origin write protector with no retained secret cannot answer a KeyUpdate");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginUnknownContentType_IsIgnored()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);
                int clientCount = kernel.SentToClient.Count;

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 99, "x"u8.ToArray()));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(0, kernel.DetachCount, "an unknown origin record type is ignored");
                Assert.AreEqual(clientCount, kernel.SentToClient.Count);
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginWriteBackpressure_ResumesAndReadsBufferedOriginRecord()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);
                int clientCount = kernel.SentToClient.Count;

                // A pending origin write makes the origin decryptor stop before consuming the buffered record.
                kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(clientSender, 23, "hello"u8.ToArray()));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.IsTrue(kernel.LastOriginWriteWanted);

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 23, "world"u8.ToArray()));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(clientCount, kernel.SentToClient.Count,
                    "the buffered origin record waits for the pending origin write to drain");

                connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
                Assert.AreEqual(clientCount + 1, kernel.SentToClient.Count,
                    "the buffered origin record is decrypted once the origin write drains");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OriginPlaintextTail_FlushedToClient()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);
                Assert.IsTrue(clientVerifier.TryUnprotect(kernel.SentToClient[0]).Success,
                    "the verifier advances past the 101 head");
                int clientCount = kernel.SentToClient.Count;

                InvokePrivate(connection, "FlushTunnelOriginPlaintext");
                Assert.AreEqual(clientCount, kernel.SentToClient.Count, "an empty plaintext tail sends nothing");

                CopyToField(connection, "_originRead", "tail"u8.ToArray());
                SetField(connection, "_originPlainLength", 4);
                InvokePrivate(connection, "FlushTunnelOriginPlaintext");
                Assert.AreEqual(clientCount + 1, kernel.SentToClient.Count,
                    "the plaintext tail is flushed to the client");
                RecordResult tail = clientVerifier.TryUnprotect(kernel.SentToClient[^1]);
                Assert.IsTrue(tail.Success, "the flushed tail is a valid client TLS record");
                Assert.AreEqual("tail",
                    Encoding.ASCII.GetString(kernel.SentToClient[^1], tail.ContentOffset, tail.ContentLength));
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_DuplicateOriginEof_IsIgnored()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                InvokePrivate(connection, "TunnelOriginEof");
                InvokePrivate(connection, "TunnelOriginEof");
                Assert.AreEqual(1, kernel.ShutdownWrites.FindAll(d => d == ClientDescriptor).Count,
                    "a duplicate origin EOF must not shut the client down twice");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_BufferedBadOriginRecord_ReturnsBeforeReading()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                byte[] bad = ProtectRecords(originSender, 23, "bad"u8.ToArray());
                bad[^1] ^= 0xFF;
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender,
                    originCiphertext: bad);

                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a buffered bad origin record drops the tunnel");
            }
        }
    }

    [TestMethod]
    public void DualTlsTunnel_OversizedOriginCipherBuffer_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterDualTlsTunnel(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite, originSender);

                SetField(connection, "_originCipher", new byte[4]);
                SetField(connection, "_originCipherLength", 4);
                SetField(connection, "_originCipherOffset", 0);
                InvokePrivate(connection, "TunnelReadOriginTls");
                Assert.AreEqual(1, kernel.DetachCount,
                    "a full origin ciphertext buffer with no complete record drops the tunnel");
            }
        }
    }

    // ---- Origin-TLS HTTP phase ---------------------------------------------

    [TestMethod]
    public void OriginTlsHttpPhase_OriginWriteBackpressure_ResumesOnWritable()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                kernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);
                Assert.IsTrue(kernel.LastOriginWriteWanted,
                    "a retried request send arms an origin writable interest");

                connection.OnEvent(OriginDescriptor, H1InlineReady.Write);
                Assert.AreEqual(1, kernel.SentToOrigin.Count,
                    "the writable event resumes the pending request");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginRecvFatal_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                kernel.EnqueueRecvError(OriginDescriptor, LinuxEpollNative.EConnReset);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a fatal origin read drops the HTTP-phase pair");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginRecvRetry_DoesNotDrop()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                kernel.EnqueueRecvError(OriginDescriptor, H1InlineErrors.LinuxAgain);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(0, kernel.DetachCount, "a retryable origin read keeps the pair alive");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginRecvEmpty_HandlesOriginClose()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                kernel.EnqueueRecv(OriginDescriptor, Array.Empty<byte>());
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "an origin close with no response drops the pair");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_SplitResponseHead_CarriesPendingStartAndCompactsCipher()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                byte[] firstRecord = ProtectRecords(originSender, 23,
                    Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Len"));
                byte[] secondRecord = ProtectRecords(originSender, 23, Encoding.ASCII.GetBytes("gth: 0\r\n\r\n"));
                byte[] combined = new byte[firstRecord.Length + 3];
                firstRecord.CopyTo(combined, 0);
                Array.Copy(secondRecord, 0, combined, firstRecord.Length, 3);
                kernel.EnqueueRecv(OriginDescriptor, combined);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                byte[] rest = new byte[secondRecord.Length - 3];
                Array.Copy(secondRecord, 3, rest, 0, rest.Length);
                kernel.EnqueueRecv(OriginDescriptor, rest);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                Assert.AreEqual(1, kernel.SentToClient.Count, "the split response head is forwarded once complete");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginCipherFullWithPlaintext_ReturnsPlaintext()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                byte[] response = Encoding.ASCII.GetBytes(OkResponse);
                CopyToField(connection, "_originRead", response);
                SetField(connection, "_originPlainLength", response.Length);
                SetField(connection, "_originCipher", new byte[4]);
                SetField(connection, "_originCipherLength", 4);
                SetField(connection, "_originCipherOffset", 0);
                InvokePrivate(connection, "ReadOriginTls");
                Assert.AreEqual(1, kernel.SentToClient.Count,
                    "a full ciphertext buffer with plaintext already decrypted returns the plaintext");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginCipherFullWithoutPlaintext_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                SetField(connection, "_originPlainLength", 0);
                SetField(connection, "_originCipher", new byte[4]);
                SetField(connection, "_originCipherLength", 4);
                SetField(connection, "_originCipherOffset", 0);
                InvokePrivate(connection, "ReadOriginTls");
                Assert.AreEqual(1, kernel.DetachCount,
                    "a full ciphertext buffer with no plaintext drops the pair");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_BufferedRecordThenRecvEmpty_ReturnsPlaintext()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                byte[] response = ProtectRecords(originSender, 23, Encoding.ASCII.GetBytes(OkResponse));
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite,
                    originCiphertext: response);

                kernel.EnqueueRecv(OriginDescriptor, Array.Empty<byte>());
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.SentToClient.Count,
                    "a buffered response record is returned even when the socket reports EOF");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_BufferedBadRecord_DropsBeforeReading()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                byte[] bad = ProtectRecords(originSender, 23, Encoding.ASCII.GetBytes(OkResponse));
                bad[^1] ^= 0xFF;
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite,
                    originCiphertext: bad);

                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "a buffered bad origin record drops the pair");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginControlRecords_AreHandled()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                // ChangeCipherSpec is ignored, then the application-data response is framed.
                byte[] ccs = ProtectRecords(originSender, 20, new byte[] { 1 });
                byte[] response = ProtectRecords(originSender, 23, Encoding.ASCII.GetBytes(OkResponse));
                byte[] combined = new byte[ccs.Length + response.Length];
                ccs.CopyTo(combined, 0);
                response.CopyTo(combined, ccs.Length);
                kernel.EnqueueRecv(OriginDescriptor, combined);
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.SentToClient.Count, "a ChangeCipherSpec record is ignored");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginKeyUpdate_HandsOffToSessionPath()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                kernel.EnqueueRecv(OriginDescriptor,
                    ProtectRecords(originSender, 22, new byte[] { 24, 0, 0, 1, 0 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount,
                    "an origin KeyUpdate in the HTTP phase hands the pair to the session path");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginAlert_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 21, new byte[] { 2, 40 }));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "an origin alert drops the HTTP-phase pair");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginOversizedRecord_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                kernel.EnqueueRecv(OriginDescriptor, new byte[] { 23, 3, 3, 0xFF, 0xFF });
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "an oversized origin record drops the HTTP-phase pair");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginPlaintextOverflow_HandsOff()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                byte[] chunk = new byte[TlsRecordProtector.MaxPlaintext];
                for (int i = 0; i < chunk.Length; i++)
                {
                    chunk[i] = (byte)(i * 7 + 3);
                }

                byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100000\r\n\r\n");
                byte[] ciphertext = ProtectRecords(originSender, 23, head, chunk, chunk, chunk, chunk);
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite,
                    originCiphertext: ciphertext);

                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount,
                    "origin plaintext beyond the relay buffer hands the pair to the session path");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_OriginIdleClose_ClosesOriginForRedial()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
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
                var kernel = new OriginTlsKernel();
                H1InlineConnection connection = EnterOriginTlsHttp(kernel, proxy, target,
                    clientRead, clientWrite, clientSender, originRead, originWrite);

                kernel.EnqueueRecv(OriginDescriptor,
                    ProtectRecords(originSender, 23, Encoding.ASCII.GetBytes(OkResponse)));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                kernel.EnqueueRecv(OriginDescriptor, Array.Empty<byte>());
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.DetachCount, "an idle origin close detaches the stale origin");
                Assert.AreEqual(1, kernel.ReleaseCount, "the stale origin registration is released");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_CleartextClientKeepAlive_ReusesEncryptedOriginWithoutHandoff()
    {
        var (proxy, target) = CreateTarget(originTls: true, forwardPort: 443, decryptSsl: false);
        using (proxy)
        {
            var (originRead, originWrite, originSender, originKey, originIv) = CreateKeys();
            using (originRead)
            using (originWrite)
            using (originSender)
            using (var originVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, originKey, originIv))
            {
                var kernel = new OriginTlsKernel();
                kernel.EnqueueRecv(ClientDescriptor,
                    Encoding.ASCII.GetBytes("GET /one HTTP/1.1\r\nHost: origin.example\r\n\r\n"));
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
                connection.AttachOriginTls(OriginDescriptor, OriginHandoff(originRead, originWrite));
                Assert.AreEqual(OriginDescriptor, connection.Origin);
                var exchangesBefore = Interlocked.Read(ref H1InlineCounters.Exchanges);
                var handoffsBefore = Interlocked.Read(ref H1InlineCounters.Handoffs);

                Assert.AreEqual(1, kernel.SentToOrigin.Count, "the first request is encrypted to the origin");
                var firstRequest = DecryptOriginRecord(originVerifier, kernel.SentToOrigin[0]);
                StringAssert.StartsWith(firstRequest, "GET /one HTTP/1.1");

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 23,
                    Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\none")));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.SentToClient.Count);
                StringAssert.EndsWith(Encoding.ASCII.GetString(kernel.SentToClient[0]), "one");

                kernel.EnqueueRecv(ClientDescriptor,
                    Encoding.ASCII.GetBytes("POST /two HTTP/1.1\r\nHost: origin.example\r\nContent-Length: 4\r\n\r\ndata"));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(2, kernel.SentToOrigin.Count,
                    "the second keep-alive request reuses the encrypted origin connection");
                var secondRequest = DecryptOriginRecord(originVerifier, kernel.SentToOrigin[1]);
                StringAssert.StartsWith(secondRequest, "POST /two HTTP/1.1");
                StringAssert.EndsWith(secondRequest, "data");

                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 23,
                    Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\ntwo")));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(2, kernel.SentToClient.Count);
                StringAssert.EndsWith(Encoding.ASCII.GetString(kernel.SentToClient[1]), "two");

                Assert.AreEqual(OriginDescriptor, connection.Origin,
                    "the origin connection was not re-dialled or re-handshaken");
                Assert.AreEqual(0, kernel.DetachCount, "both keep-alive exchanges stay inline");
                Assert.AreEqual(handoffsBefore, Interlocked.Read(ref H1InlineCounters.Handoffs));
                Assert.AreEqual(exchangesBefore + 2, Interlocked.Read(ref H1InlineCounters.Exchanges),
                    "both exchanges are counted on the inline path");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_CleartextClientCloseRequest_StaysInlineAndClosesBothLegs()
    {
        var (proxy, target) = CreateTarget(originTls: true, forwardPort: 443, decryptSsl: false);
        using (proxy)
        {
            var (originRead, originWrite, originSender, originKey, originIv) = CreateKeys();
            using (originRead)
            using (originWrite)
            using (originSender)
            using (var originVerifier = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, originKey, originIv))
            {
                const string request =
                    "GET /close HTTP/1.1\r\nHost: origin.example\r\nConnection: close\r\n\r\n";
                var kernel = new OriginTlsKernel();
                kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes(request));
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
                connection.AttachOriginTls(OriginDescriptor, OriginHandoff(originRead, originWrite));

                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.AreEqual(H1InlineHandoffReason.None, connection.LastHandoffReason,
                    "a connection-close request stays on the inline path instead of handing off");
                Assert.AreEqual(1, kernel.SentToOrigin.Count,
                    "the close request is encrypted to the origin on the inline path");
                Assert.AreEqual(request, DecryptOriginRecord(originVerifier, kernel.SentToOrigin[0]),
                    "a lane that cannot reproduce the session path's Connection removal relays it verbatim");

                if (!IsInlineHost)
                {
                    // Delivering the close response clears SO_LINGER through libc, which only the inline hosts load.
                    return;
                }

                const string response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok";
                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 23,
                    Encoding.ASCII.GetBytes(response)));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                Assert.AreEqual(1, kernel.SentToClient.Count);
                StringAssert.EndsWith(Encoding.ASCII.GetString(kernel.SentToClient[0]), "ok");
                CollectionAssert.Contains(kernel.ShutdownWrites, ClientDescriptor,
                    "the client write side is shut down after the response is delivered");
                Assert.AreEqual(2, kernel.CloseCount, "both descriptors are closed after delivery");
            }
        }
    }

    [TestMethod]
    public void OriginTlsHttpPhase_DualTlsKeepAlive_ReusesEncryptedOriginWithoutHandoff()
    {
        var (proxy, target) = CreateTarget(originTls: true, forwardPort: 443);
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
                const string firstRequest = "GET /one HTTP/1.1\r\nHost: origin.example\r\n\r\n";
                var kernel = new OriginTlsKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead, clientWrite, ProtectRecords(clientSender, 23,
                        Encoding.ASCII.GetBytes(firstRequest))));
                connection.AttachOriginTls(OriginDescriptor, OriginHandoff(originRead, originWrite));

                Assert.AreEqual(OriginDescriptor, connection.Origin);
                Assert.AreEqual(1, kernel.SentToOrigin.Count, "the first request is encrypted to the origin");
                Assert.AreEqual(firstRequest, DecryptOriginRecord(originVerifier, kernel.SentToOrigin[0]));

                const string firstResponse = "HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\none";
                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 23,
                    Encoding.ASCII.GetBytes(firstResponse)));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(1, kernel.SentToClient.Count, "the first response is encrypted to the client");
                Assert.AreEqual(firstResponse, DecryptClientRecord(clientVerifier, kernel.SentToClient[0]));

                const string secondRequest =
                    "POST /two HTTP/1.1\r\nHost: origin.example\r\nContent-Length: 4\r\n\r\ndata";
                kernel.EnqueueRecv(ClientDescriptor, ProtectRecords(clientSender, 23,
                    Encoding.ASCII.GetBytes(secondRequest)));
                connection.OnEvent(ClientDescriptor, H1InlineReady.Read);
                Assert.AreEqual(2, kernel.SentToOrigin.Count,
                    "the second keep-alive request reuses the encrypted origin connection");
                Assert.AreEqual(secondRequest, DecryptOriginRecord(originVerifier, kernel.SentToOrigin[1]));

                const string secondResponse = "HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\ntwo";
                kernel.EnqueueRecv(OriginDescriptor, ProtectRecords(originSender, 23,
                    Encoding.ASCII.GetBytes(secondResponse)));
                connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                Assert.AreEqual(2, kernel.SentToClient.Count, "the second response is encrypted to the client");
                Assert.AreEqual(secondResponse, DecryptClientRecord(clientVerifier, kernel.SentToClient[1]));

                Assert.AreEqual(OriginDescriptor, connection.Origin,
                    "the origin connection was not re-dialled or re-handshaken");
                Assert.AreEqual(0, kernel.DetachCount, "both keep-alive exchanges stay inline");
            }
        }
    }

    [TestMethod]
    public void AttachOriginTls_NonTls13OrNonAesGcm_HandsOffWithRequiresRewrite()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true, forwardPort: 443);
        using (proxy)
        {
            var scenarios = new (bool IsTls12, SslProtocols Protocol, TlsAeadSuite Suite)[]
            {
                (true, SslProtocols.Tls12, TlsAeadSuite.Aes128Gcm),
                (false, SslProtocols.Tls13, TlsAeadSuite.ChaCha20Poly1305),
            };

            foreach (var scenario in scenarios)
            {
                var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
                var (originRead, originWrite, _, _, _) = CreateKeys();
                using (clientRead)
                using (clientWrite)
                using (clientSender)
                using (originRead)
                using (originWrite)
                {
                    var kernel = new OriginTlsKernel();
                    byte[] ciphertext = ProtectRecords(clientSender, 23,
                        Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: h\r\n\r\n"));
                    var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                        Handoff(clientRead, clientWrite, ciphertext));
                    var originHandoff = new H1InlineOriginTlsHandoff(
                        new TlsTrafficKeys(originRead, originWrite, scenario.IsTls12, scenario.Suite),
                        Array.Empty<byte>(), Array.Empty<byte>(), scenario.Protocol,
                        TlsCipherSuite.TLS_AES_128_GCM_SHA256);

                    connection.AttachOriginTls(OriginDescriptor, originHandoff);

                    Assert.AreEqual(1, kernel.DetachCount,
                        $"an unsupported origin handshake ({scenario.Protocol}/{scenario.Suite}) hands the client off");
                    Assert.AreEqual(H1InlineHandoffReason.RequiresRewrite, connection.LastHandoffReason,
                        "the fallback reports the RequiresRewrite reason");
                    Assert.AreEqual(1, kernel.CloseCount,
                        "the unsupported origin descriptor is closed");
                    Assert.AreEqual(-1, connection.Origin, "no unsupported origin stays attached");
                    Assert.ThrowsExactly<ObjectDisposedException>(() =>
                            originRead.Protect(23, "x"u8.ToArray(), new byte[64]),
                        "the unsupported origin keys are disposed");
                }
            }
        }
    }

    [TestMethod]
    public void IsSupportedOriginTlsHandoff_RejectsOversizedBuffersInsteadOfAllocatingLoh()
    {
        var (originRead, originWrite, _, _, _) = CreateKeys();
        using (originRead)
        using (originWrite)
        {
            var oversizedPlain = new H1InlineOriginTlsHandoff(
                new TlsTrafficKeys(originRead, originWrite, false, TlsAeadSuite.Aes128Gcm),
                Array.Empty<byte>(), new byte[H1InlineConnection.ReadBufferBytes + 1], SslProtocols.Tls13,
                TlsCipherSuite.TLS_AES_128_GCM_SHA256);
            Assert.IsFalse(H1InlineConnection.IsSupportedOriginTlsHandoff(oversizedPlain, out var plainReason));
            Assert.AreEqual(H1InlineHandoffReason.BodyTooLarge, plainReason,
                "a plaintext tail past the record buffer falls back instead of growing a buffer");

            var oversizedCipher = new H1InlineOriginTlsHandoff(
                new TlsTrafficKeys(originRead, originWrite, false, TlsAeadSuite.Aes128Gcm),
                new byte[H1InlineConnection.ReadBufferBytes + 1], Array.Empty<byte>(), SslProtocols.Tls13,
                TlsCipherSuite.TLS_AES_128_GCM_SHA256);
            Assert.IsFalse(H1InlineConnection.IsSupportedOriginTlsHandoff(oversizedCipher, out var cipherReason));
            Assert.AreEqual(H1InlineHandoffReason.BodyTooLarge, cipherReason,
                "a ciphertext tail past the record buffer falls back instead of growing a buffer");
        }
    }

    private static string DecryptOriginRecord(TlsRecordProtector verifier, byte[] record)
    {
        var result = verifier.TryUnprotect(record);
        Assert.IsTrue(result.Success, "the origin request record must decrypt");
        return Encoding.ASCII.GetString(record, result.ContentOffset, result.ContentLength);
    }

    private static string DecryptClientRecord(TlsRecordProtector verifier, byte[] record)
    {
        var result = verifier.TryUnprotect(record);
        Assert.IsTrue(result.Success, "the client response record must decrypt");
        return Encoding.ASCII.GetString(record, result.ContentOffset, result.ContentLength);
    }

    // ---- Origin TLS host resolution and dial -------------------------------

    [TestMethod]
    public void ResolveOriginTlsHost_CoversAllFallbacks()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);

            byte[] request = Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\nHost: example.com:443\r\n\r\n");
            CopyToField(connection, "_clientRead", request);
            var head = H1FlatWireRelay.TryScanRequestHead(request);
            Assert.AreEqual("example.com",
                InvokePrivate(connection, "ResolveOriginTlsHost", head, request.Length));

            byte[] badHost = Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\nHost: bad host\r\n\r\n");
            CopyToField(connection, "_clientRead", badHost);
            var badHead = H1FlatWireRelay.TryScanRequestHead(badHost);
            Assert.AreEqual("bad host",
                InvokePrivate(connection, "ResolveOriginTlsHost", badHead, badHost.Length));

            byte[] noHost = Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\n\r\n");
            CopyToField(connection, "_clientRead", noHost);
            var noHostHead = H1FlatWireRelay.TryScanRequestHead(noHost);
            Assert.AreEqual("127.0.0.1",
                InvokePrivate(connection, "ResolveOriginTlsHost", noHostHead, noHost.Length));
        }

        var (overrideProxy, overrideTarget) = CreateTarget(originTls: true,
            hostOverride: "override.example:443"u8.ToArray());
        using (overrideProxy)
        {
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, overrideProxy, overrideTarget, ClientDescriptor);
            byte[] noHost = Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\n\r\n");
            CopyToField(connection, "_clientRead", noHost);
            var head = H1FlatWireRelay.TryScanRequestHead(noHost);
            Assert.AreEqual("override.example",
                InvokePrivate(connection, "ResolveOriginTlsHost", head, noHost.Length));
        }

        var (badOverrideProxy, badOverrideTarget) = CreateTarget(originTls: true,
            hostOverride: "bad host"u8.ToArray());
        using (badOverrideProxy)
        {
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, badOverrideProxy, badOverrideTarget, ClientDescriptor);
            byte[] noHost = Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\n\r\n");
            CopyToField(connection, "_clientRead", noHost);
            var head = H1FlatWireRelay.TryScanRequestHead(noHost);
            Assert.AreEqual("bad host",
                InvokePrivate(connection, "ResolveOriginTlsHost", head, noHost.Length));
        }
    }

    [TestMethod]
    public void StartOriginTlsDial_WhenPendingOrHostMissing_ReturnsExpectedOutcome()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);

            SetField(connection, "_originHandshakePending", true);
            Assert.AreEqual("Pending", InvokePrivate(connection, "StartOriginTlsDial", "example.com")!.ToString());
            Assert.AreEqual("Pending",
                InvokePrivate(connection, "TryDialOriginNow", new object?[] { null })!.ToString());

            SetField(connection, "_originHandshakePending", false);
            Assert.AreEqual("Failed",
                InvokePrivate(connection, "StartOriginTlsDial", new object?[] { null })!.ToString());
            Assert.AreEqual("Failed", InvokePrivate(connection, "StartOriginTlsDial", string.Empty)!.ToString());
        }
    }

    [TestMethod]
    public void TryDialOriginNow_CleartextRegisterReadFailure_ReturnsFailed()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: false);
        using (proxy)
        {
            var kernel = new OriginTlsKernel { FailRegisterReadForOrigin = true };
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            Assert.AreEqual("Failed",
                InvokePrivate(connection, "TryDialOriginNow", new object?[] { null })!.ToString(),
                "a failed origin registration reports the dial as failed");
            Assert.AreEqual(1, kernel.CloseCount, "the failed origin descriptor is closed");
        }
    }

    [TestMethod]
    public void AttachOriginTls_ClientClosed_DisposesKeysAndClosesOrigin()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var (originRead, originWrite, _, _, _) = CreateKeys();
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            SetField(connection, "_client", -1);

            connection.AttachOriginTls(OriginDescriptor, OriginHandoff(originRead, originWrite));
            Assert.AreEqual(1, kernel.CloseCount, "the origin descriptor is closed when the client is gone");
            Assert.ThrowsExactly<ObjectDisposedException>(() =>
                originRead.Protect(23, "x"u8.ToArray(), new byte[64]),
                "the origin keys are disposed when the client is gone");
        }
    }

    [TestMethod]
    public void AttachOriginTls_LargeCiphertextAndPlaintext_CopiesBuffers()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            var (originRead, originWrite, _, _, _) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            using (originRead)
            using (originWrite)
            {
                byte[] largeCipher = new byte[InboundBufferPool.BufferLength + 1024];
                byte[] plain = Encoding.ASCII.GetBytes(OkResponse);
                var kernel = new OriginTlsKernel();
                byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead, clientWrite, clientCiphertext));
                connection.AttachOriginTls(OriginDescriptor,
                    OriginHandoff(originRead, originWrite, largeCipher, plain));
                Assert.AreEqual(OriginDescriptor, connection.Origin,
                    "a large origin ciphertext tail is copied into a dedicated buffer");
            }
        }
    }

    [TestMethod]
    public void AttachOriginTls_CleartextClient_ReadsClientRequest()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var (originRead, originWrite, _, _, _) = CreateKeys();
            using (originRead)
            using (originWrite)
            {
                var kernel = new OriginTlsKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
                kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes(WebSocketRequest));
                connection.AttachOriginTls(OriginDescriptor, OriginHandoff(originRead, originWrite));
                Assert.AreEqual(1, kernel.SentToOrigin.Count,
                    "a cleartext client request is consumed after the origin TLS handoff");
            }
        }
    }

    [TestMethod]
    public void AttachOriginTls_RegisterReadFailure_Drops()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            var (originRead, originWrite, _, _, _) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            using (originRead)
            using (originWrite)
            {
            var kernel = new OriginTlsKernel { FailRegisterReadForOrigin = true };
                byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead, clientWrite, clientCiphertext));
                connection.AttachOriginTls(OriginDescriptor, OriginHandoff(originRead, originWrite));
                Assert.AreEqual(1, kernel.DetachCount, "a failed origin registration drops the pair");
            }
        }
    }

    [TestMethod]
    public void OnOriginTlsDialFailed_HandsOffOrReturnsWhenClientClosed()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            {
                var kernel = new OriginTlsKernel();
                byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead, clientWrite, clientCiphertext));
                connection.OnOriginTlsDialFailed();
                Assert.AreEqual(1, kernel.DetachCount, "a failed origin dial hands the client off");
            }

            var (clientRead2, clientWrite2, clientSender2, _, _) = CreateKeys();
            using (clientRead2)
            using (clientWrite2)
            using (clientSender2)
            {
                var kernel = new OriginTlsKernel();
                byte[] clientCiphertext = ProtectRecords(clientSender2, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead2, clientWrite2, clientCiphertext));
                SetField(connection, "_client", -1);
                connection.OnOriginTlsDialFailed();
                Assert.AreEqual(0, kernel.DetachCount, "a failed dial with no client does nothing");
            }
        }
    }

    [TestMethod]
    public void ReadClientTls_WhenOriginHandshakePending_ReturnsWithoutDial()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            {
                var kernel = new OriginTlsKernel();
                byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead, clientWrite, clientCiphertext));
                SetField(connection, "_originHandshakePending", true);
                InvokePrivate(connection, "ReadClientTls");
                Assert.AreEqual(0, kernel.SentToOrigin.Count,
                    "a pending origin handshake parks the client read");
            }
        }
    }

        [TestMethod]
    public void ReadClientTls_OriginDialPending_ReturnsAndParks()
    {
        RequireInlineHost();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var (proxy, target) = CreateTarget(originTls: true, forwardPort: port);
        using (proxy)
        {
            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            {
                var kernel = new OriginTlsKernel();
                byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead, clientWrite, clientCiphertext));
                InvokePrivate(connection, "ReadClientTls");

                Assert.IsTrue(connection.Origin >= 0, "the on-shard connect owns the origin descriptor");
                Assert.IsFalse(kernel.OriginOffer.Task.IsCompleted,
                    "the origin connect stays on the shard and never offers an off-shard handoff");
                Assert.IsTrue(H1InlineCounters.OriginHandshakes > 0,
                    "the shard state machine is waiting on origin readiness");
                connection.Close();
            }
        }
    }
        [TestMethod]
    public void ReadClient_OriginDialPending_ReturnsAndParks()
    {
        RequireInlineHost();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var (proxy, target) = CreateTarget(originTls: true, forwardPort: port);
        using (proxy)
        {
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            kernel.EnqueueRecv(ClientDescriptor, Encoding.ASCII.GetBytes(WebSocketRequest));
            Assert.IsTrue(connection.Register());
            connection.OnEvent(ClientDescriptor, H1InlineReady.Read);

            Assert.IsTrue(connection.Origin >= 0, "the on-shard connect owns the origin descriptor");
            Assert.IsFalse(kernel.OriginOffer.Task.IsCompleted,
                "the origin connect stays on the shard and never offers an off-shard handoff");
            connection.Close();
        }
    }
    [TestMethod]
    public async Task DialOriginTlsForInlineAsync_Success_OffersDetachedOriginTls()
    {
        RequireInlineHost();
        using var cert = CreateOriginCert();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var ssl = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                });
                var buffer = new byte[1];
                _ = await ssl.ReadAsync(buffer);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException
                                           or SocketException)
            {
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
            proxy.ServerCertificateValidationCallback += (_, args) =>
            {
                args.IsValid = true;
                return Task.CompletedTask;
            };
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
                ForwardCleartext = false,
            };
            var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
            var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, port, lane);
            var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => -1);
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            await proxy.DialOriginTlsForInlineAsync(connection, kernel, "127.0.0.1", port, endpoint, cts);

            var offer = await kernel.OriginOffer.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(offer.Origin >= 0, "the successful dial offers the origin descriptor");
            Assert.IsNotNull(offer.Handoff, "the successful dial offers detached origin TLS keys");
            offer.Handoff!.DisposeKeys();
            LinuxEpollNative.Close(offer.Origin);
        }
        finally
        {
            listener.Stop();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestMethod]
    public async Task DialOriginTlsForInlineAsync_OfferDeclined_DisposesKeysAndClosesOrigin()
    {
        RequireInlineHost();
        using var cert = CreateOriginCert();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var ssl = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                });
                var buffer = new byte[1];
                _ = await ssl.ReadAsync(buffer);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException
                                           or SocketException)
            {
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
            proxy.ServerCertificateValidationCallback += (_, args) =>
            {
                args.IsValid = true;
                return Task.CompletedTask;
            };
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
                ForwardCleartext = false,
            };
            var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
            var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, port, lane);
            var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => -1);
            var kernel = new OriginTlsKernel { OfferOriginTlsResult = false };
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            await proxy.DialOriginTlsForInlineAsync(connection, kernel, "127.0.0.1", port, endpoint, cts);

            var offer = await kernel.OriginOffer.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(offer.Origin >= 0, "the dial still offers the origin descriptor");
            Assert.IsNotNull(offer.Handoff, "the dial still offers the handoff");
        }
        finally
        {
            listener.Stop();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // ---- Handoff and reactor origin intake ---------------------------------

    [TestMethod]
    public void H1InlineOriginTlsHandoff_DisposeKeys_DisposesProtectors()
    {
        var (read, write, _, _, _) = CreateKeys();
        var handoff = new H1InlineOriginTlsHandoff(
            new TlsTrafficKeys(read, write, false, TlsAeadSuite.Aes128Gcm),
            Array.Empty<byte>(), Array.Empty<byte>(), SslProtocols.Tls13, TlsCipherSuite.TLS_AES_128_GCM_SHA256);
        handoff.DisposeKeys();
        Assert.ThrowsExactly<ObjectDisposedException>(() => read.Protect(23, "x"u8.ToArray(), new byte[64]));
        Assert.ThrowsExactly<ObjectDisposedException>(() => write.Protect(23, "x"u8.ToArray(), new byte[64]));
    }

    [TestMethod]
    public void H1InlineOriginTlsIntake_ExposesItsFields()
    {
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            var (read, write, _, _, _) = CreateKeys();
            var handoff = OriginHandoff(read, write);
            var intake = new H1InlineOriginTlsIntake(connection, OriginDescriptor, handoff);
            Assert.AreSame(connection, intake.Connection);
            Assert.AreEqual(OriginDescriptor, intake.Origin);
            Assert.AreSame(handoff, intake.Handoff);
            handoff.DisposeKeys();
        }
    }

    [TestMethod]
    public void H1InlineReactor_OfferOriginTls_WithoutWake_ReturnsFalse()
    {
        RequireLinux();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var reactor = CreateUnstartedReactor(proxy, target, createWake: false);
            object shard = GetShard(reactor);
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            var offer = shard.GetType().GetMethod("OfferOriginTls",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            Assert.IsFalse((bool)offer.Invoke(shard, [connection, -1, null])!,
                "a shard without a wake event refuses the origin intake");
        }
    }

    [TestMethod]
    public void H1InlineReactor_OfferOriginTls_WithWake_EnqueuesAndCloseResourcesDrains()
    {
        RequireLinux();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var reactor = CreateUnstartedReactor(proxy, target, createWake: true);
            object shard = GetShard(reactor);
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            var (read, write, _, _, _) = CreateKeys();
            var handoff = OriginHandoff(read, write);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var accepted = listener.AcceptTcpClient();
            int originFd = H1InlineNative.Dup((int)accepted.Client.Handle);
            Assert.IsTrue(originFd > 0, $"Dup returned {originFd}");
            var offer = shard.GetType().GetMethod("OfferOriginTls",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            Assert.IsTrue((bool)offer.Invoke(shard, [connection, originFd, handoff])!,
                "a shard with a wake event accepts the origin intake");

            CloseReactor(reactor);
            Assert.ThrowsExactly<ObjectDisposedException>(() => read.Protect(23, "x"u8.ToArray(), new byte[64]),
                "a stranded origin intake disposes its keys on shutdown");
        }
    }

    [TestMethod]
    public void H1InlineReactor_DrainOriginIntake_DispatchesFailureAndSuccess()
    {
        RequireLinux();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var reactor = CreateUnstartedReactor(proxy, target, createWake: true);
            object shard = GetShard(reactor);
            var drain = shard.GetType().GetMethod("DrainOriginIntake",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            var (clientRead, clientWrite, clientSender, _, _) = CreateKeys();
            using (clientRead)
            using (clientWrite)
            using (clientSender)
            {
                var kernel = new OriginTlsKernel();
                byte[] clientCiphertext = ProtectRecords(clientSender, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
                var failed = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead, clientWrite, clientCiphertext));
                SetField(failed, "_client", -1);
                EnqueueOriginIntake(shard, new H1InlineOriginTlsIntake(failed, -1, null));
                drain.Invoke(shard, null);
                Assert.AreEqual(0, kernel.DetachCount, "a null origin handoff with no client does nothing");
            }

            var (clientRead2, clientWrite2, clientSender2, _, _) = CreateKeys();
            var (originRead, originWrite, _, _, _) = CreateKeys();
            using (clientRead2)
            using (clientWrite2)
            using (clientSender2)
            using (originRead)
            using (originWrite)
            {
                var kernel = new OriginTlsKernel();
                byte[] clientCiphertext = ProtectRecords(clientSender2, 23, Encoding.ASCII.GetBytes(WebSocketRequest));
                var attached = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(clientRead2, clientWrite2, clientCiphertext));
                EnqueueOriginIntake(shard, new H1InlineOriginTlsIntake(attached, OriginDescriptor,
                    OriginHandoff(originRead, originWrite)));
                drain.Invoke(shard, null);
                Assert.AreEqual(OriginDescriptor, attached.Origin,
                    "a non-null origin handoff attaches the origin descriptor");
            }

            CloseReactor(reactor);
        }
    }

    [TestMethod]
    public void LinuxEpollKernel_OfferOriginTls_DelegatesToShard()
    {
        RequireLinux();
        var (proxy, target) = CreateTarget(originTls: true);
        using (proxy)
        {
            var reactor = CreateUnstartedReactor(proxy, target, createWake: false);
            object shard = GetShard(reactor);
            var kernel = new LinuxEpollKernel((H1InlineReactor.Shard)shard);
            var connection = new H1InlineConnection(new OriginTlsKernel(), proxy, target, ClientDescriptor);
            Assert.IsFalse(kernel.OfferOriginTls(connection, -1, null),
                "the epoll kernel delegates the origin offer to its shard");
        }
    }

    [TestMethod]
    public void IsOriginTlsInlineEligible_CoversAllConditions()
    {
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var eligible = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        Assert.IsTrue(proxy.IsOriginTlsInlineEligible(eligible));

        // h1c-h1tls: cleartext client, TLS origin. Only the origin leg needs the managed stack.
        var cleartextClient = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        Assert.IsTrue(proxy.IsOriginTlsInlineEligible(cleartextClient),
            "a cleartext-client re-encrypting listener runs its origin leg on the managed stack");

        var cleartext = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = true,
        };
        Assert.IsFalse(proxy.IsOriginTlsInlineEligible(cleartext));

        var noDecrypt = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        using var platform = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = false };
        Assert.IsFalse(platform.IsOriginTlsInlineEligible(noDecrypt),
            "the origin TLS leg requires the managed stack to detach its keys");
        Assert.IsFalse(platform.IsOriginTlsInlineEligible(eligible));

        using var h2 = new ProxyServer(false, false, false) { EnableHttp2 = true, UseManagedTlsStack = true };
        Assert.IsTrue(h2.IsOriginTlsInlineEligible(eligible),
            "the inline origin-TLS dial pins HTTP/1.1 ALPN, so a server-level HTTP/2 preference does not block it");

        var sslAuth = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        sslAuth.BeforeSslAuthenticate += static (_, _) => Task.CompletedTask;
        Assert.IsFalse(proxy.IsOriginTlsInlineEligible(sslAuth));

        var httpAuth = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        httpAuth.BeforeHttpAuthenticate += static (_, _) => Task.CompletedTask;
        Assert.IsFalse(proxy.IsOriginTlsInlineEligible(httpAuth));
    }

    [TestMethod]
    public void IsEligible_AdmitsBothReencryptingArmsAndRejectsDisabledManagedTlsOrBlockingFeatures()
    {
        RequireInlineHost();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = true, UseManagedTlsStack = true };

        var h1cH1tls = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(proxy, h1cH1tls, out var host, out var port, out var lane,
                out var originTls),
            "h1c-h1tls is admitted with managed TLS and no blocking feature");
        Assert.AreEqual("127.0.0.1", host);
        Assert.AreEqual(443, port);
        Assert.IsTrue(originTls);
        Assert.IsTrue(lane.OriginHttps);

        var h1tlsH1tls = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(proxy, h1tlsH1tls, out _, out _, out _, out var dualTls),
            "h1tls-h1tls is admitted with managed TLS on both legs");
        Assert.IsTrue(dualTls);

        using var platform = new ProxyServer(false, false, false) { EnableHttp2 = true, UseManagedTlsStack = false };
        Assert.IsFalse(H1InlineEndpoint.IsEligible(platform, h1cH1tls, out _, out _, out _),
            "managed TLS disabled: h1c-h1tls is rejected");
        Assert.IsFalse(H1InlineEndpoint.IsEligible(platform, h1tlsH1tls, out _, out _, out _),
            "managed TLS disabled: h1tls-h1tls is rejected");

        proxy.BeforeRequest += static (_, _) => Task.CompletedTask;
        Assert.IsFalse(H1InlineEndpoint.IsEligible(proxy, h1cH1tls, out _, out _, out _),
            "a blocking server feature keeps the session path");
        Assert.IsFalse(H1InlineEndpoint.IsEligible(proxy, h1tlsH1tls, out _, out _, out _));
    }

    [TestMethod]
    public void TryHandOffManagedTlsToInline_ReencryptingIneligibleListener_ReturnsFalse()
    {
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = true, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        Assert.IsFalse(proxy.TryHandOffManagedTlsToInline(endpoint, null!, null!, out var fallback));
        Assert.IsNull(fallback);
    }

    [TestMethod]
    public void IsEligible_UpstreamAuthProxyAndDefaultPort_CoverFallbacks()
    {
        RequireInlineHost();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        proxy.UpStreamHttpProxy = new ExternalProxy("127.0.0.1", 8080, "user", "pass");
        var cleartext = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsFalse(H1InlineEndpoint.IsEligible(proxy, cleartext, out _, out _, out _),
            "a cleartext leg behind an authenticating upstream proxy keeps the session path");

        using var plain = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var noPort = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardCleartext = true,
        };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(plain, noPort, out _, out var port, out _));
        Assert.AreEqual(80, port, "a cleartext listener with no forward port defaults to 80");

        var reencryptNoPort = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardCleartext = false,
        };
        Assert.IsTrue(H1InlineEndpoint.IsEligible(plain, reencryptNoPort, out _, out var tlsPort, out _));
        Assert.AreEqual(443, tlsPort, "a re-encrypting listener with no forward port defaults to 443");
    }

    // ---- Helpers -----------------------------------------------------------

    private static H1InlineReactor CreateUnstartedReactor(ProxyServer proxy, H1InlineRelayTarget target,
        bool createWake)
    {
        var endpoint = new H1InlineEndpoint(proxy,
            new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 443,
                ForwardCleartext = false,
            }, IPAddress.Loopback, 443, target.Lane);
        var ctor = typeof(H1InlineReactor).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            [typeof(ProxyServer), typeof(H1InlineEndpoint), typeof(int)],
            null)!;
        var reactor = (H1InlineReactor)ctor.Invoke([proxy, endpoint, 1]);
        if (createWake)
        {
            object shard = GetShard(reactor);
            var create = shard.GetType().GetMethod("TryCreateHandoffOnly",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            Assert.IsTrue((bool)create.Invoke(shard, null)!);
        }

        return reactor;
    }

    private static object GetShard(H1InlineReactor reactor)
    {
        var shards = (Array)typeof(H1InlineReactor)
            .GetField("_shards", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reactor)!;
        return shards.GetValue(0)!;
    }

    private static void CloseReactor(H1InlineReactor reactor)
    {
        object shard = GetShard(reactor);
        shard.GetType().GetMethod("CloseResources", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .Invoke(shard, null);
    }

    private static void EnqueueOriginIntake(object shard, H1InlineOriginTlsIntake intake)
    {
        object queue = shard.GetType().GetField("_originIntake", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(shard)!;
        queue.GetType().GetMethod("Enqueue")!.Invoke(queue, [intake]);
    }

    private static X509Certificate2 CreateOriginCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        var pfx = created.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    }

    [TestMethod]
    public void OriginTlsClient_PlaceholderDisposeAsync_CompletesSynchronously()
    {
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = true;
            return Task.CompletedTask;
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        using var client = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
        Assert.IsNotNull(client);
        var placeholder = typeof(H1InlineOriginTlsClient)
            .GetField("_placeholder", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(client) as Stream;
        Assert.IsNotNull(placeholder, "a validation callback builds the placeholder session stream");
        var dispose = placeholder!.DisposeAsync();
        Assert.IsTrue(dispose.IsCompletedSuccessfully,
            "placeholder dispose must complete synchronously without blocking the shard");
    }

    [TestMethod]
    public void OriginTlsClient_NonBlockingHandshake_SucceedsOnLoopback()
    {
        RequireInlineHost();
        using var cert = CreateOriginCert();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                // The managed origin server keeps TLS 1.3 available on macOS, where the platform stream
                // negotiates only TLS 1.2.
                await using var ssl = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                });
                var buffer = new byte[1];
                _ = await ssl.ReadAsync(buffer);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException
                                           or SocketException)
            {
            }
        });

        int fd = -1;
        try
        {
            using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
            proxy.ServerCertificateValidationCallback += (_, args) =>
            {
                args.IsValid = true;
                return Task.CompletedTask;
            };
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
                ForwardCleartext = false,
            };
            Assert.IsTrue(H1InlineOriginConnect.TryStart(endpoint, out fd, out var connected));
            using var client = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
            Assert.IsNotNull(client, "the managed client handshake is prepared without a thread hop");
            var input = new byte[65536];
            var deadline = Environment.TickCount64 + 10000;
            var poll = new H1InlineNative.PollFd { Fd = fd, Events = H1InlineNative.PollOut };
            while (!connected && Environment.TickCount64 < deadline)
            {
                Assert.IsTrue(H1InlineNative.Poll(ref poll, 1, 1000) > 0, "connect readiness arrives");
                Assert.AreEqual(0, H1InlineOriginConnect.GetSocketError(fd), "the loopback connect completed cleanly");
                connected = true;
            }

            Assert.IsTrue(connected, "the non-blocking connect completed");
            var complete = false;
            while (!complete && Environment.TickCount64 < deadline)
            {
                while (true)
                {
                    var read = H1InlineLibcIo.Recv(fd, input, 0);
                    if (read.Count > 0)
                    {
                        client!.AppendInput(input.AsSpan(0, (int)read.Count));
                        continue;
                    }

                    if (read.Count < 0 && H1InlineErrors.IsRetry(read.Error))
                    {
                        break;
                    }

                    if (read.Count == 0)
                    {
                        break;
                    }

                    Assert.Fail($"origin recv failed with errno {read.Error}");
                }

                complete = client!.Advance();
                while (client.HasPendingOutput)
                {
                    var pending = client.PendingOutput;
                    var sent = H1InlineLibcIo.Send(fd, pending, 0);
                    if (sent.Count > 0)
                    {
                        client.ConsumeOutput((int)sent.Count);
                        continue;
                    }

                    Assert.IsTrue(sent.Count < 0 && H1InlineErrors.IsRetry(sent.Error),
                        $"origin send failed with errno {sent.Error} and no bytes sent");
                    break;
                }

                if (complete)
                {
                    break;
                }

                poll = new H1InlineNative.PollFd
                {
                    Fd = fd,
                    Events = (short)(client.HasPendingOutput ? H1InlineNative.PollOut : 1),
                };
                _ = H1InlineNative.Poll(ref poll, 1, 1000);
            }

            Assert.IsTrue(complete, "the non-blocking managed origin TLS handshake completed");
            Assert.AreEqual(SslProtocols.Tls13, client!.NegotiatedProtocol);
            Assert.AreEqual(SslApplicationProtocol.Http11, client.NegotiatedApplicationProtocol);
            var detach = client.TryDetach();
            Assert.IsNotNull(detach, "the completed handshake detaches its traffic keys");
            detach!.Keys.Read?.Dispose();
            detach.Keys.Write?.Dispose();
            detach.Dispose();
        }
        finally
        {
            if (fd >= 0)
            {
                if (OperatingSystem.IsMacOS())
                {
                    MacKqueueInterop.Close(fd);
                }
                else
                {
                    LinuxEpollNative.Close(fd);
                }
            }

            listener.Stop();
            serverTask.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
    }
    [TestMethod]
    public void HandshakeTransport_CoversBuffersBoundsAndDisposal()
    {
        using var transport = new H1InlineHandshakeTransport();
        Assert.IsTrue(transport.CanRead);
        Assert.IsTrue(transport.CanWrite);
        Assert.IsFalse(transport.CanSeek);
        Assert.ThrowsExactly<NotSupportedException>(() => _ = transport.Length);
        Assert.ThrowsExactly<NotSupportedException>(() => _ = transport.Position);
        Assert.ThrowsExactly<NotSupportedException>(() => transport.Position = 0);
        Assert.ThrowsExactly<NotSupportedException>(() => transport.Seek(0, SeekOrigin.Begin));
        Assert.ThrowsExactly<NotSupportedException>(() => transport.SetLength(0));
        transport.Flush();
        transport.AppendInput(ReadOnlySpan<byte>.Empty);
        transport.Write(ReadOnlySpan<byte>.Empty);
        Assert.ThrowsExactly<EndOfStreamException>(() => transport.Read(new byte[1], 0, 1));

        transport.AppendInput(new byte[40000]);
        Assert.IsTrue(transport.TryReadHandshakeInput(new byte[30000], out int first));
        Assert.AreEqual(30000, first);
        transport.AppendInput(new byte[30000]);
        Assert.IsTrue(transport.TryReadHandshakeInput(new byte[8], out int chunk));
        Assert.AreEqual(8, chunk);
        Assert.ThrowsExactly<InvalidOperationException>(() => transport.AppendInput(new byte[65536]));
        Assert.IsTrue(transport.TryReadHandshakeInput(new byte[65536], out _));
        Assert.ThrowsExactly<InvalidOperationException>(() => transport.AppendInput(new byte[65537]));

        var buffer = new byte[8];
        transport.AppendInput("abc"u8);
        Assert.AreEqual(3, transport.Read(buffer, 0, buffer.Length));
        Assert.ThrowsExactly<EndOfStreamException>(() => transport.Read(buffer, 0, buffer.Length));

        transport.Write(new byte[3000], 0, 3000);
        Assert.IsTrue(transport.HasPendingOutput);
        transport.ConsumeOutput(1000);
        transport.Write(new byte[2000], 0, 2000);
        transport.Write(new byte[5000], 0, 5000);
        Assert.IsTrue(transport.PendingOutput.Length > 4096,
            "the output buffer grows past its initial size");
        Assert.ThrowsExactly<InvalidOperationException>(() => transport.Write(new byte[60000], 0, 60000));
        transport.ConsumeOutput(transport.PendingOutput.Length);
        Assert.IsFalse(transport.HasPendingOutput);
        transport.Dispose();
        transport.Dispose();
    }

    [TestMethod]
    public void StartOriginTlsDial_InvalidHostAndRegisterFailure_CoverFailurePaths()
    {
        RequireInlineHost();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var (proxy, target) = CreateTarget(originTls: true, forwardPort: port);
        using (proxy)
        {
            target.EndPoint.ForwardHost = "localhost";
            var connection = new H1InlineConnection(new OriginTlsKernel(), proxy, target, ClientDescriptor);
            Assert.AreEqual("Failed",
                InvokePrivate(connection, "StartOriginTlsDial", "127.0.0.1")!.ToString(),
                "a non-IPv4 forward host cannot start the non-blocking connect");

            target.EndPoint.ForwardHost = "127.0.0.1";
            var kernel = new OriginTlsKernel { FailRegisterReadForAny = true };
            var failed = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            Assert.AreEqual("Failed",
                InvokePrivate(failed, "StartOriginTlsDial", "127.0.0.1")!.ToString(),
                "a failed origin registration fails the dial");
            Assert.AreEqual(-1, failed.Origin, "the unregistered origin descriptor is cleared");

            var closed = new H1InlineConnection(new OriginTlsKernel(), proxy, target, ClientDescriptor);
            InvokePrivate(closed, "CloseUnregisteredOrigin", -1);
        }
    }

    [TestMethod]
    public void OriginTlsHandshake_ClientNullAndDeadline_CoversFailurePaths()
    {
        RequireInlineHost();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
        var target = new H1InlineRelayTarget(lane, endpoint, static () => -1);
        var kernel = new OriginTlsKernel();
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
        InvokePrivate(connection, "OnOriginTlsHandshakeEvent", H1InlineReady.Read);
        InvokePrivate(connection, "CheckOriginHandshakeDeadline");
        using var client = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
        Assert.IsNotNull(client);
        SetField(connection, "_originTlsClient", client);
        SetField(connection, "_client", -1);
        SetField(connection, "_origin", OriginDescriptor);
        SetField(connection, "_originHandshakePending", true);
        SetField(connection, "_originHandshakeDeadline", 1L);
        InvokePrivate(connection, "CheckOriginHandshakeDeadline");

        Assert.AreEqual(-1, connection.Origin, "the deadline failure clears the origin descriptor");
        Assert.IsTrue(kernel.DetachCount >= 1, "the failed handshake hands the client off");
        Assert.AreEqual(1, kernel.CloseCount, "the failed origin descriptor is closed");
    }

    [TestMethod]
    public void OriginTlsHandshake_EventAndAdvanceCoverConnectReadAndSendOutcomes()
    {
        RequireInlineHost();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
        var target = new H1InlineRelayTarget(lane, endpoint, static () => -1);

        var connectKernel = new OriginTlsKernel { WriteInterestIsOneShotValue = true };
        var connectConnection = new H1InlineConnection(connectKernel, proxy, target, ClientDescriptor);
        using var connectClient = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
        Assert.IsNotNull(connectClient);
        SetField(connectConnection, "_origin", 999999);
        SetField(connectConnection, "_client", -1);
        SetField(connectConnection, "_originTlsClient", connectClient);
        SetField(connectConnection, "_originHandshakePending", true);
        SetField(connectConnection, "_originConnectPending", true);
        InvokePrivate(connectConnection, "OnOriginTlsHandshakeEvent", H1InlineReady.Write);
        Assert.AreEqual(-1, connectConnection.Origin, "an invalid origin descriptor fails the pending connect");

        var readKernel = new OriginTlsKernel { WriteInterestIsOneShotValue = true };
        var readConnection = new H1InlineConnection(readKernel, proxy, target, ClientDescriptor);
        using var readClient = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
        Assert.IsNotNull(readClient);
        SetField(readConnection, "_origin", OriginDescriptor);
        SetField(readConnection, "_client", -1);
        SetField(readConnection, "_originTlsClient", readClient);
        SetField(readConnection, "_originHandshakePending", true);
        SetField(readConnection, "_originConnectPending", false);
        readKernel.EnqueueRecv(OriginDescriptor, new byte[] { 1, 2, 3 });
        readKernel.EnqueueRecvError(OriginDescriptor, H1InlineErrors.LinuxAgain);
        readConnection.OnEvent(OriginDescriptor, H1InlineReady.Read | H1InlineReady.Write);
        Assert.AreEqual(OriginDescriptor, readConnection.Origin, "the read event keeps the origin registered");
        readConnection.OnEvent(OriginDescriptor, H1InlineReady.Read);
        Assert.AreEqual(-1, readConnection.Origin, "an EOF during the origin handshake fails the dial");

        var retryKernel = new OriginTlsKernel();
        var retryConnection = new H1InlineConnection(retryKernel, proxy, target, ClientDescriptor);
        using var retryClient = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
        Assert.IsNotNull(retryClient);
        SetField(retryConnection, "_origin", OriginDescriptor);
        SetField(retryConnection, "_client", -1);
        SetField(retryConnection, "_originTlsClient", retryClient);
        SetField(retryConnection, "_originConnectPending", false);
        retryKernel.EnqueueSendError(OriginDescriptor, H1InlineErrors.LinuxAgain);
        retryKernel.EnqueueSendPartial(OriginDescriptor, 4);
        Assert.AreEqual(true, InvokePrivate(retryConnection, "AdvanceOriginTlsHandshake"));
        Assert.IsTrue(retryClient.HasPendingOutput, "the retry keeps the handshake output queued");
        Assert.AreEqual(true, InvokePrivate(retryConnection, "AdvanceOriginTlsHandshake"));
        Assert.IsFalse(retryClient.HasPendingOutput, "the partial and complete sends drain the output");

        var fatalKernel = new OriginTlsKernel();
        var fatalConnection = new H1InlineConnection(fatalKernel, proxy, target, ClientDescriptor);
        using var fatalClient = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
        Assert.IsNotNull(fatalClient);
        SetField(fatalConnection, "_origin", OriginDescriptor);
        SetField(fatalConnection, "_client", -1);
        SetField(fatalConnection, "_originTlsClient", fatalClient);
        SetField(fatalConnection, "_originHandshakePending", true);
        SetField(fatalConnection, "_originConnectPending", false);
        fatalKernel.EnqueueSendError(OriginDescriptor, LinuxEpollNative.EPipe);
        Assert.AreEqual(false, InvokePrivate(fatalConnection, "AdvanceOriginTlsHandshake"));
        Assert.AreEqual(-1, fatalConnection.Origin, "a fatal handshake send fails the handshake");

        var disposedKernel = new OriginTlsKernel();
        var disposedConnection = new H1InlineConnection(disposedKernel, proxy, target, ClientDescriptor);
        var disposedClient = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
        Assert.IsNotNull(disposedClient);
        disposedClient!.Dispose();
        SetField(disposedConnection, "_origin", OriginDescriptor);
        SetField(disposedConnection, "_client", -1);
        SetField(disposedConnection, "_originTlsClient", disposedClient);
        SetField(disposedConnection, "_originHandshakePending", true);
        SetField(disposedConnection, "_originConnectPending", false);
        InvokePrivate(disposedConnection, "OnOriginTlsHandshakeEvent", H1InlineReady.Write);
        Assert.AreEqual(-1, disposedConnection.Origin, "an advance on a disposed handshake fails the dial");

        using var liveListener = new TcpListener(IPAddress.Loopback, 0);
        liveListener.Start();
        int livePort = ((IPEndPoint)liveListener.LocalEndpoint).Port;
        var liveEndpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = livePort,
            ForwardCleartext = false,
        };
        var liveTarget = new H1InlineRelayTarget(lane, liveEndpoint, static () => -1);
        var liveKernel = new OriginTlsKernel();
        var liveConnection = new H1InlineConnection(liveKernel, proxy, liveTarget, ClientDescriptor);
        using var liveClient = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", liveEndpoint);
        Assert.IsNotNull(liveClient);
        Assert.IsTrue(H1InlineOriginConnect.TryStart(liveEndpoint, out int liveFd, out _));
        try
        {
            SetField(liveConnection, "_origin", liveFd);
            SetField(liveConnection, "_client", -1);
            SetField(liveConnection, "_originTlsClient", liveClient);
            SetField(liveConnection, "_originHandshakePending", true);
            SetField(liveConnection, "_originConnectPending", true);
            liveConnection.OnEvent(liveFd, H1InlineReady.Write);
            Assert.AreEqual(liveFd, liveConnection.Origin, "the connect completion keeps the origin registered");
        }
        finally
        {
            if (OperatingSystem.IsMacOS())
            {
                MacKqueueInterop.Close(liveFd);
            }
            else
            {
                LinuxEpollNative.Close(liveFd);
            }
        }
    }

    [TestMethod]
    public void OriginTlsHandshake_DirectHelpersCoverGuardsAndInstall()
    {
        RequireInlineHost();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
        var target = new H1InlineRelayTarget(lane, endpoint, static () => -1);
        var kernel = new OriginTlsKernel();
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
        Assert.AreEqual(false, InvokePrivate(connection, "FlushOriginHandshakeOutput"));
        InvokePrivate(connection, "UpdateOriginHandshakeInterest");
        Assert.AreEqual(false, InvokePrivate(connection, "AdvanceOriginTlsHandshake"));

        using var client = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
        Assert.IsNotNull(client);
        SetField(connection, "_origin", 999999);
        SetField(connection, "_client", -1);
        SetField(connection, "_originTlsClient", client);
        SetField(connection, "_originHandshakePending", true);
        SetField(connection, "_originConnectPending", true);
        Assert.AreEqual(false, InvokePrivate(connection, "AdvanceOriginTlsHandshake"),
            "an invalid pending connect fails the handshake");
        Assert.AreEqual(-1, connection.Origin);

        proxy.ConnectTimeOutSeconds = int.MaxValue;
        var armConnection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
        SetField(armConnection, "_client", -1);
        InvokePrivate(armConnection, "ArmOriginHandshakeDeadline");
        Assert.IsTrue(GetField<long>(armConnection, "_originHandshakeDeadline") > 0,
            "the clamped deadline is armed");
        InvokePrivate(armConnection, "ReleaseOriginTlsClient");
        proxy.ConnectTimeOutSeconds = 20;

        var (originRead, originWrite, _, _, _) = CreateKeys();
        var installKernel = new OriginTlsKernel();
        var installConnection = new H1InlineConnection(installKernel, proxy, target, ClientDescriptor);
        SetField(installConnection, "_client", -1);
        byte[] largeCipher = new byte[InboundBufferPool.BufferLength + 1024];
        byte[] plain = Encoding.ASCII.GetBytes(OkResponse);
        var handoff = OriginHandoff(originRead, originWrite, largeCipher, plain);
        InvokePrivate(installConnection, "InstallOriginTlsState", handoff);
        Assert.AreEqual(largeCipher.Length, GetField<byte[]>(installConnection, "_originCipher").Length,
            "a large ciphertext tail is installed");
        InvokePrivate(installConnection, "DisposeOriginTls");
    }

    [TestMethod]
    public void FinalizeOriginTlsHandshake_IncompleteClient_Fails()
    {
        RequireInlineHost();
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
        var target = new H1InlineRelayTarget(lane, endpoint, static () => -1);
        var kernel = new OriginTlsKernel();
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
        using var client = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
        Assert.IsNotNull(client);
        SetField(connection, "_origin", OriginDescriptor);
        SetField(connection, "_client", -1);
        SetField(connection, "_originTlsClient", client);
        SetField(connection, "_originHandshakePending", true);
        Assert.AreEqual(false,
            InvokePrivate(connection, "FinalizeOriginTlsHandshake", client),
            "an incomplete handshake has no detached state");
        Assert.AreEqual(-1, connection.Origin, "a failed finalize closes the origin");
        Assert.AreEqual(1, kernel.CloseCount, "the origin descriptor is closed");

        var nullKernel = new OriginTlsKernel();
        var nullConnection = new H1InlineConnection(nullKernel, proxy, target, ClientDescriptor);
        SetField(nullConnection, "_origin", OriginDescriptor);
        SetField(nullConnection, "_client", -1);
        Assert.AreEqual(false,
            InvokePrivate(nullConnection, "FinalizeOriginTlsHandshake", new object?[] { null }),
            "a null handshake client fails finalize");
    }

    [TestMethod]
    public void FinalizeOriginTlsHandshake_CompletedLoopback_InstallsState()
    {
        RequireInlineHost();
        using var cert = CreateOriginCert();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var ssl = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                });
                var buffer = new byte[1];
                _ = await ssl.ReadAsync(buffer);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException
                                           or SocketException)
            {
            }
        });

        int fd = -1;
        try
        {
            using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
            proxy.ServerCertificateValidationCallback += (_, args) =>
            {
                args.IsValid = true;
                return Task.CompletedTask;
            };
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
                ForwardCleartext = false,
            };
            Assert.IsTrue(H1InlineOriginConnect.TryStart(endpoint, out fd, out var connected));
            var client = H1InlineOriginTlsClient.TryCreate(proxy, "127.0.0.1", endpoint);
            Assert.IsNotNull(client);
            var input = new byte[65536];
            var deadline = Environment.TickCount64 + 10000;
            var poll = new H1InlineNative.PollFd { Fd = fd, Events = H1InlineNative.PollOut };
            while (!connected && Environment.TickCount64 < deadline)
            {
                Assert.IsTrue(H1InlineNative.Poll(ref poll, 1, 1000) > 0, "connect readiness arrives");
                Assert.AreEqual(0, H1InlineOriginConnect.GetSocketError(fd), "the loopback connect completed cleanly");
                connected = true;
            }

            Assert.IsTrue(connected, "the non-blocking connect completed");
            var complete = false;
            while (!complete && Environment.TickCount64 < deadline)
            {
                while (true)
                {
                    var read = H1InlineLibcIo.Recv(fd, input, 0);
                    if (read.Count > 0)
                    {
                        client!.AppendInput(input.AsSpan(0, (int)read.Count));
                        continue;
                    }

                    if (read.Count < 0 && H1InlineErrors.IsRetry(read.Error))
                    {
                        break;
                    }

                    if (read.Count == 0)
                    {
                        break;
                    }

                    Assert.Fail($"origin recv failed with errno {read.Error}");
                }

                complete = client!.Advance();
                while (client.HasPendingOutput)
                {
                    var pending = client.PendingOutput;
                    var sent = H1InlineLibcIo.Send(fd, pending, 0);
                    if (sent.Count > 0)
                    {
                        client.ConsumeOutput((int)sent.Count);
                        continue;
                    }

                    Assert.IsTrue(sent.Count < 0 && H1InlineErrors.IsRetry(sent.Error),
                        $"origin send failed with errno {sent.Error} and no bytes sent");
                    break;
                }

                if (complete)
                {
                    break;
                }

                poll = new H1InlineNative.PollFd
                {
                    Fd = fd,
                    Events = (short)(client.HasPendingOutput ? H1InlineNative.PollOut : 1),
                };
                _ = H1InlineNative.Poll(ref poll, 1, 1000);
            }

            Assert.IsTrue(complete, "the non-blocking managed origin TLS handshake completed");
            var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
            var target = new H1InlineRelayTarget(lane, endpoint, static () => -1);
            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            SetField(connection, "_origin", OriginDescriptor);
            SetField(connection, "_originTlsClient", client);
            SetField(connection, "_originHandshakePending", true);
            SetField(connection, "_requestPending", true);
            Assert.AreEqual(true,
                InvokePrivate(connection, "AdvanceOriginTlsHandshake"),
                "the completed handshake installs detached origin TLS state");
            connection.Close();
        }
        finally
        {
            if (fd >= 0)
            {
                if (OperatingSystem.IsMacOS())
                {
                    MacKqueueInterop.Close(fd);
                }
                else
                {
                    LinuxEpollNative.Close(fd);
                }
            }

            listener.Stop();
            serverTask.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
    }

    private sealed class OriginTlsKernel : IH1InlineKernel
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
        internal bool LastOriginWriteWanted;
        internal bool FailRegisterReadForOrigin;
        internal bool FailRegisterReadForAny;
        internal bool OfferOriginTlsResult = true;
<<<<<<< HEAD
        internal bool ThrowOnNextOffer;
        internal int ThrownOfferDescriptor = -1;
        internal H1InlineOriginTlsHandoff? ThrownOfferHandoff;
=======
        internal bool WriteInterestIsOneShotValue;
>>>>>>> origin/perf/shard-origin-tls-inline
        internal readonly TaskCompletionSource<(int Origin, H1InlineOriginTlsHandoff? Handoff)> OriginOffer =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool WriteInterestIsOneShot => WriteInterestIsOneShotValue;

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

        public bool RegisterRead(int descriptor)
        {
            if (FailRegisterReadForAny || (descriptor == OriginDescriptor && FailRegisterReadForOrigin))
            {
                return false;
            }

            return true;
        }

        public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff)
        {
            if (ThrowOnNextOffer)
            {
                ThrowOnNextOffer = false;
                ThrownOfferDescriptor = originFd;
                ThrownOfferHandoff = handoff;
                throw new InvalidOperationException("test offer failure");
            }

            OriginOffer.TrySetResult((originFd, handoff));
            return OfferOriginTlsResult;
        }

        public void PrepareDescriptor(int descriptor)
        {
        }

        public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted)
        {
            if (descriptor == ClientDescriptor)
            {
                LastClientWriteWanted = writeWanted;
            }
            else if (descriptor == OriginDescriptor)
            {
                LastOriginWriteWanted = writeWanted;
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

    [TestMethod]
    public void H1InlineEndpoint_H2AuthenticateFlag_And_LaneStillApplies_BlockedBranches()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        server.BeforeRequest += static (_, _) => Task.CompletedTask;
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
        var h2Endpoint = new H1InlineEndpoint(server, endPoint, IPAddress.Loopback, 443, lane,
            allowH2OriginTlsAuthenticate: true);
        var plainEndpoint = new H1InlineEndpoint(server, endPoint, IPAddress.Loopback, 443, lane,
            allowH2OriginTlsAuthenticate: false);

        Assert.IsTrue(h2Endpoint.AllowH2OriginTlsAuthenticate,
            "the H2 origin-TLS flag must round-trip on the endpoint");
        Assert.IsFalse(plainEndpoint.AllowH2OriginTlsAuthenticate,
            "the plain inline endpoint must not advertise H2 origin-TLS authenticate");
        Assert.IsFalse(h2Endpoint.LaneStillApplies(),
            "a blocking feature must drop the H2 origin-TLS lane even with the flag set");
        Assert.IsFalse(plainEndpoint.LaneStillApplies(),
            "a blocking feature must drop the plain inline lane");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task DialOriginTlsForInlineAsync_FailedDialOffersNull_OnCurrentPlatform()
    {
        using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 1,
            ForwardCleartext = false,
        };
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, 1, lane);
        var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => -1);
        var kernel = new OriginTlsKernel();
        var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await proxy.DialOriginTlsForInlineAsync(connection, kernel, "127.0.0.1", 1, endpoint, cts);

        var offer = await kernel.OriginOffer.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(-1, offer.Origin, "the failed dial reports no origin descriptor");
        Assert.IsNull(offer.Handoff, "the failed dial reports no handoff");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task DialOriginTlsDetachedAsync_PlatformTlsTransport_ReturnsDefault()
    {
        using var cert = CreateOriginCert();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var ssl = new SslStream(accepted.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                });
                var buffer = new byte[1];
                _ = await ssl.ReadAsync(buffer);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException
                                           or SocketException)
            {
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = false };
            proxy.ServerCertificateValidationCallback += (_, args) =>
            {
                args.IsValid = true;
                return Task.CompletedTask;
            };
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
                ForwardCleartext = false,
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var result = await proxy.DialOriginTlsDetachedAsync("127.0.0.1", port, endpoint, cts.Token);

            Assert.IsNull(result.Handoff, "a platform TLS transport cannot detach traffic keys");
            Assert.AreEqual(0, result.Descriptor, "the platform TLS transport fails with the default result");
        }
        finally
        {
            listener.Stop();
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task DialOriginTlsForInlineAsync_SuccessOnCurrentPlatform_OffersAndDisposesDeclined()
    {
        using var cert = CreateOriginCert();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var ssl = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                });
                var buffer = new byte[1];
                _ = await ssl.ReadAsync(buffer);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException
                                           or SocketException)
            {
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
            proxy.ServerCertificateValidationCallback += (_, args) =>
            {
                args.IsValid = true;
                return Task.CompletedTask;
            };
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
                ForwardCleartext = false,
            };
            var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
            var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, port, lane);
            var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => -1);

            var kernel = new OriginTlsKernel();
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await proxy.DialOriginTlsForInlineAsync(connection, kernel, "127.0.0.1", port, endpoint, cts);
            var offer = await kernel.OriginOffer.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(offer.Origin >= 0, "the successful dial offers the origin descriptor");
            Assert.IsNotNull(offer.Handoff, "the successful dial offers detached origin TLS keys");
            Assert.IsTrue(H1InlineConnection.IsSupportedOriginTlsHandoff(offer.Handoff!, out _),
                "the detached handoff is a supported TLS 1.3 AES-GCM session");
            offer.Handoff!.DisposeKeys();
            CloseOriginDescriptor(offer.Origin);
            Assert.ThrowsExactly<ObjectDisposedException>(() =>
                offer.Handoff.Keys.Read!.Protect(23, "x"u8.ToArray(), new byte[64]));
        }
        finally
        {
            listener.Stop();
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task DialOriginTlsForInlineAsync_DeclinedOffer_DisposesDetachedKeys()
    {
        using var cert = CreateOriginCert();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var ssl = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                });
                var buffer = new byte[1];
                _ = await ssl.ReadAsync(buffer);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException
                                           or SocketException)
            {
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
            proxy.ServerCertificateValidationCallback += (_, args) =>
            {
                args.IsValid = true;
                return Task.CompletedTask;
            };
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
                ForwardCleartext = false,
            };
            var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
            var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, port, lane);
            var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => -1);
            var kernel = new OriginTlsKernel { OfferOriginTlsResult = false };
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            await proxy.DialOriginTlsForInlineAsync(connection, kernel, "127.0.0.1", port, endpoint, cts);

            var declined = await kernel.OriginOffer.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(declined.Origin >= 0, "the declined offer still reports the dialed descriptor");
            Assert.IsNotNull(declined.Handoff, "the declined offer still reports the detached keys");
            Assert.ThrowsExactly<ObjectDisposedException>(() =>
                declined.Handoff!.Keys.Read!.Protect(23, "x"u8.ToArray(), new byte[64]));
            if (OperatingSystem.IsWindows())
            {
                CloseOriginDescriptor(declined.Origin);
            }
        }
        finally
        {
            listener.Stop();
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task DialOriginTlsForInlineAsync_OfferThrows_OffersNull()
    {
        using var cert = CreateOriginCert();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var ssl = new TlsStream(accepted.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                });
                var buffer = new byte[1];
                _ = await ssl.ReadAsync(buffer);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException
                                           or SocketException)
            {
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false, UseManagedTlsStack = true };
            proxy.ServerCertificateValidationCallback += (_, args) =>
            {
                args.IsValid = true;
                return Task.CompletedTask;
            };
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
                ForwardCleartext = false,
            };
            var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null, OriginHttps: true);
            var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, port, lane);
            var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => -1);
            var kernel = new OriginTlsKernel { ThrowOnNextOffer = true };
            var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            await proxy.DialOriginTlsForInlineAsync(connection, kernel, "127.0.0.1", port, endpoint, cts);

            var offer = await kernel.OriginOffer.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(-1, offer.Origin, "an offer exception falls back to the null origin signal");
            Assert.IsNull(offer.Handoff, "an offer exception falls back to the null handoff signal");
            Assert.IsTrue(kernel.ThrownOfferDescriptor >= 0, "the throwing offer received the descriptor");
            Assert.IsNotNull(kernel.ThrownOfferHandoff, "the throwing offer received the handoff");
            kernel.ThrownOfferHandoff!.DisposeKeys();
            CloseOriginDescriptor(kernel.ThrownOfferDescriptor);
        }
        finally
        {
            listener.Stop();
            try
            {
                await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
            }
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TransparentClientHandler_ManagedTlsTranslationFlags_InlineHandoffFallsBack()
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        using var originCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var originTask = Task.Run(async () =>
        {
            using var accepted = await origin.AcceptTcpClientAsync(originCts.Token);
            var stream = accepted.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            string? line;
            do
            {
                line = await reader.ReadLineAsync(originCts.Token);
            }
            while (!string.IsNullOrEmpty(line));

            byte[] response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
            await stream.WriteAsync(response, originCts.Token);
            await stream.FlushAsync(originCts.Token);
        });

        using var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp2 = false,
            UseManagedTlsStack = true,
        };
        proxy.CertificateManager.RootCertificateName = IsolatedTestCa.NewRootName();
        proxy.CertificateManager.CreateRootCertificate(false);
        proxy.CertificateManager.SaveFakeCertificates = false;
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            GenericCertificateName = "127.0.0.1",
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
            UpstreamHttpProtocol = UpstreamHttpProtocol.Http11,
            AllowHttpProtocolTranslation = true,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        try
        {
            using var handler = new HttpClientHandler
            {
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            using var response = await client.GetAsync($"https://127.0.0.1:{endpoint.Port}/");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            proxy.Stop();
            origin.Stop();
            originCts.Cancel();
            try
            {
                await originTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
                                           or SocketException or TimeoutException)
            {
            }
        }
    }

    private static void CloseOriginDescriptor(int descriptor)
    {
        if (descriptor < 0)
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            using var handle = new SafeSocketHandle((IntPtr)descriptor, ownsHandle: true);
            return;
        }

        LinuxEpollNative.Close(descriptor);
    }

    private static byte[] BuildServerKeyUpdate(TlsStream serverTls)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object engine = typeof(TlsStream).GetField("_engine", flags)!.GetValue(serverTls)!;
        Type engineType = engine.GetType();
        object secret = engineType.GetField("_serverApplication", flags)!.GetValue(engine)!;
        Type secretType = secret.GetType();
        var secretBytes = (byte[])secretType.GetField("_bytes", flags)!.GetValue(secret)!;
        int secretLength = (int)secretType.GetField("_length", flags)!.GetValue(secret)!;
        ushort cipher = (ushort)engineType.GetField("_selectedCipher", flags)!.GetValue(engine)!;

        HashAlgorithmName hash;
        int keyLength;
        TlsAeadSuite suite;
        if (cipher == 0x1302)
        {
            hash = HashAlgorithmName.SHA384;
            keyLength = 32;
            suite = TlsAeadSuite.Aes256Gcm;
        }
        else
        {
            Assert.AreEqual((ushort)0x1301, cipher, "test server must negotiate an AES-GCM TLS 1.3 suite");
            hash = HashAlgorithmName.SHA256;
            keyLength = 16;
            suite = TlsAeadSuite.Aes128Gcm;
        }

        byte[] key = new byte[keyLength];
        byte[] iv = new byte[12];
        TlsKeySchedule.DeriveTrafficKeys(hash, secretBytes.AsSpan(0, secretLength), key, iv);
        using var protector = new TlsRecordProtector(suite, key, iv);
        byte[] update = { 24, 0, 0, 1, 1 };
        byte[] output = new byte[TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext];
        int written = protector.Protect(22, update, output);
        return output.AsSpan(0, written).ToArray();
    }

    private sealed class KeyUpdateInjectingStream : Stream
    {
        private readonly Stream inner;
        private bool injected;

        internal KeyUpdateInjectingStream(Stream inner) => this.inner = inner;

        internal TlsStream? ServerTls { get; set; }

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            byte[] payload = BuildPayload(buffer.AsSpan(offset, count));
            inner.Write(payload, 0, payload.Length);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            byte[] payload = BuildPayload(buffer.Span);
            return inner.WriteAsync(payload, cancellationToken);
        }

        private byte[] BuildPayload(ReadOnlySpan<byte> data)
        {
            if (injected || ServerTls is null)
            {
                return data.ToArray();
            }

            injected = true;
            byte[] extra = BuildServerKeyUpdate(ServerTls);
            var combined = new byte[data.Length + extra.Length];
            data.CopyTo(combined);
            extra.CopyTo(combined, data.Length);
            return combined;
        }
    }
}
