using System.Net.Quic;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// One started opaque-tunnel arm: the loopback echo target the tunnel relays to, the proxy process
/// that terminates the tunnel, and the port the client names in the tunnel request.
/// </summary>
internal sealed record TunnelArm(
    EchoServer Echo,
    IDisposable Proxy,
    TwpProxyHost? Twp,
    TitaniumCliHost? Cli,
    string ListenUrl,
    int TargetPort,
    string HttpVersion);

/// <summary>
/// Starts the <c>compare-tunnels</c> arms. Both hosts need the same wiring (the ramp child and the
/// leftover in-proc <c>--serve</c> path), so it lives here rather than in either caller.
/// </summary>
internal static class TunnelArmHost
{
    /// <summary>
    /// Start the tunnel arm for <paramref name="mode"/> with its own loopback echo target. The
    /// caller owns both the echo server and the proxy and must dispose them.
    /// </summary>
    public static async Task<TunnelArm> StartAsync(ProbeMode mode, CancellationToken cancellationToken)
    {
        var masque = mode is ProbeMode.MasqueConnectUdp or ProbeMode.TwpCliMasqueConnectUdp;
        if (masque && !QuicListener.IsSupported)
            throw new PlatformNotSupportedException(
                "QuicListener is not supported on this platform; the MASQUE arm needs the managed QUIC stack.");

        var echo = EchoServer.Start();
        try
        {
            var targetPort = masque ? echo.UdpPort : echo.TcpPort;
            switch (mode)
            {
                case ProbeMode.ConnectTunnel:
                {
                    var twp = TwpProxyHost.StartConnectTunnel();
                    return new TunnelArm(echo, twp, twp, null, twp.ListenUrl, targetPort, "1.1");
                }
                case ProbeMode.Socks4Tunnel:
                case ProbeMode.Socks5Tunnel:
                {
                    var twp = TwpProxyHost.StartSocks5Tunnel();
                    return new TunnelArm(echo, twp, twp, null, twp.ListenUrl, targetPort, "1.1");
                }
                case ProbeMode.MasqueConnectUdp:
                {
                    var twp = TwpProxyHost.StartMasqueConnectUdp(echo.UdpPort);
                    return new TunnelArm(echo, twp, twp, null, twp.ListenUrl, targetPort, "2.0");
                }
                case ProbeMode.TwpCliConnectTunnel:
                {
                    var cli = await TitaniumCliHost.StartAsync(0, TitaniumCliHost.CliArmKind.ConnectTunnel,
                        cancellationToken);
                    return new TunnelArm(echo, cli, null, cli, cli.ListenUrl, targetPort, "1.1");
                }
                case ProbeMode.TwpCliSocks4Tunnel:
                case ProbeMode.TwpCliSocks5Tunnel:
                {
                    var cli = await TitaniumCliHost.StartAsync(0, TitaniumCliHost.CliArmKind.Socks5Tunnel,
                        cancellationToken);
                    return new TunnelArm(echo, cli, null, cli, cli.ListenUrl, targetPort, "1.1");
                }
                case ProbeMode.TwpCliMasqueConnectUdp:
                {
                    var cli = await TitaniumCliHost.StartAsync(0, TitaniumCliHost.CliArmKind.MasqueConnectUdp,
                        cancellationToken, tunnelAllowedPort: echo.UdpPort);
                    return new TunnelArm(echo, cli, null, cli, cli.ListenUrl, targetPort, "2.0");
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a tunnel mode.");
            }
        }
        catch
        {
            await echo.DisposeAsync();
            throw;
        }
    }
}
