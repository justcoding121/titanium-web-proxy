using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
///     Exercises the sharded TLS 1.2 server session table: concurrent access across shards, per-shard FIFO
///     eviction, queue growth on re-store, and the defensive input guards of <c>TryCopy</c>/<c>Store</c>.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class Tls12ServerSessionsShardingTests
{
    private const long ExpiresAt = 1_000_000;

    [TestInitialize]
    public void ResetSessionTableBeforeTest() => ClearAllShards();

    [TestCleanup]
    public void ResetSessionTableAfterTest() => ClearAllShards();

    private static void ClearAllShards()
    {
        FieldInfo shardsField = typeof(Tls12ServerSessions).GetField("Shards",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var shards = (Array)shardsField.GetValue(null)!;
        foreach (object shard in shards)
        {
            FieldInfo gateField = shard.GetType().GetField("Gate", BindingFlags.NonPublic | BindingFlags.Instance)!;
            object gate = gateField.GetValue(shard)!;
            lock (gate)
            {
                FieldInfo itemsField = shard.GetType().GetField("Items", BindingFlags.NonPublic | BindingFlags.Instance)!;
                ((System.Collections.IDictionary)itemsField.GetValue(shard)!).Clear();
                FieldInfo orderField = shard.GetType().GetField("Order", BindingFlags.NonPublic | BindingFlags.Instance)!;
                object order = orderField.GetValue(shard)!;
                order.GetType().GetMethod("Clear")!.Invoke(order, null);
            }
        }
    }

    private static byte[] IdFor(int tag, int value)
    {
        var id = new byte[32];
        BitConverter.GetBytes(value).CopyTo(id, 0);
        BitConverter.GetBytes(tag).CopyTo(id, 8);
        id[31] = 0xA5;
        return id;
    }

    private static Tls12ServerSession Session(byte seed, ushort cipher = 0xC02F, long expires = ExpiresAt) =>
        SessionTestFactory.Session(
            Fill(48, seed),
            Fill(12, (byte)(seed + 1)),
            Fill(12, (byte)(seed + 2)),
            cipher,
            true,
            "h2",
            "thumb-" + seed.ToString(System.Globalization.CultureInfo.InvariantCulture),
            expires);

    private static byte[] Fill(int length, byte seed)
    {
        var bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(seed + i);
        }

        return bytes;
    }

    private static object ShardFor(byte[] id)
    {
        Assert.IsTrue(Tls12SessionId.TryRead(id, out Tls12SessionId key));
        MethodInfo shardFor = typeof(Tls12ServerSessions).GetMethod("ShardFor",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return shardFor.Invoke(null, new object[] { key })!;
    }

    private static int OrderCount(object shard)
    {
        FieldInfo order = shard.GetType().GetField("Order", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return ((System.Collections.ICollection)order.GetValue(shard)!).Count;
    }

    private static bool TryCopy(byte[] id, out Tls12ServerSessions.Tls12Copied copied, long now = 100)
    {
        var master = new byte[48];
        var clientVerify = new byte[12];
        var serverVerify = new byte[12];
        return Tls12ServerSessions.TryCopy(id, now, master, clientVerify, serverVerify, out copied);
    }

    [TestMethod]
    public void ConcurrentStoreAndTryCopyAcrossManySessionIds_HitsMultipleShardsAndRoundTrips()
    {
        const int perTask = 64;
        const int tasks = 16;
        var ids = Enumerable.Range(0, perTask * tasks).Select(value => IdFor(1, value)).ToArray();
        var shards = ids.Select(ShardFor).Distinct().Count();
        Assert.IsTrue(shards > 1, "the session id set must spread across more than one shard");

        Parallel.For(0, tasks, task =>
        {
            for (int i = 0; i < perTask; i++)
            {
                int index = task * perTask + i;
                byte seed = (byte)(index % 251);
                Tls12ServerSessions.Store(ids[index], Session(seed, (ushort)(0xC02F + seed)));
                Assert.IsTrue(TryCopy(ids[index], out Tls12ServerSessions.Tls12Copied copied),
                    "a session stored by this thread must be visible to it immediately");
                Assert.AreEqual((ushort)(0xC02F + seed), copied.Cipher);
                Assert.AreEqual("thumb-" + seed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    copied.Thumbprint);
            }
        });

        foreach (byte[] id in ids)
        {
            Assert.IsTrue(TryCopy(id, out _), "every stored session must survive concurrent access");
        }
    }

    [TestMethod]
    public void StoringMoreThanPerShardCapacity_EvictsOldestInFifoOrderOnThatShard()
    {
        const int shardCapacity = Tls12ServerSessions.Capacity / 32;
        const int count = shardCapacity + 12;
        byte[] first = IdFor(2, -100);
        object shard = ShardFor(first);
        var sameShard = new List<byte[]> { first };
        for (int candidate = 0; sameShard.Count < count; candidate++)
        {
            byte[] id = IdFor(2, candidate);
            if (ReferenceEquals(ShardFor(id), shard))
            {
                sameShard.Add(id);
            }
        }

        long now = 100;
        for (int i = 0; i < sameShard.Count; i++)
        {
            Tls12ServerSessions.Store(sameShard[i], Session((byte)i));
        }

        int evicted = sameShard.Count - shardCapacity;
        for (int i = 0; i < evicted; i++)
        {
            Assert.IsFalse(Tls12ServerSessions.TryCopy(sameShard[i], now, new byte[48], new byte[12],
                new byte[12], out _), $"session {i} must have been evicted in FIFO order");
        }

        for (int i = evicted; i < sameShard.Count; i++)
        {
            Assert.IsTrue(Tls12ServerSessions.TryCopy(sameShard[i], now, new byte[48], new byte[12],
                new byte[12], out _), $"session {i} must still be present on its shard");
        }

        Assert.AreEqual(shardCapacity, OrderCount(shard));
    }

    [TestMethod]
    public void ReStoringAnExistingId_DoesNotGrowTheEvictionQueueOrEvictUntouchedSessions()
    {
        const int shardCapacity = Tls12ServerSessions.Capacity / 32;
        byte[] anchor = IdFor(3, -7);
        object shard = ShardFor(anchor);
        var sameShard = new List<byte[]> { anchor };
        for (int candidate = 0; sameShard.Count < shardCapacity + 1; candidate++)
        {
            byte[] id = IdFor(3, candidate);
            if (ReferenceEquals(ShardFor(id), shard))
            {
                sameShard.Add(id);
            }
        }

        int beforeRestore = OrderCount(shard);
        for (int i = 0; i < 10; i++)
        {
            Tls12ServerSessions.Store(anchor, Session((byte)i));
        }

        Assert.AreEqual(beforeRestore + 1, OrderCount(shard),
            "re-storing an existing session id must not enqueue duplicate eviction entries");
        Assert.IsTrue(TryCopy(anchor, out Tls12ServerSessions.Tls12Copied copied));
        Assert.AreEqual("thumb-9", copied.Thumbprint, "the latest stored session replaces the previous one");

        // Fill the shard with distinct ids: the anchor was first in, so it must be the single eviction.
        for (int i = 1; i < sameShard.Count; i++)
        {
            Tls12ServerSessions.Store(sameShard[i], Session((byte)(i + 20)));
        }

        Assert.IsFalse(TryCopy(anchor, out _), "the oldest distinct key must be evicted first");
        for (int i = 1; i < sameShard.Count; i++)
        {
            Assert.IsTrue(TryCopy(sameShard[i], out _), $"newer session {i} must survive the eviction");
        }

        Assert.AreEqual(shardCapacity, OrderCount(shard));
    }

    [TestMethod]
    public void MissingKeyAndShortBuffers_ReturnFalseAndInvalidIdsAreIgnored()
    {
        var missing = IdFor(4, -12345);
        Assert.IsFalse(Tls12ServerSessions.TryCopy(missing, 100, new byte[48], new byte[12], new byte[12], out _));

        Tls12ServerSessions.Store([1, 2, 3], Session(1));
        Assert.IsFalse(Tls12ServerSessions.TryCopy([1, 2, 3], 100, new byte[48], new byte[12], new byte[12], out _));

        byte[] id = IdFor(4, 424242);
        Tls12ServerSessions.Store(id, Session(7));
        Assert.IsFalse(Tls12ServerSessions.TryCopy(id, 100, new byte[47], new byte[12], new byte[12], out _),
            "a short master buffer must be rejected");
        Assert.IsFalse(Tls12ServerSessions.TryCopy(id, 100, new byte[48], new byte[11], new byte[12], out _),
            "a short client verify buffer must be rejected");
        Assert.IsFalse(Tls12ServerSessions.TryCopy(id, 100, new byte[48], new byte[12], new byte[11], out _),
            "a short server verify buffer must be rejected");
        Assert.IsFalse(Tls12ServerSessions.TryCopy(new byte[31], 100, new byte[48], new byte[12], new byte[12],
            out _), "a short session id must be rejected");

        Assert.IsTrue(Tls12ServerSessions.TryCopy(id, 100, new byte[48], new byte[12], new byte[12],
            out Tls12ServerSessions.Tls12Copied copied));
        Assert.AreEqual(0xC02F, copied.Cipher);
        Assert.AreEqual("thumb-7", copied.Thumbprint);
    }
}
