using System;

namespace Titanium.Quic;

/// <summary>
/// One contiguous plaintext slice of a packet: a header span over the frame buffer, or a payload span that references a
/// source block without copying it. A payload span keeps its source block alive through the block's reference count until
/// the owning <see cref="QuicPlaintextSpans"/> is released.
/// </summary>
internal readonly struct QuicPlaintextSpan
{
    internal QuicPlaintextSpan(byte[] array, int offset, int length, QuicSendBuffer? source, long sourceOffset)
    {
        Array = array;
        Offset = offset;
        Length = length;
        Source = source;
        SourceOffset = sourceOffset;
    }

    /// <summary>Owning array: the header buffer, or a source block's pooled array for a payload span.</summary>
    internal readonly byte[] Array;

    internal readonly int Offset;

    internal readonly int Length;

    /// <summary>Non-null when this span is a payload view into a source block.</summary>
    internal readonly QuicSendBuffer? Source;

    /// <summary>Absolute stream offset of the first byte, for source spans only.</summary>
    internal readonly long SourceOffset;

    internal ReadOnlySpan<byte> AsSpan() => Array.AsSpan(Offset, Length);
}

/// <summary>
/// The plaintext of one packet as a list of spans: a header span over the frame buffer plus zero or more payload spans that
/// reference source blocks. The hot path still copies today; this list is the data model the streaming GCM path will seal
/// from directly, and it is only assembled contiguously on loss.
/// </summary>
internal sealed class QuicPlaintextSpans
{
    private QuicPlaintextSpan[] _spans = new QuicPlaintextSpan[4];

    internal int Count;

    internal int TotalLength;

    /// <summary>The frame buffer the header span views, rented from <see cref="QuicBufferCache"/>.</summary>
    internal byte[]? HeaderBuffer;

    /// <summary>True when <see cref="HeaderBuffer"/> was rented from the buffer cache and must be returned on release. A retransmission copy of an Initial or Handshake payload is an exact array and is only zeroed, never returned.</summary>
    internal bool Pooled;

    internal void AddHeader(byte[] array, int offset, int length)
    {
        HeaderBuffer = array;
        Pooled = true;
        Add(new QuicPlaintextSpan(array, offset, length, null, 0));
    }

    /// <summary>Wraps an already-copied contiguous payload as a single-span list, for the non-STREAM send path.</summary>
    internal static QuicPlaintextSpans FromCopy(byte[] copy, int length, bool pooled)
    {
        var spans = new QuicPlaintextSpans { HeaderBuffer = copy, Pooled = pooled };
        spans.Add(new QuicPlaintextSpan(copy, 0, length, null, 0));
        return spans;
    }

    internal void AddPayload(QuicSendBuffer source, long offset, int length)
    {
        (byte[] array, int blockOffset) = source.PayloadSpan(offset);
        Add(new QuicPlaintextSpan(array, blockOffset, length, source, offset));
        source.Retain(offset, length);
    }

    internal ReadOnlySpan<QuicPlaintextSpan> Spans => _spans.AsSpan(0, Count);

    /// <summary>
    /// Drops every payload reference and returns the header buffer (zeroed) to the slab exactly once. A second call is a
    /// no-op, so a span list can be released defensively.
    /// </summary>
    internal void Release(QuicBufferCache buffers)
    {
        for (int i = 0; i < Count; i++)
        {
            QuicPlaintextSpan span = _spans[i];
            QuicSendBuffer? source = span.Source;
            if (source is not null)
            {
                source.Release(span.SourceOffset, span.Length);
            }
        }

        byte[]? header = HeaderBuffer;
        if (header is not null)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(header.AsSpan());
            if (Pooled)
            {
                buffers.Return(header);
            }

            HeaderBuffer = null;
        }

        Count = 0;
        TotalLength = 0;
        Pooled = false;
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