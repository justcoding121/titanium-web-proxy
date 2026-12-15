using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// Secret slabs are rented and returned once per secret, so the free list sits on the handshake path. It
/// keeps one slab per thread and a bounded shared stack behind it, and every returned slab is wiped.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class SecretBufferPoolTests
{
    [TestMethod]
    public void ASlabIsReusedByItsThreadAndComesBackZeroed()
    {
        SecretBufferPool.Clear();
        try
        {
            byte[] slab = SecretBufferPool.Rent();
            Assert.AreEqual(SecretBufferPool.SlabLength, slab.Length);
            slab[0] = 7;
            SecretBufferPool.Return(slab);

            byte[] again = SecretBufferPool.Rent();
            Assert.AreSame(slab, again, "the thread-local slot must hand the same slab back");
            Assert.IsTrue(again.AsSpan().IndexOfAnyExcept((byte)0) < 0, "a returned slab must be wiped");
        }
        finally
        {
            SecretBufferPool.Clear();
        }
    }

    [TestMethod]
    public void TheFirstReturnFillsTheThreadSlotAndTheNextTheSharedStack()
    {
        SecretBufferPool.Clear();
        try
        {
            SecretBufferPool.Return(new byte[SecretBufferPool.SlabLength]);
            Assert.AreEqual(0, SecretBufferPool.PooledCount, "the first return fills the thread slot, not the stack");

            SecretBufferPool.Return(new byte[SecretBufferPool.SlabLength]);
            Assert.AreEqual(1, SecretBufferPool.PooledCount, "the second return goes to the shared stack");

            SecretBufferPool.Rent();
            Assert.AreEqual(1, SecretBufferPool.PooledCount, "the thread slot is served before the stack");
            SecretBufferPool.Rent();
            Assert.AreEqual(0, SecretBufferPool.PooledCount, "a rent must take a slab off the shared stack");
        }
        finally
        {
            SecretBufferPool.Clear();
        }
    }

    [TestMethod]
    public void TheSharedStackStopsAtItsCapAndDropsTheOverflow()
    {
        SecretBufferPool.Clear();
        try
        {
            for (int i = 0; i < SecretBufferPool.MaxPooled + 16; i++)
            {
                SecretBufferPool.Return(new byte[SecretBufferPool.SlabLength]);
            }

            Assert.AreEqual(SecretBufferPool.MaxPooled, SecretBufferPool.PooledCount);
            SecretBufferPool.Return(new byte[SecretBufferPool.SlabLength]);
            Assert.AreEqual(SecretBufferPool.MaxPooled, SecretBufferPool.PooledCount, "a full stack must drop the return");

            SecretBufferPool.Clear();
            SecretBufferPool.Return(new byte[SecretBufferPool.SlabLength]);
            SecretBufferPool.Return(new byte[SecretBufferPool.SlabLength]);
            Assert.AreEqual(1, SecretBufferPool.PooledCount, "Clear must empty the thread slot as well");
        }
        finally
        {
            SecretBufferPool.Clear();
        }
    }

    [TestMethod]
    public void AWrongSizedSlabIsWipedAndNotPooled()
    {
        SecretBufferPool.Clear();
        try
        {
            byte[] small = new byte[SecretBufferPool.SlabLength - 1];
            small[0] = 9;
            SecretBufferPool.Return(small);
            Assert.AreEqual(0, small[0], "a slab is wiped before the size is judged");
            Assert.AreEqual(0, SecretBufferPool.PooledCount);

            byte[] large = new byte[SecretBufferPool.SlabLength + 1];
            SecretBufferPool.Return(large);
            Assert.AreEqual(0, SecretBufferPool.PooledCount);

            Assert.AreEqual(SecretBufferPool.SlabLength, SecretBufferPool.Rent().Length);
        }
        finally
        {
            SecretBufferPool.Clear();
        }
    }

    [TestMethod]
    public void AnotherThreadDoesNotReceiveThisThreadsSlab()
    {
        SecretBufferPool.Clear();
        try
        {
            byte[] slab = SecretBufferPool.Rent();
            byte[]? rentedElsewhere = null;
            var thread = new Thread(() => rentedElsewhere = SecretBufferPool.Rent());
            thread.Start();
            thread.Join();

            Assert.IsNotNull(rentedElsewhere);
            Assert.AreNotSame(slab, rentedElsewhere, "a thread-local slab must stay on its own thread");
        }
        finally
        {
            SecretBufferPool.Clear();
        }
    }

    [TestMethod]
    public void ARentedSlabIsAnOrdinaryHeapArrayRatherThanAPinnedOne()
    {
        SecretBufferPool.Clear();
        try
        {
            byte[] slab = SecretBufferPool.Rent();
            // A pinned allocation lands on the pinned object heap, which reports generation 2 straight away.
            // These secrets are short lived and need no stable address, so the slab must stay in the young
            // generation where it is collected with the rest of the handshake.
            Assert.AreNotEqual(2, GC.GetGeneration(slab), "a secret slab must not be allocated on the pinned object heap");
            Assert.AreEqual(SecretBufferPool.SlabLength, slab.Length);
        }
        finally
        {
            SecretBufferPool.Clear();
        }
    }

    [TestMethod]
    public void ConcurrentRentAndReturnStayExactAndDistinct()
    {
        SecretBufferPool.Clear();
        try
        {
            const int width = 16;
            var rented = new byte[width][];
            System.Threading.Tasks.Parallel.For(0, width, i => rented[i] = SecretBufferPool.Rent());
            var unique = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
            foreach (byte[] slab in rented)
            {
                Assert.AreEqual(SecretBufferPool.SlabLength, slab.Length);
                Assert.IsTrue(unique.Add(slab), "two live rents must not share a slab");
            }

            int failures = 0;
            System.Threading.Tasks.Parallel.For(0, 8, _ =>
            {
                for (int i = 0; i < 40; i++)
                {
                    byte[] slab = SecretBufferPool.Rent();
                    if (slab.Length != SecretBufferPool.SlabLength)
                    {
                        Interlocked.Increment(ref failures);
                    }

                    SecretBufferPool.Return(slab);
                    SecretBufferPool.Return(new byte[1]);
                }
            });
            Assert.AreEqual(0, failures);
        }
        finally
        {
            SecretBufferPool.Clear();
        }
    }
}
