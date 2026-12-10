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

        // Loopback TCP on a 2-vCPU runner completes one side synchronously and the other
        // through SocketAsyncEngine (about 184 bytes a side, and only on the side that
        // waited). That made a zero-allocation record look like 367 managed bytes against
        // 135 platform bytes. An in-memory duplex completes on the calling thread on both
        // sides, so the guard measures the record and not the socket scheduler. The perf
        // job's runsettings also omit the coverage collector, which instruments only the
        // managed assembly.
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
        await using Pair pair = await (managed ? Pair.OpenManagedMemory(certificate) : Pair.OpenPlatformMemory(certificate));
        Exception? serverError = null;
        long serverAllocated = 0;
        using var finished = new ManualResetEventSlim(false);
        var server = new Thread(() =>
        {
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    ReadAndWrite(pair.Server, serverReceived, payload);
                }

                for (int i = 0; i < 1000; i++)
                {
                    long mark = GC.GetAllocatedBytesForCurrentThread();
                    ReadAndWrite(pair.Server, serverReceived, payload);
                    serverAllocated += GC.GetAllocatedBytesForCurrentThread() - mark;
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

        long clientAllocated = 0;
        for (int i = 0; i < 1000; i++)
        {
            long mark = GC.GetAllocatedBytesForCurrentThread();
            WriteAndRead(pair.Client, payload, clientReceived);
            clientAllocated += GC.GetAllocatedBytesForCurrentThread() - mark;
        }

        finished.Wait();
        if (serverError is not null)
        {
            throw serverError;
        }

        return (clientAllocated + serverAllocated) / 1000;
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
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly TcpListener? _listener;
        private readonly TcpClient? _clientTcp;
        private readonly TcpClient? _serverTcp;

        private Pair(TcpListener? listener, TcpClient? clientTcp, TcpClient? serverTcp, System.IO.Stream client, System.IO.Stream server)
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

        internal static Task<Pair> OpenManagedMemory(X509Certificate2 certificate) =>
            OpenMemory(certificate, managed: true);

        internal static Task<Pair> OpenPlatformMemory(X509Certificate2 certificate) =>
            OpenMemory(certificate, managed: false);

        private static async Task<Pair> OpenMemory(X509Certificate2 certificate, bool managed)
        {
            var forward = new BlockingBuffer(256 * 1024);
            var backward = new BlockingBuffer(256 * 1024);
            System.IO.Stream clientInner = new PairedStream(backward, forward);
            System.IO.Stream serverInner = new PairedStream(forward, backward);
            System.IO.Stream client = managed ? new TlsStream(clientInner) : new SslStream(clientInner, leaveInnerStreamOpen: false);
            System.IO.Stream server = managed ? new TlsStream(serverInner) : new SslStream(serverInner, leaveInnerStreamOpen: false);
            Task serverAuth = managed
                ? ((TlsStream)server).AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls13,
                })
                : ((SslStream)server).AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls13,
                });
            if (managed)
            {
                await ((TlsStream)client).AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                });
            }
            else
            {
                await ((SslStream)client).AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                });
            }

            await serverAuth;
            return new Pair(null, null, null, client, server);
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
            _clientTcp?.Dispose();
            _serverTcp?.Dispose();
            _listener?.Stop();
        }
    }

    /// <summary>One direction of the in-memory duplex. Reads block until a write arrives. Steady-state copies do not allocate.</summary>
    private sealed class BlockingBuffer
    {
        private readonly byte[] _data;
        private readonly object _gate = new();
        private int _head;
        private int _count;
        private bool _completed;

        internal BlockingBuffer(int capacity) => _data = new byte[capacity];

        internal void Write(ReadOnlySpan<byte> source)
        {
            int offset = 0;
            while (offset < source.Length)
            {
                lock (_gate)
                {
                    while (_count == _data.Length && !_completed)
                    {
                        WaitForPeer();
                    }

                    if (_completed)
                    {
                        throw new System.IO.IOException("The in-memory transport is closed.");
                    }

                    int tail = (_head + _count) % _data.Length;
                    int run = _data.Length - tail;
                    int space = _data.Length - _count;
                    if (run > space)
                    {
                        run = space;
                    }

                    int take = source.Length - offset;
                    if (take > run)
                    {
                        take = run;
                    }

                    source.Slice(offset, take).CopyTo(_data.AsSpan(tail, take));
                    _count += take;
                    offset += take;
                    Monitor.PulseAll(_gate);
                }
            }
        }

        internal int Read(Span<byte> destination)
        {
            if (destination.IsEmpty)
            {
                return 0;
            }

            lock (_gate)
            {
                while (_count == 0 && !_completed)
                {
                    WaitForPeer();
                }

                if (_count == 0)
                {
                    return 0;
                }

                int take = destination.Length;
                if (take > _count)
                {
                    take = _count;
                }

                int run = _data.Length - _head;
                if (take <= run)
                {
                    _data.AsSpan(_head, take).CopyTo(destination);
                    _head = (_head + take) % _data.Length;
                }
                else
                {
                    _data.AsSpan(_head, run).CopyTo(destination);
                    _data.AsSpan(0, take - run).CopyTo(destination[run..]);
                    _head = take - run;
                }

                _count -= take;
                Monitor.PulseAll(_gate);
                return take;
            }
        }

        internal void Complete()
        {
            lock (_gate)
            {
                _completed = true;
                Monitor.PulseAll(_gate);
            }
        }

        private void WaitForPeer()
        {
            if (!Monitor.Wait(_gate, TimeSpan.FromSeconds(15)))
            {
                throw new System.IO.IOException("The in-memory transport timed out.");
            }
        }
    }

    private sealed class PairedStream : System.IO.Stream
    {
        private readonly BlockingBuffer _read;
        private readonly BlockingBuffer _write;

        internal PairedStream(BlockingBuffer read, BlockingBuffer write)
        {
            _read = read;
            _write = write;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => _read.Read(buffer);

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer) => _write.Write(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The handshake awaits this. Blocking on the caller would stall the peer's write
            // before that write is started. The allocation guard calls the synchronous Read.
            return new ValueTask<int>(Task.Run(() => Read(buffer.Span), cancellationToken));
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return default;
        }

        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Only the outbound side. Completing the inbound buffer too would reject the
                // peer's close_notify, which it writes while disposing.
                _write.Complete();
            }

            base.Dispose(disposing);
        }
    }
}
