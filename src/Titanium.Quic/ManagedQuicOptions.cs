using System;
using System.Net;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Tls;

namespace Titanium.Quic;

/// <summary>
/// Chooses options for one inbound connection.
/// The platform connection type is sealed, so this callback takes <see cref="ManagedQuicConnection"/>.
/// </summary>
/// <param name="connection">The connection that received the ClientHello.</param>
/// <param name="clientHello">The server name and protocol from that ClientHello.</param>
/// <param name="cancellationToken">A token that cancels the selection.</param>
/// <returns>The options used to continue the handshake.</returns>
public delegate ValueTask<ManagedQuicServerConnectionOptions> ManagedQuicConnectionOptionsCallback(
    ManagedQuicConnection connection,
    SslClientHelloInfo clientHello,
    CancellationToken cancellationToken);

/// <summary>Options for <see cref="ManagedQuicListener.ListenAsync"/>.</summary>
public sealed class ManagedQuicListenerOptions
{
    /// <summary>Gets or sets the local endpoint. Port 0 asks the operating system for a port.</summary>
    public IPEndPoint? ListenEndPoint { get; set; }

    /// <summary>Gets or sets the callback that supplies the certificate for each connection.</summary>
    public ManagedQuicConnectionOptionsCallback? ConnectionOptionsCallback { get; set; }

    /// <summary>Gets or sets the limit on how long a handshake may run. The default is 10 seconds.</summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets whether this listener may run while FIPS mode is on.</summary>
    public bool AllowManagedStackUnderFips { get; set; }

    /// <summary>
    /// When true on Linux, datagrams use <c>io_uring</c> after the probe accepts the kernel.
    /// A miss uses the socket transport. Other operating systems ignore this switch.
    /// </summary>
    internal bool UseIoUring { get; set; }

    /// <summary>
    /// When true, and <see cref="EarlyDataSession"/> is set, resumed connections may accept QUIC 0-RTT.
    /// Off by default. 0-RTT is not forward secret. A fingerprint profile on the accepted connection suppresses it.
    /// </summary>
    public bool EnableEarlyData { get; set; }

    /// <summary>The ticket and anti-replay state shared with the clients that resume here.</summary>
    public QuicEarlyDataSession? EarlyDataSession { get; set; }
}

/// <summary>Options for <see cref="ManagedQuicConnection.ConnectAsync"/>.</summary>
public sealed class ManagedQuicClientConnectionOptions
{
    /// <summary>Gets or sets the server endpoint.</summary>
    public IPEndPoint? RemoteEndPoint { get; set; }

    /// <summary>Gets or sets the local endpoint. Port 0 asks the operating system for a port.</summary>
    public IPEndPoint? LocalEndPoint { get; set; }

    /// <summary>Gets or sets the TLS options. <see cref="SslClientAuthenticationOptions.TargetHost"/> is the server name.</summary>
    public SslClientAuthenticationOptions? ClientAuthenticationOptions { get; set; }

    /// <summary>Gets or sets the limit on how long the handshake may run. The default is 10 seconds.</summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets how often a PING is sent after the handshake. <see cref="Timeout.InfiniteTimeSpan"/> sends none. The default sends none.</summary>
    public TimeSpan KeepAliveInterval { get; set; } = Timeout.InfiniteTimeSpan;

    /// <summary>Gets or sets the idle timeout advertised to the peer. Zero or <see cref="Timeout.InfiniteTimeSpan"/> leaves the timeout disabled. The default is zero.</summary>
    public TimeSpan IdleTimeout { get; set; }

    /// <summary>Gets or sets how many remotely opened bidirectional streams this connection accepts. The default is 16.</summary>
    public int MaxInboundBidirectionalStreams { get; set; } = 16;

    /// <summary>Gets or sets how many remotely opened unidirectional streams this connection accepts. The default is 16.</summary>
    public int MaxInboundUnidirectionalStreams { get; set; } = 16;

    /// <summary>
    /// RFC 9221 <c>max_datagram_frame_size</c> this endpoint is willing to receive, in bytes, including the frame type and length.
    /// Zero, the default, does not advertise the parameter, so a received DATAGRAM frame is a protocol violation.
    /// </summary>
    public int MaxDatagramFrameSize { get; set; }

    /// <summary>Gets or sets the application error sent when a stream is released before its write side is finished. The default is 0.</summary>
    public long DefaultStreamErrorCode { get; set; }

    /// <summary>Gets or sets whether this connection may run while FIPS mode is on.</summary>
    public bool AllowManagedStackUnderFips { get; set; }

    /// <summary>
    /// Gets or sets which algorithms the handshake may offer or select.
    /// <see cref="TlsAlgorithmPolicy.FipsApprovedOnly"/> keeps AES-GCM, NIST P-256 and P-384,
    /// and the approved ECDSA and RSA-PSS schemes, and fails closed on a non-FIPS cipher or group.
    /// When the operating system reports FIPS mode on, the handshake already uses the approved set.
    /// </summary>
    public TlsAlgorithmPolicy AlgorithmPolicy { get; set; }

    /// <summary>
    /// When true on Linux, datagrams use <c>io_uring</c> after the probe accepts the kernel.
    /// A miss uses the socket transport. Other operating systems ignore this switch.
    /// </summary>
    internal bool UseIoUring { get; set; }

    /// <summary>
    /// Gets or sets the browser ClientHello profile this connection is meant to look like. The handshake
    /// sends that profile's shape as the QUIC ClientHello: an empty legacy session id, TLS 1.3 versions and
    /// suites only, the caller's ALPN, <c>quic_transport_parameters</c>, and no ALPS. A profile keeps the
    /// default acknowledgement policy and suppresses 0-RTT.
    /// </summary>
    public TlsFingerprintProfile? FingerprintProfile { get; set; }

    /// <summary>
    /// When set, in-order packets are acknowledged every fourth packet. Ignored when a fingerprint profile is set.
    /// </summary>
    internal bool AcknowledgeEveryFourthInOrderPacket { get; set; }

    /// <summary>Test hook. The client advertises this <c>ack_delay_exponent</c>.</summary>
    internal ulong AckDelayExponentForTest { get; set; } = 3;

    /// <summary>
    /// When true, and <see cref="EarlyDataSession"/> is set, a resumed connection may send the bytes in <see cref="EarlyData"/> as QUIC 0-RTT.
    /// Off by default. The bytes are not forward secret. A fingerprint profile suppresses the offer.
    /// </summary>
    public bool EnableEarlyData { get; set; }

    /// <summary>Bytes to send as 0-RTT on a resumed connection. If the server rejects them, they are sent once after the handshake.</summary>
    public byte[]? EarlyData { get; set; }

    /// <summary>Ticket cache and anti-replay register shared with the server.</summary>
    public QuicEarlyDataSession? EarlyDataSession { get; set; }
}

/// <summary>
/// Tickets and the single-use 0-RTT register shared by a client and a server.
/// 0-RTT stays off unless both sides hold the same session and the caller asks for it.
/// </summary>
public sealed class QuicEarlyDataSession : IDisposable
{
    private readonly FirstTicketCache _cache = new();

    internal ITlsSessionCache Cache => _cache;

    internal MemoryTicketProtector Tickets { get; } = new();

    internal EarlyDataAntiReplay Replay { get; } = new();

    /// <summary>
    /// When true, only the first ticket is kept. A later connection presents that same ticket,
    /// so the anti-replay register rejects its 0-RTT. Tests use this to prove the replay rule.
    /// </summary>
    internal bool RetainFirstTicket
    {
        get => _cache.RetainFirst;
        set => _cache.RetainFirst = value;
    }

    /// <summary>Releases the ticket keys and wipes any stored resumption secret.</summary>
    public void Dispose()
    {
        Tickets.Dispose();
        _cache.Dispose();
    }

    internal void Apply(QuicConnectionCore core, ReadOnlySpan<byte> payload, bool fingerprintProfile) =>
        core.UseEarlyData(_cache, Tickets, Replay, payload, fingerprintProfile);

    private sealed class FirstTicketCache : ITlsSessionCache, IDisposable
    {
        private readonly MemoryTlsSessionCache _inner = new();

        internal bool RetainFirst;

        private bool _stored;

        public bool TryGet(string serverName, string profileName, long nowUnixSeconds, out TlsResumptionTicket ticket) =>
            _inner.TryGet(serverName, profileName, nowUnixSeconds, out ticket);

        public void Store(string serverName, string profileName, TlsResumptionTicket ticket)
        {
            if (RetainFirst && _stored)
            {
                ticket.Clear();
                return;
            }

            _stored = true;
            _inner.Store(serverName, profileName, ticket);
        }

        public void Forget(string serverName, string profileName) => _inner.Forget(serverName, profileName);

        public void Dispose() => _inner.Dispose();
    }
}

/// <summary>Options returned by <see cref="ManagedQuicConnectionOptionsCallback"/>.</summary>
public sealed class ManagedQuicServerConnectionOptions
{
    /// <summary>Gets or sets the certificate presented to the client.</summary>
    public SslServerAuthenticationOptions? ServerAuthenticationOptions { get; set; }

    /// <summary>Gets or sets whether this connection may run while FIPS mode is on.</summary>
    public bool AllowManagedStackUnderFips { get; set; }

    /// <summary>
    /// Gets or sets the browser ClientHello profile the accepted connection is meant to look like. A profile
    /// keeps the default acknowledgement policy and suppresses 0-RTT. The hello itself is the client's, so
    /// the server side of the handshake does not build one.
    /// </summary>
    public TlsFingerprintProfile? FingerprintProfile { get; set; }

    /// <summary>
    /// When set, in-order packets are acknowledged every fourth packet. Ignored when a fingerprint profile is set.
    /// </summary>
    internal bool AcknowledgeEveryFourthInOrderPacket { get; set; }

    /// <summary>
    /// When true, and <see cref="EarlyDataSession"/> is set, this connection may accept QUIC 0-RTT.
    /// Off by default. A fingerprint profile suppresses it.
    /// </summary>
    public bool EnableEarlyData { get; set; }

    /// <summary>Ticket cache and anti-replay register shared with the client. Required before 0-RTT is accepted.</summary>
    public QuicEarlyDataSession? EarlyDataSession { get; set; }

    /// <summary>
    /// RFC 9221 <c>max_datagram_frame_size</c> this endpoint is willing to receive, in bytes, including the frame type and length.
    /// Zero, the default, does not advertise the parameter, so a received DATAGRAM frame is a protocol violation.
    /// </summary>
    public int MaxDatagramFrameSize { get; set; }

    /// <summary>Gets or sets the idle timeout advertised to the peer. Zero or <see cref="Timeout.InfiniteTimeSpan"/> leaves the timeout disabled. The default is zero.</summary>
    public TimeSpan IdleTimeout { get; set; }
}
