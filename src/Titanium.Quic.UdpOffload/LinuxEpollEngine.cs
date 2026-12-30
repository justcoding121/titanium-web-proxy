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
    // 6 reactors on a 12-core host, 2 on a 2–4 core host. A fixed pair serialized every socket.
    private static readonly int ShardCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    private const string EpollStreamName = "LinuxEpollStream";

    private const string WriteDataTo = "write data to";

    /// <summary>Test seam that holds a write-ready edge until the connect wait has parked.</summary>
    internal static ManualResetEventSlim? HoldWriteReadyForTest { get; set; }

    private static readonly System.Threading.Lock StartGate = new();

    private static readonly Shard?[] Shards = new Shard?[ShardCount];

    private static int _ready;

    private static bool _startOk;

    private static long _addCount;

    private static long _modifyCount;

    internal static int ReactorCount => ShardCount;

    internal static bool IsEnvDisabled() =>
        string.Equals(Environment.GetEnvironmentVariable("TITANIUM_LINUX_EPOLL"), "0", StringComparison.Ordinal);

    internal static bool IsEnabled => EnabledFor(Environment.GetEnvironmentVariable("TITANIUM_LINUX_EPOLL"));

    internal static long AddCount => Interlocked.Read(ref _addCount);

    internal static long ModifyCount => Interlocked.Read(ref _modifyCount);

    internal static bool CanStart() => EnsureStarted();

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
        TryRegister(socket, out registration, out _);

    internal static bool TryRegister(Socket socket, out Registration? registration, out int initialWriteEpoch) =>
        TryRegisterCore(socket, shardIndex: -1, out registration, out initialWriteEpoch);

    /// <summary>
    ///     Registers <paramref name="socket" /> on one chosen reactor shard instead of the descriptor's default
    ///     shard. Used by the loop-affine HTTP/2 bridge so an origin socket shares its client connection's shard.
    ///     The default <see cref="TryRegister(Socket, out Registration?)" /> mapping is unchanged for every
    ///     descriptor-modulo caller.
    /// </summary>
    internal static bool TryRegisterAtShard(Socket socket, int shardIndex, out Registration? registration) =>
        TryRegisterAtShard(socket, shardIndex, out registration, out _);

    internal static bool TryRegisterAtShard(Socket socket, int shardIndex, out Registration? registration,
        out int initialWriteEpoch)
    {
        if (shardIndex < 0 || shardIndex >= ShardCount)
        {
            registration = null;
            initialWriteEpoch = 0;
            return false;
        }

        return TryRegisterCore(socket, shardIndex, out registration, out initialWriteEpoch);
    }

    private static bool TryRegisterCore(Socket socket, int shardIndex, out Registration? registration,
        out int initialWriteEpoch)
    {
        registration = null;
        initialWriteEpoch = 0;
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

            Shard? shard = shardIndex >= 0 ? ShardAtIndex(shardIndex) : ShardFor((int)raw);
            if (shard == null || !shard.TryAdd((int)raw, handle, out registration, out initialWriteEpoch))
            {
                handle.DangerousRelease();
                registration = null;
                initialWriteEpoch = 0;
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

    /// <summary>The reactor index a descriptor maps to by default (<c>descriptor % ReactorCount</c>).</summary>
    internal static int ShardIndexForDescriptor(int descriptor) =>
        ((descriptor % ShardCount) + ShardCount) % ShardCount;

    private static Shard? ShardFor(int descriptor) => ShardAtIndex(ShardIndexForDescriptor(descriptor));

    private static Shard? ShardAtIndex(int shardIndex)
    {
        if (!EnsureStarted())
        {
            return null;
        }

        return (uint)shardIndex < (uint)ShardCount ? Shards[shardIndex] : null;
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
        private Action? _readReadyCallback;
        private Action? _writeReadyCallback;

        /// <summary>The reactor shard index that owns this registration, or -1 for a scripted test registration.</summary>
        internal int ShardIndex => _shardIndex;

        internal Registration(Shard shard, int slot, int generation, int descriptor, SafeSocketHandle handle)
        {
            _shard = shard;
            _shardIndex = shard.Index;
            _slot = slot;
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
            _shardIndex = -1;
            _handle = null!;
            _fd = -1;
            _readable = false;
            _writable = true;
            _rearm = static () => { };
            _receive = receive;
            _probe = TryRead;
            _ioError = DescribeReadError;
            _cancel = CancelParked;
        }

        private static void CancelParked(object? state)
        {
            var registration = (Registration)state!;
            registration._reads.Cancel(registration._gate);
        }

        private static IOException DescribeReadError(int errno) => Io("read data from", errno);

        internal int Generation => Volatile.Read(ref _generation);

        internal int Slot => _slot;

        internal int Descriptor => _fd;

        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>Live view of <see cref="_watched" /> so the shard can flip it under its table lock.</summary>
        internal ref int WatchFlag => ref _watched;

        /// <summary>Queues <paramref name="work" /> to run on this registration's reactor shard thread.</summary>
        internal bool TryPost(Action work)
        {
            ArgumentNullException.ThrowIfNull(work);
            Shard? shard = _shard;
            if (shard is null || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            shard.Post(work);
            return true;
        }

        /// <summary>
        ///     Attempts one non-blocking send on the reactor-owned descriptor without parking a waiter.
        ///     Returns the bytes accepted, 0 when the socket would block (or on EINTR), or sets
        ///     <paramref name="error" /> on a fatal write error.
        /// </summary>
        internal int WriteNonBlocking(ReadOnlySpan<byte> buffer, out bool wouldBlock, out Exception? error)
        {
            wouldBlock = false;
            error = null;
            if (buffer.IsEmpty)
            {
                return 0;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                error = new ObjectDisposedException(EpollStreamName);
                return 0;
            }

            if (!_writable)
            {
                wouldBlock = true;
                return 0;
            }

            int n;
            try
            {
                n = Send(buffer);
            }
            catch (ObjectDisposedException ex)
            {
                error = ex;
                return 0;
            }

            if (n >= 0)
            {
                return n;
            }

            int err = -n;
            if (err == LinuxEpollNative.EIntr)
            {
                return 0;
            }

            if (err == LinuxEpollNative.EAgain)
            {
                _writable = false;
                wouldBlock = true;
                return 0;
            }

            error = Io(WriteDataTo, err);
            return 0;
        }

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
            if (write)
            {
                HoldWriteReadyForTest?.Wait();
            }
            bool hangupOnly = (events & (LinuxEpollNative.EpollHup | LinuxEpollNative.EpollErr)) != 0
                && (events & LinuxEpollNative.EpollIn) == 0;
            WaitOp? readOp = null;
            WaitOp? writeOp = null;
            Action? readReady = null;
            Action? writeReady = null;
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
                    if (readOp == null)
                        readReady = _readReadyCallback;
                }

                if (write)
                {
                    _writeEpoch++;
                    _writable = true;
                    writeOp = _writeWaiter;
                    _writeWaiter = null;
                    if (writeOp == null)
                        writeReady = _writeReadyCallback;
                }
            }

            // Completing here resumes the waiter on this reactor, up to ReactorResume.MaxDepth.
            // A parked read or write then continues TLS and HTTP without a thread-pool hop.
            readOp?.Succeed();
            _reads.FinishIf(direct, ref _readable, ref _readEpoch, ref _disposed, ref _readWaiter, _gate, _rearm, _probe);
            readReady?.Invoke();
            writeOp?.Succeed();
            writeReady?.Invoke();
            // EPOLLHUP and EPOLLERR stay level-triggered even with EPOLLET. Drop the fd so a closed
            // socket cannot spin the reactor; the next park re-arms it if recv shows it is still open.
            if (hangupOnly && Interlocked.CompareExchange(ref _watched, 0, 1) == 1)
            {
                _shard.Quiesce(this);
            }
        }

        /// <summary>
        ///     Installs a callback invoked on this registration's reactor shard when a read edge arrives and
        ///     no async read waiter is parked. The shard-loop intake uses this to turn epoll readiness into a
        ///     shard turn instead of an async continuation. Pass <see langword="null" /> to clear it.
        /// </summary>
        internal void SetReadReadyCallback(Action? callback)
        {
            lock (_gate)
                _readReadyCallback = callback;
        }

        /// <summary>
        ///     Installs a callback invoked on this registration's reactor shard when a write edge arrives and
        ///     no async write waiter is parked. The origin-loop writer uses this to turn EPOLLOUT into a shard
        ///     turn. Pass <see langword="null" /> to clear it.
        /// </summary>
        internal void SetWriteReadyCallback(Action? callback)
        {
            lock (_gate)
                _writeReadyCallback = callback;
        }

        /// <summary>
        ///     Attempts one non-blocking recv without parking a waiter. Returns the bytes read (0 on EOF when
        ///     <paramref name="eof" /> is set), 0 with <paramref name="wouldBlock" /> when no edge is pending or
        ///     the kernel would block, and 0 with <paramref name="error" /> on a fatal read error.
        /// </summary>
        internal int ReadNonBlocking(Span<byte> buffer, out bool wouldBlock, out bool eof, out Exception? error)
        {
            wouldBlock = false;
            eof = false;
            error = null;
            if (buffer.IsEmpty)
            {
                return 0;
            }

            for (int spin = 0; spin < 8; spin++)
            {
                switch (TryRead(buffer, out int count, out Exception? ex, out _))
                {
                    case IoStep.Done:
                        error = ex;
                        if (ex == null && count == 0)
                            eof = true;
                        return ex == null ? count : 0;
                    case IoStep.Retry:
                        continue;
                    default:
                        wouldBlock = true;
                        return 0;
                }
            }

            wouldBlock = true;
            return 0;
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

        /// <summary>The write epoch observed at registration, before the connect poll.</summary>
        internal int WriteEpoch => _writeEpoch;

        /// <summary>
        /// Parks until a connect handshake finishes. <paramref name="epoch"/> is the write epoch
        /// captured before the fd was watched, so any edge handled since registration is seen as
        /// a changed epoch instead of being lost. The wait clears the optimistic writable flag
        /// only while that epoch is still current. Completions resume asynchronously so the origin
        /// factory does not continue on the epoll thread.
        /// </summary>
        internal ValueTask WaitConnectAsync(int epoch, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled(cancellationToken);
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return ValueTask.FromException(new ObjectDisposedException(EpollStreamName));
            }

            lock (_gate)
            {
                if (_disposed != 0)
                {
                    ThrowDisposed();
                }

                if (_writeEpoch != epoch)
                {
                    return default;
                }

                _writable = false;
            }

            return Park(read: false, epoch, cancellationToken, resumeAsync: true);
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

        private ValueTask Park(bool read, int epoch, CancellationToken cancellationToken, bool resumeAsync = false)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled(cancellationToken);
            }

            WaitOp op = WaitOp.Rent();
            op.Attach(this, read, cancellationToken, resumeAsync);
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

    internal sealed class WaitOp : IValueTaskSource<bool>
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

        private bool _resumeAsync;

        internal static WaitOp Rent()
        {
            return Pool.TryPop(out WaitOp? op) ? op : new WaitOp();
        }

        internal void Attach(Registration owner, bool read, CancellationToken token, bool resumeAsync = false)
        {
            _owner = owner;
            _read = read;
            _token = token;
            _resumeAsync = resumeAsync;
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

            Publish(true, null);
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

            Publish(false, error);
        }

        private void Publish(bool result, Exception? error)
        {
            if (_resumeAsync)
            {
                _core.RunContinuationsAsynchronously = true;
                if (error != null)
                {
                    _core.SetException(error);
                }
                else
                {
                    _core.SetResult(result);
                }

                return;
            }

            ReactorResume.Publish(ref _core, result, error);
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
            lock (_gate)
            {
                _core.Reset();
                _core.RunContinuationsAsynchronously = true;
                _state = 0;
                _resumeAsync = false;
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
        private readonly ConcurrentQueue<Action> _postedWork = new();
        private readonly Stack<int> _free = new();
        private Registration?[] _slots = [];
        private int[] _generations = [];
        private int _stop;

        private Thread? _thread;

        private Shard(int epoll, int wake, int index)
        {
            _epoll = epoll;
            _wake = wake;
            _index = index;
        }

        /// <summary>This shard's pool index (<c>0..ReactorCount-1</c>).</summary>
        internal int Index => _index;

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

        internal void Post(Action work)
        {
            _postedWork.Enqueue(work);
            Signal();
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

        internal bool TryAdd(
            int descriptor,
            SafeSocketHandle handle,
            out Registration? registration,
            out int initialWriteEpoch)
        {
            registration = null;
            initialWriteEpoch = 0;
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
                initialWriteEpoch = created.WriteEpoch;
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
            // The shard thread lives until the process exits, so the reactor flag stays set.
            ReactorResume.Enter();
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

                GC.KeepAlive(eventBuffer);
            }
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
                    break;
                }
            }

            while (_postedWork.TryDequeue(out Action? work))
            {
                try
                {
                    work();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _ = ex;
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
    /// Depth is capped so a completion cannot recurse through another completion without bound.
    /// Off the reactor, completions stay asynchronous so a synchronous <c>Block</c> cannot run on the shard.
    /// </summary>
    internal static class ReactorResume
    {
        internal const int MaxDepth = 2;

        [ThreadStatic]
        private static int Depth;

        [ThreadStatic]
        private static int Reactor;

        internal static bool OnReactor => Reactor != 0;

        internal static void Enter() => Reactor = 1;

        internal static void Leave() => Reactor = 0;

        internal static bool Begin(out int previous)
        {
            previous = Depth;
            if (Reactor == 0 || previous >= MaxDepth)
            {
                return false;
            }

            Depth = previous + 1;
            return true;
        }

        internal static void End(int previous) => Depth = previous;

        internal static void Publish<T>(ref ManualResetValueTaskSourceCore<T> core, T result, Exception? error)
        {
            bool inline = Begin(out int previous);
            core.RunContinuationsAsynchronously = !inline;
            try
            {
                if (error != null)
                {
                    core.SetException(error);
                }
                else
                {
                    core.SetResult(result);
                }
            }
            finally
            {
                if (inline)
                {
                    End(previous);
                }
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
