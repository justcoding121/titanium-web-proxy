#pragma warning disable CA1416
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Streams;
using Titanium.Web.Proxy.Network.Tcp;
using FrameCodec = Titanium.Http3.Http3FrameCodec;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Pooled state machine for one interception-off H3→H1 request. Up to 128 concurrent streams reuse
///     these objects, so the accept path does not allocate a state machine per stream.
///     Bodiless exchanges and streamed POST/PUT bodies (chunked or known Content-Length) stay here;
///     anything else is handed to <see cref="Http3RequestStream.HandleAsync"/>.
/// </summary>
internal sealed class H3FlatRequestRunner
{
    internal const int PoolCapacity = 128;

    private const int PhaseRead = 1;
    private const int PhaseDial = 2;
    private const int PhaseWrite = 3;
    private const int PhaseOrigin = 4;
    private const int PhaseBody = 5;
    private const int PhaseClient = 6;
    private const int PhaseComplex = 7;
    private const int PhaseRequestEnd = 8;

    // Sharded so the rent and the return of a runner are not one lock every stream on a connection fights over. The
    // capacity stays the process-wide 128.
    private static readonly H3ShardedPool<H3FlatRequestRunner> RunnerPool =
        new(PoolCapacity, static () => new H3FlatRequestRunner());

    private const int InitialBufferBytes = 4096;

    private readonly Action _continue;
    private byte[] _buf = new byte[InitialBufferBytes];
    private bool _wide;

    private Http3Connection _connection = null!;
    private Http3QuicStream _stream = null!;
    private CancellationToken _token;
    private List<(string Name, string Value)>? _headers;
    private HeaderBuilder? _requestHeaders;
    private TcpServerConnection? _origin;
    private Http3OriginBridge.FlatOriginTarget _target;
    private byte[]? _qpack;
    private byte[]? _body;
    private string _method = "";
    private string _path = "/";
    private int _filled;
    private int _frameHeader;
    private int _frameLength;
    private int _qpackLength;
    private int _bodyLength;
    private int _bodyFilled;
    private int _attempt;
    private int _phase;
    private int _settled;
    private int _returned;
    private int _clientSettled;
    private int _responseReady;
    private bool _qpackRented;
    private bool _bodyRented;
    private bool _closeOrigin;
    private bool _chunked;
    private bool _streamPost;
    private bool _responseWritten;
    private bool _haveStatus;
    private bool _originEof;
    private bool _requestEndWaited;
    private byte[]? _endScratch;
    private int _httpStatus;
    private long _contentLength;
    private long _requestContentLength;
    private ValueTaskAwaiter _writeAwaiter;
    private ValueTaskAwaiter<int> _readAwaiter;
    private TaskAwaiter<TcpServerConnection?> _dialAwaiter;
    private bool _h2;
    private string? _authority;
    private bool _isHttps;
    private Request? _h2Request;
    private H3H2FastForward? _h2Fwd;
    private Http3StreamState? _h2State;
    private CancellationTokenSource? _h2Cts;
    private CancellationTokenSource? _h2LinkedCts;

    private H3FlatRequestRunner() => _continue = Step;

    internal static int Created => RunnerPool.Created;

    internal static int Pooled => RunnerPool.Pooled;

    internal static long Completions;

    internal static long Handoffs;

    /// <summary>Number of times a pooled runner reused its <see cref="Request" /> instance.</summary>
    internal static long RequestReuses;

    /// <summary>Test seam invoked after the H3->H2 forward returns, before the client write.</summary>
    internal static Action<H3H2FastForward>? AfterForwardForTest;

    /// <summary>Last runner that started a request. Test hook for pooling reuse assertions.</summary>
    internal static H3FlatRequestRunner? LastStartedForTest;

    internal static bool CanAttempt(ProxyServer server, ProxyEndPoint endPoint, BeforeQuicAuthenticateEventArgs auth) =>
        !server.NeedsHttpInterception(endPoint)
        && !server.ProxyAuthenticationRequired
        && !server.EnableRfc8441
        && !server.EnableQpackDynamicTable
        && server.ReverseProxy == null
        && server.LiteAccessLogSink == null
        && H3SessionlessDispatch.AllowsSessionless(server, endPoint)
        && auth.UpstreamHttpProtocol is UpstreamHttpProtocol.Http11 or UpstreamHttpProtocol.Http2
        && !Http3OriginBridge.FlatOriginTimeoutActive(
            server.RequestTimeoutSeconds, server.IdleReadTimeoutSeconds, server.ResponseHeaderTimeoutSeconds);

    internal static bool TryTake(out H3FlatRequestRunner runner)
    {
        if (!RunnerPool.TryTake(out runner))
        {
            return false;
        }

        // The two flags that decide whether this instance may be used and settled are cleared on the rent, which is the
        // only place a pooled instance is handed out.
        runner._returned = 0;
        runner._settled = 0;
        return true;
    }

    /// <summary>Returns a runner <see cref="TryTake"/> handed out but never started.</summary>
    internal static void ReturnUnused(H3FlatRequestRunner runner) => runner.ReturnToPool();

    internal void Begin(Http3Connection connection, Http3QuicStream stream, CancellationToken cancellationToken)
    {
        LastStartedForTest = this;
        _connection = connection;
        _stream = stream;
        _token = cancellationToken;
        _headers = null;
        _requestHeaders = null;
        _origin = null;
        _qpack = null;
        _body = null;
        _filled = 0;
        _frameHeader = 0;
        _frameLength = -1;
        _qpackLength = 0;
        _bodyLength = 0;
        _bodyFilled = 0;
        _attempt = 0;
        _phase = 0;
        _qpackRented = false;
        _bodyRented = false;
        _closeOrigin = false;
        _chunked = false;
        _streamPost = false;
        _responseWritten = false;
        _clientSettled = 0;
        _responseReady = 0;
        _haveStatus = false;
        _originEof = false;
        _requestEndWaited = false;
        ReturnEndScratch();
        _httpStatus = 0;
        _contentLength = -1;
        _requestContentLength = -1;
        _writeAwaiter = default;
        _readAwaiter = default;
        _dialAwaiter = default;
        _h2 = false;
        _authority = null;
        _isHttps = false;
        _h2Cts = null;
        _h2LinkedCts = null;
        try
        {
            ReadFrame();
        }
        catch (Exception ex)
        {
            FailOrRetryOrigin(ex);
        }
    }

    private void Step()
    {
        try
        {
            switch (_phase)
            {
                case PhaseRead:
                    OnFrameRead(_readAwaiter.GetResult());
                    break;
                case PhaseDial:
                    OnDial(_dialAwaiter.GetResult());
                    break;
                case PhaseWrite:
                    _writeAwaiter.GetResult();
                    _writeAwaiter = default;
                    AfterOriginWrite();
                    break;
                case PhaseOrigin:
                    OnOriginRead(_readAwaiter.GetResult());
                    break;
                case PhaseBody:
                    OnBodyRead(_readAwaiter.GetResult());
                    break;
                case PhaseClient:
                    _writeAwaiter.GetResult();
                    _writeAwaiter = default;
                    Succeed();
                    break;
                case PhaseComplex:
                    _writeAwaiter.GetResult();
                    _writeAwaiter = default;
                    Succeed();
                    break;
                case PhaseRequestEnd:
                    OnRequestEndRead(_readAwaiter.GetResult());
                    break;
            }
        }
        catch (Exception ex)
        {
            FailOrRetryOrigin(ex);
        }
    }

    private void ReadFrame()
    {
        if (TryTakeFrame())
        {
            AcceptFrame();
            return;
        }

        var mem = Writable();
        if (mem.Length == 0)
        {
            Fail(new Http3ConnectionException(Http3ErrorCode.ExcessiveLoad, "HTTP/3 headers frame exceeds the field section limit."));
            return;
        }

        var read = _stream.ReadCore(mem, _token);
        if (read.IsCompletedSuccessfully)
        {
            OnFrameRead(read.GetAwaiter().GetResult());
            return;
        }

        _phase = PhaseRead;
        _readAwaiter = read.GetAwaiter();
        _readAwaiter.UnsafeOnCompleted(_continue);
    }

    private void OnFrameRead(int count)
    {
        _readAwaiter = default;
        _phase = 0;
        if (count > 0)
            _filled += count;
        if (count == 0 && _filled == 0)
        {
            Handoff(null);
            return;
        }

        if (count == 0 && !TryTakeFrame())
        {
            Fail(new Http3ConnectionException(Http3ErrorCode.FrameError, "HTTP/3 headers frame ended early."));
            return;
        }

        if (!TryTakeFrame())
        {
            ReadFrame();
            return;
        }

        AcceptFrame();
    }

    private bool TryTakeFrame(int maxPayload = -1)
    {
        if (_filled < 2)
            return false;
        // One pass over the buffered header, in place: the two varints are decoded straight out of the read buffer, so a
        // frame header costs no rent, no span construction per varint, and no second decode of the same bytes.
        if (!FrameCodec.ReadFrameHeader(_buf.AsSpan(0, _filled), out var type, out var length, out var header))
            return false;
        if (length > int.MaxValue)
            return false;
        var total = header + (int)length;
        var limit = maxPayload > 0 ? maxPayload : FieldLimit();
        if ((long)length > limit)
            throw new Http3ConnectionException(Http3ErrorCode.ExcessiveLoad, "HTTP/3 headers frame exceeds the field section limit.");
        if (_buf.Length < total)
        {
            Grow(total);
            return false;
        }

        if (_filled < total)
            return false;
        _frameHeader = header;
        _frameLength = (int)length;
        _frameType = type;
        return true;
    }

    private ulong _frameType;

    private int FieldLimit()
    {
        var configured = _connection.ServerForRunner.MaxDecodedHeaderListBytes;
        return configured > 0 ? configured : (int)Math.Min(Http3Frame.DefaultMaxPayloadBytes, int.MaxValue);
    }

    private Memory<byte> Writable()
    {
        if (_frameLength >= 0)
        {
            var need = _frameHeader + _frameLength;
            if (_buf.Length < need)
                Grow(need);
        }
        else if (_filled + 8 > _buf.Length)
        {
            Grow(_filled + 64);
        }

        return _buf.AsMemory(_filled, _buf.Length - _filled);
    }

    private void Grow(int need)
    {
        if (_buf.Length >= need)
            return;
        var next = ArrayPool<byte>.Shared.Rent(Math.Max(need, _buf.Length * 2));
        _buf.AsSpan(0, _filled).CopyTo(next);
        if (_wide)
            ArrayPool<byte>.Shared.Return(_buf);
        _buf = next;
        _wide = true;
    }

    private void AcceptFrame()
    {
        if (_frameType != Http3FrameType.Headers)
        {
            HandoffFrame();
            return;
        }

        var headersOnly = _stream.IsAtReadEnd && _filled == _frameHeader + _frameLength;
        _headers = Http3RequestStream.RentHeaderList();
        try
        {
            QpackDecoder.DecodeInto(_buf.AsMemory(_frameHeader, _frameLength), context: null, _headers, _connection.AuthorityCache, _token);
        }
        catch (Exception ex) when (ex is Http3ConnectionException or Http3StreamException)
        {
            Http3RequestStream.ReturnHeaderList(_headers);
            _headers = null;
            HandoffFrame();
            return;
        }

        var (method, scheme, authority, path, protocol) = Http3RequestStream.ExtractPseudoHeaders(_headers);
        var contentLengthKind = TryGetRequestContentLength(_headers, out var requestContentLength);
        var hasTransferEncoding = HasTransferEncoding(_headers);
        var isH2 = _connection.AuthForRunner.UpstreamHttpProtocol == UpstreamHttpProtocol.Http2;
        // The H3->H2 flat path buffers the whole request body before the origin write, so it can only
        // claim a known-length POST/PUT body within the small-body cap. A larger or unknown-length
        // (chunked) body is handed to the session path instead of being silently dropped.
        var smallBody = isH2
            && method is "POST" or "PUT"
            && H3SessionlessDispatch.TrySmallContentLength(_headers, out _);
        var streamingPost = !headersOnly
            && method is "POST" or "PUT"
            && protocol is null
            && authority is not null
            && path is not null
            && contentLengthKind != ContentLengthKind.Invalid
            && !hasTransferEncoding
            && !Http3RequestStream.DeclaresDecompressibleBody(_connection.ServerForRunner, _headers);
        // HEADERS can arrive before FIN. Handing that GET off maps a dead origin to 502, while the
        // same request with FIN already present stays here and answers 503 after one retry.
        if (!_requestEndWaited
            && !_stream.IsAtReadEnd
            && _filled == _frameHeader + _frameLength
            && method is "GET" or "HEAD" or "DELETE" or "OPTIONS"
            && protocol is null
            && authority is not null
            && path is not null
            && contentLengthKind is ContentLengthKind.None or ContentLengthKind.Zero
            && !hasTransferEncoding
            && !Http3RequestStream.DeclaresDecompressibleBody(_connection.ServerForRunner, _headers))
        {
            _requestEndWaited = true;
            WaitForRequestEnd();
            return;
        }

        if ((!headersOnly && !streamingPost)
            || (isH2 && !headersOnly && !smallBody)
            || method is null
            || authority is null
            || path is null
            || protocol is not null
            || Http3RequestStream.DeclaresDecompressibleBody(_connection.ServerForRunner, _headers)
            || contentLengthKind == ContentLengthKind.Invalid
            || hasTransferEncoding
            || (contentLengthKind == ContentLengthKind.Positive && !streamingPost)
            || (!streamingPost && method is not ("GET" or "HEAD" or "DELETE" or "OPTIONS")))
        {
            Http3RequestStream.ReturnHeaderList(_headers);
            _headers = null;
            HandoffFrame();
            return;
        }

        _streamPost = streamingPost;
        _requestContentLength = streamingPost && contentLengthKind == ContentLengthKind.Positive
            ? requestContentLength
            : -1;
        _method = method;
        _path = path.StartsWith('/') ? path : "/" + path;
        _authority = authority;
        _isHttps = string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase);
        if (isH2)
        {
            StartH2();
            return;
        }
        _target = Http3OriginBridge.ResolveFlatOriginTarget(
            _connection.EndPointForRunner, authority, _isHttps, _connection.AuthorityCache);
        OpenOrigin();
    }

    private void WaitForRequestEnd()
    {
        var scratch = ArrayPool<byte>.Shared.Rent(16);
        _endScratch = scratch;
        var read = _stream.ReadCore(scratch.AsMemory(0, 16), _token);
        if (read.IsCompletedSuccessfully)
        {
            OnRequestEndRead(read.GetAwaiter().GetResult());
            return;
        }

        _phase = PhaseRequestEnd;
        _readAwaiter = read.GetAwaiter();
        _readAwaiter.UnsafeOnCompleted(_continue);
    }

    private void OnRequestEndRead(int count)
    {
        _readAwaiter = default;
        _phase = 0;
        var scratch = _endScratch;
        _endScratch = null;
        try
        {
            if (count > 0)
            {
                if (scratch != null)
                {
                    _stream.Unread(scratch.AsSpan(0, count));
                }

                ReturnLists();
                HandoffFrame();
                return;
            }

            ReturnLists();
            AcceptFrame();
        }
        finally
        {
            if (scratch != null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    private void ReturnEndScratch()
    {
        var scratch = _endScratch;
        _endScratch = null;
        if (scratch != null)
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private enum ContentLengthKind
    {
        None,
        Zero,
        Positive,
        Invalid,
    }

    private static ContentLengthKind TryGetRequestContentLength(
        List<(string Name, string Value)> headers, out long length)
    {
        length = -1;
        var found = false;
        foreach (var (name, value) in headers)
        {
            if (!name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (found || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                return ContentLengthKind.Invalid;
            found = true;
            length = parsed;
        }

        if (!found)
            return ContentLengthKind.None;
        return length == 0 ? ContentLengthKind.Zero : ContentLengthKind.Positive;
    }

    private static bool HasTransferEncoding(List<(string Name, string Value)> headers)
    {
        foreach (var (name, _) in headers)
        {
            if (name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private void OpenOrigin()
    {
        if (_attempt == 0
            && Http3OriginBridge.TryRentFlatOrigin(_connection.ClientConnection, _connection.ServerForRunner, _target, out var rented)
            && rented != null)
        {
            _origin = rented;
            WriteOrigin();
            return;
        }

        var dial = Http3OriginBridge.DialFlatOriginAsync(
            _connection.ServerForRunner, _connection.ClientConnection, _target, _connection.AuthForRunner, _token,
            _connection.EndPointForRunner);
        if (dial.IsCompletedSuccessfully)
        {
            OnDial(dial.GetAwaiter().GetResult());
            return;
        }

        _phase = PhaseDial;
        _dialAwaiter = dial.GetAwaiter();
        _dialAwaiter.OnCompleted(_continue);
    }

    private void OnDial(TcpServerConnection? connection)
    {
        _dialAwaiter = default;
        _phase = 0;
        _origin = connection ?? throw new InvalidOperationException("The HTTP/1.1 origin connection was not established.");
        Http3OriginBridge.RememberFlatOrigin(_connection.ClientConnection, _target, _origin);
        Http3OriginBridge.RememberEndpointPoolKey(
            _connection.EndPointForRunner, _connection.AuthForRunner, _connection.ServerForRunner, _target, _origin);
        WriteOrigin();
    }

    private void WriteOrigin()
    {
        var builder = HeaderBuilder.Rent();
        _requestHeaders = builder;
        Http3OriginBridge.WriteFlatRequest(
            builder, _method, _path, _target.HostHeader, _headers!, _streamPost && _requestContentLength < 0);
        var segment = builder.GetBuffer();
        var write = _origin!.Stream.Transport.WriteAsync(segment.AsMemory(), _token);
        if (write.IsCompletedSuccessfully)
        {
            write.GetAwaiter().GetResult();
            AfterOriginWrite();
            return;
        }

        _phase = PhaseWrite;
        _writeAwaiter = write.GetAwaiter();
        _writeAwaiter.UnsafeOnCompleted(_continue);
    }

    private void AfterOriginWrite()
    {
        if (_requestHeaders != null)
        {
            HeaderBuilder.Return(_requestHeaders);
            _requestHeaders = null;
        }

        if (_streamPost)
        {
            var pending = StreamPostAsync();
            if (pending.IsCompletedSuccessfully)
            {
                pending.GetAwaiter().GetResult();
                Succeed();
                return;
            }

            pending.ContinueWith(
                static (task, state) =>
                {
                    var self = (H3FlatRequestRunner)state!;
                    if (task.IsFaulted)
                        self.Fail(task.Exception!.GetBaseException());
                    else
                        self.Succeed();
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return;
        }

        ReadOrigin();
    }

    private void ReadOrigin()
    {
        var stream = _origin!.Stream;
        if (Http3OriginBridge.HeaderBlockReady(stream))
        {
            if (TryConsumeOriginHeaders())
                return;
            if (_originEof)
            {
                OnOriginClosed();
                return;
            }
        }

        if (!stream.TryPrepareFill(out var window))
        {
            OnOriginClosed();
            return;
        }

        var read = stream.Transport.ReadAsync(window, _token);
        if (read.IsCompletedSuccessfully)
        {
            OnOriginRead(read.GetAwaiter().GetResult());
            return;
        }

        _phase = PhaseOrigin;
        _readAwaiter = read.GetAwaiter();
        _readAwaiter.UnsafeOnCompleted(_continue);
    }

    private void OnOriginRead(int count)
    {
        _readAwaiter = default;
        _phase = 0;
        var stream = _origin!.Stream;
        if (count > 0)
            stream.CommitDirectFill(count);
        else
            stream.MarkTransportClosed();

        if (Http3OriginBridge.HeaderBlockReady(stream))
        {
            if (TryConsumeOriginHeaders())
                return;
            if (_originEof)
            {
                OnOriginClosed();
                return;
            }
        }

        if (count == 0 || stream.IsClosed)
        {
            OnOriginClosed();
            return;
        }

        ReadOrigin();
    }

    private bool TryConsumeOriginHeaders()
    {
        if (!_haveStatus)
        {
            var statusTask = _origin!.Stream.ReadResponseStatus(_token);
            if (!statusTask.IsCompletedSuccessfully)
            {
                // HeaderBlockReady already saw a finished head, so the status line is in the
                // buffer. If it is not, keep reading instead of blocking the fill.
                return false;
            }

            if (!TakeOriginStatus(statusTask.Result))
            {
                return false;
            }
        }

        if (!H3H1QpackResponseReader.TryReadBuffered(_origin!.Stream, _httpStatus, qpackContext: null, out var parsed)
            || parsed is null)
        {
            return false;
        }

        _qpack = parsed.Value.QpackHeaders;
        _qpackLength = parsed.Value.QpackLength;
        _qpackRented = parsed.Value.QpackRented;
        _contentLength = parsed.Value.ContentLength;
        _chunked = parsed.Value.IsChunked;
        _closeOrigin = parsed.Value.ConnectionClose;
        var mayHaveBody = Http3OriginBridge.ResponseMayHaveBody(
            _httpStatus, _method, _contentLength, _chunked, _closeOrigin);
        if (!mayHaveBody)
        {
            WriteClient(ReadOnlyMemory<byte>.Empty);
            return true;
        }

        if (!_chunked && _contentLength >= 0 && _contentLength <= 64 * 1024)
        {
            _bodyLength = (int)_contentLength;
            _body = _connection.ServerForRunner.BufferPool.GetBuffer(_bodyLength);
            _bodyRented = true;
            ReadBody();
            return true;
        }

        StartComplex();
        return true;
    }

    private bool TakeOriginStatus(ResponseStatusInfo? status)
    {
        if (status == null)
        {
            _originEof = true;
            return false;
        }

        _haveStatus = true;
        _httpStatus = status.Value.StatusCode;
        return true;
    }

    private void OnOriginClosed()
    {
        Http3OriginBridge.ReleaseFlatOrigin(_connection.ServerForRunner, _origin, true);
        _origin = null;
        _haveStatus = false;
        _originEof = false;
        if (_attempt == 0 && _method is "GET" or "HEAD" or "DELETE" or "OPTIONS")
        {
            _attempt = 1;
            OpenOrigin();
            return;
        }

        WriteStatus(503);
    }

    private void ReadBody()
    {
        var stream = _origin!.Stream;
        while (_bodyFilled < _bodyLength)
        {
            var unread = stream.UnreadCount;
            if (unread > 0)
            {
                var take = Math.Min(unread, _bodyLength - _bodyFilled);
                if (!stream.TryCopyAvailableExact(_body.AsSpan(_bodyFilled, take)))
                    break;
                _bodyFilled += take;
                continue;
            }

            var read = stream.Transport.ReadAsync(_body.AsMemory(_bodyFilled, _bodyLength - _bodyFilled), _token);
            if (!read.IsCompletedSuccessfully)
            {
                _phase = PhaseBody;
                _readAwaiter = read.GetAwaiter();
                _readAwaiter.UnsafeOnCompleted(_continue);
                return;
            }

            var count = read.GetAwaiter().GetResult();
            if (count == 0)
                break;
            _bodyFilled += count;
        }

        if (_bodyFilled != _bodyLength)
        {
            _closeOrigin = true;
            _bodyLength = _bodyFilled;
        }

        WriteClient(_bodyLength == 0 ? ReadOnlyMemory<byte>.Empty : _body.AsMemory(0, _bodyLength));
    }

    private void OnBodyRead(int count)
    {
        _readAwaiter = default;
        _phase = 0;
        if (count == 0)
        {
            _closeOrigin = true;
            _bodyLength = _bodyFilled;
            WriteClient(_bodyLength == 0 ? ReadOnlyMemory<byte>.Empty : _body.AsMemory(0, _bodyLength));
            return;
        }

        _bodyFilled += count;
        ReadBody();
    }

    private void WriteClient(ReadOnlyMemory<byte> body)
    {
        if (_qpack == null)
        {
            WriteStatus(503);
            return;
        }

        var qpackLen = _qpackLength > 0 && _qpackLength <= _qpack.Length ? _qpackLength : _qpack.Length;
        var packed = 16 + qpackLen + (body.Length > 0 ? 16 + body.Length : 0);
        var wire = ArrayPool<byte>.Shared.Rent(Math.Max(packed, 64));
        try
        {
            var n = FrameCodec.Write(wire, Http3FrameType.Headers, _qpack.AsSpan(0, qpackLen));
            if (body.Length > 0)
                n += FrameCodec.Write(wire.AsSpan(n), Http3FrameType.Data, body.Span);
            var write = _stream.WriteAsync(wire.AsMemory(0, n), completeWrites: true, _token);
            if (write.IsCompletedSuccessfully)
            {
                write.GetAwaiter().GetResult();
                Succeed();
                return;
            }

            _phase = PhaseClient;
            _pendingWire = wire;
            wire = null;
            _writeAwaiter = write.GetAwaiter();
            _writeAwaiter.UnsafeOnCompleted(_continue);
        }
        finally
        {
            if (wire != null)
                ArrayPool<byte>.Shared.Return(wire);
        }
    }

    private byte[]? _pendingWire;

    private void WriteStatus(int status)
    {
        _qpack = H3SessionlessDispatch.StatusBlock(status);
        _qpackLength = _qpack.Length;
        _qpackRented = false;
        _closeOrigin = true;
        WriteClient(ReadOnlyMemory<byte>.Empty);
    }

    private void StartComplex()
    {
        var pending = FinishComplexAsync();
        if (pending.IsCompletedSuccessfully)
        {
            pending.GetAwaiter().GetResult();
            Succeed();
            return;
        }

        _phase = PhaseComplex;
        _writeAwaiter = pending.GetAwaiter();
        _writeAwaiter.UnsafeOnCompleted(_continue);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FinishComplexAsync()
    {
        var server = _connection.ServerForRunner;
        var origin = _origin;
        var close = _closeOrigin;
        var qpack = _qpack;
        var qpackLen = _qpackLength;
        _qpack = null;
        _origin = null;
        try
        {
            if (qpack == null || origin == null)
            {
                await Http3RequestStream.SendPreencodedResponseAsync(
                    _stream, H3SessionlessDispatch.StatusBlock(503), ReadOnlyMemory<byte>.Empty, null, _token).ConfigureAwait(false);
                close = true;
                return;
            }

            var chunked = _chunked;
            var contentLength = _contentLength;
            Func<Stream, CancellationToken, Task> copy = async (_, ct) =>
            {
                var trailing = new HeaderCollection();
                using var limited = new LimitedStream(origin.Stream, server.BufferPool, chunked, contentLength, trailing);
                // Coalesce consecutive origin reads into one DATA frame. A known-length body fills the
                // largest SOH rent (64 KiB) before writing, matching the streamed known-length path; a
                // chunked body keeps the 16 KiB relay unit so small chunks are not held back. The frame
                // header is written in front of the payload in the same buffer, so each frame is one
                // contiguous stream write with no copy and one connection-gate acquisition.
                var frameBytes = chunked ? Http3Frame.RelayUnitBytes : H3DataWire.MaxPayload;
                var returnBuffer = server.BufferPool.ReturnBuffer;
                var buffer = server.BufferPool.GetBuffer(H3DataWire.BufferBytes);
                var handedOff = false;
                try
                {
                    var filled = 0;
                    while (true)
                    {
                        var read = await limited.ReadAsync(
                            buffer.AsMemory(H3DataWire.HeaderReserve + filled, frameBytes - filled), ct)
                            .ConfigureAwait(false);
                        if (read == 0)
                        {
                            if (filled > 0)
                            {
                                if (filled >= OwnedRelayWriteThreshold)
                                {
                                    handedOff = true;
                                    await WriteOwnedRelayAsync(buffer, filled, returnBuffer, ct).ConfigureAwait(false);
                                    buffer = server.BufferPool.GetBuffer(H3DataWire.BufferBytes);
                                    handedOff = false;
                                }
                                else
                                {
                                    await WriteRelayDataAsync(buffer, filled, ct).ConfigureAwait(false);
                                }
                            }

                            break;
                        }

                        filled += read;
                        if (filled == frameBytes)
                        {
                            // A full frame is at least OwnedRelayWriteThreshold, so it always takes the owned-relay path.
                            handedOff = true;
                            await WriteOwnedRelayAsync(buffer, filled, returnBuffer, ct).ConfigureAwait(false);
                            buffer = server.BufferPool.GetBuffer(H3DataWire.BufferBytes);
                            handedOff = false;

                            filled = 0;
                        }
                    }

                    await limited.Finish().ConfigureAwait(false);
                }
                finally
                {
                    if (!handedOff)
                        server.BufferPool.ReturnBuffer(buffer);
                }
            };
            await Http3RequestStream.SendPreencodedResponseAsync(
                _stream, qpack, ReadOnlyMemory<byte>.Empty, copy, _token, qpackLength: qpackLen).ConfigureAwait(false);
            if (origin.Stream.IsClosed)
                close = true;
        }
        finally
        {
            if (_qpackRented && qpack != null)
            {
                // No wipe: this block is the origin's response header text, which is already on the wire in clear in a
                // QPACK literal and is not a secret. Clearing a pooled array that is about to be handed to the pool's
                // own consumer cost a pass over every response.
                ArrayPool<byte>.Shared.Return(qpack);
                _qpackRented = false;
            }

            if (origin != null)
            {
                Http3OriginBridge.ReleaseFlatOrigin(server, origin, close);
                if (!close)
                    Http3OriginBridge.RememberFlatOrigin(_connection.ClientConnection, _target, origin);
            }
        }
    }

    // A relay frame at or above this size hands its buffer to the stream instead of copying it. A smaller tail
    // (for example the 40-byte remainder of a 256 KiB body) keeps the copying write and its buffer.
    private const int OwnedRelayWriteThreshold = 4096;

    private async ValueTask WriteRelayDataAsync(byte[] buffer, int payloadLength, CancellationToken ct)
    {
        var start = H3DataWire.PrefixDataHeader(buffer, payloadLength);
        await _stream.WriteCore(buffer.AsMemory(start, H3DataWire.HeaderReserve - start + payloadLength), ct)
            .ConfigureAwait(false);
    }

    private async ValueTask WriteOwnedRelayAsync(byte[] buffer, int payloadLength, Action<byte[]> returnBuffer, CancellationToken ct)
    {
        var start = H3DataWire.PrefixDataHeader(buffer, payloadLength);
        await _stream.WriteOwnedAsync(buffer, start, H3DataWire.HeaderReserve - start + payloadLength, completeWrites: false, returnBuffer, ct)
            .ConfigureAwait(false);
    }

    private void HandoffFrame()
    {
        var total = _frameHeader + _frameLength;
        if (_filled > total)
            _stream.Unread(_buf.AsSpan(total, _filled - total));
        Handoff(CopyFrame());
    }

    private Http3Frame CopyFrame()
    {
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(_frameLength, 1));
        _buf.AsSpan(_frameHeader, _frameLength).CopyTo(rented);
        return Http3Frame.FromRented(_frameType, rented, _frameLength);
    }

    private void Handoff(Http3Frame? frame)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
            return;
        Interlocked.Increment(ref Handoffs);
        ReturnLists();
        ReturnEndScratch();
        var connection = _connection;
        var stream = _stream;
        var token = _token;
        ReturnToPool();
        connection.HandoffRequest(stream, frame, token);
    }

    private static readonly byte[] ZeroChunk = "0\r\n\r\n"u8.ToArray();

    private async Task StreamPostAsync()
    {
        ConsumeFrameBytes();
        var originStream = _origin?.Stream;
        var origin = originStream?.Transport;
        if (originStream == null || origin == null)
            return;

        // Headers are already on the origin. One task copies the request body. The other relays
        // the response. Each stream has one reader and one writer.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_token);
        // The body copy is the only reader of this stream while the pump runs. Let its bulk reads publish
        // their continuation inline on the QUIC drain thread, so the origin write runs there instead of
        // after a ThreadPool hop. This applies to both the known-length and the chunked (unknown-length)
        // pump. The copy loop only continues inline while each origin write completes synchronously; the
        // first incomplete write yields back to the pool.
        _stream.InlineReadContinuation = true;
        var pump = _requestContentLength >= 0
            ? CopyH3BodyKnownLengthAsync(_requestContentLength, linked.Token)
            : CopyH3BodyAsChunksAsync(linked.Token);
        var response = RelayOriginResponseAsync(linked.Token);
        _ = pump.ContinueWith(
            static (task, gate) =>
            {
                if (task.IsFaulted || task.IsCanceled)
                    CancelQuiet((CancellationTokenSource)gate!);
            },
            linked,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        _ = response.ContinueWith(
            static (task, gate) =>
            {
                if (task.IsFaulted || task.IsCanceled)
                    CancelQuiet((CancellationTokenSource)gate!);
            },
            linked,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            await Task.WhenAll(pump, response).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
            or OperationCanceledException or AggregateException or Http3StreamException)
        {
            CancelQuiet(linked);
            _closeOrigin = true;
            try
            {
                await Task.WhenAll(pump, response).ConfigureAwait(false);
            }
            catch (Exception stop) when (stop is IOException or SocketException or ObjectDisposedException
                or OperationCanceledException or AggregateException or Http3StreamException)
            {
            }

            if (pump.IsFaulted && pump.Exception?.GetBaseException() is Http3StreamException streamError)
                throw streamError;

            if (!_responseWritten)
                await WriteH3StatusAsync(502).ConfigureAwait(false);
            if (!pump.IsCompletedSuccessfully)
                await DrainH3RequestAsync().ConfigureAwait(false);
        }
    }

    private static void CancelQuiet(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ConsumeBytes(int count)
    {
        if (count <= 0)
            return;
        var rest = _filled - count;
        if (rest > 0)
            Buffer.BlockCopy(_buf, count, _buf, 0, rest);
        _filled = rest;
    }

    private void ConsumeFrameBytes()
    {
        var total = _frameHeader + Math.Max(_frameLength, 0);
        if ((uint)total > (uint)_filled)
            return;
        ConsumeBytes(total);
        _frameHeader = 0;
        _frameLength = -1;
    }

    private async ValueTask<Http3Frame.FrameHeader?> ReadBodyFrameHeaderAsync(CancellationToken token)
    {
        while (true)
        {
            if (_filled >= 2
                && FrameCodec.ReadFrameHeader(_buf.AsSpan(0, _filled), out var type, out var length, out var header))
            {
                if (length > int.MaxValue)
                    throw new Http3ConnectionException(Http3ErrorCode.FrameError, "HTTP/3 frame length does not fit.");
                ConsumeBytes(header);
                return new Http3Frame.FrameHeader { Type = type, Length = (long)length };
            }

            var mem = _buf.AsMemory(_filled, _buf.Length - _filled);
            var n = await _stream.ReadCore(mem, token).ConfigureAwait(false);
            if (n == 0)
            {
                if (_filled == 0)
                    return null;
                throw new Http3ConnectionException(Http3ErrorCode.FrameError,
                    "Unexpected end of stream reading frame header.");
            }

            _filled += n;
        }
    }

    private async ValueTask CopyBodyPayloadToOriginAsync(long length, Stream origin, CancellationToken token)
    {
        var remaining = length;
        if (remaining > 0 && _filled > 0)
        {
            var take = (int)Math.Min(_filled, remaining);
            var write = origin.WriteAsync(_buf.AsMemory(0, take), token);
            if (!write.IsCompletedSuccessfully)
                await write.ConfigureAwait(false);
            ConsumeBytes(take);
            remaining -= take;
        }

        if (remaining <= 0)
            return;

        var buffer = ArrayPool<byte>.Shared.Rent(Http3Frame.RelayUnitBytes);
        try
        {
            while (remaining > 0)
            {
                var want = (int)Math.Min(buffer.Length, remaining);
                var filled = 0;
                while (filled < want)
                {
                    var n = await _stream.ReadCore(buffer.AsMemory(filled, want - filled), token).ConfigureAwait(false);
                    if (n == 0)
                        throw new Http3ConnectionException(Http3ErrorCode.FrameError,
                            $"Unexpected end of stream reading frame payload (expected {length}).");
                    filled += n;
                }

                var write = origin.WriteAsync(buffer.AsMemory(0, want), token);
                if (!write.IsCompletedSuccessfully)
                    await write.ConfigureAwait(false);
                remaining -= want;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask DrainBodyFramePayloadAsync(long length, CancellationToken token)
    {
        var remaining = length;
        if (remaining > 0 && _filled > 0)
        {
            var take = (int)Math.Min(_filled, remaining);
            ConsumeBytes(take);
            remaining -= take;
        }

        if (remaining <= 0)
            return;

        var scratch = ArrayPool<byte>.Shared.Rent(Http3Frame.RelayUnitBytes);
        try
        {
            while (remaining > 0)
            {
                var want = (int)Math.Min(scratch.Length, remaining);
                var n = await _stream.ReadCore(scratch.AsMemory(0, want), token).ConfigureAwait(false);
                if (n == 0)
                    throw new Http3ConnectionException(Http3ErrorCode.FrameError,
                        $"Unexpected end of stream reading frame payload (expected {length}).");
                remaining -= n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private async Task CopyH3BodyKnownLengthAsync(long length, CancellationToken token)
    {
        var origin = _origin?.Stream.Transport;
        if (origin == null)
            return;
        var remaining = length;
        try
        {
            while (remaining > 0)
            {
                var header = await ReadBodyFrameHeaderAsync(token).ConfigureAwait(false);
                if (header is null)
                    throw new Http3StreamException(Http3ErrorCode.MessageError, "Request body ended early.");

                if (header.Value.Type != Http3FrameType.Data)
                {
                    if (header.Value.Type == Http3FrameType.Headers)
                        throw new Http3StreamException(Http3ErrorCode.MessageError,
                            "Request trailers arrived before the declared body.");
                    throw new Http3StreamException(Http3ErrorCode.FrameError,
                        $"Unexpected frame type 0x{header.Value.Type:X} in a request body.");
                }

                if (header.Value.Length > remaining)
                    throw new Http3StreamException(Http3ErrorCode.MessageError, "Request body exceeded content-length.");

                if (header.Value.Length > 0)
                {
                    await CopyBodyPayloadToOriginAsync(header.Value.Length, origin, token).ConfigureAwait(false);
                    var flush = origin.FlushAsync(token);
                    if (!flush.IsCompletedSuccessfully)
                        await flush.ConfigureAwait(false);
                    remaining -= header.Value.Length;
                }
            }

            await DrainKnownLengthEndAsync(token).ConfigureAwait(false);

            if (Volatile.Read(ref _responseReady) != 0)
                PublishClientCompletion();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            _closeOrigin = true;
            throw;
        }
    }

    private async Task DrainKnownLengthEndAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var header = await ReadBodyFrameHeaderAsync(token).ConfigureAwait(false);
            if (header is null)
                return;

            if (header.Value.Type == Http3FrameType.Headers)
            {
                await DrainBodyFramePayloadAsync(header.Value.Length, token).ConfigureAwait(false);
                continue;
            }

            if (header.Value.Type != Http3FrameType.Data)
                throw new Http3StreamException(Http3ErrorCode.FrameError,
                    $"Unexpected frame type 0x{header.Value.Type:X} after the declared request body.");

            if (header.Value.Length > 0)
                throw new Http3StreamException(Http3ErrorCode.MessageError, "Request body exceeded content-length.");
        }
    }

    private async Task CopyH3BodyAsChunksAsync(CancellationToken token)
    {
        var origin = _origin?.Stream.Transport;
        if (origin == null)
            return;
        var pending = ArrayPool<byte>.Shared.Rent(RelayPendingBytes);
        var filled = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!TryTakeFrame(1024 * 1024))
                {
                    // Frames already in the buffer coalesce up to the inline chunk budget. Flush
                    // before the next socket read so a short prefix reaches the origin and it can
                    // answer early.
                    if (filled > 0)
                    {
                        await WriteCoalescedChunkAsync(origin, pending, filled).ConfigureAwait(false);
                        await origin.FlushAsync(token).ConfigureAwait(false);
                        filled = 0;
                    }

                    var mem = Writable();
                    if (mem.Length == 0)
                        break;
                    var n = await _stream.ReadCore(mem, token).ConfigureAwait(false);
                    if (n == 0)
                        break;
                    _filled += n;
                    continue;
                }

                if (_frameType != Http3FrameType.Data)
                {
                    if (filled > 0)
                    {
                        await WriteCoalescedChunkAsync(origin, pending, filled).ConfigureAwait(false);
                        await origin.FlushAsync(token).ConfigureAwait(false);
                        filled = 0;
                    }

                    ConsumeFrameBytes();
                    break;
                }

                if (_frameLength > 0)
                {
                    var payload = _buf.AsMemory(_frameHeader, _frameLength);
                    if (payload.Length > MaxInlineChunkPayload)
                    {
                        if (filled > 0)
                        {
                            await WriteCoalescedChunkAsync(origin, pending, filled).ConfigureAwait(false);
                            filled = 0;
                        }

                        await WriteH1ChunkAsync(origin, payload).ConfigureAwait(false);
                        await origin.FlushAsync(token).ConfigureAwait(false);
                    }
                    else
                    {
                        if (filled > 0 && filled + payload.Length > MaxInlineChunkPayload)
                        {
                            await WriteCoalescedChunkAsync(origin, pending, filled).ConfigureAwait(false);
                            await origin.FlushAsync(token).ConfigureAwait(false);
                            filled = 0;
                        }

                        payload.CopyTo(pending.AsMemory(ChunkHeaderMax + filled));
                        filled += payload.Length;
                        if (filled >= MaxInlineChunkPayload)
                        {
                            await WriteCoalescedChunkAsync(origin, pending, filled).ConfigureAwait(false);
                            await origin.FlushAsync(token).ConfigureAwait(false);
                            filled = 0;
                        }
                    }
                }

                ConsumeFrameBytes();
            }

            if (filled > 0)
                await WriteCoalescedChunkAsync(origin, pending, filled).ConfigureAwait(false);

            // Terminate the origin body before this pump reports the exchange complete. Publishing
            // first (FIN + the completion counter) let a waiter observe a finished exchange while the
            // origin still owed a chunk terminator: it read a truncated chunked body and closed the
            // connection instead of pooling it, so the next stream had to redial.
            await origin.WriteAsync(ZeroChunk, token).ConfigureAwait(false);
            await origin.FlushAsync(token).ConfigureAwait(false);

            // Only now is the exchange finished on both sides. Publish it, and leave the wrapper to
            // ReleaseClientStream: this pump still reads that stream, so disposing it here would hand
            // the pooled wrapper to another request mid-exchange.
            if (Volatile.Read(ref _responseReady) != 0)
                PublishClientCompletion();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            _closeOrigin = true;
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pending);
        }
    }

    private async Task DrainH3RequestAsync()
    {
        while (!_token.IsCancellationRequested)
        {
            if (!TryTakeFrame(1024 * 1024))
            {
                var mem = Writable();
                if (mem.Length == 0)
                    return;
                var n = await _stream.ReadCore(mem, _token).ConfigureAwait(false);
                if (n == 0)
                    return;
                _filled += n;
                continue;
            }

            ConsumeFrameBytes();
            if (_stream.IsAtReadEnd && _filled == 0)
                return;
        }
    }

    private async Task RelayOriginResponseAsync(CancellationToken token)
    {
        var stream = _origin?.Stream;
        if (stream == null)
            return;
        try
        {
            var status = await stream.ReadResponseStatus(token).ConfigureAwait(false);
            if (status == null)
            {
                _closeOrigin = true;
                await WriteH3StatusAsync(503).ConfigureAwait(false);
                return;
            }

            _haveStatus = true;
            _httpStatus = status.Value.StatusCode;
            var parsed = await H3H1QpackResponseReader.TryReadAsync(stream, _httpStatus, qpackContext: null, token)
                .ConfigureAwait(false);
            if (parsed == null)
            {
                _closeOrigin = true;
                await WriteH3StatusAsync(502).ConfigureAwait(false);
                return;
            }

            _qpack = parsed.Value.QpackHeaders;
            _qpackLength = parsed.Value.QpackLength;
            _qpackRented = parsed.Value.QpackRented;
            _contentLength = parsed.Value.ContentLength;
            _chunked = parsed.Value.IsChunked;
            _closeOrigin = parsed.Value.ConnectionClose;
            var mayHaveBody = Http3OriginBridge.ResponseMayHaveBody(
                _httpStatus, _method, _contentLength, _chunked, _closeOrigin);
            if (!mayHaveBody || _contentLength == 0)
            {
                await WriteH3BodyAsync(ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
                return;
            }

            if (_chunked || _contentLength < 0)
            {
                await RelayChunkedResponseAsync(token).ConfigureAwait(false);
                return;
            }

            if (_contentLength <= CoalescedResponseBytes)
            {
                var length = (int)_contentLength;
                var body = ArrayPool<byte>.Shared.Rent(Math.Max(length, 1));
                try
                {
                    var got = await ReadKnownBodyAsync(stream, body.AsMemory(0, length), token).ConfigureAwait(false);
                    if (got != length)
                        _closeOrigin = true;
                    await WriteH3BodyAsync(body.AsMemory(0, got)).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(body);
                }

                return;
            }

            await WriteH3HeadersAsync(completeWrites: false).ConfigureAwait(false);
            await StreamKnownBodyAsync(stream, _contentLength, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            _closeOrigin = true;
            if (!_responseWritten)
                await WriteH3StatusAsync(502).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Relays a chunked or unknown-length origin response body to the client as HTTP/3 DATA
    ///     frames. The origin body is decoded through <see cref="LimitedStream" /> and streamed
    ///     through the same pre-encoded response writer the complex path uses, so the client
    ///     receives the full body instead of an empty one.
    /// </summary>
    private async Task RelayChunkedResponseAsync(CancellationToken token)
    {
        var server = _connection.ServerForRunner;
        var origin = _origin!;
        var chunked = _chunked;
        var contentLength = _contentLength;
        Func<Stream, CancellationToken, Task> copy = async (_, ct) =>
        {
            var trailing = new HeaderCollection();
            using var limited = new LimitedStream(origin.Stream, server.BufferPool, chunked, contentLength, trailing);
            var frameBytes = chunked ? Http3Frame.RelayUnitBytes : H3DataWire.MaxPayload;
            var buffer = server.BufferPool.GetBuffer(H3DataWire.BufferBytes);
            try
            {
                var filled = 0;
                while (true)
                {
                    var read = await limited.ReadAsync(
                        buffer.AsMemory(H3DataWire.HeaderReserve + filled, frameBytes - filled), ct)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        if (filled > 0)
                            await WriteRelayDataAsync(buffer, filled, ct).ConfigureAwait(false);
                        break;
                    }

                    filled += read;
                    if (filled == frameBytes)
                    {
                        await WriteRelayDataAsync(buffer, filled, ct).ConfigureAwait(false);
                        filled = 0;
                    }
                }

                await limited.Finish().ConfigureAwait(false);
            }
            finally
            {
                server.BufferPool.ReturnBuffer(buffer);
            }
        };

        // The response is committed once the HEADERS frame is written, so a mid-body failure must
        // not try to write a second status block. The completion flag is published only after the
        // whole body is on the wire so the request pump cannot FIN the stream early.
        MarkResponseWritten(complete: false);
        await Http3RequestStream.SendPreencodedResponseAsync(
            _stream, _qpack!, ReadOnlyMemory<byte>.Empty, copy, token, qpackLength: _qpackLength)
            .ConfigureAwait(false);
        if (origin.Stream.IsClosed)
            _closeOrigin = true;
        Volatile.Write(ref _responseReady, 1);
    }

    private async Task<int> ReadKnownBodyAsync(HttpStream stream, Memory<byte> dest, CancellationToken token)
    {
        var got = 0;
        while (got < dest.Length)
        {
            var unread = stream.UnreadCount;
            if (unread > 0)
            {
                var take = Math.Min(unread, dest.Length - got);
                if (!stream.TryCopyAvailableExact(dest.Span.Slice(got, take)))
                    break;
                got += take;
                continue;
            }

            var n = await stream.Transport.ReadAsync(dest.Slice(got), token).ConfigureAwait(false);
            if (n <= 0)
                break;
            got += n;
        }

        return got;
    }

    // 64 KiB is the largest single SOH rent (<= 65,536 B), so the coalescing buffer never lands on
    // the LOH. The chunk framing (hex length line + trailing CRLF) is reserved out of the same
    // budget so a coalesced chunk is written from one buffer with no second copy.
    internal const int CoalescedResponseBytes = 64 * 1024;
    internal const int MaxSohRentBytes = 65_536;
    internal const int ChunkHeaderMax = 10; // 8 hex digits + CRLF
    internal const int ChunkFramingOverhead = ChunkHeaderMax + 2; // + trailing CRLF

    // The pending buffer in CopyH3BodyAsChunksAsync is held across awaits, so it stays at the
    // 16 KiB relay unit instead of the 64 KiB coalescing budget. The chunk framing is reserved out
    // of that budget so a coalesced chunk still fits one buffer with no second copy.
    internal const int RelayPendingBytes = 16 * 1024;
    internal const int MaxInlineChunkPayload = RelayPendingBytes - ChunkFramingOverhead;

    private async Task WriteH3HeadersAsync(bool completeWrites)
    {
        if (_qpack == null)
        {
            await WriteH3StatusAsync(503).ConfigureAwait(false);
            return;
        }

        var qpackLen = _qpackLength > 0 && _qpackLength <= _qpack.Length ? _qpackLength : _qpack.Length;
        var wire = ArrayPool<byte>.Shared.Rent(Math.Max(32 + qpackLen, 64));
        OnBodyWireRentForTest?.Invoke(wire.Length);
        try
        {
            var n = FrameCodec.Write(wire, Http3FrameType.Headers, _qpack.AsSpan(0, qpackLen));
            await _stream.WriteAsync(wire.AsMemory(0, n), completeWrites, _token).ConfigureAwait(false);
            MarkResponseWritten(completeWrites);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(wire);
        }
    }

    private static readonly Action<byte[]> ReturnSharedBuffer = static b => ArrayPool<byte>.Shared.Return(b);

    private async Task StreamKnownBodyAsync(HttpStream stream, long length, CancellationToken token)
    {
        var left = length;
        while (left > 0)
        {
            var buf = ArrayPool<byte>.Shared.Rent(H3DataWire.BufferBytes);
            var handedOff = false;
            try
            {
                var want = (int)Math.Min(H3DataWire.MaxPayload, left);
                int got = await ReadKnownBodyAsync(stream, buf.AsMemory(H3DataWire.HeaderReserve, want), token)
                    .ConfigureAwait(false);
                if (got <= 0)
                {
                    _closeOrigin = true;
                    break;
                }

                left -= got;
                var start = H3DataWire.PrefixDataHeader(buf, got);
                var complete = left == 0;
                handedOff = true;
                await _stream.WriteOwnedAsync(buf, start, H3DataWire.HeaderReserve - start + got, complete, ReturnSharedBuffer, _token)
                    .ConfigureAwait(false);
                MarkResponseWritten(complete);
            }
            finally
            {
                if (!handedOff)
                    ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private async Task WriteH3BodyAsync(ReadOnlyMemory<byte> body)
    {
        if (_qpack == null)
        {
            await WriteH3StatusAsync(503).ConfigureAwait(false);
            return;
        }

        var qpackLen = _qpackLength > 0 && _qpackLength <= _qpack.Length ? _qpackLength : _qpack.Length;
        var packed = 16 + qpackLen + (body.Length > 0 ? 16 + body.Length : 0);
        if (packed > MaxSohRentBytes)
        {
            await WriteH3BodyInSohPiecesAsync(body).ConfigureAwait(false);
            return;
        }

        var wire = ArrayPool<byte>.Shared.Rent(Math.Max(packed, 64));
        OnBodyWireRentForTest?.Invoke(wire.Length);
        try
        {
            var n = FrameCodec.Write(wire, Http3FrameType.Headers, _qpack.AsSpan(0, qpackLen));
            if (body.Length > 0)
                n += FrameCodec.Write(wire.AsSpan(n), Http3FrameType.Data, body.Span);
            await _stream.WriteAsync(wire.AsMemory(0, n), completeWrites: true, _token).ConfigureAwait(false);
            MarkResponseWritten(complete: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(wire);
        }
    }

    /// <summary>
    ///     Writes a response whose HEADERS and DATA frames do not fit one SOH rent. The HEADERS frame
    ///     and the DATA frame header come from small rents and the payload is written in
    ///     <see cref="MaxSohRentBytes" /> pieces, with FIN attached to the last piece, so no rent
    ///     reaches the large-object heap.
    /// </summary>
    private async Task WriteH3BodyInSohPiecesAsync(ReadOnlyMemory<byte> body)
    {
        await WriteH3HeadersAsync(completeWrites: false).ConfigureAwait(false);

        var header = ArrayPool<byte>.Shared.Rent(16);
        OnBodyWireRentForTest?.Invoke(header.Length);
        try
        {
            var headerLength = FrameCodec.WriteHeader(header, Http3FrameType.Data, (ulong)body.Length);
            await _stream.WriteAsync(header.AsMemory(0, headerLength), completeWrites: false, _token).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }

        var remaining = body;
        while (remaining.Length > MaxSohRentBytes)
        {
            await _stream.WriteAsync(remaining.Slice(0, MaxSohRentBytes), completeWrites: false, _token).ConfigureAwait(false);
            remaining = remaining.Slice(MaxSohRentBytes);
        }

        await _stream.WriteAsync(remaining, completeWrites: true, _token).ConfigureAwait(false);
        MarkResponseWritten(complete: true);
    }

    /// <summary>Test hook: reports each wire buffer length rented by <see cref="WriteH3BodyAsync" />.</summary>
    internal static Action<int>? OnBodyWireRentForTest;

    /// <summary>Test hook: runs <see cref="WriteH3BodyAsync" /> on a fresh runner backed by the supplied stream.</summary>
    internal static Task WriteBodyForTestAsync(Http3QuicStream stream, byte[] qpack, ReadOnlyMemory<byte> body)
    {
        var runner = new H3FlatRequestRunner();
        runner._stream = stream;
        runner._qpack = qpack;
        runner._qpackLength = qpack.Length;
        return runner.WriteH3BodyAsync(body);
    }

    private async Task WriteH3StatusAsync(int status)
    {
        if (_responseWritten)
            return;
        var block = H3SessionlessDispatch.StatusBlock(status);
        var wire = ArrayPool<byte>.Shared.Rent(32 + block.Length);
        try
        {
            var n = FrameCodec.Write(wire, Http3FrameType.Headers, block);
            await _stream.WriteAsync(wire.AsMemory(0, n), completeWrites: true, CancellationToken.None).ConfigureAwait(false);
            MarkResponseWritten(complete: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(wire);
        }
    }

    private void MarkResponseWritten(bool complete)
    {
        _responseWritten = true;
        if (complete)
            Volatile.Write(ref _responseReady, 1);
    }

    /// <summary>
    ///     The client already has the finished response: FIN the request stream and record the
    ///     exchange. This runs from the request-body pump as well, which may still be reading the
    ///     same stream, so it deliberately does not dispose it — <see cref="ReleaseClientStream" />
    ///     owns the wrapper lifetime and runs once the runner has settled.
    /// </summary>
    private void PublishClientCompletion()
    {
        if (Interlocked.Exchange(ref _clientSettled, 1) != 0)
            return;
        Interlocked.Increment(ref Completions);
        try
        {
            if (_stream.CanWrite)
                _stream.CompleteWrites();
        }
        catch (ObjectDisposedException)
        {
            // The completing write already closed the send side.
        }
    }

    /// <summary>
    ///     Drops the request stream once nothing can touch it any more. Disposing from the body pump
    ///     instead returned the wrapper to its pool while that same pump still had a read in flight
    ///     on it, so a concurrent stream could rent it and the pump then faulted with
    ///     <see cref="ObjectDisposedException" /> — which marked the origin connection for closing.
    ///     <see cref="Http3QuicStream.Dispose" /> is idempotent, so the success and failure paths can
    ///     both call this without coordinating.
    /// </summary>
    private void ReleaseClientStream()
    {
        try
        {
            _stream.Dispose();
        }
        catch (Exception)
        {
            // Dispose is idempotent; a second failure is ignored.
        }
    }

    private static readonly byte[] CrLf = { (byte)'\r', (byte)'\n' };

    /// <summary>
    ///     Frames the coalesced payload already sitting at <c>pending[ChunkHeaderMax..]</c> as one
    ///     HTTP/1.1 chunk and writes it in a single call. The chunk-size line is formatted into the
    ///     reserved prefix and the trailing CRLF into the reserved suffix, so the payload is never
    ///     copied a second time and no scratch buffer is rented.
    /// </summary>
    internal static ValueTask WriteCoalescedChunkAsync(Stream destination, byte[] pending, int payloadLength)
    {
        Span<byte> header = stackalloc byte[ChunkHeaderMax];
        // An int always fits in 8 hex digits, so Utf8Formatter's failure branch is unreachable here.
        Utf8Formatter.TryFormat(payloadLength, header[..8], out var headerLength, 'x');
        header[headerLength++] = (byte)'\r';
        header[headerLength++] = (byte)'\n';
        var start = ChunkHeaderMax - headerLength;
        header[..headerLength].CopyTo(pending.AsSpan(start));
        var end = ChunkHeaderMax + payloadLength;
        pending[end] = (byte)'\r';
        pending[end + 1] = (byte)'\n';
        return WriteBufferAsync(destination, pending, start, end + 2 - start);
    }

    internal static ValueTask WriteH1ChunkAsync(Stream destination, ReadOnlyMemory<byte> payload)
    {
        if (payload.Length > MaxInlineChunkPayload)
            return WriteLargeH1ChunkAsync(destination, payload);

        var scratch = ArrayPool<byte>.Shared.Rent(ChunkFramingOverhead + payload.Length);
        // An int always fits in 8 hex digits, so Utf8Formatter's failure branch is unreachable here.
        Utf8Formatter.TryFormat(payload.Length, scratch.AsSpan(0, 8), out var n, 'x');
        scratch[n++] = (byte)'\r';
        scratch[n++] = (byte)'\n';
        payload.Span.CopyTo(scratch.AsSpan(n));
        n += payload.Length;
        scratch[n++] = (byte)'\r';
        scratch[n++] = (byte)'\n';

        ValueTask write;
        try
        {
            write = destination.WriteAsync(scratch.AsMemory(0, n));
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(scratch);
            throw;
        }

        if (write.IsCompletedSuccessfully)
        {
            write.GetAwaiter().GetResult();
            ArrayPool<byte>.Shared.Return(scratch);
            return default;
        }

        return AwaitWriteAndReturnAsync(write, scratch);
    }

    private static async ValueTask AwaitWriteAndReturnAsync(ValueTask write, byte[] scratch)
    {
        try
        {
            await write.ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static async ValueTask WriteLargeH1ChunkAsync(Stream destination, ReadOnlyMemory<byte> payload)
    {
        // A payload larger than the inline SOH budget is framed with separate writes so no rented
        // buffer ever exceeds 64 KiB (no LOH) and the payload is never copied.
        var header = ArrayPool<byte>.Shared.Rent(ChunkFramingOverhead);
        try
        {
            // An int always fits in 8 hex digits, so Utf8Formatter's failure branch is unreachable here.
            Utf8Formatter.TryFormat(payload.Length, header.AsSpan(0, 8), out var n, 'x');
            header[n++] = (byte)'\r';
            header[n++] = (byte)'\n';
            await destination.WriteAsync(header.AsMemory(0, n)).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }

        await destination.WriteAsync(payload).ConfigureAwait(false);
        await destination.WriteAsync(CrLf).ConfigureAwait(false);
    }

    private static ValueTask WriteBufferAsync(Stream destination, byte[] buffer, int offset, int count)
    {
        var write = destination.WriteAsync(buffer.AsMemory(offset, count));
        if (write.IsCompletedSuccessfully)
        {
            write.GetAwaiter().GetResult();
            return default;
        }

        return AwaitWriteAsync(write);
    }

    private static async ValueTask AwaitWriteAsync(ValueTask write)
    {
        await write.ConfigureAwait(false);
    }

    /// <summary>
    ///     Reads a known-length POST/PUT body of at most <see cref="H3SessionlessDispatch.MaxSmallBodyBytes" />
    ///     from the client stream into one exact-length buffer, consuming any bytes already buffered in
    ///     <see cref="_buf" /> before reading the stream. Mirrors <c>Http3RequestStream.ReadSmallRequestBodyAsync</c>.
    /// </summary>
    private async Task<byte[]> ReadSmallBodyForH2Async(int length, CancellationToken token)
    {
        ConsumeFrameBytes();
        var body = length == 0 ? Array.Empty<byte>() : new byte[length];
        var filled = 0;
        while (filled < length)
        {
            var header = await ReadBodyFrameHeaderAsync(token).ConfigureAwait(false);
            if (header is null)
                throw new Http3StreamException(Http3ErrorCode.MessageError, "Small request body ended early.");
            if (header.Value.Type != Http3FrameType.Data)
            {
                if (header.Value.Type == Http3FrameType.Headers)
                    throw new Http3StreamException(Http3ErrorCode.MessageError,
                        "Request trailers arrived before the declared body.");
                throw new Http3StreamException(Http3ErrorCode.FrameError,
                    $"Unexpected frame type 0x{header.Value.Type:X} in a small request body.");
            }

            if (header.Value.Length > length - filled)
                throw new Http3StreamException(Http3ErrorCode.MessageError, "Small request body exceeded content-length.");

            var remaining = (int)header.Value.Length;
            while (remaining > 0)
            {
                if (_filled == 0)
                {
                    var n = await _stream.ReadCore(_buf.AsMemory(0, _buf.Length), token).ConfigureAwait(false);
                    if (n == 0)
                        throw new Http3StreamException(Http3ErrorCode.MessageError, "Small request body ended early.");
                    _filled = n;
                }

                var take = Math.Min(_filled, remaining);
                Buffer.BlockCopy(_buf, 0, body, filled, take);
                ConsumeBytes(take);
                filled += take;
                remaining -= take;
            }
        }

        // Drain any trailing empty DATA frames or trailers until FIN.
        while (true)
        {
            var header = await ReadBodyFrameHeaderAsync(token).ConfigureAwait(false);
            if (header is null)
                break;
            if (header.Value.Type == Http3FrameType.Headers)
            {
                await DrainBodyFramePayloadAsync(header.Value.Length, token).ConfigureAwait(false);
                continue;
            }

            if (header.Value.Type != Http3FrameType.Data || header.Value.Length > 0)
                throw new Http3StreamException(Http3ErrorCode.MessageError,
                    "Small request body continued after content-length.");
        }

        return body;
    }

    private void StartH2()
    {
        _h2 = true;
        var bodyLength = -1;
        var smallBody = _method is "POST" or "PUT"
            && H3SessionlessDispatch.TrySmallContentLength(_headers!, out bodyLength);
        if (!smallBody)
        {
            StartH2WithBody(null);
            return;
        }

        var read = ReadSmallBodyForH2Async(bodyLength, _token);
        if (read.IsCompletedSuccessfully)
        {
            StartH2WithBody(read.GetAwaiter().GetResult());
            return;
        }

        _ = read.ContinueWith(
            static (task, self) =>
            {
                var runner = (H3FlatRequestRunner)self!;
                if (task.IsFaulted)
                    runner.Fail(task.Exception!.GetBaseException());
                else if (task.IsCanceled)
                    runner.Fail(new OperationCanceledException());
                else
                {
                    try
                    {
                        runner.StartH2WithBody(task.GetAwaiter().GetResult());
                    }
                    catch (Exception ex)
                    {
                        runner.Fail(ex);
                    }
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void StartH2WithBody(byte[]? body)
    {
        var server = _connection.ServerForRunner;
        var endPoint = _connection.EndPointForRunner;
        var auth = _connection.AuthForRunner;
        var request = _h2Request;
        if (request == null)
        {
            request = _h2Request = new Request();
        }
        else
        {
            Interlocked.Increment(ref RequestReuses);
        }

        request.ResetForKeepAlive();
        request.Method = _method;
        request.Authority = (ByteString)_authority!;
        request.RequestUriString8 = (ByteString)_path;
        request.HttpVersion = HttpHeader.Version30;
        request.IsHttps = _isHttps;
        request.IsBodyReceived = true;
        request.Locked = true;
        request.HeaderNamesAreHttp2Normalized = true;
        foreach (var (name, value) in _headers!)
            request.Headers.AddHeader(new HttpHeader(name, value));
        if (body is { Length: > 0 })
        {
            request.Body = body;
            request.IsBodyRead = true;
            request.BodyIsWireEncoded = true;
            request.IsBodyReceived = true;
        }

        var originAuthorityHost = _authority!;
        if (originAuthorityHost.Length > 0 && originAuthorityHost[0] == '[')
        {
            // Bracketed IPv6 authority, with or without a port: [::1] or [::1]:8080.
            var closing = originAuthorityHost.IndexOf(']');
            if (closing > 0)
                originAuthorityHost = originAuthorityHost[1..closing];
        }
        else
        {
            var colon = originAuthorityHost.LastIndexOf(':');
            if (colon > 0 && int.TryParse(originAuthorityHost.AsSpan(colon + 1), out _))
                originAuthorityHost = originAuthorityHost[..colon];
        }

        var fwd = _h2Fwd ??= new H3H2FastForward();
        fwd.Reset();
        fwd.Request = request;
        fwd.ProxyEndPoint = endPoint;
        fwd.CustomUpStreamProxy = auth.CustomUpStreamProxy;
        fwd.UpStreamEndPoint = server.UpStreamEndPoint;
        fwd.MaxBufferedBodyBytes = server.MaxBufferedBodyBytes;
        fwd.OriginAuthorityHost = originAuthorityHost;
        fwd.SmallBody = body;
        Interlocked.Increment(ref H3SessionlessDispatch.Exchanges);
        if (body != null)
            Interlocked.Increment(ref H3SessionlessDispatch.SmallBodies);

        var cts = server.RentSessionCancellation();
        _h2Cts = cts;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, _token);
        _h2LinkedCts = linked;
        // A fresh state per request: the connection's GOAWAY/teardown sweep holds a reference to
        // the state it enumerated, so reusing one object across pooled requests would let a stale
        // sweep finalize the next request's CTS.
        var state = new Http3StreamState(_stream.Id, null, cts);
        _h2State = state;
        _connection.RegisterActiveStream(_stream.Id, state);

        var clientIp = _connection.ClientConnection.RemoteEndPoint is IPEndPoint remote ? remote.Address : null;
        var prepared = H3SessionlessDispatch.TryPrepare(server, endPoint, request, clientIp, fwd);
        if (!prepared)
        {
            fwd.PreencodedQpackHeaders = H3SessionlessDispatch.StatusBlock(503);
            fwd.OriginStatus = 503;
        }

        var pending = RunH2Async(fwd, linked.Token, !prepared);
        if (pending.IsCompletedSuccessfully)
        {
            pending.GetAwaiter().GetResult();
            Succeed();
            return;
        }

        _ = pending.ContinueWith(
            static (task, self) =>
            {
                var runner = (H3FlatRequestRunner)self!;
                if (task.IsFaulted)
                    runner.Fail(task.Exception!.GetBaseException());
                else if (task.IsCanceled)
                    runner.Fail(new OperationCanceledException());
                else
                    runner.Succeed();
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RunH2Async(H3H2FastForward fwd, CancellationToken token, bool skipForward)
    {
        var server = _connection.ServerForRunner;
        try
        {
            if (!skipForward)
            {
                await Http3OriginBridge.ForwardOverHttp2FastAsync(
                    fwd, server, _connection.LoggerForRunner, token, ColdOpenSessionFactory).ConfigureAwait(false);
            }

            AfterForwardForTest?.Invoke(fwd);

            var body = fwd.PreencodedBody;
            var bodyLen = fwd.PreencodedBodyLength > 0 ? fwd.PreencodedBodyLength : body?.Length ?? 0;
            ReadOnlyMemory<byte> bodyMem = body is { Length: > 0 }
                ? body.AsMemory(0, Math.Min(bodyLen, body.Length))
                : ReadOnlyMemory<byte>.Empty;
            if (fwd.InterimQpack != null)
            {
                var responseStarted = _stream.ResponseStarted;
                try
                {
                    foreach (var interim in fwd.InterimQpack)
                    {
                        await Http3Frame.WriteAsync(_stream, Http3FrameType.Headers, interim, token).ConfigureAwait(false);
                        await _stream.FlushAsync(token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _stream.ResponseStarted = responseStarted;
                }
            }

            await Http3RequestStream.SendPreencodedResponseAsync(
                _stream, fwd.PreencodedQpackHeaders!, bodyMem, fwd.PreencodedStreamBodyWriter, token,
                fwd.TrailerQpack, fwd.TrailersAfterBody, fwd.PreencodedQpackLength).ConfigureAwait(false);
            fwd.TrailersAfterBody = null;

            if (_stream.CanWrite)
                _stream.CompleteWrites();
        }
        finally
        {
            // Return the rented body/QPACK on every path, including a throw from
            // ForwardOverHttp2FastAsync after it populated the forward bag.
            if (fwd.PreencodedBodyRented && fwd.PreencodedBody != null)
            {
                server.BufferPool.ReturnBuffer(fwd.PreencodedBody);
                fwd.PreencodedBodyRented = false;
                fwd.PreencodedBody = null;
            }

            Http3RequestStream.ReturnRentedQpack(fwd);
            var lateTrailers = fwd.TrailersAfterBody;
            fwd.TrailersAfterBody = null;
            if (lateTrailers != null)
            {
                try { await lateTrailers(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* The copy already failed; still release the origin stream. */ }
            }
            fwd.ActiveRequest?.Dispose();
            fwd.ActiveRequest = null;
        }
    }

    private SessionEventArgs ColdOpenSessionFactory()
    {
        var server = _connection.ServerForRunner;
        var nullStream = new HttpClientStream(
            server, _connection.ClientConnection, System.IO.Stream.Null,
            server.BufferPool, CancellationToken.None, rentReadBuffer: false);
        // LeaseHttp2OriginFastAsync disposes SessionEventArgs.CancellationTokenSource and the
        // SessionEventArgs in its finally, so this stub CTS is owned and disposed by the caller.
        var stubCts = new CancellationTokenSource();
        var stub = new SessionEventArgs(server, _connection.EndPointForRunner, nullStream, null, stubCts);
        stub.IsFastPath = true;
        stub.CustomUpStreamProxy = _connection.AuthForRunner.CustomUpStreamProxy;
        stub.UpstreamHttpProtocol = _connection.AuthForRunner.UpstreamHttpProtocol;
        return stub;
    }

    private void ReleaseH2()
    {
        if (!_h2)
            return;
        _h2 = false;
        var fwd = _h2Fwd;
        if (fwd != null)
        {
            fwd.ActiveRequest?.Dispose();
            fwd.ActiveRequest = null;
        }

        var state = _h2State;
        var cts = _h2Cts;
        _h2State = null;
        _h2Cts = null;

        _h2LinkedCts?.Dispose();
        _h2LinkedCts = null;

        if (state != null)
            _connection?.UnregisterActiveStream(state.StreamId);

        if (cts == null)
            return;

        // FinalizedFlag is the single exactly-once gate shared with the connection's
        // GOAWAY/teardown sweep (FinalizeAllStreamsAsync). Whichever path wins returns the
        // session CTS; the loser must not touch it.
        if (state != null && Interlocked.CompareExchange(ref state.FinalizedFlag, 1, 0) != 0)
            return;

        try
        {
            if (!cts.IsCancellationRequested)
                cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _connection?.ServerForRunner.ReturnSessionCancellation(cts);
    }

    private void Succeed()
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
            return;
        ReturnWire();
        ReleaseSimpleOrigin();
        ReturnLists();
        if (Volatile.Read(ref _clientSettled) == 0)
            PublishClientCompletion();
        var connection = _connection;
        ReleaseH2();
        ReleaseClientStream();
        ReturnToPool();
        connection.ExitBackground();
    }

    // Linger-0 origin resets often surface as a thrown IOException on write or read, not as a
    // zero-byte read. Treat that the same as OnOriginClosed so a pooled GET is replayed once.
    private void FailOrRetryOrigin(Exception ex)
    {
        if (TryRetryOriginIo(ex))
            return;
        Fail(ex);
    }

    private bool TryRetryOriginIo(Exception ex)
    {
        if (_settled != 0 || _h2 || _responseWritten || _haveStatus || _origin == null)
            return false;
        if (ex is not IOException and not SocketException and not ObjectDisposedException)
            return false;

        if (_requestHeaders != null)
        {
            HeaderBuilder.Return(_requestHeaders);
            _requestHeaders = null;
        }

        _phase = 0;
        _writeAwaiter = default;
        _readAwaiter = default;
        OnOriginClosed();
        return true;
    }

    private void Fail(Exception ex)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
            return;
        ReturnWire();
        ReturnEndScratch();
        if (_requestHeaders != null)
        {
            HeaderBuilder.Return(_requestHeaders);
            _requestHeaders = null;
        }

        ReleaseSimpleOrigin(forceClose: true);
        ReturnLists();
        if (_connection.LoggerForRunner.IsEnabled(LogLevel.Debug) && ex is not IOException)
            _connection.LoggerForRunner.LogDebug(ex, "HTTP/3 flat runner failed on stream {StreamId}", _stream.Id);
        if (Interlocked.Exchange(ref _clientSettled, 1) == 0)
        {
            var errorCode = ex is Http3StreamException streamError
                ? streamError.ErrorCode
                : Http3ErrorCode.InternalError;
            if (ex is Http3StreamException)
                ProxyMetrics.ParserError("http3");
            try
            {
                _stream.Abort(QuicAbortDirection.Write, (long)errorCode);
                if (ex is Http3StreamException)
                    _stream.Abort(QuicAbortDirection.Read, (long)errorCode);
            }
            catch (Exception)
            {
                // The stream is already closed.
            }

            if (ex is Http3ConnectionException connectionError)
                _connection.TrackAbort(connectionError);
        }

        var connection = _connection;
        ReleaseH2();
        ReleaseClientStream();
        ReturnToPool();
        connection.ExitBackground();
    }

    private void ReleaseSimpleOrigin(bool forceClose = false)
    {
        if (_bodyRented && _body != null)
        {
            _connection.ServerForRunner.BufferPool.ReturnBuffer(_body);
            _bodyRented = false;
            _body = null;
        }

        if (_qpackRented && _qpack != null)
        {
            // As in the complex path: the block is the origin's response header text, already clear on the wire, so it
            // is not wiped before it goes back to the pool.
            ArrayPool<byte>.Shared.Return(_qpack);
            _qpackRented = false;
        }

        _qpack = null;
        if (_origin == null)
            return;
        var close = forceClose || _closeOrigin || _origin.Stream.IsClosed;
        var origin = _origin;
        _origin = null;
        Http3OriginBridge.ReleaseFlatOrigin(_connection.ServerForRunner, origin, close);
        if (!close)
            Http3OriginBridge.RememberFlatOrigin(_connection.ClientConnection, _target, origin);
    }

    private void ReturnLists()
    {
        if (_headers != null)
        {
            Http3RequestStream.ReturnHeaderList(_headers);
            _headers = null;
        }
    }

    private void ReturnWire()
    {
        if (_pendingWire == null)
            return;
        ArrayPool<byte>.Shared.Return(_pendingWire);
        _pendingWire = null;
    }

    private void ReturnToPool()
    {
        if (Interlocked.Exchange(ref _returned, 1) != 0)
            return;

        // Defensive: every completion path calls ReleaseH2 before ReturnToPool, but a path that
        // skipped it must still unregister the active stream and return the session CTS.
        ReleaseH2();
        if (_h2State != null)
        {
            _connection?.UnregisterActiveStream(_h2State.StreamId);
            _h2State = null;
        }

        if (_h2Cts != null)
        {
            _connection?.ServerForRunner.ReturnSessionCancellation(_h2Cts);
            _h2Cts = null;
        }

        _h2LinkedCts?.Dispose();
        _h2LinkedCts = null;

        _connection = null!;
        _stream = null!;
        _headers = null;
        _origin = null;
        _qpack = null;
        _body = null;
        _requestHeaders = null;
        _phase = 0;
        _filled = 0;
        _requestContentLength = -1;
        _writeAwaiter = default;
        _readAwaiter = default;
        _dialAwaiter = default;
        _h2 = false;
        _authority = null;
        _isHttps = false;
        if (_wide)
        {
            ArrayPool<byte>.Shared.Return(_buf);
            _buf = new byte[InitialBufferBytes];
            _wide = false;
        }

        RunnerPool.Return(this);
    }

    /// <summary>Test hook: length of the runner's replay buffer while it is out of the pool.</summary>
    internal int BufferLengthForTest => _buf.Length;

    /// <summary>Test hook: whether the runner's replay buffer outgrew the initial small buffer.</summary>
    internal bool WideForTest => _wide;

    /// <summary>Test hook: grows the replay buffer through the same path a large frame uses.</summary>
    internal void GrowBufferForTest(int need) => Grow(need);
}

/// <summary>
/// HTTP/3 DATA frames for a known-length body. The payload is read at
/// <see cref="HeaderReserve"/> and the frame header is written immediately in front of it,
/// so the QUIC write is one contiguous span and never a second buffer.
/// </summary>
internal static class H3DataWire
{
    internal const int HeaderReserve = 10;

    internal const int BufferBytes = 65536;

    internal const int MaxPayload = BufferBytes - HeaderReserve;

    /// <summary>
    /// Writes the DATA frame header so it ends at <see cref="HeaderReserve"/>.
    /// Returns the index where the contiguous frame begins.
    /// </summary>
    internal static int PrefixDataHeader(Span<byte> buffer, int payloadLength)
    {
        if ((uint)payloadLength > MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(payloadLength));

        var headerLen = Titanium.Http3.Http3VarInt.GetByteCount(Http3FrameType.Data)
            + Titanium.Http3.Http3VarInt.GetByteCount((ulong)payloadLength);
        var at = HeaderReserve - headerLen;
        FrameCodec.WriteHeader(buffer.Slice(at), Http3FrameType.Data, (ulong)payloadLength);
        return at;
    }
}
#pragma warning restore CA1416
