using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Net.Uring;

/// <summary>Memory holding one write until the kernel has taken all of it.</summary>
internal unsafe struct SendChunk
{
    internal byte* Ptr;

    internal int Length;

    internal int Slot;

    /// <summary>0 small registered slot, 1 large registered slot, 2 pinned overflow array.</summary>
    internal int Kind;

    internal byte[]? Overflow;
}

internal sealed class CancelItem(object target, int generation)
{
    internal object Target { get; } = target;

    internal int Generation { get; } = generation;
}

internal sealed class ReleaseItem(UringConnection connection)
{
    internal UringConnection Connection { get; } = connection;
}

internal static class UringErrors
{
    internal const int BrokenPipe = 32;

    internal static SocketError ToSocketError(int errno)
    {
        return errno switch
        {
            111 => SocketError.ConnectionRefused,
            104 => SocketError.ConnectionReset,
            32 => SocketError.Shutdown,
            110 => SocketError.TimedOut,
            101 => SocketError.NetworkUnreachable,
            113 => SocketError.HostUnreachable,
            125 => SocketError.OperationAborted,
            99 => SocketError.AddressNotAvailable,
            98 => SocketError.AddressAlreadyInUse,
            103 => SocketError.ConnectionAborted,
            _ => SocketError.SocketError,
        };
    }

    internal static SocketException ToSocketException(int errno)
    {
        return new SocketException((int)ToSocketError(errno));
    }

    internal static IOException ToException(int errno)
    {
        SocketException inner = ToSocketException(errno);
        return new IOException("Unable to transfer data on the transport connection: " + inner.Message, inner);
    }
}

/// <summary>The one receive a connection may have pending. A zero-length destination waits for readiness without taking bytes.</summary>
internal sealed class RecvOp : IValueTaskSource<int>
{
    private ManualResetValueTaskSourceCore<int> _core;

    private CancellationTokenRegistration _registration;

    internal RecvOp(UringConnection connection)
    {
        Connection = connection;
        _core.RunContinuationsAsynchronously = true;
    }

    internal UringConnection Connection { get; }

    internal Memory<byte> Destination;

    internal bool Poll;

    internal ulong Id;

    internal int Generation;

    internal volatile bool Active;

    internal volatile bool TokenCancelled;

    internal System.Threading.Tasks.ValueTask<int> Start(Memory<byte> destination, CancellationToken token)
    {
        if (Active)
        {
            throw new InvalidOperationException("Another receive is already pending on this connection.");
        }

        Connection.ThrowIfClosing();
        Destination = destination;
        Poll = destination.Length == 0;
        TokenCancelled = false;
        Generation++;
        Active = true;
        if (token.CanBeCanceled)
        {
            _registration = token.UnsafeRegister(static state => ((RecvOp)state!).OnToken(), this);
        }

        Connection.Loop.Stage(this);
        return new System.Threading.Tasks.ValueTask<int>(this, _core.Version);
    }

    private void OnToken()
    {
        TokenCancelled = true;
        Connection.Loop.Stage(new CancelItem(this, Generation));
    }

    internal void Succeed(int result)
    {
        _core.SetResult(result);
    }

    internal void Fail(Exception exception)
    {
        _core.SetException(exception);
    }

    int IValueTaskSource<int>.GetResult(short token)
    {
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            _registration.Dispose();
            _registration = default;
            Destination = default;
            _core.Reset();
            Active = false;
        }
    }

    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token)
    {
        return _core.GetStatus(token);
    }

    void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        _core.OnCompleted(continuation, state, token, flags);
    }
}

/// <summary>A connect that the ring performs. The address lives in native memory until the kernel has finished with it.</summary>
internal sealed unsafe class ConnectOp : IValueTaskSource<int>
{
    private ManualResetValueTaskSourceCore<int> _core;

    private CancellationTokenRegistration _registration;

    internal ConnectOp(UringConnection connection, IPAddress address, int port)
    {
        Connection = connection;
        _core.RunContinuationsAsynchronously = true;
        Address = (byte*)NativeMemory.AllocZeroed(32);
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            *(ushort*)Address = 2;
            Address[2] = (byte)(port >> 8);
            Address[3] = (byte)port;
            address.TryWriteBytes(new Span<byte>(Address + 4, 4), out _);
            AddressLength = 16;
        }
        else
        {
            *(ushort*)Address = 10;
            Address[2] = (byte)(port >> 8);
            Address[3] = (byte)port;
            address.TryWriteBytes(new Span<byte>(Address + 8, 16), out _);
            *(uint*)(Address + 24) = (uint)address.ScopeId;
            AddressLength = 28;
        }
    }

    internal UringConnection Connection { get; }

    internal byte* Address;

    internal int AddressLength;

    internal ulong Id;

    internal volatile bool TokenCancelled;

    internal System.Threading.Tasks.ValueTask<int> Start(CancellationToken token)
    {
        if (token.CanBeCanceled)
        {
            _registration = token.UnsafeRegister(static state => ((ConnectOp)state!).OnToken(), this);
        }

        Connection.Loop.Stage(this);
        return new System.Threading.Tasks.ValueTask<int>(this, _core.Version);
    }

    private void OnToken()
    {
        TokenCancelled = true;
        Connection.Loop.Stage(new CancelItem(this, 0));
    }

    internal void Complete(int result)
    {
        NativeMemory.Free(Address);
        Address = null;
        if (result == 0)
        {
            _core.SetResult(0);
        }
        else if (-result == UringNative.Ecanceled && TokenCancelled)
        {
            _core.SetException(new OperationCanceledException());
        }
        else
        {
            _core.SetException(UringErrors.ToSocketException(-result));
        }
    }

    int IValueTaskSource<int>.GetResult(short token)
    {
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            _registration.Dispose();
        }
    }

    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token)
    {
        return _core.GetStatus(token);
    }

    void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        _core.OnCompleted(continuation, state, token, flags);
    }
}

/// <summary>A multishot accept on one listening socket. Accepted descriptors queue here until the accept loop takes them.</summary>
#pragma warning disable CA1001 // The idle event lives as long as the listener and is collected with it.
internal sealed class AcceptState : IValueTaskSource<int>
{
    private readonly Queue<int> _ready = new();

    private readonly ManualResetEventSlim _idle = new(true);

    private ManualResetValueTaskSourceCore<int> _core;

    private CancellationTokenRegistration _registration;

    private bool _armed;

    private bool _waiting;

    private int _error;

    private bool _handleReleased;

    private readonly SafeSocketHandle _handle;

    internal AcceptState(UringLoop loop, Socket listener)
    {
        Loop = loop;
        Listener = listener;
        _handle = listener.SafeHandle;
        bool added = false;
        _handle.DangerousAddRef(ref added);
        ListenFd = (int)_handle.DangerousGetHandle();
        _core.RunContinuationsAsynchronously = true;
    }

    internal UringLoop Loop { get; }

    internal Socket Listener { get; }

    internal int ListenFd { get; }

    internal ulong Id;

    internal volatile bool Stopped;

    internal System.Threading.Tasks.ValueTask<int> Next(CancellationToken token)
    {
        bool arm = false;
        lock (this)
        {
            if (_ready.Count > 0)
            {
                return new System.Threading.Tasks.ValueTask<int>(_ready.Dequeue());
            }

            if (_error != 0)
            {
                int errno = _error;
                _error = 0;
                throw UringErrors.ToSocketException(errno);
            }

            if (Stopped)
            {
                throw new OperationCanceledException();
            }

            _waiting = true;
            if (!_armed)
            {
                _armed = true;
                _idle.Reset();
                arm = true;
            }
        }

        if (token.CanBeCanceled)
        {
            _registration = token.UnsafeRegister(static state => ((AcceptState)state!).Stop(), this);
        }

        if (arm)
        {
            Loop.Stage(this);
        }

        return new System.Threading.Tasks.ValueTask<int>(this, _core.Version);
    }

    /// <summary>Ends the accept and waits briefly for the kernel to let go of the listening socket, so a close that follows frees the port at once.</summary>
    internal void Stop()
    {
        lock (this)
        {
            if (Stopped)
            {
                return;
            }

            Stopped = true;
        }

        Loop.Stage(new CancelItem(this, 0));
        _ = _idle.Wait(1000);
    }

    /// <summary>Loop thread: the accept operation has ended with nothing left in flight.</summary>
    internal void NotifyIdle()
    {
        bool fail = false;
        int[] leftover;
        lock (this)
        {
            _armed = false;
            Id = 0;
            if (_waiting)
            {
                _waiting = false;
                fail = true;
            }

            leftover = _ready.ToArray();
            _ready.Clear();
        }

        foreach (int descriptor in leftover)
        {
            _ = UringNative.Close(descriptor);
        }

        if (!_handleReleased)
        {
            _handleReleased = true;
            _handle.DangerousRelease();
        }

        _idle.Set();
        if (fail)
        {
            _core.SetException(new OperationCanceledException());
        }
    }

    internal void OnCompletion(int result, bool more, UringLoop loop)
    {
        bool deliver = false;
        bool fail = false;
        lock (this)
        {
            if (result >= 0)
            {
                if (_waiting)
                {
                    _waiting = false;
                    deliver = true;
                }
                else
                {
                    _ready.Enqueue(result);
                }

                if (!more)
                {
                    _armed = false;
                }
            }
            else
            {
                _armed = false;
                if (!Stopped && -result != UringNative.Ecanceled)
                {
                    if (_waiting)
                    {
                        _waiting = false;
                        fail = true;
                    }
                    else
                    {
                        _error = -result;
                    }
                }
            }
        }

        if (result >= 0)
        {
            if (deliver)
            {
                _core.SetResult(result);
            }

            if (!more)
            {
                Id = 0;
                if (Stopped)
                {
                    NotifyIdle();
                }
                else
                {
                    lock (this)
                    {
                        _armed = true;
                    }

                    loop.Rearm(this);
                }
            }

            return;
        }

        Id = 0;
        if (fail)
        {
            _core.SetException(UringErrors.ToSocketException(-result));
        }

        if (Stopped || -result == UringNative.Ecanceled)
        {
            NotifyIdle();
        }
    }

    int IValueTaskSource<int>.GetResult(short token)
    {
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            _registration.Dispose();
            _registration = default;
            _core.Reset();
        }
    }

    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token)
    {
        return _core.GetStatus(token);
    }

    void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        _core.OnCompleted(continuation, state, token, flags);
    }
}

#pragma warning restore CA1001

#pragma warning disable CA1001 // The finish event is collected with the connection; waiters hold the connection, so it is never disposed under them.
/// <summary>The engine's state for one socket: which ring owns it, its one pending receive, and its queue of writes.</summary>
internal sealed class UringConnection
{
    internal readonly Queue<SendChunk> SendQueue = new();

    internal int HeadSent;

    internal bool SendKicked;

    internal bool SendInFlight;

    internal int SendError;

    internal int PendingSends;

    internal int Closing;

    internal bool ReleaseStarted;

    internal bool Finalized;

    private readonly ManualResetEventSlim _finished = new(false);

    internal long ReleaseTicks;

    internal ulong SendId;

    internal int Inflight;

    internal bool CloseSocketOnFinish;

    internal UringConnection(UringLoop loop, Socket socket)
    {
        Loop = loop;
        Socket = socket;
        Handle = socket.SafeHandle;
        bool added = false;
        Handle.DangerousAddRef(ref added);
        Fd = (int)Handle.DangerousGetHandle();
        Recv = new RecvOp(this);
        loop.Register(this);
    }

    internal UringLoop Loop { get; }

    internal Socket Socket { get; }

    internal System.Net.Sockets.SafeSocketHandle Handle { get; }

    internal int Fd { get; }

    internal RecvOp Recv { get; }

    /// <summary>
    /// True once the owner has disposed the socket. A disposed socket waits in its close for every hold on the descriptor to end, so the handle does not
    /// report closed while the engine still holds it; asking the socket something that needs it open is what reveals the dispose.
    /// </summary>
    internal bool OwnerDisposed()
    {
        try
        {
            _ = Socket.Available;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    internal void ThrowIfClosing()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref Closing) != 0, typeof(UringNetworkStream));
    }

    // A peer that does not read must slow the writer, as a full socket buffer does. Past the high mark a write call waits until the queue is under the low mark.
    private const long HighWater = 1 << 20;

    private const long LowWater = HighWater / 2;

    /// <summary>Bytes queued and not yet taken by the kernel. Guarded by the loop's gate.</summary>
    internal long PendingBytes;

    private TaskCompletionSource? _room;

    /// <summary>A task that completes when the queue has drained under the low mark, or null when there is nothing to wait for.</summary>
    internal Task? RoomWait()
    {
        lock (Loop.Gate)
        {
            if (PendingBytes <= HighWater || SendError != 0 || Closing != 0)
            {
                return null;
            }

            _room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _room.Task;
        }
    }

    /// <summary>Loop thread, under the gate: the kernel took <paramref name="bytes"/>. Returns the waiter to release, if the queue is now low enough.</summary>
    internal TaskCompletionSource? TookBytes(long bytes)
    {
        PendingBytes = Math.Max(0, PendingBytes - bytes);
        if (_room != null && (PendingBytes <= LowWater || SendError != 0))
        {
            TaskCompletionSource room = _room;
            _room = null;
            return room;
        }

        return null;
    }

    internal TaskCompletionSource? TakeRoomWaiter()
    {
        lock (Loop.Gate)
        {
            TaskCompletionSource? room = _room;
            _room = null;
            return room;
        }
    }

    /// <summary>Copies the bytes into engine memory and queues them. The write is complete for the caller when this returns, as a socket send is once the kernel has the bytes.</summary>
    internal void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        bool wake = false;
        lock (Loop.Gate)
        {
            ObjectDisposedException.ThrowIf(Closing != 0, typeof(UringNetworkStream));
            if (SendError != 0)
            {
                throw UringErrors.ToException(SendError);
            }

            SendChunk chunk = Loop.RentChunk(data);
            SendQueue.Enqueue(chunk);
            PendingBytes += data.Length;
            Interlocked.Increment(ref PendingSends);
            if (!SendKicked)
            {
                SendKicked = true;
                wake = Loop.StageLocked(this);
            }
        }

        if (wake)
        {
            Loop.Wake();
        }
    }

    /// <summary>Waits until every queued write has been handed to the kernel, up to the limit. Used before a close that would discard them.</summary>
    internal bool WaitForSends(int milliseconds)
    {
        long end = Environment.TickCount64 + milliseconds;
        SpinWait spin = default;
        while (Volatile.Read(ref PendingSends) != 0 && SendError == 0)
        {
            if (Environment.TickCount64 >= end)
            {
                return false;
            }

            spin.SpinOnce(sleep1Threshold: -1);
        }

        return true;
    }

    /// <summary>Ends the connection's operations. Queued writes still go out first. With <paramref name="closeSocket"/> the socket is shut down and closed once they have.</summary>
    internal void Release(bool closeSocket)
    {
        bool wake;
        lock (Loop.Gate)
        {
            if (Closing != 0)
            {
                if (closeSocket)
                {
                    CloseSocketOnFinish = true;
                }

                return;
            }

            Closing = 1;
            CloseSocketOnFinish = closeSocket;
            wake = Loop.StageLocked(new ReleaseItem(this));
        }

        if (wake)
        {
            Loop.Wake();
        }
    }

    /// <summary>Loop thread: everything has drained. Close if asked to, then let go of the descriptor.</summary>
    internal void Finish()
    {
        if (CloseSocketOnFinish)
        {
            try
            {
                Socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // The peer already reset it, or the owner closed it.
            }

            // The engine's hold on the descriptor goes first: closing waits for every hold to end, including this one.
            Handle.DangerousRelease();
            try
            {
                Socket.Close();
            }
            catch (ObjectDisposedException)
            {
                // The owner closed it first.
            }
        }
        else
        {
            Handle.DangerousRelease();
        }

        UringEngine.Forget(Socket);
        _ = TakeRoomWaiter()?.TrySetResult();
        _finished.Set();
    }

    /// <summary>Waits until <see cref="Finish"/> has run, up to the limit. A caller that owns the socket uses it so the socket is closed when its own dispose returns, as a framework stream's is.</summary>
    internal bool WaitForFinish(int milliseconds)
    {
        return _finished.Wait(milliseconds);
    }

    internal void FailAll(Exception exception)
    {
        Volatile.Write(ref Closing, 1);
        if (Recv.Active)
        {
            try
            {
                Recv.Fail(exception);
            }
            catch (InvalidOperationException)
            {
                // Already completed.
            }
        }
    }
}
