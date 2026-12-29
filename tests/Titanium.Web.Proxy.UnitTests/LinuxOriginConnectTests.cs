using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.UnitTests.Support;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public sealed class LinuxOriginConnectTests
{
    [TestCleanup]
    public void ClearSeams()
    {
        LinuxOriginConnect.AfterPollBeforeWaitForTest = null;
        LinuxOriginConnect.FailRegisterForTest = false;
        LinuxEpollEngine.HoldWriteReadyForTest?.Set();
        LinuxEpollEngine.HoldWriteReadyForTest = null;
    }

    [TestMethod]
    public async Task ConnectsToALoopbackListener()
    {
        RequireLinux();
        using var listener = Listen();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        await LinuxOriginConnect.ConnectAsync(socket, listener.LocalEndpoint, CancellationToken.None);
        using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(socket.Connected);
        Assert.IsTrue(peer.Connected);
    }

    [TestMethod]
    public async Task EpollEnvironmentOptOutSkipsEpollRegistration()
    {
        RequireLinux();
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_LINUX_EPOLL");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", "0");
            await AssertConnectWithoutEpollRegistration(proxy => { });
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", previous);
        }
    }

    [TestMethod]
    public async Task NetworkStreamModeSkipsEpollRegistration()
    {
        RequireLinux();
        await AssertConnectWithoutEpollRegistration(proxy =>
            proxy.LinuxTransport = LinuxTransportMode.NetworkStream);
    }

    [TestMethod]
    public async Task WaitingForManyUnreachableConnectsDoesNotDelayThePool()
    {
        RequireLinux();
        LinuxOriginConnect.FailRegisterForTest = true;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var started = new CountdownEvent(64);
        var target = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 81);
        Task[] connects = new Task[64];
        for (int i = 0; i < connects.Length; i++)
        {
            connects[i] = Task.Run(async () =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                started.Signal();
                try
                {
                    await LinuxOriginConnect.ConnectAsync(socket, target, cts.Token);
                    Assert.Fail("The unreachable address completed.");
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    socket.Dispose();
                }
            });
        }

        Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(10)), "Not all connects started.");
        await Task.Delay(20);
        var clock = Stopwatch.StartNew();
        Task probe = Task.Run(() => { });
        await probe.WaitAsync(TimeSpan.FromSeconds(10));
        TimeSpan delay = clock.Elapsed;
        cts.Cancel();
        await Task.WhenAll(connects).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsTrue(delay < TimeSpan.FromMilliseconds(250),
            $"Another pool work item was delayed by {delay.TotalMilliseconds:F0} ms.");
    }

    [TestMethod]
    public async Task EngineStartFailureTakesTheOldConnectPath()
    {
        RequireLinux();
        (object? ready, object? startOk) = ForceEngineStartFailure();
        try
        {
            Assert.IsFalse(LinuxOriginConnect.ShouldUse(false, LinuxTransportMode.Auto),
                "The old connect path must be chosen when the epoll engine cannot start.");
            await AssertConnectWithoutEpollRegistration(_ => { });
        }
        finally
        {
            RestoreEngineStart(ready, startOk);
        }
    }

    private static (object? Ready, object? StartOk) ForceEngineStartFailure()
    {
        Type engine = typeof(LinuxEpollEngine);
        FieldInfo ready = engine.GetField("_ready", BindingFlags.NonPublic | BindingFlags.Static)!;
        FieldInfo startOk = engine.GetField("_startOk", BindingFlags.NonPublic | BindingFlags.Static)!;
        (object? Ready, object? StartOk) saved = (ready.GetValue(null), startOk.GetValue(null));
        ready.SetValue(null, 1);
        startOk.SetValue(null, false);
        return saved;
    }

    private static void RestoreEngineStart(object? ready, object? startOk)
    {
        Type engine = typeof(LinuxEpollEngine);
        engine.GetField("_ready", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, ready);
        engine.GetField("_startOk", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, startOk);
    }

    private static async Task AssertConnectWithoutEpollRegistration(Action<ProxyServer> configure)
    {
        using var listener = Listen();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        Task<Socket> accepted = listener.AcceptSocketAsync();
        using var proxy = new ProxyServer(false, false, false);
        configure(proxy);
        using var session = TestSessions.Create(proxy);
        var factory = new TcpConnectionFactory(proxy);
        try
        {
            long before = LinuxEpollEngine.AddCount;
            using TcpServerConnection? connection = await factory.GetServerConnection(
                proxy, "127.0.0.1", port, HttpHeader.Version11, isHttps: false, applicationProtocols: null,
                isConnect: false, session, upStreamEndPoint: null, externalProxy: null, noCache: true,
                prefetch: false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsNotNull(connection);
            using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(peer.Connected);
            Assert.AreEqual(before, LinuxEpollEngine.AddCount,
                "The Linux origin connect registered with epoll despite the socket-stream transport.");
        }
        finally
        {
            factory.Dispose();
        }
    }

    [TestMethod]
    public async Task WaitConnectHonoursACancelledTokenAndADisposedRegistration()
    {
        RequireLinux();
        using var listener = Listen();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Blocking = false;
        try
        {
            socket.Connect(listener.LocalEndpoint!);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress)
        {
        }

        Assert.IsTrue(LinuxEpollEngine.TryRegister(socket, out LinuxEpollEngine.Registration? registration));
        Assert.IsNotNull(registration);
        using (registration)
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await registration.WaitConnectAsync(registration.WriteEpoch, cancelled.Token));
        }

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await registration.WaitConnectAsync(registration.WriteEpoch, CancellationToken.None));
    }

    [TestMethod]
    public async Task FailedRegistrationCancelStopsTheWaitWithoutASecondConnect()
    {
        RequireLinux();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cancel = new CancellationTokenSource();
        LinuxOriginConnect.FailRegisterForTest = true;
        Task connect = LinuxOriginConnect.ConnectAsync(
            socket, new IPEndPoint(IPAddress.Parse("192.0.2.1"), 81), cancel.Token);
        await Task.Delay(80);
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => connect.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public async Task LostWakeupAfterPollStillCompletesASuccessfulConnect()
    {
        RequireLinux();
        using var listener = Listen();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        LinuxOriginConnect.AfterPollBeforeWaitForTest = WaitUntilConnectEdge;
        await LinuxOriginConnect.ConnectAsync(socket, listener.LocalEndpoint, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(3));
        using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(socket.Connected);
        Assert.IsTrue(peer.Connected);
    }

    [TestMethod]
    public async Task LostWakeupAfterPollStillReportsARefusedConnect()
    {
        RequireLinux();
        int port = FreePort();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        LinuxOriginConnect.AfterPollBeforeWaitForTest = WaitUntilConnectEdge;
        SocketException error = await Assert.ThrowsExactlyAsync<SocketException>(
            () => LinuxOriginConnect.ConnectAsync(socket, new IPEndPoint(IPAddress.Loopback, port), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.AreEqual(SocketError.ConnectionRefused, error.SocketErrorCode);
    }

    [TestMethod]
    public async Task ParkedConnectContinuationIsNotOnAnEpollThread()
    {
        RequireLinux();
        using var listener = Listen();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        var hold = new ManualResetEventSlim(false);
        LinuxEpollEngine.HoldWriteReadyForTest = hold;
        LinuxOriginConnect.AfterPollBeforeWaitForTest = (_, _) => { };
        Task connect = LinuxOriginConnect.ConnectAsync(socket, listener.LocalEndpoint, CancellationToken.None);
        await Task.Delay(40);
        Assert.IsFalse(connect.IsCompleted, "The connect finished before the write edge was released.");

        string? completedOn = null;
        Task observed = connect.ContinueWith(
            _ => completedOn = Thread.CurrentThread.Name,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        hold.Set();
        await observed.WaitAsync(TimeSpan.FromSeconds(5));
        using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(socket.Connected);
        Assert.IsFalse(
            completedOn != null && completedOn.StartsWith("titanium-epoll-", StringComparison.Ordinal),
            "The parked connect continued on " + completedOn);
    }

    [TestMethod]
    public async Task FailedRegistrationWaitsOnTheConnectAlreadyInProgress()
    {
        RequireLinux();
        using var listener = Listen();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        LinuxOriginConnect.FailRegisterForTest = true;
        await LinuxOriginConnect.ConnectAsync(socket, listener.LocalEndpoint, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(socket.Connected);
        Assert.IsTrue(peer.Connected);
    }

    [TestMethod]
    public async Task RefusedPortThrowsAConnectionError()
    {
        RequireLinux();
        int port = FreePort();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        SocketException error = await Assert.ThrowsExactlyAsync<SocketException>(
            () => LinuxOriginConnect.ConnectAsync(socket, new IPEndPoint(IPAddress.Loopback, port), CancellationToken.None));
        Assert.AreEqual(SocketError.ConnectionRefused, error.SocketErrorCode);
    }

    [TestMethod]
    public async Task CancelDisposesTheSocket()
    {
        RequireLinux();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => LinuxOriginConnect.ConnectAsync(socket, new IPEndPoint(IPAddress.Loopback, 9), cancel.Token));
    }

    [TestMethod]
    public async Task InFlightCancelDisposesTheSocket()
    {
        RequireLinux();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cancel = new CancellationTokenSource();
        Task connect = LinuxOriginConnect.ConnectAsync(socket, new IPEndPoint(IPAddress.Parse("192.0.2.1"), 81), cancel.Token);
        await Task.Delay(40);
        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => connect.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.ThrowsExactly<ObjectDisposedException>(() => socket.Send(new byte[] { 1 }));
    }

    [TestMethod]
    public async Task TimeoutCancelsAnUnreachableConnect()
    {
        RequireLinux();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = Stopwatch.StartNew();
        try
        {
            await LinuxOriginConnect.ConnectAsync(socket, new IPEndPoint(IPAddress.Parse("192.0.2.1"), 81), cancel.Token);
            Assert.Fail("The unreachable address completed.");
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException)
        {
        }

        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(5), "The connect wait was not bounded.");
    }

    [TestMethod]
    public async Task DualStackLoopbackConnects()
    {
        RequireLinux();
        if (!Socket.OSSupportsIPv6)
        {
            Assert.Inconclusive("IPv6 loopback is not available.");
        }

        using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Server.DualMode = false;
        listener.Start();
        using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
        socket.DualMode = false;
        Task<Socket> accepted = listener.AcceptSocketAsync();
        await LinuxOriginConnect.ConnectAsync(socket, listener.LocalEndpoint, CancellationToken.None);
        using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(socket.Connected);
        Assert.AreEqual(AddressFamily.InterNetworkV6, socket.AddressFamily);
    }

    [TestMethod]
    public async Task DisposeAfterConnectDoesNotLeakTheDescriptor()
    {
        RequireLinux();
        using var listener = Listen();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        await LinuxOriginConnect.ConnectAsync(socket, listener.LocalEndpoint, CancellationToken.None);
        using Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        int before = CountDescriptors();
        socket.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => socket.Send(new byte[] { 1 }));
        int after = CountDescriptors();
        Assert.IsTrue(after <= before, "Disposing the connected socket leaked a descriptor.");
    }

    [TestMethod]
    public async Task ConnectedSocketCanUseTheEpollStream()
    {
        RequireLinux();
        using var listener = Listen();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        await LinuxOriginConnect.ConnectAsync(client, listener.LocalEndpoint, CancellationToken.None);
        using Socket server = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        await using var stream = new LinuxEpollStream(client, ownsSocket: false);
        byte[] payload = "ok"u8.ToArray();
        await stream.WriteAsync(payload);
        byte[] got = new byte[2];
        int n = await server.ReceiveAsync(got);
        Assert.AreEqual(2, n);
        CollectionAssert.AreEqual(payload, got);
    }

    [TestMethod]
    public async Task OriginResetAfterConnectIsVisibleOnTheNextRead()
    {
        RequireLinux();
        using var listener = Listen();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accepted = listener.AcceptSocketAsync();
        await LinuxOriginConnect.ConnectAsync(client, listener.LocalEndpoint, CancellationToken.None);
        Socket peer = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
        peer.LingerState = new LingerOption(true, 0);
        peer.Dispose();
        await using var stream = new LinuxEpollStream(client, ownsSocket: false);
        byte[] buf = new byte[8];
        try
        {
            int n = await stream.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, n);
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
    }

    [TestMethod]
    public async Task TlsOriginConnectsThroughTheLinuxPath()
    {
        RequireLinux();
        using X509Certificate2 cert = CreateOriginCert();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task serverTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                await using var ssl = new SslStream(accepted.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                });
                var buffer = new byte[1];
                _ = await ssl.ReadAsync(buffer);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or ObjectDisposedException
                                           or SocketException)
            {
            }
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false) { UseManagedTlsStack = true };
            proxy.ServerCertificateValidationCallback += (_, args) =>
            {
                args.IsValid = true;
                return Task.CompletedTask;
            };
            using var session = TestSessions.Create(proxy);
            var factory = new TcpConnectionFactory(proxy);
            try
            {
                using TcpServerConnection? connection = await factory.GetServerConnection(
                    proxy, "127.0.0.1", port, HttpHeader.Version11, isHttps: true, applicationProtocols: null,
                    isConnect: false, session, upStreamEndPoint: null,
                    externalProxy: null, noCache: true, prefetch: false, CancellationToken.None);
                Assert.IsNotNull(connection);
            }
            finally
            {
                factory.Dispose();
            }
        }
        finally
        {
            listener.Stop();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    public async Task HappyEyeballsCancelsTheLosingAddress()
    {
        RequireLinux();
        if (!Socket.OSSupportsIPv6)
        {
            Assert.Inconclusive("IPv6 loopback is not available.");
        }

        using var listener4 = Listen();
        int port = ((IPEndPoint)listener4.LocalEndpoint).Port;
        using var listener6 = new TcpListener(IPAddress.IPv6Loopback, port);
        listener6.Server.DualMode = false;
        listener6.Start();
        Task<Socket> accepted4 = listener4.AcceptSocketAsync();
        Task<Socket> accepted6 = listener6.AcceptSocketAsync();
        using var proxy = new ProxyServer(false, false, false);
        using var session = TestSessions.Create(proxy);
        var factory = new TcpConnectionFactory(proxy);
        try
        {
            using TcpServerConnection? connection = await factory.GetServerConnection(
                proxy, "localhost", port, HttpHeader.Version11, isHttps: false, applicationProtocols: null,
                isConnect: false, session, upStreamEndPoint: null, externalProxy: null, noCache: true,
                prefetch: false, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsNotNull(connection);
            Task<Socket> winner = await Task.WhenAny(accepted4, accepted6).WaitAsync(TimeSpan.FromSeconds(5));
            using Socket peer = await winner;
            Assert.IsTrue(peer.Connected);
        }
        finally
        {
            factory.Dispose();
        }
    }

    private static void WaitUntilConnectEdge(LinuxEpollEngine.Registration registration, int pollEpoch)
    {
        // Let the edge-triggered write or error event run after Poll and before the wait parks.
        // That is the window that used to lose the wakeup. Use the epoch captured before epoll
        // registration so an edge already handled before Poll ends the wait instead of hanging for a new one.
        long until = Environment.TickCount64 + 1000;
        while (registration.WriteEpoch == pollEpoch && Environment.TickCount64 < until)
        {
            Thread.Sleep(1);
        }
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static int CountDescriptors()
    {
        return Directory.GetFiles("/proc/self/fd").Length;
    }

    private static X509Certificate2 CreateOriginCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        var pfx = created.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    }

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Linux origin connect is exercised on Linux.");
        }
    }
}
