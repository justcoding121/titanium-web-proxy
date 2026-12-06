#pragma warning disable CA1416 // QuicException and QuicStreamType are the BCL names. This client does not start the platform QUIC stack.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Http3;
using Titanium.Quic;

namespace Titanium.Net.Http;

/// <summary>HTTP/3 requests on managed QUIC connections kept by <see cref="Http3Pool"/>.</summary>
internal static class Http3Client
{
    internal const uint TableCapacity = 4096;

    private static readonly SslApplicationProtocol H3 = new("h3");

    internal static Task<HttpResponseMessage> SendAsync(
        TitaniumHttpHandler handler,
        HttpRequestMessage request,
        int? remotePort,
        CancellationToken cancellationToken)
    {
        Uri uri = request.RequestUri ?? throw new InvalidOperationException("The request URI is required.");
        int port = remotePort ?? (uri.IsDefaultPort ? 443 : uri.Port);
        return handler.Pool.SendAsync(handler, request, uri, port, cancellationToken);
    }

    internal static async Task<(ManagedQuicConnection Connection, ManagedQuicStream Encoder)> ConnectAsync(
        TitaniumHttpHandler handler,
        Uri uri,
        int port,
        CancellationToken cancellationToken)
    {
        ManagedQuicConnection connection;
        try
        {
            connection = await ManagedQuicConnection.ConnectAsync(BuildOptions(handler, uri, port), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is QuicException or SocketException or IOException)
        {
            throw new Http3ConnectException("The HTTP/3 connection failed before the request was sent.", ex);
        }

        try
        {
            ManagedQuicStream encoder = await WritePrefaceAsync(connection, cancellationToken).ConfigureAwait(false);
            return (connection, encoder);
        }
        catch (Exception ex)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException)
            {
                throw;
            }

            if (ex is QuicException or SocketException or IOException)
            {
                throw new Http3ConnectException("The HTTP/3 connection failed before the request was sent.", ex);
            }

            throw;
        }
    }

    internal static async Task<HttpResponseMessage> ExchangeAsync(
        ManagedQuicConnection connection,
        HttpRequestMessage request,
        Uri uri,
        Func<Task> release,
        QpackContext qpack,
        ManagedQuicStream encoder,
        CancellationToken cancellationToken)
    {
        ManagedQuicStream stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken).ConfigureAwait(false);
        await WriteRequestAsync(stream, request, uri, qpack, encoder, cancellationToken).ConfigureAwait(false);
        await stream.CompleteWritesAsync(cancellationToken).ConfigureAwait(false);
        HttpResponseMessage response = await ReadResponseAsync(stream, release, qpack, cancellationToken).ConfigureAwait(false);
        response.RequestMessage = request;
        response.Version = HttpVersion.Version30;
        return response;
    }

    internal static string Authority(Uri uri)
    {
        string host = uri.IdnHost;
        if (IPAddress.TryParse(host, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            host = "[" + host + "]";
        }

        return uri.IsDefaultPort ? host : host + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
    }

    private static ManagedQuicClientConnectionOptions BuildOptions(TitaniumHttpHandler handler, Uri uri, int port)
    {
        IPEndPoint remote = new(Resolve(uri.IdnHost), port);
        ManagedQuicClientConnectionOptions source = handler.QuicOptions ?? new ManagedQuicClientConnectionOptions();
        TimeSpan budget = handler.ConnectTimeout > TimeSpan.Zero && handler.ConnectTimeout != Timeout.InfiniteTimeSpan
            ? handler.ConnectTimeout
            : source.HandshakeTimeout;
        return new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = remote,
            LocalEndPoint = source.LocalEndPoint,
            HandshakeTimeout = budget <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : budget,
            KeepAliveInterval = source.KeepAliveInterval,
            IdleTimeout = source.IdleTimeout,
            MaxInboundBidirectionalStreams = source.MaxInboundBidirectionalStreams,
            MaxInboundUnidirectionalStreams = source.MaxInboundUnidirectionalStreams,
            DefaultStreamErrorCode = source.DefaultStreamErrorCode,
            AllowManagedStackUnderFips = handler.AllowManagedStackUnderFips || source.AllowManagedStackUnderFips,
            FingerprintProfile = handler.FingerprintProfile ?? source.FingerprintProfile,
            ClientAuthenticationOptions = CopySsl(handler.SslOptions, uri.IdnHost),
        };
    }

    private static SslClientAuthenticationOptions CopySsl(SslClientAuthenticationOptions source, string host)
    {
        string target = string.IsNullOrEmpty(source.TargetHost) ? host : source.TargetHost;
        return new SslClientAuthenticationOptions
        {
            TargetHost = target,
            ClientCertificates = source.ClientCertificates,
            CertificateRevocationCheckMode = source.CertificateRevocationCheckMode,
            CertificateChainPolicy = source.CertificateChainPolicy,
            EncryptionPolicy = source.EncryptionPolicy,
            EnabledSslProtocols = source.EnabledSslProtocols,
            RemoteCertificateValidationCallback = source.RemoteCertificateValidationCallback,
            LocalCertificateSelectionCallback = source.LocalCertificateSelectionCallback,
            ClientCertificateContext = source.ClientCertificateContext,
            CipherSuitesPolicy = source.CipherSuitesPolicy,
            ApplicationProtocols = new List<SslApplicationProtocol> { H3 },
        };
    }

    private static IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host, out IPAddress? parsed))
        {
            return parsed;
        }

        IPAddress[] addresses = Dns.GetHostAddresses(host);
        for (int i = 0; i < addresses.Length; i++)
        {
            if (addresses[i].AddressFamily == AddressFamily.InterNetwork)
            {
                return addresses[i];
            }
        }

        if (addresses.Length == 0)
        {
            throw new Http3ConnectException("The HTTP/3 host did not resolve.", new SocketException((int)SocketError.HostNotFound));
        }

        return addresses[0];
    }

    private static async Task<ManagedQuicStream> WritePrefaceAsync(ManagedQuicConnection connection, CancellationToken cancellationToken)
    {
        await WriteStreamTypeAsync(connection, Http3StreamType.Control, SettingsFrame(), cancellationToken).ConfigureAwait(false);
        ManagedQuicStream encoder = await WriteStreamTypeAsync(connection, Http3StreamType.QpackEncoder, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        await WriteStreamTypeAsync(connection, Http3StreamType.QpackDecoder, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        return encoder;
    }

    /// <summary>
    /// Reads the peer's unidirectional streams.
    /// A GOAWAY frame runs <paramref name="onGoAway"/> and that connection is not used for new requests.
    /// Encoder-stream instructions fill the dynamic table, which is capped at <see cref="TableCapacity"/>.
    /// The first insert runs <paramref name="onInsert"/>.
    /// </summary>
    internal static async Task WatchPeerStreamsAsync(
        ManagedQuicConnection connection,
        QpackContext qpack,
        Func<Task> onGoAway,
        Func<Task> onInsert,
        Func<Task> onSettings,
        CancellationToken cancellationToken)
    {
        _ = GuardAsync(WatchInsertsAsync(qpack, onInsert, cancellationToken));
        try
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                ManagedQuicStream stream = await connection.AcceptInboundUnidirectionalStreamAsync(cancellationToken).ConfigureAwait(false);
                ulong? type = await Http3VarInt.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
                if (type == Http3StreamType.Control)
                {
                    _ = GuardAsync(ReadControlAsync(stream, qpack, onGoAway, onSettings, cancellationToken));
                }
                else if (type == Http3StreamType.QpackEncoder)
                {
                    _ = GuardAsync(QpackEncoderStreamReader.ProcessAsync(stream, qpack, cancellationToken));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (QuicException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static async Task WatchInsertsAsync(QpackContext qpack, Func<Task> onInsert, CancellationToken cancellationToken)
    {
        await qpack.AwaitInsertCountAsync(1, cancellationToken).ConfigureAwait(false);
        await onInsert().ConfigureAwait(false);
    }

    private static async Task ReadControlAsync(
        ManagedQuicStream stream,
        QpackContext qpack,
        Func<Task> onGoAway,
        Func<Task> onSettings,
        CancellationToken cancellationToken)
    {
        while (await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false) is Frame frame)
        {
            if (frame.Type == Http3FrameType.Settings)
            {
                Http3Settings settings = Http3Settings.Parse(frame.Payload);
                qpack.MaxTableCapacityFromPeer = settings.QpackMaxTableCapacity;
                qpack.BlockedStreamsFromPeer = settings.QpackBlockedStreams;
                if (settings.QpackMaxTableCapacity == 0)
                {
                    qpack.DisableOutboundTable();
                }

                await onSettings().ConfigureAwait(false);
                continue;
            }

            if (frame.Type == Http3FrameType.GoAway)
            {
                await onGoAway().ConfigureAwait(false);
            }
        }
    }

    private static async Task GuardAsync(Task work)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (QuicException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
        catch (Http3ConnectionException)
        {
        }
    }

    private static ReadOnlyMemory<byte> SettingsFrame()
    {
        Http3Settings settings = new();
        settings.SetQpackMaxTableCapacity(TableCapacity);
        byte[] payload = settings.Serialize();
        byte[] frame = new byte[payload.Length + 16];
        int written = Http3FrameCodec.Write(frame, Http3FrameType.Settings, payload);
        return frame.AsMemory(0, written);
    }

    private static async Task<ManagedQuicStream> WriteStreamTypeAsync(
        ManagedQuicConnection connection,
        ulong streamType,
        ReadOnlyMemory<byte> rest,
        CancellationToken cancellationToken)
    {
        ManagedQuicStream stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken).ConfigureAwait(false);
        byte[] prefix = new byte[8];
        int length = Http3VarInt.Write(prefix, streamType);
        await stream.WriteAsync(prefix.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        if (!rest.IsEmpty)
        {
            await stream.WriteAsync(rest, cancellationToken).ConfigureAwait(false);
        }

        return stream;
    }

    private static async Task WriteRequestAsync(
        ManagedQuicStream stream,
        HttpRequestMessage request,
        Uri uri,
        QpackContext qpack,
        ManagedQuicStream encoder,
        CancellationToken cancellationToken)
    {
        var fields = new List<(string Name, string Value)>
        {
            (":method", request.Method.Method),
            (":scheme", uri.Scheme),
            (":authority", Authority(uri)),
            (":path", uri.PathAndQuery.Length == 0 ? "/" : uri.PathAndQuery),
        };
        AddHeaders(fields, request.Headers);
        if (request.Content is not null)
        {
            AddHeaders(fields, request.Content.Headers);
        }

        byte[] block = await EncodeRequestAsync(fields, qpack, encoder, cancellationToken).ConfigureAwait(false);
        await WriteFrameAsync(stream, Http3FrameType.Headers, block, cancellationToken).ConfigureAwait(false);
        if (request.Content is null)
        {
            return;
        }

        using var buffered = new MemoryStream();
        await request.Content.CopyToAsync(buffered, cancellationToken).ConfigureAwait(false);
        if (buffered.Length == 0)
        {
            return;
        }

        byte[] chunk = new byte[Http3FrameCodec.RelayUnitBytes];
        int offset = 0;
        int remaining = (int)buffered.Length;
        while (remaining > 0)
        {
            int count = Math.Min(chunk.Length, remaining);
            buffered.GetBuffer().AsSpan(offset, count).CopyTo(chunk);
            await WriteFrameAsync(stream, Http3FrameType.Data, chunk.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            offset += count;
            remaining -= count;
        }
    }

    private static async Task<HttpResponseMessage> ReadResponseAsync(
        ManagedQuicStream stream,
        Func<Task> release,
        QpackContext qpack,
        CancellationToken cancellationToken)
    {
        var response = new HttpResponseMessage();
        while (await ReadFrameAsync(stream, cancellationToken).ConfigureAwait(false) is Frame frame)
        {
            if (frame.Type == Http3FrameType.Data)
            {
                throw new HttpRequestException("The HTTP/3 response sent a body before headers.");
            }

            if (frame.Type != Http3FrameType.Headers)
            {
                continue;
            }

            List<(string Name, string Value)> fields = QpackDecoder.Decode(frame.Payload, qpack, cancellationToken);
            response.Content = new StreamContent(new Http3ResponseBody(stream, response, release, qpack));
            foreach ((string name, string value) in fields)
            {
                if (string.Equals(name, ":status", StringComparison.Ordinal))
                {
                    response.StatusCode = (HttpStatusCode)int.Parse(value, CultureInfo.InvariantCulture);
                }
            }

            AddFields(response.Headers, response.Content.Headers, fields);
            return response;
        }

        throw new HttpRequestException("The HTTP/3 response had no headers.");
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

    private static async Task<Frame?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        ulong? type = await Http3VarInt.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (type is null)
        {
            return null;
        }

        ulong? length = await Http3VarInt.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (length is null || length.Value > (ulong)Http3FrameCodec.DefaultMaxPayloadBytes)
        {
            throw new HttpRequestException("The HTTP/3 frame ended early.");
        }

        byte[] payload = new byte[(int)length.Value];
        int read = 0;
        while (read < payload.Length)
        {
            int count = await stream.ReadAsync(payload.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                throw new HttpRequestException("The HTTP/3 frame ended early.");
            }

            read += count;
        }

        return new Frame(type.Value, payload);
    }

    private static Task WriteFrameAsync(Stream stream, ulong type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        byte[] frame = new byte[payload.Length + 16];
        int written = Http3FrameCodec.Write(frame, type, payload.Span);
        return stream.WriteAsync(frame.AsMemory(0, written), cancellationToken).AsTask();
    }

    private static async Task<byte[]> EncodeRequestAsync(
        List<(string Name, string Value)> fields,
        QpackContext qpack,
        ManagedQuicStream encoder,
        CancellationToken cancellationToken)
    {
        if (qpack.OutboundTableDisabled || qpack.MaxTableCapacityFromPeer == 0 || qpack.BlockedStreamsFromPeer == 0)
        {
            return QpackEncoder.Encode(fields);
        }

        await qpack.EncoderStreamWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (qpack.ReferencingStreams >= qpack.BlockedStreamsFromPeer)
            {
                return QpackEncoder.Encode(fields);
            }

            uint capacity = Math.Min(qpack.MaxTableCapacityFromPeer, qpack.LocalMaxTableCapacity);
            if (!qpack.OutboundCapacitySent)
            {
                qpack.OutboundEncoderTable.SetCapacity(capacity);
                await encoder.WriteAsync(QpackEncoder.SetCapacityInstruction(capacity), cancellationToken).ConfigureAwait(false);
                qpack.OutboundCapacitySent = true;
            }

            foreach ((string name, string value) in fields)
            {
                if (QpackStaticTable.FindExact(name, value) >= 0)
                {
                    continue;
                }

                if (qpack.OutboundEncoderTable.TryFind(name, value, out _, out bool exact) && exact)
                {
                    continue;
                }

                if (name.Length + value.Length + 32 > capacity)
                {
                    continue;
                }

                await encoder.WriteAsync(QpackEncoder.InsertLiteralInstruction(name, value), cancellationToken).ConfigureAwait(false);
                qpack.OutboundEncoderTable.Insert(name, value);
            }

            byte[] block = QpackEncoder.Encode(fields, qpack);
            if (block.Length > 0 && block[0] != 0)
            {
                qpack.ReferencingStreams++;
            }

            return block;
        }
        finally
        {
            qpack.EncoderStreamWriteLock.Release();
        }
    }

    private static void AddHeaders(List<(string Name, string Value)> fields, HttpHeaders headers)
    {
        foreach (KeyValuePair<string, IEnumerable<string>> header in headers)
        {
            if (IsConnectionHeader(header.Key))
            {
                continue;
            }

            foreach (string value in header.Value)
            {
                fields.Add((header.Key.ToLowerInvariant(), value));
            }
        }
    }

    private static bool IsConnectionHeader(string name) =>
        name.Equals("Host", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase);

    private readonly struct Frame
    {
        internal Frame(ulong type, byte[] payload)
        {
            Type = type;
            Payload = payload;
        }

        internal ulong Type { get; }

        internal byte[] Payload { get; }
    }

    private sealed class Http3ResponseBody : Stream
    {
        private readonly ManagedQuicStream _stream;
        private readonly HttpResponseMessage _response;
        private readonly Func<Task> _release;
        private readonly QpackContext _qpack;
        private byte[]? _pending;
        private int _offset;
        private int _finished;

        internal Http3ResponseBody(ManagedQuicStream stream, HttpResponseMessage response, Func<Task> release, QpackContext qpack)
        {
            _stream = stream;
            _response = response;
            _release = release;
            _qpack = qpack;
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
            while (true)
            {
                if (_pending is not null && _offset < _pending.Length)
                {
                    int count = Math.Min(buffer.Length, _pending.Length - _offset);
                    _pending.AsSpan(_offset, count).CopyTo(buffer.Span);
                    _offset += count;
                    return count;
                }

                if (_finished != 0)
                {
                    return 0;
                }

                Frame? frame;
                try
                {
                    frame = await ReadFrameAsync(_stream, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (exception is not TaskCanceledException)
                {
                    // A cancelled body read is reported the way the HTTP/1.1 and HTTP/2 arms report it, and the way
                    // HttpClient callers expect: TaskCanceledException. The QUIC stream reports a bare
                    // OperationCanceledException, which it must keep for its own callers.
                    throw new TaskCanceledException("The HTTP/3 body read was cancelled.", exception, cancellationToken);
                }

                if (frame is null)
                {
                    await FinishAsync().ConfigureAwait(false);
                    return 0;
                }

                if (frame.Value.Type == Http3FrameType.Headers)
                {
                    AddFields(_response.TrailingHeaders, null, QpackDecoder.Decode(frame.Value.Payload, _qpack, cancellationToken));
                    continue;
                }

                if (frame.Value.Type == Http3FrameType.Data && frame.Value.Payload.Length > 0)
                {
                    _pending = frame.Value.Payload;
                    _offset = 0;
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                FinishAsync().GetAwaiter().GetResult();
            }

            base.Dispose(disposing);
        }

        private Task FinishAsync()
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0)
            {
                return Task.CompletedTask;
            }

            return _release();
        }
    }
}

/// <summary>An HTTP/3 connect failed before a request byte was written.</summary>
internal sealed class Http3ConnectException : HttpRequestException
{
    internal Http3ConnectException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
