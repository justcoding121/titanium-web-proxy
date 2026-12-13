namespace Titanium.Inspector.Services;

/// <summary>Where an authentication header appeared, which decides how it is read.</summary>
public enum AuthHeaderDirection
{
    Request = 0,
    Response = 1,
}

/// <summary>Outcome of reading one authentication token.</summary>
public enum AuthDecodeStatus
{
    /// <summary>The token was read in full.</summary>
    Decoded = 0,

    /// <summary>The header value is not a token this decoder understands.</summary>
    Unsupported = 1,

    /// <summary>The header value (or its base64/ASN.1 payload) is malformed.</summary>
    Malformed = 2,

    /// <summary>
    ///     The token is a Kerberos message whose client identity and ticket flags stay encrypted until a
    ///     keytab for the ticket's service is supplied.
    /// </summary>
    KeyTabRequired = 3,

    /// <summary>A keytab was supplied but it could not read this ticket.</summary>
    KeyTabFailed = 4,
}

/// <summary>
///     One authentication header decoded for the Inspect <c>Auth</c> tab. Structured properties are used by
///     tests and the ViewModel; <see cref="Lines" /> is the ready-to-display technical detail, which stays
///     untranslated because it is protocol vocabulary.
/// </summary>
public sealed class AuthHeaderInspection
{
    public required string HeaderName { get; init; }

    public required AuthHeaderDirection Direction { get; init; }

    /// <summary>Challenge/response scheme: <c>Basic</c>, <c>Digest</c>, <c>Bearer</c>, <c>Negotiate</c>, <c>NTLM</c>.</summary>
    public required string Scheme { get; init; }

    public AuthDecodeStatus Status { get; init; } = AuthDecodeStatus.Decoded;

    /// <summary>Human-readable reason when <see cref="Status" /> is not <see cref="AuthDecodeStatus.Decoded" />.</summary>
    public string? Failure { get; init; }

    public BasicTokenInfo? Basic { get; init; }

    public DigestTokenInfo? Digest { get; init; }

    public JwtTokenInfo? Jwt { get; init; }

    public NtlmTokenInfo? Ntlm { get; init; }

    public KerberosTokenInfo? Kerberos { get; init; }

    /// <summary>Decoded detail, one item per displayed line.</summary>
    public IReadOnlyList<string> Lines { get; init; } = [];
}

/// <summary>Everything decoded for one captured session.</summary>
public sealed class AuthInspection
{
    public static AuthInspection Empty { get; } = new();

    public IReadOnlyList<AuthHeaderInspection> RequestHeaders { get; init; } = [];

    public IReadOnlyList<AuthHeaderInspection> ResponseHeaders { get; init; } = [];

    public bool IsEmpty => RequestHeaders.Count == 0 && ResponseHeaders.Count == 0;

    public int Count => RequestHeaders.Count + ResponseHeaders.Count;
}

/// <summary>HTTP Basic credentials. The password is never retained, only its presence.</summary>
public sealed class BasicTokenInfo
{
    public required string UserName { get; init; }

    public bool HasPassword { get; init; }

    /// <summary>Placeholder shown in place of the password so it cannot leak from the Inspect pane.</summary>
    public static string RedactedDisplayMask { get; } = new('•', 6);
}

/// <summary>RFC 7616 Digest challenge or response parameters.</summary>
public sealed class DigestTokenInfo
{
    public string? UserName { get; init; }

    public string? Realm { get; init; }

    public string? Nonce { get; init; }

    public string? Uri { get; init; }

    public string? Qop { get; init; }

    public string? NonceCount { get; init; }

    public string? ClientNonce { get; init; }

    public string? Algorithm { get; init; }

    public string? Opaque { get; init; }

    public string? Response { get; init; }

    public bool IsChallenge => Response is null;
}

/// <summary>Bearer JWT header and payload, without any signature verification.</summary>
public sealed class JwtTokenInfo
{
    public string? Algorithm { get; init; }

    public string? Type { get; init; }

    public string? KeyId { get; init; }

    public string? Subject { get; init; }

    public string? Issuer { get; init; }

    public IReadOnlyList<string> Audience { get; init; } = [];

    public DateTimeOffset? ExpiresUtc { get; init; }

    public DateTimeOffset? NotBeforeUtc { get; init; }

    public DateTimeOffset? IssuedAtUtc { get; init; }

    /// <summary>Expiry verdict at the time the token was decoded.</summary>
    public string ExpiryState { get; init; } = JwtExpiryState.Unknown;

    public IReadOnlyList<string> ClaimNames { get; init; } = [];
}

/// <summary>Values for <see cref="JwtTokenInfo.ExpiryState" />.</summary>
public static class JwtExpiryState
{
    public const string Valid = "valid";
    public const string Expired = "expired";
    public const string NotYetValid = "not-yet-valid";
    public const string Unknown = "unknown";
}

/// <summary>NTLMSSP message, decoded for Type 1 (Negotiate), Type 2 (Challenge), and Type 3 (Authenticate).</summary>
public sealed class NtlmTokenInfo
{
    public required string MessageTypeName { get; init; }

    public uint Flags { get; init; }

    public IReadOnlyList<string> FlagNames { get; init; } = [];

    public string? Domain { get; init; }

    public string? UserName { get; init; }

    public string? Workstation { get; init; }

    /// <summary>Server challenge (Type 2), as lowercase hex.</summary>
    public string? ServerChallenge { get; init; }

    /// <summary>Target name from a Type 2 challenge.</summary>
    public string? TargetName { get; init; }

    /// <summary>Decoded <c>AV_PAIR</c> list from a Type 2 challenge, in wire order.</summary>
    public IReadOnlyList<NtlmAvPair> TargetInfo { get; init; } = [];

    /// <summary>True when <c>MsvAvChannelBindings</c> (<c>0x000A</c>) is present in the target info.</summary>
    public bool HasChannelBindings { get; init; }

    /// <summary>
    ///     The 16-byte MD5 channel-binding hash carried by <c>MsvAvChannelBindings</c>, as lowercase hex.
    ///     All-zero means the client sent no binding.
    /// </summary>
    public string? ChannelBindingHash { get; init; }

    /// <summary>True when a channel binding is present and non-zero, i.e. the client bound to its TLS endpoint.</summary>
    public bool HasRealChannelBinding =>
        ChannelBindingHash is { Length: 32 } hash && hash != ZeroChannelBinding;

    public const string ZeroChannelBinding = "00000000000000000000000000000000";

    public NtlmAvPair? FindAvPair(ushort id) => TargetInfo.FirstOrDefault(p => p.Id == id);
}

/// <summary>One NTLM target-info <c>AV_PAIR</c>.</summary>
public sealed class NtlmAvPair
{
    public required ushort Id { get; init; }

    public required string Name { get; init; }

    public string Text { get; init; } = "";

    public int Length { get; init; }
}

/// <summary>Kerberos / SPNEGO token: mechanism list plus the inner <c>AP-REQ</c>, <c>AP-REP</c>, or <c>KRB-ERROR</c>.</summary>
public sealed class KerberosTokenInfo
{
    /// <summary><c>KRB_AP_REQ</c>, <c>KRB_AP_REP</c>, or <c>KRB_ERROR</c> when a Kerberos message was present.</summary>
    public string? MessageType { get; init; }

    /// <summary>MechType OIDs offered or selected by SPNEGO, in wire order.</summary>
    public IReadOnlyList<string> MechTypes { get; init; } = [];

    /// <summary>SPNEGO negotiation state (<c>accept-completed</c>, <c>accept-incomplete</c>, <c>reject</c>), when carried.</summary>
    public string? NegotiationState { get; init; }

    /// <summary>Realm of the service ticket's target principal.</summary>
    public string? Realm { get; init; }

    /// <summary>Target service principal name (<c>sname</c>), for example <c>HTTP/web.example.com</c>.</summary>
    public string? TargetSpn { get; init; }

    /// <summary>Ticket or authenticator encryption type.</summary>
    public string? EncryptionType { get; init; }

    /// <summary>Ticket encryption key version number (<c>kvno</c>), when carried.</summary>
    public int? KeyVersion { get; init; }

    /// <summary>AP options carried by an <c>AP-REQ</c>.</summary>
    public IReadOnlyList<string> ApOptions { get; init; } = [];

    /// <summary>Ticket flags, only known once the ticket is decrypted.</summary>
    public IReadOnlyList<string> TicketFlags { get; init; } = [];

    /// <summary>True when the client asked for mutual authentication (<c>mutual-required</c>).</summary>
    public bool MutualAuthRequested { get; init; }

    /// <summary>True when the ticket allows delegation (<c>ok-as-delegate</c>); null when the ticket is still encrypted.</summary>
    public bool? DelegationAllowed { get; init; }

    /// <summary>True for an <c>AP-REP</c>, which only arrives when the service accepted the client's token.</summary>
    public bool IsResponse { get; init; }

    /// <summary><c>KRB-ERROR</c> code name, when the token is a Kerberos error.</summary>
    public string? ErrorCode { get; init; }

    public string? ErrorText { get; init; }

    /// <summary>Client principal from the decrypted authenticator (<c>cname</c>), when a keytab was supplied.</summary>
    public string? ClientPrincipal { get; init; }

    /// <summary>Client realm from the decrypted authenticator (<c>crealm</c>), when a keytab was supplied.</summary>
    public string? ClientRealm { get; init; }

    /// <summary>Group SIDs from the ticket's PAC, when a keytab decrypted it.</summary>
    public IReadOnlyList<string> PacGroups { get; init; } = [];

    public string? PacUserName { get; init; }

    public string? PacDomainName { get; init; }

    /// <summary>True when a supplied keytab decrypted the ticket.</summary>
    public bool DecryptedWithKeyTab { get; init; }

    public bool HasKerberosMessage => MessageType is not null;
}

/// <summary>
///     One structured diagnostic captured from <c>ProxyServer.AuthDiagnostic</c> plus the per-session
///     channel-binding suspicion flag.
/// </summary>
public sealed class AuthDiagnosticEntry
{
    /// <summary><c>ChannelBindingMismatch</c>, <c>DelegationDenied</c>, … — the proxy enum name.</summary>
    public required string Kind { get; init; }

    public string? Host { get; init; }

    public string? Scheme { get; init; }

    public int StatusCode { get; init; }

    public string Detail { get; init; } = "";

    /// <summary>True for conditions that end the handshake (binding mismatch, delegation denial).</summary>
    public bool IsFailure { get; init; }

    public bool IsDelegation => Kind is AuthDiagnosticKinds.DelegationDenied or AuthDiagnosticKinds.DelegationUnavailable;
}

/// <summary>Names of <c>Titanium.Web.Proxy.Models.AuthDiagnosticKind</c> used by the Inspector.</summary>
public static class AuthDiagnosticKinds
{
    public const string ChannelBindingMismatch = "ChannelBindingMismatch";
    public const string DelegationDenied = "DelegationDenied";
    public const string DelegationUnavailable = "DelegationUnavailable";
    public const string Http11Required = "Http11Required";
    public const string ChannelBindingUnavailable = "ChannelBindingUnavailable";
}
