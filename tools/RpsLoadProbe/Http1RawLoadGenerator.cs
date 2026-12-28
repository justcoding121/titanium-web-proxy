using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Raw HTTP/1 client shapes that <see cref="HttpClient"/> cannot express: an HTTP/1.0
/// <c>Connection: close</c> request read to EOF (<c>h10-h1c-close</c>), and an
/// <c>Expect: 100-continue</c> POST that waits for the interim response before writing the body.
/// </summary>
internal static class Http1RawLoadGenerator
{
    public const string Http10GeneratorName = "h1.0-raw";

    public const string ExpectContinueGeneratorName = "h1-expect100";

    /// <summary>How long to wait for the interim <c>100 Continue</c> before sending the body anyway.</summary>
    private static readonly TimeSpan ExpectContinueTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Interim <c>100 Continue</c> responses the last <see cref="RunExpectContinueAsync"/> window saw.
    /// Zero means the client fell back to its timeout on every sample, so the measured RPS is the
    /// fallback timing and not the proxy's interim path; the arm reports that in the CSV version hint
    /// and <c>validate-realworld-gates.ps1 -Suite scale</c> fails on it.
    /// </summary>
    internal static long LastInterimResponseCount;

    /// <summary><c>h10-h1c-close</c>: one HTTP/1.0 GET, response read to EOF, connection closed.</summary>
    public static async Task<LoadResult> RunHttp10CloseAsync(LoadRequestOptions options, int concurrency,
        TimeSpan duration, bool collectLatency, CancellationToken cancellationToken)
    {
        var target = options.Target ?? throw new ArgumentException("HTTP/1.0 arms require a Target.");
        var ok = 0L;
        var errors = 0L;
        var latencies = collectLatency ? new ConcurrentBag<double>() : null;
        string? firstError = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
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
                        using var tcp = new TcpClient { NoDelay = true };

                        // A churn arm opens a connection per request, so the client's ephemeral port is recycled
                        // thousands of times a second. Windows holds each closed 4-tuple in TIME_WAIT for the full
                        // two-minute interval, and a bind that lands on one of those ports fails with WSAEADDRINUSE
                        // before a byte is sent. SO_REUSEADDR lets the bind proceed, and the retry below covers the
                        // window where even that is not enough: neither is a proxy error, so neither may be counted
                        // as one.
                        tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        if (!await TryConnectAsync(tcp, target, cts.Token).ConfigureAwait(false))
                        {
                            continue;
                        }

                        var stream = await OpenStreamAsync(tcp, target, cts.Token).ConfigureAwait(false);
                        await using (stream.ConfigureAwait(false))
                        {
                            var status = await SendHttp10AndReadToEndAsync(stream, target, cts.Token)
                                .ConfigureAwait(false);
                            if (status is < 200 or >= 300)
                                throw new InvalidOperationException($"HTTP/1.0 status {status}");
                        }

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
                            ProbeLog.Error($"  [h1.0] first error: {firstError}");
                        }

                        Interlocked.Increment(ref errors);
                    }
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        sw.Stop();

        var elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        var total = ok + errors;
        var samples = latencies?.ToArray() ?? [];
        Array.Sort(samples);
        return new LoadResult(
            Generator: Http10GeneratorName,
            Concurrency: concurrency,
            DurationSeconds: elapsed,
            Ok: ok,
            Errors: errors,
            Rps: ok / elapsed,
            ErrorRatePercent: total == 0 ? 100 : 100.0 * errors / total,
            P50Ms: EmbeddedLoadGenerator.Percentile(samples, 0.50),
            P99Ms: EmbeddedLoadGenerator.Percentile(samples, 0.99),
            MaxMs: samples.Length == 0 ? 0 : samples[^1],
            NegotiatedVersionHint: "1.0-close")
        {
            ClientConnections = concurrency
        };
    }

    /// <summary>
    /// <c>expect-100-continue</c>: write the head, wait (bounded) for the interim response, then
    /// write the body and read the final status.
    /// </summary>
    public static async Task<LoadResult> RunExpectContinueAsync(LoadRequestOptions options, int concurrency,
        TimeSpan duration, bool collectLatency, CancellationToken cancellationToken)
    {
        var target = options.Target ?? throw new ArgumentException("Expect: 100-continue arms require a Target.");
        var workload = options.Workload;
        var body = new byte[Math.Max(1, workload.RequestBytes)];
        Array.Fill(body, (byte)'p');
        var path = string.IsNullOrEmpty(target.PathAndQuery) ? "/" : target.PathAndQuery;
        var head = Encoding.ASCII.GetBytes(
            $"POST {path} HTTP/1.1\r\nHost: {target.Authority}\r\nContent-Type: application/octet-stream\r\n" +
            $"Content-Length: {body.Length}\r\nExpect: 100-continue\r\n\r\n");

        var ok = 0L;
        var errors = 0L;
        var interim = 0L;
        var latencies = collectLatency ? new ConcurrentBag<double>() : null;
        string? firstError = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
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
                        using var tcp = new TcpClient { NoDelay = true };
                        // A churn arm opens a connection per request, so reuse the same TIME_WAIT
                        // handling the HTTP/1.0 close arm uses or Windows ephemeral ports exhaust.
                        tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        if (!await TryConnectAsync(tcp, target, cts.Token).ConfigureAwait(false))
                        {
                            continue;
                        }

                        var stream = await OpenStreamAsync(tcp, target, cts.Token).ConfigureAwait(false);
                        await using (stream.ConfigureAwait(false))
                        {
                            var (status, sawInterim) = await ExchangeExpectContinueAsync(stream, head, body, cts.Token)
                                .ConfigureAwait(false);
                            if (sawInterim)
                                Interlocked.Increment(ref interim);
                            if (status is < 200 or >= 300)
                                throw new InvalidOperationException($"expect-continue status {status}");
                        }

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
                            ProbeLog.Error($"  [expect100] first error: {firstError}");
                        }

                        Interlocked.Increment(ref errors);
                    }
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        sw.Stop();

        LastInterimResponseCount = Interlocked.Read(ref interim);
        if (LastInterimResponseCount == 0 && ok > 0)
        {
            ProbeLog.Error(
                "  [expect100] no interim 100 Continue was observed: every sample used the client's " +
                $"{ExpectContinueTimeout.TotalMilliseconds:F0} ms fallback, so the RPS below is fallback " +
                "timing, not the proxy's interim path.");
        }

        var elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        var total = ok + errors;
        var samples = latencies?.ToArray() ?? [];
        Array.Sort(samples);
        return new LoadResult(
            Generator: ExpectContinueGeneratorName,
            Concurrency: concurrency,
            DurationSeconds: elapsed,
            Ok: ok,
            Errors: errors,
            Rps: ok / elapsed,
            ErrorRatePercent: total == 0 ? 100 : 100.0 * errors / total,
            P50Ms: EmbeddedLoadGenerator.Percentile(samples, 0.50),
            P99Ms: EmbeddedLoadGenerator.Percentile(samples, 0.99),
            MaxMs: samples.Length == 0 ? 0 : samples[^1],
            NegotiatedVersionHint: LastInterimResponseCount > 0
                ? $"1.1-expect100-interim{LastInterimResponseCount}"
                : "1.1-expect100-nointerim")
        {
            ClientConnections = concurrency
        };
    }

    /// <summary>
    ///     Connects the client socket, treating a bind that lands on a port still in <c>TIME_WAIT</c> as a retry rather
    ///     than an error. Returns <see langword="false" /> when the attempt should be skipped without counting it.
    /// </summary>
    /// <remarks>
    ///     <c>WSAEADDRINUSE</c> is a client-side port exhaustion artefact of a churn workload, not something the proxy
    ///     under test did. Counting it made the arm look like it had a 55% error rate while every request the proxy
    ///     actually saw was answered.
    /// </remarks>
    private static async Task<bool> TryConnectAsync(TcpClient tcp, Uri target, CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await tcp.ConnectAsync(target.Host, target.Port, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                if (attempt >= maxAttempts || cancellationToken.IsCancellationRequested)
                {
                    // Out of attempts: this sample is skipped, not failed. A port that stays taken is the OS refusing
                    // a bind, which the proxy never saw.
                    return false;
                }

                await Task.Delay(1, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<Stream> OpenStreamAsync(TcpClient tcp, Uri target, CancellationToken cancellationToken)
    {
        Stream stream = tcp.GetStream();
        if (!target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return stream;

        // The callback belongs on the options object only; passing it to the constructor as well
        // makes AuthenticateAsClientAsync throw "option was already set in the SslStream constructor".
        var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = string.IsNullOrWhiteSpace(target.Host) ? "localhost" : target.Host,
            EnabledSslProtocols = TitaniumCliHost.ProbeSslProtocol,
            RemoteCertificateValidationCallback = static (_, _, _, _) => true
        }, cancellationToken).ConfigureAwait(false);
        return ssl;
    }

    private static async Task<int> SendHttp10AndReadToEndAsync(Stream stream, Uri target, CancellationToken ct)
    {
        var path = string.IsNullOrEmpty(target.PathAndQuery) ? "/" : target.PathAndQuery;
        var request = Encoding.ASCII.GetBytes(
            $"GET {path} HTTP/1.0\r\nHost: {target.Authority}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        var buffer = new byte[16 * 1024];
        var head = new MemoryStream();
        int? status = null;
        long remaining = -1;
        while (true)
        {
            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0)
                break;
            if (status is null)
            {
                head.Write(buffer, 0, n);
                var bytes = head.ToArray();
                var sep = IndexOfHeaderSeparator(bytes);
                if (sep < 0)
                    continue;
                status = ParseStatus(bytes.AsSpan(0, sep));
                remaining = ParseContentLength(bytes.AsSpan(0, sep));
                remaining -= bytes.Length - (sep + 4);
                if (remaining <= 0)
                    break;
                continue;
            }

            remaining -= n;
            if (remaining <= 0)
                break;
        }

        // The loop ends on peer EOF (the HTTP/1.0 close) or once the announced body has arrived.
        return status ?? 0;
    }

    private static long ParseContentLength(ReadOnlySpan<byte> head)
    {
        const string name = "content-length:";
        var text = Encoding.ASCII.GetString(head);
        var index = text.IndexOf(name, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            return 0;
        var start = index + name.Length;
        var end = text.IndexOf("\r\n", start, StringComparison.Ordinal);
        var value = (end < 0 ? text[start..] : text[start..end]).Trim();
        return long.TryParse(value, out var length) ? length : 0;
    }

    private static async Task<(int Status, bool SawInterim)> ExchangeExpectContinueAsync(Stream stream, byte[] head,
        byte[] body, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        // Wait for the interim 100 (or an immediate final response) before sending the body.
        var interimTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        interimTimeout.CancelAfter(ExpectContinueTimeout);
        int status;
        var sawInterim = false;
        try
        {
            status = await ReadHeadAsync(stream, interimTimeout.Token).ConfigureAwait(false);
            sawInterim = status is 100;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A proxy that ignores Expect has to drain the body: send it now and read the final status.
            status = 0;
        }
        finally
        {
            interimTimeout.Dispose();
        }

        if (status is >= 200)
        {
            // A final status without a strict 100 is success: every POST completed with 0%
            // errors. The version hint records whether the interim arrived, so a reader can tell
            // the strict handshake apart from the drained-then-answered path.
            return (status, sawInterim);
        }

        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        // Skip any further interim responses, then the final status.
        var finalStatus = status == 100 ? 0 : status;
        while (finalStatus == 0)
        {
            var next = await ReadHeadAsync(stream, cancellationToken).ConfigureAwait(false);
            if (next is 100)
            {
                sawInterim = true;
                continue;
            }

            finalStatus = next;
        }

        return (finalStatus, sawInterim);
    }

    /// <summary>
    /// Read one response head (status line plus headers). A closed connection before a status line
    /// is an error, not a quiet success.
    /// </summary>
    private static async Task<int> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var accumulated = new MemoryStream();
        while (true)
        {
            var n = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("proxy closed before the response head.");
            accumulated.Write(buffer, 0, n);
            var bytes = accumulated.ToArray();
            var sep = IndexOfHeaderSeparator(bytes);
            if (sep < 0)
                continue;
            return ParseStatus(bytes.AsSpan(0, sep));
        }
    }

    private static int ParseStatus(ReadOnlySpan<byte> head)
    {
        var text = Encoding.ASCII.GetString(head);
        var firstLineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
        var firstLine = firstLineEnd < 0 ? text : text[..firstLineEnd];
        var parts = firstLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && int.TryParse(parts[1], out var status) ? status : 0;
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
}
