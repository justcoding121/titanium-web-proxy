using System;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     One ordered upstream hop resolved from operating-system proxy configuration or a PAC
///     directive list. A candidate with <see cref="IsDirect" /> set means "connect to the origin
///     without a proxy".
/// </summary>
public sealed class SystemProxyCandidate
{
    private SystemProxyCandidate(string hostName, int port, ExternalProxyType proxyType, bool isDirect)
    {
        HostName = hostName;
        Port = port;
        ProxyType = proxyType;
        IsDirect = isDirect;
    }

    /// <summary>The DIRECT candidate: no upstream proxy is used for the destination.</summary>
    public static SystemProxyCandidate Direct { get; } = new(string.Empty, 0, ExternalProxyType.Http, true);

    /// <summary>True when this candidate means "no proxy".</summary>
    public bool IsDirect { get; }

    /// <summary>Upstream host name or address literal. Empty for <see cref="Direct" />.</summary>
    public string HostName { get; }

    /// <summary>Upstream port. Zero for <see cref="Direct" />.</summary>
    public int Port { get; }

    /// <summary>Wire protocol used to reach the upstream.</summary>
    public ExternalProxyType ProxyType { get; }

    /// <summary>Creates a proxy candidate.</summary>
    /// <param name="hostName">Upstream host name or address literal.</param>
    /// <param name="port">Upstream port, 1-65535.</param>
    /// <param name="proxyType">Wire protocol used to reach the upstream.</param>
    /// <returns>A new candidate.</returns>
    public static SystemProxyCandidate Create(string hostName, int port,
        ExternalProxyType proxyType = ExternalProxyType.Http)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostName);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        return new SystemProxyCandidate(hostName, port, proxyType, false);
    }

    /// <summary>
    ///     Materializes this candidate as an <see cref="IExternalProxy" />, or <see langword="null" />
    ///     for <see cref="Direct" />. HTTP(S) hops authenticate with the process identity if the
    ///     upstream issues a challenge.
    /// </summary>
    /// <returns>The external proxy, or null for a direct connection.</returns>
    public IExternalProxy? ToExternalProxy()
    {
        if (IsDirect) return null;

        return new ExternalProxy(HostName, Port)
        {
            ProxyType = ProxyType,
            UseDefaultCredentials = ProxyType is ExternalProxyType.Http or ExternalProxyType.Https,
        };
    }

    /// <inheritdoc />
    public override string ToString() => IsDirect ? "DIRECT" : $"{ProxyType} {HostName}:{Port}";
}
