#pragma warning disable CA1416 // QUIC stream members are reached only after an HTTP/3 listener has started.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;
using SslExtensions = Titanium.Web.Proxy.Extensions.SslExtensions;

namespace Titanium.Web.Proxy;
public partial class ProxyServer
{
    /// <summary>
    ///     Classic HTTP/3 CONNECT (no <c>:protocol</c>) and <c>:protocol = connect-tcp</c> on an
    ///     explicit listener. Other extended-CONNECT tokens stay on their existing paths.
    /// </summary>
    internal bool ShouldHandleExplicitHttp3Connect(ProxyEndPoint endPoint, string method, string? protocol)
    {
        if (endPoint is not ExplicitProxyEndPoint || !string.Equals(method, "CONNECT", StringComparison.Ordinal))
            return false;

        if (protocol is null)
            return true;

        return ExtendedConnectProtocols.IsConnectTcp(protocol) && AdvertisesConnectTcp(endPoint);
    }

    /// <summary>
    ///     Authenticates the proxy client, raises the CONNECT events, then either decrypts the
    ///     inner TLS (HTTP/1.1 or HTTP/2 through the existing pipeline) or relays raw TCP.
    /// </summary>
    internal async Task RunExplicitHttp3ConnectAsync(
        Http3QuicStream stream,
        ExplicitProxyEndPoint endPoint,
        QuicClientConnection clientConnection,
        CancellationToken cancellationToken,
        QpackContext? qpackContext,
        string authority,
        string? scheme,
        string? protocol,
        List<(string Name, string Value)> regularHeaders)
    {
        var defaultPort = string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase) ? 80 : 443;
        if (!AuthorityParser.TryParse(authority, defaultPort, out var host, out var port) || host.Length == 0)
            throw new Http3StreamException(Http3ErrorCode.MessageError,
                "CONNECT :authority must be host or host:port.");

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var nullStream = new HttpClientStream(this, clientConnection, Stream.Null, BufferPool, cts.Token,
            rentReadBuffer: false);
        var connectRequest = new ConnectRequest((ByteString)authority)
        {
            HttpVersion = HttpHeader.Version30,
            RequestUriString8 = (ByteString)authority
        };
        foreach (var (name, value) in regularHeaders)
            connectRequest.Headers.AddHeader(new HttpHeader(name, value));

        var connectArgs = new TunnelConnectSessionEventArgs(this, endPoint, connectRequest, nullStream, cts);
        TcpServerConnection? opaqueConnection = null;
        try
        {
            await endPoint.InvokeBeforeTunnelConnectRequest(this, connectArgs, logger);
            var decryptSsl = DecideDecryptSsl(endPoint, connectArgs, host);
            if (await TryRejectConnectAsync(stream, connectArgs, qpackContext, cts.Token))
                return;

            if (!await TryAuthorizeConnectAsync(stream, endPoint, connectArgs, qpackContext, cts.Token))
                return;

            opaqueConnection = await TryPredialAsync(stream, endPoint, connectArgs, connectRequest, decryptSsl,
                qpackContext, cts.Token);
            if (connectArgs.HttpClient.Response.StatusCode is >= 400)
                return;

            await SendHttp3ConnectEstablishedAsync(stream, qpackContext, cts.Token);
            await endPoint.InvokeBeforeTunnelConnectResponse(this, connectArgs, logger, isClientHello: decryptSsl);

            if (decryptSsl)
            {
                connectRequest.IsHttps = true;
                connectRequest.TunnelType = protocol is null ? TunnelType.Https : TunnelType.Unknown;
                if (opaqueConnection != null)
                {
                    await TcpConnectionFactory.Release(opaqueConnection, true);
                    opaqueConnection = null;
                }

                await RunDecryptTunnelAsync(stream, endPoint, connectArgs, connectRequest, clientConnection, host,
                    port, cts);
                return;
            }

            var relayConnection = opaqueConnection;
            opaqueConnection = null;
            await RunOpaqueRelayAsync(stream, connectArgs, relayConnection, cts);
        }
        finally
        {
            if (opaqueConnection != null)
                await TcpConnectionFactory.Release(opaqueConnection, true);

            connectArgs.Dispose();
            cts.Dispose();
        }
    }

    private bool DecideDecryptSsl(ExplicitProxyEndPoint endPoint, TunnelConnectSessionEventArgs connectArgs, string host)
    {
        var decryptSsl = endPoint.DecryptSsl && connectArgs.DecryptSsl;
        if (decryptSsl && ShouldBypassDecryptForLearnedHost(host))
        {
            decryptSsl = false;
            connectArgs.DecryptSsl = false;
        }

        return decryptSsl;
    }

    private static async Task<bool> TryRejectConnectAsync(
        Http3QuicStream stream, TunnelConnectSessionEventArgs connectArgs,
        QpackContext? qpackContext, CancellationToken cancellationToken)
    {
        if (!connectArgs.DenyConnect)
            return false;

        if (connectArgs.HttpClient.Response.StatusCode == 0)
        {
            connectArgs.HttpClient.Response = new Response
            {
                HttpVersion = HttpHeader.Version30,
                StatusCode = (int)HttpStatusCode.Forbidden,
                StatusDescription = "Forbidden"
            };
        }

        await SendTerminalHttp3ResponseAsync(stream, connectArgs.HttpClient.Response, qpackContext, cancellationToken);
        return true;
    }

    private async Task<bool> TryAuthorizeConnectAsync(
        Http3QuicStream stream, ExplicitProxyEndPoint endPoint, TunnelConnectSessionEventArgs connectArgs,
        QpackContext? qpackContext, CancellationToken cancellationToken)
    {
        if (await CheckAuthorization(connectArgs, http3: true))
            return true;

        await endPoint.InvokeBeforeTunnelConnectResponse(this, connectArgs, logger);
        await SendTerminalHttp3ResponseAsync(stream, connectArgs.HttpClient.Response, qpackContext, cancellationToken);
        return false;
    }

    /// <summary>
    ///     Optional pre-200 TCP check. A failure is reported through
    ///     <see cref="ExplicitProxyEndPoint.BeforeTunnelConnectFailure" /> and answered on the
    ///     HTTP/3 stream. An opaque success is returned for the relay. A decrypt success is
    ///     released here; the inner HTTP pipeline opens the origin itself.
    /// </summary>
    private async Task<TcpServerConnection?> TryPredialAsync(
        Http3QuicStream stream, ExplicitProxyEndPoint endPoint, TunnelConnectSessionEventArgs connectArgs,
        ConnectRequest connectRequest, bool decryptSsl, QpackContext? qpackContext, CancellationToken cancellationToken)
    {
        if (!connectArgs.EstablishServerConnectionBeforeResponse)
            return null;

        var savedHttps = connectRequest.IsHttps;
        if (decryptSsl)
            connectRequest.IsHttps = true;

        try
        {
            var connection = await TcpConnectionFactory.GetServerConnection(this, connectArgs, true, default,
                !decryptSsl, cancellationToken);
            if (decryptSsl)
            {
                await TcpConnectionFactory.Release(connection, true);
                return null;
            }

            return connection;
        }
        catch (Exception ex)
        {
            connectRequest.IsHttps = savedHttps;
            var failureArgs = new TunnelConnectFailureEventArgs(this, connectArgs.ClientConnection, connectArgs, ex);
            await endPoint.InvokeBeforeTunnelConnectFailure(this, failureArgs, logger);
            failureArgs.Response.Headers.FixProxyHeaders();
            connectArgs.HttpClient.Response = failureArgs.Response;
            await SendTerminalHttp3ResponseAsync(stream, failureArgs.Response, qpackContext, cancellationToken);
            return null;
        }
    }

    private async Task RunDecryptTunnelAsync(
        Http3QuicStream stream, ExplicitProxyEndPoint endPoint, TunnelConnectSessionEventArgs connectArgs,
        ConnectRequest connectRequest, QuicClientConnection clientConnection, string host, int port,
        CancellationTokenSource cts)
    {
        var certificate = await CertificateManager.CreateServerCertificate(
                HttpHelper.GetWildCardDomainName(host, CertificateManager.DisableWildCardCertificates))
            ?? throw new InvalidOperationException($"CertificateManager returned null for '{host}'.");

        var dataStream = new Http3.Http3ConnectDataStream(stream, ResourceLimits.MaxHttp3FramePayloadBytes);
        var sslStream = new SslStream(dataStream, leaveInnerStreamOpen: false);
        try
        {
            var offerH2 = EnableHttp2 || connectArgs.UpstreamHttpProtocol == UpstreamHttpProtocol.Http3;
            var options = new SslServerAuthenticationOptions
            {
                ApplicationProtocols = offerH2
                    ? SslExtensions.Http2AndHttp11ProtocolAsList
                    : SslExtensions.Http11ProtocolAsList,
                ClientCertificateRequired = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };
            CertificateManager.ConfigureServerCertificate(options, certificate);
            ApplyListenerTlsPolicy(options);
            await sslStream.AuthenticateAsServerAsync(options, cts.Token);

            var innerConnection = new QuicClientConnection(this,
                (IPEndPoint)clientConnection.LocalEndPoint, (IPEndPoint)clientConnection.RemoteEndPoint);
            innerConnection.NegotiatedApplicationProtocol = sslStream.NegotiatedApplicationProtocol;
            innerConnection.SslProtocol = sslStream.SslProtocol;
            var inner = new HttpClientStream(this, innerConnection, sslStream, BufferPool, cts.Token);
            try
            {
                if (sslStream.NegotiatedApplicationProtocol == SslApplicationProtocol.Http2)
                {
                    connectRequest.TunnelType = TunnelType.Http2;
                    await DispatchDecryptedHttp2Async(inner, endPoint, connectArgs, connectRequest, host, port, cts);
                    return;
                }

                await HandleHttpSessionRequest(endPoint, inner, cts, connectArgs, null, isHttps: true,
                    connectArgs.UpstreamHttpProtocol);
            }
            finally
            {
                await inner.DisposeAsync();
                innerConnection.Dispose();
            }
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            ProxyLog.BrowserHandshakeFailed(logger, host, ex);
            throw new ProxyConnectException($"Couldn't authenticate host '{host}'.", ex, connectArgs);
        }
        finally
        {
            await CompleteTunnelWritesAsync(stream);
        }
    }

    private async Task DispatchDecryptedHttp2Async(
        HttpClientStream clientStream, ExplicitProxyEndPoint endPoint, TunnelConnectSessionEventArgs connectArgs,
        ConnectRequest connectRequest, string host, int port, CancellationTokenSource cts)
    {
        var method = await HttpHelper.GetMethod(clientStream, BufferPool, cts.Token);
        if (method != KnownMethod.Pri)
            throw new InvalidDataException("HTTP/2 connection preface was not present after ALPN h2.");

        var line = await clientStream.ReadLineAsync(cts.Token);
        if (line != "PRI * HTTP/2.0")
            throw new InvalidDataException($"HTTP/2 connection preface expected, '{line}' received.");

        line = await clientStream.ReadLineAsync(cts.Token);
        if (line != string.Empty)
            throw new InvalidDataException($"HTTP/2 connection preface expected an empty line, '{line}' received.");

        line = await clientStream.ReadLineAsync(cts.Token);
        if (line != "SM")
            throw new InvalidDataException($"HTTP/2 connection preface expected 'SM', '{line}' received.");

        line = await clientStream.ReadLineAsync(cts.Token);
        if (line != string.Empty)
            throw new InvalidDataException($"HTTP/2 connection preface expected an empty line, '{line}' received.");

        var route = ResolveHttp3Origin(host, port, connectArgs.UpstreamHttpProtocol, allowDnsProbe: false);
        if (route.UseH3 || connectArgs.UpstreamHttpProtocol == UpstreamHttpProtocol.Http3)
        {
            await SendHttp2ToHttp3Bridge(clientStream, endPoint, connectRequest, connectArgs.UserData, host, port,
                cts, connectArgs.UpstreamHttpProtocol);
            return;
        }

        if (connectArgs.UpstreamHttpProtocol == UpstreamHttpProtocol.Http11)
        {
            await SendHttp2ToHttp11Bridge(clientStream, endPoint, connectRequest, connectArgs.UserData, host, port,
                null, null, cts);
            return;
        }

        var connection = await TcpConnectionFactory.GetServerConnection(this, connectArgs, true,
            SslApplicationProtocol.Http2, true, cts.Token);
        try
        {
            connection.Http2SessionStarted = true;
            await connection.Stream.WriteAsync(Http2Helper.ConnectionPreface, cts.Token);
            await Http2Helper.SendHttp2(clientStream, connection.Stream,
                () => new SessionEventArgs(this, endPoint, clientStream, connectRequest, cts)
                {
                    UserData = connectArgs.UserData,
                    UpstreamHttpProtocol = connectArgs.UpstreamHttpProtocol
                },
                (args, _) => OnBeforeRequest(args),
                (args, _) => OnBeforeResponse(args),
                OnAfterResponse,
                headers => PrepareRequestHeaders(headers),
                cts, clientStream.Connection.Id, logger,
                MaxDecodedHeaderListBytes, EnableRfc8441, ResourceLimits,
                originConnection: connection,
                httpInterceptionEnabled: NeedsHttpInterception(endPoint),
                shouldInterceptHttp: ShouldInterceptHttp,
                advertisesConnectProtocol: AdvertisesExtendedConnect(endPoint),
                advertiseWebTransport: AdvertisesWebTransport(endPoint));
        }
        finally
        {
            await TcpConnectionFactory.Release(connection, true);
        }
    }

    private async Task RunOpaqueRelayAsync(
        Http3QuicStream stream, TunnelConnectSessionEventArgs connectArgs, TcpServerConnection? prefetched,
        CancellationTokenSource cts)
    {
        var connection = prefetched ?? await TcpConnectionFactory.GetServerConnection(this, connectArgs, true, default,
            true, cts.Token);
        try
        {
            var tunnel = new Http3.Http3ConnectDataStream(stream, ResourceLimits.MaxHttp3FramePayloadBytes);
            await TcpHelper.SendRaw(tunnel, connection.Stream, BufferPool, null, null, cts, logger);
        }
        finally
        {
            await TcpConnectionFactory.Release(connection, true);
            await CompleteTunnelWritesAsync(stream);
        }
    }

    private static async Task SendHttp3ConnectEstablishedAsync(
        Http3QuicStream stream, QpackContext? qpackContext, CancellationToken cancellationToken)
    {
        var headers = QpackEncoder.Encode(new (string, string)[] { (":status", "200") }, qpackContext);
        await Http3.Http3Frame.WriteAsync(stream, Http3.Http3FrameType.Headers, headers, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task SendTerminalHttp3ResponseAsync(
        Http3QuicStream stream, Response response, QpackContext? qpackContext, CancellationToken cancellationToken)
    {
        response.HttpVersion = HttpHeader.Version30;
        response.Headers.FixProxyHeaders();
        var headers = QpackEncoder.EncodeResponse(response, qpackContext);
        var body = response.BodyAvailable ? response.Body : null;
        if (body is { Length: > 0 })
        {
            await Http3.Http3Frame.WriteAsync(stream, Http3.Http3FrameType.Headers, headers, cancellationToken);
            await Http3.Http3Frame.WriteAsync(stream, Http3.Http3FrameType.Data, body, cancellationToken,
                completeWrites: true);
        }
        else
        {
            await Http3.Http3Frame.WriteAsync(stream, Http3.Http3FrameType.Headers, headers, cancellationToken,
                completeWrites: true);
        }

        await stream.FlushAsync(cancellationToken);
    }

    private static async Task CompleteTunnelWritesAsync(Http3QuicStream stream)
    {
        try
        {
            if (stream.CanWrite)
            {
                stream.CompleteWrites();
                await stream.FlushAsync(CancellationToken.None);
            }
        }
        catch (Exception)
        {
            // The client already reset the CONNECT stream.
        }
    }
}
#pragma warning restore CA1416
