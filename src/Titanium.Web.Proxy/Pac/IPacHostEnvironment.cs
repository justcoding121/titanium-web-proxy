using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Titanium.Web.Proxy.Pac;

/// <summary>
///     The outside world a proxy auto-configuration script is allowed to see.
///     <para>
///         A script can never open a socket itself: name resolution and local-address enumeration are
///         funneled through this interface, so an embedder (and the test suite) can supply a fixed,
///         side-effect-free view instead of touching the real resolver.
///     </para>
/// </summary>
public interface IPacHostEnvironment
{
    /// <summary>Addresses a host name resolves to, in resolver order. Empty when it does not resolve.</summary>
    /// <param name="host">Host name or address literal.</param>
    /// <returns>The resolved addresses; never <see langword="null" />.</returns>
    IReadOnlyList<IPAddress> Resolve(string host);

    /// <summary>Addresses bound to this machine's interfaces, loopback excluded.</summary>
    /// <returns>The local addresses; never <see langword="null" />.</returns>
    IReadOnlyList<IPAddress> LocalAddresses { get; }
}

/// <summary>
///     Default <see cref="IPacHostEnvironment" /> over the real platform resolver.
///     <para>
///         Results are cached per instance for the lifetime of one evaluation, and every failure is
///         reported as "does not resolve" rather than thrown, matching what a browser's PAC host does.
///     </para>
/// </summary>
public sealed class SystemPacHostEnvironment : IPacHostEnvironment
{
    private readonly Dictionary<string, IReadOnlyList<IPAddress>> resolveCache =
        new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<IPAddress>? localAddresses;

    /// <summary>A shared instance for callers that do not need their own cache.</summary>
    public static SystemPacHostEnvironment Shared { get; } = new();

    /// <inheritdoc />
    public IReadOnlyList<IPAddress> Resolve(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return [];

        if (resolveCache.TryGetValue(host, out var cached)) return cached;

        IReadOnlyList<IPAddress> result;
        try
        {
            if (IPAddress.TryParse(host, out var literal))
                result = [literal];
            else
                result = Dns.GetHostAddresses(host);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or NotSupportedException)
        {
            result = [];
        }

        resolveCache[host] = result;
        return result;
    }

    /// <inheritdoc />
    public IReadOnlyList<IPAddress> LocalAddresses
    {
        get
        {
            var cached = localAddresses;
            if (cached is not null) return cached;

            var addresses = new List<IPAddress>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var info in nic.GetIPProperties().UnicastAddresses)
                    {
                        var address = info.Address;
                        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv6LinkLocal)
                            continue;
                        if (!IPAddress.IsLoopback(address)) addresses.Add(address);
                    }
                }
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
                // An unreadable network stack means the script sees no local address, which the PAC
                // helpers already model as "no answer".
            }

            localAddresses = addresses;
            return addresses;
        }
    }
}
