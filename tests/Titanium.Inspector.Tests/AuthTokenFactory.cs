using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kerberos.NET.Crypto;
using Kerberos.NET.Entities;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Builds real authentication tokens for the Auth tab tests. Every token is produced by the same wire
/// encoders a client or a KDC would use, so the decoder is exercised against protocol bytes rather than a
/// hand-rolled stub.
/// </summary>
internal static class AuthTokenFactory
{
    internal const string Realm = "EXAMPLE.COM";
    internal const string Spn = "HTTP/web.example.com";
    internal const string SpnPrincipal = Spn + "@" + Realm;
    internal const string Client = "alice";
    internal const string ClientPrincipal = Client + "@" + Realm;
    internal const string TicketPassword = "TicketPassw0rd!";
    internal const int TicketKvno = 3;

    internal static readonly string[] PacGroupSids =
    [
        "S-1-5-21-1-2-3-513",
        "S-1-5-21-1-2-3-512",
    ];

    /// <summary>Service principal name for the ticket's <c>sname</c> field.</summary>
    internal static KrbPrincipalName ServicePrincipal() =>
        KrbPrincipalName.FromString(SpnPrincipal, PrincipalNameType.NT_SRV_INST, Realm);

    /// <summary>Writes a keytab holding the service key, and returns its path. The caller deletes it.</summary>
    internal static string WriteKeyTab(string path)
    {
        var bytes = KerberosKey.GenerateFile(
            TicketPassword,
            KeySalt,
            ServicePrincipal(),
            EncryptionType.AES256_CTS_HMAC_SHA1_96);
        File.WriteAllBytes(path, bytes.ToArray());
        return path;
    }

    /// <summary>
    /// Fixed salt GUID so the ticket key and the written keytab file derive the same bytes. A random salt
    /// would make the two disagree and the ticket undecryptable.
    /// </summary>
    private static readonly Guid KeySalt = new("6f1a3c52-8f0e-4a3d-9d17-2b5c8e4f7a61");

    private static KeyTable KeyTab() =>
        new(KerberosKey.GenerateFile(
            TicketPassword,
            KeySalt,
            ServicePrincipal(),
            EncryptionType.AES256_CTS_HMAC_SHA1_96).ToArray());

    /// <summary>
    /// Builds a Kerberos <c>AP-REQ</c>: a service ticket that already carries a PAC plus a client
    /// authenticator, both encrypted with keys the supplied keytab can read.
    /// </summary>
    internal static KrbApReq BuildApReq(
        KeyTable? keyTable = null,
        bool okAsDelegate = true,
        ApOptions apOptions = ApOptions.ChannelBindingSupported | ApOptions.MutualRequired,
        bool includePac = true,
        bool withForeignAuthorizationData = false)
    {
        keyTable ??= KeyTab();
        var ticketKey = keyTable.GetKey(EncryptionType.AES256_CTS_HMAC_SHA1_96, ServicePrincipal());
        var sessionKey = KrbEncryptionKey.Generate(EncryptionType.AES256_CTS_HMAC_SHA1_96);
        var now = DateTimeOffset.UtcNow;

        var flags = TicketFlags.Forwardable | TicketFlags.Renewable | TicketFlags.PreAuthenticated;
        if (okAsDelegate)
        {
            flags |= TicketFlags.OkAsDelegate;
        }

        var authData = new List<KrbAuthorizationData>();
        if (includePac)
        {
            authData.Add(BuildPac(ticketKey));
        }

        if (withForeignAuthorizationData)
        {
            // A non-PAC authorization-data element: the decoder must skip it, not fail the ticket.
            authData.Add(new KrbAuthorizationData
            {
                Type = AuthorizationDataType.AdIfRelevant,
                Data = new KrbAuthorizationData
                {
                    Type = AuthorizationDataType.AdKdcIssued,
                    Data = new byte[] { 1, 2, 3 },
                }
                    .Encode()
                    .ToArray(),
            });
        }

        var encTicket = new KrbEncTicketPart
        {
            Flags = flags,
            Key = sessionKey,
            CRealm = Realm,
            CName = KrbPrincipalName.FromString(ClientPrincipal),
            Transited = new KrbTransitedEncoding { Type = 0, Contents = ReadOnlyMemory<byte>.Empty },
            AuthTime = now.AddMinutes(-1),
            StartTime = now.AddMinutes(-1),
            EndTime = now.AddHours(6),
            AuthorizationData = authData.Count == 0 ? null : authData.ToArray(),
        };

        var encPart = KrbEncryptedData.Encrypt(
            encTicket.EncodeApplication().ToArray(), ticketKey, KeyUsage.Ticket);

        var authenticator = new KrbAuthenticator
        {
            CRealm = Realm,
            CName = KrbPrincipalName.FromString(ClientPrincipal),
            CTime = now,
            CuSec = 5,
            SequenceNumber = 0,
            AuthenticatorVersionNumber = 5,
        };

        var encAuthenticator = KrbEncryptedData.Encrypt(
            authenticator.EncodeApplication().ToArray(),
            sessionKey.AsKey(KeyUsage.ApReqAuthenticator),
            KeyUsage.ApReqAuthenticator);
        encAuthenticator.KeyVersionNumber = TicketKvno;

        return new KrbApReq
        {
            ProtocolVersionNumber = 5,
            MessageType = MessageType.KRB_AP_REQ,
            ApOptions = apOptions,
            Ticket = new KrbTicket
            {
                TicketNumber = 5,
                Realm = Realm,
                SName = ServicePrincipal(),
                EncryptedPart = encPart,
            },
            Authenticator = encAuthenticator,
        };
    }
    private static KrbAuthorizationData BuildPac(KerberosKey ticketKey)
    {
        var pac = new PrivilegedAttributeCertificate
        {
            LogonInfo = new Kerberos.NET.Entities.Pac.PacLogonInfo
            {
                UserName = Client,
                DomainName = "EXAMPLE",
                DomainSid = new Kerberos.NET.Entities.Pac.SecurityIdentifier(
                    Kerberos.NET.Entities.Pac.IdentifierAuthority.NTAuthority,
                    [21, 1, 2, 3],
                    default),
                UserSid = new Kerberos.NET.Entities.Pac.SecurityIdentifier(
                    Kerberos.NET.Entities.Pac.IdentifierAuthority.NTAuthority,
                    [21, 1, 2, 3, 1001],
                    default),
                GroupIds =
                [
                    new Kerberos.NET.Entities.Pac.GroupMembership { RelativeId = 513, Attributes = default },
                    new Kerberos.NET.Entities.Pac.GroupMembership { RelativeId = 512, Attributes = default },
                ],
            },
        };

        return new KrbAuthorizationData
        {
            Type = AuthorizationDataType.AdWin2kPac,
            Data = pac.Encode(ticketKey, ticketKey).ToArray(),
        };
    }

    /// <summary>An <c>AP-REQ</c> wrapped the way a client sends it: GSS-API framing, Kerberos mech type.</summary>
    internal static string NegotiateApReqHeader(string scheme = "Negotiate")
    {
        var apReq = BuildApReq();
        var gss = GssApiToken.Encode(new Oid(AuthTokenDecoder.KerberosOid), apReq);
        return scheme + " " + Convert.ToBase64String(gss.ToArray());
    }

    /// <summary>An <c>AP-REQ</c> inside a SPNEGO <c>NegTokenInit</c> that offers Kerberos first and NTLM second.</summary>
    internal static string SpnegoApReqHeader()
    {
        var apReq = BuildApReq();
        var init = new NegTokenInit
        {
            MechTypes =
            [
                new Oid(AuthTokenDecoder.KerberosOid),
                new Oid(AuthTokenDecoder.NtlmOid),
            ],
            MechToken = apReq.EncodeApplication().ToArray(),
        };

        var gss = GssApiToken.Encode(
            new Oid(AuthTokenDecoder.SpnegoOid),
            new NegotiationToken { InitialToken = init });
        return "Negotiate " + Convert.ToBase64String(gss.ToArray());
    }

    /// <summary>A bare SPNEGO <c>NegTokenInit</c> (no GSS-API outer header), as some servers send.</summary>
    internal static string BareSpnegoApReqToken()
    {
        var init = new NegTokenInit
        {
            MechTypes = [new Oid(AuthTokenDecoder.KerberosOid)],
            MechToken = BuildApReq().EncodeApplication().ToArray(),
        };

        return Convert.ToBase64String(init.Encode().ToArray());
    }

    /// <summary>A SPNEGO <c>NegTokenResp</c> carrying an <c>AP-REP</c>, i.e. mutual authentication succeeded.</summary>
    internal static string SpnegoApRepHeader()
    {
        var sessionKey = KrbEncryptionKey.Generate(EncryptionType.AES256_CTS_HMAC_SHA1_96);
        var body = new KrbEncApRepPart { CTime = DateTimeOffset.UtcNow, CuSec = 1, SequenceNumber = 0 };
        var apRep = new KrbApRep
        {
            ProtocolVersionNumber = 5,
            MessageType = MessageType.KRB_AP_REP,
            EncryptedPart = KrbEncryptedData.Encrypt(
                body.EncodeApplication().ToArray(),
                sessionKey.AsKey(KeyUsage.EncApRepPart),
                KeyUsage.EncApRepPart),
        };

        var resp = new NegTokenResp
        {
            State = NegotiateState.AcceptCompleted,
            SupportedMech = new Oid(AuthTokenDecoder.KerberosOid),
            ResponseToken = apRep.EncodeApplication().ToArray(),
        };

        var gss = GssApiToken.Encode(
            new Oid(AuthTokenDecoder.SpnegoOid),
            new NegotiationToken { ResponseToken = resp });
        return "Negotiate " + Convert.ToBase64String(gss.ToArray());
    }

    /// <summary>A SPNEGO <c>NegTokenResp</c> carrying a <c>KRB-ERROR</c> (KRB_AP_ERR_MODIFIED).</summary>
    internal static string SpnegoKrbErrorHeader(
        KerberosErrorCode code = KerberosErrorCode.KRB_AP_ERR_MODIFIED,
        string text = "integrity failure",
        bool withSupportedMech = false)
    {
        var error = new KrbError
        {
            ProtocolVersionNumber = 5,
            MessageType = MessageType.KRB_ERROR,
            ErrorCode = code,
            STime = DateTimeOffset.UtcNow,
            Susc = 0,
            Realm = Realm,
            SName = ServicePrincipal(),
            EText = text,
        };

        var resp = new NegTokenResp
        {
            State = NegotiateState.Rejected,
            SupportedMech = withSupportedMech ? new Oid(AuthTokenDecoder.KerberosOid) : null,
            ResponseToken = error.EncodeApplication().ToArray(),
        };

        var gss = GssApiToken.Encode(
            new Oid(AuthTokenDecoder.SpnegoOid),
            new NegotiationToken { ResponseToken = resp });
        return "WWW-Authenticate: Negotiate " + Convert.ToBase64String(gss.ToArray());
    }

    /// <summary>A bare challenge with no token, as an origin sends on the first 401.</summary>
    internal static string BareChallenge(string scheme) => scheme;

    // ---------------------------------------------------------------- NTLM

    internal const uint NtlmNegotiateUnicode = 0x00000001;
    internal const uint NtlmRequestTarget = 0x00000004;
    internal const uint NtlmNegotiateNtlm = 0x00000200;
    internal const uint NtlmNegotiateAlwaysSign = 0x00008000;
    internal const uint NtlmTargetTypeServer = 0x00020000;
    internal const uint NtlmNegotiateExtendedSessionSecurity = 0x00080000;
    internal const uint NtlmNegotiateTargetInfo = 0x00800000;
    internal const uint NtlmNegotiate128 = 0x20000000;
    internal const uint NtlmNegotiate56 = 0x80000000;

    internal static readonly byte[] ChannelBindingAllZero = new byte[16];

    /// <summary>NTLMSSP Type 1 (Negotiate) with OEM domain and workstation supplied.</summary>
    internal static string NtlmType1(string domain = "EXAMPLE", string workstation = "WORKSTATION")
    {
        var domainBytes = Encoding.ASCII.GetBytes(domain.ToUpperInvariant());
        var workstationBytes = Encoding.ASCII.GetBytes(workstation.ToUpperInvariant());
        var flags = NtlmNegotiateUnicode | NtlmRequestTarget | NtlmNegotiateNtlm | NtlmNegotiateAlwaysSign
                    | NtlmNegotiateExtendedSessionSecurity | NtlmNegotiate128 | NtlmNegotiate56;

        var buffer = new byte[32 + domainBytes.Length + workstationBytes.Length];
        WriteSignature(buffer);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12), flags);
        WriteField(buffer, 16, domainBytes, 32);
        WriteField(buffer, 24, workstationBytes, 32 + domainBytes.Length);
        domainBytes.CopyTo(buffer, 32);
        workstationBytes.CopyTo(buffer, 32 + domainBytes.Length);
        return Convert.ToBase64String(buffer);
    }

    /// <summary>
    /// NTLMSSP Type 2 (Challenge) with a target-info list. <paramref name="channelBindingHash" /> is written as
    /// <c>MsvAvChannelBindings</c>; pass <see cref="ChannelBindingAllZero" /> for the "no binding" case and
    /// <c>null</c> to omit the pair entirely.
    /// </summary>
    internal static string NtlmType2(
        string targetName = "EXAMPLE",
        string domain = "EXAMPLE",
        string computer = "DC01",
        byte[]? channelBindingHash = null,
        byte[]? serverChallenge = null)
    {
        serverChallenge ??= [0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF];
        var targetNameBytes = Encoding.Unicode.GetBytes(targetName);
        var pairs = new List<byte>();
        AppendAvPair(pairs, 0x0001, Encoding.Unicode.GetBytes(computer.ToUpperInvariant() + "\0"));
        AppendAvPair(pairs, 0x0002, Encoding.Unicode.GetBytes(domain.ToUpperInvariant() + "\0"));
        AppendAvPair(pairs, 0x0004, Encoding.Unicode.GetBytes(domain.ToLowerInvariant() + ".example.com\0"));
        AppendAvPair(pairs, 0x0005, Encoding.Unicode.GetBytes("example.com\0"));
        AppendAvPair(pairs, 0x0007, new byte[8]);
        if (channelBindingHash is not null)
        {
            AppendAvPair(pairs, 0x000A, channelBindingHash);
        }

        // Terminator pair.
        pairs.AddRange([0x00, 0x00, 0x00, 0x00]);

        var targetInfo = pairs.ToArray();
        var targetInfoOffset = 48 + targetNameBytes.Length;
        var buffer = new byte[targetInfoOffset + targetInfo.Length];

        WriteSignature(buffer);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), 2);
        WriteField(buffer, 12, targetNameBytes, 48);
        var flags = NtlmNegotiateUnicode | NtlmRequestTarget | NtlmNegotiateNtlm
                    | NtlmTargetTypeServer | NtlmNegotiateExtendedSessionSecurity
                    | NtlmNegotiateTargetInfo | NtlmNegotiate128 | NtlmNegotiate56;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20), flags);
        serverChallenge.CopyTo(buffer, 24);
        buffer.AsSpan(32, 8).Clear();
        WriteField(buffer, 40, targetInfo, targetInfoOffset);
        targetNameBytes.CopyTo(buffer, 48);
        targetInfo.CopyTo(buffer, targetInfoOffset);
        return Convert.ToBase64String(buffer);
    }

    /// <summary>
    /// NTLMSSP Type 3 (Authenticate) carrying an NTLMv2 response whose blob ends with a target-info list, which
    /// is where a client's own channel binding appears.
    /// </summary>
    internal static string NtlmType3(
        string domain = "EXAMPLE",
        string userName = "alice",
        string workstation = "WORKSTATION",
        byte[]? channelBindingHash = null)
    {
        var domainBytes = Encoding.Unicode.GetBytes(domain);
        var userBytes = Encoding.Unicode.GetBytes(userName);
        var workstationBytes = Encoding.Unicode.GetBytes(workstation);
        var lmResponse = new byte[24];

        var pairs = new List<byte>();
        AppendAvPair(pairs, 0x0002, Encoding.Unicode.GetBytes(domain.ToUpperInvariant() + "\0"));
        AppendAvPair(pairs, 0x0004, Encoding.Unicode.GetBytes(domain.ToLowerInvariant() + ".example.com\0"));
        if (channelBindingHash is not null)
        {
            AppendAvPair(pairs, 0x000A, channelBindingHash);
        }

        pairs.AddRange([0x00, 0x00, 0x00, 0x00]);

        // NTLMv2 response = 16-byte header + 28-byte blob header + AV pairs.
        var ntResponse = new byte[16 + 28 + pairs.Count];
        RandomNumberGenerator.Fill(ntResponse.AsSpan(0, 16));
        ntResponse.AsSpan(16, 4).Fill(0x01);
        ntResponse.AsSpan(20, 4).Fill(0x02);
        pairs.ToArray().CopyTo(ntResponse, 44);

        const int headerSize = 64;
        var domainOffset = headerSize;
        var userOffset = domainOffset + domainBytes.Length;
        var workstationOffset = userOffset + userBytes.Length;
        var lmOffset = workstationOffset + workstationBytes.Length;
        var ntOffset = lmOffset + lmResponse.Length;
        var buffer = new byte[ntOffset + ntResponse.Length];

        WriteSignature(buffer);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), 3);
        WriteField(buffer, 12, lmResponse, lmOffset);
        WriteField(buffer, 20, ntResponse, ntOffset);
        WriteField(buffer, 28, domainBytes, domainOffset);
        WriteField(buffer, 36, userBytes, userOffset);
        WriteField(buffer, 44, workstationBytes, workstationOffset);
        buffer.AsSpan(52, 8).Clear();
        var flags = NtlmNegotiateUnicode | NtlmNegotiateNtlm | NtlmNegotiateExtendedSessionSecurity
                    | NtlmNegotiate128 | NtlmNegotiate56;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(60), flags);
        domainBytes.CopyTo(buffer, domainOffset);
        userBytes.CopyTo(buffer, userOffset);
        workstationBytes.CopyTo(buffer, workstationOffset);
        lmResponse.CopyTo(buffer, lmOffset);
        ntResponse.CopyTo(buffer, ntOffset);
        return Convert.ToBase64String(buffer);
    }

    private static void WriteSignature(byte[] buffer) => "NTLMSSP\0"u8.CopyTo(buffer);

    private static void WriteField(byte[] buffer, int offset, byte[] value, int valueOffset)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset), (ushort)value.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset + 2), (ushort)value.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset + 4), (uint)valueOffset);
    }

    private static void AppendAvPair(List<byte> buffer, ushort id, byte[] value)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(header, id);
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], (ushort)value.Length);
        buffer.AddRange(header.ToArray());
        buffer.AddRange(value);
    }

    // ---------------------------------------------------------------- Basic / Digest / Bearer

    internal static string BasicHeader(string user = "alice", string password = "s3cret") =>
        "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));

    internal static string BasicHeaderWithoutPassword(string user = "alice") =>
        "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":"));

    internal static string DigestChallengeHeader() =>
        "WWW-Authenticate: Digest realm=\"web.example.com\", qop=\"auth,auth-int\", " +
        "nonce=\"dcd98b7102dd2f0e8b11d0f600bfb0c093\", opaque=\"5ccc069c403ebaf9f0171e9517f40e41\", " +
        "algorithm=MD5, charset=UTF-8";

    internal static string DigestResponseHeader() =>
        "Authorization: Digest username=\"alice\", realm=\"web.example.com\", " +
        "nonce=\"dcd98b7102dd2f0e8b11d0f600bfb0c093\", uri=\"/dir/index.html\", qop=auth, nc=00000001, " +
        "cnonce=\"0a4f113b\", response=\"6629fae49393a05397450978507c4ef1\", " +
        "opaque=\"5ccc069c403ebaf9f0171e9517f40e41\"";

    internal static string JwtHeader(DateTimeOffset? expires = null, string algorithm = "RS256")
    {
        var now = DateTimeOffset.UtcNow;
        var payload = new Dictionary<string, object?>
        {
            ["sub"] = "alice",
            ["iss"] = "https://issuer.example.com",
            ["aud"] = "titanium-api",
            ["iat"] = now.AddMinutes(-5).ToUnixTimeSeconds(),
            ["nbf"] = now.AddMinutes(-5).ToUnixTimeSeconds(),
            ["exp"] = (expires ?? now.AddMinutes(30)).ToUnixTimeSeconds(),
        };

        var header = new Dictionary<string, object?>
        {
            ["alg"] = algorithm,
            ["typ"] = "JWT",
            ["kid"] = "key-1",
        };

        return "Authorization: Bearer " + Base64Url(JsonSerializer.SerializeToUtf8Bytes(header))
               + "." + Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload))
               + ".c2lnbmF0dXJl";
    }

    internal static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Header block with CRLF line endings, the shape the capture stores.</summary>
    internal static string Headers(params string[] lines) => string.Join("\r\n", lines) + "\r\n";
}
