using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.StreamExtended.BufferPool;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class Http2FrameWriterFaultTeardownTests
{
    [TestMethod]
    [Timeout(15000)]
    public async Task ConnectionState_WriterQueueOverflow_CancelsConnectionAndRecordsFault()
    {
        var stall = new WriteStallStream();
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(1, cts);
        await using var writer = new Http2FrameWriter(stall);
        state.ClientFrameWriter = writer;
        state.AttachFrameWriterFaultTeardown();

        var primer = ArrayPool<byte>.Shared.Rent(32);
        writer.EnqueueRented(primer, 32);
        await stall.WriteStarted.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < Http2FrameWriter.MaxQueuedFrames; i++)
        {
            var rented = ArrayPool<byte>.Shared.Rent(32);
            writer.EnqueueRented(rented, 32);
        }

        var rejected = ArrayPool<byte>.Shared.Rent(32);
        writer.EnqueueRented(rejected, 32);

        Assert.IsInstanceOfType(writer.WriterFault, typeof(IOException));
        Assert.AreSame(writer.WriterFault, state.WriterFault);
        Assert.IsTrue(state.CancellationTokenSource.IsCancellationRequested,
            "the connection CTS must be cancelled on writer overflow");
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task OriginConnection_WriterQueueOverflow_FaultsAndCancelsConnection()
    {
        var stall = new WriteStallStream();
        TcpServerConnection? serverConn = null;
        Http2OriginConnection? connection = null;
        Http2FrameWriter? writer = null;
        Socket? client = null;
        Socket? accepted = null;
        using var proxy = new ProxyServer(false, false, false);
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var accept = listener.AcceptSocketAsync();
            client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            accepted = await accept;
            accepted.Dispose();
            accepted = null;

            var stream = new HttpServerStream(proxy, stall, new DefaultBufferPool(), CancellationToken.None);
            serverConn = new TcpServerConnection(proxy, client, stream, "origin.test", 443, true,
                default, HttpHeader.Version20, null, null, "h2-origin");

            var ctor = typeof(Http2OriginConnection).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                [typeof(TcpServerConnection), typeof(Microsoft.Extensions.Logging.ILogger),
                    typeof(ProxyResourceLimits), typeof(int)], null)!;
            connection = (Http2OriginConnection)ctor.Invoke([serverConn, NullLogger.Instance,
                ProxyResourceLimits.Default, 64 * 1024]);

            var attach = typeof(Http2OriginConnection).GetMethod("AttachExclusiveFrameWriter",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            attach.Invoke(connection, null);
            writer = (Http2FrameWriter)typeof(Http2OriginConnection)
                .GetField("frameWriter", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(connection)!;

            var primer = ArrayPool<byte>.Shared.Rent(32);
            writer.EnqueueRented(primer, 32);
            await stall.WriteStarted.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < Http2FrameWriter.MaxQueuedFrames; i++)
            {
                var rented = ArrayPool<byte>.Shared.Rent(32);
                writer.EnqueueRented(rented, 32);
            }

            var rejected = ArrayPool<byte>.Shared.Rent(32);
            writer.EnqueueRented(rejected, 32);

            Assert.IsInstanceOfType(writer.WriterFault, typeof(IOException));
            Assert.IsFalse(connection.IsUsable, "a faulted origin writer must make the connection unusable");
            var connectionCts = (CancellationTokenSource)typeof(Http2OriginConnection)
                .GetField("connectionCts", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(connection)!;
            Assert.IsTrue(connectionCts.IsCancellationRequested,
                "a faulted origin writer must cancel the connection CTS");
        }
        finally
        {
            if (writer != null)
                await writer.DisposeAsync();
            connection?.Dispose();
            serverConn?.Dispose();
            accepted?.Dispose();
            client?.Dispose();
        }
    }

    private sealed class WriteStallStream : Stream
    {
        private readonly TaskCompletionSource started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WriteStarted => started.Task;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
    }
}
