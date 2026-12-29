using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http3;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class SohSpscRingBufferTests
{
    private const int SlotBytes = 16 * 1024;

    [TestMethod]
    public async Task WriteRead_RoundTrip_PreservesPayload()
    {
        using var ring = new SohSpscRingBuffer(4);
        var payload = new byte[] { 1, 2, 3, 4, 5 };
        await ring.WriteAsync(payload, CancellationToken.None);
        ring.Complete(null);

        var slot = await ring.ReadAsync(CancellationToken.None);
        Assert.IsNotNull(slot);
        var (buffer, length) = slot!.Value;
        try
        {
            Assert.AreEqual(payload.Length, length);
            CollectionAssert.AreEqual(payload, buffer.AsSpan(0, length).ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        Assert.IsNull(await ring.ReadAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task WriteLargerThanSlot_SlicesAcrossSlots()
    {
        using var ring = new SohSpscRingBuffer(4);
        var payload = new byte[(SlotBytes * 2) + 100];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        await ring.WriteAsync(payload, CancellationToken.None);
        ring.Complete(null);

        var received = new byte[payload.Length];
        var offset = 0;
        while (true)
        {
            var slot = await ring.ReadAsync(CancellationToken.None);
            if (slot is null)
            {
                break;
            }

            var (buffer, length) = slot.Value;
            try
            {
                buffer.AsSpan(0, length).CopyTo(received.AsSpan(offset));
                offset += length;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        Assert.AreEqual(payload.Length, offset);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public async Task CompleteNull_CleanEnd_ReaderReturnsNull()
    {
        using var ring = new SohSpscRingBuffer(4);
        ring.Complete(null);
        Assert.IsNull(await ring.ReadAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task CompleteError_ReaderSurfacesError()
    {
        using var ring = new SohSpscRingBuffer(4);
        var error = new InvalidOperationException("boom");
        ring.Complete(error);

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await ring.ReadAsync(CancellationToken.None));
        Assert.AreSame(error, thrown);
    }

    [TestMethod]
    public async Task Complete_FirstErrorWins()
    {
        using var ring = new SohSpscRingBuffer(4);
        var first = new InvalidOperationException("first");
        ring.Complete(first);
        ring.Complete(new ApplicationException("second"));

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await ring.ReadAsync(CancellationToken.None));
        Assert.AreSame(first, thrown);
    }

    [TestMethod]
    public async Task BoundedCapacity_Backpressure_BlocksWriterUntilRead()
    {
        using var ring = new SohSpscRingBuffer(1);
        await ring.WriteAsync(new byte[8], CancellationToken.None);

        var second = ring.WriteAsync(new byte[8], CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(second.IsCompleted, "second write should block on the full ring");

        var slot = await ring.ReadAsync(CancellationToken.None);
        Assert.IsNotNull(slot);
        ArrayPool<byte>.Shared.Return(slot!.Value.Buffer);

        await second;
    }

    [TestMethod]
    public async Task Complete_UnblocksBlockedWriter_Silently()
    {
        using var ring = new SohSpscRingBuffer(1);
        await ring.WriteAsync(new byte[8], CancellationToken.None);

        var blocked = ring.WriteAsync(new byte[8], CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.IsFalse(blocked.IsCompleted, "writer should be blocked on the full ring");

        ring.Complete(null);
        await blocked;
    }

    [TestMethod]
    public async Task WriteEmpty_IsNoOp()
    {
        using var ring = new SohSpscRingBuffer(4);
        await ring.WriteAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        ring.Complete(null);
        Assert.IsNull(await ring.ReadAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task WriteWithCancelledToken_ThrowsOperationCanceled()
    {
        using var ring = new SohSpscRingBuffer(4);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        try
        {
            await ring.WriteAsync(new byte[8], cts.Token);
            Assert.Fail("expected cancellation");
        }
        catch (OperationCanceledException)
        {
            // expected
        }
    }

    [TestMethod]
    public async Task Dispose_ReturnsUnreadSlots_AndIsIdempotent()
    {
        var ring = new SohSpscRingBuffer(4);
        await ring.WriteAsync(new byte[100], CancellationToken.None);
        ring.Dispose();
        ring.Dispose();
        var slots = ((byte[]? Buffer, int Length)[])typeof(SohSpscRingBuffer)
            .GetField("_slots", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(ring)!;
        foreach (var entry in slots)
            Assert.IsNull(entry.Buffer, "dispose returns every unread slot");
    }

    [TestMethod]
    public async Task WriteAfterComplete_ReturnsSilently()
    {
        using var ring = new SohSpscRingBuffer(4);
        ring.Complete(null);
        await ring.WriteAsync(new byte[8], CancellationToken.None);
        Assert.IsNull(await ring.ReadAsync(CancellationToken.None), "a write after completion is dropped");
    }

    [TestMethod]
    public void TryRead_EmptyRing_ReturnsFalse()
    {
        using var ring = new SohSpscRingBuffer(4);
        Assert.IsFalse(ring.TryRead(out _));
    }

    [TestMethod]
    public async Task TryRead_AfterWrite_ReturnsSlotAndAdvances()
    {
        using var ring = new SohSpscRingBuffer(4);
        var payload = new byte[] { 9, 8, 7 };
        await ring.WriteAsync(payload, CancellationToken.None);

        Assert.IsTrue(ring.TryRead(out var slot));
        try
        {
            Assert.AreEqual(payload.Length, slot.Length);
            CollectionAssert.AreEqual(payload, slot.Buffer.AsSpan(0, slot.Length).ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(slot.Buffer);
        }

        Assert.IsFalse(ring.TryRead(out _));
    }

    [TestMethod]
    public async Task TryRead_DrainsAllReadySlots_InOrder()
    {
        using var ring = new SohSpscRingBuffer(8);
        var payloads = new[]
        {
            new byte[] { 1, 1, 1 },
            new byte[] { 2, 2, 2, 2 },
            new byte[] { 3 }
        };
        foreach (var payload in payloads)
            await ring.WriteAsync(payload, CancellationToken.None);

        var drained = new List<byte[]>();
        while (ring.TryRead(out var slot))
        {
            try
            {
                drained.Add(slot.Buffer.AsSpan(0, slot.Length).ToArray());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(slot.Buffer);
            }
        }

        Assert.AreEqual(payloads.Length, drained.Count);
        for (var i = 0; i < payloads.Length; i++)
            CollectionAssert.AreEqual(payloads[i], drained[i]);
        Assert.IsFalse(ring.TryRead(out _));
    }

    [TestMethod]
    public async Task TryRead_CompletedEmptyRing_ReturnsFalse_AndReadAsyncStillCompletes()
    {
        using var ring = new SohSpscRingBuffer(4);
        ring.Complete(null);
        Assert.IsFalse(ring.TryRead(out _));
        Assert.IsNull(await ring.ReadAsync(CancellationToken.None));
    }
}