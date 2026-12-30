using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Abstractions.Scripting;
using Titanium.Web.Proxy.Certificates;
using Titanium.Web.Proxy.Clusters;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    private readonly record struct TlsTerminateHop
    {
        internal readonly string Route;
        internal readonly string Result;
        internal readonly long BytesIn;
        internal readonly long BytesOut;
        internal readonly StreamFilterChain? Filters;

        internal TlsTerminateHop(string route, string result, long bytesIn, long bytesOut, StreamFilterChain? filters)
        {
            Route = route;
            Result = result;
            BytesIn = bytesIn;
            BytesOut = bytesOut;
            Filters = filters;
        }
    }

    private async Task HandleTlsTerminateClientAsync(
        Socket client,
        TransparentBaseProxyEndPoint endPoint,
        CancellationToken cancellationToken)
    {
        var route = "tls-terminate";
        var result = "ok";
        long bytesIn = 0;
        long bytesOut = 0;
        StreamFilterChain? filters = null;
        if (!TryEnterTlsHandshake(endPoint, out var handshakeGate))
        {
            client.Dispose();
            ReleaseClientConnection(endPoint);
            ProxyMetrics.RecordPassthrough(route, "handshake_overload", 0, 0);
            return;
        }

        Stream? networkStream = null;
        try
        {
            Stream created = Network.Tcp.TcpTransportFactory.CreateTcpTransport(
                client, ownsSocket: false, LinuxTransport, EffectiveIoUringShards(), EffectiveIoUringBuffers());
            networkStream = created;
            await using var ownedStream = created;
            if (UseManagedTlsStack)
            {
                await using var managed = CreateManagedTlsStream(networkStream, leaveInnerStreamOpen: false);
                if (!await TryAuthenticateInboundManagedTlsAsync(managed, endPoint, cancellationToken).ConfigureAwait(false))
                {
                    result = "handshake_failed";
                    return;
                }

                TlsTerminateHop hop = await RelayRoutedTlsAsync(client, managed, endPoint, managed.TargetHostName, cancellationToken).ConfigureAwait(false);
                CopyHop(in hop, ref route, ref result, ref bytesIn, ref bytesOut, ref filters);
            }
            else
            {
                await using var clientTls = new SslStream(networkStream, leaveInnerStreamOpen: false);
                if (!await TryAuthenticateInboundTlsAsync(clientTls, endPoint, cancellationToken).ConfigureAwait(false))
                {
                    result = "handshake_failed";
                    return;
                }

                TlsTerminateHop hop = await RelayRoutedTlsAsync(client, clientTls, endPoint, clientTls.TargetHostName, cancellationToken).ConfigureAwait(false);
                CopyHop(in hop, ref route, ref result, ref bytesIn, ref bytesOut, ref filters);
            }
        }
        catch (OperationCanceledException)
        {
            result = "cancelled";
            bytesIn = 0;
            bytesOut = 0;
        }
        catch (Exception ex)
        {
            result = "error";
            bytesIn = 0;
            bytesOut = 0;
            OnException(null, ex);
        }
        finally
        {
            handshakeGate.Release();
            if (!Network.Tcp.LinuxIoUringStream.TryTakeSocketClose(networkStream))
            {
                client.Dispose();
            }
            if (filters is not null)
            {
                await filters.OnCloseAsync().ConfigureAwait(false);
            }

            ReleaseClientConnection(endPoint);
            ProxyMetrics.RecordPassthrough(route, result, bytesIn, bytesOut);
        }
    }

    private static void CopyHop(
        in TlsTerminateHop hop,
        ref string route,
        ref string result,
        ref long bytesIn,
        ref long bytesOut,
        ref StreamFilterChain? filters)
    {
        route = hop.Route;
        bytesIn = hop.BytesIn;
        bytesOut = hop.BytesOut;
        filters = hop.Filters;
        if (!string.Equals(hop.Result, result, StringComparison.Ordinal))
        {
            result = hop.Result;
        }
    }

    private async Task<TlsTerminateHop> RelayRoutedTlsAsync(
        Socket client,
        Stream plaintext,
        TransparentBaseProxyEndPoint endPoint,
        string serverName,
        CancellationToken cancellationToken)
    {
        string route;
        string? clusterId = null;
        StreamFilterChain? filters = null;
        if (endPoint.PassthroughTable?.Match(serverName) is { } matched)
        {
            clusterId = matched.ClusterId;
            route = matched.ServerName;
        }
        else if (!string.IsNullOrEmpty(endPoint.PassthroughDefaultClusterId))
        {
            clusterId = endPoint.PassthroughDefaultClusterId;
            route = "default";
        }
        else
        {
            route = "tls-terminate";
        }

        if (endPoint.StreamFilters is { } streamFilters)
        {
            filters = StreamFilterChain.Create(streamFilters, client, serverName, clusterId);
            var accepted = await filters.OnNewConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (accepted.Action == ScriptAction.Deny)
            {
                return new TlsTerminateHop("filter", "denied", 0, 0, filters);
            }

            if (accepted.ClusterId is { } chosenCluster)
            {
                clusterId = chosenCluster;
                route = "script";
            }
        }

        if (clusterId is null)
        {
            return new TlsTerminateHop("none", "no_route", 0, 0, filters);
        }

        var relayOptions = CreatePassthroughOptions(client, endPoint);
        relayOptions.Filters = filters;
        relayOptions.HalfCloseGrace = TimeSpan.FromSeconds(5);
        (long bytesIn, long bytesOut, string result) = await RelayTlsTerminateToClusterAsync(
            client, plaintext, clusterId, relayOptions, cancellationToken).ConfigureAwait(false);
        return new TlsTerminateHop(route, result, bytesIn, bytesOut, filters);
    }

    private static bool TryEnterTlsHandshake(TransparentBaseProxyEndPoint endPoint, out SemaphoreSlim gate)
    {
        gate = endPoint.GetOrCreateTlsHandshakeGate();
        return gate.Wait(0);
    }

    private async Task<bool> TryAuthenticateInboundTlsAsync(
        SslStream clientTls,
        TransparentBaseProxyEndPoint endPoint,
        CancellationToken cancellationToken)
    {
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (endPoint.TlsHandshakeTimeout > TimeSpan.Zero)
        {
            handshakeCts.CancelAfter(endPoint.TlsHandshakeTimeout);
        }

        try
        {
            var certificate = endPoint.GenericCertificate;
            if (certificate is null && endPoint.SniCertificates is not { Count: > 0 })
            {
                return false;
            }

            var clientCertMode = endPoint.ClientCertificateMode;
            var requestsClientCert = ClientCertificateHandshake.RequestsCertificate(clientCertMode);
            var clientCertificateTrustedRoots = endPoint.ClientCertificateTrustedRoots;

            SslServerAuthenticationOptions BuildOptions(X509Certificate2 serverCertificate)
            {
                var built = new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCertificate,
                    ClientCertificateRequired = requestsClientCert,
                    EnabledSslProtocols = SupportedSslProtocols,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    AllowRenegotiation = false,
                };
                if (endPoint.TerminateTlsAlpn is { Count: > 0 })
                {
                    built.ApplicationProtocols = endPoint.TerminateTlsAlpn
                        .Select(static p => new System.Net.Security.SslApplicationProtocol(p))
                        .ToList();
                }

                CertificateManager.ConfigureServerCertificate(built, serverCertificate);
                ClientCertificateHandshake.Apply(built, clientCertMode, clientCertificateTrustedRoots);
                return built;
            }

            if (endPoint.SniCertificates is { Count: > 0 } bindings)
            {
                var fallback = certificate ?? bindings[0].Certificate;
                await clientTls.AuthenticateAsServerAsync(
                    (_, hello, _, _) => new ValueTask<SslServerAuthenticationOptions>(
                        BuildOptions(SniCertificateSelector.Select(hello.ServerName, bindings) ?? fallback)),
                    null,
                    handshakeCts.Token).ConfigureAwait(false);
            }
            else
            {
                await clientTls.AuthenticateAsServerAsync(BuildOptions(certificate!), handshakeCts.Token)
                    .ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (AuthenticationException)
        {
            return false;
        }
    }

    private async Task<bool> TryAuthenticateInboundManagedTlsAsync(
        TlsStream clientTls,
        TransparentBaseProxyEndPoint endPoint,
        CancellationToken cancellationToken)
    {
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (endPoint.TlsHandshakeTimeout > TimeSpan.Zero)
        {
            handshakeCts.CancelAfter(endPoint.TlsHandshakeTimeout);
        }

        try
        {
            var certificate = endPoint.GenericCertificate;
            if (certificate is null && endPoint.SniCertificates is not { Count: > 0 })
            {
                return false;
            }

            var clientCertMode = endPoint.ClientCertificateMode;
            var requestsClientCert = ClientCertificateHandshake.RequestsCertificate(clientCertMode);
            var clientCertificateTrustedRoots = endPoint.ClientCertificateTrustedRoots;

            SslServerAuthenticationOptions BuildOptions(X509Certificate2 serverCertificate)
            {
                var built = new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCertificate,
                    ClientCertificateRequired = requestsClientCert,
                    EnabledSslProtocols = SupportedSslProtocols,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    AllowRenegotiation = false,
                };
                if (endPoint.TerminateTlsAlpn is { Count: > 0 })
                {
                    built.ApplicationProtocols = endPoint.TerminateTlsAlpn
                        .Select(static p => new System.Net.Security.SslApplicationProtocol(p))
                        .ToList();
                }

                CertificateManager.ConfigureServerCertificate(built, serverCertificate);
                ClientCertificateHandshake.Apply(built, clientCertMode, clientCertificateTrustedRoots);
                return built;
            }

            if (endPoint.SniCertificates is { Count: > 0 } bindings)
            {
                var fallback = certificate ?? bindings[0].Certificate;
                await clientTls.AuthenticateAsServerAsync(
                    (_, hello, _, _) => new ValueTask<SslServerAuthenticationOptions>(
                        BuildOptions(SniCertificateSelector.Select(hello.ServerName, bindings) ?? fallback)),
                    null,
                    handshakeCts.Token).ConfigureAwait(false);
            }
            else
            {
                await clientTls.AuthenticateAsServerAsync(BuildOptions(certificate!), handshakeCts.Token)
                    .ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (AuthenticationException)
        {
            return false;
        }
    }

    private async Task<(long BytesIn, long BytesOut, string Result)> RelayTlsTerminateToClusterAsync(
        Socket clientSocket,
        Stream clientPlaintext,
        string clusterId,
        TcpPassthroughOptions relayOptions,
        CancellationToken cancellationToken)
    {
        var reverse = ReverseProxy;
        var manager = reverse?.ClusterManager;
        if (manager is null || !manager.Snapshot.Clusters.TryGetValue(clusterId, out var cluster))
        {
            return (0, 0, "no_destination");
        }

        ApplyClusterProxyProtocol(clientSocket, cluster, relayOptions);

        var snapshot = manager.Snapshot;
        var selector = reverse!.LoadBalancer ?? (passthroughFallbackBalancer ??= new LoadBalancer());
        var balancer = selector as LoadBalancer ?? (passthroughFallbackBalancer ??= new LoadBalancer());
        var eligible = selector is LoadBalancer concrete
            ? concrete.CountEligible(cluster, snapshot)
            : cluster.Destinations.Count;
        var attempts = Math.Min(MaxPassthroughAttempts, eligible);
        var tried = new List<string>(attempts);
        var (relayConnectTimeout, _) = ConnectHandshakeBudget.ResolveTimeout(this, null);
        relayOptions.ConnectTimeout = relayConnectTimeout ?? TimeSpan.Zero;

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var destination = attempt == 0
                ? selector.Select(cluster, snapshot)
                : balancer.SelectFirstUntried(cluster, snapshot, id => tried.Contains(id));
            if (destination is null || tried.Contains(destination.Id))
            {
                break;
            }

            tried.Add(destination.Id);
            using var lease = balancer.Health.TrackRequest(destination.Id);
            Stream? upstream = null;
            try
            {
                upstream = await OpenTlsTerminateUpstreamAsync(
                    manager, cluster, destination, relayOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                balancer.Health.ReportFailure(destination.Id, manager);
                continue;
            }

            await using (upstream)
            {
                balancer.Health.ReportSuccess(destination.Id);
                var relayed = await RelayPlaintextStreamsAsync(
                    clientPlaintext, upstream, relayOptions, cancellationToken).ConfigureAwait(false);
                return (relayed.BytesIn, relayed.BytesOut, OutcomeName(relayed.Outcome));
            }
        }

        return (0, 0, tried.Count == 0 ? "no_destination" : "connect_failed");
    }

    private async Task<Stream> OpenTlsTerminateUpstreamAsync(
        IClusterManager manager,
        ClusterConfig cluster,
        DestinationConfig destination,
        TcpPassthroughOptions options,
        CancellationToken cancellationToken)
    {
        var host = ResolveDestinationHost(manager, destination);
        var port = DestinationPort(destination);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        Stream? transport = null;
        try
        {
            using var connectBudget = new ConnectHandshakeBudget(cancellationToken, options.ConnectTimeout);
            await socket.ConnectAsync(host, port, connectBudget.Token).ConfigureAwait(false);

            transport = Network.Tcp.TcpTransportFactory.CreateTcpTransport(
                socket, ownsSocket: true, LinuxTransport, EffectiveIoUringShards(), EffectiveIoUringBuffers());
            if (!options.Preamble.IsEmpty)
            {
                await transport.WriteAsync(options.Preamble, cancellationToken).ConfigureAwait(false);
            }

            if (!destination.UseHttps)
            {
                Stream open = transport;
                transport = null;
                return open;
            }

            RejectUpstreamFingerprint(cluster.HttpClient);
            var (handshakeTimeout, effectiveTimeoutSecs) =
                ConnectHandshakeBudget.ResolveTimeout(this, null);
            if (UseManagedTlsStack)
            {
                var managedMaterial = UpstreamTlsMaterial.For(cluster.HttpClient);
                managedMaterial?.ThrowIfFaulted();
                using var handshakeBudget = new ConnectHandshakeBudget(cancellationToken, handshakeTimeout);
                var managed = CreateManagedTlsStream(transport, leaveInnerStreamOpen: false);
                var managedHost = managedMaterial?.ServerName ?? host;
                var managedAuth = new SslClientAuthenticationOptions
                {
                    TargetHost = managedHost,
                    EnabledSslProtocols = SupportedSslProtocols,
                    CertificateRevocationCheckMode = CheckCertificateRevocation,
                    RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                        ValidateUpstreamCertificate(managedMaterial, certificate, chain, errors),
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => managedMaterial?.ClientCertificate!,
                };
                if (managedMaterial?.ClientCertificate is { } managedCert)
                {
                    managedAuth.ClientCertificates = new X509CertificateCollection { managedCert };
                }

                await ConnectHandshakeBudget.AwaitHandshakeAsync(
                    managed.AuthenticateAsClientAsync(managedAuth, handshakeBudget.Token),
                    handshakeBudget,
                    () =>
                    {
                        try { managed.Dispose(); } catch { /* Best-effort cleanup after an aborted handshake. */ }
                        try { transport.Dispose(); } catch { /* Best-effort cleanup after an aborted handshake. */ }
                        try { socket.Dispose(); } catch { /* Best-effort cleanup after an aborted handshake. */ }
                    },
                    host, port, handshakeTimeout, effectiveTimeoutSecs).ConfigureAwait(false);
                transport = null;
                return managed;
            }

            var material = UpstreamTlsMaterial.For(cluster.HttpClient);
            material?.ThrowIfFaulted();
            using var platformHandshakeBudget = new ConnectHandshakeBudget(cancellationToken, handshakeTimeout);
            var ssl = new SslStream(transport, leaveInnerStreamOpen: false,
                (_, certificate, chain, errors) => ValidateUpstreamCertificate(material, certificate, chain, errors),
                (_, _, _, _, _) => material?.ClientCertificate!);
            var targetHost = material?.ServerName ?? host;
            var auth = new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SupportedSslProtocols,
                CertificateRevocationCheckMode = CheckCertificateRevocation,
            };
            if (material?.ClientCertificate is { } clientCert)
            {
                auth.ClientCertificates = new X509CertificateCollection { clientCert };
            }

            await ConnectHandshakeBudget.AwaitHandshakeAsync(
                ssl.AuthenticateAsClientAsync(auth, platformHandshakeBudget.Token),
                platformHandshakeBudget,
                () =>
                {
                    try { ssl.Dispose(); } catch { /* Best-effort cleanup after an aborted handshake. */ }
                    try { transport.Dispose(); } catch { /* Best-effort cleanup after an aborted handshake. */ }
                    try { socket.Dispose(); } catch { /* Best-effort cleanup after an aborted handshake. */ }
                },
                host, port, handshakeTimeout, effectiveTimeoutSecs).ConfigureAwait(false);
            transport = null;
            return ssl;
        }
        catch
        {
            // Release the epoll registration before closing the socket. CloseAsIs waits until
            // the handle reference drops, and the registration is what holds that reference.
            if (transport is not null)
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }

            if (!Network.Tcp.LinuxIoUringStream.TryTakeSocketClose(transport))
            {
                socket.Dispose();
            }
            throw;
        }
    }

    private bool ValidateUpstreamCertificate(
        UpstreamTlsMaterial? material,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors)
    {
        if (material is null)
        {
            return errors == SslPolicyErrors.None;
        }

        if (material.AcceptAny)
        {
            return true;
        }

        errors = material.ApplyPolicy(certificate, chain, errors, CheckCertificateRevocation);
        return errors == SslPolicyErrors.None;
    }

    private static async Task<PassthroughRelayResult> RelayPlaintextStreamsAsync(
        Stream client,
        Stream upstream,
        TcpPassthroughOptions options,
        CancellationToken cancellationToken)
    {
        var clientBuffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var upstreamBuffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (options.IdleTimeout > TimeSpan.Zero)
            {
                linked.CancelAfter(options.IdleTimeout);
            }

            using var graceCts = options.HalfCloseGrace > TimeSpan.Zero
                ? CancellationTokenSource.CreateLinkedTokenSource(linked.Token)
                : null;
            var pumpToken = graceCts?.Token ?? linked.Token;

            var clientToUpstream = PumpStreamAsync(
                client, upstream, clientBuffer, options.Filters, fromClient: true, pumpToken);
            var upstreamToClient = PumpStreamAsync(
                upstream, client, upstreamBuffer, options.Filters, fromClient: false, pumpToken);

            var first = await Task.WhenAny(clientToUpstream, upstreamToClient).ConfigureAwait(false);
            if (first.IsCompletedSuccessfully && graceCts is not null)
            {
                // Bound how long the remaining direction may drain after one side EOFs.
                graceCts.CancelAfter(options.HalfCloseGrace);
            }

            try
            {
                await Task.WhenAll(clientToUpstream, upstreamToClient).ConfigureAwait(false);
                return new PassthroughRelayResult(
                    await clientToUpstream.ConfigureAwait(false),
                    await upstreamToClient.ConfigureAwait(false),
                    PassthroughOutcome.Completed);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (graceCts is not null && graceCts.IsCancellationRequested && !linked.Token.IsCancellationRequested)
                {
                    return new PassthroughRelayResult(
                        clientToUpstream.IsCompletedSuccessfully ? clientToUpstream.Result : 0,
                        upstreamToClient.IsCompletedSuccessfully ? upstreamToClient.Result : 0,
                        PassthroughOutcome.GraceExpired);
                }

                return new PassthroughRelayResult(0, 0, PassthroughOutcome.IdleTimeout);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(clientBuffer);
            ArrayPool<byte>.Shared.Return(upstreamBuffer);
        }
    }

    private static async Task<long> PumpStreamAsync(
        Stream source,
        Stream sink,
        byte[] buffer,
        StreamFilterChain? filters,
        bool fromClient,
        CancellationToken cancellationToken)
    {
        long total = 0;
        while (true)
        {
            int read;
            try
            {
                read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
            {
                // SslStream rejects a concurrent read and shutdown. The other direction's half-close,
                // or a peer that drops the socket after its payload, throws here instead of returning 0.
                await TryHalfCloseWriteAsync(sink).ConfigureAwait(false);
                return total;
            }

            if (read == 0)
            {
                // Half-close the opposite write so an origin waiting for EOF can answer.
                await TryHalfCloseWriteAsync(sink).ConfigureAwait(false);
                break;
            }

            var chunk = buffer.AsMemory(0, read);
            if (filters is not null)
            {
                var filtered = await filters.OnDataAsync(fromClient, chunk, cancellationToken).ConfigureAwait(false);
                if (filtered.Action == ScriptAction.Deny)
                {
                    break;
                }

                if (filtered.ReplaceData is { } replaced)
                {
                    chunk = replaced;
                }
            }

            await sink.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            total += chunk.Length;
        }

        return total;
    }

    internal static async Task TryHalfCloseWriteAsync(Stream sink)
    {
        try
        {
            if (sink is SslStream ssl)
            {
                await ssl.ShutdownAsync().ConfigureAwait(false);
                return;
            }

            if (sink is TlsRecordLayerStream record)
            {
                await record.ShutdownAsync().ConfigureAwait(false);
                await TryHalfCloseWriteAsync(record.Transport).ConfigureAwait(false);
                return;
            }

            if (sink is TlsStream managed)
            {
                await managed.ShutdownAsync().ConfigureAwait(false);
                await TryHalfCloseWriteAsync(managed.Inner).ConfigureAwait(false);
                return;
            }

            if (sink is NetworkStream network)
            {
                network.Socket.Shutdown(SocketShutdown.Send);
                return;
            }

            if (sink is WindowsSyncSendStream windowsSyncSend)
            {
                windowsSyncSend.ShutdownSend();
                return;
            }

            if (sink is LinuxEpollStream epoll)
            {
                epoll.ShutdownSend();
                return;
            }

            if (sink is LinuxIoUringStream uring)
            {
                uring.ShutdownSend();
            }
        }
        catch (Exception)
        {
            // Peer already closed or the stream was disposed by the other pump.
        }
    }
}
