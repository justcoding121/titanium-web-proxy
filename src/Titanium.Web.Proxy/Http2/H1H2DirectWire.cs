using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http.Responses;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Formats one origin HTTP/2 response as raw HTTP/1.1 bytes, or records a cold-path exchange when the
///     response is an interim, a trailer block, or a body that does not fit the inline cap.
/// </summary>
internal sealed class DirectH1PendingStream : IHeaderListener, IValueTaskSource<bool>
{
    /// <inheritdoc />
    public bool RetainsHeaderBuffers => false;
    internal const int InlineCap = 64 * 1024;
    private const int PoolCapacity = 128;

    private static readonly DirectH1PendingStream?[] Pool = new DirectH1PendingStream?[PoolCapacity];
    private static readonly Lock Gate = new();
    private static int pooled;
    private static int created;

    private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
    private byte[]? _wire;
    private int _length;
    private int _bodyStart;
    private long _contentLength = -1;
    private int _bodyWritten;
    private int _status;
    private bool _fallback;
    private bool _sawInterim;
    private bool _sawTrailers;
    private bool _headersFinished;
    private bool _noBody;
    private bool _closeAfter;
    private bool _clientClose;
    private bool _collectingInterim;
    private int _interimCode;
    private List<(string Name, string Value)>? _interimHeaders;
    private List<(int Code, List<(string Name, string Value)> Headers)>? _interims;
    private List<(string Name, string Value)>? _headers;
    private List<(string Name, string Value)>? _trailers;
    private byte[]? _fallbackBody;
    private int _fallbackLength;
    private Exception? _error;

    internal bool Fallback => _fallback;
    internal bool SawInterim => _sawInterim;
    internal bool SawTrailers => _sawTrailers;
    internal int Status => _status;
    internal bool CloseAfter => _closeAfter;
    internal bool UseWire => _error == null && !_fallback && _headersFinished && BodySatisfied;

    private bool BodySatisfied =>
        _noBody || _status is 204 or 304 || _contentLength == 0 || (_contentLength >= 0 && _bodyWritten >= _contentLength);

    internal static DirectH1PendingStream Rent()
    {
        lock (Gate)
        {
            if (pooled > 0)
            {
                var rented = Pool[--pooled]!;
                Pool[pooled] = null;
                return rented;
            }

            created++;
        }

        return new DirectH1PendingStream();
    }

    internal static int PooledForTests
    {
        get
        {
            lock (Gate)
                return pooled;
        }
    }

    internal static int CreatedForTests => Volatile.Read(ref created);

    internal void Prepare(bool noBody, bool clientClose = false)
    {
        _core.Reset();
        _core.RunContinuationsAsynchronously = true;
        _length = 0;
        _bodyStart = 0;
        _contentLength = -1;
        _bodyWritten = 0;
        _status = 0;
        _fallback = false;
        _sawInterim = false;
        _sawTrailers = false;
        _headersFinished = false;
        _noBody = noBody;
        _closeAfter = false;
        _clientClose = clientClose;
        _collectingInterim = false;
        _interimCode = 0;
        _interimHeaders = null;
        _interims = null;
        _headers = null;
        _trailers = null;
        _fallbackLength = 0;
        _error = null;
        if (_fallbackBody != null)
        {
            Http2WireBufferPool.Shared.Return(_fallbackBody);
            _fallbackBody = null;
        }
    }

    internal void Return()
    {
        if (_wire != null)
        {
            Http2WireBufferPool.Shared.Return(_wire);
            _wire = null;
        }

        if (_fallbackBody != null)
        {
            Http2WireBufferPool.Shared.Return(_fallbackBody);
            _fallbackBody = null;
        }

        _headers = null;
        _trailers = null;
        _interimHeaders = null;
        _interims = null;
        _error = null;
        lock (Gate)
        {
            if (pooled < Pool.Length)
                Pool[pooled++] = this;
        }
    }

    internal ValueTask<bool> WaitAsync() => new(this, _core.Version);

    internal byte[]? DetachWire(out int length)
    {
        length = _length;
        var wire = _wire;
        _wire = null;
        return wire;
    }

    internal List<(int Code, HeaderCollection Headers)>? CopyInterims()
    {
        if (_interims == null || _interims.Count == 0)
            return null;
        var copy = new List<(int Code, HeaderCollection Headers)>(_interims.Count);
        for (var i = 0; i < _interims.Count; i++)
        {
            var headers = new HeaderCollection();
            var fields = _interims[i].Headers;
            for (var h = 0; h < fields.Count; h++)
                headers.AddHeader(fields[h].Name, fields[h].Value);
            copy.Add((_interims[i].Code, headers));
        }

        return copy;
    }

    private void CommitInterim()
    {
        _interims ??= new List<(int, List<(string, string)>)>();
        _interims.Add((_interimCode, _interimHeaders ?? new List<(string, string)>()));
        _interimHeaders = null;
        _collectingInterim = false;
    }

    internal Http2OriginExchange BuildExchange()
    {
        var response = new Response
        {
            StatusCode = _status == 0 ? 502 : _status,
            StatusDescription = GenericResponse.Get(_status) ?? string.Empty,
            HttpVersion = HttpHeader.Version11,
            HeaderNamesAreHttp2Normalized = true,
        };
        if (_headers != null)
        {
            for (var i = 0; i < _headers.Count; i++)
                response.Headers.AddHeader(_headers[i].Name, _headers[i].Value);
        }

        var body = CopyFallbackBody();
        if (_noBody || _status is 204 or 304)
            body = Array.Empty<byte>();
        else
            response.ContentLength = body.Length;
        HeaderCollection? trailers = null;
        if (_trailers is { Count: > 0 })
        {
            trailers = new HeaderCollection();
            for (var i = 0; i < _trailers.Count; i++)
                trailers.AddHeader(_trailers[i].Name, _trailers[i].Value);
        }

        return new Http2OriginExchange(response, body, trailers);
    }

    public void AddHeader(ByteString name, ByteString value, bool sensitive)
    {
        _ = sensitive;
        if (name.Length > 0 && name.Span[0] == (byte)':')
        {
            if (!name.Span.SequenceEqual(":status"u8))
                return;
            if (!TryParseStatus(value.Span, out var code))
                code = 502;
            if (code is >= 100 and < 200)
            {
                if (_collectingInterim)
                    CommitInterim();
                _sawInterim = true;
                _collectingInterim = true;
                _interimCode = code;
                _interimHeaders = new List<(string, string)>();
                BecomeFallback();
                return;
            }

            if (_collectingInterim)
                CommitInterim();
            _collectingInterim = false;
            _status = code;
            if (_headersFinished)
            {
                _sawTrailers = true;
                BecomeFallback();
                return;
            }

            if (!_fallback)
                WriteStatus(code);
            return;
        }

        if (_collectingInterim)
        {
            _interimHeaders ??= new List<(string, string)>();
            _interimHeaders.Add((Encoding.ASCII.GetString(name.Span), Encoding.Latin1.GetString(value.Span)));
            return;
        }

        if (_headersFinished)
        {
            _sawTrailers = true;
            BecomeFallback();
            _trailers ??= new List<(string, string)>();
            _trailers.Add((Encoding.ASCII.GetString(name.Span), Encoding.Latin1.GetString(value.Span)));
            return;
        }

        if (IsHop(name.Span))
        {
            if (name.Span.Length == 10)
                _closeAfter = true;
            return;
        }

        if (NameIs(name.Span, "content-length"u8) && Utf8Parser.TryParse(value.Span, out long length, out _))
        {
            _contentLength = length;
            if (length > InlineCap)
                BecomeFallback();
        }

        if (_fallback)
        {
            _headers ??= new List<(string, string)>();
            _headers.Add((Encoding.ASCII.GetString(name.Span), Encoding.Latin1.GetString(value.Span)));
            return;
        }

        Append(name.Span);
        Append(": "u8);
        Append(value.Span);
        Append("\r\n"u8);
    }

    internal void FinishHeaders(bool endStream)
    {
        if (_status >= 200 && !_headersFinished)
        {
            var needsBody = !_noBody && _status is not (204 or 304) && _contentLength != 0;
            if (needsBody && _contentLength < 0)
                BecomeFallback();
            if (!_fallback)
            {
                if (_clientClose)
                    Append("Connection: close\r\n"u8);
                Append("\r\n"u8);
                _bodyStart = _length;
            }

            _headersFinished = true;
        }

        if (endStream)
            SignalDone();
    }

    internal void AppendData(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || _error != null)
            return;
        if (!_fallback && (_contentLength > InlineCap || _bodyWritten + data.Length > InlineCap))
            BecomeFallback();
        if (_fallback)
            AppendFallback(data);
        else
            Append(data);
        _bodyWritten += data.Length;
    }

    internal void Complete() => SignalDone();

    internal void Fail(Exception error)
    {
        if (_error != null)
            return;
        _error = error;
        try
        {
            _core.SetException(error);
        }
        catch (InvalidOperationException)
        {
            // Already completed by a racing END_STREAM.
        }
    }

    public bool GetResult(short token) => _core.GetResult(token);

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _core.OnCompleted(continuation, state, token, flags);

    private void SignalDone()
    {
        if (_error != null)
            return;
        try
        {
            _core.SetResult(true);
        }
        catch (InvalidOperationException)
        {
            // Cancel already completed the waiter.
        }
    }

    private void BecomeFallback()
    {
        if (_fallback)
            return;
        _fallback = true;
        _headers ??= new List<(string, string)>();
        if (_wire != null && _length > 0)
            ParseWrittenHeaders();
        if (_bodyStart > 0 && _length > _bodyStart)
            AppendFallback(_wire.AsSpan(_bodyStart, _length - _bodyStart));
    }

    private void ParseWrittenHeaders()
    {
        var span = _wire.AsSpan(0, _bodyStart > 0 ? _bodyStart : _length);
        var line = span.IndexOf("\r\n"u8);
        if (line < 0)
            return;
        var rowAt = line + 2;
        while (rowAt < span.Length)
        {
            var next = span.Slice(rowAt).IndexOf("\r\n"u8);
            if (next <= 0)
                break;
            var row = span.Slice(rowAt, next);
            var colon = row.IndexOf((byte)':');
            if (colon > 0)
            {
                var value = row.Slice(colon + 1);
                if (value.Length > 0 && value[0] == (byte)' ')
                    value = value.Slice(1);
                _headers!.Add((Encoding.ASCII.GetString(row.Slice(0, colon)), Encoding.Latin1.GetString(value)));
            }

            rowAt += next + 2;
        }
    }

    private byte[] CopyFallbackBody()
    {
        if (_fallbackBody == null || _fallbackLength == 0)
        {
            if (_bodyStart > 0 && _wire != null && _length > _bodyStart && !_fallback)
                return _wire.AsSpan(_bodyStart, _length - _bodyStart).ToArray();
            return Array.Empty<byte>();
        }

        var copy = new byte[_fallbackLength];
        _fallbackBody.AsSpan(0, _fallbackLength).CopyTo(copy);
        return copy;
    }

    private void WriteStatus(int code)
    {
        Append("HTTP/1.1 "u8);
        Span<byte> digits = stackalloc byte[3];
        digits[0] = (byte)('0' + code / 100);
        digits[1] = (byte)('0' + (code / 10) % 10);
        digits[2] = (byte)('0' + code % 10);
        Append(digits);
        Append(" "u8);
        Append(Encoding.ASCII.GetBytes(GenericResponse.Get(code) ?? "OK"));
        Append("\r\n"u8);
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return;
        EnsureWire(_length + data.Length);
        data.CopyTo(_wire.AsSpan(_length));
        _length += data.Length;
    }

    private void AppendFallback(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return;
        var need = _fallbackLength + data.Length;
        if (_fallbackBody == null || _fallbackBody.Length < need)
        {
            var grown = Http2WireBufferPool.Shared.Rent(Math.Max(need, 256));
            if (_fallbackBody != null)
            {
                _fallbackBody.AsSpan(0, _fallbackLength).CopyTo(grown);
                Http2WireBufferPool.Shared.Return(_fallbackBody);
            }

            _fallbackBody = grown;
        }

        data.CopyTo(_fallbackBody.AsSpan(_fallbackLength));
        _fallbackLength += data.Length;
    }

    private void EnsureWire(int need)
    {
        if (_wire != null && _wire.Length >= need)
            return;
        var grown = Http2WireBufferPool.Shared.Rent(Math.Max(need, 256));
        if (_wire != null)
        {
            _wire.AsSpan(0, _length).CopyTo(grown);
            Http2WireBufferPool.Shared.Return(_wire);
        }

        _wire = grown;
    }

    private static bool TryParseStatus(ReadOnlySpan<byte> digits, out int status)
    {
        status = 0;
        if (digits.Length is 0 or > 3)
            return false;
        for (var i = 0; i < digits.Length; i++)
        {
            var c = digits[i];
            if (c is < (byte)'0' or > (byte)'9')
                return false;
            status = (status * 10) + (c - (byte)'0');
        }

        return true;
    }

    private static bool IsHop(ReadOnlySpan<byte> name) =>
        NameIs(name, "connection"u8) || NameIs(name, "keep-alive"u8) || NameIs(name, "proxy-connection"u8) ||
        NameIs(name, "transfer-encoding"u8) || NameIs(name, "upgrade"u8);

    private static bool NameIs(ReadOnlySpan<byte> name, ReadOnlySpan<byte> expected)
    {
        if (name.Length != expected.Length)
            return false;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is >= (byte)'A' and <= (byte)'Z')
                c += 32;
            if (c != expected[i])
                return false;
        }

        return true;
    }
}

/// <summary>HPACK request block built from HTTP/1.1 wire slices.</summary>
internal static class H1H2DirectWire
{
    private static readonly ByteString MethodGet = (ByteString)"GET";
    private static readonly ByteString MethodHead = (ByteString)"HEAD";
    private static readonly ByteString MethodPost = (ByteString)"POST";
    private static readonly ByteString MethodPut = (ByteString)"PUT";
    private static readonly ByteString MethodDelete = (ByteString)"DELETE";
    private static readonly ByteString MethodOptions = (ByteString)"OPTIONS";
    private static readonly ByteString SchemeHttp = (ByteString)"http";
    private static readonly ByteString SchemeHttps = (ByteString)"https";
    private static readonly ByteString RootPath = (ByteString)"/";

    [ThreadStatic]
    private static byte[]? nameScratch;

    internal static void EncodeRequest(
        Hpack.Encoder encoder,
        BinaryWriter writer,
        ReadOnlyMemory<byte> message,
        in H1FlatRequestHead head,
        bool https,
        ReadOnlyMemory<byte> authorityFallback)
    {
        var method = message.Slice(head.MethodOffset, head.MethodLength);
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderMethod, KnownMethod(method.Span), false, HpackUtil.IndexType.None);
        var authority = head.HostValueLength > 0
            ? message.Slice(head.HostValueOffset, head.HostValueLength)
            : authorityFallback;
        if (authority.Length > 0)
            encoder.EncodeHeader(writer, StaticTable.KnownHeaderAuhtority, authority, false, HpackUtil.IndexType.None);
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderScheme, https ? SchemeHttps : SchemeHttp, false, HpackUtil.IndexType.None);
        var path = OriginPath(message, head);
        encoder.EncodeHeader(writer, StaticTable.KnownHeaderPath, path, false, HpackUtil.IndexType.None);

        var span = message.Span;
        var pos = span.IndexOf("\r\n"u8);
        if (pos < 0)
            return;
        pos += 2;
        var end = head.HeadLength - 2;
        while (pos < end)
        {
            var next = span.Slice(pos).IndexOf("\r\n"u8);
            if (next < 0)
                return;
            var line = span.Slice(pos, next);
            var colon = line.IndexOf((byte)':');
            if (colon > 0)
            {
                var name = line.Slice(0, colon);
                if (!IsRequestHop(name) && !NameEquals(name, "host"u8))
                {
                    var valueStart = colon + 1;
                    if (valueStart < line.Length && line[valueStart] == (byte)' ')
                        valueStart++;
                    var value = message.Slice(pos + valueStart, next - valueStart);
                    encoder.EncodeHeader(writer, Lower(message.Slice(pos, colon)), value, false, HpackUtil.IndexType.None);
                }
            }

            pos += next + 2;
        }
    }

    private static ByteString KnownMethod(ReadOnlySpan<byte> method)
    {
        if (method.SequenceEqual("GET"u8))
            return MethodGet;
        if (method.SequenceEqual("HEAD"u8))
            return MethodHead;
        if (method.SequenceEqual("POST"u8))
            return MethodPost;
        if (method.SequenceEqual("PUT"u8))
            return MethodPut;
        if (method.SequenceEqual("DELETE"u8))
            return MethodDelete;
        if (method.SequenceEqual("OPTIONS"u8))
            return MethodOptions;
        return new ByteString(method.ToArray());
    }

    private static ByteString OriginPath(ReadOnlyMemory<byte> message, in H1FlatRequestHead head)
    {
        var target = message.Slice(head.TargetOffset, head.TargetLength);
        var span = target.Span;
        var marker = span.IndexOf("://"u8);
        if (marker >= 0)
        {
            var slash = span.Slice(marker + 3).IndexOf((byte)'/');
            if (slash < 0)
                return RootPath;
            return new ByteString(target.Slice(marker + 3 + slash));
        }

        return target.Length == 0 ? RootPath : new ByteString(target);
    }

    private static ByteString Lower(ReadOnlyMemory<byte> name)
    {
        var span = name.Span;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] is >= (byte)'A' and <= (byte)'Z')
            {
                var buf = nameScratch;
                if (buf == null || buf.Length < span.Length)
                    nameScratch = buf = new byte[Math.Max(span.Length, 64)];
                for (var j = 0; j < span.Length; j++)
                {
                    var c = span[j];
                    buf[j] = c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c + 32) : c;
                }

                return new ByteString(buf.AsMemory(0, span.Length));
            }
        }

        return new ByteString(name);
    }

    private static bool IsRequestHop(ReadOnlySpan<byte> name) =>
        NameEquals(name, "connection"u8) || NameEquals(name, "keep-alive"u8) || NameEquals(name, "proxy-connection"u8) ||
        NameEquals(name, "transfer-encoding"u8) || NameEquals(name, "te"u8) || NameEquals(name, "trailer"u8) ||
        NameEquals(name, "upgrade"u8) || NameEquals(name, "proxy-authorization"u8);

    private static bool NameEquals(ReadOnlySpan<byte> name, ReadOnlySpan<byte> expected)
    {
        if (name.Length != expected.Length)
            return false;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is >= (byte)'A' and <= (byte)'Z')
                c += 32;
            if (c != expected[i])
                return false;
        }

        return true;
    }
}
