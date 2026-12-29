using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// The H1 overlap load generator must treat a peer that closes before sending a response head as a
/// per-request error, not an unhandled exception. On macOS the SslStream read continuation runs
/// inside the Network.framework completion callback, where throwing aborts the probe process
/// (dotnet/runtime#138774).
/// </summary>
[TestClass]
public class RpsLoadProbeEofTests
{
    [TestMethod]
    public async Task ReadUntilHeadersAsync_ReturnsNull_WhenPeerClosesBeforeHeaders()
    {
        using var connection = new Http1OverlapLoadGenerator.Connection(new EofStream());

        var header = await connection.ReadUntilHeadersAsync(CancellationToken.None);

        Assert.IsNull(header);
    }

    [TestMethod]
    public async Task RunOverlappedPostAsync_ThrowsEndOfStream_NotNullReference_WhenPeerClosesBeforeHeaders()
    {
        using var connection = new Http1OverlapLoadGenerator.Connection(new EofStream());
        var target = new Uri("http://127.0.0.1:1/");
        var body = new byte[1024];

        var ex = await Assert.ThrowsExactlyAsync<EndOfStreamException>(
            () => connection.RunOverlappedPostAsync(target, body, earlyAfter: 16, CancellationToken.None));

        Assert.AreEqual("EOF before HTTP headers.", ex.Message);
    }

    [TestMethod]
    public async Task ReadUntilHeadersAsync_ReturnsNull_WhenReadAsyncThrowsEndOfStream()
    {
        using var connection = new Http1OverlapLoadGenerator.Connection(new ThrowingEofStream());

        var header = await connection.ReadUntilHeadersAsync(CancellationToken.None);

        Assert.IsNull(header);
    }

    [TestMethod]
    public async Task RunOverlappedPostAsync_ThrowsEndOfStream_NotNullReference_WhenReadAsyncThrowsEndOfStream()
    {
        using var connection = new Http1OverlapLoadGenerator.Connection(new ThrowingEofStream());
        var target = new Uri("http://127.0.0.1:1/");
        var body = new byte[1024];

        var ex = await Assert.ThrowsExactlyAsync<EndOfStreamException>(
            () => connection.RunOverlappedPostAsync(target, body, earlyAfter: 16, CancellationToken.None));

        Assert.AreEqual("EOF before HTTP headers.", ex.Message);
    }

    [TestMethod]
    public async Task ReadStatusAndDrainAsync_TreatsEndOfStreamDuringBodyDrainAsEof()
    {
        using var connection = new Http1OverlapLoadGenerator.Connection(new HeaderThenThrowingEofStream());

        var status = await connection.ReadStatusAndDrainAsync(CancellationToken.None);

        Assert.AreEqual(200, status);
    }

    [TestMethod]
    public async Task RunOverlappedPostAsync_Succeeds_WhenBodyDrainReadThrowsEndOfStream()
    {
        var stream = new HeaderThenThrowingEofStream();
        using var connection = new Http1OverlapLoadGenerator.Connection(stream);
        var target = new Uri("http://127.0.0.1:1/");
        var body = new byte[1024];

        await connection.RunOverlappedPostAsync(target, body, earlyAfter: 16, CancellationToken.None);
        Assert.IsTrue(stream.Reads >= 2, "the body drain attempted a read after the headers");
    }

    [TestMethod]
    public async Task RunAsync_RecordsEofBeforeHeadersAsErrors_AndDoesNotCrash()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();
        var server = Task.Run(() => ServeEofBeforeHeadersAsync(listener, serverCts.Token));
        try
        {
            var options = new LoadRequestOptions
            {
                Target = new Uri($"http://127.0.0.1:{port}/"),
                Workload = WorkloadOptions.ForEarlyResponse()
            };

            var result = await Http1OverlapLoadGenerator.RunAsync(
                options, concurrency: 1, duration: TimeSpan.FromMilliseconds(300), collectLatency: false,
                CancellationToken.None);

            Assert.AreEqual("h1-overlap", result.Generator);
            Assert.AreEqual(0, result.Ok);
            Assert.IsTrue(result.Errors > 0, $"expected EOF errors to be recorded, got {result.Errors}");
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await server;
        }
    }

    private static async Task ServeEofBeforeHeadersAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        await DrainRequestAsync(stream, cancellationToken);
                        // Close without writing a response: the client sees EOF before headers.
                    }
                }
                catch
                {
                    // The test only cares that the client records the EOF.
                }
            }, CancellationToken.None);
        }
    }

    private static async Task DrainRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var head = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                return;
            head.Write(buffer, 0, read);
            var bytes = head.ToArray();
            var headerEnd = FindHeaderEnd(bytes);
            if (headerEnd < 0)
                continue;

            var contentLength = ParseContentLength(bytes, headerEnd);
            var bodyRead = bytes.Length - (headerEnd + 4);
            var remaining = Math.Max(0, contentLength - bodyRead);
            while (remaining > 0)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken);
                if (n == 0)
                    return;
                remaining -= n;
            }
            return;
        }
    }

    private static int FindHeaderEnd(byte[] bytes)
    {
        for (var i = 0; i + 3 < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\r' && bytes[i + 1] == (byte)'\n'
                && bytes[i + 2] == (byte)'\r' && bytes[i + 3] == (byte)'\n')
                return i;
        }
        return -1;
    }

    private static int ParseContentLength(byte[] bytes, int headerEnd)
    {
        var head = Encoding.ASCII.GetString(bytes, 0, headerEnd);
        const string marker = "Content-Length:";
        var idx = head.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return 0;
        var valueStart = idx + marker.Length;
        var lineEnd = head.IndexOf("\r\n", valueStart, StringComparison.Ordinal);
        var value = (lineEnd < 0 ? head[valueStart..] : head[valueStart..lineEnd]).Trim();
        return int.TryParse(value, out var length) ? length : 0;
    }

    private sealed class HeaderThenThrowingEofStream : Stream
    {
        private bool _headerSent;

        public int Reads { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (_headerSent)
                return ValueTask.FromException<int>(new EndOfStreamException());
            _headerSent = true;
            var header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n");
            header.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(header.Length);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class ThrowingEofStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new EndOfStreamException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new EndOfStreamException());
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(new EndOfStreamException());
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class EofStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(0);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(0);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
