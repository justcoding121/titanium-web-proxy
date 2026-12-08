using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
///     Allocation and idle-memory gates for the managed TLS stack. The unit job skips <c>TestCategory=Perf</c>.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class TlsParityGuardTests
{
    // Measured 181400 bytes on this PC with the handshake output, flight writers and receive buffer pooled, plus 10 percent.
    private const long HandshakeBudgetBytes = 199540;

    [TestMethod]
    [TestCategory("Perf")]
    public async Task Handshake_StaysWithinBudgetAndOffTheLargeObjectHeap()
    {
        using X509Certificate2 certificate = Certificate();
        for (int i = 0; i < 50; i++)
        {
            await using Pair pair = await Pair.OpenManaged(certificate);
        }

        int gen2 = GC.CollectionCount(2);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await using (Pair measured = await Pair.OpenManaged(certificate))
        {
            _ = measured;
        }

        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.IsTrue(allocated <= HandshakeBudgetBytes, "allocated " + allocated + " bytes, budget " + HandshakeBudgetBytes);
        Assert.AreEqual(gen2, GC.CollectionCount(2), "a handshake allocation reached the large object heap");
    }

    [TestMethod]
    [TestCategory("Perf")]
    public async Task SteadyStateRecord_AllocatesNothingBeyondThePlatformStack()
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("SslStream cannot enable TLS 1.3 on this runtime, so there is no platform arm to compare.");
        }

        // The parity rule is "0 beyond platform", not an absolute zero: on Linux the BCL's own socket
        // and stream plumbing allocates about 184 bytes per record on BOTH stacks (measured on
        // linuxmini: 184.0 managed and 184.0 platform), so an absolute-zero assertion fails there
        // while the managed stack is at parity. Measure the platform arm on the same machine.
        // A hosted runner's two measurements disagree by a few bytes (ubuntu-26.04 reported 367
        // managed against 362 platform), so when the platform arm itself allocates, allow that noise.
        // A Windows arm that allocates nothing still has to stay at zero.
        long platform = await PerRecordAllocation(managed: false, Certificate());
        long managed = await PerRecordAllocation(managed: true, Certificate());
        long slack = platform == 0 ? 0 : 64;
        Assert.IsTrue(managed <= platform + slack,
            "managed " + managed + " bytes per record against platform " + platform);
    }

    private static async Task<long> PerRecordAllocation(bool managed, X509Certificate2 certificate)
    {
        byte[] payload = new byte[1024];
        byte[] clientReceived = new byte[1024];
        byte[] serverReceived = new byte[1024];
        await using Pair pair = await (managed ? Pair.OpenManaged(certificate) : Pair.OpenPlatform(certificate));
        Exception? serverError = null;
        using var finished = new ManualResetEventSlim(false);
        var server = new Thread(() =>
        {
            try
            {
                for (int i = 0; i < 1002; i++)
                {
                    ReadAndWrite(pair.Server, serverReceived, payload);
                }
            }
            catch (Exception ex)
            {
                serverError = ex;
            }
            finally
            {
                finished.Set();
            }
        })
        {
            IsBackground = true,
        };
        server.Start();
        for (int i = 0; i < 2; i++)
        {
            WriteAndRead(pair.Client, payload, clientReceived);
        }

        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < 1000; i++)
        {
            WriteAndRead(pair.Client, payload, clientReceived);
        }

        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        finished.Wait();
        if (serverError is not null)
        {
            throw serverError;
        }

        return allocated / 1000;
    }

    [TestMethod]
    [TestCategory("Perf")]
    [Timeout(180000)]
    public async Task IdleConnections_UseNoMoreMemoryThanThePlatformStack()
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("SslStream cannot enable TLS 1.3 on this runtime, so there is no platform arm to compare.");
        }

        const int count = 200;
        using X509Certificate2 certificate = Certificate();
        long platform = await BytesPerConnection(managed: false, certificate, count);
        long managed = await BytesPerConnection(managed: true, certificate, count);
        Assert.IsTrue(managed <= platform, "managed " + managed + " bytes per idle connection, platform " + platform);
    }

    private static async Task<long> BytesPerConnection(bool managed, X509Certificate2 certificate, int count)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetTotalMemory(forceFullCollection: true);
        List<IDisposable> held = await OpenMany(managed, certificate, count);
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long after = GC.GetTotalMemory(forceFullCollection: true);
            return (after - before) / count;
        }
        finally
        {
            foreach (IDisposable item in held)
            {
                item.Dispose();
            }
        }
    }

    private static async Task<List<IDisposable>> OpenMany(bool managed, X509Certificate2 certificate, int count)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.AreNotEqual(8000, port);
        Assert.AreNotEqual(8866, port);
        Assert.AreNotEqual(9080, port);
        Assert.AreNotEqual(9464, port);
        Task<List<IDisposable>> servers = AcceptServers(listener, certificate, managed, count);
        var clients = new List<IDisposable>(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                var tcp = new TcpClient();
                clients.Add(tcp);
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                clients.Add(await AuthenticateClient(tcp.GetStream(), managed));
            }

            clients.AddRange(await servers);
            return clients;
        }
        catch
        {
            listener.Stop();
            foreach (IDisposable item in clients)
            {
                item.Dispose();
            }

            try
            {
                foreach (IDisposable item in await servers)
                {
                    item.Dispose();
                }
            }
            catch (SocketException)
            {
            }

            throw;
        }
    }

    private static async Task<List<IDisposable>> AcceptServers(TcpListener listener, X509Certificate2 certificate, bool managed, int count)
    {
        var held = new List<IDisposable>(count * 2);
        for (int i = 0; i < count; i++)
        {
            TcpClient tcp = await listener.AcceptTcpClientAsync();
            held.Add(tcp);
            held.Add(await AuthenticateServer(tcp.GetStream(), certificate, managed));
        }

        return held;
    }

    private static async Task<System.IO.Stream> AuthenticateClient(System.IO.Stream inner, bool managed)
    {
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13,
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        };
        if (!managed)
        {
            var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(options);
            return ssl;
        }

        var stream = new TlsStream(inner);
        await stream.AuthenticateAsClientAsync(options);
        return stream;
    }

    private static async Task<System.IO.Stream> AuthenticateServer(System.IO.Stream inner, X509Certificate2 certificate, bool managed)
    {
        var options = new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            EnabledSslProtocols = SslProtocols.Tls13,
        };
        if (!managed)
        {
            var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(options);
            return ssl;
        }

        var stream = new TlsStream(inner);
        await stream.AuthenticateAsServerAsync(options);
        return stream;
    }

    private static void WriteAndRead(System.IO.Stream stream, byte[] payload, byte[] received)
    {
        stream.Write(payload);
        int offset = 0;
        while (offset < received.Length)
        {
            int count = stream.Read(received, offset, received.Length - offset);
            Assert.AreNotEqual(0, count);
            offset += count;
        }
    }

    private static void ReadAndWrite(System.IO.Stream stream, byte[] received, byte[] payload)
    {
        int offset = 0;
        while (offset < payload.Length)
        {
            int count = stream.Read(received, offset, payload.Length - offset);
            Assert.AreNotEqual(0, count);
            offset += count;
        }

        stream.Write(payload);
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), password: null, X509KeyStorageFlags.Exportable);
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly TcpClient _clientTcp;
        private readonly TcpClient _serverTcp;

        private Pair(TcpListener listener, TcpClient clientTcp, TcpClient serverTcp, System.IO.Stream client, System.IO.Stream server)
        {
            _listener = listener;
            _clientTcp = clientTcp;
            _serverTcp = serverTcp;
            Client = client;
            Server = server;
        }

        internal System.IO.Stream Client { get; }

        internal System.IO.Stream Server { get; }

        internal static async Task<Pair> OpenManaged(X509Certificate2 certificate)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> accepted = listener.AcceptTcpClientAsync();
            var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, port);
            TcpClient serverTcp = await accepted;
            var client = new TlsStream(clientTcp.GetStream());
            var server = new TlsStream(serverTcp.GetStream());
            Task serverAuth = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls13,
            });
            await client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            });
            await serverAuth;
            return new Pair(listener, clientTcp, serverTcp, client, server);
        }

        /// <summary>The same topology on <see cref="SslStream"/>, so a guard can compare the two stacks on this machine.</summary>
        internal static async Task<Pair> OpenPlatform(X509Certificate2 certificate)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> accepted = listener.AcceptTcpClientAsync();
            var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, port);
            TcpClient serverTcp = await accepted;
            var client = new SslStream(clientTcp.GetStream(), leaveInnerStreamOpen: false);
            var server = new SslStream(serverTcp.GetStream(), leaveInnerStreamOpen: false);
            Task serverAuth = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls13,
            });
            await client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            });
            await serverAuth;
            return new Pair(listener, clientTcp, serverTcp, client, server);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
            _clientTcp.Dispose();
            _serverTcp.Dispose();
            _listener.Stop();
        }
    }
}
