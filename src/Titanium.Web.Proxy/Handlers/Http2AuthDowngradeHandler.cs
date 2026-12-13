using System.IO;
using System.Net;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    /// <summary>
    ///     True when an origin response is a connection-bound authentication challenge
    ///     (<c>401</c>/<c>407</c> with <c>NTLM</c>/<c>Negotiate</c>/<c>Kerberos</c>) that cannot be carried
    ///     on an HTTP/2 stream, so the stream must be reset with <c>HTTP_1_1_REQUIRED</c>.
    ///     <para>
    ///         NTLM/Negotiate/Kerberos bind every handshake leg to one TCP connection
    ///         (<c>ISC_REQ_CONNECTION</c>). HTTP/2 multiplexes streams onto one connection, and RFC 7540
    ///         §9.1.2 forbids carrying such a handshake on it, so the exchange cannot complete there whatever
    ///         the proxy does. <c>RST_STREAM(HTTP_1_1_REQUIRED)</c> is the protocol-defined way to say so:
    ///         the client re-issues the request over HTTP/1.1, where the handshake has a real connection to
    ///         bind to.
    ///     </para>
    ///     <para>
    ///         Both <c>WWW-Authenticate</c> (origin 401) and <c>Proxy-Authenticate</c> (407, whether the
    ///         hop is an upstream proxy or this proxy's own client-facing challenge) are considered: neither
    ///         can complete on an HTTP/2 stream.
    ///     </para>
    /// </summary>
    internal bool ShouldDowngradeHttp2ForConnectionBoundAuth(Response response)
    {
        if (!DowngradeHttp2OnConnectionBoundAuth) return false;

        if (response.StatusCode is not ((int)HttpStatusCode.Unauthorized
            or (int)HttpStatusCode.ProxyAuthenticationRequired))
            return false;

        return FindConnectionBoundChallengeScheme(response) != null;
    }

    /// <summary>
    ///     Queues <c>RST_STREAM(HTTP_1_1_REQUIRED)</c> for a bridged HTTP/2 stream and reports the required
    ///     downgrade through <see cref="AuthDiagnostic" />.
    /// </summary>
    /// <returns>True when the stream was reset, so the caller must stop the exchange.</returns>
    internal bool TryDowngradeHttp2ForConnectionBoundAuth(SessionEventArgs sessionArgs, int streamId,
        Http2ConnectionState connectionState, Stream clientStream)
    {
        var response = sessionArgs.HttpClient.Response;
        if (!ShouldDowngradeHttp2ForConnectionBoundAuth(response)) return false;

        QueueHttp11RequiredReset(connectionState, clientStream, streamId);
        RaiseHttp11RequiredForConnectionBoundAuth(sessionArgs, response);
        return true;
    }

    /// <summary>
    ///     Raises the structured diagnostic that explains an <c>HTTP_1_1_REQUIRED</c> reset, so an operator
    ///     sees why a stream was retired and what to configure to avoid the extra round trip.
    /// </summary>
    internal void RaiseHttp11RequiredForConnectionBoundAuth(SessionEventArgs sessionArgs, Response response)
    {
        var scheme = FindConnectionBoundChallengeScheme(response) ?? "NTLM/Negotiate";
        var host = sessionArgs.HttpClient.Request.Host ?? sessionArgs.HttpClient.Request.Authority.GetString();

        RaiseAuthDiagnostic(new AuthDiagnosticEventArgs(AuthDiagnosticKind.Http11Required, host,
            $"The origin requires {scheme} authentication, which cannot run on an HTTP/2 stream. The stream " +
            "was reset with HTTP_1_1_REQUIRED so the client retries over HTTP/1.1. Add the host to " +
            "ProxyServer.WinAuthHosts to offer http/1.1 from the start and avoid the extra round trip.")
        {
            Scheme = scheme,
            StatusCode = response.StatusCode,
            Session = sessionArgs
        });
    }

    /// <summary>
    ///     Queues <c>RST_STREAM(HTTP_1_1_REQUIRED)</c> through the same FIFO as the stream's other
    ///     client-bound frames, so it cannot overtake queued HEADERS/DATA on the wire.
    /// </summary>
    internal static void QueueHttp11RequiredReset(Http2ConnectionState connectionState, Stream clientStream,
        int streamId)
    {
        Http2Helper.QueueRstStreamFrame(connectionState, clientStream, streamId, Http2ErrorCode.Http11Required);
    }
}
