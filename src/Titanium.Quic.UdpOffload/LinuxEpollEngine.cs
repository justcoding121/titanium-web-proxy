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
internal static class LinuxEpollEngine
{
    private const int ShardCount = 2;

    private const string EpollStreamName = "LinuxEpollStream";

    private const string WriteDataTo = "write data to";

    private static readonly System.Threading.Lock StartGate = new();

    private static readonly Shard?[] Shards = new Shard?[ShardCount];

    private static int _ready;

    private static bool _startOk;

    private static long _addCount;

    private static long _modifyCount;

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

    internal static bool TryRegister(Socket socket, out Registration? registration)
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

            Shard? shard = ShardFor((int)raw);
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

    private static Shard? ShardFor(int descriptor)
    {
        if (!EnsureStarted())
        {
            return null;
        }

        return Shards[descriptor % ShardCount];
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
        private int _disposed;
        private int _inFlight;
        private bool _eof;
        private volatile bool _readable;
        private volatile int _readEpoch;
        private volatile bool _writable;
        private volatile int _writeEpoch;
        private WaitOp? _readWaiter;
        private WaitOp? _writeWaiter;

        /// <summary>1 while the fd is in the shard's epoll set, 0 after a hangup edge removed it.</summary>
        private int _watched = 1;

        internal Registration(Shard shard, int slot, int generation, int descriptor, SafeSocketHandle handle)
        {
            _shard = shard;
            _slot = slot;
            _generation = generation;
            _fd = descriptor;
            _handle = handle;
            _readable = true;
            _writable = true;
        }

        internal int Generation => Volatile.Read(ref _generation);

        internal int Slot => _slot;

        internal int Descriptor => _fd;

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
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    return;
                }

                if (read)
                {
                    _readEpoch++;
                    _readable = true;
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

            // Completing here posts the waiter continuation. RunContinuationsAsynchronously keeps TLS and HTTP off this thread.
            readOp?.Succeed();
            writeOp?.Succeed();
            // EPOLLHUP and EPOLLERR stay level-triggered even with EPOLLET. Drop the fd so a closed
            // socket cannot spin the reactor; the next park re-arms it if recv shows it is still open.
            if (hangupOnly && Interlocked.CompareExchange(ref _watched, 0, 1) == 1)
            {
                _shard.Quiesce(this);
            }
        }

        internal ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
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

        private async ValueTask<int> ReadAfterPark(Memory<byte> buffer, int epoch, CancellationToken cancellationToken)
        {
            while (true)
            {
                await Park(read: true, epoch, cancellationToken).ConfigureAwait(false);
                for (int spin = 0; spin < 8; spin++)
                {
                    switch (TryRead(buffer.Span, out int count, out Exception? error, out epoch))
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
                            break;
                    }

                    break;
                }
            }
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
        {
            count = 0;
            error = null;
            epoch = _readEpoch;
            if (Volatile.Read(ref _disposed) != 0)
            {
                error = new ObjectDisposedException(EpollStreamName);
                return IoStep.Done;
            }

            if (_eof)
            {
                return IoStep.Done;
            }

            if (!_readable)
            {
                return IoStep.Park;
            }

            epoch = _readEpoch;
            _readable = false;
            int n;
            try
            {
                n = Receive(buffer);
            }
            catch (ObjectDisposedException ex)
            {
                error = ex;
                return IoStep.Done;
            }

            if (n >= 0)
            {
                if (n == 0)
                {
                    _eof = true;
                    return IoStep.Done;
                }

                // Stay readable after a successful recv. The next read confirms the queue is empty
                // with EAGAIN before parking, so bytes that shared this edge are not stranded.
                // A hangup edge is not EOF by itself: the same socket can still return payload.
                _readable = true;
                count = n;
                return IoStep.Done;
            }

            int err = -n;
            if (err == LinuxEpollNative.EIntr)
            {
                _readable = true;
                return IoStep.Retry;
            }

            if (err == LinuxEpollNative.EAgain)
            {
                if (_readEpoch != epoch)
                {
                    _readable = true;
                    return IoStep.Retry;
                }

                return IoStep.Park;
            }

            error = Io("read data from", err);
            return IoStep.Done;
        }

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

                int err = -n;
                if (err == LinuxEpollNative.EIntr)
                {
                    continue;
                }

                if (err == LinuxEpollNative.EAgain)
                {
                    _writable = false;
                    if (_writeEpoch != epoch)
                    {
                        _writable = true;
                        continue;
                    }

                    park = true;
                    return null;
                }

                return Io(WriteDataTo, err);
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

                int err = -n;
                if (err == LinuxEpollNative.EIntr)
                {
                    continue;
                }

                if (err == LinuxEpollNative.EAgain)
                {
                    _writable = false;
                    if (_writeEpoch != epoch)
                    {
                        _writable = true;
                        continue;
                    }

                    park = true;
                    return null;
                }

                return Io(WriteDataTo, err);
            }

            return null;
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
                    if (_readable || _readEpoch != epoch)
                    {
                        return false;
                    }

                    if (_readWaiter != null)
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

        private bool EnterIo()
        {
            if (Interlocked.Increment(ref _inFlight) == 1)
            {
                _idle.Reset();
            }

            if (Volatile.Read(ref _disposed) == 0)
            {
                return true;
            }

            ExitIo();
            return false;
        }

        private void ExitIo()
        {
            if (Interlocked.Decrement(ref _inFlight) == 0)
            {
                _idle.Set();
            }
        }

        private void WaitIdle()
        {
            while (Volatile.Read(ref _inFlight) != 0)
            {
                _idle.Wait(50);
            }
        }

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

    private enum IoStep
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
            bool fire = false;
            lock (_gate)
            {
                if (version != _version || _state != 0)
                {
                    return;
                }

                _state = 1;
                fire = true;
            }

            if (fire)
            {
                _core.SetResult(true);
            }
        }

        internal void Fail(Exception error)
        {
            int version = _capturedVersion;
            bool fire = false;
            lock (_gate)
            {
                if (version != _version || _state != 0)
                {
                    return;
                }

                _state = 2;
                fire = true;
            }

            if (fire)
            {
                _core.SetException(error);
            }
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
        private readonly System.Threading.Lock _tableGate = new();
        private readonly Stack<int> _free = new();
        private Registration?[] _slots = [];
        private int[] _generations = [];
        private int _stop;

        private Thread? _thread;

        /// <summary>
        /// Root for the pinned <c>epoll_wait</c> event buffer. The reactor hands a raw pointer to libc,
        /// which the GC cannot see, so the array must stay reachable for the reactor's whole life.
        /// </summary>
        private byte[]? _eventBuffer;

        private Shard(int epoll, int wake)
        {
            _epoll = epoll;
            _wake = wake;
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

            var shard = new Shard(epoll, wake);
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
            byte[] buffer = GC.AllocateUninitializedArray<byte>(LinuxEpollNative.WaitSlots * stride, pinned: true);
            // Assign the field as well as taking a fixed pointer. The pointer alone keeps the array
            // put, but nothing keeps it alive: the JIT may treat the local as dead once the pointer is
            // formed, and a reclaimed pinned object is handed back out by the GC while epoll_wait is
            // still writing into it. That corrupts the managed heap and crashes the GC.
            _eventBuffer = buffer;
            fixed (byte* pointer = buffer)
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
}
