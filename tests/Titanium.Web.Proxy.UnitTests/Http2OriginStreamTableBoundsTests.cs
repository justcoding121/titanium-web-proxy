#pragma warning disable TWP001
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Bounds and correctness of the origin HTTP/2 stream tables: sized by active streams (not the
///     stream id), full-id matching, wrap/collision safety, resize-race freedom, and GOAWAY targeting.
/// </summary>
[TestClass]
public class Http2OriginStreamTableBoundsTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    // -------------------------------------------------------------------------
    // StreamSlotTable<T> direct tests
    // -------------------------------------------------------------------------

    [TestMethod]
    public void StreamSlotTable_StaysBoundedAfterFarMoreStreamIdsThanCapacity()
    {
        var table = new StreamSlotTable<object>();
        var value = new object();

        // Sequential ids far beyond the ring size must never grow the table.
        for (var i = 0; i < 200_000; i++)
        {
            var id = (i * 2) + 1;
            if (!table.TryAdd(id, value))
                Assert.Fail($"add {id} failed");
            if (!table.TryRemove(id, out var removed) || !ReferenceEquals(removed, value))
                Assert.Fail($"remove {id} failed");
        }

        Assert.AreEqual(0, table.Count, "sequential ids must not leak entries");
        Assert.AreEqual(256, GetSlotLength(table), "the ring must stay fixed at 256 slots");
        Assert.AreEqual(0, GetOverflowCount(table), "the overflow table must be empty after sequential churn");

        // A burst of concurrent streams spills into the overflow table, and draining it empties both.
        var burst = new StreamSlotTable<object>();
        for (var i = 0; i < 1000; i++)
            Assert.IsTrue(burst.TryAdd((i * 2) + 1, new object()));
        Assert.AreEqual(1000, burst.Count, "the table must hold the active burst");
        Assert.AreEqual(256, GetSlotLength(burst), "the ring must stay fixed at 256 slots");
        Assert.IsTrue(GetOverflowCount(burst) > 0, "a burst larger than the ring must spill into overflow");

        for (var i = 0; i < 1000; i++)
            Assert.IsTrue(burst.TryRemove((i * 2) + 1, out _));
        Assert.AreEqual(0, burst.Count, "the burst must not leak entries");
        Assert.AreEqual(256, GetSlotLength(burst), "the ring must stay fixed at 256 slots");
        Assert.AreEqual(0, GetOverflowCount(burst), "the overflow table must be empty after the burst drains");
    }

    [TestMethod]
    public void StreamSlotTable_LongLivedStreamSurvivesWrapCollisions()
    {
        var table = new StreamSlotTable<object>();
        var longLived = new object();
        Assert.IsTrue(table.TryAdd(1, longLived));

        // 513, 1025, 1537, 2049, 2561 and 3073 all map to the same fixed ring slot as id 1:
        // (id >> 1) & 255 == 0. They must fall through to the overflow table.
        var colliding = new[] { 513, 1025, 1537, 2049, 2561, 3073 };
        foreach (var id in colliding)
            Assert.IsTrue(table.TryAdd(id, new object()), $"colliding add {id} failed");

        // The long-lived stream must still resolve to its own value, not a colliding one.
        Assert.IsTrue(table.TryGet(1, out var found));
        Assert.AreSame(longLived, found);
        foreach (var id in colliding)
            Assert.IsTrue(table.TryGet(id, out _), $"colliding get {id} failed");

        // A duplicate add must not overwrite the long-lived stream.
        Assert.IsFalse(table.TryAdd(1, new object()));
        Assert.IsTrue(table.TryGet(1, out found));
        Assert.AreSame(longLived, found);

        // Removing the colliding streams must leave the long-lived stream intact.
        foreach (var id in colliding)
            Assert.IsTrue(table.TryRemove(id, out _), $"colliding remove {id} failed");
        Assert.IsTrue(table.TryGet(1, out found));
        Assert.AreSame(longLived, found);
        Assert.AreEqual(1, table.Count);
        Assert.AreEqual(0, GetOverflowCount(table), "the overflow table must be empty after the colliding streams are removed");
    }

    [TestMethod]
    public async Task StreamSlotTable_ConcurrentOpenCloseDuringResize()
    {
        var table = new StreamSlotTable<object>();
        var longLived = new object();
        Assert.IsTrue(table.TryAdd(1, longLived));

        const int workers = 8;
        const int perWorker = 2000;
        var tasks = new Task[workers];
        for (var w = 0; w < workers; w++)
        {
            var worker = w;
            tasks[w] = Task.Run(() =>
            {
                var ids = new int[perWorker];
                for (var i = 0; i < perWorker; i++)
                {
                    var id = 3 + 2 * (worker * perWorker + i);
                    ids[i] = id;
                    if (!table.TryAdd(id, new object()))
                        throw new InvalidOperationException($"duplicate add {id}");
                }

                for (var i = 0; i < perWorker; i++)
                {
                    if (!table.TryRemove(ids[i], out _))
                        throw new InvalidOperationException($"missing remove {ids[i]}");
                }
            });
        }

        await Task.WhenAll(tasks);

        Assert.AreEqual(1, table.Count);
        Assert.IsTrue(table.TryGet(1, out var found));
        Assert.AreSame(longLived, found);
    }

    [TestMethod]
    public void StreamSlotTable_OverflowTable_HandlesRingCollisions()
    {
        var table = new StreamSlotTable<object>();
        var longLived = new object();
        Assert.IsTrue(table.TryAdd(1, longLived));

        // 513, 1025 and 1537 all map to the same fixed ring slot as id 1:
        // (id >> 1) & 255 == 0. They must fall through to the overflow table.
        var collidingIds = new[] { 513, 1025, 1537 };
        var collidingValues = new object[collidingIds.Length];
        for (var i = 0; i < collidingIds.Length; i++)
        {
            collidingValues[i] = new object();
            Assert.IsTrue(table.TryAdd(collidingIds[i], collidingValues[i]),
                $"overflow add {collidingIds[i]} failed");
        }

        // The long-lived ring stream and every overflow stream must resolve to their own value
        // (no overwrite, no misroute).
        Assert.IsTrue(table.TryGet(1, out var found));
        Assert.AreSame(longLived, found);
        for (var i = 0; i < collidingIds.Length; i++)
        {
            Assert.IsTrue(table.TryGet(collidingIds[i], out found), $"overflow get {collidingIds[i]} failed");
            Assert.AreSame(collidingValues[i], found);
        }

        Assert.AreEqual(1 + collidingIds.Length, table.Count);

        // A duplicate add of an overflow id must not overwrite it.
        Assert.IsFalse(table.TryAdd(513, new object()));
        Assert.IsTrue(table.TryGet(513, out found));
        Assert.AreSame(collidingValues[0], found);

        // Removing the overflow ids must leave the long-lived ring stream intact.
        for (var i = 0; i < collidingIds.Length; i++)
        {
            Assert.IsTrue(table.TryRemove(collidingIds[i], out var removed), $"overflow remove {collidingIds[i]} failed");
            Assert.AreSame(collidingValues[i], removed);
            Assert.IsFalse(table.TryGet(collidingIds[i], out _));
        }

        Assert.IsTrue(table.TryGet(1, out found));
        Assert.AreSame(longLived, found);
        Assert.AreEqual(1, table.Count);

        // Removing the ring id must leave the table empty.
        Assert.IsTrue(table.TryRemove(1, out var removedRing));
        Assert.AreSame(longLived, removedRing);
        Assert.AreEqual(0, table.Count);
    }

    [TestMethod]
    public async Task StreamSlotTable_ConcurrentDrainRemoveAddReturnsEachEntryExactlyOnce()
    {
        var table = new StreamSlotTable<object>();
        var returned = new ConcurrentDictionary<int, int>();

        // Ids 1, 513, 1025 and 1537 all map to ring slot 0: (id >> 1) & 255 == 0.
        var removeIds = new int[64];
        removeIds[0] = 1;
        removeIds[1] = 513;
        removeIds[2] = 1025;
        removeIds[3] = 1537;
        for (var i = 4; i < removeIds.Length; i++)
            removeIds[i] = 3 + 2 * (i - 4);

        // Disjoint even ids; 2, 514, 1026 and 1538 all map to ring slot 1.
        var addIds = new int[64];
        addIds[0] = 2;
        addIds[1] = 514;
        addIds[2] = 1026;
        addIds[3] = 1538;
        for (var i = 4; i < addIds.Length; i++)
            addIds[i] = 4 + 2 * (i - 4);

        void Record(int id) => returned.AddOrUpdate(id, 1, (_, c) => c + 1);

        const int rounds = 200;
        for (var round = 0; round < rounds; round++)
        {
            foreach (var id in removeIds)
                Assert.IsTrue(table.TryAdd(id, new Tracked(id)), $"round {round}: add {id} failed");

            var drainTask = Task.Run(() =>
            {
                foreach (var value in table.DrainAll())
                    Record(((Tracked)value).Id);
            });

            var removeTask = Task.Run(() =>
            {
                foreach (var id in removeIds)
                {
                    if (table.TryRemove(id, out var removed))
                        Record(((Tracked)removed!).Id);
                }
            });

            var addTask = Task.Run(() =>
            {
                foreach (var id in addIds)
                    Assert.IsTrue(table.TryAdd(id, new Tracked(id)), $"round {round}: concurrent add {id} failed");
            });

            await Task.WhenAll(drainTask, removeTask, addTask);

            // Collect anything the concurrent adds left behind.
            foreach (var value in table.DrainAll())
                Record(((Tracked)value).Id);

            Assert.AreEqual(0, table.Count, $"round {round}: count must be zero after drain");
        }

        // Every id added in every round must have been returned exactly once.
        var expected = new HashSet<int>(removeIds);
        expected.UnionWith(addIds);
        Assert.AreEqual(expected.Count, returned.Count, "every id must be returned");
        foreach (var id in expected)
        {
            Assert.IsTrue(returned.TryGetValue(id, out var times), $"id {id} was never returned");
            Assert.AreEqual(rounds, times, $"id {id} must be returned exactly once per round");
        }
    }

    // -------------------------------------------------------------------------
    // Http2OriginConnection integration tests
    // -------------------------------------------------------------------------

    [TestMethod]
    public async Task OriginConnection_StreamTableStaysBoundedAcrossManyStreamIds()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var connection = await Wave42FatGapTestSupport.CreateShellAsync(proxy);

        for (var i = 0; i < 20_000; i++)
        {
            var id = (i * 2) + 1;
            Register(connection, id, CreatePending());
            Assert.IsTrue(TryGet(connection, id, out _));
            Assert.IsTrue(Unregister(connection, id));
        }

        Assert.AreEqual(0, connection.ActiveStreamCount);
        Assert.AreEqual(0, GetTableCount(connection, "streamTable"), "no stream entries may leak");
        Assert.AreEqual(256, GetTableSlotLength(connection, "streamTable"), "the ring must stay fixed at 256 slots");
        Assert.AreEqual(0, GetTableOverflowCount(connection, "streamTable"), "the overflow table must be empty after drain");
    }

    [TestMethod]
    public async Task OriginConnection_LongLivedStreamSurvivesIdWrap()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var connection = await Wave42FatGapTestSupport.CreateShellAsync(proxy);

        var longLived = CreatePending();
        Register(connection, 1, longLived);

        // Advance many stream ids past the long-lived stream, opening and closing each.
        for (var i = 1; i < 10_000; i++)
        {
            var id = (i * 2) + 1;
            Register(connection, id, CreatePending());
            Assert.IsTrue(Unregister(connection, id));
        }

        Assert.IsTrue(TryGet(connection, 1, out var found));
        Assert.AreSame(longLived, found);
        Assert.AreEqual(1, connection.ActiveStreamCount);
        Assert.AreEqual(1, GetTableCount(connection, "streamTable"), "only the long-lived stream may remain");
        Assert.AreEqual(256, GetTableSlotLength(connection, "streamTable"), "the ring must stay fixed at 256 slots");
        Assert.AreEqual(0, GetTableOverflowCount(connection, "streamTable"), "the overflow table must be empty after drain");
    }

    [TestMethod]
    public async Task OriginConnection_ConcurrentOpenCloseDuringResize()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var connection = await Wave42FatGapTestSupport.CreateShellAsync(proxy);

        var longLived = CreatePending();
        Register(connection, 1, longLived);

        const int workers = 8;
        const int perWorker = 500;
        var tasks = new Task[workers];
        for (var w = 0; w < workers; w++)
        {
            var worker = w;
            tasks[w] = Task.Run(() =>
            {
                var ids = new int[perWorker];
                for (var i = 0; i < perWorker; i++)
                {
                    var id = 3 + 2 * (worker * perWorker + i);
                    ids[i] = id;
                    Register(connection, id, CreatePending());
                }

                for (var i = 0; i < perWorker; i++)
                    Assert.IsTrue(Unregister(connection, ids[i]));
            });
        }

        await Task.WhenAll(tasks);

        Assert.AreEqual(1, connection.ActiveStreamCount);
        Assert.IsTrue(TryGet(connection, 1, out var found));
        Assert.AreSame(longLived, found);
    }

    [TestMethod]
    public async Task OriginConnection_GoAwayFailsCorrectStreams()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var connection = await Wave42FatGapTestSupport.CreateShellAsync(proxy);

        var pending = new Dictionary<int, object>();
        foreach (var id in new[] { 1, 3, 5, 7, 9 })
        {
            var p = CreatePending();
            pending[id] = p;
            Register(connection, id, p);
        }

        var failAbove = typeof(Http2OriginConnection).GetMethod("FailStreamsAbove", PrivateInstance)!;
        failAbove.Invoke(connection, [5, Http2ErrorCode.NoError]);

        foreach (var id in new[] { 1, 3, 5 })
        {
            Assert.IsFalse(GetHeadersReceived(pending[id]).Task.IsFaulted, $"stream {id} must not be failed");
            Assert.IsTrue(TryGet(connection, id, out _), $"stream {id} must remain tracked");
        }

        foreach (var id in new[] { 7, 9 })
        {
            var task = GetHeadersReceived(pending[id]).Task;
            Assert.IsTrue(task.IsFaulted, $"stream {id} must be failed by GOAWAY");
            Assert.IsInstanceOfType<Http2OriginGoAwayException>(task.Exception!.InnerException);
        }
    }

    [TestMethod]
    public async Task OriginConnection_DirectGoAwayFailsCorrectStreams()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var connection = await Wave42FatGapTestSupport.CreateShellAsync(proxy);

        var pending = new Dictionary<int, DirectH1PendingStream>();
        foreach (var id in new[] { 1, 3, 5, 7, 9 })
        {
            var p = DirectH1PendingStream.Rent();
            p.Prepare(noBody: true);
            pending[id] = p;
            RegisterDirect(connection, id, p);
        }

        var failAbove = typeof(Http2OriginConnection).GetMethod("FailDirectAbove", PrivateInstance)!;
        failAbove.Invoke(connection, [5, Http2ErrorCode.NoError]);

        foreach (var id in new[] { 1, 3, 5 })
        {
            Assert.IsTrue(TryGetDirect(connection, id, out _), $"direct stream {id} must remain tracked");
            Assert.IsFalse(pending[id].WaitAsync().AsTask().IsCompleted, $"direct stream {id} must not be failed");
        }

        foreach (var id in new[] { 7, 9 })
        {
            Assert.IsFalse(TryGetDirect(connection, id, out _), $"direct stream {id} must be removed");
            await Assert.ThrowsExactlyAsync<Http2OriginGoAwayException>(async () =>
                await pending[id].WaitAsync());
        }
    }

    [TestMethod]
    public async Task OriginConnection_DirectTableAllocatedLazily()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var connection = await Wave42FatGapTestSupport.CreateShellAsync(proxy);

        var field = typeof(Http2OriginConnection).GetField("directTable", PrivateInstance)!;
        Assert.IsNull(field.GetValue(connection), "the direct table must not be allocated until used");

        var pending = DirectH1PendingStream.Rent();
        pending.Prepare(noBody: true);
        RegisterDirect(connection, 1, pending);

        Assert.IsNotNull(field.GetValue(connection), "the direct table must be allocated on first use");
        Assert.IsTrue(TryGetDirect(connection, 1, out _));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed class Tracked
    {
        internal readonly int Id;

        internal Tracked(int id) => Id = id;
    }

    private static int GetSlotLength(StreamSlotTable<object> table) =>
        ((Array)typeof(StreamSlotTable<object>).GetField("slots", PrivateInstance)!.GetValue(table)!).Length;

    private static int GetOverflowCount(StreamSlotTable<object> table) =>
        ((System.Collections.ICollection)typeof(StreamSlotTable<object>).GetField("overflow", PrivateInstance)!
            .GetValue(table)!).Count;

    private static object? GetTable(Http2OriginConnection connection, string fieldName) =>
        typeof(Http2OriginConnection).GetField(fieldName, PrivateInstance)!.GetValue(connection);

    private static int GetTableCount(Http2OriginConnection connection, string fieldName)
    {
        var table = GetTable(connection, fieldName);
        return table == null ? 0 : (int)table.GetType().GetProperty("Count", PrivateInstance)!.GetValue(table)!;
    }

    private static int GetTableSlotLength(Http2OriginConnection connection, string fieldName)
    {
        var table = GetTable(connection, fieldName);
        if (table == null)
            return 0;
        var slots = table.GetType().GetField("slots", PrivateInstance)!.GetValue(table)!;
        return ((Array)slots).Length;
    }

    private static int GetTableOverflowCount(Http2OriginConnection connection, string fieldName)
    {
        var table = GetTable(connection, fieldName);
        if (table == null)
            return 0;
        var overflow = table.GetType().GetField("overflow", PrivateInstance)!.GetValue(table)!;
        return ((System.Collections.ICollection)overflow).Count;
    }

    private static object CreatePending()
    {
        var pendingType = typeof(Http2OriginConnection).GetNestedType("PendingStream", BindingFlags.NonPublic)!;
        return Activator.CreateInstance(pendingType, PrivateInstance, binder: null, args: [], culture: null)!;
    }

    private static TaskCompletionSource<bool> GetHeadersReceived(object pending)
    {
        var field = pending.GetType().GetField("HeadersReceived", PrivateInstance)!;
        return (TaskCompletionSource<bool>)field.GetValue(pending)!;
    }

    private static void Register(Http2OriginConnection connection, int streamId, object pending) =>
        typeof(Http2OriginConnection).GetMethod("RegisterOpenedStream", PrivateInstance)!
            .Invoke(connection, [streamId, pending]);

    private static bool TryGet(Http2OriginConnection connection, int streamId, out object? pending)
    {
        var args = new object?[] { streamId, null };
        var found = (bool)typeof(Http2OriginConnection).GetMethod("TryGetStream", PrivateInstance)!
            .Invoke(connection, args)!;
        pending = args[1];
        return found;
    }

    private static bool Unregister(Http2OriginConnection connection, int streamId) =>
        (bool)typeof(Http2OriginConnection).GetMethod("TryUnregisterStream", PrivateInstance)!
            .Invoke(connection, [streamId, null])!;

    private static void RegisterDirect(Http2OriginConnection connection, int streamId, DirectH1PendingStream pending) =>
        typeof(Http2OriginConnection).GetMethod("RegisterDirect", PrivateInstance)!
            .Invoke(connection, [streamId, pending]);

    private static bool TryGetDirect(Http2OriginConnection connection, int streamId, out DirectH1PendingStream? pending)
    {
        var args = new object?[] { streamId, null };
        var found = (bool)typeof(Http2OriginConnection).GetMethod("TryGetDirect", PrivateInstance)!
            .Invoke(connection, args)!;
        pending = (DirectH1PendingStream?)args[1];
        return found;
    }
}
#pragma warning restore TWP001
