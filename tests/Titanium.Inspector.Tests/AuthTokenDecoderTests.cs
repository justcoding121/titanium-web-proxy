using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Auth tab decoding against real token bytes: SPNEGO/Kerberos with and without a keytab, NTLM type 1/2/3
/// including <c>MsvAvChannelBindings</c>, Basic, Digest, and Bearer JWT.
/// </summary>
[TestClass]
[DoNotParallelize]
public class AuthTokenDecoderTests
{
    private const string AuthorizationName = "Authorization";
    private static readonly string[] NegotiateNtlm = ["Negotiate", "NTLM"];
    private static readonly string[] TitaniumApiAudience = ["titanium-api"];
    private static readonly string[] ApiAudiences = ["api-a", "api-b"];

    [TestMethod]
    public void IsAuthHeaderName_CoversTheFourHeadersOnly()
    {
        Assert.IsTrue(AuthTokenDecoder.IsAuthHeaderName("Authorization"));
        Assert.IsTrue(AuthTokenDecoder.IsAuthHeaderName("proxy-authorization"));
        Assert.IsTrue(AuthTokenDecoder.IsAuthHeaderName("WWW-Authenticate"));
        Assert.IsTrue(AuthTokenDecoder.IsAuthHeaderName("PROXY-AUTHENTICATE"));
        Assert.IsFalse(AuthTokenDecoder.IsAuthHeaderName("X-Authorization"));
        Assert.IsFalse(AuthTokenDecoder.IsAuthHeaderName("Cookie"));
        Assert.IsFalse(AuthTokenDecoder.IsAuthHeaderName(null));
        Assert.IsFalse(AuthTokenDecoder.IsAuthHeaderName(""));
    }

    [TestMethod]
    public void EnumerateHeaders_JoinsFoldedLinesAndSkipsJunk()
    {
        var headers = AuthTokenDecoder.EnumerateHeaders(
            "Host: web.example.com\r\nAuthorization: Basic\r\n  dXNlcjpw\r\nbroken-line\r\nX-A: 1\r\n").ToArray();

        Assert.AreEqual(3, headers.Length);
        Assert.AreEqual("Host", headers[0].Name);
        Assert.AreEqual("Authorization", headers[1].Name);
        Assert.AreEqual("Basic dXNlcjpw", headers[1].Value);
        Assert.AreEqual("1", headers[2].Value);

        Assert.AreEqual(0, AuthTokenDecoder.EnumerateHeaders("").Count());
        Assert.AreEqual(0, AuthTokenDecoder.EnumerateHeaders(null).Count());
        Assert.AreEqual(0, AuthTokenDecoder.EnumerateHeaders("   ").Count());
    }

    [TestMethod]
    public void SplitChallenges_SeparatesASchemeListButKeepsDigestParametersWhole()
    {
        var list = AuthTokenDecoder.SplitChallenges("Negotiate, NTLM");
        CollectionAssert.AreEqual(NegotiateNtlm, list.ToArray());

        var digest = AuthTokenDecoder.SplitChallenges(
            "Digest realm=\"a\", qop=\"auth,auth-int\", nonce=\"n\"");
        Assert.AreEqual(1, digest.Count);
        StringAssert.Contains(digest[0], "qop=\"auth,auth-int\"");

        Assert.AreEqual(0, AuthTokenDecoder.SplitChallenges("").Count);
        Assert.AreEqual(0, AuthTokenDecoder.SplitChallenges(null).Count);
    }

    [TestMethod]
    public void Basic_ShowsTheUserAndMasksThePassword()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers(AuthTokenFactory.BasicHeader()), AuthHeaderDirection.Request);

        Assert.AreEqual(1, inspection.Count);
        var basic = inspection[0];
        Assert.AreEqual("Basic", basic.Scheme);
        Assert.AreEqual(AuthDecodeStatus.Decoded, basic.Status);
        Assert.AreEqual("alice", basic.Basic!.UserName);
        Assert.IsTrue(basic.Basic.HasPassword);
        Assert.IsFalse(basic.Lines.Any(l => l.Contains("s3cret", StringComparison.Ordinal)),
            "the password must never reach the decoded text");
        Assert.IsTrue(basic.Lines.Any(l => l.Contains(BasicTokenInfo.RedactedDisplayMask, StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Basic_WithoutAPassword_AndInvalidBase64()
    {
        var empty = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers(AuthTokenFactory.BasicHeaderWithoutPassword()), AuthHeaderDirection.Request);
        Assert.AreEqual("alice", empty[0].Basic!.UserName);
        Assert.IsFalse(empty[0].Basic!.HasPassword);

        var broken = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: Basic not!base64"), AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Malformed, broken[0].Status);
        Assert.IsNotNull(broken[0].Failure);
    }

    [TestMethod]
    public void Digest_ChallengeAndResponseCarryRfc7616Parameters()
    {
        var challenge = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers(AuthTokenFactory.DigestChallengeHeader()), AuthHeaderDirection.Response);
        Assert.AreEqual(1, challenge.Count);
        var challengeInfo = challenge[0].Digest!;
        Assert.AreEqual("web.example.com", challengeInfo.Realm);
        Assert.AreEqual("auth,auth-int", challengeInfo.Qop);
        Assert.AreEqual("MD5", challengeInfo.Algorithm);
        Assert.AreEqual("5ccc069c403ebaf9f0171e9517f40e41", challengeInfo.Opaque);
        Assert.IsTrue(challengeInfo.IsChallenge);

        var response = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers(AuthTokenFactory.DigestResponseHeader()), AuthHeaderDirection.Request);
        var responseInfo = response[0].Digest!;
        Assert.AreEqual("alice", responseInfo.UserName);
        Assert.AreEqual("/dir/index.html", responseInfo.Uri);
        Assert.AreEqual("auth", responseInfo.Qop);
        Assert.AreEqual("00000001", responseInfo.NonceCount);
        Assert.AreEqual("0a4f113b", responseInfo.ClientNonce);
        Assert.AreEqual("6629fae49393a05397450978507c4ef1", responseInfo.Response);
        Assert.IsFalse(responseInfo.IsChallenge);
        Assert.IsTrue(response[0].Lines.Any(l => l.StartsWith("Kind: response", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Digest_WithNoParameters_IsMalformed()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("WWW-Authenticate: Digest"), AuthHeaderDirection.Response);
        Assert.AreEqual(AuthDecodeStatus.Malformed, inspection[0].Status);
    }

    [TestMethod]
    public void Bearer_DecodesHeaderAndClaimsWithoutVerifyingTheSignature()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers(AuthTokenFactory.JwtHeader()), AuthHeaderDirection.Request);

        var jwt = inspection[0].Jwt!;
        Assert.AreEqual("RS256", jwt.Algorithm);
        Assert.AreEqual("JWT", jwt.Type);
        Assert.AreEqual("key-1", jwt.KeyId);
        Assert.AreEqual("alice", jwt.Subject);
        Assert.AreEqual("https://issuer.example.com", jwt.Issuer);
        CollectionAssert.AreEqual(TitaniumApiAudience, jwt.Audience.ToArray());
        Assert.IsNotNull(jwt.ExpiresUtc);
        Assert.IsNotNull(jwt.NotBeforeUtc);
        Assert.IsNotNull(jwt.IssuedAtUtc);
        Assert.AreEqual(JwtExpiryState.Valid, jwt.ExpiryState);
        CollectionAssert.Contains(jwt.ClaimNames.ToArray(), "sub");
        Assert.IsTrue(inspection[0].Lines.Any(l => l.StartsWith("Expiry: valid", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Bearer_ReportsExpiredAndNotYetValid()
    {
        var expired = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers(AuthTokenFactory.JwtHeader(DateTimeOffset.UtcNow.AddMinutes(-2))),
            AuthHeaderDirection.Request);
        Assert.AreEqual(JwtExpiryState.Expired, expired[0].Jwt!.ExpiryState);

        // A token whose nbf is in the future but exp is still ahead: not yet valid.
        var payload = new Dictionary<string, object>
        {
            ["sub"] = "bob",
            ["nbf"] = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(),
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds(),
        };
        var header = new Dictionary<string, object> { ["alg"] = "HS256" };
        var token = "Authorization: Bearer "
                    + AuthTokenFactory.Base64Url(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(header))
                    + "." + AuthTokenFactory.Base64Url(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload))
                    + ".sig";
        var notYet = AuthTokenDecoder.DecodeHeaders(AuthTokenFactory.Headers(token), AuthHeaderDirection.Request);
        Assert.AreEqual(JwtExpiryState.NotYetValid, notYet[0].Jwt!.ExpiryState);
    }

    [TestMethod]
    public void Bearer_WithoutExpiryIsUnknown_AndAnOpaqueTokenIsUnsupported()
    {
        var header = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"none\"}"));
        var payload = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes("{\"sub\":\"carol\"}"));
        var decoded = AuthTokenDecoder.DecodeHeader(
            AuthorizationName, "Bearer " + header + "." + payload + ".", AuthHeaderDirection.Request);
        Assert.AreEqual(JwtExpiryState.Unknown, decoded.Jwt!.ExpiryState);
        Assert.AreEqual(0, decoded.Jwt.Audience.Count);

        var opaque = AuthTokenDecoder.DecodeHeader(
            AuthorizationName, "Bearer opaquetoken", AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Unsupported, opaque.Status);
        Assert.IsNotNull(opaque.Failure);
    }

    [TestMethod]
    public void Bearer_WithBrokenSegmentsIsMalformed()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: Bearer !!!.???.###"), AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Malformed, inspection[0].Status);
    }

    [TestMethod]
    public void UnknownScheme_IsUnsupportedNotAnException()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: Custom abc"), AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Unsupported, inspection[0].Status);
        Assert.AreEqual("Custom", inspection[0].Scheme);
    }

    [TestMethod]
    public void EmptyHeaderValue_IsUnsupported()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization:"), AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Unsupported, inspection[0].Status);
        Assert.AreEqual("(empty)", inspection[0].Scheme);
    }

    // ---------------------------------------------------------------- NTLM

    [TestMethod]
    public void NtlmType1_ReportsFlagsDomainAndWorkstation()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Proxy-Authorization: NTLM " + AuthTokenFactory.NtlmType1()),
            AuthHeaderDirection.Request);

        Assert.AreEqual(1, inspection.Count);
        var ntlm = inspection[0].Ntlm!;
        Assert.AreEqual("Type 1 (Negotiate)", ntlm.MessageTypeName);
        Assert.AreEqual("EXAMPLE", ntlm.Domain);
        Assert.AreEqual("WORKSTATION", ntlm.Workstation);
        Assert.IsTrue(ntlm.FlagNames.Contains("NEGOTIATE_UNICODE"));
        Assert.IsTrue(ntlm.FlagNames.Contains("NEGOTIATE_EXTENDED_SESSIONSECURITY"));
        Assert.AreEqual(0, ntlm.TargetInfo.Count);
    }

    [TestMethod]
    public void NtlmType2_ReportsTargetInfoAndARealChannelBinding()
    {
        var binding = Convert.FromHexString("aabbccddeeff00112233445566778899");
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("WWW-Authenticate: NTLM " + AuthTokenFactory.NtlmType2(channelBindingHash: binding)),
            AuthHeaderDirection.Response);

        var ntlm = inspection[0].Ntlm!;
        Assert.AreEqual("Type 2 (Challenge)", ntlm.MessageTypeName);
        Assert.AreEqual("EXAMPLE", ntlm.TargetName);
        Assert.AreEqual("0123456789abcdef", ntlm.ServerChallenge);
        Assert.IsTrue(ntlm.HasChannelBindings);
        Assert.AreEqual("aabbccddeeff00112233445566778899", ntlm.ChannelBindingHash);
        Assert.IsTrue(ntlm.HasRealChannelBinding);
        Assert.AreEqual("MsvAvChannelBindings", ntlm.FindAvPair(0x000A)!.Name);
        Assert.IsTrue(ntlm.TargetInfo.Count >= 4);
        Assert.IsTrue(ntlm.TargetInfo.Any(p => p.Name == "MsvAvDnsTreeName" && p.Text == "example.com"));
        Assert.IsTrue(inspection[0].Lines.Any(l => l.Contains("client bound to its TLS endpoint", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void NtlmType2_AllZeroBindingMeansNoBinding_AndAnAbsentPairIsStated()
    {
        var zero = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("WWW-Authenticate: NTLM "
                                     + AuthTokenFactory.NtlmType2(channelBindingHash: AuthTokenFactory.ChannelBindingAllZero)),
            AuthHeaderDirection.Response);
        Assert.IsTrue(zero[0].Ntlm!.HasChannelBindings);
        Assert.IsFalse(zero[0].Ntlm!.HasRealChannelBinding);
        Assert.AreEqual(NtlmTokenInfo.ZeroChannelBinding, zero[0].Ntlm!.ChannelBindingHash);

        var absent = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("WWW-Authenticate: NTLM " + AuthTokenFactory.NtlmType2()),
            AuthHeaderDirection.Response);
        Assert.IsFalse(absent[0].Ntlm!.HasChannelBindings);
        Assert.IsNull(absent[0].Ntlm!.ChannelBindingHash);
        Assert.IsTrue(absent[0].Lines.Any(l => l.Contains("absent from target info", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void NtlmType3_ReportsDomainUserWorkstationAndClientBinding()
    {
        var binding = Convert.FromHexString("11223344556677889900aabbccddeeff");
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: NTLM "
                                     + AuthTokenFactory.NtlmType3(channelBindingHash: binding)),
            AuthHeaderDirection.Request);

        var ntlm = inspection[0].Ntlm!;
        Assert.AreEqual("Type 3 (Authenticate)", ntlm.MessageTypeName);
        Assert.AreEqual("EXAMPLE", ntlm.Domain);
        Assert.AreEqual("alice", ntlm.UserName);
        Assert.AreEqual("WORKSTATION", ntlm.Workstation);
        Assert.IsTrue(ntlm.HasChannelBindings);
        Assert.AreEqual("11223344556677889900aabbccddeeff", ntlm.ChannelBindingHash);
        Assert.IsTrue(ntlm.HasRealChannelBinding);
    }

    [TestMethod]
    public void NtlmType3_WithoutABindingReportsAbsence()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: NTLM " + AuthTokenFactory.NtlmType3()),
            AuthHeaderDirection.Request);
        Assert.IsFalse(inspection[0].Ntlm!.HasChannelBindings);
        Assert.IsFalse(inspection[0].Ntlm!.HasRealChannelBinding);
    }

    [TestMethod]
    public void NtlmBareChallengeAndBrokenTokenAreHandled()
    {
        var bare = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("WWW-Authenticate: NTLM"), AuthHeaderDirection.Response);
        Assert.AreEqual(AuthDecodeStatus.Unsupported, bare[0].Status);
        Assert.IsNotNull(bare[0].Failure);

        var broken = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: NTLM " + Convert.ToBase64String("NOTNTLM!"u8.ToArray())),
            AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Malformed, broken[0].Status);
    }

    // ---------------------------------------------------------------- Kerberos

    [TestMethod]
    public void NegotiateApReq_WithoutAKeytab_StopsAtTheEncryptedTicket()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: " + AuthTokenFactory.NegotiateApReqHeader()),
            AuthHeaderDirection.Request);

        Assert.AreEqual(1, inspection.Count);
        var kerberos = inspection[0].Kerberos!;
        Assert.AreEqual("KRB_AP_REQ", kerberos.MessageType);
        Assert.AreEqual(AuthTokenFactory.Realm, kerberos.Realm);
        Assert.AreEqual(AuthTokenFactory.SpnPrincipal, kerberos.TargetSpn);
        Assert.AreEqual("AES256_CTS_HMAC_SHA1_96", kerberos.EncryptionType);
        Assert.AreEqual(3, kerberos.KeyVersion);
        CollectionAssert.Contains(kerberos.ApOptions.ToArray(), "channel-binding-supported");
        CollectionAssert.Contains(kerberos.ApOptions.ToArray(), "mutual-required");
        Assert.IsTrue(kerberos.MutualAuthRequested);
        Assert.IsNull(kerberos.ClientPrincipal);
        Assert.IsNull(kerberos.DelegationAllowed);
        Assert.IsFalse(kerberos.DecryptedWithKeyTab);
        Assert.AreEqual(AuthDecodeStatus.KeyTabRequired, inspection[0].Status);
    }

    [TestMethod]
    public void NegotiateApReq_WithAKeytab_DecryptsTheClientAndPacGroups()
    {
        var keyTabPath = Path.Combine(Path.GetTempPath(), "twp-auth-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            AuthTokenFactory.WriteKeyTab(keyTabPath);

            var inspection = AuthTokenDecoder.DecodeHeaders(
                AuthTokenFactory.Headers("Authorization: " + AuthTokenFactory.NegotiateApReqHeader()),
                AuthHeaderDirection.Request,
                AuthKeyTab.TryLoad(keyTabPath, out var error),
                error);

            var kerberos = inspection[0].Kerberos!;
            Assert.AreEqual(AuthDecodeStatus.Decoded, inspection[0].Status);
            Assert.IsTrue(kerberos.DecryptedWithKeyTab);
            Assert.AreEqual(AuthTokenFactory.ClientPrincipal, kerberos.ClientPrincipal);
            Assert.AreEqual(AuthTokenFactory.Realm, kerberos.ClientRealm);
            Assert.IsTrue(kerberos.DelegationAllowed);
            CollectionAssert.Contains(kerberos.TicketFlags.ToArray(), "OkAsDelegate");
            CollectionAssert.Contains(kerberos.TicketFlags.ToArray(), "Forwardable");
            CollectionAssert.AreEqual(AuthTokenFactory.PacGroupSids, kerberos.PacGroups.ToArray());
            Assert.AreEqual(AuthTokenFactory.Client, kerberos.PacUserName);
            Assert.AreEqual("EXAMPLE", kerberos.PacDomainName);
        }
        finally
        {
            if (File.Exists(keyTabPath))
            {
                File.Delete(keyTabPath);
            }
        }
    }

    [TestMethod]
    public void NegotiateApReq_DelegationNotAllowedIsReported()
    {
        var keyTabPath = Path.Combine(Path.GetTempPath(), "twp-auth-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            AuthTokenFactory.WriteKeyTab(keyTabPath);
            var inspection = AuthTokenDecoder.Decode(
                AuthTokenFactory.Headers("Authorization: "
                                         + "Negotiate " + Convert.ToBase64String(
                                             Kerberos.NET.Entities.GssApiToken.Encode(
                                                 new System.Security.Cryptography.Oid(AuthTokenDecoder.KerberosOid),
                                                 AuthTokenFactory.BuildApReq(okAsDelegate: false)).ToArray())),
                null,
                keyTabPath);

            var kerberos = inspection.RequestHeaders[0].Kerberos!;
            Assert.IsFalse(kerberos.DelegationAllowed);
            Assert.IsTrue(kerberos.DecryptedWithKeyTab);
        }
        finally
        {
            if (File.Exists(keyTabPath))
            {
                File.Delete(keyTabPath);
            }
        }
    }

    [TestMethod]
    public void SpnegoApReq_ListsMechanismsAndDecryptsTheInnerTicket()
    {
        var keyTabPath = Path.Combine(Path.GetTempPath(), "twp-auth-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            AuthTokenFactory.WriteKeyTab(keyTabPath);
            var inspection = AuthTokenDecoder.Decode(
                AuthTokenFactory.Headers("Authorization: " + AuthTokenFactory.SpnegoApReqHeader()),
                null,
                keyTabPath);

            var kerberos = inspection.RequestHeaders[0].Kerberos!;
            Assert.AreEqual("KRB_AP_REQ", kerberos.MessageType);
            CollectionAssert.Contains(kerberos.MechTypes.ToArray(), "Kerberos 5");
            CollectionAssert.Contains(kerberos.MechTypes.ToArray(), "NTLM");
            Assert.AreEqual(AuthTokenFactory.ClientPrincipal, kerberos.ClientPrincipal);
        }
        finally
        {
            if (File.Exists(keyTabPath))
            {
                File.Delete(keyTabPath);
            }
        }
    }

    [TestMethod]
    public void BareSpnegoToken_IsDecodedWithoutTheGssHeader()
    {
        var inspection = AuthTokenDecoder.DecodeHeader(
            "WWW-Authenticate",
            "Negotiate " + AuthTokenFactory.BareSpnegoApReqToken(),
            AuthHeaderDirection.Response);

        Assert.AreEqual("KRB_AP_REQ", inspection.Kerberos!.MessageType);
        CollectionAssert.Contains(inspection.Kerberos.MechTypes.ToArray(), "Kerberos 5");
        Assert.AreEqual(AuthDecodeStatus.KeyTabRequired, inspection.Status);
    }

    [TestMethod]
    public void SpnegoApRep_ReportsMutualAuthenticationCompleted()
    {
        var value = AuthTokenFactory.SpnegoApRepHeader()["Negotiate ".Length..];
        var decoded = AuthTokenDecoder.DecodeHeader("WWW-Authenticate", "Negotiate " + value, AuthHeaderDirection.Response);
        Assert.AreEqual(AuthDecodeStatus.Decoded, decoded.Status);
        Assert.AreEqual("KRB_AP_REP", decoded.Kerberos!.MessageType);
        Assert.IsTrue(decoded.Kerberos.IsResponse);
        Assert.AreEqual("accept-completed", decoded.Kerberos.NegotiationState);
        Assert.IsTrue(decoded.Lines.Any(l => l.Contains("mutual authentication", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void SpnegoKrbError_ReportsTheCodeAndTheText()
    {
        var headerBlock = AuthTokenFactory.SpnegoKrbErrorHeader();
        var inspection = AuthTokenDecoder.DecodeHeaders(headerBlock, AuthHeaderDirection.Response);

        Assert.AreEqual(1, inspection.Count);
        var kerberos = inspection[0].Kerberos!;
        Assert.AreEqual("KRB_ERROR", kerberos.MessageType);
        Assert.AreEqual("KRB_AP_ERR_MODIFIED", kerberos.ErrorCode);
        Assert.AreEqual("integrity failure", kerberos.ErrorText);
        Assert.AreEqual("reject", kerberos.NegotiationState);
        Assert.AreEqual(AuthTokenFactory.SpnPrincipal, kerberos.TargetSpn);
        Assert.AreEqual(AuthDecodeStatus.Decoded, inspection[0].Status);
    }

    [TestMethod]
    public void BareNegotiateChallenge_HasNoToken()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("WWW-Authenticate: Negotiate"), AuthHeaderDirection.Response);
        Assert.AreEqual(AuthDecodeStatus.Unsupported, inspection[0].Status);
        Assert.IsTrue(inspection[0].Lines.Any(l => l.Contains("bare challenge", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void KerberosSchemeName_IsDecodedLikeNegotiate()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: " + AuthTokenFactory.NegotiateApReqHeader("Kerberos")),
            AuthHeaderDirection.Request);
        Assert.AreEqual("KRB_AP_REQ", inspection[0].Kerberos!.MessageType);
        Assert.AreEqual("Kerberos", inspection[0].Scheme);
    }

    [TestMethod]
    public void NegotiateCarryingNtlm_IsNotMistakenForKerberos()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: Negotiate " + AuthTokenFactory.NtlmType3()),
            AuthHeaderDirection.Request);
        Assert.AreEqual("Type 3 (Authenticate)", inspection[0].Ntlm!.MessageTypeName);
    }

    [TestMethod]
    public void NegotiateWithGarbage_IsMalformed()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: Negotiate " + Convert.ToBase64String(Encoding.ASCII.GetBytes("garbage-bytes"))),
            AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Malformed, inspection[0].Status);
    }

    [TestMethod]
    public void NegotiateWithInvalidBase64_IsMalformed()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("Authorization: Negotiate not base64 %%"), AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Malformed, inspection[0].Status);
    }

    [TestMethod]
    public void BareNegTokenRespWithoutAToken_IsDecodedAsNegotiationOnly()
    {
        var resp = new Kerberos.NET.Entities.NegTokenResp { State = Kerberos.NET.Entities.NegotiateState.AcceptCompleted };
        var value = Convert.ToBase64String(resp.Encode().ToArray());

        var inspection = AuthTokenDecoder.DecodeHeader("WWW-Authenticate", "Negotiate " + value, AuthHeaderDirection.Response);

        Assert.AreEqual(AuthDecodeStatus.Decoded, inspection.Status);
        Assert.IsFalse(inspection.Kerberos!.HasKerberosMessage);
        Assert.AreEqual("accept-completed", inspection.Kerberos.NegotiationState);
        Assert.IsTrue(inspection.Lines.Any(l => l.Contains("SPNEGO negotiation", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void GssWithAnNtlmMechanism_IsReportedAsUnsupportedNotKerberos()
    {
        var gss = Kerberos.NET.Entities.GssApiToken.Encode(
            new System.Security.Cryptography.Oid(AuthTokenDecoder.NtlmOid),
            new Kerberos.NET.Entities.NegotiationToken
            {
                InitialToken = new Kerberos.NET.Entities.NegTokenInit
                {
                    MechTypes = [new System.Security.Cryptography.Oid(AuthTokenDecoder.NtlmOid)],
                },
            });

        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Negotiate " + Convert.ToBase64String(gss.ToArray()), AuthHeaderDirection.Request);

        Assert.AreEqual(AuthDecodeStatus.Unsupported, inspection.Status);
        CollectionAssert.Contains(inspection.Kerberos!.MechTypes.ToArray(), "NTLM");
        StringAssert.Contains(inspection.Failure!, "NTLM");
    }

    [TestMethod]
    public void GssWithAnUnknownMechanism_IsReportedAsUnsupported()
    {
        var gss = Kerberos.NET.Entities.GssApiToken.Encode(
            new System.Security.Cryptography.Oid("1.2.3.4.5"),
            new Kerberos.NET.Entities.NegotiationToken
            {
                InitialToken = new Kerberos.NET.Entities.NegTokenInit
                {
                    MechTypes = [new System.Security.Cryptography.Oid("1.2.3.4.5")],
                },
            });

        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Negotiate " + Convert.ToBase64String(gss.ToArray()), AuthHeaderDirection.Request);

        Assert.AreEqual(AuthDecodeStatus.Unsupported, inspection.Status);
        StringAssert.Contains(inspection.Failure!, "1.2.3.4.5");
    }

    [TestMethod]
    public void SpnegoCarryingNtlm_IsReportedWithTheNtlmMessageType()
    {
        var init = new Kerberos.NET.Entities.NegTokenInit
        {
            MechTypes = [new System.Security.Cryptography.Oid(AuthTokenDecoder.NtlmOid)],
            MechToken = Convert.FromBase64String(AuthTokenFactory.NtlmType3()),
        };

        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Negotiate " + Convert.ToBase64String(init.Encode().ToArray()), AuthHeaderDirection.Request);

        Assert.AreEqual(AuthDecodeStatus.Unsupported, inspection.Status);
        StringAssert.Contains(inspection.Failure!, "NTLMSSP");
        Assert.IsTrue(inspection.Lines.Any(l => l.Contains("Type 3 (Authenticate)", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void SpnegoWithAMechanismTokenThatIsNeither_IsMalformed()
    {
        var init = new Kerberos.NET.Entities.NegTokenInit
        {
            MechTypes = [new System.Security.Cryptography.Oid(AuthTokenDecoder.KerberosOid)],
            MechToken = "not-a-kerberos-message"u8.ToArray(),
        };

        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Negotiate " + Convert.ToBase64String(init.Encode().ToArray()), AuthHeaderDirection.Request);

        Assert.AreEqual(AuthDecodeStatus.Malformed, inspection.Status);
        StringAssert.Contains(inspection.Failure!, "neither Kerberos nor NTLM");
    }

    [TestMethod]
    public void SpnegoWithNoOfferedMechanisms_StillDecodesTheKerberosToken()
    {
        // A NegTokenResp from a server that omits supportedMech: no mechanism list to report.
        var sessionKey = Kerberos.NET.Entities.KrbEncryptionKey.Generate(
            Kerberos.NET.Crypto.EncryptionType.AES256_CTS_HMAC_SHA1_96);
        var apRep = new Kerberos.NET.Entities.KrbApRep
        {
            ProtocolVersionNumber = 5,
            MessageType = Kerberos.NET.Entities.MessageType.KRB_AP_REP,
            EncryptedPart = Kerberos.NET.Entities.KrbEncryptedData.Encrypt(
                new byte[8],
                sessionKey.AsKey(Kerberos.NET.Crypto.KeyUsage.EncApRepPart),
                Kerberos.NET.Crypto.KeyUsage.EncApRepPart),
        };

        var resp = new Kerberos.NET.Entities.NegTokenResp
        {
            State = Kerberos.NET.Entities.NegotiateState.AcceptIncomplete,
            ResponseToken = apRep.EncodeApplication().ToArray(),
        };

        var inspection = AuthTokenDecoder.DecodeHeader(
            "WWW-Authenticate", "Negotiate " + Convert.ToBase64String(resp.Encode().ToArray()), AuthHeaderDirection.Response);

        Assert.AreEqual("KRB_AP_REP", inspection.Kerberos!.MessageType);
        Assert.AreEqual(0, inspection.Kerberos.MechTypes.Count);
        Assert.IsTrue(inspection.Lines.Any(l => l.StartsWith("Message: KRB_AP_REP", StringComparison.Ordinal)));
        Assert.AreEqual("accept-incomplete", inspection.Kerberos.NegotiationState);
    }

    [TestMethod]
    public void BareNegotiationCandidatesThatCannotBeDecodedAreMalformed()
    {
        // Too short to hold a CHOICE tag.
        Assert.AreEqual(AuthDecodeStatus.Malformed, AuthTokenDecoder.DecodeHeader(
            "Authorization", "Negotiate " + Convert.ToBase64String([0x60]), AuthHeaderDirection.Request).Status);

        // A CHOICE tag whose body is not a negotiation message.
        Assert.AreEqual(AuthDecodeStatus.Malformed, AuthTokenDecoder.DecodeHeader(
            "Authorization", "Negotiate " + Convert.ToBase64String([0xA1, 0x02, 0x01, 0x00]), AuthHeaderDirection.Request).Status);

        // A sequence that is neither NegTokenInit nor NegTokenResp.
        Assert.AreEqual(AuthDecodeStatus.Malformed, AuthTokenDecoder.DecodeHeader(
            "Authorization", "Negotiate " + Convert.ToBase64String([0x30, 0x03, 0x02, 0x01, 0x05]), AuthHeaderDirection.Request).Status);
    }

    [TestMethod]
    public void DecodeHeader_HandlesANullValue_AndASchemeFollowedByAComma()
    {
        var missing = AuthTokenDecoder.DecodeHeader("Authorization", null!, AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Unsupported, missing.Status);

        // "Negotiate," with no separator space is still recognised as the scheme, then read as no token.
        var comma = AuthTokenDecoder.DecodeHeader("WWW-Authenticate", "Negotiate,", AuthHeaderDirection.Response);
        Assert.AreEqual("Negotiate", comma.Scheme);
        Assert.AreEqual(AuthDecodeStatus.Unsupported, comma.Status);
    }

    [TestMethod]
    public void Basic_WithoutAColonTreatsTheWholeValueAsTheUser()
    {
        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Basic " + Convert.ToBase64String("justauser"u8.ToArray()), AuthHeaderDirection.Request);

        Assert.AreEqual("justauser", inspection.Basic!.UserName);
        Assert.IsFalse(inspection.Basic.HasPassword);
        Assert.IsTrue(inspection.Lines.Contains("Password: (empty)"));
    }

    [TestMethod]
    public void NtlmHeaderWithInvalidBase64_IsMalformed()
    {
        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "NTLM not base64!!", AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Malformed, inspection.Status);
        StringAssert.Contains(inspection.Failure!, "base64");
    }

    [TestMethod]
    public void Bearer_WithAnAudienceArrayListsEveryAudience()
    {
        var header = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\"}"));
        var payload = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes(
            "{\"aud\":[\"api-a\",\"api-b\"],\"exp\":"
            + DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() + "}"));
        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Bearer " + header + "." + payload + ".sig", AuthHeaderDirection.Request);

        CollectionAssert.AreEqual(ApiAudiences, inspection.Jwt!.Audience.ToArray());
        StringAssert.Contains(inspection.Lines.First(l => l.StartsWith("Audience:", StringComparison.Ordinal)), "api-a, api-b");
    }

    [TestMethod]
    public void Bearer_WithANonObjectPayloadHasNoClaims()
    {
        var header = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"none\"}"));
        var payload = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes("\"just-a-string\""));
        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Bearer " + header + "." + payload + ".sig", AuthHeaderDirection.Request);

        Assert.AreEqual(0, inspection.Jwt!.ClaimNames.Count);
        Assert.AreEqual(JwtExpiryState.Unknown, inspection.Jwt.ExpiryState);
        StringAssert.Contains(inspection.Lines.First(l => l.StartsWith("Audience:", StringComparison.Ordinal)), "(none)");
    }

    [TestMethod]
    public void Bearer_WithAMalformedJsonSegmentIsMalformed()
    {
        var header = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\"}"));
        var payload = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes("this is not json"));
        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Bearer " + header + "." + payload + ".sig", AuthHeaderDirection.Request);

        Assert.AreEqual(AuthDecodeStatus.Malformed, inspection.Status);
        Assert.IsNotNull(inspection.Failure);
        Assert.IsTrue(inspection.Lines.Any(l => l.StartsWith("Status: undecodable", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void SpnegoKrbError_WithSupportedMechListsTheMechanism()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.SpnegoKrbErrorHeader(withSupportedMech: true), AuthHeaderDirection.Response);

        var kerberos = inspection[0].Kerberos!;
        Assert.AreEqual("KRB_ERROR", kerberos.MessageType);
        CollectionAssert.Contains(kerberos.MechTypes.ToArray(), "Kerberos 5");
        Assert.IsTrue(inspection[0].Lines.Any(l => l.StartsWith("Mechanisms: ", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void NegotiateApReq_SkipsAuthorizationDataThatIsNotAPac()
    {
        var keyTabPath = Path.Combine(Path.GetTempPath(), "twp-auth-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            AuthTokenFactory.WriteKeyTab(keyTabPath);
            var apReq = AuthTokenFactory.BuildApReq(includePac: false, withForeignAuthorizationData: true);
            var gss = Kerberos.NET.Entities.GssApiToken.Encode(
                new System.Security.Cryptography.Oid(AuthTokenDecoder.KerberosOid), apReq);

            var inspection = AuthTokenDecoder.Decode(
                AuthTokenFactory.Headers("Authorization: Negotiate " + Convert.ToBase64String(gss.ToArray())),
                null,
                keyTabPath);

            var kerberos = inspection.RequestHeaders[0].Kerberos!;
            Assert.AreEqual(AuthDecodeStatus.Decoded, inspection.RequestHeaders[0].Status);
            Assert.AreEqual(AuthTokenFactory.ClientPrincipal, kerberos.ClientPrincipal);
            Assert.AreEqual(0, kerberos.PacGroups.Count);
        }
        finally
        {
            if (File.Exists(keyTabPath))
            {
                File.Delete(keyTabPath);
            }
        }
    }

    [TestMethod]
    public void NegotiateApReq_WithoutAnyAuthorizationDataReportsNoGroups()
    {
        var keyTabPath = Path.Combine(Path.GetTempPath(), "twp-auth-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            AuthTokenFactory.WriteKeyTab(keyTabPath);
            var apReq = AuthTokenFactory.BuildApReq(includePac: false);
            var gss = Kerberos.NET.Entities.GssApiToken.Encode(
                new System.Security.Cryptography.Oid(AuthTokenDecoder.KerberosOid), apReq);

            var inspection = AuthTokenDecoder.Decode(
                AuthTokenFactory.Headers("Authorization: Negotiate " + Convert.ToBase64String(gss.ToArray())),
                null,
                keyTabPath);

            var kerberos = inspection.RequestHeaders[0].Kerberos!;
            Assert.IsTrue(kerberos.DecryptedWithKeyTab);
            Assert.AreEqual(0, kerberos.PacGroups.Count);
            Assert.IsNull(kerberos.PacUserName);
            Assert.IsFalse(inspection.RequestHeaders[0].Lines.Any(l => l.StartsWith("PAC user", StringComparison.Ordinal)));
        }
        finally
        {
            if (File.Exists(keyTabPath))
            {
                File.Delete(keyTabPath);
            }
        }
    }

    [TestMethod]
    public void TruncatedNtlmMessagesReportWhatTheyCanInsteadOfThrowing()
    {
        // A signature-only Type 2 has no target info or challenge: the decoder must not crash.
        var header = new byte[12];
        "NTLMSSP\0"u8.CopyTo(header);
        BitConverter.GetBytes(2u).CopyTo(header, 8);
        var challenge = AuthTokenDecoder.DecodeHeader(
            "WWW-Authenticate", "NTLM " + Convert.ToBase64String(header), AuthHeaderDirection.Response);
        Assert.AreEqual(AuthDecodeStatus.Decoded, challenge.Status);
        Assert.AreEqual("Type 2 (Challenge)", challenge.Ntlm!.MessageTypeName);
        Assert.IsNull(challenge.Ntlm.ServerChallenge);
        Assert.AreEqual(0, challenge.Ntlm.TargetInfo.Count);

        // A Type 3 whose security buffer points past the end yields no fields.
        var truncated = new byte[64];
        "NTLMSSP\0"u8.CopyTo(truncated);
        BitConverter.GetBytes(3u).CopyTo(truncated, 8);
        BitConverter.GetBytes((ushort)40).CopyTo(truncated, 36);
        BitConverter.GetBytes((ushort)40).CopyTo(truncated, 38);
        BitConverter.GetBytes(4096u).CopyTo(truncated, 40);
        var authenticate = AuthTokenDecoder.DecodeHeader(
            "Authorization", "NTLM " + Convert.ToBase64String(truncated), AuthHeaderDirection.Request);
        Assert.AreEqual(AuthDecodeStatus.Decoded, authenticate.Status);
        Assert.AreEqual("Type 3 (Authenticate)", authenticate.Ntlm!.MessageTypeName);
        Assert.IsNull(authenticate.Ntlm.UserName);
        Assert.AreEqual(0, authenticate.Ntlm.TargetInfo.Count);
    }

    [TestMethod]
    public void ApOptions_ReportTheSessionKeyFlag()
    {
        var apReq = AuthTokenFactory.BuildApReq(
            apOptions: Kerberos.NET.Entities.ApOptions.ChannelBindingSupported
                       | Kerberos.NET.Entities.ApOptions.UseSessionKey);
        var gss = Kerberos.NET.Entities.GssApiToken.Encode(
            new System.Security.Cryptography.Oid(AuthTokenDecoder.KerberosOid), apReq);

        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Negotiate " + Convert.ToBase64String(gss.ToArray()), AuthHeaderDirection.Request);

        CollectionAssert.Contains(inspection.Kerberos!.ApOptions.ToArray(), "use-session-key");
        Assert.IsFalse(inspection.Kerberos.MutualAuthRequested);
    }

    [TestMethod]
    public void JwtWithANonNumericExpiryHasNoExpiryVerdict()
    {
        var header = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\"}"));
        var payload = AuthTokenFactory.Base64Url(Encoding.UTF8.GetBytes("{\"sub\":\"alice\",\"exp\":\"soon\"}"));
        var inspection = AuthTokenDecoder.DecodeHeader(
            "Authorization", "Bearer " + header + "." + payload + ".sig", AuthHeaderDirection.Request);

        Assert.IsNull(inspection.Jwt!.ExpiresUtc);
        Assert.AreEqual(JwtExpiryState.Unknown, inspection.Jwt.ExpiryState);
        Assert.AreEqual("alice", inspection.Jwt.Subject);
    }

    [TestMethod]
    public void MechTypes_MapKnownOidsToReadableNames()
    {
        Assert.AreEqual("SPNEGO", AuthTokenDecoder.LookupMechType(AuthTokenDecoder.SpnegoOid));
        Assert.AreEqual("Kerberos 5", AuthTokenDecoder.LookupMechType(AuthTokenDecoder.KerberosOid));
        Assert.AreEqual("Kerberos 5", AuthTokenDecoder.LookupMechType(AuthTokenDecoder.KerberosMsOid));
        Assert.AreEqual("NTLM", AuthTokenDecoder.LookupMechType(AuthTokenDecoder.NtlmOid));
        Assert.AreEqual("NEGOEX", AuthTokenDecoder.LookupMechType(AuthTokenDecoder.NegoExOid));
        Assert.AreEqual("1.2.3", AuthTokenDecoder.LookupMechType("1.2.3"));
        Assert.AreEqual("(none)", AuthTokenDecoder.LookupMechType(null));
    }

    [TestMethod]
    public void WrongKeytab_ReportsKeyTabFailedNotAThrownException()
    {
        var keyTabPath = Path.Combine(Path.GetTempPath(), "twp-auth-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            // A keytab for a different service cannot decrypt this ticket.
            var foreign = Kerberos.NET.Crypto.KerberosKey.GenerateFile(
                "OtherPassw0rd!",
                Guid.NewGuid(),
                Kerberos.NET.Entities.KrbPrincipalName.FromString("HTTP/other.example.com@OTHER.COM"),
                Kerberos.NET.Crypto.EncryptionType.AES256_CTS_HMAC_SHA1_96);
            File.WriteAllBytes(keyTabPath, foreign.ToArray());

            var inspection = AuthTokenDecoder.Decode(
                AuthTokenFactory.Headers("Authorization: " + AuthTokenFactory.NegotiateApReqHeader()),
                null,
                keyTabPath);

            Assert.AreEqual(AuthDecodeStatus.KeyTabFailed, inspection.RequestHeaders[0].Status);
            Assert.IsTrue(inspection.RequestHeaders[0].Lines.Any(l => l.Contains("keytab", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            if (File.Exists(keyTabPath))
            {
                File.Delete(keyTabPath);
            }
        }
    }

    [TestMethod]
    public void MissingOrUnreadableKeytab_IsReportedNotThrown()
    {
        Assert.IsNull(AuthKeyTab.TryLoad(null, out var noError));
        Assert.IsNull(noError);
        Assert.IsNull(AuthKeyTab.TryLoad("   ", out noError));
        Assert.IsNull(noError);

        var missing = Path.Combine(Path.GetTempPath(), "twp-auth-missing-" + Guid.NewGuid().ToString("N") + ".keytab");
        Assert.IsNull(AuthKeyTab.TryLoad(missing, out var missingError));
        StringAssert.Contains(missingError, "not found");

        var junk = Path.Combine(Path.GetTempPath(), "twp-auth-junk-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            File.WriteAllText(junk, "not a keytab");
            Assert.IsNull(AuthKeyTab.TryLoad(junk, out var junkError));
            StringAssert.Contains(junkError, "could not be read");
        }
        finally
        {
            if (File.Exists(junk))
            {
                File.Delete(junk);
            }
        }
    }

    [TestMethod]
    public void KeytabLoad_IsCachedUntilTheFileChanges()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-auth-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            AuthTokenFactory.WriteKeyTab(path);
            var first = AuthKeyTab.TryLoad(path, out var error);
            Assert.IsNotNull(first);
            Assert.IsNull(error);

            var second = AuthKeyTab.TryLoad(path, out _);
            Assert.AreSame(first, second, "an unchanged keytab must not be re-read");

            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            var third = AuthKeyTab.TryLoad(path, out _);
            Assert.IsNotNull(third);
            Assert.AreNotSame(first, third, "a touched keytab must be re-read");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---------------------------------------------------------------- aggregation

    [TestMethod]
    public void Decode_WithNoAuthHeaders_ReturnsEmpty()
    {
        var empty = AuthTokenDecoder.Decode("Host: web.example.com\r\n\r\n", null);
        Assert.IsTrue(empty.IsEmpty);
        Assert.AreSame(AuthInspection.Empty, empty);

        var none = AuthTokenDecoder.Decode(null, "");
        Assert.IsTrue(none.IsEmpty);
    }

    [TestMethod]
    public void Decode_KeepsRequestAndResponseApart()
    {
        var inspection = AuthTokenDecoder.Decode(
            AuthTokenFactory.Headers(AuthTokenFactory.BasicHeader()),
            AuthTokenFactory.Headers(AuthTokenFactory.DigestChallengeHeader()));

        Assert.AreEqual(1, inspection.RequestHeaders.Count);
        Assert.AreEqual(1, inspection.ResponseHeaders.Count);
        Assert.AreEqual(2, inspection.Count);
        Assert.AreEqual("Basic", inspection.RequestHeaders[0].Scheme);
        Assert.AreEqual("Digest", inspection.ResponseHeaders[0].Scheme);
    }

    [TestMethod]
    public void Decode_ExpandsAChallengeListIntoOneEntryPerScheme()
    {
        var inspection = AuthTokenDecoder.DecodeHeaders(
            AuthTokenFactory.Headers("WWW-Authenticate: Negotiate, NTLM, Basic realm=\"web.example.com\""),
            AuthHeaderDirection.Response);

        Assert.AreEqual(3, inspection.Count);
        Assert.AreEqual("Negotiate", inspection[0].Scheme);
        Assert.AreEqual("NTLM", inspection[1].Scheme);
        Assert.AreEqual("Basic", inspection[2].Scheme);
    }

    [TestMethod]
    public void ParseAuthParameters_HandlesQuotedEscapesAndBareValues()
    {
        var parameters = AuthTokenDecoder.ParseAuthParameters(
            "realm=\"a\\\"b\", qop=auth, nc=00000002, algorithm = MD5");

        Assert.AreEqual("a\"b", parameters["realm"]);
        Assert.AreEqual("auth", parameters["qop"]);
        Assert.AreEqual("00000002", parameters["nc"]);
        Assert.AreEqual("MD5", parameters["algorithm"]);

        Assert.AreEqual(0, AuthTokenDecoder.ParseAuthParameters("").Count);
        Assert.AreEqual(0, AuthTokenDecoder.ParseAuthParameters("novalue").Count);
    }
}
