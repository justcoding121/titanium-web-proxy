using System;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     The self-served listeners (CONNECT-UDP, MASQUE, WebTransport) read <c>Proxy-Authorization</c>
///     themselves. They used to accept Basic only, so a configured Bearer, Digest, or scheme authenticator
///     was silently unreachable there. These tests pin the shared helper they now use, and the 407
///     challenge set it advertises.
/// </summary>
[TestClass]
public class ListenerProxyAuthorizationTests
{
    private const string Realm = "TitaniumProxy";

    [TestMethod]
    public async Task Bearer_Header_ReachesTheBearerCallback()
    {
        using var proxy = new ProxyServer(false, false, false);
        string? seen = null;
        proxy.ProxyBearerAuthenticateFunc = (_, token) =>
        {
            seen = token;
            return Task.FromResult(token == "good");
        };

        Assert.IsTrue(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Bearer good", null));
        Assert.AreEqual("good", seen);

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Bearer bad", null));
    }

    [TestMethod]
    public async Task Bearer_TokenWithPadding_IsNotRejectedAsMalformed()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyBearerAuthenticateFunc = (_, token) => Task.FromResult(token == "abc==");

        // '=' padding is part of the token; treating a second space or '=' as malformed made real tokens
        // unusable on these listeners.
        Assert.IsTrue(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Bearer abc==", null));
    }

    [TestMethod]
    public async Task Bearer_WithoutCallbackConfigured_FailsClosed()
    {
        using var proxy = new ProxyServer(false, false, false);

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Bearer token", null));
    }

    [TestMethod]
    public async Task Basic_ListenerCallbackWinsOverServerWideCallback()
    {
        using var proxy = new ProxyServer(false, false, false);
        var serverCalls = 0;
        proxy.ProxyBasicAuthenticateFunc = (_, _, _) => { serverCalls++; return Task.FromResult(false); };

        var credentials = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("alice:secret"));

        var accepted = await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, credentials,
            (user, password) => Task.FromResult(user == "alice" && password == "secret"));

        Assert.IsTrue(accepted);
        Assert.AreEqual(0, serverCalls, "the listener's own Basic callback is the credential authority");
    }

    [TestMethod]
    public async Task Basic_ServerWideCallbackIsTheFallback()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyBasicAuthenticateFunc = (_, user, password) =>
            Task.FromResult(user == "alice" && password == "secret");

        var credentials = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("alice:secret"));
        Assert.IsTrue(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, credentials, null));

        var wrong = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("alice:nope"));
        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, wrong, null));
    }

    [TestMethod]
    public async Task Basic_MalformedBase64OrNoColon_FailsClosed()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(true);

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Basic ***not-base64***",
            null));

        var noColon = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("useronly"));
        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, noColon, null));

        var emptyUser = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(":password"));
        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, emptyUser, null));
    }

    [TestMethod]
    public async Task Basic_WithoutAnyCallback_FailsClosed()
    {
        using var proxy = new ProxyServer(false, false, false);
        var credentials = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("alice:secret"));

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, credentials, null));
    }

    [TestMethod]
    public async Task Digest_RealResponse_IsVerifiedOnAListenerPath()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });

        var challenge = proxy.BuildListenerProxyAuthenticateHeaders("masque")
            .First(h => h.Value.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase));

        Assert.IsTrue(DigestAuthenticationHelper.TryParseChallenge(challenge.Value["Digest ".Length..],
            out var parsed));

        var authorization = DigestAuthenticationHelper.BuildAuthorization(parsed.Algorithm, "alice",
            parsed.Realm, "CONNECT", "example.com:443", parsed.Nonce, parsed.Opaque, 1, "secret");

        Assert.IsTrue(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Digest " + authorization,
            null));
    }

    [TestMethod]
    public async Task Digest_WrongPasswordOnAListenerPath_IsRejected()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });

        var challenge = proxy.BuildListenerProxyAuthenticateHeaders("masque")
            .First(h => h.Value.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase));

        Assert.IsTrue(DigestAuthenticationHelper.TryParseChallenge(challenge.Value["Digest ".Length..],
            out var parsed));

        var authorization = DigestAuthenticationHelper.BuildAuthorization(parsed.Algorithm, "alice",
            parsed.Realm, "CONNECT", "example.com:443", parsed.Nonce, parsed.Opaque, 1, "wrong");

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Digest " + authorization,
            null));
    }

    [TestMethod]
    public async Task Scheme_Header_ReachesTheSchemeCallback()
    {
        using var proxy = new ProxyServer(false, false, false);
        string? seenScheme = null;
        proxy.ProxySchemeAuthenticateFunc = (_, scheme, token) =>
        {
            seenScheme = scheme;
            return Task.FromResult(token == "tok"
                ? ProxyAuthenticationContext.Succeeded()
                : ProxyAuthenticationContext.Failed());
        };

        // These listeners pass a null session for the header-only phase, so a scheme callback that needs a
        // session is simply not consulted rather than crashing.
        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Negotiate tok", null));
        Assert.IsNull(seenScheme);
    }

    [TestMethod]
    public async Task Scheme_ContinuationIsNotHonouredOnAListenerPath()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxySchemeAuthenticateFunc = (_, _, _) =>
            Task.FromResult(ProxyAuthenticationContext.NeedContinuation("Negotiate round2"));

        // A single-request listener has no next leg to carry a continuation into, so it must deny rather
        // than report success on an unfinished handshake.
        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Negotiate tok", null));
    }

    [TestMethod]
    public async Task UnknownScheme_WithoutSchemeCallback_FailsClosed()
    {
        using var proxy = new ProxyServer(false, false, false);

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Custom token", null));
    }

    [TestMethod]
    public async Task Scheme_WithASession_IsConsultedAndRecordsTheIdentity()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxySchemeAuthenticateFunc = (_, scheme, token) =>
            Task.FromResult(scheme == "Custom" && token == "tok"
                ? ProxyAuthenticationContext.Succeeded(new GenericIdentity("alice", "Negotiate"))
                : ProxyAuthenticationContext.Failed());

        using var session = Support.TestSessions.Create(proxy);

        Assert.IsTrue(await proxy.AuthenticateProxyAuthorizationHeaderAsync(session, "Custom tok", null));
        Assert.AreEqual("alice", session.RemoteIdentity?.Name);
        Assert.AreEqual("Negotiate", session.RemoteIdentity?.AuthenticationType);

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(session, "Custom wrong", null));
    }

    [TestMethod]
    public async Task Scheme_WithASession_FailureDoesNotRecordAnIdentity()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxySchemeAuthenticateFunc = (_, _, _) =>
            Task.FromResult(ProxyAuthenticationContext.Failed());

        using var session = Support.TestSessions.Create(proxy);

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(session, "Negotiate tok", null));
        Assert.IsNull(session.RemoteIdentity);
    }

    [TestMethod]
    public async Task MissingOrMalformedHeader_FailsClosed()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(true);

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, null, null));
        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "   ", null));

        // A leading space leaves an empty scheme name.
        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, " Basic abc", null));

        // No scheme at all.
        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null, "Basic", null));
    }

    [TestMethod]
    public void BuildListenerProxyAuthenticateHeaders_AdvertisesEveryConfiguredScheme()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(true);
        proxy.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "s" });
        proxy.ProxyBearerAuthenticateFunc = (_, _) => Task.FromResult(true);
        proxy.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(true);
        proxy.ProxyAuthenticationSchemes = ["Custom"];

        var values = proxy.BuildListenerProxyAuthenticateHeaders("masque").Select(h => h.Value).ToList();

        Assert.AreEqual(5, values.Count, string.Join(" | ", values));
        Assert.IsTrue(values.Any(v => v.StartsWith("Basic realm=", StringComparison.Ordinal)));
        Assert.IsTrue(values.Any(v => v.StartsWith("Digest realm=", StringComparison.Ordinal)));
        Assert.IsTrue(values.Any(v => v.StartsWith("Bearer realm=", StringComparison.Ordinal)));
        Assert.IsTrue(values.Contains("Negotiate"));
        Assert.IsTrue(values.Contains("Custom"));
    }

    [TestMethod]
    public void BuildListenerProxyAuthenticateHeaders_UsesConfiguredRealmAndPackage()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyAuthenticationRealm = "OperatorRealm";
        proxy.ProxyNegotiateAuthentication.Package = "NTLM";
        proxy.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(true);
        proxy.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(true);

        var values = proxy.BuildListenerProxyAuthenticateHeaders("masque").Select(h => h.Value).ToList();

        Assert.IsTrue(values.Contains("Basic realm=\"OperatorRealm\""), string.Join(" | ", values));
        Assert.IsTrue(values.Contains("NTLM"), string.Join(" | ", values));
    }

    [TestMethod]
    public void BuildListenerProxyAuthenticateHeaders_WithNothingConfigured_IsEmpty()
    {
        using var proxy = new ProxyServer(false, false, false);

        Assert.AreEqual(0, proxy.BuildListenerProxyAuthenticateHeaders("masque").Count);
    }

    [TestMethod]
    public void BuildListenerProxyAuthenticateHeaders_ListenerBasicAuthAdvertisesBasic()
    {
        using var proxy = new ProxyServer(false, false, false);

        // The listener's own options carry a Basic callback, so its challenge must offer Basic even though
        // no server-wide callback is set. The realm is the proxy realm (not the listener name), because a
        // Digest client hashes the realm into its response and a per-listener realm would break HA1.
        var values = proxy.BuildListenerProxyAuthenticateHeaders("masque", listenerBasicAuth: true)
            .Select(h => h.Value).ToList();

        Assert.AreEqual(1, values.Count);
        Assert.AreEqual("Basic realm=\"TitaniumProxy\"", values[0]);
    }

    [TestMethod]
    public void BuildListenerProxyAuthenticateHeaders_EmptyProxyRealm_FallsBackToListenerName()
    {
        using var proxy = new ProxyServer(false, false, false) { ProxyAuthenticationRealm = string.Empty };
        proxy.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(true);

        var values = proxy.BuildListenerProxyAuthenticateHeaders("masque").Select(h => h.Value).ToList();

        Assert.AreEqual("Basic realm=\"masque\"", values[0]);
    }

    [TestMethod]
    public void BuildListenerProxyAuthenticateHeaders_DigestChallengeOmitsStale()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyDigestAuthentication.Algorithm = DigestAuthenticationHelper.Sha256;
        proxy.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "s" });

        var value = proxy.BuildListenerProxyAuthenticateHeaders("masque")[0].Value;

        Assert.IsFalse(value.Contains("stale", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(value.Contains("algorithm=SHA-256", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Digest_StaleNonceOnAListenerPath_IsRejectedSoTheClientCanRetry()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyDigestAuthentication.NonceLifetime = TimeSpan.FromMinutes(1);
        proxy.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });

        // A genuine nonce older than the configured lifetime: the caller must see a rejection (and answer
        // its own 407) rather than an acceptance based on an expired nonce.
        var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow.AddMinutes(-10));
        var authorization = DigestAuthenticationHelper.BuildAuthorization(DigestAuthenticationHelper.Md5,
            "alice", Realm, "CONNECT", "example.com:443", nonce, null, 1, "secret");

        Assert.IsFalse(await proxy.AuthenticateProxyAuthorizationHeaderAsync(null,
            "Digest " + authorization, null));
    }

    [TestMethod]
    public async Task Digest_MissingUri_UsesTheFallbackTarget()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });

        var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow);

        // No uri parameter: the verification must fall back to the target the listener parsed itself.
        var authorization = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5,
            "alice", Realm, "CONNECT", "/fallback", nonce, "cn", "auth", "00000001", "secret");

        var header = $"username=\"alice\", realm=\"{Realm}\", nonce=\"{nonce}\", response=\"{authorization}\", "
                     + "qop=auth, nc=00000001, cnonce=\"cn\"";

        Assert.IsTrue(await proxy.AuthenticateDigestHeaderValueAsync(null, header, "CONNECT", "/fallback"));
    }

    [TestMethod]
    public async Task Digest_WithASession_StillRecordsTheIdentity()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });

        using var session = Support.TestSessions.Create(proxy);

        var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow);
        var authorization = DigestAuthenticationHelper.BuildAuthorization(DigestAuthenticationHelper.Md5,
            "alice", Realm, session.HttpClient.Request.Method, session.HttpClient.Request.RequestUriString,
            nonce, null, 1, "secret");

        Assert.IsTrue(await proxy.AuthenticateDigestHeaderValueAsync(session, authorization,
            session.HttpClient.Request.Method, session.HttpClient.Request.RequestUriString));

        Assert.IsNotNull(session.RemoteIdentity);
        Assert.AreEqual("alice", session.RemoteIdentity!.Name);
        Assert.AreEqual("Digest", session.RemoteIdentity.AuthenticationType);
    }

    [TestMethod]
    public async Task Digest_FailedLegWithASession_WritesA407()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });

        using var session = Support.TestSessions.Create(proxy);

        var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow);
        var authorization = DigestAuthenticationHelper.BuildAuthorization(DigestAuthenticationHelper.Md5,
            "alice", Realm, session.HttpClient.Request.Method, session.HttpClient.Request.RequestUriString,
            nonce, null, 1, "wrong");

        Assert.IsFalse(await proxy.AuthenticateDigestHeaderValueAsync(session, authorization,
            session.HttpClient.Request.Method, session.HttpClient.Request.RequestUriString));

        // A pipeline session must receive the challenge the client can answer, not just a bare false.
        Assert.AreEqual(407, session.HttpClient.Response.StatusCode);
        Assert.IsNotNull(session.HttpClient.Response.Headers.GetFirstHeader("Proxy-Authenticate"));
    }

    [TestMethod]
    public void SessionRemoteIdentity_FirstValueWins()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = Support.TestSessions.Create(proxy);

        session.SetRemoteIdentity(new GenericIdentity("first", "Negotiate"));
        session.SetRemoteIdentity(new GenericIdentity("second", "NTLM"));

        Assert.AreEqual("first", session.RemoteIdentity?.Name);
    }

    [TestMethod]
    public void SessionRemoteIdentity_NullIsIgnored()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = Support.TestSessions.Create(proxy);

        session.SetRemoteIdentity(null);
        Assert.IsNull(session.RemoteIdentity);
    }
}
