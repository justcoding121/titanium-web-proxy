#pragma warning disable CA1416 // QuicException and QuicAbortDirection are the BCL stream types. This library does not start the platform QUIC stack.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Quic;

/// <summary>A managed QUIC stream. Names follow <see cref="QuicStream"/>.</summary>
public sealed class ManagedQuicStream : Stream
{
    private readonly QuicConnectionSession _session;

    private readonly object _readGate = new();

    // Every Notify moves the generation on. A reader reads the generation before it looks at the buffered bytes, and parks only if the
    // generation is still the same, so a Notify that lands between the look and the park is never missed.
    private int _generation;

    // The reads that are parked, taken and cleared by the next Notify. Nearly always one. A second reader at the same time is
    // not a supported use, but it still gets woken, so the extra ones go to a list that is built only then.
    private ReadOp? _parked;

    private List<ReadOp>? _parkedMore;

    // A read operation that is free. A read takes it, and gives it back when its result has been taken, so a stream that is read for a while builds one.
    private ReadOp? _spare;

    private long _offset;

    private ulong _written;

    private bool _writesCompleted;

    private int _readAborted;

    private int _writeAborted;

    private long _abortError;

    private bool _disposed;

    internal ManagedQuicStream(QuicConnectionSession session, long id, QuicStreamType type)
    {
        _session = session;
        Id = id;
        Type = type;
    }

    /// <summary>Gets the stream identifier.</summary>
    public long Id { get; }

    /// <summary>Gets the stream type.</summary>
    public QuicStreamType Type { get; }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => !_writesCompleted && Volatile.Read(ref _writeAborted) == 0;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use ReadAsync.");

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use WriteAsync.");

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Reads bytes that have arrived on this stream.</summary>
    /// <param name="buffer">The destination.</param>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The number of bytes copied, or zero when the connection is closed and nothing remains.</returns>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.ReadEnter, _session.LocalEndPoint.Port, 0);
#endif
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromException<int>(new OperationCanceledException(cancellationToken));
        }

        // Not an async method: a read that has to wait would box an async state machine each time (about 1 KB per 64 KiB transfer).
        // The read is a reusable operation that parks itself on the stream and finishes its own loop when the stream is notified.
        ReadOp operation = Interlocked.Exchange(ref _spare, null) ?? new ReadOp(this);
        return operation.Start(buffer, cancellationToken);
    }

    /// <summary>Writes bytes on this stream.</summary>
    /// <param name="buffer">The bytes to send.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>A task that completes when the datagram has been sent.</returns>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_writesCompleted || Volatile.Read(ref _writeAborted) != 0)
        {
            throw new QuicException(QuicError.OperationAborted, _abortError, "The stream was aborted.");
        }

        if (buffer.IsEmpty)
        {
            return;
        }

#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.WriteBegin, _session.LocalEndPoint.Port, buffer.Length);
#endif
        _session.Send((ulong)Id, buffer.Span);
        _written += (ulong)buffer.Length;
#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.WriteStaged, _session.LocalEndPoint.Port, buffer.Length);
#endif
        await _session.FlushAsync().ConfigureAwait(false);
#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.WriteEnd, _session.LocalEndPoint.Port, buffer.Length);
#endif
    }

    /// <summary>Sends the end of the stream.</summary>
    /// <param name="cancellationToken">A token that cancels the send.</param>
    /// <returns>A task that completes when the final frame has been sent.</returns>
    public async ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_writesCompleted || Volatile.Read(ref _writeAborted) != 0)
        {
            return;
        }

        _writesCompleted = true;
        _session.Finish((ulong)Id);
        await _session.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>Sends the end of the stream without waiting. A second call does nothing.</summary>
    public void CompleteWrites()
    {
        if (_writesCompleted || Volatile.Read(ref _writeAborted) != 0)
        {
            return;
        }

        _writesCompleted = true;
        _session.Finish((ulong)Id);
        Forget(_session.FlushAsync());
    }

    /// <summary>Aborts one or both directions. Names follow <see cref="QuicStream.Abort"/>.</summary>
    /// <param name="direction">Which direction to abort.</param>
    /// <param name="errorCode">The application error code.</param>
    public void Abort(QuicAbortDirection direction, long errorCode)
    {
        if (errorCode < 0)
        {
            errorCode = 0;
        }

        _abortError = errorCode;
        if (direction is QuicAbortDirection.Read or QuicAbortDirection.Both)
        {
            Volatile.Write(ref _readAborted, 1);
            _session.StopSending((ulong)Id, errorCode);
            Notify();
        }

        if (direction is QuicAbortDirection.Write or QuicAbortDirection.Both && !_writesCompleted)
        {
            Volatile.Write(ref _writeAborted, 1);
            _writesCompleted = true;
            _session.Reset((ulong)Id, errorCode, _written);
        }

        Forget(_session.FlushAsync());
    }

    private static void Forget(ValueTask flush)
    {
        if (flush.IsCompletedSuccessfully)
        {
            return;
        }

        _ = flush.AsTask().ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (!_writesCompleted)
            {
                _session.Reset((ulong)Id, _session.DefaultStreamErrorCode, _written);
            }
        }

        base.Dispose(disposing);
    }

    internal string CloseDiagnostics() => _session.CloseDiagnostics();

    /// <summary>Test hook. Moves this stream's receive offset to <paramref name="offset"/> without moving that many bytes on the wire.</summary>
    internal void FastForwardReceiveForTest(long offset, ulong ahead)
    {
        _session.FastForwardReceiveForTest((ulong)Id, offset, ahead);
        _offset = offset;
    }

    /// <summary>Test hook. Moves this stream's send offset to <paramref name="offset"/> without moving that many bytes on the wire.</summary>
    internal void FastForwardSendForTest(long offset, ulong ahead)
    {
        _session.FastForwardSendForTest((ulong)Id, offset, ahead);
        _written = (ulong)offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Notify()
    {
        ReadOp? first;
        List<ReadOp>? more;
        lock (_readGate)
        {
            _generation++;
            first = _parked;
            more = _parkedMore;
            _parked = null;
            _parkedMore = null;
        }

#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.Notify, _session.LocalEndPoint.Port, 0);
#endif
        // Each read resumes on the pool, so the reader's code never runs on the thread that called Notify.
        first?.Wake();
        if (more is not null)
        {
            for (int i = 0; i < more.Count; i++)
            {
                more[i].Wake();
            }
        }

        if (QuicPathCounters.Enabled)
        {
            QuicPathCounters.ReaderNotify();
        }
    }

    // Parks a read for the next Notify. Returns false, with nothing parked, when a Notify already came after the read took the generation
    // or the read was cancelled; the read then looks again.
    private bool Park(ReadOp operation, int generation)
    {
        lock (_readGate)
        {
            if (generation != _generation || operation.Token.IsCancellationRequested)
            {
                return false;
            }

            if (_parked is null)
            {
                _parked = operation;
            }
            else
            {
                (_parkedMore ??= new List<ReadOp>(1)).Add(operation);
            }
        }

        return true;
    }

    // Takes a parked read back out. False when a Notify already took it, and that Notify finishes the read.
    private bool Unpark(ReadOp operation)
    {
        lock (_readGate)
        {
            if (ReferenceEquals(_parked, operation))
            {
                _parked = null;
                return true;
            }

            return _parkedMore is not null && _parkedMore.Remove(operation);
        }
    }

    private enum StepResult
    {
        Done,
        Pending,
    }

    // One read call. The operation is reset and reused for the next read of this stream, so a read that has to wait builds no task, no task
    // source and no state machine. It copies what has arrived; when nothing has, it parks on the stream, and the Notify that wakes it queues
    // it to the pool, where it looks again (a Notify is for every stream of the connection, so the look can come up empty and park again).
    // Its result is taken by the reader's await, on the pool thread that finished it, as the continuation of the task source it replaces was.
    private sealed class ReadOp : IValueTaskSource<int>, IThreadPoolWorkItem
    {
        private readonly ManagedQuicStream _owner;

        private readonly Action _onFlush;

        private ManualResetValueTaskSourceCore<int> _core;

        private Memory<byte> _buffer;

        private CancellationTokenRegistration _registration;

        private bool _registered;

        private int _count;

        private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _flush;

        internal ReadOp(ManagedQuicStream owner)
        {
            _owner = owner;
            _onFlush = OnFlush;
        }

        internal CancellationToken Token { get; private set; }

        internal ValueTask<int> Start(Memory<byte> buffer, CancellationToken token)
        {
            _buffer = buffer;
            Token = token;
            short version = _core.Version;
            if (Step(out int result, out Exception? error) == StepResult.Pending)
            {
                // Parked, or waiting for a window update to be sent. A completion may already be running on another thread, so nothing
                // here touches this operation again.
                return new ValueTask<int>(this, version);
            }

            Unregister();
            _owner.Release(this);
            return error is null ? new ValueTask<int>(result) : ValueTask.FromException<int>(error);
        }

        internal void Wake() => ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);

        void IThreadPoolWorkItem.Execute()
        {
#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.ReadResume, _owner._session.LocalEndPoint.Port, 0);
#endif
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ReaderResume();
            }

            if (Step(out int result, out Exception? error) == StepResult.Done)
            {
                Finish(result, error, asynchronous: false);
            }
        }

        private void Cancel()
        {
            if (_owner.Unpark(this))
            {
                // Run on the pool: a cancel runs in the thread that cancelled, and the reader's code must not run there.
                Finish(0, new OperationCanceledException(Token), asynchronous: true);
            }
        }

        // Copies what has arrived, or parks. Pending means the operation is parked, or a window update is being sent, and it will finish itself.
        private StepResult Step(out int result, out Exception? error)
        {
            result = 0;
            error = null;
            try
            {
                ManagedQuicStream owner = _owner;
                while (true)
                {
                    if (Token.IsCancellationRequested)
                    {
                        error = new OperationCanceledException(Token);
                        return StepResult.Done;
                    }

                    if (owner.IsReadAborted)
                    {
                        error = new QuicException(QuicError.OperationAborted, owner.AbortError, "The stream was aborted.");
                        return StepResult.Done;
                    }

                    int generation = owner.Generation();
                    int count = owner._session.CopyDelivered((ulong)owner.Id, owner._offset, _buffer.Span);
                    if (count > 0)
                    {
                        owner._offset += count;
                        if (owner._session.ExtendReadWindow((ulong)owner.Id, owner._offset))
                        {
                            ValueTask flush = owner._session.FlushAsync();
                            if (!flush.IsCompleted)
                            {
                                _count = count;
                                _flush = flush.ConfigureAwait(false).GetAwaiter();
                                _flush.UnsafeOnCompleted(_onFlush);
                                return StepResult.Pending;
                            }

                            flush.GetAwaiter().GetResult();
                        }

#if QUIC_TRACE
                        QuicTrace.Record(QuicTrace.TraceKind.ReadReturn, owner._session.LocalEndPoint.Port, count);
#endif
                        result = count;
                        return StepResult.Done;
                    }

                    if (owner._session.IsClosed || owner._session.IsStreamReadClosed((ulong)owner.Id, owner._offset))
                    {
                        return StepResult.Done;
                    }

                    // The registration comes before the park, so a cancel that lands in between is seen by the park, which refuses a cancelled token.
                    if (!_registered && Token.CanBeCanceled)
                    {
                        _registration = Token.UnsafeRegister(static state => ((ReadOp)state!).Cancel(), this);
                        _registered = true;
                    }

#if QUIC_TRACE
                    QuicTrace.Record(QuicTrace.TraceKind.ReadWait, owner._session.LocalEndPoint.Port, 0);
#endif
                    if (owner.Park(this, generation))
                    {
                        return StepResult.Pending;
                    }

                    // A Notify came between the look at the buffer and the park. Look again.
                }
            }
            catch (Exception exception)
            {
                error = exception;
                return StepResult.Done;
            }
        }

        private void OnFlush()
        {
            try
            {
                _flush.GetResult();
            }
            catch (Exception exception)
            {
                Finish(0, exception, asynchronous: false);
                return;
            }

#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.ReadReturn, _owner._session.LocalEndPoint.Port, _count);
#endif
            Finish(_count, null, asynchronous: false);
        }

        private void Unregister()
        {
            if (_registered)
            {
                // Disposed first, so a cancel that is still running ends before the operation is reused.
                _registration.Dispose();
                _registered = false;
            }
        }

        private void Finish(int result, Exception? error, bool asynchronous)
        {
            Unregister();
            _core.RunContinuationsAsynchronously = asynchronous;
            if (error is null)
            {
                _core.SetResult(result);
            }
            else
            {
                _core.SetException(error);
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
                _core.Reset();
                _owner.Release(this);
            }
        }

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    private int Generation() => Volatile.Read(ref _generation);

    private bool IsReadAborted => Volatile.Read(ref _readAborted) != 0;

    private long AbortError => _abortError;

    private void Release(ReadOp operation) => Interlocked.CompareExchange(ref _spare, operation, null);
}
#pragma warning restore CA1416
