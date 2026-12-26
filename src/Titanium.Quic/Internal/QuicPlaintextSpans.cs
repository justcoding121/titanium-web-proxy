using System;

namespace Titanium.Quic;

/// <summary>
/// One contiguous plaintext slice of a packet: a header span over the frame buffer, or a payload span that references a
/// source block without copying it. A payload span keeps its source block alive through the block's reference count until
/// the owning <see cref="QuicPlaintextSpans"/> is released.
/// </summary>
internal readonly struct QuicPlaintextSpan
{
    internal QuicPlaintextSpan(byte[] array, int offset, int length, QuicSendBuffer? source, long sourceOffset, QuicSendBuffer.Block? owner)
    {
        Array = array;
        Offset = offset;
        Length = length;
        Source = source;
        SourceOffset = sourceOffset;
        Owner = owner;
    }

    /// <summary>Owning array: the header buffer, or a source block's pooled array for a payload span.</summary>
    internal readonly byte[] Array;

    internal readonly int Offset;

    internal readonly int Length;

    /// <summary>Non-null when this span is a payload view into a source block.</summary>
    internal readonly QuicSendBuffer? Source;

    /// <summary>Absolute stream offset of the first byte, for source spans only.</summary>
    internal readonly long SourceOffset;

    /// <summary>The source block retained for this span, so release decrements it without a search.</summary>
    internal readonly QuicSendBuffer.Block? Owner;

    internal ReadOnlySpan<byte> AsSpan() => Array.AsSpan(Offset, Length);
}

/// <summary>
/// The plaintext of one packet as a list of spans: a header span over the frame buffer plus zero or more payload spans that
/// reference source blocks. The hot path still copies today; this list is the data model the streaming GCM path will seal
/// from directly, and it is only assembled contiguously on loss.
/// </summary>
internal sealed class QuicPlaintextSpans
{
    private const int InitialSpanCapacity = 8;

    private QuicPlaintextSpan[] _spans = new QuicPlaintextSpan[InitialSpanCapacity];

    private bool _inPool;

    /// <summary>Highest header-buffer byte written by AddHeader or FromCopy; Release zeroes only this prefix.</summary>
    private int _headerWritten;

    internal int Count;

    internal int TotalLength;

    /// <summary>The frame buffer the header span views, rented from <see cref="QuicBufferCache"/>.</summary>
    internal byte[]? HeaderBuffer;

    /// <summary>True when <see cref="HeaderBuffer"/> was rented from the buffer cache and must be returned on release. An oversized payload copy is an exact array and is only zeroed, never returned.</summary>
    internal bool Pooled;

    /// <summary>Current span-array capacity, for a test that asserts the common path does not resize.</summary>
    internal int Capacity => _spans.Length;

    internal void AddHeader(byte[] array, int offset, int length)
    {
        HeaderBuffer = array;
        Pooled = true;
        int end = offset + length;
        if (end > _headerWritten)
        {
            _headerWritten = end;
        }

        Add(new QuicPlaintextSpan(array, offset, length, null, 0, null));
    }

    /// <summary>Wraps an already-copied contiguous payload as a single-span list, for the non-STREAM send path.</summary>
    internal static QuicPlaintextSpans FromCopy(byte[] copy, int length, bool pooled)
    {
        var spans = new QuicPlaintextSpans { HeaderBuffer = copy, Pooled = pooled, _headerWritten = length };
        spans.Add(new QuicPlaintextSpan(copy, 0, length, null, 0, null));
        return spans;
    }

    /// <summary>Wraps an already-copied contiguous payload, renting the span list from the connection's pool.</summary>
    internal static QuicPlaintextSpans FromCopy(QuicBufferCache buffers, byte[] copy, int length, bool pooled)
    {
        QuicPlaintextSpans spans = buffers.RentSpans();
        spans.HeaderBuffer = copy;
        spans.Pooled = pooled;
        spans._headerWritten = length;
        spans.Add(new QuicPlaintextSpan(copy, 0, length, null, 0, null));
        return spans;
    }

    /// <summary>Resets a pooled instance for its next owner.</summary>
    internal void ResetForRent()
    {
        _inPool = false;
        Count = 0;
        TotalLength = 0;
        HeaderBuffer = null;
        Pooled = false;
        _headerWritten = 0;
    }

    internal void AddPayload(QuicSendBuffer source, long offset, int length)
    {
        (byte[] array, int blockOffset, QuicSendBuffer.Block owner) = source.RetainPayload(offset, length);
        Add(new QuicPlaintextSpan(array, blockOffset, length, source, offset, owner));
    }

    internal ReadOnlySpan<QuicPlaintextSpan> Spans => _spans.AsSpan(0, Count);

    /// <summary>
    /// Drops every payload reference and returns the header buffer (zeroed) to the slab exactly once, then returns the
    /// span list itself to the connection's pool. A second call is a no-op, so a span list can be released defensively.
    /// </summary>
    internal void Release(QuicBufferCache buffers)
    {
        if (_inPool)
        {
            return;
        }

        QuicPlaintextSpan[] spans = _spans;
        int count = Count;
        for (int i = 0; i < count; i++)
        {
            QuicSendBuffer.Block? owner = spans[i].Owner;
            if (owner is not null)
            {
                spans[i].Source!.Release(owner);
            }

            spans[i] = default;
        }

        byte[]? header = HeaderBuffer;
        if (header is not null)
        {
            int written = _headerWritten;
            if (written > header.Length)
            {
                written = header.Length;
            }

            // Bytes past the written prefix were never stored, so they stay zero and only this prefix is cleared.
            if (written > 0)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(header.AsSpan(0, written));
            }

            if (Pooled)
            {
                buffers.Return(header);
            }

            HeaderBuffer = null;
        }

        Count = 0;
        TotalLength = 0;
        Pooled = false;
        _headerWritten = 0;
        _inPool = true;
        buffers.ReturnSpans(this);
    }

    /// <summary>
    /// Copies every span into one contiguous buffer rented from <paramref name="buffers"/>. Only used on loss, where the
    /// retransmission path needs a single array. The caller returns the buffer and uses <see cref="TotalLength"/> as its
    /// readable length.
    /// </summary>
    internal byte[] Assemble(QuicBufferCache buffers)
    {
        byte[] result = buffers.Rent(TotalLength);
        int written = 0;
        for (int i = 0; i < Count; i++)
        {
            QuicPlaintextSpan span = _spans[i];
            span.AsSpan().CopyTo(result.AsSpan(written, span.Length));
            written += span.Length;
        }

        return result;
    }

    private void Add(QuicPlaintextSpan span)
    {
        if (Count == _spans.Length)
        {
            Array.Resize(ref _spans, _spans.Length * 2);
        }

        _spans[Count++] = span;
        TotalLength += span.Length;
    }
}