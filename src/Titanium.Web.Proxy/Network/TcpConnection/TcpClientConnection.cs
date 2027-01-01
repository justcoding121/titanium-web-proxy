using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>
///     An object that holds TcpConnection to a particular server and port
/// </summary>
internal class TcpClientConnection : IDisposable
{
    private readonly Socket? tcpClientSocket;

    private Stream? _transport;

    private int disposed; // 0 = live, 1 = disposed (Interlocked)

    private int? processId;

    /// <summary>
    ///     When false, this adapter does not participate in <see cref="ProxyServer.ClientConnectionCount" />
    ///     (used by QUIC clients, which are tracked via <see cref="ProxyServer.Http3ClientConnectionCount" />).
    /// </summary>
    private readonly bool trackClientConnectionCount;

    internal TcpClientConnection(ProxyServer proxyServer, Socket tcpClientSocket)
    {
        this.tcpClientSocket = tcpClientSocket;
        if (ProxyProtocolForwarded.TryTake(tcpClientSocket, out var forwarded))
        {
            ForwardedRemoteEndPoint = forwarded;
        }

        if (ProxyProtocolForwarded.TryTakeHeader(tcpClientSocket, out var header) && header is not null)
        {
            ClientProxyProtocolHeader = header;
        }

        ProxyServer = proxyServer;
        trackClientConnectionCount = true;
        ProxyServer.UpdateClientConnectionCount(true);
    }

    /// <summary>
    ///     Protected constructor for subclasses (e.g., QUIC connections) that do not use a TCP socket.
    ///     The caller is responsible for supplying the effective <see cref="LocalEndPoint" /> and
    ///     <see cref="RemoteEndPoint" /> via the <paramref name="localEndPoint" /> and
    ///     <paramref name="remoteEndPoint" /> parameters.
    /// </summary>
    /// <param name="trackClientConnectionCount">
    ///     Pass <see langword="false" /> for QUIC adapters so they do not inflate the TCP-only
    ///     <see cref="ProxyServer.ClientConnectionCount" />.
    /// </param>
    protected TcpClientConnection(ProxyServer proxyServer, IPEndPoint localEndPoint, IPEndPoint remoteEndPoint,
        bool trackClientConnectionCount = true)
    {
        tcpClientSocket = null;
        LocalEndPointOverride = localEndPoint;
        RemoteEndPointOverride = remoteEndPoint;
        ProxyServer = proxyServer;
        this.trackClientConnectionCount = trackClientConnectionCount;
        if (trackClientConnectionCount)
            ProxyServer.UpdateClientConnectionCount(true);
    }

    /// <summary>Stored local endpoint for socket-less subclasses (e.g., QUIC).</summary>
    private IPEndPoint? LocalEndPointOverride { get; }

    /// <summary>Stored remote endpoint for socket-less subclasses (e.g., QUIC).</summary>
    private IPEndPoint? RemoteEndPointOverride { get; }

    private IPEndPoint? ForwardedRemoteEndPoint { get; }

    /// <summary>Inbound client certificate when the listener asked for one.</summary>
    internal X509Certificate2? ClientCertificate { get; set; }

    public object? ClientUserData { get; set; }

    private ProxyServer ProxyServer { get; }

    public long Id { get; } = ConnectionId.Next();

    /// <summary>
    ///     Accept-thread zero-byte <c>Socket.ReceiveAsync</c> —
    ///     must complete before any socket read (<see cref="SslStream.AuthenticateAsServerAsync" /> /
    ///     ClientHello peek). Cleared after await.
    /// </summary>
    internal Task<int>? PendingClientHelloWait { get; set; }

    public EndPoint LocalEndPoint => LocalEndPointOverride
                                     ?? tcpClientSocket?.LocalEndPoint
                                     ?? throw new InvalidOperationException("Client connection has no local endpoint.");

    /// <summary>
    ///     The underlying client socket, or <see langword="null" /> for a socket-less (QUIC) connection.
    ///     Exposed so a transparent-redirect resolver can read the connection's NAT state.
    /// </summary>
    internal Socket? ClientSocket => tcpClientSocket;

    /// <summary>
    ///     True once the client descriptor has been handed to the inline reactor, which now owns and closes it.
    ///     The session path must not touch or close the socket after this point.
    /// </summary>
    internal bool SocketOwnershipTransferred { get; set; }

    public EndPoint RemoteEndPoint => ForwardedRemoteEndPoint
                                      ?? RemoteEndPointOverride
                                      ?? tcpClientSocket?.RemoteEndPoint
                                      ?? throw new InvalidOperationException("Client connection has no remote endpoint.");

    internal SslProtocols SslProtocol { get; set; }

    internal SslApplicationProtocol NegotiatedApplicationProtocol { get; set; }

    /// <summary>
    ///     True when this client spoke prior-knowledge cleartext HTTP/2 (h2c) rather than TLS ALPN <c>h2</c>.
    /// </summary>
    internal bool Http2CleartextClient { get; set; }

    /// <summary>
    ///     The original (pre-NAT) destination a listener's <see cref="Network.Quic.IOriginalDestinationResolver" />
    ///     recovered for this connection, or <see langword="null" /> when the listener has no resolver or
    ///     the resolver declined.
    ///     <para>
    ///         This is the connect target for a NAT-redirected transparent listener: it outranks the
    ///         endpoint's static <c>ForwardHost</c> because it names the actual origin the client aimed
    ///         at, which is the whole point of interception.
    ///     </para>
    /// </summary>
    internal (string HostName, int Port)? OriginalDestination { get; set; }

    /// <summary>
    ///     The PROXY protocol preamble this connection arrived with, when it carried TLVs. Null when the
    ///     listener does not accept a preamble, when none was sent, or when it carried addresses only.
    /// </summary>
    internal ProxyProtocolHeader? ClientProxyProtocolHeader { get; private set; }

    /// <summary>
    ///     Per-connection downstream Negotiate/NTLM/Kerberos acceptor state, keyed implicitly by this
    ///     connection's <see cref="Id" />. A connection-oriented handshake binds every leg to one client
    ///     connection, so the acceptor lives exactly as long as that connection and is disposed with it
    ///     (see <see cref="Dispose(bool)" />) — including when the handshake completes, so the platform
    ///     security-context handle is never held for the life of the process.
    /// </summary>
    internal Auth.ProxyNegotiateAcceptor? DownstreamNegotiate { get; set; }

    /// <summary>
    ///     Identity proved by a completed RFC 1961 SOCKS5 GSS-API greeting on this connection. Null when the
    ///     client authenticated another way, or when the platform provider reported no identity.
    /// </summary>
    internal System.Security.Principal.IIdentity? SocksGssapiIdentity { get; set; }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) // NOSONAR S3776 -- This protocol/state-machine path shares mutable parsing or transport state; splitting it further would create disproportionate regression risk.
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        if (disposing)
        {
            ClientCertificate?.Dispose();
            ClientCertificate = null;

            // Release the per-connection downstream negotiation context, if a handshake was abandoned
            // mid-flight. A completed handshake has already released it.
            DownstreamNegotiate?.Dispose();
            DownstreamNegotiate = null;

            // Prefer peer-first close (push TIME_WAIT to the client) only when explicitly requested.
            // Default TcpTimeWaitSeconds==0: close immediately — matches Kestrel SocketConnection
            // and avoids scheduling ~1 Task.Delay per new-connection handshake onto the worker pool.
            if (ProxyServer.TcpTimeWaitSeconds == 0)
            {
                if (trackClientConnectionCount)
                    ProxyServer.UpdateClientConnectionCount(false);

                CloseClientSocket(lingerSeconds: 0);
            }
            else
            {
                var lingerSeconds = ProxyServer.TcpTimeWaitSeconds;
                Task.Run(async () =>
                {
                    await Task.Delay(1000);
                    if (trackClientConnectionCount)
                        ProxyServer.UpdateClientConnectionCount(false);

                    CloseClientSocket(lingerSeconds);
                });
            }
        }
    }

    private void CloseClientSocket(int lingerSeconds)
    {
        if (tcpClientSocket == null) return;
        if (SocketOwnershipTransferred) return;
        try
        {
            var epoll = LinuxEpollStream.FindOwner(_transport);
            if (epoll != null)
            {
                if (!epoll.TrySetLinger(new LingerOption(true, lingerSeconds)))
                {
                    return;
                }
            }
            else
            {
                // Abortive RST when lingerSeconds==0 — applied at close so accept→TLS does not
                // pay setsockopt; omitting linger falls back to graceful FIN / TIME_WAIT.
                tcpClientSocket.LingerState = new LingerOption(true, lingerSeconds);
            }
        }
        catch (ObjectDisposedException)
        {
            // The owning stream already closed the handle.
        }
        catch (SocketException)
        {
            // Socket already half-closed / reset by the peer.
        }

        // An io_uring registration still holds DangerousAddRef until -ECANCELED. Socket.Close
        // would spin in CloseAsIs until that ref drops. The stream closes after DangerousRelease.
        if (LinuxIoUringStream.TryTakeSocketClose(_transport))
        {
            return;
        }

        if (LinuxEpollStream.TryTakeSocketClose(_transport))
        {
            return;
        }

        try
        {
            tcpClientSocket.Close();
        }
        catch (ObjectDisposedException)
        {
            // GetStream() historically used ownsSocket:true; the NetworkStream may already
            // have closed the handle before this Dispose runs. Expected under concurrent teardown.
        }
        catch (SocketException)
        {
            // Socket already half-closed / reset by the peer or by the owning NetworkStream.
        }
        catch (Exception ex)
        {
            Logging.ProxyDiagnostics.ReportBenign(ProxyServer.Logger,
                "Failed to close a client socket during disposal.", ex);
        }
    }

    /// <summary>
    ///     Closes with a TCP FIN (not linger-0 RST) so the peer can finish reading the last
    ///     response — required for seamless decrypt-bypass meta-refresh before a new CONNECT.
    /// </summary>
    internal virtual void CloseGracefully()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        ClientCertificate?.Dispose();
        ClientCertificate = null;

        DownstreamNegotiate?.Dispose();
        DownstreamNegotiate = null;

        if (trackClientConnectionCount)
            ProxyServer.UpdateClientConnectionCount(false);

        if (tcpClientSocket == null) return;
        if (SocketOwnershipTransferred) return;
        try
        {
            var epoll = LinuxEpollStream.FindOwner(_transport);
            if (epoll != null)
            {
                if (!epoll.TrySetLinger(new LingerOption(false, 0)))
                {
                    return;
                }
            }
            else
            {
                tcpClientSocket.LingerState = new LingerOption(false, 0);
            }

            try
            {
                tcpClientSocket.Shutdown(SocketShutdown.Both);
            }
            catch (SocketException)
            {
                // Already half-closed / reset by peer.
            }

            if (LinuxIoUringStream.TryTakeSocketClose(_transport))
            {
                return;
            }

            if (LinuxEpollStream.TryTakeSocketClose(_transport))
            {
                return;
            }

            tcpClientSocket.Close();
        }
#pragma warning disable S108 // Empty catches: dispose races / peer reset while closing client socket
        catch (ObjectDisposedException)
        {
            // Socket already disposed by NetworkStream(ownsSocket:true) or concurrent close.
        }
        catch (SocketException)
        {
            // Peer reset / already half-closed during Close().
        }
#pragma warning restore S108
        catch (Exception ex)
        {
            Logging.ProxyDiagnostics.ReportBenign(ProxyServer.Logger,
                "Failed to gracefully close a client socket after seamless retry.", ex);
        }
    }

    public Stream GetStream()
    {
        if (tcpClientSocket == null)
            throw new InvalidOperationException(
                "GetStream() is not supported on non-TCP connections. Use the QUIC stream API directly.");
        // One transport per socket. A second call used to build another NetworkStream over the same
        // handle; an epoll registration can be added only once, so the later call must share it.
        // ownsSocket:true — disposing the transport closes the handle. Connection.Dispose then
        // may race; CloseClientSocket treats ObjectDisposedException as expected (no ReportBenign).
        return _transport ??= TcpTransportFactory.CreateTcpTransport(
            tcpClientSocket, ownsSocket: true, ProxyServer.LinuxTransport, ProxyServer.EffectiveIoUringShards(), ProxyServer.EffectiveIoUringBuffers());
    }

    public int GetProcessId(ProxyEndPoint endPoint)
    {
        if (tcpClientSocket == null) return -1; // Process ID is not available for QUIC/non-TCP connections.

        if (processId.HasValue) return processId.Value;

        if (!Titanium.Web.Proxy.ClientProcessId.IsSupported)
        {
            processId = -1;
            return -1;
        }

        var remoteEndPoint = (IPEndPoint)RemoteEndPoint;

        // If client is localhost get the process id
        if (NetworkHelper.IsLocalIpAddress(remoteEndPoint.Address))
            processId = TcpHelper.GetProcessIdByLocalPort(endPoint.IpAddress.AddressFamily, remoteEndPoint.Port);
        else
            // can't access process Id of remote request from remote machine
            processId = -1;

        return processId.Value;
    }
}