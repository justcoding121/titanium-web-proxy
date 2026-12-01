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

    // The readers that are parked, completed and cleared by the next Notify. Nearly always one. A second reader at the same time is
    // not a supported use, but it still gets woken, so the extra ones go to a list that is built only then.
    private ReadWait? _parked;

    private List<ReadWait>? _parkedMore;

    // A wait object that is free. A reader takes it, and gives it back after it resumed, so a stream that is read for a while builds one.
    private ReadWait? _spare;

    private long _offset;

    private ulong _written;

    private bool _writesCompleted;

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
    public override bool CanWrite => true;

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
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
#if QUIC_TRACE
        QuicTrace.Record(QuicTrace.TraceKind.ReadEnter, _session.LocalEndPoint.Port, 0);
#endif
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int generation = Volatile.Read(ref _generation);

            int count = _session.CopyDelivered((ulong)Id, _offset, buffer.Span);
            if (count > 0)
            {
                _offset += count;
                if (_session.ExtendReadWindow((ulong)Id, _offset))
                {
                    await _session.FlushAsync().ConfigureAwait(false);
                }

#if QUIC_TRACE
                QuicTrace.Record(QuicTrace.TraceKind.ReadReturn, _session.LocalEndPoint.Port, count);
#endif
                return count;
            }

            if (_session.IsClosed || _session.IsStreamReadClosed((ulong)Id, _offset))
            {
                return 0;
            }

            ReadWait? parked = Park(generation, cancellationToken);
            if (parked is null)
            {
                // A Notify came between the look at the buffer and the park. Look again.
                continue;
            }

#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.ReadWait, _session.LocalEndPoint.Port, 0);
#endif
            CancellationTokenRegistration registration = default;
            if (cancellationToken.CanBeCanceled)
            {
                registration = cancellationToken.UnsafeRegister(static state => ((ReadWait)state!).Cancel(), parked);
            }

            try
            {
                await new ValueTask<bool>(parked, parked.Version).ConfigureAwait(false);
            }
            finally
            {
                // The registration is disposed first, so a cancel that is still running ends before the wait object is reused.
                registration.Dispose();
                parked.Reset();
                Interlocked.CompareExchange(ref _spare, parked, null);
            }

#if QUIC_TRACE
            QuicTrace.Record(QuicTrace.TraceKind.ReadResume, _session.LocalEndPoint.Port, 0);
#endif
            if (QuicPathCounters.Enabled)
            {
                QuicPathCounters.ReaderResume();
            }
        }
    }

    /// <summary>Writes bytes on this stream.</summary>
    /// <param name="buffer">The bytes to send.</param>
    /// <param name="cancellationToken">A token that cancels the write.</param>
    /// <returns>A task that completes when the datagram has been sent.</returns>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
        _writesCompleted = true;
        _session.Finish((ulong)Id);
        await _session.FlushAsync().ConfigureAwait(false);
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
        ReadWait? first;
        List<ReadWait>? more;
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
        // Each wait completes with its continuation on the pool, so the reader's code never runs on the thread that called Notify.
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

    // Parks a reader for the next Notify. Returns null, with nothing parked, when a Notify already came after the reader read the generation.
    private ReadWait? Park(int generation, CancellationToken cancellationToken)
    {
        ReadWait wait = Interlocked.Exchange(ref _spare, null) ?? new ReadWait(this);
        wait.Token = cancellationToken;
        lock (_readGate)
        {
            if (generation != _generation)
            {
                Interlocked.CompareExchange(ref _spare, wait, null);
                return null;
            }

            if (_parked is null)
            {
                _parked = wait;
            }
            else
            {
                (_parkedMore ??= new List<ReadWait>(1)).Add(wait);
            }
        }

        return wait;
    }

    private void CancelWait(ReadWait wait)
    {
        bool removed;
        lock (_readGate)
        {
            if (ReferenceEquals(_parked, wait))
            {
                _parked = null;
                removed = true;
            }
            else
            {
                removed = _parkedMore is not null && _parkedMore.Remove(wait);
            }
        }

        // A wait that a Notify already took is completed by that Notify, and the cancel finds nothing to remove.
        if (removed)
        {
            wait.Fail(new OperationCanceledException(wait.Token));
        }
    }

    // One reader's wait. The source is reset and reused for the next wait of this stream, so a reader that has to park builds no task
    // source and no task. Continuations run on the pool, as the task source this replaces did.
    private sealed class ReadWait : IValueTaskSource<bool>
    {
        private readonly ManagedQuicStream _owner;

        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };

        internal ReadWait(ManagedQuicStream owner)
        {
            _owner = owner;
        }

        internal CancellationToken Token { get; set; }

        internal short Version => _core.Version;

        internal void Wake() => _core.SetResult(true);

        internal void Fail(Exception exception) => _core.SetException(exception);

        internal void Cancel() => _owner.CancelWait(this);

        internal void Reset() => _core.Reset();

        bool IValueTaskSource<bool>.GetResult(short token) => _core.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}
