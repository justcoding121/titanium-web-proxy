#pragma warning disable CA1416 // QUIC APIs are platform-specific; the managed stack guards usage.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Quic;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Masque;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    /// <summary>
    ///     Accept loop for one injected listener. Each handshake becomes an HTTP/3 connection
    ///     aimed at <paramref name="endPoint" /> with the auth args captured during the handshake.
    /// </summary>
    internal async Task AcceptInjectedQuicConnectionsAsync(
        ManagedQuicListener listener,
        ProxyEndPoint endPoint,
        ConditionalWeakTable<ManagedQuicConnection, BeforeQuicAuthenticateEventArgs> pending,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ManagedQuicConnection connection;
            try
            {
                connection = await listener.AcceptConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error accepting injected QUIC connection on {EndPoint}", endPoint);
                if (listener.HasFailed)
                {
                    break;
                }

                continue;
            }

            if (!pending.TryGetValue(connection, out var authArgs))
            {
                _ = connection.CloseAsync(0x100, cancellationToken).AsTask();
                continue;
            }

            pending.Remove(connection);
            _ = RunManagedHttp3ConnectionAsync(connection, endPoint, authArgs, cancellationToken);
        }
    }

    /// <summary>
    ///     Certificate and <see cref="BeforeQuicAuthenticate" /> for one injected QUIC handshake.
    ///     The leaf uses client SNI, then the original target hostname. The resolved address is not a name.
    /// </summary>
    internal async ValueTask<ManagedQuicServerConnectionOptions> CreateInjectedQuicOptionsAsync(
        ManagedQuicConnection connection,
        ProxyEndPoint endPoint,
        string targetHost,
        int targetPort,
        SslClientHelloInfo hello,
        CancellationToken cancellationToken,
        ConditionalWeakTable<ManagedQuicConnection, BeforeQuicAuthenticateEventArgs> pending)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var certHost = string.IsNullOrEmpty(hello.ServerName) ? targetHost : hello.ServerName;
        var connectionCts = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectionCts.Token);
        var eventArgs = new BeforeQuicAuthenticateEventArgs(
            this,
            connectionCts,
            string.IsNullOrEmpty(hello.ServerName) ? null : hello.ServerName,
            targetHost,
            targetPort,
            connection.RemoteEndPoint,
            connection.LocalEndPoint);

        TimeSpan idleTimeout = TimeSpan.Zero;
        if (endPoint is IQuicInboundEndPoint inbound)
        {
            idleTimeout = inbound.IdleTimeout;
            await inbound.InvokeBeforeQuicAuthenticate(this, eventArgs, Logger).ConfigureAwait(false);
        }

        if (linked.IsCancellationRequested)
        {
            throw new OperationCanceledException(linked.Token);
        }

        pending.AddOrUpdate(connection, eventArgs);
        var cert = await CertificateManager.CreateServerCertificate(certHost).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"CertificateManager could not produce a certificate for '{certHost}'.");
        return new ManagedQuicServerConnectionOptions
        {
            AllowManagedStackUnderFips = AllowManagedStackUnderFips,
            MaxDatagramFrameSize = ManagedQuicDatagram.MaxFrameSize,
            IdleTimeout = idleTimeout,
            ServerAuthenticationOptions = new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SupportedServerSslProtocols,
                CertificateRevocationCheckMode = CheckCertificateRevocation,
                ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http3 },
            },
        };
    }

    private async Task RunManagedHttp3ConnectionAsync(
        ManagedQuicConnection connection,
        ProxyEndPoint endPoint,
        BeforeQuicAuthenticateEventArgs authArgs,
        CancellationToken cancellationToken)
    {
        await using (connection)
        {
            using var connectionCts = authArgs.TaskCancellationSource;
            try
            {
                await Http3Connection.RunAsync(
                    new ManagedHttp3Connection(connection),
                    endPoint,
                    authArgs,
                    this,
                    Logger,
                    cancellationToken,
                    onBeforeRequest: OnBeforeRequest,
                    onBeforeResponse: OnBeforeResponse,
                    onAfterResponse: OnAfterResponse).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogDebug(ex, "Injected QUIC connection closed with error");
            }
            finally
            {
                await connection.CloseAsync(0x100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Whether this CONNECT-UDP target should terminate inner QUIC.
    ///     Opaque relay (null setup) when the managed stack is off, decryption is off, the host is
    ///     excluded, or <see cref="ExplicitProxyEndPoint.BeforeTunnelConnectRequest" /> clears decryption.
    ///     <see cref="TunnelConnectSessionEventArgs.DenyConnect" /> rejects the tunnel.
    /// </summary>
    internal async Task<ConnectUdpMitmChoice> ResolveConnectUdpQuicSetupAsync(
        ProxyEndPoint endPoint,
        string targetHost,
        int targetPort,
        SessionEventArgs? session,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var decrypt = endPoint.DecryptSsl && !IsConnectUdpHostExcluded(targetHost);
        if (endPoint is ExplicitProxyEndPoint explicitEndPoint)
        {
            if (session is null)
            {
                return new ConnectUdpMitmChoice();
            }

            var decision = await EvaluateExplicitConnectUdpAsync(explicitEndPoint, targetHost, targetPort, session)
                .ConfigureAwait(false);
            if (decision.Denied)
            {
                return new ConnectUdpMitmChoice { Denied = true };
            }

            decrypt = decision.Decrypt;
        }

        if (!UseManagedQuicStack || !decrypt)
        {
            return new ConnectUdpMitmChoice();
        }

        return new ConnectUdpMitmChoice
        {
            Setup = new ConnectUdpQuicSetup(this, endPoint, targetHost, targetPort, AllowManagedStackUnderFips),
        };
    }

    private bool IsConnectUdpHostExcluded(string host) => ShouldBypassDecryptForLearnedHost(host);

    private async Task<(bool Denied, bool Decrypt)> EvaluateExplicitConnectUdpAsync(
        ExplicitProxyEndPoint endPoint,
        string targetHost,
        int targetPort,
        SessionEventArgs session)
    {
        var cts = new CancellationTokenSource();
        var authority = targetHost.Contains(':')
            ? "[" + targetHost + "]:" + targetPort.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : targetHost + ":" + targetPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var connectRequest = new ConnectRequest((ByteString)authority)
        {
            HttpVersion = session.HttpClient.Request.HttpVersion,
            RequestUriString8 = (ByteString)authority,
            Host = authority,
        };
        var stream = new HttpClientStream(
            this, session.ClientStream.Connection, Stream.Null, BufferPool, cts.Token, rentReadBuffer: false);
        var connectArgs = new TunnelConnectSessionEventArgs(this, endPoint, connectRequest, stream, cts);
        try
        {
            await endPoint.InvokeBeforeTunnelConnectRequest(this, connectArgs, logger).ConfigureAwait(false);
            if (connectArgs.DenyConnect)
            {
                return (true, false);
            }

            var decrypt = endPoint.DecryptSsl && connectArgs.DecryptSsl;
            if (decrypt && IsConnectUdpHostExcluded(targetHost))
            {
                decrypt = false;
                connectArgs.DecryptSsl = false;
            }

            return (false, decrypt);
        }
        finally
        {
            connectArgs.Dispose();
            await stream.DisposeAsync().ConfigureAwait(false);
            cts.Dispose();
        }
    }
}
