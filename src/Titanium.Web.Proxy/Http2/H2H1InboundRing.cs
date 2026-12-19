using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Framed slab queue between the HTTP/2 connection read loop and the HTTP/1 origin request pump.
/// </summary>
/// <remarks>
///     <para>
///         The read loop is the only producer. It stores each inbound <c>DATA</c> payload once, with the
///         HTTP/1.1 chunk-size prefix and trailing CRLF stamped directly in front of and behind that payload
///         inside a pooled slab, and the pump is the only consumer, writing the already-framed bytes straight
///         to the origin transport. A streamed request body therefore costs a single copy (frame intake →
///         slab) instead of two (intake → rented chunk, then chunk → chunk-framing scratch), and the
///         per-frame <see cref="System.Threading.Channels.Channel{T}" /> hand-off between the two tasks is
///         gone.
///     </para>
///     <para>
///         Segments are appended sequentially and each one returns to <see cref="ArrayPool{T}.Shared" /> as
///         soon as every record it holds has been written out, so live memory tracks the window in flight
///         rather than the whole upload. A record never spans two segments, so a batch handed to
///         <c>Stream.WriteAsync</c> is always a contiguous run and never needs copying.
///     </para>
///     <para>
///         The read loop must never block on the origin: an append that would exceed
///         <see cref="MaxUnreadBytes" /> is refused rather than awaited. That ceiling is far above any window
///         a conforming peer can open, because receive credit is returned only once the origin has the bytes.
///     </para>
/// </remarks>
internal sealed class H2H1InboundRing
{
    /// <summary>
    ///     Segment size: exactly the shared pool's 64 KiB small-object bucket, so <see cref="ArrayPool{T}.Shared" />
    ///     hands back a small-object-heap buffer instead of a 128 KiB large-object one. A record never spans two
    ///     segments, so an append larger than the free tail is split across chunk records instead.
    /// </summary>
    internal const int SegmentBytes = 64 * 1024;

    /// <summary>Most payload bytes one chunk record can carry (segment minus its own framing headroom).</summary>
    internal const int MaxRecordPayload = SegmentBytes - 32;

    /// <summary>
    ///     Largest amount of framed body bytes the queue will hold before refusing an append. The read loop
    ///     never blocks on the origin, so this is the guard that keeps a peer that ignores withheld stream
    ///     credit from growing the queue without bound. A conforming peer cannot reach it: the per-stream
    ///     window advertised to the client is 768 KiB, far below this ceiling.
    /// </summary>
    internal const int MaxUnreadBytes = 4 * 1024 * 1024;

    private const int EndFlag = 1 << 30;

    /// <summary>
    ///     Record-ring capacity. Adjacent chunks inside one segment merge into a single record, so a segment
    ///     holds at most one merged run plus one terminal record. The segment count is in turn bounded by
    ///     <see cref="MaxUnreadBytes" />, and the extra slots cover a partially filled write target, so the
    ///     ring never has to grow during a relay.
    /// </summary>
    private const int RecordCapacity = (2 * (MaxUnreadBytes / SegmentBytes)) + 16;

    private static readonly byte[] Terminator = "0\r\n\r\n"u8.ToArray();
    private static readonly byte[] CrLf = "\r\n"u8.ToArray();

    private readonly bool _chunked;
    private readonly Lock gate = new();

    internal H2H1InboundRing(bool chunked = true)
    {
        _chunked = chunked;
    }

    /// <summary>Retained segments oldest first. The last one is the write target.</summary>
    private readonly List<Segment> segments = new();

    private readonly Record[] records = new Record[RecordCapacity];
    private int recordHead;
    private int recordTail;
    private int takenRecords;

    private int writeOffset;
    private int unreadBytes;
    private long unreadPayload;
    private long appendedPayload;

    private TaskCompletionSource<bool>? signal;
    private bool completed;
    private bool cancelled;
    private bool released;

    /// <summary>Payload bytes appended so far, excluding HTTP/1.1 chunk framing.</summary>
    internal long AppendedPayload => Interlocked.Read(ref appendedPayload);

    /// <summary>True once the producer appended the terminal chunk, or the body completed/was cancelled.</summary>
    internal bool IsCompleted
    {
        get
        {
            lock (gate)
                return completed;
        }
    }

    /// <summary>Framed bytes still queued, including chunk prefixes and CRLFs.</summary>
    internal int QueuedBytes
    {
        get
        {
            lock (gate)
                return unreadBytes;
        }
    }

    /// <summary>Payload bytes still queued.</summary>
    internal long QueuedPayload
    {
        get
        {
            lock (gate)
                return unreadPayload;
        }
    }

    /// <summary>Segments currently rented from the pool (diagnostics and tests).</summary>
    internal int RentedSegments
    {
        get
        {
            lock (gate)
                return segments.Count;
        }
    }

    /// <summary>
    ///     Stores <paramref name="payload" /> as HTTP/1.1 chunk records, then the terminal chunk when
    ///     <paramref name="endStream" /> is set. An empty payload contributes no chunk of its own, matching the
    ///     HTTP/1.1 rule that an empty DATA frame adds no body bytes. A payload larger than one segment's tail
    ///     becomes several chunk records, so no record ever spans two segments.
    /// </summary>
    /// <returns>
    ///     <see langword="false" /> when the body is already completed/cancelled/released, or when the append
    ///     would exceed <see cref="MaxUnreadBytes" />. Callers treat that as a request-body protocol error.
    /// </returns>
    internal bool TryAppend(ReadOnlySpan<byte> payload, bool endStream)
    {
        if (!_chunked)
            return TryAppendRaw(payload, endStream);

        var slices = payload.Length == 0 ? 0 : (payload.Length + MaxRecordPayload - 1) / MaxRecordPayload;
        var chunkOverhead = 0;
        if (payload.Length > 0)
        {
            // Worst case framing: 10-byte size line (8 hex digits + CRLF) plus a trailing CRLF per record.
            chunkOverhead = (12 * slices);
        }

        var framed = payload.Length + chunkOverhead + (endStream ? Terminator.Length : 0);

        lock (gate)
        {
            if (completed || cancelled || released)
                return false;
            if (framed == 0)
                return true;
            if (unreadBytes + framed > MaxUnreadBytes)
                return false;
            // Live records are bounded by the retained segment count (adjacent chunks in one segment merge),
            // so this only trips when the ring is already at its byte ceiling.
            if (RecordCountLocked() + slices + (endStream ? 1 : 0) > RecordCapacity)
                return false;

            Span<byte> prefix = stackalloc byte[10];
            var remaining = payload;
            while (!remaining.IsEmpty)
            {
                var take = Math.Min(remaining.Length, MaxRecordPayload);
                var slice = remaining.Slice(0, take);
                if (!Utf8Formatter.TryFormat(slice.Length, prefix, out var prefixLength, new StandardFormat('x')))
                    return false;
                prefix[prefixLength++] = (byte)'\r';
                prefix[prefixLength++] = (byte)'\n';

                var recordLength = prefixLength + slice.Length + CrLf.Length;
                if (TailRoomLocked() < recordLength)
                    StartSegmentLocked();

                var segment = WriteSegmentLocked();
                var start = writeOffset;
                WriteLocked(prefix.Slice(0, prefixLength));
                WriteLocked(slice);
                WriteLocked(CrLf);
                PushRecordLocked(segment, start, writeOffset - start, slice.Length, endStream: false);
                unreadPayload += slice.Length;
                appendedPayload += slice.Length;
                remaining = remaining.Slice(take);
            }

            if (endStream)
            {
                if (TailRoomLocked() < Terminator.Length)
                    StartSegmentLocked();

                var segment = WriteSegmentLocked();
                var start = writeOffset;
                WriteLocked(Terminator);
                PushRecordLocked(segment, start, Terminator.Length, 0, endStream: true);
                completed = true;
            }

            SignalLocked();
        }

        return true;
    }

    /// <summary>
    ///     Stores <paramref name="payload" /> as raw body bytes with no HTTP/1.1 chunk framing, for a
    ///     request that already declared its length. The pump stops at the declared length, so no
    ///     terminal record is needed.
    /// </summary>
    private bool TryAppendRaw(ReadOnlySpan<byte> payload, bool endStream)
    {
        var slices = payload.IsEmpty ? 0 : (payload.Length + MaxRecordPayload - 1) / MaxRecordPayload;
        lock (gate)
        {
            if (completed || cancelled || released)
                return false;
            if (payload.IsEmpty)
            {
                if (endStream)
                {
                    completed = true;
                    SignalLocked();
                }
                return true;
            }
            if (unreadBytes + payload.Length > MaxUnreadBytes)
                return false;
            if (RecordCountLocked() + slices > RecordCapacity)
                return false;

            var remaining = payload;
            while (!remaining.IsEmpty)
            {
                var take = Math.Min(remaining.Length, MaxRecordPayload);
                var slice = remaining.Slice(0, take);
                if (TailRoomLocked() < slice.Length)
                    StartSegmentLocked();

                var segment = WriteSegmentLocked();
                var start = writeOffset;
                WriteLocked(slice);
                PushRecordLocked(segment, start, slice.Length, slice.Length, endStream: false);
                unreadPayload += slice.Length;
                appendedPayload += slice.Length;
                remaining = remaining.Slice(take);
            }

            if (endStream)
                completed = true;
            SignalLocked();
        }

        return true;
    }

    /// <summary>
    ///     Returns the next run of complete records for the pump to write in one call. The run starts at the
    ///     reader's position and stays inside one segment, so it can be handed to <c>Stream.WriteAsync</c>
    ///     without copying. The caller must <see cref="Consume" /> the batch only after the write completed.
    /// </summary>
    internal bool TryTakeBatch(int maxBytes, out ReadOnlyMemory<byte> memory, out int payloadBytes, out bool ended)
    {
        memory = default;
        payloadBytes = 0;
        ended = false;

        lock (gate)
        {
            if (recordHead == recordTail)
                return false;

            var head = records[recordHead];
            var taken = 0;
            var payload = 0;
            var takenCount = 0;
            var index = recordHead;
            var count = RecordCountLocked();
            for (var i = 0; i < count; i++)
            {
                var record = records[index];
                if (!ReferenceEquals(record.Segment, head.Segment))
                    break;
                if (taken > 0 && taken + record.Framed > maxBytes)
                    break;

                taken += record.Framed;
                payload += record.Payload;
                takenCount++;
                index = NextRecord(index);
                if ((record.End & EndFlag) != 0)
                {
                    ended = true;
                    break;
                }
            }

            takenRecords = takenCount;
            memory = head.Segment.Buffer.AsMemory(head.Offset, taken);
            payloadBytes = payload;
        }

        return true;
    }

    /// <summary>Releases a batch previously returned by <see cref="TryTakeBatch" />.</summary>
    internal void Consume(int framedBytes, int payloadBytes)
    {
        if (framedBytes <= 0)
            return;

        lock (gate)
        {
            var remaining = framedBytes;
            while (remaining > 0 && recordHead != recordTail)
            {
                var record = records[recordHead];
                remaining -= record.Framed;
                unreadBytes -= record.Framed;
                unreadPayload -= record.Payload;
                records[recordHead] = default;
                recordHead = NextRecord(recordHead);
                if (takenRecords > 0)
                    takenRecords--;
                if (--record.Segment.Outstanding == 0)
                    RetireSegmentLocked(record.Segment);
            }
        }
    }

    /// <summary>
    ///     Releases the batch previously returned by <see cref="TryTakeBatch" /> and, under the same lock,
    ///     takes the next run of complete records. Merging the two avoids a second lock acquisition on the
    ///     steady-state pump path, where the H2 read loop is appending DATA frames under the same lock.
    /// </summary>
    internal bool ConsumeAndTakeBatch(int consumedFramedBytes, int maxBytes, out ReadOnlyMemory<byte> memory,
        out int payloadBytes, out bool ended)
    {
        memory = default;
        payloadBytes = 0;
        ended = false;

        lock (gate)
        {
            // Release the just-written batch.
            var remaining = consumedFramedBytes;
            while (remaining > 0 && recordHead != recordTail)
            {
                var record = records[recordHead];
                remaining -= record.Framed;
                unreadBytes -= record.Framed;
                unreadPayload -= record.Payload;
                records[recordHead] = default;
                recordHead = NextRecord(recordHead);
                if (takenRecords > 0)
                    takenRecords--;
                if (--record.Segment.Outstanding == 0)
                    RetireSegmentLocked(record.Segment);
            }

            // Take the next batch.
            if (recordHead == recordTail)
                return false;

            var head = records[recordHead];
            var taken = 0;
            var payload = 0;
            var takenCount = 0;
            var index = recordHead;
            var count = RecordCountLocked();
            for (var i = 0; i < count; i++)
            {
                var record = records[index];
                if (!ReferenceEquals(record.Segment, head.Segment))
                    break;
                if (taken > 0 && taken + record.Framed > maxBytes)
                    break;

                taken += record.Framed;
                payload += record.Payload;
                takenCount++;
                index = NextRecord(index);
                if ((record.End & EndFlag) != 0)
                {
                    ended = true;
                    break;
                }
            }

            takenRecords = takenCount;
            memory = head.Segment.Buffer.AsMemory(head.Offset, taken);
            payloadBytes = payload;
        }

        return true;
    }

    /// <summary>Marks the body complete without an explicit terminal chunk (teardown, or the origin stopped reading).</summary>
    internal void Complete()
    {
        lock (gate)
        {
            completed = true;
            SignalLocked();
        }
    }

    /// <summary>
    ///     Faults the queue: no further appends are accepted. A blocked consumer is woken normally rather than
    ///     cancelled — the pump's own cancellation token is what stops an in-flight write, and a cancelled
    ///     wake-up here would surface as a spurious reset instead of a clean stop.
    /// </summary>
    internal void Cancel()
    {
        lock (gate)
        {
            cancelled = true;
            completed = true;
            SignalLocked();
        }
    }

    /// <summary>Waits until a batch is available, or until the body completed/was cancelled.</summary>
    internal ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        Task task;
        lock (gate)
        {
            if (recordHead != recordTail || completed)
                return default;
            signal ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            task = signal.Task;
        }

        return new ValueTask(task.WaitAsync(cancellationToken));
    }

    /// <summary>Returns every remaining segment. Safe to call more than once.</summary>
    internal void Release()
    {
        lock (gate)
        {
            if (released)
                return;
            released = true;
            completed = true;
            SignalLocked();

            for (var i = 0; i < segments.Count; i++)
            {
                var buffer = segments[i].Buffer;
                if (buffer == null)
                    continue;
                segments[i].Buffer = null;
                ArrayPool<byte>.Shared.Return(buffer);
            }

            segments.Clear();
            Array.Clear(records, 0, records.Length);
            recordHead = 0;
            recordTail = 0;
            writeOffset = 0;
            unreadBytes = 0;
            unreadPayload = 0;
        }
    }

    /// <summary>One pooled slab plus the number of queued records still pointing into it.</summary>
    private sealed class Segment
    {
        public Segment(byte[] buffer) => Buffer = buffer;

        public byte[]? Buffer { get; set; }

        public int Outstanding { get; set; }
    }

    private readonly struct Record
    {
        public Record(Segment segment, int offset, int framed, int payload, bool end)
        {
            Segment = segment;
            Offset = offset;
            Framed = framed;
            Payload = payload;
            End = end ? EndFlag : 0;
        }

        public Segment Segment { get; }

        public int Offset { get; }

        public int Framed { get; }

        public int Payload { get; }

        public int End { get; }
    }

    private int RecordCountLocked()
    {
        var count = recordTail - recordHead;
        if (count < 0)
            count += records.Length;
        return count;
    }

    private int NextRecord(int index)
    {
        var next = index + 1;
        return next == records.Length ? 0 : next;
    }

    private void PushRecordLocked(Segment segment, int offset, int framed, int payload, bool endStream)
    {
        // Adjacent non-terminal records in the same segment merge into one run. The wire bytes are identical
        // either way (the pump writes a contiguous run), payload accounting simply sums, and it keeps the record
        // ring bounded by the number of segments rather than by however many tiny DATA frames a peer sends.
        if (!endStream && RecordCountLocked() > 0)
        {
            var lastIndex = recordTail == 0 ? records.Length - 1 : recordTail - 1;
            var last = records[lastIndex];
            var lastInFlight = takenRecords > 0 && RecordCountLocked() <= takenRecords;
            if (!lastInFlight && last.End == 0 && ReferenceEquals(last.Segment, segment)
                && last.Offset + last.Framed == offset)
            {
                records[lastIndex] = new Record(segment, last.Offset, last.Framed + framed, last.Payload + payload,
                    end: false);
                unreadBytes += framed;
                return;
            }
        }

        records[recordTail] = new Record(segment, offset, framed, payload, endStream);
        recordTail = NextRecord(recordTail);
        unreadBytes += framed;
        segment.Outstanding++;
    }

    private int TailRoomLocked() =>
        segments.Count == 0 ? 0 : SegmentBytes - writeOffset;

    private Segment WriteSegmentLocked() => segments[segments.Count - 1];

    private void StartSegmentLocked()
    {
        // Reuse the tail when nothing is queued in it: an append that did not fit keeps the same slab.
        if (segments.Count > 0 && segments[segments.Count - 1].Outstanding == 0)
        {
            writeOffset = 0;
            return;
        }

        segments.Add(new Segment(ArrayPool<byte>.Shared.Rent(SegmentBytes)));
        writeOffset = 0;
    }

    private void RetireSegmentLocked(Segment segment)
    {
        var index = segments.IndexOf(segment);
        if (index < 0)
            return;

        // The write segment keeps its slab: the next append still writes into its tail.
        if (index == segments.Count - 1)
            return;

        var buffer = segment.Buffer;
        segment.Buffer = null;
        if (buffer != null)
            ArrayPool<byte>.Shared.Return(buffer);

        // Drop every retired segment from the front so a long upload keeps no dead entries.
        var drop = 0;
        while (drop < segments.Count - 1 && segments[drop].Buffer == null)
            drop++;
        if (drop > 0)
            segments.RemoveRange(0, drop);
    }

    private void WriteLocked(ReadOnlySpan<byte> data)
    {
        var segment = WriteSegmentLocked();
        data.CopyTo(segment.Buffer.AsSpan(writeOffset, data.Length));
        writeOffset += data.Length;
    }

    private void SignalLocked()
    {
        var pending = signal;
        signal = null;
        pending?.TrySetResult(true);
    }
}
