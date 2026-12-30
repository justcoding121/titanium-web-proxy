using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class WindowsSyncSendStreamTests
{
    [TestMethod]
    public void StreamIsASyscallTransportWithTheExpectedUnsupportedMembers()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

        Assert.IsInstanceOfType<ISyscallTransport>(stream);
        Assert.IsInstanceOfType<IPendingByteSource>(stream);
        Assert.IsFalse(stream.HasPendingBytes());
        Assert.IsTrue(stream.CanRead);
        Assert.IsTrue(stream.CanWrite);
        Assert.IsFalse(stream.CanSeek);
        Assert.IsTrue(stream.CanTimeout);
        Assert.ThrowsException<NotSupportedException>(() => _ = stream.Length);
        Assert.ThrowsException<NotSupportedException>(() => _ = stream.Position);
        Assert.ThrowsException<NotSupportedException>(() => stream.Position = 0);
        Assert.ThrowsException<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.ThrowsException<NotSupportedException>(() => stream.SetLength(0));
        stream.Flush();
        Assert.IsTrue(stream.FlushAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task SmallWriteCompletesOnTheCallingThreadWithoutAsyncSend()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

        byte[] payload = MakePayload(512);
        ValueTask write = stream.WriteAsync(payload, CancellationToken.None);
        Assert.IsTrue(write.IsCompletedSuccessfully, "A small loopback write must finish synchronously.");
        await write.ConfigureAwait(false);
        CollectionAssert.AreEqual(payload, await ReceiveExactAsync(serverSocket, payload.Length).ConfigureAwait(false));
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task SynchronousWriteSendsEveryByteAcrossPartialSendsAndWouldBlock()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair(sendBufferSize: 4096);
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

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
    [Timeout(20000)]
    public async Task SynchronousWriteThroughTheArrayOverloadSendsTheSlice()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

        byte[] payload = MakePayload(1024);
        byte[] framed = new byte[payload.Length + 10];
        Buffer.BlockCopy(payload, 0, framed, 5, payload.Length);

        Task<byte[]> receiver = Task.Run(() => ReceiveExactAsync(serverSocket, payload.Length));
        stream.Write(framed, 5, payload.Length);
        byte[] received = await receiver.ConfigureAwait(false);
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task AsynchronousWriteSendsEveryByteAcrossPartialSendsAndWouldBlock()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair(sendBufferSize: 4096);
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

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
    [Timeout(20000)]
    public async Task AsynchronousReadStillCompletesThroughTheNetworkStreamPath()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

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
    [Timeout(20000)]
    public async Task SynchronousReadCompletesThroughTheWouldBlockFallback()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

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
    [Timeout(20000)]
    public async Task HasPendingBytesTracksBytesQueuedOnTheSocket()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

        Assert.IsFalse(stream.HasPendingBytes());
        await SendAllAsync(serverSocket, [1, 2, 3, 4]).ConfigureAwait(false);
        SpinWait spin = default;
        while (!stream.HasPendingBytes() && spin.Count < 1000)
        {
            spin.SpinOnce();
        }

        Assert.IsTrue(stream.HasPendingBytes());
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task ShutdownSendHalfClosesAndThePeerStillReachesTheReader()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

        stream.ShutdownSend();
        byte[] probe = new byte[1];
        Assert.AreEqual(0, await serverSocket.ReceiveAsync(probe, SocketFlags.None).ConfigureAwait(false));

        byte[] reply = [9, 8, 7];
        await SendAllAsync(serverSocket, reply).ConfigureAwait(false);
        byte[] received = new byte[reply.Length];
        int offset = 0;
        while (offset < received.Length)
        {
            offset += await stream.ReadAsync(received.AsMemory(offset), CancellationToken.None).ConfigureAwait(false);
        }

        CollectionAssert.AreEqual(reply, received);
    }

    [TestMethod]
    public async Task CancellationPropagatesForCompleteAndPendingOperations()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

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
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        using var stream = new WindowsSyncSendStream(client, ownsSocket: true);

        stream.Write(ReadOnlySpan<byte>.Empty);
        stream.Write(Array.Empty<byte>(), 0, 0);
        Assert.AreEqual(0, stream.Read(Span<byte>.Empty));
        Assert.ThrowsException<ArgumentNullException>(() => stream.Write(null!, 0, 0));
        Assert.ThrowsException<ArgumentNullException>(() => stream.Read(null!, 0, 0));
    }

    [TestMethod]
    public async Task DisposedStreamRejectsEveryOperation()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        var stream = new WindowsSyncSendStream(client, ownsSocket: true);
        stream.Dispose();
        stream.Dispose();

        Assert.IsFalse(stream.CanRead);
        Assert.IsFalse(stream.CanWrite);
        Assert.IsFalse(stream.HasPendingBytes());
        Assert.ThrowsException<ObjectDisposedException>(() => _ = stream.ReadTimeout);
        Assert.ThrowsException<ObjectDisposedException>(() => _ = stream.WriteTimeout);
        Assert.ThrowsException<ObjectDisposedException>(() => stream.Read(new byte[1]));
        Assert.ThrowsException<ObjectDisposedException>(() => stream.Write(new byte[1]));
        Assert.ThrowsException<ObjectDisposedException>(() => stream.ShutdownSend());
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(
            () => stream.ReadAsync(new byte[1], CancellationToken.None).AsTask()).ConfigureAwait(false);
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(
            () => stream.WriteAsync(new byte[1], CancellationToken.None).AsTask()).ConfigureAwait(false);

        var (client2, server2) = CreateLoopbackPair();
        using Socket serverSocket2 = server2;
        var asyncDisposed = new WindowsSyncSendStream(client2, ownsSocket: true);
        await asyncDisposed.DisposeAsync().ConfigureAwait(false);
        Assert.IsFalse(asyncDisposed.CanRead);
    }

    [TestMethod]
    [Timeout(20000)]
    public async Task DisposeSendsFinEvenWithAnAbortiveLingerLikeNetworkStream()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        client.LingerState = new LingerOption(true, 0);
        var stream = new WindowsSyncSendStream(client, ownsSocket: true);

        byte[] payload = [1, 2, 3, 4, 5];
        await stream.WriteAsync(payload, CancellationToken.None).ConfigureAwait(false);
        stream.Dispose();

        byte[] received = await ReceiveExactAsync(serverSocket, payload.Length).ConfigureAwait(false);
        CollectionAssert.AreEqual(payload, received);
        byte[] probe = new byte[1];
        Assert.AreEqual(0, await serverSocket.ReceiveAsync(probe, SocketFlags.None).ConfigureAwait(false));
    }

    [TestMethod]
    public void DisposeLeavesAnUnownedSocketOpen()
    {
        RequireWindows();
        var (client, server) = CreateLoopbackPair();
        using Socket serverSocket = server;
        var stream = new WindowsSyncSendStream(client, ownsSocket: false);
        stream.Dispose();
        try
        {
            Assert.AreEqual(1, client.Send([1]));
        }
        finally
        {
            client.Dispose();
        }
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

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The Windows sync-send transport is exercised on Windows.");
        }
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
