using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using Titanium.Http3;

namespace Titanium.Net.Http;

/// <summary>HPACK static table and a client encoder/decoder (RFC 7541).</summary>
internal static class Http2Hpack
{
    internal static readonly string[] StaticNames =
    {
        string.Empty,
        ":authority",
        ":method",
        ":method",
        ":path",
        ":path",
        ":scheme",
        ":scheme",
        ":status",
        ":status",
        ":status",
        ":status",
        ":status",
        ":status",
        ":status",
        "accept-charset",
        "accept-encoding",
        "accept-language",
        "accept-ranges",
        "accept",
        "access-control-allow-origin",
        "age",
        "allow",
        "authorization",
        "cache-control",
        "content-disposition",
        "content-encoding",
        "content-language",
        "content-length",
        "content-location",
        "content-range",
        "content-type",
        "cookie",
        "date",
        "etag",
        "expect",
        "expires",
        "from",
        "host",
        "if-match",
        "if-modified-since",
        "if-none-match",
        "if-range",
        "if-unmodified-since",
        "last-modified",
        "link",
        "location",
        "max-forwards",
        "proxy-authenticate",
        "proxy-authorization",
        "range",
        "referer",
        "refresh",
        "retry-after",
        "server",
        "set-cookie",
        "strict-transport-security",
        "transfer-encoding",
        "user-agent",
        "vary",
        "via",
        "www-authenticate",
    };

    internal static readonly string[] StaticValues =
    {
        string.Empty,
        string.Empty,
        "GET",
        "POST",
        "/",
        "/index.html",
        "http",
        "https",
        "200",
        "204",
        "206",
        "304",
        "400",
        "404",
        "500",
        string.Empty,
        "gzip, deflate",
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
    };

    private const int DynamicOffset = 61;

    /// <summary>
    /// Encodes request headers. Returns a pooled buffer and its used length; the caller returns the buffer.
    /// </summary>
    internal static byte[] Encode(List<(string Name, string Value)> fields, out int length)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(512);
        int size = 0;
        for (int i = 0; i < fields.Count; i++)
        {
            (string rawName, string value) = fields[i];
            string name = AsciiLower(rawName);
            int indexed = ExactIndex(name, value);
            if (indexed > 0)
            {
                EnsureCapacity(ref buffer, size + 1);
                buffer[size++] = (byte)(0x80 | indexed);
                continue;
            }

            int nameBytes = Encoding.UTF8.GetByteCount(name);
            int valueBytes = Encoding.UTF8.GetByteCount(value);
            int needed = size + 1 +
                         StringPrefixLength(nameBytes) + nameBytes +
                         StringPrefixLength(valueBytes) + valueBytes;
            EnsureCapacity(ref buffer, needed);
            buffer[size++] = 0x00;
            size = WriteString(buffer, size, name);
            size = WriteString(buffer, size, value);
        }

        length = size;
        return buffer;
    }

    private static int ExactIndex(string name, string value)
    {
        if (name.Equals(":method", StringComparison.Ordinal))
        {
            if (value.Equals("GET", StringComparison.Ordinal))
            {
                return 2;
            }

            if (value.Equals("POST", StringComparison.Ordinal))
            {
                return 3;
            }
        }
        else if (name.Equals(":scheme", StringComparison.Ordinal) && value.Equals("https", StringComparison.Ordinal))
        {
            return 7;
        }
        else if (name.Equals(":path", StringComparison.Ordinal) && value.Equals("/", StringComparison.Ordinal))
        {
            return 4;
        }

        return 0;
    }

    private static void EnsureCapacity(ref byte[] buffer, int needed)
    {
        if (needed <= buffer.Length)
        {
            return;
        }

        int next = buffer.Length * 2;
        if (next < needed)
        {
            next = needed;
        }

        byte[] grown = ArrayPool<byte>.Shared.Rent(next);
        Buffer.BlockCopy(buffer, 0, grown, 0, buffer.Length);
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = grown;
    }

    private static int StringPrefixLength(int byteCount)
    {
        if (byteCount < 127)
        {
            return 1;
        }

        int rest = byteCount - 127;
        int prefix = 2;
        while (rest >= 128)
        {
            prefix++;
            rest >>= 7;
        }

        return prefix;
    }

    private static int WriteString(byte[] buffer, int offset, string value)
    {
        if (value.Length == 0)
        {
            buffer[offset] = 0;
            return offset + 1;
        }

        int byteCount = Encoding.UTF8.GetByteCount(value);
        int p = offset;
        if (byteCount < 127)
        {
            buffer[p++] = (byte)byteCount;
        }
        else
        {
            buffer[p++] = 127;
            int rest = byteCount - 127;
            while (rest >= 128)
            {
                buffer[p++] = (byte)((rest & 0x7F) | 0x80);
                rest >>= 7;
            }

            buffer[p++] = (byte)rest;
        }

        p += Encoding.UTF8.GetBytes(value, buffer.AsSpan(p, byteCount));
        return p;
    }

    internal static string AsciiLower(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] is >= 'A' and <= 'Z')
            {
                return value.ToLowerInvariant();
            }
        }

        return value;
    }
}

/// <summary>Per-connection HPACK decoder with a dynamic table.</summary>
internal sealed class Http2HpackDecoder
{
    private const int EntryOverhead = 32;

    private readonly List<(string Name, string Value)> _dynamic = new();
    private int _dynamicSize;
    private int _maxSize = 4096;

    internal List<(string Name, string Value)> Decode(byte[] block, int length)
    {
        return Decode(block.AsSpan(0, length));
    }

    internal List<(string Name, string Value)> Decode(ReadOnlySpan<byte> block)
    {
        List<(string Name, string Value)> fields = new();
        int i = 0;
        while (i < block.Length)
        {
            byte first = block[i];
            if ((first & 0x80) != 0)
            {
                int index = ReadInt(block, ref i, 7);
                fields.Add(Lookup(index));
            }
            else if ((first & 0x40) != 0)
            {
                int index = ReadInt(block, ref i, 6);
                string name = index == 0 ? ReadString(block, ref i) : Lookup(index).Name;
                string value = ReadString(block, ref i);
                Insert(name, value);
                fields.Add((name, value));
            }
            else if ((first & 0x20) != 0)
            {
                int newMax = ReadInt(block, ref i, 5);
                _maxSize = newMax;
                Evict();
            }
            else
            {
                int index = ReadInt(block, ref i, 4);
                string name = index == 0 ? ReadString(block, ref i) : Lookup(index).Name;
                string value = ReadString(block, ref i);
                fields.Add((name, value));
            }
        }

        return fields;
    }

    private void Insert(string name, string value)
    {
        int size = name.Length + value.Length + EntryOverhead;
        if (size > _maxSize)
        {
            _dynamic.Clear();
            _dynamicSize = 0;
            return;
        }

        _dynamic.Insert(0, (name, value));
        _dynamicSize += size;
        Evict();
    }

    private void Evict()
    {
        while (_dynamicSize > _maxSize && _dynamic.Count > 0)
        {
            (string name, string value) = _dynamic[^1];
            _dynamicSize -= name.Length + value.Length + EntryOverhead;
            _dynamic.RemoveAt(_dynamic.Count - 1);
        }
    }

    private (string Name, string Value) Lookup(int index)
    {
        if (index <= 0)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 header index is invalid.");
        }

        if (index <= 61)
        {
            return (Http2Hpack.StaticNames[index], Http2Hpack.StaticValues[index]);
        }

        int dynamicIndex = index - 61 - 1;
        if (dynamicIndex < 0 || dynamicIndex >= _dynamic.Count)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 header index is out of range.");
        }

        return _dynamic[dynamicIndex];
    }

    private static int ReadInt(ReadOnlySpan<byte> block, ref int i, int prefixBits)
    {
        int mask = (1 << prefixBits) - 1;
        int value = block[i] & mask;
        i++;
        if (value < mask)
        {
            return value;
        }

        int shift = 0;
        while (i < block.Length)
        {
            byte next = block[i++];
            value += (next & 0x7F) << shift;
            if ((next & 0x80) == 0)
            {
                return value;
            }

            shift += 7;
            if (shift > 28)
            {
                break;
            }
        }

        throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 header integer is malformed.");
    }

    private static string ReadString(ReadOnlySpan<byte> block, ref int i)
    {
        if (i >= block.Length)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 header string is truncated.");
        }

        bool huffman = (block[i] & 0x80) != 0;
        int length = ReadInt(block, ref i, 7);
        if (length < 0 || i + length > block.Length)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 header string is truncated.");
        }

        ReadOnlySpan<byte> bytes = block.Slice(i, length);
        i += length;
        if (!huffman)
        {
            return Encoding.UTF8.GetString(bytes);
        }

        ReadOnlyMemory<byte> decoded = HuffmanDecoder.Instance.Decode(bytes);
        return Encoding.UTF8.GetString(decoded.Span);
    }
}
