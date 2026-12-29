using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Net.Http;
using Titanium.Tls;

namespace Titanium.Net.Http.Tests;

[TestClass]
public sealed class WindowsSocketStreamTests
{
    [TestMethod]
    public void StreamIsASyscallTransportWithTheExpectedUnsupportedMembers()
    {
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        Assert.IsInstanceOfType<ISyscallTransport>(stream);
        Assert.IsTrue(stream.CanRead);
        Assert.IsTrue(stream.CanWrite);
        Assert.IsFalse(stream.CanSeek);
        Assert.ThrowsException<NotSupportedException>(() => _ = stream.Length);
        Assert.ThrowsException<NotSupportedException>(() => _ = stream.Position);
        Assert.ThrowsException<NotSupportedException>(() => stream.Position = 0);
        Assert.ThrowsException<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.ThrowsException<NotSupportedException>(() => stream.SetLength(0));
        stream.Flush();
        Assert.IsTrue(stream.FlushAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task SynchronousReadCompletesThroughTheWouldBlockFallback()
    {
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        byte[] payload = MakePayload(4096);
        Task sender = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            await SendAllAsync(serverSocket, payload).ConfigureAwait(false);
        });

        byte[] received = new byte[payload.Length];
        int offset = 0;
        while (offset < received.Length)
        {
            offset += stream.Read(received.AsSpan(offset));
        }

        await sender.ConfigureAwait(false);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public async Task SynchronousReadThroughTheArrayOverloadReturnsTheReceivedBytes()
    {
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        byte[] payload = MakePayload(512);
        byte[] received = new byte[payload.Length];
        Task<int> reader = Task.Run(() => stream.Read(received, 0, received.Length));
        Task sender = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            await SendAllAsync(serverSocket, payload).ConfigureAwait(false);
        });

        int read = await reader.ConfigureAwait(false);
        await sender.ConfigureAwait(false);
        Assert.AreEqual(payload.Length, read);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public async Task SynchronousWriteSendsEveryByteAcrossPartialSendsAndWouldBlock()
    {
        var (client, server) = CreateLoopbackPair(sendBufferSize: 4096);
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        byte[] payload = MakePayload(512 * 1024);
        Task<byte[]> receiver = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            return await ReceiveExactAsync(serverSocket, payload.Length).ConfigureAwait(false);
        });

        stream.Write(payload);
        byte[] received = await receiver.ConfigureAwait(false);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public async Task SynchronousWriteThroughTheArrayOverloadSendsTheSlice()
    {
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        byte[] payload = MakePayload(1024);
        byte[] framed = new byte[payload.Length + 10];
        Buffer.BlockCopy(payload, 0, framed, 5, payload.Length);

        Task<byte[]> receiver = Task.Run(() => ReceiveExactAsync(serverSocket, payload.Length));
        stream.Write(framed, 5, payload.Length);
        byte[] received = await receiver.ConfigureAwait(false);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public async Task AsynchronousReadCompletesThroughTheWouldBlockFallback()
    {
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        byte[] payload = MakePayload(8192);
        Task sender = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            await SendAllAsync(serverSocket, payload).ConfigureAwait(false);
        });

        byte[] received = new byte[payload.Length];
        int offset = 0;
        while (offset < received.Length)
        {
            int read = await stream.ReadAsync(received.AsMemory(offset), CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(read > 0);
            offset += read;
        }

        await sender.ConfigureAwait(false);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public async Task AsynchronousWriteSendsEveryByteAcrossPartialSendsAndWouldBlock()
    {
        var (client, server) = CreateLoopbackPair(sendBufferSize: 4096);
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        byte[] payload = MakePayload(512 * 1024);
        Task<byte[]> receiver = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            return await ReceiveExactAsync(serverSocket, payload.Length).ConfigureAwait(false);
        });

        await stream.WriteAsync(payload, CancellationToken.None).ConfigureAwait(false);
        await stream.WriteAsync(ReadOnlyMemory<byte>.Empty, CancellationToken.None).ConfigureAwait(false);
        byte[] received = await receiver.ConfigureAwait(false);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public async Task EndOfStreamIsReportedAsZeroAfterBothFastAndSlowReceivePaths()
    {
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        Task closer = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            serverSocket.Shutdown(SocketShutdown.Send);
        });

        byte[] buffer = new byte[16];
        int read = await stream.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
        await closer.ConfigureAwait(false);
        Assert.AreEqual(0, read);
        Assert.AreEqual(0, stream.Read(buffer));
        Assert.AreEqual(0, stream.Read(Span<byte>.Empty));
        Assert.AreEqual(0, await stream.ReadAsync(Memory<byte>.Empty, CancellationToken.None).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task ConnectionResetIsMappedToIOExceptionOnBothReceivePaths()
    {
        var (client, server) = CreateLoopbackPair();
        using var stream = new WindowsSocketStream(client);

        Task<int> pending = stream.ReadAsync(new byte[16], CancellationToken.None).AsTask();
        await Task.Delay(100).ConfigureAwait(false);
        server.LingerState = new LingerOption(true, 0);
        server.Dispose();

        await Assert.ThrowsExceptionAsync<IOException>(() => pending).ConfigureAwait(false);
        Assert.ThrowsException<IOException>(() => stream.Read(new byte[16]));
    }

    [TestMethod]
    public async Task CancellationPropagatesForCompleteAndPendingOperations()
    {
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();
        byte[] buffer = new byte[8];
        await AssertCanceledAsync(() => stream.ReadAsync(buffer, alreadyCanceled.Token).AsTask()).ConfigureAwait(false);
        await AssertCanceledAsync(() => stream.WriteAsync(buffer, alreadyCanceled.Token).AsTask()).ConfigureAwait(false);

        using var pending = new CancellationTokenSource(150);
        await AssertCanceledAsync(() => stream.ReadAsync(buffer, pending.Token).AsTask()).ConfigureAwait(false);
    }

    [TestMethod]
    public void EmptyAndNullOperationsAreHandled()
    {
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSocketStream(client);

        stream.Write(ReadOnlySpan<byte>.Empty);
        stream.Write(Array.Empty<byte>(), 0, 0);
        Assert.AreEqual(0, stream.Read(Span<byte>.Empty));
        Assert.ThrowsException<ArgumentNullException>(() => stream.Write(null!, 0, 0));
        Assert.ThrowsException<ArgumentNullException>(() => stream.Read(null!, 0, 0));
    }

    [TestMethod]
    public async Task DisposedStreamRejectsEveryOperation()
    {
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        var stream = new WindowsSocketStream(client);
        stream.Dispose();
        stream.Dispose();

        Assert.IsFalse(stream.CanRead);
        Assert.IsFalse(stream.CanWrite);
        Assert.ThrowsException<ObjectDisposedException>(() => stream.Read(new byte[1]));
        Assert.ThrowsException<ObjectDisposedException>(() => stream.Write(new byte[1]));
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(
            () => stream.ReadAsync(new byte[1], CancellationToken.None).AsTask()).ConfigureAwait(false);
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(
            () => stream.WriteAsync(new byte[1], CancellationToken.None).AsTask()).ConfigureAwait(false);

        var (client2, server2) = CreateLoopbackPair();
        using Socket serverSocket2 = server2;
        var asyncDisposed = new WindowsSocketStream(client2);
        await asyncDisposed.DisposeAsync().ConfigureAwait(false);
        Assert.IsFalse(asyncDisposed.CanRead);
    }

    private static async Task AssertCanceledAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Assert.Fail("Expected the operation to be canceled.");
    }
    private static (Socket Client, Socket Server) CreateLoopbackPair(int sendBufferSize = 0)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Task<Socket> accept = listener.AcceptSocketAsync();
            client.Connect(listener.LocalEndpoint);
            Socket server = accept.GetAwaiter().GetResult();
            client.NoDelay = true;
            server.NoDelay = true;
            if (sendBufferSize > 0)
            {
                client.SendBufferSize = sendBufferSize;
                server.SendBufferSize = sendBufferSize;
            }

            return (client, server);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static byte[] MakePayload(int size)
    {
        byte[] payload = new byte[size];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 31 % 251);
        }

        return payload;
    }

    private static async Task SendAllAsync(Socket socket, byte[] payload)
    {
        int offset = 0;
        while (offset < payload.Length)
        {
            int sent = await socket.SendAsync(payload.AsMemory(offset), SocketFlags.None).ConfigureAwait(false);
            Assert.IsTrue(sent > 0);
            offset += sent;
        }
    }

    private static async Task<byte[]> ReceiveExactAsync(Socket socket, int count)
    {
        byte[] result = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await socket.ReceiveAsync(result.AsMemory(offset), SocketFlags.None).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            offset += read;
        }

        return offset == count ? result : result[..offset];
    }
}
