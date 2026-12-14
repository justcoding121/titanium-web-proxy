using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Opaque-tunnel load generator: one echo round-trip through an HTTP/1.1 <c>CONNECT</c>, a SOCKS5
/// <c>CONNECT</c>, or a MASQUE <c>CONNECT-UDP</c> tunnel counts as one sample. The payload is
/// deliberately non-HTTP so the sample measures the relay, not an HTTP parse.
/// </summary>
internal static class TunnelLoadGenerator
{
    /// <summary>Bytes written into the tunnel for every sample.</summary>
    internal const int PayloadBytes = 512;

    internal static async Task WarmupAsync(LoadRequestOptions options, int concurrency, TimeSpan duration,
        CancellationToken cancellationToken) =>
        await RunAsync(options, concurrency, duration, collectLatency: false, cancellationToken);

    public static Task<LoadResult> RunAsync(LoadRequestOptions options, int concurrency, TimeSpan duration,
        CancellationToken cancellationToken = default) =>
        RunAsync(options, concurrency, duration, collectLatency: true, cancellationToken);

    private static async Task<LoadResult> RunAsync(LoadRequestOptions options, int concurrency, TimeSpan duration,
        bool collectLatency, CancellationToken cancellationToken)
    {
        var target = options.Target ?? throw new ArgumentException("Tunnel arms require a Target.");
        var tunnelTarget = options.TunnelTarget
            ?? throw new ArgumentException("Tunnel arms require TunnelTarget (host:port of the echo target).");
        var kind = options.Workload.TunnelKind;

        var payload = new byte[PayloadBytes];
        Array.Fill(payload, (byte)'t');
        var expected = payload.Length;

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
                ITunnel? tunnel = null;
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        var sampleSw = collectLatency ? Stopwatch.StartNew() : null;
                        try
                        {
                            if (tunnel is null || !tunnel.IsOpen)
                            {
                                if (tunnel is not null)
                                    await tunnel.DisposeAsync().ConfigureAwait(false);
                                tunnel = await OpenAsync(kind, target, tunnelTarget, cts.Token).ConfigureAwait(false);
                            }

                            var echoed = await tunnel.ExchangeAsync(payload, cts.Token).ConfigureAwait(false);
                            if (echoed != expected)
                                throw new InvalidOperationException($"short tunnel echo {echoed}/{expected}");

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
                                var detail = ex.ToString();
                                if (detail.Length > 500) detail = detail[..500];
                                firstError = detail;
                                ProbeLog.Error($"  [tunnel] first error: {firstError}");
                            }

                            Interlocked.Increment(ref errors);
                            if (sampleSw != null)
                                latencies!.Add(sampleSw.Elapsed.TotalMilliseconds);
                            await DisposeQuietlyAsync(tunnel).ConfigureAwait(false);
                            tunnel = null;
                        }
                    }
                }
                finally
                {
                    await DisposeQuietlyAsync(tunnel).ConfigureAwait(false);
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(workers);
        sw.Stop();

        var elapsed = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        var total = ok + errors;
        var samples = latencies?.ToArray() ?? [];
        Array.Sort(samples);
        return new LoadResult(
            Generator: GeneratorName(kind),
            Concurrency: concurrency,
            DurationSeconds: elapsed,
            Ok: ok,
            Errors: errors,
            Rps: ok / elapsed,
            ErrorRatePercent: total == 0 ? 100 : 100.0 * errors / total,
            P50Ms: EmbeddedLoadGenerator.Percentile(samples, 0.50),
            P99Ms: EmbeddedLoadGenerator.Percentile(samples, 0.99),
            MaxMs: samples.Length == 0 ? 0 : samples[^1],
            NegotiatedVersionHint: VersionHint(kind));
    }

    internal static string GeneratorName(TunnelKind kind) => kind switch
    {
        TunnelKind.HttpConnect => "h1-connect-tunnel",
        TunnelKind.Socks4 => "socks4-tunnel",
        TunnelKind.Socks5 => "socks5-tunnel",
        TunnelKind.MasqueConnectUdp => "masque-connect-udp",
        _ => "tunnel"
    };

    private static string VersionHint(TunnelKind kind) => kind switch
    {
        TunnelKind.HttpConnect => "h1.1-connect",
        TunnelKind.Socks4 => "socks4",
        TunnelKind.Socks5 => "socks5",
        TunnelKind.MasqueConnectUdp => "h2-connect-udp",
        _ => "tunnel"
    };

    private static Task<ITunnel> OpenAsync(TunnelKind kind, Uri target, IPEndPoint tunnelTarget,
        CancellationToken cancellationToken) => kind switch
    {
        TunnelKind.HttpConnect => HttpConnectTunnel.OpenAsync(target, tunnelTarget, cancellationToken),
        TunnelKind.Socks4 => Socks4Tunnel.OpenAsync(target, tunnelTarget, cancellationToken),
        TunnelKind.Socks5 => Socks5Tunnel.OpenAsync(target, tunnelTarget, cancellationToken),
        TunnelKind.MasqueConnectUdp => MasqueTunnel.OpenAsync(target, tunnelTarget, cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static async Task DisposeQuietlyAsync(ITunnel? tunnel)
    {
        if (tunnel is null)
            return;
        try
        {
            await tunnel.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // teardown is best-effort
        }
    }

    private interface ITunnel : IAsyncDisposable
    {
        bool IsOpen { get; }

        ValueTask<int> ExchangeAsync(byte[] payload, CancellationToken cancellationToken);
    }

    /// <summary>HTTP/1.1 <c>CONNECT</c> tunnel over cleartext TCP to the proxy listener.</summary>
    private sealed class HttpConnectTunnel : ITunnel
    {
        private readonly TcpClient tcp;
        private readonly NetworkStream stream;
        private readonly byte[] readBuffer = new byte[8192];
        private int readLength;

        private HttpConnectTunnel(TcpClient tcp, NetworkStream stream)
        {
            this.tcp = tcp;
            this.stream = stream;
        }

        public bool IsOpen => tcp.Connected;

        public static async Task<ITunnel> OpenAsync(Uri target, IPEndPoint tunnelTarget,
            CancellationToken cancellationToken)
        {
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(target.Host, target.Port, cancellationToken).ConfigureAwait(false);
            var stream = tcp.GetStream();
            var authority = $"{tunnelTarget.Address}:{tunnelTarget.Port}";
            var request = Encoding.ASCII.GetBytes(
                $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");
            await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var tunnel = new HttpConnectTunnel(tcp, stream);
            var statusLine = await tunnel.ReadStatusLineAsync(cancellationToken).ConfigureAwait(false);
            if (!statusLine.Contains(" 200", StringComparison.Ordinal))
                throw new InvalidOperationException($"CONNECT status line '{statusLine}' (want 200).");
            return tunnel;
        }

        private async Task<string> ReadStatusLineAsync(CancellationToken cancellationToken)
        {
            var buffer = new byte[1];
            var line = new StringBuilder();
            while (line.Length < 512)
            {
                var n = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (n == 0)
                    throw new EndOfStreamException("proxy closed before the CONNECT response.");
                line.Append((char)buffer[0]);
                if (line.Length >= 2 && line[^2] == '\r' && line[^1] == '\n')
                    break;
            }

            // Drain the rest of the response head (headers end with an empty line).
            var head = new StringBuilder();
            while (head.Length < 8192)
            {
                var n = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (n == 0)
                    break;
                head.Append((char)buffer[0]);
                if (head.Length >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n')
                    break;
                if (head.Length >= 2 && head[^2] == '\r' && head[^1] == '\n')
                    break;
            }

            return line.ToString();
        }

        public async ValueTask<int> ExchangeAsync(byte[] payload, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            var filled = 0;
            while (filled < payload.Length)
            {
                if (readLength == 0)
                {
                    readLength = await stream.ReadAsync(readBuffer, cancellationToken).ConfigureAwait(false);
                    if (readLength == 0)
                        throw new EndOfStreamException("tunnel closed during echo.");
                }

                var take = Math.Min(readLength, payload.Length - filled);
                filled += take;
                readLength -= take;
                if (readLength > 0)
                    Buffer.BlockCopy(readBuffer, take, readBuffer, 0, readLength);
            }

            return filled;
        }

        public ValueTask DisposeAsync()
        {
            stream.Dispose();
            tcp.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>SOCKS5 <c>CONNECT</c> (no authentication) to the opaque echo target.</summary>
    private sealed class Socks5Tunnel : ITunnel
    {
        private readonly TcpClient tcp;
        private readonly NetworkStream stream;
        private readonly byte[] readBuffer = new byte[8192];
        private int readLength;

        private Socks5Tunnel(TcpClient tcp, NetworkStream stream)
        {
            this.tcp = tcp;
            this.stream = stream;
        }

        public bool IsOpen => tcp.Connected;

        public static async Task<ITunnel> OpenAsync(Uri target, IPEndPoint tunnelTarget,
            CancellationToken cancellationToken)
        {
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(target.Host, target.Port, cancellationToken).ConfigureAwait(false);
            var stream = tcp.GetStream();

            // Greeting: one method, "no authentication".
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, cancellationToken).ConfigureAwait(false);
            var greeting = new byte[2];
            await ReadExactAsync(stream, greeting, cancellationToken).ConfigureAwait(false);
            if (greeting[0] != 0x05 || greeting[1] != 0x00)
                throw new InvalidOperationException(
                    $"SOCKS5 method reply 0x{greeting[0]:x2}0x{greeting[1]:x2} (want 05 00).");

            var address = tunnelTarget.Address.GetAddressBytes();
            var request = new byte[4 + address.Length + 2];
            request[0] = 0x05; // version
            request[1] = 0x01; // CONNECT
            request[2] = 0x00; // reserved
            request[3] = tunnelTarget.AddressFamily == AddressFamily.InterNetwork ? (byte)0x01 : (byte)0x04;
            address.CopyTo(request, 4);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4 + address.Length), (ushort)tunnelTarget.Port);
            await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var reply = new byte[4];
            await ReadExactAsync(stream, reply, cancellationToken).ConfigureAwait(false);
            if (reply[1] != 0x00)
                throw new InvalidOperationException($"SOCKS5 CONNECT reply code 0x{reply[1]:x2} (want 00).");
            var boundLength = reply[3] switch
            {
                0x01 => 4,
                0x04 => 16,
                0x03 => throw new NotSupportedException("SOCKS5 bound address must not use a domain name."),
                _ => throw new InvalidOperationException($"SOCKS5 bound address type 0x{reply[3]:x2}.")
            };
            await ReadExactAsync(stream, new byte[boundLength + 2], cancellationToken).ConfigureAwait(false);

            return new Socks5Tunnel(tcp, stream);
        }

        public async ValueTask<int> ExchangeAsync(byte[] payload, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            var filled = 0;
            while (filled < payload.Length)
            {
                if (readLength == 0)
                {
                    readLength = await stream.ReadAsync(readBuffer, cancellationToken).ConfigureAwait(false);
                    if (readLength == 0)
                        throw new EndOfStreamException("tunnel closed during echo.");
                }

                var take = Math.Min(readLength, payload.Length - filled);
                filled += take;
                readLength -= take;
                if (readLength > 0)
                    Buffer.BlockCopy(readBuffer, take, readBuffer, 0, readLength);
            }

            return filled;
        }

        public ValueTask DisposeAsync()
        {
            stream.Dispose();
            tcp.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>SOCKS4 <c>CONNECT</c> (no authentication) to the opaque echo target.</summary>
    private sealed class Socks4Tunnel : ITunnel
    {
        private readonly TcpClient tcp;
        private readonly NetworkStream stream;
        private readonly byte[] readBuffer = new byte[8192];
        private int readLength;

        private Socks4Tunnel(TcpClient tcp, NetworkStream stream)
        {
            this.tcp = tcp;
            this.stream = stream;
        }

        public bool IsOpen => tcp.Connected;

        public static async Task<ITunnel> OpenAsync(Uri target, IPEndPoint tunnelTarget,
            CancellationToken cancellationToken)
        {
            if (tunnelTarget.AddressFamily != AddressFamily.InterNetwork)
                throw new InvalidOperationException("SOCKS4 tunnel target must be IPv4.");

            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(target.Host, target.Port, cancellationToken).ConfigureAwait(false);
            var stream = tcp.GetStream();

            var request = new byte[9];
            request[0] = 0x04;
            request[1] = 0x01;
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), (ushort)tunnelTarget.Port);
            tunnelTarget.Address.GetAddressBytes().CopyTo(request, 4);
            await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            var reply = new byte[8];
            await ReadExactAsync(stream, reply, cancellationToken).ConfigureAwait(false);
            if (reply[1] != 90)
                throw new InvalidOperationException($"SOCKS4 CONNECT reply code {reply[1]} (want 90).");

            return new Socks4Tunnel(tcp, stream);
        }

        public async ValueTask<int> ExchangeAsync(byte[] payload, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            var filled = 0;
            while (filled < payload.Length)
            {
                if (readLength == 0)
                {
                    readLength = await stream.ReadAsync(readBuffer, cancellationToken).ConfigureAwait(false);
                    if (readLength == 0)
                        throw new EndOfStreamException("tunnel closed during echo.");
                }

                var take = Math.Min(readLength, payload.Length - filled);
                filled += take;
                readLength -= take;
                if (readLength > 0)
                    Buffer.BlockCopy(readBuffer, take, readBuffer, 0, readLength);
            }

            return filled;
        }

        public ValueTask DisposeAsync()
        {
            stream.Dispose();
            tcp.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// MASQUE <c>CONNECT-UDP</c> (RFC 9298) over an HTTP/2 TLS listener: one DATAGRAM capsule in,
    /// one echo capsule out per sample.
    /// </summary>
    private sealed class MasqueTunnel : ITunnel
    {
        private readonly TcpClient tcp;
        private readonly SslStream ssl;
        private readonly Titanium.Web.Proxy.Http2.Hpack.Encoder encoder = new(4096);
        private readonly Titanium.Web.Proxy.Http2.Hpack.Decoder decoder = new(4096, 8192);
        private readonly byte[] frameScratch = new byte[1024];
        private readonly byte[] capsuleScratch = new byte[16 * 1024];
        private int streamId;

        private MasqueTunnel(TcpClient tcp, SslStream ssl, int streamId)
        {
            this.tcp = tcp;
            this.ssl = ssl;
            this.streamId = streamId;
        }

        public bool IsOpen => tcp.Connected;

        public static async Task<ITunnel> OpenAsync(Uri target, IPEndPoint tunnelTarget,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(target.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("MASQUE requires an https:// listener.");

            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(target.Host, target.Port, cancellationToken).ConfigureAwait(false);
            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = string.IsNullOrWhiteSpace(target.Host) ? "localhost" : target.Host,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            }, cancellationToken).ConfigureAwait(false);

            await ssl.WriteAsync(Http2Helper.ConnectionPreface, cancellationToken).ConfigureAwait(false);
            var tunnel = new MasqueTunnel(tcp, ssl, streamId: 1);
            // The default 64 KiB window is spent during warmup, so the measure window then sees
            // zero completed echoes. Open both windows wide before the first datagram.
            var settings = new byte[6];
            settings[1] = 4;
            BinaryPrimitives.WriteInt32BigEndian(settings.AsSpan(2), 16_777_215);
            await tunnel.WriteFrameAsync(Http2FrameType.Settings, 0, 0, settings, cancellationToken)
                .ConfigureAwait(false);
            var window = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(window, 16_777_215);
            await tunnel.WriteFrameAsync(Http2FrameType.WindowUpdate, 0, 0, window, cancellationToken)
                .ConfigureAwait(false);
            await tunnel.DrainPeerSettingsAsync(cancellationToken).ConfigureAwait(false);
            await tunnel.OpenTunnelAsync(tunnelTarget, cancellationToken).ConfigureAwait(false);
            return tunnel;
        }

        private async Task OpenTunnelAsync(IPEndPoint tunnelTarget, CancellationToken cancellationToken)
        {
            var host = tunnelTarget.AddressFamily == AddressFamily.InterNetworkV6
                ? "::1"
                : tunnelTarget.Address.ToString();
            var authority = tunnelTarget.Port == 0 ? host : $"{host}:{tunnelTarget.Port}";
            var path = $"/.well-known/masque/udp/{host}/{tunnelTarget.Port}/";
            var headers = EncodeHeaders(
            [
                (":method", "CONNECT"),
                (":protocol", "connect-udp"),
                (":scheme", "https"),
                (":authority", authority),
                (":path", path)
            ],
            [
                ("capsule-protocol", "?1")
            ]);

            await WriteFrameAsync(Http2FrameType.Headers, streamId, Http2FrameFlag.EndHeaders, headers,
                cancellationToken).ConfigureAwait(false);

            string? status = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                await MaybeAckAsync(frame, cancellationToken).ConfigureAwait(false);
                if (frame.Type == Http2FrameType.Headers && frame.StreamId == streamId)
                {
                    status = DecodeHeaders(frame.Payload).FirstOrDefault(h => h.Name == ":status").Value;
                    break;
                }

                if (frame.Type == Http2FrameType.RstStream && frame.StreamId == streamId)
                    throw new InvalidOperationException("RST_STREAM opening the CONNECT-UDP tunnel.");
            }

            if (status != "200")
                throw new InvalidOperationException($"CONNECT-UDP status {status ?? "(none)"} (want 200).");
        }

        public async ValueTask<int> ExchangeAsync(byte[] payload, CancellationToken cancellationToken)
        {
            var written = CapsuleWriter.WriteDatagram(capsuleScratch, payload);
            await WriteFrameAsync(Http2FrameType.Data, streamId, 0,
                capsuleScratch.AsSpan(0, written).ToArray(), cancellationToken).ConfigureAwait(false);

            var echoed = 0;
            while (echoed < payload.Length && !cancellationToken.IsCancellationRequested)
            {
                var frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                await MaybeAckAsync(frame, cancellationToken).ConfigureAwait(false);
                if (frame.Type == Http2FrameType.RstStream && frame.StreamId == streamId)
                    throw new InvalidOperationException("RST_STREAM during the CONNECT-UDP echo.");
                if (frame.Type != Http2FrameType.Data || frame.StreamId != streamId || frame.Payload.Length == 0)
                    continue;

                // A DATA frame carries a run of capsules; count the DATAGRAM payload it delivered.
                var span = frame.Payload.AsSpan();
                while (span.Length > 0)
                {
                    if (!CapsuleWriter.TryRead(span, out var capsuleType, out var capsulePayload, out var consumed))
                        break;
                    span = span[consumed..];
                    if (capsuleType == CapsuleWriter.DatagramType
                    && capsulePayload.Length > 0
                    && capsulePayload[0] == 0)
                    echoed += capsulePayload.Length - 1;
                }
            }

            return echoed;
        }

        private byte[] EncodeHeaders(IEnumerable<(string Name, string Value)> pseudo,
            IEnumerable<(string Name, string Value)> headers)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);
            foreach (var (name, value) in pseudo)
            {
                encoder.EncodeHeader(writer, name.GetByteString(), value.GetByteString(), false,
                    HpackUtil.IndexType.None, false);
            }

            foreach (var (name, value) in headers)
                encoder.EncodeHeader(writer, name.GetByteString(), value.GetByteString());
            return ms.ToArray();
        }

        private List<(string Name, string Value)> DecodeHeaders(byte[] compressed)
        {
            var listener = new RecordingHeaderListener();
            decoder.Decode(compressed, listener);
            decoder.EndHeaderBlock();
            return listener.Headers;
        }

        private async Task DrainPeerSettingsAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var frame = await ReadFrameAsync(linked.Token).ConfigureAwait(false);
                    await MaybeAckAsync(frame, cancellationToken).ConfigureAwait(false);
                    if (frame.Type == Http2FrameType.Settings && (frame.Flags & Http2FrameFlag.Ack) == 0)
                        return;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A peer that never sends SETTINGS still accepts the tunnel; continue.
            }
        }

        private async Task MaybeAckAsync(Frame frame, CancellationToken cancellationToken)
        {
            if (frame.Type == Http2FrameType.Settings && (frame.Flags & Http2FrameFlag.Ack) == 0)
                await WriteFrameAsync(Http2FrameType.Settings, 0, Http2FrameFlag.Ack, [], cancellationToken)
                    .ConfigureAwait(false);
            else if (frame.Type == Http2FrameType.Ping && (frame.Flags & Http2FrameFlag.Ack) == 0)
                await WriteFrameAsync(Http2FrameType.Ping, 0, Http2FrameFlag.Ack, frame.Payload, cancellationToken)
                    .ConfigureAwait(false);
        }

        private async Task WriteFrameAsync(Http2FrameType type, int frameStreamId, Http2FrameFlag flags,
            byte[] payload, CancellationToken cancellationToken)
        {
            var total = 9 + payload.Length;
            if (frameScratch.Length < total)
                throw new InvalidOperationException($"MASQUE frame of {total} bytes exceeds the scratch buffer.");
            frameScratch[0] = (byte)((payload.Length >> 16) & 0xff);
            frameScratch[1] = (byte)((payload.Length >> 8) & 0xff);
            frameScratch[2] = (byte)(payload.Length & 0xff);
            frameScratch[3] = (byte)type;
            frameScratch[4] = (byte)flags;
            frameScratch[5] = (byte)((frameStreamId >> 24) & 0x7f);
            frameScratch[6] = (byte)((frameStreamId >> 16) & 0xff);
            frameScratch[7] = (byte)((frameStreamId >> 8) & 0xff);
            frameScratch[8] = (byte)(frameStreamId & 0xff);
            if (payload.Length > 0)
                payload.AsSpan().CopyTo(frameScratch.AsSpan(9));
            await ssl.WriteAsync(frameScratch.AsMemory(0, total), cancellationToken).ConfigureAwait(false);
            await ssl.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task<Frame> ReadFrameAsync(CancellationToken cancellationToken)
        {
            var header = new byte[9];
            await ReadExactAsync(ssl, header, cancellationToken).ConfigureAwait(false);
            var length = (header[0] << 16) + (header[1] << 8) + header[2];
            var type = (Http2FrameType)header[3];
            var flags = (Http2FrameFlag)header[4];
            var frameStreamId = ((header[5] & 0x7f) << 24) + (header[6] << 16) + (header[7] << 8) + header[8];
            var payload = length == 0 ? [] : new byte[length];
            if (length > 0)
                await ReadExactAsync(ssl, payload, cancellationToken).ConfigureAwait(false);
            return new Frame(type, frameStreamId, flags, payload);
        }

        public ValueTask DisposeAsync()
        {
            ssl.Dispose();
            tcp.Dispose();
            return ValueTask.CompletedTask;
        }

        private sealed class RecordingHeaderListener : IHeaderListener
        {
            public List<(string Name, string Value)> Headers { get; } = [];

            public void AddHeader(ByteString name, ByteString value, bool sensitive) =>
                Headers.Add((name.GetString(), value.GetString()));
        }

        private readonly record struct Frame(Http2FrameType Type, int StreamId, Http2FrameFlag Flags, byte[] Payload);
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken)
                .ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("peer closed the tunnel.");
            offset += n;
        }
    }
}

/// <summary>RFC 9298 capsule framing (varint type, varint length, payload) for the MASQUE arm.</summary>
internal static class CapsuleWriter
{
    /// <summary>Capsule type of one UDP DATAGRAM payload.</summary>
    public const long DatagramType = 0x00;

    /// <summary>Largest varint this writer emits (four-byte form).</summary>
    public const int MaxVarintBytes = 4;

    public static int WriteDatagram(Span<byte> destination, ReadOnlySpan<byte> payload)
    {
        // RFC 9297 DATAGRAM body is a context-id varint plus the UDP payload. Context 0 is one byte.
        var bodyLength = 1 + payload.Length;
        var offset = WriteVarint(destination, DatagramType);
        offset += WriteVarint(destination[offset..], bodyLength);
        destination[offset++] = 0;
        payload.CopyTo(destination[offset..]);
        return offset + payload.Length;
    }

    public static int WriteVarint(Span<byte> destination, long value)
    {
        if (value < 0 || value > 0x3FFFFFFF)
            throw new ArgumentOutOfRangeException(nameof(value), "Capsule varint must fit in four bytes.");
        if (value < 0x40)
        {
            destination[0] = (byte)value;
            return 1;
        }

        if (value < 0x4000)
        {
            destination[0] = (byte)(0x40 | (value >> 8));
            destination[1] = (byte)value;
            return 2;
        }

        if (value < 0x400000)
        {
            destination[0] = (byte)(0x80 | (value >> 16));
            destination[1] = (byte)(value >> 8);
            destination[2] = (byte)value;
            return 3;
        }

        destination[0] = (byte)(0xC0 | (value >> 24));
        destination[1] = (byte)(value >> 16);
        destination[2] = (byte)(value >> 8);
        destination[3] = (byte)value;
        return 4;
    }

    public static bool TryRead(ReadOnlySpan<byte> source, out long type, out ReadOnlySpan<byte> payload,
        out int consumed)
    {
        type = 0;
        payload = default;
        consumed = 0;
        if (!TryReadVarint(source, out type, out var typeBytes))
            return false;
        if (!TryReadVarint(source[typeBytes..], out var length, out var lengthBytes))
            return false;
        var payloadStart = typeBytes + lengthBytes;
        if (length < 0 || source.Length - payloadStart < length)
            return false;
        payload = source.Slice(payloadStart, (int)length);
        consumed = payloadStart + (int)length;
        return true;
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> source, out long value, out int consumed)
    {
        value = 0;
        consumed = 0;
        if (source.Length == 0)
            return false;
        var prefix = source[0] >> 6;
        var length = 1 << prefix;
        if (source.Length < length)
            return false;
        value = source[0] & 0x3F;
        for (var i = 1; i < length; i++)
            value = (value << 8) | source[i];
        consumed = length;
        return true;
    }
}
