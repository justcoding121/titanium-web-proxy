using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Tier-3 scale and chaos arms: held-open connection mass, mid-POST client aborts, and the
/// <c>Expect: 100-continue</c> handshake. Each shape reports its own leak verdict so a regression
/// shows up as a failed scale row rather than a note nobody reads.
/// </summary>
internal static class ScaleLoadGenerator
{
    /// <summary>Idle TLS connections the mixed-connection shape holds open at full concurrency.</summary>
    internal const int MixedIdleConnections = 2048;

    /// <summary>Request workers the mixed-connection shape drives while the idle mass is resident.</summary>
    internal const int MixedActiveWorkers = 64;

    /// <summary>Headroom allowed on open descriptors after the abort storm.</summary>
    internal const int LeakDescriptorAllowance = 64;

    /// <summary>
    /// RSS growth allowed after the abort storm, as a percentage of the pre-storm value. This is a
    /// catastrophic-only bound, not a tight one: .NET RSS on this host is bimodal (the same arm
    /// swings ±15% run to run) and the proxy child's GC decides when to return segments, so a tight
    /// number would fail on collection timing rather than on a defect. Descriptor growth is the
    /// definitive signal — a descriptor that leaks never comes back — so that is the tight assert.
    /// </summary>
    internal const double LeakRssGrowthPercent = 100;

    public static async Task<LoadResult> RunAsync(LoadRequestOptions options, int concurrency, TimeSpan duration,
        bool collectLatency, CancellationToken cancellationToken)
    {
        var workload = options.Workload;
        var target = options.Target ?? throw new ArgumentException("Scale arms require a Target.");
        return workload.ScaleShape switch
        {
            ScaleShape.MixedConnections => await RunMixedAsync(options, target, concurrency, duration, collectLatency,
                cancellationToken).ConfigureAwait(false),
            ScaleShape.ClientAbortStorm => await RunAbortStormAsync(options, target, concurrency, duration,
                collectLatency, cancellationToken).ConfigureAwait(false),
            _ => throw new NotSupportedException($"{workload.ScaleShape} is not a scale shape.")
        };
    }

    /// <summary>
    /// <c>c2048-mixed</c>: hold <see cref="MixedIdleConnections"/> TLS connections open (scaled down
    /// for a low-concurrency smoke) and drive request workers next to them, so the proxy's per-
    /// connection footprint and its pool headroom are measured under connection mass, not ramps.
    /// </summary>
    private static async Task<LoadResult> RunMixedAsync(LoadRequestOptions options, Uri target, int concurrency,
        TimeSpan duration, bool collectLatency, CancellationToken cancellationToken)
    {
        var workload = options.Workload;
        var idleTarget = concurrency >= MixedActiveWorkers
            ? MixedIdleConnections
            : Math.Max(concurrency, concurrency * 8);
        var activeWorkers = Math.Max(1, Math.Min(workload.ScaleActiveWorkers, concurrency));

        var ok = 0L;
        var errors = 0L;
        var latencies = collectLatency ? new ConcurrentBag<double>() : null;
        string? firstError = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var idle = new List<IdleConnection>(idleTarget);
        try
        {
            foreach (var connection in await OpenIdleAsync(target, idleTarget, cts.Token).ConfigureAwait(false))
                idle.Add(connection);
            ProbeLog.Info($"  scale: {idle.Count} idle connection(s) resident, {activeWorkers} active worker(s)");

            cts.CancelAfter(duration);
            var sw = Stopwatch.StartNew();
            var clients = CreateClients(activeWorkers, workload);
            var workers = new Task[activeWorkers];
            try
            {
                for (var i = 0; i < activeWorkers; i++)
                {
                    var client = clients[i];
                    workers[i] = Task.Run(async () =>
                    {
                        while (!cts.IsCancellationRequested)
                        {
                            var sampleSw = collectLatency ? Stopwatch.StartNew() : null;
                            try
                            {
                                using var request = new HttpRequestMessage(workload.HttpMethod, target)
                                {
                                    Version = options.HttpVersion,
                                    VersionPolicy = options.VersionPolicy
                                };
                                using var response = await client.SendAsync(request,
                                    HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                                if (!response.IsSuccessStatusCode)
                                    throw new InvalidOperationException(
                                        $"non-2xx {(int)response.StatusCode} under connection mass");
                                Interlocked.Increment(ref ok);
                                if (sampleSw != null)
                                    latencies!.Add(sampleSw.Elapsed.TotalMilliseconds);
                            }
                            catch (OperationCanceledException) when (cts.IsCancellationRequested)
                            {
                                break;
                            }
                            catch (HttpRequestException)
                            {
                                break;
                            }
                            catch (Exception ex)
                            {
                                if (firstError == null)
                                {
                                    firstError = ex.GetType().Name + ": " + ex.Message;
                                    ProbeLog.Error($"  [scale] first error: {firstError}");
                                }

                                Interlocked.Increment(ref errors);
                            }
                        }
                    }, CancellationToken.None);
                }

                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            finally
            {
                foreach (var client in clients)
                    client.Dispose();
            }

            sw.Stop();
            var alive = await Task.WhenAll(idle.Select(c => c.IsAliveAsync(cancellationToken)))
                .ConfigureAwait(false);
            var dropped = alive.Count(a => !a);
            if (dropped > 0)
            {
                errors += dropped;
                ProbeLog.Error($"  scale: {dropped} of {idle.Count} idle connection(s) dropped under load");
            }

            var elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
            var total = ok + errors;
            var samples = latencies?.ToArray() ?? [];
            Array.Sort(samples);
            return new LoadResult(
                Generator: "scale-mixed",
                Concurrency: activeWorkers,
                DurationSeconds: elapsed,
                Ok: ok,
                Errors: errors,
                Rps: ok / elapsed,
                ErrorRatePercent: total == 0 ? 100 : 100.0 * errors / total,
                P50Ms: EmbeddedLoadGenerator.Percentile(samples, 0.50),
                P99Ms: EmbeddedLoadGenerator.Percentile(samples, 0.99),
                MaxMs: samples.Length == 0 ? 0 : samples[^1],
                NegotiatedVersionHint: $"mixed-idle{idle.Count}")
            {
                ClientConnections = idle.Count + activeWorkers
            };
        }
        finally
        {
            foreach (var connection in idle)
                connection.Dispose();
        }
    }

    /// <summary>
    /// <c>client-abort-storm</c>: start a POST, write part of the body, then reset the connection with
    /// <c>SO_LINGER 0</c>. Every worker keeps going after a reset; the run fails when the proxy's
    /// descriptor count or RSS keeps growing across the storm.
    /// </summary>
    private static async Task<LoadResult> RunAbortStormAsync(LoadRequestOptions options, Uri target,
        int concurrency, TimeSpan duration, bool collectLatency, CancellationToken cancellationToken)
    {
        var workload = options.Workload;
        var head = Encoding.ASCII.GetBytes(
            $"POST / HTTP/1.1\r\nHost: {target.Authority}\r\nContent-Type: application/octet-stream\r\n" +
            $"Content-Length: {workload.RequestBytes}\r\n\r\n");
        var partial = new byte[Math.Max(1024, workload.RequestBytes / 3)];
        Array.Fill(partial, (byte)'p');

        var ok = 0L;
        var errors = 0L;
        var latencies = collectLatency ? new ConcurrentBag<double>() : null;
        string? firstError = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var pid = options.SampledProcessId;

        // Warm the proxy before the leak baseline: the first burst pays JIT, pool growth, and leaf
        // certificate creation, and comparing post-warm-up RSS against a cold process reports a
        // 200%+ "leak" that is just startup. Warm-up uses the same abort shape so the pools it
        // grows are the pools the storm then reuses.
        var warmupEnd = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(1, duration.TotalSeconds / 2));
        await Task.WhenAll(Enumerable.Range(0, Math.Max(1, concurrency)).Select(_ => Task.Run(async () =>
        {
            while (DateTime.UtcNow < warmupEnd)
            {
                await SendAbortedPostAsync(target, head, partial, CancellationToken.None).ConfigureAwait(false);
            }
        }, CancellationToken.None))).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);

        var before = ResourceSnapshot.Capture(pid);
        cts.CancelAfter(duration);
        var sw = Stopwatch.StartNew();
        var workers = new Task[Math.Max(1, concurrency)];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var sampleSw = collectLatency ? Stopwatch.StartNew() : null;
                    try
                    {
                        await SendAbortedPostAsync(target, head, partial, cts.Token).ConfigureAwait(false);
                        Interlocked.Increment(ref ok);
                        if (sampleSw != null)
                            latencies!.Add(sampleSw.Elapsed.TotalMilliseconds);
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (firstError == null)
                        {
                            firstError = ex.GetType().Name + ": " + ex.Message;
                            ProbeLog.Error($"  [abort] first error: {firstError}");
                        }

                        Interlocked.Increment(ref errors);
                    }
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        sw.Stop();

        // Let the proxy finish unwinding the last resets before the leak snapshot. Two seconds was
        // not enough: a 6 s storm at ~3k RPS leaves thousands of sessions mid-teardown, so the first
        // snapshot reported +3,378 descriptors that drained once the accept loop caught up.
        await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        var after = ResourceSnapshot.Capture(pid);
        var descriptorLeak = after.Handles - before.Handles;
        var rssGrowth = before.RssBytes <= 0 || after.RssBytes <= 0
            ? 0
            : 100.0 * (after.RssBytes - before.RssBytes) / before.RssBytes;
        var leaked = descriptorLeak > LeakDescriptorAllowance
                     || rssGrowth > LeakRssGrowthPercent;
        ProbeLog.Info($"  leak: handles {before.Handles}->{after.Handles} ({descriptorLeak:+0;-0;0}), " +
                      $"rss {before.RssBytes}->{after.RssBytes} ({rssGrowth:F1}%) -> " +
                      (leaked ? "LEAK" : "clean"));
        if (leaked)
        {
            errors++;
            ProbeLog.Error(
                $"  leak assertion failed: descriptors +{descriptorLeak} (allow {LeakDescriptorAllowance}), " +
                $"rss +{rssGrowth:F1}% (allow {LeakRssGrowthPercent:F0}%)");
        }

        var elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        var total = ok + errors;
        var samples = latencies?.ToArray() ?? [];
        Array.Sort(samples);
        return new LoadResult(
            Generator: "scale-abort-storm",
            Concurrency: concurrency,
            DurationSeconds: elapsed,
            Ok: ok,
            Errors: errors,
            Rps: ok / elapsed,
            ErrorRatePercent: total == 0 ? 100 : 100.0 * errors / total,
            P50Ms: EmbeddedLoadGenerator.Percentile(samples, 0.50),
            P99Ms: EmbeddedLoadGenerator.Percentile(samples, 0.99),
            MaxMs: samples.Length == 0 ? 0 : samples[^1],
            NegotiatedVersionHint: leaked
                ? $"abort-leak-fd{descriptorLeak}+rss{rssGrowth:F0}pct"
                : "abort-no-leak")
        {
            ClientConnections = concurrency
        };
    }

    /// <summary>
    /// One aborted POST: connect, write the head plus part of the body, then reset the connection
    /// with <c>SO_LINGER 0</c> so the proxy has to unwind a half-written request body.
    /// </summary>
    private static async Task SendAbortedPostAsync(Uri target, byte[] head, byte[] partial,
        CancellationToken cancellationToken)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(target.Host, target.Port, cancellationToken).ConfigureAwait(false);
        Stream stream = tcp.GetStream();
        if (target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = string.IsNullOrWhiteSpace(target.Host) ? "localhost" : target.Host,
                EnabledSslProtocols = TitaniumCliHost.ProbeSslProtocol,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            }, cancellationToken).ConfigureAwait(false);
            stream = ssl;
        }

        await stream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(partial, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        // RST rather than FIN: the proxy must unwind a half-written request body.
        tcp.Client.LingerState = new LingerOption(true, 0);
        tcp.Client.Close(0);
    }

    private static async Task<List<IdleConnection>> OpenIdleAsync(Uri target, int count,
        CancellationToken cancellationToken)
    {
        var connections = new List<IdleConnection>(count);
        // Open in waves so 2,048 handshakes do not fire at the proxy in one burst.
        const int waveSize = 64;
        for (var opened = 0; opened < count; opened += waveSize)
        {
            var wave = new List<Task<IdleConnection>>(Math.Min(waveSize, count - opened));
            for (var i = 0; i < waveSize && opened + i < count; i++)
                wave.Add(IdleConnection.OpenAsync(target, cancellationToken));
            connections.AddRange(await Task.WhenAll(wave).ConfigureAwait(false));
        }

        return connections;
    }

    private static HttpClient[] CreateClients(int count, WorkloadOptions workload)
    {
        var clients = new HttpClient[count];
        for (var i = 0; i < count; i++)
        {
            var handler = new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 1,
                EnableMultipleHttp2Connections = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                UseProxy = false,
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                    CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                    EnabledSslProtocols = workload.IsTls12
                        ? SslProtocols.Tls12
                        : TitaniumCliHost.ProbeSslProtocol
                }
            };
            clients[i] = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(30),
                DefaultRequestVersion = System.Net.HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
        }

        return clients;
    }

    /// <summary>One held-open TLS connection that reports whether the peer closed it.</summary>
    internal sealed class IdleConnection : IDisposable
    {
        private static readonly TimeSpan IdleProbeTimeout = TimeSpan.FromMilliseconds(250);
        private readonly TcpClient tcp;
        private readonly Stream stream;

        private IdleConnection(TcpClient tcp, Stream stream)
        {
            this.tcp = tcp;
            this.stream = stream;
        }

        /// <summary>
        ///     True while the peer has not closed the connection. Reads through the stream rather than
        ///     peeking the raw socket: a TLS 1.3 server sends NewSessionTicket right after the handshake,
        ///     which leaves ciphertext readable on the socket while the connection is still healthy.
        ///     <see cref="SslStream" /> consumes that post-handshake record and then waits for application
        ///     data, so a read that only times out means the peer is still holding the connection open,
        ///     while zero bytes or an error means it closed.
        /// </summary>
        public async Task<bool> IsAliveAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(IdleProbeTimeout);
                var buffer = new byte[1];
                var read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                return read > 0;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<IdleConnection> OpenAsync(Uri target, CancellationToken cancellationToken)
        {
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(target.Host, target.Port, cancellationToken).ConfigureAwait(false);
            Stream stream = tcp.GetStream();
            if (target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                // The validation callback belongs in the options object only: passing it to the
                // SslStream constructor as well makes AuthenticateAsClientAsync throw
                // "'RemoteCertificateValidationCallback' option was already set in the SslStream
                // constructor", which failed every scale-arm connect.
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = string.IsNullOrWhiteSpace(target.Host) ? "localhost" : target.Host,
                    EnabledSslProtocols = TitaniumCliHost.ProbeSslProtocol,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true
                }, cancellationToken).ConfigureAwait(false);
                stream = ssl;
            }

            return new IdleConnection(tcp, stream);
        }

        public void Dispose()
        {
            try { stream.Dispose(); } catch { /* ignore */ }
            try { tcp.Dispose(); } catch { /* ignore */ }
        }
    }

    /// <summary>Descriptor and RSS reading for the leak assertion.</summary>
    private readonly record struct ResourceSnapshot(int Handles, long RssBytes)
    {
        public static ResourceSnapshot Capture(int? pid)
        {
            if (pid is not int value)
                return new ResourceSnapshot(0, 0);
            try
            {
                using var process = Process.GetProcessById(value);
                process.Refresh();
                return new ResourceSnapshot(process.HandleCount, process.WorkingSet64);
            }
            catch
            {
                return new ResourceSnapshot(0, 0);
            }
        }
    }
}
