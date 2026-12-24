#pragma warning disable CA1416
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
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

    private static readonly ConcurrentDictionary<ManagedQuicListener.OneThreadLoop, LoopOrigins> Origins = new();

    private static int _hooked;

    internal static void EnsureHooked()
    {
        if (Interlocked.Exchange(ref _hooked, 1) != 0)
        {
            return;
        }

        ManagedQuicListener.OneThreadAfterConnection = OnConnection;
        ManagedQuicListener.OneThreadPumpLoop = PumpLoop;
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

        var conn = new Conn(connection, endPoint, auth, server, loop);
        if (!Connections.TryAdd(connection, conn))
        {
            return true;
        }

        loop.NoteClient();
        loop.Post(conn.Start);
        return true;
    }

    private static void OnConnection(ManagedQuicConnection connection)
    {
        if (Connections.TryGetValue(connection, out Conn? conn))
        {
            conn.Pump();
        }
    }

    private static void PumpLoop(int index)
    {
        foreach (KeyValuePair<ManagedQuicListener.OneThreadLoop, LoopOrigins> pair in Origins)
        {
            if (pair.Key.Index == index)
            {
                pair.Value.Pump();
            }
        }
    }

    private sealed class LoopOrigins
    {
        internal readonly ConcurrentDictionary<int, Request> ByFd = new();

        internal readonly Stack<TcpServerConnection> Idle = new();

        internal void Pump()
        {
            foreach (KeyValuePair<int, Request> pair in ByFd)
            {
                pair.Value.OnOriginReady();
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
                byte[] frame = new byte[16 + payload.Length];
                int header = Http3FrameCodec.WriteHeader(frame, Http3FrameType.Settings, (ulong)payload.Length);
                payload.CopyTo(frame.AsSpan(header));
                WriteAll(control, frame.AsSpan(0, header + payload.Length));
                Flush();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("h3-one-thread start: " + ex.Message);
            }

            Pump();
        }

        internal void Pump()
        {
            if (!_started)
            {
                return;
            }

            while (_quic.TryAcceptPeerStream(out ManagedQuicStream? stream) && stream is not null)
            {
                stream.InlineBulkReadContinuation = true;
                if (stream.Type == QuicStreamType.Unidirectional)
                {
                    _uni.Add(new Uni(stream));
                }
                else
                {
                    _requests.Add(new Request(this, stream));
                }
            }

            for (int i = 0; i < _uni.Count; i++)
            {
                _uni[i].Drain();
            }

            for (int i = _requests.Count - 1; i >= 0; i--)
            {
                if (_requests[i].Pump())
                {
                    _requests.RemoveAt(i);
                }
            }
        }

        internal ProxyEndPoint EndPoint => _endPoint;

        internal BeforeQuicAuthenticateEventArgs Auth => _auth;

        internal ProxyServer Server => _server;

        internal ManagedQuicListener.OneThreadLoop Loop => _loop;

        internal LoopOrigins OriginState => Origins.GetOrAdd(_loop, static _ => new LoopOrigins());

        private ManagedQuicStream OpenUni()
        {
            var pending = _quic.OpenOutboundStreamAsync(QuicStreamType.Unidirectional);
            return pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
        }

        private static void WriteAll(ManagedQuicStream stream, ReadOnlySpan<byte> data)
        {
            var pending = stream.WriteAsync(data.ToArray());
            if (!pending.IsCompletedSuccessfully)
            {
                pending.AsTask().GetAwaiter().GetResult();
            }
        }

        private void Flush()
        {
            var pending = _quic.Session.FlushAsync();
            if (!pending.IsCompletedSuccessfully)
            {
                pending.AsTask().GetAwaiter().GetResult();
            }
        }
    }

    private sealed class Uni
    {
        private readonly ManagedQuicStream _stream;
        private readonly byte[] _buf = new byte[512];
        private ValueTask<int> _read;
        private bool _reading;
        private bool _done;

        internal Uni(ManagedQuicStream stream) => _stream = stream;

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
                }

                if (!_read.IsCompletedSuccessfully)
                {
                    return;
                }

                int n = _read.Result;
                _reading = false;
                if (n == 0)
                {
                    _done = true;
                    return;
                }
            }
        }
    }

    private sealed class Request
    {
        private readonly Conn _conn;
        private readonly ManagedQuicStream _stream;
        private readonly byte[] _buf = new byte[4096];
        private int _filled;
        private ValueTask<int> _read;
        private bool _reading;
        private TcpServerConnection? _origin;
        private int _fd = -1;
        private byte[]? _originBuf;
        private int _originFilled;
        private int _originAt;
        private long _contentLength = -1;
        private long _bodySent;
        private int _headerEnd = -1;
        private bool _headersDone;
        private bool _wroteRequest;
        private bool _dialing;
        private string _method = "GET";
        private string _path = "/";
        private string _authority = "";
        private List<(string Name, string Value)>? _headers;

        internal Request(Conn conn, ManagedQuicStream stream)
        {
            _conn = conn;
            _stream = stream;
        }

        internal bool Pump()
        {
            try
            {
                if (!_headersDone && !ReadHeaders())
                {
                    return false;
                }

                if (_origin is null)
                {
                    if (!_dialing)
                    {
                        BeginOrigin();
                    }

                    return false;
                }

                if (!_wroteRequest)
                {
                    WriteOriginRequest();
                }

                return ReadOriginAndRespond();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("h3-one-thread request: " + ex.GetType().Name + " " + ex.Message);
                try
                {
                    System.IO.File.AppendAllText("/tmp/h3-one-thread-fail.txt", ex.GetType().Name + " " + ex.Message + Environment.NewLine);
                }
                catch (System.IO.IOException)
                {
                }
                Fail();
                return true;
            }
        }

        internal void OnOriginReady()
        {
            if (_origin is null)
            {
                return;
            }

            _ = Pump();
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
                    _read = _stream.ReadAsync(_buf.AsMemory(_filled, _buf.Length - _filled));
                    _reading = true;
                }

                if (!_read.IsCompletedSuccessfully)
                {
                    return false;
                }

                int n = _read.Result;
                _reading = false;
                if (n == 0)
                {
                    return false;
                }

                _filled += n;
            }
        }

        private bool TryTakeHeaders()
        {
            if (!Http3FrameCodec.ReadFrameHeader(_buf.AsSpan(0, _filled), out ulong type, out ulong length, out int header))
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
            QpackDecoder.DecodeInto(_buf.AsMemory(header, (int)length), context: null, _headers);
            var pseudo = Http3RequestStream.ExtractPseudoHeaders(_headers);
            _method = pseudo.Method ?? "GET";
            _path = string.IsNullOrEmpty(pseudo.Path) ? "/" : pseudo.Path!;
            _authority = pseudo.Authority ?? "";
            _headersDone = true;
            return true;
        }

        private void BeginOrigin()
        {
            LoopOrigins state = _conn.OriginState;
            if (state.Idle.Count > 0)
            {
                Attach(state.Idle.Pop());
                return;
            }

            _dialing = true;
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
            catch (Exception ex)
            {
                Console.Error.WriteLine("h3-one-thread dial: " + ex.Message);
            }

            TcpServerConnection? captured = connection;
            _conn.Loop.Post(() =>
            {
                _dialing = false;
                if (captured is null)
                {
                    Fail();
                    return;
                }

                Attach(captured);
                _ = Pump();
            });
        }

        private void Attach(TcpServerConnection origin)
        {
            _origin = origin;
            origin.TcpSocket.Blocking = false;
            _fd = (int)origin.TcpSocket.Handle;
            _conn.OriginState.ByFd[_fd] = this;
            _conn.Loop.Register(_fd, _ => OnOriginReady());
            _conn.Loop.NoteOrigin(1);
            _originBuf = new byte[65536];
            _originFilled = 0;
            _originAt = 0;
        }

        private void WriteOriginRequest()
        {
            var builder = HeaderBuilder.Rent();
            try
            {
                var target = Http3OriginBridge.ResolveFlatOriginTarget(_conn.EndPoint, _authority, isHttps: false);
                Http3OriginBridge.WriteFlatRequest(builder, _method, _path, target.HostHeader, _headers!);
                var segment = builder.GetBuffer();
                SendAll(_fd, segment.AsSpan());
                _wroteRequest = true;
            }
            finally
            {
                HeaderBuilder.Return(builder);
            }
        }

        private bool ReadOriginAndRespond()
        {
            int budget = 65536;
            while (budget > 0 && _originFilled < _originBuf!.Length)
            {
                int n = Recv(_fd, _originBuf.AsSpan(_originFilled, Math.Min(budget, _originBuf.Length - _originFilled)));
                if (n <= 0)
                {
                    break;
                }

                _originFilled += n;
                budget -= n;
            }

            if (_originFilled == 0)
            {
                return false;
            }

            if (_headerEnd < 0)
            {
                _headerEnd = IndexOfHeaderEnd(_originBuf!, _originFilled);
                if (_headerEnd < 0)
                {
                    if (_originFilled == _originBuf!.Length)
                    {
                        Fail();
                        return true;
                    }

                    return false;
                }

                if (!TryParseResponse(_originBuf!, _headerEnd, out int status, out _contentLength))
                {
                    Fail();
                    return true;
                }

                WriteClientHeaders(status, _contentLength);
                _originAt = _headerEnd;
            }

            int available = _originFilled - _originAt;
            if (available > 0)
            {
                int take = available;
                if (_contentLength >= 0)
                {
                    take = (int)Math.Min(take, _contentLength - _bodySent);
                }

                bool last = _contentLength >= 0 && _bodySent + take >= _contentLength;
                WriteClientData(_originBuf.AsMemory(_originAt, take), last);
                _bodySent += take;
                _originAt += take;
            }

            if (_originAt < _originFilled)
            {
                Buffer.BlockCopy(_originBuf!, _originAt, _originBuf!, 0, _originFilled - _originAt);
                _originFilled -= _originAt;
                _originAt = 0;
                _headerEnd = 0;
            }
            else
            {
                _originFilled = 0;
                _originAt = 0;
                _headerEnd = 0;
            }

            if (_contentLength >= 0 && _bodySent >= _contentLength)
            {
                ReleaseOrigin(keepAlive: true);
                _conn.Loop.NoteRequest();
                if (_headers is not null)
                {
                    Http3RequestStream.ReturnHeaderList(_headers);
                    _headers = null;
                }

                return true;
            }

            return false;
        }

        private void WriteClientHeaders(int status, long contentLength)
        {
            var response = new Response { StatusCode = status };
            if (contentLength >= 0)
            {
                response.Headers.AddHeader("content-length", contentLength.ToString());
            }

            byte[] qpack = Qpack.QpackEncoder.EncodeResponse(response, context: null);
            byte[] frame = new byte[16 + qpack.Length];
            int header = Http3FrameCodec.WriteHeader(frame, Http3FrameType.Headers, (ulong)qpack.Length);
            qpack.CopyTo(frame.AsSpan(header));
            var pending = _stream.WriteAsync(frame.AsMemory(0, header + qpack.Length));
            if (!pending.IsCompletedSuccessfully)
            {
                pending.AsTask().GetAwaiter().GetResult();
            }
        }

        private void WriteClientData(ReadOnlyMemory<byte> body, bool last)
        {
            byte[] frame = new byte[16 + body.Length];
            int header = Http3FrameCodec.WriteHeader(frame, Http3FrameType.Data, (ulong)body.Length);
            body.Span.CopyTo(frame.AsSpan(header));
            var pending = _stream.WriteAsync(frame.AsMemory(0, header + body.Length), completeWrites: last, CancellationToken.None);
            if (!pending.IsCompletedSuccessfully)
            {
                pending.AsTask().GetAwaiter().GetResult();
            }

            var flush = _stream.FlushAsync(CancellationToken.None);
            if (!flush.IsCompletedSuccessfully)
            {
                flush.GetAwaiter().GetResult();
            }
        }

        private void ReleaseOrigin(bool keepAlive)
        {
            if (_fd >= 0)
            {
                _conn.Loop.Unregister(_fd);
                _conn.OriginState.ByFd.TryRemove(_fd, out _);
                _conn.Loop.NoteOrigin(-1);
                _fd = -1;
            }

            if (_origin is null)
            {
                return;
            }

            if (keepAlive && !_origin.IsClosed)
            {
                _conn.OriginState.Idle.Push(_origin);
                _conn.Loop.NoteOrigin(1);
            }
            else
            {
                Http3OriginBridge.ReleaseFlatOrigin(_conn.Server, _origin, close: true);
            }

            _origin = null;
        }

        private void Fail()
        {
            try
            {
                byte[] qpack = H3SessionlessDispatch.StatusBlock(502);
                byte[] frame = new byte[16 + qpack.Length];
                int header = Http3FrameCodec.WriteHeader(frame, Http3FrameType.Headers, (ulong)qpack.Length);
                qpack.CopyTo(frame.AsSpan(header));
                _ = _stream.WriteAsync(frame.AsMemory(0, header + qpack.Length), completeWrites: true, CancellationToken.None);
            }
            catch (Exception)
            {
            }

            ReleaseOrigin(keepAlive: false);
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

    private static bool TryParseResponse(byte[] buffer, int headerEnd, out int status, out long contentLength)
    {
        status = 0;
        contentLength = -1;
        string text = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        int lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
        if (lineEnd < 0)
        {
            return false;
        }

        string[] parts = text[..lineEnd].Split(' ');
        if (parts.Length < 2 || !int.TryParse(parts[1], out status))
        {
            return false;
        }

        int at = lineEnd + 2;
        while (at < headerEnd)
        {
            int next = text.IndexOf("\r\n", at, StringComparison.Ordinal);
            if (next < 0 || next == at)
            {
                break;
            }

            ReadOnlySpan<char> line = text.AsSpan(at, next - at);
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                _ = long.TryParse(line[(colon + 1)..].Trim(), out contentLength);
            }

            at = next + 2;
        }

        return status > 0;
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

    private static unsafe void SendAll(int fd, ReadOnlySpan<byte> data)
    {
        int sent = 0;
        while (sent < data.Length)
        {
            nint n;
            fixed (byte* pointer = data)
            {
                n = LinuxEpollNative.Send(fd, pointer + sent, (nuint)(data.Length - sent), LinuxEpollNative.MsgNoSignal);
            }

            if (n > 0)
            {
                sent += (int)n;
                continue;
            }

            int err = Marshal.GetLastPInvokeError();
            if (err is LinuxEpollNative.EAgain or LinuxEpollNative.EIntr)
            {
                continue;
            }

            throw new SocketException(err);
        }
    }
}
