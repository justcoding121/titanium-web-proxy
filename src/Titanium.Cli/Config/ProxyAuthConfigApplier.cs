using System.Security.Cryptography;
using System.Text;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Web.Proxy.Models;

namespace Titanium.Cli.Config;

/// <summary>
///     Maps the <c>server.proxyAuth</c> section onto the downstream <c>Proxy-Authorization</c> callbacks of a
///     live <see cref="ProxyServer" />: Basic, RFC 7616 Digest, Bearer, and the built-in
///     Negotiate/NTLM/Kerberos acceptor.
///     <para>
///         Credentials come from inline lists or files. Files are read once here, at startup, so a rotated
///         secret takes effect on the next reload rather than on every request.
///     </para>
/// </summary>
internal static class ProxyAuthConfigApplier
{
    /// <summary>
    ///     Applies the section. A null section leaves every callback untouched, so a reload that omits
    ///     <c>proxyAuth</c> does not silently disable authentication configured by the host.
    /// </summary>
    internal static IReadOnlyList<string> Apply(ProxyServer proxy, ProxyAuthConfig? auth,
        Func<string, string?>? readFile = null)
    {
        if (auth is null) return [];

        readFile ??= path => File.Exists(path) ? File.ReadAllText(path) : null;

        var errors = new List<string>();

        // Realm first: a Digest HA1 is bound to the realm, so it must be the configured one.
        if (!string.IsNullOrWhiteSpace(auth.Realm)) proxy.ProxyAuthenticationRealm = auth.Realm;

        var basicUsers = LoadUsers("basicUsers", auth.BasicUsers, auth.UsersFile, readFile, errors);

        if (basicUsers.Count > 0)
        {
            // Case-sensitive: proxy credentials are opaque tokens, not Windows account names.
            var table = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (user, password) in basicUsers) table[user] = password;

            proxy.ProxyBasicAuthenticateFunc = (_, userName, password) =>
                Task.FromResult(table.TryGetValue(userName, out var expected) &&
                                 FixedTimeEquals(expected, password));
        }

        ApplyDigest(proxy, auth.Digest, readFile, errors);

        var bearerTokens = LoadSecrets(auth.BearerTokens, auth.BearerTokensFile, readFile, errors);
        if (bearerTokens.Count > 0)
        {
            var set = new HashSet<string>(bearerTokens, StringComparer.Ordinal);
            proxy.ProxyBearerAuthenticateFunc = (_, token) => Task.FromResult(set.Contains(token));
        }

        if (auth.Negotiate)
        {
            if (!string.IsNullOrWhiteSpace(auth.NegotiatePackage))
                proxy.ProxyNegotiateAuthentication.Package = auth.NegotiatePackage;

            // Any identity that completes the platform handshake is allowed. A host that needs a
            // per-identity policy replaces this callback after Apply.
            proxy.ProxyNegotiateAuthenticateFunc = (_, _) => Task.FromResult(true);
        }

        return errors;
    }

    private static void ApplyDigest(ProxyServer proxy, DigestAuthConfig? digest,
        Func<string, string?> readFile, List<string> errors)
    {
        if (digest is null) return;

        var algorithm = string.IsNullOrWhiteSpace(digest.Algorithm) ? "MD5" : digest.Algorithm!;
        var realm = proxy.ProxyAuthenticationRealm;

        // HA1 entries are preferred: they verify a Digest response without the proxy ever holding a
        // plaintext password, which is the only safe option for a committed config.
        var ha1Entries = LoadUsers("digest.ha1", digest.Ha1, digest.Ha1File, readFile, errors);
        var plainEntries = LoadUsers("digest.users", digest.Users, digest.UsersFile, readFile, errors);

        var ha1 = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (user, hash) in ha1Entries) ha1[user] = hash;

        foreach (var (user, password) in plainEntries)
            ha1[user] = DigestHa1(algorithm, user, realm, password);

        if (ha1.Count == 0 && digest.Users is null && digest.Ha1 is null &&
            digest.UsersFile is null && digest.Ha1File is null)
        {
            // A digest section with no credential source would only ever reject; leave the challenge
            // off instead of advertising a scheme nothing can satisfy.
            return;
        }

        proxy.ProxyDigestAuthentication.Algorithm = algorithm;
        if (digest.NonceLifetimeMinutes is int minutes && minutes > 0)
            proxy.ProxyDigestAuthentication.NonceLifetime = TimeSpan.FromMinutes(minutes);

        proxy.ProxyDigestAuthenticateFunc = (_, userName, _) =>
        {
            if (!ha1.TryGetValue(userName, out var value)) return Task.FromResult<ProxyDigestCredentials?>(null);

            return Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials
            {
                Ha1 = value,
                Algorithm = algorithm
            });
        };
    }

    private static string DigestHa1(string algorithm, string userName, string realm, string password)
    {
        var material = Encoding.UTF8.GetBytes($"{userName}:{realm}:{password}");

        // RFC 2617 Digest HA1 is MD5 unless the challenge names SHA-256 (RFC 7616), so the algorithm here
        // is the peer's choice, not a local policy. This value is a Digest response intermediate, not a
        // stored credential: only the HA1 digest is kept, never the password.
#pragma warning disable S4790 // RFC 2617 Digest MD5 interop; the SHA-256 path is preferred when selected.
        var hash = string.Equals(algorithm, "SHA-256", StringComparison.OrdinalIgnoreCase)
            ? SHA256.HashData(material)
            : MD5.HashData(material);
#pragma warning restore S4790

        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Loads <c>user:secret</c> pairs from the inline list plus an optional file.</summary>
    private static List<(string User, string Secret)> LoadUsers(string key, IList<string>? inline,
        string? file, Func<string, string?> readFile, List<string> errors)
    {
        var entries = new List<string>();
        if (inline is { Count: > 0 }) entries.AddRange(inline);

        if (!string.IsNullOrWhiteSpace(file))
        {
            var text = TryRead(key, file!, readFile, errors);
            if (text != null) entries.AddRange(SplitLines(text));
        }

        var result = new List<(string, string)>(entries.Count);
        foreach (var entry in entries)
        {
            var separator = entry.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0 || separator == entry.Length - 1)
            {
                // Name the key, never the value: the malformed entry may still contain a secret.
                errors.Add($"proxyAuth.{key}: each entry must be 'name:secret'.");
                continue;
            }

            result.Add((entry[..separator], entry[(separator + 1)..]));
        }

        return result;
    }

    private static List<string> LoadSecrets(IList<string>? inline, string? file,
        Func<string, string?> readFile, List<string> errors)
    {
        var entries = new List<string>();
        if (inline is { Count: > 0 }) entries.AddRange(inline);

        if (!string.IsNullOrWhiteSpace(file))
        {
            var text = TryRead("bearerTokens", file!, readFile, errors);
            if (text != null) entries.AddRange(SplitLines(text));
        }

        return entries;
    }

    private static string? TryRead(string key, string path, Func<string, string?> readFile, List<string> errors)
    {
        var text = readFile(path);
        if (text is null)
        {
            // The path is safe to name; the contents are not.
            errors.Add($"proxyAuth.{key}: could not read '{path}'.");
        }

        return text;
    }

    private static IEnumerable<string> SplitLines(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim().TrimEnd('\r');
            if (trimmed.Length > 0 && !trimmed.StartsWith('#')) yield return trimmed;
        }
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
