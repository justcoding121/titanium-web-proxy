using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Titanium.Http3;

/// <summary>
///     QPACK encoder (RFC 9204). Supports both static-table-only mode and dynamic-table mode.
///     When <see cref="QpackContext" /> is provided and not disabled, the encoder will attempt to
///     reference dynamic-table entries for repeated headers; otherwise all blocks use static-table
///     references or literals. The 2-byte prefix (Required Insert Count + Base) is computed per
///     RFC 9204 §4.5.1 and emitted at the front of every HEADERS block.
/// </summary>
internal static class QpackEncoder
{
    [ThreadStatic]
    private static MemoryStream? reusableBuffer;

    /// <summary>
    ///     Encodes a list of header fields into a QPACK header block using static-table-only mode.
    ///     Equivalent to calling <see cref="Encode(IEnumerable{ValueTuple{string,string}},QpackContext?)" />
    ///     with a null context.
    /// </summary>
    public static byte[] Encode(IEnumerable<(string Name, string Value)> headers) =>
        Encode(headers, context: null);

    /// <summary>
    ///     Encodes a list of header fields into a QPACK header block.
    ///     When <paramref name="context" /> is non-null and the outbound table is not disabled, the
    ///     encoder will reference dynamic-table entries. The Required Insert Count prefix is encoded per
    ///     RFC 9204 §4.5.1.1.
    /// </summary>
    public static byte[] Encode(IEnumerable<(string Name, string Value)> headers, QpackContext? context) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        var body = reusableBuffer ??= new MemoryStream();
        body.SetLength(0);
        var outboundTable = context != null && !context.OutboundTableDisabled && context.MaxTableCapacityFromPeer > 0
            ? context.OutboundEncoderTable
            : null;

        ulong maxRequiredInsertCount = 0;

        foreach (var (name, value) in headers)
            EncodeOne(body, outboundTable, ref maxRequiredInsertCount, name, value);

        return FinishBlock(body, maxRequiredInsertCount, outboundTable, context);
    }

    /// <summary>Reuses the thread-local block buffer. The caller fills it and passes it to <see cref="FinishBlock"/>.</summary>
    internal static MemoryStream RentBuffer()
    {
        var body = reusableBuffer ??= new MemoryStream();
        body.SetLength(0);
        return body;
    }

    /// <summary>The outbound dynamic table when the peer advertised a capacity and the table is enabled.</summary>
    internal static QpackDynamicTable? SelectOutboundTable(QpackContext? context) =>
        context != null && !context.OutboundTableDisabled && context.MaxTableCapacityFromPeer > 0
            ? context.OutboundEncoderTable
            : null;

    /// <summary>
    ///     Initial capacity of the thread-static response block buffer. 512 bytes holds the status plus a typical response
    ///     header set, so the buffer the builder reuses across every response is not grown twice per request: a 128-byte
    ///     start reallocated on the first real response and again on the next one that carried more headers.
    /// </summary>
    internal const int ResponseBlockInitialBytes = 512;

    /// <summary>
    ///     Incremental QPACK response builder for the H3→H1 one-pass header parse.
    ///     Thread-local rent (like <c>HeaderBuilder</c>): TLS slot is empty while rented, so awaits
    ///     on the same thread allocate a fresh builder rather than sharing the active one.
    /// </summary>
    internal sealed class ResponseBlockBuilder : IDisposable
    {
        [ThreadStatic]
        private static ResponseBlockBuilder? cached;

        private readonly MemoryStream body = new(ResponseBlockInitialBytes);
        private QpackDynamicTable? outboundTable;
        private QpackContext? context;
        private ulong maxRequiredInsertCount;
        private bool returned;

        private ResponseBlockBuilder()
        {
        }

        internal static ResponseBlockBuilder Rent(int statusCode, QpackContext? context)
        {
            var builder = cached;
            if (builder != null)
            {
                cached = null;
                builder.Reset(statusCode, context);
                return builder;
            }

            builder = new ResponseBlockBuilder();
            builder.Reset(statusCode, context);
            return builder;
        }

        private void Reset(int statusCode, QpackContext? ctx)
        {
            returned = false;
            context = ctx;
            outboundTable = ctx != null && !ctx.OutboundTableDisabled && ctx.MaxTableCapacityFromPeer > 0
                ? ctx.OutboundEncoderTable
                : null;
            maxRequiredInsertCount = 0;
            body.SetLength(0);
            EncodeOne(body, outboundTable, ref maxRequiredInsertCount, ":status",
                StatusCodeToString(statusCode));
        }

        internal void AddHeader(string lowerName, string value) =>
            EncodeOne(body, outboundTable, ref maxRequiredInsertCount, lowerName, value);

        /// <summary>Encode a header value from the H1 window without Latin-1 string round-trip.</summary>
        internal void AddHeader(string lowerName, ReadOnlySpan<byte> value) =>
            EncodeOne(body, outboundTable, ref maxRequiredInsertCount, lowerName, value);

        /// <summary>Encode a static response header name and value straight from wire spans.</summary>
        internal void AddHeader(ReadOnlySpan<byte> lowerName, ReadOnlySpan<byte> value) =>
            EncodeOne(body, outboundTable, ref maxRequiredInsertCount, lowerName, value);

        /// <summary>Encode a static response header name from a wire span with a patched string value.</summary>
        internal void AddHeader(ReadOnlySpan<byte> lowerName, string value) =>
            EncodeOne(body, outboundTable, ref maxRequiredInsertCount, lowerName, value);

        internal byte[] Finish()
        {
            ObjectDisposedException.ThrowIf(returned, nameof(ResponseBlockBuilder));
            return FinishBlock(body, maxRequiredInsertCount, outboundTable, context);
        }

        internal PooledBlock FinishPooled()
        {
            ObjectDisposedException.ThrowIf(returned, nameof(ResponseBlockBuilder));
            return FinishBlockPooled(body, maxRequiredInsertCount, outboundTable, context);
        }

        public void Dispose() => Return(this);

        internal static void Return(ResponseBlockBuilder builder)
        {
            if (builder.returned)
                return;
            builder.returned = true;
            builder.outboundTable = null;
            builder.context = null;
            builder.maxRequiredInsertCount = 0;
            builder.body.SetLength(0);
            if (cached == null)
                cached = builder;
        }
    }

    internal static ResponseBlockBuilder RentResponseBlockBuilder(int statusCode, QpackContext? context) =>
        ResponseBlockBuilder.Rent(statusCode, context);

    /// <summary>
    ///     Appends one literal header to an existing static-table QPACK block (append-only MITM patch).
    ///     Caller must ensure <paramref name="block"/> used no dynamic-table inserts (RIC prefix 0x00 0x00).
    /// </summary>
    internal static byte[] AppendLiteralHeader(byte[] block, string lowerName, string value)
    {
        if (block.Length < 2)
            throw new ArgumentException("QPACK block too short.", nameof(block));

        var body = reusableBuffer ??= new MemoryStream();
        body.SetLength(0);
        body.Write(block, 2, block.Length - 2);

        var nameOnlyStaticIndex = QpackStaticTable.FindName(lowerName);
        if (nameOnlyStaticIndex >= 0)
            WriteLiteralWithStaticNameRef(body, (ulong)nameOnlyStaticIndex, value);
        else
            WriteLiteralNewName(body, lowerName, value);

        return FinishBlock(body, 0, null, null);
    }

    internal static string StatusCodeToString(int statusCode) => statusCode switch
    {
        200 => "200",
        204 => "204",
        301 => "301",
        302 => "302",
        304 => "304",
        400 => "400",
        404 => "404",
        500 => "500",
        502 => "502",
        503 => "503",
        _ => statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };

    internal static void EncodeOne(MemoryStream body, QpackDynamicTable? outboundTable,
        ref ulong maxRequiredInsertCount, string lowerName, string value)
    {
        var exact = QpackStaticTable.FindExact(lowerName, value);
        if (exact >= 0)
        {
            WriteIndexed(body, (ulong)exact);
            return;
        }

        var nameOnlyStaticIndex = QpackStaticTable.FindName(lowerName);

        if (outboundTable != null && outboundTable.TryFind(lowerName, value, out ulong dynAbsIdx, out bool dynExact))
        {
            if (dynExact)
            {
                WriteDynamicIndexed(body, dynAbsIdx);
                maxRequiredInsertCount = Math.Max(maxRequiredInsertCount, dynAbsIdx + 1);
            }
            else
            {
                WriteLiteralWithDynamicNameRef(body, dynAbsIdx, value);
                maxRequiredInsertCount = Math.Max(maxRequiredInsertCount, dynAbsIdx + 1);
            }

            return;
        }

        if (nameOnlyStaticIndex >= 0)
        {
            WriteLiteralWithStaticNameRef(body, (ulong)nameOnlyStaticIndex, value);
            return;
        }

        WriteLiteralNewName(body, lowerName, value);
    }

    /// <summary>
    ///     Span value path: name-only static / literal encode (skips FindExact string alloc).
    ///     Fine for reverse tiny-GET where values are almost never static-exact hits.
    /// </summary>
    internal static void EncodeOne(MemoryStream body, QpackDynamicTable? outboundTable,
        ref ulong maxRequiredInsertCount, string lowerName, ReadOnlySpan<byte> value)
    {
        _ = outboundTable;
        _ = maxRequiredInsertCount;
        var nameOnlyStaticIndex = QpackStaticTable.FindName(lowerName);
        if (nameOnlyStaticIndex >= 0)
        {
            WriteLiteralWithStaticNameRef(body, (ulong)nameOnlyStaticIndex, value);
            return;
        }

        WriteLiteralNewName(body, lowerName, value);
    }

    /// <summary>
    ///     Span name + span value path: avoids per-header ASCII string allocations from the wire window.
    /// </summary>
    internal static void EncodeOne(MemoryStream body, QpackDynamicTable? outboundTable,
        ref ulong maxRequiredInsertCount, ReadOnlySpan<byte> lowerName, ReadOnlySpan<byte> value)
    {
        _ = outboundTable;
        _ = maxRequiredInsertCount;
        var nameOnlyStaticIndex = QpackStaticTable.FindName(lowerName);
        if (nameOnlyStaticIndex >= 0)
        {
            WriteLiteralWithStaticNameRef(body, (ulong)nameOnlyStaticIndex, value);
            return;
        }

        WriteLiteralNewName(body, lowerName, value);
    }

    /// <summary>Span name + patched string value path.</summary>
    internal static void EncodeOne(MemoryStream body, QpackDynamicTable? outboundTable,
        ref ulong maxRequiredInsertCount, ReadOnlySpan<byte> lowerName, string value)
    {
        _ = outboundTable;
        _ = maxRequiredInsertCount;
        var nameOnlyStaticIndex = QpackStaticTable.FindName(lowerName);
        if (nameOnlyStaticIndex >= 0)
        {
            WriteLiteralWithStaticNameRef(body, (ulong)nameOnlyStaticIndex, value);
            return;
        }

        WriteLiteralNewName(body, lowerName, value);
    }

    internal static byte[] FinishBlock(MemoryStream body, ulong maxRequiredInsertCount,
        QpackDynamicTable? outboundTable, QpackContext? context)
    {
        byte ricByte, sByte;
        if (maxRequiredInsertCount == 0 || outboundTable == null)
        {
            ricByte = 0x00;
            sByte = 0x00;
        }
        else
        {
            // Encode RIC on the wire. Pair with S=1, DeltaBase = RIC−1 so Base = 0.
            // WriteDynamicIndexed / WriteLiteralWithDynamicNameRef emit post-base instructions
            // whose wire index is the absolute dynamic-table index; with Base=0 those resolve
            // as abs = Base + wireIndex = absoluteIndex (RFC 9204 §4.5.3 / §4.5.5).
            var encodedRic = EncodeRequiredInsertCount(maxRequiredInsertCount, context!.MaxTableCapacityFromPeer);
            ricByte = (byte)(encodedRic & 0xFF);
            var deltaBase = maxRequiredInsertCount - 1;
            sByte = (byte)(0x80 | (deltaBase & 0x7F));
        }

        var result = new byte[2 + body.Length];
        WriteBlockPrefix(body, ricByte, sByte, result);
        return result;
    }

    internal readonly struct PooledBlock
    {
        internal PooledBlock(byte[] buffer, int length)
        {
            Buffer = buffer;
            Length = length;
        }

        internal byte[] Buffer { get; }

        internal int Length { get; }
    }

    /// <summary>Same bytes as <see cref="FinishBlock"/>, rented from the shared pool. The caller returns <see cref="PooledBlock.Buffer"/>.</summary>
    internal static PooledBlock FinishBlockPooled(MemoryStream body, ulong maxRequiredInsertCount,
        QpackDynamicTable? outboundTable, QpackContext? context)
    {
        byte ricByte, sByte;
        PrefixBytes(maxRequiredInsertCount, outboundTable, context, out ricByte, out sByte);
        int length = 2 + (int)body.Length;
        byte[] result = ArrayPool<byte>.Shared.Rent(length);
        WriteBlockPrefix(body, ricByte, sByte, result);
        return new PooledBlock(result, length);
    }

    private static void PrefixBytes(ulong maxRequiredInsertCount, QpackDynamicTable? outboundTable, QpackContext? context,
        out byte ricByte, out byte sByte)
    {
        if (maxRequiredInsertCount == 0 || outboundTable == null)
        {
            ricByte = 0x00;
            sByte = 0x00;
            return;
        }

        var encodedRic = EncodeRequiredInsertCount(maxRequiredInsertCount, context!.MaxTableCapacityFromPeer);
        ricByte = (byte)(encodedRic & 0xFF);
        var deltaBase = maxRequiredInsertCount - 1;
        sByte = (byte)(0x80 | (deltaBase & 0x7F));
    }

    private static void WriteBlockPrefix(MemoryStream body, byte ricByte, byte sByte, byte[] result)
    {
        result[0] = ricByte;
        result[1] = sByte;
        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(result.AsSpan(2));
    }

    /// <summary>
    ///     Encodes the Required Insert Count per RFC 9204 §4.5.1.1.
    ///     Encoded = (count % (2 * MaxEntries)) + 1, where MaxEntries = floor(MaxTableCapacity / 32).
    /// </summary>
    /// <summary>Set Dynamic Table Capacity instruction, pattern 01.</summary>
    internal static byte[] SetCapacityInstruction(uint capacity)
    {
        var body = new MemoryStream(8);
        WritePrefixedInt(body, 0x40, 6, capacity);
        return body.ToArray();
    }

    /// <summary>Insert With Literal Name instruction, pattern 001 and no Huffman coding.</summary>
    internal static byte[] InsertLiteralInstruction(string name, string value)
    {
        var body = new MemoryStream(name.Length + value.Length + 8);
        body.WriteByte(0x20);
        WriteStringLiteral(body, name);
        WriteStringLiteral(body, value);
        return body.ToArray();
    }

    internal static ulong EncodeRequiredInsertCount(ulong requiredInsertCount, uint maxTableCapacity)
    {
        var maxEntries = (ulong)(maxTableCapacity / 32);
        if (maxEntries == 0) maxEntries = 1;
        return (requiredInsertCount % (2 * maxEntries)) + 1;
    }

    // Indexed Header Field (static): 1 1 S=1 Index(6) — pattern 0xC0
    private static void WriteIndexed(MemoryStream buf, ulong index)
    {
        WritePrefixedInt(buf, 0xC0, 6, index);
    }

    // Indexed Header Field (dynamic, post-base): 0 0 0 1 Index(4) — pattern 0x10
    private static void WriteDynamicIndexed(MemoryStream buf, ulong absoluteIndex)
    {
        WritePrefixedInt(buf, 0x10, 4, absoluteIndex);
    }

    // Literal Header Field With Name Reference (static): 0 1 N=0 S=1 Index(4) — pattern 0x50
    private static void WriteLiteralWithStaticNameRef(MemoryStream buf, ulong nameIndex, string value)
    {
        WritePrefixedInt(buf, 0x50, 4, nameIndex);
        WriteStringLiteral(buf, value);
    }

    private static void WriteLiteralWithStaticNameRef(MemoryStream buf, ulong nameIndex, ReadOnlySpan<byte> value)
    {
        WritePrefixedInt(buf, 0x50, 4, nameIndex);
        WriteStringLiteral(buf, value);
    }

    // Literal Header Field With Name Reference (dynamic, post-base): 0 0 0 0 N=0 Index(3) — pattern 0x00
    private static void WriteLiteralWithDynamicNameRef(MemoryStream buf, ulong absoluteIndex, string value)
    {
        WritePrefixedInt(buf, 0x00, 3, absoluteIndex);
        WriteStringLiteral(buf, value);
    }

    // Literal Field Line With Literal Name (RFC 9204 §4.5.6):
    //   0 0 1 N H NameLen(3+) | Name | H ValueLen(7+) | Value
    // Name length occupies the 3-bit prefix of the first byte — it is NOT a separate string literal.
    private static void WriteLiteralNewName(MemoryStream buf, string name, string value)
    {
        var nameBytes = Encoding.Latin1.GetBytes(name);
        // pattern 0x20 => 001 N=0 H=0, then 3-bit-prefixed name length
        WritePrefixedInt(buf, 0x20, 3, (ulong)nameBytes.Length);
        buf.Write(nameBytes, 0, nameBytes.Length);
        WriteStringLiteral(buf, value);
    }

    private static void WriteLiteralNewName(MemoryStream buf, string name, ReadOnlySpan<byte> value)
    {
        var nameBytes = Encoding.Latin1.GetBytes(name);
        WritePrefixedInt(buf, 0x20, 3, (ulong)nameBytes.Length);
        buf.Write(nameBytes, 0, nameBytes.Length);
        WriteStringLiteral(buf, value);
    }

    private static void WriteLiteralNewName(MemoryStream buf, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        WritePrefixedInt(buf, 0x20, 3, (ulong)name.Length);
        buf.Write(name);
        WriteStringLiteral(buf, value);
    }

    private static void WriteLiteralNewName(MemoryStream buf, ReadOnlySpan<byte> name, string value)
    {
        WritePrefixedInt(buf, 0x20, 3, (ulong)name.Length);
        buf.Write(name);
        WriteStringLiteral(buf, value);
    }

    /// <summary>Writes an RFC 7541 §5.1 prefixed integer into the stream.</summary>
    private static void WritePrefixedInt(MemoryStream buf, byte patternByte, int prefixBits, ulong value)
    {
        var mask = (uint)((1 << prefixBits) - 1);
        if (value < mask)
        {
            buf.WriteByte((byte)(patternByte | (byte)value));
            return;
        }

        buf.WriteByte((byte)(patternByte | (byte)mask));
        value -= mask;
        while (value >= 0x80)
        {
            buf.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        buf.WriteByte((byte)value);
    }

    /// <summary>
    ///     Writes an RFC 7541 §5.2 string literal (length-prefixed, no Huffman encoding).
    ///     We always emit raw bytes (H=0) to keep the implementation simple.
    /// </summary>
    private static void WriteStringLiteral(MemoryStream buf, string s)
    {
        var bytes = Encoding.Latin1.GetBytes(s);
        WritePrefixedInt(buf, 0x00, 7, (ulong)bytes.Length);
        buf.Write(bytes, 0, bytes.Length);
    }

    private static void WriteStringLiteral(MemoryStream buf, ReadOnlySpan<byte> bytes)
    {
        WritePrefixedInt(buf, 0x00, 7, (ulong)bytes.Length);
        buf.Write(bytes);
    }
}
