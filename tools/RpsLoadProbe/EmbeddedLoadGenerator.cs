using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Titanium.Net.Http;
using Titanium.Quic;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.RpsLoadProbe;

internal sealed record LoadResult(
    string Generator,
    int Concurrency,
    double DurationSeconds,
    long Ok,
    long Errors,
    double Rps,
    double ErrorRatePercent,
    double P50Ms,
    double P99Ms,
    double MaxMs,
    string NegotiatedVersionHint)
{
    /// <summary>
    /// Client connections used for this step. HTTP/2 and HTTP/3 use a fixed pool so each
    /// connection is owned by one handler. HTTP/1 reports in-flight concurrency (one request
    /// per connection).
    /// </summary>
    public int ClientConnections { get; init; }
}

internal sealed class LoadRequestOptions
{
    public Uri? Target { get; init; }
    public IReadOnlyList<Uri>? Targets { get; init; }
    public string? ExplicitProxyUrl { get; init; }
    public Version HttpVersion { get; init; } = System.Net.HttpVersion.Version11;
    public HttpVersionPolicy VersionPolicy { get; init; } = HttpVersionPolicy.RequestVersionOrLower;
    public WorkloadOptions Workload { get; init; } = WorkloadOptions.TinyGet;

    /// <summary>Loopback echo target an opaque tunnel arm connects to through the proxy.</summary>
    public IPEndPoint? TunnelTarget { get; init; }

    /// <summary>Proxy child PID the scale arms sample for the leak assertion (null when unknown).</summary>
    public int? SampledProcessId { get; init; }
}

/// <summary>
/// Embedded SocketsHttpHandler worker pool. Used when bombardier/wrk is not on PATH.
/// Labeled as "dotnet-httpclient" in CSV — not a wrk equivalent.
/// </summary>
internal static class EmbeddedLoadGenerator
{
    /// <summary>Selects <see cref="TitaniumHttpHandler"/> when the value is <c>managed</c>.</summary>
    internal const string ClientTlsEnvironmentVariable = "TWP_PROBE_CLIENT_TLS";

    internal const string DotNetGeneratorName = "dotnet-httpclient";

    internal const string ManagedGeneratorName = "titanium-httpclient";

    internal static bool UseManagedClientTls =>
        string.Equals(Environment.GetEnvironmentVariable(ClientTlsEnvironmentVariable), "managed", StringComparison.OrdinalIgnoreCase);

    internal static string ClientGeneratorName(bool managed) =>
        managed ? ManagedGeneratorName : DotNetGeneratorName;

    internal const TlsCipherSuite ClientTls12CipherSuite = TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256;

    /// <summary>
    /// TLS 1.2 client legs offer only <c>ECDHE-RSA-AES128-GCM-SHA256</c> so every peer negotiates
    /// the same AES-128-GCM suite as Titanium, including Windows Schannel listeners that have no
    /// per-listener cipher policy. TLS 1.3 arms keep the engine defaults.
    /// </summary>
    internal static bool UsesTls12(WorkloadOptions workload) =>
        ResolveSslProtocols(workload) == SslProtocols.Tls12;

    internal static ushort[]? ClientCipherSuitesFor(WorkloadOptions workload) =>
        UsesTls12(workload) ? [(ushort)ClientTls12CipherSuite] : null;

    public static Task WarmupAsync(LoadRequestOptions options, int concurrency, TimeSpan duration,
        CancellationToken cancellationToken) =>
        RunAsync(options, concurrency, duration, collectLatency: false, cancellationToken);

    public static Task<LoadResult> RunAsync(LoadRequestOptions options, int concurrency, TimeSpan duration,
        CancellationToken cancellationToken = default) =>
        RunAsync(options, concurrency, duration, collectLatency: true, cancellationToken);

    public static Task WarmupAsync(Uri target, string? explicitProxyUrl, int concurrency, TimeSpan duration,
        CancellationToken cancellationToken) =>
        WarmupAsync(new LoadRequestOptions { Target = target, ExplicitProxyUrl = explicitProxyUrl }, concurrency,
            duration, cancellationToken);

    public static Task<LoadResult> RunAsync(Uri target, string? explicitProxyUrl, int concurrency, TimeSpan duration,
        CancellationToken cancellationToken = default) =>
        RunAsync(new LoadRequestOptions { Target = target, ExplicitProxyUrl = explicitProxyUrl }, concurrency,
            duration, cancellationToken);

    private static Task<LoadResult> RunAsync(LoadRequestOptions options, int concurrency,
        TimeSpan duration, bool collectLatency, CancellationToken cancellationToken)
    {
        if (options.Workload.IsTunnel)
            return TunnelLoadGenerator.RunAsync(options, concurrency, duration, cancellationToken);
        if (options.Workload.ScaleShape is ScaleShape.MixedConnections or ScaleShape.ClientAbortStorm)
            return ScaleLoadGenerator.RunAsync(options, concurrency, duration, collectLatency, cancellationToken);
        if (options.Workload.IsHttp2WebSocket)
            return Http2WebSocketLoadGenerator.RunAsync(options, concurrency, duration, collectLatency,
                cancellationToken);
        if (options.Workload.IsWebSocket)
            return WebSocketLoadGenerator.RunAsync(options, concurrency, duration, collectLatency, cancellationToken);
        if (options.Workload.IsGrpc)
            return GrpcLoadGenerator.RunAsync(options.Target ?? throw new InvalidOperationException("gRPC requires Target"),
                concurrency, duration, cancellationToken, options.Workload);
        if (options.Workload.IsExpectContinue)
            return Http1RawLoadGenerator.RunExpectContinueAsync(options, concurrency, duration, collectLatency,
                cancellationToken);
        if (options.Workload.IsHttp10Close)
            return Http1RawLoadGenerator.RunHttp10CloseAsync(options, concurrency, duration, collectLatency,
                cancellationToken);

        var useRawH1 = options.Workload.IsEarlyResponse
                       && options.HttpVersion.Major < 2
                       && string.IsNullOrEmpty(options.ExplicitProxyUrl);
        if (useRawH1)
            return Http1OverlapLoadGenerator.RunAsync(options, concurrency, duration, collectLatency,
                cancellationToken);

        return RunHttpClientAsync(options, concurrency, duration, collectLatency, cancellationToken);
    }

    private static async Task<LoadResult> RunHttpClientAsync(LoadRequestOptions options, int concurrency,
        TimeSpan duration, bool collectLatency, CancellationToken cancellationToken)
    {
        var targets = ResolveTargets(options);
        var workload = options.Workload;
        var requestBody = workload.RequestBytes > 0 ? new byte[workload.RequestBytes] : null;
        if (requestBody != null)
            Array.Fill(requestBody, (byte)'p');

        var multiplexed = options.HttpVersion.Major >= 2;
        var connectionCount = ClientConnectionCount(options.HttpVersion, concurrency);
        var clients = new HttpClient[connectionCount];
        for (var c = 0; c < connectionCount; c++)
        {
            // One handler per HTTP/2 or HTTP/3 connection. EnableMultipleHttp2Connections only
            // opens another socket after the peer stream cap, which is above this ramp, so a
            // shared handler stays on one TCP connection and pins nginx/HAProxy/Envoy to one worker.
            var handler = CreateHandler(options.ExplicitProxyUrl, workload.KeepAlive,
                pinOneConnection: multiplexed, workload);
            clients[c] = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(30),
                DefaultRequestVersion = options.HttpVersion,
                DefaultVersionPolicy = options.VersionPolicy
            };
        }

        try
        {
        var ok = 0L;
        var errors = 0L;
        var logHandlerH2 = UseManagedClientTls && options.HttpVersion.Major == 2;
        long h2WritesBefore = 0;
        long h2FlushesBefore = 0;
        long h2BytesBefore = 0;
        if (logHandlerH2)
            Http2Connection.ObserveHandlerWriteCounts(out h2WritesBefore, out h2FlushesBefore, out h2BytesBefore);
        var versionHits = new ConcurrentDictionary<string, long>();
        var latencies = collectLatency ? new ConcurrentBag<double>() : null;
        string? firstError = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(duration);

        var sw = Stopwatch.StartNew();
        var workers = new Task[concurrency];
        for (var i = 0; i < concurrency; i++)
        {
            var workerId = i;
            workers[i] = Task.Run(async () =>
            {
                var rr = workerId;
                while (!cts.IsCancellationRequested)
                {
                    var target = targets[rr++ % targets.Count];
                    var client = clients[workerId % clients.Length];
                    var requestSw = collectLatency ? Stopwatch.StartNew() : null;
                    try
                    {
                        using var request = new HttpRequestMessage(workload.HttpMethod, target)
                        {
                            Version = options.HttpVersion,
                            VersionPolicy = options.VersionPolicy
                        };
                        if (!workload.KeepAlive)
                            request.Headers.ConnectionClose = true;
                        if (workload.ExtraHeaders is { Count: > 0 } headers)
                        {
                            foreach (var (name, value) in headers)
                                request.Headers.TryAddWithoutValidation(name, value);
                        }
                        if (requestBody != null)
                        {
                            // A StreamContent can be serialized exactly once. An early-response arm
                            // makes the origin answer while the body is still going out, and
                            // SocketsHttpHandler then retries the request on a fresh HTTP/2 stream
                            // (RST_STREAM before the server saw it) - re-serializing a consumed
                            // StreamContent throws "The stream was already consumed. It cannot be
                            // read again." and that surfaced as 10-28% errors on early64k/duplex-h2.
                            // ReplayableChunkedContent hands out a new reader per attempt instead.
                            request.Content = workload.IsEarlyResponse
                                ? new ReplayableChunkedContent(requestBody, 8 * 1024)
                                : workload.IsBulkStream
                                    ? new ReplayableChunkedContent(requestBody, 64 * 1024)
                                    : new ByteArrayContent(requestBody);
                        }

                        // Prefer headers-first so slow-consumer sleep applies true backpressure.
                        // (H3 previously needed ContentRead because the reverse fast path dropped
                        // large bodies — that is fixed via StreamBodyWriter on ForwardOverTcpFastAsync.)
                        var completion = workload.IsEarlyResponse || workload.IsSlowConsumer
                                         || workload.IsBulkStream || workload.IsServerSentEvents
                            ? HttpCompletionOption.ResponseHeadersRead
                            : HttpCompletionOption.ResponseContentRead;
                        using var response = await client.SendAsync(request, completion, cts.Token);
                        if (workload.IsSlowConsumer)
                        {
                            var read = await CopyThrottledAsync(response, workload, cts.Token);
                            if (response.Content.Headers.ContentLength is { } expected && read < expected)
                                throw new InvalidOperationException(
                                    $"slow-consumer short read {read}/{expected} ver={response.Version}");
                        }
                        else
                        {
                            // Copying the content directly ends in a blocking stream dispose. Over HTTP/3 that holds a pool thread until
                            // the peer has closed its side, so the generator runs short of threads and limits the measured rate.
                            await using var responseBody = await response.Content.ReadAsStreamAsync(cts.Token);
                            await responseBody.CopyToAsync(Stream.Null, cts.Token);
                        }
                        versionHits.AddOrUpdate(response.Version.ToString(), 1, static (_, n) => n + 1);
                        if (response.IsSuccessStatusCode)
                            Interlocked.Increment(ref ok);
                        else
                        {
                            if (firstError == null)
                            {
                                // Diagnostic only (never on a publishable pass): name the status the origin leg returned.
                                string body = string.Empty;
                                try { body = await response.Content.ReadAsStringAsync(cts.Token); } catch { /* best effort */ }
                                if (body.Length > 300) body = body[..300];
                                firstError = $"non-2xx {(int)response.StatusCode} body={body}";
                                ProbeLog.Error($"  [http] first error: {firstError}");
                            }

                            Interlocked.Increment(ref errors);
                        }

                        if (requestSw != null)
                        {
                            requestSw.Stop();
                            latencies!.Add(requestSw.Elapsed.TotalMilliseconds);
                        }
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (HttpRequestException) when (cts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (firstError == null)
                        {
                            var detail = ex.ToString();
                            if (detail.Length > 500) detail = detail[..500];
                            firstError = detail;
                            ProbeLog.Error($"  [http] first error: {firstError}");
                        }

                        Interlocked.Increment(ref errors);
                        if (requestSw != null)
                        {
                            requestSw.Stop();
                            latencies!.Add(requestSw.Elapsed.TotalMilliseconds);
                        }
                    }
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(workers);
        sw.Stop();

        if (logHandlerH2)
        {
            Http2Connection.ObserveHandlerWriteCounts(out long h2Writes, out long h2Flushes, out long h2Bytes);
            long writeDelta = h2Writes - h2WritesBefore;
            long flushDelta = h2Flushes - h2FlushesBefore;
            long byteDelta = h2Bytes - h2BytesBefore;
            long totalRequests = ok + errors;
            double bytesPerCall = writeDelta == 0 ? 0 : (double)byteDelta / writeDelta;
            double writesPerRequest = totalRequests == 0 ? 0 : (double)writeDelta / totalRequests;
            double flushesPerRequest = totalRequests == 0 ? 0 : (double)flushDelta / totalRequests;
            ProbeLog.Info(
                $"handler_h2_write.count={writeDelta} handler_h2_flush.count={flushDelta} " +
                $"handler_h2_write.bytes={byteDelta} handler_h2_write.bytes_per_call={bytesPerCall:F1} " +
                $"handler_h2_write.per_request={writesPerRequest:F3} handler_h2_flush.per_request={flushesPerRequest:F3} " +
                $"requests={totalRequests} concurrency={concurrency}");
        }

        var elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        var total = ok + errors;
        var samples = latencies?.ToArray() ?? Array.Empty<double>();
        Array.Sort(samples);
        var versionHint = string.Join(',', versionHits.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}:{kv.Value}"));

        return new LoadResult(
            Generator: ClientGeneratorName(UseManagedClientTls),
            Concurrency: concurrency,
            DurationSeconds: elapsed,
            Ok: ok,
            Errors: errors,
            Rps: ok / elapsed,
            ErrorRatePercent: total == 0 ? 100 : 100.0 * errors / total,
            P50Ms: Percentile(samples, 0.50),
            P99Ms: Percentile(samples, 0.99),
            MaxMs: samples.Length == 0 ? 0 : samples[^1],
            NegotiatedVersionHint: versionHint)
        {
            ClientConnections = connectionCount
        };
        }
        finally
        {
            foreach (var client in clients)
                client?.Dispose();
        }
    }

    /// <summary>
    /// HTTP/2 and HTTP/3 capacity shape: <c>min(concurrency, max(4×cores, 16))</c> connections.
    /// On a 4 vCPU runner that is 8, 16, 16, 16 at concurrency 8, 16, 32, 64.
    /// <c>TWP_RPS_SINGLE_HTTP2_CONNECTION</c> / <c>TWP_RPS_SINGLE_HTTP3_CONNECTION</c> force one.
    /// HTTP/1 reports concurrency (one in-flight request per connection).
    /// </summary>
    internal static int ClientConnectionCount(Version httpVersion, int concurrency)
    {
        concurrency = Math.Max(1, concurrency);
        if (httpVersion.Major < 2)
            return concurrency;

        var single = httpVersion.Major >= 3
            ? IsTruthyEnv("TWP_RPS_SINGLE_HTTP3_CONNECTION")
            : IsTruthyEnv("TWP_RPS_SINGLE_HTTP2_CONNECTION");
        if (single)
            return 1;

        var cap = Math.Max(4 * Environment.ProcessorCount, 16);
        return Math.Min(concurrency, cap);
    }

    internal static async Task<long> CopyThrottledAsync(HttpResponseMessage response, WorkloadOptions workload,
        CancellationToken cancellationToken)
    {
        var chunk = Math.Max(1, workload.ClientReadChunkBytes);
        var sleep = Math.Max(0, workload.ClientReadSleepMs);
        var sink = new ThrottledSink(chunk, sleep);
        await response.Content.CopyToAsync(sink, cancellationToken);
        return sink.BytesWritten;
    }

    internal static IReadOnlyList<Uri> ResolveTargets(LoadRequestOptions options)
    {
        if (options.Targets is { Count: > 0 } list)
            return list;
        if (options.Target != null)
            return [options.Target];
        throw new ArgumentException("LoadRequestOptions requires Target or Targets.");
    }

    /// <summary>TLS protocols for one arm: TLS 1.2 when the arm asks for it, else the probe default.</summary>
    internal static SslProtocols ResolveSslProtocols(WorkloadOptions workload) =>
        workload.IsTls12 ? SslProtocols.Tls12 : TitaniumCliHost.ProbeSslProtocol;

    /// <summary>
    ///     Whether the client handler may offer a TLS session ticket (PSK) for this arm.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Two new-connection rows sit side by side in <c>compare-tls-cost</c> and must differ in exactly
    ///         one thing: <c>nc-tiny</c> measures a <b>full</b> handshake, <c>nc-resume</c> measures a
    ///         <b>resumed</b> one. Both ran with resumption hard-wired on, so the client offered a PSK in
    ///         both and the second row measured whatever the listener happened to do — on a peer whose
    ///         session cache is full, the same full handshake as <c>nc-tiny</c>. The row then reported
    ///         "resumption costs nothing" without ever having resumed.
    ///     </para>
    ///     <para>
    ///         The flag therefore follows the workload: a new-connection arm offers resumption only when
    ///         the arm is the resumption arm. Keep-alive arms leave it on, because their connections are
    ///         pooled for minutes and a ticket changes nothing once a session is up — turning it off there
    ///         would only churn tickets during warmup.
    ///     </para>
    ///     <para>
    ///         It is applied to both client stacks: <see cref="TitaniumHttpHandler.AllowTlsResume"/> on the
    ///         managed path and <see cref="SslClientAuthenticationOptions.AllowTlsResume"/> on
    ///         <c>SocketsHttpHandler</c>, so the row measures the same thing whichever one is selected.
    ///     </para>
    /// </remarks>
    internal static bool ResolveAllowTlsResume(WorkloadOptions workload) =>
        workload.KeepAlive || workload.IsTlsResume;

    internal static HttpMessageHandler CreateHandler(string? explicitProxyUrl, bool keepAlive,
        bool pinOneConnection = false, WorkloadOptions? workload = null)
    {
        workload ??= WorkloadOptions.TinyGet;
        var allowTlsResume = ResolveAllowTlsResume(workload);
        // An mTLS arm must present the probe CA's client certificate, or the listener refuses the
        // handshake before a single request is counted.
        X509CertificateCollection? clientCertificates = workload.IsMutualTls
            ? new X509CertificateCollection { LoopbackCertificateAuthority.ClientCertificate }
            : null;
        if (UseManagedClientTls)
        {
            var fipsMode = FipsModeOption.FromEnvironment();
            var managed = new TitaniumHttpHandler
            {
                MaxConnectionsPerServer = pinOneConnection ? 1 : keepAlive ? 256 : 1024,
                PooledConnectionLifetime = keepAlive ? TimeSpan.FromMinutes(10) : TimeSpan.Zero,
                PooledConnectionIdleTimeout = keepAlive ? TimeSpan.FromMinutes(2) : TimeSpan.Zero,
                UseProxy = !string.IsNullOrEmpty(explicitProxyUrl),
                // The handler owns the session cache, so the arm's resumption choice is set on the handler
                // as well as on SslOptions: without this the managed client keeps offering a PSK and
                // nc-tiny measures a resumed handshake too.
                AllowTlsResume = allowTlsResume,
                AlgorithmPolicy = FipsModeOption.AlgorithmPolicyFor(fipsMode),
                AllowManagedStackUnderFips = FipsModeOption.IsFips(fipsMode),
                TlsCipherSuites = ClientCipherSuitesFor(workload),
                QuicOptions = FipsModeOption.IsFips(fipsMode)
                    ? new ManagedQuicClientConnectionOptions
                    {
                        AlgorithmPolicy = FipsModeOption.AlgorithmPolicyFor(fipsMode),
                        AllowManagedStackUnderFips = true
                    }
                    : null,
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    // A resumed TLS 1.3 handshake is only offered while resumption is allowed, so the
                    // nc-tiny row (full handshake) and the nc-resume row (resumed handshake) differ.
                    AllowTlsResume = allowTlsResume,
                    ClientCertificates = clientCertificates,
                    EnabledSslProtocols = ResolveSslProtocols(workload)
                }
            };
            if (!string.IsNullOrEmpty(explicitProxyUrl))
                managed.Proxy = new WebProxy(explicitProxyUrl);
            return managed;
        }

        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = pinOneConnection ? 1 : keepAlive ? 256 : 1024,
            PooledConnectionLifetime = keepAlive ? TimeSpan.FromMinutes(10) : TimeSpan.Zero,
            PooledConnectionIdleTimeout = keepAlive ? TimeSpan.FromMinutes(2) : TimeSpan.Zero,
            // Fan-out is a pool of handlers (one connection each). A shared handler with
            // EnableMultipleHttp2Connections still stays on one socket until the stream cap.
            // TWP_RPS_SINGLE_HTTP2_CONNECTION=1 forces a one-handler pool (Memory/RSS A/B).
            EnableMultipleHttp2Connections = false,
            EnableMultipleHttp3Connections = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                // Avoid OCSP/CRL round-trips on every new-connection TLS request (Darwin especially).
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // New-connection arms follow the workload: nc-resume offers a resumption PSK while
                // nc-tiny disables it, otherwise both rows would silently measure the same handshake.
                AllowTlsResume = allowTlsResume,
                ClientCertificates = clientCertificates,
                EnabledSslProtocols = ResolveSslProtocols(workload),
                CipherSuitesPolicy = !OperatingSystem.IsWindows() && UsesTls12(workload)
                    ? new CipherSuitesPolicy([ClientTls12CipherSuite])
                    : null
            }
        };

        if (!string.IsNullOrEmpty(explicitProxyUrl))
        {
            handler.Proxy = new WebProxy(explicitProxyUrl);
            handler.UseProxy = true;
        }
        else
        {
            handler.UseProxy = false;
        }

        return handler;
    }

    private static bool IsTruthyEnv(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
    }

    internal static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var index = (int)Math.Clamp(Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }
}

/// <summary>
///     Request body that can be serialized more than once, unlike <see cref="StreamContent" />.
///     <para>
///         <see cref="System.Net.Http.StreamContent" /> consumes its stream on the first
///         <c>SerializeToStreamAsync</c> and throws <c>"The stream was already consumed. It cannot be
///         read again."</c> on the second. That second call is legitimate: an early-response arm makes
///         the origin answer while the body is still being written, and
///         <c>SocketsHttpHandler</c> retries such a request on a fresh HTTP/2 stream when the origin
///         reset it before processing. A per-attempt reader keeps the streaming overlap (small chunk
///         writes) while making the retry legal, which is what took <c>early64k</c> and
///         <c>duplex-h2</c> from 10-28% errors to zero.
///     </para>
/// </summary>
internal sealed class ReplayableChunkedContent : HttpContent
{
    private readonly byte[] data;
    private readonly int chunkSize;

    public ReplayableChunkedContent(byte[] data, int chunkSize)
    {
        this.data = data;
        this.chunkSize = Math.Max(1, chunkSize);
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        using var source = new ChunkedReadStream(data, chunkSize);
        await source.CopyToAsync(stream).ConfigureAwait(false);
    }

    /// <summary>
    ///     Unknown length on purpose: the previous <see cref="StreamContent" /> over a non-seekable
    ///     <see cref="ChunkedReadStream" /> could not report one either, so the arm keeps its streamed
    ///     (no pre-declared length) request shape.
    /// </summary>
    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

/// <summary>Readable stream that yields the source in fixed chunks so HttpClient can overlap send/receive.</summary>
internal sealed class ChunkedReadStream : Stream
{
    private readonly byte[] data;
    private readonly int chunkSize;
    private int position;

    public ChunkedReadStream(byte[] data, int chunkSize)
    {
        this.data = data;
        this.chunkSize = Math.Max(1, chunkSize);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => data.Length;
    public override long Position
    {
        get => position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (position >= data.Length)
            return 0;
        var n = Math.Min(Math.Min(count, chunkSize), data.Length - position);
        Buffer.BlockCopy(data, position, buffer, offset, n);
        position += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Task.FromResult(Read(buffer, offset, count));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (position >= data.Length)
            return ValueTask.FromResult(0);
        var n = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - position);
        data.AsSpan(position, n).CopyTo(buffer.Span);
        position += n;
        return ValueTask.FromResult(n);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Write sink that sleeps after every <c>chunkSize</c> bytes (slow-consumer backpressure).</summary>
internal sealed class ThrottledSink : Stream
{
    private readonly int chunkSize;
    private readonly int sleepMs;
    private int pending;

    public ThrottledSink(int chunkSize, int sleepMs)
    {
        this.chunkSize = Math.Max(1, chunkSize);
        this.sleepMs = Math.Max(0, sleepMs);
    }

    public long BytesWritten { get; private set; }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        BytesWritten += buffer.Length;
        pending += buffer.Length;
        while (pending >= chunkSize && sleepMs > 0)
        {
            await Task.Delay(sleepMs, cancellationToken);
            pending -= chunkSize;
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>
/// HTTP/1.1 client that writes the first request chunk, then overlaps the remaining body with the response read.
/// SocketsHttpHandler typically finishes the request before reading on HTTP/1.
/// </summary>
internal static class Http1OverlapLoadGenerator
{
    public static async Task<LoadResult> RunAsync(LoadRequestOptions options, int concurrency, TimeSpan duration,
        bool collectLatency, CancellationToken cancellationToken)
    {
        var targets = EmbeddedLoadGenerator.ResolveTargets(options);
        var workload = options.Workload;
        var requestBody = new byte[Math.Max(0, workload.RequestBytes)];
        Array.Fill(requestBody, (byte)'p');
        var earlyAfter = Math.Clamp(workload.EarlyResponseAfterBytes, 1, Math.Max(1, requestBody.Length));

        var ok = 0L;
        var errors = 0L;
        var latencies = collectLatency ? new ConcurrentBag<double>() : null;
        string? firstError = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(duration);

        var sw = Stopwatch.StartNew();
        var workers = new Task[concurrency];
        for (var i = 0; i < concurrency; i++)
        {
            var workerId = i;
            workers[i] = Task.Run(async () =>
            {
                var rr = workerId;
                Connection? connection = null;
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        var target = targets[rr++ % targets.Count];
                        var requestSw = collectLatency ? Stopwatch.StartNew() : null;
                        try
                        {
                            if (connection == null || !workload.KeepAlive || !connection.Matches(target))
                            {
                                if (connection != null)
                                    await connection.DisposeAsync();
                                connection = await Connection.OpenAsync(target, cts.Token);
                            }

                            await connection.RunOverlappedPostAsync(target, requestBody, earlyAfter, cts.Token);
                            Interlocked.Increment(ref ok);
                            if (requestSw != null)
                            {
                                requestSw.Stop();
                                latencies!.Add(requestSw.Elapsed.TotalMilliseconds);
                            }
                        }
                        catch (OperationCanceledException) when (cts.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            if (firstError == null)
                            {
                                var detail = ex.ToString();
                                if (detail.Length > 500) detail = detail[..500];
                                firstError = detail;
                                ProbeLog.Error($"  [h1-overlap] first error: {firstError}");
                            }

                            Interlocked.Increment(ref errors);
                            if (requestSw != null)
                            {
                                requestSw.Stop();
                                latencies!.Add(requestSw.Elapsed.TotalMilliseconds);
                            }

                            if (connection != null)
                                await connection.DisposeAsync();
                            connection = null;
                        }
                    }
                }
                finally
                {
                    if (connection != null)
                        await connection.DisposeAsync();
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(workers);
        sw.Stop();

        var elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        var total = ok + errors;
        var samples = latencies?.ToArray() ?? Array.Empty<double>();
        Array.Sort(samples);
        return new LoadResult(
            Generator: "h1-overlap",
            Concurrency: concurrency,
            DurationSeconds: elapsed,
            Ok: ok,
            Errors: errors,
            Rps: ok / elapsed,
            ErrorRatePercent: total == 0 ? 100 : 100.0 * errors / total,
            P50Ms: EmbeddedLoadGenerator.Percentile(samples, 0.50),
            P99Ms: EmbeddedLoadGenerator.Percentile(samples, 0.99),
            MaxMs: samples.Length == 0 ? 0 : samples[^1],
            NegotiatedVersionHint: "1.1");
    }

    internal sealed class Connection : IDisposable, IAsyncDisposable
    {
        private readonly TcpClient? tcp;
        private readonly Stream stream;
        private readonly string hostKey;
        private readonly byte[] readBuffer = new byte[64 * 1024];
        private readonly CancellationTokenSource readCts = new();
        private Task? pendingRead;
        private int readLen;
        private int readPos;
        private int disposed;

        private Connection(TcpClient? tcp, Stream stream, string hostKey)
        {
            this.tcp = tcp;
            this.stream = stream;
            this.hostKey = hostKey;
        }

        internal Connection(Stream stream)
            : this(tcp: null, stream, hostKey: string.Empty)
        {
        }

        public static async Task<Connection> OpenAsync(Uri target, CancellationToken cancellationToken)
        {
            var host = target.Host;
            var port = target.IsDefaultPort
                ? (target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80)
                : target.Port;
            var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, cancellationToken);
            Stream stream = tcp.GetStream();
            if (target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = TitaniumCliHost.ProbeSslProtocol,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true
                }, cancellationToken);
                stream = ssl;
            }

            return new Connection(tcp, stream, $"{host}:{port}");
        }

        public bool Matches(Uri target)
        {
            var port = target.IsDefaultPort
                ? (target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80)
                : target.Port;
            return hostKey == $"{target.Host}:{port}";
        }

        public async Task RunOverlappedPostAsync(Uri target, byte[] requestBody, int earlyAfter,
            CancellationToken cancellationToken)
        {
            var path = string.IsNullOrEmpty(target.PathAndQuery) ? "/" : target.PathAndQuery;
            var header = Encoding.ASCII.GetBytes(
                $"POST {path} HTTP/1.1\r\nHost: {target.Authority}\r\nContent-Type: application/octet-stream\r\n" +
                $"Content-Length: {requestBody.Length}\r\nConnection: keep-alive\r\n\r\n");
            await stream.WriteAsync(header, cancellationToken);
            var first = Math.Min(earlyAfter, requestBody.Length);
            if (first > 0)
                await stream.WriteAsync(requestBody.AsMemory(0, first), cancellationToken);
            await stream.FlushAsync(cancellationToken);

            var writeRest = Task.CompletedTask;
            if (first < requestBody.Length)
            {
                writeRest = stream.WriteAsync(requestBody.AsMemory(first), cancellationToken).AsTask();
            }

            int status;
            try
            {
                status = await ReadStatusAndDrainAsync(cancellationToken);
            }
            finally
            {
                // Await the in-flight body write even when the read throws, so the SslStream is
                // never disposed while a write is still pending (macOS Network.framework native
                // completion callback dereferences freed memory if the stream is torn down early).
                await writeRest;
            }

            if (status < 0)
                throw new EndOfStreamException("EOF before HTTP headers.");
            if (status is < 200 or >= 300)
                throw new InvalidOperationException("non-2xx status=" + status);
        }

        private async ValueTask<int> ReadAsyncOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, readCts.Token);
            var readTask = stream.ReadAsync(buffer, linked.Token).AsTask();
            pendingRead = readTask;
            try
            {
                return await readTask.ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                await Task.Yield();
                return 0; // treat as EOF
            }
            catch (OperationCanceledException)
            {
                // Yield off the native completion callback thread so the SslStream's
                // Network.framework read fully unwinds before the caller disposes it.
                await Task.Yield();
                throw;
            }
        }

        internal async Task<int> ReadStatusAndDrainAsync(CancellationToken cancellationToken)
        {
            var header = await ReadUntilHeadersAsync(cancellationToken);
            if (header is null)
                return -1;
            var status = 0;
            var firstLineEnd = header.IndexOf("\r\n", StringComparison.Ordinal);
            var firstLine = firstLineEnd < 0 ? header : header[..firstLineEnd];
            var parts = firstLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                int.TryParse(parts[1], out status);

            var contentLength = 0;
            const string cl = "Content-Length:";
            var idx = header.IndexOf(cl, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var lineEnd = header.IndexOf("\r\n", idx, StringComparison.Ordinal);
                var value = (lineEnd < 0 ? header[idx..] : header[idx..lineEnd])[cl.Length..].Trim();
                int.TryParse(value, out contentLength);
            }

            var remaining = contentLength;
            while (remaining > 0)
            {
                if (readPos >= readLen)
                {
                    readLen = await ReadAsyncOrEofAsync(stream, readBuffer, cancellationToken);
                    readPos = 0;
                    if (readLen == 0)
                        break;
                }

                var take = Math.Min(remaining, readLen - readPos);
                readPos += take;
                remaining -= take;
            }

            return status;
        }

        internal async Task<string?> ReadUntilHeadersAsync(CancellationToken cancellationToken)
        {
            var acc = new MemoryStream();
            while (true)
            {
                if (readPos >= readLen)
                {
                    readLen = await ReadAsyncOrEofAsync(stream, readBuffer, cancellationToken);
                    readPos = 0;
                    if (readLen == 0)
                    {
                        // The peer closed the connection before sending a response head. Do not throw
                        // from the SslStream read continuation: on macOS Network.framework that
                        // continuation runs inside the native completion callback, and an exception
                        // there aborts the process (dotnet/runtime#138774). Yield off the callback
                        // thread and report EOF as a normal "no headers" result.
                        await Task.Yield();
                        return null;
                    }
                }

                acc.Write(readBuffer, readPos, readLen - readPos);
                var consumed = readLen - readPos;
                readPos = readLen;
                var bytes = acc.ToArray();
                var sep = IndexOfHeaderSeparator(bytes);
                if (sep < 0)
                    continue;

                var leftover = bytes.Length - (sep + 4);
                if (leftover > 0)
                {
                    Buffer.BlockCopy(bytes, sep + 4, readBuffer, 0, leftover);
                    readLen = leftover;
                    readPos = 0;
                }
                else
                {
                    readLen = 0;
                    readPos = 0;
                }

                _ = consumed;
                return Encoding.ASCII.GetString(bytes, 0, sep);
            }
        }

        private static int IndexOfHeaderSeparator(byte[] bytes)
        {
            for (var i = 0; i + 3 < bytes.Length; i++)
            {
                if (bytes[i] == (byte)'\r' && bytes[i + 1] == (byte)'\n'
                    && bytes[i + 2] == (byte)'\r' && bytes[i + 3] == (byte)'\n')
                    return i;
            }

            return -1;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            // Close the underlying TCP socket first so the native receive completes with an error
            // and its completion callback unwinds. On macOS Network.framework, cancelling the read
            // via CancellationToken completes the managed task without waiting for the native
            // nw_connection_receive callback to unwind, so we deliberately do NOT dispose the
            // SslStream here: disposing it would free SafeDeleteNwContext while the native callback
            // is still pending and dereference freed memory (aborts the process). Leave the
            // SslStream for GC finalization instead.
            try { tcp?.Dispose(); } catch { /* ignore */ }
            readCts.Cancel();
            try { pendingRead?.GetAwaiter().GetResult(); } catch { /* ignore */ }
            readCts.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            // Close the underlying TCP socket first so the native receive completes with an error
            // and its completion callback unwinds. On macOS Network.framework, cancelling the read
            // via CancellationToken completes the managed task without waiting for the native
            // nw_connection_receive callback to unwind, so we deliberately do NOT dispose the
            // SslStream here: disposing it would free SafeDeleteNwContext while the native callback
            // is still pending and dereference freed memory (aborts the process). Leave the
            // SslStream for GC finalization instead.
            try { tcp?.Dispose(); } catch { /* ignore */ }

            // Cancel any in-flight read and await it before returning.
            readCts.Cancel();
            var pending = pendingRead;
            if (pending != null)
            {
                try { await pending.ConfigureAwait(false); } catch { /* ignore */ }
            }

            readCts.Dispose();
        }
    }
}
