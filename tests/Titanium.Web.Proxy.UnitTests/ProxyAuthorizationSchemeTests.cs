using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;
using Titanium.Web.Proxy.Network.WinAuth.Security;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Downstream <c>Proxy-Authorization</c> schemes added in Phase 2: Bearer, RFC 7616 Digest, and the
///     built-in cross-platform Negotiate acceptor. Each scheme must be reachable with only its own
///     callback configured, must not be served by a different scheme's callback, and must fail closed.
/// </summary>
[TestClass]
public class ProxyAuthorizationSchemeTests
{
    private const string Realm = "TitaniumProxy";

    [TestMethod]
    public async Task Bearer_AcceptedToken_AllowsRequest()
    {
        using var proxy = StartProxy(p => p.ProxyBearerAuthenticateFunc =
            (_, token) => Task.FromResult(token == "good-token"));

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Bearer good-token");

        Assert.IsFalse(response.StartsWith("HTTP/1.1 407", StringComparison.Ordinal), response);
    }

    [TestMethod]
    public async Task Bearer_RejectedToken_Returns407AndAdvertisesBearer()
    {
        using var proxy = StartProxy(p => p.ProxyBearerAuthenticateFunc =
            (_, _) => Task.FromResult(false));

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Bearer wrong");

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
        StringAssert.Contains(response, "Proxy-Authenticate: Bearer realm=\"TitaniumProxy\"");
    }

    [TestMethod]
    public async Task Bearer_MissingHeader_ChallengesWithBearerScheme()
    {
        using var proxy = StartProxy(p => p.ProxyBearerAuthenticateFunc =
            (_, token) => Task.FromResult(token == "t"));

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port);

        AssertStatusLine(response, 407, "Proxy Authentication Required");
        StringAssert.Contains(response, "Proxy-Authenticate: Bearer realm=");
    }

    [TestMethod]
    public async Task Bearer_DoesNotReachBasicOrSchemeCallbacks()
    {
        var basicCalls = 0;
        var schemeCalls = 0;

        using var proxy = StartProxy(p =>
        {
            p.ProxyBasicAuthenticateFunc = (_, _, _) => { basicCalls++; return Task.FromResult(true); };
            p.ProxySchemeAuthenticateFunc = (_, _, _) =>
            {
                schemeCalls++;
                return Task.FromResult(ProxyAuthenticationContext.Succeeded());
            };
            p.ProxyAuthenticationSchemes = ["Negotiate"];
            p.ProxyBearerAuthenticateFunc = (_, token) => Task.FromResult(token == "t");
        });

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Bearer t");

        Assert.IsFalse(response.StartsWith("HTTP/1.1 407", StringComparison.Ordinal), response);
        Assert.AreEqual(0, basicCalls);
        Assert.AreEqual(0, schemeCalls);
    }

    [TestMethod]
    public async Task Bearer_RecordsRemoteIdentityOnSession()
    {
        var callbackSawSession = false;

        using var proxy = StartProxy(p => p.ProxyBearerAuthenticateFunc = (session, _) =>
        {
            callbackSawSession = session is not null;
            return Task.FromResult(true);
        });

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Bearer t");

        Assert.IsFalse(response.StartsWith("HTTP/1.1 407", StringComparison.Ordinal), response);

        // The bearer callback must receive the session, which is how a host attaches the caller identity
        // that a later delegation policy reads.
        Assert.IsTrue(callbackSawSession, "the bearer callback must receive the session");
    }

    [TestMethod]
    public async Task Digest_ValidResponse_AllowsRequest()
    {
        var captured = new ConcurrentQueue<ProxyDigestAuthorization>();

        using var proxy = StartProxy(p => p.ProxyDigestAuthenticateFunc = (_, user, authorization) =>
        {
            captured.Enqueue(authorization);
            return Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });
        });

        var port = proxy.ProxyEndPoints[0].Port;
        var challenge = await RequestDigestChallengeAsync(port, "alice");
        var authorization = AnswerChallenge(challenge, "alice", "secret", "CONNECT", "example.com:443");

        var response = await SendConnectAsync(port, "Digest " + authorization);

        Assert.IsFalse(response.StartsWith("HTTP/1.1 407", StringComparison.Ordinal), response);
        Assert.AreEqual(1, captured.Count);
        Assert.AreEqual("alice", captured.Single().UserName);
    }

    [TestMethod]
    public async Task Digest_ChallengeAdvertisesConfiguredAlgorithm()
    {
        using var proxy = StartProxy(p =>
        {
            p.ProxyDigestAuthentication.Algorithm = DigestAuthenticationHelper.Sha256;
            p.ProxyDigestAuthenticateFunc = (_, _, _) =>
                Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });
        });

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port);

        AssertStatusLine(response, 407, "Proxy Authentication Required");
        StringAssert.Contains(response, "Proxy-Authenticate: Digest realm=\"TitaniumProxy\"");
        StringAssert.Contains(response, "algorithm=SHA-256");
        StringAssert.Contains(response, "qop=\"auth\"");
    }

    [TestMethod]
    public async Task Digest_Sha256RoundTrips()
    {
        using var proxy = StartProxy(p =>
        {
            p.ProxyDigestAuthentication.Algorithm = DigestAuthenticationHelper.Sha256;
            p.ProxyDigestAuthenticateFunc = (_, _, _) =>
                Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });
        });

        var port = proxy.ProxyEndPoints[0].Port;
        var challenge = await RequestDigestChallengeAsync(port, "alice");
        var authorization = AnswerChallenge(challenge, "alice", "secret", "CONNECT", "example.com:443");

        var response = await SendConnectAsync(port, "Digest " + authorization);

        Assert.IsFalse(response.StartsWith("HTTP/1.1 407", StringComparison.Ordinal), response);
    }

    [TestMethod]
    public async Task Digest_WrongPassword_Returns407()
    {
        using var proxy = StartProxy(p => p.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" }));

        var port = proxy.ProxyEndPoints[0].Port;
        var challenge = await RequestDigestChallengeAsync(port, "alice");
        var authorization = AnswerChallenge(challenge, "alice", "not-the-password", "CONNECT",
            "example.com:443");

        var response = await SendConnectAsync(port, "Digest " + authorization);

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
    }

    [TestMethod]
    public async Task Digest_UnknownUser_Returns407WithoutHashComparison()
    {
        var calls = 0;

        using var proxy = StartProxy(p => p.ProxyDigestAuthenticateFunc = (_, _, _) =>
        {
            calls++;
            return Task.FromResult<ProxyDigestCredentials?>(null);
        });

        var port = proxy.ProxyEndPoints[0].Port;
        var challenge = await RequestDigestChallengeAsync(port, "nobody");
        var authorization = AnswerChallenge(challenge, "nobody", "secret", "CONNECT", "example.com:443");

        var response = await SendConnectAsync(port, "Digest " + authorization);

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task Digest_ForgedNonce_NeverReachesCredentialCallback()
    {
        var calls = 0;

        using var proxy = StartProxy(p => p.ProxyDigestAuthenticateFunc = (_, _, _) =>
        {
            calls++;
            return Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });
        });

        // A nonce the proxy never minted: its signature cannot verify, so no credential work happens.
        var authorization = DigestAuthenticationHelper.BuildAuthorization(DigestAuthenticationHelper.Md5,
            "alice", Realm, "CONNECT", "example.com:443", "forged-nonce-value", null, 1, "secret");

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Digest " + authorization);

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public async Task Digest_ReplayedNonceCount_IsRejected()
    {
        using var proxy = StartProxy(p => p.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" }));

        var port = proxy.ProxyEndPoints[0].Port;
        var challenge = await RequestDigestChallengeAsync(port, "alice");
        var authorization = AnswerChallenge(challenge, "alice", "secret", "CONNECT", "example.com:443");

        var first = await SendConnectAsync(port, "Digest " + authorization);
        Assert.IsFalse(first.StartsWith("HTTP/1.1 407", StringComparison.Ordinal), first);

        // Same response value, same nc: a replay, which must not be honoured a second time.
        var replayed = await SendConnectAsync(port, "Digest " + authorization);
        AssertStatusLine(replayed, 407, "Proxy Authentication Invalid");
    }

    [TestMethod]
    public async Task Digest_Ha1OnlyCredentials_VerifyWithoutPlaintext()
    {
        var ha1 = DigestAuthenticationHelper.ComputeHa1(DigestAuthenticationHelper.Md5, "alice", Realm, "secret");

        using var proxy = StartProxy(p => p.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Ha1 = ha1 }));

        var port = proxy.ProxyEndPoints[0].Port;
        var challenge = await RequestDigestChallengeAsync(port, "alice");
        var authorization = AnswerChallenge(challenge, "alice", "secret", "CONNECT", "example.com:443");

        var response = await SendConnectAsync(port, "Digest " + authorization);

        Assert.IsFalse(response.StartsWith("HTTP/1.1 407", StringComparison.Ordinal), response);
    }

    [TestMethod]
    public async Task Digest_AlgorithmMismatchWithStoredHa1_IsRejected()
    {
        var sha1 = DigestAuthenticationHelper.ComputeHa1(DigestAuthenticationHelper.Sha256, "alice", Realm,
            "secret");

        using var proxy = StartProxy(p => p.ProxyDigestAuthenticateFunc = (_, _, _) =>
            // The challenge advertises MD5 (the default) but the stored hash is SHA-256: verifying one
            // against the other would be a silent false accept, so it must fail instead.
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials
            {
                Ha1 = sha1,
                Algorithm = DigestAuthenticationHelper.Sha256
            }));

        var port = proxy.ProxyEndPoints[0].Port;
        var challenge = await RequestDigestChallengeAsync(port, "alice");
        var authorization = AnswerChallenge(challenge, "alice", "secret", "CONNECT", "example.com:443");

        var response = await SendConnectAsync(port, "Digest " + authorization);

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
    }

    [TestMethod]
    public async Task Digest_MalformedHeader_Returns407()
    {
        using var proxy = StartProxy(p => p.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" }));

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Digest username=\"alice\"");

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
    }

    [TestMethod]
    public async Task Digest_AuthIntQop_IsRejectedAsUnsupported()
    {
        var calls = 0;

        using var proxy = StartProxy(p => p.ProxyDigestAuthenticateFunc = (_, _, _) =>
        {
            calls++;
            return Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });
        });

        var port = proxy.ProxyEndPoints[0].Port;
        var challenge = await RequestDigestChallengeAsync(port, "alice");

        // Rewrite the qop to auth-int: buffering the request body before authenticating is not
        // something a streamed CONNECT tunnel can do, so the proxy must refuse rather than mis-verify.
        var authorization = AnswerChallenge(challenge, "alice", "secret", "CONNECT", "example.com:443")
            .Replace("qop=auth,", "qop=auth-int,", StringComparison.Ordinal);

        var response = await SendConnectAsync(port, "Digest " + authorization);

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public async Task Digest_AndBasicConfiguredTogether_AdvertiseBoth()
    {
        using var proxy = StartProxy(p =>
        {
            p.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(true);
            p.ProxyDigestAuthenticateFunc = (_, _, _) =>
                Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "s" });
        });

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port);

        AssertStatusLine(response, 407, "Proxy Authentication Required");
        StringAssert.Contains(response, "Proxy-Authenticate: Basic realm=");
        StringAssert.Contains(response, "Proxy-Authenticate: Digest realm=");
    }

    [TestMethod]
    public async Task Negotiate_Configured_ChallengesWithPackageName()
    {
        using var proxy = StartProxy(p => p.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(true));

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port);

        AssertStatusLine(response, 407, "Proxy Authentication Required");
        StringAssert.Contains(response, "Proxy-Authenticate: Negotiate");
    }

    [TestMethod]
    public async Task Negotiate_StartsHandshake_WithServerToken()
    {
        using var proxy = StartProxy(p => p.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(true));

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Negotiate");

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");

        // The acceptor answers with its own challenge token, which is what lets a client continue the
        // handshake instead of being told the scheme is unavailable.
        var challengeLine = response.Split("\r\n")
            .First(line => line.StartsWith("Proxy-Authenticate: Negotiate", StringComparison.OrdinalIgnoreCase));

        Assert.IsTrue(challengeLine.Length > "Proxy-Authenticate: Negotiate".Length + 1,
            $"expected a challenge token, got '{challengeLine}'");
        StringAssert.Contains(response, "Connection: keep-alive");
    }

    [TestMethod]
    public async Task Negotiate_ClientTokenWithoutServerChallenge_StartsFreshContext()
    {
        using var proxy = StartProxy(p => p.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(true));

        // A token arriving with no prior acceptor state cannot continue anything; the proxy must answer
        // with a fresh challenge rather than fail the connection.
        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port,
            "Negotiate " + Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }));

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
        StringAssert.Contains(response, "Proxy-Authenticate: Negotiate");
    }

    [TestMethod]
    public async Task Digest_ExpiredNonce_RechallengesWithStaleTrue()
    {
        using var proxy = StartProxy(p =>
        {
            p.ProxyDigestAuthentication.NonceLifetime = TimeSpan.FromMinutes(1);
            p.ProxyDigestAuthenticateFunc = (_, _, _) =>
                Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });
        });

        var lifetime = proxy.ProxyDigestAuthentication.NonceLifetime;
        Assert.AreEqual(TimeSpan.FromMinutes(1), lifetime);

        // A genuine nonce older than the configured lifetime must produce a stale=true re-challenge so
        // the client retries silently instead of prompting the user again.
        var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow.AddMinutes(-10));
        var authorization = DigestAuthenticationHelper.BuildAuthorization(DigestAuthenticationHelper.Md5,
            "alice", Realm, "CONNECT", "example.com:443", nonce, null, 1, "secret");

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Digest " + authorization);

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
        StringAssert.Contains(response, "stale=true");
    }

    [TestMethod]
    public async Task Digest_StaleRechallengeDisabled_RejectsWithoutStale()
    {
        using var proxy = StartProxy(p =>
        {
            p.ProxyDigestAuthentication.NonceLifetime = TimeSpan.FromMinutes(1);
            p.ProxyDigestAuthentication.RechallengeStaleNonce = false;
            p.ProxyDigestAuthenticateFunc = (_, _, _) =>
                Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" });
        });

        var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow.AddMinutes(-10));
        var authorization = DigestAuthenticationHelper.BuildAuthorization(DigestAuthenticationHelper.Md5,
            "alice", Realm, "CONNECT", "example.com:443", nonce, null, 1, "secret");

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Digest " + authorization);

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
        Assert.IsFalse(response.Contains("stale=true", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task Negotiate_DeniedByIdentityCallback_Returns407()
    {
        using var proxy = StartProxy(p => p.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(false));

        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Negotiate");

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
    }

    [TestMethod]
    public async Task Negotiate_RepeatedTokenlessLegs_NeverAuthorize()
    {
        var accepted = 0;

        using var proxy = StartProxy(p =>
        {
            p.ProxyNegotiateAuthentication.MaxRounds = 2;
            p.ProxyNegotiateAuthenticateFunc = (_, _) => { accepted++; return Task.FromResult(true); };
        });

        var port = proxy.ProxyEndPoints[0].Port;

        // A client that keeps sending the bare scheme without ever answering the challenge cannot
        // complete a handshake, so the identity callback never runs. The proxy answers 407 (possibly
        // closing the connection) instead of authorizing on an unfinished negotiation.
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();

        for (var leg = 0; leg < 3; leg++)
        {
            var request = "CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n"
                          + "Proxy-Authorization: Negotiate\r\n\r\n";

            await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

            var buffer = new byte[8192];
            int read;
            try
            {
                read = await stream.ReadAsync(buffer);
            }
            catch (IOException)
            {
                // The proxy closed the socket after refusing the unfinished handshake.
                break;
            }

            if (read == 0) break;

            StringAssert.Contains(Encoding.ASCII.GetString(buffer, 0, read), "407");
        }

        Assert.AreEqual(0, accepted);
    }

    [TestMethod]
    public void EnforceTokenSize_NoLimitOrWithinLimit_DoesNotThrow()
    {
        var data = new InternalDataStore();

        // A non-positive cap means "unlimited", which is the pre-existing default path.
        ProxyServer.EnforceTokenSize(new string('A', 4000), 0, data);
        ProxyServer.EnforceTokenSize(new string('A', 4000), -1, data);

        // At the limit exactly: base64 of 12000 bytes is 16000 characters.
        ProxyServer.EnforceTokenSize(new string('A', 16000), 12288, data);
        Assert.AreEqual(0, data.Count, "an accepted token leaves the context untouched");
    }

    [TestMethod]
    public void EnforceTokenSize_OverLimit_ThrowsAndDropsTheContext()
    {
        var data = new InternalDataStore();
        var state = new State();
        data["AuthState"] = state;

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
            ProxyServer.EnforceTokenSize(new string('A', 20000), 12288, data));

        StringAssert.Contains(ex.Message, "MaxWinAuthTokenBytes");

        // The stored context is discarded so a retry does not continue against a handshake the proxy
        // already abandoned.
        Assert.AreEqual(0, data.Count);
        Assert.IsNull(state.Authentication);
    }

    [TestMethod]
    public void ProxyAuthenticationContext_StaleNonce_DefaultsFalseAndRoundTrips()
    {
        Assert.IsFalse(new ProxyAuthenticationContext().StaleNonce);

        var context = new ProxyAuthenticationContext { StaleNonce = true };
        Assert.IsTrue(context.StaleNonce);
    }

    [TestMethod]
    public async Task Negotiate_NonBase64Token_IsTreatedAsAnInitialLeg()
    {
        using var proxy = StartProxy(p => p.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(true));

        // A token that is not base64 at all cannot be a real handshake leg; the acceptor must answer with
        // its own challenge rather than treating the garbage as a failed credential.
        var response = await SendConnectAsync(proxy.ProxyEndPoints[0].Port, "Negotiate ***not-base64***");

        AssertStatusLine(response, 407, "Proxy Authentication Invalid");
        StringAssert.Contains(response, "Proxy-Authenticate: Negotiate");
    }

    [TestMethod]
    public void ProxyAuthenticationRequired_IsTrueForEverySchemeCallback()
    {
        using var proxy = new ProxyServer(false, false, false);
        Assert.IsFalse(proxy.ProxyAuthenticationRequired);

        var cases = new (string Name, Action Apply)[]
        {
            ("basic", () => proxy.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(true)),
            ("scheme", () => proxy.ProxySchemeAuthenticateFunc = (_, _, _) =>
                Task.FromResult(ProxyAuthenticationContext.Succeeded())),
            ("bearer", () => proxy.ProxyBearerAuthenticateFunc = (_, _) => Task.FromResult(true)),
            ("digest", () => proxy.ProxyDigestAuthenticateFunc = (_, _, _) =>
                Task.FromResult<ProxyDigestCredentials?>(null)),
            ("negotiate", () => proxy.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(true)),
        };

        foreach (var (name, apply) in cases)
        {
            apply();
            Assert.IsTrue(proxy.ProxyAuthenticationRequired, $"{name} must require authentication");
        }
    }

    [TestMethod]
    public void ProxyAuthenticationContext_StaticFactories_SetExpectedResults()
    {
        var failed = ProxyAuthenticationContext.Failed();
        Assert.AreEqual(ProxyAuthenticationResult.Failure, failed.Result);
        Assert.IsNull(failed.Continuation);
        Assert.IsNull(failed.RemoteIdentity);

        var succeeded = ProxyAuthenticationContext.Succeeded();
        Assert.AreEqual(ProxyAuthenticationResult.Success, succeeded.Result);

        var withIdentity = ProxyAuthenticationContext.Succeeded(new GenericIdentity("alice", "Negotiate"));
        Assert.AreEqual(ProxyAuthenticationResult.Success, withIdentity.Result);
        Assert.AreEqual("alice", withIdentity.RemoteIdentity!.Name);

        var continuation = ProxyAuthenticationContext.NeedContinuation("Negotiate round2");
        Assert.AreEqual(ProxyAuthenticationResult.ContinuationNeeded, continuation.Result);
        Assert.AreEqual("Negotiate round2", continuation.Continuation);
    }

    [TestMethod]
    public void ProxyDigestCredentials_HasSecret_TracksEitherSecretForm()
    {
        Assert.IsFalse(new ProxyDigestCredentials().HasSecret);
        Assert.IsTrue(new ProxyDigestCredentials { Password = string.Empty }.HasSecret);
        Assert.IsTrue(new ProxyDigestCredentials { Ha1 = "abc" }.HasSecret);
    }

    /// <summary>
    ///     Reads the first <c>Proxy-Authenticate: Digest</c> parameters the proxy sends for a CONNECT
    ///     with no credentials.
    /// </summary>
    private static async Task<string> RequestDigestChallengeAsync(int port, string user)
    {
        var response = await SendConnectAsync(port);

        var line = response.Split("\r\n").FirstOrDefault(l =>
            l.StartsWith("Proxy-Authenticate: Digest", StringComparison.OrdinalIgnoreCase));

        Assert.IsNotNull(line, $"expected a Digest challenge in:\n{response}");

        // Keep the realm/nonce/algorithm the proxy chose so the answer hashes against exactly that.
        return line["Proxy-Authenticate: ".Length..];
    }

    /// <summary>Builds the <c>Digest …</c> value that answers <paramref name="challengeValue" />.</summary>
    private static string AnswerChallenge(string challengeValue, string user, string password, string method,
        string uri)
    {
        const string scheme = "Digest ";
        Assert.IsTrue(challengeValue.StartsWith(scheme, StringComparison.OrdinalIgnoreCase));

        Assert.IsTrue(DigestAuthenticationHelper.TryParseChallenge(challengeValue[scheme.Length..],
            out var challenge), challengeValue);

        return DigestAuthenticationHelper.BuildAuthorization(challenge.Algorithm, user, challenge.Realm, method,
            uri, challenge.Nonce, challenge.Opaque, 1, password);
    }

    private static ProxyServer StartProxy(Action<ProxyServer>? configure = null)
    {
        var proxy = new ProxyServer(false, false, false);
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false));
        configure?.Invoke(proxy);
        proxy.Start();
        return proxy;
    }

    private static async Task<string> SendConnectAsync(int port, string? proxyAuthValue = null)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();

        var request = new StringBuilder();
        request.Append("CONNECT example.com:443 HTTP/1.1\r\n");
        request.Append("Host: example.com:443\r\n");
        if (proxyAuthValue != null)
            request.Append(KnownHeaders.ProxyAuthorization).Append(": ").Append(proxyAuthValue).Append("\r\n");
        request.Append("\r\n");

        await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()));

        var buffer = new byte[8192];
        var total = 0;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total));
            if (read == 0) break;

            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal)) return text;
            if (total == buffer.Length) break;
        }

        return Encoding.ASCII.GetString(buffer, 0, total);
    }

    private static void AssertStatusLine(string response, int statusCode, string description)
    {
        var firstLine = response.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        Assert.AreEqual($"HTTP/1.1 {statusCode} {description}", firstLine);
    }
}
