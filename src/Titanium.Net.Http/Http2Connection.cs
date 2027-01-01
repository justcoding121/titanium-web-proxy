using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;

namespace Titanium.Net.Http;

/// <summary>One pooled managed HTTP/2 connection to one HTTPS origin.</summary>
internal sealed class Http2Connection : IDisposable
{
    private const int FrameHeaderBytes = 9;
    private const int OutboundBufferBytes = 65536;
    private const int OutboundChunkBytes = 16384;
    private const int OutboundBufferMask = OutboundBufferBytes - 1;
    private const int ConnectionReceiveWindowBytes = 1024 * 1024;
    private const int ConnectionWindowUpdateThreshold = ConnectionReceiveWindowBytes / 2;
    private const int DefaultStreamReceiveWindowBytes = 65535;
    private const int MaxConcurrentStreams = 100;
    private const byte DataFrame = 0;
    private const byte HeadersFrame = 1;
    private const byte ResetStreamFrame = 3;
    private const byte SettingsFrame = 4;
    private const byte PushPromiseFrame = 5;
    private const byte PingFrame = 6;
    private const byte GoAwayFrame = 7;
    private const byte WindowUpdateFrame = 8;
    private const byte ContinuationFrame = 9;
    private const byte EndStreamFlag = 0x1;
    private const byte AckFlag = 0x1;
    private const byte EndHeadersFlag = 0x4;
    private const byte PaddedFlag = 0x8;
    private const byte PriorityFlag = 0x20;
    private const int ProtocolError = 0x1;
    private const int CancelError = 0x8;

    private static readonly byte[] Preface = Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n");

    private readonly Stream _tls;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<int, Http2Stream> _streams = new();
    private readonly Http2HpackDecoder _decoder = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly Action _onStateChanged;
    private readonly byte[] _header = new byte[FrameHeaderBytes];
    private readonly byte[] _payload = ArrayPool<byte>.Shared.Rent(16384);
    private readonly byte[] _outbound = new byte[OutboundBufferBytes];
    private readonly byte[] _outboundChunk = new byte[OutboundChunkBytes];
    private readonly object _outboundSync = new();
    private TaskCompletionSource _outboundSignal = NewSignal();
    private Task _readLoop = Task.CompletedTask;
    private TaskCompletionSource _windowChanged = NewSignal();
    private long _outboundHead;
    private long _outboundTail;
    private bool _outboundDrainStarted;
    private bool _outboundFaulted;
    private Exception? _outboundError;
    private int _nextStreamId = 1;
    private int _activeStreams;
    private int _pendingConnectionCredit;
    private int _streamWindowUpdateThreshold = Math.Max(1, DefaultStreamReceiveWindowBytes / 2);
    private int _connectionSendWindow = 65535;
    private int _peerInitialWindow = 65535;
    private int _peerMaxFrameSize = 16384;
    private int _closed;
    private int _retired;
    private int _disposed;
    private int _pendingHeaderStreamId;
    private byte _pendingHeaderFlags;
    private byte[]? _pendingHeaderBlock;
    private int _pendingHeaderLength;

    internal Http2Connection(Stream tls, Action onStateChanged)
    {
        _tls = tls;
        _onStateChanged = onStateChanged;
        _lifetimeToken = _lifetime.Token;
        CreatedMs = Environment.TickCount64;
    }

    internal long CreatedMs { get; }

    internal bool IsClosed => Volatile.Read(ref _closed) != 0;

    internal bool IsRetired => Volatile.Read(ref _retired) != 0;

    internal int ActiveStreams => Volatile.Read(ref _activeStreams);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool IsExpired(TimeSpan lifetime, long nowMs)
    {
        if (lifetime <= TimeSpan.Zero || lifetime == Timeout.InfiniteTimeSpan)
        {
            return false;
        }

        double milliseconds = Math.Ceiling(lifetime.TotalMilliseconds);
        if (milliseconds >= long.MaxValue)
        {
            return false;
        }

        return nowMs - CreatedMs >= (long)milliseconds;
    }

    internal static async Task<Http2Connection> ConnectAsync(
        TitaniumHttpHandler handler,
        Uri uri,
        int port,
        Action onStateChanged,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource? linked = null;
        CancellationToken token = cancellationToken;
        TimeSpan budget = handler.ConnectTimeout;
        if (budget > TimeSpan.Zero && budget != Timeout.InfiniteTimeSpan)
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(budget);
            token = linked.Token;
        }

        Socket? socket = null;
        TlsStream? tls = null;
        bool handedOff = false;
        try
        {
            socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(new DnsEndPoint(uri.IdnHost, port), token).ConfigureAwait(false);
            Stream network = OperatingSystem.IsWindows()
                ? new WindowsSocketStream(socket)
                : new NetworkStream(socket, ownsSocket: true);
            socket = null;

            tls = new TlsStream(network, new TlsStreamOptions
            {
                FingerprintProfile = handler.FingerprintProfile,
                AllowManagedStackUnderFips = handler.AllowManagedStackUnderFips,
                AlgorithmPolicy = handler.AlgorithmPolicy,
                SessionCache = handler.SessionsForClient,
            });
            string target = string.IsNullOrEmpty(handler.SslOptions.TargetHost)
                ? uri.IdnHost
                : handler.SslOptions.TargetHost;
            List<SslApplicationProtocol> protocols = new()
            {
                SslApplicationProtocol.Http2,
                SslApplicationProtocol.Http11,
            };
            await tls.AuthenticateAsClientAsync(handler.BuildClientSslOptions(target, protocols), token).ConfigureAwait(false);
            if (tls.NegotiatedApplicationProtocol != SslApplicationProtocol.Http2)
            {
                handler.RememberProtocol(uri, SslApplicationProtocol.Http11);
                throw new HttpRequestException("The server selected HTTP/1.1.", new TitaniumHttpHandler.ServerChoseHttp11Exception());
            }

            handler.RememberProtocol(uri, SslApplicationProtocol.Http2);
            Http2Connection connection = new(tls, onStateChanged);
            await connection.SendPrefaceAsync(handler.InitialHttp2StreamWindowSize, token).ConfigureAwait(false);
            handedOff = true;
            connection._readLoop = connection.ReadLoopAsync();
            return connection;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The HTTP/2 connection timed out.", ex);
        }
        catch (Exception ex) when (ex is not HttpRequestException and not OperationCanceledException)
        {
            throw new HttpRequestException("The HTTP/2 connection could not be established.", ex);
        }
        finally
        {
            linked?.Dispose();
            if (!handedOff)
            {
                if (tls is not null)
                {
                    await tls.DisposeAsync().ConfigureAwait(false);
                }

                socket?.Dispose();
            }
        }
    }

    private async Task SendPrefaceAsync(int initialWindow, CancellationToken cancellationToken)
    {
        int value = initialWindow < 0 ? DefaultStreamReceiveWindowBytes : initialWindow;
        _streamWindowUpdateThreshold = Math.Max(1, value / 2);
        const int prefaceLength = 24;
        const int settingsPayloadLength = 6;
        const int updatePayloadLength = 4;
        const int settingsFrameLength = FrameHeaderBytes + settingsPayloadLength;
        const int updateFrameLength = FrameHeaderBytes + updatePayloadLength;
        const int totalLength = prefaceLength + settingsFrameLength + updateFrameLength;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(totalLength);
        try
        {
            Preface.CopyTo(buffer.AsSpan(0, prefaceLength));
            int offset = prefaceLength;
            WriteHeader(buffer.AsSpan(offset, FrameHeaderBytes), SettingsFrame, 0, 0, settingsPayloadLength);
            Span<byte> settings = buffer.AsSpan(offset + FrameHeaderBytes, settingsPayloadLength);
            settings.Clear();
            settings[1] = 4;
            settings[2] = (byte)((value >> 24) & 0xFF);
            settings[3] = (byte)((value >> 16) & 0xFF);
            settings[4] = (byte)((value >> 8) & 0xFF);
            settings[5] = (byte)(value & 0xFF);
            offset += settingsFrameLength;
            WriteHeader(buffer.AsSpan(offset, FrameHeaderBytes), WindowUpdateFrame, 0, 0, updatePayloadLength);
            WriteInt(buffer.AsSpan(offset + FrameHeaderBytes, updatePayloadLength), ConnectionReceiveWindowBytes - DefaultStreamReceiveWindowBytes);
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _tls.WriteAsync(buffer.AsMemory(0, totalLength), cancellationToken).ConfigureAwait(false);
                await _tls.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal bool TryAcquireStream()
    {
        lock (_sync)
        {
            if (IsClosed || IsRetired || _activeStreams >= MaxConcurrentStreams || _nextStreamId > int.MaxValue - 4)
            {
                return false;
            }

            _activeStreams++;
            Volatile.Write(ref _activeStreams, _activeStreams);
            return true;
        }
    }

    internal void ReleaseReservation()
    {
        lock (_sync)
        {
            _activeStreams--;
            Volatile.Write(ref _activeStreams, _activeStreams);
            if (_activeStreams == 0)
            {
                _onStateChanged();
            }
        }
    }

    internal void RetireConn()
    {
        lock (_sync)
        {
            _retired = 1;
            Volatile.Write(ref _retired, 1);
        }

        SignalWindows();
        _onStateChanged();
    }

    internal Http2Stream CreateStream(HttpRequestMessage request, DecompressionMethods decompression)
    {
        lock (_sync)
        {
            return new Http2Stream(request, decompression)
            {
                SendWindow = _peerInitialWindow,
            };
        }
    }

    private int RegisterStream(Http2Stream stream)
    {
        lock (_sync)
        {
            if (_nextStreamId > int.MaxValue - 4)
            {
                throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 stream identifier space is exhausted.");
            }

            int streamId = _nextStreamId;
            _nextStreamId += 2;
            stream.Id = streamId;
            stream.Registered = true;
            _streams[streamId] = stream;
            return streamId;
        }
    }

    internal void ReleaseStream(Http2Stream stream)
    {
        lock (_sync)
        {
            if (stream.Released)
            {
                return;
            }

            if (stream.Registered)
            {
                _streams.Remove(stream.Id);
                stream.Registered = false;
            }

            stream.Released = true;
            _activeStreams--;
            Volatile.Write(ref _activeStreams, _activeStreams);
        }

        _onStateChanged();
    }

    internal Task GrantReceiveCreditAsync(Http2Stream stream, int consumed, CancellationToken cancellationToken)
    {
        if (consumed <= 0 || IsClosed)
        {
            return Task.CompletedTask;
        }

        int streamCredit = 0;
        lock (stream.DataLock)
        {
            if (!stream.Ended)
            {
                stream.PendingReceiveCredit += consumed;
                if (stream.PendingReceiveCredit >= _streamWindowUpdateThreshold)
                {
                    streamCredit = stream.PendingReceiveCredit;
                    stream.PendingReceiveCredit = 0;
                }
            }
        }

        int connectionCredit = 0;
        lock (_sync)
        {
            _pendingConnectionCredit += consumed;
            if (_pendingConnectionCredit >= ConnectionWindowUpdateThreshold)
            {
                connectionCredit = _pendingConnectionCredit;
                _pendingConnectionCredit = 0;
            }
        }

        if (connectionCredit == 0 && streamCredit == 0)
        {
            return Task.CompletedTask;
        }

        return GrantReceiveCreditCoreAsync(stream, connectionCredit, streamCredit);
    }

    private async Task GrantReceiveCreditCoreAsync(Http2Stream stream, int connectionCredit, int streamCredit)
    {
        try
        {
            if (connectionCredit > 0)
            {
                await WriteWindowUpdateFrameAsync(0, connectionCredit).ConfigureAwait(false);
            }

            if (streamCredit > 0)
            {
                bool ended;
                lock (stream.DataLock)
                {
                    ended = stream.Ended;
                }

                if (!ended)
                {
                    await WriteWindowUpdateFrameAsync(stream.Id, streamCredit).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task WriteWindowUpdateFrameAsync(int streamId, int increment)
    {
        CancellationToken token = _lifetimeToken;
        token.ThrowIfCancellationRequested();
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            const int total = FrameHeaderBytes + 4;
            while (true)
            {
                Task? waitTask = null;
                TaskCompletionSource? signal = null;
                bool startDrainer = false;
                lock (_outboundSync)
                {
                    token.ThrowIfCancellationRequested();
                    ThrowIfOutboundFaultedLocked();
                    int count = (int)(_outboundTail - _outboundHead);
                    if (OutboundBufferBytes - count >= total)
                    {
                        WriteWindowUpdateToOutboundLocked(streamId, increment);
                        startDrainer = !_outboundDrainStarted;
                        _outboundDrainStarted = true;
                        signal = SwapOutboundSignalLocked();
                    }
                    else
                    {
                        waitTask = _outboundSignal.Task;
                    }
                }

                if (waitTask is not null)
                {
                    await waitTask.WaitAsync(token).ConfigureAwait(false);
                    continue;
                }

                signal?.TrySetResult();
                if (startDrainer)
                {
                    _ = DrainLoopAsync();
                }

                return;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void WriteWindowUpdateToOutboundLocked(int streamId, int increment)
    {
        Span<byte> frame = stackalloc byte[FrameHeaderBytes + 4];
        WriteHeader(frame, WindowUpdateFrame, 0, streamId, 4);
        WriteInt(frame[FrameHeaderBytes..], increment);
        int tail = (int)(_outboundTail & OutboundBufferMask);
        tail = CopyToOutboundLocked(tail, frame);
        _outboundTail += FrameHeaderBytes + 4;
    }

    internal Task SendRequestAsync(Http2Stream stream, List<(string Name, string Value)> fields, CancellationToken cancellationToken) =>
        SendRequestCoreAsync(stream, fields, cancellationToken);

    private async Task SendRequestCoreAsync(Http2Stream stream, List<(string Name, string Value)> fields, CancellationToken cancellationToken)
    {
        try
        {
            byte[]? block = null;
            try
            {
                byte flags = EndHeadersFlag;
                HttpContent? content = stream.Request.Content;
                if (content is null)
                {
                    flags |= EndStreamFlag;
                }

                await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    block = Http2Hpack.Encode(fields, out int length);
                    int streamId = RegisterStream(stream);
                    await WriteFrameLockedAsync(HeadersFrame, flags, streamId, block.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            finally
            {
                if (block is not null)
                {
                    ArrayPool<byte>.Shared.Return(block);
                }
            }

            if (stream.Request.Content is null)
            {
                return;
            }

            Stream body = await stream.Request.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            if (body.CanSeek)
            {
                body.Position = 0;
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = await body.ReadAsync(buffer.AsMemory(0, 16384), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    await SendBodyChunkAsync(stream, buffer, read, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            await WriteFrameAsync(DataFrame, EndStreamFlag, stream.Id, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException ex) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 connection closed.", ex);
        }
    }

    private async Task SendBodyChunkAsync(Http2Stream stream, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int allowed;
            while (true)
            {
                Task waitTask;
                lock (_sync)
                {
                    ThrowIfStreamFailed(stream);
                    int connectionWindow = _connectionSendWindow;
                    int streamWindow = stream.SendWindow;
                    int frameMax = _peerMaxFrameSize;
                    if (connectionWindow > 0 && streamWindow > 0)
                    {
                        allowed = Math.Min(count - offset, Math.Min(frameMax, Math.Min(connectionWindow, streamWindow)));
                        _connectionSendWindow -= allowed;
                        stream.SendWindow -= allowed;
                        break;
                    }

                    waitTask = _windowChanged.Task;
                }

                await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await WriteFrameAsync(DataFrame, 0, stream.Id, buffer.AsMemory(offset, allowed), cancellationToken).ConfigureAwait(false);
            offset += allowed;
        }
    }

    private void ThrowIfStreamFailed(Http2Stream stream)
    {
        if (IsClosed)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 connection closed.");
        }

        if (stream.Error is Exception error)
        {
            throw error;
        }

        if (stream.ResetCode != 0)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 stream was reset.");
        }
    }

    internal async Task ResetStreamAsync(int streamId, int errorCode, CancellationToken cancellationToken)
    {
        if (IsClosed)
        {
            return;
        }

        byte[] payload = new byte[4];
        WriteInt(payload, errorCode);
        try
        {
            await WriteFrameAsync(ResetStreamFrame, 0, streamId, payload, cancellationToken, throwOnFailure: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal void AbortStream(Http2Stream stream)
    {
        if (stream.Id == 0)
        {
            return;
        }

        bool ended;
        lock (stream.DataLock)
        {
            ended = stream.Ended;
        }

        if (!ended)
        {
            _ = ResetStreamAsync(stream.Id, CancelError, _lifetime.Token);
        }
    }

    internal static void FailResponseBody(Http2Stream stream, Exception error)
    {
        TaskCompletionSource signal;
        lock (stream.DataLock)
        {
            stream.Error ??= error;
            signal = stream.DataSignal;
            stream.DataSignal = NewSignal();
        }

        signal.TrySetResult();
    }

    internal void CompleteResponseBody(Http2Stream stream, bool disposeEarly)
    {
        bool ended;
        bool already;
        int discarded = 0;
        List<byte[]> toReturn = new();
        lock (stream.DataLock)
        {
            ended = stream.Ended;
            already = stream.BodyClosed;
            if (!already)
            {
                stream.BodyClosed = true;
                if (disposeEarly)
                {
                    if (stream.CurrentChunk is not null)
                    {
                        discarded += stream.CurrentLength - stream.CurrentOffset;
                        toReturn.Add(stream.CurrentChunk);
                        stream.CurrentChunk = null;
                        stream.CurrentOffset = 0;
                        stream.CurrentLength = 0;
                    }

                    while (stream.Queue.Count > 0)
                    {
                        (byte[] queued, int length) = stream.Queue.Dequeue();
                        discarded += length;
                        toReturn.Add(queued);
                    }
                }
            }
        }

        foreach (byte[] chunk in toReturn)
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        if (already)
        {
            return;
        }

        if (discarded > 0)
        {
            int connectionCredit = 0;
            lock (_sync)
            {
                _pendingConnectionCredit += discarded;
                if (_pendingConnectionCredit >= ConnectionWindowUpdateThreshold)
                {
                    connectionCredit = _pendingConnectionCredit;
                    _pendingConnectionCredit = 0;
                }
            }

            if (connectionCredit > 0)
            {
                _ = EmitConnectionWindowUpdateAsync(connectionCredit);
            }
        }

        if (!ended && disposeEarly)
        {
            _ = ResetStreamAsync(stream.Id, CancelError, _lifetime.Token);
        }

        ReleaseStream(stream);
    }

    private async Task EmitConnectionWindowUpdateAsync(int connectionCredit)
    {
        try
        {
            await WriteWindowUpdateFrameAsync(0, connectionCredit).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal async Task WriteFrameAsync(
        byte type,
        byte flags,
        int streamId,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken,
        bool throwOnFailure = true)
    {
        CancellationToken token = throwOnFailure ? cancellationToken : _lifetimeToken;
        token.ThrowIfCancellationRequested();
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await WriteFrameLockedAsync(type, flags, streamId, payload, token).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WriteFrameLockedAsync(
        byte type,
        byte flags,
        int streamId,
        ReadOnlyMemory<byte> payload,
        CancellationToken token)
    {
        int total = FrameHeaderBytes + payload.Length;
        if (total > OutboundBufferBytes)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 frame exceeds the outbound buffer.");
        }

        while (true)
        {
            Task? waitTask = null;
            TaskCompletionSource? signal = null;
            bool startDrainer = false;
            lock (_outboundSync)
            {
                token.ThrowIfCancellationRequested();
                ThrowIfOutboundFaultedLocked();
                int count = (int)(_outboundTail - _outboundHead);
                if (OutboundBufferBytes - count >= total)
                {
                    WriteFrameToOutboundLocked(type, flags, streamId, payload);
                    startDrainer = !_outboundDrainStarted;
                    _outboundDrainStarted = true;
                    signal = SwapOutboundSignalLocked();
                }
                else
                {
                    waitTask = _outboundSignal.Task;
                }
            }

            if (waitTask is not null)
            {
                await waitTask.WaitAsync(token).ConfigureAwait(false);
                continue;
            }

            signal?.TrySetResult();
            if (startDrainer)
            {
                _ = DrainLoopAsync();
            }

            return;
        }
    }

    private void WriteFrameToOutboundLocked(
        byte type,
        byte flags,
        int streamId,
        ReadOnlyMemory<byte> payload)
    {
        Span<byte> header = stackalloc byte[FrameHeaderBytes];
        WriteHeader(header, type, flags, streamId, payload.Length);
        int tail = (int)(_outboundTail & OutboundBufferMask);
        tail = CopyToOutboundLocked(tail, header);
        CopyToOutboundLocked(tail, payload.Span);
        _outboundTail += FrameHeaderBytes + payload.Length;
    }

    private int CopyToOutboundLocked(int tail, ReadOnlySpan<byte> source)
    {
        if (source.Length == 0)
        {
            return tail;
        }

        int first = Math.Min(source.Length, OutboundBufferBytes - tail);
        source[..first].CopyTo(_outbound.AsSpan(tail, first));
        int remaining = source.Length - first;
        if (remaining > 0)
        {
            source[first..].CopyTo(_outbound.AsSpan(0, remaining));
        }

        return (tail + source.Length) & OutboundBufferMask;
    }

    private void CopyFromOutboundLocked(int start, int length)
    {
        int first = Math.Min(length, OutboundBufferBytes - start);
        _outbound.AsSpan(start, first).CopyTo(_outboundChunk.AsSpan(0, first));
        int remaining = length - first;
        if (remaining > 0)
        {
            _outbound.AsSpan(0, remaining).CopyTo(_outboundChunk.AsSpan(first, remaining));
        }
    }

    private TaskCompletionSource SwapOutboundSignalLocked()
    {
        TaskCompletionSource previous = _outboundSignal;
        _outboundSignal = NewSignal();
        return previous;
    }

    private void ThrowIfOutboundFaultedLocked()
    {
        if (_outboundFaulted)
        {
            Exception error = _outboundError ?? new ObjectDisposedException(nameof(Http2Connection));
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    private async Task DrainLoopAsync()
    {
        CancellationToken token = _lifetimeToken;
        int batch = 0;
        try
        {
            await Task.Yield();
            while (true)
            {
                Task? waitTask = null;
                int chunkLength = 0;
                lock (_outboundSync)
                {
                    if (_outboundFaulted)
                    {
                        return;
                    }

                    int count = (int)(_outboundTail - _outboundHead);
                    if (count == 0)
                    {
                        waitTask = _outboundSignal.Task;
                    }
                    else
                    {
                        int room = OutboundChunkBytes - batch;
                        chunkLength = Math.Min(count, room);
                        int start = (int)(_outboundHead & OutboundBufferMask);
                        CopyFromOutboundLocked(start, chunkLength);
                    }
                }

                if (waitTask is not null)
                {
                    batch = 0;
                    await waitTask.WaitAsync(token).ConfigureAwait(false);
                    continue;
                }

                await _tls.WriteAsync(_outboundChunk.AsMemory(0, chunkLength), token).ConfigureAwait(false);
                batch += chunkLength;
                bool flush;
                TaskCompletionSource signal;
                lock (_outboundSync)
                {
                    _outboundHead += chunkLength;
                    int remaining = (int)(_outboundTail - _outboundHead);
                    flush = batch >= OutboundChunkBytes || remaining == 0;
                    signal = SwapOutboundSignalLocked();
                }

                signal.TrySetResult();
                if (flush)
                {
                    await _tls.FlushAsync(token).ConfigureAwait(false);
                    batch = 0;
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            FailOutbound(ex);
        }
        catch (ObjectDisposedException ex)
        {
            FailOutbound(ex);
        }
        catch (IOException ex)
        {
            FailOutbound(ex);
            FailConnection(ex);
        }
        catch (Exception ex)
        {
            FailOutbound(ex);
            FailConnection(ex);
        }
    }

    private void FailOutbound(Exception error)
    {
        TaskCompletionSource signal;
        lock (_outboundSync)
        {
            if (!_outboundFaulted)
            {
                _outboundFaulted = true;
                _outboundError = error;
            }

            signal = SwapOutboundSignalLocked();
        }

        signal.TrySetResult();
    }

    private async Task ReadLoopAsync()
    {
        CancellationToken token = _lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await ReadExactAsync(_header, token).ConfigureAwait(false);
                int length = (_header[0] << 16) | (_header[1] << 8) | _header[2];
                byte type = _header[3];
                byte flags = _header[4];
                int streamId = ((_header[5] & 0x7F) << 24) | (_header[6] << 16) | (_header[7] << 8) | _header[8];
                if (length > _payload.Length)
                {
                    throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 frame is too long.");
                }

                if (length > 0)
                {
                    await ReadExactAsync(_payload.AsMemory(0, length), token).ConfigureAwait(false);
                }

                await HandleFrameAsync(type, flags, streamId, length, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            FailConnection(null);
        }
        catch (ObjectDisposedException)
        {
            FailConnection(null);
        }
        catch (Exception ex)
        {
            FailConnection(ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(_payload);
            if (_pendingHeaderBlock is not null)
            {
                ArrayPool<byte>.Shared.Return(_pendingHeaderBlock);
                _pendingHeaderBlock = null;
            }
        }
    }

    private async Task HandleFrameAsync(byte type, byte flags, int streamId, int length, CancellationToken cancellationToken)
    {
        switch (type)
        {
            case DataFrame:
                if (length > 0)
                {
                    HandleData(streamId, flags, length);
                }
                else if ((flags & EndStreamFlag) != 0)
                {
                    MarkStreamEnded(streamId);
                }

                break;
            case HeadersFrame:
                HandleHeadersFrame(streamId, flags, length);
                break;
            case ContinuationFrame:
                HandleContinuation(streamId, flags, length);
                break;
            case ResetStreamFrame:
                HandleResetStream(streamId, length);
                break;
            case SettingsFrame:
                if ((flags & AckFlag) == 0)
                {
                    ApplySettings(length);
                    await SendSettingsAckAsync(cancellationToken).ConfigureAwait(false);
                }

                break;
            case PingFrame:
                if ((flags & AckFlag) == 0 && length == 8)
                {
                    await SendPingAckAsync(cancellationToken).ConfigureAwait(false);
                }

                break;
            case GoAwayFrame:
                HandleGoAway(length);
                break;
            case WindowUpdateFrame:
                HandleWindowUpdate(streamId, length);
                break;
            case PushPromiseFrame:
                break;
        }
    }

    private void HandleHeadersFrame(int streamId, byte flags, int length)
    {
        int offset = 0;
        int blockLength = length;
        if ((flags & PaddedFlag) != 0)
        {
            if (length < 1)
            {
                throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 HEADERS padding is malformed.");
            }

            int padLength = _payload[0];
            offset = 1;
            blockLength = length - 1 - padLength;
            if (blockLength < 0)
            {
                throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 HEADERS padding is longer than the frame.");
            }
        }

        if ((flags & PriorityFlag) != 0)
        {
            if (blockLength < 5)
            {
                throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 HEADERS priority is malformed.");
            }

            offset += 5;
            blockLength -= 5;
        }

        if ((flags & EndHeadersFlag) != 0)
        {
            ProcessHeaderBlock(streamId, flags, _payload.AsSpan(offset, blockLength));
            return;
        }

        _pendingHeaderStreamId = streamId;
        _pendingHeaderFlags = flags;
        _pendingHeaderBlock = ArrayPool<byte>.Shared.Rent(Math.Max(blockLength, 64));
        _payload.AsSpan(offset, blockLength).CopyTo(_pendingHeaderBlock);
        _pendingHeaderLength = blockLength;
    }

    private void HandleContinuation(int streamId, byte flags, int length)
    {
        if (_pendingHeaderBlock is null || streamId != _pendingHeaderStreamId)
        {
            throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 CONTINUATION is unexpected.");
        }

        int needed = _pendingHeaderLength + length;
        if (needed > _pendingHeaderBlock.Length)
        {
            byte[] grown = ArrayPool<byte>.Shared.Rent(needed);
            Buffer.BlockCopy(_pendingHeaderBlock, 0, grown, 0, _pendingHeaderLength);
            ArrayPool<byte>.Shared.Return(_pendingHeaderBlock);
            _pendingHeaderBlock = grown;
        }

        _payload.AsSpan(0, length).CopyTo(_pendingHeaderBlock.AsSpan(_pendingHeaderLength));
        _pendingHeaderLength = needed;
        if ((flags & EndHeadersFlag) != 0)
        {
            byte[] block = _pendingHeaderBlock;
            int blockLength = _pendingHeaderLength;
            int pendingStream = _pendingHeaderStreamId;
            byte pendingFlags = _pendingHeaderFlags;
            _pendingHeaderBlock = null;
            _pendingHeaderLength = 0;
            try
            {
                ProcessHeaderBlock(pendingStream, pendingFlags, block.AsSpan(0, blockLength));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(block);
            }
        }
    }

    private void ProcessHeaderBlock(int streamId, byte flags, ReadOnlySpan<byte> block)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(block.Length);
        List<(string Name, string Value)> fields;
        try
        {
            block.CopyTo(rented);
            fields = _decoder.Decode(rented, block.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        Http2Stream? stream;
        lock (_sync)
        {
            _streams.TryGetValue(streamId, out stream);
        }

        if (stream is null)
        {
            return;
        }

        if (stream.Response is null)
        {
            int? status = null;
            foreach ((string name, string value) in fields)
            {
                if (name.Equals(":status", StringComparison.Ordinal))
                {
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed is < 100 or > 599)
                    {
                        throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 :status is invalid.");
                    }

                    status = parsed;
                }
            }

            if (status is null)
            {
                throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 response had no :status.");
            }

            if (status.Value < 200)
            {
                return;
            }

            HttpResponseMessage response = new((HttpStatusCode)status.Value)
            {
                Version = HttpVersion.Version20,
                RequestMessage = stream.Request,
            };
            Http2ResponseBody rawBody = new(this, stream);
            Stream body = Http3Client.Decompress(rawBody, fields, stream.Decompression);
            response.Content = new StreamContent(body);
            AddFields(response.Headers, response.Content.Headers, fields);
            stream.AttachResponse(response);
        }
        else
        {
            AddFields(stream.Response.TrailingHeaders, null, fields);
        }

        if ((flags & EndStreamFlag) != 0)
        {
            MarkStreamEnded(streamId);
        }
    }

    private static void AddFields(HttpHeaders target, HttpHeaders? contentHeaders, List<(string Name, string Value)> fields)
    {
        foreach ((string name, string value) in fields)
        {
            if (name.Length == 0 || name[0] == ':')
            {
                continue;
            }

            if (!target.TryAddWithoutValidation(name, value) && contentHeaders is not null)
            {
                contentHeaders.TryAddWithoutValidation(name, value);
            }
        }
    }

    private void HandleData(int streamId, byte flags, int length)
    {
        int offset = 0;
        int dataLength = length;
        int padLength = 0;
        if ((flags & PaddedFlag) != 0)
        {
            padLength = _payload[0];
            offset = 1;
            dataLength = length - 1 - padLength;
            if (dataLength < 0)
            {
                throw new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 DATA padding is longer than the frame.");
            }
        }

        Http2Stream? stream;
        lock (_sync)
        {
            _streams.TryGetValue(streamId, out stream);
        }

        if (stream is not null && dataLength > 0)
        {
            byte[] chunk = ArrayPool<byte>.Shared.Rent(dataLength);
            _payload.AsSpan(offset, dataLength).CopyTo(chunk);
            TaskCompletionSource signal;
            lock (stream.DataLock)
            {
                stream.Queue.Enqueue((chunk, dataLength));
                signal = stream.DataSignal;
                stream.DataSignal = NewSignal();
            }

            signal.TrySetResult();
        }

        if ((flags & EndStreamFlag) != 0)
        {
            MarkStreamEnded(streamId);
        }
    }

    private void MarkStreamEnded(int streamId)
    {
        Http2Stream? stream;
        lock (_sync)
        {
            _streams.TryGetValue(streamId, out stream);
        }

        if (stream is null)
        {
            return;
        }

        TaskCompletionSource signal;
        lock (stream.DataLock)
        {
            stream.Ended = true;
            signal = stream.DataSignal;
            stream.DataSignal = NewSignal();
        }

        signal.TrySetResult();
    }

    private void HandleResetStream(int streamId, int length)
    {
        if (length < 4)
        {
            return;
        }

        int code = (_payload[0] << 24) | (_payload[1] << 16) | (_payload[2] << 8) | _payload[3];
        Http2Stream? stream;
        lock (_sync)
        {
            _streams.TryGetValue(streamId, out stream);
        }

        if (stream is null)
        {
            return;
        }

        if (code != 0)
        {
            stream.ResetCode = code;
            FailStream(stream, new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 stream was reset."));
            SignalWindows();
        }
    }

    private void ApplySettings(int length)
    {
        for (int i = 0; i + 6 <= length; i += 6)
        {
            int id = (_payload[i] << 8) | _payload[i + 1];
            int value = (_payload[i + 2] << 24) | (_payload[i + 3] << 16) | (_payload[i + 4] << 8) | _payload[i + 5];
            if (id == 4 && value >= 0)
            {
                lock (_sync)
                {
                    int delta = value - _peerInitialWindow;
                    _peerInitialWindow = value;
                    if (delta != 0)
                    {
                        foreach (KeyValuePair<int, Http2Stream> entry in _streams)
                        {
                            entry.Value.SendWindow += delta;
                        }
                    }
                }

                SignalWindows();
            }
            else if (id == 5 && value is >= 16384 and <= 16777215)
            {
                lock (_sync)
                {
                    _peerMaxFrameSize = value;
                }
            }
        }
    }

    private void HandleWindowUpdate(int streamId, int length)
    {
        if (length < 4)
        {
            return;
        }

        int increment = ((_payload[0] & 0x7F) << 24) | (_payload[1] << 16) | (_payload[2] << 8) | _payload[3];
        if (increment <= 0)
        {
            return;
        }

        lock (_sync)
        {
            if (streamId == 0)
            {
                _connectionSendWindow += increment;
            }
            else if (_streams.TryGetValue(streamId, out Http2Stream? stream))
            {
                stream.SendWindow += increment;
            }
        }

        SignalWindows();
    }

    private void HandleGoAway(int length)
    {
        if (length < 8)
        {
            return;
        }

        int lastStreamId = ((_payload[0] & 0x7F) << 24) | (_payload[1] << 16) | (_payload[2] << 8) | _payload[3];
        List<Http2Stream> above = new();
        lock (_sync)
        {
            _retired = 1;
            Volatile.Write(ref _retired, 1);
            foreach (KeyValuePair<int, Http2Stream> entry in _streams)
            {
                if (entry.Key > lastStreamId)
                {
                    above.Add(entry.Value);
                }
            }
        }

        foreach (Http2Stream stream in above)
        {
            FailStream(stream, new Http2GoAwayException());
        }

        SignalWindows();
        _onStateChanged();
    }

    private async Task SendSettingsAckAsync(CancellationToken cancellationToken)
    {
        try
        {
            await WriteFrameAsync(SettingsFrame, AckFlag, 0, ReadOnlyMemory<byte>.Empty, cancellationToken, throwOnFailure: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task SendPingAckAsync(CancellationToken cancellationToken)
    {
        byte[] payload = new byte[8];
        _payload.AsSpan(0, 8).CopyTo(payload);
        try
        {
            await WriteFrameAsync(PingFrame, AckFlag, 0, payload, cancellationToken, throwOnFailure: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void FailStream(Http2Stream stream, Exception error)
    {
        lock (stream.DataLock)
        {
            if (stream.Ended)
            {
                return;
            }

            stream.Error ??= error;
        }

        stream.ResponseTcs.TrySetException(error);
        FailResponseBody(stream, error);
    }

    private void FailConnection(Exception? error)
    {
        Exception failure = error ?? new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 connection closed.");
        List<Http2Stream> streams;
        lock (_sync)
        {
            _closed = 1;
            Volatile.Write(ref _closed, 1);
            streams = new List<Http2Stream>(_streams.Values);
        }

        foreach (Http2Stream stream in streams)
        {
            FailStream(stream, failure);
        }

        SignalWindows();
        _onStateChanged();
    }

    private void SignalWindows()
    {
        TaskCompletionSource signal;
        lock (_sync)
        {
            signal = _windowChanged;
            _windowChanged = NewSignal();
        }

        signal.TrySetResult();
    }

    private async Task ReadExactAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int count = await _tls.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                throw new IOException("The HTTP/2 connection closed early.");
            }

            offset += count;
        }
    }

    private static void WriteHeader(Span<byte> buffer, byte type, byte flags, int streamId, int length)
    {
        buffer[0] = (byte)((length >> 16) & 0xFF);
        buffer[1] = (byte)((length >> 8) & 0xFF);
        buffer[2] = (byte)(length & 0xFF);
        buffer[3] = type;
        buffer[4] = flags;
        buffer[5] = (byte)((streamId >> 24) & 0x7F);
        buffer[6] = (byte)((streamId >> 16) & 0xFF);
        buffer[7] = (byte)((streamId >> 8) & 0xFF);
        buffer[8] = (byte)(streamId & 0xFF);
    }

    private static void WriteInt(Span<byte> buffer, int value)
    {
        buffer[0] = (byte)((value >> 24) & 0xFF);
        buffer[1] = (byte)((value >> 16) & 0xFF);
        buffer[2] = (byte)((value >> 8) & 0xFF);
        buffer[3] = (byte)(value & 0xFF);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        FailOutbound(new ObjectDisposedException(nameof(Http2Connection)));
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _tls.DisposeAsync().AsTask().GetAwaiter().GetResult();
        try
        {
            _readLoop.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        FailConnection(new HttpRequestException(HttpRequestError.HttpProtocolError, "The HTTP/2 connection was disposed."));
        _lifetime.Dispose();
    }
}

/// <summary>Thrown when GOAWAY reports that a stream was never processed.</summary>
internal sealed class Http2GoAwayException : HttpRequestException
{
    internal Http2GoAwayException()
        : base(HttpRequestError.HttpProtocolError, "The HTTP/2 connection sent GOAWAY.")
    {
    }
}

/// <summary>One HTTP/2 request/response stream on a <see cref="Http2Connection"/>.</summary>
internal sealed class Http2Stream
{
    internal readonly object DataLock = new();
    internal readonly Queue<(byte[] Buffer, int Length)> Queue = new();

    internal Http2Stream(HttpRequestMessage request, DecompressionMethods decompression)
    {
        Request = request;
        Decompression = decompression;
    }

    internal int Id { get; set; }

    internal bool Registered { get; set; }

    internal bool Released { get; set; }

    internal HttpRequestMessage Request { get; }

    internal DecompressionMethods Decompression { get; }

    internal TaskCompletionSource<HttpResponseMessage> ResponseTcs { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal HttpResponseMessage? Response { get; private set; }

    internal TaskCompletionSource DataSignal { get; set; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal int SendWindow { get; set; }

    internal int PendingReceiveCredit { get; set; }

    internal int ResetCode { get; set; }

    internal Exception? Error { get; set; }

    internal byte[]? CurrentChunk { get; set; }

    internal int CurrentOffset { get; set; }

    internal int CurrentLength { get; set; }

    internal bool Ended { get; set; }

    internal bool BodyClosed { get; set; }

    internal void AttachResponse(HttpResponseMessage response)
    {
        Response = response;
        ResponseTcs.TrySetResult(response);
    }
}

/// <summary>Streams response DATA frames to the caller and returns flow-control credit as bytes are read.</summary>
internal sealed class Http2ResponseBody : Stream
{
    private readonly Http2Connection _connection;
    private readonly Http2Stream _stream;
    private int _disposed;

    internal Http2ResponseBody(Http2Connection connection, Http2Stream stream)
    {
        _connection = connection;
        _stream = stream;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[]? chunk = null;
                int offset = 0;
                int available = 0;
                Task? wait = null;
                bool ended = false;
                lock (_stream.DataLock)
                {
                    if (_stream.CurrentChunk is not null)
                    {
                        chunk = _stream.CurrentChunk;
                        offset = _stream.CurrentOffset;
                        available = _stream.CurrentLength - offset;
                    }
                    else if (_stream.Queue.Count > 0)
                    {
                        (byte[] chunkBuffer, int chunkLength) = _stream.Queue.Dequeue();
                        chunk = chunkBuffer;
                        offset = 0;
                        available = chunkLength;
                        _stream.CurrentChunk = chunk;
                        _stream.CurrentOffset = 0;
                        _stream.CurrentLength = chunkLength;
                    }
                    else if (_stream.Ended)
                    {
                        ended = true;
                    }
                    else if (_stream.Error is Exception error)
                    {
                        throw error;
                    }
                    else
                    {
                        wait = _stream.DataSignal.Task;
                    }
                }

                if (ended)
                {
                    _connection.CompleteResponseBody(_stream, disposeEarly: false);
                    return 0;
                }

                if (chunk is null)
                {
                    await wait!.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (buffer.Length == 0)
                {
                    return 0;
                }

                int count = Math.Min(buffer.Length, available);
                chunk.AsSpan(offset, count).CopyTo(buffer.Span);
                bool chunkDone = offset + count >= _stream.CurrentLength;
                lock (_stream.DataLock)
                {
                    if (chunkDone)
                    {
                        _stream.CurrentChunk = null;
                        _stream.CurrentOffset = 0;
                        _stream.CurrentLength = 0;
                    }
                    else
                    {
                        _stream.CurrentOffset = offset + count;
                    }
                }

                if (chunkDone)
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }

                await _connection.GrantReceiveCreditAsync(_stream, count, cancellationToken).ConfigureAwait(false);
                return count;
            }
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            _connection.AbortStream(_stream);
            throw new TaskCanceledException("The HTTP/2 body read was cancelled.", ex, cancellationToken);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _connection.CompleteResponseBody(_stream, disposeEarly: true);
        }

        base.Dispose(disposing);
    }
}
