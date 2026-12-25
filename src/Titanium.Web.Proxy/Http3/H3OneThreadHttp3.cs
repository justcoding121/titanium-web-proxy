#pragma warning disable CA1416
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Http3;
using Titanium.Quic;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Http3FrameCodec = Titanium.Http3.Http3FrameCodec;

namespace Titanium.Web.Proxy.Http3;

/// <summary>Throwaway HTTP/3 driver for the one-thread loop. GET only, plain HTTP/1.1 origin.</summary>
internal static class H3OneThreadHttp3
{
    private static readonly ConcurrentDictionary<ManagedQuicConnection, Conn> Connections = new();

    private static readonly ConcurrentDictionary<ManagedQuicListener.OneThreadLoop, LoopState> Loops = new();

    private static int _hooked;

    internal static void EnsureHooked()
    {
        if (Interlocked.Exchange(ref _hooked, 1) != 0)
        {
            return;
        }

        ManagedQuicListener.OneThreadAfterConnection = OnConnection;
        ManagedQuicListener.OneThreadBeforeStop = ReleaseAllLive;
    }

    internal static void ReleaseAllLive()
    {
        foreach (KeyValuePair<ManagedQuicListener.OneThreadLoop, LoopState> pair in Loops)
        {
            ManagedQuicListener.OneThreadLoop loop = pair.Key;
            LoopState state = pair.Value;
            if (H3OneThreadGate.OnLoop && ReferenceEquals(H3OneThreadGate.CurrentLoop, loop))
            {
                FailLive(state);
                continue;
            }

            using var done = new ManualResetEventSlim(false);
            loop.Post(() =>
            {
                FailLive(state);
                done.Set();
            });
            done.Wait(2000);
        }
    }

    private static void FailLive(LoopState state)
    {
        Request[] live = state.Live.ToArray();
        for (int i = 0; i < live.Length; i++)
        {
            live[i].FailFromClose();
        }
    }

    internal static bool TryAttach(
        ManagedQuicConnection connection,
        ProxyEndPoint endPoint,
        BeforeQuicAuthenticateEventArgs auth,
        ProxyServer server)
    {
        if (!H3OneThreadGate.Enabled || !H3FlatRequestRunner.CanAttempt(server, endPoint, auth))
        {
            return false;
        }

        EnsureHooked();
        if (!ManagedQuicListener.TryGetLoop(connection, out var loop) || loop is null)
        {
            return false;
        }

        if (H3OneThreadGate.PlaceEnabled)
        {
            loop = ManagedQuicListener.PlaceAfterHandshake(connection, loop);
        }

        var conn = new Conn(connection, endPoint, auth, server, loop);
        if (!Connections.TryAdd(connection, conn))
        {
            return true;
        }

        loop.NoteClient();
        loop.NotePostStart();
        loop.Post(conn.Start);
        return true;
    }

    private static void OnConnection(ManagedQuicConnection connection)
    {
        if (Connections.TryGetValue(connection, out Conn? conn))
        {
            if (!ReferenceEquals(H3OneThreadGate.CurrentLoop, conn.Loop))
            {
                conn.Loop.NotePostPump();
                conn.Loop.Post(conn.Pump);
                return;
            }

            conn.Pump();
        }
    }

#if DEBUG
    private static readonly ConcurrentDictionary<byte[], byte> PoolOwned = new(ReferenceEqualityComparer.Instance);

    private static int _poolOwnedLive;

    private static int _poolOwnedDouble;

    internal static int PoolOwnedLive => Volatile.Read(ref _poolOwnedLive);

    internal static int PoolOwnedDouble => Volatile.Read(ref _poolOwnedDouble);

    internal static void ReadOriginCounts(out int live, out int doubles, out int rented, out int returned)
    {
        live = 0;
        doubles = 0;
        rented = 0;
        returned = 0;
        foreach (LoopState state in Loops.Values)
        {
            state.ReadOriginCounts(ref live, ref doubles, ref rented, ref returned);
        }
    }
#endif

    [Conditional("DEBUG")]
    private static void NotePoolRent(byte[] buffer)
    {
#if DEBUG
        if (!PoolOwned.TryAdd(buffer, 0))
        {
            Interlocked.Increment(ref _poolOwnedDouble);
        }

        Interlocked.Increment(ref _poolOwnedLive);
#endif
    }

    private static void ReturnPoolOwned(byte[] buffer)
    {
#if DEBUG
        if (!PoolOwned.TryRemove(buffer, out _))
        {
            Interlocked.Increment(ref _poolOwnedDouble);
        }
        else
        {
            Interlocked.Decrement(ref _poolOwnedLive);
        }
#endif
        ArrayPool<byte>.Shared.Return(buffer);
    }

    private sealed class LoopState
    {
        internal readonly Stack<TcpServerConnection> Idle = new();

        internal readonly Dictionary<int, TcpServerConnection> IdleByFd = new();

        internal readonly Stack<byte[]> OriginBufs = new();

        internal readonly Stack<byte[]> HeaderBufs = new();

        internal readonly List<Request> Live = [];

#if DEBUG
        private readonly object _originGate = new();

        private readonly HashSet<byte[]> _originLive = new(ReferenceEqualityComparer.Instance);

        private int _originDouble;

        private int _originRented;

        private int _originReturned;

        internal byte[] RentOrigin()
        {
            lock (_originGate)
            {
                byte[] buf = OriginBufs.Count > 0 ? OriginBufs.Pop() : new byte[H3DataWire.BufferBytes];
                if (!_originLive.Add(buf))
                {
                    _originDouble++;
                }

                _originRented++;
                return buf;
            }
        }

        internal void ReturnOrigin(byte[]? buf)
        {
            if (buf is null)
            {
                return;
            }

            lock (_originGate)
            {
                if (!_originLive.Remove(buf))
                {
                    _originDouble++;
                    return;
                }

                _originReturned++;
                OriginBufs.Push(buf);
            }
        }

        internal void ReadOriginCounts(ref int live, ref int doubles, ref int rented, ref int returned)
        {
            lock (_originGate)
            {
                live += _originLive.Count;
                doubles += _originDouble;
                rented += _originRented;
                returned += _originReturned;
            }
        }
#else
        internal byte[] RentOrigin() => OriginBufs.Count > 0 ? OriginBufs.Pop() : new byte[H3DataWire.BufferBytes];

        internal void ReturnOrigin(byte[]? buf)
        {
            if (buf is not null)
            {
                OriginBufs.Push(buf);
            }
        }
#endif

        internal byte[] RentHeader() => HeaderBufs.Count > 0 ? HeaderBufs.Pop() : new byte[4096];

        internal void ReturnHeader(byte[]? buf)
        {
            if (buf is not null)
            {
                HeaderBufs.Push(buf);
            }
        }
    }

    private sealed class Conn
    {
        private readonly ManagedQuicConnection _quic;
        private readonly ProxyEndPoint _endPoint;
        private readonly BeforeQuicAuthenticateEventArgs _auth;
        private readonly ProxyServer _server;
        private readonly ManagedQuicListener.OneThreadLoop _loop;
        private readonly List<Request> _requests = [];
        private readonly List<Uni> _uni = [];
        private bool _started;

        internal Conn(
            ManagedQuicConnection quic,
            ProxyEndPoint endPoint,
            BeforeQuicAuthenticateEventArgs auth,
            ProxyServer server,
            ManagedQuicListener.OneThreadLoop loop)
        {
            _quic = quic;
            _endPoint = endPoint;
            _auth = auth;
            _server = server;
            _loop = loop;
        }

        internal void Start()
        {
            _loop.AssertOnLoop();
            if (_started)
            {
                return;
            }

            _started = true;
            try
            {
                ManagedQuicStream control = OpenUni();
                WriteAll(control, [0x00]);
                var settings = new Http3Settings();
                settings.SetMaxFieldSectionSize((ulong)Math.Max(0, _server.MaxDecodedHeaderListBytes));
                byte[] payload = settings.Serialize();
                byte[] frame = ArrayPool<byte>.Shared.Rent(16 + payload.Length);
                try
                {
                    int header = Http3FrameCodec.WriteHeader(frame, Http3FrameType.Settings, (ulong)payload.Length);
                    payload.CopyTo(frame.AsSpan(header));
                    WriteAll(control, frame.AsSpan(0, header + payload.Length));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(frame);
                }

                Flush();
            }
            catch (Exception)
            {
            }

            Pump();
        }

        internal void Pump()
        {
            _loop.AssertOnLoop();
            if (!_started)
            {
                return;
            }

            if (_quic.Session.IsClosed || _quic.Session.IsDisposed)
            {
                for (int i = _requests.Count - 1; i >= 0; i--)
                {
                    Request request = _requests[i];
                    request.FailFromClose();
                    Drop(request, i);
                }

                if (_quic.Session.IsClosed)
                {
                    _quic.Session.ReleaseClosedSendBuffers();
                }

                return;
            }

            while (_quic.TryAcceptPeerStream(out ManagedQuicStream? stream) && stream is not null)
            {
                stream.InlineBulkReadContinuation = true;
                if (stream.Type == QuicStreamType.Unidirectional)
                {
                    _uni.Add(new Uni(this, stream));
                }
                else
                {
                    var request = new Request(this, stream);
                    _requests.Add(request);
                    LoopState.Live.Add(request);
                }
            }

            for (int i = 0; i < _uni.Count; i++)
            {
                _uni[i].Drain();
            }

            for (int i = _requests.Count - 1; i >= 0; i--)
            {
                Request request = _requests[i];
                if (request.Finished || request.Pump())
                {
                    Drop(request, i);
                }
            }

            PublishStats();
        }

        internal void Drop(Request request)
        {
            int at = _requests.IndexOf(request);
            if (at >= 0)
            {
                Drop(request, at);
            }

            PublishStats();
        }

        private void Drop(Request request, int index)
        {
            if (!request.Listed)
            {
                return;
            }

            request.Listed = false;
            _requests.RemoveAt(index);
            LoopState.Live.Remove(request);
        }

        internal void PublishStats()
        {
            int zombies = 0;
            int listed = 0;
            int open = 0;
            LoopState state = LoopState;
            for (int i = 0; i < state.Live.Count; i++)
            {
                listed++;
                Request live = state.Live[i];
                if (live.Finished)
                {
                    zombies++;
                }

                if (live.HasOrigin)
                {
                    open++;
                }
            }

            int idle = H3OneThreadGate.StickyEnabled ? state.IdleByFd.Count : state.Idle.Count;
            _loop.SetHttpStats(open, idle, listed, zombies);
        }

        internal ProxyEndPoint EndPoint => _endPoint;

        internal BeforeQuicAuthenticateEventArgs Auth => _auth;

        internal ProxyServer Server => _server;

        internal ManagedQuicListener.OneThreadLoop Loop => _loop;

        internal LoopState LoopState => Loops.GetOrAdd(_loop, static _ => new LoopState());

        private ManagedQuicStream OpenUni()
        {
            var pending = _quic.OpenOutboundStreamAsync(QuicStreamType.Unidirectional);
            return pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
        }

        private static void WriteAll(ManagedQuicStream stream, ReadOnlySpan<byte> data)
        {
            var pending = stream.WriteAsync(data.ToArray());
            if (!pending.IsCompleted)
            {
                throw new InvalidOperationException("control stream write did not complete inline");
            }
        }

        private void Flush()
        {
            var pending = _quic.Session.FlushAsync();
            if (!pending.IsCompleted)
            {
                throw new InvalidOperationException("control flush did not complete inline");
            }
        }
    }

    private sealed class Uni
    {
        private readonly Conn _conn;
        private readonly ManagedQuicStream _stream;
        private readonly byte[] _buf = new byte[512];
        private readonly Action _onReadDone;
        private ValueTask<int> _read;
        private bool _reading;
        private bool _readArmed;
        private bool _done;

        internal Uni(Conn conn, ManagedQuicStream stream)
        {
            _conn = conn;
            _stream = stream;
            _onReadDone = OnReadDone;
        }

        internal void Drain()
        {
            if (_done)
            {
                return;
            }

            while (true)
            {
                if (!_reading)
                {
                    _read = _stream.ReadAsync(_buf);
                    _reading = true;
                    _readArmed = false;
                }

                if (!_read.IsCompleted)
                {
                    if (!_readArmed)
                    {
                        _readArmed = true;
                        _read.GetAwaiter().UnsafeOnCompleted(_onReadDone);
                    }

                    return;
                }

                if (!_read.IsCompletedSuccessfully)
                {
                    _done = true;
                    return;
                }

                int n = _read.Result;
                _reading = false;
                _readArmed = false;
                if (n == 0)
                {
                    _done = true;
                    return;
                }
            }
        }

        private void OnReadDone()
        {
            _conn.Loop.NotePostUni();
            _conn.Loop.Post(() =>
            {
                _conn.Loop.AssertOnLoop();
                Drain();
            });
        }
    }

    private sealed class Request
    {
        private const int SmallResponseBytes = 4096;

        private readonly Conn _conn;
        private readonly ManagedQuicStream _stream;
        private byte[]? _hdrBuf;
        private int _filled;
        private ValueTask<int> _read;
        private bool _reading;
        private TcpServerConnection? _origin;
        private int _fd = -1;
        private byte[]? _originBuf;
        private int _originFilled;
        private int _payloadFilled;
        private bool _headersParsed;
        private bool _headersDone;
        private bool _wroteRequest;
        private bool _dialing;
        private bool _writePending;
        private bool _flushPending;
        private bool _pauseOrigin;
        private bool _closeOrigin;
        private bool _writeLast;
        private bool _bodyWriteOutstanding;
        private int _pendingTake;
        private bool _pendingLast;
        private bool _scratchReturned;
        private ValueTask _write;
        private byte[]? _originReq;
        private int _originReqLen;
        private int _originReqSent;
        private long _contentLength = -1;
        private long _bodySent;
        private string _method = "GET";
        private string _path = "/";
        private string _authority = "";
        private List<(string Name, string Value)>? _headers;
        private byte[]? _qpack;
        private int _qpackLen;
        private bool _qpackRented;
        private bool _readArmed;
        private bool _originWriteArmed;
        private readonly Action _onWriteDone;
        private readonly Action _onReadDone;

        internal Request(Conn conn, ManagedQuicStream stream)
        {
            _conn = conn;
            _stream = stream;
            _hdrBuf = conn.LoopState.RentHeader();
            _onWriteDone = OnWriteDone;
            _onReadDone = OnReadDone;
        }

        internal bool Finished { get; private set; }

        internal bool Listed { get; set; } = true;

        internal bool HasOrigin => _origin is not null;

        internal bool Pump()
        {
            _conn.Loop.AssertOnLoop();
            if (Finished)
            {
                return true;
            }

            if (_stream.ConnectionClosed)
            {
                Fail();
                return true;
            }

            try
            {
                if (_writePending)
                {
                    if (!FinishWrite())
                    {
                        return false;
                    }

                    if (Finished)
                    {
                        return true;
                    }
                }

                if (!_headersDone && !ReadHeaders())
                {
                    return Finished;
                }

                if (_origin is null)
                {
                    if (!_dialing)
                    {
                        BeginOrigin();
                    }

                    if (_origin is null)
                    {
                        return Finished;
                    }
                }

                if (!_wroteRequest && !WriteOriginRequest())
                {
                    return false;
                }

                return ReadOriginAndRespond();
            }
            catch (Exception)
            {
                Fail();
                return true;
            }
        }

        internal void OnOriginReady(uint events)
        {
            _conn.Loop.AssertOnLoop();
            if (Finished)
            {
                return;
            }

            if ((events & (uint)(LinuxEpollNative.EpollOut | LinuxEpollNative.EpollIn | LinuxEpollNative.EpollErr
                    | LinuxEpollNative.EpollHup | LinuxEpollNative.EpollRdHup)) == 0)
            {
                return;
            }

            if (_pauseOrigin
                && (events & (uint)(LinuxEpollNative.EpollErr | LinuxEpollNative.EpollHup | LinuxEpollNative.EpollRdHup)) == 0
                && (events & (uint)LinuxEpollNative.EpollOut) == 0)
            {
                return;
            }

            if (Pump())
            {
                _conn.Drop(this);
            }
        }

        private bool ReadHeaders()
        {
            while (true)
            {
                if (TryTakeHeaders())
                {
                    return true;
                }

                if (!_reading)
                {
                    _read = _stream.ReadAsync(_hdrBuf.AsMemory(_filled, _hdrBuf!.Length - _filled));
                    _reading = true;
                    _readArmed = false;
                }

                if (!_read.IsCompleted)
                {
                    if (!_readArmed)
                    {
                        _readArmed = true;
                        _read.GetAwaiter().UnsafeOnCompleted(_onReadDone);
                    }

                    return false;
                }

                if (!_read.IsCompletedSuccessfully)
                {
                    Fail();
                    return false;
                }

                int n = _read.Result;
                _reading = false;
                _readArmed = false;
                if (n == 0)
                {
                    Fail();
                    return false;
                }

                _filled += n;
            }
        }

        private bool TryTakeHeaders()
        {
            if (!Http3FrameCodec.ReadFrameHeader(_hdrBuf.AsSpan(0, _filled), out ulong type, out ulong length, out int header))
            {
                return false;
            }

            if (type != Http3FrameType.Headers || length > 16 * 1024)
            {
                throw new InvalidOperationException("prototype accepts a single HEADERS frame");
            }

            int total = header + (int)length;
            if (_filled < total)
            {
                return false;
            }

            _headers = Http3RequestStream.RentHeaderList();
            QpackDecoder.DecodeInto(_hdrBuf.AsMemory(header, (int)length), context: null, _headers);
            var pseudo = Http3RequestStream.ExtractPseudoHeaders(_headers);
            _method = pseudo.Method ?? "GET";
            _path = string.IsNullOrEmpty(pseudo.Path) ? "/" : pseudo.Path!;
            _authority = pseudo.Authority ?? "";
            _headersDone = true;
            return true;
        }

        private void BeginOrigin()
        {
            LoopState state = _conn.LoopState;
            if (H3OneThreadGate.StickyEnabled)
            {
                while (state.IdleByFd.Count > 0)
                {
                    int idleFd = -1;
                    TcpServerConnection? idle = null;
                    foreach (KeyValuePair<int, TcpServerConnection> pair in state.IdleByFd)
                    {
                        idleFd = pair.Key;
                        idle = pair.Value;
                        break;
                    }

                    if (idle is null)
                    {
                        break;
                    }

                    state.IdleByFd.Remove(idleFd);
                    _conn.Loop.NoteOrigin(-1);
                    if (!OriginStillOpen(idleFd, idle))
                    {
                        _conn.Loop.Unregister(idleFd);
                        Http3OriginBridge.ReleaseFlatOrigin(_conn.Server, idle, close: true);
                        continue;
                    }

                    Attach(idle);
                    return;
                }
            }
            else if (state.Idle.Count > 0)
            {
                Attach(state.Idle.Pop());
                _conn.Loop.NoteOrigin(-1);
                return;
            }

            _dialing = true;
            _conn.Loop.NoteDial();
            ThreadPool.UnsafeQueueUserWorkItem(
                static s => ((Request)s!).Dial(),
                this,
                preferLocal: false);
        }

        private void Dial()
        {
            TcpServerConnection? connection = null;
            try
            {
                var target = Http3OriginBridge.ResolveFlatOriginTarget(_conn.EndPoint, _authority, isHttps: false);
                var pending = _conn.Server.TcpConnectionFactory.GetServerConnection(
                    _conn.Server, target.Host, target.Port, false, SslExtensions.Http11ProtocolAsList,
                    _conn.Server.UpStreamEndPoint, null, CancellationToken.None, target.ConnectHost, target.ConnectPort, null);
                connection = pending.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }

            TcpServerConnection? captured = connection;
            _conn.Loop.NotePostDial();
            _conn.Loop.Post(() =>
            {
                _conn.Loop.AssertOnLoop();
                _dialing = false;
                if (Finished)
                {
                    if (captured is not null)
                    {
                        RecycleOrClose(captured, keepAlive: !captured.IsClosed, registerIfNeeded: true);
                    }

                    return;
                }

                if (captured is null)
                {
                    Fail();
                    _conn.Drop(this);
                    return;
                }

                Attach(captured);
                if (Pump())
                {
                    _conn.Drop(this);
                }
            });
        }

        private void Attach(TcpServerConnection origin)
        {
            _origin = origin;
            origin.TcpSocket.Blocking = false;
            _fd = (int)origin.TcpSocket.Handle;
            if (H3OneThreadGate.StickyEnabled && _conn.Loop.IsRegistered(_fd))
            {
                _conn.Loop.SetHandler(_fd, OnOriginReady);
            }
            else
            {
                _conn.Loop.NoteCtlAttach();
                _conn.Loop.Register(_fd, OnOriginReady);
            }

            _conn.Loop.NoteOrigin(1);
            _originBuf = _conn.LoopState.RentOrigin();
            _originFilled = 0;
            _payloadFilled = 0;
        }

        private bool WriteOriginRequest()
        {
            if (_originReq is null)
            {
                var builder = HeaderBuilder.Rent();
                try
                {
                    var target = Http3OriginBridge.ResolveFlatOriginTarget(_conn.EndPoint, _authority, isHttps: false);
                    Http3OriginBridge.WriteFlatRequest(builder, _method, _path, target.HostHeader, _headers!);
                    var segment = builder.GetBuffer();
                    _originReq = ArrayPool<byte>.Shared.Rent(segment.Count);
                    segment.AsSpan().CopyTo(_originReq);
                    _originReqLen = segment.Count;
                    _originReqSent = 0;
                }
                finally
                {
                    HeaderBuilder.Return(builder);
                }
            }

            if (!TrySend(_fd, _originReq.AsSpan(_originReqSent, _originReqLen - _originReqSent), out int sent))
            {
                _originReqSent += sent;
                _conn.Loop.NoteCtlWriteBlock();
                _originWriteArmed = true;
                _conn.Loop.Modify(_fd, read: !H3OneThreadGate.StickyEnabled, write: true);
                return false;
            }

            _originReqSent = _originReqLen;
            ArrayPool<byte>.Shared.Return(_originReq);
            _originReq = null;
            _wroteRequest = true;
            if (!H3OneThreadGate.StickyEnabled || _originWriteArmed)
            {
                _conn.Loop.NoteCtlWriteDone();
                _conn.Loop.Modify(_fd, read: true, write: false);
                _originWriteArmed = false;
            }

            _conn.Loop.NoteSend();
            return true;
        }

        private bool ReadOriginAndRespond()
        {
            if (_pauseOrigin)
            {
                return false;
            }

            int budget = 65536;
            bool originBlocked = false;
            if (!_headersParsed)
            {
                int room = _originBuf!.Length - _originFilled;
                while (budget > 0 && room > 0)
                {
                    int n = Recv(_fd, _originBuf.AsSpan(_originFilled, Math.Min(budget, room)));
                    _conn.Loop.NoteRecv();
                    if (n < 0)
                    {
                        originBlocked = true;
                        break;
                    }

                    if (n == 0)
                    {
                        Fail();
                        return true;
                    }

                    _originFilled += n;
                    budget -= n;
                    room -= n;
                }

                if (_originFilled == 0)
                {
                    return false;
                }

                int headerEnd = IndexOfHeaderEnd(_originBuf, _originFilled);
                if (headerEnd < 0)
                {
                    if (_originFilled == _originBuf.Length)
                    {
                        Fail();
                        return true;
                    }

                    return false;
                }

                if (!H3H1QpackResponseReader.TryReadBufferedHead(
                        _originBuf.AsSpan(0, headerEnd), qpackContext: null, out var parsed, out int status)
                    || parsed is null)
                {
                    Fail();
                    return true;
                }

                _ = status;
                var head = parsed.Value;
                if (head.IsChunked || head.ContentLength < 0)
                {
                    if (head.QpackRented)
                    {
                        ArrayPool<byte>.Shared.Return(head.QpackHeaders);
                    }

                    Fail();
                    return true;
                }

                _contentLength = head.ContentLength;
                _closeOrigin = head.ConnectionClose;
                _qpack = head.QpackHeaders;
                _qpackLen = head.QpackLength > 0 ? head.QpackLength : head.QpackHeaders.Length;
                _qpackRented = head.QpackRented;
                _headersParsed = true;

                int leftover = _originFilled - headerEnd;
                if (leftover > 0)
                {
                    Buffer.BlockCopy(_originBuf, headerEnd, _originBuf, H3DataWire.HeaderReserve, leftover);
                }

                _payloadFilled = leftover;
                _originFilled = leftover;
            }

            if (_contentLength >= 0 && !originBlocked)
            {
                long remain = _contentLength - _bodySent - _payloadFilled;
                int room = H3DataWire.MaxPayload - _payloadFilled;
                int want = (int)Math.Min(Math.Min(remain, room), budget);
                while (want > 0)
                {
                    int n = Recv(_fd, _originBuf.AsSpan(H3DataWire.HeaderReserve + _payloadFilled, want));
                    _conn.Loop.NoteRecv();
                    if (n < 0)
                    {
                        break;
                    }

                    if (n == 0)
                    {
                        if (_bodySent + _payloadFilled < _contentLength)
                        {
                            Fail();
                            return true;
                        }

                        break;
                    }

                    _payloadFilled += n;
                    want -= n;
                }
            }

            return WriteAvailableBody();
        }

        private bool WriteAvailableBody()
        {
            if (!_clientHeadersWritten)
            {
                bool whole = _contentLength >= 0 && _payloadFilled >= _contentLength;
                if (_contentLength >= 0 && _contentLength <= SmallResponseBytes)
                {
                    if (!whole)
                    {
                        return false;
                    }

                    return WritePackedSmallBody();
                }

                if (!WriteClientHeaders())
                {
                    return false;
                }
            }

            if (_bodyWriteOutstanding)
            {
                return false;
            }

            while (_payloadFilled > 0)
            {
                int take = _payloadFilled;
                if (_contentLength >= 0)
                {
                    take = (int)Math.Min(take, _contentLength - _bodySent);
                }

                if (take <= 0)
                {
                    break;
                }

                take = Math.Min(take, H3DataWire.MaxPayload);
                bool last = _contentLength >= 0 && _bodySent + take >= _contentLength;
                if (!WriteClientData(take, last))
                {
                    _bodyWriteOutstanding = true;
                    _pendingTake = take;
                    _pendingLast = last;
                    return false;
                }

                CommitBodyWrite(take);
            }

            if (_contentLength >= 0 && _bodySent >= _contentLength)
            {
                Succeed();
                return true;
            }

            return false;
        }

        private bool _clientHeadersWritten;

        private bool WritePackedSmallBody()
        {
            int payload = (int)_contentLength;
            int packed = 16 + _qpackLen + (payload > 0 ? 16 + payload : 0);
            byte[] wire;
            Action<byte[]> returnWire;
            if (_hdrBuf is not null && packed <= _hdrBuf.Length)
            {
                wire = _hdrBuf;
                _hdrBuf = null;
                returnWire = ReturnOwnedHeader;
            }
            else
            {
                wire = ArrayPool<byte>.Shared.Rent(Math.Max(packed, 64));
                NotePoolRent(wire);
                returnWire = ReturnPoolOwned;
            }

            int n = Http3FrameCodec.WriteHeader(wire, Http3FrameType.Headers, (ulong)_qpackLen);
            _qpack.AsSpan(0, _qpackLen).CopyTo(wire.AsSpan(n));
            n += _qpackLen;
            if (payload > 0)
            {
                n += Http3FrameCodec.WriteHeader(wire.AsSpan(n), Http3FrameType.Data, (ulong)payload);
                _originBuf.AsSpan(H3DataWire.HeaderReserve, payload).CopyTo(wire.AsSpan(n));
                n += payload;
            }

            _clientHeadersWritten = true;
            _bodySent = payload;
            _payloadFilled = 0;
            _writeLast = true;
            return BeginWrite(wire, 0, n, last: true, returnWire);
        }

        private bool WriteClientHeaders()
        {
            byte[] frame = ArrayPool<byte>.Shared.Rent(16 + _qpackLen);
            NotePoolRent(frame);
            int header = Http3FrameCodec.WriteHeader(frame, Http3FrameType.Headers, (ulong)_qpackLen);
            _qpack.AsSpan(0, _qpackLen).CopyTo(frame.AsSpan(header));
            _clientHeadersWritten = true;
            return BeginWrite(frame, 0, header + _qpackLen, last: false, rented: true);
        }

        private bool WriteClientData(int payload, bool last)
        {
            int start = H3DataWire.PrefixDataHeader(_originBuf, payload);
            int length = H3DataWire.HeaderReserve - start + payload;
            byte[] owned = _originBuf!;
            int rest = _payloadFilled - payload;
            if (last)
            {
                _originBuf = null;
                _payloadFilled = 0;
            }
            else
            {
                byte[] next = _conn.LoopState.RentOrigin();
                if (rest > 0)
                {
                    Buffer.BlockCopy(owned, H3DataWire.HeaderReserve + payload, next, H3DataWire.HeaderReserve, rest);
                }

                _originBuf = next;
                _payloadFilled = Math.Max(0, rest);
                _originFilled = _payloadFilled;
            }

            return BeginWrite(owned, start, length, last, rented: false);
        }

        private bool BeginWrite(byte[] buffer, int offset, int length, bool last, bool rented)
        {
            Action<byte[]> returnBuffer = rented ? ReturnPoolOwned : ReturnOwnedOrigin;
            return BeginWrite(buffer, offset, length, last, returnBuffer);
        }

        private bool BeginWrite(byte[] buffer, int offset, int length, bool last, Action<byte[]> returnBuffer)
        {
            var pending = _stream.WriteOwnedAsync(buffer, offset, length, completeWrites: last, returnBuffer, CancellationToken.None);
            if (!pending.IsCompleted)
            {
                ArmWrite(pending, last);
                return false;
            }

            pending.GetAwaiter().GetResult();
            _writeLast = last;
            return FlushClient();
        }

        private void ReturnOwnedOrigin(byte[] buffer) => _conn.LoopState.ReturnOrigin(buffer);

        private void ReturnOwnedHeader(byte[] buffer) => _conn.LoopState.ReturnHeader(buffer);

        private void ArmWrite(ValueTask pending, bool last)
        {
            _writePending = true;
            _flushPending = false;
            _write = pending;
            _writeLast = last;
            _pauseOrigin = true;
            if (_fd >= 0 && !H3OneThreadGate.StickyEnabled)
            {
                _conn.Loop.NoteCtlPauseWrite();
                _conn.Loop.Modify(_fd, read: false, write: false);
            }

            pending.GetAwaiter().UnsafeOnCompleted(_onWriteDone);
        }

        private void OnWriteDone()
        {
            _conn.Loop.NotePostWriteDone();
            _conn.Loop.Post(() =>
            {
                _conn.Loop.AssertOnLoop();
                if (Finished && !_writePending)
                {
                    ReturnScratch();
                    return;
                }

                _conn.Pump();
            });
        }

        private void OnReadDone()
        {
            _conn.Loop.NotePostReadDone();
            _conn.Loop.Post(() =>
            {
                _conn.Loop.AssertOnLoop();
                if (!Finished)
                {
                    _conn.Pump();
                }
            });
        }

        private bool FinishWrite()
        {
            if (!_write.IsCompleted)
            {
                return false;
            }

            _write.GetAwaiter().GetResult();
            _writePending = false;

            if (_flushPending)
            {
                _flushPending = false;
                _pauseOrigin = false;
                if (_fd >= 0 && !H3OneThreadGate.StickyEnabled)
                {
                    _conn.Loop.NoteCtlResumeWrite();
                    _conn.Loop.Modify(_fd, read: true, write: false);
                }

                _conn.Loop.NoteSend();
                if (_bodyWriteOutstanding)
                {
                    _bodyWriteOutstanding = false;
                    CommitBodyWrite(_pendingTake);
                    _pendingTake = 0;
                }

                if (_writeLast && _bodySent >= _contentLength && _contentLength >= 0)
                {
                    Succeed();
                }

                return true;
            }

            return FlushClient();
        }

        private bool FlushClient()
        {
            var flush = _stream.FlushBufferedAsync(CancellationToken.None);
            if (!flush.IsCompleted)
            {
                _writePending = true;
                _flushPending = true;
                _write = flush;
                _pauseOrigin = true;
                if (_fd >= 0 && !H3OneThreadGate.StickyEnabled)
                {
                    _conn.Loop.NoteCtlPauseFlush();
                    _conn.Loop.Modify(_fd, read: false, write: false);
                }

                flush.GetAwaiter().UnsafeOnCompleted(_onWriteDone);
                return false;
            }

            flush.GetAwaiter().GetResult();
            _pauseOrigin = false;
            if (_fd >= 0 && !H3OneThreadGate.StickyEnabled)
            {
                _conn.Loop.NoteCtlResumeFlush();
                _conn.Loop.Modify(_fd, read: true, write: false);
            }

            _conn.Loop.NoteSend();
            if (_bodyWriteOutstanding)
            {
                _bodyWriteOutstanding = false;
                CommitBodyWrite(_pendingTake);
                _pendingTake = 0;
            }

            if (_writeLast && _contentLength >= 0 && _bodySent >= _contentLength)
            {
                Succeed();
            }

            return true;
        }

        private void CommitBodyWrite(int take)
        {
            _bodySent += take;
        }

        private void Succeed()
        {
            if (Finished)
            {
                return;
            }

            Finished = true;
            ReleaseOrigin(keepAlive: !_closeOrigin);
            _conn.Loop.NoteRequest();
            if (!_writePending)
            {
                ReturnScratch();
            }
        }

        internal void FailFromClose() => Fail();

        private void Fail()
        {
            if (Finished)
            {
                return;
            }

            Finished = true;
            if (!_stream.ConnectionClosed)
            {
                try
                {
                    byte[] qpack = H3SessionlessDispatch.StatusBlock(502);
                    byte[] frame = ArrayPool<byte>.Shared.Rent(16 + qpack.Length);
                    NotePoolRent(frame);
                    int header = Http3FrameCodec.WriteHeader(frame, Http3FrameType.Headers, (ulong)qpack.Length);
                    qpack.CopyTo(frame.AsSpan(header));
                    var pending = _stream.WriteOwnedAsync(frame, 0, header + qpack.Length, completeWrites: true, ReturnPoolOwned, CancellationToken.None);
                    pending.GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                }
            }

            ReleaseOrigin(keepAlive: false);
            _writePending = false;
            ReturnScratch();
        }

        private void ReturnScratch()
        {
            if (_scratchReturned)
            {
                return;
            }

            _scratchReturned = true;
            if (_headers is not null)
            {
                Http3RequestStream.ReturnHeaderList(_headers);
                _headers = null;
            }

            if (_qpackRented && _qpack is not null)
            {
                ArrayPool<byte>.Shared.Return(_qpack);
            }

            _qpack = null;
            _conn.LoopState.ReturnHeader(_hdrBuf);
            _hdrBuf = null;
            _conn.LoopState.ReturnOrigin(_originBuf);
            _originBuf = null;
            if (_originReq is not null)
            {
                ArrayPool<byte>.Shared.Return(_originReq);
                _originReq = null;
            }

            try
            {
                _stream.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private void ReleaseOrigin(bool keepAlive)
        {
            TcpServerConnection? origin = _origin;
            int fd = _fd;
            _origin = null;
            _fd = -1;
            if (origin is null)
            {
                if (fd >= 0)
                {
                    _conn.Loop.NoteCtlRelease();
                    _conn.Loop.Unregister(fd);
                    _conn.Loop.NoteOrigin(-1);
                }

                return;
            }

            if (H3OneThreadGate.StickyEnabled
                && keepAlive
                && fd >= 0
                && OriginStillOpen(fd, origin)
                && _conn.LoopState.IdleByFd.Count < 128)
            {
                _conn.Loop.SetHandler(fd, events => OnIdleOrigin(_conn, origin, fd, events));
                _conn.LoopState.IdleByFd[fd] = origin;
                return;
            }

            if (fd >= 0)
            {
                _conn.Loop.NoteCtlRelease();
                _conn.Loop.Unregister(fd);
                _conn.Loop.NoteOrigin(-1);
            }

            RecycleOrClose(origin, keepAlive && !H3OneThreadGate.StickyEnabled);
        }

        private void RecycleOrClose(TcpServerConnection origin, bool keepAlive, bool registerIfNeeded = false)
        {
            if (H3OneThreadGate.StickyEnabled)
            {
                int fd = (int)origin.TcpSocket.Handle;
                if (keepAlive && OriginStillOpen(fd, origin) && _conn.LoopState.IdleByFd.Count < 128)
                {
                    origin.TcpSocket.Blocking = false;
                    if (registerIfNeeded || !_conn.Loop.IsRegistered(fd))
                    {
                        _conn.Loop.Register(fd, events => OnIdleOrigin(_conn, origin, fd, events));
                    }
                    else
                    {
                        _conn.Loop.SetHandler(fd, events => OnIdleOrigin(_conn, origin, fd, events));
                    }

                    _conn.LoopState.IdleByFd[fd] = origin;
                    _conn.Loop.NoteOrigin(1);
                    return;
                }

                if (_conn.Loop.IsRegistered(fd))
                {
                    _conn.Loop.Unregister(fd);
                }

                Http3OriginBridge.ReleaseFlatOrigin(_conn.Server, origin, close: true);
                return;
            }

            if (keepAlive && !origin.IsClosed && _conn.LoopState.Idle.Count < 128)
            {
                _conn.LoopState.Idle.Push(origin);
                _conn.Loop.NoteOrigin(1);
            }
            else
            {
                Http3OriginBridge.ReleaseFlatOrigin(_conn.Server, origin, close: true);
            }
        }

        private static void OnIdleOrigin(Conn conn, TcpServerConnection origin, int fd, uint events)
        {
            conn.Loop.AssertOnLoop();
            if (!conn.LoopState.IdleByFd.ContainsKey(fd))
            {
                return;
            }

            if (OriginStillOpen(fd, origin)
                && (events & (uint)(LinuxEpollNative.EpollErr | LinuxEpollNative.EpollHup | LinuxEpollNative.EpollRdHup)) == 0)
            {
                return;
            }

            conn.LoopState.IdleByFd.Remove(fd);
            conn.Loop.Unregister(fd);
            conn.Loop.NoteOrigin(-1);
            Http3OriginBridge.ReleaseFlatOrigin(conn.Server, origin, close: true);
        }

        private static unsafe bool OriginStillOpen(int fd, TcpServerConnection origin)
        {
            if (origin.IsClosed || fd < 0)
            {
                return false;
            }

            byte b = 0;
            nint n = LinuxEpollNative.Recv(fd, &b, 1, LinuxEpollNative.MsgPeek | LinuxEpollNative.MsgDontWait);
            if (n > 0)
            {
                return false;
            }

            if (n == 0)
            {
                return false;
            }

            int err = Marshal.GetLastPInvokeError();
            return err is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr;
        }
    }

    private static int IndexOfHeaderEnd(byte[] buffer, int length)
    {
        for (int i = 3; i < length; i++)
        {
            if (buffer[i] == (byte)'\n' && buffer[i - 1] == (byte)'\r' && buffer[i - 2] == (byte)'\n' && buffer[i - 3] == (byte)'\r')
            {
                return i + 1;
            }
        }

        return -1;
    }

    private static unsafe int Recv(int fd, Span<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return -1;
        }

        fixed (byte* pointer = buffer)
        {
            nint n = LinuxEpollNative.Recv(fd, pointer, (nuint)buffer.Length, LinuxEpollNative.MsgDontWait);
            if (n >= 0)
            {
                return (int)n;
            }

            int err = Marshal.GetLastPInvokeError();
            return err is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr ? -1 : 0;
        }
    }

    private static unsafe bool TrySend(int fd, ReadOnlySpan<byte> data, out int sent)
    {
        sent = 0;
        while (sent < data.Length)
        {
            nint n;
            fixed (byte* pointer = data)
            {
                n = LinuxEpollNative.Send(fd, pointer + sent, (nuint)(data.Length - sent), LinuxEpollNative.MsgNoSignal | LinuxEpollNative.MsgDontWait);
            }

            if (n > 0)
            {
                sent += (int)n;
                continue;
            }

            int err = Marshal.GetLastPInvokeError();
            if (err is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr)
            {
                return false;
            }

            throw new SocketException(err);
        }

        return true;
    }
}
