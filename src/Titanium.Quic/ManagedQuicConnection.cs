#pragma warning disable CA1416 // QuicException is the BCL error type. This library does not start the platform QUIC stack.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Quic;

/// <summary>A managed QUIC connection. Names follow <see cref="QuicConnection"/>.</summary>
public sealed class ManagedQuicConnection : IAsyncDisposable
{
    /// <summary>The receive buffer a client socket asks for, in bytes. The host may clamp it.</summary>
    private const int ClientReceiveBufferBytes = 4 * 1024 * 1024;

    /// <summary>
    ///     The send buffer a client socket asks for. A send buffer holds what is queued for the kernel to put on the wire
    ///     between two drains, which is a burst of datagrams and not a flow-control window: 512 KiB is several hundred
    ///     datagrams of headroom, and the 4 MiB the receive side needs instead was reserving 8 MiB per connection for a
    ///     queue a keep-alive never fills.
    /// </summary>
    private const int ClientSendBufferBytes = 512 * 1024;

    private readonly QuicConnectionSession _session;

    internal ManagedQuicConnection(QuicConnectionSession session) => _session = session;

    private static bool RejectCertificateErrors(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        _ = sender;
        _ = certificate;
        _ = chain;
        return errors == SslPolicyErrors.None;
    }

    /// <summary>Test hook. The session behind this connection, for a test that needs to stall or inspect it.</summary>
    internal QuicConnectionSession SessionForTest => _session;

    /// <summary>The one-thread loop that owns this connection, or null when the switch is off.</summary>
    internal object? OneThreadLoop => _session.OneThreadLoop;

    /// <summary>Test hook. How many bidirectional streams the client may still open on the peer's current credit.</summary>
    internal int InitialBidirectionalStreamCreditForTest() => (int)_session.PeerBidirectionalStreamCreditForTest();

    /// <summary>The peer's initial <c>initial_max_streams_bidi</c> transport parameter.</summary>
    internal int InitialPeerBidirectionalStreams()
    {
        ulong limit = _session.PeerInitialBidirectionalStreamLimit();
        return limit > int.MaxValue ? int.MaxValue : (int)limit;
    }

    /// <summary>How many more bidirectional streams the client may open. Null until the peer advertises a limit.</summary>
    internal long? ClientBidirectionalCreditRemaining() => _session.ClientBidirectionalCreditRemaining();

    /// <summary>Gets the local UDP endpoint.</summary>
    public IPEndPoint LocalEndPoint => _session.LocalEndPoint;

    /// <summary>Gets the remote UDP endpoint.</summary>
    public IPEndPoint RemoteEndPoint => _session.RemoteEndPoint;

    internal bool HandshakeCompleted => _session.Handshake.IsCompletedSuccessfully;

    internal bool IsClosed => _session.IsClosed;

    internal void TrimIdle() => _session.TrimIdle();

    /// <summary>The largest datagram this connection sends now: 1200 until a path-MTU probe is acknowledged.</summary>
    internal int PathMtu => _session.PathMtu;

    /// <summary>Test hook. The receive buffer the client socket holds, in bytes.</summary>
    internal int ReceiveBufferBytesForTest => _session.ReceiveBufferBytes;

    internal int SendBufferBytesForTest => _session.SendBufferBytes;

    /// <summary>Whether in-order packets are acknowledged every fourth packet. False when a fingerprint profile is set.</summary>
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
        ValidateClientOptions(options);
        IPEndPoint remote = options.RemoteEndPoint;
        IPEndPoint local = ClientLocalEndpoint(options, remote);
        string serverName = ClientServerName(options);
        TimeSpan budget = options.HandshakeTimeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : options.HandshakeTimeout;
        QuicIdleTimeout.TryMilliseconds(options.IdleTimeout, out ulong idleMs);
        // Match the listener receive buffer. The host may clamp it. The size is not on the wire. The send side asks for
        // a burst-sized buffer instead: a client connection sends requests and acknowledgements, not a receive window.
        IUdpPacketTransport transport = UdpTransports.Open(local, ClientReceiveBufferBytes, options.UseIoUring, ClientSendBufferBytes);

        // The connection's receive loop is the only reader of this socket.
        if (transport is UdpSocketTransport socketTransport)
        {
            socketTransport.EnableReceiveOffload();
        }

        var core = new QuicConnectionCore();
        core.ConfigureAcknowledgementExperiment(options.AcknowledgeEveryFourthInOrderPacket, options.FingerprintProfile is not null);
        var session = new QuicConnectionSession(core, transport, transport.LocalEndpoint, remote, ownsTransport: true);
        try
        {
            byte[] localId = QuicConnectionSession.NewConnectionId();
            byte[] remoteId = QuicConnectionSession.NewConnectionId();
            PathInfo path = QuicConnectionSession.PathOf(transport.LocalEndpoint, remote);
            PrepareClient(core, session, options);
            var parameters = new QuicConnectionSession.TransportParameterOptions(
                maxStreamsBidi: (ulong)options.MaxInboundBidirectionalStreams,
                maxStreamsUni: (ulong)options.MaxInboundUnidirectionalStreams,
                idleTimeoutMs: idleMs,
                maxDatagramFrameSize: (ulong)options.MaxDatagramFrameSize,
                ackDelayExponent: options.AckDelayExponentForTest);
            core.StartClient(path, localId, remoteId, QuicConnectionSession.Parameters(client: true, localId, in parameters), new QuicConnectionCore.ClientStartOptions
                {
                    ServerName = serverName,
                    ApplicationProtocols = QuicConnectionSession.ProtocolNames(options.ClientAuthenticationOptions?.ApplicationProtocols),
                    FingerprintProfile = options.FingerprintProfile,
                    AlgorithmPolicy = options.AlgorithmPolicy,
                });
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
            try
            {
                session.Close(0);
                using var closeBudget = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                await session.FlushAsync(closeBudget.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The peer learns of the abort from the close timeout if the best-effort close cannot be sent.
            }

            await session.StopAsync().ConfigureAwait(false);
            session.Dispose();
            throw;
        }
    }

    private static void ValidateClientOptions(ManagedQuicClientConnectionOptions options)
    {
        if (options.MaxInboundBidirectionalStreams < 0 || options.MaxInboundUnidirectionalStreams < 0
            || (ulong)options.MaxInboundBidirectionalStreams > QuicTransportParametersCodec.MaxStreamsLimit
            || (ulong)options.MaxInboundUnidirectionalStreams > QuicTransportParametersCodec.MaxStreamsLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "A stream limit is outside the range this connection can advertise.");
        }

        if (!QuicIdleTimeout.TryMilliseconds(options.IdleTimeout, out _))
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

        if (options.MaxDatagramFrameSize is < 0 or > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "max_datagram_frame_size must be between 0 and 65536.");
        }
    }

    internal static IPEndPoint ClientLocalEndpoint(ManagedQuicClientConnectionOptions options, IPEndPoint remote)
    {
        if (options.LocalEndPoint is { } bound)
        {
            return bound;
        }

        // The socket family follows the remote address family, so the bind address must match it.
        // Loopback stays on loopback: an any-address bind would leave the source interface to the
        // routing table, and a loopback peer only answers on the loopback interface. A non-loopback
        // remote binds the family's wildcard address so the kernel picks the interface that reaches it.
        bool ipv6 = remote.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        IPAddress address;
        if (IPAddress.IsLoopback(remote.Address))
        {
            address = ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        }
        else
        {
            address = ipv6 ? IPAddress.IPv6Any : IPAddress.Any;
        }

        return new IPEndPoint(address, 0);
    }

    private static string ClientServerName(ManagedQuicClientConnectionOptions options)
    {
        string serverName = options.ClientAuthenticationOptions?.TargetHost ?? string.Empty;
        if (serverName.Length == 0)
        {
            return "localhost";
        }

        return serverName;
    }

    private static void PrepareClient(QuicConnectionCore core, QuicConnectionSession session, ManagedQuicClientConnectionOptions options)
    {
        if (options.KeepAliveInterval > TimeSpan.Zero && options.KeepAliveInterval != Timeout.InfiniteTimeSpan)
        {
            core.SetKeepAlive(options.KeepAliveInterval);
        }

        session.DefaultStreamErrorCode = options.DefaultStreamErrorCode;
        // The platform client rejects an untrusted certificate unless the caller opts in.
        // A null callback is that default, not "accept every origin".
        core.UseServerCertificateValidation(
            options.ClientAuthenticationOptions?.RemoteCertificateValidationCallback
            ?? RejectCertificateErrors);
        core.UseRevocationMode(options.ClientAuthenticationOptions?.CertificateRevocationCheckMode ?? X509RevocationMode.NoCheck);
        if (options.EnableEarlyData && options.EarlyDataSession is not null)
        {
            options.EarlyDataSession.Apply(core, options.EarlyData, options.FingerprintProfile is not null);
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
            var fast = _session.RentStream(claimed, type);
            _session.AddStream(fast);
            _session.PullExistingInbound(fast);
            return ValueTask.FromResult(fast);
        }

        return OpenOutboundSlow(type, cancellationToken);
    }

    private async ValueTask<ManagedQuicStream> OpenOutboundSlow(QuicStreamType type, CancellationToken cancellationToken)
    {
        long id = await _session.OpenLocalAsync(type, cancellationToken).ConfigureAwait(false);
        var stream = _session.RentStream(id, type);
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
    public ValueTask<ManagedQuicStream> AcceptPeerInitiatedStreamAsync(CancellationToken cancellationToken = default) =>
        AcceptPeerInitiatedStreamCoreAsync(resumeInline: null, cancellationToken);

    /// <summary>Product accept that may resume inline on the owning one-thread loop.</summary>
    internal ValueTask<ManagedQuicStream> AcceptPeerInitiatedStreamInlineAsync(CancellationToken cancellationToken = default) =>
        AcceptPeerInitiatedStreamCoreAsync(resumeInline: true, cancellationToken);

    private ValueTask<ManagedQuicStream> AcceptPeerInitiatedStreamCoreAsync(bool? resumeInline, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HandshakeCompleted)
        {
            throw new QuicException(QuicError.InternalError, null, "The handshake is not complete.");
        }

        ValueTask<ulong> pending = _session.WaitPeerStreamAsync(cancellationToken, resumeInline);
        if (pending.IsCompletedSuccessfully)
        {
            return new ValueTask<ManagedQuicStream>(MaterializePeerStream(pending.Result));
        }

        return AcceptPeerInitiatedSlowAsync(pending);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ManagedQuicStream> AcceptPeerInitiatedSlowAsync(ValueTask<ulong> pending)
    {
        ulong id = await pending.ConfigureAwait(!H3OneThreadGate.IsEnabled);
        return MaterializePeerStream(id);
    }

    private ManagedQuicStream MaterializePeerStream(ulong id)
    {
        var type = (id & 2) == 0 ? QuicStreamType.Bidirectional : QuicStreamType.Unidirectional;
        var stream = _session.RentStream((long)id, type);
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

        var stream = _session.RentStream(id, type);
        _session.AddStream(stream);
        _session.PullExistingInbound(stream);
        return ValueTask.FromResult(stream);
    }

    /// <summary>The peer's RFC 9221 <c>max_datagram_frame_size</c>. Zero means the peer did not enable datagrams.</summary>
    public long PeerMaxDatagramFrameSize => _session.PeerMaxDatagramFrameSize;

    /// <summary>The local <c>max_datagram_frame_size</c>. Zero means this connection does not accept datagrams.</summary>
    internal long LocalMaxDatagramFrameSize => _session.LocalMaxDatagramFrameSize;

    /// <summary>Sends one RFC 9221 DATAGRAM in a 1-RTT packet. The frame is not retransmitted if that packet is lost.</summary>
    /// <param name="payload">The datagram payload. The encoded frame must fit the peer's limit and the current path MTU.</param>
    /// <param name="cancellationToken">A token that cancels the send.</param>
    /// <returns>A task that completes when the datagram packet has been sent.</returns>
    public async ValueTask SendDatagramAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _session.SendDatagram(payload.Span);
        await _session.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits for the next RFC 9221 datagram payload.</summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>The payload. The memory is owned by the caller.</returns>
    public ValueTask<ReadOnlyMemory<byte>> ReceiveDatagramAsync(CancellationToken cancellationToken = default) =>
        _session.ReceiveDatagramAsync(cancellationToken);

    /// <summary>Sends a ping so a quiet peer still receives a packet.</summary>
    /// <param name="cancellationToken">A token that cancels the send.</param>
    /// <returns>A task that completes when the ping has been sent.</returns>
    public async ValueTask PingAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _session.Ping();
        await _session.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends <c>CONNECTION_CLOSE</c> with the application error code.</summary>
    /// <param name="errorCode">The application close code. Zero is no error.</param>
    /// <param name="cancellationToken">A token that cancels the send.</param>
    /// <returns>A task that completes when the close datagram has been sent.</returns>
    public async ValueTask CloseAsync(long errorCode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _session.Close(errorCode);
        try
        {
            await _session.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _session.NotifyStreams(resumeInline: false);
        }
    }

    /// <summary>Scrubbed client-initiated bidirectional stream shells cached on this connection.</summary>
    internal int PooledStreamShells => _session.PooledStreamShells;

    /// <summary>Closes the socket and releases the connection.</summary>
    /// <returns>A task that completes when the connection has stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        await _session.StopAsync().ConfigureAwait(false);
        _session.Dispose();
    }
}
