using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Quic.UdpOffload;

/// <summary>
/// A small fixed pool of edge-triggered epoll reactors for Linux TCP sockets.
/// <c>TITANIUM_LINUX_EPOLL=0</c> selects the socket stream for the default transport.
/// </summary>
internal static partial class LinuxEpollEngine
{
    // Six reactors on a 12-core host, two on a 2-4 core host. A 4-vCPU benchmark runner shares its
    // cores with the load generator and the origin, so one reactor per core left the proxy threads
    // contending for the same CPU and cost more than the extra parallelism bought.
    private static readonly int ShardCount = ResolveShardCount(Environment.ProcessorCount);

    private const string EpollStreamName = "LinuxEpollStream";

    private const string WriteDataTo = "write data to";

    private static readonly System.Threading.Lock StartGate = new();

    private static readonly Shard?[] Shards = new Shard?[ShardCount];

    private static int _ready;

    private static bool _startOk;

    private static long _addCount;

    private static long _modifyCount;

    /// <summary>Monotonic counter that spreads unpinned sockets across reactors.</summary>
    private static int _shardRotation;

    internal static int ReactorCount => ShardCount;

    /// <summary>
    /// Reactor count for <paramref name="processorCount"/>: half the cores, at least two and at most six.
    /// A four-core host therefore runs two reactors, leaving cores for the load generator and origin.
    /// </summary>
    internal static int ResolveShardCount(int processorCount) =>
        Math.Clamp(processorCount / 2, 2, 6);

    /// <summary>
    /// Reactor index for a socket. A preferred index in range wins, so a newly dialed upstream socket
    /// shares the client socket's reactor. Everything else takes the next slot from
    /// <paramref name="rotation"/>.
    /// <para>
    /// The unpinned case used to hash the descriptor. That looks fair but is not: Linux hands out
    /// descriptors in ascending order, and a reverse proxy opens a client socket and then an upstream
    /// socket per connection, so the client descriptors step by two — 20, 22, 24, … With two reactors
    /// every one of them is even, so <c>descriptor % 2</c> put every client on reactor 0, and pinning
    /// then put every upstream socket there too. One reactor took the whole load and the other idled.
    /// A monotonic counter gives a true even split regardless of how the kernel numbers descriptors.
    /// </para>
    /// </summary>
    internal static int SelectShard(int preferredShard, int rotation, int shardCount)
    {
        if (shardCount <= 1)
            return 0;

        if ((uint)preferredShard < (uint)shardCount)
            return preferredShard;

        int index = rotation % shardCount;
        return index < 0 ? index + shardCount : index;
    }

    internal static bool IsEnvDisabled() =>
        string.Equals(Environment.GetEnvironmentVariable("TITANIUM_LINUX_EPOLL"), "0", StringComparison.Ordinal);

    internal static bool IsEnabled => EnabledFor(Environment.GetEnvironmentVariable("TITANIUM_LINUX_EPOLL"));

    internal static long AddCount => Interlocked.Read(ref _addCount);

    internal static long ModifyCount => Interlocked.Read(ref _modifyCount);

    /// <summary>True when this process should arm epoll for a Linux socket.</summary>
    internal static bool EnabledFor(string? value)
    {
        return OperatingSystem.IsLinux()
            && !string.Equals(value, "0", StringComparison.Ordinal);
    }

    internal static void NoteControl(int operation)
    {
        if (operation == LinuxEpollNative.EpollCtlAdd)
        {
            Interlocked.Increment(ref _addCount);
        }
        else if (operation == 3)
        {
            Interlocked.Increment(ref _modifyCount);
        }
    }

    internal static bool TryRegister(Socket socket, out Registration? registration) =>
        TryRegister(socket, preferredShard: -1, out registration);

    internal static bool TryRegister(Socket socket, int preferredShard, out Registration? registration)
    {
        registration = null;
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        SafeSocketHandle handle;
        try
        {
            handle = socket.SafeHandle;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            if (!added)
            {
                return false;
            }

            // The descriptor is the socket handle. AddRef above keeps it alive for the epoll lease.
            long raw = socket.Handle.ToInt64();
            if (raw <= 0 || raw > int.MaxValue)
            {
                handle.DangerousRelease();
                return false;
            }

            Shard? shard = ShardFor(preferredShard);
            if (shard == null || !shard.TryAdd((int)raw, handle, out registration))
            {
                handle.DangerousRelease();
                registration = null;
                return false;
            }

            return true;
        }
        catch (ObjectDisposedException)
        {
            if (added && registration == null)
            {
                handle.DangerousRelease();
            }

            registration = null;
            return false;
        }
    }

    private static Shard? ShardFor(int preferredShard)
    {
        if (!EnsureStarted())
        {
            return null;
        }

        // A monotonic rotation, not the descriptor: see SelectShard for why hashing the descriptor
        // starved every reactor but one on a reverse-proxy workload. The counter only advances for a
        // socket that is not pinned to a valid reactor, because a pinned upstream registration would
        // otherwise consume a rotation slot and push every client socket onto the same reactor.
        bool pinned = (uint)preferredShard < (uint)ShardCount;
        int rotation = pinned ? 0 : Interlocked.Increment(ref _shardRotation);
        return Shards[SelectShard(preferredShard, rotation, ShardCount)];
    }

    private static bool EnsureStarted()
    {
        if (Volatile.Read(ref _ready) == 1)
        {
            return _startOk;
        }

        lock (StartGate)
        {
            if (_ready == 1)
            {
                return _startOk;
            }

            bool ok = true;
            for (int i = 0; i < ShardCount; i++)
            {
                Shards[i] = Shard.TryCreate(i);
                if (Shards[i] == null)
                {
                    ok = false;
                }
            }

            if (!ok)
            {
                for (int i = 0; i < ShardCount; i++)
                {
                    Shards[i]?.CloseReactor();
                    Shards[i] = null;
                }
            }

            _startOk = ok;
            Volatile.Write(ref _ready, 1);
            return _startOk;
        }
    }

    internal sealed class Registration : IDisposable
    {
        private readonly Shard _shard;
        private readonly SafeSocketHandle _handle;
        private readonly int _fd;
        private readonly System.Threading.Lock _gate = new();
        private readonly ManualResetEventSlim _idle = new(initialState: true);
        private int _generation;
        private readonly int _slot;
        private readonly int _shardIndex;
        private int _disposed;
        private int _inFlight;
        private bool _eof;
        private bool _readable;
        private int _peerShutdown;
        private int _readEpoch;
        private volatile bool _writable;
        private volatile int _writeEpoch;
        private WaitOp? _readWaiter;
        private WaitOp? _writeWaiter;
        private readonly EpollDirectRead _reads = new();
        private readonly Action _rearm;
        private readonly EpollReadProbe _probe;
        private readonly Action<object?> _cancel;
        private readonly Func<Span<byte>, int> _receive;
        private readonly Func<int, IOException> _ioError;

        /// <summary>1 while the fd is in the shard's epoll set, 0 after a hangup edge removed it.</summary>
        private int _watched = 1;

        internal Registration(Shard shard, int slot, int generation, int descriptor, SafeSocketHandle handle)
        {
            _shard = shard;
            _slot = slot;
            _shardIndex = shard.Index;
            _generation = generation;
            _fd = descriptor;
            _handle = handle;
            _readable = true;
            _writable = true;
            _rearm = EnsureWatched;
            _probe = TryRead;
            _receive = Receive;
            _ioError = DescribeReadError;
            _cancel = CancelParked;
        }

        /// <summary>
        ///     Scripted registration for the edge-trigger decision. No epoll fd and no shard:
        ///     <see cref="OnReady"/> with data plus hangup must not touch either.
        /// </summary>
        internal Registration(Func<Span<byte>, int> receive)
        {
            _shard = null!;
            _handle = null!;
            _fd = -1;
            _shardIndex = -1;
            _readable = false;
            _writable = true;
            _rearm = static () => { };
            _receive = receive;
            _probe = TryRead;
            _ioError = DescribeReadError;
            _cancel = CancelParked;
        }

        private static void CancelParked(object? state) => ((Registration)state!)._reads.Cancel(((Registration)state!)._gate);

        private static IOException DescribeReadError(int errno) => Io("read data from", errno);

        internal int Generation => Volatile.Read(ref _generation);

        internal int Slot => _slot;

        internal int Descriptor => _fd;

        /// <summary>Reactor that owns this fd. Removal and re-arm always use this shard, not a fresh hash.</summary>
        internal int ShardIndex => _shardIndex;

        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>Live view of <see cref="_watched" /> so the shard can flip it under its table lock.</summary>
        internal ref int WatchFlag => ref _watched;

        public void Dispose()
        {
            WaitOp? readOp;
            WaitOp? writeOp;
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    return;
                }

                _disposed = 1;
                readOp = _readWaiter;
                writeOp = _writeWaiter;
                _readWaiter = null;
                _writeWaiter = null;
            }

            readOp?.Fail(new ObjectDisposedException(EpollStreamName));
            writeOp?.Fail(new ObjectDisposedException(EpollStreamName));
            _reads.FailIfPending(_gate, new ObjectDisposedException(EpollStreamName));
            WaitIdle();
            _shard.Remove(this);
            _handle.DangerousRelease();
            _idle.Dispose();
        }

        internal void Invalidate()
        {
            Volatile.Write(ref _generation, -1);
        }

        internal void OnReady(uint events)
        {
            bool read = (events & (LinuxEpollNative.EpollIn | LinuxEpollNative.EpollRdHup | LinuxEpollNative.EpollHup | LinuxEpollNative.EpollErr)) != 0;
            bool write = (events & (LinuxEpollNative.EpollOut | LinuxEpollNative.EpollHup | LinuxEpollNative.EpollErr)) != 0;
            bool hangupOnly = (events & (LinuxEpollNative.EpollHup | LinuxEpollNative.EpollErr)) != 0
                && (events & LinuxEpollNative.EpollIn) == 0;
            WaitOp? readOp = null;
            WaitOp? writeOp = null;
            bool direct = false;
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    return;
                }

                if (read)
                {
                    if ((events & (LinuxEpollNative.EpollRdHup | LinuxEpollNative.EpollHup | LinuxEpollNative.EpollErr)) != 0)
                        Volatile.Write(ref _peerShutdown, 1);
                    direct = _reads.Note(ref _readEpoch, ref _readable);
                    readOp = _readWaiter;
                    _readWaiter = null;
                }

                if (write)
                {
                    _writeEpoch++;
                    _writable = true;
                    writeOp = _writeWaiter;
                    _writeWaiter = null;
                }
            }

            // Completing here resumes the waiter on this reactor, up to ReactorResume.MaxDepth.
            // A parked read or write then continues TLS and HTTP without a thread-pool hop.
            readOp?.Succeed();
            _reads.FinishIf(direct, ref _readable, ref _readEpoch, ref _disposed, ref _readWaiter, _gate, _rearm, _probe);
            writeOp?.Succeed();
            // EPOLLHUP and EPOLLERR stay level-triggered even with EPOLLET. Drop the fd so a closed
            // socket cannot spin the reactor; the next park re-arms it if recv shows it is still open.
            if (hangupOnly && Interlocked.CompareExchange(ref _watched, 0, 1) == 1)
            {
                _shard.Quiesce(this);
            }
        }

        internal ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return new ValueTask<int>(0);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<int>(cancellationToken);
            }

            for (int spin = 0; spin < 8; spin++)
            {
                switch (TryRead(buffer.Span, out int count, out Exception? error, out int epoch))
                {
                    case IoStep.Done:
                        return error == null ? new ValueTask<int>(count) : ValueTask.FromException<int>(error);
                    case IoStep.Retry:
                        continue;
                    default:
                        return ReadAfterPark(buffer, epoch, cancellationToken);
                }
            }

            return ReadAfterPark(buffer, _readEpoch, cancellationToken);
        }

        private ValueTask<int> ReadAfterPark(Memory<byte> buffer, int epoch, CancellationToken cancellationToken)
            => _reads.Park(buffer, epoch, ref _readable, ref _readEpoch, ref _disposed, ref _readWaiter, _gate, _rearm, _probe, _cancel, this, cancellationToken);

        internal int Read(Span<byte> buffer, int timeoutMilliseconds)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            long deadline = timeoutMilliseconds > 0 ? Environment.TickCount64 + timeoutMilliseconds : long.MaxValue;
            while (true)
            {
                switch (TryRead(buffer, out int count, out Exception? error, out int epoch))
                {
                    case IoStep.Done:
                        if (error != null)
                        {
                            throw error;
                        }

                        return count;
                    case IoStep.Retry:
                        continue;
                    default:
                        Block(read: true, epoch, Remaining(deadline));
                        break;
                }
            }
        }

        internal ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            if (buffer.Length == 0)
            {
                return default;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled(cancellationToken);
            }

            Exception? error = TryWrite(ref buffer, out bool park, out int epoch);
            if (error != null)
            {
                return ValueTask.FromException(error);
            }

            if (!park)
            {
                return default;
            }

            return WriteAfterPark(buffer, epoch, cancellationToken);
        }

        internal void Write(ReadOnlySpan<byte> buffer, int timeoutMilliseconds)
        {
            if (buffer.Length == 0)
            {
                return;
            }

            long deadline = timeoutMilliseconds > 0 ? Environment.TickCount64 + timeoutMilliseconds : long.MaxValue;
            while (!buffer.IsEmpty)
            {
                Exception? error = TryWriteSpan(ref buffer, out bool park, out int epoch);
                if (error != null)
                {
                    throw error;
                }

                if (!park)
                {
                    return;
                }

                Block(read: false, epoch, Remaining(deadline));
            }
        }

        internal void CancelWaiter(WaitOp op, bool read, CancellationToken token)
        {
            lock (_gate)
            {
                if (read)
                {
                    if (ReferenceEquals(_readWaiter, op))
                    {
                        _readWaiter = null;
                    }
                }
                else if (ReferenceEquals(_writeWaiter, op))
                {
                    _writeWaiter = null;
                }
            }

            op.Fail(new OperationCanceledException(token));
        }

        private async ValueTask WriteAfterPark(ReadOnlyMemory<byte> buffer, int epoch, CancellationToken cancellationToken)
        {
            while (!buffer.IsEmpty)
            {
                await Park(read: false, epoch, cancellationToken).ConfigureAwait(false);
                Exception? error = TryWrite(ref buffer, out bool park, out epoch);
                if (error != null)
                {
                    throw error;
                }

                if (!park)
                {
                    return;
                }
            }
        }

        private IoStep TryRead(Span<byte> buffer, out int count, out Exception? error, out int epoch)
            => EpollDirectRead.Read(ref _readable, ref _readEpoch, ref _eof, ref _disposed, buffer, _receive, _ioError, out count, out error, out epoch,
                Volatile.Read(ref _peerShutdown) != 0);

        private Exception? TryWrite(ref ReadOnlyMemory<byte> buffer, out bool park, out int epoch)
        {
            park = false;
            epoch = _writeEpoch;
            while (!buffer.IsEmpty)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return new ObjectDisposedException(EpollStreamName);
                }

                if (!_writable)
                {
                    epoch = _writeEpoch;
                    park = true;
                    return null;
                }

                epoch = _writeEpoch;
                int n;
                try
                {
                    n = Send(buffer.Span);
                }
                catch (ObjectDisposedException ex)
                {
                    return ex;
                }

                if (n > 0)
                {
                    buffer = buffer.Slice(n);
                    continue;
                }

                if (ContinueAfterWriteError(-n, epoch, ref park, out Exception? error))
                {
                    continue;
                }

                return error;
            }

            return null;
        }

        private Exception? TryWriteSpan(ref ReadOnlySpan<byte> buffer, out bool park, out int epoch)
        {
            park = false;
            epoch = _writeEpoch;
            while (!buffer.IsEmpty)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return new ObjectDisposedException(EpollStreamName);
                }

                if (!_writable)
                {
                    epoch = _writeEpoch;
                    park = true;
                    return null;
                }

                epoch = _writeEpoch;
                int n;
                try
                {
                    n = Send(buffer);
                }
                catch (ObjectDisposedException ex)
                {
                    return ex;
                }

                if (n > 0)
                {
                    buffer = buffer[n..];
                    continue;
                }

                if (ContinueAfterWriteError(-n, epoch, ref park, out Exception? error))
                {
                    continue;
                }

                return error;
            }

            return null;
        }

        private bool ContinueAfterWriteError(int err, int epoch, ref bool park, out Exception? error)
        {
            if (err == LinuxEpollNative.EIntr)
            {
                error = null;
                return true;
            }

            if (err == LinuxEpollNative.EAgain)
            {
                _writable = false;
                if (_writeEpoch != epoch)
                {
                    _writable = true;
                    error = null;
                    return true;
                }

                park = true;
                error = null;
                return false;
            }

            error = Io(WriteDataTo, err);
            return false;
        }

        private ValueTask Park(bool read, int epoch, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled(cancellationToken);
            }

            WaitOp op = WaitOp.Rent();
            op.Attach(this, read, cancellationToken);
            bool installed;
            try
            {
                installed = TryInstall(op, read, epoch);
            }
            catch
            {
                op.Recycle();
                throw;
            }

            if (!installed)
            {
                op.Recycle();
                return default;
            }

            return ParkAwaited(op, cancellationToken);
        }

        private static async ValueTask ParkAwaited(WaitOp op, CancellationToken cancellationToken)
        {
            try
            {
                using var subscription = cancellationToken.CanBeCanceled
                    ? cancellationToken.UnsafeRegister(static state => ((WaitOp)state!).Cancel(), op)
                    : default;
                await op.AsValueTask().ConfigureAwait(false);
            }
            finally
            {
                op.Recycle();
            }
        }

        private bool TryInstall(WaitOp op, bool read, int epoch)
        {
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    ThrowDisposed();
                }

                if (read)
                {
                    if (Volatile.Read(ref _readable) || Volatile.Read(ref _readEpoch) != epoch)
                    {
                        return false;
                    }

                    if (_readWaiter != null || _reads.IsDirect)
                    {
                        throw new InvalidOperationException("Overlapping reads are not supported.");
                    }

                    EnsureWatched();
                    _readWaiter = op;
                    return true;
                }

                if (_writable || _writeEpoch != epoch)
                {
                    return false;
                }

                if (_writeWaiter != null)
                {
                    throw new InvalidOperationException("Overlapping writes are not supported.");
                }

                EnsureWatched();
                _writeWaiter = op;
                return true;
            }
        }

        /// <summary>
        ///     Puts the fd back in the epoll set after a hangup edge dropped it. Without this the waiter
        ///     installed below would never see another edge, so the connection would stall until the peer
        ///     gave up. Adding a ready fd delivers a fresh edge, so no wakeup is lost by re-arming here.
        /// </summary>
        private void EnsureWatched()
        {
            _shard.TryRearm(this);
        }

        private void Block(bool read, int epoch, int timeoutMilliseconds)
        {
            // The reactor is the thread that would have to observe the edge this wait needs.
            // Waiting here deadlocks the shard, so synchronous I/O from an inline continuation fails fast.
            if (ReactorResume.OnReactor)
            {
                throw new InvalidOperationException("Synchronous epoll I/O cannot run on the reactor thread.");
            }

            if (timeoutMilliseconds == 0)
            {
                throw TimeoutIo(read ? "read data from" : WriteDataTo);
            }

            CancellationTokenSource? cancel = timeoutMilliseconds > 0
                ? new CancellationTokenSource(timeoutMilliseconds)
                : null;
            try
            {
                Park(read, epoch, cancel?.Token ?? CancellationToken.None).AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (cancel != null && cancel.IsCancellationRequested)
            {
                throw TimeoutIo(read ? "read data from" : WriteDataTo);
            }
            finally
            {
                cancel?.Dispose();
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "recv writes into the caller span. The pointer does not escape the call.")]
        private unsafe int Receive(Span<byte> buffer) // NOSONAR S6640 -- recv into a caller-sized span.
        {
            if (!EnterIo())
            {
                ThrowDisposed();
            }

            try
            {
                fixed (byte* pointer = &MemoryMarshal.GetReference(buffer))
                {
                    while (true)
                    {
                        nint n = LinuxEpollNative.Recv(_fd, pointer, (nuint)buffer.Length, LinuxEpollNative.MsgDontWait);
                        if (n >= 0)
                        {
                            return (int)n;
                        }

                        int err = Marshal.GetLastPInvokeError();
                        if (err == LinuxEpollNative.EIntr)
                        {
                            continue;
                        }

                        return -err;
                    }
                }
            }
            finally
            {
                ExitIo();
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "send reads the caller span. The pointer does not escape the call.")]
        private unsafe int Send(ReadOnlySpan<byte> buffer) // NOSONAR S6640 -- send from a caller-sized span.
        {
            if (!EnterIo())
            {
                ThrowDisposed();
            }

            try
            {
                fixed (byte* pointer = &MemoryMarshal.GetReference(buffer))
                {
                    while (true)
                    {
                        nint n = LinuxEpollNative.Send(
                            _fd,
                            pointer,
                            (nuint)buffer.Length,
                            LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal);
                        if (n > 0)
                        {
                            return (int)n;
                        }

                        int err = n == 0 ? LinuxEpollNative.EPipe : Marshal.GetLastPInvokeError();
                        if (err == LinuxEpollNative.EIntr)
                        {
                            continue;
                        }

                        return -err;
                    }
                }
            }
            finally
            {
                ExitIo();
            }
        }

        private bool EnterIo() => IoFlight.Enter(ref _disposed, ref _inFlight, _idle);

        private void ExitIo() => IoFlight.Exit(ref _disposed, ref _inFlight, _idle);

        private void WaitIdle() => IoFlight.Drain(ref _inFlight, _idle);

        private static int Remaining(long deadline)
        {
            if (deadline == long.MaxValue)
            {
                return Timeout.Infinite;
            }

            long left = deadline - Environment.TickCount64;
            if (left <= 0)
            {
                return 0;
            }

            return left > int.MaxValue ? int.MaxValue : (int)left;
        }

        private static void ThrowDisposed()
        {
            throw new ObjectDisposedException(EpollStreamName);
        }

        private static IOException Io(string direction, int errno)
        {
            var socketEx = new SocketException(errno);
            return new IOException(
                "Unable to " + direction + " the transport connection: " + socketEx.Message + ".",
                socketEx);
        }

        private static IOException TimeoutIo(string direction)
        {
            var socketEx = new SocketException((int)SocketError.TimedOut);
            return new IOException(
                "Unable to " + direction + " the transport connection: " + socketEx.Message + ".",
                socketEx);
        }
    }

    internal enum IoStep
    {
        Done,
        Retry,
        Park,
    }

    internal sealed class WaitOp : IValueTaskSource<bool>, ReactorResume.IPending
    {
        private static readonly ConcurrentStack<WaitOp> Pool = new();

        private readonly System.Threading.Lock _gate = new();

        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };

        private Registration? _owner;

        private CancellationToken _token;

        private int _state;

        private int _version;

        private int _capturedVersion;

        private bool _read;

        private bool _result;

        private Exception? _error;

        internal static WaitOp Rent()
        {
            return Pool.TryPop(out WaitOp? op) ? op : new WaitOp();
        }

        internal void Attach(Registration owner, bool read, CancellationToken token)
        {
            _owner = owner;
            _read = read;
            _token = token;
            lock (_gate)
            {
                _capturedVersion = _version;
            }
        }

        internal ValueTask<bool> AsValueTask() => new(this, _core.Version);

        internal void Succeed()
        {
            int version = _capturedVersion;
            lock (_gate)
            {
                if (version != _version || _state != 0)
                {
                    return;
                }

                _state = 1;
            }

            _result = true;
            _error = null;
            Defer(true);
        }

        internal void Fail(Exception error)
        {
            int version = _capturedVersion;
            lock (_gate)
            {
                if (version != _version || _state != 0)
                {
                    return;
                }

                _state = 2;
            }

            _result = false;
            _error = error;
            Defer(false);
        }

        /// <summary>
        /// Queues the completion for the reactor drain, or publishes straight off the reactor. The
        /// consumer resumes before this op can be recycled, so the queued entry is always the live wait.
        /// </summary>
        private void Defer(bool result)
        {
            if (!ReactorResume.TryDefer(this))
            {
                ReactorResume.Publish(ref _core, result, _error);
                _error = null;
            }
        }

        /// <summary>Runs from the reactor trampoline, so the continuation resumes on the shard thread.</summary>
        void ReactorResume.IPending.CompleteDeferred()
        {
            Exception? error = _error;
            _error = null;
            ReactorResume.PublishDeferred(ref _core, _result, error);
        }

        internal void Cancel()
        {
            Registration? owner = _owner;
            bool read = _read;
            CancellationToken token = _token;
            owner?.CancelWaiter(this, read, token);
        }

        internal void Recycle()
        {
            _owner = null;
            _token = default;
            _result = false;
            _error = null;
            lock (_gate)
            {
                _core.Reset();
                _core.RunContinuationsAsynchronously = true;
                _state = 0;
                _version++;
            }

            if (Pool.Count < 4096)
            {
                Pool.Push(this);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        public bool GetResult(short token) => _core.GetResult(token);
    }

    internal sealed class Shard
    {
        private readonly int _epoll;
        private readonly int _wake;
        private readonly int _index;
        private readonly System.Threading.Lock _tableGate = new();
        private readonly Stack<int> _free = new();
        private Registration?[] _slots = [];
        private int[] _generations = [];
        private int _stop;

        private Thread? _thread;

        internal int Index => _index;

        private Shard(int epoll, int wake, int index)
        {
            _epoll = epoll;
            _wake = wake;
            _index = index;
        }

        internal static Shard? TryCreate(int index)
        {
            int epoll = LinuxEpollNative.EpollCreate(LinuxEpollNative.EpollCloExec);
            if (epoll < 0)
            {
                return null;
            }

            int wake = LinuxEpollNative.EventFd(0, LinuxEpollNative.EfdNonBlock | LinuxEpollNative.EfdCloExec);
            if (wake < 0)
            {
                LinuxEpollNative.Close(epoll);
                return null;
            }

            uint wakeEvents = (uint)LinuxEpollNative.EpollIn | LinuxEpollNative.EpollEt;
            if (LinuxEpollNative.Control(epoll, LinuxEpollNative.EpollCtlAdd, wake, wakeEvents, 0) != 0)
            {
                LinuxEpollNative.Close(wake);
                LinuxEpollNative.Close(epoll);
                return null;
            }

            var shard = new Shard(epoll, wake, index);
            var thread = new Thread(shard.Loop)
            {
                IsBackground = true,
                Name = "titanium-epoll-" + index.ToString(CultureInfo.InvariantCulture),
            };
            shard._thread = thread;
            thread.Start();
            return shard;
        }

        internal void CloseReactor()
        {
            Volatile.Write(ref _stop, 1);
            Signal();
            Thread? thread = _thread;
            if (thread is not null && thread != Thread.CurrentThread)
            {
                thread.Join();
            }

            LinuxEpollNative.Close(_wake);
            LinuxEpollNative.Close(_epoll);
        }

        internal bool TryAdd(int descriptor, SafeSocketHandle handle, out Registration? registration)
        {
            registration = null;
            int slot;
            int generation;
            Registration created;
            lock (_tableGate)
            {
                if (_free.Count == 0)
                {
                    Grow();
                }

                slot = _free.Pop();
                generation = _generations[slot];
                if (generation <= 0)
                {
                    generation = 1;
                }

                _generations[slot] = generation;
                created = new Registration(this, slot, generation, descriptor, handle);
                Volatile.Write(ref _slots[slot], created);
            }

            ulong token = ((ulong)(uint)generation << 32) | (uint)slot;
            uint events = (uint)(LinuxEpollNative.EpollIn | LinuxEpollNative.EpollOut | LinuxEpollNative.EpollRdHup) | LinuxEpollNative.EpollEt;
            if (LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, descriptor, events, token) != 0)
            {
                lock (_tableGate)
                {
                    if ((uint)slot < (uint)_slots.Length && ReferenceEquals(Volatile.Read(ref _slots[slot]), created))
                    {
                        Volatile.Write(ref _slots[slot], null);
                    }

                    _generations[slot] = generation == int.MaxValue ? 1 : generation + 1;
                    _free.Push(slot);
                }

                return false;
            }

            registration = created;
            return true;
        }

        /// <summary>
        ///     Adds the fd to the epoll set again with the same token. <c>EPOLL_CTL_ADD</c> on an fd that is
        ///     already watched fails with <c>EEXIST</c>, which counts as success here. The watch flag moves
        ///     under the same lock <see cref="Quiesce" /> and <see cref="Remove" /> take, so a delete can never
        ///     land between the flag flip and the add.
        /// </summary>
        internal bool TryRearm(Registration registration)
        {
            // Already watched: the steady-state read must not take the table lock.
            if (IoFlight.IsAlreadyArmed(Volatile.Read(ref registration.WatchFlag)))
            {
                return false;
            }

            lock (_tableGate)
            {
                if (registration.IsDisposed
                    || Interlocked.CompareExchange(ref registration.WatchFlag, 1, 0) != 0)
                {
                    return false;
                }

                Registration?[] table = Volatile.Read(ref _slots);
                int slot = registration.Slot;
                if ((uint)slot >= (uint)table.Length || !ReferenceEquals(Volatile.Read(ref table[slot]), registration))
                {
                    Volatile.Write(ref registration.WatchFlag, 0);
                    return false;
                }

                ulong token = ((ulong)(uint)registration.Generation << 32) | (uint)slot;
                uint events = (uint)(LinuxEpollNative.EpollIn | LinuxEpollNative.EpollOut | LinuxEpollNative.EpollRdHup)
                              | LinuxEpollNative.EpollEt;
                if (LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, registration.Descriptor, events,
                        token) == 0)
                {
                    return true;
                }

                if (Marshal.GetLastPInvokeError() == LinuxEpollNative.EExist)
                {
                    return true;
                }

                Volatile.Write(ref registration.WatchFlag, 0);
                return false;
            }
        }

        internal void Quiesce(Registration registration)
        {
            lock (_tableGate)
            {
                // A reader can re-arm the fd before this runs. Re-arming under the same lock sets the
                // flag back to 1, so a non-zero flag here means the fd is watched again and deleting it
                // would strand the waiter that re-armed it.
                if (Volatile.Read(ref registration.WatchFlag) != 0)
                {
                    return;
                }

                Registration?[] table = _slots;
                int slot = registration.Slot;
                if ((uint)slot >= (uint)table.Length || !ReferenceEquals(Volatile.Read(ref table[slot]), registration))
                {
                    return;
                }

                LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlDel, registration.Descriptor, 0, 0);
            }
        }

        internal void Remove(Registration registration)
        {
            lock (_tableGate)
            {
                Volatile.Write(ref registration.WatchFlag, 0);
                LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlDel, registration.Descriptor, 0, 0);
                registration.Invalidate();

                Registration?[] table = _slots;
                int slot = registration.Slot;
                if ((uint)slot < (uint)table.Length && ReferenceEquals(Volatile.Read(ref table[slot]), registration))
                {
                    Volatile.Write(ref table[slot], null);
                }

                if ((uint)slot < (uint)_generations.Length)
                {
                    int current = _generations[slot];
                    _generations[slot] = current == int.MaxValue ? 1 : current + 1;
                }

                _free.Push(slot);
            }
        }

        private void Grow()
        {
            int count = _slots.Length == 0 ? 256 : _slots.Length * 2;
            var next = new Registration?[count];
            var generations = new int[count];
            Array.Copy(_slots, next, _slots.Length);
            Array.Copy(_generations, generations, _generations.Length);
            for (int i = _slots.Length; i < count; i++)
            {
                _free.Push(i);
            }

            _generations = generations;
            Volatile.Write(ref _slots, next);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "epoll_wait writes into a fixed event array owned by this shard.")]
        private unsafe void Loop() // NOSONAR S6640 -- epoll_wait writes into this shard's event array.
        {
            int stride = LinuxEpollNative.EventStride;
            // fixed pins this array for the whole wait loop, and the local keeps it GC-reachable. epoll_wait
            // holds only a raw pointer, which the collector cannot see.
            byte[] eventBuffer = GC.AllocateUninitializedArray<byte>(LinuxEpollNative.WaitSlots * stride, pinned: true);
            // The shard thread lives until the process exits, so the reactor flag stays set. The
            // trampoline is this thread's own FIFO: completions raised while dispatching park here
            // and run on this reactor once the batch has unwound.
            var trampoline = new ReactorResume.Trampoline();
            ReactorResume.Enter(trampoline);
            fixed (byte* pointer = eventBuffer)
            while (Volatile.Read(ref _stop) == 0)
            {
                int count = LinuxEpollNative.EpollWait(_epoll, pointer, LinuxEpollNative.WaitSlots, -1);
                if (count < 0)
                {
                    if (Marshal.GetLastPInvokeError() == LinuxEpollNative.EIntr)
                    {
                        continue;
                    }

                    Thread.Yield();
                    continue;
                }

                for (int i = 0; i < count; i++)
                {
                    byte* slot = pointer + (i * stride);
                    try
                    {
                        Dispatch(LinuxEpollNative.ReadData(slot), LinuxEpollNative.ReadEvents(slot));
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        _ = ex;
                    }
                }

                // Run the deferred completions here, on this reactor, before parking again. A
                // continuation that parks resumes inline in the park attempt instead of recursing
                // through another dispatch, because the dispatch stack has already unwound.
                ReactorResume.Drain();

                GC.KeepAlive(eventBuffer);
            }

            // Stop() can land between a deferred completion and its drain. Running the queue once more
            // before the thread exits means no parked read or write is left waiting on a reactor that
            // will never dispatch again.
            ReactorResume.Drain();
        }

        private void Dispatch(ulong token, uint events)
        {
            if (token == 0)
            {
                Drain();
                return;
            }

            int slot = (int)token;
            int generation = (int)(token >> 32);
            Registration?[] table = Volatile.Read(ref _slots);
            if ((uint)slot >= (uint)table.Length)
            {
                table = Volatile.Read(ref _slots);
                if ((uint)slot >= (uint)table.Length)
                {
                    return;
                }
            }

            Registration? registration = Volatile.Read(ref table[slot]);
            if (registration == null)
            {
                Registration?[] latest = Volatile.Read(ref _slots);
                if (!ReferenceEquals(latest, table) && (uint)slot < (uint)latest.Length)
                {
                    registration = Volatile.Read(ref latest[slot]);
                }
            }

            if (registration == null || registration.Generation != generation)
            {
                return;
            }

            registration.OnReady(events);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "The drain reads epoll events from this shard's fixed array.")]
        private unsafe void Drain() // NOSONAR S6640 -- reads this shard's epoll event array.
        {
            byte* buffer = stackalloc byte[8];
            while (Volatile.Read(ref _stop) == 0)
            {
                nint n = LinuxEpollNative.Read(_wake, buffer, 8);
                if (n > 0)
                {
                    continue;
                }

                if (n == 0 || Marshal.GetLastPInvokeError() != LinuxEpollNative.EIntr)
                {
                    return;
                }
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Vulnerability", "S6640:Unsafe code blocks should not be used", Justification = "eventfd_write takes the shard's eventfd. The value is a stack local.")]
        private unsafe void Signal() // NOSONAR S6640 -- eventfd_write of a stack local.
        {
            long value = 1;
            LinuxEpollNative.Write(_wake, (byte*)&value, 8);
        }
    }

    /// <summary>
    /// Resumes a parked read or write on the epoll reactor instead of the thread pool.
    /// <para>
    /// A completion raised while dispatching an edge does not call <c>SetResult</c> on the spot: the
    /// dispatch stack is still live, and running the continuation there would recurse through the next
    /// park/dispatch pair without bound. Instead the op is appended to the reactor's own FIFO
    /// trampoline, and the reactor drains that FIFO after the current wait batch has unwound, before
    /// it parks in <c>epoll_wait</c> again. The continuation therefore still runs on this one reactor
    /// thread — a pinned client/upstream pair never hops to the thread pool — with a bounded stack.
    /// </para>
    /// <para>
    /// Off the reactor the completion stays asynchronous, so a synchronous <c>Block</c> cannot run on
    /// the shard.
    /// </para>
    /// </summary>
    internal static class ReactorResume
    {
        /// <summary>An op whose deferred completion can be replayed from the trampoline.</summary>
        internal interface IPending
        {
            /// <summary>Publishes the captured result. Continuations run inline on the caller's thread.</summary>
            void CompleteDeferred();
        }

        [ThreadStatic]
        private static int Reactor;

        [ThreadStatic]
        private static Trampoline? Local;

        [ThreadStatic]
        private static bool Draining;

        internal static bool OnReactor => Reactor != 0;

        /// <summary>Trampoline owned by one reactor thread. Single-producer, single-consumer, no locks.</summary>
        internal sealed class Trampoline
        {
            private IPending?[] _items = new IPending?[64];
            private int _head;
            private int _tail;

            internal int Count => _tail - _head;

            internal void Enqueue(IPending pending)
            {
                if (_tail == _items.Length)
                {
                    if (_head > 0)
                    {
                        Array.Copy(_items, _head, _items, 0, _tail - _head);
                        _tail -= _head;
                        _head = 0;
                    }

                    if (_tail == _items.Length)
                    {
                        Array.Resize(ref _items, _items.Length * 2);
                    }
                }

                _items[_tail++] = pending;
            }

            internal IPending? Dequeue()
            {
                if (_head == _tail)
                {
                    return null;
                }

                IPending? pending = _items[_head];
                _items[_head++] = null;
                return pending;
            }

            internal void Clear()
            {
                Array.Clear(_items, 0, _items.Length);
                _head = 0;
                _tail = 0;
            }
        }

        internal static void Enter(Trampoline trampoline)
        {
            Reactor = 1;
            Local = trampoline;
        }

        internal static void Leave()
        {
            Reactor = 0;
            Local = null;
        }

        /// <summary>
        /// Queues <paramref name="pending"/> on the reactor trampoline when called on the reactor, so
        /// the caller must leave it uncompleted. Returns <see langword="false" /> off the reactor, where
        /// the caller completes asynchronously exactly as before.
        /// </summary>
        internal static bool TryDefer(IPending pending)
        {
            Trampoline? trampoline = Local;
            if (trampoline is null)
            {
                return false;
            }

            trampoline.Enqueue(pending);
            return true;
        }

        /// <summary>
        /// Runs every deferred completion on this reactor thread. A completion may enqueue more work,
        /// so the drain loops rather than recursing; <see cref="Draining" /> keeps a nested call from
        /// re-entering the loop.
        /// </summary>
        internal static void Drain()
        {
            Trampoline? trampoline = Local;
            if (trampoline is null || Draining)
            {
                return;
            }

            Draining = true;
            try
            {
                while (true)
                {
                    IPending? pending = trampoline.Dequeue();
                    if (pending is null)
                    {
                        return;
                    }

                    pending.CompleteDeferred();
                }
            }
            finally
            {
                Draining = false;
            }
        }

        /// <summary>
        /// Publishes a completion raised by the trampoline drain. The dispatch stack has already
        /// unwound, so the continuation runs inline on this reactor thread — that is the whole point
        /// of the queue: a pinned client/upstream pair never hops to the thread pool.
        /// </summary>
        internal static void PublishDeferred<T>(ref ManualResetValueTaskSourceCore<T> core, T result, Exception? error)
        {
            core.RunContinuationsAsynchronously = false;
            if (error != null)
            {
                core.SetException(error);
            }
            else
            {
                core.SetResult(result);
            }
        }

        /// <summary>Off-reactor publish: asynchronous continuations, so the caller never blocks a shard.</summary>
        internal static void Publish<T>(ref ManualResetValueTaskSourceCore<T> core, T result, Exception? error)
        {
            core.RunContinuationsAsynchronously = true;
            if (error != null)
            {
                core.SetException(error);
            }
            else
            {
                core.SetResult(result);
            }
        }
    }

    /// <summary>
    /// In-flight count for dispose. The idle event is touched only while a dispose drains the count.
    /// </summary>
    internal static class IoFlight
    {
        internal static bool IsAlreadyArmed(int watchFlag) => watchFlag == 1;

        internal static bool Enter(ref int disposed, ref int inFlight, ManualResetEventSlim idle)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            Interlocked.Increment(ref inFlight);
            return Keep(ref disposed, ref inFlight, idle);
        }

        internal static bool Keep(ref int disposed, ref int inFlight, ManualResetEventSlim? idle)
        {
            if (Volatile.Read(ref disposed) == 0)
            {
                return true;
            }

            Exit(ref disposed, ref inFlight, idle);
            return false;
        }

        internal static void Exit(ref int disposed, ref int inFlight, ManualResetEventSlim? idle)
        {
            if (Interlocked.Decrement(ref inFlight) == 0 && Volatile.Read(ref disposed) != 0)
            {
                idle?.Set();
            }
        }

        internal static void Drain(ref int inFlight, ManualResetEventSlim idle)
        {
            while (true)
            {
                idle.Reset();
                if (Volatile.Read(ref inFlight) == 0)
                {
                    break;
                }

                idle.Wait(50);
            }
        }
    }
}
