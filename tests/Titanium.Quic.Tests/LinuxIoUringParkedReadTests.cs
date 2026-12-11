using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
[DoNotParallelize]
public sealed class LinuxIoUringParkedReadTests
{
    [TestMethod]
    public void StartPrivate_FollowsTheOptOutRatherThanTheOptIn()
    {
        string? saved = Environment.GetEnvironmentVariable("TITANIUM_IO_URING");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", "0");
            Assert.IsNull(LinuxIoUringEngine.StartPrivate(8, 2048));

            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", null);
            Assert.IsFalse(LinuxIoUringProbe.IsEnvRequested());
            if (!OperatingSystem.IsLinux() || !LinuxIoUringProbe.TryProbeTcp())
            {
                Assert.IsNull(LinuxIoUringEngine.StartPrivate(8, 2048));
                return;
            }

            using LinuxIoUringEngine.Shard? shard = LinuxIoUringEngine.StartPrivate(8, 2048);
            Assert.IsNotNull(shard);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_IO_URING", saved);
        }
    }

    [TestMethod]
    public async Task OneReaderReusesTheSameSourceAcrossCycles()
    {
        var read = new LinuxIoUringEngine.ParkedRead();
        Assert.IsTrue(read.TryBegin(out short first));
        Assert.IsFalse(read.TryBegin(out _));
        Assert.IsTrue(read.IsPending);
        Assert.IsTrue(read.IsCurrent(first));
        Assert.IsTrue(read.TrySucceed(4));
        Assert.IsFalse(read.IsPending);
        Assert.IsFalse(read.TrySucceed(5));
        Assert.IsFalse(read.TryFail(new IOException("late")));
        Assert.AreEqual(4, await new ValueTask<int>(read, first));

        Assert.IsTrue(read.TryBegin(out short second));
        Assert.AreNotEqual(first, second);
        Assert.IsTrue(read.TrySucceed(0));
        Assert.AreEqual(0, await new ValueTask<int>(read, second));

        Assert.IsTrue(read.TryBegin(out short third));
        Assert.IsTrue(read.TryFail(new IOException("reset")));
        await Assert.ThrowsExactlyAsync<IOException>(async () => await new ValueTask<int>(read, third));

        Assert.IsTrue(read.TryBegin(out short fourth));
        Assert.IsTrue(read.TryFail(new ObjectDisposedException("LinuxIoUringStream")));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await new ValueTask<int>(read, fourth));

        Assert.IsTrue(read.TryBegin(out short fifth));
        Assert.IsTrue(read.TryFail(new OperationCanceledException()));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await new ValueTask<int>(read, fifth));

        Assert.IsTrue(read.TryBegin(out short parked));
        var resumed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        read.OnCompleted(
            static state =>
            {
                var pair = ((LinuxIoUringEngine.ParkedRead Source, short Token, TaskCompletionSource<int> Done))state!;
                try
                {
                    pair.Done.TrySetResult(pair.Source.GetResult(pair.Token));
                }
                catch (Exception ex)
                {
                    pair.Done.TrySetException(ex);
                }
            },
            (read, parked, resumed),
            parked,
            ValueTaskSourceOnCompletedFlags.None);
        Assert.AreEqual(ValueTaskSourceStatus.Pending, read.GetStatus(parked));
        Assert.IsTrue(read.TrySucceed(9));
        Assert.AreEqual(9, await resumed.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.IsTrue(read.TryBegin(out _));
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task RegistrationParkReusesCancelEofErrorAndDispose()
    {
        using var shard = new LinuxIoUringEngine.Shard(0, 4, 2048, true);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        bool added = false;
        SafeSocketHandle handle = socket.SafeHandle;
        handle.DangerousAddRef(ref added);
        Assert.IsTrue(added);
        long raw = socket.Handle.ToInt64();
        Assert.IsTrue(raw > 0 && raw <= int.MaxValue);
        var registration = new LinuxIoUringEngine.Registration(shard, 0, (int)raw, handle, 4);
        try
        {
            using var cancel = new CancellationTokenSource();
            ValueTask<int> parked = registration.ReadAsync(new byte[8], cancel.Token);
            Assert.IsFalse(parked.IsCompleted);
            ValueTask<int> overlap = registration.ReadAsync(new byte[4], CancellationToken.None);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await overlap);
            await cancel.CancelAsync();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await parked);

            ValueTask<int> again = registration.ReadAsync(new byte[4], CancellationToken.None);
            registration.OnRecv(0, 0, 0, false);
            Assert.AreEqual(0, await again);
            Assert.AreEqual(0, await registration.ReadAsync(new byte[4], CancellationToken.None));

            using var next = OpenRegistration(out LinuxIoUringEngine.Shard nextShard);
            try
            {
                ValueTask<int> failing = next.ReadAsync(new byte[4], CancellationToken.None);
                next.OnRecv(-32, 0, 0, false);
                IOException error = await Assert.ThrowsExactlyAsync<IOException>(async () => await failing);
                Assert.IsInstanceOfType<SocketException>(error.InnerException);
                await Assert.ThrowsExactlyAsync<IOException>(async () => await next.ReadAsync(new byte[2], CancellationToken.None));
            }
            finally
            {
                next.Dispose();
                nextShard.Dispose();
            }

            using var disposed = OpenRegistration(out LinuxIoUringEngine.Shard disposedShard);
            try
            {
                ValueTask<int> waiting = disposed.ReadAsync(new byte[4], CancellationToken.None);
                disposed.Dispose();
                await Assert.ThrowsExactlyAsync<IOException>(async () => await waiting);
                await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await disposed.ReadAsync(new byte[1], CancellationToken.None));
            }
            finally
            {
                disposed.Dispose();
                disposedShard.Dispose();
            }

            using var already = new CancellationTokenSource();
            await already.CancelAsync();
            ValueTask<int> canceled = registration.ReadAsync(new byte[1], already.Token);
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await canceled);
        }
        finally
        {
            registration.Dispose();
        }
    }

    [TestMethod]
    public async Task RegistrationKeepsOneCancelHookAcrossReads()
    {
        using var registration = OpenRegistration(out LinuxIoUringEngine.Shard shard);
        try
        {
            using var first = new CancellationTokenSource();
            var buffer = new byte[8];
            ValueTask<int> parked = registration.ReadAsync(buffer, first.Token);
            Assert.IsFalse(parked.IsCompleted);
            int registered = registration.ReaderRegistrations;
            Assert.AreEqual(1, registered);
            registration.FinishPendingRead(4);
            Assert.AreEqual(4, await parked);

            ValueTask<int> again = registration.ReadAsync(buffer, first.Token);
            Assert.AreEqual(registered, registration.ReaderRegistrations);
            registration.FinishPendingRead(2);
            Assert.AreEqual(2, await again);

            ValueTask<int> third = registration.ReadAsync(buffer, first.Token);
            await first.CancelAsync();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await third);

            using var other = new CancellationTokenSource();
            ValueTask<int> swapped = registration.ReadAsync(buffer, other.Token);
            Assert.AreEqual(registered + 1, registration.ReaderRegistrations);
            registration.FinishPendingRead(1);
            Assert.AreEqual(1, await swapped);

            ValueTask<int> plain = registration.ReadAsync(buffer, CancellationToken.None);
            Assert.AreEqual(registered + 1, registration.ReaderRegistrations);
            registration.FinishPendingRead(3);
            Assert.AreEqual(3, await plain);

            using var failing = new CancellationTokenSource();
            ValueTask<int> down = registration.ReadAsync(buffer, failing.Token);
            Assert.IsFalse(down.IsCompleted);
            registration.Fail(new IOException("down"));
            await Assert.ThrowsExactlyAsync<IOException>(async () => await down);
        }
        finally
        {
            shard.Dispose();
        }
    }

    private static LinuxIoUringEngine.Registration OpenRegistration(out LinuxIoUringEngine.Shard shard)
    {
        shard = new LinuxIoUringEngine.Shard(0, 4, 2048, true);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        bool added = false;
        SafeSocketHandle handle = socket.SafeHandle;
        handle.DangerousAddRef(ref added);
        long raw = socket.Handle.ToInt64();
        return new LinuxIoUringEngine.Registration(shard, 0, (int)raw, handle, 4);
    }
}
