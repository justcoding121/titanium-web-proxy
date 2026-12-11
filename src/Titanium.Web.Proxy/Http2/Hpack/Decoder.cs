/*
 * Copyright 2014 Twitter, Inc
 * This file is a derivative work modified by Ringo Leese
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System;
using System.IO;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Http2.Hpack;

internal class Decoder
{
    private const string DecompressionFailure = "decompression failure";
    private readonly DynamicTable dynamicTable;

    private readonly int maxHeaderSize;
    private int encoderMaxDynamicTableSize;

    private long headerSize;
    private bool huffmanEncoded;
    private int index;
    private HpackUtil.IndexType indexType;
    private int maxDynamicTableSize;
    private bool maxDynamicTableSizeChangeRequired;
    private ByteString name = ByteString.Empty;
    private int nameLength;
    private int skipLength;
    private State state;
    private int valueLength;
    private byte[] _nameScratch = Array.Empty<byte>();
    private byte[] _valueScratch = Array.Empty<byte>();
    private bool _nameFromScratch;
    private bool _valueFromScratch;

    /// <summary>
    ///     Initializes a new instance of the <see cref="Decoder" /> class.
    /// </summary>
    /// <param name="maxHeaderSize">Max header size.</param>
    /// <param name="maxHeaderTableSize">Max header table size.</param>
    public Decoder(int maxHeaderSize, int maxHeaderTableSize)
    {
        dynamicTable = new DynamicTable(maxHeaderTableSize);
        this.maxHeaderSize = maxHeaderSize;
        maxDynamicTableSize = maxHeaderTableSize;
        encoderMaxDynamicTableSize = maxHeaderTableSize;
        maxDynamicTableSizeChangeRequired = false;
        Reset();
    }

    private void Reset()
    {
        headerSize = 0;
        state = State.ReadHeaderRepresentation;
        indexType = HpackUtil.IndexType.None;
    }

    /// <summary>
    ///     Decode the header block into header fields.
    /// </summary>
    /// <param name="input">Input.</param>
    /// <param name="headerListener">Header listener.</param>
    public void Decode(ReadOnlySpan<byte> input, IHeaderListener headerListener) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        var pos = 0;
        while (input.Length - pos > 0)
            switch (state)
            {
                case State.ReadHeaderRepresentation:
                    var b = (sbyte)input[pos++];
                    if (maxDynamicTableSizeChangeRequired && (b & 0xE0) != 0x20)
                        // Encoder MUST signal maximum dynamic table size change
                        throw new IOException("max dynamic table size change required");

                    if (b < 0)
                    {
                        // Indexed Header Field
                        index = b & 0x7F;
                        if (index == 0)
                            throw new IOException("illegal index value (" + index + ")");
                        if (index == 0x7F)
                            state = State.ReadIndexedHeader;
                        else
                            IndexHeader(index, headerListener);
                    }
                    else if ((b & 0x40) == 0x40)
                    {
                        // Literal Header Field with Incremental Indexing
                        indexType = HpackUtil.IndexType.Incremental;
                        index = b & 0x3F;
                        if (index == 0)
                        {
                            state = State.ReadLiteralHeaderNameLengthPrefix;
                        }
                        else if (index == 0x3F)
                        {
                            state = State.ReadIndexedHeaderName;
                        }
                        else
                        {
                            // Index was stored as the prefix
                            ReadName(index);
                            state = State.ReadLiteralHeaderValueLengthPrefix;
                        }
                    }
                    else if ((b & 0x20) == 0x20)
                    {
                        // Dynamic Table Size Update
                        index = b & 0x1F;
                        if (index == 0x1F)
                        {
                            state = State.ReadMaxDynamicTableSize;
                        }
                        else
                        {
                            SetDynamicTableSize(index);
                            state = State.ReadHeaderRepresentation;
                        }
                    }
                    else
                    {
                        // Literal Header Field without Indexing / never Indexed
                        indexType = (b & 0x10) == 0x10 ? HpackUtil.IndexType.Never : HpackUtil.IndexType.None;
                        index = b & 0x0F;
                        if (index == 0)
                        {
                            state = State.ReadLiteralHeaderNameLengthPrefix;
                        }
                        else if (index == 0x0F)
                        {
                            state = State.ReadIndexedHeaderName;
                        }
                        else
                        {
                            // Index was stored as the prefix
                            ReadName(index);
                            state = State.ReadLiteralHeaderValueLengthPrefix;
                        }
                    }

                    break;

                case State.ReadMaxDynamicTableSize:
                    var maxSize = DecodeUle128(input, ref pos);
                    if (maxSize == -1) return;

                    // Check for numerical overflow
                    if (maxSize > int.MaxValue - index) throw new IOException(DecompressionFailure);

                    SetDynamicTableSize(index + maxSize);
                    state = State.ReadHeaderRepresentation;
                    break;

                case State.ReadIndexedHeader:
                    var headerIndex = DecodeUle128(input, ref pos);
                    if (headerIndex == -1) return;

                    // Check for numerical overflow
                    if (headerIndex > int.MaxValue - index) throw new IOException(DecompressionFailure);

                    IndexHeader(index + headerIndex, headerListener);
                    state = State.ReadHeaderRepresentation;
                    break;

                case State.ReadIndexedHeaderName:
                    // Header Name matches an entry in the Header Table
                    var nameIndex = DecodeUle128(input, ref pos);
                    if (nameIndex == -1) return;

                    // Check for numerical overflow
                    if (nameIndex > int.MaxValue - index) throw new IOException(DecompressionFailure);

                    ReadName(index + nameIndex);
                    state = State.ReadLiteralHeaderValueLengthPrefix;
                    break;

                case State.ReadLiteralHeaderNameLengthPrefix:
                    b = (sbyte)input[pos++];
                    huffmanEncoded = (b & 0x80) == 0x80;
                    index = b & 0x7F;
                    if (index == 0x7f)
                    {
                        state = State.ReadLiteralHeaderNameLength;
                    }
                    else
                    {
                        nameLength = index;

                        // Disallow empty names -- they cannot be represented in HTTP/1.x
                        if (nameLength == 0) throw new IOException(DecompressionFailure);

                        // Check name length against max header size
                        if (ExceedsMaxHeaderSize(nameLength))
                        {
                            if (indexType == HpackUtil.IndexType.None)
                            {
                                // Name is unused so skip bytes
                                name = ByteString.Empty;
                                skipLength = nameLength;
                                state = State.SkipLiteralHeaderName;
                                break;
                            }

                            // Check name length against max dynamic table size
                            if (nameLength + HttpHeader.HttpHeaderOverhead > dynamicTable.Capacity)
                            {
                                dynamicTable.Clear();
                                name = Array.Empty<byte>();
                                skipLength = nameLength;
                                state = State.SkipLiteralHeaderName;
                                break;
                            }
                        }

                        state = State.ReadLiteralHeaderName;
                    }

                    break;

                case State.ReadLiteralHeaderNameLength:
                    // Header Name is a Literal String
                    nameLength = DecodeUle128(input, ref pos);
                    if (nameLength == -1) return;

                    // Check for numerical overflow
                    if (nameLength > int.MaxValue - index) throw new IOException(DecompressionFailure);

                    nameLength += index;

                    // Check name length against max header size
                    if (ExceedsMaxHeaderSize(nameLength))
                    {
                        if (indexType == HpackUtil.IndexType.None)
                        {
                            // Name is unused so skip bytes
                            name = ByteString.Empty;
                            skipLength = nameLength;
                            state = State.SkipLiteralHeaderName;
                            break;
                        }

                        // Check name length against max dynamic table size
                        if (nameLength + HttpHeader.HttpHeaderOverhead > dynamicTable.Capacity)
                        {
                            dynamicTable.Clear();
                            name = ByteString.Empty;
                            skipLength = nameLength;
                            state = State.SkipLiteralHeaderName;
                            break;
                        }
                    }

                    state = State.ReadLiteralHeaderName;
                    break;

                case State.ReadLiteralHeaderName:
                    // Wait until entire name is readable
                    if (input.Length - pos < nameLength) return;

                    name = ReadStringLiteral(input, ref pos, nameLength, isName: true, headerListener.RetainsHeaderBuffers);
                    state = State.ReadLiteralHeaderValueLengthPrefix;
                    break;

                case State.SkipLiteralHeaderName:

                    var skippedNameLength = Math.Min(skipLength, input.Length - pos);
                    pos += skippedNameLength;
                    skipLength -= skippedNameLength;

                    if (skipLength == 0) state = State.ReadLiteralHeaderValueLengthPrefix;

                    break;

                case State.ReadLiteralHeaderValueLengthPrefix:
                    b = (sbyte)input[pos++];
                    huffmanEncoded = (b & 0x80) == 0x80;
                    index = b & 0x7F;
                    if (index == 0x7f)
                    {
                        state = State.ReadLiteralHeaderValueLength;
                    }
                    else
                    {
                        valueLength = index;

                        // Check new header size against max header size
                        var newHeaderSize1 = (long)nameLength + valueLength;
                        if (ExceedsMaxHeaderSize(newHeaderSize1))
                        {
                            // truncation will be reported during endHeaderBlock
                            headerSize = maxHeaderSize + 1;

                            if (indexType == HpackUtil.IndexType.None)
                            {
                                // Value is unused so skip bytes
                                state = State.SkipLiteralHeaderValue;
                                break;
                            }

                            // Check new header size against max dynamic table size
                            if (newHeaderSize1 + HttpHeader.HttpHeaderOverhead > dynamicTable.Capacity)
                            {
                                dynamicTable.Clear();
                                state = State.SkipLiteralHeaderValue;
                                break;
                            }
                        }

                        if (valueLength == 0)
                        {
                            // Empty value: there are no value bytes to wait for, so the field is
                            // already complete here. It still MUST be emitted and, for incremental
                            // indexing, inserted into the dynamic table exactly like any other field -
                            // skipping InsertHeader() here (as this branch previously did by jumping
                            // straight back to ReadHeaderRepresentation) silently drops the header from
                            // the decoded list AND desyncs the dynamic table from the encoder's, which
                            // then causes "illegal index" failures on any later reference to this or any
                            // subsequently-inserted entry.
                            InsertHeader(headerListener, name, ByteString.Empty, indexType);
                            state = State.ReadHeaderRepresentation;
                        }
                        else
                        {
                            state = State.ReadLiteralHeaderValue;
                        }
                    }

                    break;

                case State.ReadLiteralHeaderValueLength:
                    // Header Value is a Literal String
                    valueLength = DecodeUle128(input, ref pos);
                    if (valueLength == -1) return;

                    // Check for numerical overflow
                    if (valueLength > int.MaxValue - index) throw new IOException(DecompressionFailure);

                    valueLength += index;

                    // Check new header size against max header size
                    var newHeaderSize2 = (long)nameLength + valueLength;
                    if (newHeaderSize2 + headerSize > maxHeaderSize)
                    {
                        // truncation will be reported during endHeaderBlock
                        headerSize = maxHeaderSize + 1;

                        if (indexType == HpackUtil.IndexType.None)
                        {
                            // Value is unused so skip bytes
                            state = State.SkipLiteralHeaderValue;
                            break;
                        }

                        // Check new header size against max dynamic table size
                        if (newHeaderSize2 + HttpHeader.HttpHeaderOverhead > dynamicTable.Capacity)
                        {
                            dynamicTable.Clear();
                            state = State.SkipLiteralHeaderValue;
                            break;
                        }
                    }

                    state = State.ReadLiteralHeaderValue;
                    break;

                case State.ReadLiteralHeaderValue:
                    // Wait until entire value is readable
                    if (input.Length - pos < valueLength) return;

                    var value = ReadStringLiteral(input, ref pos, valueLength, isName: false, headerListener.RetainsHeaderBuffers);
                    InsertHeader(headerListener, name, value, indexType);
                    state = State.ReadHeaderRepresentation;
                    break;

                case State.SkipLiteralHeaderValue:
                    var skippedValueLength = Math.Min(valueLength, input.Length - pos);
                    pos += skippedValueLength;
                    valueLength -= skippedValueLength;

                    if (valueLength == 0) state = State.ReadHeaderRepresentation;

                    break;

                default:
                    throw new InvalidOperationException("should not reach here");
            }
    }

    /// <summary>
    ///     End the current header block. Returns if the header field has been truncated.
    ///     This must be called after the header block has been completely decoded.
    /// </summary>
    /// <returns><c>true</c>, if header block was ended, <c>false</c> otherwise.</returns>
    public bool EndHeaderBlock()
    {
        var truncated = headerSize > maxHeaderSize;
        Reset();
        return truncated;
    }

    /// <summary>
    ///     Set the maximum table size.
    ///     If this is below the maximum size of the dynamic table used by the encoder,
    ///     the beginning of the next header block MUST signal this change.
    /// </summary>
    /// <param name="maxHeaderTableSize">Max header table size.</param>
    public void SetMaxHeaderTableSize(int maxHeaderTableSize)
    {
        maxDynamicTableSize = maxHeaderTableSize;
        if (maxDynamicTableSize < encoderMaxDynamicTableSize)
        {
            // decoder requires less space than encoder
            // encoder MUST signal this change
            maxDynamicTableSizeChangeRequired = true;
            dynamicTable.SetCapacity(maxDynamicTableSize);
        }
    }

    /// <summary>
    ///     Return the maximum table size.
    ///     This is the maximum size allowed by both the encoder and the decoder.
    /// </summary>
    /// <returns>The max header table size.</returns>
    public int GetMaxHeaderTableSize()
    {
        return dynamicTable.Capacity;
    }

    private void SetDynamicTableSize(int dynamicTableSize)
    {
        if (dynamicTableSize > maxDynamicTableSize) throw new IOException("invalid max dynamic table size");

        encoderMaxDynamicTableSize = dynamicTableSize;
        maxDynamicTableSizeChangeRequired = false;
        dynamicTable.SetCapacity(dynamicTableSize);
    }

    private HttpHeader GetHeaderField(int index)
    {
        if (index <= StaticTable.Length)
        {
            var headerField = StaticTable.Get(index);
            return headerField;
        }

        if (index - StaticTable.Length <= dynamicTable.Length())
        {
            var headerField = dynamicTable.GetEntry(index - StaticTable.Length);
            return headerField;
        }

        throw new IOException("illegal index value (" + index + ")");
    }

    private void ReadName(int index)
    {
        name = GetHeaderField(index).NameData;
        _nameFromScratch = false;
    }

    private void IndexHeader(int index, IHeaderListener headerListener)
    {
        var headerField = GetHeaderField(index);
        // Static-table rows are immutable shared instances — avoid per-stream HttpHeader alloc.
        if (index <= StaticTable.Length)
            AddHeader(headerListener, headerField, sensitive: false);
        else
            AddHeader(headerListener, headerField.NameData, headerField.ValueData, false);
    }

    private void AddHeader(IHeaderListener headerListener, HttpHeader header, bool sensitive) // NOSONAR S4136 -- Overloads stay next to the decode step that uses them; moving would scramble the HPACK state machine.
    {
        if (header.NameData.Length == 0) throw new ArgumentException("name is empty");

        var newSize = headerSize + header.NameData.Length + header.ValueData.Length;
        if (newSize <= maxHeaderSize)
        {
            headerSize = (int)newSize;
            headerListener.AddHeader(header, sensitive);
        }
        else
        {
            // truncation always fails for now (RFC 7540 / 7541).
            // mark as truncated; EndHeaderBlock will report.
            headerSize = maxHeaderSize + 1;
        }
    }

    private void InsertHeader(IHeaderListener headerListener, ByteString name, ByteString value,
        HpackUtil.IndexType indexType)
    {
        AddHeader(headerListener, name, value, indexType == HpackUtil.IndexType.Never);

        switch (indexType)
        {
            case HpackUtil.IndexType.None:
            case HpackUtil.IndexType.Never:
                break;

            case HpackUtil.IndexType.Incremental:
                // Scratch bytes are reused for the next field. The dynamic table must own its copy.
                if (_nameFromScratch)
                    name = new ByteString(name.Span.ToArray());
                if (_valueFromScratch)
                    value = new ByteString(value.Span.ToArray());
                dynamicTable.Add(new HttpHeader(name, value));
                break;

            default:
                throw new InvalidOperationException("should not reach here");
        }

        _nameFromScratch = false;
        _valueFromScratch = false;
    }

    private void AddHeader(IHeaderListener headerListener, ByteString name, ByteString value, bool sensitive)
    {
        if (name.Length == 0) throw new ArgumentException("name is empty");

        var newSize = headerSize + name.Length + value.Length;
        if (newSize <= maxHeaderSize)
        {
            headerListener.AddHeader(name, value, sensitive);
            headerSize = (int)newSize;
        }
        else
        {
            // truncation will be reported during endHeaderBlock
            headerSize = maxHeaderSize + 1;
        }
    }

    private bool ExceedsMaxHeaderSize(long size)
    {
        // Check new header size against max header size
        if (size + headerSize <= maxHeaderSize) return false;

        // truncation will be reported during endHeaderBlock
        headerSize = maxHeaderSize + 1;
        return true;
    }

    private ByteString ReadStringLiteral(ReadOnlySpan<byte> input, ref int pos, int length, bool isName, bool retain)
    {
        var literal = input.Slice(pos, length);
        pos += length;
        if (isName)
            _nameFromScratch = false;
        else
            _valueFromScratch = false;
        if (length == 0)
            return ByteString.Empty;
        if (retain)
        {
            var owned = literal.ToArray();
            return new ByteString(huffmanEncoded ? HuffmanDecoder.Decode(owned) : owned);
        }

        if (!huffmanEncoded)
        {
            var plain = GrowScratch(isName, length);
            literal.CopyTo(plain);
            MarkScratch(isName);
            return new ByteString(plain.AsMemory(0, length));
        }

        var decoded = GrowScratch(isName, Math.Max(1, length * 2));
        var size = HuffmanDecoder.DecodeInto(literal, decoded);
        MarkScratch(isName);
        return new ByteString(decoded.AsMemory(0, size));
    }

    private void MarkScratch(bool isName)
    {
        if (isName)
            _nameFromScratch = true;
        else
            _valueFromScratch = true;
    }

    private byte[] GrowScratch(bool isName, int needed)
    {
        ref var scratch = ref isName ? ref _nameScratch : ref _valueScratch;
        if (scratch.Length >= needed)
            return scratch;

        var size = scratch.Length == 0 ? 64 : scratch.Length;
        while (size < needed)
            size *= 2;
        scratch = new byte[size];
        return scratch;
    }

    // Unsigned Little Endian Base 128 Variable-Length Integer Encoding
    private static int DecodeUle128(ReadOnlySpan<byte> input, ref int pos)
    {
        var markedPosition = pos;
        var result = 0;
        var shift = 0;
        while (shift < 32)
        {
            if (input.Length - pos == 0)
            {
                // Buffer does not contain entire integer,
                // reset reader index and return -1.
                pos = markedPosition;
                return -1;
            }

            var b = (sbyte)input[pos++];
            if (shift == 28 && (b & 0xF8) != 0) break;

            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;

            shift += 7;
        }

        // Value exceeds Integer.MAX_VALUE
        pos = markedPosition;
        throw new IOException(DecompressionFailure);
    }

    private enum State
    {
        ReadHeaderRepresentation,
        ReadMaxDynamicTableSize,
        ReadIndexedHeader,
        ReadIndexedHeaderName,
        ReadLiteralHeaderNameLengthPrefix,
        ReadLiteralHeaderNameLength,
        ReadLiteralHeaderName,
        SkipLiteralHeaderName,
        ReadLiteralHeaderValueLengthPrefix,
        ReadLiteralHeaderValueLength,
        ReadLiteralHeaderValue,
        SkipLiteralHeaderValue
    }
}