using System.Linq;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Abstractions;
using Titanium.Web.Proxy.Abstractions.Clusters;
using Titanium.Web.Proxy.Abstractions.Network;
using Titanium.Web.Proxy.Abstractions.Plugins;
using Titanium.Web.Proxy.Abstractions.Routing;
using Titanium.Web.Proxy.Configuration.Models;

namespace Titanium.Web.Proxy.Configuration;

/// <summary>Validates a loaded <see cref="TwpConfig"/> for obvious structural errors.</summary>
public static class TwpConfigValidator
{
    private static readonly HashSet<string> KnownProfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Balanced", "LegacyCompatible", "PublicFacing",
    };

    private static readonly HashSet<string> KnownPolicyModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Disabled", "Observe", "Enforce",
    };

    private static readonly HashSet<string> KnownListenerTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "explicit", "explicit-quic", "transparent", "transparent-quic", "socks", "quic", "masque", "udp", "webtransport",
    };

    private static readonly HashSet<string> KnownProxyTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Http", "Socks4", "Socks5",
    };

    private const string AllowValue = "allow";
    private const string LocalhostHostName = "localhost";
    private const string LoopbackIPv4 = "127.0.0.1";
    private const string LoopbackIPv6 = "::1";
    private const string RateLimitPolicyKind = "rateLimit";

    public static IReadOnlyList<string> Validate(TwpConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var errors = new List<string>();
        var clusterIds = ValidateClusters(config.Clusters ?? [], errors);
        var policyNames = ValidatePolicies(config.Policies, errors);
        ValidateOidcNeedsPlus(config, errors);
        ValidateWafNeedsPlus(config, errors);
        ValidateGeoNeedsPlus(config, errors);
        ValidateGeoNeedsDatabase(config, errors);
        ValidateFleetNeedsPlus(config, errors);
        ValidateCacheNeedsPlus(config, errors);
        ValidateActiveHealthNeedsPlus(config, errors);
        var pluginNames = ValidatePlugins(config.Plugins, errors);
        ValidateRoutes(config.Routes ?? [], clusterIds, policyNames, pluginNames, errors);
        ValidateListeners(config.Listeners ?? [], clusterIds, errors);
        ValidateListenerOverlaps(config, errors);
        ValidateScriptWiring(config, errors);
        ValidateServer(config.Server, errors);
        ValidateManagedOnlyFeatures(config, errors);
        ValidateZoneAware(config, errors);
        ValidateTcpTlsListeners(config, errors);
        ValidateOverload(config.Server?.Overload, errors);
        ValidateHotRestart(config, errors);
        ValidateXdsNeedsPlus(config, errors);
        ValidateXds(config.Xds, errors);
        ValidatePlusSecrets(config.Plus, errors);
        return errors;
    }

    /// <summary>Checks <c>server.overload</c>: sampling interval, retry hint, and ordered thresholds per signal.</summary>
    private static void ValidateOverload(OverloadConfig? overload, List<string> errors)
    {
        if (overload is null)
        {
            return;
        }

        const string prefix = "server.overload";
        if (overload.IntervalMs is { } interval && interval is < 100 or > 10_000)
        {
            errors.Add($"{prefix}.intervalMs must be between 100 and 10000.");
        }

        if (overload.RetryAfterSeconds is { } retry && retry is < 1 or > 3600)
        {
            errors.Add($"{prefix}.retryAfterSeconds must be between 1 and 3600.");
        }

        ValidateOverloadSignal($"{prefix}.heapPercent", overload.HeapPercent, 100, errors);
        ValidateOverloadSignal($"{prefix}.threadPoolQueue", overload.ThreadPoolQueue, null, errors);
        ValidateOverloadSignal($"{prefix}.activeConnections", overload.ActiveConnections, null, errors);
    }

    private static void ValidateOverloadSignal(string path, OverloadSignalConfig? signal, int? max, List<string> errors)
    {
        // 0/0 means "signal off". Anything else needs 1 <= elevated < critical (and <= max when the signal is a percent).
        if (signal is null || signal is { Elevated: 0, Critical: 0 })
        {
            return;
        }

        if (signal.Elevated < 1 || signal.Critical < 1)
        {
            errors.Add($"{path}.elevated and {path}.critical must be positive (use 0 and 0 to turn the signal off).");
        }
        else if (signal.Elevated >= signal.Critical)
        {
            errors.Add($"{path}.elevated must be lower than {path}.critical.");
        }

        if (max is { } ceiling && (signal.Elevated > ceiling || signal.Critical > ceiling))
        {
            errors.Add($"{path} values must be at most {ceiling}.");
        }
    }

    /// <summary>
    ///     Checks <c>server.hotRestart</c>: Linux only (SO_REUSEPORT plus SIGUSR2), a pid file in an existing directory,
    ///     a sane handover timeout, and no listener that needs a UDP port (the old and new process cannot share one).
    /// </summary>
    private static void ValidateHotRestart(TwpConfig config, List<string> errors)
    {
        var hotRestart = config.Server?.HotRestart;
        if (hotRestart is not { Enabled: true })
        {
            return;
        }

        const string prefix = "server.hotRestart";
        if (!OperatingSystem.IsLinux())
        {
            errors.Add($"{prefix} is supported on Linux only.");
        }

        if (string.IsNullOrWhiteSpace(hotRestart.PidFile))
        {
            errors.Add($"{prefix}.pidFile is required when {prefix}.enabled is true.");
        }
        else if (OperatingSystem.IsLinux())
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(hotRestart.PidFile));
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                errors.Add($"{prefix}.pidFile directory '{directory}' does not exist.");
            }
        }

        if (hotRestart.HandoverTimeoutSeconds is { } timeout && timeout is < 5 or > 3600)
        {
            errors.Add($"{prefix}.handoverTimeoutSeconds must be between 5 and 3600.");
        }
    }

    /// <summary>Checks <c>xds</c>: a control-plane address and a sane initial-fetch timeout.</summary>
    private static void ValidateXdsNeedsPlus(TwpConfig config, List<string> errors)
    {
        if (config.Xds is null || config.Plus?.Enabled == true)
        {
            return;
        }

        errors.Add("xds needs plus.enabled: true. The ADS client is part of Titanium Plus.");
    }

    private static void ValidateXds(XdsConfig? xds, List<string> errors)
    {
        if (xds is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(xds.Server))
        {
            errors.Add("xds.server is required when the xds section is present (host:port of the ADS server).");
        }

        if (xds.InitialFetchTimeoutSeconds is { } timeout && timeout is < 1 or > 3600)
        {
            errors.Add("xds.initialFetchTimeoutSeconds must be between 1 and 3600.");
        }

        if (xds.Tls is { } tls
            && (string.IsNullOrWhiteSpace(tls.ClientCertPath) != string.IsNullOrWhiteSpace(tls.ClientKeyPath)))
        {
            errors.Add("xds.tls.clientCertPath and xds.tls.clientKeyPath must be set together.");
        }
    }

    /// <summary>
    ///     Checks <c>scriptPipeline</c> and <c>listeners[].streamFilters</c>: every name is a loaded <c>lua</c> or <c>wasm</c>
    ///     plugin, listed once, and stream filters sit on a passthrough listener.
    /// </summary>
    private static void ValidateScriptWiring(TwpConfig config, List<string> errors)
    {
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var plugin in config.Plugins ?? [])
        {
            if (plugin?.Name is { Length: > 0 } name)
            {
                kinds.TryAdd(name, PluginKinds.Normalize(plugin.Kind));
            }
        }

        ValidateScriptNames(config.ScriptPipeline, "scriptPipeline", kinds, errors);
        foreach (var listener in config.Listeners ?? [])
        {
            if (listener?.StreamFilters is not { Count: > 0 } names)
            {
                continue;
            }

            var label = $"Listener port {listener.Port}: streamFilters";
            if (!listener.Passthrough || listener.DecryptSsl)
            {
                errors.Add($"{label} needs passthrough: true and decryptSsl: false.");
            }

            ValidateScriptNames(names, label, kinds, errors);
        }
    }

    private static void ValidateScriptNames(
        IList<string>? names, string label, Dictionary<string, string> kinds, List<string> errors)
    {
        if (names is null)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add($"{label} has an entry without a name.");
            }
            else if (!kinds.TryGetValue(name, out var kind))
            {
                errors.Add($"{label} references unknown plugin '{name}'.");
            }
            else if (!PluginKinds.IsScript(kind))
            {
                errors.Add($"{label} names plugin '{name}', which is kind '{kind}'; only 'lua' and 'wasm' plugins run there.");
            }
            else if (!seen.Add(name))
            {
                errors.Add($"{label} lists plugin '{name}' more than once.");
            }
        }
    }

    private static void ValidatePlusSecrets(PlusConfig? plus, List<string> errors) // NOSONAR S3776 -- Plus secret validation walks control plane, OIDC, and option references together.
    {
        if (plus is null)
        {
            return;
        }

        if (plus.ControlPlane is { } controlPlane)
        {
            ValidateSecretReference(
                "plus.controlPlane.sharedSecret",
                controlPlane.SharedSecret,
                controlPlane.SharedSecretEnv,
                controlPlane.SharedSecretFile,
                errors);
            ValidateSecretReference(
                "plus.controlPlane.dashboardViewerSecret",
                controlPlane.DashboardViewerSecret,
                controlPlane.DashboardViewerSecretEnv,
                controlPlane.DashboardViewerSecretFile,
                errors);
            if (controlPlane.DashboardOidc is { } oidc)
            {
                ValidateSecretReference(
                    "plus.controlPlane.dashboardOidc.clientSecret",
                    oidc.ClientSecret,
                    oidc.ClientSecretEnv,
                    oidc.ClientSecretFile,
                    errors);
                ValidateSecretReference(
                    "plus.controlPlane.dashboardOidc.cookieSecret",
                    oidc.CookieSecret,
                    oidc.CookieSecretEnv,
                    oidc.CookieSecretFile,
                    errors);
                if (plus.Enabled &&
                    (!string.IsNullOrWhiteSpace(oidc.Issuer) || !string.IsNullOrWhiteSpace(oidc.ClientId)))
                {
                    if (string.IsNullOrWhiteSpace(oidc.Issuer) || string.IsNullOrWhiteSpace(oidc.ClientId))
                    {
                        errors.Add("plus.controlPlane.dashboardOidc needs both issuer and clientId.");
                    }

                    if (string.IsNullOrWhiteSpace(oidc.CookieSecret) &&
                        string.IsNullOrWhiteSpace(oidc.CookieSecretEnv) &&
                        string.IsNullOrWhiteSpace(oidc.CookieSecretFile))
                    {
                        errors.Add("plus.controlPlane.dashboardOidc needs cookieSecret, cookieSecretEnv, or cookieSecretFile.");
                    }

                    if (string.IsNullOrWhiteSpace(oidc.RedirectUri))
                    {
                        errors.Add("plus.controlPlane.dashboardOidc needs redirectUri.");
                    }
                    else if (!Uri.TryCreate(oidc.RedirectUri.Trim(), UriKind.Absolute, out var redirect) ||
                             (redirect.Scheme != Uri.UriSchemeHttp && redirect.Scheme != Uri.UriSchemeHttps))
                    {
                        errors.Add("plus.controlPlane.dashboardOidc.redirectUri must be an absolute http(s) URI.");
                    }

                    if (!HasDashboardOidcAllowlist(oidc))
                    {
                        errors.Add(
                            "plus.controlPlane.dashboardOidc needs at least one of allowedEmails, allowedEmailDomains, operatorGroups, or viewerGroups.");
                    }
                }
            }

            ValidateControlPlaneTransport(plus.Enabled, controlPlane, errors);
        }

        if (plus.Options is not { Count: > 0 } options)
        {
            return;
        }

        foreach (var key in SecretReferenceKeys.PlusOptionKeys)
        {
            ValidateSecretReference(
                $"plus.options.{key}",
                FindOption(options, key),
                FindOption(options, key + SecretReferenceKeys.EnvSuffix),
                FindOption(options, key + SecretReferenceKeys.FileSuffix),
                errors);
        }
    }

    private static bool HasDashboardOidcAllowlist(DashboardOidcConfig oidc) =>
        HasNonEmptyList(oidc.AllowedEmails) ||
        HasNonEmptyList(oidc.AllowedEmailDomains) ||
        HasNonEmptyList(oidc.OperatorGroups) ||
        HasNonEmptyList(oidc.ViewerGroups);

    private static bool HasNonEmptyList(IEnumerable<string>? values) =>
        values is not null && values.Any(static v => !string.IsNullOrWhiteSpace(v));

    /// <summary>
    ///     The control plane carries a shared secret and can rewrite routing, so a listener that is reachable from the
    ///     network needs TLS. Loopback is exempt; <c>allowInsecureNonLoopback</c> is the explicit opt-out.
    /// </summary>
    private static void ValidateControlPlaneTransport(bool plusEnabled, ControlPlaneConfig controlPlane, List<string> errors)
    {
        var tls = controlPlane.Tls;
        if (tls is not null &&
            (string.IsNullOrWhiteSpace(tls.CertificatePath) || string.IsNullOrWhiteSpace(tls.KeyPath)))
        {
            errors.Add("plus.controlPlane.tls needs both certificatePath and keyPath.");
        }

        if (!plusEnabled || tls is not null || controlPlane.AllowInsecureNonLoopback)
        {
            return;
        }

        if (!IsLoopbackControlPlaneHost(controlPlane.Host))
        {
            errors.Add(
                $"plus.controlPlane.host '{controlPlane.Host}' is not loopback: set plus.controlPlane.tls " +
                "(certificatePath and keyPath), or allowInsecureNonLoopback: true when the network already protects the port.");
        }
    }

    private static bool IsLoopbackControlPlaneHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        var trimmed = host.Trim().Trim('[', ']');
        return trimmed.Equals(LocalhostHostName, StringComparison.OrdinalIgnoreCase) ||
               (IPAddress.TryParse(trimmed, out var address) && IPAddress.IsLoopback(address));
    }

    private static string? FindOption(IDictionary<string, string> options, string key)
    {
        foreach (var (name, value) in options)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>A secret is given as a literal, an environment variable name, or a file path: at most one of the three.</summary>
    private static void ValidateSecretReference(string path, string? literal, string? env, string? file, List<string> errors)
    {
        var set = new List<string>(3);
        if (!string.IsNullOrEmpty(literal))
        {
            set.Add(path);
        }

        if (env is not null)
        {
            if (string.IsNullOrWhiteSpace(env))
            {
                errors.Add($"{path}{SecretReferenceKeys.EnvSuffix} must name an environment variable.");
            }
            else
            {
                set.Add(path + SecretReferenceKeys.EnvSuffix);
            }
        }

        if (file is not null)
        {
            if (string.IsNullOrWhiteSpace(file))
            {
                errors.Add($"{path}{SecretReferenceKeys.FileSuffix} must name a file.");
            }
            else
            {
                set.Add(path + SecretReferenceKeys.FileSuffix);
            }
        }

        if (set.Count > 1)
        {
            errors.Add($"Set exactly one of {string.Join(", ", set)}; they are alternative ways to supply the same secret.");
        }
    }

    private static HashSet<string> ValidateClusters(IEnumerable<ClusterConfig> clusters, List<string> errors)
    {
        var clusterIds = new HashSet<string>(StringComparer.Ordinal);
        var allDestinationIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cluster in clusters)
        {
            if (string.IsNullOrWhiteSpace(cluster.Id))
            {
                errors.Add("Cluster is missing Id.");
                continue;
            }

            if (!clusterIds.Add(cluster.Id))
            {
                errors.Add($"Duplicate cluster id '{cluster.Id}'.");
            }

            if (cluster.Destinations is null || cluster.Destinations.Count == 0)
            {
                errors.Add($"Cluster '{cluster.Id}' has no destinations.");
                continue;
            }

            var destinationIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dest in cluster.Destinations)
            {
                ValidateDestination(cluster.Id, dest, destinationIds, allDestinationIds, errors);
            }

            ValidateHttpClient(cluster.Id, cluster.HttpClient, errors);
            ValidateRetry($"clusters.{cluster.Id}.retry", cluster.Retry, errors);
            ValidateClusterProxyProtocol(cluster, errors);
            ValidateActiveHealth(cluster, errors);
            ValidateClusterZoneAware(cluster, errors);
        }

        return clusterIds;
    }

    private static void ValidateClusterZoneAware(ClusterConfig cluster, List<string> errors)
    {
        var zoneAware = cluster.ZoneAware;
        if (zoneAware is null)
        {
            return;
        }

        if (zoneAware.MinLocalHealthyPercent is < 1 or > 100)
        {
            errors.Add($"Cluster '{cluster.Id}' zoneAware.minLocalHealthyPercent must be between 1 and 100.");
        }

        if (zoneAware.MinLocalEndpoints < 1)
        {
            errors.Add($"Cluster '{cluster.Id}' zoneAware.minLocalEndpoints must be at least 1.");
        }
    }

    private static void ValidateZoneAware(TwpConfig config, List<string> errors)
    {
        var localZone = config.Server?.LocalZone?.Trim();
        var anyZoneAware = false;
        var anyZonedDestination = false;
        foreach (var cluster in config.Clusters ?? [])
        {
            if (cluster.ZoneAware is null)
            {
                continue;
            }

            anyZoneAware = true;
            if (cluster.Destinations.Any(static dest => !string.IsNullOrWhiteSpace(dest.Zone)))
            {
                anyZonedDestination = true;
            }
        }

        if (!anyZoneAware)
        {
            return;
        }

        if (string.IsNullOrEmpty(localZone))
        {
            errors.Add("zoneAware on a cluster requires server.localZone (or TITANIUM_ZONE / --zone at runtime).");
        }
        else if (localZone.Length is < 1 or > 63)
        {
            errors.Add("server.localZone must be between 1 and 63 characters.");
        }

        if (!anyZonedDestination)
        {
            errors.Add("zoneAware requires at least one destination with a zone.");
        }
    }

    private static void ValidateTcpTlsListeners(TwpConfig config, List<string> errors)
    {
        var hasCerts = (config.Certificates?.Items is { Count: > 0 } items && items.Any(i => !string.IsNullOrWhiteSpace(i.Path)))
                       || !string.IsNullOrWhiteSpace(config.Certificates?.AcmeDomain);
        foreach (var listener in (config.Listeners ?? []).Where(static listener => listener.TerminateTls))
        {
            ValidateTerminateTlsListener(listener, hasCerts, errors);
        }
    }

    private static void ValidateTerminateTlsListener(ListenerConfig listener, bool hasCerts, List<string> errors)
    {
        var prefix = $"Listener port {listener.Port}:";
        if (!listener.Passthrough)
        {
            errors.Add($"{prefix} terminateTls requires passthrough: true.");
        }

        if (listener.DecryptSsl)
        {
            errors.Add($"{prefix} terminateTls and decryptSsl: true are mutually exclusive.");
        }

        if (listener.TlsHandshakeTimeoutSeconds is < 1 or > 60)
        {
            errors.Add($"{prefix} tlsHandshakeTimeoutSeconds must be between 1 and 60.");
        }

        if (listener.MaxConcurrentHandshakes is < 1)
        {
            errors.Add($"{prefix} maxConcurrentHandshakes must be at least 1.");
        }

        ValidateAlpnNames(listener, prefix, errors);

        if (!hasCerts)
        {
            errors.Add($"{prefix} terminateTls needs a certificate (certificates.items or ACME).");
        }
    }

    private static void ValidateAlpnNames(ListenerConfig listener, string prefix, List<string> errors)
    {
        if (listener.Alpn is not { Count: > 0 })
        {
            return;
        }

        for (var i = 0; i < listener.Alpn.Count; i++)
        {
            var name = listener.Alpn[i];
            if (string.IsNullOrEmpty(name) || name.Length > 255)
            {
                errors.Add($"{prefix} alpn[{i}] must be 1 to 255 bytes.");
            }
        }
    }

    private static void ValidateActiveHealth(ClusterConfig cluster, List<string> errors)
    {
        var active = cluster.HealthCheck?.Active;
        if (active is not { Enabled: true })
        {
            return;
        }

        if (active.Kind == ActiveHealthKind.Grpc)
        {
            return;
        }

        if (active.Kind is not (ActiveHealthKind.Http or ActiveHealthKind.Tcp))
        {
            errors.Add($"Cluster '{cluster.Id}' healthCheck.active.kind '{active.Kind}' is not http, tcp, or grpc.");
        }
    }

    private static void ValidateClusterProxyProtocol(ClusterConfig cluster, List<string> errors)
    {
        if (cluster.SendProxyProtocol is null)
        {
            return;
        }

        if (!IsProxyProtocolMode(cluster.SendProxyProtocol))
        {
            errors.Add($"Cluster '{cluster.Id}' sendProxyProtocol '{cluster.SendProxyProtocol}' is not none or v2.");
        }
    }

    private static bool IsProxyProtocolMode(string value) =>
        value.Equals("none", StringComparison.OrdinalIgnoreCase)
        || value.Equals("v2", StringComparison.OrdinalIgnoreCase);

    private static void ValidateRetry(string path, RetryConfig? retry, List<string> errors)
    {
        if (retry is null)
        {
            return;
        }

        RequireNonNegative(retry.Attempts, $"{path}.attempts", errors);
        RequireNonNegative(retry.MaxBufferedBodyBytes, $"{path}.maxBufferedBodyBytes", errors);
        RequireNonNegative(retry.PerTryTimeoutMilliseconds, $"{path}.perTryTimeoutMilliseconds", errors);
        RequireNonNegative(retry.BackoffMilliseconds, $"{path}.backoffMilliseconds", errors);
        RequireNonNegative(retry.MaxBackoffMilliseconds, $"{path}.maxBackoffMilliseconds", errors);
        RequireNonNegative(retry.BudgetMinConcurrent, $"{path}.budgetMinConcurrent", errors);

        if (retry.JitterPercent is < 0 or > 100)
        {
            errors.Add($"{path}.jitterPercent must be between 0 and 100.");
        }

        if (retry.BudgetPercent is < 0 or > 1000)
        {
            errors.Add($"{path}.budgetPercent must be between 0 and 1000 (0 = unlimited).");
        }

        if (retry.StatusCodes is { } codes)
        {
            if (codes.Count == 0)
            {
                errors.Add($"{path}.statusCodes must list at least one status (or be omitted for 502, 503, 504).");
            }

            foreach (var code in codes.Where(static code => code is not (429 or (>= 500 and <= 599))))
            {
                errors.Add($"{path}.statusCodes: {code} is not retryable (use 429 or 500-599).");
            }
        }
    }

    /// <summary>
    /// Upstream TLS files are checked at load time so a typo is a config error, not a 502 on the first request.
    /// The proxy applies the same rules at run time and fails closed.
    /// </summary>
    private static void ValidateHttpClient(string clusterId, ClusterHttpClientConfig? http, List<string> errors)
    {
        if (http is null)
        {
            return;
        }

        var prefix = $"Cluster '{clusterId}' httpClient";
        var hasCertificate = !string.IsNullOrWhiteSpace(http.ClientCertificatePath);
        var hasKey = !string.IsNullOrWhiteSpace(http.ClientCertificateKeyPath);
        if (http.ServerName is not null && string.IsNullOrWhiteSpace(http.ServerName))
        {
            errors.Add($"{prefix}: serverName must not be blank.");
        }

        if (hasKey && !hasCertificate)
        {
            errors.Add($"{prefix}: clientCertificateKeyPath requires clientCertificatePath.");
        }

        if (!string.IsNullOrEmpty(http.ClientCertificatePasswordEnv) && !hasCertificate)
        {
            errors.Add($"{prefix}: clientCertificatePasswordEnv requires clientCertificatePath.");
        }

        if (hasCertificate)
        {
            ValidateClientCertificateFiles(prefix, http, hasKey, errors);
        }

        if (!string.IsNullOrWhiteSpace(http.CaBundlePath))
        {
            ValidateCaBundle(prefix, http.CaBundlePath, errors);
        }
    }

    private static void ValidateClientCertificateFiles(string prefix, ClusterHttpClientConfig http, bool hasKey,
        List<string> errors)
    {
        var certPath = http.ClientCertificatePath!;
        if (!File.Exists(certPath))
        {
            errors.Add($"{prefix}: clientCertificatePath '{certPath}' was not found.");
            return;
        }

        if (hasKey && !File.Exists(http.ClientCertificateKeyPath!))
        {
            errors.Add($"{prefix}: clientCertificateKeyPath '{http.ClientCertificateKeyPath}' was not found.");
            return;
        }

        string? password = null;
        if (!string.IsNullOrEmpty(http.ClientCertificatePasswordEnv))
        {
            password = Environment.GetEnvironmentVariable(http.ClientCertificatePasswordEnv);
            if (password is null)
            {
                errors.Add($"{prefix}: environment variable '{http.ClientCertificatePasswordEnv}' (clientCertificatePasswordEnv) is not set.");
                return;
            }
        }

        try
        {
            using var certificate = hasKey
                ? LoadPemPair(certPath, http.ClientCertificateKeyPath!, password)
                : X509CertificateLoader.LoadPkcs12FromFile(certPath, password);
            if (!certificate.HasPrivateKey)
            {
                errors.Add($"{prefix}: clientCertificatePath '{certPath}' has no private key.");
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException)
        {
            errors.Add($"{prefix}: client certificate does not parse ({ex.Message}).");
        }
    }

    private static X509Certificate2 LoadPemPair(string certPath, string keyPath, string? password)
    {
        var keyPem = File.ReadAllText(keyPath);
        return keyPem.Contains("ENCRYPTED PRIVATE KEY", StringComparison.Ordinal)
            ? X509Certificate2.CreateFromEncryptedPemFile(certPath, password, keyPath)
            : X509Certificate2.CreateFromPemFile(certPath, keyPath);
    }

    private static void ValidateCaBundle(string prefix, string path, List<string> errors)
    {
        if (!File.Exists(path))
        {
            errors.Add($"{prefix}: caBundlePath '{path}' was not found.");
            return;
        }

        try
        {
            var roots = ClientCertificateAuthorityFiles.Load(path);
            if (roots.Count == 0)
            {
                errors.Add($"{prefix}: caBundlePath contains no certificates.");
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException)
        {
            errors.Add($"{prefix}: caBundlePath does not parse ({ex.Message}).");
        }
    }
    private static void ValidateDestination(
        string clusterId,
        DestinationConfig dest,
        HashSet<string> destinationIds,
        HashSet<string> allDestinationIds,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(dest.Id))
        {
            errors.Add($"Cluster '{clusterId}' has a destination with an empty id.");
        }
        else if (!destinationIds.Add(dest.Id) || !allDestinationIds.Add(dest.Id))
        {
            errors.Add($"Duplicate destination id '{dest.Id}'.");
        }

        if (string.IsNullOrWhiteSpace(dest.Address))
        {
            errors.Add($"Destination '{dest.Id}' has an empty address.");
        }
        else if (dest.Address.StartsWith("unix:", StringComparison.Ordinal) && OperatingSystem.IsWindows())
        {
            errors.Add($"Destination '{dest.Id}' uses a unix socket, which is not supported on Windows.");
        }

        if (dest.DnsRefreshSeconds < 0)
        {
            errors.Add($"Destination '{dest.Id}' dnsRefreshSeconds must be >= 0.");
        }

        if (dest.Port is < 0 or > 65535)
        {
            errors.Add($"Destination '{dest.Id}' port {dest.Port} is out of range.");
        }

        if (dest.Weight < 1)
        {
            errors.Add($"Destination '{dest.Id}' weight must be >= 1.");
        }

        if (dest.Zone is { Length: > 63 })
        {
            errors.Add($"Destination '{dest.Id}' zone must be at most 63 characters.");
        }
    }

    private static readonly HashSet<string> KnownPolicyKinds = new(StringComparer.Ordinal)
    {
        "maxRequestBodySize", "requireHeader", "apiKey", "timeout", "cors", RateLimitPolicyKind, "connectionLimit", "ipAllowDeny", "geo", "extAuth", "oidc", "waf", "httpsRedirect",
    };

    private static readonly HashSet<string> WafModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "off", "detect", "block",
    };

    private static readonly HashSet<string> WafExclusionTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "query", "header", "cookie", "body",
    };

    private static readonly HashSet<string> ExtAuthMethods = new(StringComparer.Ordinal)
    {
        "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS",
    };

    // The proxy sets these on every subrequest, so a configured sendHeaders entry could only shadow them.
    private static readonly HashSet<string> ExtAuthReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-Original-Method", "X-Original-Uri", "X-Original-Host", "X-Forwarded-For", "X-Titanium-ExtAuth",
    };

    // Hop-by-hop and framing headers describe one connection. They cannot carry a decision.
    private static readonly HashSet<string> ExtAuthForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Content-Length", "Host",
    };

    /// <summary>
    /// A policy that is misspelled, incomplete, or never defined would be skipped at run time, which turns a
    /// protection into a no-op. Every such case is a load-time error instead.
    /// </summary>
    private static HashSet<string> ValidatePolicies(IEnumerable<RoutePolicyConfig>? policies, List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (policies is null)
        {
            return names;
        }

        foreach (var policy in policies)
        {
            if (string.IsNullOrWhiteSpace(policy.Name))
            {
                errors.Add("Policy is missing Name.");
                continue;
            }

            if (!names.Add(policy.Name))
            {
                errors.Add($"Duplicate policy name '{policy.Name}'.");
            }

            if (!KnownPolicyKinds.Contains(policy.Kind ?? string.Empty))
            {
                errors.Add($"Policy '{policy.Name}' has unknown kind '{policy.Kind}'.");
                continue;
            }

            ValidatePolicyParameters(policy, errors);
        }

        return names;
    }

    private static void ValidatePolicyParameters(RoutePolicyConfig policy, List<string> errors)
    {
        var name = policy.Name;
        switch (policy.Kind)
        {
            case "maxRequestBodySize" when policy.MaxRequestBodyBytes is not > 0:
                errors.Add($"Policy '{name}' (maxRequestBodySize) needs maxRequestBodyBytes > 0.");
                break;
            case "requireHeader" when string.IsNullOrWhiteSpace(policy.HeaderName):
                errors.Add($"Policy '{name}' (requireHeader) needs headerName.");
                break;
            case "apiKey" when string.IsNullOrWhiteSpace(policy.HeaderName) || string.IsNullOrEmpty(policy.HeaderValue):
                errors.Add($"Policy '{name}' (apiKey) needs headerName and headerValue.");
                break;
            case "timeout" when policy.TimeoutSeconds is not > 0:
                errors.Add($"Policy '{name}' (timeout) needs timeoutSeconds > 0.");
                break;
            case RateLimitPolicyKind or "connectionLimit":
                ValidateLimitPolicy(policy, errors);
                break;
            case "httpsRedirect":
                ValidateHttpsRedirect(policy, errors);
                break;
            case "ipAllowDeny":
                ValidateAllowOrDeny(policy, errors, "ipAllowDeny", ValidatePrefixList);
                break;
            case "geo":
                ValidateAllowOrDeny(policy, errors, "geo", ValidateCountryList);
                break;
            case "extAuth":
                ValidateExtAuth(policy, errors);
                break;
            case "oidc":
                ValidateOidc(policy, errors);
                break;
            case "waf":
                ValidateWaf(policy, errors);
                break;
            case "cors":
                ValidateCors(policy, errors);
                break;
        }
    }

    private static void ValidateCors(RoutePolicyConfig policy, List<string> errors)
    {
        var name = policy.Name;
        if (policy.AllowCredentials == true && CorsOriginsAllowAny(policy.Origins))
        {
            errors.Add($"Policy '{name}' (cors) allowCredentials cannot be combined with origins \"*\" or a missing origin list.");
        }

        if (policy.MaxAgeSeconds is < 0 or > 86_400)
        {
            errors.Add($"Policy '{name}' (cors) maxAgeSeconds must be 0-86400.");
        }

        ValidateCorsOriginList(name, policy.Origins, errors);
    }

    private static void ValidateCorsOriginList(string name, string? origins, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(origins))
        {
            return;
        }

        var sawStar = false;
        var sawOther = false;
        foreach (var part in origins.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            ClassifyCorsOrigin(name, part, errors, ref sawStar, ref sawOther);
        }

        if (sawStar && sawOther)
        {
            errors.Add($"Policy '{name}' (cors) origins cannot mix \"*\" with other entries.");
        }
    }

    private static bool IsCorsExactOrigin(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        return string.IsNullOrEmpty(uri.UserInfo) &&
            uri.AbsolutePath is "" or "/" &&
            string.IsNullOrEmpty(uri.Query) &&
            string.IsNullOrEmpty(uri.Fragment) &&
            !value.EndsWith('/') &&
            !value.Contains('*');
    }

    private static bool IsCorsWildcard(string value)
    {
        var schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0 || value[..schemeEnd] is not ("http" or "https"))
        {
            return false;
        }

        var rest = value[(schemeEnd + 3)..];
        if (!rest.StartsWith("*.", StringComparison.Ordinal) || rest.AsSpan(2).Contains('*') || rest.Contains('/') || rest.Contains('?') || rest.Contains('#'))
        {
            return false;
        }

        var host = rest[2..];
        var colon = host.LastIndexOf(':');
        if (colon >= 0)
        {
            if (!int.TryParse(host[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            {
                return false;
            }

            host = host[..colon];
        }

        var dot = host.IndexOf('.');
        return dot > 0 && dot < host.Length - 1 && !host.EndsWith('.');
    }

    private static bool CorsOriginsAllowAny(string? origins)
    {
        if (string.IsNullOrWhiteSpace(origins))
        {
            return true;
        }

        return origins.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(static part => part == "*");
    }

    private static void ValidateLimitPolicy(RoutePolicyConfig policy, List<string> errors)
    {
        var name = policy.Name;
        if (policy.Limit is < 1)
        {
            errors.Add($"Policy '{name}' limit must be >= 1.");
        }

        if (policy.WindowSeconds is < 1)
        {
            errors.Add($"Policy '{name}' windowSeconds must be >= 1.");
        }

        if (policy.Kind == RateLimitPolicyKind)
        {
            ValidateRateLimit(policy, errors);
        }
        else if (policy.Key is not null && policy.Key is not ("client" or "forwardedClient" or "route"))
        {
            errors.Add(
                $"Policy '{name}' (connectionLimit) key '{policy.Key}' must be client, forwardedClient, or route.");
        }
    }

    private static void ValidateHttpsRedirect(RoutePolicyConfig policy, List<string> errors)
    {
        var name = policy.Name;
        if (policy.RedirectStatus is int status && status is not (301 or 302 or 307 or 308))
        {
            errors.Add($"Policy '{name}' (httpsRedirect) status {status} must be 301, 302, 307, or 308.");
        }

        if (policy.Port is < 1 or > 65535)
        {
            errors.Add($"Policy '{name}' (httpsRedirect) port must be 1-65535.");
        }
    }

    private static void ValidateAllowOrDeny(
        RoutePolicyConfig policy,
        List<string> errors,
        string kind,
        Action<string, string, string?, List<string>> validateList)
    {
        var name = policy.Name;
        if (string.IsNullOrWhiteSpace(policy.Allow) && string.IsNullOrWhiteSpace(policy.Deny))
        {
            errors.Add($"Policy '{name}' ({kind}) needs allow or deny.");
        }

        validateList(name, AllowValue, policy.Allow, errors);
        validateList(name, "deny", policy.Deny, errors);
    }

    private static void ClassifyCorsOrigin(string name, string part, List<string> errors, ref bool sawStar, ref bool sawOther)
    {
        if (part == "*")
        {
            sawStar = true;
            return;
        }

        sawOther = true;
        if (part.StartsWith("regex:", StringComparison.Ordinal))
        {
            if (!CompilesAsWholeValueRegex(part["regex:".Length..]))
            {
                errors.Add($"Policy '{name}' (cors) origins regex does not compile as a whole-value pattern.");
            }

            return;
        }

        if (part.Contains('*'))
        {
            if (!IsCorsWildcard(part))
            {
                errors.Add($"Policy '{name}' (cors) origins wildcard '{part}' must be http(s)://*.example.com with an optional port.");
            }

            return;
        }

        if (!IsCorsExactOrigin(part))
        {
            errors.Add($"Policy '{name}' (cors) origins entry '{part}' is not an http(s) origin.");
        }
    }

    private static void ValidateWaf(RoutePolicyConfig policy, List<string> errors) // NOSONAR S3776 -- WAF policy validation checks mode, thresholds, and exclusions together.
    {
        var name = policy.Name;
        if (policy.Mode is not null && !WafModes.Contains(policy.Mode))
        {
            errors.Add($"Policy '{name}' (waf) mode must be off, detect, or block.");
        }

        if (policy.ParanoiaLevel is < 1 or > 3)
        {
            errors.Add($"Policy '{name}' (waf) paranoiaLevel must be 1-3.");
        }

        if (policy.BlockThreshold is < 1 or > 1000)
        {
            errors.Add($"Policy '{name}' (waf) blockThreshold must be 1-1000.");
        }

        if (policy.DisabledRules is { } disabled)
        {
            foreach (var rule in disabled.Where(string.IsNullOrWhiteSpace))
            {
                errors.Add($"Policy '{name}' (waf) disabledRules has an empty entry.");
            }
        }

        if (policy.Exclusions is not { } exclusions)
        {
            return;
        }

        foreach (var exclusion in exclusions.Where(static exclusion => !IsWafExclusion(exclusion)))
        {
            errors.Add($"Policy '{name}' (waf) exclusion '{exclusion}' must be rule[@target] with a target of path, query[:name], header[:Name], cookie[:name], or body[:field].");
        }
    }

    private static bool IsWafExclusion(string? exclusion)
    {
        if (string.IsNullOrWhiteSpace(exclusion))
        {
            return false;
        }

        var at = exclusion.IndexOf('@', StringComparison.Ordinal);
        if (at < 0)
        {
            return true;
        }

        if (at == 0 || at == exclusion.Length - 1)
        {
            return false;
        }

        var target = exclusion[(at + 1)..];
        var colon = target.IndexOf(':', StringComparison.Ordinal);
        var kind = colon < 0 ? target : target[..colon];
        return WafExclusionTargets.Contains(kind) && (colon < 0 || colon < target.Length - 1);
    }

    /// <summary>The override is read by the Plus WAF. Without it, or with the WAF switched off, the policy would do nothing.</summary>
    private static void ValidateWafNeedsPlus(TwpConfig config, List<string> errors)
    {
        if (config.Policies is not { Count: > 0 } policies)
        {
            return;
        }

        var wafEnabled = config.Plus?.Enabled == true && config.Plus.Options is { } options &&
                         options.Any(pair => string.Equals(pair.Key, "waf.enabled", StringComparison.OrdinalIgnoreCase) &&
                                             (string.Equals(pair.Value, "true", StringComparison.OrdinalIgnoreCase) || pair.Value == "1"));
        if (wafEnabled)
        {
            return;
        }

        foreach (var policy in policies.Where(static policy => string.Equals(policy.Kind, "waf", StringComparison.Ordinal)))
        {
            errors.Add($"Policy '{policy.Name}' (waf) needs plus.enabled: true and plus.options waf.enabled: \"true\". The WAF is enforced by Titanium Plus.");
        }
    }

    // Connection-level headers and the ones the proxy owns cannot carry a claim.
    private static readonly HashSet<string> OidcForbiddenClaimHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Content-Length", "Host", "Cookie", "Set-Cookie", "Authorization",
    };

    /// <summary>GeoIP lookup and <c>geo</c> policies are Plus. Without <c>plus.enabled</c> the MMDB never loads.</summary>
    private static void ValidateGeoNeedsPlus(TwpConfig config, List<string> errors)
    {
        if (config.Plus?.Enabled == true)
        {
            return;
        }

        if (config.Policies is { Count: > 0 } policies)
        {
            var anyGeo = false;
            foreach (var policy in policies.Where(static policy => string.Equals(policy.Kind, "geo", StringComparison.Ordinal)))
            {
                anyGeo = true;
                errors.Add($"Policy '{policy.Name}' (geo) needs plus.enabled: true. Country lookup is part of Titanium Plus.");
            }

            if (anyGeo)
            {
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(config.Server?.GeoIpDatabasePath))
        {
            errors.Add("server.geoIpDatabasePath needs plus.enabled: true. Country lookup is part of Titanium Plus.");
        }
    }

    /// <summary>The login is enforced by the Plus module. Without it the policy would refuse every request.</summary>
    private static void ValidateGeoNeedsDatabase(TwpConfig config, List<string> errors)
    {
        if (config.Policies is not { Count: > 0 } policies)
        {
            return;
        }

        if (!policies.Any(static policy => string.Equals(policy.Kind, "geo", StringComparison.Ordinal)))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(config.Server?.GeoIpDatabasePath))
        {
            errors.Add("A geo policy requires server.geoIpDatabasePath.");
        }
    }

    /// <summary>Fleet rate-limit leases need the Plus Redis store; without Plus the scope would silently fall back.</summary>
    private static void ValidateFleetNeedsPlus(TwpConfig config, List<string> errors)
    {
        if (config.Plus?.Enabled == true || config.Policies is not { Count: > 0 } policies)
        {
            return;
        }

        foreach (var policy in policies.Where(static policy =>
                     string.Equals(policy.Kind, RateLimitPolicyKind, StringComparison.Ordinal)
                     && string.Equals(policy.Scope, "fleet", StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add($"Policy '{policy.Name}' (rateLimit) scope fleet needs plus.enabled: true. Fleet leases are part of Titanium Plus.");
        }
    }

    /// <summary>Response cache is a Plus option; <c>cache.enable</c> without <c>plus.enabled</c> must not pass <c>titanium test</c>.</summary>
    private static void ValidateCacheNeedsPlus(TwpConfig config, List<string> errors)
    {
        if (config.Plus?.Enabled == true || config.Plus?.Options is not { Count: > 0 } options)
        {
            return;
        }

        if (!options.Any(static pair =>
                string.Equals(pair.Key, "cache.enable", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(pair.Value, "true", StringComparison.OrdinalIgnoreCase) || pair.Value == "1")))
        {
            return;
        }

        errors.Add("plus.options cache.enable needs plus.enabled: true. The response cache is part of Titanium Plus.");
    }

    /// <summary>
    ///     Active cluster probes are a Plus resilience feature. Passive <c>healthCheck.active</c> without Plus;
    ///     use <c>plus.options resilience.activeHealth</c> when Plus is on for the full resilience path.
    /// </summary>
    private static void ValidateActiveHealthNeedsPlus(TwpConfig config, List<string> errors)
    {
        if (config.Plus?.Enabled == true || config.Clusters is not { Count: > 0 } clusters)
        {
            return;
        }

        foreach (var cluster in clusters.Where(static cluster => cluster.HealthCheck?.Active is { Enabled: true }))
        {
            errors.Add(
                $"Cluster '{cluster.Id}' healthCheck.active needs plus.enabled: true. Active probes are part of Titanium Plus (see plus.options resilience.activeHealth).");
        }
    }

    private static void ValidateCountryList(string name, string field, string? csv, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return;
        }

        var count = 0;
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            count++;
            if (count > 300)
            {
                errors.Add($"Policy '{name}' (geo) {field} has more than 300 country codes.");
                return;
            }

            if (part.Length != 2 || !char.IsAsciiLetter(part[0]) || !char.IsAsciiLetter(part[1]))
            {
                errors.Add($"Policy '{name}' (geo) {field} entry '{part}' must be a two-letter country code.");
            }
        }
    }

    private static void ValidateOidcNeedsPlus(TwpConfig config, List<string> errors)
    {
        if (config.Plus?.Enabled == true || config.Policies is not { Count: > 0 } policies)
        {
            return;
        }

        foreach (var policy in policies.Where(static policy => string.Equals(policy.Kind, "oidc", StringComparison.Ordinal)))
        {
            errors.Add($"Policy '{policy.Name}' (oidc) needs plus.enabled: true. The login is enforced by Titanium Plus.");
        }
    }

    private static void ValidateOidc(RoutePolicyConfig policy, List<string> errors) // NOSONAR S3776 -- OIDC policy validation checks issuer, secrets, and claim wiring together.
    {
        var name = policy.Name;
        if (!IsOidcIssuer(policy.Issuer))
        {
            errors.Add($"Policy '{name}' (oidc) needs issuer, an absolute https URL (http only for a loopback host) without credentials, query, or fragment.");
        }

        if (string.IsNullOrWhiteSpace(policy.ClientId))
        {
            errors.Add($"Policy '{name}' (oidc) needs clientId.");
        }

        if (!string.IsNullOrWhiteSpace(policy.ClientSecretEnv) && !string.IsNullOrWhiteSpace(policy.ClientSecretFile))
        {
            errors.Add($"Policy '{name}' (oidc) sets both clientSecretEnv and clientSecretFile. Set at most one.");
        }

        var hasCookieEnv = !string.IsNullOrWhiteSpace(policy.CookieSecretEnv);
        var hasCookieFile = !string.IsNullOrWhiteSpace(policy.CookieSecretFile);
        if (hasCookieEnv == hasCookieFile)
        {
            errors.Add($"Policy '{name}' (oidc) needs exactly one of cookieSecretEnv or cookieSecretFile (a 32-byte key as base64 or 64 hex digits).");
        }

        ValidateOidcPath(name, "redirectPath", policy.RedirectPath, errors);
        ValidateOidcPath(name, "logoutPath", policy.LogoutPath, errors);
        if (policy.RedirectPath is not null && policy.LogoutPath is not null &&
            string.Equals(policy.RedirectPath, policy.LogoutPath, StringComparison.Ordinal))
        {
            errors.Add($"Policy '{name}' (oidc) redirectPath and logoutPath must differ.");
        }

        if (policy.CookieName is not null && (policy.CookieName.Length is < 1 or > 64 || !IsHeaderToken(policy.CookieName)))
        {
            errors.Add($"Policy '{name}' (oidc) cookieName must be 1-64 token characters.");
        }

        if (policy.SessionTtlSeconds is < 60 or > 2_592_000)
        {
            errors.Add($"Policy '{name}' (oidc) sessionTtlSeconds must be 60-2592000.");
        }

        if (policy.PublicBaseUrl is not null && !IsOrigin(policy.PublicBaseUrl))
        {
            errors.Add($"Policy '{name}' (oidc) publicBaseUrl must be an absolute http or https origin such as https://app.example.com.");
        }

        ValidateOidcList(name, "scopes", policy.Scopes, static v => !HasWhitespace(v), "a scope without spaces", errors);
        ValidateOidcList(name, "allowedEmails", policy.AllowedEmails,
            static v => v.IndexOf('@', StringComparison.Ordinal) > 0 && !HasWhitespace(v), "an e-mail address", errors);
        ValidateOidcList(name, "allowedEmailDomains", policy.AllowedEmailDomains,
            static v => !v.Contains('@', StringComparison.Ordinal) && !HasWhitespace(v), "a domain without @", errors);
        ValidateOidcList(name, "allowedGroups", policy.AllowedGroups, static _ => true, "a group name", errors);
        ValidateOidcList(name, "postLoginRedirectAllowlist", policy.PostLoginRedirectAllowlist,
            static v => IsOrigin(v), "an absolute http or https origin", errors);

        if (policy.GroupsClaim is not null && string.IsNullOrWhiteSpace(policy.GroupsClaim))
        {
            errors.Add($"Policy '{name}' (oidc) groupsClaim must not be empty.");
        }

        if (policy.PassClaims is { } pass)
        {
            foreach (var pair in pass)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                {
                    errors.Add($"Policy '{name}' (oidc) passClaims has an empty claim name.");
                }

                var header = pair.Value?.Trim();
                if (string.IsNullOrEmpty(header) || !IsHeaderToken(header))
                {
                    errors.Add($"Policy '{name}' (oidc) passClaims header '{pair.Value}' is not a header name.");
                }
                else if (OidcForbiddenClaimHeaders.Contains(header))
                {
                    errors.Add($"Policy '{name}' (oidc) passClaims header '{header}' cannot carry a claim.");
                }
            }
        }
    }

    private static bool IsOidcIssuer(string? issuer)
    {
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
    }

    private static bool IsOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) &&
        (uri.AbsolutePath.Length == 0 || uri.AbsolutePath == "/");

    private static bool HasWhitespace(string value) =>
        value.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static void ValidateOidcPath(string policyName, string field, string? path, List<string> errors)
    {
        if (path is null)
        {
            return;
        }

        if (path.Length < 2 || path[0] != '/' || path[1] == '/' || path[1] == '\\' ||
            path.Contains('?', StringComparison.Ordinal) || path.Contains('#', StringComparison.Ordinal) || HasWhitespace(path))
        {
            errors.Add($"Policy '{policyName}' (oidc) {field} must start with a single '/' and carry no query, fragment, or spaces.");
        }
    }

    private static void ValidateOidcList(
        string policyName, string field, IReadOnlyList<string>? values, Func<string, bool> accepts, string expected,
        List<string> errors)
    {
        if (values is null)
        {
            return;
        }

        foreach (var value in values.Where(value => string.IsNullOrWhiteSpace(value) || !accepts(value.Trim())))
        {
            errors.Add($"Policy '{policyName}' (oidc) {field} entry '{value}' must be {expected}.");
        }
    }
    private static void ValidateRateLimit(RoutePolicyConfig policy, List<string> errors) // NOSONAR S3776 -- Rate-limit policy validation checks algorithm, scope, and fleet options together.
    {
        var name = policy.Name;
        if (policy.Key is not null && !IsRateLimitKey(policy.Key))
        {
            errors.Add(
                $"Policy '{name}' (rateLimit) key '{policy.Key}' must be client, forwardedClient, route, header:<Name>, or cookie:<Name>.");
        }

        if (policy.Algorithm is not null && policy.Algorithm is not ("fixedWindow" or "tokenBucket"))
        {
            errors.Add($"Policy '{name}' (rateLimit) algorithm '{policy.Algorithm}' must be fixedWindow or tokenBucket.");
        }

        if (policy.Burst is < 1)
        {
            errors.Add($"Policy '{name}' (rateLimit) burst must be >= 1.");
        }

        if (policy.MaxKeys is < 1000 or > 10_000_000)
        {
            errors.Add($"Policy '{name}' (rateLimit) maxKeys must be 1000-10000000.");
        }

        if (policy.Scope is not null && policy.Scope is not ("node" or "fleet"))
        {
            errors.Add($"Policy '{name}' (rateLimit) scope '{policy.Scope}' must be node or fleet.");
        }

        if (policy.FleetFailMode is not null && policy.FleetFailMode is not ("local" or "open" or "closed"))
        {
            errors.Add($"Policy '{name}' (rateLimit) fleetFailMode '{policy.FleetFailMode}' must be local, open, or closed.");
        }

        if (policy.LocalShare is <= 0 or > 1)
        {
            errors.Add($"Policy '{name}' (rateLimit) localShare must be in (0, 1].");
        }

        var isFleet = string.Equals(policy.Scope, "fleet", StringComparison.OrdinalIgnoreCase);
        if (!isFleet && policy.FleetFailMode is not null)
        {
            errors.Add($"Policy '{name}' (rateLimit) fleetFailMode requires scope: fleet.");
        }

        if (!isFleet && policy.LocalShare is not null)
        {
            errors.Add($"Policy '{name}' (rateLimit) localShare requires scope: fleet.");
        }
    }

    private static bool IsRateLimitKey(string key)
    {
        if (key is "client" or "forwardedClient" or "route")
        {
            return true;
        }

        const int prefixLength = 7;
        return key.Length > prefixLength &&
               (key.StartsWith("header:", StringComparison.Ordinal) ||
                key.StartsWith("cookie:", StringComparison.Ordinal)) &&
               IsHeaderToken(key[prefixLength..]);
    }

    private static void ValidateExtAuth(RoutePolicyConfig policy, List<string> errors)
    {
        var name = policy.Name;
        if (!Uri.TryCreate(policy.Url, UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(url.UserInfo))
        {
            errors.Add($"Policy '{name}' (extAuth) needs url, an absolute http or https URL without credentials.");
        }

        if (policy.Method is not null && !ExtAuthMethods.Contains(policy.Method.Trim().ToUpperInvariant()))
        {
            errors.Add($"Policy '{name}' (extAuth) method '{policy.Method}' must be one of GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS.");
        }

        if (policy.TimeoutMilliseconds is < 1 or > 60_000)
        {
            errors.Add($"Policy '{name}' (extAuth) timeoutMilliseconds must be 1-60000.");
        }

        if (policy.CacheSeconds is < 0)
        {
            errors.Add($"Policy '{name}' (extAuth) cacheSeconds must be >= 0.");
        }

        if (policy.CacheMaxEntries is < 1 or > 1_000_000)
        {
            errors.Add($"Policy '{name}' (extAuth) cacheMaxEntries must be 1-1000000.");
        }

        ValidateExtAuthHeaders(name, "sendHeaders", policy.SendHeaders, rejectReserved: true, errors);
        ValidateExtAuthHeaders(name, "copyResponseHeaders", policy.CopyResponseHeaders, rejectReserved: false, errors);
        ValidateExtAuthHeaders(name, "denyResponseHeaders", policy.DenyResponseHeaders, rejectReserved: false, errors);
    }

    private static void ValidateExtAuthHeaders(
        string policyName, string field, IReadOnlyList<string>? headers, bool rejectReserved, List<string> errors)
    {
        if (headers is null)
        {
            return;
        }

        foreach (var header in headers)
        {
            var trimmed = header?.Trim();
            if (string.IsNullOrEmpty(trimmed) || !IsHeaderToken(trimmed))
            {
                errors.Add($"Policy '{policyName}' (extAuth) {field} entry '{header}' is not a header name.");
            }
            else if (ExtAuthForbiddenHeaders.Contains(trimmed))
            {
                errors.Add($"Policy '{policyName}' (extAuth) {field} entry '{trimmed}' is a connection-level header.");
            }
            else if (rejectReserved && ExtAuthReservedHeaders.Contains(trimmed))
            {
                errors.Add($"Policy '{policyName}' (extAuth) {field} entry '{trimmed}' is set by the proxy.");
            }
        }
    }

    private static bool IsHeaderToken(string value) =>
        value.All(static c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal));

    private static void ValidatePrefixList(string name, string field, string? csv, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return;
        }

        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Where(static part => !CidrPrefix.TryParse(part, out _)))
        {
            errors.Add($"Policy '{name}' {field} entry '{part}' is not an address or CIDR prefix.");
        }
    }

    private static void ValidateRoutes(
        IEnumerable<RouteConfig> routes,
        HashSet<string> clusterIds,
        HashSet<string> policyNames,
        HashSet<string> pluginNames,
        List<string> errors)
    {
        var routeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in routes)
        {
            ValidateRouteIdentity(route, routeIds, clusterIds, errors);
            ValidateRouteMatch(route, errors);
            ValidateRoutePolicies(route, policyNames, errors);
            ValidateRoutePlugins(route, pluginNames, errors);
            ValidateRouteMirror(route, clusterIds, errors);
            ValidateRouteRedirect(route, errors);
            ValidateRouteTransforms(route, errors);
            ValidateRouteLimits(route, errors);
            ValidateRouteCompression(route, errors);
            ValidateRouteGrpcWeb(route, errors);
            ValidateRetry($"routes.{route.Id}.retry", route.Retry, errors);
        }
    }

    private static void ValidateRouteIdentity(RouteConfig route, HashSet<string> routeIds, HashSet<string> clusterIds, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(route.Id))
        {
            errors.Add("Route is missing Id.");
        }
        else if (!routeIds.Add(route.Id))
        {
            errors.Add($"Duplicate route id '{route.Id}'.");
        }

        if (route.Redirect is null && route.DirectResponse is null &&
            (string.IsNullOrWhiteSpace(route.ClusterId) || !clusterIds.Contains(route.ClusterId)))
        {
            errors.Add($"Route '{route.Id}' references unknown cluster '{route.ClusterId}'.");
        }
    }

    private static void ValidateRouteMatch(RouteConfig route, List<string> errors)
    {
        if (route.Match is null)
        {
            errors.Add($"Route '{route.Id}' is missing Match.");
            return;
        }

        ValidateQueryParameters(route, errors);
        ValidateHeaderMatches(route, errors);

        if (route.Match.PathKind == PathMatchKind.Template)
        {
            ValidateTemplate(route, errors);
            return;
        }

        if (route.Match.PathKind == PathMatchKind.Regex && !string.IsNullOrEmpty(route.Match.Path) &&
            !CompilesAsRegex(route.Match.Path))
        {
            errors.Add($"Route '{route.Id}' has a path regex that does not compile.");
        }
    }

    private static void ValidateHeaderMatches(RouteConfig route, List<string> errors)
    {
        if (route.Match.HeaderMatches is not { } entries)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrEmpty(entry.Name))
            {
                errors.Add($"Route '{route.Id}' has a headerMatches entry without a name.");
                continue;
            }

            if (entry.Kind == HeaderMatchKind.Regex && !CompilesAsWholeValueRegex(entry.Value))
            {
                errors.Add($"Route '{route.Id}' headerMatches '{entry.Name}' has a regex that does not compile.");
            }
        }
    }

    private static void ValidateQueryParameters(RouteConfig route, List<string> errors)
    {
        if (route.Match.QueryParameters is not { } entries)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrEmpty(entry.Name))
            {
                errors.Add($"Route '{route.Id}' has a queryParameters entry without a name.");
                continue;
            }

            if (entry.Kind == QueryMatchKind.Regex && !CompilesAsWholeValueRegex(entry.Value))
            {
                errors.Add($"Route '{route.Id}' queryParameters '{entry.Name}' has a regex that does not compile.");
            }
        }
    }

    private static void ValidateRoutePolicies(RouteConfig route, HashSet<string> policyNames, List<string> errors)
    {
        if (route.Policies is null)
        {
            return;
        }

        foreach (var policyName in route.Policies.Where(policyName => !policyNames.Contains(policyName)))
        {
            errors.Add($"Route '{route.Id}' references unknown policy '{policyName}'.");
        }
    }

    private static void ValidateRoutePlugins(RouteConfig route, HashSet<string> pluginNames, List<string> errors)
    {
        if (route.Middleware is not { } names)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add($"Route '{route.Id}' has a middleware entry without a name.");
            }
            else if (!pluginNames.Contains(name))
            {
                errors.Add($"Route '{route.Id}' references unknown plugin '{name}'.");
            }
            else if (!seen.Add(name))
            {
                errors.Add($"Route '{route.Id}' lists plugin '{name}' more than once.");
            }
        }
    }

    /// <summary>
    ///     Checks every <c>plugins</c> entry: a safe unique name, an assembly that exists and loads, a class in it that
    ///     implements the plugin contract at a supported version (checked without running any plugin code), a known
    ///     <c>failMode</c>, and a timeout in range. Returns the names that routes may reference.
    /// </summary>
    private static HashSet<string> ValidatePlugins(IEnumerable<PluginConfig>? plugins, List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (plugins is null)
        {
            return names;
        }

        foreach (var plugin in plugins)
        {
            if (plugin is null)
            {
                errors.Add("plugins has an empty entry.");
                continue;
            }

            var label = string.IsNullOrWhiteSpace(plugin.Name) ? "(unnamed)" : plugin.Name;
            ValidatePluginName(plugin, names, errors);
            ValidatePluginLimits(plugin, label, errors);
            ValidatePluginKind(plugin, label, errors);
        }

        return names;
    }

    private static void ValidatePluginName(PluginConfig plugin, HashSet<string> names, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(plugin.Name))
        {
            errors.Add("A plugin is missing name.");
            return;
        }

        if (plugin.Name.Length > 64 || !plugin.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
        {
            errors.Add($"Plugin '{plugin.Name}': name must be 1 to 64 letters, digits, '.', '_' or '-'.");
        }

        if (!names.Add(plugin.Name))
        {
            errors.Add($"Duplicate plugin name '{plugin.Name}'.");
        }
    }

    private static void ValidatePluginLimits(PluginConfig plugin, string label, List<string> errors)
    {
        if (!string.IsNullOrEmpty(plugin.FailMode) &&
            !string.Equals(plugin.FailMode, "closed", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(plugin.FailMode, "open", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Plugin '{label}': failMode '{plugin.FailMode}' must be 'closed' or 'open'.");
        }

        if (plugin.TimeoutMs is < 1 or > 60_000)
        {
            errors.Add($"Plugin '{label}': timeoutMs must be 1 to 60000.");
        }

        if (plugin.Settings is { } settings && settings.Keys.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add($"Plugin '{label}': settings has an empty key.");
        }
    }

    /// <summary>
    ///     Picks the checks by <c>kind</c>: <c>dotnet</c> (default) probes the assembly; <c>lua</c> and <c>wasm</c> need a
    ///     <c>file</c> that exists and must not set <c>assembly</c> or <c>typeName</c>. The script engine itself is not asked
    ///     here, so a configuration validates on a build that has no engine; the load step reports the missing engine.
    /// </summary>
    private static void ValidatePluginKind(PluginConfig plugin, string label, List<string> errors)
    {
        if (!PluginKinds.IsKnown(plugin.Kind))
        {
            errors.Add($"Plugin '{label}': kind '{plugin.Kind}' must be 'dotnet', 'lua', or 'wasm'.");
            return;
        }

        if (!PluginKinds.IsScript(plugin.Kind))
        {
            ValidateDotNetPlugin(plugin, label, errors);
            return;
        }

        ValidateScriptPlugin(plugin, label, errors);
    }

    private static void ValidateDotNetPlugin(PluginConfig plugin, string label, List<string> errors)
    {
        var scriptOnly = new List<string>();
        if (!string.IsNullOrWhiteSpace(plugin.File)) scriptOnly.Add("file");
        if (!string.IsNullOrWhiteSpace(plugin.VmId)) scriptOnly.Add("vmId");
        if (!string.IsNullOrWhiteSpace(plugin.BodyMode)) scriptOnly.Add("bodyMode");
        if (plugin.CalloutHosts is { Count: > 0 }) scriptOnly.Add("calloutHosts");
        if (plugin.Limits is not null) scriptOnly.Add("limits");
        if (scriptOnly.Count > 0)
        {
            errors.Add($"Plugin '{label}': {string.Join(", ", scriptOnly)} only apply to kind 'lua' or 'wasm', not 'dotnet'.");
        }

        ValidatePluginAssembly(plugin, label, errors);
    }

    private static void ValidateScriptPlugin(PluginConfig plugin, string label, List<string> errors)
    {
        var kind = PluginKinds.Normalize(plugin.Kind);
        if (!string.IsNullOrWhiteSpace(plugin.Assembly) || !string.IsNullOrWhiteSpace(plugin.TypeName))
        {
            errors.Add($"Plugin '{label}': assembly and typeName only apply to kind 'dotnet', not '{kind}'.");
        }

        if (string.IsNullOrWhiteSpace(plugin.File))
        {
            errors.Add($"Plugin '{label}' is missing file (kind '{kind}').");
        }
        else if (!File.Exists(Path.GetFullPath(plugin.File)))
        {
            errors.Add($"Plugin '{label}': file '{plugin.File}' does not exist.");
        }

        if (!string.IsNullOrEmpty(plugin.VmId) &&
            (plugin.VmId.Length > 64 || !plugin.VmId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')))
        {
            errors.Add($"Plugin '{label}': vmId must be 1 to 64 letters, digits, '.', '_' or '-'.");
        }

        if (plugin.CalloutHosts is { } hosts && hosts.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add($"Plugin '{label}': calloutHosts has an empty entry.");
        }

        if (plugin.Limits is { } limits)
        {
            ValidatePluginScriptLimits(limits, label, errors);
        }
    }

    private static void ValidatePluginScriptLimits(PluginLimitsConfig limits, string label, List<string> errors)
    {
        (string Name, long? Value)[] values =
        [
            ("memoryMb", limits.MemoryMb),
            ("maxInstructions", limits.MaxInstructions),
            ("fuel", limits.Fuel),
            ("poolSize", limits.PoolSize),
            ("calloutConcurrency", limits.CalloutConcurrency),
            ("bufferedBodyBytes", limits.BufferedBodyBytes),
            ("sharedDataBytes", limits.SharedDataBytes),
            ("queueBytes", limits.QueueBytes),
            ("epochDeadlineMs", limits.EpochDeadlineMs),
        ];
        foreach (var (name, value) in values)
        {
            if (value is < 1)
            {
                errors.Add($"Plugin '{label}': limits.{name} must be 1 or more.");
            }
        }
    }

    private static void ValidatePluginAssembly(PluginConfig plugin, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(plugin.Assembly))
        {
            errors.Add($"Plugin '{label}' is missing assembly.");
            return;
        }

        var problem = PluginTypeResolver.Probe(plugin.Assembly, plugin.TypeName);
        if (problem is not null)
        {
            errors.Add($"Plugin '{label}': {problem}.");
        }
    }

    private static void ValidateRouteMirror(RouteConfig route, HashSet<string> clusterIds, List<string> errors)
    {
        if (route.Mirror is not { } mirror)
        {
            return;
        }

        if (!clusterIds.Contains(mirror.ClusterId))
        {
            errors.Add($"Route '{route.Id}' mirrors to unknown cluster '{mirror.ClusterId}'.");
        }

        if (mirror.SamplePercent is < 0 or > 100)
        {
            errors.Add($"Route '{route.Id}' mirror samplePercent must be 0-100.");
        }

        if (mirror.MaxConcurrency is < 1 or > 16)
        {
            errors.Add($"Route '{route.Id}' mirror maxConcurrency must be 1-16.");
        }

        if (mirror.MaxBodyBytes is < 0 or > MirrorConfig.MaxAllowedBodyBytes)
        {
            errors.Add($"Route '{route.Id}' mirror maxBodyBytes must be 0-{MirrorConfig.MaxAllowedBodyBytes}.");
        }
    }

    private static void ValidateRouteRedirect(RouteConfig route, List<string> errors)
    {
        if (route.Redirect is not { } redirect)
        {
            return;
        }

        if (redirect.Status is < 300 or > 399)
        {
            errors.Add($"Route '{route.Id}' redirect status {redirect.Status} is not a 3xx code.");
        }

        if (redirect.ReplacePrefixTo is not null && redirect.ReplacePrefixFrom is null)
        {
            errors.Add($"Route '{route.Id}' redirect replacePrefixTo needs replacePrefixFrom.");
        }

        ValidateRedirectPrefix(route.Id, "replacePrefixFrom", redirect.ReplacePrefixFrom, errors);
        ValidateRedirectPrefix(route.Id, "replacePrefixTo", redirect.ReplacePrefixTo, errors);
        if (!string.IsNullOrEmpty(redirect.Path) &&
            (redirect.ReplacePrefixFrom is not null || redirect.ReplacePrefixTo is not null))
        {
            errors.Add($"Route '{route.Id}' redirect path cannot be combined with replacePrefixFrom or replacePrefixTo.");
        }
    }

    /// <summary>Empty is the root. Otherwise a path that starts with / and has no trailing slash, query, fragment, whitespace, or control characters.</summary>
    private static void ValidateRedirectPrefix(string routeId, string name, string? value, List<string> errors)
    {
        if (value is null || value.Length == 0)
        {
            return;
        }

        var ok = value[0] == '/' && value[^1] != '/';
        for (var i = 0; ok && i < value.Length; i++)
        {
            var ch = value[i];
            if (ch is '?' or '#' or ' ' or '\t' or '\r' or '\n' || char.IsControl(ch))
            {
                ok = false;
            }
        }

        if (!ok)
        {
            errors.Add($"Route '{routeId}' redirect {name} must be empty or a path that starts with \"/\" and has no trailing slash, query, fragment, whitespace, or control characters.");
        }
    }

    private static void ValidateRouteTransforms(RouteConfig route, List<string> errors)
    {
        if (route.Transforms is null)
        {
            return;
        }

        foreach (var transform in route.Transforms)
        {
            if (!TransformKinds.TryGetRequiredParameters(transform.Kind, out var required))
            {
                errors.Add($"Route '{route.Id}' has unknown transform kind '{transform.Kind}'.");
                continue;
            }

            foreach (var name in required.Where(name => transform.Parameters is null || !transform.Parameters.ContainsKey(name)))
            {
                errors.Add($"Route '{route.Id}' transform '{transform.Kind}' requires parameter '{name}'.");
            }
        }
    }

    private static void ValidateRouteLimits(RouteConfig route, List<string> errors)
    {
        var limits = route.Limits;
        if (limits is null)
        {
            return;
        }

        RequirePositiveIfSet(limits.RequestTimeoutSeconds, $"routes.{route.Id}.limits.requestTimeoutSeconds", errors);
        RequirePositiveIfSet(limits.IdleTimeoutSeconds, $"routes.{route.Id}.limits.idleTimeoutSeconds", errors);
        RequirePositiveIfSet(limits.MaxBufferedBodyBytes, $"routes.{route.Id}.limits.maxBufferedBodyBytes", errors);
        RequirePositiveIfSet(limits.MaxWebSocketFramePayloadBytes, $"routes.{route.Id}.limits.maxWebSocketFramePayloadBytes", errors);
    }

    private static void ValidateListenerOverlaps(TwpConfig config, List<string> errors)
    {
        var bound = CollectBoundListeners(config.Listeners ?? []);
        ReportListenerPairOverlaps(errors, bound);
        ReportServicePortOverlaps(config, errors, bound);
    }

    private static List<(int Index, string Protocol, string Host, int Port)> CollectBoundListeners(
        IList<ListenerConfig> listeners)
    {
        var bound = new List<(int Index, string Protocol, string Host, int Port)>();
        for (var i = 0; i < listeners.Count; i++)
        {
            var listener = listeners[i];
            if (listener.Port == 0)
            {
                continue;
            }

            bound.Add((i, ListenerTransport(listener), NormalizeBindHost(listener.Host), listener.Port));
        }

        return bound;
    }

    private static string ListenerTransport(ListenerConfig listener) =>
        IsUdpListener(listener) || string.Equals(listener.Type, "quic", StringComparison.OrdinalIgnoreCase)
            ? "udp"
            : "tcp";

    private static void ReportListenerPairOverlaps(
        List<string> errors,
        List<(int Index, string Protocol, string Host, int Port)> bound)
    {
        for (var a = 0; a < bound.Count; a++)
        {
            for (var b = a + 1; b < bound.Count; b++)
            {
                if (!ListenersConflict(bound[a], bound[b]))
                {
                    continue;
                }

                errors.Add(
                    $"Listener port {bound[a].Port} (listeners[{bound[a].Index}]) conflicts with listeners[{bound[b].Index}]: both bind {bound[a].Protocol} on overlapping addresses.");
            }
        }
    }

    private static bool ListenersConflict(
        (int Index, string Protocol, string Host, int Port) left,
        (int Index, string Protocol, string Host, int Port) right) =>
        left.Protocol == right.Protocol
        && left.Port == right.Port
        && BindHostsOverlap(left.Host, right.Host);

    private static void ReportServicePortOverlaps(
        TwpConfig config,
        List<string> errors,
        List<(int Index, string Protocol, string Host, int Port)> bound)
    {
        if (config.Server?.Admin is { Enabled: true } admin && admin.Port is > 0)
        {
            ReportTcpServiceOverlap(errors, bound, "server.admin", NormalizeBindHost(admin.Host ?? LoopbackIPv4), admin.Port.Value);
        }

        if (config.Server?.Metrics is { Enabled: true } metrics && (metrics.Port ?? 9464) > 0)
        {
            ReportTcpServiceOverlap(errors, bound, "server.metrics", NormalizeBindHost(metrics.Host ?? LoopbackIPv4), metrics.Port ?? 9464);
        }

        if (config.Plus is { Enabled: true } plus && (plus.ControlPlane?.Port ?? 9080) > 0)
        {
            ReportTcpServiceOverlap(
                errors,
                bound,
                "plus.controlPlane",
                NormalizeBindHost(plus.ControlPlane?.Host ?? LoopbackIPv4),
                plus.ControlPlane?.Port ?? 9080);
        }
    }

    private static void ReportTcpServiceOverlap(
        List<string> errors,
        List<(int Index, string Protocol, string Host, int Port)> listeners,
        string key,
        string host,
        int port)
    {
        foreach (var listener in listeners)
        {
            if (listener.Protocol == "tcp" && listener.Port == port && BindHostsOverlap(listener.Host, host))
            {
                errors.Add(
                    $"{key} port {port} conflicts with listeners[{listener.Index}]: both bind tcp on overlapping addresses.");
            }
        }
    }

    private static string NormalizeBindHost(string? host)
    {
        var trimmed = (host ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed is "*" or "0.0.0.0" or "::" or "[::]")
        {
            return "*";
        }

        if (trimmed.Equals(LocalhostHostName, StringComparison.OrdinalIgnoreCase) || trimmed == LoopbackIPv4)
        {
            return LoopbackIPv4;
        }

        return trimmed.Trim('[', ']');
    }

    private static bool BindHostsOverlap(string left, string right) =>
        left == "*" || right == "*" || string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static void ValidateListeners(
        IEnumerable<ListenerConfig> listeners, HashSet<string> clusterIds, List<string> errors)
    {
        foreach (var listener in listeners)
        {
            ValidateListenerBounds(listener, errors);
            ValidatePassthrough(listener, clusterIds, errors);
            ValidateMasqueListener(listener, errors);
            ValidateWebTransportListener(listener, errors);
            ValidateUdpListener(listener, clusterIds, errors);
            ValidateClientCertificate(listener, errors);
            ValidateTrustedProxySources(listener, errors);
        }
    }

    private static bool IsUdpListener(ListenerConfig listener) =>
        string.Equals(listener.Type, "udp", StringComparison.OrdinalIgnoreCase);

    private static void ValidateUdpListener(ListenerConfig listener, HashSet<string> clusterIds, List<string> errors) // NOSONAR S3776 -- UDP listener validation checks relay targets, limits, and stray HTTP fields together.
    {
        var prefix = $"Listener port {listener.Port}:";
        if (!IsUdpListener(listener))
        {
            var stray = listener.ClusterId is not null
                        || listener.MaxSessions is not null
                        || listener.MaxSessionsPerClient is not null
                        || listener.MaxDatagramBytes is not null
                        || listener.MaxDatagramsPerSecondPerClient is not null
                        || listener.SessionAffinity is not null;
            if (stray)
            {
                errors.Add(
                    $"{prefix} clusterId, maxSessions, maxSessionsPerClient, maxDatagramBytes, maxDatagramsPerSecondPerClient, and sessionAffinity apply only to type: udp.");
            }

            return;
        }

        var hasCluster = !string.IsNullOrWhiteSpace(listener.ClusterId);
        var hasForward = !string.IsNullOrWhiteSpace(listener.ForwardHost);
        if (hasCluster == hasForward)
        {
            errors.Add($"{prefix} a udp listener needs exactly one of clusterId or forwardHost.");
        }

        if (hasCluster && !clusterIds.Contains(listener.ClusterId!))
        {
            errors.Add($"{prefix} clusterId '{listener.ClusterId}' is not a defined cluster.");
        }

        if (hasForward && listener.ForwardPort is not (>= 1 and <= 65535))
        {
            errors.Add($"{prefix} a udp listener with forwardHost needs forwardPort between 1 and 65535.");
        }

        if (hasCluster && listener.ForwardPort is not null)
        {
            errors.Add($"{prefix} forwardPort applies only with forwardHost.");
        }

        if (hasForward && listener.ForwardPort == listener.Port && IsSelfAddress(listener.ForwardHost!, listener.Host))
        {
            errors.Add($"{prefix} forwardHost and forwardPort point back at this listener.");
        }

        if (!string.IsNullOrWhiteSpace(listener.Host) && listener.Host != "*"
            && !System.Net.IPAddress.TryParse(listener.Host, out _))
        {
            errors.Add($"{prefix} a udp listener's host must be an IP address (0.0.0.0, ::, or a specific address).");
        }

        if (listener.IdleTimeoutSeconds is not null and not (>= 1 and <= 86400))
        {
            errors.Add($"{prefix} a udp listener's idleTimeoutSeconds must be between 1 and 86400.");
        }

        AddUnless(errors, listener.Port, "maxSessions must be positive.", listener.MaxSessions is <= 0);
        AddUnless(errors, listener.Port, "maxSessions must be at most 1000000.", listener.MaxSessions is > 1_000_000);
        AddUnless(errors, listener.Port, "maxSessionsPerClient must be positive.", listener.MaxSessionsPerClient is <= 0);
        AddUnless(
            errors,
            listener.Port,
            "maxSessionsPerClient must not exceed maxSessions.",
            listener.MaxSessions is int total && listener.MaxSessionsPerClient is int perClient && perClient > total);
        AddUnless(errors, listener.Port, "maxDatagramBytes must be between 1 and 65507.", listener.MaxDatagramBytes is <= 0 or > 65507);
        AddUnless(
            errors,
            listener.Port,
            "maxDatagramsPerSecondPerClient must be between 1 and 10000000.",
            listener.MaxDatagramsPerSecondPerClient is <= 0 or > 10_000_000);

        if (!string.IsNullOrWhiteSpace(listener.SessionAffinity)
            && !listener.SessionAffinity.Equals("clientEndpoint", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{prefix} sessionAffinity '{listener.SessionAffinity}' is not clientEndpoint.");
        }

        if (listener.AcceptProxyProtocol || string.Equals(listener.SendProxyProtocol, "v2", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{prefix} PROXY protocol is not supported on a udp listener.");
        }

        if (listener.DecryptSsl || listener.Passthrough || (listener.SniRoutes?.Count ?? 0) > 0
            || !string.IsNullOrEmpty(listener.SniDefaultClusterId) || listener.Masque is not null
            || listener.EnableHttp2 is not null || listener.EnableHttp3 is not null || listener.AltSvc is not null
            || !string.IsNullOrWhiteSpace(listener.ClientCertificateMode))
        {
            errors.Add(
                $"{prefix} a udp listener has no HTTP, TLS, passthrough, or MASQUE settings (decryptSsl, passthrough, sniRoutes, masque, enableHttp2, enableHttp3, altSvc, clientCertificateMode).");
        }
    }

    private static bool IsSelfAddress(string forwardHost, string? listenerHost)
    {
        var bound = string.IsNullOrWhiteSpace(listenerHost) || listenerHost is "*" ? "0.0.0.0" : listenerHost;
        var loopback = forwardHost is LoopbackIPv4 or LoopbackIPv6 or LocalhostHostName;
        return string.Equals(forwardHost, bound, StringComparison.OrdinalIgnoreCase)
               || (loopback && bound is "0.0.0.0" or "::" or LoopbackIPv4 or LoopbackIPv6 or LocalhostHostName);
    }

    private static void ValidateListenerBounds(ListenerConfig listener, List<string> errors)
    {
        if (listener.Port is < 1 or > 65535)
        {
            errors.Add($"Listener port {listener.Port} is out of range.");
        }

        if (!string.IsNullOrWhiteSpace(listener.Type) && !KnownListenerTypes.Contains(listener.Type))
        {
            errors.Add($"Listener type '{listener.Type}' is unknown (explicit, explicit-quic, transparent, transparent-quic, socks, quic, masque, udp, webtransport).");
        }

        if (listener.MaxCachedConnections is <= 0)
        {
            errors.Add($"Listener port {listener.Port}: maxCachedConnections must be positive.");
        }

        if (listener.MaxConcurrentClients is <= 0)
        {
            errors.Add($"Listener port {listener.Port}: maxConcurrentClients must be positive.");
        }

        if (listener.HandshakeTimeoutSeconds is < 0)
        {
            errors.Add($"Listener port {listener.Port}: handshakeTimeoutSeconds must be >= 0.");
        }

        if (listener.IdleTimeoutSeconds is < 0)
        {
            errors.Add($"Listener port {listener.Port}: idleTimeoutSeconds must be >= 0.");
        }

        if (listener.AltSvc?.Port is < 1 or > 65535)
        {
            errors.Add($"Listener port {listener.Port}: altSvc.port must be between 1 and 65535.");
        }

        if (listener.AltSvc?.MaxAgeSeconds is < 1 or > 31536000)
        {
            errors.Add($"Listener port {listener.Port}: altSvc.maxAgeSeconds must be between 1 and 31536000.");
        }
    }

    private static void ValidatePassthrough(ListenerConfig listener, HashSet<string> clusterIds, List<string> errors) // NOSONAR S3776 -- Passthrough validation walks SNI routes, PROXY protocol, and cluster references together.
    {
        var prefix = $"Listener port {listener.Port}:";
        var routes = listener.SniRoutes ?? [];
        var hasDefault = !string.IsNullOrWhiteSpace(listener.SniDefaultClusterId);
        var usesSni = routes.Count > 0 || hasDefault;

        if (listener.TerminateTls && listener.DecryptSsl)
        {
            errors.Add($"{prefix} terminateTls and decryptSsl: true are mutually exclusive.");
        }

        if (usesSni)
        {
            if (!listener.Passthrough)
            {
                errors.Add($"{prefix} sniRoutes and sniDefaultClusterId require passthrough: true.");
            }

            if (listener.DecryptSsl)
            {
                errors.Add($"{prefix} sniRoutes and sniDefaultClusterId require decryptSsl: false (the proxy reads the ClientHello but never decrypts).");
            }

            if (!IsTransparentListener(listener))
            {
                errors.Add($"{prefix} sniRoutes and sniDefaultClusterId apply only to transparent listeners.");
            }
        }
        else if (listener.Passthrough && string.IsNullOrEmpty(listener.ForwardHost))
        {
            errors.Add($"{prefix} passthrough needs sniRoutes, sniDefaultClusterId, or forwardHost.");
        }

        if (hasDefault && !clusterIds.Contains(listener.SniDefaultClusterId!))
        {
            errors.Add($"{prefix} sniDefaultClusterId '{listener.SniDefaultClusterId}' is not a defined cluster.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < routes.Count; i++)
        {
            var route = routes[i];
            var name = route.ServerName?.Trim();
            if (!IsValidSniPattern(name))
            {
                errors.Add($"{prefix} sniRoutes[{i}].serverName '{route.ServerName}' must be an exact host name or one leading '*.' label followed by a suffix.");
            }
            else if (!seen.Add(name!))
            {
                errors.Add($"{prefix} sniRoutes[{i}].serverName '{name}' is listed twice.");
            }

            if (string.IsNullOrWhiteSpace(route.ClusterId))
            {
                errors.Add($"{prefix} sniRoutes[{i}].clusterId is required.");
            }
            else if (!clusterIds.Contains(route.ClusterId))
            {
                errors.Add($"{prefix} sniRoutes[{i}].clusterId '{route.ClusterId}' is not a defined cluster.");
            }
        }

        if (listener.SniReadTimeoutSeconds is < 1 or > 60)
        {
            errors.Add($"{prefix} sniReadTimeoutSeconds must be between 1 and 60.");
        }

        if (!string.IsNullOrWhiteSpace(listener.SendProxyProtocol))
        {
            if (!listener.SendProxyProtocol.Equals("none", StringComparison.OrdinalIgnoreCase)
                && !listener.SendProxyProtocol.Equals("v2", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{prefix} sendProxyProtocol '{listener.SendProxyProtocol}' is not none or v2.");
            }
            else if (!listener.Passthrough && listener.SendProxyProtocol.Equals("v2", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{prefix} sendProxyProtocol v2 requires passthrough: true.");
            }
        }
    }

    /// <summary>An exact DNS-style name, or <c>*.</c> followed by a suffix with no further wildcard.</summary>
    private static bool IsValidSniPattern(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        var host = pattern.StartsWith("*.", StringComparison.Ordinal) ? pattern[2..] : pattern;
        if (host.Length == 0 || host.Length > 253 || host.StartsWith('.') || host.EndsWith('.') || host.Contains(".."))
        {
            return false;
        }

        return host.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');
    }

    private static void ValidateMasqueListener(ListenerConfig listener, List<string> errors)
    {
        if (string.Equals(listener.Type, "masque", StringComparison.OrdinalIgnoreCase)
            && listener.Masque?.RequireAuth != false
            && listener.Masque?.Credentials is not { Count: > 0 })
        {
            errors.Add(
                $"Listener port {listener.Port}: masque listener requires credentials or requireAuth: false.");
        }

        if (listener.AcceptConnectUdp
            && listener.Masque?.RequireAuth != false
            && listener.Masque?.Credentials is not { Count: > 0 })
        {
            errors.Add(
                $"Listener port {listener.Port}: acceptConnectUdp requires credentials or masque.requireAuth: false.");
        }

        if (listener.Masque is not { } masque)
        {
            return;
        }

        ValidateMasquePortsAndLimits(listener, masque, errors);
        if (masque.Credentials is not { } credentials)
        {
            return;
        }

        var seenUsers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var credential in credentials)
        {
            if (string.IsNullOrWhiteSpace(credential.Username) || string.IsNullOrWhiteSpace(credential.PasswordEnv))
            {
                errors.Add($"Listener port {listener.Port}: masque credential requires username and passwordEnv.");
                continue;
            }

            if (!seenUsers.Add(credential.Username))
            {
                errors.Add($"Listener port {listener.Port}: masque credential username '{credential.Username}' is duplicated.");
            }
        }
    }

    private static void ValidateMasquePortsAndLimits(ListenerConfig listener, MasqueListenerConfig masque, List<string> errors)
    {
        if (masque.AllowedPorts is { } ports)
        {
            if (ports.Length == 0)
            {
                errors.Add($"Listener port {listener.Port}: masque.allowedPorts must not be empty.");
            }

            foreach (var allowed in ports.Where(allowed => allowed is < 1 or > 65535))
            {
                errors.Add($"Listener port {listener.Port}: masque.allowedPorts contains {allowed}.");
            }
        }

        if (masque.MaxTunnels is int maxTunnels && masque.MaxTunnelsPerClient is int perClient && perClient > maxTunnels)
        {
            errors.Add($"Listener port {listener.Port}: masque.maxTunnelsPerClient must not exceed maxTunnels.");
        }

        AddUnless(errors, listener.Port, "masque.maxDatagramsPerSecond must be at most 1000000.", masque.MaxDatagramsPerSecond is > 1_000_000);
        AddUnless(errors, listener.Port, "masque.maxBytesPerSecond must be at most 1073741824.", masque.MaxBytesPerSecond is > 1_073_741_824);
        AddUnless(errors, listener.Port, "masque.maxTunnels must be positive.", masque.MaxTunnels is <= 0);
        AddUnless(errors, listener.Port, "masque.maxTunnelsPerClient must be positive.", masque.MaxTunnelsPerClient is <= 0);
        AddUnless(errors, listener.Port, "masque.idleTimeoutSeconds must be positive.", masque.IdleTimeoutSeconds is <= 0);
        AddUnless(errors, listener.Port, "masque.maxDatagramsPerSecond must be positive.", masque.MaxDatagramsPerSecond is <= 0);
        AddUnless(errors, listener.Port, "masque.maxBytesPerSecond must be positive.", masque.MaxBytesPerSecond is <= 0);
    }

    private static void ValidateWebTransportListener(ListenerConfig listener, List<string> errors)
    {
        var isWebTransport = string.Equals(listener.Type, "webtransport", StringComparison.OrdinalIgnoreCase);
        if (!isWebTransport)
        {
            if (listener.WebTransport is not null)
            {
                errors.Add($"Listener port {listener.Port}: webtransport settings require type: webtransport.");
            }

            return;
        }

        if (listener.WebTransport?.RequireAuth != false && listener.WebTransport?.Credentials is not { Count: > 0 })
        {
            errors.Add($"Listener port {listener.Port}: webtransport listener requires credentials or requireAuth: false.");
        }

        if (string.IsNullOrWhiteSpace(listener.WebTransport?.OriginHost))
        {
            errors.Add($"Listener port {listener.Port}: webtransport listener requires originHost.");
        }

        if (listener.WebTransport?.OriginPort is <= 0 or > 65535)
        {
            errors.Add($"Listener port {listener.Port}: webtransport.originPort is out of range.");
        }

        if (listener.WebTransport?.MaxSessions is <= 0)
        {
            errors.Add($"Listener port {listener.Port}: webtransport.maxSessions must be positive.");
        }

        if (listener.WebTransport?.MaxSessionsPerClient is <= 0)
        {
            errors.Add($"Listener port {listener.Port}: webtransport.maxSessionsPerClient must be positive.");
        }
    }

    private static void AddUnless(List<string> errors, int port, string message, bool failed)
    {
        if (failed)
        {
            errors.Add($"Listener port {port}: {message}");
        }
    }

    private static void ValidateClientCertificate(ListenerConfig listener, List<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(listener.ClientCertificateMode)
            && !listener.ClientCertificateMode.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !listener.ClientCertificateMode.Equals(AllowValue, StringComparison.OrdinalIgnoreCase)
            && !listener.ClientCertificateMode.Equals("require", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(
                $"Listener port {listener.Port}: clientCertificateMode '{listener.ClientCertificateMode}' is not none, allow, or require.");
        }

        if ((IsClientCertificateModeSet(listener.ClientCertificateMode)
                || !string.IsNullOrWhiteSpace(listener.ClientCertificateCaPath))
            && !IsTransparentListener(listener))
        {
            errors.Add(
                $"Listener port {listener.Port}: clientCertificateMode and clientCertificateCaPath apply only to transparent listeners.");
        }

        if (string.IsNullOrWhiteSpace(listener.ClientCertificateCaPath))
        {
            return;
        }

        if (!string.Equals(listener.ClientCertificateMode, AllowValue, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(listener.ClientCertificateMode, "require", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Listener port {listener.Port}: clientCertificateCaPath requires clientCertificateMode allow or require.");
        }

        if (!File.Exists(listener.ClientCertificateCaPath))
        {
            errors.Add($"Listener port {listener.Port}: clientCertificateCaPath '{listener.ClientCertificateCaPath}' was not found.");
            return;
        }

        try
        {
            var roots = ClientCertificateAuthorityFiles.Load(listener.ClientCertificateCaPath);
            if (roots.Count == 0)
            {
                errors.Add($"Listener port {listener.Port}: clientCertificateCaPath contains no certificates.");
            }
        }
        catch (Exception ex)
        {
            errors.Add($"Listener port {listener.Port}: clientCertificateCaPath does not parse ({ex.Message}).");
        }
    }

    private static void ValidateTrustedProxySources(ListenerConfig listener, List<string> errors)
    {
        if (listener.TrustedProxyProtocolSources is not { Count: > 0 } sources)
        {
            return;
        }

        foreach (var source in sources.Where(static source => !CidrPrefix.TryParse(source, out _)))
        {
            errors.Add($"Listener port {listener.Port}: trustedProxyProtocolSources '{source}' is not a CIDR prefix.");
        }
    }

    /// <summary>Same engine options the matcher uses, so what loads is what matches.</summary>
    private static bool CompilesAsRegex(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        try
        {
            _ = new System.Text.RegularExpressions.Regex(
                pattern,
                System.Text.RegularExpressions.RegexOptions.NonBacktracking |
                System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(250));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Same two-step check the matcher uses: the pattern must compile alone and as ^(?:pattern)$.</summary>
    private static bool CompilesAsWholeValueRegex(string? pattern) =>
        pattern is not null &&
        (pattern.Length == 0 || CompilesAsRegex(pattern)) &&
        CompilesAsRegex("^(?:" + pattern + ")$");

    private static void ValidateTemplate(RouteConfig route, List<string> errors)
    {
        var path = route.Match?.Path;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length < 2 || part[0] != '{' || part[^1] != '}')
            {
                continue;
            }

            var inner = part[1..^1];
            var colon = inner.IndexOf(':');
            if (colon < 0 || colon == inner.Length - 1)
            {
                continue;
            }

            var constraint = inner[(colon + 1)..];
            var known = constraint is "int" or "guid" or "alpha" ||
                        (constraint.StartsWith("regex(", StringComparison.Ordinal) && constraint.EndsWith(')'));
            if (!known)
            {
                errors.Add($"Route '{route.Id}' has unknown template constraint '{constraint}'.");
            }
            else if (constraint.StartsWith("regex(", StringComparison.Ordinal) && !CompilesAsRegex(constraint[6..^1]))
            {
                errors.Add($"Route '{route.Id}' template constraint '{constraint}' does not compile.");
            }
        }
    }

    private static void ValidateManagedOnlyFeatures(TwpConfig config, List<string> errors)
    {
        // Omitted managedTls and managedStack follow the library default, which is on.
        bool managedTls = config.Server?.ManagedTls ?? config.Server?.ManagedStack ?? true;
        foreach (ClusterConfig cluster in config.Clusters ?? [])
        {
            string? profile = cluster.HttpClient?.Fingerprint;
            if (string.IsNullOrWhiteSpace(profile))
            {
                continue;
            }

            if (!profile.Equals("chrome", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Cluster '{cluster.Id}' httpClient.fingerprint '{profile}' is unknown. The known profile is chrome.");
                continue;
            }

            if (!managedTls)
            {
                errors.Add(new ManagedStackRequiredException("Upstream fingerprint evasion", "UseManagedTlsStack").Message);
            }

            string? fips = Titanium.Tls.FipsEnvironment.ManagedStackRefusal(true, config.Server?.ManagedStackFipsOverride == true);
            if (fips is not null)
            {
                errors.Add(fips + " Upstream fingerprint evasion will not match a browser under the FIPS-approved algorithm set.");
            }
        }
    }

    private static void ValidateServer(ServerConfig? server, List<string> errors)
    {
        if (server is null)
        {
            return;
        }

        // An explicit true in the file is refused under FIPS without an override.
        // An omitted key is the library default and is not an explicit request; Start falls back instead.
        bool managedRequested = server.ManagedStack == true || server.ManagedTls == true || server.ManagedQuic == true;
        string? fipsRefusal = Titanium.Tls.FipsEnvironment.ManagedStackRefusal(
            managedRequested, server.ManagedStackFipsOverride == true);
        if (fipsRefusal is not null)
        {
            errors.Add(fipsRefusal);
        }

        if (!string.IsNullOrWhiteSpace(server.Profile) && !KnownProfiles.Contains(server.Profile))
        {
            errors.Add($"server.profile '{server.Profile}' is unknown (Balanced, LegacyCompatible, PublicFacing).");
        }

        if (!string.IsNullOrWhiteSpace(server.OriginHttpVersionPolicy) &&
            !server.OriginHttpVersionPolicy.Equals("PreserveClientVersion", StringComparison.OrdinalIgnoreCase) &&
            !server.OriginHttpVersionPolicy.Equals("NormalizeToHttp11", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"server.originHttpVersionPolicy '{server.OriginHttpVersionPolicy}' is unknown.");
        }

        ValidateServerTransport(server, errors);
        ValidateDecryptBypass(server, errors);
        ValidateForwardedHeaders(server.ForwardedHeaders, errors);
        ValidateTls(server.Tls, errors);
        ValidateTimeouts(server.Timeouts, errors);
        ValidatePooling(server.Pooling, errors);
        ValidateLimits(server.Limits, errors);
        ValidatePolicyModes(server.PolicyModes, errors);
        ValidateUpstream(server.Upstream, errors);
        ValidateCertificateManager(server.CertificateManager, errors);
        ValidateAccessLog(server.AccessLog, errors);
        ValidateMetrics(server.Metrics, errors);
        ValidateTelemetry(server.Telemetry, errors);
        ValidateAdmin(server.Admin, errors);
        ValidateResponseCompression(server.ResponseCompression, errors);
        ValidateRequestDecompression(server.RequestDecompression, errors);
    }

    private static void ValidateServerTransport(ServerConfig server, List<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(server.LinuxTransport)
            && (!Enum.TryParse<LinuxTransportMode>(server.LinuxTransport.Trim(), ignoreCase: true, out LinuxTransportMode linuxTransport)
                || !Enum.IsDefined(linuxTransport)))
        {
            errors.Add($"server.linuxTransport '{server.LinuxTransport}' is unknown (Auto, Epoll, IoUring, NetworkStream).");
        }

        if (server.IoUringShards is int ioUringShards && ioUringShards is < 1 or > 16)
        {
            errors.Add($"server.ioUringShards {ioUringShards} is outside 1..16.");
        }

        if (server.IoUringBuffers is int ioUringBuffers && ioUringBuffers is < 8 or > 4096)
        {
            errors.Add($"server.ioUringBuffers {ioUringBuffers} is outside 8..4096.");
        }

        if (!string.IsNullOrWhiteSpace(server.CheckCertificateRevocation) &&
            !Enum.TryParse(typeof(System.Security.Cryptography.X509Certificates.X509RevocationMode),
                server.CheckCertificateRevocation, ignoreCase: true, out _))
        {
            errors.Add($"server.checkCertificateRevocation '{server.CheckCertificateRevocation}' is unknown.");
        }

        if (!string.IsNullOrWhiteSpace(server.DnsServerEndPoint) && !TryParseIpEndPoint(server.DnsServerEndPoint))
            errors.Add($"server.dnsServerEndPoint '{server.DnsServerEndPoint}' is not a host:port address.");
    }

    private static void ValidateDecryptBypass(ServerConfig server, List<string> errors)
    {
        if (server.DecryptFailureBypassTtlMinutes is <= 0)
            errors.Add("server.decryptFailureBypassTtlMinutes must be positive.");
        if (server.DecryptFailureBypassMaxEntries is <= 0)
            errors.Add("server.decryptFailureBypassMaxEntries must be positive.");
        if (server.DecryptFailureBypassThreshold is <= 0)
            errors.Add("server.decryptFailureBypassThreshold must be positive.");
    }

    private static readonly string[] OtlpProtocolNames = ["grpc", "http"];
    private static readonly string[] TraceSamplerNames = ["always", "ratio", "parentbased"];

    private static void ValidateTelemetry(TelemetryConfig? telemetry, List<string> errors) // NOSONAR S3776 -- Telemetry validation checks OTLP, traces, and metrics options together.
    {
        if (telemetry is null)
        {
            return;
        }

        const string prefix = "server.telemetry";
        if (telemetry.ServiceName is { } serviceName && string.IsNullOrWhiteSpace(serviceName))
        {
            errors.Add($"{prefix}.serviceName must not be blank.");
        }

        if (telemetry.ResourceAttributes is { } attributes && attributes.Keys.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add($"{prefix}.resourceAttributes must not contain a blank key.");
        }

        ValidateOtlp(telemetry.Otlp, errors);
        if (telemetry.Traces is { } traces)
        {
            if (traces.Sampler is { } sampler &&
                !TraceSamplerNames.Contains(sampler.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"{prefix}.traces.sampler '{sampler}' must be one of: {string.Join(", ", TraceSamplerNames)}.");
            }

            if (traces.Ratio is { } ratio && !(ratio >= 0 && ratio <= 1))
            {
                errors.Add($"{prefix}.traces.ratio must be between 0 and 1.");
            }

            if (traces.HeaderAllowList is { } names && names.Any(name => string.IsNullOrWhiteSpace(name) || !IsHeaderToken(name.Trim())))
            {
                errors.Add($"{prefix}.traces.headerAllowList must hold valid header names.");
            }
        }

        if (telemetry.Metrics?.IntervalMs is < 100 or > 86_400_000)
        {
            errors.Add($"{prefix}.metrics.intervalMs must be between 100 and 86400000.");
        }
    }

    private static void ValidateOtlp(OtlpExporterConfig? otlp, List<string> errors)
    {
        if (otlp is null)
        {
            return;
        }

        const string prefix = "server.telemetry.otlp";
        if (otlp.Protocol is { } protocol &&
            !OtlpProtocolNames.Contains(protocol.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            errors.Add($"{prefix}.protocol '{protocol}' must be one of: {string.Join(", ", OtlpProtocolNames)}.");
        }

        if (otlp.Endpoint is { } endpoint && !IsOtlpEndpoint(endpoint))
        {
            errors.Add($"{prefix}.endpoint '{endpoint}' must be an http(s) URL or host:port.");
        }

        if (otlp.TimeoutMs is < 1 or > 600_000)
        {
            errors.Add($"{prefix}.timeoutMs must be between 1 and 600000.");
        }

        if (otlp.HeadersEnv is { } headersEnv && (string.IsNullOrWhiteSpace(headersEnv) || headersEnv.Contains('=')))
        {
            errors.Add($"{prefix}.headersEnv must name an environment variable, not hold the headers themselves.");
        }
    }

    private static bool IsOtlpEndpoint(string endpoint)
    {
        var text = endpoint.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(uri.Host);
    }

    private const int MaxPreStopDelaySeconds = 3600;

    private static void ValidateAdmin(AdminConfig? admin, List<string> errors)
    {
        if (admin is not { Enabled: true })
        {
            return;
        }

        if (admin.Port is < 0 or > 65535)
        {
            errors.Add("server.admin.port must be between 0 and 65535 (0 picks a free port).");
        }

        if (admin.PreStopDelaySeconds is < 0 or > MaxPreStopDelaySeconds)
        {
            errors.Add($"server.admin.preStopDelaySeconds must be between 0 and {MaxPreStopDelaySeconds}.");
        }

        ValidateSecretReference("server.admin.authToken", admin.AuthToken, admin.AuthTokenEnv, admin.AuthTokenFile, errors);
        var hasToken = !string.IsNullOrEmpty(admin.AuthToken) ||
                       !string.IsNullOrWhiteSpace(admin.AuthTokenEnv) ||
                       !string.IsNullOrWhiteSpace(admin.AuthTokenFile);

        System.Net.IPAddress? address = System.Net.IPAddress.Loopback;
        if (admin.Host is { } host &&
            (string.IsNullOrWhiteSpace(host) || !System.Net.IPAddress.TryParse(host.Trim(), out address)))
        {
            errors.Add($"server.admin.host '{host}' is not an IP address.");
            return;
        }

        if (!System.Net.IPAddress.IsLoopback(address) && !hasToken)
        {
            errors.Add(
                $"server.admin.host '{admin.Host}' is not a loopback address, so server.admin.authTokenEnv (or authTokenFile) is required to protect /metrics and /version.");
        }
    }

    private static void ValidateMetrics(MetricsConfig? metrics, List<string> errors)
    {
        if (metrics is not { Enabled: true })
        {
            return;
        }

        if (metrics.Port is < 1 or > 65535)
        {
            errors.Add("server.metrics.port must be between 1 and 65535.");
        }

        if (metrics.Host is { } host &&
            (string.IsNullOrWhiteSpace(host) || !System.Net.IPAddress.TryParse(host.Trim(), out _)))
        {
            errors.Add($"server.metrics.host '{host}' is not an IP address.");
        }
    }

    private static readonly string[] CompressionAlgorithmNames = ["br", "gzip", "zstd"];

    private static void ValidateResponseCompression(ResponseCompressionConfig? compression, List<string> errors) // NOSONAR S3776 -- Response compression validation checks algorithms, sizes, and modes together.
    {
        if (compression is null)
        {
            return;
        }

        const string prefix = "server.responseCompression";
        if (compression.MinBytes < 1)
        {
            errors.Add($"{prefix}.minBytes must be at least 1.");
        }

        if (compression.MaxBytes < 1 || compression.MaxBytes > ResponseCompressionConfig.DefaultMaxBytes)
        {
            errors.Add($"{prefix}.maxBytes must be 1-{ResponseCompressionConfig.DefaultMaxBytes}.");
        }
        else if (compression.MinBytes > compression.MaxBytes)
        {
            errors.Add($"{prefix}.minBytes must not exceed maxBytes.");
        }

        if (compression.Algorithms is { } algorithms)
        {
            if (algorithms.Count == 0)
            {
                errors.Add($"{prefix}.algorithms must list at least one of: br, gzip, zstd.");
            }

            foreach (var name in algorithms.Where(name =>
                         !CompressionAlgorithmNames.Contains(name?.Trim(), StringComparer.OrdinalIgnoreCase)))
            {
                errors.Add($"{prefix}.algorithms entry '{name}' is unknown. Use br, gzip, or zstd.");
            }
        }

        if (!string.IsNullOrWhiteSpace(compression.Level) &&
            !compression.Level.Trim().Equals("fastest", StringComparison.OrdinalIgnoreCase) &&
            !compression.Level.Trim().Equals("optimal", StringComparison.OrdinalIgnoreCase) &&
            !compression.Level.Trim().Equals("smallestSize", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{prefix}.level '{compression.Level}' is unknown. Use fastest, optimal, or smallestSize.");
        }

        if (compression.MimeTypes is { } mimeTypes)
        {
            foreach (var type in mimeTypes.Where(type => string.IsNullOrWhiteSpace(type) || !type.Contains('/')))
            {
                errors.Add($"{prefix}.mimeTypes entry '{type}' is not a media type such as text/* or application/json.");
            }
        }

        if (!string.IsNullOrWhiteSpace(compression.Mode) &&
            !compression.Mode.Trim().Equals(ResponseCompressionConfig.ModeBuffered, StringComparison.OrdinalIgnoreCase) &&
            !compression.Mode.Trim().Equals(ResponseCompressionConfig.ModeStreaming, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{prefix}.mode '{compression.Mode}' is unknown. Use buffered or streaming.");
        }
    }

    private static void ValidateRequestDecompression(RequestDecompressionConfig? decompression, List<string> errors)
    {
        if (decompression is null)
        {
            return;
        }

        const string prefix = "server.requestDecompression";
        if (decompression.MaxDecompressedBytes < 1
            || decompression.MaxDecompressedBytes > RequestDecompressionConfig.MaxAllowedDecompressedBytes)
        {
            errors.Add(
                $"{prefix}.maxDecompressedBytes must be 1-{RequestDecompressionConfig.MaxAllowedDecompressedBytes}.");
        }

        if (decompression.MaxRatio < 1 || decompression.MaxRatio > RequestDecompressionConfig.MaxAllowedRatio)
        {
            errors.Add($"{prefix}.maxRatio must be 1-{RequestDecompressionConfig.MaxAllowedRatio}.");
        }
    }

    private static void ValidateRouteCompression(RouteConfig route, List<string> errors)
    {
        if (route.Compression is { } mode && !mode.Trim().Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Route '{route.Id}' compression '{mode}' is unknown. Only 'off' is supported.");
        }
    }

    private static void ValidateRouteGrpcWeb(RouteConfig route, List<string> errors)
    {
        if (route.GrpcWeb && (route.Redirect is not null || route.DirectResponse is not null))
        {
            errors.Add($"Route '{route.Id}' grpcWeb needs an origin. It cannot be combined with redirect or directResponse.");
        }
    }

    /// <summary>
    /// An entry that does not parse trusts nobody at run time, so a typo would silently stop a real proxy
    /// from being believed. Reject it at load instead.
    /// </summary>
    private static void ValidateForwardedHeaders(ForwardedHeadersConfig? forwarded, List<string> errors)
    {
        if (forwarded?.TrustedProxies is not { } proxies)
        {
            return;
        }

        foreach (var entry in proxies.Where(entry => !CidrPrefix.TryParse(entry, out _)))
        {
            errors.Add($"server.forwardedHeaders.trustedProxies entry '{entry}' is not an address or CIDR prefix.");
        }
    }

    private static void ValidateAccessLog(AccessLogConfig? accessLog, List<string> errors)
    {
        if (accessLog is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(accessLog.Path))
        {
            errors.Add("server.accessLog.path is required when accessLog is set.");
        }

        if (accessLog.SampleRate is < 0 or > 1)
        {
            errors.Add("server.accessLog.sampleRate must be between 0 and 1.");
        }
    }

    private static void ValidateTimeouts(TimeoutsConfig? timeouts, List<string> errors)
    {
        if (timeouts is null)
        {
            return;
        }

        RequireNonNegative(timeouts.ConnectionTimeOutSeconds, "server.timeouts.connectionTimeOutSeconds", errors);
        RequireNonNegative(timeouts.ConnectTimeOutSeconds, "server.timeouts.connectTimeOutSeconds", errors);
        RequireNonNegative(timeouts.ClientHeaderTimeoutSeconds, "server.timeouts.clientHeaderTimeoutSeconds", errors);
        RequireNonNegative(timeouts.ResponseHeaderTimeoutSeconds, "server.timeouts.responseHeaderTimeoutSeconds", errors);
        RequireNonNegative(timeouts.IdleReadTimeoutSeconds, "server.timeouts.idleReadTimeoutSeconds", errors);
        RequireNonNegative(timeouts.IdleWriteTimeoutSeconds, "server.timeouts.idleWriteTimeoutSeconds", errors);
        RequireNonNegative(timeouts.RequestTimeoutSeconds, "server.timeouts.requestTimeoutSeconds", errors);
        RequireNonNegative(timeouts.NetworkFailureRetryAttempts, "server.timeouts.networkFailureRetryAttempts", errors);
    }

    private static void ValidatePooling(PoolingConfig? pooling, List<string> errors)
    {
        if (pooling is null)
        {
            return;
        }

        if (pooling.MaxCachedConnections is <= 0)
        {
            errors.Add("server.pooling.maxCachedConnections must be positive.");
        }

        if (pooling.MaxConcurrentHttp11HttpsOriginCreates is <= 0)
        {
            errors.Add("server.pooling.maxConcurrentHttp11HttpsOriginCreates must be positive.");
        }

        if (pooling.MaxConcurrentClientConnections is <= 0)
        {
            errors.Add("server.pooling.maxConcurrentClientConnections must be positive.");
        }

        RequireNonNegative(pooling.TcpTimeWaitSeconds, "server.pooling.tcpTimeWaitSeconds", errors);

        if (pooling.ListenerBackLog is <= 0)
        {
            errors.Add("server.pooling.listenerBackLog must be positive.");
        }

        if (pooling.ThreadPoolWorkerThread is <= 0)
        {
            errors.Add("server.pooling.threadPoolWorkerThread must be positive.");
        }
    }

    private static void ValidateLimits(LimitsConfig? limits, List<string> errors)
    {
        if (limits is null)
        {
            return;
        }

        RequirePositiveIfSet(limits.MaxHeaderLineBytes, "server.limits.maxHeaderLineBytes", errors);
        RequirePositiveIfSet(limits.MaxHeaderCount, "server.limits.maxHeaderCount", errors);
        RequirePositiveIfSet(limits.MaxHeaderAggregateBytes, "server.limits.maxHeaderAggregateBytes", errors);
        RequirePositiveIfSet(limits.MaxEncodedBodyBytes, "server.limits.maxEncodedBodyBytes", errors);
        RequirePositiveIfSet(limits.MaxDecodedBodyBytes, "server.limits.maxDecodedBodyBytes", errors);
        RequirePositiveIfSet(limits.MaxDecompressionRatio, "server.limits.maxDecompressionRatio", errors);
        RequirePositiveIfSet(limits.MaxConcurrentClients, "server.limits.maxConcurrentClients", errors);
        RequirePositiveIfSet(limits.MaxConcurrentStreamsPerConnection, "server.limits.maxConcurrentStreamsPerConnection", errors);
        RequirePositiveIfSet(limits.MaxPeerInitiatedIncompleteStreamResets, "server.limits.maxPeerInitiatedIncompleteStreamResets", errors);
        RequirePositiveIfSet(limits.MaxOpenHeaderBlockFrames, "server.limits.maxOpenHeaderBlockFrames", errors);
        RequirePositiveIfSet(limits.MaxOpenHeaderBlockDurationSeconds, "server.limits.maxOpenHeaderBlockDurationSeconds", errors);
        RequirePositiveIfSet(limits.MaxCachedConnectionsPerHost, "server.limits.maxCachedConnectionsPerHost", errors);
        RequirePositiveIfSet(limits.MaxOriginHttp2ConnectionsPerAuthority, "server.limits.maxOriginHttp2ConnectionsPerAuthority", errors);
        RequirePositiveIfSet(limits.MaxOriginQuicConnectionsPerAuthority, "server.limits.maxOriginQuicConnectionsPerAuthority", errors);
        RequirePositiveIfSet(limits.MaxCertificateCacheEntries, "server.limits.maxCertificateCacheEntries", errors);
        RequirePositiveIfSet(limits.MaxCertificateDiskCacheEntries, "server.limits.maxCertificateDiskCacheEntries", errors);
        RequireNonNegative(limits.MaxBufferedBodyBytes, "server.limits.maxBufferedBodyBytes", errors);
        RequireNonNegative(limits.MaxDecodedHeaderListBytes, "server.limits.maxDecodedHeaderListBytes", errors);
        RequireNonNegative(limits.MaxWebSocketFramePayloadBytes, "server.limits.maxWebSocketFramePayloadBytes", errors);
        RequireInRange(limits.MaxHttp3FramePayloadBytes, 64L * 1024 * 1024, "server.limits.maxHttp3FramePayloadBytes", errors);
        RequireInRange(limits.MaxDeferredOutboundBytesPerStream, 64 * 1024 * 1024, "server.limits.maxDeferredOutboundBytesPerStream", errors);
        RequireInRange(limits.MaxTrailerHeaderCount, 10_000, "server.limits.maxTrailerHeaderCount", errors);
        RequireInRange(limits.MaxTrailerHeaderBlockBytes, 1024 * 1024, "server.limits.maxTrailerHeaderBlockBytes", errors);
        RequireInRange(limits.MaxHttp2CompressedHeaderBlockBytes, 16 * 1024 * 1024, "server.limits.maxHttp2CompressedHeaderBlockBytes", errors);
        RequireInRange(limits.MaxInterimResponses, 100, "server.limits.maxInterimResponses", errors);
        RequireInRange(limits.MaxAuthChallengeRounds, 20, "server.limits.maxAuthChallengeRounds", errors);
        RequireInRange(limits.MaxUpstreamProxyAuthenticationAttempts, 20, "server.limits.maxUpstreamProxyAuthenticationAttempts", errors);
        RequireInRange(limits.MaxWinAuthTokenBytes, 1024 * 1024, "server.limits.maxWinAuthTokenBytes", errors);
        RequireInRange(limits.Http2WindowUpdateTimeoutSeconds, 3600, "server.limits.http2WindowUpdateTimeoutSeconds", errors);
    }

    private static void ValidatePolicyModes(PolicyModesConfig? policy, List<string> errors)
    {
        if (policy is null)
        {
            return;
        }

        RequireKnownPolicy(policy.BodyBudget, "server.policyModes.bodyBudget", errors);
        RequireKnownPolicy(policy.DecompressionRatio, "server.policyModes.decompressionRatio", errors);
        RequireKnownPolicy(policy.HeaderLimits, "server.policyModes.headerLimits", errors);
        RequireKnownPolicy(policy.AdmissionControl, "server.policyModes.admissionControl", errors);
        RequireKnownPolicy(policy.Http2AbuseBudget, "server.policyModes.http2AbuseBudget", errors);
        RequireKnownPolicy(policy.Http2RelayValidation, "server.policyModes.http2RelayValidation", errors);
        RequireKnownPolicy(policy.WebSocketFrameBudget, "server.policyModes.webSocketFrameBudget", errors);
        RequireKnownPolicy(policy.Http1ReplaySafety, "server.policyModes.http1ReplaySafety", errors);
    }

    private static void ValidateUpstream(UpstreamConfig? upstream, List<string> errors)
    {
        if (upstream is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(upstream.UpstreamProxyConfigurationScript) &&
            !Uri.TryCreate(upstream.UpstreamProxyConfigurationScript, UriKind.Absolute, out _))
        {
            errors.Add("server.upstream.upstreamProxyConfigurationScript must be an absolute URI.");
        }

        RequireEndPoint(upstream.UpStreamEndPoint, "server.upstream.upStreamEndPoint", errors);
        RequireEndPoint(upstream.UpStreamEndPointIPv4, "server.upstream.upStreamEndPointIPv4", errors);
        RequireEndPoint(upstream.UpStreamEndPointIPv6, "server.upstream.upStreamEndPointIPv6", errors);
        ValidateExternalProxy(upstream.HttpProxy, "server.upstream.httpProxy", errors);
        ValidateExternalProxy(upstream.HttpsProxy, "server.upstream.httpsProxy", errors);
    }

    private static void ValidateExternalProxy(ExternalProxyConfig? proxy, string path, List<string> errors)
    {
        if (proxy is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(proxy.HostName))
        {
            errors.Add($"{path}.hostName is required.");
        }

        if (proxy.Port is < 1 or > 65535)
        {
            errors.Add($"{path}.port is out of range.");
        }

        if (!string.IsNullOrWhiteSpace(proxy.ProxyType) && !KnownProxyTypes.Contains(proxy.ProxyType))
        {
            errors.Add($"{path}.proxyType '{proxy.ProxyType}' is unknown (Http, Socks4, Socks5).");
        }

        if (proxy.NextHop is not null)
        {
            ValidateExternalProxy(proxy.NextHop, $"{path}.nextHop", errors);
        }
    }

    private static void ValidateCertificateManager(CertificateManagerConfig? certs, List<string> errors)
    {
        if (certs is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(certs.CertificateEngine) &&
            !certs.CertificateEngine.Equals("BouncyCastle", StringComparison.OrdinalIgnoreCase) &&
            !certs.CertificateEngine.Equals("BouncyCastleFast", StringComparison.OrdinalIgnoreCase) &&
            !certs.CertificateEngine.Equals("DefaultWindows", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"server.certificateManager.certificateEngine '{certs.CertificateEngine}' is unknown.");
        }

        if (!string.IsNullOrWhiteSpace(certs.LeafCertificateKeyAlgorithm) &&
            !certs.LeafCertificateKeyAlgorithm.Equals("Rsa2048", StringComparison.OrdinalIgnoreCase) &&
            !certs.LeafCertificateKeyAlgorithm.Equals("EcdsaP256", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"server.certificateManager.leafCertificateKeyAlgorithm '{certs.LeafCertificateKeyAlgorithm}' is unknown.");
        }

        if (certs.CertificateValidDays is <= 0)
        {
            errors.Add("server.certificateManager.certificateValidDays must be positive.");
        }

        if (certs.CertificateGraceDays is < 0)
        {
            errors.Add("server.certificateManager.certificateGraceDays must be >= 0.");
        }

        if (certs.RootCertificateValidDays is <= 0)
        {
            errors.Add("server.certificateManager.rootCertificateValidDays must be positive.");
        }

        if (certs.CertificateCacheTimeOutMinutes is <= 0)
        {
            errors.Add("server.certificateManager.certificateCacheTimeOutMinutes must be positive.");
        }
    }

    private static void RequireKnownPolicy(string? value, string path, List<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(value) && !KnownPolicyModes.Contains(value))
        {
            errors.Add($"{path} '{value}' is unknown (Disabled, Observe, Enforce).");
        }
    }

    private static void RequireNonNegative(int? value, string path, List<string> errors)
    {
        if (value is < 0)
        {
            errors.Add($"{path} must be >= 0.");
        }
    }

    private static void RequirePositiveIfSet(long? value, string path, List<string> errors)
    {
        if (value is <= 0)
        {
            errors.Add($"{path} must be positive (use null to leave default / disable).");
        }
    }

    private static void RequirePositiveIfSet(int? value, string path, List<string> errors)
    {
        if (value is <= 0)
        {
            errors.Add($"{path} must be positive (use null to leave default / disable).");
        }
    }

    private static void RequirePositiveIfSet(double? value, string path, List<string> errors)
    {
        if (value is <= 0)
        {
            errors.Add($"{path} must be positive (use null to leave default / disable).");
        }
    }

    private static void RequireInRange(long? value, long ceiling, string path, List<string> errors)
    {
        if (value is null) return;
        if (value <= 0)
            errors.Add($"{path} must be positive (use null to leave default / disable).");
        else if (value > ceiling)
            errors.Add($"{path} exceeds the ceiling of {ceiling}.");
    }

    private static void RequireInRange(int? value, int ceiling, string path, List<string> errors) =>
        RequireInRange(value.HasValue ? (long?)value.Value : null, ceiling, path, errors);

    private static void ValidateTls(TlsConfig? tls, List<string> errors)
    {
        if (tls is null) return;
        RejectUnknownProtocols(tls.SupportedSslProtocols, "server.tls.supportedSslProtocols", errors);
        RejectUnknownProtocols(tls.SupportedServerSslProtocols, "server.tls.supportedServerSslProtocols", errors);
        ValidateListenerTlsPolicy(tls, errors);
    }

    private static void ValidateListenerTlsPolicy(TlsConfig tls, List<string> errors)
    {
        if (tls.MinVersion is not null)
        {
            if (!TlsPolicyParser.TryParseMinVersion(tls.MinVersion, out var minimum))
            {
                errors.Add($"server.tls.minVersion '{tls.MinVersion}' is not Tls12 or Tls13.");
            }
            else if (tls.SupportedSslProtocols is { Count: > 0 } supported
                     && TryParseProtocolMask(supported, out var mask)
                     && mask != SslProtocols.None
                     && (mask & ~(LowestBit(minimum) - 1)) == SslProtocols.None)
            {
                errors.Add(
                    $"server.tls.minVersion {minimum} excludes every protocol in server.tls.supportedSslProtocols.");
            }
        }

        if (tls.CipherSuites is null)
        {
            return;
        }

        if (tls.CipherSuites.Count == 0)
        {
            errors.Add("server.tls.cipherSuites must list at least one suite (or be omitted for the OS default).");
            return;
        }

        foreach (var name in tls.CipherSuites.Where(static name => !TlsPolicyParser.TryParseCipherSuite(name, out _)))
        {
            errors.Add($"server.tls.cipherSuites '{name}' is not a TlsCipherSuite name.");
        }
    }

    private static bool TryParseProtocolMask(IEnumerable<string> names, out SslProtocols mask)
    {
        mask = SslProtocols.None;
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || !Enum.TryParse<SslProtocols>(name.Trim(), ignoreCase: true, out var part))
            {
                return false;
            }

            mask |= part;
        }

        return true;
    }

    private static SslProtocols LowestBit(SslProtocols value) => (SslProtocols)((int)value & -(int)value);

    private static void CollectTlsWarnings(TlsConfig? tls, bool isWindows, List<string> warnings)
    {
        if (isWindows && tls?.CipherSuites is { Count: > 0 })
        {
            warnings.Add(
                "server.tls.cipherSuites is ignored on Windows: .NET has no cipher suite policy there. " +
                "The OS default applies. Use Linux or macOS to restrict listener cipher suites.");
        }
    }

    private static void RejectUnknownProtocols(IList<string>? names, string path, List<string> errors)
    {
        if (names is null) return;
        foreach (var name in names.Where(static name =>
                     string.IsNullOrWhiteSpace(name) || !Enum.TryParse<SslProtocols>(name.Trim(), ignoreCase: true, out _)))
        {
            errors.Add($"{path} '{name}' is not an SslProtocols name.");
        }
    }

    private static void RequireEndPoint(string? value, string path, List<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(value) && !TryParseIpEndPoint(value))
            errors.Add($"{path} '{value}' is not a host:port address.");
    }

    private static bool TryParseIpEndPoint(string value)
    {
        var text = value.Trim();
        string host;
        string portText;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close < 0 || close + 2 >= text.Length || text[close + 1] != ':') return false;
            host = text[1..close];
            portText = text[(close + 2)..];
        }
        else
        {
            var colon = text.LastIndexOf(':');
            if (colon <= 0) return false;
            host = text[..colon];
            portText = text[(colon + 1)..];
        }

        return IPAddress.TryParse(host, out _) &&
               int.TryParse(portText, out var port) &&
               port is > 0 and <= 65535;
    }

    private static void CollectPluginWarnings(TwpConfig config, List<string> warnings)
    {
        if (config.Plugins is not { Count: > 0 } plugins)
        {
            return;
        }

        var routes = config.Routes ?? [];
        var used = new HashSet<string>(
            routes.Where(route => route.Middleware is not null).SelectMany(route => route.Middleware!),
            StringComparer.Ordinal);
        used.UnionWith(config.ScriptPipeline ?? []);
        foreach (var listener in config.Listeners ?? [])
        {
            used.UnionWith(listener?.StreamFilters ?? []);
        }

        // A script in the pipeline already runs its request-headers phase on every request, so a route that lists it again
        // runs that phase twice.
        var routeNames = new HashSet<string>(
            routes.Where(route => route.Middleware is not null).SelectMany(route => route.Middleware!),
            StringComparer.Ordinal);
        foreach (var name in (config.ScriptPipeline ?? []).Where(routeNames.Contains).Distinct(StringComparer.Ordinal))
        {
            warnings.Add($"Plugin '{name}' is in scriptPipeline and in a route's middleware, so its request-headers phase runs twice on that route.");
        }

        foreach (var plugin in plugins.Where(plugin => plugin is { Name: not null } && !used.Contains(plugin.Name)))
        {
            warnings.Add($"Plugin '{plugin.Name}' is loaded but no route lists it in middleware and neither scriptPipeline nor a listener's streamFilters names it, so it never runs.");
        }
    }

    /// <summary>
    ///     Limits that are accepted by config but not enforced on a live path. Callers print these
    ///     without failing validation.
    /// </summary>
    public static IReadOnlyList<string> CollectWarnings(TwpConfig config) =>
        CollectWarnings(config, OperatingSystem.IsWindows());

    /// <summary>
    ///     Same as <see cref="CollectWarnings(TwpConfig)" /> for an explicit platform, so a Windows-only warning
    ///     can be checked from any host.
    /// </summary>
    public static IReadOnlyList<string> CollectWarnings(TwpConfig config, bool isWindows) // NOSONAR S3776 -- Warning collection walks listeners, plugins, and reserved limits together.
    {
        var warnings = new List<string>();
        CollectTlsWarnings(config.Server?.Tls, isWindows, warnings);
        CollectClusterProxyProtocolWarnings(config, warnings);
        CollectActiveHealthWarnings(config, warnings);
        if (config.Plus is { Enabled: true, ControlPlane: { AllowInsecureNonLoopback: true, Tls: null } insecure } &&
            !IsLoopbackControlPlaneHost(insecure.Host))
        {
            warnings.Add(
                $"plus.controlPlane.host '{insecure.Host}' serves the control plane and dashboard over plain HTTP " +
                "(allowInsecureNonLoopback). The shared secret crosses the network unencrypted unless something else protects it.");
        }

        var limits = config.Server?.Limits;
        if (limits?.MaxDecompressionRatio is not null)
            warnings.Add("server.limits.maxDecompressionRatio is reserved and not enforced. Body expansion is bounded by maxBufferedBodyBytes.");
        if (limits?.MaxEncodedBodyBytes is not null)
            warnings.Add("server.limits.maxEncodedBodyBytes is reserved and not enforced. The enforced whole-body budget is maxBufferedBodyBytes.");
        if (limits?.MaxDecodedBodyBytes is not null)
            warnings.Add("server.limits.maxDecodedBodyBytes is reserved and not enforced. The enforced whole-body budget is maxBufferedBodyBytes.");
        if (config.Server?.ResponseCompression is { Enabled: true })
        {
            warnings.Add(
                "server.responseCompression can compress buffered or streaming responses on HTTP/1.1, HTTP/2, and HTTP/3 " +
                "clients across H1/H2/H3 origin bridges when interception is on. Fast-path passthrough stays identity.");
        }

        if (config.Server?.RequestDecompression is { Enabled: true })
        {
            warnings.Add(
                "server.requestDecompression decompresses gzip and brotli HTTP/1.x, HTTP/2, and HTTP/3 request bodies " +
                "on the session path after headers are decoded. Extended CONNECT, the compressed fast path, " +
                "Expect: 100-continue, deflate and stacked encodings are forwarded as sent.");
        }

        CollectPluginWarnings(config, warnings);

        if ((config.Routes ?? []).Any(route => route.GrpcWeb))
        {
            warnings.Add(
                "routes[].grpcWeb translates binary application/grpc-web and application/grpc-web+proto POSTs (unary and " +
                "server-streaming) for an HTTP/2 origin, from HTTP/2 clients and from HTTP/1.1 clients on a translation bridge. " +
                "application/grpc-web-text is passed through untranslated, and an HTTP/1.1 origin is not translated.");
        }

        foreach (var listener in config.Listeners ?? [])
        {
            if (listener.AcceptProxyProtocol && listener.TrustedProxyProtocolSources is not { Count: > 0 })
            {
                warnings.Add(
                    $"Listener port {listener.Port}: acceptProxyProtocol is set with no trustedProxyProtocolSources. Any peer may send a preamble.");
            }

            if (listener.AltSvc is { Enabled: not false }
                && listener.EnableHttp3 != true
                && listener.AltSvc.Port is not (>= 1 and <= 65535))
            {
                warnings.Add(
                    $"Listener port {listener.Port}: altSvc is enabled without enableHttp3 or altSvc.port. Startup rejects that listener.");
            }

            if (string.Equals(listener.Type, "masque", StringComparison.OrdinalIgnoreCase)
                && listener.Masque?.RequireAuth == false
                && listener.Host is not (LoopbackIPv4 or LoopbackIPv6 or LocalhostHostName))
            {
                warnings.Add(
                    $"Listener port {listener.Port}: masque authentication is off on a non-loopback address.");
            }

            if (string.Equals(listener.Type, "webtransport", StringComparison.OrdinalIgnoreCase)
                && listener.WebTransport?.RequireAuth == false
                && listener.Host is not (LoopbackIPv4 or LoopbackIPv6 or LocalhostHostName))
            {
                warnings.Add(
                    $"Listener port {listener.Port}: webtransport authentication is off on a non-loopback address.");
            }

            if (IsUdpListener(listener) && listener.Host is not (LoopbackIPv4 or LoopbackIPv6 or LocalhostHostName))
            {
                warnings.Add(
                    $"Listener port {listener.Port}: a udp listener has no authentication. Any host that can reach it is relayed " +
                    "to the upstream, so limit who can reach the port with a firewall.");
            }
        }

        return warnings;
    }

    private static void CollectActiveHealthWarnings(TwpConfig config, List<string> warnings)
    {
        foreach (var cluster in config.Clusters ?? [])
        {
            var active = cluster.HealthCheck?.Active;
            if (active is not { Enabled: true, Kind: ActiveHealthKind.Grpc })
            {
                continue;
            }

            if (!string.IsNullOrEmpty(active.Path) && active.Path != "/")
            {
                warnings.Add($"Cluster '{cluster.Id}' healthCheck.active.path is ignored when kind is grpc.");
            }

            if (!string.IsNullOrEmpty(active.Query))
            {
                warnings.Add($"Cluster '{cluster.Id}' healthCheck.active.query is ignored when kind is grpc.");
            }

            if (active.ExpectedStatus is { Count: > 0 })
            {
                warnings.Add($"Cluster '{cluster.Id}' healthCheck.active.expectedStatus is ignored when kind is grpc.");
            }
        }
    }

    private static void CollectClusterProxyProtocolWarnings(TwpConfig config, List<string> warnings)
    {
        var passthroughClusters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var listener in (config.Listeners ?? []).Where(l => l.Passthrough))
        {
            if (!string.IsNullOrEmpty(listener.SniDefaultClusterId))
            {
                passthroughClusters.Add(listener.SniDefaultClusterId);
            }

            foreach (var route in (listener.SniRoutes ?? []).Where(static route => !string.IsNullOrEmpty(route.ClusterId)))
            {
                passthroughClusters.Add(route.ClusterId!);
            }
        }

        foreach (var cluster in config.Clusters ?? [])
        {
            if (cluster.SendProxyProtocol is { } mode
                && mode.Equals("v2", StringComparison.OrdinalIgnoreCase)
                && !passthroughClusters.Contains(cluster.Id))
            {
                warnings.Add(
                    $"Cluster '{cluster.Id}' sets sendProxyProtocol v2, but no passthrough listener routes to it. " +
                    "HTTP origin connections are pooled across clients and never carry a PROXY header.");
            }
        }
    }

    private static bool IsClientCertificateModeSet(string? mode) =>
        !string.IsNullOrWhiteSpace(mode)
        && !mode.Equals("none", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     A null type with a forward host is the classic transparent listener. An explicit type is not.
    /// </summary>
    private static bool IsTransparentListener(ListenerConfig listener) =>
        string.Equals(listener.Type, "transparent", StringComparison.OrdinalIgnoreCase)
        || (string.IsNullOrWhiteSpace(listener.Type) &&
            (!string.IsNullOrEmpty(listener.ForwardHost)
             || (listener.SniRoutes?.Count ?? 0) > 0
             || !string.IsNullOrEmpty(listener.SniDefaultClusterId)));
}
