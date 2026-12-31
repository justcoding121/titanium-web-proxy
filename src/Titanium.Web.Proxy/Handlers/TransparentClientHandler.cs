using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Network.Transparent;
using Titanium.Web.Proxy.StreamExtended;
using SslExtensions = Titanium.Web.Proxy.Extensions.SslExtensions;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    private static readonly TimeSpan Http2FailClosedCloseDrainTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    ///     This is called when this proxy acts as a reverse proxy (like a real http server).
    ///     So for HTTPS requests we would start SSL negotiation right away without expecting a CONNECT request from client
    /// </summary>
    /// <param name="endPoint">The transparent endpoint.</param>
    /// <param name="clientConnection">The client connection.</param>
    /// <returns></returns>
    private Task HandleClient(TransparentProxyEndPoint endPoint, TcpClientConnection clientConnection)
    {
        var cancellationTokenSource = RentSessionCancellation();
        var cancellationToken = cancellationTokenSource.Token;
        return HandleClient(endPoint, clientConnection, endPoint.Port, cancellationTokenSource, cancellationToken);
    }

    private async Task HandleClient(TransparentBaseProxyEndPoint endPoint, TcpClientConnection clientConnection, // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
        int port, CancellationTokenSource cancellationTokenSource, CancellationToken cancellationToken,
        string? socksTargetHost = null)
    {
        RegisterSessionCancellation(cancellationTokenSource);
        var isHttps = false;
        Task<TcpServerConnection?>? prefetchConnectionTask = null;
        Task<Http2NegotiationResult>? deferredHttp2Negotiation = null;
        Task? backgroundTasks = null;
        void TrackBackground(Task? task)
        {
            if (task is null || task.IsCompletedSuccessfully) return;
            backgroundTasks = backgroundTasks is null ? task : Task.WhenAll(backgroundTasks, task);
        }

        HttpClientStream? clientStream = null;
        UpstreamHttpProtocol? transparentUpstreamProtocol = null;
        var transparentAllowHttpProtocolTranslation = false;

        try
        {
            var networkStream = clientConnection.GetStream();

            // Fixed leaf + HTTP/1-only reverse terminate: skip ClientHello peek and authenticate on
            // NetworkStream (same unwrap as origin HTTPS). Nesting HttpClientStream under SslStream
            // forced an extra buffered layer on every new-connection handshake, which cost Windows
            // Schannel more than Linux.
            // Require !EnableHttp2: fixed path always offers http/1.1-only ALPN and never routes
            // negotiated "h2" into H2 bridges. WarmTls that pins http/1.1 under EnableHttp2=true
            // must not take this path (H2 reverse ALPN fail). EnableHttp3 is OK — H3 clients arrive
            // on QuicListener, not this TCP TLS terminate (H1→H3 reverse uses this path).
            var fixedCertHttp11Only = endPoint.DecryptSsl
                                      && endPoint.GenericCertificate != null
                                      && !EnableHttp2;

            if (fixedCertHttp11Only)
            {
                var httpsHostName = endPoint.GenericCertificateName;
                UpstreamHttpProtocol? hookUpstreamProtocol = null;
                var decryptSsl = true;

                var originalDestination = await TryResolveOriginalDestinationAsync(endPoint, clientConnection,
                    httpsHostName, cancellationToken).ConfigureAwait(false);

                var staticEndpoint = endPoint as TransparentProxyEndPoint;
                if (endPoint.HasBeforeSslAuthenticateHandlers)
                {
                    var args = new BeforeSslAuthenticateEventArgs(this, clientConnection, cancellationTokenSource,
                        httpsHostName);

                    var forwardHost = originalDestination?.HostName ?? endPoint.ForwardHost;
                    if (forwardHost != null && forwardHost.Length != 0)
                        args.ForwardHttpsHostName = forwardHost;
                    if ((originalDestination?.Port ?? endPoint.ForwardPort) is int forwardPort)
                        args.ForwardHttpsPort = forwardPort;
                    staticEndpoint?.ApplyProtocolDefaults(args);

                    await endPoint.InvokeBeforeSslAuthenticate(this, args, logger);
                    hookUpstreamProtocol = args.UpstreamHttpProtocol;
                    decryptSsl = args.DecryptSsl;
                    if (decryptSsl && ShouldBypassDecryptForLearnedHost(httpsHostName))
                        decryptSsl = false;
                }
                else if (staticEndpoint is not null && staticEndpoint.UpstreamHttpProtocol != UpstreamHttpProtocol.Auto)
                {
                    hookUpstreamProtocol = staticEndpoint.UpstreamHttpProtocol;
                }

                transparentUpstreamProtocol = hookUpstreamProtocol;

                if (cancellationTokenSource.IsCancellationRequested)
                    return;

                if (!decryptSsl)
                {
                    // Caller asked to tunnel without decrypt — fall back to the peek path below.
                    await AwaitPendingClientHelloAsync(clientConnection);
                    clientStream = new HttpClientStream(this, clientConnection, networkStream, BufferPool,
                        cancellationToken);
                }
                else
                {
                    SslStream? sslStream = null;
                    X509Certificate2? certificate = endPoint.GenericCertificate;
                    try
                    {
                        if (UseManagedTlsStack)
                        {
                            var managed = CreateManagedTlsStream(networkStream, leaveInnerStreamOpen: false);
                            try
                            {
                                var managedBindings = endPoint.SniCertificates;
                                var managedCertMode = endPoint.ClientCertificateMode;
                                var managedRequestsClientCert = Certificates.ClientCertificateHandshake.RequestsCertificate(managedCertMode);
                                var managedHasSniBindings = managedBindings is { Count: > 0 };
                                var managedTrustedRoots = endPoint.ClientCertificateTrustedRoots;

                                SslServerAuthenticationOptions BuildManagedOptions(X509Certificate2 serverCertificate)
                                {
                                    var built = new SslServerAuthenticationOptions
                                    {
                                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                                        ApplicationProtocols = SslExtensions.Http11ProtocolAsList,
                                        AllowRenegotiation = false
                                    };
                                    ApplyListenerTlsPolicy(built);
                                    CertificateManager.ConfigureServerCertificate(built, serverCertificate);
                                    Certificates.ClientCertificateHandshake.Apply(built, managedCertMode, managedTrustedRoots);
                                    return built;
                                }

                                if (managedHasSniBindings)
                                {
                                    var bindings = managedBindings!;
                                    var fallback = certificate ?? bindings[0].Certificate;
                                    await AwaitPendingClientHelloAsync(clientConnection);
                                    await managed.AuthenticateAsServerAsync(
                                        (_, hello, _, _) => new ValueTask<SslServerAuthenticationOptions>(
                                            BuildManagedOptions(Certificates.SniCertificateSelector.Select(hello.ServerName, bindings)
                                                         ?? fallback)),
                                        null, cancellationToken);
                                }
                                else
                                {
                                    var options = managedRequestsClientCert ? null : endPoint.CachedServerAuthOptions;
                                    if (options == null)
                                    {
                                        options = BuildManagedOptions(certificate!);
                                        if (!managedRequestsClientCert)
                                        {
                                            endPoint.CachedServerAuthOptions = options;
                                        }
                                    }

                                    await AwaitPendingClientHelloAsync(clientConnection);
                                    await managed.AuthenticateAsServerAsync(options, cancellationToken);
                                }

                                Certificates.ClientCertificateHandshake.Capture(clientConnection, managed.RemoteCertificate, managedCertMode);
                                RecordClientHandshakeSuccess(httpsHostName);
                                clientConnection.NegotiatedApplicationProtocol = managed.NegotiatedApplicationProtocol;
                                clientConnection.SslProtocol = managed.SslProtocol;
                                if (TryHandOffManagedTlsToInline(endPoint, clientConnection, managed, out var inlineFallback))
                                {
                                    await managed.DisposeAsync();
                                    return;
                                }

                                clientStream = new HttpClientStream(this, clientConnection,
                                    inlineFallback ?? (Stream)managed, BufferPool, cancellationToken);
                                isHttps = !endPoint.ForwardCleartext;
                            }
                            catch
                            {
                                await managed.DisposeAsync();
                                throw;
                            }
                        }
                        else
                        {
                        // Construct SslStream before WaitForData completes so construction overlaps
                        // ClientHello arrival (Kestrel: Start WaitForData, then middleware builds SslStream).
                        sslStream = new SslStream(networkStream, leaveInnerStreamOpen: false);
                        var sniBindings = endPoint.SniCertificates;
                        var clientCertMode = endPoint.ClientCertificateMode;
                        var requestsClientCert = Certificates.ClientCertificateHandshake.RequestsCertificate(clientCertMode);
                        var hasSniBindings = sniBindings is { Count: > 0 };
                        var clientCertificateTrustedRoots = endPoint.ClientCertificateTrustedRoots;

                        SslServerAuthenticationOptions BuildOptions(X509Certificate2 serverCertificate)
                        {
                            var built = new SslServerAuthenticationOptions
                            {
                                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                                ApplicationProtocols = SslExtensions.Http11ProtocolAsList,
                                AllowRenegotiation = false
                            };
                            ApplyListenerTlsPolicy(built);
                            CertificateManager.ConfigureServerCertificate(built, serverCertificate);
                            Certificates.ClientCertificateHandshake.Apply(built, clientCertMode, clientCertificateTrustedRoots);
                            return built;
                        }

                        if (hasSniBindings)
                        {
                            // Per-SNI certificates: SslServerAuthenticationOptions.ServerCertificateSelectionCallback
                            // cannot be combined with the pre-built ServerCertificateContext (it throws
                            // "already set in the SslStream constructor"). Hand SslStream one options object per
                            // handshake instead, chosen from the ClientHello server name.
                            var bindings = sniBindings!;
                            var fallback = certificate ?? bindings[0].Certificate;
                            await AwaitPendingClientHelloAsync(clientConnection);
                            await sslStream.AuthenticateAsServerAsync(
                                (_, hello, _, _) => new ValueTask<SslServerAuthenticationOptions>(
                                    BuildOptions(Certificates.SniCertificateSelector.Select(hello.ServerName, bindings)
                                                 ?? fallback)),
                                null, cancellationToken);
                        }
                        else
                        {
                            var options = requestsClientCert ? null : endPoint.CachedServerAuthOptions;
                            if (options == null)
                            {
                                options = BuildOptions(certificate!);
                                if (!requestsClientCert)
                                {
                                    endPoint.CachedServerAuthOptions = options;
                                }
                            }

                            await AwaitPendingClientHelloAsync(clientConnection);
                            await sslStream.AuthenticateAsServerAsync(options, cancellationToken);
                        }

                        Certificates.ClientCertificateHandshake.Capture(clientConnection, sslStream, clientCertMode);
                        RecordClientHandshakeSuccess(httpsHostName);
                        clientConnection.NegotiatedApplicationProtocol = sslStream.NegotiatedApplicationProtocol;
                        // Store the negotiated protocol, not the enabled-protocols bitmask.
                        clientConnection.SslProtocol = sslStream.SslProtocol;

                        clientStream = new HttpClientStream(this, clientConnection, sslStream, BufferPool,
                            cancellationToken);
                        sslStream = null;
                        isHttps = !endPoint.ForwardCleartext;
                        }
                    }
                    catch (Exception e)
                    {
                        if (sslStream != null) await sslStream.DisposeAsync();
                        clientStream ??= new HttpClientStream(this, clientConnection, networkStream, BufferPool,
                            cancellationToken);
                        var certName = certificate?.GetNameInfo(X509NameType.SimpleName, false);
                        var session = new SessionEventArgs(this, endPoint, clientStream, null, cancellationTokenSource);
                        TryRecordClientHandshakeReject(httpsHostName, e);
                        throw new ProxyConnectException(
                            $"Couldn't authenticate host '{httpsHostName}' with certificate '{certName}'.", e, session)
                        {
                            ClientHandshakeHost = httpsHostName
                        };
                    }
                }
            }

            if (clientStream == null)
            {
            await AwaitPendingClientHelloAsync(clientConnection);
            clientStream = new HttpClientStream(this, clientConnection, networkStream, BufferPool,
                cancellationToken);

            // HTTP reverse-proxy (ForwardHost set, DecryptSsl off): skip TLS ClientHello detection.
            // Peeking every connection was pure overhead for plain HTTP and still paid an await.
            ClientHelloInfo? clientHelloInfo = null;
            if (endPoint.DecryptSsl || string.IsNullOrEmpty(endPoint.ForwardHost))
                clientHelloInfo = await SslTools.PeekClientHello(clientStream, BufferPool, cancellationToken);

            if (clientHelloInfo != null)
            {
                var httpsHostName = clientHelloInfo.GetServerName() ?? endPoint.GenericCertificateName;

                var args = new BeforeSslAuthenticateEventArgs(this, clientConnection, cancellationTokenSource,
                    httpsHostName);
                (endPoint as TransparentProxyEndPoint)?.ApplyProtocolDefaults(args);

                // A NAT-redirect listener has no fixed forward target; the original destination decides
                // where this connection actually goes. A resolver failure falls back to the configured
                // ForwardHost, and then to the TLS server name, so a missing resolver privilege degrades
                // to the previous behavior instead of breaking interception.
                var originalDestination = await TryResolveOriginalDestinationAsync(endPoint, clientConnection,
                    httpsHostName, cancellationToken).ConfigureAwait(false);

                var forwardHost = originalDestination?.HostName ?? endPoint.ForwardHost;
                if (forwardHost != null && forwardHost.Length != 0)
                    args.ForwardHttpsHostName = forwardHost;
                if ((originalDestination?.Port ?? endPoint.ForwardPort) is int forwardPort)
                    args.ForwardHttpsPort = forwardPort;

                await endPoint.InvokeBeforeSslAuthenticate(this, args, logger);
                transparentUpstreamProtocol = args.UpstreamHttpProtocol;
                transparentAllowHttpProtocolTranslation = args.AllowHttpProtocolTranslation;

                if (cancellationTokenSource.IsCancellationRequested)
                    return;

                if (endPoint.DecryptSsl && args.DecryptSsl &&
                    ShouldBypassDecryptForLearnedHost(httpsHostName))
                    args.DecryptSsl = false;

                if (endPoint.DecryptSsl && args.DecryptSsl)
                {
                    var sslProtocol = clientHelloInfo.SslProtocol & ListenerSslProtocols;
                    if (sslProtocol == SslProtocols.None)
                    {
                        throw new NotSupportedException("Unsupported client SSL version.");
                    }

                    clientStream.Connection.SslProtocol = sslProtocol;

                    // Route h2 through the same shared negotiation coordinator the explicit handler uses,
                    // rather than duplicating its probe/adopt logic: the origin's identity is the SNI/
                    // generic-certificate hostname resolved above, while the actual TCP destination
                    // follows BeforeSslAuthenticate's final ForwardHttpsHostName/ForwardHttpsPort (its
                    // default already mirrors the identity, so this only diverges when a fixed forward
                    // target - static or event-set - is configured).
                    var http2Supported = false;
                    var requiresHttp11Bridge = false;
                    var requiresH2OriginBridge = false;
                    var requiresH3Bridge = false;
                    string? http2ConnectHost = null;
                    int? http2ConnectPort = null;
                    var fallThroughOpaque = false;

                    http2ConnectHost = string.Equals(args.ForwardHttpsHostName, httpsHostName,
                        StringComparison.OrdinalIgnoreCase)
                        ? null
                        : args.ForwardHttpsHostName;
                    http2ConnectPort = http2ConnectHost != null ? args.ForwardHttpsPort : (int?)null;

                    var clientOffersHttp2 = clientHelloInfo.GetAlpn()?.Contains(SslApplicationProtocol.Http2)
                                             == true;

                    var certName = HttpHelper.GetWildCardDomainName(httpsHostName,
                        CertificateManager.DisableWildCardCertificates);
                    var certGenerationTask = endPoint.GenericCertificate != null
                        ? Task.FromResult<X509Certificate2?>(endPoint.GenericCertificate)
                        : CertificateManager.CreateServerCertificate(certName);

                    // H3 route selection is independent of EnableHttp2 so EnableHttp2=false does not
                    // accidentally suppress forced-H3 / cached-H3 CONNECT routing.
                    var h3RouteAtConnect = ResolveHttp3Origin(
                        httpsHostName, args.ForwardHttpsPort,
                        args.UpstreamHttpProtocol,
                        allowDnsProbe: true);

                    if (h3RouteAtConnect.UseH3)
                    {
                        // Offer h2 to the client (the bridge translates h2 streams onto QUIC).
                        http2Supported = clientOffersHttp2;
                        requiresH3Bridge = true;
                    }
                    else if (EnableHttp2)
                    {
                        var negotiationSession =
                            new SessionEventArgs(this, endPoint, clientStream, null, cancellationTokenSource);
                        deferredHttp2Negotiation = ResolveHttp2ForClientAsync(negotiationSession, clientOffersHttp2,
                            httpsHostName, args.ForwardHttpsPort, http2ConnectHost, http2ConnectPort,
                            args.UpstreamHttpProtocol, args.AllowHttpProtocolTranslation,
                            EnableTcpServerConnectionPrefetch, cancellationToken,
                            originIsHttps: !endPoint.ForwardCleartext);
                    }

                    if (!fallThroughOpaque)
                    {
                    X509Certificate2? certificate = null;
                    SslStream? sslStream = null;

                    certificate = await certGenerationTask;
                    if (certificate == null)
                        throw new InvalidOperationException(
                            $"Could not create a server certificate for '{certName}'.");

                    if (deferredHttp2Negotiation != null)
                    {
                        var negotiation = await TryCompleteHttp2NegotiationBeforeClientAlpnAsync(
                            deferredHttp2Negotiation, cancellationToken);
                        if (negotiation != null)
                        {
                            ApplyHttp2NegotiationBeforeClientAlpn(negotiation, out http2Supported,
                                out requiresHttp11Bridge, out requiresH2OriginBridge, out prefetchConnectionTask);
                            deferredHttp2Negotiation = null;

                            if (EnableDecryptFailureBypass && negotiation.LearnableOriginTlsFailure)
                            {
                                TryRecordLearnedProbeFailure(httpsHostName, negotiation);
                                var doomedPrefetch = prefetchConnectionTask;
                                prefetchConnectionTask = null;
                                if (doomedPrefetch != null)
                                    TrackBackground(TcpConnectionFactory.Release(doomedPrefetch, true));
                                fallThroughOpaque = true;
                                args.DecryptSsl = false;
                            }
                        }
                        else
                        {
                            ProxyLog.Http2ProbeDeferredForClientAlpn(logger, httpsHostName);
                            // Cold start: origin capability is still unknown. Speculatively offer h2 to
                            // the client if the client offered it — the ALPN cannot be revised after
                            // ServerHello. ApplyDeferredHttp2Negotiation (called after TLS completes)
                            // will bridge to HTTP/1.1 if the origin turns out to be h1-only, which keeps
                            // the client connection alive. AllowHttpProtocolTranslation=false is honoured
                            // when the probe finishes *before* AuthenticateAsServerAsync (the common warm
                            // path) — there the capability is known and h2 is not offered to the client
                            // unless the origin actually supports it.
                            http2Supported = clientOffersHttp2;
                        }
                    }

                    if (!fallThroughOpaque)
                    {
                    try
                    {
                        if (UseManagedTlsStack)
                        {
                            var managed = CreateManagedTlsStream(clientStream, leaveInnerStreamOpen: false);
                            try
                            {
                                var managedCertMode = endPoint.ClientCertificateMode;
                                var managedTrustedRoots = endPoint.ClientCertificateTrustedRoots;
                                var offerHttp2 = http2Supported;

                                SslServerAuthenticationOptions BuildManagedOptions(X509Certificate2 serverCertificate)
                                {
                                    var built = new SslServerAuthenticationOptions
                                    {
                                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                                    };
                                    ApplyListenerTlsPolicy(built);
                                    CertificateManager.ConfigureServerCertificate(built, serverCertificate);
                                    Certificates.ClientCertificateHandshake.Apply(built, managedCertMode, managedTrustedRoots);
                                    built.ApplicationProtocols = offerHttp2
                                        ? SslExtensions.Http2AndHttp11ProtocolAsList
                                        : SslExtensions.Http11ProtocolAsList;
                                    return built;
                                }

                                if (endPoint.SniCertificates is { Count: > 0 } handshakeBindings)
                                {
                                    var fallbackCert = certificate;
                                    await managed.AuthenticateAsServerAsync(
                                        (_, hello, _, _) => new ValueTask<SslServerAuthenticationOptions>(
                                            BuildManagedOptions(Certificates.SniCertificateSelector.Select(hello.ServerName,
                                                handshakeBindings) ?? fallbackCert)),
                                        null, cancellationToken);
                                }
                                else
                                {
                                    await managed.AuthenticateAsServerAsync(BuildManagedOptions(certificate), cancellationToken);
                                }

                                Certificates.ClientCertificateHandshake.Capture(clientStream.Connection, managed.RemoteCertificate, managedCertMode);
                                RecordClientHandshakeSuccess(httpsHostName);
                                clientStream.Connection.NegotiatedApplicationProtocol = managed.NegotiatedApplicationProtocol;
                                clientStream.Connection.SslProtocol = managed.SslProtocol;
                                var managedConnection = clientStream.Connection;
                                if (TryHandOffManagedTlsToInline(endPoint, managedConnection, managed,
                                        out var peekInlineFallback,
                                        transparentUpstreamProtocol ?? UpstreamHttpProtocol.Auto,
                                        transparentAllowHttpProtocolTranslation))
                                {
                                    await managed.DisposeAsync();
                                    return;
                                }

                                clientStream = new HttpClientStream(this, managedConnection,
                                    peekInlineFallback ?? (Stream)managed, BufferPool, cancellationToken);
                                isHttps = !endPoint.ForwardCleartext;
                            }
                            catch
                            {
                                await managed.DisposeAsync();
                                throw;
                            }
                        }
                        else
                        {
                        sslStream = new SslStream(clientStream, false);

                        var peekClientCertMode = endPoint.ClientCertificateMode;
                        var peekTrustedRoots = endPoint.ClientCertificateTrustedRoots;
                        var offerHttp2 = http2Supported;

                        SslServerAuthenticationOptions BuildOptions(X509Certificate2 serverCertificate)
                        {
                            var built = new SslServerAuthenticationOptions
                            {
                                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                            };
                            ApplyListenerTlsPolicy(built);
                            CertificateManager.ConfigureServerCertificate(built, serverCertificate);
                            Certificates.ClientCertificateHandshake.Apply(built, peekClientCertMode, peekTrustedRoots);
                            built.ApplicationProtocols = offerHttp2
                                ? SslExtensions.Http2AndHttp11ProtocolAsList
                                : SslExtensions.Http11ProtocolAsList;
                            return built;
                        }

                        if (endPoint.SniCertificates is { Count: > 0 } handshakeBindings)
                        {
                            // See the fixed-certificate path: the selection callback option conflicts with the
                            // pre-built certificate context, so choose the whole options object per handshake.
                            var fallbackCert = certificate;
                            await sslStream.AuthenticateAsServerAsync(
                                (_, hello, _, _) => new ValueTask<SslServerAuthenticationOptions>(
                                    BuildOptions(Certificates.SniCertificateSelector.Select(hello.ServerName,
                                        handshakeBindings) ?? fallbackCert)),
                                null, cancellationToken);
                        }
                        else
                        {
                            await sslStream.AuthenticateAsServerAsync(BuildOptions(certificate), cancellationToken);
                        }
                        Certificates.ClientCertificateHandshake.Capture(clientStream.Connection, sslStream, peekClientCertMode);
                        RecordClientHandshakeSuccess(httpsHostName);

                        clientStream.Connection.NegotiatedApplicationProtocol = sslStream.NegotiatedApplicationProtocol;

                        clientStream = new HttpClientStream(this, clientStream.Connection, sslStream, BufferPool,
                            cancellationToken);
                        sslStream = null;
                        isHttps = !endPoint.ForwardCleartext;
                        }
                    }
                    catch (Exception e)
                    {
                        if (sslStream != null) await sslStream.DisposeAsync();
                        await TcpConnectionFactory.Release(prefetchConnectionTask, true);
                        prefetchConnectionTask = null;
                        TrackBackground(AbandonDeferredHttp2Negotiation(deferredHttp2Negotiation));
                        deferredHttp2Negotiation = null;

                        var issuedCertName = certificate?.GetNameInfo(X509NameType.SimpleName, false);
                        var session = new SessionEventArgs(this, endPoint, clientStream, null, cancellationTokenSource);
                        TryRecordClientHandshakeReject(httpsHostName, e);
                        throw new ProxyConnectException(
                            $"Couldn't authenticate host '{httpsHostName}' with certificate '{issuedCertName}'.", e, session)
                        {
                            ClientHandshakeHost = httpsHostName
                        };
                    }

                    if (!fallThroughOpaque)
                    {
                    if (deferredHttp2Negotiation != null)
                    {
                        var applied = await AwaitAndApplyDeferredHttp2NegotiationAsync(
                            deferredHttp2Negotiation, httpsHostName, http2Supported,
                            args.AllowHttpProtocolTranslation,
                            prefetchConnectionTask, cancellationToken);
                        requiresHttp11Bridge = applied.RequiresHttp11Bridge;
                        requiresH2OriginBridge = applied.RequiresH2OriginBridge;
                        prefetchConnectionTask = applied.Prefetch;
                        TrackBackground(applied.Background);
                        deferredHttp2Negotiation = null;
                    }

                    if (requiresH2OriginBridge)
                    {
                        // UpstreamHttpProtocol.Http2 + AllowHttpProtocolTranslation: the client never offered
                        // "h2" (see the http2Supported computation above, and options.ApplicationProtocols
                        // pinned to http/1.1 just above), so it stays on the normal HTTP/1.1 wire format, but
                        // every request must be translated onto the already-established h2 origin connection
                        // carried in prefetchConnectionTask (never null when RequiresH2OriginBridge is true -
                        // see Http2NegotiationResult) via the HTTP/1.1-client-to-h2-origin bridge instead of
                        // the normal protocol-symmetric HandleHttpSessionRequest pipeline.
                        await SendHttp11ToHttp2Bridge(clientStream, endPoint, null, null, httpsHostName,
                            args.ForwardHttpsPort, http2ConnectHost, http2ConnectPort, prefetchConnectionTask,
                            cancellationTokenSource);
                        prefetchConnectionTask = null;
                        return;
                    }

                    if (http2Supported)
                    {
                        var method = await HttpHelper.GetMethod(clientStream, BufferPool, cancellationToken);
                        if (clientStream.IsClosed)
                        {
                            await TcpConnectionFactory.Release(prefetchConnectionTask, true);
                            return;
                        }

                        if (method == KnownMethod.Pri)
                        {
                            var httpCmd = await clientStream.ReadLineAsync(cancellationToken);
                            if (httpCmd == "PRI * HTTP/2.0")
                            {
                                // Route by ALPN h2 or inbound prior-knowledge h2c.
                                if (clientStream.Connection.NegotiatedApplicationProtocol != SslApplicationProtocol.Http2
                                    && !clientStream.Connection.Http2CleartextClient)
                                {
                                    await TcpConnectionFactory.Release(prefetchConnectionTask, true);
                                    throw new InvalidDataException(
                                        "HTTP/2 Protocol violation. Received the HTTP/2 connection preface on a " +
                                        $"connection that negotiated '{clientStream.Connection.NegotiatedApplicationProtocol}' " +
                                        "via ALPN instead of 'h2'.");
                                }

                                // HTTP/2 Connection Preface
                                var line = await clientStream.ReadLineAsync(cancellationToken);
                                if (line != string.Empty)
                                {
                                    await TcpConnectionFactory.Release(prefetchConnectionTask, true);
                                    throw new InvalidDataException(
                                        $"HTTP/2 Protocol violation. Empty string expected, '{line}' received");
                                }

                                line = await clientStream.ReadLineAsync(cancellationToken);
                                if (line != "SM")
                                {
                                    await TcpConnectionFactory.Release(prefetchConnectionTask, true);
                                    throw new InvalidDataException($"HTTP/2 Protocol violation. 'SM' expected, '{line}' received");
                                }

                                line = await clientStream.ReadLineAsync(cancellationToken);
                                if (line != string.Empty)
                                {
                                    await TcpConnectionFactory.Release(prefetchConnectionTask, true);
                                    throw new InvalidDataException(
                                        $"HTTP/2 Protocol violation. Empty string expected, '{line}' received");
                                }

                                if (requiresH3Bridge)
                                {
                                    // HTTPS/SVCB DNS or forced Http3: release any prefetched TCP connection
                                    // and route every h2 stream to the QUIC origin via the H3 bridge.
                                    await TcpConnectionFactory.Release(prefetchConnectionTask, true);
                                    prefetchConnectionTask = null;
                                    await SendHttp2ToHttp3Bridge(clientStream, endPoint, null, null,
                                        httpsHostName, args.ForwardHttpsPort, cancellationTokenSource,
                                        args.UpstreamHttpProtocol);
                                    return;
                                }

                                if (requiresHttp11Bridge)
                                {
                                    // UpstreamHttpProtocol.Http11 + AllowHttpProtocolTranslation: no origin
                                    // connection was negotiated/retained above - every h2 stream on this
                                    // connection instead gets its own independently managed HTTP/1.1 origin
                                    // connection from SendHttp2ToHttp11Bridge, identical to the explicit handler.
                                    await SendHttp2ToHttp11Bridge(clientStream, endPoint, null, null, httpsHostName,
                                        args.ForwardHttpsPort, http2ConnectHost, http2ConnectPort,
                                        cancellationTokenSource);
                                    return;
                                }

                                if (Routing.ReverseProxyFastPath.RequiresPerRequestDispatch(ReverseProxy, endPoint))
                                {
                                    await TcpConnectionFactory.Release(prefetchConnectionTask, true);
                                    prefetchConnectionTask = null;
                                    await SendHttp2ToHttp2DispatchBridge(clientStream, endPoint, null, null,
                                        httpsHostName, args.ForwardHttpsPort, http2ConnectHost, http2ConnectPort,
                                        cancellationTokenSource);
                                    return;
                                }

                                // Adopt the connection retained by NegotiateHttp2Async for this session
                                // instead of opening a brand new one, when it is still valid/healthy/
                                // correctly keyed - identical adoption logic to the explicit handler.
                                var originIsHttps = !endPoint.ForwardCleartext;
                                var sessionForCacheKey =
                                    new SessionEventArgs(this, endPoint, clientStream, null, cancellationTokenSource);
                                var expectedCacheKey = GetHttp2ConnectionCacheKey(sessionForCacheKey, httpsHostName,
                                    args.ForwardHttpsPort, http2ConnectHost, http2ConnectPort, originIsHttps);
                                var connection = await AdoptRetainedConnectionAsync(prefetchConnectionTask,
                                    expectedCacheKey,
                                    originIsHttps ? SslExtensions.Http2ProtocolAsList : null, sessionForCacheKey);
                                prefetchConnectionTask = null;

                                connection ??= (await TcpConnectionFactory.GetServerConnection(this, httpsHostName,
                                    args.ForwardHttpsPort, HttpHeader.Version20, originIsHttps,
                                    originIsHttps ? SslExtensions.Http2ProtocolAsList : null,
                                    true, sessionForCacheKey, UpStreamEndPoint,
                                    originIsHttps ? UpStreamHttpsProxy : UpStreamHttpProxy, true, false,
                                    cancellationToken, http2ConnectHost, http2ConnectPort))!;
                                if (connection is { Http2Cleartext: false } && !originIsHttps)
                                    connection.Http2Cleartext = true;

                                var capabilityCacheKey = GetHttp2CapabilityCacheKey(sessionForCacheKey, httpsHostName,
                                    args.ForwardHttpsPort, http2ConnectHost, http2ConnectPort, originIsHttps);
                                connection = await EnsureHttp2OriginConnectionAsync(connection, capabilityCacheKey,
                                    sessionForCacheKey, args.AllowHttpProtocolTranslation);
                                if (connection == null)
                                {
                                    await SendHttp2ToHttp11Bridge(clientStream, endPoint, null, null, httpsHostName,
                                        args.ForwardHttpsPort, http2ConnectHost, http2ConnectPort,
                                        cancellationTokenSource);
                                    return;
                                }

                                try
                                {
                                    var connectionPreface = new ReadOnlyMemory<byte>(Http2Helper.ConnectionPreface);
                                    connection.Http2SessionStarted = true;
                                    await connection.Stream.WriteAsync(connectionPreface, cancellationToken);
                                    // MITM: do not emit proxy SETTINGS or WINDOW_UPDATE here. RFC 7540 §3.5 requires
                                    // SETTINGS immediately after the preface; SendHttp2 relays the browser's SETTINGS
                                    // first, then appends the Chrome-sized connection WINDOW_UPDATE. A proxy SETTINGS
                                    // would produce an origin ACK that gets forwarded as an unexpected SETTINGS ACK.
                                    await Http2Helper.SendHttp2(clientStream, connection.Stream,
                                        () => new SessionEventArgs(this, endPoint, clientStream, null,
                                            cancellationTokenSource),
                                        // Warm H2↔H2: BeforeRequest only (no mid-connection H3 upgrade).
                                        (sessionArgs, ctx) => OnBeforeRequest(sessionArgs),
                                        (sessionArgs, ctx) => OnBeforeResponse(sessionArgs),
                                        sessionArgs => OnAfterResponse(sessionArgs),
                                        headers => PrepareRequestHeaders(headers),
                                        cancellationTokenSource, clientStream.Connection.Id, logger,
                                        MaxDecodedHeaderListBytes, EnableRfc8441, ResourceLimits,
                                        originConnection: connection,
                                        httpInterceptionEnabled: NeedsHttpInterception(endPoint),
                                        shouldInterceptHttp: ShouldInterceptHttp,
                                        openOriginConnectionAsync: ct => OpenAdditionalOriginHttp2ConnectionAsync(
                                            httpsHostName, args.ForwardHttpsPort, http2ConnectHost, http2ConnectPort,
                                            originIsHttps, sessionForCacheKey, ct),
                                        // Transparent/socks MITM can finish unchanged H2↔H2 via compressed
                                        // relay (no Via). Requires static-table-only HPACK on both legs.
                                        forceStaticHpackForMitmUnchangedRelay: NeedsHttpInterception(endPoint),
                                        advertisesConnectProtocol: AdvertisesExtendedConnect(endPoint),
                                        advertiseWebTransport: AdvertisesWebTransport(endPoint));
                                }
                                catch
                                {
                                    await clientStream.ShutdownAndDrainAsync(Http2FailClosedCloseDrainTimeout)
                                        .ConfigureAwait(false);
                                    throw;
                                }
                                finally
                                {
                                    await TcpConnectionFactory.Release(connection, true);
                                }

                                return;
                            }

                            // "PRI" was peeked as the method but the full preface line did not match; the
                            // line has now been consumed. This mirrors the explicit CONNECT handler's
                            // handling of the same (never expected from a compliant client) edge case.
                        }
                    }
                    } // post-TLS HTTP/2 routing
                    } // !fallThroughOpaque (TLS + HTTP/2)
                    } // !fallThroughOpaque — MITM completed (or continued below for HTTP/1)
                }
                else
                {
                    var sessionArgs = new SessionEventArgs(this, endPoint, clientStream, null, cancellationTokenSource);
                    // SOCKS CONNECT already named the TCP target. Prefer that over SNI+443 defaults:
                    // SNI hostname with ForwardHttpsPort=443 is wrong when the SOCKS request used a
                    // non-443 port (e.g. a local test origin, or any explicit non-standard HTTPS port).
                    var forwardHttpsHostName = socksTargetHost
                                               ?? args.ForwardHttpsHostName
                                               ?? throw new InvalidOperationException(
                                                   "Forward HTTPS host is not set.");
                    var forwardHttpsPort = socksTargetHost != null ? port : args.ForwardHttpsPort;
                    var connection = (await TcpConnectionFactory.GetServerConnection(this, forwardHttpsHostName,
                        forwardHttpsPort,
                        HttpHeader.VersionUnknown, false, null,
                        true, sessionArgs, UpStreamEndPoint,
                        UpStreamHttpsProxy, true, false, cancellationToken))!;

                    try
                    {
                        var available = clientStream.Available;

                        if (available > 0)
                        {
                            // send the buffered data
                            var data = BufferPool.GetBuffer();
                            try
                            {
                                // clientStream.Available should be at most BufferSize because it is using the same buffer size
                                var remaining = available;
                                while (remaining > 0)
                                {
                                    var bytesRead = await clientStream.ReadAsync(data.AsMemory(0, remaining), cancellationToken);
                                    if (bytesRead == 0) break;

                                    remaining -= bytesRead;
                                    await connection.Stream.WriteAsync(data, 0, bytesRead, true, cancellationToken);
                                }
                            }
                            finally
                            {
                                BufferPool.ReturnBuffer(data);
                            }
                        }

                        if (!clientStream.IsClosed && !connection.Stream.IsClosed)
                            await TcpHelper.SendRaw(clientStream, connection.Stream, BufferPool,
                                null, null, cancellationTokenSource, logger);
                    }
                    finally
                    {
                        await TcpConnectionFactory.Release(connection, true);
                    }

                    return;
                }
            }
            } // end peek/legacy TLS path (clientStream was null)

            // HTTPS server created - we can now decrypt the client's traffic
            // Now create the request
            var prefetchTask = prefetchConnectionTask;
            prefetchConnectionTask = null;

            // For SOCKS endpoints: if the plaintext traffic does not start with a recognised HTTP method
            // (e.g. a raw TCP protocol tunnelled over SOCKS), relay it opaquely to the SOCKS target
            // instead of attempting HTTP parsing, which would fail and close the connection.
            if (socksTargetHost != null && !isHttps)
            {
                var method = await HttpHelper.GetMethod(clientStream, BufferPool, cancellationToken);
                if (method == KnownMethod.Invalid)
                {
                    await TcpConnectionFactory.Release(prefetchTask, true);
                    var session = new SessionEventArgs(this, endPoint, clientStream, null, cancellationTokenSource);
                    var connection = (await TcpConnectionFactory.GetServerConnection(this, socksTargetHost, port,
                        HttpHeader.VersionUnknown, false, null,
                        false, session, UpStreamEndPoint,
                        UpStreamHttpProxy ?? UpStreamHttpsProxy, true, false, cancellationToken))!;
                    try
                    {
                        await TcpHelper.SendRaw(clientStream, connection.Stream, BufferPool,
                            null, null, cancellationTokenSource, logger);
                    }
                    finally
                    {
                        await TcpConnectionFactory.Release(connection, true);
                    }

                    return;
                }

                if (method == KnownMethod.Pri)
                {
                    await HandleInboundHttp2CleartextAsync(endPoint, clientStream, clientConnection,
                        cancellationTokenSource, cancellationToken, socksTargetHost, port);
                    return;
                }
            }
            else if (!isHttps)
            {
                // Always detect prior-knowledge h2c before HTTP/1 parsing. When EnableHttp2 is false,
                // HandleInboundHttp2CleartextAsync rejects the preface (closes the client) instead of
                // hanging in H1 request parsing on "PRI * HTTP/2.0…".
                var method = await HttpHelper.GetMethod(clientStream, BufferPool, cancellationToken);
                if (method == KnownMethod.Pri)
                {
                    await HandleInboundHttp2CleartextAsync(endPoint, clientStream, clientConnection,
                        cancellationTokenSource, cancellationToken, socksTargetHost: null, port);
                    return;
                }
            }

            // Cleartext reverse (DecryptSsl=false): fire BeforeHttpAuthenticate for plain HTTP/1 as well
            // as h2c (h2c already invoked it above and returned). Without this, UpstreamHttpProtocol /
            // AllowHttpProtocolTranslation on DecryptSsl=false endpoints is ignored — the public event
            // docs promise it for cleartext sessions, not only prior-knowledge h2c.
            if (!isHttps && !endPoint.DecryptSsl && HasForwardTarget(endPoint))
            {
                var originalDestination = await TryResolveOriginalDestinationAsync(endPoint, clientConnection,
                    null, cancellationToken).ConfigureAwait(false);
                var seededHost = originalDestination?.HostName ?? endPoint.ForwardHost
                    ?? endPoint.GenericCertificateName;
                var seededPort = originalDestination?.Port ?? endPoint.ForwardPort ?? port;
                var httpArgs = new BeforeHttpAuthenticateEventArgs(this, clientConnection, cancellationTokenSource,
                    seededHost, seededPort);
                (endPoint as TransparentProxyEndPoint)?.ApplyProtocolDefaults(httpArgs);
                await endPoint.InvokeBeforeHttpAuthenticate(this, httpArgs, logger);
                if (cancellationTokenSource.IsCancellationRequested)
                    return;

                transparentUpstreamProtocol = httpArgs.UpstreamHttpProtocol;

                // H1 client → H2 origin bridge (mirror the TLS-decrypt RequiresH2OriginBridge path).
                if (EnableHttp2
                    && httpArgs.UpstreamHttpProtocol == UpstreamHttpProtocol.Http2
                    && httpArgs.AllowHttpProtocolTranslation)
                {
                    var identityHost = endPoint.GenericCertificateName;
                    var remoteHostName = identityHost;
                    var remotePort = httpArgs.ForwardPort;
                    string? http2ConnectHost = null;
                    int? http2ConnectPort = null;
                    if (!string.Equals(httpArgs.ForwardHostName, identityHost, StringComparison.OrdinalIgnoreCase))
                    {
                        http2ConnectHost = httpArgs.ForwardHostName;
                        http2ConnectPort = httpArgs.ForwardPort;
                    }

                    var negotiationSession =
                        new SessionEventArgs(this, endPoint, clientStream, null, cancellationTokenSource);
                    var negotiation = await ResolveHttp2ForClientAsync(negotiationSession,
                        clientOffersHttp2: false, remoteHostName, remotePort, http2ConnectHost, http2ConnectPort,
                        httpArgs.UpstreamHttpProtocol, httpArgs.AllowHttpProtocolTranslation,
                        EnableTcpServerConnectionPrefetch, cancellationToken,
                        originIsHttps: !endPoint.ForwardCleartext);

                    if (negotiation.RequiresH2OriginBridge)
                    {
                        await SendHttp11ToHttp2Bridge(clientStream, endPoint, null, null, remoteHostName,
                            remotePort, http2ConnectHost, http2ConnectPort, negotiation.RetainedConnectionTask,
                            cancellationTokenSource);
                        return;
                    }
                }
            }

            // Cleartext-listen reverse (DecryptSsl=false): origin TLS follows ForwardCleartext,
            // matching inbound-h2c (originIsHttps: !ForwardCleartext). DecryptSsl=true endpoints that
            // still receive plain HTTP keep isHttps=false (existing reverse-proxy test fixture shape).
            // Keyed on ForwardHost only: a resolver-only endpoint forwards to a cleartext origin, so it
            // must not be promoted to an origin-TLS connection just because a resolver is configured.
            if (!isHttps && !endPoint.DecryptSsl && !string.IsNullOrEmpty(endPoint.ForwardHost))
                isHttps = !endPoint.ForwardCleartext;

            await HandleHttpSessionRequest(endPoint, clientStream, cancellationTokenSource,
                prefetchConnectionTask: prefetchTask, isHttps: isHttps,
                upstreamHttpProtocol: transparentUpstreamProtocol);
        }
        catch (ProxyException e)
        {
            OnException(clientStream, e);
        }
        catch (IOException e)
        {
            OnException(clientStream, new Exception("Connection was aborted", e));
        }
        catch (SocketException e)
        {
            OnException(clientStream, new Exception("Could not connect", e));
        }
        catch (OperationCanceledException e)
        {
            ProxyDiagnostics.ReportException(logger, "Client session cancelled", e);
        }
        catch (Exception e)
        {
            OnException(clientStream, new Exception("Error occured in whilst handling the client", e));
        }
        finally
        {
            if (!cancellationTokenSource.IsCancellationRequested) await cancellationTokenSource.CancelAsync();
            try
            {
                TrackBackground(AbandonDeferredHttp2Negotiation(deferredHttp2Negotiation));
                await TcpConnectionFactory.Release(prefetchConnectionTask, true);
                if (backgroundTasks != null) await backgroundTasks;
                if (clientStream != null)
                    await clientStream.DisposeAsync();
            }
            finally
            {
                ReturnSessionCancellation(cancellationTokenSource);
            }
        }
    }

    /// <summary>
    ///     Transparent reverse / SOCKS cleartext: client spoke prior-knowledge HTTP/2 (h2c).
    ///     Consumes the connection preface and routes to MITM or H2→H1 / H2→H3 bridges — no client TLS.
    /// </summary>
    private async Task HandleInboundHttp2CleartextAsync(TransparentBaseProxyEndPoint endPoint,
        HttpClientStream clientStream, TcpClientConnection clientConnection,
        CancellationTokenSource cancellationTokenSource, CancellationToken cancellationToken,
        string? socksTargetHost, int port)
    {
        if (!EnableHttp2)
        {
            throw new ProxyHttpException(
                "Received an HTTP/2 connection preface on a cleartext connection, but EnableHttp2 is false.",
                null, null);
        }

        await ConsumeHttp2ConnectionPrefaceAsync(clientStream, cancellationToken);

        clientConnection.Http2CleartextClient = true;
        clientConnection.NegotiatedApplicationProtocol = SslApplicationProtocol.Http2;

        var identityHost = endPoint.GenericCertificateName;
        var seededHost = socksTargetHost ?? endPoint.ForwardHost ?? identityHost;
        var seededPort = ResolveInboundHttp2CleartextPort(socksTargetHost, port, endPoint);

        var httpArgs = new BeforeHttpAuthenticateEventArgs(this, clientConnection, cancellationTokenSource,
            seededHost, seededPort);
        (endPoint as TransparentProxyEndPoint)?.ApplyProtocolDefaults(httpArgs);
        await endPoint.InvokeBeforeHttpAuthenticate(this, httpArgs, logger);
        if (cancellationTokenSource.IsCancellationRequested)
            return;

        var remoteHostName = identityHost;
        var remotePort = httpArgs.ForwardPort;
        string? http2ConnectHost = null;
        int? http2ConnectPort = null;
        if (!string.Equals(httpArgs.ForwardHostName, identityHost, StringComparison.OrdinalIgnoreCase))
        {
            http2ConnectHost = httpArgs.ForwardHostName;
            http2ConnectPort = httpArgs.ForwardPort;
        }

        var h3Route = ResolveHttp3Origin(remoteHostName, remotePort, httpArgs.UpstreamHttpProtocol,
            allowDnsProbe: true);
        if (h3Route.UseH3)
        {
            await SendHttp2ToHttp3Bridge(clientStream, endPoint, null, null,
                remoteHostName, remotePort, cancellationTokenSource, httpArgs.UpstreamHttpProtocol);
            return;
        }

        var negotiationSession = new SessionEventArgs(this, endPoint, clientStream, null, cancellationTokenSource);
        var negotiation = await ResolveHttp2ForClientAsync(negotiationSession, clientOffersHttp2: true,
            remoteHostName, remotePort, http2ConnectHost, http2ConnectPort,
            httpArgs.UpstreamHttpProtocol, httpArgs.AllowHttpProtocolTranslation,
            EnableTcpServerConnectionPrefetch, cancellationToken,
            originIsHttps: !endPoint.ForwardCleartext);

        if (negotiation.RequiresHttp11Bridge)
        {
            await SendHttp2ToHttp11Bridge(clientStream, endPoint, null, null, remoteHostName,
                remotePort, http2ConnectHost, http2ConnectPort, cancellationTokenSource);
            return;
        }

        if (Routing.ReverseProxyFastPath.RequiresPerRequestDispatch(ReverseProxy, endPoint))
        {
            await TcpConnectionFactory.Release(negotiation.RetainedConnectionTask, true);
            await SendHttp2ToHttp2DispatchBridge(clientStream, endPoint, null, null, remoteHostName,
                remotePort, http2ConnectHost, http2ConnectPort, cancellationTokenSource);
            return;
        }

        if (negotiation.RequiresH2OriginBridge)
        {
            // Client already speaks h2c; H2-origin bridge is for H1 clients — should not happen.
            throw new ProxyHttpException(
                "Inbound h2c negotiated an H1-client-to-H2-origin bridge, which is not applicable.",
                null, negotiationSession);
        }

        if (!negotiation.OriginSupportsHttp2)
        {
            throw new ProxyHttpException(
                $"Inbound h2c requires an HTTP/2 origin for '{remoteHostName}:{remotePort}', but the origin " +
                "does not support HTTP/2 and AllowHttpProtocolTranslation did not select an H2→H1 bridge.",
                null, negotiationSession);
        }

        var originIsHttps = !endPoint.ForwardCleartext;
        var expectedCacheKey = GetHttp2ConnectionCacheKey(negotiationSession, remoteHostName, remotePort,
            http2ConnectHost, http2ConnectPort, originIsHttps);
        var connection = await AdoptRetainedConnectionAsync(negotiation.RetainedConnectionTask, expectedCacheKey,
            originIsHttps ? SslExtensions.Http2ProtocolAsList : null, negotiationSession);

        connection ??= (await TcpConnectionFactory.GetServerConnection(this, remoteHostName, remotePort,
            HttpHeader.Version20, originIsHttps,
            originIsHttps ? SslExtensions.Http2ProtocolAsList : null,
            true, negotiationSession, UpStreamEndPoint,
            originIsHttps ? UpStreamHttpsProxy : UpStreamHttpProxy, true, false,
            cancellationToken, http2ConnectHost, http2ConnectPort))!;
        if (connection is { Http2Cleartext: false } && !originIsHttps)
            connection.Http2Cleartext = true;

        var capabilityCacheKey = GetHttp2CapabilityCacheKey(negotiationSession, remoteHostName, remotePort,
            http2ConnectHost, http2ConnectPort, originIsHttps);
        connection = await EnsureHttp2OriginConnectionAsync(connection, capabilityCacheKey, negotiationSession,
            httpArgs.AllowHttpProtocolTranslation);
        if (connection == null)
        {
            await SendHttp2ToHttp11Bridge(clientStream, endPoint, null, null, remoteHostName,
                remotePort, http2ConnectHost, http2ConnectPort, cancellationTokenSource);
            return;
        }

        try
        {
            var connectionPreface = new ReadOnlyMemory<byte>(Http2Helper.ConnectionPreface);
            connection.Http2SessionStarted = true;
            await connection.Stream.WriteAsync(connectionPreface, cancellationToken);
            await Http2Helper.SendHttp2(clientStream, connection.Stream,
                () => new SessionEventArgs(this, endPoint, clientStream, null, cancellationTokenSource),
                (sessionArgs, ctx) => OnBeforeRequest(sessionArgs),
                (sessionArgs, ctx) => OnBeforeResponse(sessionArgs),
                sessionArgs => OnAfterResponse(sessionArgs),
                headers => PrepareRequestHeaders(headers),
                cancellationTokenSource, clientStream.Connection.Id, logger,
                MaxDecodedHeaderListBytes, EnableRfc8441, ResourceLimits,
                originConnection: connection,
                httpInterceptionEnabled: NeedsHttpInterception(endPoint),
                shouldInterceptHttp: ShouldInterceptHttp,
                openOriginConnectionAsync: ct => OpenAdditionalOriginHttp2ConnectionAsync(
                    remoteHostName, remotePort, http2ConnectHost, http2ConnectPort,
                    originIsHttps, negotiationSession, ct),
                forceStaticHpackForMitmUnchangedRelay: NeedsHttpInterception(endPoint),
                advertisesConnectProtocol: AdvertisesExtendedConnect(endPoint),
                advertiseWebTransport: AdvertisesWebTransport(endPoint));
        }
        catch
        {
            await clientStream.ShutdownAndDrainAsync(Http2FailClosedCloseDrainTimeout).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await TcpConnectionFactory.Release(connection, true);
        }
    }

    private static async Task ConsumeHttp2ConnectionPrefaceAsync(
        HttpClientStream clientStream, CancellationToken cancellationToken)
    {
        var httpCmd = await clientStream.ReadLineAsync(cancellationToken);
        if (httpCmd != "PRI * HTTP/2.0")
        {
            throw new InvalidDataException(
                $"HTTP/2 Protocol violation. Expected 'PRI * HTTP/2.0', got '{httpCmd}'.");
        }

        var line = await clientStream.ReadLineAsync(cancellationToken);
        if (line != string.Empty)
            throw new InvalidDataException($"HTTP/2 Protocol violation. Empty string expected, '{line}' received");

        line = await clientStream.ReadLineAsync(cancellationToken);
        if (line != "SM")
            throw new InvalidDataException($"HTTP/2 Protocol violation. 'SM' expected, '{line}' received");

        line = await clientStream.ReadLineAsync(cancellationToken);
        if (line != string.Empty)
            throw new InvalidDataException($"HTTP/2 Protocol violation. Empty string expected, '{line}' received");
    }

    private static int ResolveInboundHttp2CleartextPort(
        string? socksTargetHost, int port, TransparentBaseProxyEndPoint endPoint)
    {
        if (socksTargetHost != null)
            return port;

        if (endPoint.ForwardPort is { } forwardPort)
            return forwardPort;

        return endPoint.ForwardCleartext ? 80 : 443;
    }

    /// <summary>
    ///     True when something other than the TLS server name decides this connection's TCP target: a
    ///     fixed forward host, or an original-destination resolver.
    /// </summary>
    private static bool HasForwardTarget(TransparentBaseProxyEndPoint endPoint) =>
        !string.IsNullOrEmpty(endPoint.ForwardHost) ||
        endPoint.OriginalDestinationResolver is not null;

    /// <summary>
    ///     Consults the endpoint's <see cref="TransparentBaseProxyEndPoint.OriginalDestinationResolver" />,
    ///     if any, and reports <see langword="null" /> when it is absent, declines, or faults.
    ///     <para>
    ///         A resolver fault is expected (an unprivileged process cannot read <c>/dev/pf</c> or set
    ///         <c>IP_TRANSPARENT</c>), so it degrades to the endpoint's static forward target rather than
    ///         failing the connection.
    ///     </para>
    /// </summary>
    private async Task<(string HostName, int Port)?> TryResolveOriginalDestinationAsync(
        TransparentBaseProxyEndPoint endPoint, TcpClientConnection clientConnection, string? sniHostName,
        CancellationToken cancellationToken)
    {
        var resolver = endPoint.OriginalDestinationResolver;
        if (resolver is null) return null;

        // The kernel-backed resolvers need the accepted socket, not just its endpoints: the NAT state
        // (Linux) and the pf lookup key (macOS) live on the socket itself. Ask that contract first.
        if (resolver is ISocketOriginalDestinationResolver socketResolver &&
            clientConnection.ClientSocket is { } socket)
        {
            try
            {
                if (socketResolver.ResolveFromSocket(socket) is { } fromSocket &&
                    !string.IsNullOrEmpty(fromSocket.hostName) && fromSocket.port is >= 1 and <= 65535)
                {
                    clientConnection.OriginalDestination = fromSocket;
                    return fromSocket;
                }
            }
            catch (Exception ex) when (ex is SocketException or UnauthorizedAccessException
                                           or System.ComponentModel.Win32Exception or InvalidOperationException
                                           or PlatformNotSupportedException or NotSupportedException)
            {
                ProxyDiagnostics.ReportTrace(logger,
                    $"Socket original-destination resolver on {endPoint.IpAddress}:{endPoint.Port} declined: " +
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        if (clientConnection.LocalEndPoint is not IPEndPoint local ||
            clientConnection.RemoteEndPoint is not IPEndPoint remote)
        {
            return null;
        }

        try
        {
            var resolved = await resolver
                .ResolveAsync(local, remote, sniHostName, cancellationToken)
                .ConfigureAwait(false);
            if (resolved is not { } value) return null;
            if (string.IsNullOrEmpty(value.hostName) || value.port is < 1 or > 65535) return null;

            // Record it on the connection so every later hop (HTTP/1 keep-alive, H2 bridge, connect-target
            // resolution) sees the same origin without re-querying a privileged OS API per request.
            clientConnection.OriginalDestination = value;
            return value;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is SocketException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception or InvalidOperationException
                                       or PlatformNotSupportedException or NotSupportedException)
        {
            ProxyDiagnostics.ReportTrace(logger,
                $"Original-destination resolver on {endPoint.IpAddress}:{endPoint.Port} declined: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}