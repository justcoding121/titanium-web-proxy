using System;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Network.Auth;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     RFC 7616 primitives: parameter parsing, MD5/SHA-256 response computation, nonce signing, and
///     replay tracking. These are the pieces both the downstream acceptor and the upstream client rely
///     on, so a defect here would weaken or break every Digest deployment.
/// </summary>
[TestClass]
public class DigestAuthenticationHelperTests
{
    private const string Realm = "TitaniumProxy";

    private const string User = "alice";

    private const string Password = "secret";

    [TestMethod]
    public void ParseChallenge_ReadsRealmNonceQopAndAlgorithm()
    {
        var value = "realm=\"TitaniumProxy\", qop=\"auth\", algorithm=SHA-256, nonce=\"abc123\", "
                    + "opaque=\"xyz\", stale=TRUE, charset=UTF-8";

        Assert.IsTrue(DigestAuthenticationHelper.TryParseChallenge(value, out var challenge));

        Assert.AreEqual(Realm, challenge.Realm);
        Assert.AreEqual("abc123", challenge.Nonce);
        Assert.AreEqual("xyz", challenge.Opaque);
        Assert.AreEqual("auth", challenge.Qop);
        Assert.AreEqual(DigestAuthenticationHelper.Sha256, challenge.Algorithm);
        Assert.IsTrue(challenge.Stale);
        Assert.AreEqual("UTF-8", challenge.Charset);
    }

    [TestMethod]
    public void ParseChallenge_WithoutAlgorithm_DefaultsToMd5()
    {
        Assert.IsTrue(DigestAuthenticationHelper.TryParseChallenge(
            "realm=\"r\", nonce=\"n\"", out var challenge));

        Assert.AreEqual(DigestAuthenticationHelper.Md5, challenge.Algorithm);
        Assert.IsNull(challenge.Qop);
        Assert.IsNull(challenge.Opaque);
        Assert.IsFalse(challenge.Stale);
    }

    [TestMethod]
    public void ParseChallenge_RejectsMissingNonceAndMalformedInput()
    {
        Assert.IsFalse(DigestAuthenticationHelper.TryParseChallenge(null, out _));
        Assert.IsFalse(DigestAuthenticationHelper.TryParseChallenge("   ", out _));
        Assert.IsFalse(DigestAuthenticationHelper.TryParseChallenge("realm=\"r\"", out _));

        // An unterminated quoted string cannot be hashed reliably, so the whole parse fails rather than
        // silently dropping a parameter the response depends on.
        Assert.IsFalse(DigestAuthenticationHelper.TryParseChallenge("realm=\"r\", nonce=\"unterminated", out _));

        // A parameter with no '=' is not an auth-param.
        Assert.IsFalse(DigestAuthenticationHelper.TryParseChallenge("nonce", out _));
    }

    [TestMethod]
    public void ParseChallenge_HandlesEscapedQuotesAndCommasInsideValues()
    {
        var value = "realm=\"a\\\"b,c\", nonce=\"n1\", qop=auth";

        Assert.IsTrue(DigestAuthenticationHelper.TryParseChallenge(value, out var challenge));

        Assert.AreEqual("a\"b,c", challenge.Realm);
        Assert.AreEqual("n1", challenge.Nonce);
        Assert.AreEqual("auth", challenge.Qop);
    }

    [TestMethod]
    public void ParseAuthorization_ReadsEveryRelevantField()
    {
        var value = "username=\"alice\", realm=\"TitaniumProxy\", nonce=\"n1\", uri=\"/path\", "
                    + "algorithm=MD5, response=\"deadbeef\", qop=auth, nc=00000002, cnonce=\"cn\", "
                    + "opaque=\"op\", userhash=false";

        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(value, out var authorization));

        Assert.AreEqual("alice", authorization.UserName);
        Assert.AreEqual(Realm, authorization.Realm);
        Assert.AreEqual("n1", authorization.Nonce);
        Assert.AreEqual("/path", authorization.Uri);
        Assert.AreEqual("deadbeef", authorization.Response);
        Assert.AreEqual(DigestAuthenticationHelper.Md5, authorization.Algorithm);
        Assert.AreEqual("auth", authorization.Qop);
        Assert.AreEqual("00000002", authorization.NonceCount);
        Assert.AreEqual(2L, authorization.ParsedNonceCount);
        Assert.AreEqual("cn", authorization.ClientNonce);
        Assert.AreEqual("op", authorization.Opaque);
        Assert.AreEqual("false", authorization.UserHash);
    }

    [TestMethod]
    public void ParseAuthorization_RequiresAResponse()
    {
        Assert.IsFalse(DigestAuthenticationHelper.TryParseAuthorization(
            "username=\"alice\", nonce=\"n\"", out _));
        Assert.IsFalse(DigestAuthenticationHelper.TryParseAuthorization(string.Empty, out _));
    }

    [TestMethod]
    public void ParseAuthorization_MalformedNonceCount_ReportsNullParsedCount()
    {
        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(
            "username=\"a\", response=\"r\", nc=zzzz", out var authorization));

        // The raw value is preserved for diagnostics, but nothing treats a malformed count as valid.
        Assert.AreEqual("zzzz", authorization.NonceCount);
        Assert.IsNull(authorization.ParsedNonceCount);
    }

    [TestMethod]
    public void ComputeResponse_KnownMd5Vector_MatchesRfc2617Example()
    {
        // RFC 2617 §3.5 worked example: Mufasa / Circle Of Life / testrealm@host.com,
        // GET /dir/index.html, nonce dcd98b7102dd2f0e8b11d0f600bfb0c093, cnonce 0a4f113b, nc 00000001.
        const string realm = "testrealm@host.com";
        const string nonce = "dcd98b7102dd2f0e8b11d0f600bfb0c093";
        const string cnonce = "0a4f113b";
        const string uri = "/dir/index.html";

        var ha1 = DigestAuthenticationHelper.ComputeHa1(DigestAuthenticationHelper.Md5, "Mufasa", realm,
            "Circle Of Life");
        Assert.AreEqual("939e7578ed9e3c518a452acee763bce9", ha1);

        var response = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, "Mufasa",
            realm, "GET", uri, nonce, cnonce, "auth", "00000001", string.Empty, ha1);
        Assert.AreEqual("6629fae49393a05397450978507c4ef1", response);
    }

    [TestMethod]
    public void ComputeResponse_WithoutQop_OmitsNonceCountAndClientNonce()
    {
        var withQop = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, User, Realm,
            "GET", "/x", "n1", "cn", "auth", "00000001", Password);

        var withoutQop = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, User, Realm,
            "GET", "/x", "n1", null, null, null, Password);

        Assert.AreNotEqual(withQop, withoutQop);

        // The legacy form is H(HA1:nonce:HA2) exactly.
        var ha1 = DigestAuthenticationHelper.ComputeHa1(DigestAuthenticationHelper.Md5, User, Realm, Password);
        var ha2 = DigestAuthenticationHelper.HashHex(DigestAuthenticationHelper.Md5, "GET:/x");
        var expected = DigestAuthenticationHelper.HashHex(DigestAuthenticationHelper.Md5, $"{ha1}:n1:{ha2}");
        Assert.AreEqual(expected, withoutQop);
    }

    [TestMethod]
    public void ComputeResponse_Sha256DiffersFromMd5AndIsDeterministic()
    {
        var md5 = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, User, Realm,
            "CONNECT", "example.com:443", "n1", "cn", "auth", "00000001", Password);

        var sha = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Sha256, User, Realm,
            "CONNECT", "example.com:443", "n1", "cn", "auth", "00000001", Password);

        Assert.AreEqual(32, md5.Length);
        Assert.AreEqual(64, sha.Length);
        Assert.AreNotEqual(md5, sha);
        Assert.AreEqual(sha, DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Sha256,
            User, Realm, "connect", "example.com:443", "n1", "cn", "auth", "00000001", Password));
    }

    [TestMethod]
    public void ComputeResponse_MethodIsCaseInsensitive()
    {
        var lower = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, User, Realm,
            "get", "/x", "n1", "cn", "auth", "00000001", Password);
        var upper = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Md5, User, Realm,
            "GET", "/x", "n1", "cn", "auth", "00000001", Password);

        Assert.AreEqual(upper, lower);
    }

    [TestMethod]
    public void BuildAuthorization_RoundTripsThroughParse()
    {
        var value = DigestAuthenticationHelper.BuildAuthorization(DigestAuthenticationHelper.Sha256, User, Realm,
            "GET", "/path?q=1", "nonce-value", "op-value", 7, Password);

        Assert.IsTrue(DigestAuthenticationHelper.TryParseAuthorization(value, out var authorization));

        var expected = DigestAuthenticationHelper.ComputeResponse(DigestAuthenticationHelper.Sha256, User,
            Realm, "GET", "/path?q=1", "nonce-value", authorization.ClientNonce, "auth", "00000007",
            Password);

        Assert.AreEqual(expected, authorization.Response);
        Assert.AreEqual(User, authorization.UserName);
        Assert.AreEqual("nonce-value", authorization.Nonce);
        Assert.AreEqual("op-value", authorization.Opaque);
        Assert.AreEqual(7L, authorization.ParsedNonceCount);
    }

    [TestMethod]
    public void BuildChallenge_CarriesStaleOnlyWhenRequested()
    {
        var fresh = DigestAuthenticationHelper.BuildChallenge(Realm, "n1", DigestAuthenticationHelper.Md5,
            null, stale: false);

        Assert.IsTrue(DigestAuthenticationHelper.TryParseChallenge(fresh, out var parsed));
        Assert.AreEqual(Realm, parsed.Realm);
        Assert.AreEqual("n1", parsed.Nonce);
        Assert.IsFalse(parsed.Stale);
        Assert.IsNull(parsed.Opaque);

        var stale = DigestAuthenticationHelper.BuildChallenge(Realm, "n2", DigestAuthenticationHelper.Sha256,
            "op", stale: true);
        Assert.IsTrue(DigestAuthenticationHelper.TryParseChallenge(stale, out var staleParsed));
        Assert.IsTrue(staleParsed.Stale);
        Assert.AreEqual("op", staleParsed.Opaque);
        Assert.AreEqual(DigestAuthenticationHelper.Sha256, staleParsed.Algorithm);
    }

    [TestMethod]
    public void Nonce_RoundTripsAndRejectsTampering()
    {
        var issued = DateTimeOffset.UtcNow.AddSeconds(-5);
        var nonce = DigestAuthenticationHelper.CreateNonce(issued);

        Assert.IsTrue(DigestAuthenticationHelper.TryValidateNonce(nonce, DateTimeOffset.UtcNow,
            out var parsedIssued, out var expired));
        Assert.IsFalse(expired);
        Assert.AreEqual(issued.ToUnixTimeSeconds(), parsedIssued.ToUnixTimeSeconds());

        // A single flipped character must not validate: the MAC covers the timestamp.
        var tampered = (nonce[0] == 'A' ? 'B' : 'A') + nonce[1..];
        Assert.IsFalse(DigestAuthenticationHelper.TryValidateNonce(tampered, DateTimeOffset.UtcNow,
            out _, out _));

        Assert.IsFalse(DigestAuthenticationHelper.TryValidateNonce(null, DateTimeOffset.UtcNow, out _, out _));
        Assert.IsFalse(DigestAuthenticationHelper.TryValidateNonce(string.Empty, DateTimeOffset.UtcNow,
            out _, out _));

        // Not base64url at all.
        Assert.IsFalse(DigestAuthenticationHelper.TryValidateNonce("***not-a-nonce***",
            DateTimeOffset.UtcNow, out _, out _));

        // Right encoding, wrong length.
        Assert.IsFalse(DigestAuthenticationHelper.TryValidateNonce(
            Convert.ToBase64String(new byte[4]).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            DateTimeOffset.UtcNow, out _, out _));
    }

    [TestMethod]
    public void Nonce_ExpiredButGenuine_ReportsStaleRatherThanInvalid()
    {
        var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow.AddMinutes(-5));

        Assert.IsTrue(DigestAuthenticationHelper.TryValidateNonce(nonce, DateTimeOffset.UtcNow,
            out _, out var expired, TimeSpan.FromMinutes(1)));
        Assert.IsTrue(expired, "A genuine nonce past its lifetime must be reported as stale, not invalid.");

        Assert.IsTrue(DigestAuthenticationHelper.TryValidateNonce(nonce, DateTimeOffset.UtcNow,
            out _, out var fresh, TimeSpan.FromMinutes(30)));
        Assert.IsFalse(fresh, "The same nonce must be accepted inside a longer lifetime.");
    }

    [TestMethod]
    public void NonceCount_RequiresStrictlyIncreasingValues()
    {
        DigestAuthenticationHelper.ResetNonceCounts();
        var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow);

        Assert.IsTrue(DigestAuthenticationHelper.TryAcceptNonceCount(nonce, User, 1));
        Assert.IsTrue(DigestAuthenticationHelper.TryAcceptNonceCount(nonce, User, 2));

        // A replay of an already-used count, or a reordered one, must be refused.
        Assert.IsFalse(DigestAuthenticationHelper.TryAcceptNonceCount(nonce, User, 2));
        Assert.IsFalse(DigestAuthenticationHelper.TryAcceptNonceCount(nonce, User, 1));

        // A different user is tracked independently, so one client cannot block another.
        Assert.IsTrue(DigestAuthenticationHelper.TryAcceptNonceCount(nonce, "bob", 1));
    }

    [TestMethod]
    public void NonceCount_PrunesEntriesForExpiredNonces()
    {
        DigestAuthenticationHelper.ResetNonceCounts();

        // Fill well past the tracking cap with nonces that are already outside the default lifetime.
        for (var i = 0; i < 4200; i++)
        {
            var nonce = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow.AddHours(-1));
            DigestAuthenticationHelper.TryAcceptNonceCount(nonce, User, i + 1);
        }

        // The next insert must have pruned, otherwise a hostile client could grow this map without
        // bound simply by presenting a fresh nonce per request.
        var fresh = DigestAuthenticationHelper.CreateNonce(DateTimeOffset.UtcNow);
        Assert.IsTrue(DigestAuthenticationHelper.TryAcceptNonceCount(fresh, User, 1));
        Assert.IsTrue(DigestAuthenticationHelper.TrackedNonceCountEntries < 4200);

        DigestAuthenticationHelper.ResetNonceCounts();
    }

    [TestMethod]
    public void NormalizeAlgorithm_MapsSupportedNamesAndRejectsSessionVariants()
    {
        Assert.AreEqual(DigestAuthenticationHelper.Md5, DigestAuthenticationHelper.NormalizeAlgorithm(null));
        Assert.AreEqual(DigestAuthenticationHelper.Md5, DigestAuthenticationHelper.NormalizeAlgorithm(" md5 "));
        Assert.AreEqual(DigestAuthenticationHelper.Sha256,
            DigestAuthenticationHelper.NormalizeAlgorithm("sha-256"));

        // -sess variants are not implemented; they must not be silently treated as their base hash.
        Assert.AreEqual("MD5-SESS", DigestAuthenticationHelper.NormalizeAlgorithm("md5-sess"));
        Assert.IsFalse(DigestAuthenticationHelper.IsSupportedAlgorithm("MD5-SESS"));

        Assert.IsTrue(DigestAuthenticationHelper.IsSupportedAlgorithm("MD5"));
        Assert.IsTrue(DigestAuthenticationHelper.IsSupportedAlgorithm("SHA-256"));
        Assert.IsFalse(DigestAuthenticationHelper.IsSupportedAlgorithm("SHA-512"));
    }

    [TestMethod]
    public void QopIsSupported_AcceptsAbsentAndAuthOnly()
    {
        Assert.IsTrue(DigestAuthenticationHelper.QopIsSupported(null));
        Assert.IsTrue(DigestAuthenticationHelper.QopIsSupported(string.Empty));
        Assert.IsTrue(DigestAuthenticationHelper.QopIsSupported("AUTH"));

        // auth-int needs the request body before authenticating it, which a streamed tunnel cannot give.
        Assert.IsFalse(DigestAuthenticationHelper.QopIsSupported("auth-int"));
    }

    [TestMethod]
    public void FixedTimeEquals_ComparesCaseInsensitivelyAndRejectsEmpty()
    {
        Assert.IsTrue(DigestAuthenticationHelper.FixedTimeEquals("ABCDEF", "abcdef"));
        Assert.IsFalse(DigestAuthenticationHelper.FixedTimeEquals("abc", "abd"));
        Assert.IsFalse(DigestAuthenticationHelper.FixedTimeEquals(null, "abc"));
        Assert.IsFalse(DigestAuthenticationHelper.FixedTimeEquals("abc", null));
        Assert.IsFalse(DigestAuthenticationHelper.FixedTimeEquals(string.Empty, string.Empty));
    }

    [TestMethod]
    public void ComputeHa1_MatchesManualHashForBothAlgorithms()
    {
        var md5 = DigestAuthenticationHelper.ComputeHa1(DigestAuthenticationHelper.Md5, User, Realm, Password);
        var manualMd5 = DigestAuthenticationHelper.HashHex(DigestAuthenticationHelper.Md5,
            $"{User}:{Realm}:{Password}");
        Assert.AreEqual(manualMd5, md5);

        var sha = DigestAuthenticationHelper.ComputeHa1(DigestAuthenticationHelper.Sha256, User, Realm, Password);
        Assert.AreEqual(64, sha.Length);
        Assert.AreEqual(sha.ToLowerInvariant(), sha);
    }

    [TestMethod]
    public void GenerateClientNonce_IsUniquePerCall()
    {
        var first = DigestAuthenticationHelper.GenerateClientNonce();
        var second = DigestAuthenticationHelper.GenerateClientNonce();

        Assert.AreEqual(16, first.Length);
        Assert.AreNotEqual(first, second);
        Assert.IsTrue(Encoding.UTF8.GetByteCount(first) == first.Length, "client nonce must be ASCII hex");
    }
}
