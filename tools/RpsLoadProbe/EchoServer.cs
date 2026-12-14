using System.Net;
using System.Net.Sockets;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Opaque loopback echo targets for the tunnel arms: one TCP echo (CONNECT and SOCKS5 tunnels)
/// and one UDP echo (MASQUE CONNECT-UDP). The payload is echoed verbatim so a tunnel sample
/// measures the relay rather than an HTTP parse.
/// </summary>
internal sealed class EchoServer : IAsyncDisposable
{
    private readonly TcpListener tcpListener;
    private readonly UdpClient udpClient;
    private readonly CancellationTokenSource cts = new();
    private readonly Task tcpLoop;
    private readonly Task udpLoop;

    private EchoServer(TcpListener tcpListener, UdpClient udpClient)
    {
        this.tcpListener = tcpListener;
        this.udpClient = udpClient;
        TcpPort = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        UdpPort = ((IPEndPoint)udpClient.Client.LocalEndPoint!).Port;
        tcpLoop = AcceptTcpLoopAsync();
        udpLoop = EchoUdpLoopAsync();
    }

    public int TcpPort { get; }

    public int UdpPort { get; }

    public static EchoServer Start()
    {
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return new EchoServer(tcp, udp);
    }

    private async Task AcceptTcpLoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await tcpListener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => EchoTcpAsync(client));
        }
    }

    private async Task EchoTcpAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var buffer = new byte[16 * 1024];
                while (!cts.IsCancellationRequested)
                {
                    var n = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                    if (n == 0)
                        return;
                    await stream.WriteAsync(buffer.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // a tunnel client that resets mid-echo is expected under load
            }
        }
    }

    private async Task EchoUdpLoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await udpClient.ReceiveAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            try
            {
                await udpClient.SendAsync(received.Buffer, received.Buffer.Length, received.RemoteEndPoint)
                    .ConfigureAwait(false);
            }
            catch
            {
                // best-effort echo; a dropped datagram is a lost sample, not a server fault
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        tcpListener.Stop();
        udpClient.Dispose();
        foreach (var loop in new[] { tcpLoop, udpLoop })
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // shutdown is best-effort
            }
        }

        cts.Dispose();
    }
}
