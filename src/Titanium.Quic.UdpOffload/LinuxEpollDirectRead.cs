using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Quic.UdpOffload;

internal static partial class LinuxEpollEngine
{
    internal delegate IoStep EpollReadProbe(Span<byte> buffer, out int count, out Exception? error, out int epoch);

    /// <summary>
    /// Edge-triggered read decisions and the parked-read completion source.
    /// The struct is stored inline on a registration, so a parked read does not allocate.
    /// </summary>
    internal sealed class EpollDirectRead : IValueTaskSource<int>, ReactorResume.IPending
    {
        private ManualResetValueTaskSourceCore<int> _core;
        private Memory<byte> _pending;
        private CancellationToken _token;
        private CancellationTokenRegistration _registration;
        private int _gate;
        private bool _direct;
        private int _deferredCount;
        private Exception? _deferredError;

        internal bool IsDirect => _direct;

        internal bool Take()
        {
            bool pending = _direct;
            _direct = false;
            return pending;
        }

        /// <summary>
        /// Clears readable before recv. A concurrent edge bumps the epoch and must be retried
        /// so the byte that arrived during the clear is not lost.
        /// </summary>
        internal bool Note(ref int epoch, ref bool readable)
        {
            Interlocked.Increment(ref epoch);
            Volatile.Write(ref readable, true);
            return Take();
        }

        internal static IoStep Read(
            ref bool readable,
            ref int readEpoch,
            ref bool eof,
            ref int disposed,
            Span<byte> buffer,
            Func<Span<byte>, int> receive,
            Func<int, IOException> errorFor,
            out int count,
            out Exception? error,
            out int epoch,
            bool peerShutdown = false)
        {
            count = 0;
            error = null;
            epoch = Volatile.Read(ref readEpoch);
            if (Volatile.Read(ref disposed) != 0)
            {
                error = new ObjectDisposedException("LinuxEpollStream");
                return IoStep.Done;
            }

            if (eof)
            {
                return IoStep.Done;
            }

            if (!Volatile.Read(ref readable))
            {
                return IoStep.Park;
            }

            if (!BeginRecv(ref readable, ref readEpoch, out epoch))
            {
                return IoStep.Retry;
            }

            int n;
            try
            {
                n = receive(buffer);
            }
            catch (ObjectDisposedException ex)
            {
                error = ex;
                return IoStep.Done;
            }

            IoStep step = AfterRecv(n, buffer.Length, epoch, ref readable, ref readEpoch, ref eof, out count, out int errno, peerShutdown);
            if (errno != 0)
            {
                error = errorFor(errno);
            }

            return step;
        }

        internal static bool BeginRecv(ref bool readable, ref int epoch, out int observed)
        {
            observed = Volatile.Read(ref epoch);
            Volatile.Write(ref readable, false);
            if (Volatile.Read(ref epoch) != observed)
            {
                Volatile.Write(ref readable, true);
                return false;
            }

            return true;
        }

        /// <summary>
        /// A short read drained the kernel buffer, so the next read must park instead of taking
        /// another EAGAIN. A full buffer may still hold bytes, and edge-trigger will not fire again.
        /// When <paramref name="peerShutdown"/> is set, the same edge already carried the peer FIN,
        /// so a short read stays readable and the next recv observes EOF without waiting for another edge.
        /// </summary>
        internal static IoStep AfterRecv(
            int n,
            int bufferLength,
            int epoch,
            ref bool readable,
            ref int readEpoch,
            ref bool eof,
            out int count,
            out int errno,
            bool peerShutdown = false)
        {
            count = 0;
            errno = 0;
            if (n > 0)
            {
                // A full buffer may still hold bytes, and edge-trigger will not fire again.
                // A short read drained the payload, so the next read parks instead of taking
                // another EAGAIN — unless the same edge already reported peer shutdown. That
                // FIN is already queued and will not raise a second EPOLLIN; the next recv
                // must run immediately and observe the zero-length EOF.
                if (n == bufferLength || peerShutdown)
                {
                    Volatile.Write(ref readable, true);
                }

                count = n;
                return IoStep.Done;
            }

            if (n == 0)
            {
                eof = true;
                return IoStep.Done;
            }

            int err = -n;
            if (err == LinuxEpollNative.EIntr)
            {
                Volatile.Write(ref readable, true);
                return IoStep.Retry;
            }

            if (err == LinuxEpollNative.EAgain)
            {
                if (Volatile.Read(ref readEpoch) != epoch)
                {
                    Volatile.Write(ref readable, true);
                    return IoStep.Retry;
                }

                return IoStep.Park;
            }

            errno = err;
            return IoStep.Done;
        }

        internal ValueTask<int> Park(
            Memory<byte> buffer,
            int epoch,
            ref bool readable,
            ref int readEpoch,
            ref int disposed,
            ref WaitOp? waiter,
            Lock gate,
            Action rearm,
            EpollReadProbe read,
            Action<object?> cancel,
            object owner,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return ValueTask.FromCanceled<int>(cancellationToken);
                }

                for (int spin = 0; spin < 8; spin++)
                {
                    switch (read(buffer.Span, out int count, out Exception? error, out epoch))
                    {
                        case IoStep.Done:
                            return error == null ? new ValueTask<int>(count) : ValueTask.FromException<int>(error);
                        case IoStep.Retry:
                            continue;
                        default:
                            break;
                    }

                    break;
                }

                short version;
                bool parked;
                lock (gate)
                {
                    if (Volatile.Read(ref disposed) != 0)
                    {
                        return ValueTask.FromException<int>(new ObjectDisposedException("LinuxEpollStream"));
                    }

                    _core.Reset();
                    _core.RunContinuationsAsynchronously = true;
                    Volatile.Write(ref _gate, 0);
                    _pending = buffer;
                    _token = cancellationToken;
                    parked = TryInstall(epoch, ref readable, ref readEpoch, ref waiter, rearm);
                    version = _core.Version;
                }

                if (!parked)
                {
                    continue;
                }

                if (cancellationToken.CanBeCanceled)
                {
                    _registration = cancellationToken.UnsafeRegister(cancel, owner);
                }

                return new ValueTask<int>(this, version);
            }
        }

        internal void Finish(
            ref bool readable,
            ref int readEpoch,
            ref int disposed,
            ref WaitOp? waiter,
            Lock gate,
            Action rearm,
            EpollReadProbe read)
        {
            try
            {
                Memory<byte> buffer = _pending;
                CancellationToken token = _token;
                while (true)
                {
                    if (token.IsCancellationRequested)
                    {
                        Fail(gate, new OperationCanceledException(token));
                        return;
                    }

                    int epoch = Volatile.Read(ref readEpoch);
                    bool needPark = false;
                    for (int spin = 0; spin < 8; spin++)
                    {
                        switch (read(buffer.Span, out int count, out Exception? error, out epoch))
                        {
                            case IoStep.Done:
                                if (error != null)
                                {
                                    Fail(gate, error);
                                }
                                else
                                {
                                    Complete(count);
                                }

                                return;
                            case IoStep.Retry:
                                continue;
                            default:
                                needPark = true;
                                break;
                        }

                        break;
                    }

                    if (!needPark)
                    {
                        epoch = Volatile.Read(ref readEpoch);
                    }

                    Exception? fail = null;
                    bool reparked = false;
                    lock (gate)
                    {
                        if (Volatile.Read(ref disposed) != 0)
                        {
                            fail = new ObjectDisposedException("LinuxEpollStream");
                        }
                        else if (Volatile.Read(ref readable) || Volatile.Read(ref readEpoch) != epoch)
                        {
                            continue;
                        }
                        else if (_direct || waiter != null)
                        {
                            fail = new InvalidOperationException("Overlapping reads are not supported.");
                        }
                        else
                        {
                            rearm();
                            _direct = true;
                            reparked = true;
                        }
                    }

                    if (fail != null)
                    {
                        Fail(gate, fail);
                    }

                    if (reparked || fail != null)
                    {
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Fail(gate, ex);
            }
        }

        internal void FailIfPending(Lock gate, Exception error)
        {
            if (Take())
            {
                Fail(gate, error);
            }
        }

        internal void FinishIf(
            bool pending,
            ref bool readable,
            ref int readEpoch,
            ref int disposed,
            ref WaitOp? waiter,
            Lock gate,
            Action rearm,
            EpollReadProbe read)
        {
            if (pending)
            {
                Finish(ref readable, ref readEpoch, ref disposed, ref waiter, gate, rearm, read);
            }
        }

        internal void Fail(Lock gate, Exception error)
        {
            lock (gate)
            {
                _direct = false;
            }

            CancellationTokenRegistration registration = _registration;
            _registration = default;
            registration.Dispose();
            if (Interlocked.Exchange(ref _gate, 1) != 0)
            {
                return;
            }

            PublishOrDefer(0, error);
        }

        internal void Cancel(Lock gate)
        {
            bool pending;
            lock (gate)
            {
                pending = _direct;
                _direct = false;
            }

            if (!pending)
            {
                return;
            }

            if (Interlocked.Exchange(ref _gate, 1) != 0)
            {
                return;
            }

            PublishOrDefer(0, new OperationCanceledException(_token));
        }

        /// <summary>
        /// On the reactor, queue for the trampoline drain so the continuation resumes on this shard
        /// thread. Off it, publish immediately with asynchronous continuations. The <c>_gate</c> exchange
        /// makes exactly one of these paths win, so no completion can be published twice.
        /// </summary>
        private void PublishOrDefer(int count, Exception? error)
        {
            _deferredCount = count;
            _deferredError = error;
            if (!ReactorResume.TryDefer(this))
            {
                ReactorResume.Publish(ref _core, count, error);
                _deferredError = null;
            }
        }

        /// <summary>Runs from the reactor trampoline, so the continuation resumes on this shard thread.</summary>
        void ReactorResume.IPending.CompleteDeferred()
        {
            Exception? error = _deferredError;
            _deferredError = null;
            ReactorResume.PublishDeferred(ref _core, _deferredCount, error);
        }

        public int GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        private void Complete(int count)
        {
            CancellationTokenRegistration registration = _registration;
            _registration = default;
            registration.Dispose();
            if (Interlocked.Exchange(ref _gate, 1) != 0)
            {
                return;
            }

            PublishOrDefer(count, null);
        }

        private bool TryInstall(
            int epoch,
            ref bool readable,
            ref int readEpoch,
            ref WaitOp? waiter,
            Action rearm)
        {
            if (_direct || waiter != null)
            {
                throw new InvalidOperationException("Overlapping reads are not supported.");
            }

            if (Volatile.Read(ref readable) || Volatile.Read(ref readEpoch) != epoch)
            {
                return false;
            }

            rearm();
            _direct = true;
            return true;
        }
    }
}
