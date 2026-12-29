#pragma warning disable CA1416
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Http3;
using Titanium.Quic;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using FrameCodec = Titanium.Http3.Http3FrameCodec;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     GET and HEAD on the one-thread loop. Anything the loop does not finish is handed to today's
///     path before the origin write, or after the origin head with the same socket and every byte
///     already read. Protocol errors abort the stream.
/// </summary>
internal sealed class H3OneThreadHttpDriver
{
    internal static long LoopCompletions;
    internal static long HandoffsBeforeWrite;
    internal static long HandoffsAfterHead;
    internal static int RelayOutstandingBytesForTest;
    internal static int RelayBuffersRentedForTest;
    internal static int RelayBuffersReturnedForTest;
    internal static int OriginBodyReadsForTest;
    internal static int FirstBodyWriteForTest;
    internal static readonly ConcurrentDictionary<string, long> HandoffReasons = new(StringComparer.Ordinal);
    internal static ManagedQuicListener.OneThreadLoop? LoopForTest;
    private static readonly Timer? CountTimer = CreateCountTimer();

    internal const int PoolCapacity = 128;

    // One driver per in-flight loop GET. Reusing the instance keeps the 1 KiB read buffer and the three
    // continuations off the allocator on every request.
    private static readonly H3ShardedPool<H3OneThreadHttpDriver> DriverPool =
        new(PoolCapacity, static () => new H3OneThreadHttpDriver());

    internal static int DriverCreated => DriverPool.Created;

    internal static int DriverPooled => DriverPool.Pooled;

    internal static long DriverReuses;

    internal static int OriginCtlCountForTest => LoopForTest?.OriginCtlCountForTest ?? -1;

    internal static int OriginWakeCountForTest => LoopForTest?.WakeCountForTest ?? -1;

    internal static int LoopEpollWaitCountForTest => LoopForTest?.EpollWaitCountForTest ?? -1;

    internal static int LoopRecvCountForTest => LoopForTest?.RecvCountForTest ?? -1;

    internal static int LoopPostedTotalForTest => LoopForTest?.PostedTotalForTest ?? -1;

    internal static int LoopOffThreadPostsForTest => LoopForTest?.OffThreadPostsForTest ?? -1;

    internal static int LoopSendCountForTest => LinuxUdp.SendCount;

    internal static void ResetLoopSendCountForTest() => LinuxUdp.SendCount = 0;

    private static Timer? CreateCountTimer()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DumpHttpCounts();
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS")))
        {
            return null;
        }

        return new Timer(_ => DumpHttpCounts(), null, 200, 200);
    }

    internal static void DumpHttpCounts()
    {
        if (CountTimer is null)
        {
            return;
        }

        string? path = Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS");
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var text = new System.Text.StringBuilder();
        text.Append("loop=").Append(LoopCompletions.ToString(CultureInfo.InvariantCulture))
            .Append(" beforeWrite=").Append(HandoffsBeforeWrite.ToString(CultureInfo.InvariantCulture))
            .Append(" afterHead=").Append(HandoffsAfterHead.ToString(CultureInfo.InvariantCulture));
        foreach (KeyValuePair<string, long> reason in HandoffReasons)
        {
            text.Append(' ').Append(reason.Key).Append('=').Append(reason.Value.ToString(CultureInfo.InvariantCulture));
        }

        text.AppendLine();
        File.WriteAllText(path + ".http", text.ToString());
    }

    private Http3Connection _connection = null!;
    private Http3QuicStream _stream = null!;
    private CancellationToken _token;
    private ManagedQuicListener.OneThreadLoop _loop = null!;
    private readonly Action _continue;
    private byte[] _buf;
    private int _filled;
    private List<(string Name, string Value)>? _headers;
    private string? _decodedMethod;
    private string? _decodedScheme;
    private string? _decodedAuthority;
    private string? _decodedPath;
    private string? _decodedProtocol;
    private bool _pseudosTaken;
    private string _method = "GET";
    private string _path = "/";
    private string _authority = "";
    private bool _isHttps;
    private Http3OriginBridge.FlatOriginTarget _target;
    private TcpServerConnection? _origin;
    private H3OneThreadOriginTls? _originTls;
    private int _originFd = -1;
    private byte[]? _qpack;
    private int _qpackLength;
    private bool _qpackRented;
    private int _bodyLength;
    private int _bodySent;
    private bool _headersWritten;
    private bool _writePending;

    private ValueTask _pendingClientWrite;
    private bool _relayHandedOff;
    private byte[]? _relayBuf;
    private bool _closeOrigin;
    private int _settled;
    private int _returned;
    private int _epoch;
    private int _readEpoch;
    private int _writeEpoch;
    private int _originEpoch;
    private int _relayEpoch;
    private bool _bound;
    private IBufferPool? _bufferPool;
    private bool _counted;
    private ValueTaskAwaiter<int> _readAwaiter;
    private bool _waitingRead;
    private bool _pausedForRoom;
    private int _bytesSinceFlush;
    private int _relayHeld;
    private readonly Action _onWriteDone;
    private readonly Action _resumeFromRoom;

    // Unsent stream bytes. Reuse the 64 KiB relay buffer size already used on the flat path.
    private const int BodyHighWater = H3DataWire.BufferBytes;
    private const string ClientResetMessage = "The client reset the stream.";
    private const int BodyLowWater = H3DataWire.BufferBytes / 2;

    // Two owned relay buffers may be in flight so the next 64 KiB can be written while the first waits for ACK.
    private const int BodyHeldHighWater = H3DataWire.BufferBytes * 2;

    private H3OneThreadHttpDriver()
    {
        _continue = Continue;
        _onWriteDone = OnWriteDone;
        _resumeFromRoom = ResumeFromRoom;
        _buf = ArrayPool<byte>.Shared.Rent(1024);
    }

    internal static bool TryTakeForTest(out H3OneThreadHttpDriver driver)
    {
        if (!DriverPool.TryTake(out driver))
        {
            return false;
        }

        driver._returned = 0;
        driver._settled = 0;
        return true;
    }

    internal void ReturnToPoolForTest() => ReturnToPool();

    internal static bool TryBegin(Http3Connection connection, Http3QuicStream stream, CancellationToken ct)
    {
        if (!H3OneThreadGate.OnLoop
            || H3OneThreadGate.CurrentLoop is not ManagedQuicListener.OneThreadLoop loop
            || !H3FlatRequestRunner.CanAttempt(connection.ServerForRunner, connection.EndPointForRunner, connection.AuthForRunner)
            || connection.AuthForRunner.UpstreamHttpProtocol is not (UpstreamHttpProtocol.Http11 or UpstreamHttpProtocol.Http2))
        {
            return false;
        }

        if (!DriverPool.TryTake(out H3OneThreadHttpDriver driver))
        {
            return false;
        }

        driver._returned = 0;
        driver._settled = 0;
        if (driver._bound)
        {
            Interlocked.Increment(ref DriverReuses);
        }

        stream.InlineReadContinuation = true;
        LoopForTest = loop;
        driver.Bind(connection, stream, ct, loop);
        try
        {
            driver.ReadFrame();
        }
        catch (Exception ex)
        {
            driver.Fail(ex);
        }

        return true;
    }

    private void Bind(
        Http3Connection connection,
        Http3QuicStream stream,
        CancellationToken token,
        ManagedQuicListener.OneThreadLoop loop)
    {
        _connection = connection;
        _stream = stream;
        _token = token;
        _loop = loop;
        _bufferPool = connection.ServerForRunner.BufferPool;
        _filled = 0;
        _headers = null;
        _decodedMethod = null;
        _decodedScheme = null;
        _decodedAuthority = null;
        _decodedPath = null;
        _decodedProtocol = null;
        _pseudosTaken = false;
        _method = "GET";
        _path = "/";
        _authority = "";
        _isHttps = false;
        _target = default;
        _origin = null;
        _originTls = null;
        _originFd = -1;
        _qpack = null;
        _qpackLength = 0;
        _qpackRented = false;
        _bodyLength = 0;
        _bodySent = 0;
        _headersWritten = false;
        _writePending = false;
        _pendingClientWrite = default;
        _relayHandedOff = false;
        _relayBuf = null;
        _closeOrigin = false;
        _settled = 0;
        _returned = 0;
        _counted = false;
        _readAwaiter = default;
        _waitingRead = false;
        _pausedForRoom = false;
        _bytesSinceFlush = 0;
        _relayHeld = 0;
        _pendingWrite = null;
        _pendingWriteOffset = 0;
        _pendingPlain = null;
        _h2Request = null;
        _h2Owner = null;
        _h2PoolKey = null;
        _h2Loop = null;
        _bound = true;
        unchecked
        {
            _epoch++;
        }
        if (_buf.Length == 0)
        {
            _buf = ArrayPool<byte>.Shared.Rent(1024);
        }
    }

    private void Continue()
    {
        if (_returned != 0 || _readEpoch != _epoch)
        {
            return;
        }

        try
        {
            if (_waitingRead)
            {
                OnFrameRead(_readAwaiter.GetResult());
                return;
            }

            if (_writePending)
            {
                return;
            }

            if (_origin != null)
            {
                OnOriginReady(0);
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void ReadFrame()
    {
        if (TryTakeHeadersFrame())
        {
            if (_settled == 0)
            {
                AcceptHeaders();
            }

            return;
        }

        var mem = _buf.AsMemory(_filled, _buf.Length - _filled);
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

        _waitingRead = true;
        _readEpoch = _epoch;
        _readAwaiter = read.GetAwaiter();
        _readAwaiter.UnsafeOnCompleted(_continue);
    }

    private void OnFrameRead(int count)
    {
        _waitingRead = false;
        _readAwaiter = default;
        if (count > 0)
        {
            _filled += count;
        }

        if (count == 0 && !TryTakeHeadersFrame())
        {
            if (_filled == 0)
            {
                HandoffBeforeWrite(null, "empty-stream");
                return;
            }

            Fail(new Http3StreamException(Http3ErrorCode.FrameError, "HTTP/3 headers frame ended early."));
            return;
        }

        if (!TryTakeHeadersFrame())
        {
            ReadFrame();
            return;
        }

        if (_settled == 0)
        {
            AcceptHeaders();
        }
    }

    private void WaitForRequestEnd()
    {
        var scratch = ArrayPool<byte>.Shared.Rent(16);
        var read = _stream.ReadCore(scratch.AsMemory(0, 16), _token);
        if (read.IsCompletedSuccessfully)
        {
            try
            {
                FinishRequestEnd(read.GetAwaiter().GetResult(), scratch);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }

            return;
        }

        _ = FinishRequestEndAsync(read, scratch);
    }

    private async Task FinishRequestEndAsync(ValueTask<int> read, byte[] scratch)
    {
        int epoch = _epoch;
        int count;
        try
        {
            count = await read.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ArrayPool<byte>.Shared.Return(scratch);
            _loop.Post(() =>
            {
                if (_returned == 0 && _epoch == epoch)
                {
                    Fail(ex);
                }
            });
            return;
        }

        byte[] carried;
        try
        {
            carried = count > 0 ? scratch.AsSpan(0, count).ToArray() : [];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }

        try
        {
            _loop.Post(() =>
            {
                if (_returned == 0 && _epoch == epoch)
                {
                    FinishRequestEnd(count, carried);
                }
            });
        }
        catch (Exception ex)
        {
            _loop.Post(() =>
            {
                if (_returned == 0 && _epoch == epoch)
                {
                    Fail(ex);
                }
            });
        }
    }

    private void FinishRequestEnd(int count, byte[] scratch)
    {
        if (_settled != 0)
        {
            return;
        }

        if (count > 0)
        {
            _stream.Unread(scratch.AsSpan(0, count));
            if (!FrameCodec.ReadFrameHeader(_buf.AsSpan(0, _filled), out var type, out var length, out var header))
            {
                HandoffBeforeWrite(null, "request-end-unparsed");
                return;
            }

            var frame = CopyFrame(type, header, (int)length);
            if (_headers != null)
            {
                Http3RequestStream.ReturnHeaderList(_headers);
                _headers = null;
            }

            HandoffBeforeWrite(frame, "request-end-extra-frame");
            return;
        }

        AcceptHeaders();
    }

    private bool TryTakeHeadersFrame()
    {
        if (_filled < 2)
        {
            return false;
        }

        if (!FrameCodec.ReadFrameHeader(_buf.AsSpan(0, _filled), out var type, out var length, out var header))
        {
            return false;
        }

        if (type != Http3FrameType.Headers)
        {
            HandoffBeforeWrite(CopyFrame(type, header, (int)length), "first-frame-not-headers");
            return true;
        }

        var total = header + (int)length;
        if (_filled < total)
        {
            if (_buf.Length < total)
            {
                var next = ArrayPool<byte>.Shared.Rent(total);
                _buf.AsSpan(0, _filled).CopyTo(next);
                ArrayPool<byte>.Shared.Return(_buf);
                _buf = next;
            }

            return false;
        }

        return true;
    }

    private void AcceptHeaders()
    {
        if (!FrameCodec.ReadFrameHeader(_buf.AsSpan(0, _filled), out var type, out var length, out var header)
            || type != Http3FrameType.Headers)
        {
            return;
        }

        var total = header + (int)length;
        var headersFit = _filled == total;
        if (_headers == null)
        {
            _headers = Http3RequestStream.RentHeaderList();
            try
            {
                QpackDecoder.DecodeInto(_buf.AsMemory(header, (int)length), context: null, _headers, _connection.AuthorityCache, _token);
            }
            catch (Exception ex) when (ex is Http3ConnectionException or Http3StreamException)
            {
                Http3RequestStream.ReturnHeaderList(_headers);
                _headers = null;
                HandoffBeforeWrite(CopyFrame(type, header, (int)length), "qpack-decode-failed");
                return;
            }
        }

        // ExtractPseudoHeaders strips the colon fields. A GET whose FIN arrives after the
        // HEADERS frame calls AcceptHeaders again; a second extract would see an empty method.
        if (!_pseudosTaken)
        {
            (_decodedMethod, _decodedScheme, _decodedAuthority, _decodedPath, _decodedProtocol) =
                Http3RequestStream.ExtractPseudoHeaders(_headers!);
            _pseudosTaken = true;
        }

        var method = _decodedMethod;
        var scheme = _decodedScheme;
        var authority = _decodedAuthority;
        var path = _decodedPath;
        var protocol = _decodedProtocol;
        var hasBody = HasPositiveContentLength(_headers) || HasTransferEncoding(_headers);
        if (headersFit
            && !_stream.IsAtReadEnd
            && method is "GET" or "HEAD"
            && authority is not null
            && path is not null
            && protocol is null
            && !hasBody
            && !Http3RequestStream.DeclaresDecompressibleBody(_connection.ServerForRunner, _headers))
        {
            WaitForRequestEnd();
            return;
        }

        var headersOnly = _stream.IsAtReadEnd && headersFit;
        if (!headersOnly
            || method is not ("GET" or "HEAD")
            || authority is null
            || path is null
            || protocol is not null
            || hasBody
            || Http3RequestStream.DeclaresDecompressibleBody(_connection.ServerForRunner, _headers))
        {
            HandoffToFlatBeforeWrite("not-loop-get");
            return;
        }

        _method = method;
        _path = path.StartsWith('/') ? path : "/" + path;
        _authority = authority;
        _isHttps = string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase);
        _target = Http3OriginBridge.ResolveFlatOriginTarget(
            _connection.EndPointForRunner, authority, _isHttps, _connection.AuthorityCache);
        if (_connection.AuthForRunner.UpstreamHttpProtocol == UpstreamHttpProtocol.Http2)
        {
            StartH2OnLoop();
            return;
        }

        OpenOrigin();
    }

    private void StartH2OnLoop()
    {
        if (!_target.IsHttps)
        {
            HandoffToFlatBeforeWrite("h2-cleartext");
            return;
        }

        var server = _connection.ServerForRunner;
        var endPoint = _connection.EndPointForRunner;
        var auth = _connection.AuthForRunner;
        var key = Titanium.Web.Proxy.Http2.Http2OriginConnectionPool.BuildPoolKey(
            server, endPoint, auth.CustomUpStreamProxy, server.UpStreamEndPoint,
            _target.Host, _target.Port, _target.ConnectHost, _target.ConnectPort);
        var pool = H3OneThreadH2Pools.For(_loop);
        _h2PoolKey = key;
        _h2Loop = new H3OneThreadH2LoopAdapter(_loop);
        if (pool.TryRent(key, out var owner) && owner != null)
        {
            var request = new H3OneThreadH2Request(
                _h2Loop, _stream, _token, OnH2Completed, OnH2Failed);
            var scheme = _isHttps ? "https" : "http";
            if (owner.Connection.TryOpenStream(
                _method, scheme, _authority, _path, _headers!, request, out var streamId))
            {
                _h2Owner = owner;
                _h2Request = request;
                request.Bind(streamId, owner);
                owner.TryFlushOutput();
                return;
            }

            request.Dispose();
        }

        EnsureH2Dial(pool, key, server, endPoint, auth);
        HandoffToFlatBeforeWrite("h2-cold");
    }

    private void EnsureH2Dial(
        H3OneThreadH2Pool pool,
        string key,
        ProxyServer server,
        ProxyEndPoint endPoint,
        BeforeQuicAuthenticateEventArgs auth)
    {
        if (!pool.TryBeginDial(key))
        {
            return;
        }

        var loop = _loop;
        var target = _target;
        var client = _connection.ClientConnection;
        var token = _token;
        _ = Task.Run(async () =>
        {
            var (dialed, tls, nonDetachable) = await H3OneThreadH2Dialer.DialAsync(
                server, client, endPoint, target, auth, token).ConfigureAwait(false);
            loop.Post(() =>
            {
                if (dialed == null || tls == null)
                {
                    pool.EndDial(key, nonDetachable);
                    return;
                }

                if (!loop.IsCurrent)
                {
                    tls.Dispose();
                    Http3OriginBridge.ReleaseFlatOrigin(server, dialed, close: true);
                    pool.EndDial(key, false);
                    return;
                }

                H3OneThreadH2Origin? origin = null;
                try
                {
                    var limit = server.MaxDecodedHeaderListBytes > 0
                        ? server.MaxDecodedHeaderListBytes
                        : H3OneThreadH2Connection.BufferBytes;
                    origin = new H3OneThreadH2Origin(
                        new H3OneThreadH2LoopAdapter(loop), pool, key, server, dialed, tls, limit);
                    if (!pool.Add(key, origin) || !origin.Start())
                    {
                        pool.EndDial(key, false);
                        origin.Close();
                        return;
                    }
                }
                catch (Exception)
                {
                    pool.EndDial(key, false);
                    if (origin != null)
                    {
                        origin.Close();
                    }
                    else
                    {
                        tls.Dispose();
                        Http3OriginBridge.ReleaseFlatOrigin(server, dialed, close: true);
                    }
                }
            });
        }, CancellationToken.None);
    }

    private void OnH2Completed(H3OneThreadH2Request request)
    {
        if (_returned != 0 || !ReferenceEquals(_h2Request, request) || _settled != 0)
        {
            return;
        }

        _h2Request = null;
        _h2Owner = null;
        _h2PoolKey = null;
        _h2Loop = null;
        Succeed();
    }

    private void OnH2Failed(H3OneThreadH2Request request, Exception ex)
    {
        if (_returned != 0 || !ReferenceEquals(_h2Request, request) || _settled != 0)
        {
            return;
        }

        _h2Request = null;
        _h2Owner = null;
        _h2PoolKey = null;
        _h2Loop = null;
        Fail(ex);
    }

    private void OpenOrigin()
    {
        try
        {
            OpenOriginCore();
        }
        catch (Exception ex)
        {
            FailOrHandoffBeforeHead(ex, "open-origin-failed");
        }
    }

    private void OpenOriginCore()
    {
        if (H3OneThreadOriginPool.TryRent(_loop, _target, out var rented, out var rentedTls) && rented != null)
        {
            _origin = rented;
            _originTls = rentedTls;
            if (_target.IsHttps && _originTls == null)
            {
                Http3OriginBridge.ReleaseFlatOrigin(_connection.ServerForRunner, _origin, close: true);
                _origin = null;
            }
            else
            {
                _origin.TcpSocket.Blocking = false;
                _originFd = (int)_origin.TcpSocket.Handle;
                _originEpoch = _epoch;
                _loop.SetOriginHandler(_originFd, OnOriginReady);
                WriteOrigin();
                return;
            }
        }

        var loop = _loop;
        var target = _target;
        var connection = _connection;
        var token = _token;
        int epoch = _epoch;
        // The dial receives token and always posts its result (or cancellation error) back to the loop,
        // so opt out of skipping this work item explicitly (S8949).
        _ = Task.Run(async () =>
        {
            TcpServerConnection? dialed = null;
            Exception? error = null;
            try
            {
                dialed = await Http3OriginBridge.DialFlatOriginAsync(
                    connection.ServerForRunner, connection.ClientConnection, target, connection.AuthForRunner, token,
                    connection.EndPointForRunner).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            loop.Post(() =>
            {
                try
                {
                    if (_returned != 0 || _epoch != epoch)
                    {
                        if (dialed != null)
                        {
                            Http3OriginBridge.ReleaseFlatOrigin(connection.ServerForRunner, dialed, close: true);
                        }

                        return;
                    }

                    if (error != null)
                    {
                        Fail(error);
                        return;
                    }

                    _origin = dialed ?? throw new InvalidOperationException("The HTTP/1.1 origin connection was not established.");
                    if (target.IsHttps && !TryAttachOriginTls())
                    {
                        Http3OriginBridge.ReleaseFlatOrigin(connection.ServerForRunner, _origin, close: true);
                        _origin = null;
                        HandoffHttpsOrigin("https-origin-detach");
                        return;
                    }

                    _origin.TcpSocket.Blocking = false;
                    _originFd = (int)_origin.TcpSocket.Handle;
                    _originEpoch = _epoch;
                    _loop.WatchOrigin(_originFd, OnOriginReady);
                    WriteOrigin();
                }
                catch (Exception ex)
                {
                    FailOrHandoffBeforeHead(ex, "open-origin-failed");
                }
            });
        }, CancellationToken.None);
    }

    private void WriteOrigin()
    {
        var origin = _origin!;
        origin.TcpSocket.Blocking = false;
        var builder = HeaderBuilder.Rent();
        try
        {
            Http3OriginBridge.WriteFlatRequest(builder, _method, _path, _target.HostHeader, _headers!);
            var segment = builder.GetBuffer();
            if (_originTls != null)
            {
                if (!WriteOriginTls(segment.AsSpan()))
                {
                    return;
                }

                OnOriginReady(0);
                return;
            }

            var sent = 0;
            while (sent < segment.Count)
            {
                bool ready;
                int n;
                try
                {
                    ready = TrySend(origin.TcpSocket, segment.AsSpan(sent, segment.Count - sent), out n);
                }
                catch (Exception ex)
                {
                    FailOrHandoffBeforeHead(ex, "origin-send-failed");
                    return;
                }

                if (!ready)
                {
                    break;
                }

                if (n <= 0)
                {
                    if (TryHandoffOriginBeforeHead("origin-send-closed"))
                    {
                        return;
                    }

                    Fail(new Http3StreamException(Http3ErrorCode.InternalError, "The origin write closed."));
                    return;
                }

                sent += n;
            }

            if (sent < segment.Count)
            {
                _pendingWrite = segment.AsSpan(sent, segment.Count - sent).ToArray();
                _pendingWriteOffset = 0;
                _originFd = (int)origin.TcpSocket.Handle;
                _originEpoch = _epoch;
                _loop.SetOriginHandler(_originFd, OnOriginWritable);
                _loop.ModifyOrigin(_originFd, write: true);
                OnOriginWritable(0);
                return;
            }
        }
        finally
        {
            HeaderBuilder.Return(builder);
        }

        OnOriginReady(0);
    }

    private bool FlushOriginTls()
    {
        var origin = _origin!;
        var tls = _originTls!;
        while (tls.HasPendingWrite)
        {
            bool ready;
            int n;
            try
            {
                ready = TrySend(origin.TcpSocket, tls.PendingWrite, out n);
            }
            catch (Exception ex)
            {
                FailOrHandoffBeforeHead(ex, "origin-send-failed");
                return false;
            }

            if (!ready)
            {
                _originFd = (int)origin.TcpSocket.Handle;
                _originEpoch = _epoch;
                _loop.SetOriginHandler(_originFd, OnOriginWritable);
                _loop.ModifyOrigin(_originFd, write: true);
                return false;
            }

            if (n <= 0)
            {
                if (TryHandoffOriginBeforeHead("origin-send-closed"))
                {
                    return false;
                }

                Fail(new Http3StreamException(Http3ErrorCode.InternalError, "The origin write closed."));
                return false;
            }

            tls.AdvancePending(n);
        }

        return true;
    }

    private bool WriteOriginTls(ReadOnlySpan<byte> plaintext)
    {
        var tls = _originTls!;
        int offset = 0;
        while (offset < plaintext.Length || tls.HasPendingWrite)
        {
            if (!tls.HasPendingWrite)
            {
                int consumed = tls.ProtectAvailable(plaintext.Slice(offset));
                if (consumed < 0)
                {
                    if (TryHandoffOriginBeforeHead("https-origin-protect"))
                    {
                        return false;
                    }

                    Fail(new Http3StreamException(Http3ErrorCode.InternalError, "The origin TLS protect failed."));
                    return false;
                }

                if (consumed == 0)
                {
                    Fail(new Http3StreamException(Http3ErrorCode.InternalError, "The origin TLS protect made no progress."));
                    return false;
                }

                offset += consumed;
            }

            if (!FlushOriginTls())
            {
                if (offset < plaintext.Length)
                {
                    _pendingPlain = plaintext.Slice(offset).ToArray();
                }

                return false;
            }
        }

        _pendingPlain = null;
        return true;
    }

    private bool TryAttachOriginTls()
    {
        if (_origin == null)
        {
            return false;
        }

        _originTls = H3OneThreadOriginTls.TryAttach(_origin);
        return _originTls != null;
    }

    private void HandoffHttpsOrigin(string reason)
    {
        if (_filled >= 2
            && FrameCodec.ReadFrameHeader(_buf.AsSpan(0, _filled), out var type, out var length, out var header)
            && type == Http3FrameType.Headers
            && length <= int.MaxValue
            && _filled >= header + (int)length)
        {
            var frame = CopyFrame(type, header, (int)length);
            HandoffBeforeWrite(frame, reason);
            return;
        }

        HandoffToFlatBeforeWrite(reason);
    }

    private byte[]? _pendingWrite;
    private int _pendingWriteOffset;
    private byte[]? _pendingPlain;
    private H3OneThreadH2Request? _h2Request;
    private IH3OneThreadH2Owner? _h2Owner;
    private string? _h2PoolKey;
    private IH3OneThreadH2Loop? _h2Loop;

    private void OnOriginWritable(uint events)
    {
        _ = events;
        if (_returned != 0 || _originEpoch != _epoch || _settled != 0 || _origin == null)
        {
            return;
        }

        if (_originTls != null)
        {
            try
            {
                if (!FlushOriginTls())
                {
                    return;
                }

                if (_pendingPlain != null)
                {
                    var remaining = _pendingPlain;
                    _pendingPlain = null;
                    if (!WriteOriginTls(remaining))
                    {
                        return;
                    }
                }

                _loop.ModifyOrigin(_originFd, write: false);
                _originEpoch = _epoch;
                _loop.SetOriginHandler(_originFd, OnOriginReady);
                OnOriginReady(0);
            }
            catch (Exception ex)
            {
                FailOrHandoffBeforeHead(ex, "origin-writable-failed");
            }

            return;
        }

        if (_pendingWrite == null)
        {
            return;
        }

        try
        {
            var pending = _pendingWrite;
            var sent = _pendingWriteOffset;
            while (sent < pending.Length)
            {
                bool ready;
                int n;
                try
                {
                    ready = TrySend(_origin.TcpSocket, pending.AsSpan(sent), out n);
                }
                catch (Exception ex)
                {
                    FailOrHandoffBeforeHead(ex, "origin-send-failed");
                    return;
                }

                if (!ready)
                {
                    break;
                }

                if (n <= 0)
                {
                    if (TryHandoffOriginBeforeHead("origin-send-closed"))
                    {
                        return;
                    }

                    Fail(new Http3StreamException(Http3ErrorCode.InternalError, "The origin write closed."));
                    return;
                }

                sent += n;
            }

            if (sent < pending.Length)
            {
                _pendingWriteOffset = sent;
                return;
            }

            _pendingWrite = null;
            _pendingWriteOffset = 0;
            _loop.ModifyOrigin(_originFd, write: false);
            _originEpoch = _epoch;
            _loop.SetOriginHandler(_originFd, OnOriginReady);
            OnOriginReady(0);
        }
        catch (Exception ex)
        {
            FailOrHandoffBeforeHead(ex, "origin-writable-failed");
        }
    }

    private void UnwatchOrigin()
    {
        if (_originFd > 1)
        {
            _loop.UnwatchOrigin(_originFd);
            _originFd = -1;
        }
    }

    private void OnOriginReady(uint events)
    {
        _ = events;
        if (_returned != 0 || _originEpoch != _epoch || _settled != 0 || _origin == null)
        {
            return;
        }

        try
        {
            if (_writePending || _pausedForRoom || ClientReset())
            {
                if (ClientReset())
                {
                    Fail(new Http3StreamException(Http3ErrorCode.RequestCancelled, ClientResetMessage));
                }

                return;
            }

            if (_pendingWrite != null || _pendingPlain != null || (_originTls != null && _originTls.HasPendingWrite))
            {
                OnOriginWritable(events);
                return;
            }

            if (_bodyLength > 0)
            {
                ReadBody();
                return;
            }

            FillOrigin();
            if (!Http3OriginBridge.HeaderBlockReady(_origin.Stream))
            {
                if (_origin.Stream.IsClosed)
                {
                    if (TryHandoffOriginBeforeHead("origin-closed-before-head"))
                    {
                        return;
                    }

                    HandoffAfterHead("origin-closed-before-head");
                }

                return;
            }

            FinishKnownLengthOrHandoff();
        }
        catch (Exception ex)
        {
            FailOrHandoffBeforeHead(ex, "origin-read-failed");
        }
    }

    // An empty or full socket buffer is the normal end of a pass on this loop. The overloads that return the error keep it
    // from becoming an exception on every request.
    private static bool TrySend(Socket socket, ReadOnlySpan<byte> data, out int sent)
    {
        sent = socket.Send(data, SocketFlags.None, out var error);
        if (error is SocketError.WouldBlock or SocketError.IOPending)
        {
            return false;
        }

        if (error != SocketError.Success)
        {
            throw new SocketException((int)error);
        }

        return true;
    }

    private void FillOrigin()
    {
        var stream = _origin!.Stream;
        while (stream.HasFillRoom)
        {
            if (!stream.TryPrepareFill(out var window))
            {
                return;
            }

            if (_originTls != null)
            {
                int tlsRead = _originTls.ReadPlaintext(_origin.TcpSocket, window.Span);
                if (tlsRead == 0)
                {
                    if (_originTls.HasPendingWrite)
                    {
                        FlushOriginTls();
                    }

                    return;
                }

                if (tlsRead < 0)
                {
                    stream.MarkTransportClosed();
                    return;
                }

                stream.CommitDirectFill(tlsRead);
                if (Http3OriginBridge.HeaderBlockReady(stream) && _bodyLength == 0)
                {
                    return;
                }

                continue;
            }

            var read = _origin.TcpSocket.Receive(window.Span, SocketFlags.None, out var error);
            if (error is SocketError.WouldBlock or SocketError.IOPending)
            {
                return;
            }

            if (error == SocketError.Interrupted)
            {
                continue;
            }

            if (error != SocketError.Success || read == 0)
            {
                stream.MarkTransportClosed();
                return;
            }

            stream.CommitDirectFill(read);
            if (Http3OriginBridge.HeaderBlockReady(stream) && _bodyLength == 0)
            {
                return;
            }
        }
    }

    private void FinishKnownLengthOrHandoff()
    {
        if (!TryPeekHead(_origin!.Stream.UnreadSpan, out var status, out var contentLength, out var chunked, out var close))
        {
            Fail(new Http3StreamException(Http3ErrorCode.FrameError, "The origin status line could not be read."));
            return;
        }

        var mayHaveBody = Http3OriginBridge.ResponseMayHaveBody(status, _method, contentLength, chunked, close);
        if (status is >= 100 and < 200
            || chunked
            || (mayHaveBody && contentLength < 0))
        {
            HandoffAfterHead("chunked-or-unknown-length");
            return;
        }

        // TryReadBuffered expects the status line already consumed, the same as the flat runner.
        var statusTask = _origin.Stream.ReadResponseStatus(_token);
        if (!statusTask.IsCompletedSuccessfully)
        {
            HandoffAfterHead("status-read-incomplete");
            return;
        }

        var parsedStatus = statusTask.Result;
        if (parsedStatus == null)
        {
            Fail(new Http3StreamException(Http3ErrorCode.FrameError, "The origin closed before a status line."));
            return;
        }

        status = parsedStatus.Value.StatusCode;
        if (!H3H1QpackResponseReader.TryReadBuffered(_origin.Stream, status, qpackContext: null, out var parsed)
            || parsed is null)
        {
            Fail(new Http3StreamException(Http3ErrorCode.FrameError, "The origin head could not be read on the loop."));
            return;
        }

        _qpack = parsed.Value.QpackHeaders;
        _qpackLength = parsed.Value.QpackLength;
        _qpackRented = parsed.Value.QpackRented;
        _closeOrigin = parsed.Value.ConnectionClose;
        if (!mayHaveBody)
        {
            WriteClient(ReadOnlyMemory<byte>.Empty);
            return;
        }

        if (contentLength > int.MaxValue)
        {
            HandoffAfterHead("known-length-too-large");
            return;
        }

        _bodyLength = (int)contentLength;
        ReadBody();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReadBody()
    {
        while (_bodySent < _bodyLength)
        {
            if (_writePending || _pausedForRoom || ClientReset())
            {
                if (ClientReset())
                {
                    Fail(new Http3StreamException(Http3ErrorCode.RequestCancelled, ClientResetMessage));
                }

                return;
            }

            if (BodyAtHighWater())
            {
                PauseForRoom();
                return;
            }

            Interlocked.Increment(ref OriginBodyReadsForTest);
            var before = _bodySent;
            var drained = false;
            if ((_headersWritten || _origin!.Stream.UnreadCount > 0 || FillForFirstBody())
                && ((!_headersWritten && !WriteHeaders()) || !WriteAvailableBody(out drained)))
            {
                return;
            }

            if (_bodySent > before && !drained)
            {
                continue;
            }

            if (_bodySent < _bodyLength)
            {
                if (_origin!.Stream.IsClosed)
                {
                    Fail(new Http3StreamException(Http3ErrorCode.FrameError, "The origin body ended early."));
                }

                // The socket is empty. Its next readiness event continues the body.
                return;
            }
        }

        if (!_writePending)
        {
            FinishBody();
        }
    }

    // The headers wait for the first body bytes, so that both can leave together.
    private bool FillForFirstBody()
    {
        FillOrigin();
        return _origin!.Stream.UnreadCount > 0;
    }

    private int ReceiveBody(Span<byte> destination)
    {
        var stream = _origin!.Stream;
        while (!stream.IsClosed)
        {
            if (_originTls != null)
            {
                int tlsRead = _originTls.ReadPlaintext(_origin.TcpSocket, destination);
                if (tlsRead > 0)
                {
                    return tlsRead;
                }

                if (tlsRead == 0)
                {
                    if (_originTls.HasPendingWrite)
                    {
                        FlushOriginTls();
                    }

                    return 0;
                }

                stream.MarkTransportClosed();
                return 0;
            }

            var read = _origin.TcpSocket.Receive(destination, SocketFlags.None, out var error);
            if (error == SocketError.Success && read > 0)
            {
                return read;
            }

            if (error is SocketError.WouldBlock or SocketError.IOPending)
            {
                return 0;
            }

            if (error != SocketError.Interrupted)
            {
                stream.MarkTransportClosed();
            }
        }

        return 0;
    }

    // Sends the body bytes that are here now as one DATA frame. "drained" means that the origin socket has nothing more to
    // read, or is closed. False means that the write or the send queue makes this response wait.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool WriteAvailableBody(out bool drained)
    {
        drained = false;
        var stream = _origin!.Stream;
        var want = Math.Min(H3DataWire.MaxPayload, _bodyLength - _bodySent);
        var take = 0;
        var buffer = RentRelay();
        if (stream.UnreadCount > 0)
        {
            // The read that brought the response head also brought the start of the body.
            take = Math.Min(stream.UnreadCount, want);
            stream.UnreadSpan.Slice(0, take).CopyTo(buffer.AsSpan(H3DataWire.HeaderReserve, take));
            stream.ConsumeUnread(take);
        }

        // The rest goes from the socket straight into the buffer that is sent, never past the end of this body.
        while (take < want && !drained)
        {
            var read = ReceiveBody(buffer.AsSpan(H3DataWire.HeaderReserve + take, want - take));
            take += read;
            drained = read == 0;
        }

        if (take <= 0)
        {
            ReturnRelay(buffer);
            return true;
        }

        var start = H3DataWire.PrefixDataHeader(buffer, take);
        _bodySent += take;
        _bytesSinceFlush += take;
        var last = _bodySent >= _bodyLength;
        Interlocked.Exchange(ref FirstBodyWriteForTest, 1);
        if (!WriteOwned(buffer, start, H3DataWire.HeaderReserve - start + take, last))
        {
            return false;
        }

        if (!last && BodyAtHighWater())
        {
            PauseForRoom();
            return false;
        }

        return true;
    }

    private bool WriteHeaders()
    {
        var write = Http3Frame.WriteAsync(_stream, Http3FrameType.Headers, _qpack.AsMemory(0, _qpackLength), _token, completeWrites: false);
        _headersWritten = true;
        return FinishWrite(write);
    }

    private bool WriteOwned(byte[] buffer, int offset, int length, bool last)
    {
        _relayHandedOff = true;
        var write = _stream.WriteOwnedAsync(buffer, offset, length, completeWrites: last, ReturnRelay, _token);
        return FinishWrite(write);
    }

    private bool FinishWrite(ValueTask write)
    {
        if (write.IsCompletedSuccessfully)
        {
            write.GetAwaiter().GetResult();
            return true;
        }

        PauseForWrite(write);
        return false;
    }

    private int BodyQueued()
    {
        _stream.GetStreamSendBacklog(out int unsent, out int pending);
        int queued = unsent > pending ? unsent : pending;
        if (_bytesSinceFlush > queued)
        {
            queued = _bytesSinceFlush;
        }

        return queued;
    }

    private bool BodyAtHighWater()
    {
        // Bytes written since the last resume already fill the high-water mark, and owned relay
        // buffers stay rented until ACK. Either check avoids the session gate on the common pause.
        if (_bytesSinceFlush >= BodyHighWater || Volatile.Read(ref _relayHeld) >= BodyHeldHighWater)
        {
            return true;
        }

        // Owned relay buffers stay rented until the peer acknowledges the frames, so unsent
        // stream bytes drop to zero after a flush while memory is still held.
        return BodyQueued() >= BodyHighWater;
    }

    private void PauseForRoom()
    {
        if (_pausedForRoom || _settled != 0)
        {
            return;
        }

        _pausedForRoom = true;
        _loop.AddPausedWriter(_stream.ManagedSession, _resumeFromRoom);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ResumeFromRoom()
    {
        if (_returned != 0 || _settled != 0)
        {
            _pausedForRoom = false;
            return;
        }

        _bytesSinceFlush = 0;
        if (Volatile.Read(ref _relayHeld) >= BodyHeldHighWater)
        {
            _loop.AddPausedWriter(_stream.ManagedSession, _resumeFromRoom);
            return;
        }

        _stream.GetStreamSendBacklog(out int unsent, out int pending);
        if (unsent >= BodyLowWater || pending >= BodyLowWater)
        {
            _loop.AddPausedWriter(_stream.ManagedSession, _resumeFromRoom);
            return;
        }

        _pausedForRoom = false;
        try
        {
            if (ClientReset())
            {
                Fail(new Http3StreamException(Http3ErrorCode.RequestCancelled, ClientResetMessage));
                return;
            }

            if (_bodyLength > 0)
            {
                ReadBody();
                return;
            }

            OnOriginReady(0);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void PauseForWrite(ValueTask write)
    {
        _writePending = true;
        _pendingClientWrite = write;
        _writeEpoch = _epoch;
        if (write.IsCompleted)
        {
            OnWriteDone();
            return;
        }

        write.GetAwaiter().UnsafeOnCompleted(_onWriteDone);
    }

    private void OnWriteDone()
    {
        if (_returned != 0 || _writeEpoch != _epoch || _loop is null)
        {
            return;
        }

        if (_loop.IsCurrent)
        {
            FinishWriteDone();
            return;
        }

        _loop.Post(FinishWriteDone);
    }

    private void FinishWriteDone()
    {
        if (_returned != 0 || _writeEpoch != _epoch || _settled != 0)
        {
            _writePending = false;
            _pendingClientWrite = default;
            return;
        }

        try
        {
            var pending = _pendingClientWrite;
            _pendingClientWrite = default;
            _writePending = false;
            pending.GetAwaiter().GetResult();
            if (ClientReset())
            {
                Fail(new Http3StreamException(Http3ErrorCode.RequestCancelled, ClientResetMessage));
                return;
            }

            if (_bodyLength > 0)
            {
                ReadBody();
                return;
            }

            OnOriginReady(0);
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void FinishBody()
    {
        if (_bodySent < _bodyLength)
        {
            Fail(new Http3StreamException(Http3ErrorCode.FrameError, "The origin body ended early."));
            return;
        }

        Succeed();
    }

    private bool ClientReset()
    {
        if (_token.IsCancellationRequested || _stream.ClientResetObserved)
        {
            return true;
        }

        if (_stream.CanWrite)
        {
            return false;
        }

        // The last DATA write finishes the stream. That is our own end, not a client reset.
        return _bodyLength <= 0 || !_headersWritten || _bodySent < _bodyLength;
    }

    private byte[] RentRelay()
    {
        var buffer = _bufferPool!.GetBuffer(H3DataWire.BufferBytes);
        _relayBuf = buffer;
        _relayHandedOff = false;
        _relayEpoch = _epoch;
        Interlocked.Increment(ref RelayBuffersRentedForTest);
        Interlocked.Add(ref RelayOutstandingBytesForTest, buffer.Length);
        Interlocked.Add(ref _relayHeld, buffer.Length);
        return buffer;
    }

    private void ReturnRelay(byte[] buffer)
    {
        Interlocked.Increment(ref RelayBuffersReturnedForTest);
        Interlocked.Add(ref RelayOutstandingBytesForTest, -buffer.Length);
        _bufferPool!.ReturnBuffer(buffer);
        if (_returned != 0 || _relayEpoch != _epoch)
        {
            return;
        }

        Interlocked.Add(ref _relayHeld, -buffer.Length);
        if (ReferenceEquals(_relayBuf, buffer))
        {
            _relayBuf = null;
            _relayHandedOff = false;
        }
    }

    private void WriteClient(ReadOnlyMemory<byte> body)
    {
        ValueTask write = body.Length > 0
            ? Http3Frame.WriteHeadersAndDataAsync(_stream, _qpack.AsMemory(0, _qpackLength), body, _token, completeWrites: true)
            : Http3Frame.WriteAsync(_stream, Http3FrameType.Headers, _qpack.AsMemory(0, _qpackLength), _token, completeWrites: true);
        if (write.IsCompletedSuccessfully)
        {
            write.GetAwaiter().GetResult();
            Succeed();
            return;
        }

        CountCompletion();
        _ = FinishWriteAsync(write);
    }

    private async Task FinishWriteAsync(ValueTask write)
    {
        int epoch = _epoch;
        try
        {
            await write.ConfigureAwait(false);
            _loop.Post(() =>
            {
                if (_returned == 0 && _epoch == epoch)
                {
                    Succeed();
                }
            });
        }
        catch (Exception ex)
        {
            _loop.Post(() =>
            {
                if (_returned == 0 && _epoch == epoch)
                {
                    Fail(ex);
                }
            });
        }
    }

    private void FailOrHandoffBeforeHead(Exception ex, string reason)
    {
        try
        {
            if (TryHandoffOriginBeforeHead(reason))
            {
                return;
            }
        }
        catch (Exception handoffError)
        {
            Fail(handoffError);
            return;
        }

        Fail(ex);
    }

    private bool TryHandoffOriginBeforeHead(string reason)
    {
        if (_settled != 0 || _headersWritten || _qpack != null)
        {
            return false;
        }

        if (_origin != null && _origin.Stream.UnreadCount > 0)
        {
            return false;
        }

        if (_filled < 2
            || !FrameCodec.ReadFrameHeader(_buf.AsSpan(0, _filled), out var type, out var length, out var header)
            || type != Http3FrameType.Headers
            || length > int.MaxValue
            || _filled < header + (int)length)
        {
            return false;
        }

        // Loop-off takes every eligible GET on the flat runner, which retries a dead pooled
        // origin once and then answers 503. Hand the same request there even when the FIN
        // arrived after HEADERS or the header block is small: the complex path maps that
        // origin close to 502 and the two modes disagree.
        _pendingWrite = null;
        _pendingWriteOffset = 0;
        _pendingPlain = null;
        UnwatchOrigin();
        ReleaseOrigin(close: true);
        HandoffToFlatBeforeWrite(reason);
        return true;
    }

    private void HandoffBeforeWrite(Http3Frame? frame, string reason)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref HandoffsBeforeWrite);
        HandoffReasons.AddOrUpdate(reason, 1, static (_, n) => n + 1);
        ReleaseBuffers();
        var headers = _headers;
        _headers = null;
        if (headers != null)
        {
            Http3RequestStream.ReturnHeaderList(headers);
        }

        _connection.HandoffRequest(_stream, frame, _token);
        ReturnToPool();
    }

    private void HandoffToFlatBeforeWrite(string reason)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref HandoffsBeforeWrite);
        HandoffReasons.AddOrUpdate(reason, 1, static (_, n) => n + 1);
        if (_headers != null)
        {
            Http3RequestStream.ReturnHeaderList(_headers);
            _headers = null;
        }

        if (_filled > 0)
        {
            _stream.Unread(_buf.AsSpan(0, _filled));
            _filled = 0;
        }

        ReleaseBuffers();
        if (!_connection.TryHandoffToFlat(_stream, _token))
        {
            _connection.HandoffRequest(_stream, null, _token);
        }

        ReturnToPool();
    }

    private void HandoffAfterHead(string reason)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref HandoffsAfterHead);
        HandoffReasons.AddOrUpdate(reason, 1, static (_, n) => n + 1);
        UnwatchOrigin();
        var origin = _origin;
        _origin = null;
        if (origin != null)
        {
            if (_originTls != null)
            {
                if (!_originTls.TryReattach(origin.Stream))
                {
                    _originTls.Dispose();
                    _originTls = null;
                    Http3OriginBridge.ReleaseFlatOrigin(_connection.ServerForRunner, origin, close: true);
                    origin = null;
                }
                else
                {
                    _originTls = null;
                }
            }

            if (origin != null)
            {
                origin.TcpSocket.Blocking = true;
            }
        }
        var headers = _headers ?? Http3RequestStream.RentHeaderList();
        _headers = null;
        ReleaseBuffers();
        if (origin == null)
        {
            _connection.HandoffRequest(_stream, null, _token);
            Http3RequestStream.ReturnHeaderList(headers);
            ReturnToPool();
            return;
        }

        _connection.HandoffOriginRelay(new Http3Connection.RelayHandoff(_stream, origin, _method, _authority, _path, _isHttps, headers, _token));
        ReturnToPool();
    }

    private void CountCompletion()
    {
        if (_counted)
        {
            return;
        }

        _counted = true;
        Interlocked.Increment(ref LoopCompletions);
    }

    private void Succeed()
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
        {
            return;
        }

        CountCompletion();
        _loop.RemovePausedWriter(_stream.ManagedSession, _resumeFromRoom);
        ReleaseOrigin(close: _closeOrigin || (_origin?.Stream.IsClosed ?? true));
        ReleaseBuffers();
        if (_headers != null)
        {
            Http3RequestStream.ReturnHeaderList(_headers);
            _headers = null;
        }

        try
        {
            if (_stream.CanWrite)
            {
                _stream.CompleteWrites();
            }
        }
        catch (Exception)
        {
            // The stream is already completing; a write completion error must not block cleanup.
        }

        _stream.Dispose();
        _connection.ExitBackground();
        ReturnToPool();
    }

    private void Fail(Exception ex)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
        {
            return;
        }

        _loop.RemovePausedWriter(_stream.ManagedSession, _resumeFromRoom);
        UnwatchOrigin();
        ReleaseOrigin(close: true);
        ReleaseBuffers();
        if (_headers != null)
        {
            Http3RequestStream.ReturnHeaderList(_headers);
            _headers = null;
        }

        if (ex is Http3StreamException)
        {
            ProxyMetrics.ParserError("http3");
        }

        var errorCode = ex is Http3StreamException streamError
            ? streamError.ErrorCode
            : Http3ErrorCode.InternalError;
        try
        {
            _stream.Abort(QuicAbortDirection.Write, (long)errorCode);
            if (ex is Http3StreamException)
            {
                _stream.Abort(QuicAbortDirection.Read, (long)errorCode);
            }
        }
        catch (Exception)
        {
            // Aborting a failing stream is best effort; cleanup must still run.
        }

        _stream.Dispose();
        _connection.ExitBackground();
        ReturnToPool();
    }

    private void ReleaseOrigin(bool close)
    {
        var origin = _origin;
        _origin = null;
        if (origin == null)
        {
            return;
        }

        if (!close
            && !origin.IsClosed
            && origin.Stream.UnreadCount == 0
            && (_originTls == null || (!_originTls.IsClosed && !_originTls.WriteKeyUpdateDue && !_originTls.HasPendingWrite)))
        {
            H3OneThreadOriginPool.Return(_loop, _target, origin, _connection.ServerForRunner, _originTls);
            _originTls = null;
            _originFd = -1;
            return;
        }

        UnwatchOrigin();
        _originTls?.Dispose();
        _originTls = null;
        Http3OriginBridge.ReleaseFlatOrigin(_connection.ServerForRunner, origin, close: true);
    }

    private void ReleaseBuffers()
    {
        if (_relayBuf != null && !_relayHandedOff)
        {
            ReturnRelay(_relayBuf);
        }

        if (_qpackRented && _qpack != null)
        {
            ArrayPool<byte>.Shared.Return(_qpack);
            _qpackRented = false;
        }

        _qpack = null;
    }

    private void ReturnToPool()
    {
        if (Interlocked.Exchange(ref _returned, 1) != 0)
        {
            return;
        }

        ReleaseBuffers();
        if (_headers != null)
        {
            Http3RequestStream.ReturnHeaderList(_headers);
            _headers = null;
        }

        _connection = null!;
        _stream = null!;
        _loop = null!;
        _origin = null;
        _originTls = null;
        _originFd = -1;
        _filled = 0;
        _waitingRead = false;
        _readAwaiter = default;
        _pendingClientWrite = default;
        _writePending = false;
        _pendingWrite = null;
        _pendingWriteOffset = 0;
        _pendingPlain = null;
        var h2Request = _h2Request;
        var h2Owner = _h2Owner;
        _h2Request = null;
        _h2Owner = null;
        _h2PoolKey = null;
        _h2Loop = null;
        if (h2Request != null)
        {
            h2Owner?.CancelStream(h2Request.StreamId);
            h2Request.Dispose();
        }

        if (_buf.Length > 16 * 1024)
        {
            ArrayPool<byte>.Shared.Return(_buf);
            _buf = ArrayPool<byte>.Shared.Rent(1024);
        }

        DriverPool.Return(this);
    }

    private Http3Frame CopyFrame(ulong type, int header, int length)
    {
        var total = header + length;
        if (_filled > total)
        {
            _stream.Unread(_buf.AsSpan(total, _filled - total));
        }

        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(length, 1));
        _buf.AsSpan(header, length).CopyTo(rented);
        return Http3Frame.FromRented(type, rented, length);
    }

    private static bool HasPositiveContentLength(List<(string Name, string Value)> headers)
    {
        foreach (var (name, value) in headers)
        {
            if (name.Equals("content-length", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(value, out var length)
                && length > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTransferEncoding(List<(string Name, string Value)> headers)
    {
        foreach (var (name, _) in headers)
        {
            if (name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryPeekHead(
        ReadOnlySpan<byte> span,
        out int status,
        out long contentLength,
        out bool chunked,
        out bool close)
    {
        status = 0;
        contentLength = -1;
        chunked = false;
        close = false;
        var end = IndexOfHeaderEnd(span);
        if (end < 0)
        {
            return false;
        }

        var start = Http3OriginBridge.SkipLeadingBlankLines(span);
        var head = span.Slice(start);
        var headerEnd = end - start;
        // IndexOfHeaderEnd already required a newline, so the status line always ends.
        var lineEnd = head.IndexOf((byte)'\n');
        var statusLine = head.Slice(0, lineEnd);
        if (statusLine.Length > 0 && statusLine[^1] == (byte)'\r')
        {
            statusLine = statusLine.Slice(0, statusLine.Length - 1);
        }

        var firstSpace = statusLine.IndexOf((byte)' ');
        if (firstSpace < 0 || firstSpace + 4 > statusLine.Length)
        {
            return false;
        }

        var code = statusLine.Slice(firstSpace + 1, 3);
        if (code[0] is < (byte)'0' or > (byte)'9'
            || code[1] is < (byte)'0' or > (byte)'9'
            || code[2] is < (byte)'0' or > (byte)'9')
        {
            return false;
        }

        status = ((code[0] - (byte)'0') * 100) + ((code[1] - (byte)'0') * 10) + (code[2] - (byte)'0');
        if (firstSpace + 4 < statusLine.Length && statusLine[firstSpace + 4] != (byte)' ')
        {
            return false;
        }

        var rest = head.Slice(lineEnd + 1, headerEnd - (lineEnd + 1));
        while (rest.Length > 0)
        {
            var next = rest.IndexOf((byte)'\n');
            var line = next < 0 ? rest : rest.Slice(0, next);
            if (line.Length > 0 && line[^1] == (byte)'\r')
            {
                line = line.Slice(0, line.Length - 1);
            }

            var colon = line.IndexOf((byte)':');
            if (colon > 0)
            {
                var name = line.Slice(0, colon);
                var value = Trim(line.Slice(colon + 1));
                if (AsciiEquals(name, "content-length") && long.TryParse(value, out var parsed) && parsed >= 0)
                {
                    contentLength = parsed;
                }
                else if (AsciiEquals(name, "transfer-encoding") && ContainsAscii(value, "chunked"))
                {
                    chunked = true;
                }
                else if (AsciiEquals(name, "connection") && AsciiEquals(value, "close"))
                {
                    close = true;
                }
            }

            if (next < 0)
            {
                break;
            }

            rest = rest.Slice(next + 1);
        }

        return true;
    }

    private static int IndexOfHeaderEnd(ReadOnlySpan<byte> span)
    {
        var start = Http3OriginBridge.SkipLeadingBlankLines(span);
        var head = span.Slice(start);
        for (var i = 0; i < head.Length; i++)
        {
            if (head[i] != (byte)'\n')
            {
                continue;
            }

            if (i > 0 && head[i - 1] == (byte)'\n')
            {
                return start + i + 1;
            }

            if (i >= 3 && head[i - 1] == (byte)'\r' && head[i - 2] == (byte)'\n' && head[i - 3] == (byte)'\r')
            {
                return start + i + 1;
            }
        }

        return -1;
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> value)
    {
        var start = 0;
        while (start < value.Length && value[start] is (byte)' ' or (byte)'\t')
        {
            start++;
        }

        var end = value.Length;
        while (end > start && value[end - 1] is (byte)' ' or (byte)'\t')
        {
            end--;
        }

        return value.Slice(start, end - start);
    }

    private static bool AsciiEquals(ReadOnlySpan<byte> value, string ascii)
    {
        if (value.Length != ascii.Length)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var a = value[i];
            var b = (byte)ascii[i];
            if (a is >= (byte)'A' and <= (byte)'Z')
            {
                a = (byte)(a + 32);
            }

            if (a != b)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsAscii(ReadOnlySpan<byte> value, string ascii)
    {
        if (value.Length < ascii.Length)
        {
            return false;
        }

        for (var i = 0; i <= value.Length - ascii.Length; i++)
        {
            if (AsciiEquals(value.Slice(i, ascii.Length), ascii))
            {
                return true;
            }
        }

        return false;
    }

    internal static unsafe bool OriginStillOpen(int fd, TcpServerConnection origin) // NOSONAR S6640 -- recv peeks one byte into a stack local.
    {
        if (origin.IsClosed || fd < 0)
        {
            return false;
        }

        byte b = 0;
        nint n = LinuxEpollNative.Recv(fd, &b, 1, LinuxEpollNative.MsgPeek | LinuxEpollNative.MsgDontWait);
        if (n > 0 || n == 0)
        {
            return false;
        }

        return Marshal.GetLastPInvokeError() == LinuxEpollNative.EAgain;
    }
}

/// <summary>Idle HTTP/1.1 origin sockets owned by one loop. The process idle limit is split across loops.</summary>
internal static class H3OneThreadOriginPool
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ManagedQuicListener.OneThreadLoop, LoopIdle> Pools = new();

    internal static bool TryRent(
        ManagedQuicListener.OneThreadLoop loop,
        Http3OriginBridge.FlatOriginTarget target,
        out TcpServerConnection? connection,
        out H3OneThreadOriginTls? tls)
    {
        connection = null;
        tls = null;
        if (!Pools.TryGetValue(loop, out var idle))
        {
            return false;
        }

        return idle.TryRentIdle(target, out connection, out tls);
    }

    internal static void Return(
        ManagedQuicListener.OneThreadLoop loop,
        Http3OriginBridge.FlatOriginTarget target,
        TcpServerConnection connection,
        ProxyServer server,
        H3OneThreadOriginTls? tls = null)
    {
        var idle = Pools.GetOrAdd(loop, static key => new LoopIdle(key));
        if (!idle.TryReturn(target, connection, server, tls))
        {
            tls?.Dispose();
            loop.UnwatchOrigin((int)connection.TcpSocket.Handle);
            Http3OriginBridge.ReleaseFlatOrigin(server, connection, close: true);
        }
    }

    private sealed class LoopIdle
    {
        private readonly ManagedQuicListener.OneThreadLoop _loop;
        private readonly List<(Http3OriginBridge.FlatOriginTarget Target, TcpServerConnection Connection, H3OneThreadOriginTls? Tls)> _idle = [];
        private ProxyServer? _server;

        internal LoopIdle(ManagedQuicListener.OneThreadLoop loop) => _loop = loop;

        internal bool TryRentIdle(
            Http3OriginBridge.FlatOriginTarget target,
            out TcpServerConnection? connection,
            out H3OneThreadOriginTls? tls)
        {
            connection = null;
            tls = null;
            for (var i = _idle.Count - 1; i >= 0; i--)
            {
                var entry = _idle[i];
                if (entry.Connection.IsClosed
                    || entry.Connection.Stream.UnreadCount != 0
                    || (entry.Target.IsHttps && entry.Tls is null))
                {
                    Drop(i);
                    continue;
                }

                if (entry.Target.Host == target.Host && entry.Target.Port == target.Port && entry.Target.IsHttps == target.IsHttps)
                {
                    _idle.RemoveAt(i);
                    connection = entry.Connection;
                    tls = entry.Tls;
                    return true;
                }
            }

            return false;
        }

        internal bool TryReturn(
            Http3OriginBridge.FlatOriginTarget target,
            TcpServerConnection connection,
            ProxyServer server,
            H3OneThreadOriginTls? tls)
        {
            _server = server;
            if (target.IsHttps && tls is null)
            {
                return false;
            }

            var loops = Math.Max(1, H3OneThreadGate.LoopCount);
            var cap = Math.Max(1, server.MaxCachedConnections / loops);
            if (_idle.Count >= cap)
            {
                return false;
            }

            _idle.Add((target, connection, tls));
            var fd = (int)connection.TcpSocket.Handle;
            _loop.SetOriginHandler(fd, events => OnIdle(connection, events));
            return true;
        }

        private void OnIdle(TcpServerConnection connection, uint events)
        {
            for (var i = 0; i < _idle.Count; i++)
            {
                if (!ReferenceEquals(_idle[i].Connection, connection))
                {
                    continue;
                }

                try
                {
                    var fd = (int)connection.TcpSocket.Handle;
                    var tls = _idle[i].Tls;
                    if (tls != null)
                    {
                        connection.TcpSocket.Blocking = false;
                        if (!tls.TryKeepIdle(connection.TcpSocket)
                            || (events & (uint)(LinuxEpollNative.EpollErr | LinuxEpollNative.EpollHup | LinuxEpollNative.EpollRdHup)) != 0)
                        {
                            Drop(i);
                        }

                        return;
                    }

                    if (!H3OneThreadHttpDriver.OriginStillOpen(fd, connection)
                        || (events & (uint)(LinuxEpollNative.EpollErr | LinuxEpollNative.EpollHup | LinuxEpollNative.EpollRdHup)) != 0)
                    {
                        Drop(i);
                    }
                }
                catch (Exception)
                {
                    Drop(i);
                }

                return;
            }
        }

        private void Drop(int index)
        {
            var entry = _idle[index];
            var connection = entry.Connection;
            _idle.RemoveAt(index);
            entry.Tls?.Dispose();
            _loop.UnwatchOrigin((int)connection.TcpSocket.Handle);
            if (_server != null)
            {
                Http3OriginBridge.ReleaseFlatOrigin(_server, connection, close: true);
            }
        }
    }
}
