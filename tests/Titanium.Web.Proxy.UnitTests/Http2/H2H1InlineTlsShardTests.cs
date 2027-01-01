using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Text;
using System.Threading;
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
public class H2H1InlineTlsShardTests
{
    private static readonly byte[] OriginAddress = new byte[H1InlineNative.SockAddrInBytes];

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
            ClientWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            ProxyRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            ProxyWrite = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            ClientRead = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        }

        internal TlsRecordProtector ClientWrite { get; }

        internal TlsRecordProtector ClientRead { get; }

        internal TlsRecordProtector ProxyRead { get; }

        internal TlsRecordProtector ProxyWrite { get; }

        public void Dispose()
        {
            ClientWrite.Dispose();
            ClientRead.Dispose();
            ProxyRead.Dispose();
            ProxyWrite.Dispose();
        }
    }

    private sealed class FakeShardOps : IH2H1InlineShardOps
    {
        private readonly Queue<byte> inbound = new();

        internal List<byte> Sent { get; } = new();

        internal bool SendWouldBlock { get; set; }

        internal int RegisterCalls { get; private set; }

        internal int ModifyCalls { get; private set; }

        internal Dictionary<int, uint> Events { get; } = new();

        internal HashSet<int> Registered { get; } = new();

        internal List<int> Removed { get; } = new();

        internal List<int> Closed { get; } = new();

        internal int WakeCalls { get; private set; }

        internal bool RecvReturnsEof { get; set; }

        internal byte[] SentBytes => Sent.ToArray();

        internal void Queue(byte[] data)
        {
            foreach (var value in data)
                inbound.Enqueue(value);
        }

        public bool Register(int descriptor, uint events)
        {
            RegisterCalls++;
            Events[descriptor] = events;
            Registered.Add(descriptor);
            return true;
        }

        public bool Modify(int descriptor, uint events)
        {
            ModifyCalls++;
            Events[descriptor] = events;
            return true;
        }

        public void Remove(int descriptor)
        {
            Removed.Add(descriptor);
            Registered.Remove(descriptor);
        }

        public void Close(int descriptor)
        {
            Closed.Add(descriptor);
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

            for (var i = 0; i < buffer.Length; i++)
                Sent.Add(buffer[i]);
            return new H1InlineIoResult(buffer.Length, 0);
        }

        public int RecvFlags => 0;

        public int SendFlags => 0;

        public int CreateWake() => 77;

        public void Wake(int wakeDescriptor) => WakeCalls++;

        public void DrainWake(int wakeDescriptor)
        {
        }
    }

    private sealed class FakeOriginLeg : IH2H1InlineOriginLeg
    {
        private readonly Queue<byte> readable = new();
        private readonly List<byte> written = new();

        internal int WriteCalls { get; private set; }

        internal int ReadCalls { get; private set; }

        internal bool WasClosed { get; private set; }

        internal string WrittenText => Encoding.ASCII.GetString(written.ToArray());

        internal void QueueResponse(string text)
        {
            foreach (var value in Encoding.ASCII.GetBytes(text))
                readable.Enqueue(value);
        }

        public H2H1InlineIoStatus Write(ReadOnlySpan<byte> source, out int writtenCount)
        {
            WriteCalls++;
            for (var i = 0; i < source.Length; i++)
                written.Add(source[i]);
            writtenCount = source.Length;
            return H2H1InlineIoStatus.Progress;
        }

        public H2H1InlineIoStatus Read(Span<byte> destination, out int read)
        {
            ReadCalls++;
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

        public void Close() => WasClosed = true;
    }

    private sealed class FakeImmediateDialOps : IH2H1InlineOriginDialOps
    {
        private readonly int descriptor;

        internal FakeImmediateDialOps(int descriptor)
        {
            this.descriptor = descriptor;
        }

        internal List<int> Closed { get; } = new();

        public int CreateSocket() => descriptor;

        public bool SetNonBlocking(int descriptor) => true;

        public int Connect(int descriptor, ReadOnlySpan<byte> address, out int error)
        {
            error = 0;
            return 0;
        }

        public bool ArmWrite(int descriptor) => true;

        public bool TryGetSocketError(int descriptor, out int error)
        {
            error = 0;
            return true;
        }

        public void Close(int descriptor) => Closed.Add(descriptor);
    }

    private sealed class SequentialDialOps : IH2H1InlineOriginDialOps
    {
        private readonly Queue<int> descriptors;

        internal SequentialDialOps(params int[] descriptors)
        {
            this.descriptors = new Queue<int>(descriptors);
        }

        public int CreateSocket() => descriptors.Count > 0
            ? descriptors.Dequeue()
            : throw new InvalidOperationException("Unexpected origin dial.");

        public bool SetNonBlocking(int descriptor) => true;

        public int Connect(int descriptor, ReadOnlySpan<byte> address, out int error)
        {
            error = 0;
            return 0;
        }

        public bool ArmWrite(int descriptor) => true;

        public bool TryGetSocketError(int descriptor, out int error)
        {
            error = 0;
            return true;
        }

        public void Close(int descriptor)
        {
        }
    }

    private sealed class ReusingFdDialOps : IH2H1InlineOriginDialOps
    {
        private readonly FakeShardOps shardOps;
        private readonly HashSet<int> open = new();
        private readonly int immediateCount;
        private int created;

        internal ReusingFdDialOps(FakeShardOps shardOps, int immediateCount)
        {
            this.shardOps = shardOps;
            this.immediateCount = immediateCount;
        }

        internal int LastDescriptor { get; private set; } = -1;

        internal bool InFlight { get; private set; }

        public int CreateSocket()
        {
            var fd = 100;
            while (open.Contains(fd))
                fd++;
            open.Add(fd);
            LastDescriptor = fd;
            InFlight = ++created > immediateCount;
            return fd;
        }

        public bool SetNonBlocking(int descriptor) => true;

        public int Connect(int descriptor, ReadOnlySpan<byte> address, out int error)
        {
            error = InFlight ? H1InlineNative.EinProgress : 0;
            return InFlight ? -1 : 0;
        }

        public bool ArmWrite(int descriptor) => shardOps.Register(descriptor, LinuxEpollNative.EpollOut);

        public bool TryGetSocketError(int descriptor, out int error)
        {
            error = 0;
            return true;
        }

        public void Close(int descriptor) => open.Remove(descriptor);
    }

    private sealed class FdOriginLeg : IH2H1InlineOriginLeg
    {
        private readonly FakeOriginLeg inner = new();
        private readonly ReusingFdDialOps dialOps;
        private readonly int descriptor;

        internal FdOriginLeg(ReusingFdDialOps dialOps, int descriptor)
        {
            this.dialOps = dialOps;
            this.descriptor = descriptor;
        }

        internal string WrittenText => inner.WrittenText;

        internal void QueueResponse(string text) => inner.QueueResponse(text);

        public H2H1InlineIoStatus Write(ReadOnlySpan<byte> source, out int written) => inner.Write(source, out written);

        public H2H1InlineIoStatus Read(Span<byte> destination, out int read) => inner.Read(destination, out read);

        public void Close()
        {
            inner.Close();
            dialOps.Close(descriptor);
        }
    }

    [TestMethod]
    public void ReusedOriginFd_OldSlotUntrackRemovesNewDialEpollRegistration()
    {
        using var pairA = new TlsPair();
        using var pairB = new TlsPair();
        var ops = new FakeShardOps();
        var legends = new Dictionary<int, FdOriginLeg>();
        var dialOps = new ReusingFdDialOps(ops, immediateCount: 128);
        using var shard = new H2H1InlineShard(ops, OriginAddress,
            originLegFactory: descriptor => legends[descriptor] = new FdOriginLeg(dialOps, descriptor),
            dialOps: dialOps, connectTimeoutMilliseconds: 5_000, nowMilliseconds: () => 1_000);

        var many = ClientRequests(Enumerable.Range(0, 128).Select(i => (2 * i + 1, "/s" + i)).ToArray());
        Assert.IsTrue(shard.OfferTls(9, Handoff(pairA, many)), "128 streams must be admitted.");
        Assert.IsTrue(shard.OfferTls(10, Handoff(pairB, ClientGet("/wait"))), "Waiter connection must be admitted.");
        Assert.AreEqual(128, legends.Count, "All 128 origins must be live.");
        Assert.IsTrue(legends.ContainsKey(100), "First origin must own fd 100.");

        legends[100].QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        shard.Dispatch(100, read: true, write: false);

        var reused = dialOps.LastDescriptor;
        Console.WriteLine($"fd={reused} inFlight={dialOps.InFlight} reuse={reused == 100} opsRegistered={ops.Registered.Contains(reused)} events={(ops.Events.TryGetValue(reused, out var ev) ? ev : 0)} removed=[{string.Join(",", ops.Removed)}] closed=[{string.Join(",", ops.Closed)}]");
        Assert.IsTrue(dialOps.InFlight && reused == 100, "The waiter's dial must reuse the just-closed origin fd 100.");
        Assert.IsTrue(ops.Registered.Contains(reused), "Reused fd lost its epoll registration after the old slot untracked raw fd 100.");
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

    private static byte[] ClientGet(string path = "/hello", string authority = "origin.test")
    {
        var bytes = new List<byte>();
        bytes.AddRange(H2H1InlineConnectionState.ClientPreface);
        bytes.AddRange(Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0, ReadOnlySpan<byte>.Empty));

        var encoder = new HpackEncoder(4096);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var header in new[]
                 {
                     (Name: ":method", Value: "GET"),
                     (Name: ":scheme", Value: "https"),
                     (Name: ":path", Value: path),
                     (Name: ":authority", Value: authority)
                 })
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
        bytes.AddRange(Frame(
            Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
            1,
            stream.ToArray()));
        return bytes.ToArray();
    }

    private static byte[] ClientRequests(params (int StreamId, string Path)[] requests)
    {
        var bytes = new List<byte>();
        bytes.AddRange(H2H1InlineConnectionState.ClientPreface);
        bytes.AddRange(Frame(Http2FrameType.Settings, (Http2FrameFlag)0, 0, ReadOnlySpan<byte>.Empty));

        var encoder = new HpackEncoder(4096);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var request in requests)
        {
            foreach (var header in new[]
                     {
                         (Name: ":method", Value: "GET"),
                         (Name: ":scheme", Value: "https"),
                         (Name: ":path", Value: request.Path),
                         (Name: ":authority", Value: "origin.test")
                     })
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
            bytes.AddRange(Frame(
                Http2FrameType.Headers,
                Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
                request.StreamId,
                stream.ToArray()));
            stream.SetLength(0);
            writer.Seek(0, SeekOrigin.Begin);
        }

        return bytes.ToArray();
    }

    private static byte[] ClientRequest(int streamId, string path)
    {
        var encoder = new HpackEncoder(4096);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var header in new[]
                 {
                     (Name: ":method", Value: "GET"),
                     (Name: ":scheme", Value: "https"),
                     (Name: ":path", Value: path),
                     (Name: ":authority", Value: "origin.test")
                 })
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
        return Frame(
            Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream,
            streamId,
            stream.ToArray());
    }

    private static byte[] Encrypt(TlsRecordProtector protector, byte[] plaintext)
    {
        var buffer = new byte[TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext];
        var length = protector.Protect(23, plaintext, buffer);
        return buffer.AsSpan(0, length).ToArray();
    }

    private static byte[] DecryptAll(TlsRecordProtector protector, byte[] wire)
    {
        var plaintext = new List<byte>();
        var offset = 0;
        while (offset + TlsRecordProtector.HeaderLength <= wire.Length)
        {
            var recordLength = (wire[offset + 3] << 8) | wire[offset + 4];
            var total = TlsRecordProtector.HeaderLength + recordLength;
            Assert.IsTrue(offset + total <= wire.Length, "Sent wire must contain complete TLS records.");
            var record = wire.AsSpan(offset, total).ToArray();
            var result = protector.TryUnprotect(record);
            Assert.IsTrue(result.Success, "The protected outbound record must decrypt with the peer protector.");
            plaintext.AddRange(record.AsSpan(result.ContentOffset, result.ContentLength).ToArray());
            offset += total;
        }

        Assert.AreEqual(wire.Length, offset);
        return plaintext.ToArray();
    }

    private static List<(Http2FrameType Type, Http2FrameFlag Flags, int StreamId, byte[] Payload)> ParseFrames(byte[] wire)
    {
        var frames = new List<(Http2FrameType Type, Http2FrameFlag Flags, int StreamId, byte[] Payload)>();
        var offset = 0;
        while (offset + 9 <= wire.Length)
        {
            var length = (wire[offset] << 16) | (wire[offset + 1] << 8) | wire[offset + 2];
            Assert.IsTrue(offset + 9 + length <= wire.Length);
            var type = (Http2FrameType)wire[offset + 3];
            var flags = (Http2FrameFlag)wire[offset + 4];
            var streamId = ((wire[offset + 5] & 0x7f) << 24)
                | (wire[offset + 6] << 16)
                | (wire[offset + 7] << 8)
                | wire[offset + 8];
            frames.Add((type, flags, streamId, wire[(offset + 9)..(offset + 9 + length)]));
            offset += 9 + length;
        }

        Assert.AreEqual(wire.Length, offset);
        return frames;
    }

    private static List<(string Name, string Value)> DecodeHeaders(byte[] block)
    {
        var decoder = new HpackDecoder(H2H1InlineConnectionState.BufferBytes, 4096);
        var listener = new RecordingHeaderListener();
        decoder.Decode(block, listener);
        Assert.IsFalse(decoder.EndHeaderBlock());
        return listener.Headers;
    }

    private static H1InlineTlsHandoff Handoff(TlsPair pair, byte[]? plaintext = null, byte[]? ciphertext = null) =>
        new(
            new TlsTrafficKeys(pair.ProxyRead, pair.ProxyWrite, false, TlsAeadSuite.Aes128Gcm),
            ciphertext ?? Array.Empty<byte>(),
            plaintext ?? Array.Empty<byte>(),
            SslProtocols.Tls13,
            default);

    [DataTestMethod]
    [DataRow(false, DisplayName = "PlaintextOnly")]
    [DataRow(true, DisplayName = "MixedPlaintextAndCiphertext")]
    public void OfferTls_PreBufferedHandoff_DrainsWithoutClientReadiness(bool mixed)
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeOriginLeg();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: _ => origin,
            dialOps: new FakeImmediateDialOps(50),
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000);

        var request = mixed ? ClientGet("/aaa", "a") : ClientGet();
        byte[] plaintext;
        byte[] ciphertext;
        if (mixed)
        {
            Assert.AreEqual(87, request.Length, "The repro split expects 58 plaintext bytes plus a 51-byte TLS record.");
            plaintext = request.AsSpan(0, 58).ToArray();
            ciphertext = Encrypt(pair.ClientWrite, request.AsSpan(58).ToArray());
            Assert.AreEqual(51, ciphertext.Length, "The mixed handoff must match the observed 58 plaintext / 51 ciphertext split.");
        }
        else
        {
            plaintext = request;
            ciphertext = Array.Empty<byte>();
        }

        Assert.IsTrue(shard.OfferTls(9, Handoff(pair, plaintext, ciphertext)));

        Assert.IsTrue(
            origin.WrittenText.StartsWith("GET ", StringComparison.Ordinal)
            && origin.WrittenText.Contains(" HTTP/1.1\r\n", StringComparison.Ordinal),
            "The pre-buffered handoff must be pumped without any client socket readiness. Got: " + origin.WrittenText);

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        shard.Dispatch(50, read: true, write: false);

        var loop = shard.Loops[0];
        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var frames = ParseFrames(DecryptAll(pair.ClientRead, ops.SentBytes));
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.AreEqual(1, data.Count, "The H2 response must be received for the pre-buffered handoff.");
        Assert.AreEqual("ok", Encoding.ASCII.GetString(data[0].Payload));
        var headers = DecodeHeaders(frames.First(f => f.Type == Http2FrameType.Headers && f.StreamId == 1).Payload);
        Assert.IsTrue(headers.Contains((":status", "200")));
    }

    [TestMethod]
    public void IdleShard_WaitsIndefinitely_AndOfferTlsWakes()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeOriginLeg();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: _ => origin,
            dialOps: new FakeImmediateDialOps(50),
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000);

        Assert.AreEqual(-1, shard.WaitTimeoutMilliseconds(1_000, 50),
            "An idle shard with no pending timer must block indefinitely.");

        Assert.IsTrue(shard.OfferTls(9, Handoff(pair)));
        Assert.AreEqual(1, ops.WakeCalls, "Offering the first connection must wake the idle shard.");
        Assert.AreEqual(50, shard.WaitTimeoutMilliseconds(1_000, 50),
            "A shard with an active connection must keep the 50 ms poll ceiling.");

        shard.Dispose();
        Assert.AreEqual(-1, shard.WaitTimeoutMilliseconds(1_000, 50),
            "Removing the last connection with no pending timer must return the shard to an indefinite wait.");
    }

    [TestMethod]
    public void OfferTls_WithFakeDetachedConnection_CompletesOneGet()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeOriginLeg();
        var dial = new FakeImmediateDialOps(50);
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: _ => origin,
            dialOps: dial,
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000);

        ops.Queue(Encrypt(pair.ClientWrite, ClientGet()));
        Assert.IsTrue(shard.OfferTls(9, Handoff(pair)));
        Assert.AreEqual(1, shard.Count);
        Assert.IsTrue(ops.RegisterCalls >= 1, "OfferTls must register the client descriptor.");

        shard.Dispatch(9, read: true, write: false);
        Assert.IsTrue(
            origin.WrittenText.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal),
            "The decrypted client GET must reach the origin. Got: " + origin.WrittenText);

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        shard.Dispatch(50, read: true, write: false);

        var loop = shard.Loops[0];
        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        var sent = ops.SentBytes;
        Assert.IsTrue(sent.Length > TlsRecordProtector.HeaderLength, "The response must be written as a TLS record.");
        Assert.AreEqual((byte)23, sent[0], "Outbound frames must be TLS application-data records.");
        Assert.AreEqual((byte)3, sent[1]);
        Assert.AreEqual((byte)3, sent[2]);

        var frames = ParseFrames(DecryptAll(pair.ClientRead, sent));
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("ok", Encoding.ASCII.GetString(data[0].Payload));
        Assert.IsTrue((data[0].Flags & Http2FrameFlag.EndStream) != 0);
        var headers = DecodeHeaders(frames.First(f => f.Type == Http2FrameType.Headers && f.StreamId == 1).Payload);
        Assert.IsTrue(headers.Contains((":status", "200")));
    }

    [TestMethod]
    public void TwoConcurrentStreams_FirstOriginReadinessIsStillDispatchedAfterSecondConnects()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origins = new Dictionary<int, FakeOriginLeg>();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: descriptor =>
            {
                var leg = new FakeOriginLeg();
                origins[descriptor] = leg;
                return leg;
            },
            dialOps: new SequentialDialOps(60, 61),
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000);

        ops.Queue(Encrypt(pair.ClientWrite, ClientRequests((1, "/one"), (3, "/two"))));
        Assert.IsTrue(shard.OfferTls(9, Handoff(pair)));
        shard.Dispatch(9, read: true, write: false);

        Assert.IsTrue(origins.ContainsKey(60), "The first stream must own origin 60.");
        Assert.IsTrue(origins.ContainsKey(61), "The second stream must own origin 61.");

        origins[60].QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\none");
        shard.Dispatch(60, read: true, write: false);

        var frames = ParseFrames(DecryptAll(pair.ClientRead, ops.SentBytes));
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.AreEqual(1, data.Count, "Readiness on the first origin must still be dispatched after the second connects.");
        Assert.AreEqual("one", Encoding.ASCII.GetString(data[0].Payload));
    }

    [TestMethod]
    public void FirstOriginInterest_IsUpdatedWhileLatestAndClearedWhenReleased()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origins = new Dictionary<int, FakeOriginLeg>();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: descriptor =>
            {
                var leg = new FakeOriginLeg();
                origins[descriptor] = leg;
                return leg;
            },
            dialOps: new SequentialDialOps(60, 61),
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000);

        ops.Queue(Encrypt(pair.ClientWrite, ClientRequests((1, "/one"), (3, "/two"))));
        Assert.IsTrue(shard.OfferTls(9, Handoff(pair)));
        shard.Dispatch(9, read: true, write: false);

        Assert.IsTrue((ops.Events[60] & LinuxEpollNative.EpollIn) != 0, "The first origin must keep its read interest after the second origin connects.");
        Assert.IsTrue((ops.Events[61] & LinuxEpollNative.EpollIn) != 0, "The second origin must also arm its read interest.");

        origins[60].QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\none");
        shard.Dispatch(60, read: true, write: false);

        CollectionAssert.Contains(ops.Removed, 60, "Releasing the first origin must clear its epoll interest instead of leaving it stale.");
        Assert.IsTrue((ops.Events[61] & LinuxEpollNative.EpollIn) != 0, "The sibling origin must keep its read interest.");
    }

    [TestMethod]
    public void PoolReturn_ClearsEpollInterest_AndReuseReappliesInterest()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeOriginLeg();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: _ => origin,
            dialOps: new SequentialDialOps(50),
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000);

        ops.Queue(Encrypt(pair.ClientWrite, ClientRequests((1, "/one"))));
        Assert.IsTrue(shard.OfferTls(9, Handoff(pair)));
        shard.Dispatch(9, read: true, write: false);
        Assert.IsTrue((ops.Events[50] & LinuxEpollNative.EpollIn) != 0);

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\none");
        shard.Dispatch(50, read: true, write: false);
        Assert.AreEqual(H2H1InlineLoopState.Completed, shard.Loops[0].State, shard.Loops[0].FailureReason);
        CollectionAssert.Contains(ops.Removed, 50, "Returning the origin to the pool must delete its epoll interest.");
        Assert.IsFalse(ops.Registered.Contains(50), "A pooled origin must not remain registered in epoll.");

        ops.Queue(Encrypt(pair.ClientWrite, ClientRequest(3, "/two")));
        shard.Dispatch(9, read: true, write: false);
        Assert.IsTrue(ops.Registered.Contains(50), "Reusing a pooled origin must re-register it in epoll.");
        Assert.IsTrue((ops.Events[50] & LinuxEpollNative.EpollIn) != 0, "Reusing a pooled origin must re-apply read interest.");
    }

    [TestMethod]
    public void OfferTls_RejectsInvalidDescriptorOrFullShard()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeOriginLeg();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: _ => origin,
            dialOps: new FakeImmediateDialOps(51),
            maxConnections: 1);

        Assert.IsFalse(shard.OfferTls(-1, Handoff(pair)));
        Assert.IsTrue(shard.OfferTls(9, Handoff(pair)));
        Assert.IsFalse(shard.OfferTls(10, Handoff(pair)), "A full shard must decline so the session path can take it.");
    }

    [TestMethod]
    public void TlsDecryptNeedMore_ArmsClientReadInterest_ThenCompletesOnRest()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeOriginLeg();
        var leg = new H2H1InlineClientTlsLeg(9, Handoff(pair), ops);
        using var loop = new H2H1InlineLoop(leg, origin, maxConcurrentStreams: 8);

        var record = Encrypt(pair.ClientWrite, ClientGet());
        ops.Queue(record.AsSpan(0, 8).ToArray());
        loop.OnDownstreamReadable();

        Assert.AreEqual(H2H1InlineLoopState.Open, loop.State, loop.FailureReason);
        Assert.IsTrue(
            (loop.Interest & H2H1InlineInterest.DownstreamRead) != 0,
            "Need-more-ciphertext must keep client read interest armed.");
        Assert.AreEqual(0, origin.WriteCalls, "A partial TLS record must not yield plaintext.");

        ops.Queue(record.AsSpan(8).ToArray());
        loop.OnDownstreamReadable();
        Assert.IsTrue(
            origin.WrittenText.StartsWith("GET /hello HTTP/1.1\r\n", StringComparison.Ordinal),
            "The remaining ciphertext must decrypt and write the GET. Got: " + origin.WrittenText);
    }

    [TestMethod]
    public void OutboundFrames_AreProtectedBeforeSend()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeOriginLeg();
        var leg = new H2H1InlineClientTlsLeg(9, Handoff(pair), ops);
        using var loop = new H2H1InlineLoop(leg, origin, maxConcurrentStreams: 8);

        ops.Queue(Encrypt(pair.ClientWrite, ClientGet()));
        loop.OnDownstreamReadable();
        Assert.AreEqual(H2H1InlineLoopState.ResponseHead, loop.State, loop.FailureReason);

        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        loop.OnOriginReadable();
        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);

        var sent = ops.SentBytes;
        Assert.AreEqual((byte)23, sent[0], "The sent bytes must be a TLS application-data record, not raw H2 frames.");
        var frames = ParseFrames(DecryptAll(pair.ClientRead, sent));
        Assert.IsTrue(frames.Any(f => f.Type == Http2FrameType.Headers && f.StreamId == 1));
        var data = frames.Where(f => f.Type == Http2FrameType.Data && f.StreamId == 1).ToList();
        Assert.AreEqual(1, data.Count);
        Assert.AreEqual("ok", Encoding.ASCII.GetString(data[0].Payload));
    }

    [TestMethod]
    public void ConnectionClose_ClosesOriginInsteadOfPooling()
    {
        var origin = new FakeOriginLeg();
        var downstream = new H2H1InlineLoopTestsDownstream();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();
        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.IsTrue(origin.WasClosed, "A Connection: close response must close the origin socket.");
    }

    [TestMethod]
    public void KeepAliveResponse_LeavesOriginOpenUntilLoopDisposal()
    {
        var origin = new FakeOriginLeg();
        var downstream = new H2H1InlineLoopTestsDownstream();
        using var loop = new H2H1InlineLoop(downstream, origin, maxConcurrentStreams: 8);

        downstream.Queue(ClientGet());
        loop.OnDownstreamReadable();
        origin.QueueResponse("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
        loop.OnOriginReadable();

        Assert.AreEqual(H2H1InlineLoopState.Completed, loop.State, loop.FailureReason);
        Assert.IsFalse(origin.WasClosed, "A keep-alive response must keep the origin leg open.");
    }

    [TestMethod]
    public void FailThenClose_ClosesClientDescriptorExactlyOnce()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps { RecvReturnsEof = true };
        var leg = new H2H1InlineClientTlsLeg(9, Handoff(pair), ops);

        var status = leg.ReadPlaintext(new byte[16], out var read);
        Assert.AreEqual(H2H1InlineIoStatus.Closed, status);
        Assert.AreEqual(0, read);
        CollectionAssert.AreEqual(new[] { 9 }, ops.Closed, "EOF failure must close the client descriptor.");
        Assert.AreEqual(H2H1InlineIoStatus.Closed, leg.WritePlaintext("x"u8, out _));

        leg.Close();
        CollectionAssert.AreEqual(new[] { 9 }, ops.Closed, "Closing after failure must not close the descriptor twice.");
    }

    [TestMethod]
    public void RemoveSlot_DeletesClientDescriptorFromEpoll()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeOriginLeg();
        var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: _ => origin,
            dialOps: new FakeImmediateDialOps(50),
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000);

        Assert.IsTrue(shard.OfferTls(9, Handoff(pair)));
        Assert.IsTrue(ops.Registered.Contains(9), "OfferTls must register the client descriptor.");

        shard.Dispose();
        CollectionAssert.Contains(ops.Removed, 9, "RemoveSlot must delete the client descriptor from epoll.");
        Assert.IsFalse(ops.Registered.Contains(9), "The removed client must not remain registered.");
        Assert.AreEqual(0, shard.Count);
    }

    [TestMethod]
    public void EofClient_IsUnregisteredClosedOnceAndRemovedFromShard()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps { RecvReturnsEof = true };
        var origin = new FakeOriginLeg();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: _ => origin,
            dialOps: new FakeImmediateDialOps(50),
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000);

        Assert.IsTrue(shard.OfferTls(9, Handoff(pair)));
        shard.Dispatch(9, read: true, write: false);

        Assert.AreEqual(0, shard.Count, "A failed EOF client must be removed from the shard.");
        Assert.IsFalse(ops.Registered.Contains(9), "An EOF/failed client must not remain registered in epoll.");
        CollectionAssert.Contains(ops.Removed, 9);
        CollectionAssert.AreEqual(new[] { 9 }, ops.Closed, "The EOF client descriptor must be closed exactly once.");
    }

    [TestMethod]
    public void Dispatch_UnknownDescriptor_RemovesItFromEpoll()
    {
        using var pair = new TlsPair();
        var ops = new FakeShardOps();
        var origin = new FakeOriginLeg();
        using var shard = new H2H1InlineShard(
            ops,
            OriginAddress,
            originLegFactory: _ => origin,
            dialOps: new FakeImmediateDialOps(50),
            connectTimeoutMilliseconds: 5_000,
            nowMilliseconds: () => 1_000);

        Assert.IsTrue(shard.OfferTls(9, Handoff(pair)));
        shard.Dispatch(999, read: true, write: false);

        CollectionAssert.Contains(ops.Removed, 999, "An unknown descriptor must be deleted from epoll instead of ignored.");
        Assert.AreEqual(1, shard.Count, "Removing an unknown descriptor must not drop the live client.");
    }

    [TestMethod]
    public void LinuxLoopbackOriginLeg_RoundTripsBytes()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accept = listener.AcceptTcpClientAsync();
        using var connector = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        connector.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var serverClient = accept.GetAwaiter().GetResult();

        H1InlineNative.PrepareDescriptor((int)connector.Handle);
        using var ops = new H2H1InlineLinuxShardOps();
        var leg = new H2H1InlineSocketOriginLeg((int)connector.Handle, ops);

        Assert.AreEqual(H2H1InlineIoStatus.Progress, leg.Write("ping"u8, out var written));
        Assert.AreEqual(4, written);
        var serverBuffer = new byte[4];
        Assert.AreEqual(4, serverClient.GetStream().Read(serverBuffer, 0, 4));
        Assert.AreEqual("ping", Encoding.ASCII.GetString(serverBuffer));
        serverClient.GetStream().Write("pong"u8);

        var readBuffer = new byte[4];
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var status = leg.Read(readBuffer, out var read);
            if (status == H2H1InlineIoStatus.Progress)
            {
                Assert.AreEqual(4, read);
                Assert.AreEqual("pong", Encoding.ASCII.GetString(readBuffer));
                break;
            }

            Assert.AreEqual(H2H1InlineIoStatus.WouldBlock, status);
            Assert.IsTrue(watch.ElapsedMilliseconds < 5_000, "Loopback echo did not arrive.");
            Thread.Sleep(5);
        }
    }

    private sealed class H2H1InlineLoopTestsDownstream : IH2H1InlineDownstreamLeg
    {
        private readonly Queue<byte> readable = new();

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
            written = source.Length;
            return H2H1InlineIoStatus.Progress;
        }
    }
}
