using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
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
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using HpackDecoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;
using HpackEncoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;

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

        internal int RecvErrorCode { get; set; }

        internal int SendErrorCode { get; set; }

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
                    : new H1InlineIoResult(-1,
                        RecvErrorCode != 0 ? RecvErrorCode : H1InlineErrors.LinuxAgain);
            }

            var count = Math.Min(buffer.Length, inbound.Count);
            for (var i = 0; i < count; i++)
                buffer[i] = inbound.Dequeue();
            return new H1InlineIoResult(count, 0);
        }

        public H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags)
        {
            if (SendErrorCode != 0)
                return new H1InlineIoResult(-1, SendErrorCode);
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

    private static H1InlineOriginTlsHandoff Handoff(TlsPair pair, byte[]? plaintext = null, byte[]? ciphertext = null) =>
        new(new TlsTrafficKeys(pair.LegRead, pair.LegWrite, false, TlsAeadSuite.Aes128Gcm),
            ciphertext ?? Array.Empty<byte>(), plaintext ?? Array.Empty<byte>(), SslProtocols.Tls13, default);

    private static H1InlineTlsHandoff DownstreamHandoff(TlsPair pair, byte[]? plaintext = null) =>
        new(new TlsTrafficKeys(pair.LegRead, pair.LegWrite, false, TlsAeadSuite.Aes128Gcm),
            Array.Empty<byte>(), plaintext ?? Array.Empty<byte>(), SslProtocols.Tls13, default);

    private static readonly byte[] OriginAddress = new byte[H1InlineNative.SockAddrInBytes];

    private sealed class FakeDownstreamLeg : IH2H1InlineDownstreamLeg
    {
        private readonly Queue<byte> readable = new();
        private readonly List<byte> outbound = new();

        internal byte[] Outbound => outbound.ToArray();

        internal void Queue(byte[] plaintext)
        {
            foreach (var value in plaintext)
                readable.Enqueue(value);
        }

        public H2H1InlineIoStatus ReadPlaintext(Span<byte> destination, out int read)
        {
            if (readable.Count == 0)
            {
                read = 0;
                return H2H1InlineIoStatus.WouldBlock;
            }

            var count = Math.Min(destination.Length, readable.Count);
            for (var i = 0; i < count; i++)
                destination[i] = readable.Dequeue();
            read = count;
            return H2H1InlineIoStatus.Progress;
        }

        public H2H1InlineIoStatus WritePlaintext(ReadOnlySpan<byte> source, out int written)
        {
            for (var i = 0; i < source.Length; i++)
                outbound.Add(source[i]);
            written = source.Length;
            return H2H1InlineIoStatus.Progress;
        }
    }

    private class FakeLoopOriginLeg : IH2H1InlineOriginLeg
    {
        private readonly Queue<byte> readable = new();
        private readonly List<byte> written = new();

        internal int WriteCalls { get; private set; }

        internal int CloseCalls { get; private set; }

        internal bool WasClosed => CloseCalls > 0;

        internal bool ClosedOnWrite { get; set; }

        internal bool CloseAfterFirstChunk { get; set; }

        internal int WriteChunkLimit { get; set; }

        internal string WrittenText => Encoding.ASCII.GetString(written.ToArray());

        internal void QueueResponse(string text)
        {
            foreach (var value in Encoding.ASCII.GetBytes(text))
                readable.Enqueue(value);
        }

        public H2H1InlineIoStatus Write(ReadOnlySpan<byte> source, out int writtenCount)
        {
            WriteCalls++;
            if (ClosedOnWrite || (CloseAfterFirstChunk && WriteCalls > 1))
            {
                writtenCount = 0;
                return H2H1InlineIoStatus.Closed;
            }

            var count = WriteChunkLimit > 0 ? Math.Min(source.Length, WriteChunkLimit) : source.Length;
            for (var i = 0; i < count; i++)
                written.Add(source[i]);
            writtenCount = count;
            return H2H1InlineIoStatus.Progress;
        }

        public H2H1InlineIoStatus Read(Span<byte> destination, out int read)
        {
            if (readable.Count == 0)
            {
                read = 0;
                return H2H1InlineIoStatus.WouldBlock;
            }

            var count = Math.Min(destination.Length, readable.Count);
            for (var i = 0; i < count; i++)
                destination[i] = readable.Dequeue();
            read = count;
            return H2H1InlineIoStatus.Progress;
        }

        public void Close() => CloseCalls++;
    }

    private sealed class PoolingFakeOriginLeg : FakeLoopOriginLeg, IH2H1InlineOriginLegPooling
    {
        internal bool CanPoolValue { get; set; } = true;

        internal int ParkCalls { get; private set; }

        public bool CanPool() => CanPoolValue;

        public void ParkForPool()
        {
            ParkCalls++;
            CanPoolValue = false;
        }
    }

    private sealed class FakeImmediateDialOps : IH2H1InlineOriginDialOps
    {
        public int CreateSocket() => -1;

        public bool SetNonBlocking(int descriptor) => true;

        public int Connect(int descriptor, ReadOnlySpan<byte> address, out int error)
        {
            error = 0;
            return -1;
        }

        public bool ArmWrite(int descriptor) => true;

        public bool TryGetSocketError(int descriptor, out int error)
        {
            error = 0;
            return false;
        }

        public void Close(int descriptor)
        {
        }
    }

    private sealed class FakeShardOps : IH2H1InlineShardOps
    {
        private readonly Queue<byte> inbound = new();

        internal List<byte> Sent { get; } = new();

        internal List<int> Closed { get; } = new();

        internal List<int> Removed { get; } = new();

        internal HashSet<int> Registered { get; } = new();

        internal Dictionary<int, uint> Events { get; } = new();

        internal int WakeCalls { get; private set; }

        internal int DrainCalls { get; private set; }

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
            for (var i = 0; i < buffer.Length; i++)
                Sent.Add(buffer[i]);
            return new H1InlineIoResult(buffer.Length, 0);
        }

        public int RecvFlags => 0;

        public int SendFlags => 0;

        public bool Register(int descriptor, uint events)
        {
            Events[descriptor] = events;
            Registered.Add(descriptor);
            return true;
        }

        public bool Modify(int descriptor, uint events)
        {
            Events[descriptor] = events;
            return true;
        }

        public void Remove(int descriptor)
        {
            Removed.Add(descriptor);
            Registered.Remove(descriptor);
        }

        public void Close(int descriptor) => Closed.Add(descriptor);

        public int CreateWake() => 700;

        public void Wake(int wakeDescriptor) => WakeCalls++;

        public void DrainWake(int wakeDescriptor) => DrainCalls++;
    }

    private sealed class FakeTlsDialer : IH2H1InlineOriginTlsDialer
    {
        internal int StartCalls { get; private set; }

        internal int LastRequestId { get; private set; }

        internal Action<H2H1InlineOriginTlsDialResult>? Callback { get; private set; }

        public void Start(int requestId, Action<H2H1InlineOriginTlsDialResult> completed)
        {
            StartCalls++;
            LastRequestId = requestId;
            Callback = completed;
        }
    }

    private sealed class RecordingHeaderListener : IHeaderListener
    {
        internal List<(string Name, string Value)> Headers { get; } = new();

        public bool RetainsHeaderBuffers => false;

        public void AddHeader(ByteString name, ByteString value, bool sensitive) =>
            Headers.Add((Encoding.ASCII.GetString(name.Span), Encoding.ASCII.GetString(value.Span)));
    }

    private static byte[] Frame(Http2FrameType type, Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[9 + payload.Length];
        Http2FrameHeader.Write(frame, payload.Length, type, flags, streamId);
        payload.CopyTo(frame.AsSpan(9));
        return frame;
    }

    private static byte[] Encode(params (string Name, string Value)[] headers)
    {
        var encoder = new HpackEncoder(4096);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var header in headers)
        {
            encoder.EncodeHeader(
                writer,
                Encoding.ASCII.GetBytes(header.Name),
                Encoding.ASCII.GetBytes(header.Value),
                false,
                HpackUtil.IndexType.None,
                true);
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] ClientGet(string path = "/hello", string authority = "origin.test", int streamId = 1)
    {
        var bytes = new List<byte>();
        bytes.AddRange(H2H1InlineConnectionState.ClientPreface);
        bytes.AddRange(Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0, ReadOnlySpan<byte>.Empty));
        bytes.AddRange(RequestFrame(streamId, path, authority));
        return bytes.ToArray();
    }

    private static byte[] RequestFrame(int streamId, string path = "/hello", string authority = "origin.test")
    {
        var headers = Encode(
            (":method", "GET"),
            (":scheme", "https"),
            (":path", path),
            (":authority", authority));
        return Frame(
            Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
            streamId,
            headers);
    }

    private static List<(Http2FrameType Type, Http2FrameFlag Flags, int StreamId, byte[] Payload)> ParseFrames(byte[] wire)
    {
        var frames = new List<(Http2FrameType Type, Http2FrameFlag Flags, int StreamId, byte[] Payload)>();
        var offset = 0;
        while (offset + 9 <= wire.Length)
        {
            var length = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            Assert.IsTrue(offset + 9 + length <= wire.Length, "Outbound wire must contain only complete frames.");
            var type = (Http2FrameType)wire[offset + 3];
            var flags = (Http2FrameFlag)wire[offset + 4];
            var streamId = ((wire[offset + 5] & 0x7f) << 24)
                | (wire[offset + 6] << 16)
                | (wire[offset + 7] << 8)
                | wire[offset + 8];
            frames.Add((type, flags, streamId, wire[(offset + 9)..(offset + 9 + length)]));
            offset += 9 + length;
        }

        Assert.AreEqual(wire.Length, offset, "Outbound wire must not end with a partial frame.");
        return frames;
    }

    private static List<(string Name, string Value)> DecodeHeaders(byte[] block)
    {
        var decoder = new HpackDecoder(H2H1InlineConnectionState.BufferBytes, 4096);
        var listener = new RecordingHeaderListener();
        decoder.Decode(block, listener);
        Assert.IsFalse(decoder.EndHeaderBlock(), "A response HPACK block must end cleanly.");
        return listener.Headers;
    }

    private static H2H1InlineLoop CreateTlsLoop(
        FakeDownstreamLeg downstream,
        H2H1InlineOriginPool? pool,
        Func<int, Action<H2H1InlineOriginTlsDialResult>, bool>? startDial,
        Func<int, H1InlineOriginTlsHandoff, IH2H1InlineOriginLeg>? legFactory,
        Action<int>? closeDescriptor = null) =>
        new(
            downstream,
            new FakeImmediateDialOps(),
            OriginAddress,
            _ => throw new InvalidOperationException("The non-TLS origin leg factory must not be called."),
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000,
            maxConcurrentStreams: 8,
            originPool: pool,
            originTls: true,
            startOriginTlsDial: startDial,
            originTlsLegFactory: legFactory,
            closeDescriptor: closeDescriptor);

    private static X509Certificate2 CreateCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null,
            X509KeyStorageFlags.Exportable);
    }

    [TestMethod]
    public void Read_DecryptsAllCompleteRecordsIntoCalleeBuffer()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        using var leg = new H2H1InlineOriginTlsLeg(11, Handoff(pair), ops);
        Assert.AreEqual(11, leg.Descriptor);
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

    [TestMethod]
    public void OriginPool_Tls_KeyParsingHitMissCapAndDispose()
    {
        var address = new byte[H1InlineNative.SockAddrInBytes];
        address[2] = 0x01;
        address[3] = 0xBB;
        address[4] = 127;
        address[7] = 1;
        var key = H2H1InlineOriginKey.FromSockAddrIn(address);
        var same = new H2H1InlineOriginKey(0x7f000001u, 443);
        var other = new H2H1InlineOriginKey(0x7f000001u, 8443);
        Assert.IsTrue(key.Equals(same));
        Assert.IsTrue(key.Equals((object)same));
        Assert.AreEqual(same.GetHashCode(), key.GetHashCode());
        Assert.IsFalse(key.Equals(other));
        Assert.IsFalse(key.Equals("not-a-key"));
        Assert.AreEqual(default(H2H1InlineOriginKey), H2H1InlineOriginKey.FromSockAddrIn(new byte[3]));

        var returned = new List<int>();
        var pool = new H2H1InlineOriginPool(capacity: 1);
        pool.DescriptorReturned = descriptor => returned.Add(descriptor);
        using (pool)
        {
            Assert.IsFalse(pool.TryTakeTls(key, out var emptyDescriptor, out var emptyLeg));
            Assert.AreEqual(-1, emptyDescriptor);
            Assert.IsNull(emptyLeg);
            Assert.IsFalse(pool.TryReturnTls(key, -1, new PoolingFakeOriginLeg()));
            Assert.IsFalse(pool.TryReturnTls(key, 3, null!));
            Assert.IsFalse(pool.TryReturnTls(key, 3, new PoolingFakeOriginLeg { CanPoolValue = false }));

            var parked = new PoolingFakeOriginLeg();
            Assert.IsTrue(pool.TryReturnTls(key, 3, parked));
            Assert.AreEqual(1, parked.ParkCalls);
            Assert.AreEqual(1, pool.Count);
            CollectionAssert.AreEqual(new[] { 3 }, returned);
            Assert.IsFalse(pool.TryReturnTls(key, 4, new FakeLoopOriginLeg()),
                "The per-shard cap must reject another idle TLS leg.");

            Assert.IsFalse(pool.TryTakeTls(other, out _, out _), "A different destination key must miss.");
            Assert.IsTrue(pool.TryTakeTls(key, out var descriptor, out var taken));
            Assert.AreEqual(3, descriptor);
            Assert.AreSame(parked, taken);
            Assert.AreEqual(0, pool.Count);
            Assert.IsFalse(pool.TryTakeTls(key, out _, out _), "An emptied bucket must miss.");

            var plain = new FakeLoopOriginLeg();
            Assert.IsTrue(pool.TryReturnTls(key, 5, plain),
                "A TLS leg without the pooling capability is still stored as-is.");
            Assert.IsTrue(pool.TryTakeTls(key, out var plainDescriptor, out var plainTaken));
            Assert.AreEqual(5, plainDescriptor);
            Assert.AreSame(plain, plainTaken);

            var disposedEntry = new PoolingFakeOriginLeg();
            Assert.IsTrue(pool.TryReturnTls(key, 6, disposedEntry));
            pool.Dispose();
            Assert.IsTrue(disposedEntry.WasClosed, "Pool dispose must close every idle TLS leg.");
            Assert.AreEqual(0, pool.Count);
            Assert.IsFalse(pool.TryTakeTls(key, out _, out _));
            Assert.IsFalse(pool.TryReturnTls(key, 7, new PoolingFakeOriginLeg()));
        }
    }

    [TestMethod]
    public void Loop_TlsOrigin_DialsThenReusesPooledLeg()
    {
        using var pair = new TlsPair();
        var downstream = new FakeDownstreamLeg();
        var legs = new List<FakeLoopOriginLeg>();
        var dials = new List<(int RequestId, Action<H2H1InlineOriginTlsDialResult> Callback)>();
        using var pool = new H2H1InlineOriginPool(capacity: 4);
        using var loop = CreateTlsLoop(
            downstream,
            pool,
            (requestId, callback) =>
            {
                dials.Add((requestId, callback));
                return true;
            },
            (descriptor, handoff) =>
            {
                Assert.AreEqual(66, descriptor);
                Assert.IsTrue(H1InlineConnection.IsSupportedOriginTlsHandoff(handoff, out _));
                var leg = new FakeLoopOriginLeg();
                legs.Add(leg);
                return leg;
            });

        downstream.Queue(ClientGet("/one"));
        loop.OnDownstreamReadable();

        Assert.AreEqual(1, dials.Count);
        Assert.AreEqual(0, legs.Count, "The stream must wait for the off-shard dial completion.");
        Assert.IsTrue(dials[0].RequestId > 0);
        dials[0].Callback(new H2H1InlineOriginTlsDialResult(66, Handoff(pair)));

        Assert.AreEqual(1, legs.Count);
        StringAssert.Contains(legs[0].WrittenText, "GET /one HTTP/1.1\r\n");
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);
        legs[0].QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\none");
        loop.OnOriginReadable();
        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.AreEqual(1, pool.Count, "A completed keep-alive TLS origin must return to the shard pool.");

        downstream.Queue(RequestFrame(3, "/two"));
        loop.OnDownstreamReadable();

        Assert.AreEqual(1, dials.Count, "A pooled TLS leg must be reused without a second dial.");
        Assert.AreEqual(1, legs.Count, "Reusing a pooled TLS leg must not create another leg.");
        StringAssert.Contains(legs[0].WrittenText, "GET /two HTTP/1.1\r\n");
        legs[0].QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\ntwo");
        loop.OnOriginReadable();
        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);

        var frames = ParseFrames(downstream.Outbound);
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 3).ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("two", Encoding.ASCII.GetString(data[0].Payload));
        var headers = DecodeHeaders(frames.Last(f => f.Type == Http2FrameType.Headers && f.StreamId == 3).Payload);
        Assert.IsTrue(headers.Contains((":status", "200")));
    }

    [TestMethod]
    public void Loop_TlsOrigin_WithoutDialer_FailsConnection()
    {
        var downstream = new FakeDownstreamLeg();
        using var loop = CreateTlsLoop(downstream, null, null, null);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();

        Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
        StringAssert.Contains(loop.FailureReason, "No origin TLS dialer is configured");
    }

    [TestMethod]
    public void Loop_TlsOrigin_StartDialFailureFailsStream()
    {
        var downstream = new FakeDownstreamLeg();
        using var loop = CreateTlsLoop(
            downstream,
            null,
            (_, _) => false,
            (_, _) => new FakeLoopOriginLeg());

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();

        Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
        StringAssert.Contains(loop.FailureReason, "could not be started");
    }

    [TestMethod]
    public void Loop_TlsOrigin_DialCompletionFailuresCloseHandoffAndFailStream()
    {
        {
            Action<H2H1InlineOriginTlsDialResult>? complete = null;
            var downstream = new FakeDownstreamLeg();
            using var loop = CreateTlsLoop(
                downstream,
                null,
                (_, callback) =>
                {
                    complete = callback;
                    return true;
                },
                (_, _) => new FakeLoopOriginLeg());
            downstream.Queue(ClientGet());
            loop.OnDownstreamReadable();
            complete!(new H2H1InlineOriginTlsDialResult(-1, null));
            Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
            StringAssert.Contains(loop.FailureReason, "HTTP/1 TLS origin dial failed");
        }

        {
            using var pair = new TlsPair();
            Action<H2H1InlineOriginTlsDialResult>? complete = null;
            var closed = new List<int>();
            var downstream = new FakeDownstreamLeg();
            using var loop = CreateTlsLoop(
                downstream,
                null,
                (_, callback) =>
                {
                    complete = callback;
                    return true;
                },
                (_, _) => new FakeLoopOriginLeg(),
                descriptor => closed.Add(descriptor));
            downstream.Queue(ClientGet());
            loop.OnDownstreamReadable();
            var unsupported = new H1InlineOriginTlsHandoff(
                new TlsTrafficKeys(pair.LegRead, pair.LegWrite, false, TlsAeadSuite.Aes128Gcm),
                Array.Empty<byte>(),
                Array.Empty<byte>(),
                SslProtocols.Tls12,
                default);
            complete!(new H2H1InlineOriginTlsDialResult(90, unsupported));
            CollectionAssert.AreEqual(new[] { 90 }, closed);
            Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
            StringAssert.Contains(loop.FailureReason, "not a TLS 1.3 AES-GCM session");
        }

        {
            using var pair = new TlsPair();
            Action<H2H1InlineOriginTlsDialResult>? complete = null;
            var closed = new List<int>();
            var downstream = new FakeDownstreamLeg();
            using var loop = CreateTlsLoop(
                downstream,
                null,
                (_, callback) =>
                {
                    complete = callback;
                    return true;
                },
                null,
                descriptor => closed.Add(descriptor));
            downstream.Queue(ClientGet());
            loop.OnDownstreamReadable();
            complete!(new H2H1InlineOriginTlsDialResult(91, Handoff(pair)));
            CollectionAssert.AreEqual(new[] { 91 }, closed);
            Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
            StringAssert.Contains(loop.FailureReason, "No origin TLS leg factory is configured");
        }

        {
            using var pair = new TlsPair();
            Action<H2H1InlineOriginTlsDialResult>? complete = null;
            var closed = new List<int>();
            var downstream = new FakeDownstreamLeg();
            using var loop = CreateTlsLoop(
                downstream,
                null,
                (_, callback) =>
                {
                    complete = callback;
                    return true;
                },
                (_, _) => throw new InvalidOperationException("factory failed"),
                descriptor => closed.Add(descriptor));
            downstream.Queue(ClientGet());
            loop.OnDownstreamReadable();
            complete!(new H2H1InlineOriginTlsDialResult(92, Handoff(pair)));
            CollectionAssert.AreEqual(new[] { 92 }, closed);
            Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
            StringAssert.Contains(loop.FailureReason, "could not be created");
        }

        {
            using var pair = new TlsPair();
            var closed = new List<int>();
            var downstream = new FakeDownstreamLeg();
            using var loop = CreateTlsLoop(
                downstream,
                null,
                (_, _) => true,
                (_, _) => new FakeLoopOriginLeg(),
                descriptor => closed.Add(descriptor));
            loop.OnOriginTlsDialCompleted(999, new H2H1InlineOriginTlsDialResult(93, Handoff(pair)));
            CollectionAssert.AreEqual(new[] { 93 }, closed);
        }

        {
            using var pair = new TlsPair();
            var closed = new List<int>();
            var downstream = new FakeDownstreamLeg();
            var loop = CreateTlsLoop(
                downstream,
                null,
                (_, _) => true,
                (_, _) => new FakeLoopOriginLeg(),
                descriptor => closed.Add(descriptor));
            loop.Dispose();
            loop.OnOriginTlsDialCompleted(1, new H2H1InlineOriginTlsDialResult(94, Handoff(pair)));
            CollectionAssert.AreEqual(new[] { 94 }, closed);
        }
    }

    [TestMethod]
    public void Loop_TlsOrigin_StalePooledLegRetriesOnceWithFreshDial()
    {
        using var pair = new TlsPair();
        var key = H2H1InlineOriginKey.FromSockAddrIn(OriginAddress);
        using var pool = new H2H1InlineOriginPool(capacity: 4);
        var stale = new PoolingFakeOriginLeg { ClosedOnWrite = true };
        Assert.IsTrue(pool.TryReturnTls(key, 44, stale));

        var downstream = new FakeDownstreamLeg();
        var dials = new List<(int RequestId, Action<H2H1InlineOriginTlsDialResult> Callback)>();
        var fresh = new FakeLoopOriginLeg();
        var factoryCalls = 0;
        using var loop = CreateTlsLoop(
            downstream,
            pool,
            (requestId, callback) =>
            {
                dials.Add((requestId, callback));
                return true;
            },
            (descriptor, handoff) =>
            {
                factoryCalls++;
                Assert.AreEqual(55, descriptor);
                return fresh;
            });

        downstream.Queue(ClientGet("/stale"));
        loop.OnDownstreamReadable();

        Assert.IsTrue(stale.WasClosed, "A stale pooled TLS leg must be closed before retrying.");
        Assert.AreEqual(1, dials.Count, "A stale pooled TLS leg must trigger exactly one fresh dial.");
        Assert.AreEqual(0, factoryCalls);
        dials[0].Callback(new H2H1InlineOriginTlsDialResult(55, Handoff(pair)));

        Assert.AreEqual(1, factoryCalls);
        StringAssert.Contains(fresh.WrittenText, "GET /stale HTTP/1.1\r\n");
        fresh.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        loop.OnOriginReadable();
        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
    }

    [TestMethod]
    public void Loop_TlsOrigin_RetryExhaustedFailsWhenFreshLegCloses()
    {
        using var pair = new TlsPair();
        var key = H2H1InlineOriginKey.FromSockAddrIn(OriginAddress);
        using var pool = new H2H1InlineOriginPool(capacity: 4);
        var stale = new PoolingFakeOriginLeg { ClosedOnWrite = true };
        Assert.IsTrue(pool.TryReturnTls(key, 45, stale));

        var downstream = new FakeDownstreamLeg();
        var dials = new List<(int RequestId, Action<H2H1InlineOriginTlsDialResult> Callback)>();
        var fresh = new FakeLoopOriginLeg { ClosedOnWrite = true };
        var loop = CreateTlsLoop(
            downstream,
            pool,
            (requestId, callback) =>
            {
                dials.Add((requestId, callback));
                return true;
            },
            (_, _) => fresh);

        downstream.Queue(ClientGet("/exhaust"));
        loop.OnDownstreamReadable();
        Assert.AreEqual(1, dials.Count);
        dials[0].Callback(new H2H1InlineOriginTlsDialResult(56, Handoff(pair)));

        Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
        StringAssert.Contains(loop.FailureReason, "closed while the request was being written");
        Assert.IsTrue(fresh.WriteCalls >= 1);
        loop.Dispose();
        Assert.IsTrue(fresh.WasClosed, "Disposing the failed loop must close the fresh dial leg.");
    }

    [TestMethod]
    public void Loop_TlsOrigin_PooledLegThatWroteBeforeClosingDoesNotRetry()
    {
        var key = H2H1InlineOriginKey.FromSockAddrIn(OriginAddress);
        using var pool = new H2H1InlineOriginPool(capacity: 4);
        var stale = new PoolingFakeOriginLeg
        {
            WriteChunkLimit = 8,
            CloseAfterFirstChunk = true,
        };
        Assert.IsTrue(pool.TryReturnTls(key, 46, stale));

        var downstream = new FakeDownstreamLeg();
        var dialCalls = 0;
        var loop = CreateTlsLoop(
            downstream,
            pool,
            (_, _) =>
            {
                dialCalls++;
                return true;
            },
            (_, _) => new FakeLoopOriginLeg());

        downstream.Queue(ClientGet("/dirty"));
        loop.OnDownstreamReadable();

        Assert.AreEqual(0, dialCalls, "A pooled leg that already wrote bytes must not be retried.");
        Assert.AreEqual(H2H1InlineLoopState.Failed, loop.State);
        StringAssert.Contains(loop.FailureReason, "closed while the request was being written");
        Assert.IsTrue(stale.WriteCalls >= 2, "The pooled leg must have written one chunk before closing.");
        loop.Dispose();
        Assert.IsTrue(stale.WasClosed);
    }

    [TestMethod]
    public void DialResult_DisposeLateClosesDescriptorAndDisposesKeys()
    {
        var closed = new List<int>();
        new H2H1InlineOriginTlsDialResult(-1, null).DisposeLate(null);
        new H2H1InlineOriginTlsDialResult(9, null).DisposeLate(descriptor => closed.Add(descriptor));
        using var pair = new TlsPair();
        new H2H1InlineOriginTlsDialResult(10, Handoff(pair)).DisposeLate(descriptor => closed.Add(descriptor));
        CollectionAssert.AreEqual(new[] { 9, 10 }, closed);
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task ProxyServerOriginTlsDialer_RejectsNullsAndCompletesFailedDial()
    {
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 1,
            ForwardCleartext = false,
        };
        Assert.ThrowsException<ArgumentNullException>(
            () => new ProxyServerOriginTlsDialer(null!, endpoint, "127.0.0.1", 1));
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        Assert.ThrowsException<ArgumentNullException>(
            () => new ProxyServerOriginTlsDialer(server, null!, "127.0.0.1", 1));

        var dialer = new ProxyServerOriginTlsDialer(server, endpoint, "127.0.0.1", 1);
        var completed = new TaskCompletionSource<H2H1InlineOriginTlsDialResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        dialer.Start(7, result => completed.TrySetResult(result));
        var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(-1, result.Descriptor);
        Assert.IsNull(result.Handoff);
    }

    [TestMethod]
    public void Leg_RejectsInvalidHandoffAndOversizedReadahead()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        var invalid = new H1InlineOriginTlsHandoff(
            default, Array.Empty<byte>(), Array.Empty<byte>(), SslProtocols.Tls13, default);
        Assert.ThrowsException<ArgumentException>(() => new H2H1InlineOriginTlsLeg(1, invalid, ops));

        var keys = new TlsTrafficKeys(pair.LegRead, pair.LegWrite, false, TlsAeadSuite.Aes128Gcm);
        var oversizedCipher = new H1InlineOriginTlsHandoff(
            keys,
            new byte[H2H1InlineConnectionState.BufferBytes + 1],
            Array.Empty<byte>(),
            SslProtocols.Tls13,
            default);
        Assert.ThrowsException<ArgumentException>(() => new H2H1InlineOriginTlsLeg(1, oversizedCipher, ops));

        var oversizedPlain = new H1InlineOriginTlsHandoff(
            keys,
            Array.Empty<byte>(),
            new byte[H2H1InlineConnectionState.BufferBytes + 1],
            SslProtocols.Tls13,
            default);
        Assert.ThrowsException<ArgumentException>(() => new H2H1InlineOriginTlsLeg(1, oversizedPlain, ops));
    }

    [TestMethod]
    public void Leg_Read_RecvEofAndErrorFailClosed()
    {
        using (var pair = new TlsPair())
        {
            var ops = new FakeOps { RecvReturnsEof = true };
            var leg = new H2H1InlineOriginTlsLeg(21, Handoff(pair), ops);
            Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.Read(new byte[16], out var read));
            Assert.AreEqual(0, read);
            CollectionAssert.Contains(ops.Closed, 21);
            Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.Read(new byte[16], out _));
            Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.Write("x"u8, out var written));
            Assert.AreEqual(0, written);
            CollectionAssert.AreEqual(new[] { 21 }, ops.Closed);
            leg.Close();
            CollectionAssert.AreEqual(new[] { 21 }, ops.Closed);
        }

        using (var pair = new TlsPair())
        {
            var ops = new FakeOps { RecvErrorCode = -32 };
            var leg = new H2H1InlineOriginTlsLeg(22, Handoff(pair), ops);
            Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.Read(new byte[16], out var read));
            Assert.AreEqual(0, read);
            CollectionAssert.Contains(ops.Closed, 22);
        }
    }

    [TestMethod]
    public void Leg_Read_RejectsMalformedAndUnknownRecords()
    {
        var cases = new List<Func<TlsPair, byte[]>>
        {
            pair =>
            {
                var record = Protect(pair.PeerWrite, 23, "hello"u8);
                record[^1] ^= 0x5a;
                return record;
            },
            _ =>
            {
                var length = TlsRecordProtector.MaxCiphertext + 1;
                return new byte[] { 23, 3, 3, (byte)(length >> 8), (byte)length };
            },
            pair => Protect(pair.PeerWrite, 20, new byte[] { 1 }),
            pair => Protect(pair.PeerWrite, 22, ReadOnlySpan<byte>.Empty),
            pair => Protect(pair.PeerWrite, 22, new byte[] { 4, 0, 0 }),
            pair => Protect(pair.PeerWrite, 22, new byte[] { 4, 0, 0, 5, 0 }),
            pair => Protect(pair.PeerWrite, 22, new byte[] { 4, 0 }),
            pair => Protect(pair.PeerWrite, 22, new byte[] { 1, 0, 0, 0 }),
        };

        var index = 0;
        foreach (var build in cases)
        {
            using var pair = new TlsPair();
            var ops = new FakeOps();
            var leg = new H2H1InlineOriginTlsLeg(23, Handoff(pair), ops);
            ops.Queue(build(pair));
            Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.Read(new byte[64], out var read),
                "Malformed record case " + index + " must fail closed.");
            Assert.AreEqual(0, read);
            CollectionAssert.Contains(ops.Closed, 23);
            index++;
        }
    }

    [TestMethod]
    public void Leg_Read_EmptyApplicationRecordIsSkippedThenWouldBlock()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        var leg = new H2H1InlineOriginTlsLeg(24, Handoff(pair), ops);
        ops.Queue(Protect(pair.PeerWrite, 23, ReadOnlySpan<byte>.Empty));

        Assert.AreEqual(H2H1InlineIoStatus.WouldBlock, leg.Read(new byte[16], out var read));
        Assert.AreEqual(0, read);
        Assert.AreEqual(0, ops.Closed.Count);
    }

    [TestMethod]
    public void Leg_Read_CompactsPartialCipherAndResumes()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        var leg = new H2H1InlineOriginTlsLeg(25, Handoff(pair), ops);
        var first = Protect(pair.PeerWrite, 23, "Hello"u8);
        var second = Protect(pair.PeerWrite, 23, "World"u8);
        var head = first.Concat(second.AsSpan(0, 5).ToArray()).ToArray();
        ops.Queue(head);

        var destination = new byte[64];
        Assert.AreEqual(H2H1InlineIoStatus.Progress, leg.Read(destination, out var firstRead));
        Assert.AreEqual("Hello", Encoding.ASCII.GetString(destination, 0, firstRead));

        ops.Queue(second.AsSpan(5).ToArray());
        Assert.AreEqual(H2H1InlineIoStatus.Progress, leg.Read(destination, out var secondRead));
        Assert.AreEqual("World", Encoding.ASCII.GetString(destination, 0, secondRead));

        Assert.AreEqual(H2H1InlineIoStatus.WouldBlock, leg.Read(destination, out var emptyRead));
        Assert.AreEqual(0, emptyRead);
        Assert.AreEqual(0, ops.Closed.Count);
    }

    [TestMethod]
    public void Leg_Write_UnacknowledgedPendingFlushReportsWrittenBytes()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps { SendWouldBlock = true };
        using var leg = new H2H1InlineOriginTlsLeg(26, Handoff(pair), ops);
        var source = "GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray();

        Assert.AreEqual(H2H1InlineIoStatus.WouldBlock, leg.Write(source, out var first));
        Assert.AreEqual(0, first);
        Assert.IsFalse(leg.CanPool(), "A pending protected record must keep the leg out of the pool.");

        ops.SendWouldBlock = false;
        Assert.AreEqual(H2H1InlineIoStatus.Progress, leg.Write(ReadOnlySpan<byte>.Empty, out var flushed));
        Assert.AreEqual(source.Length, flushed);

        var sent = ops.Sent.ToArray();
        var result = pair.PeerRead.TryUnprotect(sent);
        Assert.IsTrue(result.Success);
        CollectionAssert.AreEqual(source, sent.AsSpan(result.ContentOffset, result.ContentLength).ToArray());
        Assert.IsTrue(leg.CanPool());
        Assert.AreEqual(H2H1InlineIoStatus.Progress, leg.Write(ReadOnlySpan<byte>.Empty, out var none));
        Assert.AreEqual(0, none);
    }

    [TestMethod]
    public void Leg_Write_SendErrorAndPendingFlushErrorFailClosed()
    {
        using (var pair = new TlsPair())
        {
            var ops = new FakeOps { SendErrorCode = -32 };
            var leg = new H2H1InlineOriginTlsLeg(27, Handoff(pair), ops);
            Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.Write("x"u8, out var written));
            Assert.AreEqual(0, written);
            CollectionAssert.AreEqual(new[] { 27 }, ops.Closed);
        }

        using (var pair = new TlsPair())
        {
            var ops = new FakeOps { SendChunkLimit = 7 };
            var leg = new H2H1InlineOriginTlsLeg(28, Handoff(pair), ops);
            var source = "GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray();
            Assert.AreEqual(H2H1InlineIoStatus.Progress, leg.Write(source, out var first));
            Assert.AreEqual(source.Length, first);
            ops.SendChunkLimit = 0;
            ops.SendErrorCode = -32;
            Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.Write(ReadOnlySpan<byte>.Empty, out _));
            CollectionAssert.AreEqual(new[] { 28 }, ops.Closed);
        }
    }

    [TestMethod]
    public void DefaultShardOpsWakeCapabilitiesAreNoOps()
    {
        IH2H1InlineShardOps ops = new FakeOps();
        Assert.AreEqual(-1, ops.CreateWake());
        ops.Wake(-1);
        ops.DrainWake(-1);
    }

    [TestMethod]
    public void Shard_TlsOriginDial_CompletesViaWakeAndReusesOrigin()
    {
        using var clientPair = new TlsPair();
        using var originPair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeLoopOriginLeg();
        var dialer = new FakeTlsDialer();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originTls: true,
            originTlsDialer: dialer,
            originTlsLegFactory: (descriptor, handoff) =>
            {
                Assert.AreEqual(70, descriptor);
                Assert.IsTrue(H1InlineConnection.IsSupportedOriginTlsHandoff(handoff, out _));
                return origin;
            });
        var wakeBefore = ops.WakeCalls;
        shard.Wake();
        Assert.AreEqual(wakeBefore + 1, ops.WakeCalls, "The shard wake must signal the wake descriptor.");

        Assert.IsTrue(shard.OfferTls(9, DownstreamHandoff(clientPair, plaintext: ClientGet("/dial"))));
        Assert.AreEqual(1, dialer.StartCalls);
        Assert.AreEqual(1, dialer.LastRequestId);
        Assert.AreEqual(wakeBefore + 2, ops.WakeCalls, "The first admitted slot must wake the shard.");
        Assert.IsTrue(ops.Registered.Contains(9));

        dialer.Callback!(new H2H1InlineOriginTlsDialResult(70, Handoff(originPair)));

        Assert.AreEqual(wakeBefore + 3, ops.WakeCalls, "An off-shard completion must wake the shard.");
        shard.Dispatch(700, read: true, write: false);
        Assert.AreEqual(1, ops.DrainCalls);
        StringAssert.Contains(origin.WrittenText, "GET /dial HTTP/1.1\r\n");
        Assert.IsTrue(ops.Registered.Contains(70), "The attached TLS origin must register in epoll.");
        Assert.IsTrue((ops.Events[70] & LinuxEpollNative.EpollIn) != 0);

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        shard.Dispatch(70, read: true, write: false);
        Assert.AreEqual(H2H1InlineLoopState.Completed, shard.Loops[0].State, shard.Loops[0].FailureReason);
        Assert.IsFalse(ops.Registered.Contains(70), "A pooled TLS origin must leave epoll.");
        Assert.IsTrue(ops.Sent.Count > TlsRecordProtector.HeaderLength);
    }

    [TestMethod]
    public void Shard_TlsOrigin_LateCompletionAfterDisposeClosesDescriptor()
    {
        using var clientPair = new TlsPair();
        using var originPair = new TlsPair();
        var ops = new FakeShardOps();
        var dialer = new FakeTlsDialer();
        var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originTls: true,
            originTlsDialer: dialer,
            originTlsLegFactory: (_, _) => new FakeLoopOriginLeg());
        Assert.IsTrue(shard.OfferTls(9, DownstreamHandoff(clientPair, plaintext: ClientGet())));
        var callback = dialer.Callback!;
        shard.Dispose();
        var wakes = ops.WakeCalls;
        callback(new H2H1InlineOriginTlsDialResult(88, Handoff(originPair)));

        CollectionAssert.Contains(ops.Closed, 88);
        Assert.AreEqual(wakes, ops.WakeCalls, "A completion after dispose must not wake the shard.");
    }

    [TestMethod]
    public void Shard_TlsOrigin_QueuedCompletionIsDrainedOnDispose()
    {
        using var clientPair = new TlsPair();
        using var originPair = new TlsPair();
        var ops = new FakeShardOps();
        var dialer = new FakeTlsDialer();
        var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originTls: true,
            originTlsDialer: dialer,
            originTlsLegFactory: (_, _) => new FakeLoopOriginLeg());
        Assert.IsTrue(shard.OfferTls(9, DownstreamHandoff(clientPair, plaintext: ClientGet())));
        Assert.AreEqual(1, ops.WakeCalls, "The first admitted slot must wake the shard.");
        dialer.Callback!(new H2H1InlineOriginTlsDialResult(87, Handoff(originPair)));
        Assert.AreEqual(2, ops.WakeCalls, "The off-shard completion must wake the shard.");

        shard.Dispose();

        CollectionAssert.Contains(ops.Closed, 87);
    }

    [TestMethod]
    public void Shard_TlsOrigin_CompletionForGoneSlotClosesDescriptor()
    {
        using var clientPair = new TlsPair();
        using var originPair = new TlsPair();
        var ops = new FakeShardOps();
        var dialer = new FakeTlsDialer();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originTls: true,
            originTlsDialer: dialer,
            originTlsLegFactory: (_, _) => new FakeLoopOriginLeg());
        Assert.IsTrue(shard.OfferTls(9, DownstreamHandoff(clientPair, plaintext: ClientGet())));
        ops.RecvReturnsEof = true;
        shard.Dispatch(9, read: true, write: false);
        Assert.AreEqual(0, shard.Count, "The failed client slot must be removed before the late completion.");

        dialer.Callback!(new H2H1InlineOriginTlsDialResult(89, Handoff(originPair)));
        shard.ProcessOriginTlsCompletions();

        CollectionAssert.Contains(ops.Closed, 89);
    }

    [TestMethod]
    public void Shard_TlsOrigin_FailedCompletionRemovesFailedLoop()
    {
        using var clientPair = new TlsPair();
        var ops = new FakeShardOps();
        var dialer = new FakeTlsDialer();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originTls: true,
            originTlsDialer: dialer,
            originTlsLegFactory: (_, _) => new FakeLoopOriginLeg());
        Assert.IsTrue(shard.OfferTls(9, DownstreamHandoff(clientPair, plaintext: ClientGet())));
        dialer.Callback!(new H2H1InlineOriginTlsDialResult(-1, null));
        shard.Dispatch(700, read: true, write: false);

        Assert.AreEqual(0, shard.Count, "A failed TLS dial completion must remove the failed loop from the shard.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FlagOn_LinuxLoopback_H2TlsClientToH1TlsOrigin_CompletesGet()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 origin-TLS shard is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        using var cert = CreateCert();
        using var originListener = new TcpListener(IPAddress.Loopback, 0);
        originListener.Start();
        var originPort = ((IPEndPoint)originListener.LocalEndpoint).Port;
        using var originCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var originTask = Task.Run(async () =>
        {
            using var originClient = await originListener.AcceptTcpClientAsync(originCancellation.Token);
            using var originTls = new TlsStream(originClient.GetStream(), leaveInnerStreamOpen: false);
            await originTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, originCancellation.Token);
            using var reader = new StreamReader(originTls, Encoding.ASCII, false, 1024, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(originCancellation.Token);
            Assert.IsNotNull(requestLine);
            StringAssert.StartsWith(requestLine, "GET /hello HTTP/1.1");
            string? line;
            do
            {
                line = await reader.ReadLineAsync(originCancellation.Token);
            }
            while (!string.IsNullOrEmpty(line));

            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
            await originTls.WriteAsync(response, originCancellation.Token);
            await originTls.FlushAsync(originCancellation.Token);
        });

        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        server.CertificateManager.SaveFakeCertificates = false;
        server.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = true;
            return Task.CompletedTask;
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = false,
            GenericCertificate = cert,
        };
        endpoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        server.AddEndPoint(endpoint);
        server.Start();
        try
        {
            Assert.IsTrue(server.HasInlineH2ReactorFor(endpoint),
                "the flag on must start the origin-TLS H2 shard registry for the listener");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, endpoint.Port);
            using var clientTls = new TlsStream(client.GetStream(), leaveInnerStreamOpen: false);
            await clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            }, originCancellation.Token);
            Assert.AreEqual(SslApplicationProtocol.Http2, clientTls.NegotiatedApplicationProtocol);

            await clientTls.WriteAsync(ClientGet("/hello", "localhost"), originCancellation.Token);
            await clientTls.FlushAsync(originCancellation.Token);

            var responseBytes = new List<byte>();
            var frames = new List<(Http2FrameType Type, Http2FrameFlag Flags, int StreamId, byte[] Payload)>();
            var buffer = new byte[4096];
            while (!frames.Any(f => f.Type == Http2FrameType.Data && f.StreamId == 1
                    && (f.Flags & Http2FrameFlag.EndStream) != 0))
            {
                var read = await clientTls.ReadAsync(buffer.AsMemory(), originCancellation.Token);
                Assert.IsTrue(read > 0, "The client must receive the relayed H2 response frames.");
                for (var i = 0; i < read; i++)
                    responseBytes.Add(buffer[i]);
                ParseCompleteFrames(responseBytes, frames);
            }

            var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
            Assert.AreEqual(1, data.Count);
            Assert.AreEqual("ok", Encoding.ASCII.GetString(data[0].Payload));
            var headers = DecodeHeaders(frames.First(f => f.Type == Http2FrameType.Headers && f.StreamId == 1).Payload);
            Assert.IsTrue(headers.Contains((":status", "200")));
            await originTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(1, server.InlineH2AdmittedConnectionCount,
                "the loopback H2 TLS client must have entered the inline H2 shard");
        }
        finally
        {
            originCancellation.Cancel();
            server.Stop();
            originListener.Stop();
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    public void Leg_Read_FullCipherBufferWithoutCompleteRecordFailsClosed()
    {
        using var pair = new TlsPair();
        var ops = new FakeOps();
        using var leg = new H2H1InlineOriginTlsLeg(29, Handoff(pair), ops);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var cipherField = typeof(H2H1InlineOriginTlsLeg).GetField("cipher", flags)!;
        var originalCipher = (byte[])cipherField.GetValue(leg)!;
        byte[] smallCipher = Http2WireBufferPool.Shared.Rent(16);
        smallCipher[0] = 23;
        smallCipher[1] = 3;
        smallCipher[2] = 3;
        smallCipher[3] = 0;
        smallCipher[4] = 255;
        cipherField.SetValue(leg, smallCipher);
        typeof(H2H1InlineOriginTlsLeg).GetField("cipherEnd", flags)!.SetValue(leg, smallCipher.Length);

        Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.Read(new byte[16], out var read));
        Http2WireBufferPool.Shared.Return(originalCipher);
        Assert.AreEqual(0, read);
        CollectionAssert.Contains(ops.Closed, 29, "a full cipher buffer with an incomplete record must close the leg");
    }

    [TestMethod]
    public void Loop_TlsOrigin_RequestIdWrapSkipsZero()
    {
        var downstream = new FakeDownstreamLeg();
        var requestIds = new List<int>();
        using var loop = CreateTlsLoop(
            downstream,
            null,
            (requestId, _) =>
            {
                requestIds.Add(requestId);
                return true;
            },
            (_, _) => new FakeLoopOriginLeg());
        typeof(H2H1InlineLoop).GetField("nextOriginTlsRequestId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(loop, -1);

        downstream.Queue(ClientGet("/wrap"));
        loop.OnDownstreamReadable();

        Assert.AreEqual(1, requestIds.Count, "the loop must start one origin TLS dial");
        Assert.AreEqual(1, requestIds[0], "the request id increment must skip zero after wrapping");
    }

    private static void ParseCompleteFrames(
        List<byte> wire,
        List<(Http2FrameType Type, Http2FrameFlag Flags, int StreamId, byte[] Payload)> frames)
    {
        while (wire.Count >= 9)
        {
            var length = (wire[0] << 16) | (wire[1] << 8) | wire[2];
            var total = 9 + length;
            if (wire.Count < total)
                return;

            var type = (Http2FrameType)wire[3];
            var flags = (Http2FrameFlag)wire[4];
            var streamId = ((wire[5] & 0x7f) << 24)
                | (wire[6] << 16)
                | (wire[7] << 8)
                | wire[8];
            frames.Add((type, flags, streamId, wire.GetRange(9, length).ToArray()));
            wire.RemoveRange(0, total);
        }
    }
}
