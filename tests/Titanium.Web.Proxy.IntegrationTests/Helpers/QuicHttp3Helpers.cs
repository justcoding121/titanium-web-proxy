#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.TestKit;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.IntegrationTests.Helpers;

/// <summary>
///     Minimal HTTP/3 origin over <see cref="QuicListener" /> for end-to-end proxy tests.
/// </summary>
internal static class QuicHttp3Helpers
{
    internal static void RequireQuic() => QuicTestHelper.RequireQuic();
}

internal sealed class QuicHttp3OriginServer : IAsyncDisposable
{
    private readonly X509Certificate2 certificate;
    private readonly QuicListener v6Listener;
    private readonly QuicListener v4Listener;
    private readonly CancellationTokenSource cts = new();
    private Func<QuicHttp3Request, Task<QuicHttp3Response>> handler =
        _ => Task.FromResult(new QuicHttp3Response(200, "ok"));
    private int acceptedConnectionCount;

    /// <param name="certificate">Server certificate.</param>
    /// <param name="port">
    ///     UDP port to bind on both loopback families, or 0 to pick a free one. A fixed port lets a test put a TCP
    ///     origin on the same number, as a real origin that advertises HTTP/3 via Alt-Svc does.
    /// </param>
    public QuicHttp3OriginServer(X509Certificate2 certificate, int port = 0)
    {
        QuicHttp3Helpers.RequireQuic();
        this.certificate = certificate;
        // HttpClient / the proxy resolve "localhost" to ::1 first, while QuicHttp3Client connects
        // to 127.0.0.1. Both families, same port, no wildcard. MsQuic still opens per-processor
        // UDP sockets that Windows reports as 0.0.0.0 and ::, and the firewall asks once per
        // executable path. Binding loopback does not avoid that prompt.
        var maxAttempts = port == 0 ? 20 : 1;
        QuicListener? boundV6 = null;
        QuicListener? boundV4 = null;
        for (var attempt = 1; ; attempt++)
        {
            QuicListener? v6 = null;
            try
            {
                v6 = Listen(new IPEndPoint(IPAddress.IPv6Loopback, port));
                var boundPort = v6.LocalEndPoint.Port;
                boundV4 = Listen(new IPEndPoint(IPAddress.Loopback, boundPort));
                boundV6 = v6;
                break;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsRetryableBindFailure(ex))
            {
                v6?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                boundV4?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                boundV4 = null;
            }
            catch
            {
                v6?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                boundV4?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw;
            }
        }

        v6Listener = boundV6 ?? throw new InvalidOperationException("QUIC origin failed to bind ::1.");
        v4Listener = boundV4 ?? throw new InvalidOperationException("QUIC origin failed to bind 127.0.0.1.");
        _ = AcceptLoopAsync(v6Listener);
        _ = AcceptLoopAsync(v4Listener);
    }

    public int Port => v6Listener.LocalEndPoint.Port;

    /// <summary>Local endpoints of the ::1 and 127.0.0.1 listeners, in that order.</summary>
    public IReadOnlyList<IPEndPoint> LocalEndPoints =>
        new[] { v6Listener.LocalEndPoint, v4Listener.LocalEndPoint };

    private QuicListener Listen(IPEndPoint endPoint)
    {
        QuicListenPolicy.EnsureAllowed();

        var options = new QuicListenerOptions
        {
            ListenEndPoint = endPoint,
            ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 },
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultStreamErrorCode = (long)Http3ErrorCode.RequestCancelled,
                DefaultCloseErrorCode = (long)Http3ErrorCode.NoError,
                IdleTimeout = TimeSpan.FromSeconds(30),
                MaxInboundBidirectionalStreams = 100,
                MaxInboundUnidirectionalStreams = 3,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 }
                }
            })
        };

        return QuicListener.ListenAsync(options).AsTask().GetAwaiter().GetResult();
    }

    internal static bool IsRetryableBindFailure(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is SocketException se &&
                (se.SocketErrorCode == SocketError.AddressAlreadyInUse
                 || se.SocketErrorCode == SocketError.AccessDenied
                 || se.NativeErrorCode is 10048 or 98 or 10013 or 13))
            {
                return true;
            }
        }

        return false;
    }

    public int AcceptedConnectionCount => Volatile.Read(ref acceptedConnectionCount);

    /// <summary>
    ///     When true, the origin SETTINGS frame includes <c>SETTINGS_ENABLE_CONNECT_PROTOCOL=1</c>.
    /// </summary>
    public bool AdvertiseEnableConnectProtocol { get; set; }

    /// <summary>Number of extended CONNECT streams accepted (CONNECT with <c>:protocol</c>).</summary>
    public int ExtendedConnectAcceptCount => Volatile.Read(ref extendedConnectAcceptCount);

    private int extendedConnectAcceptCount;

    /// <summary>
    ///     Optional handler for extended CONNECT. When null and connect protocol is advertised, the
    ///     origin responds with 200 and echoes DATA frames.
    /// </summary>
    public Func<QuicHttp3ExtendedConnectContext, Task>? ExtendedConnectHandler { get; set; }

    public void HandleRequest(Func<QuicHttp3Request, Task<QuicHttp3Response>> requestHandler)
        => handler = requestHandler;

    private async Task AcceptLoopAsync(QuicListener quicListener)
    {
        while (!cts.IsCancellationRequested)
        {
            QuicConnection connection;
            try
            {
                connection = await quicListener.AcceptConnectionAsync(cts.Token);
            }
            catch
            {
                return;
            }

            Interlocked.Increment(ref acceptedConnectionCount);
            _ = Task.Run(() => HandleConnectionAsync(connection));
        }
    }

    private async Task HandleConnectionAsync(QuicConnection connection)
    {
        await using (connection)
        {
            try
            {
                // Server control stream + SETTINGS (required before serving requests).
                await using var control = await connection.OpenOutboundStreamAsync(
                    QuicStreamType.Unidirectional, cts.Token);
                await control.WriteAsync(new byte[] { (byte)Http3StreamType.Control }, cts.Token);
                var settings = new Http3Settings();
                settings.SetQpackMaxTableCapacity(0);
                settings.SetQpackBlockedStreams(0);
                if (AdvertiseEnableConnectProtocol)
                    settings.SetEnableConnectProtocol(true);
                await Http3Frame.WriteAsync(control, Http3FrameType.Settings, settings.Serialize(), cts.Token);
                await control.FlushAsync(cts.Token);

                while (!cts.IsCancellationRequested)
                {
                    var stream = await connection.AcceptInboundStreamAsync(cts.Token);
                    if (stream.Type == QuicStreamType.Unidirectional)
                    {
                        _ = Task.Run(async () =>
                        {
                            await using (stream)
                            {
                                // Drain client control / QPACK streams; protocol requires SETTINGS first
                                // on the client control stream, but this origin does not depend on it.
                                var buf = new byte[4096];
                                while (await stream.ReadAsync(buf, cts.Token) > 0) { }
                            }
                        });
                        continue;
                    }

                    _ = Task.Run(() => HandleRequestStreamAsync(stream));
                }
            }
            catch (OperationCanceledException) { }
            catch (QuicException) { }
        }
    }

    private async Task HandleRequestStreamAsync(QuicStream stream)
    {
        await using (stream)
        {
            try
            {
                var headersFrame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cts.Token);
                if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
                    return;

                var decoded = QpackDecoder.Decode(headersFrame.Payload.Span);
                string method = "GET", path = "/", authority = "localhost", protocol = "";
                foreach (var (name, value) in decoded)
                {
                    switch (name)
                    {
                        case ":method": method = value; break;
                        case ":path": path = value; break;
                        case ":authority": authority = value; break;
                        case ":protocol": protocol = value; break;
                    }
                }

                if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(protocol))
                {
                    Interlocked.Increment(ref extendedConnectAcceptCount);
                    await HandleExtendedConnectStreamAsync(stream, protocol);
                    return;
                }

                var body = new List<byte>();
                var dataFrameCount = 0;
                while (true)
                {
                    var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, cts.Token);
                    if (frame is null) break;
                    if (frame.Type == Http3FrameType.Data)
                    {
                        dataFrameCount++;
                        body.AddRange(frame.Payload.ToArray());
                    }
                    else if (frame.Type == Http3FrameType.Headers)
                        break;
                }

                var response = await handler(new QuicHttp3Request(method, path, authority, body.ToArray(),
                    dataFrameCount));
                var headerList = new List<(string, string)>
                {
                    (":status", response.StatusCode.ToString()),
                    ("content-type", response.ContentType ?? "text/plain")
                };
                if (response.ExtraHeaders != null)
                    headerList.AddRange(response.ExtraHeaders);
                var responseHeaders = QpackEncoder.Encode(headerList);
                await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, responseHeaders, cts.Token);
                if (response.Body is { Length: > 0 })
                {
                    // Optional multi-frame emit for streaming-hook tests; default remains one DATA frame.
                    var frameSize = response.DataFrameSize ?? 0;
                    var chunkSize = frameSize > 0 && frameSize < response.Body.Length
                        ? frameSize
                        : response.Body.Length;
                    for (var offset = 0; offset < response.Body.Length; offset += chunkSize)
                    {
                        var len = Math.Min(chunkSize, response.Body.Length - offset);
                        await Http3Frame.WriteAsync(stream, Http3FrameType.Data,
                            response.Body.AsMemory(offset, len), cts.Token);
                    }
                }

                if (response.TrailerHeaders is { Count: > 0 })
                {
                    await Http3Frame.WriteAsync(stream, Http3FrameType.Headers,
                        QpackEncoder.Encode(response.TrailerHeaders), cts.Token);
                }

                stream.CompleteWrites();
            }
            catch (OperationCanceledException) { }
            catch (QuicException) { }
            catch (Http3ConnectionException) { }
            catch (Http3StreamException) { }
        }
    }

    private async Task HandleExtendedConnectStreamAsync(QuicStream stream, string protocol)
    {
        if (ExtendedConnectHandler != null)
        {
            await ExtendedConnectHandler(new QuicHttp3ExtendedConnectContext(stream, protocol));
            return;
        }

        var responseHeaders = QpackEncoder.Encode(new[]
        {
            (":status", "200")
        });
        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, responseHeaders, cts.Token);

        while (!cts.IsCancellationRequested)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, cts.Token);
            if (frame is null) break;
            try
            {
                if (frame.Type == Http3FrameType.Data && !frame.Payload.IsEmpty)
                    await Http3Frame.WriteAsync(stream, Http3FrameType.Data, frame.Payload, cts.Token);
            }
            finally
            {
                frame.ReturnPayload();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try
        {
            await v6Listener.DisposeAsync();
        }
        finally
        {
            await v4Listener.DisposeAsync();
        }

        cts.Dispose();
        certificate.Dispose();
    }
}

/// <summary>
///     Minimal HTTP/3 client over <see cref="QuicConnection" /> for transparent-proxy tests.
/// </summary>
internal sealed class QuicHttp3Client : IAsyncDisposable
{
    private readonly QuicConnection connection;
    private bool controlOpened;
    private readonly TaskCompletionSource peerSettingsReceived =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Peer SETTINGS parameters keyed by identifier (from the server control stream).</summary>
    public Dictionary<ulong, ulong> PeerSettings { get; } = new();

    private QuicHttp3Client(QuicConnection connection) => this.connection = connection;

    /// <summary>Waits until the peer's SETTINGS frame has been parsed from the control stream.</summary>
    public Task WaitForPeerSettingsAsync(CancellationToken cancellationToken = default) =>
        peerSettingsReceived.Task.WaitAsync(cancellationToken);

    public static async Task<QuicHttp3Client> ConnectAsync(
        IPEndPoint remoteEndPoint,
        string sniHost,
        RemoteCertificateValidationCallback? validationCallback = null,
        CancellationToken cancellationToken = default,
        QuicReceiveWindowSizes? receiveWindowSizes = null)
    {
        var options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = remoteEndPoint,
            DefaultStreamErrorCode = (long)Http3ErrorCode.RequestCancelled,
            DefaultCloseErrorCode = (long)Http3ErrorCode.NoError,
            MaxInboundBidirectionalStreams = 0,
            MaxInboundUnidirectionalStreams = 3,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 },
                TargetHost = sniHost,
                RemoteCertificateValidationCallback = validationCallback
                    ?? ((_, cert, _, errors) =>
                        cert != null && TestCertificateAuthority.Validate(cert, errors))
            }
        };
        if (receiveWindowSizes != null)
        {
            options.InitialReceiveWindowSizes = receiveWindowSizes;
        }

        var connection = await QuicConnection.ConnectAsync(options, cancellationToken);
        var client = new QuicHttp3Client(connection);
        client.StartAcceptingPeerStreams();
        await client.OpenControlStreamAsync(cancellationToken);
        return client;
    }

    private QuicStream? controlStream;
    private readonly CancellationTokenSource lifetimeCts = new();

    private void StartAcceptingPeerStreams()
    {
        // Drain proxy→client control / QPACK uni streams so MsQuic flow control does not stall.
        _ = Task.Run(async () =>
        {
            try
            {
                while (!lifetimeCts.IsCancellationRequested)
                {
                    var stream = await connection.AcceptInboundStreamAsync(lifetimeCts.Token);
                    _ = Task.Run(() => HandleInboundUniStreamAsync(stream));
                }
            }
            catch
            {
                // Connection closed.
            }
        });
    }

    private async Task HandleInboundUniStreamAsync(QuicStream stream)
    {
        await using (stream)
        {
            try
            {
                var typeBuf = new byte[1];
                var read = await stream.ReadAsync(typeBuf, lifetimeCts.Token);
                if (read == 0) return;

                if (typeBuf[0] == (byte)Http3StreamType.Control)
                {
                    while (!lifetimeCts.IsCancellationRequested)
                    {
                        var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024,
                            lifetimeCts.Token);
                        if (frame is null) break;
                        if (frame.Type == Http3FrameType.Settings)
                        {
                            var parsed = Http3Settings.Parse(frame.Payload.Span);
                            frame.ReturnPayload();
                            lock (PeerSettings)
                            {
                                PeerSettings.Clear();
                                foreach (var (id, value) in parsed.Parameters)
                                    PeerSettings[id] = value;
                            }

                            peerSettingsReceived.TrySetResult();
                        }
                        else
                        {
                            frame.ReturnPayload();
                        }
                    }

                    return;
                }

                var buf = new byte[4096];
                while (await stream.ReadAsync(buf, lifetimeCts.Token) > 0) { }
            }
            catch
            {
                // Connection closed.
            }
        }
    }

    private async Task OpenControlStreamAsync(CancellationToken cancellationToken)
    {
        if (controlOpened) return;
        controlStream = await connection.OpenOutboundStreamAsync(
            QuicStreamType.Unidirectional, cancellationToken);
        await controlStream.WriteAsync(new byte[] { (byte)Http3StreamType.Control }, cancellationToken);
        var settings = new Http3Settings();
        settings.SetQpackMaxTableCapacity(0);
        settings.SetQpackBlockedStreams(0);
        await Http3Frame.WriteAsync(controlStream, Http3FrameType.Settings, settings.Serialize(), cancellationToken);
        controlOpened = true;
    }

    public async Task<QuicHttp3Response> SendAsync(
        string method,
        string authority,
        string path,
        byte[]? body = null,
        int? requestDataFrameSize = null,
        IReadOnlyList<(string Name, string Value)>? extraRequestHeaders = null,
        CancellationToken cancellationToken = default)
    {
        await using var stream = await connection.OpenOutboundStreamAsync(
            QuicStreamType.Bidirectional, cancellationToken);

        var headers = new List<(string, string)>
        {
            (":method", method),
            (":scheme", "https"),
            (":authority", authority),
            (":path", path)
        };
        if (body is { Length: > 0 })
            headers.Add(("content-length", body.Length.ToString()));
        if (extraRequestHeaders != null)
            headers.AddRange(extraRequestHeaders);

        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), cancellationToken);
        if (body is { Length: > 0 })
        {
            var frameSize = requestDataFrameSize ?? 0;
            var chunkSize = frameSize > 0 && frameSize < body.Length
                ? frameSize
                : body.Length;
            try
            {
                for (var offset = 0; offset < body.Length; offset += chunkSize)
                {
                    var len = Math.Min(chunkSize, body.Length - offset);
                    await Http3Frame.WriteAsync(stream, Http3FrameType.Data, body.AsMemory(offset, len),
                        cancellationToken);
                }

                stream.CompleteWrites();
            }
            catch (QuicException)
            {
                // Proxy may abort an unread request body after a synthetic BeforeRequest response
                // (H3_REQUEST_CANCELLED). The response may already be readable on this stream.
            }
        }
        else
        {
            stream.CompleteWrites();
        }

        var headersFrame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cancellationToken);
        if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
            throw new InvalidOperationException("Expected response HEADERS frame.");

        var decoded = QpackDecoder.Decode(headersFrame.Payload.Span);
        var status = 0;
        var extraHeaders = new List<(string Name, string Value)>();
        foreach (var (name, value) in decoded)
        {
            if (name == ":status" && int.TryParse(value, out var code))
                status = code;
            else if (name != ":status")
                extraHeaders.Add((name, value));
        }

        var responseBody = new List<byte>();
        var responseDataFrames = 0;
        var trailingHeaders = new List<(string Name, string Value)>();
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, cancellationToken);
            if (frame is null) break;
            if (frame.Type == Http3FrameType.Data)
            {
                responseDataFrames++;
                responseBody.AddRange(frame.Payload.ToArray());
            }
            else if (frame.Type == Http3FrameType.Headers)
            {
                foreach (var (name, value) in QpackDecoder.Decode(frame.Payload.Span))
                {
                    if (!name.StartsWith(':'))
                        trailingHeaders.Add((name, value));
                }

                frame.ReturnPayload();
                break;
            }
        }

        return new QuicHttp3Response(status, Encoding.UTF8.GetString(responseBody.ToArray()),
            responseBody.ToArray(), extraHeaders: extraHeaders, trailerHeaders: trailingHeaders,
            dataFrameCount: responseDataFrames);
    }

    /// <summary>
    /// POST without a content-length. Writes <paramref name="pauseAfter"/> bytes, reads the response,
    /// then writes the rest. A proxy that buffers the whole body never produces the response.
    /// </summary>
    public async Task<QuicHttp3Response> SendEarlyPostAsync(
        string authority,
        string path,
        byte[] body,
        int pauseAfter,
        CancellationToken cancellationToken = default)
    {
        await using var stream = await connection.OpenOutboundStreamAsync(
            QuicStreamType.Bidirectional, cancellationToken);
        var headers = new List<(string, string)>
        {
            (":method", "POST"),
            (":scheme", "https"),
            (":authority", authority),
            (":path", path),
        };
        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), cancellationToken);
        var first = Math.Min(pauseAfter, body.Length);
        if (first > 0)
            await Http3Frame.WriteAsync(stream, Http3FrameType.Data, body.AsMemory(0, first), cancellationToken);

        var headersFrame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cancellationToken);
        if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
            throw new InvalidOperationException("Expected an early response HEADERS frame.");

        for (var offset = first; offset < body.Length; offset += 8192)
        {
            var len = Math.Min(8192, body.Length - offset);
            await Http3Frame.WriteAsync(stream, Http3FrameType.Data, body.AsMemory(offset, len), cancellationToken);
        }

        stream.CompleteWrites();
        var decoded = QpackDecoder.Decode(headersFrame.Payload.Span);
        var status = 0;
        var extraHeaders = new List<(string Name, string Value)>();
        foreach (var (name, value) in decoded)
        {
            if (name == ":status" && int.TryParse(value, out var code))
                status = code;
            else if (name != ":status")
                extraHeaders.Add((name, value));
        }

        var responseBody = new List<byte>();
        var responseDataFrames = 0;
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, cancellationToken);
            if (frame is null)
                break;
            if (frame.Type == Http3FrameType.Data)
            {
                responseDataFrames++;
                responseBody.AddRange(frame.Payload.ToArray());
            }
            else if (frame.Type == Http3FrameType.Headers)
            {
                frame.ReturnPayload();
                break;
            }
        }

        return new QuicHttp3Response(status, Encoding.UTF8.GetString(responseBody.ToArray()),
            responseBody.ToArray(), extraHeaders: extraHeaders, dataFrameCount: responseDataFrames);
    }

    /// <summary>
    ///     POST with an explicit <c>content-length</c>. Writes <paramref name="pauseAfter" /> bytes, then
    ///     waits for the response HEADERS <em>before</em> sending the rest of the body, and only then
    ///     finishes the upload. A bridge that drains the request before it reads the response can never
    ///     produce headers here: it stalls until the write timeout, so the exchange proves duplex.
    /// </summary>
    public async Task<QuicHttp3Response> SendContentLengthEarlyPostAsync(
        string authority,
        string path,
        byte[] body,
        int pauseAfter,
        CancellationToken cancellationToken = default)
    {
        await using var stream = await connection.OpenOutboundStreamAsync(
            QuicStreamType.Bidirectional, cancellationToken);
        var headers = new List<(string, string)>
        {
            (":method", "POST"),
            (":scheme", "https"),
            (":authority", authority),
            (":path", path),
            ("content-length", body.Length.ToString()),
        };
        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), cancellationToken);
        var first = Math.Min(pauseAfter, body.Length);
        if (first > 0)
            await Http3Frame.WriteAsync(stream, Http3FrameType.Data, body.AsMemory(0, first), cancellationToken);

        var headersFrame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cancellationToken);
        if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
            throw new InvalidOperationException("Expected an early response HEADERS frame.");

        for (var offset = first; offset < body.Length; offset += 8192)
        {
            var len = Math.Min(8192, body.Length - offset);
            await Http3Frame.WriteAsync(stream, Http3FrameType.Data, body.AsMemory(offset, len), cancellationToken);
        }

        stream.CompleteWrites();
        var decoded = QpackDecoder.Decode(headersFrame.Payload.Span);
        headersFrame.ReturnPayload();
        var status = 0;
        var extraHeaders = new List<(string, string)>();
        foreach (var (name, value) in decoded)
        {
            if (name == ":status" && int.TryParse(value, out var code))
                status = code;
            else if (name != ":status")
                extraHeaders.Add((name, value));
        }

        var responseBody = new List<byte>();
        var responseDataFrames = 0;
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, cancellationToken);
            if (frame is null)
                break;
            if (frame.Type == Http3FrameType.Data)
            {
                responseDataFrames++;
                responseBody.AddRange(frame.Payload.ToArray());
            }
            else if (frame.Type == Http3FrameType.Headers)
            {
                frame.ReturnPayload();
                break;
            }
        }

        return new QuicHttp3Response(status, Encoding.UTF8.GetString(responseBody.ToArray()),
            responseBody.ToArray(), extraHeaders: extraHeaders, dataFrameCount: responseDataFrames);
    }

    /// <summary>Sends a raw QPACK field section on a new request stream (negative decode tests).</summary>
    public async Task<int?> SendRawRequestHeadersAsync(
        byte[] qpackPayload, CancellationToken cancellationToken = default)
    {
        await using var stream = await connection.OpenOutboundStreamAsync(
            QuicStreamType.Bidirectional, cancellationToken);
        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, qpackPayload, cancellationToken);
        stream.CompleteWrites();

        try
        {
            var headersFrame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cancellationToken);
            if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
                return null;

            var decoded = QpackDecoder.Decode(headersFrame.Payload.Span);
            headersFrame.ReturnPayload();
            foreach (var (name, value) in decoded)
            {
                if (name == ":status" && int.TryParse(value, out var code))
                    return code;
            }

            return null;
        }
        catch (QuicException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Sends an arbitrary QPACK request field section (caller controls pseudo-header order and duplicates).
    ///     Returns the response <c>:status</c> when present, or <c>null</c> when the stream is reset early.
    /// </summary>
    public async Task<int?> TrySendFieldSectionAsync(
        IReadOnlyList<(string Name, string Value)> fields,
        CancellationToken cancellationToken = default)
    {
        await using var stream = await connection.OpenOutboundStreamAsync(
            QuicStreamType.Bidirectional, cancellationToken);

        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(fields), cancellationToken);
        stream.CompleteWrites();

        try
        {
            var headersFrame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cancellationToken);
            if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
                return null;

            var decoded = QpackDecoder.Decode(headersFrame.Payload.Span);
            headersFrame.ReturnPayload();
            foreach (var (name, value) in decoded)
            {
                if (name == ":status" && int.TryParse(value, out var code))
                    return code;
            }

            return null;
        }
        catch (QuicException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Opens an RFC 9220 extended CONNECT stream and returns a handle for tunnel DATA relay.
    /// </summary>
    public async Task<H3Tunnel> OpenExtendedConnectAsync(
        string authority,
        string path,
        string protocol,
        IReadOnlyList<(string Name, string Value)>? extraHeaders = null,
        string scheme = "https",
        CancellationToken cancellationToken = default)
    {
        var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);

        var headers = new List<(string, string)>
        {
            (":method", "CONNECT"),
            (":protocol", protocol),
            (":scheme", scheme),
            (":authority", authority),
            (":path", path)
        };
        if (extraHeaders != null)
            headers.AddRange(extraHeaders);

        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), cancellationToken);
        // Do not CompleteWrites here: RFC 9220 tunnels send WebSocket DATA on this stream after the
        // response HEADERS. Callers use H3Tunnel.Finish() when the client is done writing.

        var headersFrame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cancellationToken);
        if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
        {
            await stream.DisposeAsync();
            throw new InvalidOperationException("Expected response HEADERS frame for extended CONNECT.");
        }

        var decoded = QpackDecoder.Decode(headersFrame.Payload.Span);
        headersFrame.ReturnPayload();
        var status = 0;
        foreach (var (name, value) in decoded)
        {
            if (name == ":status" && int.TryParse(value, out var code))
                status = code;
        }

        return new H3Tunnel(stream, status, decoded);
    }

    /// <summary>
    ///     Opens a classic HTTP/3 CONNECT (no <c>:protocol</c>) and leaves the request stream open
    ///     so the caller can exchange tunnel bytes as HTTP/3 DATA frames.
    /// </summary>
    public async Task<H3Tunnel> OpenClassicConnectAsync(
        string authority,
        IReadOnlyList<(string Name, string Value)>? extraHeaders = null,
        CancellationToken cancellationToken = default)
    {
        var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
        var headers = new List<(string, string)>
        {
            (":method", "CONNECT"),
            (":authority", authority)
        };
        if (extraHeaders != null)
            headers.AddRange(extraHeaders);

        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), cancellationToken);

        var headersFrame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cancellationToken);
        if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
        {
            await stream.DisposeAsync();
            throw new InvalidOperationException("Expected response HEADERS frame for CONNECT.");
        }

        var decoded = QpackDecoder.Decode(headersFrame.Payload.Span);
        headersFrame.ReturnPayload();
        var status = 0;
        foreach (var (name, value) in decoded)
        {
            if (name == ":status" && int.TryParse(value, out var code))
                status = code;
        }

        return new H3Tunnel(stream, status, decoded);
    }

    /// <summary>Opens a bidirectional HTTP/3 request stream so a test can write frames itself.</summary>
    public Task<QuicStream> OpenBidirectionalStreamAsync(CancellationToken cancellationToken = default) =>
        connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken).AsTask();

    /// <summary>Opens a GET stream and finishes the request writes without reading the response.</summary>
    public async Task<QuicStream> StartGetAsync(
        string authority,
        string path,
        CancellationToken cancellationToken = default)
    {
        var stream = await connection.OpenOutboundStreamAsync(
            QuicStreamType.Bidirectional, cancellationToken);
        var headers = new List<(string, string)>
        {
            (":method", "GET"),
            (":scheme", "https"),
            (":authority", authority),
            (":path", path)
        };
        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), cancellationToken);
        stream.CompleteWrites();
        return stream;
    }

    public static async Task<int> ReadStatusAsync(QuicStream stream, CancellationToken cancellationToken = default)
    {
        var headersFrame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cancellationToken);
        if (headersFrame is null || headersFrame.Type != Http3FrameType.Headers)
            throw new InvalidOperationException("Expected response HEADERS frame.");

        var status = 0;
        foreach (var (name, value) in QpackDecoder.Decode(headersFrame.Payload.Span))
        {
            if (name == ":status" && int.TryParse(value, out var code))
                status = code;
        }

        headersFrame.ReturnPayload();
        return status;
    }

    public static async Task<byte[]?> ReadNextDataAsync(QuicStream stream, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, cancellationToken);
            if (frame is null)
                return null;
            if (frame.Type == Http3FrameType.Data)
            {
                var bytes = frame.Payload.ToArray();
                frame.ReturnPayload();
                return bytes;
            }

            frame.ReturnPayload();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lifetimeCts.Cancel();
        if (controlStream != null)
            await controlStream.DisposeAsync();
        await connection.DisposeAsync();
        lifetimeCts.Dispose();
    }
}

/// <summary>Handle for an open HTTP/3 extended CONNECT bidirectional stream.</summary>
internal sealed class H3Tunnel : IAsyncDisposable
{
    private readonly QuicStream stream;

    internal H3Tunnel(
        QuicStream stream,
        int status,
        IReadOnlyList<(string Name, string Value)>? headers = null)
    {
        this.stream = stream;
        Status = status;
        Headers = headers ?? Array.Empty<(string Name, string Value)>();
    }

    public int Status { get; }

    public IReadOnlyList<(string Name, string Value)> Headers { get; }

    public async Task SendAsync(byte[] payload, CancellationToken cancellationToken = default)
    {
        if (payload.Length > 0)
            await Http3Frame.WriteAsync(stream, Http3FrameType.Data, payload, cancellationToken);
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, cancellationToken);
            if (frame is null) return Array.Empty<byte>();
            if (frame.Type == Http3FrameType.Data)
            {
                var bytes = frame.Payload.ToArray();
                frame.ReturnPayload();
                return bytes;
            }

            frame.ReturnPayload();
            if (frame.Type == Http3FrameType.Headers)
                return Array.Empty<byte>();
        }
    }

    public void Finish() => stream.CompleteWrites();

    /// <summary>
    ///     Tunnel payload as a byte stream. Each write is one HTTP/3 DATA frame (RFC 9114 §4.4).
    ///     Does not FIN the QUIC stream; call <see cref="Finish" /> when the client is done writing.
    /// </summary>
    public Stream OpenPayload() => new Http3PayloadStream(stream);

    public async ValueTask DisposeAsync() => await stream.DisposeAsync();
}

/// <summary>DATA-frame adapter over an already-open HTTP/3 CONNECT stream.</summary>
internal sealed class Http3PayloadStream : Stream
{
    private readonly QuicStream stream;
    private byte[]? pending;
    private int pendingOffset;
    private int pendingCount;

    internal Http3PayloadStream(QuicStream stream) => this.stream = stream;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        stream.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (pendingCount > 0)
            return TakePending(buffer);

        while (!cancellationToken.IsCancellationRequested)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 0, cancellationToken);
            if (frame is null)
                return 0;

            try
            {
                if (frame.Type != Http3FrameType.Data || frame.Payload.IsEmpty)
                    continue;

                var payload = frame.Payload.Span;
                var count = Math.Min(buffer.Length, payload.Length);
                payload[..count].CopyTo(buffer.Span);
                if (count < payload.Length)
                {
                    pending = payload[count..].ToArray();
                    pendingOffset = 0;
                    pendingCount = pending.Length;
                }

                return count;
            }
            finally
            {
                frame.ReturnPayload();
            }
        }

        return 0;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return;

        await Http3Frame.WriteAsync(stream, Http3FrameType.Data, buffer, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private int TakePending(Memory<byte> buffer)
    {
        var count = Math.Min(buffer.Length, pendingCount);
        pending.AsSpan(pendingOffset, count).CopyTo(buffer.Span);
        pendingOffset += count;
        pendingCount -= count;
        if (pendingCount == 0)
        {
            pending = null;
            pendingOffset = 0;
        }

        return count;
    }
}

internal readonly record struct QuicHttp3Request(
    string Method, string Path, string Authority, byte[] Body, int DataFrameCount = 0);

internal sealed class QuicHttp3ExtendedConnectContext
{
    internal QuicHttp3ExtendedConnectContext(QuicStream stream, string protocol)
    {
        Stream = stream;
        Protocol = protocol;
    }

    internal QuicStream Stream { get; }
    internal string Protocol { get; }

    internal async Task RespondAsync(int statusCode, CancellationToken cancellationToken = default)
    {
        var responseHeaders = QpackEncoder.Encode(new[] { (":status", statusCode.ToString()) });
        await Http3Frame.WriteAsync(Stream, Http3FrameType.Headers, responseHeaders, cancellationToken);
    }

    internal async Task EchoDataAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(Stream, maxPayloadBytes: 0, cancellationToken);
            if (frame is null) break;
            try
            {
                if (frame.Type == Http3FrameType.Data && !frame.Payload.IsEmpty)
                    await Http3Frame.WriteAsync(Stream, Http3FrameType.Data, frame.Payload, cancellationToken);
            }
            finally
            {
                frame.ReturnPayload();
            }
        }
    }
}

internal sealed class QuicHttp3Response
{
    public QuicHttp3Response(int statusCode, string textBody)
        : this(statusCode, textBody, Encoding.UTF8.GetBytes(textBody))
    {
    }

    public QuicHttp3Response(int statusCode, string textBody, byte[] body,
        IReadOnlyList<(string Name, string Value)>? extraHeaders = null, string? contentType = null,
        int? dataFrameSize = null, int dataFrameCount = 0,
        IReadOnlyList<(string Name, string Value)>? trailerHeaders = null)
    {
        StatusCode = statusCode;
        TextBody = textBody;
        Body = body;
        ExtraHeaders = extraHeaders;
        ContentType = contentType;
        DataFrameSize = dataFrameSize;
        DataFrameCount = dataFrameCount;
        TrailerHeaders = trailerHeaders;
    }

    public int StatusCode { get; }
    public string TextBody { get; }
    public byte[] Body { get; }
    public IReadOnlyList<(string Name, string Value)>? ExtraHeaders { get; }
    public IReadOnlyList<(string Name, string Value)>? TrailerHeaders { get; }
    public string? ContentType { get; }

    /// <summary>When set, the origin writes <see cref="Body"/> as multiple DATA frames of this size.</summary>
    public int? DataFrameSize { get; }

    /// <summary>Number of DATA frames observed when this object is a client-parsed response.</summary>
    public int DataFrameCount { get; }
}

#pragma warning restore TWP001
#pragma warning restore CA1416
