using System.Diagnostics.CodeAnalysis;

namespace Titanium.Web.Proxy.Models;

/// <summary>
///     Client-facing <c>Alt-Svc</c> advertisement for an HTTP/3 endpoint.
///     <see langword="null" /> on a transparent endpoint keeps today's header (<c>h3=":port"; ma=86400</c>)
///     whenever <see cref="TransparentProxyEndPoint.EnableHttp3" /> is on.
///     On an explicit TCP endpoint, null injects nothing. Set <see cref="Enabled" /> only when
///     <see cref="ExplicitProxyEndPoint.EnableHttp3" /> is on or a backing UDP port is configured
///     (<see cref="Port" /> / <see cref="Host" />, or <see cref="ExplicitProxyEndPoint.Http3AltSvcEndPoint" />).
///     Assign a new instance to apply changes; the endpoint caches the header text when this object is assigned.
/// </summary>
[Experimental("TWP001")]
public sealed class AltSvcOptions
{
    /// <summary>
    ///     When <see langword="false" />, the proxy never injects <c>Alt-Svc</c>.
    ///     Default: <see langword="true" />.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    ///     Overrides the <c>ma</c> parameter (seconds). Null uses 86400.
    /// </summary>
    public int? MaxAgeSeconds { get; set; }

    /// <summary>
    ///     Overrides the advertised UDP port. Null uses the endpoint's bound port, or the linked
    ///     <see cref="ExplicitProxyEndPoint.Http3AltSvcEndPoint" /> port when that is set.
    /// </summary>
    public int? Port { get; set; }

    /// <summary>
    ///     Authority host placed in the <c>Alt-Svc</c> value (<c>h3="host:port"</c>).
    ///     Null keeps the same-host form (<c>h3=":port"</c>), unless the linked UDP endpoint
    ///     is bound to a different address.
    /// </summary>
    public string? Host { get; set; }
}
