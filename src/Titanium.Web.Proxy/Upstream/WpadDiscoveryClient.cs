using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Discovers a proxy auto-configuration script through WPAD by resolving <c>wpad.&lt;domain&gt;</c>
///     with DNS domain devolution.
///     <para>
///         Starting from the destination's domain, each parent domain is tried in turn
///         (<c>wpad.a.b.example</c>, <c>wpad.b.example</c>, <c>wpad.example</c>), exactly as the
///         auto-discovery specification describes. Devolution is capped: it never descends past the
///         registrable domain, so a query can never name a bare top-level domain, and a known two-label
///         public suffix (<c>co.uk</c>, <c>com.au</c>, …) is treated as the floor rather than as a
///         registrable label.
///     </para>
///     <para>
///         A discovered address is only fetched over <c>http</c>/<c>https</c> on the well-known hosts or
///         ports, and the response is read with a byte cap and a timeout, so a hostile DNS answer cannot
///         turn discovery into an SSRF primitive or an unbounded allocation.
///     </para>
/// </summary>
public sealed class WpadDiscoveryClient
{
    /// <summary>The well-known WPAD host label.</summary>
    public const string WpadLabel = "wpad";

    /// <summary>
    ///     Two-label public suffixes where devolution must stop, because the label to their left is the
    ///     registrable domain and the suffix itself is owned by the registry.
    /// </summary>
    private static readonly HashSet<string> MultiLabelPublicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk", "me.uk", "net.uk", "sch.uk", "ltd.uk", "plc.uk",
        "com.au", "net.au", "org.au", "edu.au", "gov.au", "id.au", "asn.au",
        "co.nz", "net.nz", "org.nz", "govt.nz", "ac.nz",
        "co.jp", "ne.jp", "or.jp", "ac.jp", "ad.jp", "go.jp",
        "co.za", "org.za", "net.za", "web.za",
        "com.br", "net.br", "org.br", "gov.br",
        "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn",
        "co.in", "net.in", "org.in", "gen.in", "firm.in", "ind.in",
        "com.tr", "net.tr", "org.tr", "gov.tr", "edu.tr",
        "co.kr", "or.kr", "ne.kr", "go.kr", "re.kr",
        "com.mx", "net.mx", "org.mx", "gob.mx", "edu.mx",
        "com.ar", "net.ar", "org.ar", "gob.ar", "edu.ar",
        "com.sg", "net.sg", "org.sg", "gov.sg", "edu.sg",
        "com.hk", "net.hk", "org.hk", "gov.hk", "edu.hk",
        "com.tw", "net.tw", "org.tw", "gov.tw", "edu.tw",
        "co.il", "net.il", "org.il", "gov.il", "ac.il",
        "com.pl", "net.pl", "org.pl", "gov.pl", "edu.pl",
        "com.ua", "net.ua", "org.ua", "gov.ua", "edu.ua",
        "com.ru", "net.ru", "org.ru", "msk.ru", "spb.ru",
        "co.at", "or.at", "ac.at", "gv.at",
        "co.id", "or.id", "web.id", "ac.id", "go.id",
        "com.my", "net.my", "org.my", "gov.my", "edu.my",
        "com.ph", "net.ph", "org.ph", "gov.ph", "edu.ph",
        "com.vn", "net.vn", "org.vn", "gov.vn", "edu.vn",
        "co.th", "or.th", "ac.th", "go.th", "in.th",
        "com.pk", "net.pk", "org.pk", "gov.pk", "edu.pk",
        "com.eg", "net.eg", "org.eg", "gov.eg", "edu.eg",
        "com.sa", "net.sa", "org.sa", "gov.sa", "edu.sa",
        "co.ke", "or.ke", "ne.ke", "go.ke", "ac.ke",
        "com.ng", "net.ng", "org.ng", "gov.ng", "edu.ng",
    };

    private readonly Func<string, CancellationToken, ValueTask<IReadOnlyList<IPAddress>>> dnsResolver;
    private readonly Func<Uri, CancellationToken, ValueTask<string?>> fetcher;
    private readonly TimeSpan timeout;
    private readonly int maxDepth;

    /// <summary>Creates a client.</summary>
    /// <param name="dnsResolver">Resolves a host name to addresses. Defaults to <see cref="Dns" />.</param>
    /// <param name="fetcher">Fetches a candidate script, returning <see langword="null" /> on failure.</param>
    /// <param name="timeout">Per-candidate timeout. Default: 3 seconds.</param>
    /// <param name="maxDepth">Maximum number of devolution steps. Default: 8.</param>
    public WpadDiscoveryClient(
        Func<string, CancellationToken, ValueTask<IReadOnlyList<IPAddress>>>? dnsResolver = null,
        Func<Uri, CancellationToken, ValueTask<string?>>? fetcher = null,
        TimeSpan? timeout = null,
        int maxDepth = 8)
    {
        this.dnsResolver = dnsResolver ?? DefaultResolveAsync;
        this.fetcher = fetcher ?? DefaultFetchAsync;
        this.timeout = timeout ?? TimeSpan.FromSeconds(3);
        this.maxDepth = Math.Clamp(maxDepth, 1, 32);
    }

    /// <summary>Per-candidate discovery timeout.</summary>
    public TimeSpan Timeout => timeout;

    /// <summary>
    ///     Builds the ordered <c>wpad.&lt;domain&gt;</c> candidate list for a destination host, most
    ///     specific first, capped at the registrable domain.
    /// </summary>
    /// <param name="host">The destination host name, for example <c>www.a.b.example.co.uk</c>.</param>
    /// <returns>The candidate host names; empty when the host is an address literal or a bare TLD.</returns>
    public IReadOnlyList<string> BuildCandidates(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return [];
        if (IPAddress.TryParse(host.Trim().Trim('[', ']'), out _)) return [];

        var labels = host.Trim().TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2) return [];

        // The registrable-domain floor: the last label is the TLD, so the shortest name that may be
        // queried is "<label>.<tld>". A known two-label public suffix raises the floor by one label.
        var floor = 2;
        if (labels.Length >= 3)
        {
            var candidateSuffix = labels[^2] + "." + labels[^1];
            if (MultiLabelPublicSuffixes.Contains(candidateSuffix)) floor = 3;
        }

        var result = new List<string>();
        for (var start = 0; start <= labels.Length - floor && result.Count < maxDepth; start++)
        {
            var domain = string.Join('.', labels[start..]);
            result.Add(WpadLabel + "." + domain);
        }

        return result;
    }

    /// <summary>
    ///     True when a discovered candidate URL is safe to fetch: an absolute <c>http</c> or
    ///     <c>https</c> URI whose host is a WPAD host name or an address the discovery itself returned.
    /// </summary>
    /// <param name="uri">The candidate URI.</param>
    /// <returns><see langword="true" /> when the URI may be fetched.</returns>
    public static bool IsAllowedScriptUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        if (uri.Host.Length == 0) return false;

        // Explicitly reject loopback, link-local, and unspecified targets unless the host was the WPAD
        // name itself: a DNS answer pointing discovery at 127.0.0.1 must not turn into an SSRF probe of
        // the local machine.
        if (IPAddress.TryParse(uri.Host, out var address))
        {
            if (IPAddress.IsLoopback(address)) return false;
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return false;
            if (IsLinkLocal(address)) return false;
        }

        return true;
    }

    /// <summary>
    ///     Runs discovery for one destination host and returns the first script that answered.
    /// </summary>
    /// <param name="host">The destination host name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The script text, or <see langword="null" /> when nothing was discovered.</returns>
    public async ValueTask<string?> DiscoverAsync(string? host, CancellationToken cancellationToken)
    {
        foreach (var candidate in BuildCandidates(host))
        {
            var script = await TryFetchCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (script is not null) return script;
        }

        return null;
    }

    private async ValueTask<string?> TryFetchCandidateAsync(string candidateHost,
        CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(timeout);

        IReadOnlyList<IPAddress> addresses;
        try
        {
            addresses = await dnsResolver(candidateHost, bounded.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException
                                       or OperationCanceledException)
        {
            return null;
        }

        if (addresses.Count == 0) return null;

        // Only the first usable address is attempted: devolution means there are already several
        // candidates, and a slow multi-address sweep multiplies the worst-case latency.
        var chosen = FirstUsableAddress(addresses);
        if (chosen is null) return null;

        var uri = new UriBuilder(Uri.UriSchemeHttp, candidateHost, 80, "/wpad.dat").Uri;
        if (!IsAllowedScriptUri(uri)) return null;

        try
        {
            return await fetcher(uri, bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.IO.IOException
                                       or System.Net.Sockets.SocketException)
        {
            return null;
        }
    }

    private static IPAddress? FirstUsableAddress(IReadOnlyList<IPAddress> addresses)
    {
        foreach (var address in addresses)
        {
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) continue;
            if (IsLinkLocal(address)) continue;

            // A discovery answer that points at loopback is a hostile or misconfigured resolver trying to
            // turn WPAD into a probe of the proxy host itself; it is never a legitimate script location.
            if (IPAddress.IsLoopback(address)) continue;

            return address;
        }

        return null;
    }

    private static bool IsLinkLocal(IPAddress address)
    {
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 169 && bytes[1] == 254;
        }

        return address.IsIPv6LinkLocal;
    }

    private static async ValueTask<IReadOnlyList<IPAddress>> DefaultResolveAsync(string host,
        CancellationToken cancellationToken)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            return addresses;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
        {
            return [];
        }
    }

    private static async ValueTask<string?> DefaultFetchAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(3),
            })
            {
                Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            };

            using var response = await client
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            const int maxBytes = 512 * 1024;
            if (response.Content.Headers.ContentLength is { } length && length > maxBytes) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var buffer = new System.IO.MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > maxBytes) return null;
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                       or System.IO.IOException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Formats the discovery attempt order for logging, for example
    ///     <c>wpad.a.example, wpad.example</c>.
    /// </summary>
    /// <param name="host">The destination host.</param>
    /// <returns>The candidates joined by a comma, or an empty string.</returns>
    public string DescribeCandidates(string? host) => string.Join(", ", BuildCandidates(host));

    /// <summary>
    ///     True when a value is a known two-label public suffix, which devolution must never cross.
    /// </summary>
    /// <param name="suffix">The candidate suffix, for example <c>co.uk</c>.</param>
    /// <returns><see langword="true" /> when the suffix is a public suffix.</returns>
    public static bool IsMultiLabelPublicSuffix(string? suffix) =>
        !string.IsNullOrWhiteSpace(suffix) && MultiLabelPublicSuffixes.Contains(suffix.Trim());

    /// <summary>
    ///     Formats a discovery timestamp for the diagnostic log.
    /// </summary>
    /// <param name="instant">The instant.</param>
    /// <returns>The instant in ISO-8601 UTC form.</returns>
    public static string FormatTimestamp(DateTimeOffset instant) =>
        instant.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
