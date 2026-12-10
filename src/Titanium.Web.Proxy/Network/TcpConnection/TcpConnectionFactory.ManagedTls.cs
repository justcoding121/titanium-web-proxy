using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Logging;

namespace Titanium.Web.Proxy.Network.Tcp;

internal partial class TcpConnectionFactory
{
    private const int LegacyCipherHostLimit = 256;

    private const long LegacyCipherHostTtlMilliseconds = 10L * 60L * 1000L;

    private readonly ConcurrentDictionary<string, LegacyCipherPin> _legacyCipherHosts = new(StringComparer.Ordinal);

    private long _legacySequence;

    private readonly System.Threading.Lock _legacyCipherTrim = new();

    internal bool IsLegacyCipherHostCached(string host) => IsLegacyCipherHost(host);

    private bool UseManagedOriginTls(ProxyServer proxyServer, string remoteHostName, bool legacyCipherFallback) =>
        proxyServer.UseManagedTlsStack
        && !legacyCipherFallback
        && !IsLegacyCipherHost(remoteHostName);

    private bool IsLegacyCipherHost(string host)
    {
        string key = NormalizeLegacyHost(host);
        if (!_legacyCipherHosts.TryGetValue(key, out LegacyCipherPin pin))
        {
            return false;
        }

        if (pin.ExpiresAt > Environment.TickCount64)
        {
            return true;
        }

        _legacyCipherHosts.TryRemove(new KeyValuePair<string, LegacyCipherPin>(key, pin));
        return false;
    }

    private void RememberLegacyCipherHost(string host)
    {
        string key = NormalizeLegacyHost(host);
        if (key.Length == 0)
        {
            return;
        }

        long added = Interlocked.Increment(ref _legacySequence);
        long expires = Environment.TickCount64 + LegacyCipherHostTtlMilliseconds;
        _legacyCipherHosts[key] = new LegacyCipherPin(expires, added);
        if (_legacyCipherHosts.Count <= LegacyCipherHostLimit)
        {
            return;
        }

        lock (_legacyCipherTrim)
        {
            TrimLegacyCipherHosts(key);
        }
    }

    internal void RememberLegacyCipherHostForTests(string host) => RememberLegacyCipherHost(host);

    internal bool ExpireLegacyCipherHostForTests(string host)
    {
        string key = NormalizeLegacyHost(host);
        if (!_legacyCipherHosts.TryGetValue(key, out LegacyCipherPin pin))
        {
            return false;
        }

        _legacyCipherHosts[key] = new LegacyCipherPin(Environment.TickCount64 - 1, pin.AddedAt);
        return true;
    }

    private void TrimLegacyCipherHosts(string keep)
    {
        long now = Environment.TickCount64;
        while (_legacyCipherHosts.Count > LegacyCipherHostLimit)
        {
            string? victim = null;
            long oldest = long.MaxValue;
            foreach (KeyValuePair<string, LegacyCipherPin> pair in _legacyCipherHosts)
            {
                if (pair.Value.ExpiresAt <= now)
                {
                    victim = pair.Key;
                    break;
                }

                if (!string.Equals(pair.Key, keep, StringComparison.Ordinal) && pair.Value.AddedAt < oldest)
                {
                    oldest = pair.Value.AddedAt;
                    victim = pair.Key;
                }
            }

            if (victim is null || !_legacyCipherHosts.TryRemove(victim, out _))
            {
                return;
            }
        }
    }

    private static string NormalizeLegacyHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return string.Empty;
        }

        return host.Trim().TrimEnd('.').ToLowerInvariant();
    }

    /// <summary>
    /// A managed handshake failed because the origin selected a suite this stack will not use.
    /// A generic <c>handshake_failure</c> is not cached. Certificate, ALPN, timeout, and socket failures stay uncached.
    /// </summary>
    internal static bool IsLegacyCipherFailure(Exception error)
    {
        if (AlpnNegotiation.IsAlpnNegotiationFailure(error) || IsCertificateFailure(error) || IsTimeout(error))
        {
            return false;
        }

        return ContainsCipherSignal(error);
    }

    private static bool IsCertificateFailure(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is TlsUnsupportedCipherException)
            {
                continue;
            }

            if (current is AggregateException aggregate)
            {
                ReadOnlyCollection<Exception> inners = aggregate.InnerExceptions;
                for (int i = 0; i < inners.Count; i++)
                {
                    if (IsCertificateFailure(inners[i]))
                    {
                        return true;
                    }
                }
            }

            if (current.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTimeout(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is TimeoutException or OperationCanceledException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsCipherSignal(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is TlsUnsupportedCipherException)
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                ReadOnlyCollection<Exception> inners = aggregate.InnerExceptions;
                for (int i = 0; i < inners.Count; i++)
                {
                    if (ContainsCipherSignal(inners[i]))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private readonly struct ManagedClientHello
    {
        internal string RemoteHostName { get; init; }

        internal int RemotePort { get; init; }

        internal List<SslApplicationProtocol>? ApplicationProtocols { get; init; }

        internal SslProtocols EnabledSslProtocols { get; init; }

        internal UpstreamConnectionTiming? Timing { get; init; }
    }

    private static async Task<(SslApplicationProtocol Protocol, bool UsedClientCertificate)> AuthenticateManagedClientAsync(
        ProxyServer proxyServer,
        TlsStream managed,
        SessionEventArgsBase? sessionArgs,
        ManagedClientHello hello,
        CancellationToken cancellationToken)
    {
        string remoteHostName = hello.RemoteHostName;
        int remotePort = hello.RemotePort;
        List<SslApplicationProtocol>? applicationProtocols = hello.ApplicationProtocols;
        SslProtocols enabledSslProtocols = hello.EnabledSslProtocols;
        UpstreamConnectionTiming? timing = hello.Timing;
        var usedClientCertificate = false;
        var options = new SslClientAuthenticationOptions
        {
            ApplicationProtocols = applicationProtocols,
            TargetHost = ClusterTargetHost(sessionArgs, remoteHostName),
            ClientCertificates = null,
            EnabledSslProtocols = ClusterSslProtocols(sessionArgs, enabledSslProtocols),
            CertificateRevocationCheckMode = proxyServer.CheckCertificateRevocation,
            RemoteCertificateValidationCallback = (sender, certificate, chain, sslPolicyErrors) =>
                proxyServer.ValidateServerCertificate(sender, sessionArgs, certificate, chain, sslPolicyErrors),
            LocalCertificateSelectionCallback = (sender, targetHost, localCertificates, remoteCertificate, acceptableIssuers) =>
            {
                X509Certificate? clientCertificate = proxyServer.SelectClientCertificate(
                    sender, sessionArgs, targetHost, localCertificates, remoteCertificate, acceptableIssuers);
                if (clientCertificate != null)
                {
                    usedClientCertificate = true;
                }

                return clientCertificate!;
            },
        };

        ProxyLog.OriginHandshakeStarting(proxyServer.Logger, remoteHostName, remotePort, applicationProtocols);
        await managed.AuthenticateAsClientAsync(options, cancellationToken).ConfigureAwait(false);
        SslApplicationProtocol negotiated = managed.NegotiatedApplicationProtocol;
        ProxyLog.OriginHandshakeSucceeded(proxyServer.Logger, remoteHostName, remotePort, negotiated);
        timing?.MarkTlsHandshakeCompleted();
        return (negotiated, usedClientCertificate);
    }

    private readonly struct LegacyCipherPin
    {
        internal LegacyCipherPin(long expiresAt, long addedAt)
        {
            ExpiresAt = expiresAt;
            AddedAt = addedAt;
        }

        internal long ExpiresAt { get; }

        internal long AddedAt { get; }
    }
}
