using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Upstream <c>407 Proxy-Authenticate: Digest</c> client: it has to answer with a value the upstream
///     proxy can verify, remember the nonce between legs, and stay out of the way when no credentials are
///     configured for the hop.
/// </summary>
[TestClass]
public class UpstreamDigestClientTests
{
    private const string Challenge = "realm=\"upstream\", qop=\"auth\", algorithm=MD5, nonce=\"n-abc\"";

    [TestMethod]
    public void HasDigestCredentials_RequiresBothNameAndPassword()
    {
        Assert.IsFalse(UpstreamDigestClient.HasDigestCredentials(new ExternalProxy()));
        Assert.IsFalse(UpstreamDigestClient.HasDigestCredentials(new ExternalProxy
        {
            UserName = "alice"
        }));
        Assert.IsFalse(UpstreamDigestClient.HasDigestCredentials(new ExternalProxy
        {
            Password = "secret"
        }));

        Assert.IsTrue(UpstreamDigestClient.HasDigestCredentials(new ExternalProxy
        {
            UserName = "alice",
            Password = "secret"
        }));
    }

    [TestMethod]
    public void TryCreateAuthorization_ProducesAVerifiableDigestHeader()
    {
        var proxy = new ExternalProxy("proxy.test", 8080, "alice", "secret");
        var data = new InternalDataStore();

        Assert.IsTrue(UpstreamDigestClient.TryCreateAuthorization(proxy, Challenge, "CONNECT", "example.com:443",
            data));

        var header = UpstreamDigestClient.CurrentHeaderValue(data);
        Assert.IsNotNull(header);
        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(header, out var parsed));

        // The header must verify the way the upstream proxy verifies it: same realm, nonce, method, URI.
        var expected = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, "alice",
            "upstream", "CONNECT", "example.com:443", "n-abc", parsed.ClientNonce, "auth", parsed.NonceCount,
            "secret");

        Assert.AreEqual(expected, parsed.Response);
        Assert.AreEqual("alice", parsed.UserName);
        Assert.AreEqual(1L, parsed.ParsedNonceCount);
    }

    [TestMethod]
    public void TryCreateAuthorization_WithoutCredentials_ReturnsFalse()
    {
        var proxy = new ExternalProxy("proxy.test", 8080);
        var data = new InternalDataStore();

        Assert.IsFalse(UpstreamDigestClient.TryCreateAuthorization(proxy, Challenge, "CONNECT",
            "example.com:443", data));
        Assert.IsNull(UpstreamDigestClient.CurrentHeaderValue(data));
    }

    [TestMethod]
    public void TryCreateAuthorization_UnsupportedAlgorithm_IsRefusedNotApproximated()
    {
        var proxy = new ExternalProxy("proxy.test", 8080, "alice", "secret");
        var data = new InternalDataStore();

        // MD5-sess would need a session key this client does not derive; answering with plain MD5 would
        // be rejected by a correct peer only after a wasted round trip.
        Assert.IsFalse(UpstreamDigestClient.TryCreateAuthorization(proxy,
            "realm=\"upstream\", qop=\"auth\", algorithm=MD5-sess, nonce=\"n1\"", "CONNECT", "example.com:443",
            data));
    }

    [TestMethod]
    public void TryCreateAuthorization_AuthIntOnly_IsRefused()
    {
        var proxy = new ExternalProxy("proxy.test", 8080, "alice", "secret");
        var data = new InternalDataStore();

        Assert.IsFalse(UpstreamDigestClient.TryCreateAuthorization(proxy,
            "realm=\"upstream\", qop=\"auth-int\", nonce=\"n1\"", "CONNECT", "example.com:443", data));
    }

    [TestMethod]
    public void TryCreateAuthorization_WithoutQop_OmitsTheQopTriple()
    {
        var proxy = new ExternalProxy("proxy.test", 8080, "alice", "secret");
        var data = new InternalDataStore();

        Assert.IsTrue(UpstreamDigestClient.TryCreateAuthorization(proxy,
            "realm=\"upstream\", nonce=\"n-legacy\"", "GET", "/path", data));

        var header = UpstreamDigestClient.CurrentHeaderValue(data)!;

        // RFC 2069 peers hash without nc/cnonce and reject them; the header must match the hash exactly.
        Assert.IsFalse(header.Contains("qop=", StringComparison.Ordinal), header);
        Assert.IsFalse(header.Contains("cnonce=", StringComparison.Ordinal), header);
        Assert.IsFalse(header.Contains("nc=", StringComparison.Ordinal), header);

        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(header, out var parsed));
        var expected = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, "alice",
            "upstream", "GET", "/path", "n-legacy", null, null, null, "secret");
        Assert.AreEqual(expected, parsed.Response);
    }

    [TestMethod]
    public void TryCreateAuthorization_SecondChallenge_ReplacesStateAndRestartsNonceCount()
    {
        var proxy = new ExternalProxy("proxy.test", 8080, "alice", "secret");
        var data = new InternalDataStore();

        UpstreamDigestClient.TryCreateAuthorization(proxy, Challenge, "GET", "/a", data);
        var firstHeader = UpstreamDigestClient.CurrentHeaderValue(data);

        // A stale/rotated nonce arrives: the nonce count belongs to the old nonce and must restart.
        Assert.IsTrue(UpstreamDigestClient.TryCreateAuthorization(proxy,
            "realm=\"upstream\", qop=\"auth\", nonce=\"n-new\"", "GET", "/a", data));

        var secondHeader = UpstreamDigestClient.CurrentHeaderValue(data);
        Assert.AreNotEqual(firstHeader, secondHeader);

        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(secondHeader!, out var parsed));
        Assert.AreEqual("n-new", parsed.Nonce);
        Assert.AreEqual(1L, parsed.ParsedNonceCount);
    }

    [TestMethod]
    public void TryCreateAuthorization_NonceCountAdvancesAcrossLegsForSameChallenge()
    {
        var proxy = new ExternalProxy("proxy.test", 8080, "alice", "secret");
        var data = new InternalDataStore();

        UpstreamDigestClient.TryCreateAuthorization(proxy, Challenge, "GET", "/a", data);
        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(
            UpstreamDigestClient.CurrentHeaderValue(data)!, out var first));

        UpstreamDigestClient.TryCreateAuthorization(proxy, Challenge, "GET", "/b", data);
        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(
            UpstreamDigestClient.CurrentHeaderValue(data)!, out var second));

        Assert.AreEqual("n-abc", second.Nonce);
        Assert.AreEqual(first.ParsedNonceCount + 1, second.ParsedNonceCount,
            "each leg must advance nc so the peer's replay guard accepts it");
    }

    [TestMethod]
    public void TryCreateAuthorization_Sha256Challenge_UsesSha256Response()
    {
        var proxy = new ExternalProxy("proxy.test", 8080, "alice", "secret");
        var data = new InternalDataStore();

        Assert.IsTrue(UpstreamDigestClient.TryCreateAuthorization(proxy,
            "realm=\"upstream\", qop=\"auth\", algorithm=SHA-256, nonce=\"n1\"", "CONNECT", "example.com:443",
            data));

        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(
            UpstreamDigestClient.CurrentHeaderValue(data)!, out var parsed));

        Assert.AreEqual(DigestAuthenticationHelper.Sha256, parsed.Algorithm);
        Assert.AreEqual(64, parsed.Response!.Length, "a SHA-256 response is 64 hex characters");
    }

    [TestMethod]
    public void CurrentHeaderValue_WithoutState_IsNull()
    {
        Assert.IsNull(UpstreamDigestClient.CurrentHeaderValue(new InternalDataStore()));
    }

    [TestMethod]
    public void BuildAuthorization_LegacyForm_HashesWithoutQopAndOmitsItsParameters()
    {
        // A legacy peer recomputes the response from what was echoed. Emitting qop/nc/cnonce while
        // hashing the legacy form (or the reverse) can never verify, so both must agree.
        var legacy = DigestAuthenticationHelper.BuildAuthorization(DigestAuthenticationHelper.Md5, "alice",
            "upstream", "GET", "/path", "n-legacy", null, 3, "secret", useQop: false);

        Assert.IsFalse(legacy.Contains("qop=", StringComparison.Ordinal), legacy);
        Assert.IsFalse(legacy.Contains("cnonce=", StringComparison.Ordinal), legacy);
        Assert.IsFalse(legacy.Contains("nc=", StringComparison.Ordinal), legacy);

        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(legacy, out var parsed));
        Assert.AreEqual(
            DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, "alice", "upstream",
                "GET", "/path", "n-legacy", null, null, null, "secret"),
            parsed.Response);

        var withQop = DigestAuthenticationHelper.BuildAuthorization(DigestAuthenticationHelper.Md5, "alice",
            "upstream", "GET", "/path", "n-legacy", null, 3, "secret");

        Assert.IsTrue(withQop.Contains("qop=auth", StringComparison.Ordinal));
        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(withQop, out var qopParsed));
        Assert.AreEqual(
            DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, "alice", "upstream",
                "GET", "/path", "n-legacy", qopParsed.ClientNonce, "auth", "00000003", "secret"),
            qopParsed.Response);
        Assert.AreNotEqual(parsed.Response, qopParsed.Response);
    }
}
