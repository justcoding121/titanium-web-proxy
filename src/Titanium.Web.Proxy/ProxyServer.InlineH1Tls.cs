using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy;

public partial class ProxyServer
{
    /// <summary>
    ///     Attempts to hand a completed managed TLS connection to the inline reactor. Returns true when the
    ///     reactor owns the connection; on false, <paramref name="fallbackStream" /> is non-null when the stream
    ///     was detached and must continue on the session path through a <see cref="TlsRecordLayerStream" />.
    /// </summary>
    internal bool TryHandOffManagedTlsToInline(TransparentBaseProxyEndPoint endPoint,
        TcpClientConnection clientConnection, TlsStream managed, out Stream? fallbackStream)
    {
        fallbackStream = null;
        if (!UseManagedTlsStack || !endPoint.DecryptSsl)
        {
            return false;
        }

        // A re-encrypting listener is admitted only when its origin TLS leg can stay inline.
        if (!endPoint.ForwardCleartext && !IsOriginTlsInlineEligible(endPoint))
        {
            return false;
        }

        if (HasInlineBlockingFeature || InlineListenerBlocked(endPoint))
        {
            return false;
        }

        if (!H1InlineEndpoint.IsEligible(this, endPoint, out _, out _, out _, out _))
        {
            return false;
        }

        inlineReactors.TryGetValue(endPoint, out var reactor);
        macInlineReactors.TryGetValue(endPoint, out var macReactor);
        if (reactor is null && macReactor is null)
        {
            return false;
        }

        if (reactor is not null && !reactor.EndPoint.LaneStillApplies())
        {
            return false;
        }

        if (macReactor is not null && !macReactor.EndPoint.LaneStillApplies())
        {
            return false;
        }

        // A connection that negotiated h2 (or an unknown protocol) belongs to the HTTP/2 session handler. Decline
        // before detaching keys or consuming any bytes so the session path receives the stream untouched.
        if (clientConnection is null || !InlineAdmitsProtocol(clientConnection.NegotiatedApplicationProtocol))
        {
            return false;
        }

        var socket = clientConnection.ClientSocket;
        if (socket is null)
        {
            return false;
        }

        var detach = managed.TryDetach();
        if (detach is null)
        {
            return false;
        }

        // The EnableHttp2 TLS path peeks the ClientHello through an HttpClientStream wrapper. Detach its
        // unread read-ahead and raw transport so the reactor starts at the same byte boundary the TLS
        // stream did, and so the epoll/io_uring release targets the real socket transport underneath.
        byte[] wrapperBuffered = Array.Empty<byte>();
        var transport = detach.Transport;
        if (transport is HttpStream peekStream)
        {
            transport = peekStream.DetachTransportForHandoff(out wrapperBuffered);
        }

        // Hand the original descriptor to the reactor rather than a dup. The reactor owns and closes it
        // when the connection ends; the session path relinquishes ownership below so it never closes the
        // shared socket out from under the reactor.
        var fd = (int)socket.Handle;
        var cipher = new byte[detach.CiphertextTail.Length + wrapperBuffered.Length];
        detach.CiphertextTail.Span.CopyTo(cipher);
        wrapperBuffered.AsSpan().CopyTo(cipher.AsSpan(detach.CiphertextTail.Length));
        var plain = new byte[detach.PlaintextTail.Length];
        detach.PlaintextTail.Span.CopyTo(plain);

        // The io_uring registration may have read ahead into its held queue after the TLS stream's last
        // read. Drain those bytes and cancel the multishot receive before the reactor starts reading the
        // descriptor, or io_uring would consume the client's next record and the reactor would never see
        // readiness. The held bytes arrived after CiphertextTail, so they follow it in the handoff.
        byte[] drained = Array.Empty<byte>();
        if (transport is LinuxIoUringStream uring)
        {
            uring.ReleaseRegistrationForHandoff(out drained);
        }

        // The reactor's ciphertext buffer is one pooled record buffer. A combined tail larger than that
        // cannot be copied into it, so decline the handoff and let the session path decrypt the bytes.
        bool canOffer = cipher.Length + drained.Length <= InboundBufferPool.BufferLength;
        if (canOffer && drained.Length > 0)
        {
            var combined = new byte[cipher.Length + drained.Length];
            cipher.CopyTo(combined, 0);
            drained.CopyTo(combined, cipher.Length);
            cipher = combined;
        }

        var offered = false;
        if (canOffer)
        {
            var handoff = new H1InlineTlsHandoff(detach.Keys, cipher, plain, detach.Protocol, detach.CipherSuite);
            offered = reactor is not null
                ? reactor.OfferTls(fd, handoff)
                : macReactor!.OfferTls(fd, handoff);
        }

        if (!offered)
        {
            // The reactor declined the descriptor; the session path keeps ownership and continues on the
            // original socket through the detached record layer. If the io_uring registration was already
            // released for the handoff, re-open a transport over the still-open socket and re-inject the
            // read-ahead bytes so the record layer decrypts from the correct boundary.
            if (transport is LinuxIoUringStream)
            {
                detach.ReplaceTransport(TcpTransportFactory.CreateTcpTransport(
                    socket, ownsSocket: true, LinuxTransport, EffectiveIoUringShards(), EffectiveIoUringBuffers()));
            }
            else if (!ReferenceEquals(transport, detach.Transport))
            {
                detach.ReplaceTransport(transport);
            }

            if (wrapperBuffered.Length + drained.Length > 0)
            {
                var pending = new byte[wrapperBuffered.Length + drained.Length];
                wrapperBuffered.AsSpan().CopyTo(pending);
                drained.AsSpan().CopyTo(pending.AsSpan(wrapperBuffered.Length));
                detach.PrependCiphertext(pending);
            }

            fallbackStream = new TlsRecordLayerStream(detach);
            return false;
        }

        // The reactor now owns the descriptor. Prevent TcpClientConnection.Dispose and the Socket
        // finalizer from closing it, then release any session epoll registration without disposing the
        // socket (disposing an invalidated Socket hangs).
        clientConnection.SocketOwnershipTransferred = true;
        socket.SafeHandle.SetHandleAsInvalid();
        if (transport is LinuxEpollStream epoll)
        {
            epoll.ReleaseRegistrationForHandoff();
        }

        detach.TakeKeys();
        detach.ReleaseTransportOwnership();
        detach.Dispose();
        return true;
    }

    /// <summary>
    ///     Returns a detached TLS connection from an inline shard to the session path, which continues it
    ///     through a <see cref="TlsRecordLayerStream" />.
    /// </summary>
    internal void QueueInlineTlsHandOff(ProxyEndPoint endPoint, int descriptor, H1InlineTlsHandoff handoff,
        H1InlineHandoffReason reason)
    {
        // Rent and register the session cancellation before the task is scheduled, so a Stop() that lands between
        // queueing and the task's first line still cancels it instead of leaving it untracked.
        var cancellationTokenSource = RentSessionCancellation();
        RegisterSessionCancellation(cancellationTokenSource);
        if (!ProxyRunning)
        {
            cancellationTokenSource.Cancel();
        }

        _ = Task.Run(
            () => HandleInlineTlsHandOffAsync(endPoint, descriptor, handoff, cancellationTokenSource),
            CancellationToken.None);
    }

    private async Task HandleInlineTlsHandOffAsync(ProxyEndPoint endPoint, int descriptor,
        H1InlineTlsHandoff handoff, CancellationTokenSource cancellationTokenSource)
    {
        var cancellationToken = cancellationTokenSource.Token;
        Socket? socket = null;
        TcpClientConnection? clientConnection = null;
        HttpClientStream? clientStream = null;
        TlsStreamDetach? detach = null;
        var keysTransferred = false;
        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            socket = new Socket(new SafeSocketHandle((IntPtr)descriptor, ownsHandle: true));
            socket.Blocking = true;
            clientConnection = new TcpClientConnection(this, socket);
            var networkStream = clientConnection.GetStream();
            detach = new TlsStreamDetach(
                handoff.Keys,
                networkStream,
                leaveTransportOpen: false,
                handoff.Ciphertext,
                0,
                handoff.Ciphertext.Length,
                handoff.Plaintext,
                0,
                handoff.Plaintext.Length,
                handoff.Protocol,
                handoff.CipherSuite,
                ownsCiphertextBuffer: false,
                ownsPlaintextBuffer: false);
            keysTransferred = true;
            var recordStream = new TlsRecordLayerStream(detach);
            clientStream = new HttpClientStream(this, clientConnection, recordStream, BufferPool, cancellationToken);
            var isHttps = endPoint is not TransparentBaseProxyEndPoint { ForwardCleartext: true };
            await HandleHttpSessionRequest(endPoint, clientStream, cancellationTokenSource,
                prefetchConnectionTask: null, isHttps: isHttps, upstreamHttpProtocol: null);
        }
        catch (Exception ex)
        {
            OnException(clientStream, ex);
        }
        finally
        {
            if (!cancellationTokenSource.IsCancellationRequested)
            {
                await cancellationTokenSource.CancelAsync();
            }

            ReturnSessionCancellation(cancellationTokenSource);
            if (clientStream != null)
            {
                await clientStream.DisposeAsync();
            }
            else
            {
                // The stream was never constructed, so nothing else owns the detached record layer.
                // Dispose it here to release the TLS key protectors and transport exactly once.
                detach?.Dispose();
            }

            if (clientConnection != null)
            {
                clientConnection.Dispose();
            }
            else if (socket != null)
            {
                socket.Dispose();
            }
            else
            {
                // The descriptor was never wrapped in a socket (cancelled before start or construction failed).
                LinuxEpollNative.Close(descriptor);
            }

            if (!keysTransferred)
            {
                handoff.DisposeKeys();
            }

            ReleaseClientConnection(endPoint);
        }
    }

    /// <summary>
    ///     Off-shard origin TLS dial kept for the handoff contract: connects and handshakes the origin through the
    ///     session transport, detaches the managed traffic keys, and offers the origin descriptor to the shard. A
    ///     failure is signalled with a null handoff so the shard can return the untouched client to the session path.
    ///     Production inline lanes instead start the connect and handshake on the shard through
    ///     <see cref="H1InlineOriginTlsClient" />.
    /// </summary>
    internal async Task DialOriginTlsForInlineAsync(
        H1InlineConnection connection,
        IH1InlineKernel kernel,
        string host,
        int port,
        ProxyEndPoint endPoint,
        CancellationTokenSource cancellationTokenSource)
    {
        var cancellationToken = cancellationTokenSource.Token;
        TcpServerConnection? serverConnection = null;
        TlsStream? managed = null;
        TlsStreamDetach? detach = null;
        var keysTransferred = false;
        try
        {
            serverConnection = await TcpConnectionFactory.GetServerConnectionForInlineOriginTls(
                this, host, port, endPoint, cancellationToken).ConfigureAwait(false);
            if (serverConnection is null)
            {
                kernel.OfferOriginTls(connection, -1, null);
                return;
            }

            managed = serverConnection.Stream.Transport as TlsStream;
            if (managed is null)
            {
                kernel.OfferOriginTls(connection, -1, null);
                return;
            }

            detach = managed.TryDetach();
            if (detach is null)
            {
                kernel.OfferOriginTls(connection, -1, null);
                return;
            }

            var socket = serverConnection.TcpSocket;
            var fd = (int)socket.Handle;
            var cipher = new byte[detach.CiphertextTail.Length];
            detach.CiphertextTail.Span.CopyTo(cipher);
            var plain = new byte[detach.PlaintextTail.Length];
            detach.PlaintextTail.Span.CopyTo(plain);

            // The io_uring registration may have read ahead into its held queue after the TLS stream's last read.
            // Drain those bytes and cancel the multishot receive before the reactor starts reading the descriptor.
            byte[] drained = Array.Empty<byte>();
            if (detach.Transport is LinuxIoUringStream uring)
            {
                uring.ReleaseRegistrationForHandoff(out drained);
            }

            bool canOffer = cipher.Length + drained.Length <= InboundBufferPool.BufferLength
                && plain.Length <= H1InlineConnection.ReadBufferBytes;
            if (canOffer && drained.Length > 0)
            {
                var combined = new byte[cipher.Length + drained.Length];
                cipher.CopyTo(combined, 0);
                drained.CopyTo(combined, cipher.Length);
                cipher = combined;
            }

            if (!canOffer)
            {
                kernel.OfferOriginTls(connection, -1, null);
                return;
            }

            var handoff = new H1InlineOriginTlsHandoff(detach.Keys, cipher, plain, detach.Protocol,
                detach.CipherSuite);
            keysTransferred = true;

            // The reactor now owns the descriptor. Prevent TcpServerConnection.Dispose and the Socket finalizer from
            // closing it, then release any session epoll registration without disposing the socket.
            serverConnection.SocketOwnershipTransferred = true;
            socket.SafeHandle.SetHandleAsInvalid();
            if (detach.Transport is LinuxEpollStream epoll)
            {
                epoll.ReleaseRegistrationForHandoff();
            }

            detach.TakeKeys();
            detach.ReleaseTransportOwnership();
            detach.Dispose();
            await managed.DisposeAsync().ConfigureAwait(false);

            if (!kernel.OfferOriginTls(connection, fd, handoff))
            {
                handoff.DisposeKeys();
                LinuxEpollNative.Close(fd);
            }
        }
        catch (Exception)
        {
            kernel.OfferOriginTls(connection, -1, null);
        }
        finally
        {
            if (!keysTransferred)
            {
                detach?.Dispose();
            }

            serverConnection?.Dispose();
            cancellationTokenSource.Dispose();
        }
    }
}
