using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2StreamStatePoolTests
{
    [TestMethod]
    public void Return_DoesNotExceedMaxRetained_UnderConcurrentReturns()
    {
        const int cap = 8;
        var pool = new Http2StreamStatePool(cap);
        var extra = new List<Http2StreamState>(64);
        for (var i = 0; i < 64; i++)
            extra.Add(new Http2StreamState(i + 1));

        Parallel.ForEach(extra, state => pool.Return(state));

        Assert.IsTrue(pool.Retained <= cap, $"retained {pool.Retained} exceeded cap {cap}");

        var rented = 0;
        while (true)
        {
            var state = pool.RentCompressed(100 + rented);
            rented++;
            if (rented > cap + 8)
                break;
            if (pool.Retained == 0 && rented > cap)
                break;
        }

        Assert.IsTrue(pool.Retained <= cap);
    }

    [TestMethod]
    public void Return_AfterCancellationDisposed_ReplacesTokenSourceInsteadOfThrowing()
    {
        // RST / protocol-error teardown disposes the (non-relay) CTS before finalize returns the shell.
        var pool = new Http2StreamStatePool(4);
        var state = new Http2StreamState(1);
        state.Cancellation.Cancel();
        state.Cancellation.Dispose();

        pool.Return(state);

        Assert.IsFalse(state.Cancellation.IsCancellationRequested);
        var reused = pool.RentCompressed(3);
        Assert.AreSame(state, reused);
        Assert.IsFalse(reused.Cancellation.Token.IsCancellationRequested);
    }

    [TestMethod]
    public void Connection_RetainsAtMost64StreamStates()
    {
        using var cts = new CancellationTokenSource();
        var connection = new Http2ConnectionState(1, cts);
        var rented = new List<Http2StreamState>(80);
        for (var i = 0; i < 80; i++)
            rented.Add(connection.StreamStatePool.RentSessionless(i + 1));
        foreach (var shell in rented)
            connection.ReturnStreamState(shell);

        Assert.IsTrue(connection.StreamStatePool.Retained > 0);
        Assert.IsTrue(connection.StreamStatePool.Retained <= 64,
            $"retained {connection.StreamStatePool.Retained}");
    }

    [TestMethod]
    public void RentCompressed_ReusesReturnedShell()
    {
        var pool = new Http2StreamStatePool(4);
        var first = pool.RentCompressed(1);
        pool.Return(first);
        var second = pool.RentCompressed(2);
        Assert.AreSame(first, second);
        Assert.AreEqual(2, second.StreamId);
    }

    [TestMethod]
    public void CompleteAndDrainRequestBodyChannel_SkipsReadWhenThePumpAlreadyOwnsIt()
    {
        var state = new Http2StreamState(3);
        var channel = Channel.CreateUnbounded<(byte[] Buffer, int Length)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        state.InboundRequestBodyChannel = channel;
        var rented = ArrayPool<byte>.Shared.Rent(8);
        Assert.IsTrue(channel.Writer.TryWrite((rented, 4)));
        Assert.IsTrue(state.TryClaimRequestBodyReader());

        state.CompleteAndDrainRequestBodyChannel();

        Assert.IsFalse(channel.Writer.TryWrite((rented, 1)));
        Assert.IsTrue(channel.Reader.TryRead(out var stillQueued));
        Assert.AreSame(rented, stillQueued.Buffer);
        ArrayPool<byte>.Shared.Return(stillQueued.Buffer);

        var drained = new Http2StreamState(5);
        var second = Channel.CreateUnbounded<(byte[] Buffer, int Length)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        drained.InboundRequestBodyChannel = second;
        var leftover = ArrayPool<byte>.Shared.Rent(8);
        Assert.IsTrue(second.Writer.TryWrite((leftover, 2)));
        drained.CompleteAndDrainRequestBodyChannel();
        Assert.IsFalse(second.Reader.TryRead(out _));
        Assert.IsFalse(drained.TryClaimRequestBodyReader());
    }
}
