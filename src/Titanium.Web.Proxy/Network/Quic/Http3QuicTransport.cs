#pragma warning disable CA1416 // Platform QUIC members are delegated only when that stream is present.
using System;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic;

namespace Titanium.Web.Proxy.Network.Quic;

/// <summary>
///     One QUIC connection as HTTP/3 needs it: open a stream, accept the next peer stream, close.
///     The framing layer uses this and <see cref="Http3QuicStream" />. It does not see which stack
///     produced them.
/// </summary>
internal interface IHttp3QuicConnection
{
    IPEndPoint LocalEndPoint { get; }

    IPEndPoint RemoteEndPoint { get; }

    /// <summary>True when this connection advertised <c>max_datagram_frame_size</c> and can carry RFC 9221 datagrams.</summary>
    bool SupportsDatagrams { get; }

    /// <summary>The peer's <c>max_datagram_frame_size</c>. Zero means the peer did not enable QUIC datagrams.</summary>
    long PeerMaxDatagramFrameSize { get; }

    ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);

    ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken);

    ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken);

    ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken);

    ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken);
}

/// <summary>RFC 9221 frame size advertised by inbound managed QUIC listeners.</summary>
internal static class ManagedQuicDatagram
{
    internal const int MaxFrameSize = 65535;
}

/// <summary>
///     A bidirectional or unidirectional QUIC stream for HTTP/3 framing. Platform
///     <see cref="QuicStream" /> and <see cref="ManagedQuicStream" /> both sit behind this type.
/// </summary>
internal sealed class Http3QuicStream : Stream
{
    private readonly QuicStream? _platform;
    private readonly ManagedQuicStream? _managed;
    private readonly Stream? _sink;
    private readonly bool _sinkFlush;
    private readonly bool _sinkAtEnd;

    internal Http3QuicStream(QuicStream platform) => _platform = platform;

    internal Http3QuicStream(ManagedQuicStream managed) => _managed = managed;

    /// <summary>Records framed writes without a QUIC connection. Used by the coalesced-response tests.</summary>
    internal Http3QuicStream(Stream sink, bool requiresExplicitFlush, bool atReadEnd = true)
    {
        _sink = sink;
        _sinkFlush = requiresExplicitFlush;
        _sinkAtEnd = atReadEnd;
    }

    internal long Id => _platform is not null ? _platform.Id : _managed is not null ? _managed.Id : 0;

    /// <summary>True when the managed stream already observed end-of-stream and has no unread bytes.</summary>
    internal bool IsAtReadEnd => _sink is not null ? _sinkAtEnd : _managed is not null && _managed.IsAtReadEnd();

    /// <summary>Platform QUIC still needs an explicit flush after a FIN write. The managed stack sends from the write.</summary>
    internal bool RequiresExplicitFlush => _sink is not null ? _sinkFlush : _platform is not null;

    internal QuicStreamType Type => _platform is not null ? _platform.Type : _managed is not null ? _managed.Type : QuicStreamType.Bidirectional;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => _sink is not null || (_platform is not null ? _platform.CanWrite : _managed!.CanWrite);

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    internal void Abort(QuicAbortDirection direction, long errorCode)
    {
        if (_sink is not null)
            return;
        if (_platform is not null)
            _platform.Abort(direction, errorCode);
        else
            _managed!.Abort(direction, errorCode);
    }

    internal void CompleteWrites()
    {
        if (_sink is not null)
            return;
        if (_platform is not null)
            _platform.CompleteWrites();
        else
            _managed!.CompleteWrites();
    }

    internal ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, bool completeWrites, CancellationToken cancellationToken)
    {
        if (!completeWrites)
            return WriteAsync(buffer, cancellationToken);
        if (_sink is not null)
            return _sink.WriteAsync(buffer, cancellationToken);
        if (_platform is not null)
            return _platform.WriteAsync(buffer, completeWrites: true, cancellationToken);

        // Payload and FIN in one STREAM frame in one packet. The two-call form this replaces (write, then complete) sealed a
        // data packet and then a zero-length FIN-only packet for every request and every response.
        return _managed!.WriteAsync(buffer, completeWrites: true, cancellationToken);
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_sink is not null)
            return _sinkFlush ? _sink.FlushAsync(cancellationToken) : Task.CompletedTask;
        if (_platform is not null)
            return _platform.FlushAsync(cancellationToken);
        // A managed write can sit in the connection buffer until something sends it. The platform
        // stream's Flush does that send; skipping it here left an open tunnel's DATA unsent.
        return _managed!.FlushBufferedAsync(cancellationToken).AsTask();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Use ReadAsync.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("Use WriteAsync.");

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_sink is not null)
            return _sink.ReadAsync(buffer, cancellationToken);
        if (_platform is not null)
            return _platform.ReadAsync(buffer, cancellationToken);
        return _managed!.ReadAsync(buffer, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_sink is not null)
            return _sink.WriteAsync(buffer, cancellationToken);
        if (_platform is not null)
            return _platform.WriteAsync(buffer, cancellationToken);
        return _managed!.WriteAsync(buffer, cancellationToken);
    }

    public override ValueTask DisposeAsync()
    {
        if (_sink is not null)
            return default;
        if (_platform is not null)
            return _platform.DisposeAsync();
        _managed!.Dispose();
        return default;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _sink is null)
        {
            if (_platform is not null)
                _platform.Dispose();
            else
                _managed!.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary><see cref="System.Net.Quic.QuicConnection" /> behind <see cref="IHttp3QuicConnection" />.</summary>
internal sealed class PlatformHttp3Connection : IHttp3QuicConnection
{
    private readonly QuicConnection _connection;

    internal PlatformHttp3Connection(QuicConnection connection) => _connection = connection;

    public IPEndPoint LocalEndPoint => _connection.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => _connection.RemoteEndPoint;

    public bool SupportsDatagrams => false;

    public long PeerMaxDatagramFrameSize => 0;

    public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        _ = payload;
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("The platform QUIC connection does not expose RFC 9221 datagrams.");
    }

    public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new NotSupportedException("The platform QUIC connection does not expose RFC 9221 datagrams.");
    }

    public async ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken)
    {
        QuicStream stream = await _connection.OpenOutboundStreamAsync(type, cancellationToken).ConfigureAwait(false);
        return new Http3QuicStream(stream);
    }

    public async ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken)
    {
        QuicStream stream = await _connection.AcceptInboundStreamAsync(cancellationToken).ConfigureAwait(false);
        return new Http3QuicStream(stream);
    }

    public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) =>
        _connection.CloseAsync(errorCode, cancellationToken);
}

/// <summary><see cref="ManagedQuicConnection" /> behind <see cref="IHttp3QuicConnection" />.</summary>
internal sealed class ManagedHttp3Connection : IHttp3QuicConnection
{
    private readonly ManagedQuicConnection _connection;

    internal ManagedHttp3Connection(ManagedQuicConnection connection) => _connection = connection;

    public IPEndPoint LocalEndPoint => _connection.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => _connection.RemoteEndPoint;

    public bool SupportsDatagrams => _connection.LocalMaxDatagramFrameSize > 0;

    public long PeerMaxDatagramFrameSize => _connection.PeerMaxDatagramFrameSize;

    public ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
        _connection.SendDatagramAsync(payload, cancellationToken);

    public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken) =>
        _connection.ReceiveDatagramAsync(cancellationToken);

    public async ValueTask<Http3QuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken)
    {
        ManagedQuicStream stream = await _connection.OpenOutboundStreamAsync(type, cancellationToken).ConfigureAwait(false);
        return new Http3QuicStream(stream);
    }

    public ValueTask<Http3QuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken)
    {
        ValueTask<ManagedQuicStream> pending = _connection.AcceptPeerInitiatedStreamAsync(cancellationToken);
        if (pending.IsCompletedSuccessfully)
        {
            return new ValueTask<Http3QuicStream>(new Http3QuicStream(pending.Result));
        }

        return AcceptInboundSlowAsync(pending);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<Http3QuicStream> AcceptInboundSlowAsync(ValueTask<ManagedQuicStream> pending)
    {
        ManagedQuicStream stream = await pending.ConfigureAwait(false);
        return new Http3QuicStream(stream);
    }

    public ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken) =>
        _connection.CloseAsync(errorCode, cancellationToken);
}
#pragma warning restore CA1416
