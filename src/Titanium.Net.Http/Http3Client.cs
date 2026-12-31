#pragma warning disable CA1416 // QuicException and QuicStreamType are the BCL names. This client does not start the platform QUIC stack.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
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
using Titanium.Tls;

namespace Titanium.Net.Http;

/// <summary>HTTP/3 requests on managed QUIC connections kept by <see cref="Http3Pool"/>.</summary>
internal static class Http3Client
{
    internal const uint TableCapacity = 4096;

    internal const long MaxDecompressedBytes = 64L * 1024L * 1024L;

    private const int MaxMetadataFrameBytes = 64 * 1024;

    private const int FrameHeaderBytes = 16;

    private const string EarlyFrameEndMessage = "The HTTP/3 frame ended early.";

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

    internal readonly struct Http3Exchange
    {
        internal ManagedQuicConnection Connection { get; init; }

        internal HttpRequestMessage Request { get; init; }

        internal Uri Uri { get; init; }

        internal Func<Task> Release { get; init; }

        internal QpackContext Qpack { get; init; }

        internal ManagedQuicStream Encoder { get; init; }

        internal DecompressionMethods Decompression { get; init; }
    }

    internal static async Task<HttpResponseMessage> ExchangeAsync(Http3Exchange exchange, CancellationToken cancellationToken)
    {
        ManagedQuicConnection connection = exchange.Connection;
        HttpRequestMessage request = exchange.Request;
        Uri uri = exchange.Uri;
        Func<Task> release = exchange.Release;
        QpackContext qpack = exchange.Qpack;
        ManagedQuicStream encoder = exchange.Encoder;
        DecompressionMethods decompression = exchange.Decompression;
        ManagedQuicStream stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteRequestAsync(stream, request, uri, qpack, encoder, decompression, cancellationToken).ConfigureAwait(false);
            HttpResponseMessage response = await ReadResponseAsync(stream, release, qpack, decompression, cancellationToken).ConfigureAwait(false);
            response.RequestMessage = request;
            response.Version = HttpVersion.Version30;
            return response;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static int ActiveBidirectionalStreamsForTest(ManagedQuicConnection connection) =>
        connection.SessionForTest.ActiveBidirectionalStreams;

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
            AlgorithmPolicy = handler.AlgorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly || source.AlgorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly
                ? TlsAlgorithmPolicy.FipsApprovedOnly
                : TlsAlgorithmPolicy.Default,
            FingerprintProfile = handler.FingerprintProfile ?? source.FingerprintProfile,
            ClientAuthenticationOptions = CopySsl(handler, uri.IdnHost),
        };
    }

    private static SslClientAuthenticationOptions CopySsl(TitaniumHttpHandler handler, string host)
    {
        SslClientAuthenticationOptions source = handler.SslOptions;
        string target = string.IsNullOrEmpty(source.TargetHost) ? host : source.TargetHost;
        return TitaniumHttpHandler.CopySslOptions(source, target, handler.AllowTlsResume, new List<SslApplicationProtocol> { H3 });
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
        ManagedQuicStream control = await WriteStreamTypeAsync(connection, Http3StreamType.Control, cancellationToken).ConfigureAwait(false);
        await WriteFrameAsync(control, Http3FrameType.Settings, SettingsPayload(), completeWrites: false, cancellationToken).ConfigureAwait(false);
        ManagedQuicStream encoder = await WriteStreamTypeAsync(connection, Http3StreamType.QpackEncoder, cancellationToken).ConfigureAwait(false);
        await WriteStreamTypeAsync(connection, Http3StreamType.QpackDecoder, cancellationToken).ConfigureAwait(false);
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
            while (!cancellationToken.IsCancellationRequested)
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
                else
                {
                    // The QPACK decoder stream is type 0x03. Leaving any peer unidirectional stream unread fills its flow-control window.
                    _ = GuardAsync(DrainPeerStreamAsync(stream, cancellationToken));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The accept loop ends when the caller cancels.
        }
        catch (QuicException)
        {
            // A reset connection ends the accept loop.
        }
        catch (ObjectDisposedException)
        {
            // Dispose closes the connection under this loop.
        }
        catch (IOException)
        {
            // A broken stream ends the accept loop.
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
        while (await ReadFrameHeaderAsync(stream, cancellationToken).ConfigureAwait(false) is FrameHeader header)
        {
            if (header.Type == Http3FrameType.Settings)
            {
                PooledPayload payload = await ReadPayloadAsync(stream, header.Length, cancellationToken).ConfigureAwait(false);
                try
                {
                    Http3Settings settings = Http3Settings.Parse(payload.Bytes.Span);
                    qpack.MaxTableCapacityFromPeer = settings.QpackMaxTableCapacity;
                    qpack.BlockedStreamsFromPeer = settings.QpackBlockedStreams;
                    if (settings.QpackMaxTableCapacity == 0)
                    {
                        qpack.DisableOutboundTable();
                    }
                }
                finally
                {
                    payload.Return();
                }

                await onSettings().ConfigureAwait(false);
                continue;
            }

            await SkipPayloadAsync(stream, header.Length, cancellationToken).ConfigureAwait(false);
            if (header.Type == Http3FrameType.GoAway)
            {
                await onGoAway().ConfigureAwait(false);
            }
        }
    }

    private static async Task DrainPeerStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) > 0)
            {
                // The payload is discarded. Reading it advances the peer flow-control window.
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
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
            // Background stream work ends when the connection is cancelled.
        }
        catch (QuicException)
        {
            // A reset connection ends this background task.
        }
        catch (ObjectDisposedException)
        {
            // Dispose closes the connection under this task.
        }
        catch (IOException)
        {
            // A broken stream ends this background task.
        }
        catch (Http3ConnectionException)
        {
            // A peer HTTP/3 error ends this background task.
        }
    }

    private static byte[] SettingsPayload()
    {
        Http3Settings settings = new();
        settings.SetQpackMaxTableCapacity(TableCapacity);
        return settings.Serialize();
    }

    private static async Task<ManagedQuicStream> WriteStreamTypeAsync(
        ManagedQuicConnection connection,
        ulong streamType,
        CancellationToken cancellationToken)
    {
        ManagedQuicStream stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken).ConfigureAwait(false);
        byte[] prefix = ArrayPool<byte>.Shared.Rent(8);
        try
        {
            int length = Http3VarInt.Write(prefix, streamType);
            await stream.WriteAsync(prefix.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(prefix);
        }

        return stream;
    }

    private static async Task WriteRequestAsync(
        ManagedQuicStream stream,
        HttpRequestMessage request,
        Uri uri,
        QpackContext qpack,
        ManagedQuicStream encoder,
        DecompressionMethods decompression,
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

        if (decompression != DecompressionMethods.None && !request.Headers.TryGetValues("Accept-Encoding", out _))
        {
            string accept = AcceptEncoding(decompression);
            if (accept.Length > 0)
            {
                fields.Add(("accept-encoding", accept));
            }
        }

        byte[] block = await EncodeRequestAsync(fields, qpack, encoder, cancellationToken).ConfigureAwait(false);

        bool hasBody = request.Content is not null
            && request.Method != HttpMethod.Get
            && request.Method != HttpMethod.Head
            && request.Content.Headers.ContentLength != 0;
        if (!hasBody)
        {
            await WriteFrameAsync(stream, Http3FrameType.Headers, block, completeWrites: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var buffered = new MemoryStream();
        await request.Content!.CopyToAsync(buffered, cancellationToken).ConfigureAwait(false);
        int bodyLength = (int)buffered.Length;
        if (bodyLength == 0)
        {
            await WriteFrameAsync(stream, Http3FrameType.Headers, block, completeWrites: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        byte[] body = buffered.GetBuffer();
        await WriteFrameAsync(stream, Http3FrameType.Headers, block, completeWrites: false, cancellationToken).ConfigureAwait(false);

        int offset = 0;
        int remaining = bodyLength;
        while (remaining > 0)
        {
            int count = Math.Min(Http3FrameCodec.RelayUnitBytes, remaining);
            await WriteFrameAsync(stream, Http3FrameType.Data, body.AsMemory(offset, count), completeWrites: remaining == count, cancellationToken).ConfigureAwait(false);
            offset += count;
            remaining -= count;
        }
    }

    private static async Task<HttpResponseMessage> ReadResponseAsync(
        ManagedQuicStream stream,
        Func<Task> release,
        QpackContext qpack,
        DecompressionMethods decompression,
        CancellationToken cancellationToken)
    {
        var response = new HttpResponseMessage();
        while (await ReadFrameHeaderAsync(stream, cancellationToken).ConfigureAwait(false) is FrameHeader header)
        {
            if (header.Type == Http3FrameType.Data)
            {
                throw new HttpRequestException("The HTTP/3 response sent a body before headers.");
            }

            if (header.Type != Http3FrameType.Headers)
            {
                await SkipPayloadAsync(stream, header.Length, cancellationToken).ConfigureAwait(false);
                continue;
            }

            PooledPayload payload = await ReadPayloadAsync(stream, header.Length, cancellationToken).ConfigureAwait(false);
            List<(string Name, string Value)> fields;
            try
            {
                fields = await QpackDecoder.DecodeAsync(payload.Payload, qpack, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                payload.Return();
            }

            response.StatusCode = (HttpStatusCode)RequireStatus(fields);
            Stream body = new Http3ResponseBody(stream, response, release, qpack);
            body = Decompress(body, fields, decompression);
            response.Content = new StreamContent(body);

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

    private static async ValueTask<FrameHeader?> ReadFrameHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] scratch = ArrayPool<byte>.Shared.Rent(FrameHeaderBytes);
        try
        {
            ulong? type = await Http3VarInt.ReadAsync(stream, scratch, cancellationToken).ConfigureAwait(false);
            if (type is null)
            {
                return null;
            }

            ulong? length = await Http3VarInt.ReadAsync(stream, scratch, cancellationToken).ConfigureAwait(false);
            if (length is null)
            {
                throw new HttpRequestException(EarlyFrameEndMessage);
            }

            return new FrameHeader(type.Value, length.Value);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static async Task<PooledPayload> ReadPayloadAsync(Stream stream, ulong declaredLength, CancellationToken cancellationToken)
    {
        int length = (int)EnsureFrameLength(declaredLength);
        if (length > MaxMetadataFrameBytes)
        {
            throw new HttpRequestException("The HTTP/3 metadata frame is longer than the pooled limit.");
        }

        if (length == 0)
        {
            return new PooledPayload(null, 0);
        }

        byte[] payload = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            int read = 0;
            while (read < length)
            {
                int count = await stream.ReadAsync(payload.AsMemory(read, length - read), cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    throw new HttpRequestException(EarlyFrameEndMessage);
                }

                read += count;
            }

            return new PooledPayload(payload, length);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(payload);
            throw;
        }
    }

    private static async Task SkipPayloadAsync(Stream stream, ulong declaredLength, CancellationToken cancellationToken)
    {
        long remaining = (long)EnsureFrameLength(declaredLength);
        if (remaining == 0)
        {
            return;
        }

        byte[] scratch = ArrayPool<byte>.Shared.Rent((int)Math.Min(remaining, Http3FrameCodec.RelayUnitBytes));
        try
        {
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, scratch.Length);
                int read = await stream.ReadAsync(scratch.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            throw new HttpRequestException(EarlyFrameEndMessage);
                        }

                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static async Task WriteFrameAsync(ManagedQuicStream stream, ulong type, ReadOnlyMemory<byte> payload, bool completeWrites, CancellationToken cancellationToken)
    {
        const int headerCap = FrameHeaderBytes;
        if (payload.Length <= 65536 - headerCap)
        {
            byte[] frame = ArrayPool<byte>.Shared.Rent(headerCap + payload.Length);
            try
            {
                int written = Http3FrameCodec.Write(frame, type, payload.Span);
                await stream.WriteAsync(frame.AsMemory(0, written), completeWrites, cancellationToken).AsTask().ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }

            return;
        }

        byte[] header = ArrayPool<byte>.Shared.Rent(headerCap);
        try
        {
            int written = Http3FrameCodec.WriteHeader(header, type, (ulong)payload.Length);
            await stream.WriteAsync(header.AsMemory(0, written), false, cancellationToken).AsTask().ConfigureAwait(false);
            await stream.WriteAsync(payload, completeWrites, cancellationToken).AsTask().ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }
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

    private static string AcceptEncoding(DecompressionMethods methods)
    {
        string value = string.Empty;
        if ((methods & DecompressionMethods.GZip) != 0)
        {
            value = "gzip";
        }

        if ((methods & DecompressionMethods.Deflate) != 0)
        {
            value = value.Length == 0 ? "deflate" : value + ", deflate";
        }

        if ((methods & DecompressionMethods.Brotli) != 0)
        {
            value = value.Length == 0 ? "br" : value + ", br";
        }

        return value;
    }

    internal static bool TryParseStatus(string value, out int status)
    {
        status = 0;
        if (value.Length != 3
            || value[0] is < '1' or > '5'
            || !char.IsAsciiDigit(value[1])
            || !char.IsAsciiDigit(value[2]))
        {
            return false;
        }

        status = ((value[0] - '0') * 100) + ((value[1] - '0') * 10) + (value[2] - '0');
        return true;
    }

    internal static ulong EnsureFrameLength(ulong? length)
    {
        if (length is null)
        {
            throw new HttpRequestException(EarlyFrameEndMessage);
        }

        if (length.Value > (ulong)Http3FrameCodec.DefaultMaxPayloadBytes)
        {
            throw new HttpRequestException("The HTTP/3 frame is longer than the maximum payload.");
        }

        return length.Value;
    }

    internal static Stream Decompress(Stream body, List<(string Name, string Value)> fields, DecompressionMethods methods, long maxDecompressedBytes = MaxDecompressedBytes)
    {
        if (methods == DecompressionMethods.None)
        {
            return body;
        }

        int last = -1;
        for (int i = 0; i < fields.Count; i++)
        {
            if (fields[i].Name.Equals("content-encoding", StringComparison.OrdinalIgnoreCase))
            {
                last = i;
            }
        }

        if (last < 0)
        {
            return body;
        }

        string raw = fields[last].Value;
        int comma = raw.LastIndexOf(',');
        string encoding = (comma < 0 ? raw : raw[(comma + 1)..]).Trim();
        Stream? decoded = OpenDecoder(body, encoding, methods);
        if (decoded is null)
        {
            return body;
        }

        if (comma < 0)
        {
            fields.RemoveAt(last);
        }
        else
        {
            fields[last] = (fields[last].Name, raw[..comma].Trim());
        }

        for (int i = fields.Count - 1; i >= 0; i--)
        {
            if (fields[i].Name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
            {
                fields.RemoveAt(i);
            }
        }

        return new BoundedDecompressedStream(decoded, maxDecompressedBytes);
    }

    internal static int RequireStatus(List<(string Name, string Value)> fields)
    {
        int? status = null;
        foreach ((string name, string value) in fields)
        {
            if (!string.Equals(name, ":status", StringComparison.Ordinal))
            {
                continue;
            }

            if (status is not null || !TryParseStatus(value, out int code))
            {
                throw new HttpRequestException("The HTTP/3 :status header is not a three-digit status code.");
            }

            status = code;
        }

        if (status is null)
        {
            throw new HttpRequestException("The HTTP/3 response had no :status header.");
        }

        return status.Value;
    }

    private static Stream? OpenDecoder(Stream body, string encoding, DecompressionMethods methods)
    {
        if (encoding.Equals("gzip", StringComparison.OrdinalIgnoreCase) && (methods & DecompressionMethods.GZip) != 0)
        {
            return new GZipStream(body, CompressionMode.Decompress);
        }

        if (encoding.Equals("deflate", StringComparison.OrdinalIgnoreCase) && (methods & DecompressionMethods.Deflate) != 0)
        {
            return new DeflateStream(body, CompressionMode.Decompress);
        }

        if (encoding.Equals("br", StringComparison.OrdinalIgnoreCase) && (methods & DecompressionMethods.Brotli) != 0)
        {
            return new BrotliStream(body, CompressionMode.Decompress);
        }

        return null;
    }

    private static readonly ConcurrentDictionary<string, string> LowerNames = new(StringComparer.Ordinal);

    private static void AddHeaders(List<(string Name, string Value)> fields, HttpHeaders headers)
    {
        foreach (KeyValuePair<string, IEnumerable<string>> header in headers)
        {
            if (IsConnectionHeader(header.Key))
            {
                continue;
            }

            string name = LowerHeaderName(header.Key);
            foreach (string value in header.Value)
            {
                fields.Add((name, value));
            }
        }
    }

    private static string LowerHeaderName(string name)
    {
        if (IsLowerAscii(name))
        {
            return name;
        }

        if (LowerNames.TryGetValue(name, out string? cached))
        {
            return cached;
        }

        string lower = name.ToLowerInvariant();
        if (LowerNames.Count < 256)
        {
            LowerNames.TryAdd(name, lower);
        }

        return lower;
    }

    private static bool IsLowerAscii(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c > 127 || (c is >= 'A' and <= 'Z'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsConnectionHeader(string name) =>
        name.Equals("Host", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase);

    private readonly struct FrameHeader
    {
        internal FrameHeader(ulong type, ulong length)
        {
            Type = type;
            Length = length;
        }

        internal ulong Type { get; }

        internal ulong Length { get; }
    }

    private struct PooledPayload
    {
        private byte[]? _buffer;

        internal PooledPayload(byte[]? buffer, int length)
        {
            _buffer = buffer;
            Length = length;
        }

        internal int Length { get; }

        internal ReadOnlyMemory<byte> Bytes => _buffer is null ? ReadOnlyMemory<byte>.Empty : _buffer.AsMemory(0, Length);

        internal ReadOnlyMemory<byte> Payload => Bytes;

        internal void Return()
        {
            byte[]? buffer = _buffer;
            _buffer = null;
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private sealed class Http3ResponseBody : Stream
    {
        private readonly ManagedQuicStream _stream;
        private readonly HttpResponseMessage _response;
        private readonly Func<Task> _release;
        private readonly QpackContext _qpack;
        private long _dataRemaining;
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

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_dataRemaining > 0)
            {
                return ReadDataAsync(buffer, cancellationToken);
            }

            if (_finished != 0)
            {
                return new ValueTask<int>(0);
            }

            return ReadFramesAsync(buffer, cancellationToken);
        }

        private ValueTask<int> ReadDataAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (buffer.IsEmpty)
            {
                return new ValueTask<int>(0);
            }

            int count = (int)Math.Min(buffer.Length, _dataRemaining);
            ValueTask<int> pending = _stream.ReadCore(buffer, count, cancellationToken);
            if (pending.IsCompletedSuccessfully)
            {
                int read = pending.Result;
                if (read == 0)
                {
                    return ValueTask.FromException<int>(new HttpRequestException(EarlyFrameEndMessage));
                }

                _dataRemaining -= read;
                return new ValueTask<int>(read);
            }

            return FinishDataReadAsync(pending, cancellationToken);
        }

        private async ValueTask<int> FinishDataReadAsync(ValueTask<int> pending, CancellationToken cancellationToken)
        {
            try
            {
                int read = await pending.ConfigureAwait(false);
                if (read == 0)
                {
                    throw new HttpRequestException(EarlyFrameEndMessage);
                }

                _dataRemaining -= read;
                return read;
            }
            catch (OperationCanceledException exception) when (exception is not TaskCanceledException)
            {
                throw new TaskCanceledException("The HTTP/3 body read was cancelled.", exception, cancellationToken);
            }
        }

        private async ValueTask<int> ReadFramesAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    if (_finished != 0)
                    {
                        return 0;
                    }

                    FrameHeader? header = await ReadFrameHeaderAsync(_stream, cancellationToken).ConfigureAwait(false);
                    if (header is null)
                    {
                        await FinishAsync().ConfigureAwait(false);
                        return 0;
                    }

                    if (header.Value.Type == Http3FrameType.Headers)
                    {
                        PooledPayload payload = await ReadPayloadAsync(_stream, header.Value.Length, cancellationToken).ConfigureAwait(false);
                        try
                        {
                            AddFields(
                                _response.TrailingHeaders,
                                null,
                                await QpackDecoder.DecodeAsync(payload.Bytes, _qpack, cancellationToken).ConfigureAwait(false));
                        }
                        finally
                        {
                            payload.Return();
                        }

                        continue;
                    }

                    if (header.Value.Type == Http3FrameType.Data)
                    {
                        _dataRemaining = (long)EnsureFrameLength(header.Value.Length);
                        if (_dataRemaining == 0)
                        {
                            continue;
                        }

                        return await ReadDataAsync(buffer, cancellationToken).ConfigureAwait(false);
                    }

                    await SkipPayloadAsync(_stream, header.Value.Length, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException exception) when (exception is not TaskCanceledException)
            {
                // A cancelled body read is reported the way the HTTP/1.1 and HTTP/2 arms report it, and the way
                // HttpClient callers expect: TaskCanceledException. The QUIC stream reports a bare
                // OperationCanceledException, which it must keep for its own callers.
                throw new TaskCanceledException("The HTTP/3 body read was cancelled.", exception, cancellationToken);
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

            _stream.Dispose();
            return _release();
        }
    }

    private sealed class BoundedDecompressedStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        private long _total;

        internal BoundedDecompressedStream(Stream inner, long limit)
        {
            _inner = inner;
            _limit = limit;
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

        public override int Read(byte[] buffer, int offset, int count) => Account(_inner.Read(buffer, offset, count));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return Account(read);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private int Account(int count)
        {
            if (count <= 0)
            {
                return count;
            }

            if (_total + count > _limit)
            {
                throw new HttpRequestException("The decompressed HTTP/3 response exceeds the limit.");
            }

            _total += count;
            return count;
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
