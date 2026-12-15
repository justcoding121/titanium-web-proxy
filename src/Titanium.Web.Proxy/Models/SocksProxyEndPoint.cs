using System;
using System.Diagnostics;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;

namespace Titanium.Web.Proxy.Models;

/// <summary>
///     A proxy end point client is not aware of.
///     Useful when requests are redirected to this proxy end point through port forwarding via router.
/// </summary>
[DebuggerDisplay("SOCKS: {IpAddress}:{Port}")]
public class SocksProxyEndPoint : TransparentBaseProxyEndPoint
{
    /// <summary>
    ///     Initialize a new instance.
    /// </summary>
    /// <param name="ipAddress">Listening Ip address.</param>
    /// <param name="port">Listening port.</param>
    /// <param name="decryptSsl">Should we decrypt ssl?</param>
    public SocksProxyEndPoint(IPAddress ipAddress, int port, bool decryptSsl = true) : base(ipAddress, port,
        decryptSsl)
    {
        GenericCertificateName = "localhost";
    }

    /// <summary>
    ///     Name of the Certificate need to be sent (same as the hostname we want to proxy).
    ///     This is valid only when UseServerNameIndication is set to false.
    /// </summary>
    public override string GenericCertificateName { get; set; }

    /// <summary>
    ///     Endpoint-scoped SOCKS5 username/password authenticator (RFC 1929).
    ///     When set, this takes precedence over <see cref="ProxyServer.ProxyBasicAuthenticateFunc" />
    ///     for clients on this endpoint. Username/password method is only offered during the SOCKS5
    ///     greeting when this callback or the global <see cref="ProxyServer.ProxyBasicAuthenticateFunc" />
    ///     is configured. SOCKS4 has no password authentication; when either callback is configured,
    ///     SOCKS4 CONNECT is rejected.
    /// </summary>
    public Func<SocksAuthenticateEventArgs, Task<bool>>? AuthenticateUserFunc { get; set; }

    /// <summary>
    ///     Offer SOCKS5 GSSAPI (method <c>0x01</c>, RFC 1961) on this endpoint and accept a client that
    ///     completes a <see cref="System.Net.Security.NegotiateAuthentication" /> handshake.
    ///     <para>
    ///         Off by default. It is also turned on implicitly when
    ///         <see cref="ProxyServer.ProxyNegotiateAuthenticateFunc" /> is configured, so an operator who
    ///         already accepts Negotiate over HTTP gets the SOCKS equivalent. The identity proved by the
    ///         handshake is the one a host callback authorizes; RFC 1961 message protection after the
    ///         greeting is not negotiated, which is what RFC 1961 §4 allows a server to decline.
    ///     </para>
    /// </summary>
    public bool EnableGssapiAuthentication { get; set; }

    /// <summary>
    ///     Package offered by the SOCKS5 GSSAPI acceptor. Null keeps the server-wide
    ///     <see cref="ProxyNegotiateAuthenticationOptions.Package" />, then <c>Negotiate</c>.
    /// </summary>
    public string? GssapiPackage { get; set; }

    /// <summary>
    ///     How long a client may take to complete the SOCKS greeting, authentication, and request
    ///     before the connection is closed. A stalled or silent client would otherwise hold a socket
    ///     forever. Zero or negative uses the 30 second default.
    /// </summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     How long a SOCKS <c>BIND</c> waits for the expected inbound peer before failing the request.
    ///     Zero or negative uses the 60 second default.
    /// </summary>
    public TimeSpan BindTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     When set, a <c>BIND</c> request only accepts an inbound peer whose address matches the
    ///     address the client named in its request. Leave null (the default) to accept the first peer.
    /// </summary>
    public bool BindRequiresExpectedAddress { get; set; }

    /// <summary>The configured handshake timeout, or the 30 second default when unset.</summary>
    internal TimeSpan EffectiveHandshakeTimeout =>
        HandshakeTimeout > TimeSpan.Zero ? HandshakeTimeout : TimeSpan.FromSeconds(30);

    /// <summary>The configured BIND wait, or the 60 second default when unset.</summary>
    internal TimeSpan EffectiveBindTimeout =>
        BindTimeout > TimeSpan.Zero ? BindTimeout : TimeSpan.FromSeconds(60);

    /// <summary>
    ///     When true, a <c>CONNECT</c> request is verified with a real TCP connect to the target before
    ///     the success reply is written, so an unreachable target produces the matching SOCKS error
    ///     code instead of a granted connection that immediately closes. Default false: the target is
    ///     connected by the interception pipeline, which is what keeps MITM and HTTPS interception from
    ///     paying for a second connect.
    /// </summary>
    public bool VerifyConnectBeforeReply { get; set; }

    /// <summary>
    ///     Before Ssl authentication this event is fired.
    /// </summary>
    public event AsyncEventHandler<BeforeSslAuthenticateEventArgs>? BeforeSslAuthenticate; // NOSONAR S3264 -- Public extension event invoked by the proxy pipeline.

    internal override bool HasBeforeSslAuthenticateHandlers => BeforeSslAuthenticate != null;

    /// <summary>
    ///     This endpoint has no per-request authenticate callback of its own: its
    ///     <see cref="InvokeBeforeHttpAuthenticate" /> completes immediately, so nothing can be skipped by the inline
    ///     relay.
    /// </summary>
    internal override bool HasBeforeHttpAuthenticateHandlers => false;

    internal override async Task InvokeBeforeSslAuthenticate(ProxyServer proxyServer,
        BeforeSslAuthenticateEventArgs connectArgs, ILogger logger)
    {
        if (BeforeSslAuthenticate != null)
            await BeforeSslAuthenticate.InvokeAsync(proxyServer, connectArgs, logger);
    }

    internal override Task InvokeBeforeHttpAuthenticate(ProxyServer proxyServer,
        BeforeHttpAuthenticateEventArgs args, ILogger logger) => Task.CompletedTask;
}