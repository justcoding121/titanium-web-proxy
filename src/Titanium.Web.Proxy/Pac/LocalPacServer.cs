using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Titanium.Web.Proxy.Pac;

/// <summary>
///     Minimal HTTP server that serves the generated proxy auto-configuration script at
///     <c>/proxy.pac</c> and <c>/wpad.dat</c>.
///     <para>
///         A dedicated <see cref="Socket" /> listener is used rather than the platform HTTP listener:
///         on Windows an HTTP listener needs an administrative URL reservation, which would make this
///         opt-in feature require elevation. The request parser is deliberately minimal (a request line,
///         bounded headers, <c>GET</c> and <c>HEAD</c> only, no body, no keep-alive), so the endpoint
///         cannot become a general-purpose server on the proxy host.
///     </para>
/// </summary>
public sealed class LocalPacServer : IAsyncDisposable, IDisposable
{
    /// <summary>The media type every client expects for a proxy auto-configuration script.</summary>
    public const string ContentType = "application/x-ns-proxy-autoconfig";

    /// <summary>Largest request header block accepted, in bytes.</summary>
    private const int MaxHeaderBytes = 8 * 1024;

    /// <summary>Time a client has to send a complete request head.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly PacServerOptions options;
    private readonly ILogger logger;
    private readonly object gate = new();
    private Socket? listener;
    private CancellationTokenSource? cts;
    private Task? acceptLoop;
    private bool disposed;

    /// <summary>Creates the server.</summary>
    /// <param name="options">The server options.</param>
    /// <param name="logger">Optional logger.</param>
    public LocalPacServer(PacServerOptions options, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options;
        this.logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The options in force.</summary>
    public PacServerOptions Options => options;

    /// <summary>The bound port, or zero before <see cref="Start" />.</summary>
    public int Port { get; private set; }

    /// <summary>The URL clients should use for the script, or <see langword="null" /> before start.</summary>
    public Uri? PacUrl => options.PacUrl;

    /// <summary>True while the listener is accepting connections.</summary>
    public bool IsRunning => acceptLoop is { IsCompleted: false };

    /// <summary>
    ///     Binds the listener and starts accepting. Returns the URL clients should be given.
    /// </summary>
    /// <param name="advertisingHost">Overrides <see cref="PacServerOptions.AdvertisingHost" />.</param>
    /// <param name="advertisingPort">Overrides <see cref="PacServerOptions.AdvertisingPort" />.</param>
    /// <returns>The script URL.</returns>
    public Uri Start(string? advertisingHost = null, int? advertisingPort = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        lock (gate)
        {
            if (listener is not null) return options.PacUrl ?? throw new InvalidOperationException(
                "The local PAC server is already running.");

            var socket = new Socket(options.ListenAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                socket.Bind(new IPEndPoint(options.ListenAddress, options.Port));
                socket.Listen(16);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            listener = socket;
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;

            var host = advertisingHost ?? options.AdvertisingHost;
            if (string.IsNullOrWhiteSpace(host))
            {
                host = options.ListenAddress.AddressFamily == AddressFamily.InterNetworkV6
                    ? IPAddress.IPv6Loopback.ToString()
                    : options.ListenAddress.ToString();
                if (host is "0.0.0.0" or "::") host = "127.0.0.1";
            }

            var advertisedPort = advertisingPort ?? options.AdvertisingPort ?? Port;
            var path = options.ServePacPath ? PacServerOptions.DefaultPacPath : PacServerOptions.WpadPath;
            options.PacUrl = new UriBuilder(Uri.UriSchemeHttp, host, advertisedPort, path).Uri;

            cts = new CancellationTokenSource();

            // Capture the fields into locals: the accept loop runs on the thread pool and must not observe
            // the null a concurrent StopAsync writes into the same fields.
            var loopSource = cts;
            var loopToken = loopSource.Token;
            acceptLoop = Task.Run(() => AcceptLoopAsync(socket, loopToken), CancellationToken.None);

            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Local PAC server listening on {Address}:{Port}; clients use {PacUrl}",
                    options.ListenAddress, Port, options.PacUrl);
            }

            return options.PacUrl;
        }
    }

    /// <summary>
    ///     Stops accepting and closes the listener. In-flight responses are allowed to finish.
    /// </summary>
    /// <returns>A task that completes once the accept loop has exited.</returns>
    public async Task StopAsync()
    {
        Socket? socket;
        CancellationTokenSource? source;
        Task? loop;
        lock (gate)
        {
            socket = listener;
            source = cts;
            loop = acceptLoop;
            listener = null;
            cts = null;
            acceptLoop = null;
            options.PacUrl = null;
        }

        if (source is not null)
        {
            try
            {
                await source.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Raced with dispose; nothing to cancel.
            }
        }

        try
        {
            socket?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already closed.
        }

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }

        source?.Dispose();
    }

    /// <summary>
    ///     Builds the script as it would be served right now. Exposed so a caller can compare, cache, or
    ///     log the exact bytes rather than guess.
    /// </summary>
    /// <param name="advertisedHost">The host to advertise.</param>
    /// <param name="advertisedPort">The port to advertise.</param>
    /// <returns>The script text.</returns>
    public string BuildScript(string advertisedHost, int advertisedPort) =>
        PacScriptGenerator.Generate(advertisedHost, advertisedPort, options.BypassHosts);

    /// <summary>
    ///     The response for one request path, for tests and for a caller that fronts this itself.
    /// </summary>
    /// <param name="method">The request method.</param>
    /// <param name="path">The request path, including any query string.</param>
    /// <returns>The response to write.</returns>
    public PacResponse Handle(string method, string? path)
    {
        if (!method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
            !method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
        {
            return PacResponse.Error(405, "Method Not Allowed", "Allow: GET, HEAD\r\n");
        }

        var pathOnly = NormalizePath(path);
        var servesPac = options.ServePacPath && pathOnly.Equals(PacServerOptions.DefaultPacPath,
            StringComparison.OrdinalIgnoreCase);
        var servesWpad = options.ServeWpadPath && pathOnly.Equals(PacServerOptions.WpadPath,
            StringComparison.OrdinalIgnoreCase);

        // A WPAD client asks for /wpad.dat, but tooling and some browsers also request the WPAD host with
        // a bare path. Those are not scripts, and answering them with a script avoids a confusing 404.
        if (!servesPac && !servesWpad)
        {
            return pathOnly is "" or "/"
                ? BuildScriptResponse(method)
                : PacResponse.Error(404, "Not Found");
        }

        return BuildScriptResponse(method);
    }

    private PacResponse BuildScriptResponse(string method)
    {
        // Before Start() there is no bound port, so the advertised endpoint falls back to the configured
        // one; that keeps Handle() usable for a caller that only wants the bytes.
        var host = options.AdvertisingHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            host = options.PacUrl?.Host ?? options.ListenAddress.ToString();
            if (host is "0.0.0.0" or "::") host = "127.0.0.1";
        }

        var port = options.AdvertisingPort ?? options.PacUrl?.Port ?? Port;
        if (port is < 1 or > 65535) port = 8080;

        var script = PacScriptGenerator.Generate(host, port, options.BypassHosts);
        return new PacResponse(200, "OK", script, method.Equals("HEAD", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        var query = path.IndexOf('?');
        var value = query >= 0 ? path[..query] : path;
        return value.Trim();
    }

    private async Task AcceptLoopAsync(Socket socket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await socket.AcceptAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // A listener that stops accepting is shutting down; anything else is worth one line.
                logger.LogDebug(ex, "Local PAC server accept failed");
                return;
            }

            _ = ServeClientAsync(client, cancellationToken);
        }
    }

    private async Task ServeClientAsync(Socket client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(RequestTimeout);

                var head = await ReadRequestHeadAsync(client, timeout.Token).ConfigureAwait(false);
                if (head is null) return;

                var response = Handle(head.Value.Method, head.Value.Path);
                await WriteResponseAsync(client, response, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Client too slow or shutting down; nothing to report.
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or System.IO.IOException)
            {
                logger.LogDebug(ex, "Local PAC server connection failed");
            }
        }
    }

    private static async Task<(string Method, string Path)?> ReadRequestHeadAsync(Socket client,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxHeaderBytes);
        try
        {
            var total = 0;
            while (total < MaxHeaderBytes)
            {
                var read = await client.ReceiveAsync(buffer.AsMemory(total, MaxHeaderBytes - total), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) return null;

                total += read;

                var text = Encoding.Latin1.GetString(buffer, 0, total);
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end < 0) continue;

                var firstLineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
                if (firstLineEnd <= 0) return null;

                var requestLine = text[..firstLineEnd];
                var parts = requestLine.Split(' ');
                if (parts.Length < 2) return null;

                return (parts[0], parts[1]);
            }

            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task WriteResponseAsync(Socket client, PacResponse response,
        CancellationToken cancellationToken)
    {
        var head = new StringBuilder(160);
        head.Append("HTTP/1.1 ").Append(response.StatusCode.ToString(CultureInfo.InvariantCulture))
            .Append(' ').Append(response.Reason).Append("\r\n");
        head.Append("Content-Type: ").Append(ContentType).Append("\r\n");
        head.Append("Content-Length: ").Append(response.Body.Length.ToString(CultureInfo.InvariantCulture))
            .Append("\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("Connection: close\r\n");

        // A script is served to a client that is about to route all of its traffic; refusing to let a
        // browser sniff it as something else removes a way for a hostile local process to shape the
        // response into an active document.
        head.Append("X-Content-Type-Options: nosniff\r\n");
        foreach (var extra in response.ExtraHeaders) head.Append(extra);
        head.Append("\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(head.ToString());
        await client.SendAsync(headerBytes, SocketFlags.None, cancellationToken).ConfigureAwait(false);
        if (!response.IsHeadOnly && response.Body.Length > 0)
            await client.SendAsync(response.Body, SocketFlags.None, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopAsync().GetAwaiter().GetResult();
    }
}

/// <summary>One response the local PAC server produces.</summary>
public sealed class PacResponse
{
    /// <summary>Creates a response.</summary>
    /// <param name="statusCode">The HTTP status code.</param>
    /// <param name="reason">The reason phrase.</param>
    /// <param name="body">The body text.</param>
    /// <param name="isHeadOnly">True when the body is suppressed because the request was <c>HEAD</c>.</param>
    /// <param name="extraHeaders">Additional header lines, each ending in CRLF.</param>
    public PacResponse(int statusCode, string reason, string body, bool isHeadOnly = false,
        IReadOnlyList<string>? extraHeaders = null)
    {
        StatusCode = statusCode;
        Reason = reason;
        Body = Encoding.UTF8.GetBytes(body);
        IsHeadOnly = isHeadOnly;
        ExtraHeaders = extraHeaders ?? [];
    }

    /// <summary>The HTTP status code.</summary>
    public int StatusCode { get; }

    /// <summary>The reason phrase.</summary>
    public string Reason { get; }

    /// <summary>The body bytes.</summary>
    public byte[] Body { get; }

    /// <summary>True when the request was <c>HEAD</c>, so only the head is written.</summary>
    public bool IsHeadOnly { get; }

    /// <summary>Additional header lines.</summary>
    public IReadOnlyList<string> ExtraHeaders { get; }

    /// <summary>True when the response carries a script.</summary>
    public bool IsScript => StatusCode == 200 && Body.Length > 0;

    /// <summary>Builds an error response with an empty body.</summary>
    /// <param name="statusCode">The status code.</param>
    /// <param name="reason">The reason phrase.</param>
    /// <param name="extraHeaders">Additional header lines.</param>
    /// <returns>The response.</returns>
    internal static PacResponse Error(int statusCode, string reason, string? extraHeaders = null)
    {
        IReadOnlyList<string> headers = string.IsNullOrEmpty(extraHeaders) ? [] : [extraHeaders];
        return new PacResponse(statusCode, reason, string.Empty, extraHeaders: headers);
    }
}
