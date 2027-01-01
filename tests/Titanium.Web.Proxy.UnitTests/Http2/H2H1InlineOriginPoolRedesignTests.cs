using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class H2H1InlineOriginPoolRedesignTests
{
    private static readonly H2H1InlineOriginKey Key = new(0x7f000001u, 8080);
    private static readonly H2H1InlineOriginKey OtherKey = new(0x7f000001u, 8081);

    private class FakeLeg : IH2H1InlineOriginLeg
    {
        internal int CloseCalls { get; private set; }

        internal int WriteCalls { get; private set; }

        public H2H1InlineIoStatus Write(ReadOnlySpan<byte> source, out int written)
        {
            WriteCalls++;
            written = source.Length;
            return H2H1InlineIoStatus.Progress;
        }

        public H2H1InlineIoStatus Read(Span<byte> destination, out int read)
        {
            read = 0;
            return H2H1InlineIoStatus.WouldBlock;
        }

        public void Close() => CloseCalls++;
    }

    private sealed class PoolingLeg : FakeLeg, IH2H1InlineOriginLegPooling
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

    private static H2H1InlineOriginWaiter Waiter(
        List<(int Descriptor, IH2H1InlineOriginLeg? Leg)> ready,
        bool tls = false)
    {
        return new H2H1InlineOriginWaiter(Key, tls, (descriptor, leg) => ready.Add((descriptor, leg)));
    }

    [TestMethod]
    public void RentReturn_ReusesIdleDescriptorAndTracksLiveCount()
    {
        var closed = new List<int>();
        var returned = new List<int>();
        using var pool = new H2H1InlineOriginPool(
            capacity: 2,
            descriptor => closed.Add(descriptor),
            maxPerShard: 2,
            originCeiling: 4);
        pool.DescriptorReturned = returned.Add;

        var first = pool.TryAcquire(Key, tls: false, waiter: null, out var firstDescriptor, out _);
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Dial, first);
        Assert.AreEqual(-1, firstDescriptor);
        Assert.AreEqual(1, pool.LiveCount);

        var second = pool.TryAcquire(Key, tls: false, waiter: null, out _, out _);
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Dial, second);
        Assert.AreEqual(2, pool.LiveCount);

        Assert.IsTrue(pool.Return(Key, 41, null, tls: false));
        Assert.IsTrue(pool.Return(Key, 42, null, tls: false));
        Assert.AreEqual(2, pool.Count, "Both returned descriptors must park while under the idle cap.");
        Assert.AreEqual(2, pool.LiveCount);
        CollectionAssert.AreEqual(new[] { 41, 42 }, returned);

        var rentedFirst = pool.TryAcquire(Key, tls: false, waiter: null, out var descriptor, out _);
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Rented, rentedFirst);
        Assert.AreEqual(41, descriptor, "Idle descriptors must be handed out in FIFO order.");
        Assert.AreEqual(1, pool.Count);
        Assert.AreEqual(2, pool.LiveCount);

        var rentedSecond = pool.TryAcquire(Key, tls: false, waiter: null, out descriptor, out _);
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Rented, rentedSecond);
        Assert.AreEqual(42, descriptor);
        Assert.AreEqual(0, pool.Count);

        pool.ReleaseLive(Key);
        pool.ReleaseLive(Key);
        Assert.AreEqual(0, pool.LiveCount);
        Assert.AreEqual(0, closed.Count, "A checked-out descriptor is closed by its stream, not the pool.");
    }

    [TestMethod]
    public void IdleCap_RefusesExcessReturnAndReleasesItsLiveSlot()
    {
        var closed = new List<int>();
        using var pool = new H2H1InlineOriginPool(
            capacity: 1,
            descriptor => closed.Add(descriptor),
            maxPerShard: 4,
            originCeiling: 8);

        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Dial,
            pool.TryAcquire(Key, tls: false, waiter: null, out _, out _));
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Dial,
            pool.TryAcquire(Key, tls: false, waiter: null, out _, out _));
        Assert.AreEqual(2, pool.LiveCount);

        Assert.IsTrue(pool.Return(Key, 10, null, tls: false));
        Assert.AreEqual(1, pool.Count);
        Assert.AreEqual(2, pool.LiveCount);

        Assert.IsFalse(pool.Return(Key, 11, null, tls: false),
            "A return past the idle cap must be refused so the caller closes the descriptor.");
        Assert.AreEqual(1, pool.Count);
        Assert.AreEqual(1, pool.LiveCount, "The refused descriptor's live slot must be released.");
        Assert.AreEqual(0, closed.Count);

        Assert.AreEqual(0, pool.WaiterCount);
        var rented = pool.TryAcquire(Key, tls: false, waiter: null, out var descriptor, out _);
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Rented, rented);
        Assert.AreEqual(10, descriptor);
    }

    [TestMethod]
    public void OriginCeiling_QueuesWaitersAndHandsOffDirectlyInFifoOrder()
    {
        var ready = new List<(int Descriptor, IH2H1InlineOriginLeg? Leg)>();
        using var pool = new H2H1InlineOriginPool(
            capacity: 4,
            maxPerShard: 4,
            originCeiling: 2);

        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Dial,
            pool.TryAcquire(Key, tls: false, waiter: null, out _, out _));
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Dial,
            pool.TryAcquire(Key, tls: false, waiter: null, out _, out _));
        Assert.AreEqual(2, pool.LiveCount);

        var firstWaiter = Waiter(ready);
        var secondWaiter = Waiter(ready);
        var thirdWaiter = Waiter(ready);
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Wait,
            pool.TryAcquire(Key, tls: false, firstWaiter, out _, out _));
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Wait,
            pool.TryAcquire(Key, tls: false, secondWaiter, out _, out _));
        Assert.AreEqual(2, pool.WaiterCount);
        Assert.AreEqual(2, pool.LiveCount, "A waiter must not raise the live count past the ceiling.");

        pool.ReleaseLive(Key);
        Assert.AreEqual(1, ready.Count);
        Assert.AreEqual(-1, ready[0].Descriptor, "A closed connection grants a FIFO dial turn to the oldest waiter.");
        Assert.IsFalse(firstWaiter.Active);
        Assert.AreEqual(1, pool.WaiterCount);
        Assert.AreEqual(2, pool.LiveCount, "The dial turn reserves the released live slot.");

        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Wait,
            pool.TryAcquire(Key, tls: false, thirdWaiter, out _, out _));
        Assert.AreEqual(2, pool.WaiterCount);

        Assert.IsTrue(pool.Return(Key, 50, null, tls: false));
        Assert.AreEqual(2, ready.Count);
        Assert.AreEqual(50, ready[1].Descriptor, "The oldest remaining waiter must receive the returning descriptor directly.");
        Assert.IsFalse(secondWaiter.Active);
        Assert.AreEqual(1, pool.WaiterCount);
        Assert.AreEqual(2, pool.LiveCount);

        Assert.IsTrue(pool.Return(Key, 51, null, tls: false));
        Assert.AreEqual(3, ready.Count);
        Assert.AreEqual(51, ready[2].Descriptor);
        Assert.IsFalse(thirdWaiter.Active);
        Assert.AreEqual(0, pool.WaiterCount);
        Assert.AreEqual(2, pool.LiveCount);
    }

    [TestMethod]
    public void FifoHandoff_SkipsCanceledWaiterAndKeepsOtherDestinationIsolated()
    {
        var ready = new List<(int Descriptor, IH2H1InlineOriginLeg? Leg)>();
        using var pool = new H2H1InlineOriginPool(
            capacity: 4,
            maxPerShard: 4,
            originCeiling: 1);

        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Dial,
            pool.TryAcquire(Key, tls: false, waiter: null, out _, out _));
        var first = Waiter(ready);
        var second = Waiter(ready);
        var otherWaiter = new H2H1InlineOriginWaiter(OtherKey, false, (descriptor, leg) => ready.Add((descriptor, leg)));
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Wait,
            pool.TryAcquire(Key, tls: false, first, out _, out _));
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Wait,
            pool.TryAcquire(Key, tls: false, second, out _, out _));
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Dial,
            pool.TryAcquire(OtherKey, tls: false, otherWaiter, out _, out _));

        pool.CancelWaiter(first);
        Assert.AreEqual(1, pool.WaiterCount);
        Assert.AreEqual(0, ready.Count);

        Assert.IsTrue(pool.Return(Key, 70, null, tls: false));
        Assert.AreEqual(1, ready.Count);
        Assert.AreEqual(70, ready[0].Descriptor, "The canceled waiter must be skipped and the next FIFO waiter served.");
        Assert.IsFalse(second.Active);
        Assert.AreEqual(2, pool.LiveCount, "Each destination has its own live ceiling reservation.");
    }

    [TestMethod]
    public void TlsDirectHandoff_ParksLegAndTransfersItToWaiter()
    {
        var ready = new List<(int Descriptor, IH2H1InlineOriginLeg? Leg)>();
        using var pool = new H2H1InlineOriginPool(
            capacity: 4,
            maxPerShard: 4,
            originCeiling: 1);

        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Dial,
            pool.TryAcquire(Key, tls: true, waiter: null, out _, out _));
        var waiter = Waiter(ready, tls: true);
        Assert.AreEqual(H2H1InlineOriginAcquireStatus.Wait,
            pool.TryAcquire(Key, tls: true, waiter, out _, out _));

        var leg = new PoolingLeg();
        Assert.IsTrue(pool.Return(Key, 88, leg, tls: true));
        Assert.AreEqual(1, leg.ParkCalls, "A pooled TLS leg is parked before handoff or parking.");
        Assert.AreEqual(1, ready.Count);
        Assert.AreEqual(88, ready[0].Descriptor);
        Assert.AreSame(leg, ready[0].Leg);
        Assert.AreEqual(1, pool.LiveCount);
        Assert.AreEqual(0, pool.Count);
    }
}



