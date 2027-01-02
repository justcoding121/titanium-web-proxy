namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Implemented by proxy hosts whose proxy runs as its own OS process below the <c>serve-proxy</c> host
/// (the shipped CLI and the native peers). The ramp samples that child PID's tree so the host's own RSS
/// is not charged to the proxy.
/// </summary>
internal interface IProxyChildProcess
{
    /// <summary>PID of the proxy child process, or null when it already exited.</summary>
    int? ChildProxyProcessId { get; }
}

/// <summary>
/// The process tree that feeds the proxy-only RSS column and whether that tree necessarily includes the
/// <c>serve-proxy</c> host because the proxy runs inside it.
/// </summary>
internal readonly record struct ProxyMemoryPlan(int? Pid, bool IncludesServeProxyHost);

internal static class ProxyMemorySampling
{
    /// <summary>
    /// Choose the tree for the proxy-only RSS column. A child proxy (CLI or native peer) is sampled on
    /// its own so the host's RSS is excluded. Library, bare, YARP and MITM arms run the proxy inside the
    /// host and cannot be separated, so they keep the host tree and mark it as host-included.
    /// Origin-direct arms sample the origin child, matching the existing <c>proxy_*</c> columns.
    /// </summary>
    public static ProxyMemoryPlan Plan(int? proxyHostPid, int? proxyChildPid, int? originDirectPid)
    {
        if (originDirectPid is int origin)
            return new ProxyMemoryPlan(origin, IncludesServeProxyHost: false);
        if (proxyChildPid is int child)
            return new ProxyMemoryPlan(child, IncludesServeProxyHost: false);
        if (proxyHostPid is int host)
            return new ProxyMemoryPlan(host, IncludesServeProxyHost: true);
        return new ProxyMemoryPlan(null, IncludesServeProxyHost: false);
    }
}
