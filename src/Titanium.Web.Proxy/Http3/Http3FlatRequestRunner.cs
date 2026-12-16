#pragma warning disable CA1416
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.Quic;
using System.Net.Sockets;
using System.Text;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy;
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
///     Anything that is not a bodiless flat exchange is handed to <see cref="Http3RequestStream.HandleAsync"/>.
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

    private static readonly H3FlatRequestRunner?[] Pool = new H3FlatRequestRunner?[PoolCapacity];
    private static readonly Lock Gate = new();
    private static int _pooled;
    private static int _created;

    private readonly Action _continue;
    private byte[] _buf = new byte[4096];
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
    private int _httpStatus;
    private long _contentLength;
    private ValueTaskAwaiter _writeAwaiter;
    private ValueTaskAwaiter<int> _readAwaiter;
    private TaskAwaiter<TcpServerConnection?> _dialAwaiter;

    private H3FlatRequestRunner() => _continue = Step;

    internal static int Created
    {
        get
        {
            lock (Gate)
                return _created;
        }
    }

    internal static int Pooled
    {
        get
        {
            lock (Gate)
                return _pooled;
        }
    }

    internal static long Completions;

    internal static long Handoffs;

    internal static bool CanAttempt(ProxyServer server, ProxyEndPoint endPoint, BeforeQuicAuthenticateEventArgs auth) =>
        !server.NeedsHttpInterception(endPoint)
        && !server.ProxyAuthenticationRequired
        && !server.EnableRfc8441
        && !server.EnableQpackDynamicTable
        && server.ReverseProxy == null
        && server.LiteAccessLogSink == null
        && H3SessionlessDispatch.AllowsSessionless(server, endPoint)
        && auth.UpstreamHttpProtocol == UpstreamHttpProtocol.Http11
        && !Http3OriginBridge.FlatOriginTimeoutActive(
            server.RequestTimeoutSeconds, server.IdleReadTimeoutSeconds, server.ResponseHeaderTimeoutSeconds);

    internal static bool TryTake(out H3FlatRequestRunner runner)
    {
        lock (Gate)
        {
            if (_pooled > 0)
            {
                runner = Pool[--_pooled]!;
                Pool[_pooled] = null;
                runner._returned = 0;
                runner._settled = 0;
                return true;
            }

            if (_created >= PoolCapacity)
            {
                runner = null!;
                return false;
            }

            _created++;
        }

        runner = new H3FlatRequestRunner();
        return true;
    }

    /// <summary>Returns a runner <see cref="TryTake"/> handed out but never started.</summary>
    internal static void ReturnUnused(H3FlatRequestRunner runner) => runner.ReturnToPool();

    internal void Begin(Http3Connection connection, Http3QuicStream stream, CancellationToken cancellationToken)
    {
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
        _httpStatus = 0;
        _contentLength = -1;
        _writeAwaiter = default;
        _readAwaiter = default;
        _dialAwaiter = default;
        try
        {
            ReadFrame();
        }
        catch (Exception ex)
        {
            Fail(ex);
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
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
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

        var read = _stream.ReadAsync(mem, _token);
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
        if (!Http3VarInt.TryRead(_buf.AsSpan(0, _filled), out var type, out var typeLen))
            return false;
        if (!Http3VarInt.TryRead(_buf.AsSpan(typeLen, _filled - typeLen), out var length, out var lenLen))
            return false;
        if (length > int.MaxValue)
            return false;
        var header = typeLen + lenLen;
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
        var streamingPost = !headersOnly
            && method is "POST" or "PUT"
            && protocol is null
            && authority is not null
            && path is not null
            && !HasPositiveContentLength(_headers)
            && !Http3RequestStream.DeclaresDecompressibleBody(_connection.ServerForRunner, _headers);
        if ((!headersOnly && !streamingPost)
            || method is null
            || authority is null
            || path is null
            || protocol is not null
            || Http3RequestStream.DeclaresDecompressibleBody(_connection.ServerForRunner, _headers)
            || HasPositiveContentLength(_headers)
            || (!streamingPost && method is not ("GET" or "HEAD" or "DELETE" or "OPTIONS")))
        {
            Http3RequestStream.ReturnHeaderList(_headers);
            _headers = null;
            HandoffFrame();
            return;
        }

        _streamPost = streamingPost;
        _method = method;
        _path = path.StartsWith('/') ? path : "/" + path;
        _target = Http3OriginBridge.ResolveFlatOriginTarget(
            _connection.EndPointForRunner, authority, string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase), _connection.AuthorityCache);
        OpenOrigin();
    }

    private static bool HasPositiveContentLength(List<(string Name, string Value)> headers)
    {
        foreach (var (name, value) in headers)
        {
            if (!name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (int.TryParse(value, out var parsed) && parsed > 0)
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
        Http3OriginBridge.WriteFlatRequest(builder, _method, _path, _target.HostHeader, _headers!, _streamPost);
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
            var status = statusTask.IsCompletedSuccessfully
                ? statusTask.Result
                : statusTask.AsTask().GetAwaiter().GetResult();
            if (status == null)
            {
                _originEof = true;
                return false;
            }

            _haveStatus = true;
            _httpStatus = status.Value.StatusCode;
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

    /// <summary>
    /// Reads one whole buffered response body. A body that takes this path is at most
    /// <see cref="CoalescedResponseBytes"/>, well under the send-drain mark, so it is one write and one FIN and needs no bound on
    /// its reader: the small-body path deliberately never parks, because the only write it makes is the one carrying <c>FIN</c>.
    /// </summary>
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
            Func<Stream, CancellationToken, Task> copy = async (dest, ct) =>
            {
                var trailing = new HeaderCollection();
                using var limited = new LimitedStream(origin.Stream, server.BufferPool, chunked, contentLength, trailing);
                const int frameBytes = Http3Frame.RelayUnitBytes;
                var buffer = server.BufferPool.GetBuffer(frameBytes);
                try
                {
                    var filled = 0;
                    while (true)
                    {
                        var read = await limited.ReadAsync(buffer.AsMemory(filled, frameBytes - filled), ct).ConfigureAwait(false);
                        if (read == 0)
                        {
                            if (filled > 0)
                                await dest.WriteAsync(buffer.AsMemory(0, filled), ct).ConfigureAwait(false);
                            break;
                        }

                        filled += read;
                        if (filled == frameBytes)
                        {
                            await dest.WriteAsync(buffer.AsMemory(0, filled), ct).ConfigureAwait(false);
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
            await Http3RequestStream.SendPreencodedResponseAsync(
                _stream, qpack, ReadOnlyMemory<byte>.Empty, copy, _token, qpackLength: qpackLen).ConfigureAwait(false);
            if (origin.Stream.IsClosed)
                close = true;
        }
        finally
        {
            if (_qpackRented && qpack != null)
            {
                var len = qpackLen > 0 ? Math.Min(qpackLen, qpack.Length) : qpack.Length;
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(qpack.AsSpan(0, len));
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
        var pump = CopyH3BodyAsChunksAsync(linked.Token);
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
            or OperationCanceledException or AggregateException)
        {
            CancelQuiet(linked);
            _closeOrigin = true;
            try
            {
                await Task.WhenAll(pump, response).ConfigureAwait(false);
            }
            catch (Exception stop) when (stop is IOException or SocketException or ObjectDisposedException
                or OperationCanceledException or AggregateException)
            {
            }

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

    private void ConsumeFrameBytes()
    {
        var total = _frameHeader + Math.Max(_frameLength, 0);
        if ((uint)total > (uint)_filled)
            return;
        var rest = _filled - total;
        if (rest > 0)
            Buffer.BlockCopy(_buf, total, _buf, 0, rest);
        _filled = rest;
        _frameHeader = 0;
        _frameLength = -1;
    }

    /// <summary>
    ///     Reads the frame header at the front of the buffer without resizing it, and reports the declared length when the frame is a
    ///     DATA frame larger than one relay unit. Those are streamed, so the buffer never grows to the declared size: growing it rented
    ///     the whole body exactly, which on the 4 MiB upload arm is a large-object rent per request.
    /// </summary>
    /// <returns>False when the header is not complete yet, the frame is small enough to take whole, or its declared length is over
    /// <paramref name="maxPayload"/> and must take the same rejection as every other frame.</returns>
    private bool TryPeekLargeData(int maxPayload, out int length)
    {
        length = 0;
        if (_filled < 2)
            return false;
        if (!Http3VarInt.TryRead(_buf.AsSpan(0, _filled), out var type, out var typeLen))
            return false;
        if (!Http3VarInt.TryRead(_buf.AsSpan(typeLen, _filled - typeLen), out var declared, out var lenLen))
            return false;
        if (type != Http3FrameType.Data || declared <= (ulong)Http3Frame.RelayUnitBytes || declared > int.MaxValue)
            return false;
        if ((long)declared > maxPayload)
            return false;

        length = (int)declared;
        _frameHeader = typeLen + lenLen;
        _frameLength = length;
        _frameType = type;
        return true;
    }

    /// <summary>
    ///     Relays one DATA frame to the origin in <see cref="Http3Frame.RelayUnitBytes"/> slices, writing what the buffer already holds
    ///     and then reading the rest straight from the client stream. No slice is held beyond its write, so the body is never resident,
    ///     and the bytes behind the frame stay in the buffer for the next pass.
    /// </summary>
    private async Task RelayLargeDataAsync(Stream origin, int length, CancellationToken token)
    {
        int unit = Http3Frame.RelayUnitBytes;
        byte[] slice = ArrayPool<byte>.Shared.Rent(unit);
        int payloadAt = _frameHeader;
        try
        {
            int left = length;
            while (left > 0)
            {
                int buffered = _filled - payloadAt;
                if (buffered > 0)
                {
                    int take = Math.Min(buffered, left);
                    await WriteH1ChunkAsync(origin, _buf.AsMemory(payloadAt, take)).ConfigureAwait(false);
                    payloadAt += take;
                    left -= take;
                    continue;
                }

                // The buffer is drained. Read the next slice from the client stream directly, so nothing beyond one relay unit is ever
                // held.
                int want = Math.Min(unit, left);
                int got = await ReadClientExactlyAsync(slice.AsMemory(0, want), token).ConfigureAwait(false);
                if (got <= 0)
                {
                    _closeOrigin = true;
                    break;
                }

                await WriteH1ChunkAsync(origin, slice.AsMemory(0, got)).ConfigureAwait(false);
                left -= got;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(slice);
            // Consume exactly the frame. Whatever a read already pulled behind it belongs to the next pass, not the wastebasket.
            ConsumeFromFront(payloadAt);
        }
    }

    /// <summary>Drops the first <paramref name="count"/> bytes of the buffer and keeps the rest in front of the next pass.</summary>
    private void ConsumeFromFront(int count)
    {
        int rest = _filled - count;
        if (rest > 0 && count > 0)
        {
            Buffer.BlockCopy(_buf, count, _buf, 0, rest);
        }

        _filled = rest > 0 ? rest : 0;
        _frameHeader = 0;
        _frameLength = -1;
    }

    /// <summary>Fills <paramref name="destination"/> from the client stream, or reports what arrived before the stream ended.</summary>
    private async Task<int> ReadClientExactlyAsync(Memory<byte> destination, CancellationToken token)
    {
        int got = 0;
        while (got < destination.Length)
        {
            int n = await _stream.ReadAsync(destination.Slice(got), token).ConfigureAwait(false);
            if (n <= 0)
                break;
            got += n;
        }

        return got;
    }

    private async Task CopyH3BodyAsChunksAsync(CancellationToken token)
    {
        var origin = _origin?.Stream.Transport;
        if (origin == null)
            return;
        var pending = ArrayPool<byte>.Shared.Rent(CoalescedResponseBytes);
        var filled = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                // A DATA frame larger than the relay unit is streamed straight to the origin in relay-unit slices. Growing the read
                // buffer to the declared length instead rented the whole body (4 MiB on the upload arm) exactly, which is a
                // large-object rent per upload and the whole reason that arm's resident set moved.
                if (TryPeekLargeData(1024 * 1024, out int largeLength))
                {
                    if (filled > 0)
                    {
                        await WriteH1ChunkAsync(origin, pending.AsMemory(0, filled)).ConfigureAwait(false);
                        await origin.FlushAsync(token).ConfigureAwait(false);
                        filled = 0;
                    }

                    await RelayLargeDataAsync(origin, largeLength, token).ConfigureAwait(false);
                    continue;
                }

                if (!TryTakeFrame(1024 * 1024))
                {
                    // Frames already in the buffer coalesce up to 8 KiB. Flush before the next
                    // socket read so a short prefix reaches the origin and it can answer early.
                    if (filled > 0)
                    {
                        await WriteH1ChunkAsync(origin, pending.AsMemory(0, filled)).ConfigureAwait(false);
                        await origin.FlushAsync(token).ConfigureAwait(false);
                        filled = 0;
                    }

                    var mem = Writable();
                    if (mem.Length == 0)
                        break;
                    var n = await _stream.ReadAsync(mem, token).ConfigureAwait(false);
                    if (n == 0)
                        break;
                    _filled += n;
                    continue;
                }

                if (_frameType != Http3FrameType.Data)
                {
                    if (filled > 0)
                    {
                        await WriteH1ChunkAsync(origin, pending.AsMemory(0, filled)).ConfigureAwait(false);
                        await origin.FlushAsync(token).ConfigureAwait(false);
                        filled = 0;
                    }

                    ConsumeFrameBytes();
                    break;
                }

                if (_frameLength > 0)
                {
                    var payload = _buf.AsMemory(_frameHeader, _frameLength);
                    if (payload.Length >= CoalescedResponseBytes)
                    {
                        if (filled > 0)
                        {
                            await WriteH1ChunkAsync(origin, pending.AsMemory(0, filled)).ConfigureAwait(false);
                            filled = 0;
                        }

                        await WriteH1ChunkAsync(origin, payload).ConfigureAwait(false);
                        await origin.FlushAsync(token).ConfigureAwait(false);
                    }
                    else
                    {
                        if (filled > 0 && filled + payload.Length > pending.Length)
                        {
                            await WriteH1ChunkAsync(origin, pending.AsMemory(0, filled)).ConfigureAwait(false);
                            await origin.FlushAsync(token).ConfigureAwait(false);
                            filled = 0;
                        }

                        payload.CopyTo(pending.AsMemory(filled));
                        filled += payload.Length;
                        if (filled >= CoalescedResponseBytes)
                        {
                            await WriteH1ChunkAsync(origin, pending.AsMemory(0, filled)).ConfigureAwait(false);
                            await origin.FlushAsync(token).ConfigureAwait(false);
                            filled = 0;
                        }
                    }
                }

                ConsumeFrameBytes();
            }

            if (filled > 0)
                await WriteH1ChunkAsync(origin, pending.AsMemory(0, filled)).ConfigureAwait(false);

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
                var n = await _stream.ReadAsync(mem, _token).ConfigureAwait(false);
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
                _closeOrigin = true;
                await WriteH3BodyAsync(ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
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

    private async Task<int> ReadKnownBodyAsync(HttpStream stream, Memory<byte> dest, CancellationToken token)
    {
        // Before every origin read, never on the write. This is the bound on the reader, and it is the only safe place for one: the
        // write that ends the body carries FIN, so a write parked on send credit has nothing after it that could release it.
        await _stream.WaitSendDrainAsync(token).ConfigureAwait(false);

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

    private const int CoalescedResponseBytes = 8 * 1024;

    private async Task WriteH3HeadersAsync(bool completeWrites)
    {
        if (_qpack == null)
        {
            await WriteH3StatusAsync(503).ConfigureAwait(false);
            return;
        }

        var qpackLen = _qpackLength > 0 && _qpackLength <= _qpack.Length ? _qpackLength : _qpack.Length;
        var wire = ArrayPool<byte>.Shared.Rent(Math.Max(32 + qpackLen, 64));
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

    private async Task StreamKnownBodyAsync(HttpStream stream, long length, CancellationToken token)
    {
        var left = length;
        var buf = ArrayPool<byte>.Shared.Rent(H3DataWire.BufferBytes);
        try
        {
            while (left > 0)
            {
                var want = (int)Math.Min(H3DataWire.MaxPayload, left);
                var got = await ReadKnownBodyAsync(stream, buf.AsMemory(H3DataWire.HeaderReserve, want), token)
                    .ConfigureAwait(false);
                if (got <= 0)
                {
                    _closeOrigin = true;
                    break;
                }

                left -= got;
                var start = H3DataWire.PrefixDataHeader(buf, got);
                var complete = left == 0;
                await _stream.WriteAsync(buf.AsMemory(start, H3DataWire.HeaderReserve - start + got), complete, _token)
                    .ConfigureAwait(false);
                MarkResponseWritten(complete);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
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
        var wire = ArrayPool<byte>.Shared.Rent(Math.Max(packed, 64));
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

    private static async Task WriteH1ChunkAsync(Stream destination, ReadOnlyMemory<byte> payload)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(24 + payload.Length);
        try
        {
            var n = Encoding.ASCII.GetBytes(payload.Length.ToString("x"), scratch);
            scratch[n++] = (byte)'\r';
            scratch[n++] = (byte)'\n';
            payload.Span.CopyTo(scratch.AsSpan(n));
            n += payload.Length;
            scratch[n++] = (byte)'\r';
            scratch[n++] = (byte)'\n';
            await destination.WriteAsync(scratch.AsMemory(0, n)).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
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
        ReleaseClientStream();
        ReturnToPool();
        connection.ExitBackground();
    }

    private void Fail(Exception ex)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
            return;
        ReturnWire();
        if (_requestHeaders != null)
        {
            HeaderBuilder.Return(_requestHeaders);
            _requestHeaders = null;
        }

        ReleaseSimpleOrigin(forceClose: true);
        ReturnLists();
        if (_connection.LoggerForRunner.IsEnabled(LogLevel.Debug))
            _connection.LoggerForRunner.LogDebug(ex, "HTTP/3 flat runner failed on stream {StreamId}", _stream.Id);
        if (Interlocked.Exchange(ref _clientSettled, 1) == 0)
        {
            try
            {
                _stream.Abort(QuicAbortDirection.Write, (long)Http3ErrorCode.InternalError);
            }
            catch (Exception)
            {
                // The stream is already closed.
            }

            if (ex is Http3ConnectionException connectionError)
                _connection.TrackAbort(connectionError);
        }

        var connection = _connection;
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
            var len = _qpackLength > 0 ? Math.Min(_qpackLength, _qpack.Length) : _qpack.Length;
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(_qpack.AsSpan(0, len));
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
        _connection = null!;
        _stream = null!;
        _headers = null;
        _origin = null;
        _qpack = null;
        _body = null;
        _requestHeaders = null;
        _phase = 0;
        _filled = 0;
        _writeAwaiter = default;
        _readAwaiter = default;
        _dialAwaiter = default;
        lock (Gate)
        {
            if (_pooled < PoolCapacity)
                Pool[_pooled++] = this;
        }
    }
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
