using System;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class H2H1ShardLoopTests
{
    [DataTestMethod]
    [DataRow(true, true, false, true, true, true)]   // h2c, cleartext origin
    [DataRow(true, false, true, true, true, true)]   // h2tls, detachable managed TLS
    [DataRow(true, false, false, true, true, false)] // h2tls, non-detachable TLS falls back
    [DataRow(true, true, false, false, true, false)] // h1tls origin is PR3
    [DataRow(true, true, false, true, false, false)]
    [DataRow(false, true, false, true, true, false)]
    [DataRow(true, false, true, false, true, false)]
    public void Admission_Eligibility_CoversBothClientLegsAndFallbacks(
        bool connectionEligible,
        bool clientCleartext,
        bool clientTlsDetachable,
        bool originCleartext,
        bool linuxEpollEnabled,
        bool expected)
    {
        Assert.AreEqual(expected, H2H1ShardAdmission.IsEligible(connectionEligible, clientCleartext,
            clientTlsDetachable, originCleartext, linuxEpollEnabled));
    }

    [TestMethod]
    public void Admission_ResolveShard_PinsToDescriptorModuloAndRejectsInvalidInputs()
    {
        Assert.IsTrue(H2H1ShardAdmission.TryResolveShard(true, true, false, true, true, 13, 4, out int shard));
        Assert.AreEqual(1, shard);

        Assert.IsFalse(H2H1ShardAdmission.TryResolveShard(true, true, false, true, true, -1, 4, out shard));
        Assert.AreEqual(-1, shard);

        Assert.IsFalse(H2H1ShardAdmission.TryResolveShard(true, true, false, true, true, 13, 0, out shard));
        Assert.AreEqual(-1, shard);

        Assert.IsFalse(H2H1ShardAdmission.TryResolveShard(true, false, false, true, true, 13, 4, out shard));
        Assert.AreEqual(-1, shard);
    }

    [TestMethod]
    public void Admission_TryAdmit_PinsStateAndContextOnlyWhenEligible()
    {
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        var context = new H2H1BridgeContext
        {
            Server = null!,
            EndPoint = null!,
            ClientStream = null!,
            RemoteHostName = "origin.test",
            Eligible = true,
        };
        Assert.IsFalse(state.LoopAffine);
        Assert.AreEqual(-1, state.LoopShardIndex);
        Assert.AreEqual(-1, context.LoopShardIndex);

        bool admitted = H2H1ShardAdmission.TryAdmit(state, context, clientCleartext: false,
            clientTlsDetachable: false, originCleartext: true, clientDescriptor: 9,
            linuxEpollEnabled: true, shardCount: 4);
        Assert.IsFalse(admitted, "non-detachable TLS must fall back without pinning");
        Assert.IsFalse(state.LoopAffine);
        Assert.AreEqual(-1, state.LoopShardIndex);
        Assert.AreEqual(-1, context.LoopShardIndex);

        admitted = H2H1ShardAdmission.TryAdmit(state, context, clientCleartext: false,
            clientTlsDetachable: true, originCleartext: true, clientDescriptor: 9,
            linuxEpollEnabled: true, shardCount: 4);
        Assert.IsTrue(admitted);
        Assert.IsTrue(state.LoopAffine);
        Assert.AreEqual(1, state.LoopShardIndex);
        Assert.AreEqual(1, context.LoopShardIndex);
        Assert.AreEqual(0, state.ClientWriteLockAcquisitions);
    }

    [TestMethod]
    public void WriterQueue_CoalescesFramesInOrderAndHandlesPartialSend()
    {
        var queue = new H2H1LoopWriterQueue(Http2WireBufferPool.Shared);
        ReadOnlySpan<byte> first = new byte[] { 1, 2, 3 };
        ReadOnlySpan<byte> second = new byte[] { 4, 5 };
        ReadOnlySpan<byte> third = new byte[] { 6, 7, 8, 9 };
        Assert.IsTrue(queue.TryEnqueue(first));
        Assert.IsTrue(queue.TryEnqueue(second));
        Assert.IsTrue(queue.TryEnqueue(third));
        Assert.AreEqual(3, queue.Count);
        Assert.AreEqual(9, queue.PendingBytes);
        Assert.AreEqual(3, queue.Rents);

        Span<byte> head = stackalloc byte[4];
        Assert.AreEqual(4, queue.CopyTo(head));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, head.ToArray());

        queue.Consume(4);
        Assert.AreEqual(5, queue.PendingBytes);
        Assert.AreEqual(2, queue.Count);
        Assert.AreEqual(1, queue.Returns, "the first buffer is returned once fully sent");

        Span<byte> rest = stackalloc byte[16];
        Assert.AreEqual(5, queue.CopyTo(rest));
        CollectionAssert.AreEqual(new byte[] { 5, 6, 7, 8, 9 }, rest.Slice(0, 5).ToArray());

        queue.Consume(5);
        Assert.AreEqual(0, queue.PendingBytes);
        Assert.AreEqual(0, queue.Count);
        Assert.AreEqual(3, queue.Returns);
        Assert.IsTrue(queue.IsBalanced);
    }

    [TestMethod]
    public void WriterQueue_RejectsEmptyAndOverflowWithoutRenting()
    {
        var queue = new H2H1LoopWriterQueue(Http2WireBufferPool.Shared);
        Assert.IsFalse(queue.TryEnqueue(ReadOnlySpan<byte>.Empty));
        Assert.AreEqual(0, queue.Rents);

        for (int i = 0; i < H2H1LoopWriterQueue.MaxQueuedBuffers; i++)
            Assert.IsTrue(queue.TryEnqueue(new byte[] { (byte)i }));

        Assert.IsFalse(queue.TryEnqueue(new byte[] { 42 }));
        Assert.AreEqual(H2H1LoopWriterQueue.MaxQueuedBuffers, queue.Rents);
        Assert.AreEqual(H2H1LoopWriterQueue.MaxQueuedBuffers, queue.Count);

        queue.ReturnAll();
        Assert.AreEqual(0, queue.Count);
        Assert.AreEqual(0, queue.PendingBytes);
        Assert.IsTrue(queue.IsBalanced);
    }

    [TestMethod]
    public void TurnReadyList_DefersWorkUntilDrainAndPreservesOrder()
    {
        var ready = new H2H1TurnReadyList<int>();
        for (int i = 0; i < 9; i++)
            ready.Add(i * 10);

        Assert.AreEqual(9, ready.Count);
        Assert.AreEqual(0, ready[0]);
        Assert.AreEqual(80, ready[8]);

        ready.Clear();
        Assert.AreEqual(0, ready.Count);
        ready.Add(7);
        Assert.AreEqual(1, ready.Count);
        Assert.AreEqual(7, ready[0]);
    }

    [TestMethod]
    public void WriterQueue_RejectsNullPoolAndOutOfRangeConsume()
    {
        Assert.ThrowsException<ArgumentNullException>(() => new H2H1LoopWriterQueue(null!));
        var queue = new H2H1LoopWriterQueue(Http2WireBufferPool.Shared);
        Assert.IsTrue(queue.TryEnqueue(new byte[] { 1, 2 }));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => queue.Consume(-1));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => queue.Consume(3));
        Assert.AreEqual(2, queue.PendingBytes);
        queue.ReturnAll();
        Assert.IsTrue(queue.IsBalanced);
    }

    [TestMethod]
    public void Admission_TryAdmit_RejectsNullArguments()
    {
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        var context = new H2H1BridgeContext
        {
            Server = null!,
            EndPoint = null!,
            ClientStream = null!,
            RemoteHostName = "origin.test",
            Eligible = true,
        };
        Assert.ThrowsException<ArgumentNullException>(() => H2H1ShardAdmission.TryAdmit(null!, context,
            true, false, true, 1, true, 4));
        Assert.ThrowsException<ArgumentNullException>(() => H2H1ShardAdmission.TryAdmit(state, null!,
            true, false, true, 1, true, 4));
    }
}
