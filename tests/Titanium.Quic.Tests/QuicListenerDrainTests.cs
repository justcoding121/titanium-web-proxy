#pragma warning disable CA1416 // The test names the BCL stream type. It does not open a platform listener.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
/// The listener receive loop drains every datagram the socket already holds in one pass, without an await per datagram,
/// and keeps a datagram that arrives while the pass is running. These drive the loop over a fake transport so the
/// number of passes and the number of receive calls are observable.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicListenerDrainTests
{
    private static readonly IPEndPoint Local = new(IPAddress.Loopback, 443);

    private static readonly IPEndPoint Remote = new(IPAddress.Loopback, 50000);

    [TestMethod]
    [Timeout(15000)]
    public async Task ABurstOfDatagramsIsDrainedInOnePass()
    {
        const int burst = 12;
        Assert.IsTrue(
            ManagedQuicListener.YieldListenerBurst(true, burst),
            "the burst must be past the fairness cap so the drain is exercised beyond it");
        var transport = new ScriptedTransport();
        transport.EnqueueFirst(Datagram(0));
        for (int i = 1; i < burst; i++)
        {
            transport.EnqueueQueued(Datagram(i));
        }

        bool counters = QuicPathCounters.Enabled;
        QuicPathCounters.Enabled = true;
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();
        try
        {
            await using ManagedQuicListener listener = ManagedQuicListener.CreateForTest(transport, NoHandshake, TimeSpan.FromSeconds(5));
            QuicPathCounters.Snapshot used = QuicPathCounters.Read().Since(before);

            Assert.AreEqual(1, used.ListenerWakes, "the burst was split across more than one pass");
            Assert.AreEqual(burst, used.ListenerDatagrams, "not every datagram of the burst was taken");
            Assert.AreEqual(2, transport.ReceiveQueuedCalls, "the queued drain ran more than once for one burst");
            Assert.AreEqual(2, transport.ReceiveAsyncCalls, "the loop posted a receive per datagram instead of one for the next readiness");
        }
        finally
        {
            QuicPathCounters.Enabled = counters;
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ADatagramArrivingDuringProcessingIsNotLost()
    {
        var transport = new ScriptedTransport();
        transport.EnqueueFirst(Datagram(0));
        transport.EnqueueFirst(Datagram(1));

        bool counters = QuicPathCounters.Enabled;
        QuicPathCounters.Enabled = true;
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();
        try
        {
            await using ManagedQuicListener listener = ManagedQuicListener.CreateForTest(transport, NoHandshake, TimeSpan.FromSeconds(5));
            QuicPathCounters.Snapshot used = QuicPathCounters.Read().Since(before);

            Assert.AreEqual(1, used.ListenerWakes, "the second datagram was not taken in the same pass");
            Assert.AreEqual(2, used.ListenerDatagrams, "the datagram that arrived during processing was lost");
            Assert.AreEqual(3, transport.ReceiveAsyncCalls, "the loop did not post the next receive after the second datagram");
        }
        finally
        {
            QuicPathCounters.Enabled = counters;
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task ABurstPastMaxBatchIsSplitAcrossTwoPasses()
    {
        const int burst = 40;
        var transport = new ScriptedTransport();
        transport.EnqueueFirst(Datagram(0));
        for (int i = 1; i < burst; i++)
        {
            transport.EnqueueQueued(Datagram(i));
        }

        bool counters = QuicPathCounters.Enabled;
        QuicPathCounters.Enabled = true;
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();
        try
        {
            await using ManagedQuicListener listener = ManagedQuicListener.CreateForTest(transport, NoHandshake, TimeSpan.FromSeconds(5));
            QuicPathCounters.Snapshot used = QuicPathCounters.Read().Since(before);

            Assert.AreEqual(2, used.ListenerWakes, "the batch cap did not end the first pass");
            Assert.AreEqual(burst, used.ListenerDatagrams, "not every datagram of the burst was taken");
        }
        finally
        {
            QuicPathCounters.Enabled = counters;
        }
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task PendingReceiveAddsAtMostSevenHundredBytesPerWake()
    {
        var transport = new AllocationTransport();
        ManagedQuicListener listener = ManagedQuicListener.CreateForTest(transport, NoHandshake, TimeSpan.FromSeconds(5));
        try
        {
            const int warmup = 64;
            const int count = 256;
            const int passes = 5;
            _ = MeasurePendingPass(transport, warmup);
            _ = MeasureImmediatePass(transport, warmup);
            var extras = new double[passes];
            for (int pass = 0; pass < passes; pass++)
            {
                double pendingPerReceive = MeasurePendingPass(transport, count);
                double immediatePerReceive = MeasureImmediatePass(transport, count);
                extras[pass] = pendingPerReceive - immediatePerReceive;
            }

            Array.Sort(extras);
            double median = extras[passes / 2];
            Assert.IsTrue(median <= 700, "pending receive added " + median.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " median extra bytes per wake (passes: " + string.Join(", ", Array.ConvertAll(extras, value => value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))) + ")");
        }
        finally
        {
            ValueTask dispose = listener.DisposeAsync();
            transport.Cancel();
            await dispose;
        }
    }

    private static double MeasurePendingPass(AllocationTransport transport, int count)
    {
        while (!transport.HasPending)
        {
            Thread.SpinWait(1);
        }

        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                while (!transport.HasPending)
                {
                    Thread.SpinWait(1);
                }
            }

            transport.Complete(1);
        }

        while (!transport.HasPending)
        {
            Thread.SpinWait(1);
        }

        long after = GC.GetTotalAllocatedBytes(precise: true);
        return (after - before) / (double)count;
    }

    private static double MeasureImmediatePass(AllocationTransport transport, int count)
    {
        while (!transport.HasPending)
        {
            Thread.SpinWait(1);
        }

        long before = GC.GetTotalAllocatedBytes(precise: true);
        transport.ImmediateCount = count - 1;
        transport.Complete(1);
        while (Volatile.Read(ref transport.ImmediateCount) != 0 || !transport.HasPending)
        {
            Thread.SpinWait(1);
        }

        long after = GC.GetTotalAllocatedBytes(precise: true);
        return (after - before) / (double)count;
    }

    private static byte[] Datagram(int index) => [0x00, (byte)index];

    private static ValueTask<ManagedQuicServerConnectionOptions> NoHandshake(
        ManagedQuicConnection connection,
        SslClientHelloInfo hello,
        CancellationToken cancellationToken)
    {
        throw new InvalidOperationException("The drain test sends no handshake.");
    }

    private sealed class AllocationTransport : IUdpPacketTransport
    {
        private readonly ReusableReceiveSource _source = new();

        private int _receiveCalls;

        private volatile bool _hasPending;

        internal int ImmediateCount;

        internal bool HasPending => _hasPending;

        internal int ReceiveCalls => Volatile.Read(ref _receiveCalls);

        public IPEndPoint LocalEndpoint => Local;

        public int MaximumDatagramSize => 1200;

        public bool DatagramPending => false;

        internal void Complete(int length)
        {
            _hasPending = false;
            _source.Complete(new UdpReceived(length, Remote));
        }

        internal void Cancel() => _source.Cancel(new OperationCanceledException());

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken) =>
            new(datagram.Length);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) =>
            new(datagrams.Length);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _receiveCalls);
            buffer.Span[0] = 0x40;
            int immediate = Volatile.Read(ref ImmediateCount);
            if (immediate > 0)
            {
                Volatile.Write(ref ImmediateCount, immediate - 1);
                return new ValueTask<UdpReceived>(new UdpReceived(1, Remote));
            }

            _hasPending = true;
            return _source.Next();
        }

        public void Dispose()
        {
        }
    }

    private sealed class ReusableReceiveSource : IValueTaskSource<UdpReceived>
    {
        private ManualResetValueTaskSourceCore<UdpReceived> _core;

        internal ValueTask<UdpReceived> Next()
        {
            _core.Reset();
            return new ValueTask<UdpReceived>(this, _core.Version);
        }

        internal void Complete(UdpReceived received) => _core.SetResult(received);

        internal void Cancel(Exception error) => _core.SetException(error);

        public UdpReceived GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class ScriptedTransport : IUdpPacketTransport
    {
        private readonly object _gate = new();

        private readonly Queue<byte[]> _first = new();

        private readonly Queue<byte[]> _queued = new();

        private readonly List<byte[]> _taken = new();

        private TaskCompletionSource<UdpReceived>? _waiting;

        private bool _disposed;

        internal int ReceiveAsyncCalls { get; private set; }

        internal int ReceiveQueuedCalls { get; private set; }

        public IPEndPoint LocalEndpoint => Local;

        public int MaximumDatagramSize => 1200;

        public bool DatagramPending => false;

        internal void EnqueueFirst(byte[] datagram) => _first.Enqueue(datagram);

        internal void EnqueueQueued(byte[] datagram) => _queued.Enqueue(datagram);

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint destination, CancellationToken cancellationToken) =>
            new(datagram.Length);

        public ValueTask<int> SendBatchAsync(ReadOnlyMemory<ReadOnlyMemory<byte>> datagrams, IPEndPoint destination, CancellationToken cancellationToken) =>
            new(datagrams.Length);

        public ValueTask<UdpReceived> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            TaskCompletionSource<UdpReceived> waiter;
            lock (_gate)
            {
                ReceiveAsyncCalls++;
                if (_first.Count > 0)
                {
                    byte[] datagram = _first.Dequeue();
                    datagram.CopyTo(buffer.Span);
                    return new ValueTask<UdpReceived>(new UdpReceived(datagram.Length, Remote));
                }

                if (_queued.Count > 0)
                {
                    byte[] datagram = _queued.Dequeue();
                    datagram.CopyTo(buffer.Span);
                    return new ValueTask<UdpReceived>(new UdpReceived(datagram.Length, Remote));
                }

                if (_disposed)
                {
                    return ValueTask.FromException<UdpReceived>(new ObjectDisposedException(nameof(ScriptedTransport)));
                }

                waiter = new TaskCompletionSource<UdpReceived>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting = waiter;
            }

            cancellationToken.Register(static state =>
            {
                var (transport, source) = ((ScriptedTransport, TaskCompletionSource<UdpReceived>))state!;
                transport.Cancel(source);
            }, (this, waiter));
            return new ValueTask<UdpReceived>(waiter.Task);
        }

        public int ReceiveQueued(int limit)
        {
            lock (_gate)
            {
                ReceiveQueuedCalls++;
                _taken.Clear();
                while (_taken.Count < limit && _queued.Count > 0)
                {
                    _taken.Add(_queued.Dequeue());
                }

                return _taken.Count;
            }
        }

        public void ReleaseQueued()
        {
            lock (_gate)
            {
                _taken.Clear();
            }
        }

        public ReadOnlySpan<byte> QueuedDatagram(int index) => _taken[index];

        public IPEndPoint QueuedRemote(int index) => Remote;

        public void Dispose()
        {
            TaskCompletionSource<UdpReceived>? waiting;
            lock (_gate)
            {
                _disposed = true;
                waiting = _waiting;
                _waiting = null;
            }

            waiting?.TrySetCanceled();
        }

        private void Cancel(TaskCompletionSource<UdpReceived> source)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_waiting, source))
                {
                    _waiting = null;
                }
            }

            source.TrySetCanceled();
        }
    }
}
