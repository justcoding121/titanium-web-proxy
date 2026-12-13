using System;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    private const string ProxyAuthenticationInvalid = "Proxy Authentication Invalid";

    /// <summary>
    ///     Callback to authorize clients of this proxy instance.
    /// </summary>
    /// <param name="session">The session event arguments.</param>
    /// <returns>True if authorized.</returns>
    /// <summary>
    ///     True when this process requires proxy authentication. HTTP/3 then skips the session-less
    ///     tiny-GET path, because a 407 needs a session. Listeners with authentication left unset
    ///     keep the fast path.
    /// </summary>
    internal bool ProxyAuthenticationRequired =>
        ProxyBasicAuthenticateFunc is not null || ProxySchemeAuthenticateFunc is not null;

    internal Task<bool> CheckHttp3AuthorizationAsync(SessionEventArgs session) =>
        CheckAuthorization(session, http3: true);

    private async Task<bool> CheckAuthorization(SessionEventArgsBase session, bool http3 = false)
    {
        var basicAuthenticate = ProxyBasicAuthenticateFunc;
        var schemeAuthenticate = ProxySchemeAuthenticateFunc;

        // If we are not authorizing clients return true
        if (basicAuthenticate is null && schemeAuthenticate is null) return true;

        var httpHeaders = session.HttpClient.Request.Headers;

        try
        {
            var headerObj = httpHeaders.GetFirstHeader(KnownHeaders.ProxyAuthorization);
            if (headerObj == null)
            {
                session.HttpClient.Response = CreateAuthentication407Response("Proxy Authentication Required", http3: http3);
                return false;
            }

            var header = headerObj.Value;
            var firstSpace = header.IndexOf(' ');

            // header value should contain exactly 1 space
            if (firstSpace == -1 || header.IndexOf(' ', firstSpace + 1) != -1)
            {
                // Return not authorized
                session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
                return false;
            }

            var authenticationType = header.AsMemory(0, firstSpace);
            var credentials = header.AsMemory(firstSpace + 1);

            // Basic and scheme authentication may be configured together (e.g. Basic for legacy
            // clients, Negotiate for domain-joined ones). The incoming scheme decides the branch:
            // Basic credentials only ever reach the Basic callback, everything else only reaches the
            // scheme callback - a configured Basic callback must not force "Basic" on a
            // "Negotiate <token>" request.
            if (basicAuthenticate is not null &&
                KnownHeaders.ProxyAuthorizationBasic.Equals(authenticationType.Span))
                return await AuthenticateUserBasic(session, authenticationType, credentials,
                    basicAuthenticate, http3);

            if (schemeAuthenticate is not null)
                return await AuthenticateUserScheme(session, authenticationType, credentials,
                    schemeAuthenticate, http3);

            // Basic was configured but the client sent a different scheme it cannot serve.
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }
        catch (Exception e)
        {
            OnException(null, new ProxyAuthorizationException("Error whilst authorizing request", session, e,
                httpHeaders));

            // Return not authorized
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }
    }

    private async Task<bool> AuthenticateUserScheme(SessionEventArgsBase session,
        ReadOnlyMemory<char> authenticationType, ReadOnlyMemory<char> credentials,
        Func<SessionEventArgsBase, string, string, Task<ProxyAuthenticationContext>> proxySchemeAuthenticateFunc,
        bool http3)
    {
        var result = await proxySchemeAuthenticateFunc(session, authenticationType.ToString(),
            credentials.ToString());

        if (result.Result == ProxyAuthenticationResult.ContinuationNeeded)
        {
            session.HttpClient.Response =
                CreateAuthentication407Response(ProxyAuthenticationInvalid, result.Continuation, http3);

            return false;
        }

        if (result.Result == ProxyAuthenticationResult.Success) return true;

        // Failure must still produce a 407: returning false without writing a response let the
        // caller send an empty/aborted session instead of a challenge the client can answer.
        session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
        return false;
    }

    private async Task<bool> AuthenticateUserBasic(SessionEventArgsBase session,
        ReadOnlyMemory<char> authenticationType, ReadOnlyMemory<char> credentials,
        Func<SessionEventArgsBase, string, string, Task<bool>> proxyBasicAuthenticateFunc,
        bool http3)
    {
        if (!KnownHeaders.ProxyAuthorizationBasic.Equals(authenticationType.Span))
        {
            // Return not authorized
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }

        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(credentials.ToString()));
        var colonIndex = decoded.IndexOf(':');
        if (colonIndex == -1)
        {
            // Return not authorized
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);
            return false;
        }

        var username = decoded.Substring(0, colonIndex);
        var password = decoded.Substring(colonIndex + 1);
        var authenticated = await proxyBasicAuthenticateFunc(session, username, password);
        if (!authenticated)
            session.HttpClient.Response = CreateAuthentication407Response(ProxyAuthenticationInvalid, http3: http3);

        return authenticated;
    }

    /// <summary>
    ///     Create an authentication required response.
    /// </summary>
    /// <param name="description">Response description.</param>
    /// <param name="continuation">The continuation.</param>
    /// <returns></returns>
    private Response CreateAuthentication407Response(string description, string? continuation = null, bool http3 = false)
    {
        var response = new Response
        {
            HttpVersion = http3 ? HttpHeader.Version30 : HttpHeader.Version11,
            StatusCode = (int)HttpStatusCode.ProxyAuthenticationRequired,
            StatusDescription = description
        };

        if (!string.IsNullOrWhiteSpace(continuation))
            return http3
                ? CreateHttp3ContinuationResponse(response, continuation)
                : CreateContinuationResponse(response, continuation);

        if (ProxyBasicAuthenticateFunc != null)
            response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, $"Basic realm=\"{ProxyAuthenticationRealm}\"");

        if (ProxySchemeAuthenticateFunc != null)
            foreach (var scheme in ProxyAuthenticationSchemes)
                response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, scheme);

        // HTTP/3 has no Proxy-Connection. That header is the HTTP/1.1 close signal.
        if (!http3)
            response.Headers.AddHeader(KnownHeaders.ProxyConnection, KnownHeaders.ProxyConnectionClose);

        response.Headers.FixProxyHeaders();
        return response;
    }

    private static Response CreateHttp3ContinuationResponse(Response response, string continuation)
    {
        response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, continuation);
        response.Headers.FixProxyHeaders();
        return response;
    }

    private static Response CreateContinuationResponse(Response response, string continuation)
    {
        response.Headers.AddHeader(KnownHeaders.ProxyAuthenticate, continuation);

        response.Headers.AddHeader(KnownHeaders.ProxyConnection, KnownHeaders.ConnectionKeepAlive);

        response.Headers.FixProxyHeaders();

        return response;
    }
}