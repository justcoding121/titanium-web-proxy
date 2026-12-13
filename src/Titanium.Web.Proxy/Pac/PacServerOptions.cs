using System;
using System.Collections.Generic;
using System.Net;

namespace Titanium.Web.Proxy.Pac;

/// <summary>
///     Settings for the local proxy auto-configuration endpoint this proxy can serve.
///     <para>
///         Serving <c>/proxy.pac</c> and <c>/wpad.dat</c> lets a deployment hand clients a script that
///         points at this proxy - the only route a client that cannot take a manual proxy setting (or a
///         container whose egress is script-driven) can use. The endpoint is opt-in and binds to
///         loopback by default.
///     </para>
/// </summary>
public sealed class PacServerOptions
{
    /// <summary>The default path the script is served from.</summary>
    public const string DefaultPacPath = "/proxy.pac";

    /// <summary>The path a WPAD client asks for.</summary>
    public const string WpadPath = "/wpad.dat";

    /// <summary>
    ///     The address clients are told to use. Null keeps the address the request arrived on, which is
    ///     correct for a client that reached the endpoint. Set it when clients reach the proxy through a
    ///     different address than the one they used for the script (a container network, for example).
    /// </summary>
    public string? AdvertisingHost { get; set; }

    /// <summary>
    ///     The port clients are told to use. Null keeps the port of the listener that serves the script,
    ///     which is usually the wrong one (the script is often served next to, not on, the proxy port),
    ///     so most deployments set this.
    /// </summary>
    public int? AdvertisingPort { get; set; }

    /// <summary>Extra bypass entries the generated script answers with <c>DIRECT</c>.</summary>
    public IList<string> BypassHosts { get; } = new List<string>();

    /// <summary>
    ///     The address the endpoint listens on. Default: <see cref="IPAddress.Loopback" />. Binding
    ///     anywhere else exposes the script to the network, so it is opt-in.
    /// </summary>
    public IPAddress ListenAddress { get; set; } = IPAddress.Loopback;

    /// <summary>The port the endpoint listens on. Default: 0, an ephemeral port.</summary>
    public int Port { get; set; }

    /// <summary>Whether to serve the script at <see cref="DefaultPacPath" />. Default: true.</summary>
    public bool ServePacPath { get; set; } = true;

    /// <summary>Whether to serve the script at <see cref="WpadPath" />. Default: true.</summary>
    public bool ServeWpadPath { get; set; } = true;

    /// <summary>
    ///     The URL clients should be given for the script, once the listener is bound. Computed by
    ///     <see cref="LocalPacServer" /> and exposed here so a caller can print it.
    /// </summary>
    public Uri? PacUrl { get; internal set; }

    /// <summary>Validates the options, rejecting a wildcard advertise target and an out-of-range port.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A numeric value is out of range.</exception>
    /// <exception cref="ArgumentException">Both script paths are disabled.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Port, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Port, 65535);

        if (AdvertisingPort is { } advertised)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(advertised, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(advertised, 65535);
        }

        if (!ServePacPath && !ServeWpadPath)
            throw new ArgumentException(
                "The local PAC server must serve at least one of the PAC or WPAD paths.", nameof(PacServerOptions));

        if (AdvertisingHost is { Length: > 0 } host && IPAddress.TryParse(host, out var address) &&
            (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)))
        {
            throw new ArgumentException(
                "AdvertisingHost cannot be a wildcard address; clients cannot connect to it.", nameof(PacServerOptions));
        }
    }
}
