using System;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network.Auth;

/// <summary>
///     RFC 7616 (HTTP Digest Access Authentication) primitives shared by the downstream proxy
///     authenticator and the upstream 407 challenge-response client: parameter parsing, MD5/SHA-256
///     response computation, self-validating nonce generation, and replay tracking.
///     <para>
///         Only <c>qop=auth</c> (and the legacy no-<c>qop</c> form) is supported. <c>auth-int</c> would
///         require the request body before authenticating it, which the proxy cannot do for a streamed
///         tunnel.
///     </para>
/// </summary>
internal static class DigestAuthenticationHelper
{
    internal const string Md5 = "MD5";

    internal const string Sha256 = "SHA-256";

    internal const string QopAuth = "auth";

    /// <summary>Length of the HMAC appended to a generated nonce, in bytes.</summary>
    private const int NonceMacBytes = 16;

    /// <summary>Length of the big-endian issue timestamp prefix of a generated nonce, in bytes.</summary>
    private const int NonceTimestampBytes = 8;

    /// <summary>Random bytes inside a nonce, so two challenges in the same second differ.</summary>
    private const int NonceRandomBytes = 12;

    /// <summary>Upper bound on tracked nonce counts, so a hostile client cannot grow memory without limit.</summary>
    private const int MaxTrackedNonceCounts = 4096;

    /// <summary>
    ///     Process-wide random key for nonce signatures. Regenerating it per process is what makes a
    ///     nonce minted by a previous run (or another proxy instance) invalid instead of replayable.
    /// </summary>
    private static readonly byte[] NonceKey = RandomNumberGenerator.GetBytes(32);

    private static readonly ConcurrentDictionary<NonceCountKey, long> NonceCounts = new();

    /// <summary>
    ///     Default freshness window for a generated nonce. Callers pass their own value when they need a
    ///     different one, so this stays a constant rather than mutable static state.
    /// </summary>
    internal static readonly TimeSpan DefaultNonceLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Parses a <c>Digest …</c> challenge value (already stripped of the scheme token).</summary>
    internal static bool TryParseChallenge(string? parameters, out ProxyDigestChallenge challenge)
    {
        challenge = null!;
        if (string.IsNullOrWhiteSpace(parameters)) return false;
        if (!TryParseParameters(parameters, out var values)) return false;
        if (!values.TryGetValue("nonce", out var nonce) || string.IsNullOrEmpty(nonce)) return false;

        values.TryGetValue("realm", out var realm);
        values.TryGetValue("opaque", out var opaque);
        values.TryGetValue("qop", out var qop);
        values.TryGetValue("algorithm", out var algorithm);
        values.TryGetValue("charset", out var charset);

        challenge = new ProxyDigestChallenge
        {
            Realm = realm ?? string.Empty,
            Nonce = nonce,
            Opaque = string.IsNullOrEmpty(opaque) ? null : opaque,
            Qop = string.IsNullOrEmpty(qop) ? null : qop,
            Algorithm = NormalizeAlgorithm(algorithm),
            Stale = values.TryGetValue("stale", out var stale) &&
                    stale.Equals("true", StringComparison.OrdinalIgnoreCase),
            Charset = string.IsNullOrEmpty(charset) ? null : charset,
            RawParameters = parameters.Trim()
        };

        return true;
    }

    /// <summary>Parses a <c>Digest …</c> authorization value (already stripped of the scheme token).</summary>
    internal static bool TryParseAuthorization(string? parameters, out ProxyDigestAuthorization authorization)
    {
        authorization = null!;
        if (string.IsNullOrWhiteSpace(parameters)) return false;
        if (!TryParseParameters(parameters, out var values)) return false;
        if (!values.TryGetValue("response", out var response) || string.IsNullOrEmpty(response)) return false;

        values.TryGetValue("username", out var userName);
        values.TryGetValue("realm", out var realm);
        values.TryGetValue("nonce", out var nonce);
        values.TryGetValue("uri", out var uri);
        values.TryGetValue("algorithm", out var algorithm);
        values.TryGetValue("qop", out var qop);
        values.TryGetValue("nc", out var nonceCount);
        values.TryGetValue("cnonce", out var clientNonce);
        values.TryGetValue("opaque", out var opaque);
        values.TryGetValue("userhash", out var userHash);

        authorization = new ProxyDigestAuthorization
        {
            UserName = string.IsNullOrEmpty(userName) ? null : userName,
            Realm = string.IsNullOrEmpty(realm) ? null : realm,
            Nonce = string.IsNullOrEmpty(nonce) ? null : nonce,
            Uri = string.IsNullOrEmpty(uri) ? null : uri,
            Response = response,
            Algorithm = string.IsNullOrEmpty(algorithm) ? null : NormalizeAlgorithm(algorithm),
            Qop = string.IsNullOrEmpty(qop) ? null : qop,
            NonceCount = string.IsNullOrEmpty(nonceCount) ? null : nonceCount,
            ClientNonce = string.IsNullOrEmpty(clientNonce) ? null : clientNonce,
            Opaque = string.IsNullOrEmpty(opaque) ? null : opaque,
            UserHash = string.IsNullOrEmpty(userHash) ? null : userHash,
            ParsedCount = TryParseNonceCount(nonceCount)
        };

        return true;
    }

    /// <summary>Parses a hexadecimal nonce count, or reports null when absent or malformed.</summary>
    internal static long? TryParseNonceCount(string? nonceCount)
    {
        if (string.IsNullOrEmpty(nonceCount)) return null;

        return long.TryParse(nonceCount, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    /// <summary>The hash name a header selects, defaulting to MD5 when it names none.</summary>
    internal static string NormalizeAlgorithm(string? algorithm)
    {
        if (string.IsNullOrWhiteSpace(algorithm)) return Md5;

        var trimmed = algorithm.Trim();
        if (trimmed.Equals(Md5, StringComparison.OrdinalIgnoreCase)) return Md5;
        if (trimmed.Equals(Sha256, StringComparison.OrdinalIgnoreCase)) return Sha256;

        // The RFC 7616 -sess variants are not accepted: a session key adds state to track and buys a
        // single-request proxy credential nothing.
        return trimmed.ToUpperInvariant();
    }

    internal static bool IsSupportedAlgorithm(string? algorithm)
    {
        var normalized = NormalizeAlgorithm(algorithm);
        return normalized == Md5 || normalized == Sha256;
    }

    /// <summary>HA1 = H(username:realm:password).</summary>
    internal static string ComputeHa1(string algorithm, string userName, string realm, string password)
    {
        return HashHex(algorithm, string.Concat(userName, ":", realm, ":", password));
    }

    /// <summary>
    ///     Computes the RFC 7616 §3.4.1 response value. <paramref name="ha1" /> wins over
    ///     <paramref name="password" /> when supplied, so a store that only holds HA1 never needs the
    ///     plaintext password.
    /// </summary>
    internal static string ComputeResponse(string algorithm, string userName, string realm, string method,
        string uri, string nonce, string? clientNonce, string? qop, string? nonceCount, string password,
        string? ha1 = null)
    {
        var a1 = ha1 ?? ComputeHa1(algorithm, userName, realm, password);
        var a2 = HashHex(algorithm, string.Concat(method.ToUpperInvariant(), ":", uri));

        if (string.IsNullOrEmpty(qop))
            return HashHex(algorithm, string.Concat(a1, ":", nonce, ":", a2));

        return HashHex(algorithm,
            string.Concat(a1, ":", nonce, ":", nonceCount, ":", clientNonce, ":", qop, ":", a2));
    }

    /// <summary>Builds the <c>Digest …</c> value a client answers a challenge with.</summary>
    /// <param name="algorithm">Hash algorithm the peer advertised.</param>
    /// <param name="userName">User to authenticate as.</param>
    /// <param name="realm">Realm the peer advertised.</param>
    /// <param name="method">Request method the digest covers.</param>
    /// <param name="uri">Request target the digest covers.</param>
    /// <param name="nonce">Server nonce from the challenge.</param>
    /// <param name="opaque">Opaque value to echo, if the peer sent one.</param>
    /// <param name="nonceCount">Nonce count for this leg (ignored by the legacy no-qop form).</param>
    /// <param name="password">Plaintext password (ignored when <paramref name="ha1" /> is set).</param>
    /// <param name="ha1">Precomputed HA1, when the caller must not hold the password.</param>
    /// <param name="clientNonce">Client nonce to use; a random one is generated when null.</param>
    /// <param name="useQop">
    ///     True for <c>qop=auth</c> (RFC 7616), false for the legacy RFC 2069 form. The value must match
    ///     what <see cref="ComputeResponse" /> hashed: a peer recomputes the response from the parameters
    ///     actually echoed, so emitting <c>qop</c>/<c>nc</c>/<c>cnonce</c> for a no-qop hash (or omitting
    ///     them for a qop hash) can never verify.
    /// </param>
    internal static string BuildAuthorization(string algorithm, string userName, string realm, string method,
        string uri, string nonce, string? opaque, long nonceCount, string password, string? ha1 = null,
        string? clientNonce = null, bool useQop = true)
    {
        var cn = clientNonce ?? GenerateClientNonce();
        var nc = nonceCount.ToString("x8", CultureInfo.InvariantCulture);
        var response = useQop
            ? ComputeResponse(algorithm, userName, realm, method, uri, nonce, cn, QopAuth, nc, password, ha1)
            : ComputeResponse(algorithm, userName, realm, method, uri, nonce, null, null, null, password, ha1);

        var builder = new StringBuilder(220);
        builder.Append("username=\"").Append(Escape(userName)).Append("\", ");
        builder.Append("realm=\"").Append(Escape(realm)).Append("\", ");
        builder.Append("nonce=\"").Append(nonce).Append("\", ");
        builder.Append("uri=\"").Append(Escape(uri)).Append("\", ");
        builder.Append("algorithm=").Append(algorithm).Append(", ");
        builder.Append("response=\"").Append(response).Append('"');

        if (useQop)
        {
            builder.Append(", qop=").Append(QopAuth).Append(", ");
            builder.Append("nc=").Append(nc).Append(", ");
            builder.Append("cnonce=\"").Append(cn).Append('"');
        }

        if (!string.IsNullOrEmpty(opaque)) builder.Append(", opaque=\"").Append(Escape(opaque)).Append('"');

        return builder.ToString();
    }

    /// <summary>
    ///     Builds the parameters for a <c>Proxy-Authenticate</c> Digest challenge. The caller writes the
    ///     leading <c>Digest</c> scheme token, so the result is exactly what
    ///     <see cref="TryParseChallenge" /> accepts.
    /// </summary>
    internal static string BuildChallenge(string realm, string nonce, string algorithm, string? opaque,
        bool stale)
    {
        var builder = new StringBuilder(160);
        builder.Append("realm=\"").Append(Escape(realm)).Append("\", ");
        builder.Append("qop=\"").Append(QopAuth).Append("\", ");
        builder.Append("algorithm=").Append(algorithm).Append(", ");
        builder.Append("nonce=\"").Append(nonce).Append('"');

        if (!string.IsNullOrEmpty(opaque)) builder.Append(", opaque=\"").Append(Escape(opaque)).Append('"');

        if (stale) builder.Append(", stale=true");

        return builder.ToString();
    }

    internal static string GenerateClientNonce()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
    }

    /// <summary>
    ///     Creates a self-validating nonce: an issue timestamp plus random bytes, signed with a
    ///     process-local HMAC key.
    ///     <para>
    ///         The random part matters for correctness, not just hygiene: two challenges issued within the
    ///         same second must not share a nonce, or the replay guard (which tracks the highest
    ///         <c>nc</c> per nonce) would refuse a legitimate client that simply re-challenged quickly.
    ///     </para>
    /// </summary>
    internal static string CreateNonce(DateTimeOffset issuedAt)
    {
        var payload = new byte[NonceTimestampBytes + NonceRandomBytes];
        var seconds = issuedAt.ToUnixTimeSeconds();
        for (var i = NonceTimestampBytes - 1; i >= 0; i--)
        {
            payload[i] = (byte)(seconds & 0xFF);
            seconds >>= 8;
        }

        RandomNumberGenerator.Fill(payload.AsSpan(NonceTimestampBytes));

        var mac = HMACSHA256.HashData(NonceKey, payload);
        var nonce = new byte[payload.Length + NonceMacBytes];
        Buffer.BlockCopy(payload, 0, nonce, 0, payload.Length);
        Buffer.BlockCopy(mac, 0, nonce, payload.Length, NonceMacBytes);
        return Base64Url.EncodeToString(nonce);
    }

    /// <summary>
    ///     Verifies a nonce's signature. A valid signature with an expired timestamp returns
    ///     <see langword="true" /> with <paramref name="expired" /> set, so the caller can re-challenge
    ///     with <c>stale=true</c> rather than failing the client.
    /// </summary>
    /// <param name="nonce">The nonce the client echoed.</param>
    /// <param name="now">Current instant to measure age against.</param>
    /// <param name="issuedAt">Decoded issue time when the signature verifies.</param>
    /// <param name="expired">True when the signature is genuine but older than the lifetime.</param>
    /// <param name="lifetime">Lifetime to apply; null uses <see cref="DefaultNonceLifetime" />.</param>
    internal static bool TryValidateNonce(string? nonce, DateTimeOffset now, out DateTimeOffset issuedAt,
        out bool expired, TimeSpan? lifetime = null)
    {
        issuedAt = default;
        expired = false;
        if (string.IsNullOrEmpty(nonce)) return false;

        byte[] decoded;
        try
        {
            decoded = Base64Url.DecodeFromChars(nonce);
        }
        catch (FormatException)
        {
            return false;
        }

        const int payloadLength = NonceTimestampBytes + NonceRandomBytes;
        if (decoded.Length != payloadLength + NonceMacBytes) return false;

        var payload = decoded.AsSpan(0, payloadLength);
        var expected = HMACSHA256.HashData(NonceKey, payload);

        if (!CryptographicOperations.FixedTimeEquals(decoded.AsSpan(payloadLength, NonceMacBytes),
                expected.AsSpan(0, NonceMacBytes)))
            return false;

        long seconds = 0;
        for (var i = 0; i < NonceTimestampBytes; i++) seconds = (seconds << 8) | payload[i];

        issuedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        expired = now - issuedAt > (lifetime ?? DefaultNonceLifetime);
        return true;
    }

    /// <summary>
    ///     Records the highest <c>nc</c> seen for one (nonce, user) pair and reports whether this value
    ///     advances it. A non-advancing value is a replayed or reordered request.
    /// </summary>
    internal static bool TryAcceptNonceCount(string nonce, string userName, long nonceCount)
    {
        if (NonceCounts.Count > MaxTrackedNonceCounts) PruneNonceCounts();

        var key = new NonceCountKey(nonce, userName);
        while (true)
        {
            if (!NonceCounts.TryGetValue(key, out var current))
            {
                if (NonceCounts.TryAdd(key, nonceCount)) return true;
                continue;
            }

            if (nonceCount <= current) return false;
            if (NonceCounts.TryUpdate(key, nonceCount, current)) return true;
        }
    }

    internal static void ResetNonceCounts()
    {
        NonceCounts.Clear();
    }

    internal static int TrackedNonceCountEntries => NonceCounts.Count;

    private static void PruneNonceCounts()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in NonceCounts)
        {
            // A genuine but expired nonce still validates (that is how a stale challenge is detected),
            // so pruning has to key off the expired flag: keying off validation success removed nothing
            // and let the map grow without bound.
            if (!TryValidateNonce(entry.Key.Nonce, now, out _, out var expired) || expired)
                NonceCounts.TryRemove(entry.Key, out _);
        }
    }

    internal static string HashHex(string algorithm, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);

        if (NormalizeAlgorithm(algorithm) == Sha256)
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        // RFC 2617 Digest with algorithm=MD5 is a fixed on-the-wire contract: a peer that answers an MD5
        // challenge hashes with MD5, so anything else here would reject every such credential. SHA-256
        // (RFC 7616) is used whenever the challenge names it, and a Digest handshake never stores a
        // password, so this is protocol interop rather than a credential hash.
#pragma warning disable S4790 // RFC 2617 Digest MD5 interop; the SHA-256 path above is preferred.
        return Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
#pragma warning restore S4790
    }

    internal static bool FixedTimeEquals(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;

        var a = Encoding.UTF8.GetBytes(left.ToLowerInvariant());
        var b = Encoding.UTF8.GetBytes(right.ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    internal static bool QopIsSupported(string? qop)
    {
        return string.IsNullOrEmpty(qop) || qop.Equals(QopAuth, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Parses an RFC 7235 <c>auth-param</c> list: comma separated <c>name=value</c> pairs where the
    ///     value is a quoted string or a token. Malformed input fails the whole parse instead of
    ///     silently dropping a parameter the response hash depends on.
    /// </summary>
    internal static bool TryParseParameters(string text, out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && (text[index] == ',' || char.IsWhiteSpace(text[index]))) index++;
            if (index >= text.Length) break;

            var nameStart = index;
            while (index < text.Length && text[index] != '=' && text[index] != ',') index++;
            if (index >= text.Length || text[index] != '=') return false;

            var name = text[nameStart..index].Trim();
            index++; // '='

            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;

            string value;
            if (index < text.Length && text[index] == '"')
            {
                index++;
                var builder = new StringBuilder();
                var closed = false;
                while (index < text.Length)
                {
                    var c = text[index];
                    if (c == '\\' && index + 1 < text.Length)
                    {
                        builder.Append(text[index + 1]);
                        index += 2;
                        continue;
                    }

                    if (c == '"')
                    {
                        index++;
                        closed = true;
                        break;
                    }

                    builder.Append(c);
                    index++;
                }

                if (!closed) return false;
                value = builder.ToString();
            }
            else
            {
                var valueStart = index;
                while (index < text.Length && text[index] != ',') index++;
                value = text[valueStart..index].Trim();
            }

            if (name.Length == 0) return false;
            values[name] = value;
        }

        return values.Count > 0;
    }

    private static string Escape(string value)
    {
        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private readonly record struct NonceCountKey(string Nonce, string UserName);
}
