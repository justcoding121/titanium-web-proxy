using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Titanium.Web.Proxy.UnitTests.Support;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Commit9KParityTests
{
    [TestMethod]
    public void MacSocketDefaults_NonApple_LeavesTheEnvironmentAlone()
    {
        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        MacSocketDefaults.Apply(macOS: false, _ => null, (name, value) => writes[name] = value);
        Assert.AreEqual(0, writes.Count);
    }

    [TestMethod]
    public void MacSocketDefaults_Apple_SetsBothSocketKnobsWhenAbsent()
    {
        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        MacSocketDefaults.Apply(macOS: true, name => name == MacSocketDefaults.ThreadCountVariable ? "" : null,
            (name, value) => writes[name] = value);

        Assert.AreEqual("1", writes[MacSocketDefaults.InlineCompletionsVariable]);
        Assert.AreEqual("1", writes[MacSocketDefaults.ThreadCountVariable]);
        Assert.AreEqual(2, writes.Count);
    }

    [TestMethod]
    public void MacSocketDefaults_Apple_PreservesExplicitValues()
    {
        var existing = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MacSocketDefaults.InlineCompletionsVariable] = "0",
            [MacSocketDefaults.ThreadCountVariable] = "4",
        };
        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        MacSocketDefaults.Apply(
            macOS: true,
            name => existing.TryGetValue(name, out var value) ? value : null,
            (name, value) => writes[name] = value);

        Assert.AreEqual(0, writes.Count);
        MacSocketDefaults.Initialize();
    }

    [TestMethod]
    public void FastStreamIntTable_SequentialIds_DoNotGrowBuckets()
    {
        var table = new FastStreamIntTable();
        for (var id = 1; id <= 2001; id += 2)
        {
            table[id] = 10;
            table[id] = table[id] + 5;
            Assert.IsTrue(table.TryGetValue(id, out var credit));
            Assert.AreEqual(15, credit);
            Assert.IsTrue(table.Remove(id));
            Assert.IsFalse(table.TryGetValue(id, out _));
        }

        Assert.AreEqual(0, table.Count);
        Assert.IsFalse(table.HasOverflow);
        Assert.AreEqual(FastStreamIntTable.InlineCapacity, table.AllocatedSlots);
        Assert.IsFalse(table.Remove(42));
        Assert.AreEqual(0, table.ToList().Count);
    }

    [TestMethod]
    public void FastStreamIntTable_GrpcStyleCyclesStayInsideTheInlineSlots()
    {
        Assert.IsTrue(FastStreamIntTable.InlineCapacity >= 128);
        var table = new FastStreamIntTable();
        for (var cycle = 1; cycle <= 500; cycle++)
        {
            var streamId = (cycle * 2) + 1;
            table[streamId] = 56;
            Assert.IsTrue(table.Remove(streamId));
            Assert.AreEqual(0, table.Count);
            Assert.IsFalse(table.HasOverflow);
        }

        for (var i = 0; i < 128; i++)
            table[(i * 2) + 1] = i;

        Assert.AreEqual(128, table.Count);
        Assert.IsFalse(table.HasOverflow);
        table.Clear();
        Assert.AreEqual(0, table.Count);
    }

    [TestMethod]
    public void SessionlessDataFrameHeaderIsWrittenInPlace()
    {
        // HEADERS and DATA now share one rented buffer: the DATA header is stamped immediately in front of
        // the body bytes instead of the body being copied behind a separately framed header.
        Type type = typeof(Http2FrameHeader).Assembly.GetType("Titanium.Web.Proxy.Http2.H2H1SessionlessFastPath")!;
        MethodInfo method = type.GetMethod("FrameHeadersAndBody", BindingFlags.Static | BindingFlags.NonPublic)!;
        var frame = method.CreateDelegate<FrameHeadersAndBody>();
        byte[] hpack = [0x88];
        byte[] body = [1, 2, 3, 4];
        byte[] framed = frame(7, hpack, 1, body, 4, 16384, out int length)!;

        // HEADERS (9 + 1) then DATA (9 + 4).
        Assert.AreEqual(23, length);
        Assert.AreEqual((byte)Http2FrameType.Headers, framed[3]);
        Assert.AreEqual((byte)Http2FrameFlag.EndHeaders, framed[4]);
        Assert.AreEqual(0x88, framed[9]);

        // DATA header stamped in place right in front of the body.
        Assert.AreEqual(0, framed[10]);
        Assert.AreEqual(0, framed[11]);
        Assert.AreEqual(4, framed[12]);
        Assert.AreEqual((byte)Http2FrameType.Data, framed[13]);
        Assert.AreEqual((byte)Http2FrameFlag.EndStream, framed[14]);
        Assert.AreEqual(7, (framed[16] << 16) | (framed[17] << 8) | framed[18]);
        Assert.AreEqual(1, framed[19]);
        Assert.AreEqual(4, framed[22]);
    }

    [TestMethod]
    public void SessionlessFramedResponse_SplitsTheBodyAcrossFramesInOneBuffer()
    {
        Type type = typeof(Http2FrameHeader).Assembly.GetType("Titanium.Web.Proxy.Http2.H2H1SessionlessFastPath")!;
        MethodInfo method = type.GetMethod("FrameHeadersAndBody", BindingFlags.Static | BindingFlags.NonPublic)!;
        var frame = method.CreateDelegate<FrameHeadersAndBody>();

        byte[] hpack = [0x88];
        // Above the RFC 16 KiB frame ceiling, so the body must split across three DATA frames.
        var body = new byte[(3 * 16384) - 100];
        for (var i = 0; i < body.Length; i++) body[i] = (byte)(i + 1);

        byte[] framed = frame(3, hpack, 1, body, body.Length, 16384, out int length)!;
        Assert.AreEqual(9 + 1 + (3 * 9) + body.Length, length);

        var offset = 9 + 1;
        var expected = new[] { 16384, 16384, body.Length - (2 * 16384) };
        for (var i = 0; i < expected.Length; i++)
        {
            var len = (framed[offset] << 16) | (framed[offset + 1] << 8) | framed[offset + 2];
            Assert.AreEqual(expected[i], len);
            Assert.AreEqual((byte)Http2FrameType.Data, framed[offset + 3]);
            var endStream = (framed[offset + 4] & (byte)Http2FrameFlag.EndStream) != 0;
            Assert.AreEqual(i == expected.Length - 1, endStream);
            offset += 9 + len;
        }
    }

    [TestMethod]
    public void SessionlessFramedResponse_RefusesAFramedBodyPastOnePooledBucket()
    {
        // A body + header block that would push the framed response past 64 KiB must decline, so the caller
        // streams the body instead of renting from the large-object heap.
        Type type = typeof(Http2FrameHeader).Assembly.GetType("Titanium.Web.Proxy.Http2.H2H1SessionlessFastPath")!;
        MethodInfo method = type.GetMethod("FrameHeadersAndBody", BindingFlags.Static | BindingFlags.NonPublic)!;
        var frame = method.CreateDelegate<FrameHeadersAndBody>();

        var hpack = new byte[H2H1SessionlessFastPath.MaxHpackBytes];
        var body = new byte[64 * 1024];
        Assert.IsNull(frame(3, hpack, hpack.Length, body, body.Length, 16384, out var length));
        Assert.AreEqual(0, length);
    }

    [TestMethod]
    public void SessionlessFramedResponse_StaysInsideOnePooledBucketAtTheLimits()
    {
        Type type = typeof(Http2FrameHeader).Assembly.GetType("Titanium.Web.Proxy.Http2.H2H1SessionlessFastPath")!;
        MethodInfo method = type.GetMethod("FrameHeadersAndBody", BindingFlags.Static | BindingFlags.NonPublic)!;
        var frame = method.CreateDelegate<FrameHeadersAndBody>();

        // The largest coalesced body with the largest header block the inline parser is given room for.
        var hpack = new byte[H2H1SessionlessFastPath.MaxHpackBytes];
        var body = new byte[H2H1SessionlessFastPath.CoalescedResponseBytes];
        var total = hpack.Length + 9 + body.Length + (9 * ((body.Length + 16383) / 16384));
        Assert.IsTrue(total <= 64 * 1024, $"framed response {total} must fit one 64 KiB pooled bucket");

        byte[]? framed = frame(3, hpack, hpack.Length, body, body.Length, 16384, out var length);
        Assert.IsNotNull(framed);
        Assert.AreEqual(total, length, "the largest allowed framed response still fits the pooled bucket");
    }

    private delegate byte[]? FrameHeadersAndBody(int streamId, byte[] hpack, int hpackLength, byte[] body,
        int bodyLength, int maxFrame, out int length);

    [TestMethod]
    public void FastStreamIntTable_OverflowsOnlyPastInlineCapacity()
    {
        var table = new FastStreamIntTable();
        for (var i = 0; i < FastStreamIntTable.InlineCapacity; i++)
            table[1 + (i * 2)] = i + 1;

        Assert.IsFalse(table.HasOverflow);
        Assert.AreEqual(FastStreamIntTable.InlineCapacity, table.Count);
        Assert.AreEqual(FastStreamIntTable.InlineCapacity, table.AllocatedSlots);

        var overflowId = 1 + (FastStreamIntTable.InlineCapacity * 2);
        table[overflowId] = 7;
        table[overflowId] = 9;
        Assert.IsTrue(table.HasOverflow);
        Assert.AreEqual(9, table[overflowId]);
        Assert.AreEqual(FastStreamIntTable.InlineCapacity + 1, table.Count);
        Assert.AreEqual(FastStreamIntTable.InlineCapacity, table.AllocatedSlots);
        Assert.AreEqual(FastStreamIntTable.InlineCapacity + 1, table.ToList().Count);

        Assert.IsTrue(table.Remove(1));
        Assert.IsTrue(table.Remove(overflowId));
        Assert.IsFalse(table.HasOverflow);
        table.Clear();
        Assert.AreEqual(0, table.Count);
        Assert.IsFalse(table.HasOverflow);
        Assert.AreEqual(FastStreamIntTable.InlineCapacity, table.AllocatedSlots);
    }

    [TestMethod]
    public async Task Http2OriginRelayPool_WaitForLegAdded_WakesCancelsAndDispose()
    {
        var limits = ProxyResourceLimits.Default
            .WithMaxConcurrentStreamsPerConnection(16)
            .WithMaxOriginHttp2ConnectionsPerAuthority(4);
        var primary = await CreateLoopbackConnectionAsync();
        var pool = new Http2OriginRelayPool(
            primary,
            _ => CreateLoopbackConnectionAsync(),
            limits,
            NullLogger.Instance,
            new SemaphoreSlim(1, 1));

        try
        {
            var wait = pool.WaitForLegAddedAsync(CancellationToken.None);
            await pool.AssignStreamAsync(1, CancellationToken.None);
            Assert.IsFalse(wait.IsCompleted, "The primary leg is not a new leg.");
            await pool.AssignStreamAsync(3, CancellationToken.None);
            await wait.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(pool.LegCount > 1);
        }
        finally
        {
            await pool.DisposeAsync();
        }

        var cancelPool = new Http2OriginRelayPool(
            await CreateLoopbackConnectionAsync(),
            _ => throw new InvalidOperationException("should not open"),
            limits,
            NullLogger.Instance,
            new SemaphoreSlim(1, 1));
        try
        {
            using var cts = new CancellationTokenSource();
            var cancelWait = cancelPool.WaitForLegAddedAsync(cts.Token);
            cts.Cancel();
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await cancelWait);
        }
        finally
        {
            await cancelPool.DisposeAsync();
        }

        var disposePool = new Http2OriginRelayPool(
            await CreateLoopbackConnectionAsync(),
            _ => throw new InvalidOperationException("should not open"),
            limits,
            NullLogger.Instance,
            new SemaphoreSlim(1, 1));
        var disposeWait = disposePool.WaitForLegAddedAsync(CancellationToken.None);
        await disposePool.DisposeAsync();
        Assert.IsTrue(disposeWait.IsCompletedSuccessfully);
        Assert.IsTrue(disposePool.IsDisposed);
        Assert.IsTrue(disposePool.WaitForLegAddedAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task LockedFrameHelpers_WriteGoAwayRstWindowUpdatePingAndPayload()
    {
        var gate = new SemaphoreSlim(1, 1);
        using var output = new MemoryStream();

        await Http2Helper.LockedGoAwayAsync(gate, CancellationToken.None, 1, Http2ErrorCode.NoError, output);
        Assert.IsTrue(output.Length > 9);

        var rstAt = output.Length;
        await Http2Helper.LockedRstAsync(gate, CancellationToken.None, 1, Http2ErrorCode.StreamClosed, output);
        Assert.IsTrue(output.Length > rstAt);

        var quiet = output.Length;
        var header = new Http2FrameHeader();
        var headerBytes = new byte[9];
        await Http2Helper.LockedWindowUpdateAsync(gate, CancellationToken.None, header, headerBytes, 0, 0, output);
        Assert.AreEqual(quiet, output.Length);
        await Http2Helper.LockedWindowUpdateAsync(gate, CancellationToken.None, header, headerBytes, 0, 1024, output);
        Assert.IsTrue(output.Length > quiet);

        var pingAt = output.Length;
        await Http2Helper.LockedPingAckAsync(gate, CancellationToken.None, output, new byte[8]);
        Assert.AreEqual(pingAt + 17, output.Length);

        await Http2Helper.LockedWriteExactAsync(gate, CancellationToken.None, output,
            new byte[] { 1, 2, 3 }, ReadOnlyMemory<byte>.Empty);
        await Http2Helper.LockedWriteExactAsync(gate, CancellationToken.None, output,
            new byte[] { 4 }, new byte[] { 5, 6 });
        Assert.AreEqual(1, gate.CurrentCount);
    }

    [TestMethod]
    public async Task CopyDrainHooks_AndFrameHelpers_ExerciseRelayAndWindowBranches()
    {
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(9, cts);
        var logger = NullLogger.Instance;
        Func<SessionEventArgs, Task> after = _ => Task.CompletedTask;
        var relay = new Http2Helper.CopyDrainHooks(state, null, isClient: true, after, logger);

        relay.RelayEndSent(99);
        relay.RelayEndQueued(99);
        var open = state.RegisterCompressedRelayStream(1);
        relay.TowardServer = true;
        relay.RelayEndQueued(1);
        Assert.IsTrue(open.RequestClosed);
        relay.TowardServer = false;
        relay.RelayEndQueued(1);
        Assert.IsTrue(open.IsClosed);
        relay.RelayEndSent(1);
        Assert.IsFalse(state.Streams.ContainsKey(1));

        var clientWindow = new Http2Helper.CopyDrainHooks(state, null, isClient: true, after, logger);
        var response = state.RegisterCompressedRelayStream(3);
        clientWindow.WindowEndQueued(3);
        Assert.IsTrue(response.ResponseClosed);
        Assert.IsFalse(response.RequestClosed);
        clientWindow.WindowEndSent(3);
        Assert.IsTrue(state.Streams.ContainsKey(3));

        var serverWindow = new Http2Helper.CopyDrainHooks(state, null, isClient: false, after, logger);
        var request = state.RegisterCompressedRelayStream(5);
        request.ResponseClosed = true;
        request.IsExtendedConnect = true;
        serverWindow.WindowEndSent(5);
        Assert.IsFalse(state.Streams.ContainsKey(5));
        serverWindow.WindowEndQueued(77);
        serverWindow.WindowEndSent(77);

        relay.OnBytes(1, 0);
        relay.Queue = null;
        relay.OnBytes(1, 4);
        relay.Queue = state.ClientOutboundDeferred;
        relay.OnBytes(1, 4);
        state.RegisterCompressedRelayStream(1);
        relay.OnBytes(1, 4);

        Http2Helper.MarkNonRelayDataClosedIfFullySent(false, state, 1, true, after, logger);
        Http2Helper.MarkNonRelayDataClosedIfFullySent(true, state, 99, true, after, logger);
        var marked = state.RegisterCompressedRelayStream(11);
        marked.IsExtendedConnect = true;
        Http2Helper.MarkNonRelayDataClosedIfFullySent(true, state, 11, true, after, logger);
        Assert.IsTrue(marked.RequestClosed);
        Assert.IsTrue(state.Streams.ContainsKey(11));
        marked.ResponseClosed = true;
        Http2Helper.MarkNonRelayDataClosedIfFullySent(true, state, 11, true, after, logger);
        Assert.IsFalse(state.Streams.ContainsKey(11));

        var other = state.RegisterCompressedRelayStream(13);
        Http2Helper.MarkNonRelayDataClosedIfFullySent(true, state, 13, false, after, logger);
        Assert.IsTrue(other.ResponseClosed);

        using var output = new MemoryStream();
        Http2Helper.EnqueueNonRelayDataWire(new byte[] { 1, 2 }, false, 13, null, false, state,
            state.ClientWriteLock, output);
        await state.ClientWriteChain.WaitAsync(TimeSpan.FromSeconds(5));
        await using var writer = new Http2FrameWriter(output);
        Http2Helper.EnqueueNonRelayDataWire(new byte[] { 3 }, true, 13, writer, true, state,
            state.ServerWriteLock, output);

        var removed = state.RegisterCompressedRelayStream(15);
        await Http2Helper.RejectDeferredDataCapAsync(logger, null, new SemaphoreSlim(1, 1), CancellationToken.None,
            15, new MemoryStream(), id => state.RemoveStream(id));
        Assert.IsFalse(state.Streams.ContainsKey(removed.StreamId));

        var grants = 0;
        Func<int, int, ValueTask> grant = (id, n) =>
        {
            grants += n;
            return default;
        };
        var deferred = new Http2DeferredOutboundData();
        await Http2Helper.NoteSessionStreamCreditAsync(true, 5, true, 1, 10, deferred, 1, null, 0, 0, grant);
        Assert.AreEqual(0, grants);
        await Http2Helper.NoteSessionStreamCreditAsync(false, 4, false, 1, 10, deferred, 1, null, 0, 0, grant);
        Assert.AreEqual(4, grants);
        await Http2Helper.NoteSessionStreamCreditAsync(false, 0, true, 1, 0, deferred, 1, null, 0, 0, grant);
        Assert.AreEqual(4, grants);
        await Http2Helper.NoteSessionStreamCreditAsync(false, 0, true, 1, 6, deferred, 1, null, 0, 0, grant);
        Assert.AreEqual(10, grants);
        var parked = ArrayPool<byte>.Shared.Rent(4);
        Assert.IsTrue(deferred.TryEnqueue(1, parked, 0, 4, false));
        await Http2Helper.NoteSessionStreamCreditAsync(false, 1, true, 1, 5, deferred, 1, null, 1, 1, grant);
        Assert.AreEqual(11, grants);

        var flow = new Http2FlowController();
        Http2Helper.RedrainSessionIfParked(null, null, 1, 1, deferred, flow, relay, true);
        Http2Helper.RedrainSessionIfParked(null, writer, 3, 1, deferred, flow, relay, true);
        flow.RegisterStream(1);
        relay.TowardServer = true;
        Http2Helper.RedrainSessionIfParked(null, writer, 1, 1, deferred, flow, relay, true);
        Assert.IsTrue(deferred.PendingCount(1) >= 0);

        var proxy = new ProxyServer(false, false, false);
        using var session = TestSessions.Create(proxy);
        var sink = new Http2Helper.MultipartPartSink(session, "boundary");
        sink.OnPart(new HeaderCollection());

        using var replacementCts = new CancellationTokenSource();
        var success = new Http2Helper.SyntheticReplacementState(
            replacementCts, logger, session, 1, state, output, after);
        Http2Helper.FinishSyntheticReplacement(Task.CompletedTask, success);

        var cancelStream = state.RegisterCompressedRelayStream(21);
        cancelStream.RequestClosed = true;
        var canceled = new Http2Helper.SyntheticReplacementState(
            null, logger, session, 21, state, output, after);
        Http2Helper.FinishSyntheticReplacement(Task.FromCanceled(new CancellationToken(true)), canceled);
        Assert.IsFalse(state.Streams.ContainsKey(21));

        var faultStream = state.RegisterCompressedRelayStream(23);
        faultStream.RequestClosed = true;
        var faulted = new Http2Helper.SyntheticReplacementState(
            new CancellationTokenSource(), logger, session, 23, state, output, after);
        Http2Helper.FinishSyntheticReplacement(Task.FromException(new InvalidOperationException("replaced")), faulted);
        Assert.IsFalse(state.Streams.ContainsKey(23));
        await state.ClientWriteChain.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task CopyDrainHooks_WindowUpdate_RemapsOriginStreamIds()
    {
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(11, cts);
        var connection = await CreateLoopbackConnectionAsync();
        var writeLock = new SemaphoreSlim(1, 1);
        await using var writer = new Http2FrameWriter(connection.Stream, writeLock);
        var leg = new Http2OriginRelayPool.OriginLeg(connection, writer, writeLock, ownsWriteLock: false);
        try
        {
            leg.OriginToClient[9] = 11;
            var mapped = state.RegisterCompressedRelayStream(11);
            var hooks = new Http2Helper.CopyDrainHooks(state, leg, isClient: false, _ => Task.CompletedTask,
                NullLogger.Instance);
            hooks.WindowEndQueued(9);
            Assert.IsTrue(mapped.RequestClosed);
            mapped.ResponseClosed = true;
            hooks.WindowEndSent(9);
            Assert.IsFalse(state.Streams.ContainsKey(11));

            hooks.WindowEndQueued(15);
            var direct = state.RegisterCompressedRelayStream(15);
            hooks.WindowEndQueued(15);
            Assert.IsTrue(direct.RequestClosed);
        }
        finally
        {
            connection.Dispose();
        }
    }

    [TestMethod]
    public void CopyHttp2FrameAsync_DoesNotConstructPerFrameDisplayClasses()
    {
        var method = typeof(Http2Helper).GetMethod(
            "CopyHttp2FrameAsync",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        var stateMachine = method!.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        Assert.IsNotNull(stateMachine);
        var moveNext = stateMachine!.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(moveNext);
        var il = moveNext!.GetMethodBody()!.GetILAsByteArray()!;
        var displayClasses = new List<string>();
        foreach (var token in NewobjTokens(il))
        {
            MethodBase? resolved;
            try
            {
                resolved = method.Module.ResolveMethod(token);
            }
            catch (ArgumentException)
            {
                continue;
            }

            var name = resolved?.DeclaringType?.Name;
            if (name != null && name.Contains("DisplayClass", StringComparison.Ordinal))
                displayClasses.Add(name);
        }

        Assert.IsTrue(displayClasses.Count <= 1,
            "CopyHttp2FrameAsync still constructs display classes: " + string.Join(", ", displayClasses));
    }

    [TestMethod]
    public async Task Redrain_SessionWithOriginLeg_DrainsParkedFrame()
    {
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(12, cts);
        var connection = await CreateLoopbackConnectionAsync();
        using var output = new MemoryStream();
        await using var writer = new Http2FrameWriter(output, new SemaphoreSlim(1, 1));
        var leg = new Http2OriginRelayPool.OriginLeg(connection, writer, new SemaphoreSlim(1, 1), false);
        try
        {
            var hooks = new Http2Helper.CopyDrainHooks(state, leg, false, _ => Task.CompletedTask, NullLogger.Instance);
            var deferred = state.ClientOutboundDeferred;
            var flow = new Http2FlowController();
            flow.RegisterStream(1);
            var stream = state.RegisterCompressedRelayStream(1);
            stream.RequestClosed = true;
            var parked = ArrayPool<byte>.Shared.Rent(Http2FrameIntake.FrameHeaderPrefix + 1);
            parked[Http2FrameIntake.FrameHeaderPrefix] = 0x33;
            Assert.IsTrue(deferred.TryEnqueue(1, parked, Http2FrameIntake.FrameHeaderPrefix, 1, endStream: true));

            Http2Helper.RedrainSessionIfParked(leg, writer, 1, 1, deferred, flow, hooks, false);

            Assert.AreEqual(0, deferred.PendingCount(1),
                "originReceiveLeg must not skip re-draining the client-bound deferred queue");
            Assert.IsFalse(state.Streams.ContainsKey(1));
        }
        finally
        {
            state.RemoveStream(1);
            connection.Dispose();
        }
    }

    private static IEnumerable<int> NewobjTokens(byte[] il)
    {
        var single = new OpCode[256];
        var dual = new Dictionary<byte, OpCode>();
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op)
                continue;
            var value = (ushort)op.Value;
            if ((value & 0xff00) == 0xfe00)
                dual[(byte)(value & 0xff)] = op;
            else if (value <= 0xff)
                single[value] = op;
        }

        for (var i = 0; i < il.Length;)
        {
            OpCode op;
            if (il[i] == 0xfe)
            {
                if (i + 1 >= il.Length || !dual.TryGetValue(il[i + 1], out op))
                    yield break;
                i += 2;
            }
            else
            {
                op = single[il[i]];
                i++;
            }

            if (op.Value == OpCodes.Newobj.Value)
            {
                if (i + 4 <= il.Length)
                    yield return BitConverter.ToInt32(il, i);
            }

            var size = OperandSize(op.OperandType, il, i);
            if (size < 0 || i + size > il.Length)
                yield break;
            i += size;
        }
    }

    private static int OperandSize(OperandType type, byte[] il, int index)
    {
        switch (type)
        {
            case OperandType.InlineNone:
                return 0;
            case OperandType.ShortInlineBrTarget:
            case OperandType.ShortInlineI:
            case OperandType.ShortInlineVar:
                return 1;
            case OperandType.InlineVar:
                return 2;
            case OperandType.InlineI:
            case OperandType.InlineBrTarget:
            case OperandType.InlineField:
            case OperandType.InlineMethod:
            case OperandType.InlineSig:
            case OperandType.InlineString:
            case OperandType.InlineTok:
            case OperandType.InlineType:
            case OperandType.ShortInlineR:
                return 4;
            case OperandType.InlineI8:
            case OperandType.InlineR:
                return 8;
            case OperandType.InlineSwitch:
                if (index + 4 > il.Length)
                    return -1;
                var count = BitConverter.ToInt32(il, index);
                return 4 + (count * 4);
            default:
                return -1;
        }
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
            default, HttpHeader.Version20, null, null, "commit-9k");
    }
}
