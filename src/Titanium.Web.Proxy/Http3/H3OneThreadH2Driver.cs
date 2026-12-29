#pragma warning disable CA1416
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.Http3;

/// <summary>Loop operations an inline HTTP/2 origin needs. Tests supply a deterministic fake.</summary>
internal interface IH3OneThreadH2Loop
{
    bool IsCurrent { get; }

    void WatchOrigin(int fd, Action<uint> onReady);

    void SetOriginHandler(int fd, Action<uint> onReady);

    void ModifyOrigin(int fd, bool write);

    void UnwatchOrigin(int fd);

    void Post(Action work);
}

/// <summary>Production adapter over the real one-thread loop.</summary>
internal sealed class H3OneThreadH2LoopAdapter : IH3OneThreadH2Loop
{
    private readonly ManagedQuicListener.OneThreadLoop _loop;

    internal H3OneThreadH2LoopAdapter(ManagedQuicListener.OneThreadLoop loop) => _loop = loop;

    public bool IsCurrent => _loop.IsCurrent;

    public void WatchOrigin(int fd, Action<uint> onReady) => _loop.WatchOrigin(fd, onReady);

    public void SetOriginHandler(int fd, Action<uint> onReady) => _loop.SetOriginHandler(fd, onReady);

    public void ModifyOrigin(int fd, bool write) => _loop.ModifyOrigin(fd, write);

    public void UnwatchOrigin(int fd) => _loop.UnwatchOrigin(fd);

    public void Post(Action work) => _loop.Post(work);
}

/// <summary>One pooled origin HTTP/2 connection as seen by a request sink and the pool.</summary>
internal interface IH3OneThreadH2Owner
{
    H3OneThreadH2Connection Connection { get; }

    bool IsClosed { get; }

    bool TryFlushOutput();

    void CancelStream(int streamId);

    void OnStreamUnblocked();

    void Close();
}

/// <summary>
///     Per-loop pool of inline HTTP/2 origin connections. Only the owning loop thread mutates it;
///     tests may drive it directly.
/// </summary>
internal sealed class H3OneThreadH2Pool : IDisposable
{
    private readonly Dictionary<string, List<IH3OneThreadH2Owner>> _byKey = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dialing = new(StringComparer.Ordinal);
    private readonly HashSet<string> _nonDetachable = new(StringComparer.Ordinal);
    private readonly int _maxPerKey;

    internal H3OneThreadH2Pool(int maxPerKey = 4) => _maxPerKey = Math.Max(1, maxPerKey);

    internal int ConnectionCount
    {
        get
        {
            var total = 0;
            foreach (var list in _byKey.Values)
            {
                total += list.Count;
            }

            return total;
        }
    }

    internal int ConnectionCountFor(string key) => _byKey.TryGetValue(key, out var list) ? list.Count : 0;

    internal bool IsDialingForTest(string key) => _dialing.Contains(key);

    internal bool IsNonDetachableForTest(string key) => _nonDetachable.Contains(key);

    /// <summary>Picks a ready connection for a new stream, evicting closed or drained ones on the way.</summary>
    internal bool TryRent(string key, out IH3OneThreadH2Owner? owner)
    {
        owner = null;
        if (_nonDetachable.Contains(key) || !_byKey.TryGetValue(key, out var list))
        {
            return false;
        }

        for (var i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            var connection = entry.Connection;
            if (entry.IsClosed || connection.IsClosed)
            {
                list.RemoveAt(i);
                entry.Close();
                continue;
            }

            if (connection.IsDraining || connection.ActiveStreams >= connection.MaxConcurrentStreams)
            {
                continue;
            }

            if (owner == null || connection.ActiveStreams < owner.Connection.ActiveStreams)
            {
                owner = entry;
            }
        }

        return owner != null;
    }

    /// <summary>Opens a stream on a ready connection, evicting closed or drained ones on the way.</summary>
    internal bool TryOpen(
        string key,
        string method,
        string scheme,
        string authority,
        string path,
        IReadOnlyList<(string Name, string Value)> headers,
        IH3OneThreadH2StreamSink sink,
        out IH3OneThreadH2Owner? owner,
        out int streamId)
    {
        owner = null;
        streamId = 0;
        if (_nonDetachable.Contains(key) || !_byKey.TryGetValue(key, out var list))
        {
            return false;
        }

        IH3OneThreadH2Owner? picked = null;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            var connection = entry.Connection;
            if (entry.IsClosed || connection.IsClosed)
            {
                list.RemoveAt(i);
                entry.Close();
                continue;
            }

            if (connection.IsDraining || connection.ActiveStreams >= connection.MaxConcurrentStreams)
            {
                continue;
            }

            if (picked == null || connection.ActiveStreams < picked.Connection.ActiveStreams)
            {
                picked = entry;
            }
        }

        if (picked == null)
        {
            return false;
        }

        if (!picked.Connection.TryOpenStream(method, scheme, authority, path, headers, sink, out streamId))
        {
            return false;
        }

        owner = picked;
        return true;
    }

    internal bool Add(string key, IH3OneThreadH2Owner owner)
    {
        if (!_byKey.TryGetValue(key, out var list))
        {
            list = [];
            _byKey[key] = list;
        }

        if (list.Count >= _maxPerKey)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].IsClosed || list[i].Connection.ActiveStreams == 0)
                {
                    var victim = list[i];
                    list.RemoveAt(i);
                    victim.Close();
                    break;
                }
            }
        }

        if (list.Count >= _maxPerKey)
        {
            _dialing.Remove(key);
            return false;
        }

        _dialing.Remove(key);
        _nonDetachable.Remove(key);
        list.Add(owner);
        return true;
    }

    internal void Remove(string key, IH3OneThreadH2Owner owner)
    {
        if (_byKey.TryGetValue(key, out var list))
        {
            list.Remove(owner);
            if (list.Count == 0)
            {
                _byKey.Remove(key);
            }
        }
    }

    /// <summary>Starts one background dial for a key, or reports that none should start.</summary>
    internal bool TryBeginDial(string key)
    {
        if (_nonDetachable.Contains(key) || _dialing.Contains(key))
        {
            return false;
        }

        _dialing.Add(key);
        return true;
    }

    internal void EndDial(string key, bool nonDetachable)
    {
        _dialing.Remove(key);
        if (nonDetachable)
        {
            _nonDetachable.Add(key);
        }
    }

    internal void EvictClosed(string key)
    {
        if (!_byKey.TryGetValue(key, out var list))
        {
            return;
        }

        for (var i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            if (!entry.IsClosed && !entry.Connection.IsClosed)
            {
                continue;
            }

            list.RemoveAt(i);
            entry.Close();
        }

        if (list.Count == 0)
        {
            _byKey.Remove(key);
        }
    }

    internal void DisposeAll()
    {
        var all = new List<IH3OneThreadH2Owner>();
        foreach (var list in _byKey.Values)
        {
            all.AddRange(list);
        }

        _byKey.Clear();
        _dialing.Clear();
        _nonDetachable.Clear();
        foreach (var owner in all)
        {
            owner.Close();
        }
    }

    public void Dispose() => DisposeAll();
}

/// <summary>The pool that belongs to one loop. A loop keeps its pool until the loop stops.</summary>
internal static class H3OneThreadH2Pools
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ManagedQuicListener.OneThreadLoop, H3OneThreadH2Pool> Pools = new();

    internal static H3OneThreadH2Pool For(ManagedQuicListener.OneThreadLoop loop)
    {
        var pool = Pools.GetOrAdd(loop, static key =>
        {
            var created = new H3OneThreadH2Pool();
            key.RegisterShutdown(created.DisposeAll);
            return created;
        });
        return pool;
    }

    internal static void Remove(ManagedQuicListener.OneThreadLoop loop) => Pools.TryRemove(loop, out _);
}

/// <summary>
///     Owns one detached TLS 1.3 origin socket plus its inline HTTP/2 connection. All reads,
///     writes and frame parsing happen on the owning loop thread.
/// </summary>
internal sealed class H3OneThreadH2Origin : IH3OneThreadH2Owner
{
    private readonly IH3OneThreadH2Loop _loop;
    private readonly H3OneThreadH2Pool? _pool;
    private readonly string _key;
    private readonly ProxyServer _server;
    private readonly TcpServerConnection _tcp;
    private readonly H3OneThreadOriginTls _tls;
    private readonly Action<uint> _onReady;
    private readonly Action<uint> _onWritable;
    private byte[]? _readBuf;
    private byte[]? _pendingPlain;
    private int _pendingOffset;
    private int _fd;
    private bool _writeArmed;
    private bool _closed;
    private bool _disposed;

    internal H3OneThreadH2Origin(
        IH3OneThreadH2Loop loop,
        H3OneThreadH2Pool? pool,
        string key,
        ProxyServer server,
        TcpServerConnection tcp,
        H3OneThreadOriginTls tls,
        int maxDecodedHeaderListBytes = H3OneThreadH2Connection.BufferBytes)
    {
        _loop = loop;
        _pool = pool;
        _key = key;
        _server = server;
        _tcp = tcp;
        _tls = tls;
        Connection = new H3OneThreadH2Connection(maxDecodedHeaderListBytes);
        _onReady = OnReady;
        _onWritable = OnWritable;
        _readBuf = ArrayPool<byte>.Shared.Rent(H3OneThreadH2Connection.BufferBytes);
        _tcp.TcpSocket.Blocking = false;
        _fd = (int)_tcp.TcpSocket.Handle;
        _loop.WatchOrigin(_fd, _onReady);
    }

    public H3OneThreadH2Connection Connection { get; }

    public bool IsClosed => _closed || _disposed || Connection.IsClosed;

    internal int Fd => _fd;

    internal bool IsWriteArmedForTest => _writeArmed;

    /// <summary>Writes the client preface and connection SETTINGS and flushes them.</summary>
    internal bool Start()
    {
        if (_closed || _disposed)
        {
            return false;
        }

        Connection.Start();
        return TryFlushOutput();
    }

    public bool TryFlushOutput()
    {
        if (_closed || _disposed)
        {
            return false;
        }

        try
        {
            while (HasPendingPlain())
            {
                if (!ProtectPending())
                {
                    CloseCore(abortStreams: true);
                    return false;
                }

                int flushed = FlushTlsPending();
                if (flushed > 0)
                {
                    return true;
                }

                if (flushed < 0)
                {
                    CloseCore(abortStreams: true);
                    return false;
                }
            }

            if (_writeArmed)
            {
                _writeArmed = false;
                _loop.ModifyOrigin(_fd, write: false);
                _loop.SetOriginHandler(_fd, _onReady);
            }

            if (Connection.IsClosed)
            {
                CloseCore(abortStreams: false);
                return false;
            }

            return true;
        }
        catch (Exception)
        {
            CloseCore(abortStreams: true);
            return false;
        }
    }

    private bool HasPendingPlain()
    {
        if (_pendingPlain != null && _pendingOffset < _pendingPlain.Length)
        {
            return true;
        }

        _pendingPlain = null;
        _pendingOffset = 0;
        if (!Connection.HasOutput)
        {
            return false;
        }

        var output = Connection.TakeOutput();
        if (output.Length == 0)
        {
            return false;
        }

        _pendingPlain = output;
        _pendingOffset = 0;
        return true;
    }

    private bool ProtectPending()
    {
        if (_tls.HasPendingWrite)
        {
            return true;
        }

        var remaining = _pendingPlain.AsSpan(_pendingOffset);
        var consumed = _tls.ProtectAvailable(remaining);
        if (consumed < 0)
        {
            return false;
        }

        _pendingOffset += consumed;
        return consumed > 0 || _tls.HasPendingWrite;
    }

    private int FlushTlsPending()
    {
        while (_tls.HasPendingWrite)
        {
            bool ready;
            int sent;
            try
            {
                ready = TrySend(_tcp.TcpSocket, _tls.PendingWrite, out sent);
            }
            catch (Exception)
            {
                return -1;
            }

            if (!ready)
            {
                ArmWrite();
                return 1;
            }

            if (sent <= 0)
            {
                return -1;
            }

            _tls.AdvancePending(sent);
        }

        return 0;
    }

    private void ArmWrite()
    {
        if (_writeArmed)
        {
            return;
        }

        _writeArmed = true;
        _loop.SetOriginHandler(_fd, _onWritable);
        _loop.ModifyOrigin(_fd, write: true);
    }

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

    internal void OnReady(uint events)
    {
        _ = events;
        if (_closed || _disposed)
        {
            return;
        }

        if ((_writeArmed || _tls.HasPendingWrite || _pendingPlain != null) && !TryFlushOutput())
        {
            return;
        }

        PumpRead();
    }

    internal void OnWritable(uint events)
    {
        _ = events;
        if (_closed || _disposed)
        {
            return;
        }

        if (!TryFlushOutput())
        {
            return;
        }

        PumpRead();
    }

    private void PumpRead()
    {
        if (_closed || _disposed)
        {
            return;
        }

        var buffer = _readBuf;
        if (buffer == null)
        {
            CloseCore(abortStreams: true);
            return;
        }

        try
        {
            while (true)
            {
                if (Connection.AnyStreamWriteBlocked())
                {
                    return;
                }

                int step = ReadPlainStep(buffer);
                if (step == 0)
                {
                    break;
                }

                if (step < 0)
                {
                    return;
                }
            }

            if (_tls.IsClosed)
            {
                CloseCore(abortStreams: true);
            }
        }
        catch (Exception)
        {
            CloseCore(abortStreams: true);
        }
    }

    private int ReadPlainStep(byte[] buffer)
    {
        var count = _tls.ReadPlaintext(_tcp.TcpSocket, buffer);
        if (count == 0)
        {
            return 0;
        }

        if (count < 0)
        {
            CloseCore(abortStreams: true);
            return -1;
        }

        Connection.OnPlaintext(buffer.AsSpan(0, count));
        if (!TryFlushOutput())
        {
            return -1;
        }

        return _closed || _disposed ? -1 : 1;
    }

    public void CancelStream(int streamId)
    {
        if (_closed || _disposed)
        {
            return;
        }

        if (Connection.TryCancelStream(streamId, H3OneThreadH2Connection.ErrorCancel))
        {
            TryFlushOutput();
        }
    }

    public void OnStreamUnblocked()
    {
        if (_closed || _disposed)
        {
            return;
        }

        if (_loop.IsCurrent)
        {
            PumpRead();
        }
        else
        {
            _loop.Post(() =>
            {
                if (!_closed && !_disposed)
                {
                    PumpRead();
                }
            });
        }
    }

    public void Close() => CloseCore(abortStreams: true);

    private void CloseCore(bool abortStreams)
    {
        if (!_closed)
        {
            _closed = true;
            if (abortStreams)
            {
                try
                {
                    Connection.Abort(H3OneThreadH2Connection.ErrorInternal);
                }
                catch (Exception)
                {
                    // Closing must still release the socket even when the connection abort fails.
                }
            }
        }

        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pool?.Remove(_key, this);
        if (_fd > 1)
        {
            _loop.UnwatchOrigin(_fd);
            _fd = -1;
        }

        _pendingPlain = null;
        _pendingOffset = 0;
        Connection.Dispose();
        _tls.Dispose();
        if (_readBuf != null)
        {
            ArrayPool<byte>.Shared.Return(_readBuf);
            _readBuf = null;
        }

        Http3OriginBridge.ReleaseFlatOrigin(_server, _tcp, close: true);
    }
}

/// <summary>
///     One client request attached to an inline HTTP/2 origin stream. Receives decoded origin
///     headers and data on the loop thread and writes HTTP/3 frames straight back to the client.
/// </summary>
internal sealed class H3OneThreadH2Request : IH3OneThreadH2StreamSink, IDisposable
{
    private readonly IH3OneThreadH2Loop? _loop;
    private readonly Http3QuicStream _stream;
    private readonly CancellationToken _token;
    private Action<H3OneThreadH2Request>? _onCompleted;
    private Action<H3OneThreadH2Request, Exception>? _onFailed;
    private readonly Queue<OutgoingFrame> _queue = new();
    private readonly Action _onWriteDone;
    private IH3OneThreadH2Owner? _origin;
    private ValueTask _pendingWrite;
    private OutgoingFrame? _pendingOwner;
    private int _streamId;
    private bool _writePending;
    private bool _settled;
    private bool _disposed;
    private bool _ending;

    internal H3OneThreadH2Request(
        IH3OneThreadH2Loop? loop,
        Http3QuicStream stream,
        CancellationToken token,
        Action<H3OneThreadH2Request>? onCompleted = null,
        Action<H3OneThreadH2Request, Exception>? onFailed = null)
    {
        _loop = loop;
        _stream = stream;
        _token = token;
        _onCompleted = onCompleted;
        _onFailed = onFailed;
        _onWriteDone = OnWriteDone;
    }

    public bool IsWriteBlocked => _writePending;

    internal int StreamId => _streamId;

    internal int PendingFramesForTest => _queue.Count;

    internal void Bind(int streamId, IH3OneThreadH2Owner? origin)
    {
        _streamId = streamId;
        _origin = origin;
    }

    public void OnHeaders(int streamId, byte[] qpack, int length, int statusCode, bool endStream)
    {
        if (!IsActive(streamId))
        {
            return;
        }

        if (IsClientReset())
        {
            CancelFromClient();
            return;
        }

        var block = qpack.AsSpan(0, length).ToArray();
        if (statusCode is >= 100 and <= 199)
        {
            var started = _stream.ResponseStarted;
            Enqueue(Http3FrameType.Headers, block, completeWrites: false);
            _stream.ResponseStarted = started;
            return;
        }

        Enqueue(Http3FrameType.Headers, block, completeWrites: endStream);
        if (endStream)
        {
            _ending = true;
        }
    }

    public void OnData(int streamId, ReadOnlySpan<byte> payload, bool endStream)
    {
        if (!IsActive(streamId))
        {
            return;
        }

        if (IsClientReset())
        {
            CancelFromClient();
            return;
        }

        if (payload.IsEmpty && !endStream)
        {
            return;
        }

        var copy = payload.IsEmpty ? [] : payload.ToArray();
        Enqueue(Http3FrameType.Data, copy, completeWrites: endStream);
        if (endStream)
        {
            _ending = true;
        }
    }

    public void OnReset(int streamId, long errorCode)
    {
        if (!IsActive(streamId))
        {
            return;
        }

        Fail(new Http3StreamException(Http3ErrorCode.InternalError, "The origin stream was reset."));
    }

    private bool IsActive(int streamId) => !_settled && !_disposed && streamId == _streamId;

    private bool IsClientReset() => _token.IsCancellationRequested || _stream.ClientResetObserved;

    private void CancelFromClient()
    {
        if (_settled || _disposed)
        {
            return;
        }

        _origin?.CancelStream(_streamId);
        Fail(new Http3StreamException(Http3ErrorCode.RequestCancelled, "The client reset the stream."));
    }

    private void Enqueue(ulong type, byte[] payload, bool completeWrites)
    {
        if (_settled || _disposed)
        {
            return;
        }

        _queue.Enqueue(new OutgoingFrame(type, payload, completeWrites));
        Flush();
    }

    private void Flush()
    {
        while (!_writePending && !_settled && !_disposed && _queue.Count > 0)
        {
            var frame = _queue.Dequeue();
            ValueTask write;
            try
            {
                write = Http3Frame.WriteAsync(_stream, frame.Type, frame.Payload, _token, completeWrites: frame.CompleteWrites);
            }
            catch (Exception ex)
            {
                frame.Dispose();
                Fail(ex);
                return;
            }

            if (write.IsCompletedSuccessfully)
            {
                try
                {
                    write.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    frame.Dispose();
                    Fail(ex);
                    return;
                }

                frame.Dispose();
                if (frame.CompleteWrites)
                {
                    CompleteNow();
                    return;
                }

                continue;
            }

            _writePending = true;
            _pendingWrite = write;
            _pendingOwner = frame;
            write.GetAwaiter().UnsafeOnCompleted(_onWriteDone);
            return;
        }

        if (!_settled && !_disposed && _queue.Count == 0 && _ending)
        {
            CompleteNow();
        }
    }

    private void OnWriteDone()
    {
        if (_disposed)
        {
            _pendingOwner?.Dispose();
            _pendingOwner = null;
            return;
        }

        if (_settled)
        {
            return;
        }

        if (_loop != null && !_loop.IsCurrent)
        {
            _loop.Post(FinishWrite);
            return;
        }

        FinishWrite();
    }

    private void FinishWrite()
    {
        if (_disposed || _settled)
        {
            return;
        }

        var frame = _pendingOwner;
        _pendingOwner = null;
        var write = _pendingWrite;
        _pendingWrite = default;
        _writePending = false;
        try
        {
            write.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            frame?.Dispose();
            Fail(ex);
            return;
        }

        frame?.Dispose();
        if (frame?.CompleteWrites == true)
        {
            CompleteNow();
            return;
        }

        Flush();
        if (!_writePending && !_settled && !_disposed)
        {
            _origin?.OnStreamUnblocked();
        }
    }

    private void CompleteNow()
    {
        if (_settled || _disposed)
        {
            return;
        }

        _settled = true;
        _origin = null;
        ClearQueue();
        var callback = _onCompleted;
        _onCompleted = null;
        _onFailed = null;
        _disposed = true;
        callback?.Invoke(this);
    }

    private void Fail(Exception ex)
    {
        if (_settled || _disposed)
        {
            return;
        }

        _settled = true;
        _origin = null;
        ClearQueue();
        var callback = _onFailed;
        _onCompleted = null;
        _onFailed = null;
        _disposed = true;
        callback?.Invoke(this, ex);
    }

    private void ClearQueue()
    {
        while (_queue.Count > 0)
        {
            _queue.Dequeue().Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearQueue();
        _pendingOwner?.Dispose();
        _pendingOwner = null;
        _origin = null;
    }

    private sealed class OutgoingFrame : IDisposable
    {
        private byte[]? _payload;

        internal OutgoingFrame(ulong type, byte[] payload, bool completeWrites)
        {
            Type = type;
            _payload = payload;
            CompleteWrites = completeWrites;
        }

        internal ulong Type { get; }

        internal ReadOnlyMemory<byte> Payload => _payload ?? ReadOnlyMemory<byte>.Empty;

        internal bool CompleteWrites { get; }

        public void Dispose()
        {
            _payload = null;
        }
    }
}

/// <summary>Dials a detached TLS 1.3 + h2 origin for the one-thread loop.</summary>
internal static class H3OneThreadH2Dialer
{
    internal static async Task<(TcpServerConnection? Connection, H3OneThreadOriginTls? Tls, bool NonDetachable)> DialAsync(
        ProxyServer server,
        QuicClientConnection client,
        ProxyEndPoint endPoint,
        Http3OriginBridge.FlatOriginTarget target,
        BeforeQuicAuthenticateEventArgs auth,
        CancellationToken token)
    {
        TcpServerConnection? tcp = null;
        try
        {
            tcp = await Http3OriginBridge.DialInlineHttp2OriginAsync(
                server, client, endPoint, target, auth, token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return (null, null, false);
        }

        if (tcp == null)
        {
            return (null, null, false);
        }

        if (target.IsHttps && tcp.NegotiatedApplicationProtocol != System.Net.Security.SslApplicationProtocol.Http2)
        {
            Http3OriginBridge.ReleaseFlatOrigin(server, tcp, close: true);
            return (null, null, true);
        }

        if (target.IsHttps)
        {
            var tls = H3OneThreadOriginTls.TryAttach(tcp);
            if (tls == null)
            {
                Http3OriginBridge.ReleaseFlatOrigin(server, tcp, close: true);
                return (null, null, true);
            }

            return (tcp, tls, false);
        }

        Http3OriginBridge.ReleaseFlatOrigin(server, tcp, close: true);
        return (null, null, true);
    }
}
