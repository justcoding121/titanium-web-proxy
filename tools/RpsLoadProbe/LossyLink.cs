using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Userspace TCP delay + connection-stall shim (H1/H2). Does not drop bytes (that would corrupt HTTP);
/// instead applies per-buffer delay and occasional whole-connection stalls that hit all multiplexed streams.
/// </summary>
internal sealed class LossyTcpLink : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly IPEndPoint backend;
    private readonly int delayMs;
    private readonly double lossPercent;
    private readonly CancellationTokenSource cts = new();
    private readonly Random random = new();
    private Task? acceptLoop;

    /// <summary>
    /// Upper bound on the half-close drain in <see cref="CloseGracefullyAsync"/>. Longer than the 150 ms
    /// connection stall so a stalled direction still gets its FIN through, short enough that a peer which
    /// never closes cannot hold a shim socket for the rest of the arm.
    /// </summary>
    private static readonly TimeSpan DrainGrace = TimeSpan.FromMilliseconds(500);

    public int Port { get; }

    private LossyTcpLink(TcpListener listener, IPEndPoint backend, int delayMs, double lossPercent)
    {
        this.listener = listener;
        this.backend = backend;
        this.delayMs = delayMs;
        this.lossPercent = lossPercent;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static LossyTcpLink Start(Uri backendUri, int delayMs, double lossPercent)
    {
        var backend = new IPEndPoint(IPAddress.Loopback, backendUri.Port);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var link = new LossyTcpLink(listener, backend, delayMs, lossPercent);
        link.acceptLoop = link.AcceptLoopAsync();
        return link;
    }

    public string ListenUrlForScheme(string scheme) => $"{scheme}://127.0.0.1:{Port}/";

    private async Task AcceptLoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            TcpClient? backendClient = null;
            try
            {
                backendClient = new TcpClient();
                await backendClient.ConnectAsync(backend, cts.Token);
                var stall = ShouldStall();
                var clientStream = client.GetStream();
                var backendStream = backendClient.GetStream();
                var c2b = PumpAsync(clientStream, backendStream, stall, cts.Token);
                var b2c = PumpAsync(backendStream, clientStream, stall: false, cts.Token);
                var finished = await Task.WhenAny(c2b, b2c);
                await CloseGracefullyAsync(clientStream, backendStream, c2b, b2c, finished);
            }
            catch
            {
                // connection closed / cancelled
            }
            finally
            {
                backendClient?.Dispose();
            }
        }
    }

    /// <summary>
    /// Wind a relayed pair down with a FIN in each direction instead of disposing both sockets while the
    /// opposite pump may still have a segment in flight.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Disposing the sockets the moment <c>Task.WhenAny</c> returned sent an <b>abortive RST</b> whenever
    /// the surviving direction still had queued bytes — which is exactly the state the 150 ms stall in
    /// <see cref="PumpAsync"/> leaves behind, and the normal state for a <c>Connection: close</c> reply,
    /// where the client closes its send half as soon as the request is written and the response is still
    /// on its way. The measured proxy then saw a reset instead of the client's own clean close, so a shim
    /// whose entire job is to add latency was charging it for resets — on Titanium, HAProxy, and YARP
    /// alike, and the lossy hard-bar gate scores that error column.
    /// </para>
    /// <para>
    /// A real lossy link does not reset a connection that is still delivering; it delivers and then sends
    /// FIN. So: half-close the direction that already ended (FIN towards the peer that closed), let the
    /// opposite pump finish what it is carrying, then half-close that direction too. Both waits are
    /// bounded by <see cref="DrainGrace"/> so a peer that never closes cannot wedge the shim.
    /// </para>
    /// </remarks>
    private async Task CloseGracefullyAsync(NetworkStream clientStream, NetworkStream backendStream,
        Task c2b, Task b2c, Task finished)
    {
        // `finished` is the pump whose read saw EOF, a reset, or a write failure. Its direction is done:
        // pass the FIN on, and wait for the other direction to drain.
        var survivor = ReferenceEquals(finished, c2b) ? b2c : c2b;
        await HalfCloseAsync(ReferenceEquals(finished, c2b) ? backendStream : clientStream);

        try
        {
            await survivor.WaitAsync(DrainGrace, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // teardown bounded the drain
        }
        catch (TimeoutException)
        {
            // teardown bounded the drain
        }
        catch
        {
            // the survivor failed on its own; nothing left to drain
        }

        // Both directions are done (or the grace expired); FIN the side that has not been closed yet.
        await HalfCloseAsync(clientStream);
        await HalfCloseAsync(backendStream);
    }

    private static async Task HalfCloseAsync(NetworkStream stream)
    {
        try
        {
            // Flush what the pump queued before FIN, so the peer sees the last response byte first.
            await stream.FlushAsync(CancellationToken.None);
        }
        catch
        {
            // peer already gone
        }

        try
        {
            stream.Socket.Shutdown(SocketShutdown.Send);
        }
        catch
        {
            // already closed or reset
        }
    }

    private bool ShouldStall()
    {
        if (lossPercent <= 0)
            return false;
        lock (random)
            return random.NextDouble() * 100.0 < lossPercent;
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to, bool stall, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var stalled = false;
        while (!ct.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await from.ReadAsync(buffer, ct);
            }
            catch
            {
                return;
            }

            if (read <= 0)
                return;

            if (delayMs > 0)
                await Task.Delay(delayMs, ct);

            if (stall && !stalled)
            {
                stalled = true;
                await Task.Delay(150, ct);
            }

            try
            {
                await to.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            catch
            {
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try
        {
            listener.Stop();
        }
        catch
        {
            // ignore
        }

        if (acceptLoop != null)
        {
            try
            {
                await acceptLoop;
            }
            catch
            {
                // ignore
            }
        }

        cts.Dispose();
    }
}

/// <summary>
/// Userspace UDP datagram-drop shim for HTTP/3 / QUIC.
/// Per-client ephemeral sockets demux replies back to the correct peer.
/// <see cref="UdpClient"/> is not safe for concurrent <c>SendAsync</c>; each socket has a send gate.
/// <para>
/// <c>delayMs</c> is accepted for API parity with the TCP shim but not applied: MsQuic through this
/// NAT times out when handshake/1-RTT short-header packets are delayed, and per-datagram delay on
/// settled traffic collapses multiplexed keep-alive arms to sustain ~0 (TWP and YARP). Wiki
/// compare-lossy H3 arms still exercise <c>loss%</c> on application-sized short-header datagrams
/// (handshake/ACK-sized exempt); H1/H2 get delay+stall via <see cref="LossyTcpLink"/>.
/// </para>
/// </summary>
internal sealed class LossyUdpLink : IAsyncDisposable
{
    private readonly UdpClient listener;
    private readonly SemaphoreSlim listenerSendGate = new(1, 1);
    private readonly IPEndPoint backend;
    private readonly double lossPercent;
    private readonly CancellationTokenSource cts = new();
    private readonly Random random = new();
    private readonly ConcurrentDictionary<string, ClientRelay> relays = new(StringComparer.Ordinal);
    private Task? loop;

    public int Port { get; }

    private LossyUdpLink(UdpClient listener, IPEndPoint backend, double lossPercent)
    {
        this.listener = listener;
        this.backend = backend;
        this.lossPercent = lossPercent;
        Port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
    }

    public static LossyUdpLink Start(int backendPort, int delayMs, double lossPercent)
    {
        _ = delayMs; // not applied — see class remarks
        // IPv4 loopback only — dual-stack + localhost (::1) broke MsQuic on windows-latest GHA.
        var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Client.ReceiveBufferSize = 1 << 20;
        listener.Client.SendBufferSize = 1 << 20;
        var link = new LossyUdpLink(listener, new IPEndPoint(IPAddress.Loopback, backendPort), lossPercent);
        link.loop = link.AcceptLoopAsync();
        return link;
    }

    public string ListenUrlHttps => $"https://127.0.0.1:{Port}/";

    private async Task AcceptLoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await listener.ReceiveAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            var key = result.RemoteEndPoint.ToString() ?? "unknown";
            if (!relays.TryGetValue(key, out var relay))
            {
                var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                // Larger recv buffer: origin can reply with Retry/Initial before we read.
                socket.Client.ReceiveBufferSize = 1 << 20;
                socket.Client.SendBufferSize = 1 << 20;
                var gate = new SemaphoreSlim(1, 1);
                var created = new ClientRelay(socket, gate, result.RemoteEndPoint);
                if (relays.TryAdd(key, created))
                {
                    relay = created;
                    // Arm backend→client ReceiveAsync BEFORE forwarding the client's first datagram.
                    // Otherwise MsQuic Retry/Initial can land on an empty socket (race; logging
                    // slowed the forward enough to mask it). Already holding the first client
                    // datagram in `result`, so blocking here does not drop peer traffic.
                    await relay.EnsureReceivingAsync(() => RelayBackendToClientAsync(relay));
                }
                else
                {
                    gate.Dispose();
                    socket.Dispose();
                    relay = relays[key];
                }
            }

            var payload = (byte[])result.Buffer.Clone();
            if (ShouldDrop(payload))
                continue;

            _ = ForwardAsync(relay.Socket, relay.SendGate, payload, backend, cts.Token);
        }
    }

    private async Task RelayBackendToClientAsync(ClientRelay relay)
    {
        ValueTask<UdpReceiveResult> receiveTask;
        try
        {
            receiveTask = relay.Socket.ReceiveAsync(cts.Token);
        }
        catch (ObjectDisposedException)
        {
            relay.MarkReceiving();
            return;
        }

        relay.MarkReceiving();

        while (!cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await receiveTask;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                receiveTask = relay.Socket.ReceiveAsync(cts.Token);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            var payload = (byte[])result.Buffer.Clone();
            if (ShouldDrop(payload))
                continue;

            _ = ForwardAsync(listener, listenerSendGate, payload, relay.ClientEndPoint, cts.Token);
        }
    }

    private static async Task ForwardAsync(UdpClient socket, SemaphoreSlim sendGate, byte[] payload,
        IPEndPoint destination, CancellationToken cancellationToken)
    {
        try
        {
            await sendGate.WaitAsync(cancellationToken);
            try
            {
                await socket.SendAsync(payload, destination, cancellationToken);
            }
            finally
            {
                sendGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // ignore
        }
        catch
        {
            // ignore — peer closed / transient UDP errors under loss
        }
    }

    /// <summary>
    /// Drop only application-sized short-header datagrams. Long-header (Initial/Handshake/Retry)
    /// and small ACK/control packets stay — random handshake/ACK loss made lossy H3 ratios
    /// flaky (TWP often &lt;0.50× YARP) without modeling useful body-path impairment.
    /// </summary>
    private bool ShouldDrop(byte[] payload)
    {
        if (lossPercent <= 0)
            return false;
        if (payload.Length == 0)
            return false;
        if ((payload[0] & 0x80) != 0) // QUIC long header
            return false;
        if (payload.Length < 128)
            return false;
        lock (random)
            return random.NextDouble() * 100.0 < lossPercent;
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        try
        {
            listener.Dispose();
        }
        catch
        {
            // ignore
        }

        foreach (var kv in relays)
        {
            try
            {
                kv.Value.SendGate.Dispose();
                kv.Value.Socket.Dispose();
            }
            catch
            {
                // ignore
            }
        }

        listenerSendGate.Dispose();

        if (loop != null)
        {
            try
            {
                await loop;
            }
            catch
            {
                // ignore
            }
        }

        cts.Dispose();
    }

    private sealed class ClientRelay
    {
        private readonly TaskCompletionSource receiving =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ClientRelay(UdpClient socket, SemaphoreSlim sendGate, IPEndPoint clientEndPoint)
        {
            Socket = socket;
            SendGate = sendGate;
            ClientEndPoint = clientEndPoint;
        }

        public UdpClient Socket { get; }
        public SemaphoreSlim SendGate { get; }
        public IPEndPoint ClientEndPoint { get; }

        public void MarkReceiving() => receiving.TrySetResult();

        public async Task EnsureReceivingAsync(Func<Task> startRelay)
        {
            _ = startRelay();
            await receiving.Task;
        }
    }
}
