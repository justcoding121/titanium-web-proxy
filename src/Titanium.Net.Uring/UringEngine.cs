using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Net.Uring;

/// <summary>
/// The io_uring socket engine behind the proxy's sockets. Off unless <c>TITANIUM_URING=1</c>; <c>TITANIUM_URING=0</c> forces it off. Linux only. The first use
/// starts the rings and runs a probe that creates each ring, pins the registered buffer and moves bytes across a loopback pair; if any step fails the
/// engine stays off for the life of the process and every caller keeps the portable socket path.
/// </summary>
public static class UringEngine
{
    /// <summary>The environment switch. Only the value <c>1</c> turns the engine on.</summary>
    public const string EnvironmentVariable = "TITANIUM_URING";

    /// <summary>The environment variable that sets how many rings the engine runs. The default depends on the processor count.</summary>
    public const string RingCountVariable = "TITANIUM_URING_RINGS";

    private static readonly object StartGate = new();

    private static readonly ConditionalWeakTable<Socket, UringConnection> Connections = new();

    private static readonly ConditionalWeakTable<Socket, AcceptState> Listeners = new();

    private static UringLoop[] _loops = [];

    private static int _state;

    private static int _next;

    private static string? _reason;

    internal static bool SimulateRingFailure;

    internal static bool SimulateRegisterFailure;

    internal static bool SimulateProbeFailure;

    /// <summary>True when the engine was asked for, the platform supports it, and the startup probe passed.</summary>
    public static bool IsEnabled
    {
        get
        {
            int state = Volatile.Read(ref _state);
            if (state == 1)
            {
                return true;
            }

            if (state == 2 || !IsRequested)
            {
                return false;
            }

            return Start();
        }
    }

    /// <summary>Why the engine is not running, or null when it is running or was never asked for.</summary>
    public static string? DisabledReason => _reason;

    /// <summary>The number of rings that are running.</summary>
    public static int RingCount => _loops.Length;

    private static bool IsRequested
    {
        get
        {
            if (!UringNative.IsSupportedPlatform())
            {
                return false;
            }

            return string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "1", StringComparison.Ordinal);
        }
    }

    private static bool Start()
    {
        lock (StartGate)
        {
            if (_state != 0)
            {
                return _state == 1;
            }

            int count = RingsWanted();
            var loops = new UringLoop[count];
            try
            {
                for (int i = 0; i < count; i++)
                {
                    loops[i] = new UringLoop(i);
                    loops[i].Start();
                }

                for (int i = 0; i < count; i++)
                {
                    if (!loops[i].WaitReady(10_000))
                    {
                        throw new InvalidOperationException(loops[i].InitError?.Message ?? "A ring did not start in time.");
                    }
                }

                _loops = loops;
                if (SimulateProbeFailure || !SelfTest())
                {
                    throw new InvalidOperationException(_reason ?? "The loopback probe did not move bytes through the ring.");
                }

                Volatile.Write(ref _state, 1);
                return true;
            }
            catch (Exception ex)
            {
                _reason = ex.Message;
                Volatile.Write(ref _state, 2);
                _loops = [];
                foreach (UringLoop loop in loops)
                {
                    loop?.Stop();
                }

                return false;
            }
        }
    }

    private static int RingsWanted()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable(RingCountVariable), out int configured) && configured > 0)
        {
            return Math.Min(configured, 16);
        }

        return Math.Clamp(Environment.ProcessorCount / 4, 1, 3);
    }

    /// <summary>Accept, connect, send and receive across loopback through the engine itself, so a kernel that accepts the ring but not the operations is caught here.</summary>
    private static bool SelfTest()
    {
        try
        {
            using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(4);
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ValueTask<Socket> accepting = AcceptAsync(listener, cancel.Token);
            Socket raw = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Socket client = ConnectAsync(raw, ((IPEndPoint)listener.LocalEndPoint!).Address, ((IPEndPoint)listener.LocalEndPoint).Port, cancel.Token).GetAwaiter().GetResult();
            Socket server = accepting.AsTask().GetAwaiter().GetResult();
            try
            {
                Stream clientStream = new UringNetworkStream(Find(client)!, ownsSocket: false);
                Stream serverStream = new UringNetworkStream(Find(server)!, ownsSocket: false);

                byte[] message = [1, 2, 3, 4, 5, 6, 7, 8];
                clientStream.Write(message, 0, message.Length);
                byte[] received = new byte[16];
                int read = serverStream.ReadAsync(received, 0, received.Length, cancel.Token).GetAwaiter().GetResult();
                serverStream.Write(received, 0, read);
                int echoed = clientStream.ReadAsync(received, 0, received.Length, cancel.Token).GetAwaiter().GetResult();
                return read == message.Length && echoed == message.Length && received.AsSpan(0, echoed).SequenceEqual(message);
            }
            finally
            {
                Release(client, closeSocket: true);
                Release(server, closeSocket: true);
                StopListening(listener);
            }
        }
        catch (Exception ex)
        {
            _reason = "The loopback probe failed: " + ex.Message;
            return false;
        }
    }

    private static UringLoop PickLoop()
    {
        UringLoop[] loops = _loops;
        return loops[(int)((uint)Interlocked.Increment(ref _next) % (uint)loops.Length)];
    }

    internal static UringConnection Attach(Socket socket, UringLoop loop)
    {
        var connection = new UringConnection(loop, socket);
        Connections.AddOrUpdate(socket, connection);
        return connection;
    }

    internal static UringConnection? Find(Socket socket)
    {
        return Connections.TryGetValue(socket, out UringConnection? connection) ? connection : null;
    }

    internal static void Forget(Socket socket)
    {
        Connections.Remove(socket);
    }

    /// <summary>
    /// Accepts the next connection on a listening socket through one multishot accept. The accept stays armed between calls, so a burst of connections
    /// costs no submission per connection. Cancelling the token ends the accept and waits for the kernel to let go of the listening socket.
    /// </summary>
    public static async ValueTask<Socket> AcceptAsync(Socket listener, CancellationToken cancellationToken)
    {
        if (!Listeners.TryGetValue(listener, out AcceptState? state) || state.Stopped)
        {
            state = new AcceptState(_loops[0], listener);
            Listeners.AddOrUpdate(listener, state);
        }

        int descriptor = await state.Next(cancellationToken).ConfigureAwait(false);
        Socket accepted;
        try
        {
            accepted = new Socket(new SafeSocketHandle(descriptor, ownsHandle: true));
        }
        catch
        {
            _ = UringNative.Close(descriptor);
            throw;
        }

        Attach(accepted, PickLoop());
        return accepted;
    }

    /// <summary>Ends the multishot accept on a listening socket, if there is one, before the caller closes it.</summary>
    public static void StopListening(Socket listener)
    {
        if (Listeners.TryGetValue(listener, out AcceptState? state))
        {
            state.Stop();
        }
    }

    /// <summary>A task that completes when the socket has bytes or has closed, without reading them. Null when the engine does not hold this socket.</summary>
    public static Task<int>? TryWaitReadable(Socket socket, CancellationToken cancellationToken)
    {
        UringConnection? connection = Find(socket);
        if (connection == null)
        {
            return null;
        }

        try
        {
            return connection.Recv.Start(Memory<byte>.Empty, cancellationToken).AsTask();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return Task.FromException<int>(ex);
        }
    }

    /// <summary>A stream over the socket that reads and writes through its ring. Null when the engine is off, so the caller builds its usual stream.</summary>
    public static NetworkStream? TryCreateStream(Socket socket, bool ownsSocket)
    {
        if (!IsEnabled)
        {
            return null;
        }

        UringConnection? connection = Find(socket);
        if (connection == null)
        {
            if (!socket.Connected)
            {
                return null;
            }

            connection = Attach(socket, PickLoop());
        }

        return new UringNetworkStream(connection, ownsSocket);
    }

    /// <summary>
    /// Connects through the ring. The kernel finishes the connect on the socket's descriptor; the result is a second <see cref="Socket"/> over a duplicate of
    /// that descriptor, which is the form the framework can tell is connected. The original socket is released. Throws <see cref="SocketException"/> on failure.
    /// </summary>
    public static async Task<Socket> ConnectAsync(Socket socket, IPAddress address, int port, CancellationToken cancellationToken)
    {
        if (socket.AddressFamily == AddressFamily.InterNetworkV6 && address.AddressFamily == AddressFamily.InterNetwork)
        {
            address = address.MapToIPv6();
        }

        UringLoop loop = PickLoop();
        UringConnection connection = Attach(socket, loop);
        var op = new ConnectOp(connection, address, port);
        try
        {
            await op.Start(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            connection.Release(closeSocket: false);
            throw;
        }

        int duplicate = UringNative.Dup(connection.Fd);
        if (duplicate < 0)
        {
            connection.Release(closeSocket: false);
            throw new SocketException((int)SocketError.SocketError);
        }

        Socket connected;
        try
        {
            connected = new Socket(new SafeSocketHandle(duplicate, ownsHandle: true));
        }
        catch
        {
            _ = UringNative.Close(duplicate);
            connection.Release(closeSocket: false);
            throw;
        }

        // The original socket object must not shut the connection down when it is disposed: the connection now lives on the duplicate. So the framework's
        // handle is marked as already released, and the original descriptor is closed here; closing one descriptor leaves the duplicate and the connection alone.
        int original = connection.Fd;
        connection.Release(closeSocket: false);
        socket.SafeHandle.SetHandleAsInvalid();
#pragma warning disable CA1816 // The original object owns nothing now; its finalizer would wait on a handle that will never be released.
        GC.SuppressFinalize(socket);
#pragma warning restore CA1816
        _ = UringNative.Close(original);
        Attach(connected, loop);
        return connected;
    }

    /// <summary>Ends the engine's operations on a socket the caller is about to close. Writes already queued still go out first. A socket the engine does not hold is ignored.</summary>
    public static void Release(Socket socket, bool closeSocket = false)
    {
        Find(socket)?.Release(closeSocket);
    }

    /// <summary>Waits until the writes queued for the socket have reached the kernel, up to the limit. Call before a shutdown or close that would discard them.</summary>
    public static bool Flush(Socket socket, int milliseconds)
    {
        UringConnection? connection = Find(socket);
        return connection == null || connection.WaitForSends(milliseconds);
    }

    internal static long TotalEnters()
    {
        long total = 0;
        foreach (UringLoop loop in _loops)
        {
            total += loop.Enters;
        }

        return total;
    }

    /// <summary>Test hook: forgets the probe result and stops the rings so the next use probes again.</summary>
    internal static void ResetForTests()
    {
        lock (StartGate)
        {
            foreach (UringLoop loop in _loops)
            {
                loop.Stop();
            }

            foreach (UringLoop loop in _loops)
            {
                _ = loop.Join(2000);
            }

            // The kernel gives a ring's locked memory back some moments after the descriptor closes.
            if (_loops.Length > 0)
            {
                Thread.Sleep(250);
            }

            _loops = [];
            _reason = null;
            SimulateRingFailure = false;
            SimulateRegisterFailure = false;
            SimulateProbeFailure = false;
            Volatile.Write(ref _state, 0);
        }
    }
}
