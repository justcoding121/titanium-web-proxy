#pragma warning disable CA1416
#pragma warning disable TWP001
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Quic;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests.Http3;

/// <summary>
///     Covers the known-length POST early-response/client-abort settlement and the
///     <c>DrainH3RequestAsync</c> recovery branches of the HTTP/3 flat runner.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class H3FlatRunnerDrainAndResetCoverageTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task KnownLengthPost_ClientResetAfterEarlyResponse_SettlesCleanly()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var origin = new Origin(
            "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\npong"u8.ToArray());
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var script = new ScriptedClientStream();
            script.AddBytes(await RequestBytes(origin.Port, contentLength: 16, firstDataBytes: 4));
            script.AddAction(async (_, ct) =>
            {
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
                throw new IOException("client reset");
            });
            var clientStream = new Http3QuicStream(script, requiresExplicitFlush: false, atReadEnd: false);
            script.Wrapper = clientStream;

            var completions = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(clientStream, cts.Token);
            await WaitUntilAsync(() => ResponseReady(H3FlatRequestRunner.LastStartedForTest!) != 0,
                "the early response must reach the client before the upload ends");
            gate.TrySetResult();
            await connection.DrainBackgroundForTest().WaitAsync(TimeSpan.FromSeconds(10));

            var response = script.WrittenBytes;
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual("pong", await ReadBodyAsync(response));
            Assert.AreEqual(completions + 1, H3FlatRequestRunner.Completions,
                "the exchange settles once without draining or failing");
            Assert.AreEqual(2, script.ReadCalls, "the reset read ends the upload without a recovery drain");
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
            await origin.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            gate.TrySetResult();
            cts.Dispose();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task KnownLengthPost_ClientAbortAfterEarlyResponse_ReturnsWithoutAnotherStatus()
    {
        await using var origin = new Origin(
            "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\npong"u8.ToArray());
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var script = new ScriptedClientStream();
            script.AddBytes(await RequestBytes(origin.Port, contentLength: 16, firstDataBytes: 4));
            script.AddAction(async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return 0;
            });
            var clientStream = new Http3QuicStream(script, requiresExplicitFlush: false, atReadEnd: false);
            script.Wrapper = clientStream;

            var completions = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(clientStream, cts.Token);
            await WaitUntilAsync(() => ResponseReady(H3FlatRequestRunner.LastStartedForTest!) != 0,
                "the early response must reach the client before the abort");
            cts.Cancel();
            await connection.DrainBackgroundForTest().WaitAsync(TimeSpan.FromSeconds(10));

            var response = script.WrittenBytes;
            Assert.AreEqual(200, await ReadStatusAsync(response));
            Assert.AreEqual("pong", await ReadBodyAsync(response));
            Assert.AreEqual(completions + 1, H3FlatRequestRunner.Completions,
                "the exchange settles cleanly after the aborted upload");
            Assert.AreEqual(2, script.ReadCalls, "the abort does not start a recovery drain");
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
            await origin.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task KnownLengthPost_AtReadEnd_RecoveryDrainDoesNotReadTheClientStream()
    {
        await RunStallRecoveryAsync(atReadEnd: true, script =>
        {
            script.AddFailure(new IOException("client reset"));
        }, expectedReadCalls: 2, assert: (script, status) =>
        {
            Assert.AreEqual(502, status);
            Assert.AreEqual(2, script.ReadCalls, "a stream already at read end is not drained again");
        });
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task KnownLengthPost_DrainReadsToEndOfStream()
    {
        await RunStallRecoveryAsync(atReadEnd: false, script =>
        {
            script.AddFailure(new IOException("client reset"));
            script.AddEnd();
        }, expectedReadCalls: 3, assert: (script, status) =>
        {
            Assert.AreEqual(502, status);
            Assert.AreEqual(3, script.ReadCalls, "the recovery drain reads once and stops at end of stream");
        });
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task KnownLengthPost_DrainConsumesRemainingFramesThenStops()
    {
        await RunStallRecoveryAsync(atReadEnd: false, script =>
        {
            script.AddFailure(new IOException("client reset"));
            script.AddBytes(Frame(0x0, new byte[12]));
            script.AddEnd();
        }, expectedReadCalls: 4, assert: (script, status) =>
        {
            Assert.AreEqual(502, status);
            Assert.AreEqual(4, script.ReadCalls, "the drain consumes the remaining frame before the end read");
        });
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task KnownLengthPost_DrainExitsWhenTokenCancelledDuringRecovery()
    {
        using var proxy = new ProxyServer(false, false, false);
        await using var origin = new Origin();
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var script = new ScriptedClientStream();
            script.AddBytes(await RequestBytes(origin.Port, contentLength: 16, firstDataBytes: 4));
            script.AddAction((_, _) =>
            {
                cts.Cancel();
                return ValueTask.FromException<int>(new IOException("client reset"));
            });
            var clientStream = new Http3QuicStream(script, requiresExplicitFlush: false, atReadEnd: false);
            script.Wrapper = clientStream;

            var completions = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(clientStream, cts.Token);
            await connection.DrainBackgroundForTest().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(502, await ReadStatusAsync(script.WrittenBytes));
            Assert.AreEqual(completions + 1, H3FlatRequestRunner.Completions);
            Assert.AreEqual(2, script.ReadCalls, "a cancelled drain exits without reading");
            await origin.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            cts.Dispose();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task KnownLengthPost_DrainStopsAtReadEndAfterConsumingBufferedFrame()
    {
        var tail = Frame(0x0, new byte[12]);
        await RunStallRecoveryAsync(atReadEnd: true, script =>
        {
            script.AddAction((_, _) =>
            {
                script.Wrapper!.Unread(tail);
                return ValueTask.FromException<int>(new IOException("client reset"));
            });
        }, expectedReadCalls: 2, assert: (script, status) =>
        {
            Assert.AreEqual(502, status);
            Assert.AreEqual(2, script.ReadCalls,
                "the drain consumes the unread frame without another sink read, then sees read end");
        });
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task KnownLengthPost_DrainStopsWhenClientResetIsObservedAfterConsumingFrame()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
            }),
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(
            new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                },
            }, cancel.Token);
        await using ManagedQuicConnection server = await accepted;
        Task<ManagedQuicStream> acceptStream = server.AcceptInboundStreamAsync(cancel.Token).AsTask();
        ManagedQuicStream managed = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
        _ = await acceptStream;

        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var tail = Frame(0x0, new byte[12]);
            var script = new ScriptedClientStream();
            script.AddBytes(await RequestBytes(origin.Port, contentLength: 16, firstDataBytes: 4));
            script.AddFailure(new IOException("client reset"));
            script.AddAction((buffer, _) =>
            {
                managed.Abort(QuicAbortDirection.Write, 42);
                tail.AsSpan().CopyTo(buffer.Span);
                return ValueTask.FromResult(tail.Length);
            });
            var clientStream = new Http3QuicStream(script, requiresExplicitFlush: false, atReadEnd: false);
            script.Wrapper = clientStream;
            typeof(Http3QuicStream).GetField("_managed", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(clientStream, managed);

            var completions = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(clientStream, cts.Token);
            await connection.DrainBackgroundForTest().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(502, await ReadStatusAsync(script.WrittenBytes));
            Assert.AreEqual(completions + 1, H3FlatRequestRunner.Completions);
            Assert.AreEqual(3, script.ReadCalls, "the observed reset ends the drain after the frame");
            Assert.IsTrue(clientStream.ClientResetObserved, "the peer reset is visible on the stream");
            await origin.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            cts.Dispose();
            managed.Dispose();
        }
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task DrainH3Request_ReturnsWithoutReadingWhenBufferHasNoWritableSpace()
    {
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, FreePort(), out var cts);
        var script = new ScriptedClientStream();
        var clientStream = new Http3QuicStream(script, requiresExplicitFlush: false, atReadEnd: false);
        try
        {
            Assert.IsTrue(H3FlatRequestRunner.TryTake(out var runner));
            try
            {
                SetField(runner, "_connection", connection);
                SetField(runner, "_stream", clientStream);
                SetField(runner, "_token", cts.Token);
                SetField(runner, "_buf", new byte[1]);
                SetField(runner, "_filled", 1);
                SetField(runner, "_frameHeader", 0);
                SetField(runner, "_frameLength", 0);

                var drain = (Task)typeof(H3FlatRequestRunner)
                    .GetMethod("DrainH3RequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(runner, null)!;
                await drain.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.AreEqual(0, script.ReadCalls,
                    "the drain must not read when no writable buffer remains");
            }
            finally
            {
                SetField(runner, "_buf", new byte[4096]);
                SetField(runner, "_filled", 0);
                SetField(runner, "_frameLength", -1);
                H3FlatRequestRunner.ReturnUnused(runner);
            }
        }
        finally
        {
            clientStream.Dispose();
            cts.Dispose();
        }
    }

    private static async Task RunStallRecoveryAsync(
        bool atReadEnd,
        Action<ScriptedClientStream> arrange,
        int expectedReadCalls,
        Action<ScriptedClientStream, int> assert)
    {
        await using var origin = new Origin();
        using var proxy = new ProxyServer(false, false, false);
        var connection = Connection(proxy, origin.Port, out var cts);
        try
        {
            var script = new ScriptedClientStream();
            script.AddBytes(await RequestBytes(origin.Port, contentLength: 16, firstDataBytes: 4));
            arrange(script);
            var clientStream = new Http3QuicStream(script, requiresExplicitFlush: false, atReadEnd: atReadEnd);
            script.Wrapper = clientStream;

            var completions = H3FlatRequestRunner.Completions;
            connection.DispatchForTest(clientStream, cts.Token);
            await connection.DrainBackgroundForTest().WaitAsync(TimeSpan.FromSeconds(10));

            var status = await ReadStatusAsync(script.WrittenBytes);
            assert(script, status);
            Assert.AreEqual(expectedReadCalls, script.ReadCalls);
            Assert.AreEqual(completions + 1, H3FlatRequestRunner.Completions,
                "the failed exchange settles once after the recovery drain");
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
            await origin.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            cts.Dispose();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                Assert.Fail(message);
            await Task.Delay(10);
        }
    }

    private static int ResponseReady(H3FlatRequestRunner runner) =>
        (int)typeof(H3FlatRequestRunner).GetField("_responseReady", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(runner)!;

    private static void SetField(object target, string name, object value)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, "Missing field " + name);
        field!.SetValue(target, value);
    }

    private static async Task<byte[]> RequestBytes(int port, int contentLength, int firstDataBytes)
    {
        var request = new MemoryStream();
        var block = QpackEncoder.Encode(new List<(string Name, string Value)>
        {
            (":method", "POST"),
            (":scheme", "http"),
            (":authority", $"127.0.0.1:{port}"),
            (":path", "/upload"),
            ("content-length", contentLength.ToString()),
        });
        await Http3Frame.WriteAsync(request, Titanium.Http3.Http3FrameType.Headers, block, CancellationToken.None);
        await request.WriteAsync(Frame(0x0, new byte[firstDataBytes]));
        return request.ToArray();
    }

    private static byte[] Frame(ulong type, byte[] payload)
    {
        var prefix = new byte[16];
        var n = Http3VarInt.Write(prefix, type);
        n += Http3VarInt.Write(prefix.AsSpan(n), (ulong)payload.Length);
        var framed = new byte[n + payload.Length];
        prefix.AsSpan(0, n).CopyTo(framed);
        payload.CopyTo(framed.AsSpan(n));
        return framed;
    }

    private static async Task<int> ReadStatusAsync(byte[] response)
    {
        using var stream = new MemoryStream(response);
        var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, CancellationToken.None);
        if (frame is null || frame.Type != Titanium.Http3.Http3FrameType.Headers)
            return 0;
        var decoded = QpackDecoder.Decode(frame.Payload.Span);
        frame.ReturnPayload();
        foreach (var (name, value) in decoded)
        {
            if (name == ":status" && int.TryParse(value, out var status))
                return status;
        }

        return 0;
    }

    private static async Task<string> ReadBodyAsync(byte[] response)
    {
        using var stream = new MemoryStream(response);
        var body = new MemoryStream();
        while (true)
        {
            var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, CancellationToken.None);
            if (frame is null)
                break;
            try
            {
                if (frame.Type == Titanium.Http3.Http3FrameType.Data)
                    body.Write(frame.Payload.Span);
            }
            finally
            {
                frame.ReturnPayload();
            }
        }

        return Encoding.UTF8.GetString(body.ToArray());
    }

    private static Http3Connection Connection(ProxyServer proxy, int port, out CancellationTokenSource cts)
    {
        cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ep = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardCleartext = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = port,
        };
        var auth = new BeforeQuicAuthenticateEventArgs(
            proxy, new CancellationTokenSource(), "origin.example", "127.0.0.1", port,
            new IPEndPoint(IPAddress.Loopback, port), new IPEndPoint(IPAddress.Loopback, 9));
        auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        var client = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        return Http3Connection.CreateForTest(
            new LoopbackConnection(), ep, auth, proxy, NullLogger.Instance, cts.Token, client);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class ScriptedClientStream : Stream
    {
        private readonly List<Func<Memory<byte>, CancellationToken, ValueTask<int>>> _reads = new();
        private readonly MemoryStream _written = new();
        private int _readCalls;

        public Http3QuicStream? Wrapper { get; set; }

        public int ReadCalls => Volatile.Read(ref _readCalls);

        public byte[] WrittenBytes
        {
            get
            {
                lock (_written)
                    return _written.ToArray();
            }
        }

        public ScriptedClientStream AddBytes(byte[] bytes)
        {
            _reads.Add((buffer, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var n = Math.Min(bytes.Length, buffer.Length);
                bytes.AsSpan(0, n).CopyTo(buffer.Span);
                return ValueTask.FromResult(n);
            });
            return this;
        }

        public ScriptedClientStream AddEnd()
        {
            _reads.Add((_, _) => ValueTask.FromResult(0));
            return this;
        }

        public ScriptedClientStream AddFailure(Exception error)
        {
            _reads.Add((_, _) => ValueTask.FromException<int>(error));
            return this;
        }

        public ScriptedClientStream AddAction(Func<Memory<byte>, CancellationToken, ValueTask<int>> action)
        {
            _reads.Add(action);
            return this;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_written)
                _written.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_written)
                _written.Write(buffer.Span);
            return default;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var index = Interlocked.Increment(ref _readCalls) - 1;
            if (index >= _reads.Count)
                return ValueTask.FromResult(0);
            return _reads[index](buffer, cancellationToken);
        }
    }

    private sealed class Origin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _task;
        private readonly byte[]? _earlyResponse;

        public Origin()
            : this(null)
        {
        }

        public Origin(byte[]? earlyResponse)
        {
            _earlyResponse = earlyResponse;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _task = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public TaskCompletionSource HeadersRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                var header = new MemoryStream();
                var headerEnd = -1;
                while (headerEnd < 0)
                {
                    var n = await stream.ReadAsync(buffer);
                    if (n == 0)
                        break;
                    header.Write(buffer, 0, n);
                    headerEnd = FindHeaderEnd(header.GetBuffer(), (int)header.Length);
                }

                HeadersRead.TrySetResult();
                if (_earlyResponse != null)
                {
                    await stream.WriteAsync(_earlyResponse);
                    await stream.FlushAsync();
                }

                while (await stream.ReadAsync(buffer) > 0)
                {
                }
            }
            catch
            {
            }
            finally
            {
                HeadersRead.TrySetResult();
                Closed.TrySetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try
            {
                await _task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }

            Closed.TrySetResult();
        }

        private static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (var i = 0; i + 3 < length; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                    return i + 4;
            }

            return -1;
        }
    }

    private sealed class LoopbackConnection : IHttp3QuicConnection
    {
        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 443);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 9);

        public bool SupportsDatagrams => false;

        public long PeerMaxDatagramFrameSize => 0;

        public object? OneThreadLoop => null;

        public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) => default;
    }
}
#pragma warning restore CA1416
#pragma warning restore TWP001
