using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     A HEAD request whose Content-Length exceeds int.MaxValue (3000000000) must not overflow the inline relay's
///     (int)head.ContentLength casts. Drives the state machine directly through <see cref="IH1InlineKernel" /> so the
///     plain and TLS client legs are exercised deterministically on every host.
/// </summary>
[TestClass]
[DoNotParallelize]
public class H1InlineContentLengthIntMaxTests
{
    private const int ClientDescriptor = 10;
    private const int OriginDescriptor = 11;

    private const string Request =
        "HEAD / HTTP/1.1\r\nHost: h\r\nContent-Length: 3000000000\r\n\r\n";

    private const string PostRequest =
        "POST / HTTP/1.1\r\nHost: h\r\nContent-Length: 3000000000\r\n\r\n";

    [DllImport("libc", EntryPoint = "socketpair", SetLastError = true)]
    private static extern int SocketPair(int domain, int type, int protocol, int[] fds);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int CloseFd(int fd);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(int fd, int cmd, int arg);

    /// <summary>
    ///     Creates a connected AF_UNIX socket pair so the plain-leg handoff's real
    ///     <see cref="System.Net.Sockets.Socket" /> wraps a valid descriptor instead of a process descriptor another
    ///     test may have closed.
    /// </summary>
    private static (int ClientFd, int PeerFd) CreateClientSocketPair()
    {
        int[] fds = new int[2];
        Assert.AreEqual(0, SocketPair(1, 1, 0, fds), "socketpair(AF_UNIX, SOCK_STREAM) failed");
        return (fds[0], fds[1]);
    }

    /// <summary>
    ///     Waits for the handoff's background handler to dispose the client socket, so the descriptor number is free
    ///     before the next test creates its own socket pair and the OS can reuse it.
    /// </summary>
    private static void WaitForFdClosed(int fd, int timeoutMs = 2000)
    {
        int deadline = Environment.TickCount + timeoutMs;
        while (Environment.TickCount < deadline)
        {
            if (Fcntl(fd, 1 /* F_GETFD */, 0) < 0)
            {
                return;
            }

            Thread.Sleep(5);
        }

        CloseFd(fd);
    }

    private static bool IsInlineHost => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    private static void RequireInlineHost()
    {
        if (!IsInlineHost)
        {
            Assert.Inconclusive("The plain-leg handoff constructs a real socket from the descriptor, which only works on Linux and macOS.");
        }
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
        var lane = new H1FlatWireRelay.InlineRelayLane(null, null, null);
        var inlineEndpoint = new H1InlineEndpoint(proxy, endpoint, IPAddress.Loopback, 8080, lane);
        var target = new H1InlineRelayTarget(lane, inlineEndpoint.EndPoint, static () => OriginDescriptor);
        return (proxy, target);
    }

    private static (TlsRecordProtector Read, TlsRecordProtector Write, TlsRecordProtector Sender) CreateKeys()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 31;
        iv[0] = 32;
        var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var sender = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        return (read, write, sender);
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
    public void Plain_HeadRequest_ContentLengthAboveIntMax_DoesNotOverflow()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (clientFd, peerFd) = CreateClientSocketPair();
            try
            {
                var kernel = new ScriptedInlineKernel();
                kernel.EnqueueRecv(clientFd, Encoding.ASCII.GetBytes(Request));
                var connection = new H1InlineConnection(kernel, proxy, target, clientFd);

                try
                {
                    Assert.IsTrue(connection.Register());
                    connection.OnEvent(clientFd, H1InlineReady.Read);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"plain leg threw {ex.GetType().Name}: {ex.Message}");
                }

                Assert.IsTrue(kernel.DetachCount == 1 || kernel.SentToOrigin.Count == 1,
                    $"a Content-Length above int.MaxValue must hand off or relay, not overflow " +
                    $"(detach={kernel.DetachCount}, sent={kernel.SentToOrigin.Count})");
            }
            finally
            {
                CloseFd(peerFd);
                WaitForFdClosed(clientFd);
            }
        }
    }

    [TestMethod]
    public void Tls_HeadRequest_ContentLengthAboveIntMax_DoesNotOverflow()
    {
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(Request));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                try
                {
                    Assert.IsTrue(connection.Register());
                }
                catch (Exception ex)
                {
                    Assert.Fail($"TLS leg threw {ex.GetType().Name}: {ex.Message}");
                }

                Assert.IsTrue(kernel.DetachCount == 1 || kernel.SentToOrigin.Count == 1,
                    $"a Content-Length above int.MaxValue must hand off or relay, not overflow " +
                    $"(detach={kernel.DetachCount}, sent={kernel.SentToOrigin.Count})");
            }
        }
    }

    [TestMethod]
    public void Plain_PostRequest_ContentLengthAboveIntMax_DoesNotOverflow()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (clientFd, peerFd) = CreateClientSocketPair();
            try
            {
                var kernel = new ScriptedInlineKernel();
                kernel.EnqueueRecv(clientFd, Encoding.ASCII.GetBytes(PostRequest));
                var connection = new H1InlineConnection(kernel, proxy, target, clientFd);

                try
                {
                    Assert.IsTrue(connection.Register());
                    connection.OnEvent(clientFd, H1InlineReady.Read);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"plain POST leg threw {ex.GetType().Name}: {ex.Message}");
                }

                Assert.IsTrue(kernel.DetachCount == 1 || kernel.SentToOrigin.Count == 1,
                    $"a POST Content-Length above int.MaxValue must hand off or relay, not overflow " +
                    $"(detach={kernel.DetachCount}, sent={kernel.SentToOrigin.Count})");
            }
            finally
            {
                CloseFd(peerFd);
                WaitForFdClosed(clientFd);
            }
        }
    }

    [TestMethod]
    public void Tls_PostRequest_ContentLengthAboveIntMax_DoesNotOverflow()
    {
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(PostRequest));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                try
                {
                    Assert.IsTrue(connection.Register());
                }
                catch (Exception ex)
                {
                    Assert.Fail($"TLS POST leg threw {ex.GetType().Name}: {ex.Message}");
                }

                Assert.IsTrue(kernel.DetachCount == 1 || kernel.SentToOrigin.Count == 1,
                    $"a POST Content-Length above int.MaxValue must hand off or relay, not overflow " +
                    $"(detach={kernel.DetachCount}, sent={kernel.SentToOrigin.Count})");
            }
        }
    }

    [TestMethod]
    public void Plain_PipelinedSecondRequest_ContentLengthAboveIntMax_HandsOff()
    {
        RequireInlineHost();
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (clientFd, peerFd) = CreateClientSocketPair();
            try
            {
                const string first = "GET /a HTTP/1.1\r\nHost: h\r\n\r\n";
                const string second = "POST /b HTTP/1.1\r\nHost: h\r\nContent-Length: 3000000000\r\n\r\n";
                var kernel = new ScriptedInlineKernel();
                kernel.EnqueueRecv(clientFd, Encoding.ASCII.GetBytes(first + second));
                var connection = new H1InlineConnection(kernel, proxy, target, clientFd);

                try
                {
                    Assert.IsTrue(connection.Register());
                    connection.OnEvent(clientFd, H1InlineReady.Read);

                    // The first request is relayed inline; the pipelined second request waits for its response.
                    Assert.AreEqual(1, kernel.SentToOrigin.Count, "the first request is relayed to the origin");
                    Assert.AreEqual(0, kernel.DetachCount, "the first request must not hand off");

                    kernel.EnqueueRecv(OriginDescriptor,
                        Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"));
                    connection.OnEvent(OriginDescriptor, H1InlineReady.Read);

                    // The response completed, so the pipelined second request is scanned and handed off.
                    connection.OnEvent(clientFd, H1InlineReady.Read);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"pipelined plain leg threw {ex.GetType().Name}: {ex.Message}");
                }

                Assert.AreEqual(1, kernel.DetachCount,
                    "a pipelined second request with Content-Length above int.MaxValue must hand off, not overflow");
            }
            finally
            {
                CloseFd(peerFd);
                WaitForFdClosed(clientFd);
            }
        }
    }

    [TestMethod]
    public void Tls_PipelinedSecondRequest_ContentLengthAboveIntMax_HandsOff()
    {
        var (proxy, target) = CreateTarget();
        using (proxy)
        {
            var (read, write, sender) = CreateKeys();
            using (read)
            using (write)
            using (sender)
            {
                const string first = "GET /a HTTP/1.1\r\nHost: h\r\n\r\n";
                const string second = "POST /b HTTP/1.1\r\nHost: h\r\nContent-Length: 3000000000\r\n\r\n";
                byte[] ciphertext = ProtectRecords(sender, 23, Encoding.ASCII.GetBytes(first + second));
                var kernel = new ScriptedInlineKernel();
                var connection = new H1InlineConnection(kernel, proxy, target, ClientDescriptor,
                    Handoff(read, write, ciphertext));

                try
                {
                    Assert.IsTrue(connection.Register());
                    Assert.AreEqual(1, kernel.SentToOrigin.Count, "the first request is staged for the origin");
                    Assert.AreEqual(0, kernel.DetachCount, "the first request must not hand off");

                    kernel.EnqueueRecv(OriginDescriptor,
                        Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"));
                    connection.OnEvent(OriginDescriptor, H1InlineReady.Read);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"pipelined TLS leg threw {ex.GetType().Name}: {ex.Message}");
                }

                Assert.AreEqual(1, kernel.DetachCount,
                    "a pipelined second request with Content-Length above int.MaxValue must hand off, not overflow");
            }
        }
    }

    private sealed class ScriptedInlineKernel : IH1InlineKernel
    {
        private readonly Dictionary<int, Queue<RecvStep>> _recv = new();
        private readonly Dictionary<int, Queue<SendStep>> _send = new();

        internal readonly List<byte[]> SentToOrigin = new();
        internal readonly List<byte[]> SentToClient = new();
        internal int DetachCount;
        internal int ReleaseCount;
        internal int CloseCount;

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

        public bool RegisterRead(int descriptor) => true;

        public void PrepareDescriptor(int descriptor)
        {
        }

        public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted) => true;

        public void Detach(H1InlineConnection connection, int client, int origin) => DetachCount++;

        public void Release(int descriptor) => ReleaseCount++;

        public void ShutdownWrite(int descriptor)
        {
        }

        public bool SetLinger(int descriptor, int seconds) => true;

        public void Attach(H1InlineConnection connection, int client, int origin)
        {
        }

        public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff) =>
            true;

        public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags)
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
