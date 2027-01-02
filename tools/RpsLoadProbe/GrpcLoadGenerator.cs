using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using Grpc.Net.Client;
using Google.Protobuf;
using Titanium.Web.Proxy.RpsLoadProbe.GrpcEcho;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// gRPC load generator (RPC/s @ concurrency): unary, server-stream (eight messages plus trailers),
/// and duplex streaming, against the H2 TLS or h2c listener of the arm.
/// </summary>
internal static class GrpcLoadGenerator
{
    internal static SslProtocols ClientSslProtocolsFor(bool isMacOs) =>
        TitaniumCliHost.ProbeSslProtocolFor(tls12: false, isMacOs);

    public const string UnaryGeneratorName = "grpc-unary";

    public const string ServerStreamGeneratorName = "grpc-server-stream";

    public const string BidiStreamGeneratorName = "grpc-bidi-stream";

    /// <summary>Payload of every streamed 64 KiB message.</summary>
    internal const int StreamMessageBytes = 64 * 1024;

    /// <summary>Messages a streamed sample sends (duplex) or expects (server stream).</summary>
    internal const int StreamMessagesPerSample = 4;

    public static Task WarmupAsync(Uri target, int concurrency, TimeSpan duration,
        CancellationToken cancellationToken, WorkloadOptions? workload = null) =>
        RunAsync(target, concurrency, duration, collectLatency: false, cancellationToken, workload);

    public static Task<LoadResult> RunAsync(Uri target, int concurrency, TimeSpan duration,
        CancellationToken cancellationToken = default, WorkloadOptions? workload = null) =>
        RunAsync(target, concurrency, duration, collectLatency: true, cancellationToken, workload);

    private static async Task<LoadResult> RunAsync(Uri target, int concurrency, TimeSpan duration,
        bool collectLatency, CancellationToken cancellationToken, WorkloadOptions? workload)
    {
        workload ??= WorkloadOptions.ForGrpc();
        var mode = workload.GrpcMode;
        var connectionCount = EmbeddedLoadGenerator.ClientConnectionCount(System.Net.HttpVersion.Version20, concurrency);
        var channels = new GrpcChannel[connectionCount];
        var clients = new Echo.EchoClient[connectionCount];
        for (var c = 0; c < connectionCount; c++)
        {
            var handler = new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 1,
                EnableMultipleHttp2Connections = false,
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = ClientSslProtocolsFor(OperatingSystem.IsMacOS()),
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true
                }
            };
            channels[c] = GrpcChannel.ForAddress(target, new GrpcChannelOptions
            {
                HttpHandler = handler,
                DisposeHttpClient = true
            });
            clients[c] = new Echo.EchoClient(channels[c]);
        }

        var request = new EchoRequest { Message = "x", Blob = ByteString.Empty };
        var streamRequest = new EchoRequest
        {
            Message = "stream",
            Blob = ByteString.CopyFrom(BuildStreamBlob())
        };

        var ok = 0L;
        var errors = 0L;
        var latencies = collectLatency ? new ConcurrentBag<long>() : null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(duration);
        var sw = Stopwatch.StartNew();
        var workers = new Task[Math.Max(1, concurrency)];
        for (var i = 0; i < workers.Length; i++)
        {
            var client = clients[i % clients.Length];
            workers[i] = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var callSw = collectLatency ? Stopwatch.StartNew() : null;
                    try
                    {
                        switch (mode)
                        {
                            case GrpcCallMode.ServerStream:
                                await RunServerStreamSampleAsync(client, streamRequest, cts.Token)
                                    .ConfigureAwait(false);
                                break;
                            case GrpcCallMode.BidiStream:
                                await RunBidiStreamSampleAsync(client, streamRequest, cts.Token)
                                    .ConfigureAwait(false);
                                break;
                            default:
                                _ = await client.UnaryEchoAsync(request, cancellationToken: cts.Token)
                                    .ConfigureAwait(false);
                                break;
                        }

                        Interlocked.Increment(ref ok);
                        if (callSw != null)
                            latencies!.Add(callSw.ElapsedMilliseconds);
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (global::Grpc.Core.RpcException ex)
                        when (ex.StatusCode == global::Grpc.Core.StatusCode.Cancelled && cts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch
                    {
                        Interlocked.Increment(ref errors);
                    }
                }
            }, CancellationToken.None);
        }

        try
        {
            try
            {
                await Task.WhenAll(workers);
            }
            catch
            {
                // workers swallow; ignore aggregate
            }

            sw.Stop();
            var seconds = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
            var total = ok + errors;
            var samples = latencies?.ToArray() ?? [];
            Array.Sort(samples);

            return new LoadResult(
                GeneratorName(mode),
                concurrency,
                seconds,
                ok,
                errors,
                ok / seconds,
                total == 0 ? 100 : 100.0 * errors / total,
                Percentile(samples, 0.50),
                Percentile(samples, 0.99),
                samples.Length == 0 ? 0 : samples[^1],
                VersionHint(mode))
            {
                ClientConnections = connectionCount
            };
        }
        finally
        {
            foreach (var channel in channels)
                channel?.Dispose();
        }
    }

    internal static string GeneratorName(GrpcCallMode mode) => mode switch
    {
        GrpcCallMode.ServerStream => ServerStreamGeneratorName,
        GrpcCallMode.BidiStream => BidiStreamGeneratorName,
        _ => UnaryGeneratorName
    };

    private static string VersionHint(GrpcCallMode mode) => mode switch
    {
        GrpcCallMode.ServerStream => "h2-grpc-server-stream",
        GrpcCallMode.BidiStream => "h2-grpc-bidi-stream",
        _ => "h2-grpc"
    };

    private static byte[] BuildStreamBlob()
    {
        var blob = new byte[StreamMessageBytes];
        Array.Fill(blob, (byte)'g');
        return blob;
    }

    /// <summary>Server-stream sample: read every message plus the trailer, one RPC.</summary>
    private static async Task RunServerStreamSampleAsync(Echo.EchoClient client, EchoRequest request,
        CancellationToken cancellationToken)
    {
        using var call = client.ServerStreamEcho(request, cancellationToken: cancellationToken);
        var received = 0;
        while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
        {
            var message = call.ResponseStream.Current;
            if (message.Blob.Length != StreamMessageBytes)
                throw new InvalidOperationException($"short streamed message {message.Blob.Length}");
            received++;
        }

        if (received != EchoGrpcService.ServerStreamMessages)
            throw new InvalidOperationException(
                $"server stream delivered {received}/{EchoGrpcService.ServerStreamMessages} messages");
    }

    /// <summary>Duplex sample: write N messages and read each echo back while the stream stays open.</summary>
    private static async Task RunBidiStreamSampleAsync(Echo.EchoClient client, EchoRequest request,
        CancellationToken cancellationToken)
    {
        using var call = client.BidiEcho(cancellationToken: cancellationToken);
        var reader = Task.Run(async () =>
        {
            var echoed = 0;
            while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
                echoed++;
            return echoed;
        }, CancellationToken.None);

        for (var i = 0; i < StreamMessagesPerSample; i++)
            await call.RequestStream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        await call.RequestStream.CompleteAsync().ConfigureAwait(false);

        var echoedCount = await reader.ConfigureAwait(false);
        if (echoedCount != StreamMessagesPerSample)
            throw new InvalidOperationException(
                $"duplex stream echoed {echoedCount}/{StreamMessagesPerSample} messages");
    }

    private static double Percentile(long[] sortedMs, double p)
    {
        if (sortedMs.Length == 0)
            return 0;
        var idx = (int)Math.Clamp(Math.Ceiling(p * sortedMs.Length) - 1, 0, sortedMs.Length - 1);
        return sortedMs[idx];
    }
}
