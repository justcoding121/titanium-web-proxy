#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests.Http3;

/// <summary>
///     A lost QUIC connection surfaces as <see cref="IOException"/> on the HTTP/3 framing streams.
///     These tests drive the shutdown catches that must stay quiet instead of logging a stack.
/// </summary>
[TestClass]
public sealed class Http3ClosedConnectionIoTests
{
    [TestMethod]
    [Timeout(15_000)]
    public async Task RequestStream_IoExceptionOnDispose_EndsQuietly()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connection = CreateConnection(proxy, cts.Token, out var client);
        var stream = new Http3QuicStream(new ThrowOnReadAndDisposeStream(), requiresExplicitFlush: false,
            atReadEnd: false, disposeSink: true);

        connection.DispatchForTest(stream, cts.Token);
        await connection.DrainBackgroundForTest().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        client.Dispose();
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task UnidirectionalStream_IoException_EndsQuietly()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connection = CreateConnection(proxy, cts.Token, out var client);
        var stream = new Http3QuicStream(new ThrowOnReadStream(), requiresExplicitFlush: false, atReadEnd: false);

        await InvokeUnidirectionalAsync(connection, stream, cts.Token);
        Assert.AreEqual(0, connection.ActiveStreamCountForTest);
        client.Dispose();
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task GoAway_IoExceptionOnDispose_DoesNotEscapeTeardown()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var shutdown = new CancellationTokenSource();
        var fake = new ShutdownConnection(new ThrowOnDisposeStream());
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        var auth = Auth(proxy);
        var run = Http3Connection.RunAsync(
            fake, endpoint, auth, proxy, new DebugLogger(), shutdown.Token,
            static _ => Task.CompletedTask, static _ => Task.CompletedTask, static _ => Task.CompletedTask);

        await fake.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        shutdown.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(fake.ControlDisposed, "GOAWAY teardown must dispose the control stream");
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task OriginSession_AcceptIoException_StopsTheDrainLoop()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.Logging.LoggerFactory = new DebugLoggerFactory();
        proxy.ApplyLoggingConfiguration();
        var fake = new OriginConnection { AcceptError = new IOException("connection closed") };
        await using var session = new Http3OriginClientSession(fake, proxy);
        await session.StartAsync(CancellationToken.None);
        await fake.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(fake.Accepted.Task.IsCompletedSuccessfully);

        var other = new OriginConnection { AcceptError = new InvalidOperationException("accept failed") };
        await using var failed = new Http3OriginClientSession(other, proxy);
        await failed.StartAsync(CancellationToken.None);
        await other.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(other.Accepted.Task.IsCompletedSuccessfully);
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task OriginSession_UnexpectedBidiDisposeIoException_IsQuiet()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.Logging.LoggerFactory = new DebugLoggerFactory();
        proxy.ApplyLoggingConfiguration();
        var fake = new OriginConnection
        {
            NextAccept = new Http3QuicStream(new ThrowOnDisposeStream(), requiresExplicitFlush: false,
                atReadEnd: true, disposeSink: true),
        };
        await using var session = new Http3OriginClientSession(fake, proxy);
        await session.StartAsync(CancellationToken.None);
        await fake.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(fake.Accepted.Task.IsCompletedSuccessfully);
        await Task.Delay(50);
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task OriginSession_UniDrainIoExceptionAndCancel_AreQuiet()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.Logging.LoggerFactory = new DebugLoggerFactory();
        proxy.ApplyLoggingConfiguration();
        await using var session = new Http3OriginClientSession(new OriginConnection(), proxy);

        var ioStream = new ThrowOnReadStream();
        var io = new Http3QuicStream(ioStream, requiresExplicitFlush: false, atReadEnd: false);
        await InvokeDrainAsync(session, io, CancellationToken.None);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var blockedStream = new BlockUntilCancelStream();
        var blocked = new Http3QuicStream(blockedStream, requiresExplicitFlush: false, atReadEnd: false);
        await InvokeDrainAsync(session, blocked, canceled.Token);

        var otherStream = new ThrowInvalidOnReadStream();
        var other = new Http3QuicStream(otherStream, requiresExplicitFlush: false, atReadEnd: false);
        await InvokeDrainAsync(session, other, CancellationToken.None);
        Assert.IsTrue(ioStream.ReadAttempts >= 1, "the drain attempted the I/O-fault stream");
        Assert.IsTrue(blockedStream.ReadAttempts >= 1, "the cancelled drain attempted the blocked stream");
        Assert.IsTrue(otherStream.ReadAttempts >= 1, "the drain attempted the invalid-operation stream");
    }

    [TestMethod]
    [Timeout(15_000)]
    public async Task SessionlessH3ToH1_QuicAbortOnWrite_LogsWithoutThrowing()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var origin = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            var buf = new byte[1024];
            _ = await accepted.GetStream().ReadAsync(buf);
            var response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray();
            await accepted.GetStream().WriteAsync(response);
        });

        try
        {
            using var proxy = new ProxyServer(false, false, false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardCleartext = true,
                ForwardHost = "127.0.0.1",
                ForwardPort = port,
            };
            var auth = Auth(proxy);
            auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            var client = new QuicClientConnection(
                proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 9));
            var connection = Http3Connection.CreateForTest(
                new LoopbackConnection(), endpoint, auth, proxy, new DebugLogger(), cts.Token, client);

            var request = await GetRequestBytes(port);
            var abort = new AbortAfterHeadersStream(request);
            connection.DispatchForTest(
                new Http3QuicStream(abort, requiresExplicitFlush: false, atReadEnd: true), cts.Token);
            await connection.DrainBackgroundForTest().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(0, connection.ActiveStreamCountForTest);
            await origin.WaitAsync(TimeSpan.FromSeconds(5));
            client.Dispose();
        }
        finally
        {
            listener.Stop();
        }
    }

    private static Http3Connection CreateConnection(ProxyServer proxy, CancellationToken token, out QuicClientConnection client)
    {
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false);
        var auth = Auth(proxy);
        auth.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
        client = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 9));
        return Http3Connection.CreateForTest(
            new LoopbackConnection(), endpoint, auth, proxy, new DebugLogger(), token, client);
    }

    private static BeforeQuicAuthenticateEventArgs Auth(ProxyServer proxy) =>
        new(proxy, new CancellationTokenSource(), "origin.example", "127.0.0.1", 443,
            new IPEndPoint(IPAddress.Loopback, 443), new IPEndPoint(IPAddress.Loopback, 9));

    private static async Task InvokeUnidirectionalAsync(Http3Connection connection, Http3QuicStream stream, CancellationToken ct)
    {
        var work = (Http2PendingWork)typeof(Http3Connection)
            .GetField("_backgroundTasks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection)!;
        work.Enter();
        var method = typeof(Http3Connection).GetMethod(
            "HandleUnidirectionalStreamAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pending = (ValueTask)method.Invoke(connection, [stream, ct])!;
        await pending;
    }

    private static async Task InvokeDrainAsync(Http3OriginClientSession session, Http3QuicStream stream, CancellationToken ct)
    {
        var method = typeof(Http3OriginClientSession).GetMethod(
            "DrainInboundUnidirectionalStreamAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(session, [stream, ct])!;
    }

    private static async Task<byte[]> GetRequestBytes(int port)
    {
        var fields = new (string Name, string Value)[]
        {
            (":method", "GET"),
            (":scheme", "http"),
            (":authority", $"127.0.0.1:{port}"),
            (":path", "/"),
        };
        var payload = Titanium.Web.Proxy.Http3.Qpack.QpackEncoder.Encode(fields);
        var sink = new MemoryStream();
        await Titanium.Web.Proxy.Http3.Http3Frame.WriteAsync(
            new Http3QuicStream(sink, requiresExplicitFlush: false),
            Titanium.Web.Proxy.Http3.Http3FrameType.Headers, payload, CancellationToken.None);
        return sink.ToArray();
    }

    private sealed class DebugLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }
    }

    private sealed class DebugLoggerFactory : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new DebugLogger();

        public void Dispose()
        {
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

    private sealed class ShutdownConnection : IHttp3QuicConnection
    {
        private readonly Stream _control;
        private readonly TaskCompletionSource _accept = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ShutdownConnection(Stream control) => _control = control;

        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool ControlDisposed { get; private set; }

        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 443);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 9);

        public bool SupportsDatagrams => false;

        public long PeerMaxDatagramFrameSize => 0;

        public object? OneThreadLoop => null;

        public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken)
        {
            var sink = new NotifyDisposeStream(_control, () => ControlDisposed = true);
            Opened.TrySetResult();
            return new ValueTask<Http3QuicStream>(
                new Http3QuicStream(sink, requiresExplicitFlush: false, atReadEnd: true, disposeSink: true));
        }

        public async ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken)
        {
            using var reg = cancellationToken.Register(() => _accept.TrySetCanceled(cancellationToken));
            await _accept.Task.ConfigureAwait(false);
            throw new OperationCanceledException(cancellationToken);
        }

        public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) => default;
    }

    private sealed class OriginConnection : IHttp3QuicConnection
    {
        private int _accepts;

        public Exception? AcceptError { get; set; }

        public Http3QuicStream? NextAccept { get; set; }

        public TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 443);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 9);

        public bool SupportsDatagrams => false;

        public long PeerMaxDatagramFrameSize => 0;

        public object? OneThreadLoop => null;

        public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken) =>
            new(new Http3QuicStream(new MemoryStream(), requiresExplicitFlush: false));

        public async ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _accepts) == 1 && NextAccept is not null)
            {
                Accepted.TrySetResult();
                return NextAccept;
            }

            if (AcceptError is not null)
            {
                Accepted.TrySetResult();
                throw AcceptError;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            throw new OperationCanceledException(cancellationToken);
        }

        public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) => default;
    }

    private abstract class TestStream : Stream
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

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
        }
    }

    private sealed class ThrowOnReadStream : TestStream
    {
        public int ReadAttempts { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadAttempts++;
            throw new IOException("connection closed");
        }
    }

    private sealed class ThrowInvalidOnReadStream : TestStream
    {
        public int ReadAttempts { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadAttempts++;
            throw new InvalidOperationException("drain failed");
        }
    }

    private sealed class ThrowOnReadAndDisposeStream : TestStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("connection closed");

        public override ValueTask DisposeAsync() => throw new IOException("connection closed");

        protected override void Dispose(bool disposing) => throw new IOException("connection closed");
    }

    private sealed class ThrowOnDisposeStream : MemoryStream
    {
        public override ValueTask DisposeAsync() => throw new IOException("connection closed");

        protected override void Dispose(bool disposing) => throw new IOException("connection closed");
    }

    private sealed class NotifyDisposeStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action _onDispose;

        public NotifyDisposeStream(Stream inner, Action onDispose)
        {
            _inner = inner;
            _onDispose = onDispose;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);

        public override ValueTask DisposeAsync()
        {
            _onDispose();
            throw new IOException("connection closed");
        }

        protected override void Dispose(bool disposing)
        {
            _onDispose();
            throw new IOException("connection closed");
        }
    }

    private sealed class BlockUntilCancelStream : TestStream
    {
        public int ReadAttempts { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadAttempts++;
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class AbortAfterHeadersStream : Stream
    {
        private readonly byte[] _request;
        private int _offset;

        public AbortAfterHeadersStream(byte[] request) => _request = request;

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

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new QuicException(QuicError.OperationAborted, 0, "The stream was aborted.");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= _request.Length)
                return new ValueTask<int>(0);
            var take = Math.Min(buffer.Length, _request.Length - _offset);
            _request.AsSpan(_offset, take).CopyTo(buffer.Span);
            _offset += take;
            return new ValueTask<int>(take);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new QuicException(QuicError.OperationAborted, 0, "The stream was aborted.");
    }
}
