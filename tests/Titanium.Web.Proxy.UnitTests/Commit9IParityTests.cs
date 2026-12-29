using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Decoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;
using HpackEncoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Commit9IParityTests
{
    private static readonly int[] ExpectedValues = new[] { 11, 50, 70 };
    private static readonly int[] ExpectedKeys = new[] { 1, 5, 7 };
    [TestMethod]
    public async Task DirectH1PendingStream_RunsContinuationsAsynchronously()
    {
        var pending = (DirectH1PendingStream)Activator.CreateInstance(typeof(DirectH1PendingStream), true)!;
        Assert.IsTrue(ReadContinuationFlag(pending));
        SetContinuationFlag(pending, false);
        pending.Prepare(noBody: true);
        Assert.IsTrue(ReadContinuationFlag(pending));
        Assert.IsFalse(pending.RetainsHeaderBuffers);

        var ran = 0;
        var awaiter = pending.WaitAsync().AsTask().GetAwaiter();
        awaiter.OnCompleted(() => Interlocked.Exchange(ref ran, 1));
        pending.Complete();
        Assert.AreEqual(0, Volatile.Read(ref ran));
        var until = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref ran) == 0 && DateTime.UtcNow < until)
            await Task.Yield();
        Assert.AreEqual(1, Volatile.Read(ref ran));
    }

    [TestMethod]
    public void HeaderListeners_ThatCopyDuringAddHeader_DoNotRetainBuffers()
    {
        Assert.IsFalse(new H2H1DecodedRequest().RetainsHeaderBuffers);
        Assert.IsFalse(new H3H2QpackCapture().RetainsHeaderBuffers);
        Assert.IsFalse(DirectH1PendingStream.Rent().RetainsHeaderBuffers);
        Assert.IsTrue(((IHeaderListener)new RetainingListener()).RetainsHeaderBuffers);

        var nested = typeof(Http2Helper).GetNestedType("NoOpHeaderListener", BindingFlags.NonPublic);
        Assert.IsNotNull(nested);
        var instance = nested!.GetField("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
        var retains = (bool)nested.GetProperty("RetainsHeaderBuffers")!.GetValue(instance)!;
        Assert.IsFalse(retains);

        var kept = new Http2Helper.MyHeaderListener((_, _) => { }, isRequest: true);
        Assert.IsTrue(((IHeaderListener)kept).RetainsHeaderBuffers);
    }

    [TestMethod]
    public void Decoder_ScratchLiterals_DoNotAliasTheDynamicTable()
    {
        var listener = new CopyingListener();
        var decoder = new Decoder(1024 * 1024, 4096);
        var first = IncrementalLiteral("alpha", "one", huffman: false);
        var second = IncrementalLiteral("bravo", "two", huffman: false);
        var older = (byte)(0x80 | (StaticTable.Length + 2));
        decoder.Decode(Concat(first, second, new[] { older }), listener);
        Assert.IsFalse(decoder.EndHeaderBlock());
        Assert.AreEqual(3, listener.Fields.Count);
        Assert.AreEqual(("alpha", "one"), listener.Fields[0]);
        Assert.AreEqual(("bravo", "two"), listener.Fields[1]);
        Assert.AreEqual(("alpha", "one"), listener.Fields[2]);

        listener.Fields.Clear();
        decoder.Decode(IncrementalLiteral("alpha", "changed", huffman: false), listener);
        decoder.EndHeaderBlock();
        listener.Fields.Clear();
        // A new insert shifts every dynamic index by one. The first entry must still be intact.
        decoder.Decode(new[] { (byte)(0x80 | (StaticTable.Length + 3)) }, listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual(("alpha", "one"), listener.Fields[0]);
        listener.Fields.Clear();
        decoder.Decode(new[] { older }, listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual(("bravo", "two"), listener.Fields[0]);
    }

    [TestMethod]
    public void Decoder_HuffmanScratch_ReusesBuffersWithoutCorruptingIndexedEntries()
    {
        var listener = new CopyingListener();
        var decoder = new Decoder(1024 * 1024, 4096);
        var first = IncrementalLiteral("custom-name", "custom-value", huffman: true);
        var second = IncrementalLiteral("other-name", "other-value", huffman: true);
        var older = (byte)(0x80 | (StaticTable.Length + 2));
        decoder.Decode(Concat(first, second, new[] { older }), listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual(("custom-name", "custom-value"), listener.Fields[0]);
        Assert.AreEqual(("other-name", "other-value"), listener.Fields[1]);
        Assert.AreEqual(("custom-name", "custom-value"), listener.Fields[2]);

        listener.Fields.Clear();
        var wide = new string('w', 100);
        decoder.Decode(IncrementalLiteral("wide-name", wide, huffman: false), listener);
        decoder.EndHeaderBlock();
        listener.Fields.Clear();
        decoder.Decode(new[] { (byte)(0x80 | (StaticTable.Length + 1)) }, listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual(("wide-name", wide), listener.Fields[0]);
        listener.Fields.Clear();
        decoder.Decode(new[] { (byte)(0x80 | (StaticTable.Length + 3)) }, listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual(("custom-name", "custom-value"), listener.Fields[0]);
        listener.Fields.Clear();
        decoder.Decode(new[] { older }, listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual(("other-name", "other-value"), listener.Fields[0]);
    }

    [TestMethod]
    public void Decoder_IncrementalIndexedNameAndEmptyValue_OwnTheirTableBytes()
    {
        var listener = new CopyingListener();
        var decoder = new Decoder(8192, 4096);
        var block = new byte[] { 0x44, 0x01, (byte)'/' };
        decoder.Decode(block, listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual((":path", "/"), listener.Fields[0]);

        var empty = new byte[] { 0x40, 0x01, (byte)'x', 0x00 };
        listener.Fields.Clear();
        decoder.Decode(empty, listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual(("x", ""), listener.Fields[0]);

        listener.Fields.Clear();
        decoder.Decode(new[] { (byte)(0x80 | (StaticTable.Length + 2)) }, listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual((":path", "/"), listener.Fields[0]);
        listener.Fields.Clear();
        decoder.Decode(new[] { (byte)(0x80 | (StaticTable.Length + 1)) }, listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual(("x", ""), listener.Fields[0]);
    }

    [TestMethod]
    public void Decoder_RetainingListener_KeepsOwnedBytesAcrossTheNextLiteral()
    {
        var listener = new RetainingListener();
        var decoder = new Decoder(8192, 4096);
        decoder.Decode(IncrementalLiteral("keep", "stable", huffman: false), listener);
        decoder.EndHeaderBlock();
        var kept = listener.LastValue;
        decoder.Decode(IncrementalLiteral("keep", "other", huffman: true), listener);
        decoder.EndHeaderBlock();
        Assert.AreEqual("stable", Encoding.ASCII.GetString(kept.Span));
    }

    [TestMethod]
    public void FastStreamTable_AddLookupReleaseGrowAndClear()
    {
        var table = new FastStreamTable<int>(0);
        Assert.IsFalse(table.TryGetValue(1, out _));
        Assert.IsFalse(table.ContainsKey(1));
        Assert.IsFalse(table.TryRemove(1, out _));
        Assert.AreEqual(0, table.Values.Length);
        Assert.AreEqual(0, table.Count);
        foreach (var _ in table)
            Assert.Fail("empty table enumerated a slot");

        Assert.IsTrue(table.TryAdd(1, 10));
        Assert.IsFalse(table.TryAdd(1, 99));
        Assert.AreEqual(10, table[1]);
        table[1] = 11;
        Assert.AreEqual(11, table[1]);
        Assert.AreEqual(1, table.Count);
        table[3] = 30;
        table[5] = 50;
        Assert.AreEqual(3, table.Count);
        Assert.IsTrue(table.TryRemove(3, out var removed));
        Assert.AreEqual(30, removed);
        table[7] = 70;
        Assert.IsTrue(table.ContainsKey(7));

        var seen = new HashSet<int>();
        foreach (var pair in table)
            seen.Add(pair.Key);
        CollectionAssert.AreEquivalent(ExpectedKeys, new List<int>(seen));
        CollectionAssert.AreEquivalent(ExpectedValues, table.Values);

        table.Clear();
        Assert.AreEqual(0, table.Count);
        Assert.ThrowsExactly<KeyNotFoundException>(() => _ = table[1]);

        var concurrent = new FastStreamTable<string>(2);
        Parallel.For(0, 64, i =>
        {
            concurrent[i] = "v" + i;
            Assert.IsTrue(concurrent.TryGetValue(i, out _));
        });
        Assert.AreEqual(64, concurrent.Count);
        Parallel.For(0, 64, i => Assert.IsTrue(concurrent.TryRemove(i, out _)));
        Assert.AreEqual(0, concurrent.Count);
        concurrent.Clear();
    }

    [TestMethod]
    public async Task Http2OriginRelayPool_ArrayMap_AssignsLooksUpReleasesAndClears()
    {
        var limits = ProxyResourceLimits.Default
            .WithMaxOriginHttp2ConnectionsPerAuthority(1)
            .WithMaxConcurrentStreamsPerConnection(1000);
        var primary = await CreateLoopbackConnectionAsync();
        var pool = new Http2OriginRelayPool(
            primary,
            _ => throw new InvalidOperationException("one leg"),
            limits,
            NullLogger.Instance,
            new SemaphoreSlim(1, 1));
        try
        {
            for (var i = 0; i < 40; i++)
            {
                var clientId = 1 + (i * 2);
                var assignment = await pool.AssignStreamAsync(clientId, CancellationToken.None);
                Assert.IsTrue(pool.TryGetAssignment(clientId, out var found));
                Assert.AreEqual(assignment.OriginStreamId, found.OriginStreamId);
                Assert.AreEqual(clientId, assignment.Leg.OriginToClient[assignment.OriginStreamId]);
            }

            Assert.IsTrue(pool.PrimaryLeg.OriginToClient.Count >= 40);
            for (var i = 0; i < 40; i++)
                pool.ReleaseStream(1 + (i * 2));
            Assert.IsFalse(pool.TryGetAssignment(1, out _));
            Assert.AreEqual(0, pool.PrimaryLeg.OriginToClient.Count);
            pool.PrimaryLeg.OriginToClient.Clear();

            var ids = EnumerableRange(20);
            await Parallel.ForEachAsync(ids, async (i, _) =>
            {
                var clientId = 1 + (i * 2);
                await pool.AssignStreamAsync(clientId, CancellationToken.None);
                Assert.IsTrue(pool.TryGetAssignment(clientId, out Http2OriginRelayPool.StreamAssignment assigned));
                Assert.IsNotNull(assigned.Leg);
            });
            Assert.AreEqual(20, pool.PrimaryLeg.OriginToClient.Count);
            await Parallel.ForEachAsync(ids, async (i, _) =>
            {
                pool.ReleaseStream(1 + (i * 2));
                await Task.CompletedTask;
            });
            Assert.AreEqual(0, pool.PrimaryLeg.OriginToClient.Count);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task ReleaseRentedBuffer_ReturnsThePoolBufferOnSuccessFaultAndDelay()
    {
        var sync = RentSentinel(0x11);
        var completed = Task.CompletedTask;
        var same = Http2Helper.ReleaseRentedBufferWhenDone(sync, completed);
        Assert.AreSame(completed, same);
        AssertReturned(sync);

        var faultBuffer = RentSentinel(0x22);
        var faulted = Task.FromException(new InvalidOperationException("relay failed"));
        var faultResult = Http2Helper.ReleaseRentedBufferWhenDone(faultBuffer, faulted);
        Assert.IsTrue(faultResult.IsFaulted);
        AssertReturned(faultBuffer);

        var delayed = RentSentinel(0x33);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Http2Helper.ReleaseRentedBufferWhenDone(delayed, gate.Task);
        Assert.IsFalse(pending.IsCompleted);
        gate.SetResult();
        await pending;
        AssertReturned(delayed);
    }

    [TestMethod]
    public void SchemeWalk_HonorsExplicitLengthAndIgnoresTrailingBytes()
    {
        var block = EncodeIndexedSchemeRequest(https: false);
        var padded = new byte[block.Length + 8];
        block.CopyTo(padded, 0);
        padded[block.Length] = 0x40;
        Assert.AreEqual(Http2Helper.StaticSchemeOverrideResult.Patched,
            Http2Helper.TryApplyStaticIndexedSchemeOverride(padded, ProxyServer.UriSchemeHttps8, out var patched, block.Length));
        Assert.AreSame(padded, patched);
        Assert.AreEqual(0x40, patched[block.Length]);
        Assert.IsTrue(patched.AsSpan(0, block.Length).IndexOf((byte)0x87) >= 0);
        Assert.IsTrue(Http2Helper.TryPatchStaticIndexedScheme(
            block, ProxyServer.UriSchemeHttp8, ProxyServer.UriSchemeHttps8, out var rewritten, block.Length));
        Assert.AreEqual(block.Length, rewritten.Length);
        Assert.IsFalse(Http2Helper.TryPatchStaticIndexedScheme(
            block, ProxyServer.UriSchemeHttps8, ProxyServer.UriSchemeHttps8, out _, block.Length));
    }

    [TestMethod]
    public async Task OriginResponseHeaders_RentTheFragmentAndReleaseIt()
    {
        var status = new byte[] { 0x00, 0x88 };
        var frames = Concat(SettingsFrame(), HeadersFrame(streamId: 1, payload: status, padded: true));
        using var input = new MemoryStream(frames, writable: false);
        using var output = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(9, cts);
        await Http2Helper.CopyHttp2FrameAsync(
            input,
            output,
            state,
            static () => throw new InvalidOperationException("no session"),
            static (_, _) => Task.CompletedTask,
            static _ => Task.CompletedTask,
            null,
            false,
            CancellationToken.None,
            NullLogger.Instance,
            httpInterceptionEnabled: false).WaitAsync(TimeSpan.FromSeconds(5));
        await state.ClientWriteChain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(output.ToArray().AsSpan().IndexOf((byte)0x88) >= 0);

        var emptyPad = HeadersFrame(streamId: 3, payload: new byte[] { 0x00 }, padded: true);
        using var input2 = new MemoryStream(Concat(SettingsFrame(), emptyPad), writable: false);
        using var output2 = new MemoryStream();
        using var cts2 = new CancellationTokenSource();
        var state2 = new Http2ConnectionState(10, cts2);
        await Http2Helper.CopyHttp2FrameAsync(
            input2,
            output2,
            state2,
            static () => throw new InvalidOperationException("no session"),
            static (_, _) => Task.CompletedTask,
            static _ => Task.CompletedTask,
            null,
            false,
            CancellationToken.None,
            NullLogger.Instance,
            httpInterceptionEnabled: false).WaitAsync(TimeSpan.FromSeconds(5));
        await state2.ClientWriteChain.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static bool ReadContinuationFlag(DirectH1PendingStream pending)
    {
        var core = typeof(DirectH1PendingStream).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pending);
        return (bool)core!.GetType().GetProperty("RunContinuationsAsynchronously")!.GetValue(core)!;
    }

    private static void SetContinuationFlag(DirectH1PendingStream pending, bool value)
    {
        var field = typeof(DirectH1PendingStream).GetField("_core", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var core = field.GetValue(pending);
        core!.GetType().GetProperty("RunContinuationsAsynchronously")!.SetValue(core, value);
        field.SetValue(pending, core);
    }

    [TestMethod]
    public void FastStreamTable_NonGenericEnumerator_YieldsOccupiedSlots()
    {
        var table = new FastStreamTable<int>(1);
        Assert.IsTrue(table.TryAdd(7, 11));
        System.Collections.IEnumerable raw = table;
        var it = raw.GetEnumerator();
        Assert.IsTrue(it.MoveNext());
        var pair = (KeyValuePair<int, int>)it.Current;
        Assert.AreEqual(7, pair.Key);
        Assert.AreEqual(11, pair.Value);
    }

    [TestMethod]
    public void HpackSkip_CoversContinuationAndOutIntegerOverloads()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var skipLit = typeof(Http2Helper).GetMethod("TrySkipHpackLiteral", flags,
            binder: null, [typeof(byte[]), typeof(int).MakeByRefType()], modifiers: null)!;
        object?[] lit = [new byte[] { 0x7F }, 0];
        Assert.IsFalse((bool)skipLit.Invoke(null, lit)!);

        var skipStr = typeof(Http2Helper).GetMethod("TrySkipHpackString", flags,
            binder: null, [typeof(byte[]), typeof(int).MakeByRefType()], modifiers: null)!;
        object?[] str = [new byte[] { 0x7F }, 0];
        Assert.IsFalse((bool)skipStr.Invoke(null, str)!);

        var skipIntOut = typeof(Http2Helper).GetMethods(flags)
            .First(m => m.Name == "TrySkipHpackIntegerContinuation"
                        && m.GetParameters().Length == 3
                        && m.GetParameters()[2].IsOut);
        object?[] cont = [Array.Empty<byte>(), 0, 0];
        Assert.IsFalse((bool)skipIntOut.Invoke(null, cont)!);
    }

    [TestMethod]
    public void CompressedRelayHelpers_CoverCreditMissAndUnwrittenFrame()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        var deferred = new Http2DeferredOutboundData(1024);
        Func<SessionEventArgs, Task> after = static _ => Task.CompletedTask;

        typeof(Http2Helper).GetMethod("MarkCompressedClosedIfFullySent", flags)!
            .Invoke(null, [true, state, 9, false, after, NullLogger.Instance]);

        var fallback = typeof(Http2Helper).GetMethod("CompressedStreamFallbackCredit", flags,
            binder: null,
            [
                typeof(bool), typeof(bool), typeof(int), typeof(int), typeof(int),
                typeof(Http2DeferredOutboundData), typeof(Http2FrameWriter), typeof(int), typeof(int)
            ],
            modifiers: null)!;
        Assert.AreEqual(0, (int)fallback.Invoke(null, [false, true, 5, 5, 1, deferred, null, 1, 1])!);
        Assert.AreEqual(4, (int)fallback.Invoke(null, [false, true, 8, 4, 1, deferred, null, 1, 1])!);

        typeof(Http2Helper).GetMethod("EnqueueDeferredStreamCreditCore", flags)!
            .Invoke(null, [state, null, deferred, 1, 0]);

        using var output = new MemoryStream();
        using var gate = new SemaphoreSlim(1, 1);
        Http2Helper.EnqueueCompressedDataWireFrame([1, 2, 3], false, 1, null, true, state, gate, output);
    }

    [TestMethod]
    public async Task DrainParkedCompressedData_FinalizesAClosedStreamAndMarksTheOpenHalf()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var drain = typeof(Http2Helper).GetMethod("DrainParkedCompressedData", flags)!;
        Func<SessionEventArgs, Task> after = static _ => Task.CompletedTask;

        using var closedCts = new CancellationTokenSource();
        var closedState = new Http2ConnectionState(2, closedCts);
        var closed = new Http2StreamState(3);
        closed.RequestClosed = true;
        closed.ResponseClosed = true;
        Assert.IsTrue(closedState.Streams.TryAdd(3, closed));
        await DrainOneAsync(drain, closedState, 3, isClient: false, endStream: true, after);
        Assert.IsFalse(closedState.Streams.ContainsKey(3));

        using var openCts = new CancellationTokenSource();
        var openState = new Http2ConnectionState(3, openCts);
        var open = new Http2StreamState(5);
        Assert.IsTrue(openState.Streams.TryAdd(5, open));
        await DrainOneAsync(drain, openState, 5, isClient: true, endStream: true, after);
        Assert.IsTrue(open.RequestClosed);
        Assert.IsFalse(open.ResponseClosed);
    }

    private static async Task DrainOneAsync(MethodInfo drain, Http2ConnectionState state, int streamId, bool isClient,
        bool endStream, Func<SessionEventArgs, Task> after)
    {
        var deferred = new Http2DeferredOutboundData(64 * 1024);
        var payload = ArrayPool<byte>.Shared.Rent(1);
        Assert.IsTrue(deferred.TryEnqueue(streamId, payload, 0, 0, endStream));
        await using var output = new MemoryStream();
        await using var writer = new Http2FrameWriter(output);
        var flow = new Http2FlowController(null);
        drain.Invoke(null, [writer, deferred, flow, state, isClient, after, NullLogger.Instance, null]);
    }

    private static byte[] IncrementalLiteral(string name, string value, bool huffman)
    {
        var nameBytes = huffman ? Huffman(name) : Encoding.ASCII.GetBytes(name);
        var valueBytes = huffman ? Huffman(value) : Encoding.ASCII.GetBytes(value);
        Assert.IsTrue(nameBytes.Length < 127 && valueBytes.Length < 127);
        var block = new byte[1 + 1 + nameBytes.Length + 1 + valueBytes.Length];
        var pos = 0;
        block[pos++] = 0x40;
        block[pos++] = (byte)(nameBytes.Length | (huffman ? 0x80 : 0));
        nameBytes.CopyTo(block.AsSpan(pos));
        pos += nameBytes.Length;
        block[pos++] = (byte)(valueBytes.Length | (huffman ? 0x80 : 0));
        valueBytes.CopyTo(block.AsSpan(pos));
        return block;
    }

    private static byte[] Huffman(string text)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        HuffmanEncoder.Encode(writer, Encoding.ASCII.GetBytes(text));
        return ms.ToArray();
    }

    private static byte[] EncodeIndexedSchemeRequest(bool https)
    {
        var encoder = new HpackEncoder(0);
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderMethod, "GET".GetByteString());
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderScheme, (https ? "https" : "http").GetByteString());
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderPath, "/".GetByteString());
        return ms.ToArray();
    }

    private static byte[] SettingsFrame()
    {
        var frame = new byte[9];
        frame[3] = (byte)Http2FrameType.Settings;
        return frame;
    }

    private static byte[] HeadersFrame(int streamId, byte[] payload, bool padded)
    {
        var frame = new byte[9 + payload.Length];
        frame[0] = (byte)((payload.Length >> 16) & 0xff);
        frame[1] = (byte)((payload.Length >> 8) & 0xff);
        frame[2] = (byte)(payload.Length & 0xff);
        frame[3] = (byte)Http2FrameType.Headers;
        frame[4] = (byte)(Http2FrameFlag.EndHeaders | Http2FrameFlag.EndStream | (padded ? Http2FrameFlag.Padded : 0));
        frame[5] = (byte)((streamId >> 24) & 0x7f);
        frame[6] = (byte)((streamId >> 16) & 0xff);
        frame[7] = (byte)((streamId >> 8) & 0xff);
        frame[8] = (byte)(streamId & 0xff);
        payload.CopyTo(frame.AsSpan(9));
        return frame;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var len = 0;
        foreach (var part in parts)
            len += part.Length;
        var all = new byte[len];
        var pos = 0;
        foreach (var part in parts)
        {
            part.CopyTo(all.AsSpan(pos));
            pos += part.Length;
        }

        return all;
    }

    private static byte[] RentSentinel(byte marker)
    {
        var rented = ArrayPool<byte>.Shared.Rent(8192);
        rented[0] = marker;
        return rented;
    }

    private static void AssertReturned(byte[] rented)
    {
        var again = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            Assert.AreSame(rented, again);
            Assert.AreNotEqual(0, again[0]);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(again);
        }
    }

    private static int[] EnumerableRange(int count)
    {
        var ids = new int[count];
        for (var i = 0; i < count; i++)
            ids[i] = i;
        return ids;
    }

    private static async Task<TcpServerConnection> CreateLoopbackConnectionAsync()
    {
        var proxy = new ProxyServer(false, false, false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accept = listener.AcceptSocketAsync();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint!).Port);
        var accepted = await accept;
        GC.KeepAlive(accepted);
        var stream = new HttpServerStream(proxy, new NetworkStream(client, ownsSocket: true),
            new DefaultBufferPool(), CancellationToken.None);
        return new TcpServerConnection(proxy, client, stream, "origin.test", 80, false,
            default, HttpHeader.Version20, null, null, "h2-origin-pool-test");
    }

    private sealed class CopyingListener : IHeaderListener
    {
        public bool RetainsHeaderBuffers => false;
        public List<(string Name, string Value)> Fields { get; } = new();

        public void AddHeader(ByteString name, ByteString value, bool sensitive) =>
            Fields.Add((Encoding.ASCII.GetString(name.Span), Encoding.ASCII.GetString(value.Span)));
    }

    private sealed class RetainingListener : IHeaderListener
    {
        public ByteString LastValue;

        public void AddHeader(ByteString name, ByteString value, bool sensitive) => LastValue = value;
    }
}
