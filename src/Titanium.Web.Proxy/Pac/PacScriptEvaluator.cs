using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Pac.Scripting;

namespace Titanium.Web.Proxy.Pac;

/// <summary>
///     Sandboxed evaluator for proxy auto-configuration scripts.
///     <para>
///         A script is untrusted third-party text that decides where every connection goes, so this
///         evaluator never hands it the runtime: no <c>eval</c>, no function expressions, no
///         reflection, no file system, and no socket. Name resolution and local-address enumeration go
///         through <see cref="IPacHostEnvironment" />. Every evaluation is bounded by
///         <see cref="PacScriptLimits" /> in steps, call depth, and source size.
///     </para>
///     <para>
///         The supported language subset is the one real proxy auto-configuration scripts use:
///         <c>var</c>/<c>let</c>/<c>const</c>, <c>function</c> declarations, <c>if</c>/<c>else</c>,
///         <c>while</c>, <c>for</c>, <c>return</c>, <c>break</c>/<c>continue</c>, arithmetic and
///         comparison operators, string concatenation, ternary expressions, array literals, and
///         <c>new Date(...)</c>. Every standard and IPv6 PAC helper is provided.
///     </para>
/// </summary>
public sealed class PacScriptEvaluator
{
    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 3,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private readonly string source;
    private readonly string entryPoint;
    private readonly IPacHostEnvironment environment;
    private readonly PacScriptLimits limits;
    private readonly TimeProvider timeProvider;

    /// <summary>Creates an evaluator over one script.</summary>
    /// <param name="source">The script text.</param>
    /// <param name="entryPoint">The function to call. Defaults to <c>FindProxyForURL</c>.</param>
    /// <param name="environment">The sandboxed network view. Defaults to the platform resolver.</param>
    /// <param name="limits">The evaluation budget. Defaults to <see cref="PacScriptLimits.Default" />.</param>
    /// <param name="timeProvider">Clock used by <c>new Date()</c> and the range helpers.</param>
    public PacScriptEvaluator(
        string source,
        string entryPoint = PacEntryPoints.Default,
        IPacHostEnvironment? environment = null,
        PacScriptLimits? limits = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPoint);

        this.source = source;
        this.entryPoint = entryPoint;
        this.environment = environment ?? SystemPacHostEnvironment.Shared;
        this.limits = (limits ?? PacScriptLimits.Default).Validate();
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The function this evaluator calls, normally <c>FindProxyForURL</c>.</summary>
    public string EntryPoint => entryPoint;

    /// <summary>
    ///     Downloads a script from <paramref name="scriptUri" /> and returns an evaluator over it.
    /// </summary>
    /// <param name="scriptUri">An absolute <c>http</c>, <c>https</c>, or <c>file</c> URI.</param>
    /// <param name="timeout">Total time allowed for the download.</param>
    /// <param name="entryPoint">The function to call.</param>
    /// <param name="environment">The sandboxed network view.</param>
    /// <param name="limits">The evaluation budget.</param>
    /// <param name="timeProvider">Clock used by the script helpers.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A ready evaluator.</returns>
    /// <exception cref="PacScriptException">The URI is unusable or the download failed or exceeded the limit.</exception>
    public static async Task<PacScriptEvaluator> LoadAsync(
        Uri scriptUri,
        TimeSpan? timeout = null,
        string entryPoint = PacEntryPoints.Default,
        IPacHostEnvironment? environment = null,
        PacScriptLimits? limits = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scriptUri);
        var effectiveLimits = (limits ?? PacScriptLimits.Default).Validate();

        if (!scriptUri.IsAbsoluteUri)
            throw new PacScriptException($"Proxy auto-configuration script URI '{scriptUri}' is not absolute.");

        var source = scriptUri.Scheme switch
        {
            "file" => await ReadLocalFileAsync(scriptUri, cancellationToken).ConfigureAwait(false),
            "http" or "https" => await DownloadAsync(scriptUri, timeout ?? TimeSpan.FromSeconds(20),
                effectiveLimits.MaxScriptLength, cancellationToken).ConfigureAwait(false),
            _ => throw new PacScriptException(
                $"Proxy auto-configuration script URI scheme '{scriptUri.Scheme}' is not supported " +
                "(use http, https, or file)."),
        };

        return new PacScriptEvaluator(source, entryPoint, environment, effectiveLimits, timeProvider);
    }

    /// <summary>
    ///     Evaluates the script for one destination and returns the ordered directive list.
    /// </summary>
    /// <param name="destination">The destination URL.</param>
    /// <returns>The ordered directives; a single <c>DIRECT</c> when the script has no usable answer.</returns>
    /// <exception cref="PacScriptException">The script is invalid, over budget, or has no entry point.</exception>
    public IReadOnlyList<PacDirective> Evaluate(Uri destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        var result = PacInterpreter.Evaluate(
            source,
            entryPoint,
            destination,
            destination.Host,
            environment,
            limits,
            timeProvider.GetUtcNow());

        // A script whose entry point returns nothing has no opinion about this destination, which is the
        // same as DIRECT.
        if (string.IsNullOrWhiteSpace(result)) return [PacDirective.Direct];

        return PacDirective.ParseList(result);
    }

    /// <summary>
    ///     Evaluates the script for one destination and returns an ordered failover plan.
    /// </summary>
    /// <param name="destination">The destination URL.</param>
    /// <returns>The plan, always ending with an attempt to connect directly.</returns>
    public PacFailoverPlan EvaluatePlan(Uri destination)
    {
        var directives = Evaluate(destination);
        var candidates = new List<Upstream.SystemProxyCandidate>(directives.Count);
        foreach (var directive in directives) candidates.Add(directive.ToCandidate());
        return new PacFailoverPlan(candidates);
    }

    /// <summary>
    ///     Evaluates the script and returns the raw <c>FindProxyForURL</c> text, for diagnostics.
    /// </summary>
    /// <param name="destination">The destination URL.</param>
    /// <returns>The raw directive string, or <see langword="null" /> when the function returns nothing.</returns>
    public string? EvaluateRaw(Uri destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        return PacInterpreter.Evaluate(
            source,
            entryPoint,
            destination,
            destination.Host,
            environment,
            limits,
            timeProvider.GetUtcNow());
    }

    private static async Task<string> ReadLocalFileAsync(Uri scriptUri, CancellationToken cancellationToken)
    {
        var path = scriptUri.LocalPath;
        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            throw new PacScriptException(
                $"Could not read proxy auto-configuration script '{path}': {ex.Message}", ex);
        }
    }

    private static async Task<string> DownloadAsync(
        Uri scriptUri, TimeSpan timeout, int maxLength, CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(timeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, scriptUri);
            using var response = await SharedHttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                throw new PacScriptException(
                    $"Proxy auto-configuration script '{scriptUri}' answered {(int)response.StatusCode} " +
                    $"{response.ReasonPhrase}.");

            var declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength is { } length && length > maxLength)
                throw new PacScriptException(
                    $"Proxy auto-configuration script '{scriptUri}' declares {length} bytes, " +
                    $"over the {maxLength}-byte limit.");

            await using var stream = await response.Content.ReadAsStreamAsync(bounded.Token)
                .ConfigureAwait(false);

            // Read bounded: a server that lies about Content-Length must not be able to make the proxy
            // buffer an unbounded body before the size check happens.
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, bounded.Token).ConfigureAwait(false);
                if (read == 0) break;

                if (buffer.Length + read > maxLength)
                    throw new PacScriptException(
                        $"Proxy auto-configuration script '{scriptUri}' exceeds the {maxLength}-byte limit.");

                await buffer.WriteAsync(chunk.AsMemory(0, read), bounded.Token).ConfigureAwait(false);
            }

            return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PacScriptException(
                $"Proxy auto-configuration script '{scriptUri}' did not download within {timeout.TotalSeconds:0.#}s.");
        }
        catch (HttpRequestException ex)
        {
            throw new PacScriptException(
                $"Could not download proxy auto-configuration script '{scriptUri}': {ex.Message}", ex);
        }
    }
}

/// <summary>Names of the well-known proxy auto-configuration entry points.</summary>
public static class PacEntryPoints
{
    /// <summary>The standard entry point.</summary>
    public const string Default = "FindProxyForURL";

    /// <summary>The IPv6-aware entry point.</summary>
    public const string Ipv6 = "FindProxyForURLEx";
}

/// <summary>Helpers over <see cref="IPAddress" /> text that proxy auto-configuration scripts need.</summary>
public static class PacAddress
{
    /// <summary>
    ///     Sorts a semicolon-separated list of address literals, IPv4 by numeric value before IPv6, which
    ///     is what <c>sortIpAddressList</c> specifies. Returns the input unchanged when any entry is not
    ///     an address literal, matching the documented "no change on error" behavior.
    /// </summary>
    /// <param name="addresses">Semicolon-separated address literals.</param>
    /// <returns>The sorted list, or the input when it cannot be parsed.</returns>
    public static string SortList(string? addresses)
    {
        if (string.IsNullOrWhiteSpace(addresses)) return string.Empty;

        var parts = addresses.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var v4 = new List<IPAddress>();
        var v6 = new List<IPAddress>();
        if (!TryCollectAddresses(parts, v4, v6)) return addresses;

        v4.Sort(CompareAddresses);
        v6.Sort(CompareAddresses);

        var ordered = new List<string>(v4.Count + v6.Count);
        foreach (var address in v4) ordered.Add(address.ToString());
        foreach (var address in v6) ordered.Add(address.ToString());
        return string.Join(";", ordered);
    }

    private static bool TryCollectAddresses(string[] parts, List<IPAddress> v4, List<IPAddress> v6)
    {
        foreach (var part in parts)
        {
            if (!IPAddress.TryParse(part.Trim(), out var address)) return false;
            var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            if (normalized.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) v4.Add(normalized);
            else v6.Add(normalized);
        }

        return true;
    }

    private static int CompareAddresses(IPAddress left, IPAddress right)
    {
        var a = left.GetAddressBytes();
        var b = right.GetAddressBytes();
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var diff = a[i].CompareTo(b[i]);
            if (diff != 0) return diff;
        }

        return a.Length.CompareTo(b.Length);
    }
}
