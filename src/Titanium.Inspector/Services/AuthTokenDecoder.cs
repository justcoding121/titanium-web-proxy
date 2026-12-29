using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kerberos.NET.Crypto;
using Kerberos.NET.Entities;
using Kerberos.NET.Entities.Pac;

namespace Titanium.Inspector.Services;

/// <summary>
///     Decodes the authentication headers on a captured session into structured data for the Inspect
///     <c>Auth</c> tab: SPNEGO/Kerberos (with optional keytab decryption), NTLM, Basic, Digest, and Bearer.
///     Nothing is verified or replayed — the decoder reports what the bytes say so an operator can see why a
///     handshake failed.
/// </summary>
public static class AuthTokenDecoder
{
    public const string AuthorizationHeader = "Authorization";
    public const string ProxyAuthorizationHeader = "Proxy-Authorization";
    public const string WwwAuthenticateHeader = "WWW-Authenticate";
    public const string ProxyAuthenticateHeader = "Proxy-Authenticate";

    public const string SchemeBasic = "Basic";
    public const string SchemeDigest = "Digest";
    public const string SchemeBearer = "Bearer";
    public const string SchemeNegotiate = "Negotiate";
    public const string SchemeKerberos = "Kerberos";
    public const string SchemeNtlm = "NTLM";

    internal const string SpnegoOid = "1.3.6.1.5.5.2";
    internal const string KerberosOid = "1.2.840.113554.1.2.2";
    internal const string KerberosMsOid = "1.2.840.48018.1.2.2";
    internal const string NtlmOid = "1.3.6.1.4.1.311.2.2.10";
    internal const string NegoExOid = "1.3.6.1.4.1.311.2.2.30";

    private const string NoneText = "(none)";
    private const string SchemePrefix = "Scheme: ";
    private const string SchemeNegotiateLine = "Scheme: Negotiate";
    private const string MechanismsPrefix = "Mechanisms: ";
    private const string NegotiationStateLabel = "Negotiation state";

    private static readonly string[] SchemeNames =
        [SchemeBasic, SchemeDigest, SchemeBearer, SchemeNegotiate, SchemeKerberos, SchemeNtlm];

    /// <summary>True for the four headers the Auth tab reads.</summary>
    public static bool IsAuthHeaderName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return name.Equals(AuthorizationHeader, StringComparison.OrdinalIgnoreCase)
               || name.Equals(ProxyAuthorizationHeader, StringComparison.OrdinalIgnoreCase)
               || name.Equals(WwwAuthenticateHeader, StringComparison.OrdinalIgnoreCase)
               || name.Equals(ProxyAuthenticateHeader, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Decodes every authentication header in a session's captured request and response header text.
    ///     A keytab path is optional; without one a Kerberos token stops at the encrypted-ticket boundary.
    /// </summary>
    public static AuthInspection Decode(string? requestHeadersText, string? responseHeadersText, string? keyTabPath = null)
    {
        var keyTab = AuthKeyTab.TryLoad(keyTabPath, out var keyTabError);
        var request = DecodeHeaders(requestHeadersText, AuthHeaderDirection.Request, keyTab, keyTabError);
        var response = DecodeHeaders(responseHeadersText, AuthHeaderDirection.Response, keyTab, keyTabError);
        if (request.Count == 0 && response.Count == 0)
        {
            return AuthInspection.Empty;
        }

        return new AuthInspection { RequestHeaders = request, ResponseHeaders = response };
    }

    /// <summary>Decodes the authentication headers inside one raw header block (CRLF separated).</summary>
    public static IReadOnlyList<AuthHeaderInspection> DecodeHeaders(
        string? headerText,
        AuthHeaderDirection direction,
        AuthKeyTab? keyTab = null,
        string? keyTabError = null)
    {
        if (string.IsNullOrWhiteSpace(headerText))
        {
            return [];
        }

        var results = new List<AuthHeaderInspection>();
        foreach (var (name, value) in EnumerateHeaders(headerText))
        {
            if (!IsAuthHeaderName(name))
            {
                continue;
            }

            foreach (var challenge in SplitChallenges(value))
            {
                results.Add(DecodeHeader(name, challenge, direction, keyTab, keyTabError));
            }

            if (SplitChallenges(value).Count == 0)
            {
                // A header with an empty value is still shown, so "Authorization:" is visible rather than silent.
                results.Add(DecodeHeader(name, string.Empty, direction, keyTab, keyTabError));
            }
        }

        return results;
    }

    /// <summary>
    ///     Splits a challenge list such as <c>Negotiate, NTLM</c> into individual schemes. A token that is not a
    ///     list stays whole, so a Digest parameter list containing commas is never cut.
    /// </summary>
    public static IReadOnlyList<string> SplitChallenges(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return [];
        }

        if (StartsWithScheme(text, out _))
        {
            var results = new List<string>();
            var start = 0;
            var index = 0;
            while (index < text.Length)
            {
                if (text[index] == ',')
                {
                    var candidate = text[(index + 1)..].TrimStart();
                    if (StartsWithScheme(candidate, out _))
                    {
                        results.Add(text[start..index].Trim());
                        start = index + 1;
                    }
                }

                index++;
            }

            results.Add(text[start..].Trim());
            return results.Where(s => s.Length > 0).ToArray();
        }

        return [text];
    }

    /// <summary>Decodes one header value with its scheme already isolated.</summary>
    public static AuthHeaderInspection DecodeHeader(
        string headerName,
        string value,
        AuthHeaderDirection direction,
        AuthKeyTab? keyTab = null,
        string? keyTabError = null)
    {
        var text = value?.Trim() ?? string.Empty;
        if (!StartsWithScheme(text, out var scheme))
        {
            return Unsupported(headerName, direction, text);
        }

        var token = text[scheme.Length..].Trim().TrimStart(',').Trim();
        if (token.Length == 0 && text.Length > scheme.Length && text[scheme.Length] == ',')
        {
            // A challenge list entry such as "Negotiate," carries no token of its own.
            token = string.Empty;
        }
        try
        {
            return scheme switch
            {
                SchemeBasic => DecodeBasic(headerName, direction, token),
                SchemeDigest => DecodeDigest(headerName, direction, token),
                SchemeBearer => DecodeBearer(headerName, direction, token),
                SchemeNegotiate or SchemeKerberos =>
                    DecodeNegotiate(headerName, direction, scheme, token, keyTab, keyTabError),
                SchemeNtlm => DecodeNtlmHeader(headerName, direction, token),
                _ => Unsupported(headerName, direction, text),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AuthHeaderInspection
            {
                HeaderName = headerName,
                Direction = direction,
                Scheme = scheme,
                Status = AuthDecodeStatus.Malformed,
                Failure = ex.GetType().Name + ": " + ex.Message,
                Lines = [SchemePrefix + scheme, "Status: undecodable (" + ex.GetType().Name + ")"],
            };
        }
    }

    /// <summary>Header name/value pairs from raw header text, with folded continuation lines joined.</summary>
    public static IEnumerable<(string Name, string Value)> EnumerateHeaders(string? headerText)
    {
        if (string.IsNullOrWhiteSpace(headerText))
        {
            yield break;
        }

        string? pendingName = null;
        var pendingValue = new StringBuilder();
        foreach (var rawLine in headerText.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                if (pendingName is not null)
                {
                    yield return (pendingName, pendingValue.ToString().Trim());
                    pendingName = null;
                    pendingValue.Clear();
                }

                continue;
            }

            if (line[0] is ' ' or '\t')
            {
                if (pendingName is not null)
                {
                    pendingValue.Append(' ').Append(line.Trim());
                }

                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            if (pendingName is not null)
            {
                yield return (pendingName, pendingValue.ToString().Trim());
                pendingValue.Clear();
            }

            pendingName = line[..colon].Trim();
            pendingValue.Append(line[(colon + 1)..].Trim());
        }

        if (pendingName is not null)
        {
            yield return (pendingName, pendingValue.ToString().Trim());
        }
    }

    private static bool StartsWithScheme(string text, out string scheme)
    {
        foreach (var name in SchemeNames)
        {
            if (text.Length < name.Length || !text.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // A scheme ends at a token separator; the next challenge in a list follows a comma.
            if (text.Length == name.Length || text[name.Length] is ' ' or '\t' or ',')
            {
                scheme = name;
                return true;
            }
        }

        scheme = string.Empty;
        return false;
    }

    private static AuthHeaderInspection Unsupported(string headerName, AuthHeaderDirection direction, string text) =>
        new()
        {
            HeaderName = headerName,
            Direction = direction,
            Scheme = text.Length == 0 ? "(empty)" : text.Split(' ', 2)[0],
            Status = AuthDecodeStatus.Unsupported,
            Failure = "Not an authentication scheme Titanium Inspector decodes.",
            Lines = ["Value: " + Truncate(text, 160), "Status: unsupported scheme"],
        };

    private static AuthHeaderInspection DecodeBasic(string headerName, AuthHeaderDirection direction, string token)
    {
        if (!TryFromBase64(token, out var bytes))
        {
            return Malformed(headerName, direction, SchemeBasic, "Basic credentials are not valid base64.");
        }

        var text = Encoding.UTF8.GetString(bytes);
        var separator = text.IndexOf(':');
        var userName = separator < 0 ? text : text[..separator];
        var hasPassword = separator >= 0 && separator + 1 < text.Length;
        var info = new BasicTokenInfo { UserName = userName, HasPassword = hasPassword };

        var lines = new List<string>
        {
            "Scheme: Basic",
            "Username: " + (userName.Length == 0 ? "(empty)" : userName),
            "Password: " + (hasPassword ? BasicTokenInfo.RedactedDisplayMask : "(empty)"),
        };

        return new AuthHeaderInspection
        {
            HeaderName = headerName,
            Direction = direction,
            Scheme = SchemeBasic,
            Basic = info,
            Lines = lines,
        };
    }

    private static AuthHeaderInspection DecodeDigest(string headerName, AuthHeaderDirection direction, string token)
    {
        var parameters = ParseAuthParameters(token);
        if (parameters.Count == 0)
        {
            return Malformed(headerName, direction, SchemeDigest, "Digest parameters could not be parsed.");
        }

        var info = new DigestTokenInfo
        {
            UserName = Get(parameters, "username"),
            Realm = Get(parameters, "realm"),
            Nonce = Get(parameters, "nonce"),
            Uri = Get(parameters, "uri"),
            Qop = Get(parameters, "qop"),
            NonceCount = Get(parameters, "nc"),
            ClientNonce = Get(parameters, "cnonce"),
            Algorithm = Get(parameters, "algorithm"),
            Opaque = Get(parameters, "opaque"),
            Response = Get(parameters, "response"),
        };

        var lines = new List<string> { "Scheme: Digest" };
        AddIfPresent(lines, "Username", info.UserName);
        AddIfPresent(lines, "Realm", info.Realm);
        AddIfPresent(lines, "Nonce", info.Nonce);
        AddIfPresent(lines, "URI", info.Uri);
        AddIfPresent(lines, "QOP", info.Qop);
        AddIfPresent(lines, "NC", info.NonceCount);
        AddIfPresent(lines, "CNonce", info.ClientNonce);
        AddIfPresent(lines, "Algorithm", info.Algorithm);
        AddIfPresent(lines, "Opaque", info.Opaque);
        AddIfPresent(lines, "Response", info.Response);
        lines.Add(info.IsChallenge ? "Kind: challenge" : "Kind: response");

        return new AuthHeaderInspection
        {
            HeaderName = headerName,
            Direction = direction,
            Scheme = SchemeDigest,
            Digest = info,
            Lines = lines,
        };
    }

    private static AuthHeaderInspection DecodeBearer(string headerName, AuthHeaderDirection direction, string token)
    {
        var segments = token.Split('.');
        if (segments.Length < 2)
        {
            return new AuthHeaderInspection
            {
                HeaderName = headerName,
                Direction = direction,
                Scheme = SchemeBearer,
                Status = AuthDecodeStatus.Unsupported,
                Failure = "Bearer token is not a JWT (no dot-separated segments).",
                Lines = ["Scheme: Bearer", "Token: opaque (not a JWT)"],
            };
        }

        var headerBytes = FromBase64Url(segments[0]);
        var payloadBytes = FromBase64Url(segments[1]);
        if (headerBytes is null || payloadBytes is null)
        {
            return Malformed(headerName, direction, SchemeBearer, "JWT segments are not valid base64url.");
        }

        using var headerDoc = JsonDocument.Parse(headerBytes);
        using var payloadDoc = JsonDocument.Parse(payloadBytes);
        var header = headerDoc.RootElement;
        var payload = payloadDoc.RootElement;
        var now = DateTimeOffset.UtcNow;

        var audience = new List<string>();
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("aud", out var aud))
        {
            if (aud.ValueKind == JsonValueKind.Array)
            {
                audience.AddRange(aud.EnumerateArray().Select(a => a.ToString()));
            }
            else
            {
                audience.Add(aud.ToString());
            }
        }

        var expires = ReadTime(payload, "exp");
        var notBefore = ReadTime(payload, "nbf");
        var issuedAt = ReadTime(payload, "iat");
        var expiryState = expires is null
            ? JwtExpiryState.Unknown
            : expires.Value <= now
                ? JwtExpiryState.Expired
                : JwtExpiryState.Valid;
        if (expiryState == JwtExpiryState.Valid && notBefore is { } nbf && nbf > now)
        {
            expiryState = JwtExpiryState.NotYetValid;
        }

        var claimNames = payload.ValueKind == JsonValueKind.Object
            ? payload.EnumerateObject().Select(p => p.Name).ToArray()
            : [];

        var info = new JwtTokenInfo
        {
            Algorithm = ReadString(header, "alg"),
            Type = ReadString(header, "typ"),
            KeyId = ReadString(header, "kid"),
            Subject = ReadString(payload, "sub"),
            Issuer = ReadString(payload, "iss"),
            Audience = audience,
            ExpiresUtc = expires,
            NotBeforeUtc = notBefore,
            IssuedAtUtc = issuedAt,
            ExpiryState = expiryState,
            ClaimNames = claimNames,
        };

        var lines = new List<string>
        {
            "Scheme: Bearer (JWT)",
            "Algorithm: " + (info.Algorithm ?? NoneText),
            "Type: " + (info.Type ?? NoneText),
            "Key ID: " + (info.KeyId ?? NoneText),
            "Subject: " + (info.Subject ?? NoneText),
            "Issuer: " + (info.Issuer ?? NoneText),
            "Audience: " + (audience.Count == 0 ? NoneText : string.Join(", ", audience)),
            "Issued at: " + FormatTime(issuedAt),
            "Not before: " + FormatTime(notBefore),
            "Expires: " + FormatTime(expires),
            "Expiry: " + expiryState,
        };

        return new AuthHeaderInspection
        {
            HeaderName = headerName,
            Direction = direction,
            Scheme = SchemeBearer,
            Jwt = info,
            Lines = lines,
        };
    }

    private static AuthHeaderInspection DecodeNtlmHeader(string headerName, AuthHeaderDirection direction, string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return new AuthHeaderInspection
            {
                HeaderName = headerName,
                Direction = direction,
                Scheme = SchemeNtlm,
                Status = AuthDecodeStatus.Unsupported,
                Failure = "NTLM header carries no token.",
                Lines = ["Scheme: NTLM", "Status: challenge without a message"],
            };
        }

        if (!TryFromBase64(token, out var bytes))
        {
            return Malformed(headerName, direction, SchemeNtlm, "NTLM token is not valid base64.");
        }

        return DecodeNtlmBytes(headerName, direction, SchemeNtlm, bytes);
    }

    /// <summary>Decodes a raw NTLMSSP message.</summary>
    internal static AuthHeaderInspection DecodeNtlmBytes(
        string headerName,
        AuthHeaderDirection direction,
        string scheme,
        ReadOnlySpan<byte> bytes)
    {
        if (!NtlmTokenParser.TryParse(bytes, out var ntlm))
        {
            return Malformed(headerName, direction, scheme, "Not an NTLMSSP message.");
        }

        var lines = new List<string> { SchemePrefix + scheme };
        lines.Add("NTLM message: " + ntlm.MessageTypeName);
        lines.Add("Flags: 0x" + ntlm.Flags.ToString("X8", CultureInfo.InvariantCulture)
                  + (ntlm.FlagNames.Count == 0 ? "" : " (" + string.Join(", ", ntlm.FlagNames) + ")"));
        AddIfPresent(lines, "Domain", ntlm.Domain);
        AddIfPresent(lines, "Username", ntlm.UserName);
        AddIfPresent(lines, "Workstation", ntlm.Workstation);
        AddIfPresent(lines, "Target", ntlm.TargetName);
        AddIfPresent(lines, "Server challenge", ntlm.ServerChallenge);

        foreach (var pair in ntlm.TargetInfo)
        {
            lines.Add("AV_PAIR " + pair.Name + ": " + pair.Text);
        }

        if (ntlm.HasChannelBindings)
        {
            lines.Add("Channel binding: " + ntlm.ChannelBindingHash
                      + (ntlm.HasRealChannelBinding ? " (client bound to its TLS endpoint)" : " (all zero - no binding)"));
        }
        else if (ntlm.TargetInfo.Count > 0)
        {
            lines.Add("Channel binding: absent from target info");
        }

        return new AuthHeaderInspection
        {
            HeaderName = headerName,
            Direction = direction,
            Scheme = scheme,
            Ntlm = ntlm,
            Lines = lines,
        };
    }

    private static AuthHeaderInspection DecodeNegotiate(
        string headerName,
        AuthHeaderDirection direction,
        string scheme,
        string token,
        AuthKeyTab? keyTab,
        string? keyTabError)
    {
        if (token.Length == 0)
        {
            return new AuthHeaderInspection
            {
                HeaderName = headerName,
                Direction = direction,
                Scheme = scheme,
                Status = AuthDecodeStatus.Unsupported,
                Failure = "Challenge only; no token was sent.",
                Lines = [SchemePrefix + scheme, "Token: none (bare challenge)"],
            };
        }

        if (!TryFromBase64(token, out var bytes))
        {
            return Malformed(headerName, direction, scheme, scheme + " token is not valid base64.");
        }

        if (NtlmTokenParser.HasSignature(bytes))
        {
            return DecodeNtlmBytes(headerName, direction, scheme, bytes);
        }

        var info = TryDecodeSpnego(bytes, keyTab, keyTabError)
                   ?? TryDecodeKerberosMessage(bytes, keyTab, keyTabError, mechTypes: [], negotiationState: null);

        if (info is null)
        {
            return Malformed(headerName, direction, scheme, "Neither SPNEGO nor a Kerberos message.");
        }

        var status = info.Status;
        return new AuthHeaderInspection
        {
            HeaderName = headerName,
            Direction = direction,
            Scheme = scheme,
            Status = status,
            Failure = info.Failure,
            Kerberos = info.Kerberos,
            Lines = info.Lines,
        };
    }

    /// <summary>Result carrier while the caller is still deciding which wrapper the token used.</summary>
    private sealed record KerberosDecodeResult(
        KerberosTokenInfo Kerberos,
        IReadOnlyList<string> Lines,
        AuthDecodeStatus Status,
        string? Failure);

    private static KerberosDecodeResult? TryDecodeSpnego(ReadOnlySpan<byte> bytes, AuthKeyTab? keyTab, string? keyTabError)
    {
        NegotiationToken? negotiation = null;
        IReadOnlyList<string> outerMechs = [];
        try
        {
            var gss = GssApiToken.Decode(bytes.ToArray());
            var mech = gss.ThisMech?.Value;
            if (mech == KerberosOid || mech == KerberosMsOid)
            {
                return TryDecodeKerberosMessage(gss.Token.Span, keyTab, keyTabError, mechTypes: [], negotiationState: null);
            }

            if (mech == NtlmOid)
            {
                // A GSS-wrapped NTLM token carries no NTLM decode here; report the mechanism only.
                return new KerberosDecodeResult(
                    new KerberosTokenInfo { MechTypes = [LookupMechType(mech)] },
                    [SchemeNegotiateLine, "Mechanism: " + LookupMechType(mech)],
                    AuthDecodeStatus.Unsupported,
                    "SPNEGO selected NTLM for this hop; the NTLMSSP message itself is not in this token.");
            }

            if (mech != SpnegoOid)
            {
                return new KerberosDecodeResult(
                    new KerberosTokenInfo { MechTypes = [LookupMechType(mech)] },
                    [SchemeNegotiateLine, "Mechanism: " + LookupMechType(mech)],
                    AuthDecodeStatus.Unsupported,
                    "Unsupported GSSAPI mechanism " + LookupMechType(mech) + ".");
            }

            outerMechs = [LookupMechType(mech)];
            negotiation = NegotiationToken.Decode(gss.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            negotiation = null;
        }

        if (negotiation is null)
        {
            negotiation = TryDecodeBareNegotiation(bytes.ToArray());
            if (negotiation is null)
            {
                return null;
            }
        }

        var init = negotiation.InitialToken;
        var resp = negotiation.ResponseToken;
        var offered = init?.MechTypes?.Select(o => LookupMechType(o.Value)).ToArray() ?? [];
        if (resp?.SupportedMech is { } selected)
        {
            offered = [.. offered, LookupMechType(selected.Value)];
        }

        var state = resp?.State is { } s ? DescribeState(s) : null;
        var mechToken = init?.MechToken?.ToArray() ?? resp?.ResponseToken?.ToArray();

        if (mechToken is null || mechToken.Length == 0)
        {
            var bare = new KerberosTokenInfo { MechTypes = offered, NegotiationState = state };
            return new KerberosDecodeResult(
                bare,
                BuildSpnegoLines(offered, state, bare),
                AuthDecodeStatus.Decoded,
                null);
        }

        if (NtlmTokenParser.HasSignature(mechToken))
        {
            var ntlm = NtlmTokenParser.TryParse(mechToken, out var ntlmInfo) ? ntlmInfo : null;
            var mechTypes = offered.Length > 0 ? offered : outerMechs;
            return new KerberosDecodeResult(
                new KerberosTokenInfo { MechTypes = mechTypes, NegotiationState = state },
                [SchemeNegotiateLine, MechanismsPrefix + string.Join(", ", mechTypes), "NTLM message: " + (ntlm?.MessageTypeName ?? "unknown")],
                AuthDecodeStatus.Unsupported,
                "SPNEGO carried an NTLMSSP token; see the NTLM detail on the same session.");
        }

        var inner = TryDecodeKerberosMessage(mechToken, keyTab, keyTabError, offered, state);
        if (inner is null)
        {
            return new KerberosDecodeResult(
                new KerberosTokenInfo { MechTypes = offered, NegotiationState = state },
                BuildSpnegoLines(offered, state, new KerberosTokenInfo { MechTypes = offered, NegotiationState = state }),
                AuthDecodeStatus.Malformed,
                "SPNEGO mechanism token is neither Kerberos nor NTLM.");
        }

        return inner;
    }

    /// <summary>
    /// Decodes a bare <c>NegTokenInit</c> / <c>NegTokenResp</c> (no GSS-API outer header), as some servers send.
    /// </summary>
    private static NegotiationToken? TryDecodeBareNegotiation(byte[] bytes)
    {
        if (bytes.Length < 2)
        {
            return null;
        }

        // 0xA0–0xA2 is the NegotiationToken CHOICE: either arm is a complete negotiation message.
        if (bytes[0] is >= 0xA0 and <= 0xA2)
        {
            try
            {
                return NegotiationToken.Decode(bytes);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        // A bare sequence is an unwrapped NegTokenInit or NegTokenResp.
        if (bytes[0] != 0x30)
        {
            return null;
        }

        try
        {
            return new NegotiationToken { InitialToken = NegTokenInit.Decode(bytes) };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Fall through to the response shape.
        }

        try
        {
            return new NegotiationToken { ResponseToken = NegTokenResp.Decode(bytes) };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Kerberos application tag as the first ASN.1 byte. <c>KrbApChoice.CanDecode</c> reports an AP-REP as an
    ///     AS-REP and does not recognise KRB-ERROR, so the tag is read directly.
    /// </summary>
    internal static MessageType? DetectKerberosMessageType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2 || (bytes[0] & 0xE0) != 0x60)
        {
            return null;
        }

        return (bytes[0] & 0x1F) switch
        {
            14 => MessageType.KRB_AP_REQ,
            15 => MessageType.KRB_AP_REP,
            30 => MessageType.KRB_ERROR,
            _ => null,
        };
    }

    private static KerberosDecodeResult? TryDecodeKerberosMessage(
        ReadOnlySpan<byte> bytes,
        AuthKeyTab? keyTab,
        string? keyTabError,
        IReadOnlyList<string> mechTypes,
        string? negotiationState)
    {
        var buffer = bytes.ToArray();
        if (buffer.Length == 0)
        {
            return null;
        }

        // Some stacks add the GSS-API framing inside the mechanism token.
        if (buffer[0] == 0x60)
        {
            try
            {
                var inner = GssApiToken.Decode(buffer);
                if ((inner.ThisMech?.Value is KerberosOid or KerberosMsOid) && inner.Token.Length > 0)
                {
                    buffer = inner.Token.ToArray();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Not GSS-framed after all; the raw bytes are tried below.
            }
        }

        var messageType = DetectKerberosMessageType(buffer);
        if (messageType is null)
        {
            return null;
        }

        try
        {
            return messageType switch
            {
                MessageType.KRB_AP_REQ => DecodeApReq(buffer, keyTab, keyTabError, mechTypes, negotiationState),
                MessageType.KRB_AP_REP => DecodeApRep(buffer, mechTypes, negotiationState),
                MessageType.KRB_ERROR => DecodeKrbError(buffer, mechTypes, negotiationState),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A message that announces a Kerberos type but does not decode is not a Kerberos token.
            return null;
        }
    }

    private static KerberosDecodeResult DecodeApReq(
        byte[] buffer,
        AuthKeyTab? keyTab,
        string? keyTabError,
        IReadOnlyList<string> mechTypes,
        string? negotiationState)
    {
        var apReq = KrbApReq.DecodeApplication(buffer);
        var flags = DecodeTicketFlags(apReq.ApOptions);
        var info = new KerberosTokenInfo
        {
            MessageType = "KRB_AP_REQ",
            MechTypes = mechTypes,
            NegotiationState = negotiationState,
            Realm = apReq.Ticket?.Realm,
            TargetSpn = DescribePrincipal(apReq.Ticket?.SName),
            EncryptionType = apReq.Authenticator?.EType.ToString(),
            KeyVersion = apReq.Authenticator?.KeyVersionNumber,
            ApOptions = flags,
            MutualAuthRequested = apReq.ApOptions.HasFlag(ApOptions.MutualRequired),
        };

        var lines = new List<string> { SchemeNegotiateLine };
        if (mechTypes.Count > 0)
        {
            lines.Add(MechanismsPrefix + string.Join(", ", mechTypes));
        }

        AddIfPresent(lines, NegotiationStateLabel, negotiationState);
        lines.Add("Message: KRB_AP_REQ");
        AddIfPresent(lines, "Realm (srealm)", info.Realm);
        AddIfPresent(lines, "Target SPN (sname)", info.TargetSpn);
        AddIfPresent(lines, "Encryption type", info.EncryptionType);
        if (info.KeyVersion is { } kvno)
        {
            lines.Add("Key version (kvno): " + kvno.ToString(CultureInfo.InvariantCulture));
        }

        lines.Add("AP options: " + (flags.Count == 0 ? NoneText : string.Join(", ", flags)));

        var decrypted = TryDecrypt(apReq, keyTab, keyTabError, mechTypes, negotiationState, out var failure, out var decryptedInfo);
        if (decrypted is not null)
        {
            info = decryptedInfo!;
            AppendDecryptedLines(lines, info);
            return new KerberosDecodeResult(info, lines, AuthDecodeStatus.Decoded, null);
        }

        if (keyTabError is not null)
        {
            lines.Add("Keytab: " + keyTabError);
        }

        lines.Add("Client principal: encrypted (supply a keytab to decrypt)");
        lines.Add("Ticket flags: encrypted (supply a keytab to decrypt)");
        var status = failure ?? AuthDecodeStatus.KeyTabRequired;
        return new KerberosDecodeResult(info, lines, status, DescribeFailure(status, keyTabError));
    }

    private static KerberosDecodeResult DecodeApRep(
        byte[] buffer,
        IReadOnlyList<string> mechTypes,
        string? negotiationState)
    {
        var apRep = KrbApRep.DecodeApplication(buffer);
        var info = new KerberosTokenInfo
        {
            MessageType = "KRB_AP_REP",
            MechTypes = mechTypes,
            NegotiationState = negotiationState,
            EncryptionType = apRep.EncryptedPart?.EType.ToString(),
            IsResponse = true,
        };

        var lines = new List<string> { SchemeNegotiateLine };
        if (mechTypes.Count > 0)
        {
            lines.Add(MechanismsPrefix + string.Join(", ", mechTypes));
        }

        AddIfPresent(lines, NegotiationStateLabel, negotiationState);
        lines.Add("Message: KRB_AP_REP");
        AddIfPresent(lines, "Encryption type", info.EncryptionType);
        lines.Add("Meaning: the service accepted the client's AP-REQ and completed mutual authentication.");
        return new KerberosDecodeResult(info, lines, AuthDecodeStatus.Decoded, null);
    }

    private static KerberosDecodeResult DecodeKrbError(
        byte[] buffer,
        IReadOnlyList<string> mechTypes,
        string? negotiationState)
    {
        var error = KrbError.DecodeApplication(buffer);
        var info = new KerberosTokenInfo
        {
            MessageType = "KRB_ERROR",
            MechTypes = mechTypes,
            NegotiationState = negotiationState,
            Realm = error.Realm ?? error.CRealm,
            TargetSpn = error.SName?.FullyQualifiedName,
            ClientPrincipal = error.CName?.FullyQualifiedName,
            ClientRealm = error.CRealm,
            ErrorCode = error.ErrorCode.ToString(),
            ErrorText = error.EText,
            IsResponse = true,
        };

        var lines = new List<string> { SchemeNegotiateLine };
        if (mechTypes.Count > 0)
        {
            lines.Add(MechanismsPrefix + string.Join(", ", mechTypes));
        }

        AddIfPresent(lines, NegotiationStateLabel, negotiationState);
        lines.Add("Message: KRB_ERROR");
        AddIfPresent(lines, "Error code", info.ErrorCode);
        AddIfPresent(lines, "Error text", info.ErrorText);
        AddIfPresent(lines, "Realm", info.Realm);
        AddIfPresent(lines, "Service (sname)", info.TargetSpn);
        AddIfPresent(lines, "Client (cname)", info.ClientPrincipal);
        return new KerberosDecodeResult(info, lines, AuthDecodeStatus.Decoded, null);
    }

    private static KerberosTokenInfo? TryDecrypt(
        KrbApReq apReq,
        AuthKeyTab? keyTab,
        string? keyTabError,
        IReadOnlyList<string> mechTypes,
        string? negotiationState,
        out AuthDecodeStatus? failure,
        out KerberosTokenInfo? info)
    {
        failure = null;
        info = null;
        if (keyTab?.Table is null)
        {
            return null;
        }

        DecryptedKrbApReq decrypted;
        try
        {
            decrypted = new DecryptedKrbApReq(apReq, MessageType.KRB_AP_REQ);
            decrypted.Decrypt(keyTab.Table);
        }
        catch (Exception)
        {
            failure = AuthDecodeStatus.KeyTabFailed;
            return null;
        }

        var ticketFlags = decrypted.Ticket?.Flags ?? TicketFlags.None;
        var groups = new List<string>();
        string? pacUser = null;
        string? pacDomain = null;
        foreach (var authorizationData in decrypted.Ticket?.AuthorizationData ?? [])
        {
            if (authorizationData.Type != AuthorizationDataType.AdWin2kPac)
            {
                continue;
            }

            try
            {
                var pac = new PrivilegedAttributeCertificate(authorizationData, SignatureMode.Kdc);
                pacUser ??= pac.LogonInfo?.UserName;
                pacDomain ??= pac.LogonInfo?.DomainName;
                foreach (var group in pac.LogonInfo?.GroupSids ?? [])
                {
                    groups.Add(group.Value);
                }
            }
            catch (Exception)
            {
                // A PAC that cannot be decoded does not invalidate the decrypted ticket.
            }
        }

        info = new KerberosTokenInfo
        {
            MessageType = "KRB_AP_REQ",
            MechTypes = mechTypes,
            NegotiationState = negotiationState,
            Realm = apReq.Ticket?.Realm,
            TargetSpn = decrypted.SName?.FullyQualifiedName,
            EncryptionType = decrypted.EType.ToString(),
            KeyVersion = apReq.Authenticator?.KeyVersionNumber,
            ApOptions = DecodeTicketFlags(decrypted.Options),
            TicketFlags = DecodeFlagNames(ticketFlags),
            MutualAuthRequested = decrypted.Options.HasFlag(ApOptions.MutualRequired),
            DelegationAllowed = ticketFlags.HasFlag(TicketFlags.OkAsDelegate),
            ClientPrincipal = decrypted.Authenticator?.CName?.FullyQualifiedName,
            ClientRealm = decrypted.Authenticator?.CRealm,
            PacGroups = groups,
            PacUserName = pacUser,
            PacDomainName = pacDomain,
            DecryptedWithKeyTab = true,
            ErrorText = keyTabError,
        };

        return info;
    }

    private static void AppendDecryptedLines(List<string> lines, KerberosTokenInfo info)
    {
        AddIfPresent(lines, "Client (cname)", info.ClientPrincipal);
        AddIfPresent(lines, "Client realm (crealm)", info.ClientRealm);
        lines.Add("Ticket flags: " + (info.TicketFlags.Count == 0 ? NoneText : string.Join(", ", info.TicketFlags)));
        if (info.DelegationAllowed is { } delegateAllowed)
        {
            lines.Add("Delegation (ok-as-delegate): " + (delegateAllowed ? "allowed" : "not allowed"));
        }

        if (info.PacUserName is not null || info.PacGroups.Count > 0)
        {
            AddIfPresent(lines, "PAC user", info.PacUserName);
            AddIfPresent(lines, "PAC domain", info.PacDomainName);
            lines.Add("PAC groups (" + info.PacGroups.Count.ToString(CultureInfo.InvariantCulture) + "): "
                      + (info.PacGroups.Count == 0 ? NoneText : string.Join(", ", info.PacGroups)));
        }

        lines.Add("Decrypted: yes (keytab)");
    }

    private static List<string> BuildSpnegoLines(
        string[] mechTypes,
        string? negotiationState,
        KerberosTokenInfo info)
    {
        var lines = new List<string> { SchemeNegotiateLine };
        lines.Add(MechanismsPrefix + (mechTypes.Length == 0 ? "(none listed)" : string.Join(", ", mechTypes)));
        AddIfPresent(lines, NegotiationStateLabel, negotiationState);
        lines.Add("Message: SPNEGO negotiation without a Kerberos token in this header");
        if (info.MechTypes.Count > 0)
        {
            lines.Add("Selected mechanism: " + string.Join(", ", info.MechTypes));
        }

        return lines;
    }

    private static string DescribeState(NegotiateState state) => state switch
    {
        NegotiateState.AcceptCompleted => "accept-completed",
        NegotiateState.AcceptIncomplete => "accept-incomplete",
        NegotiateState.Rejected => "reject",
        _ => state.ToString(),
    };

    private static string DescribeFailure(AuthDecodeStatus status, string? keyTabError) => status switch
    {
        AuthDecodeStatus.KeyTabFailed => keyTabError ?? "The supplied keytab could not decrypt this ticket.",
        _ => "No keytab for the ticket's service, so the client identity and ticket flags stay encrypted.",
    };

    internal static string LookupMechType(string? oid) => oid switch
    {
        null or "" => NoneText,
        SpnegoOid => "SPNEGO",
        KerberosOid or KerberosMsOid => "Kerberos 5",
        NtlmOid => "NTLM",
        NegoExOid => "NEGOEX",
        _ => oid,
    };

    private static List<string> DecodeTicketFlags(ApOptions options)
    {
        var names = new List<string>();
        if (options.HasFlag(ApOptions.ChannelBindingSupported))
        {
            names.Add("channel-binding-supported");
        }

        if (options.HasFlag(ApOptions.MutualRequired))
        {
            names.Add("mutual-required");
        }

        if (options.HasFlag(ApOptions.UseSessionKey))
        {
            names.Add("use-session-key");
        }

        return names;
    }

    private static List<string> DecodeFlagNames(TicketFlags flags)
    {
        var names = new List<string>();
        foreach (var name in Enum.GetNames<TicketFlags>())
        {
            var value = Enum.Parse<TicketFlags>(name);
            if (value != TicketFlags.None && flags.HasFlag(value))
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>
    ///     Parses an RFC 7235 parameter list (<c>realm="x", nonce="y"</c>) or RFC 7616 token form, tolerating
    ///     both quoted and bare values.
    /// </summary>
    internal static Dictionary<string, string> ParseAuthParameters(string text)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && (text[index] is ' ' or ',' or '\t'))
            {
                index++;
            }

            var nameStart = index;
            while (index < text.Length && text[index] is not ('=' or ','))
            {
                index++;
            }

            if (index >= text.Length || text[index] != '=')
            {
                break;
            }

            var name = text[nameStart..index].Trim();
            index++;
            string value;
            if (index < text.Length && text[index] == '"')
            {
                index++;
                var builder = new StringBuilder();
                while (index < text.Length && text[index] != '"')
                {
                    if (text[index] == '\\' && index + 1 < text.Length)
                    {
                        index++;
                    }

                    builder.Append(text[index]);
                    index++;
                }

                index++;
                value = builder.ToString();
            }
            else
            {
                var valueStart = index;
                while (index < text.Length && text[index] != ',')
                {
                    index++;
                }

                value = text[valueStart..index].Trim();
            }

            if (name.Length > 0 && !parameters.ContainsKey(name))
            {
                parameters[name] = value;
            }
        }

        return parameters;
    }

    private static string? Get(Dictionary<string, string> parameters, string key) =>
        parameters.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    /// <summary>Service principal as <c>instance/host@REALM</c>, preferring the fully-qualified form.</summary>
    private static string? DescribePrincipal(KrbPrincipalName? principal)
    {
        if (principal is null)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(principal.FullyQualifiedName))
        {
            return principal.FullyQualifiedName;
        }

        return principal.Name is { Length: > 0 } names ? string.Join("/", names) : null;
    }

    private static void AddIfPresent(List<string> lines, string label, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            lines.Add(label + ": " + value);
        }
    }

    private static string FormatTime(DateTimeOffset? value) =>
        value is null ? NoneText : value.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ReadTime(JsonElement payload, string name)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty(name, out var element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var seconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryFromBase64(string token, out byte[] bytes)
    {
        bytes = [];
        var text = token.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        var buffer = new byte[text.Length];
        if (!Convert.TryFromBase64String(text, buffer, out var written))
        {
            return false;
        }

        bytes = buffer[..written];
        return true;
    }

    private static byte[]? FromBase64Url(string segment)
    {
        var text = segment.Replace('-', '+').Replace('_', '/');
        text = text.PadRight(text.Length + ((4 - (text.Length % 4)) % 4), '=');
        var buffer = new byte[text.Length];
        return Convert.TryFromBase64String(text, buffer, out var written) ? buffer[..written] : null;
    }

    private static AuthHeaderInspection Malformed(
        string headerName,
        AuthHeaderDirection direction,
        string scheme,
        string failure) =>
        new()
        {
            HeaderName = headerName,
            Direction = direction,
            Scheme = scheme,
            Status = AuthDecodeStatus.Malformed,
            Failure = failure,
            Lines = [SchemePrefix + scheme, "Status: " + failure],
        };

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
///     A keytab loaded for Kerberos ticket decryption. The file is read once per path and cached, so the
///     Auth tab can re-decode a session without touching the disk again.
/// </summary>
public sealed class AuthKeyTab
{
    private AuthKeyTab(KeyTable table)
    {
        Table = table;
    }

    internal KeyTable Table { get; }

    public static AuthKeyTab? TryLoad(string? path, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full))
            {
                error = "Keytab not found: " + full;
                return null;
            }

            lock (Cache)
            {
                var stamp = File.GetLastWriteTimeUtc(full);
                if (Cache.TryGetValue(full, out var cached) && cached.Stamp == stamp)
                {
                    return cached.KeyTab;
                }

                var table = new KeyTable(File.ReadAllBytes(full));
                var keyTab = new AuthKeyTab(table);
                Cache[full] = (stamp, keyTab);
                return keyTab;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = "Keytab could not be read: " + ex.Message;
            return null;
        }
    }

    private static readonly Dictionary<string, (DateTime Stamp, AuthKeyTab KeyTab)> Cache = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Parses NTLMSSP Type 1/2/3 messages, including target info <c>AV_PAIR</c>s.</summary>
internal static class NtlmTokenParser
{
    private static readonly byte[] Signature = "NTLMSSP\0"u8.ToArray();

    private const ushort MsvAvFlags = 0x0006;
    private const ushort MsvAvTargetName = 0x0009;
    private const ushort MsvAvChannelBindings = 0x000A;
    private const ushort MsvAvNbComputerName = 0x0001;
    private const ushort MsvAvNbDomainName = 0x0002;
    private const ushort MsvAvDnsComputerName = 0x0003;
    private const ushort MsvAvDnsDomainName = 0x0004;
    private const ushort MsvAvDnsTreeName = 0x0005;
    private const ushort MsvAvTimestamp = 0x0007;
    private const ushort MsvAvSingleHost = 0x0008;
    private const ushort MsvAvTargetNameAlt = 0x0009;

    internal static bool HasSignature(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= Signature.Length && bytes[..Signature.Length].SequenceEqual(Signature);

    internal static bool TryParse(ReadOnlySpan<byte> bytes, out NtlmTokenInfo info)
    {
        info = null!;
        if (!HasSignature(bytes) || bytes.Length < 12)
        {
            return false;
        }

        var type = BitConverter.ToUInt32(bytes[8..12]);
        var messageTypeName = type switch
        {
            1 => "Type 1 (Negotiate)",
            2 => "Type 2 (Challenge)",
            3 => "Type 3 (Authenticate)",
            _ => "Type " + type.ToString(CultureInfo.InvariantCulture),
        };

        // The flag word sits at a different offset in each NTLMSSP message type.
        var flagOffset = type switch
        {
            1 => 12,
            2 => 20,
            3 => 60,
            _ => -1,
        };
        var flags = flagOffset >= 0 && bytes.Length >= flagOffset + 4
            ? BitConverter.ToUInt32(bytes.Slice(flagOffset, 4))
            : 0u;
        var flagNames = DescribeFlags(flags);
        string? domain = null;
        string? userName = null;
        string? workstation = null;
        string? challenge = null;
        string? targetName = null;
        var pairs = new List<NtlmAvPair>();

        if (type == 2 && bytes.Length >= 48)
        {
            var targetNameBytes = ReadField(bytes, 12, out _, out _);
            targetName = targetNameBytes is null ? null : Encoding.Unicode.GetString(targetNameBytes);
            challenge = Convert.ToHexString(bytes.Slice(24, 8)).ToLowerInvariant();

            var targetInfo = ReadField(bytes, 40, out _, out _);
            if (targetInfo is not null)
            {
                pairs.AddRange(ParseAvPairs(targetInfo, 0, targetInfo.Length));
            }
        }
        else if (type == 3 && bytes.Length >= 64)
        {
            var lm = ReadField(bytes, 12, out _, out _);
            _ = lm;
            var ntResponse = ReadField(bytes, 20, out _, out _);
            var domainBytes = ReadField(bytes, 28, out _, out _);
            var userBytes = ReadField(bytes, 36, out _, out _);
            var workstationBytes = ReadField(bytes, 44, out _, out _);
            domain = DecodeSecurityString(domainBytes, flags);
            userName = DecodeSecurityString(userBytes, flags);
            workstation = DecodeSecurityString(workstationBytes, flags);
            if (ntResponse is not null)
            {
                pairs.AddRange(ParseNtlmV2Blob(ntResponse));
            }
        }
        else if (type == 1 && bytes.Length >= 32)
        {
            // Type 1 carries OEM (not Unicode) domain and workstation names.
            domain = DecodeSecurityString(ReadField(bytes, 16, out _, out _), flags: 0);
            workstation = DecodeSecurityString(ReadField(bytes, 24, out _, out _), flags: 0);
        }

        var channelBinding = pairs.FirstOrDefault(p => p.Id == MsvAvChannelBindings);
        info = new NtlmTokenInfo
        {
            MessageTypeName = messageTypeName,
            Flags = flags,
            FlagNames = flagNames,
            Domain = NullIfEmpty(domain),
            UserName = NullIfEmpty(userName),
            Workstation = NullIfEmpty(workstation),
            ServerChallenge = challenge,
            TargetName = NullIfEmpty(targetName ?? pairs.FirstOrDefault(p => p.Id == MsvAvTargetName)?.Text),
            TargetInfo = pairs,
            HasChannelBindings = channelBinding is not null,
            ChannelBindingHash = channelBinding?.Text,
        };
        return true;
    }

    private static List<NtlmAvPair> ParseAvPairs(byte[] buffer, int offset, int count)
    {
        var pairs = new List<NtlmAvPair>();
        var index = offset;
        var end = offset + count;
        while (index + 4 <= end)
        {
            var id = BitConverter.ToUInt16(buffer, index);
            var length = BitConverter.ToUInt16(buffer, index + 2);
            index += 4;
            if (id == 0 || index + length > end)
            {
                break;
            }

            pairs.Add(new NtlmAvPair
            {
                Id = id,
                Name = DescribeAvId(id),
                Text = DescribeAvValue(id, buffer.AsSpan(index, length)),
                Length = length,
            });
            index += length;
        }

        return pairs;
    }

    /// <summary>
    ///     Reads the <c>AV_PAIR</c> list out of an NTLMv2 response blob (Type 3), whose tail is the same
    ///     <c>AV_PAIR</c> encoding the server sent. Only the channel-binding pair matters for diagnosis.
    /// </summary>
    private static List<NtlmAvPair> ParseNtlmV2Blob(byte[] ntResponse)
    {
        if (ntResponse.Length < 16 + 28)
        {
            return [];
        }

        var blob = ntResponse.AsSpan(16).ToArray();
        var pairsStart = 28;
        if (blob.Length <= pairsStart)
        {
            return [];
        }

        return ParseAvPairs(blob, pairsStart, blob.Length - pairsStart);
    }

    /// <summary>
    ///     Reads one NTLM security buffer (<c>len</c>, <c>maxlen</c>, <c>offset</c>). Returns a copied array
    ///     rather than a span so the value can be held across the decode.
    /// </summary>
    private static byte[]? ReadField(ReadOnlySpan<byte> bytes, int offset, out ushort length, out ushort maxLength)
    {
        length = 0;
        maxLength = 0;
        if (offset + 8 > bytes.Length)
        {
            return null;
        }

        length = BitConverter.ToUInt16(bytes[offset..]);
        maxLength = BitConverter.ToUInt16(bytes[(offset + 2)..]);
        var start = BitConverter.ToUInt32(bytes[(offset + 4)..]);
        if (length == 0 || start + length > bytes.Length)
        {
            return null;
        }

        return bytes.Slice((int)start, length).ToArray();
    }

    private static string? DecodeSecurityString(byte[]? bytes, uint flags)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        var unicode = (flags & 0x1) != 0;
        return unicode
            ? Encoding.Unicode.GetString(bytes)
            : Encoding.Latin1.GetString(bytes);
    }

    private static string DescribeAvId(ushort id) => id switch
    {
        MsvAvNbComputerName => "MsvAvNbComputerName",
        MsvAvNbDomainName => "MsvAvNbDomainName",
        MsvAvDnsComputerName => "MsvAvDnsComputerName",
        MsvAvDnsDomainName => "MsvAvDnsDomainName",
        MsvAvDnsTreeName => "MsvAvDnsTreeName",
        MsvAvFlags => "MsvAvFlags",
        MsvAvTimestamp => "MsvAvTimestamp",
        MsvAvSingleHost => "MsvAvSingleHost",
        MsvAvTargetNameAlt => "MsvAvTargetName",
        MsvAvChannelBindings => "MsvAvChannelBindings",
        _ => "AV 0x" + id.ToString("X4", CultureInfo.InvariantCulture),
    };

    private static string DescribeAvValue(ushort id, ReadOnlySpan<byte> value) => id switch
    {
        MsvAvChannelBindings => Convert.ToHexString(value).ToLowerInvariant(),
        MsvAvFlags => "0x" + BitConverter.ToUInt32(value.Length >= 4 ? value[..4] : [0, 0, 0, 0]).ToString("X8", CultureInfo.InvariantCulture),
        MsvAvTimestamp => DescribeFileTime(value),
        MsvAvNbComputerName or MsvAvNbDomainName or MsvAvDnsComputerName or MsvAvDnsDomainName or MsvAvDnsTreeName or MsvAvTargetNameAlt =>
            Encoding.Unicode.GetString(value).TrimEnd('\0'),
        _ => Convert.ToHexString(value).ToLowerInvariant(),
    };

    private static string DescribeFileTime(ReadOnlySpan<byte> value)
    {
        ulong fileTime = BitConverter.ToUInt64(value.Length >= 8 ? value[..8] : [0, 0, 0, 0, 0, 0, 0, 0]);
        if (fileTime == 0)
        {
            return "(zero)";
        }

        return DateTimeOffset.FromFileTime((long)fileTime).UtcDateTime
            .ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    private static List<string> DescribeFlags(uint flags)
    {
        var names = new List<string>();
        AddFlag(names, flags, 0x00000001, "NEGOTIATE_UNICODE");
        AddFlag(names, flags, 0x00000002, "NEGOTIATE_OEM");
        AddFlag(names, flags, 0x00000004, "REQUEST_TARGET");
        AddFlag(names, flags, 0x00000010, "NEGOTIATE_SIGN");
        AddFlag(names, flags, 0x00000020, "NEGOTIATE_SEAL");
        AddFlag(names, flags, 0x00000080, "NEGOTIATE_LM_KEY");
        AddFlag(names, flags, 0x00000200, "NEGOTIATE_NTLM");
        AddFlag(names, flags, 0x00001000, "OEM_DOMAIN_SUPPLIED");
        AddFlag(names, flags, 0x00002000, "OEM_WORKSTATION_SUPPLIED");
        AddFlag(names, flags, 0x00008000, "ALWAYS_SIGN");
        AddFlag(names, flags, 0x00010000, "TARGET_TYPE_DOMAIN");
        AddFlag(names, flags, 0x00020000, "TARGET_TYPE_SERVER");
        AddFlag(names, flags, 0x00080000, "NEGOTIATE_EXTENDED_SESSIONSECURITY");
        AddFlag(names, flags, 0x00080000, "NTLM_V2");
        AddFlag(names, flags, 0x00100000, "NEGOTIATE_IDENTIFY");
        AddFlag(names, flags, 0x00400000, "REQUEST_NON_NT_SESSION_KEY");
        AddFlag(names, flags, 0x00800000, "NEGOTIATE_TARGET_INFO");
        AddFlag(names, flags, 0x02000000, "NEGOTIATE_VERSION");
        AddFlag(names, flags, 0x20000000, "NEGOTIATE_128");
        AddFlag(names, flags, 0x40000000, "NEGOTIATE_KEY_EXCH");
        AddFlag(names, flags, 0x80000000, "NEGOTIATE_56");
        return names;
    }

    private static void AddFlag(List<string> names, uint flags, uint mask, string name)
    {
        if ((flags & mask) == mask && !names.Contains(name))
        {
            names.Add(name);
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
