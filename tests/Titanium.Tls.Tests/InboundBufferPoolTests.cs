using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
[DoNotParallelize]
public sealed class InboundBufferPoolTests
{
    [TestMethod]
    public void CapReusesTheFixedStackAndDropsTheOverflow()
    {
        var drained = new List<byte[]>();
        for (int i = 0; i < InboundBufferPool.MaxPooled + 1; i++)
            drained.Add(InboundBufferPool.Rent());

        var batch = new byte[InboundBufferPool.MaxPooled + 5][];
        for (int i = 0; i < batch.Length; i++)
        {
            batch[i] = new byte[InboundBufferPool.BufferLength];
            batch[i][0] = (byte)(i + 1);
        }

        foreach (byte[] buffer in batch)
            InboundBufferPool.Return(buffer);

        byte[] threadLocal = InboundBufferPool.Rent();
        Assert.AreSame(batch[0], threadLocal);

        var fromStack = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < InboundBufferPool.MaxPooled; i++)
        {
            byte[] rented = InboundBufferPool.Rent();
            Assert.AreEqual(InboundBufferPool.BufferLength, rented.Length);
            Assert.IsTrue(fromStack.Add(rented));
        }

        for (int i = 1; i <= InboundBufferPool.MaxPooled; i++)
            Assert.IsTrue(fromStack.Contains(batch[i]), "a buffer inside the cap was not reused");

        byte[] fresh = InboundBufferPool.Rent();
        Assert.AreEqual(InboundBufferPool.BufferLength, fresh.Length);
        Assert.IsFalse(fromStack.Contains(fresh));
        for (int i = InboundBufferPool.MaxPooled + 1; i < batch.Length; i++)
            Assert.AreNotSame(batch[i], fresh);

        byte[]?[] free = (byte[]?[])typeof(InboundBufferPool)
            .GetField("Free", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;
        Assert.IsTrue(Array.TrueForAll(free, static slot => slot is null));

        InboundBufferPool.Return(threadLocal);
        InboundBufferPool.Return(fresh);
        foreach (byte[] buffer in fromStack)
            InboundBufferPool.Return(buffer);
        foreach (byte[] buffer in drained)
            InboundBufferPool.Return(buffer);
    }

    [TestMethod]
    public void OversizedAndUndersizedBuffersAreRejected()
    {
        byte[] pinned = InboundBufferPool.Rent();
        InboundBufferPool.Return(pinned);
        InboundBufferPool.Return(new byte[3]);
        InboundBufferPool.Return(new byte[InboundBufferPool.BufferLength + 1]);

        byte[] again = InboundBufferPool.Rent();
        Assert.AreSame(pinned, again);
        Assert.AreEqual(InboundBufferPool.BufferLength, again.Length);
        InboundBufferPool.Return(again);
    }

    [TestMethod]
    public void ConcurrentRentAndReturnStayExactAndDistinct()
    {
        const int width = 24;
        var rented = new byte[width][];
        Parallel.For(0, width, i => rented[i] = InboundBufferPool.Rent());
        var unique = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        foreach (byte[] buffer in rented)
        {
            Assert.AreEqual(InboundBufferPool.BufferLength, buffer.Length);
            Assert.IsTrue(unique.Add(buffer));
        }

        int failures = 0;
        Parallel.For(0, 8, _ =>
        {
            for (int i = 0; i < 30; i++)
            {
                byte[] buffer = InboundBufferPool.Rent();
                if (buffer.Length != InboundBufferPool.BufferLength)
                    Interlocked.Increment(ref failures);
                InboundBufferPool.Return(buffer);
                InboundBufferPool.Return(new byte[1]);
                InboundBufferPool.Return(new byte[InboundBufferPool.BufferLength + 4]);
            }
        });
        Assert.AreEqual(0, failures);

        foreach (byte[] buffer in rented)
            InboundBufferPool.Return(buffer);
    }
}
