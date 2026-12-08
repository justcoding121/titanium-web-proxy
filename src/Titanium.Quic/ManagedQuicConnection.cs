#pragma warning disable CA1416 // QuicException is the BCL error type. This library does not start the platform QUIC stack.
using System;
using System.Net;
using System.Net.Quic;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Quic;

/// <summary>A managed QUIC connection. Names follow <see cref="QuicConnection"/>.</summary>
public sealed class ManagedQuicConnection : IAsyncDisposable
{
    /// <summary>
    /// The receive buffer a client socket asks for, in bytes. The host clamps it to its own limit (<c>net.core.rmem_max</c> on Linux).
    /// A client that answers a fast server takes a burst of datagrams per round trip, and the operating system default (208 KiB on
    /// Linux) overflows at concurrency 64: the drops are the peer's retransmissions and the sender's congestion window suffers for
    /// them. The same value the listener uses keeps one buffer size for both legs. This is not a wire parameter, so it changes no
    /// fingerprint.
    /// </summary>
    private const int ClientReceiveBufferBytes = 4 * 1024 * 1024;

    private readonly QuicConnectionSession _session;

    internal ManagedQuicConnection(QuicConnectionSession session) => _session = session;

    /// <summary>Test hook. The session behind this connection, for a test that needs to stall or inspect it.</summary>
    internal QuicConnectionSession SessionForTest => _session;

    /// <summary>Test hook. How many bidirectional streams the client may still open on the peer's current credit.</summary>
    internal int InitialBidirectionalStreamCreditForTest() => (int)_session.PeerBidirectionalStreamCreditForTest();

    /// <summary>Gets the local UDP endpoint.</summary>
    public IPEndPoint LocalEndPoint => _session.LocalEndPoint;

    /// <summary>Gets the remote UDP endpoint.</summary>
    public IPEndPoint RemoteEndPoint => _session.RemoteEndPoint;

    internal bool HandshakeCompleted => _session.Handshake.IsCompletedSuccessfully;

    /// <summary>The largest datagram this connection sends now: 1200 until a path-MTU probe is acknowledged.</summary>
    internal int PathMtu => _session.PathMtu;

    /// <summary>Test hook. The receive buffer the client socket holds, in bytes.</summary>
    internal int ReceiveBufferBytesForTest => _session.ReceiveBufferBytes;

    /// <summary>Whether this connection runs the every-fourth acknowledgement experiment. False for any connection with a fingerprint profile.</summary>
    internal bool AcknowledgesEveryFourthInOrderPacket => _session.AcknowledgesEveryFourthInOrderPacket;

    /// <summary>True when the peer accepted 0-RTT early data on this handshake.</summary>
    public bool EarlyDataAccepted => _session.EarlyDataAccepted;

    /// <summary>
    /// True when this connection sent or accepted 0-RTT bytes.
    /// Those bytes are encrypted under the resumption PSK and are not forward secret.
    /// </summary>
    public bool EarlyDataLacksForwardSecrecy => _session.EarlyDataLacksForwardSecrecy;

    /// <summary>Connects to a server and waits for the handshake.</summary>
    /// <param name="options">The remote endpoint, the server name, and the FIPS switch.</param>
    /// <param name="cancellationToken">A token that cancels the handshake.</param>
    /// <returns>The connected client.</returns>
    public static async ValueTask<ManagedQuicConnection> ConnectAsync(ManagedQuicClientConnectionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.RemoteEndPoint);
        cancellationToken.ThrowIfCancellationRequested();
        QuicConnectionSession.RejectFips(options.AllowManagedStackUnderFips);
        IPEndPoint remote = options.RemoteEndPoint;
        IPEndPoint local = options.LocalEndPoint ?? new IPEndPoint(
            remote.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback,
            0);
        string serverName = options.ClientAuthenticationOptions?.TargetHost ?? string.Empty;
        if (serverName.Length == 0)
        {
            serverName = "localhost";
        }

        if (options.MaxInboundBidirectionalStreams < 0 || options.MaxInboundUnidirectionalStreams < 0
            || (ulong)options.MaxInboundBidirectionalStreams > QuicTransportParametersCodec.MaxStreamsLimit
            || (ulong)options.MaxInboundUnidirectionalStreams > QuicTransportParametersCodec.MaxStreamsLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "A stream limit is outside the range this connection can advertise.");
        }

        if (options.IdleTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The idle timeout is negative.");
        }

        if (options.KeepAliveInterval < TimeSpan.Zero && options.KeepAliveInterval != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The keep-alive interval is negative.");
        }

        if (options.DefaultStreamErrorCode < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The stream error code is negative.");
        }

        TimeSpan budget = options.HandshakeTimeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : options.HandshakeTimeout;
        ulong idleMs = options.IdleTimeout <= TimeSpan.Zero ? 0UL : (ulong)options.IdleTimeout.TotalMilliseconds;
        // The client leg's socket gets the same receive buffer as the listener. The operating system default (208 KiB on Linux) is
        // smaller than one round trip's worth of datagrams when a server answers at tens of thousands of requests a second, and every
        // datagram the kernel drops is a lost packet the peer has to send again: /proc/net/snmp6 counted 9,109-17,258
        // Udp6RcvbufErrors per run against a listener-sized socket at concurrency 64. The size is not on the wire, so it changes no
        // fingerprint; the host clamps it to its own limit and the memory is used only while datagrams are queued.
        var transport = new UdpSocketTransport(local, ClientReceiveBufferBytes);

        // The connection's receive loop is the only reader of this socket.
        transport.EnableReceiveOffload();
        var core = new QuicConnectionCore();
        core.ConfigureAcknowledgementExperiment(options.AcknowledgeEveryFourthInOrderPacket, options.FingerprintProfile is not null);
        var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: true);
        try
        {
            byte[] localId = QuicConnectionSession.NewConnectionId();
            byte[] remoteId = QuicConnectionSession.NewConnectionId();
            PathInfo path = QuicConnectionSession.PathOf(transport.LocalEndpoint, remote);
            if (options.KeepAliveInterval > TimeSpan.Zero && options.KeepAliveInterval != Timeout.InfiniteTimeSpan)
            {
                core.SetKeepAlive(options.KeepAliveInterval);
            }

            session.DefaultStreamErrorCode = options.DefaultStreamErrorCode;
            if (options.EnableEarlyData && options.EarlyDataSession is not null)
            {
                options.EarlyDataSession.Apply(core, options.EarlyData, options.FingerprintProfile is not null);
            }

            core.StartClient(
                path,
                localId,
                remoteId,
                QuicConnectionSession.Parameters(
                    client: true,
                    localId,
                    (ulong)options.MaxInboundBidirectionalStreams,
                    (ulong)options.MaxInboundUnidirectionalStreams,
                    idleMs),
                default,
                serverName,
                QuicConnectionSession.ProtocolNames(options.ClientAuthenticationOptions?.ApplicationProtocols));
            session.StartClientLoop();
            var connection = new ManagedQuicConnection(session);
            using var timeout = new CancellationTokenSource(budget);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            try
            {
                await session.Handshake.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new QuicException(QuicError.ConnectionTimeout, null, "The handshake timed out.");
            }

            return connection;
        }
        catch
        {
            await session.StopAsync().ConfigureAwait(false);
            session.Dispose();
            throw;
        }
    }

    /// <summary>Opens a locally initiated stream. Bidirectional ids are 0, 4, 8, and so on for a client. Unidirectional ids are 2, 6, 10, and so on.</summary>
    /// <param name="type">The stream type.</param>
    /// <param name="cancellationToken">A token that cancels the open.</param>
    /// <returns>The new stream.</returns>
    /// <remarks>
    /// When the peer's <c>MAX_STREAMS</c> credit is momentarily spent, this waits for the peer to raise it, as
    /// <see cref="QuicConnection.OpenOutboundStreamAsync"/> does. It used to throw, which ended the pooled HTTP/3 origin
    /// session and turned a burst above the initial stream limit into errors and a reconnect storm.
    /// </remarks>
    public ValueTask<ManagedQuicStream> OpenOutboundStreamAsync(QuicStreamType type, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HandshakeCompleted)
        {
            throw new QuicException(QuicError.InternalError, null, "The handshake is not complete.");
        }

        if (type == QuicStreamType.Bidirectional && _session.TryClaimClientBidirectional(out long claimed))
        {
            var fast = new ManagedQuicStream(_session, claimed, type);
            _session.AddStream(fast);
            return ValueTask.FromResult(fast);
        }

        return OpenOutboundSlow(type, cancellationToken);
    }

    private async ValueTask<ManagedQuicStream> OpenOutboundSlow(QuicStreamType type, CancellationToken cancellationToken)
    {
        long id = await _session.OpenLocalAsync(type, cancellationToken).ConfigureAwait(false);
        var stream = new ManagedQuicStream(_session, id, type);
        _session.AddStream(stream);
        _session.PullExistingInbound(stream);
        return stream;
    }

    /// <summary>Accepts the next remotely initiated bidirectional stream.</summary>
    /// <param name="cancellationToken">A token that cancels the accept.</param>
    /// <returns>The accepted stream.</returns>
    public ValueTask<ManagedQuicStream> AcceptInboundStreamAsync(CancellationToken cancellationToken = default) =>
        AcceptRemoteAsync(QuicStreamType.Bidirectional, cancellationToken);

    /// <summary>Accepts the next remotely initiated unidirectional stream.</summary>
    /// <param name="cancellationToken">A token that cancels the accept.</param>
    /// <returns>The accepted stream.</returns>
    public ValueTask<ManagedQuicStream> AcceptInboundUnidirectionalStreamAsync(CancellationToken cancellationToken = default) =>
        AcceptRemoteAsync(QuicStreamType.Unidirectional, cancellationToken);

    /// <summary>
    /// Accepts the next stream the peer has opened, bidirectional or unidirectional, in arrival order.
    /// Waits until a STREAM, RESET_STREAM, or STOP_SENDING frame opens one.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>The accepted stream.</returns>
    public async ValueTask<ManagedQuicStream> AcceptPeerInitiatedStreamAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HandshakeCompleted)
        {
            throw new QuicException(QuicError.InternalError, null, "The handshake is not complete.");
        }

        ulong id = await _session.WaitPeerStreamAsync(cancellationToken).ConfigureAwait(false);
        var type = (id & 2) == 0 ? QuicStreamType.Bidirectional : QuicStreamType.Unidirectional;
        var stream = new ManagedQuicStream(_session, (long)id, type);
        _session.AddStream(stream);
        _session.PullExistingInbound(stream);
        return stream;
    }

    private ValueTask<ManagedQuicStream> AcceptRemoteAsync(QuicStreamType type, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HandshakeCompleted)
        {
            throw new QuicException(QuicError.InternalError, null, "The handshake is not complete.");
        }

        if (!_session.TryAcceptRemote(type, out long id))
        {
            throw new QuicException(QuicError.InternalError, null, "The local stream limit is exhausted.");
        }

        var stream = new ManagedQuicStream(_session, id, type);
        _session.AddStream(stream);
        _session.PullExistingInbound(stream);
        return ValueTask.FromResult(stream);
    }

    /// <summary>Sends a ping so a quiet peer still receives a packet.</summary>
    /// <param name="cancellationToken">A token that cancels the send.</param>
    /// <returns>A task that completes when the ping has been sent.</returns>
    public async ValueTask PingAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _session.Ping();
        await _session.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>Sends <c>CONNECTION_CLOSE</c> with the application error code.</summary>
    /// <param name="errorCode">The application close code. Zero is no error.</param>
    /// <param name="cancellationToken">A token that cancels the send.</param>
    /// <returns>A task that completes when the close datagram has been sent.</returns>
    public async ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _session.Close(errorCode);
        await _session.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>Closes the socket and releases the connection.</summary>
    /// <returns>A task that completes when the connection has stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        await _session.StopAsync().ConfigureAwait(false);
        _session.Dispose();
    }
}
