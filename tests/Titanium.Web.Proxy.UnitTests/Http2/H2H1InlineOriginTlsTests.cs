using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public class H2H1InlineOriginTlsTests
{
    private sealed class TlsPair : IDisposable
    {
        internal TlsPair()
        {
            var key = new byte[16];
            var iv = new byte[12];
            for (var i = 0; i < key.Length; i++)
                key[i] = (byte)(i + 1);
            for (var i = 0; i < iv.Length; i++)
                iv[i] = (byte)(i + 11);
            LegRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            PeerWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            LegWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            PeerRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        }

        internal TlsRecordProtector LegRead { get; }

        internal TlsRecordProtector PeerWrite { get; }

        internal TlsRecordProtector LegWrite { get; }

        internal TlsRecordProtector PeerRead { get; }

        public void Dispose()
        {
            LegRead.Dispose();
            PeerWrite.Dispose();
            LegWrite.Dispose();
            PeerRead.Dispose();
        }
    }

    private sealed class FakeOps : IH2H1InlineShardOps
    {
        private readonly Queue<byte> inbound = new();

        internal List<byte> Sent { get; } = new();

        internal List<int> Closed { get; } = new();

        internal bool SendWouldBlock { get; set; }

        internal int SendChunkLimit { get; set; }

        internal bool RecvReturnsEof { get; set; }

        internal void Queue(byte[] bytes)
        {
            foreach (var value in bytes)
                inbound.Enqueue(value);
        }

        public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags)
        {
            if (inbound.Count == 0)
            {
                return RecvReturnsEof
                    ? new H1InlineIoResult(0, 0)
                    : new H1InlineIoResult(-1, H1InlineErrors.LinuxAgain);
            }

            var count = Math.Min(buffer.Length, inbound.Count);
            for (var i = 0; i < count; i++)
                buffer[i] = inbound.Dequeue();
            return new H1InlineIoResult(count, 0);
        }

        public H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags)
        {
            if (SendWouldBlock)
                return new H1InlineIoResult(-1, H1InlineErrors.LinuxAgain);

            var count = SendChunkLimit > 0 ? Math.Min(buffer.Length, SendChunkLimit) : buffer.Length;
            for (var i = 0; i < count; i++)
                Sent.Add(buffer[i]);
            return new H1InlineIoResult(count, 0);
        }

        public int RecvFlags => 0;

        public int SendFlags => 0;

        public bool Register(int descriptor, uint events) => true;

        public bool Modify(int descriptor, uint events) => true;

        public void Remove(int descriptor)
        {
        }

        public void Close(int descriptor) => Closed.Add(descriptor);
    }

    private static byte[] Protect(TlsRecordProtector protector, byte contentType, ReadOnlySpan<byte> plaintext)
    {
        var buffer = new byte[TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext];
        var written = protector.Protect(contentType, plaintext, buffer);
        return buffer.AsSpan(0, written).ToArray();
    }

    private static H1InlineOriginTlsHandoff Handoff(TlsPair pair) =>
        new(new TlsTrafficKeys(pair.LegRead, pair.LegWrite, false, TlsAeadSuite.Aes128Gcm),
            Array.Empty<byte>(), Array.Empty<byte>(), SslProtocols.Tls13, default);

    [TestMethod]
    public void Read_DecryptsAllCompleteRecordsIntoCalleeBuffer()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        using var leg = new H2H1InlineOriginTlsLeg(11, Handoff(pair), ops);
        var first = Protect(pair.PeerWrite, 23, "HTTP/1.1 200 OK\r\n"u8);
        var second = Protect(pair.PeerWrite, 23, "Content-Length: 2\r\n\r\nok"u8);
        var wire = new byte[first.Length + second.Length];
        first.CopyTo(wire, 0);
        second.CopyTo(wire, first.Length);
        ops.Queue(wire);

        var destination = new byte[256];
        var status = leg.Read(destination, out var read);

        Assert.AreEqual(H2H1InlineIoStatus.Progress, status);
        Assert.AreEqual("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok",
            System.Text.Encoding.ASCII.GetString(destination, 0, read));
    }

    [TestMethod]
    public void Read_SkipsNewSessionTicketAndContinues()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        using var leg = new H2H1InlineOriginTlsLeg(11, Handoff(pair), ops);
        var ticket = Protect(pair.PeerWrite, 22, new byte[] { 4, 0, 0, 1, 0 });
        var app = Protect(pair.PeerWrite, 23, "hello"u8);
        var wire = new byte[ticket.Length + app.Length];
        ticket.CopyTo(wire, 0);
        app.CopyTo(wire, ticket.Length);
        ops.Queue(wire);

        var destination = new byte[64];
        var status = leg.Read(destination, out var read);

        Assert.AreEqual(H2H1InlineIoStatus.Progress, status);
        Assert.AreEqual("hello", System.Text.Encoding.ASCII.GetString(destination, 0, read));
    }

    [TestMethod]
    public void Read_KeyUpdateFailsClosed()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        using var leg = new H2H1InlineOriginTlsLeg(12, Handoff(pair), ops);
        ops.Queue(Protect(pair.PeerWrite, 22, new byte[] { 24, 0, 0, 1, 0 }));

        var status = leg.Read(new byte[64], out var read);

        Assert.AreEqual(H2H1InlineIoStatus.Closed, status);
        Assert.AreEqual(0, read);
        CollectionAssert.Contains(ops.Closed, 12);
    }

    [TestMethod]
    public void Read_AlertFailsClosed()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        using var leg = new H2H1InlineOriginTlsLeg(13, Handoff(pair), ops);
        ops.Queue(Protect(pair.PeerWrite, 21, new byte[] { 0, 0 }));

        Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.Read(new byte[64], out _));
        CollectionAssert.Contains(ops.Closed, 13);
    }

    [TestMethod]
    public void Write_PartialSendKeepsProtectedRecordAndNeverReusesSequence()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps { SendChunkLimit = 7 };
        using var leg = new H2H1InlineOriginTlsLeg(14, Handoff(pair), ops);
        var source = "GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray();

        Assert.AreEqual(H2H1InlineIoStatus.Progress, leg.Write(source, out var first));
        Assert.AreEqual(source.Length, first);
        ops.SendChunkLimit = 0;
        ops.SendWouldBlock = true;
        Assert.AreEqual(H2H1InlineIoStatus.WouldBlock, leg.Write(ReadOnlySpan<byte>.Empty, out var stalled));
        Assert.AreEqual(0, stalled);
        ops.SendWouldBlock = false;
        Assert.AreEqual(H2H1InlineIoStatus.Progress, leg.Write(ReadOnlySpan<byte>.Empty, out var flushed));
        Assert.AreEqual(0, flushed);

        var sent = ops.Sent.ToArray();
        var offset = 0;
        var plaintext = new List<byte>();
        while (offset < sent.Length)
        {
            var length = (sent[offset + 3] << 8) | sent[offset + 4];
            var total = TlsRecordProtector.HeaderLength + length;
            var record = sent.AsSpan(offset, total).ToArray();
            var result = pair.PeerRead.TryUnprotect(record);
            Assert.IsTrue(result.Success, "Each protected record must decrypt with the peer sequence.");
            plaintext.AddRange(record.AsSpan(result.ContentOffset, result.ContentLength));
            offset += total;
        }

        CollectionAssert.AreEqual(source, plaintext);
        Assert.AreEqual(sent.Length, offset);
    }

    [TestMethod]
    public void PoolParking_ReturnsBuffersAndLazilyReacquires()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        using var leg = new H2H1InlineOriginTlsLeg(15, Handoff(pair), ops);
        Assert.IsTrue(leg.CanPool());
        leg.ParkForPool();
        Assert.AreEqual(H2H1InlineIoStatus.Progress, leg.Write("ping"u8, out var written));
        Assert.AreEqual(4, written);
        leg.Close();
        Assert.AreEqual(1, ops.Closed.Count);
        leg.Close();
        Assert.AreEqual(1, ops.Closed.Count);
    }

    [TestMethod]
    public void FlagOn_AdmitsReEncryptH2OnlyForHttp11Translation()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 shard admission is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        try
        {
            using var server = new ProxyServer(false, false, false)
            {
                EnableHttp2 = true,
                UseManagedTlsStack = true,
            };
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 443,
                ForwardCleartext = false,
            };
            endpoint.BeforeSslAuthenticate += static (_, _) => System.Threading.Tasks.Task.CompletedTask;

            Assert.IsFalse(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2,
                UpstreamHttpProtocol.Auto, true), "Auto must never enter the inline H2 reactor");
            Assert.IsFalse(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2,
                UpstreamHttpProtocol.Http2, true), "native h2 origin must never enter the inline H2 reactor");
            Assert.IsFalse(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2,
                UpstreamHttpProtocol.Http11, false), "translation must be allowed");
            Assert.IsTrue(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2,
                UpstreamHttpProtocol.Http11, true), "HTTP/1.1 origin with translation must be admitted");
        }
        finally
        {
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }
}
