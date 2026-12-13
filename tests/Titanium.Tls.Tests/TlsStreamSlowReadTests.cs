using System;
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

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class TlsStreamSlowReadTests
{
    [TestMethod]
    public async Task SynchronousTransportReadCompletesWithoutWaiting()
    {
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        (TlsStream client, TlsStream server, SyncTransport transport) pair = await PairSync();
        await using TlsStream clientStream = pair.client;
        await using TlsStream server = pair.server;
        await clientStream.WriteAsync(payload);
        WaitUntil(() => pair.transport.Available > 0);

        var buffer = new byte[payload.Length];
        ValueTask<int> read = server.ReadAsync(buffer);
        Assert.IsTrue(read.IsCompletedSuccessfully);
        Assert.AreEqual(payload.Length, await read);
        CollectionAssert.AreEqual(payload, buffer);
    }

    [TestMethod]
    public async Task RepeatedSlowReadsReuseTheSameSourceAndStaySmall()
    {
        byte[] payload = [9, 8, 7, 6];
        (TlsStream client, TlsStream server, SyncTransport transport) pair = await PairSync();
        await using TlsStream clientStream = pair.client;
        await using TlsStream server = pair.server;

        for (var i = 0; i < 33; i++)
        {
            await clientStream.WriteAsync(payload);
        }

        WaitUntil(() => pair.transport.Available > 0);
        var buffer = new byte[payload.Length];
        Assert.AreEqual(payload.Length, await server.ReadAsync(buffer));
        object? source = Source(server);
        Assert.IsNotNull(source);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 32; i++)
        {
            ValueTask<int> read = server.ReadAsync(buffer);
            Assert.IsTrue(read.IsCompletedSuccessfully, "a queued record should finish on the reusable source");
            Assert.AreEqual(payload.Length, await read);
            CollectionAssert.AreEqual(payload, buffer);
        }

        long each = (GC.GetAllocatedBytesForCurrentThread() - before) / 32;
        // The reusable source is one object for every read. A fresh state-machine box is a few hundred
        // bytes on top of the cipher, so a read that stays under that and reuses the source did not box.
        Assert.IsTrue(each < 480, $"allocated {each} bytes per read");
        Assert.AreSame(source, Source(server));
    }

    [TestMethod]
    public async Task OneByteFragmentsReassembleToThePlaintext()
    {
        byte[] payload = new byte[48];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)i;
        }

        var pair = await Pair(oneByte: true);
        await using TlsStream clientStream = pair.client;
        await using TlsStream server = pair.server;
        await clientStream.WriteAsync(payload);
        var buffer = new byte[payload.Length];
        Assert.AreEqual(payload.Length, await server.ReadAsync(buffer));
        CollectionAssert.AreEqual(payload, buffer);
    }

    [TestMethod]
    public async Task ShutdownReturnsZero()
    {
        var pair = await Pair();
        await using TlsStream server = pair.server;
        await pair.client.WriteAsync(new byte[] { 1 });
        Assert.AreEqual(1, await server.ReadAsync(new byte[1]));
        await pair.client.ShutdownAsync();
        await pair.client.DisposeAsync();
        Assert.AreEqual(0, await server.ReadAsync(new byte[8]));
        Assert.AreEqual(0, await server.ReadAsync(new byte[8]));
    }

    [TestMethod]
    public async Task TransportExceptionPropagates()
    {
        var pair = await Pair(pausable: true);
        await using TlsStream clientStream = pair.client;
        await using TlsStream server = pair.server;
        pair.transport.FailNext(new IOException("transport failed"));
#pragma warning disable CA2022
        await Assert.ThrowsExceptionAsync<IOException>(async () =>
        {
            int read = await server.ReadAsync(new byte[8]);
            Assert.Fail($"read returned {read}");
        });
#pragma warning restore CA2022
        _ = clientStream;
    }

    [TestMethod]
    public async Task CancellingAParkedReadBreaksTheStream()
    {
        var pair = await Pair(pausable: true);
        await using TlsStream clientStream = pair.client;
        await using TlsStream server = pair.server;
        pair.transport.Block();
        using var cancel = new CancellationTokenSource();
        ValueTask<int> read = server.ReadAsync(new byte[8], cancel.Token);
        cancel.Cancel();
        try
        {
            await read;
            Assert.Fail("parked read completed");
        }
        catch (OperationCanceledException)
        {
        }
#pragma warning disable CA2022
        IOException broken = await Assert.ThrowsExceptionAsync<IOException>(async () =>
        {
            int read = await server.ReadAsync(new byte[8]);
            Assert.Fail($"read returned {read}");
        });
#pragma warning restore CA2022
        StringAssert.Contains(broken.Message, "cancelled");
        _ = clientStream;
    }

    [TestMethod]
    public async Task ACompletedCancelledSocketReadBreaksTheStream()
    {
        var pair = await Pair(pausable: true);
        await using TlsStream clientStream = pair.client;
        await using TlsStream server = pair.server;
        pair.transport.CancelNext();
#pragma warning disable CA2022
        try
        {
            int read = await server.ReadAsync(new byte[8]);
            Assert.Fail($"read returned {read}");
        }
        catch (OperationCanceledException)
        {
        }

        IOException broken = await Assert.ThrowsExceptionAsync<IOException>(async () =>
        {
            int read = await server.ReadAsync(new byte[8]);
            Assert.Fail($"read returned {read}");
        });
#pragma warning restore CA2022
        StringAssert.Contains(broken.Message, "cancelled");
        _ = clientStream;
    }

    [TestMethod]
    public async Task ReusableSourceWaitsWhileTheFallbackHoldsTheGate()
    {
        byte[] first = [1, 2, 3, 4];
        byte[] second = [5, 6, 7, 8];
        byte[] third = [9, 8, 7, 6];
        var pair = await Pair(pausable: true);
        await using TlsStream clientStream = pair.client;
        await using TlsStream server = pair.server;
        int started = pair.transport.Entries;
        pair.transport.Block();
        var bufferA = new byte[4];
        var bufferB = new byte[4];
        var bufferC = new byte[4];
        ValueTask<int> readA = server.ReadAsync(bufferA);
        ValueTask<int> readB = server.ReadAsync(bufferB);
        await pair.transport.WaitForEntries(started + 1);

        await clientStream.WriteAsync(first);
        pair.transport.Release();
        Assert.AreEqual(4, await readA.AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        await pair.transport.WaitForEntries(started + 2);

        ValueTask<int> readC = server.ReadAsync(bufferC);
        Assert.IsFalse(readC.IsCompleted);

        await clientStream.WriteAsync(second);
        Assert.AreEqual(4, await readB.AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        CollectionAssert.AreEqual(second, bufferB);
        await clientStream.WriteAsync(third);
        Assert.AreEqual(4, await readC.AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        CollectionAssert.AreEqual(third, bufferC);
        CollectionAssert.AreEqual(first, bufferA);
    }

    [TestMethod]
    public async Task OverlappingReadsUseTheFallbackAndBothComplete()
    {
        byte[] first = [1, 2, 3, 4];
        byte[] second = [5, 6, 7, 8];
        var pair = await Pair(pausable: true);
        await using TlsStream clientStream = pair.client;
        await using TlsStream server = pair.server;
        pair.transport.Block();
        var bufferA = new byte[4];
        var bufferB = new byte[4];
        ValueTask<int> readA = server.ReadAsync(bufferA);
        ValueTask<int> readB = server.ReadAsync(bufferB);
        pair.transport.Release();
        await clientStream.WriteAsync(first);
        Assert.AreEqual(4, await readA);
        CollectionAssert.AreEqual(first, bufferA);
        await clientStream.WriteAsync(second);
        Assert.AreEqual(4, await readB);
        CollectionAssert.AreEqual(second, bufferB);
    }

    [TestMethod]
    public async Task DisposeCompletesAParkedRead()
    {
        var pair = await Pair(pausable: true);
        await using TlsStream clientStream = pair.client;
        TlsStream server = pair.server;
        pair.transport.Block();
        ValueTask<int> read = server.ReadAsync(new byte[8]);
        Task readTask = read.AsTask();
        Task dispose = server.DisposeAsync().AsTask();
        Task finished = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.AreSame(readTask, finished);
        await dispose;
#pragma warning disable CA2022
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(async () =>
        {
            int ignored = await server.ReadAsync(new byte[1]);
            Assert.Fail($"read returned {ignored}");
        });
#pragma warning restore CA2022
        _ = clientStream;
    }

    private static object? Source(TlsStream stream) =>
        typeof(TlsStream).GetField("_slowRead", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(stream);

    private static async Task<(TlsStream client, TlsStream server, SyncTransport transport)> PairSync()
    {
        (TlsStream client, TlsStream server, Stream inner) pair = await Open(sync: true);
        return (pair.client, pair.server, (SyncTransport)pair.inner);
    }

    private static async Task<(TlsStream client, TlsStream server, PausableTransport transport)> Pair(bool oneByte = false, bool pausable = false)
    {
        (TlsStream client, TlsStream server, Stream inner) pair = await Open(oneByte, pausable, sync: false);
        return (pair.client, pair.server, (PausableTransport)pair.inner);
    }

    private static async Task<(TlsStream client, TlsStream server, Stream inner)> Open(bool oneByte = false, bool pausable = false, bool sync = false)
    {
        using X509Certificate2 certificate = Certificate();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<TcpClient> accept = listener.AcceptTcpClientAsync();
        var clientTcp = new TcpClient();
        clientTcp.Connect((IPEndPoint)listener.LocalEndpoint);
        TcpClient serverTcp = await accept;
        listener.Stop();
        Stream raw = serverTcp.GetStream();
        Stream serverInner = raw;
        Stream returned = raw;
        if (sync)
        {
            var wrapped = new SyncTransport((NetworkStream)raw);
            serverInner = wrapped;
            returned = wrapped;
        }
        else
        {
            var transport = new PausableTransport(raw);
            returned = transport;
            serverInner = oneByte ? new OneByte(transport) : pausable ? transport : raw;
        }

        var server = new TlsStream(serverInner, leaveInnerStreamOpen: false);
        var client = new TlsStream(clientTcp.GetStream());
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
        return (client, server, returned);
    }

    private static void WaitUntil(Func<bool> ready)
    {
        var until = Environment.TickCount64 + 2000;
        while (!ready())
        {
            if (Environment.TickCount64 > until)
            {
                throw new TimeoutException("transport data did not arrive");
            }

            Thread.Sleep(1);
        }
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private sealed class SyncTransport : Stream
    {
        private readonly NetworkStream _inner;
        public SyncTransport(NetworkStream inner) => _inner = inner;
        public int Available => _inner.DataAvailable ? _inner.Socket.Available : 0;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_inner.DataAvailable)
            {
                return new ValueTask<int>(_inner.Read(buffer.Span));
            }

            return _inner.ReadAsync(buffer, cancellationToken);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class OneByte : Stream
    {
        private readonly Stream _inner;
        public OneByte(Stream inner) => _inner = inner;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            buffer.Length == 0 ? new ValueTask<int>(0) : _inner.ReadAsync(buffer.Slice(0, 1), cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [TestMethod]
    public async Task InlineContinuationReclaimsTheSourceAcrossBackToBackReads()
    {
        const int reads = 24;
        byte[] payload = [1, 2, 3, 4];
        (TlsStream client, TlsStream server, SyncTransport transport) pair = await PairSync();
        await using TlsStream clientStream = pair.client;
        await using TlsStream server = pair.server;

        var expected = new byte[reads * payload.Length];
        for (var i = 0; i < reads; i++)
        {
            payload[0] = (byte)i;
            payload.AsSpan().CopyTo(expected.AsSpan(i * payload.Length));
            await clientStream.WriteAsync(payload);
        }

        WaitUntil(() => pair.transport.Available > 0);
        int fallbacks = server.SlowReadFallbacks;
        var received = new byte[expected.Length];
        var offset = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Next()
        {
            if (offset >= received.Length)
            {
                done.TrySetResult();
                return;
            }

            var window = received.AsMemory(offset, payload.Length);
            ValueTask<int> read = server.ReadAsync(window);
            var awaiter = read.GetAwaiter();
            awaiter.OnCompleted(() =>
            {
                try
                {
                    offset += awaiter.GetResult();
                    Next();
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);
                }
            });
        }

        Next();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(fallbacks, server.SlowReadFallbacks, "an inline continuation must reclaim the source, not fall back");
        CollectionAssert.AreEqual(expected, received);
    }

    private sealed class PausableTransport : Stream
    {
        private readonly Stream _inner;
        private TaskCompletionSource<bool>? _block;
        private TaskCompletionSource<bool>? _entriesReached;
        private Exception? _fail;
        private int _entries;
        private int _signalAt = -1;
        private bool _cancelNext;
        public PausableTransport(Stream inner) => _inner = inner;
        public int Entries => Volatile.Read(ref _entries);
        public void Block() => _block = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _block?.TrySetResult(true);
        public void FailNext(Exception exception) => _fail = exception;
        public void CancelNext() => _cancelNext = true;
        public async Task WaitForEntries(int count)
        {
            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _entriesReached = signal;
            Volatile.Write(ref _signalAt, count);
            if (Volatile.Read(ref _entries) >= count)
            {
                signal.TrySetResult(true);
            }

            await signal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int seen = Interlocked.Increment(ref _entries);
            if (seen >= Volatile.Read(ref _signalAt))
            {
                _entriesReached?.TrySetResult(true);
            }

            if (_cancelNext)
            {
                _cancelNext = false;
                return ValueTask.FromCanceled<int>(new CancellationToken(canceled: true));
            }

            if (_fail is Exception exception)
            {
                _fail = null;
                return ValueTask.FromException<int>(exception);
            }

            return ReadCore(buffer, cancellationToken);
        }

        private async ValueTask<int> ReadCore(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool>? block = _block;
            if (block != null)
            {
                await block.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _block?.TrySetResult(true);
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
