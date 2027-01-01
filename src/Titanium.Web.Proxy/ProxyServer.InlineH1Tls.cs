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
        TcpClientConnection clientConnection, TlsStream managed, out Stream? fallbackStream,
        UpstreamHttpProtocol upstreamProtocol = UpstreamHttpProtocol.Auto,
        bool allowHttpProtocolTranslation = false)
    {
        fallbackStream = null;
        if (!UseManagedTlsStack || !endPoint.DecryptSsl)
        {
            return false;
        }

        var h2OriginTlsLane = IsOriginTlsInlineEligibleForH2(endPoint);

        // A re-encrypting listener is admitted only when its origin TLS leg can stay inline.
        if (!endPoint.ForwardCleartext && !IsOriginTlsInlineEligible(endPoint) && !h2OriginTlsLane)
        {
            return false;
        }

        var listenerBlocked = h2OriginTlsLane
            ? InlineListenerBlockedForH2OriginTls(endPoint)
            : InlineListenerBlocked(endPoint);
        if (HasInlineBlockingFeature || listenerBlocked)
        {
            return false;
        }

        if (!H1InlineEndpoint.IsEligible(this, endPoint, out _, out _, out _, out _,
                allowH2OriginTlsAuthenticate: h2OriginTlsLane))
        {
            return false;
        }

        var promoted = InlineH2HandoffPromoted(endPoint);
        if (promoted && !inlineH2Reactors.ContainsKey(endPoint))
        {
            EnsureInlineH2ReactorFor((TransparentBaseProxyEndPoint)endPoint);
        }

        inlineReactors.TryGetValue(endPoint, out var reactor);
        macInlineReactors.TryGetValue(endPoint, out var macReactor);
        inlineH2Reactors.TryGetValue(endPoint, out var h2Reactor);
        if (reactor is null && macReactor is null && h2Reactor is null)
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

        if (h2Reactor is not null && !h2Reactor.EndPoint.LaneStillApplies())
        {
            return false;
        }

        if (clientConnection is null)
        {
            return false;
        }

        var negotiated = clientConnection.NegotiatedApplicationProtocol;
        var admitsH2 = InlineAdmitsH2(endPoint, negotiated, upstreamProtocol, allowHttpProtocolTranslation, promoted)
            && h2Reactor is not null;
        var admitsH1 = InlineAdmitsProtocol(negotiated) && (reactor is not null || macReactor is not null);

        // A connection that negotiated an unknown protocol, or h2 while H2 admission is unavailable, belongs to the
        // HTTP/2 session handler. Decline before detaching keys or consuming any bytes so the session path receives
        // the stream untouched.
        if (!admitsH1 && !admitsH2)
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
            offered = admitsH2
                ? h2Reactor!.OfferTls(fd, handoff)
                : reactor is not null
                    ? reactor.OfferTls(fd, handoff)
                    : macReactor!.OfferTls(fd, handoff);
            if (offered && admitsH2)
            {
                var admitted = Interlocked.Increment(ref inlineH2AdmittedConnections);
                if (InlineH2AdmissionEnabled)
                {
                    Console.Error.WriteLine($"inline-h2-admitted count={admitted}");
                }
            }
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
<<<<<<< HEAD
    ///     Dialled and detached origin-TLS result shared by the H1 and H2 inline shard paths. A null
    ///     <see cref="Handoff" /> with a negative descriptor is the failure signal.
=======
    ///     Off-shard origin TLS dial kept for the handoff contract: connects and handshakes the origin through the
    ///     session transport, detaches the managed traffic keys, and offers the origin descriptor to the shard. A
    ///     failure is signalled with a null handoff so the shard can return the untouched client to the session path.
    ///     Production inline lanes instead start the connect and handshake on the shard through
    ///     <see cref="H1InlineOriginTlsClient" />.
>>>>>>> origin/perf/shard-origin-tls-inline
    /// </summary>
    internal readonly struct InlineOriginTlsDialResult
    {
        internal InlineOriginTlsDialResult(int descriptor, H1InlineOriginTlsHandoff? handoff)
        {
            Descriptor = descriptor;
            Handoff = handoff;
        }

        internal int Descriptor { get; }

        internal H1InlineOriginTlsHandoff? Handoff { get; }
    }

    /// <summary>
    ///     Dials and handshakes an origin over TLS off the shard thread, detaches the managed traffic keys, and returns
    ///     the origin descriptor with the detached traffic state. Ownership of the descriptor and keys transfers to the
    ///     caller on success; on failure the descriptor and keys are released here.
    /// </summary>
    internal async Task<InlineOriginTlsDialResult> DialOriginTlsDetachedAsync(
        string host,
        int port,
        ProxyEndPoint endPoint,
        CancellationToken cancellationToken)
    {
        TcpServerConnection? serverConnection = null;
        TlsStream? managed = null;
        TlsStreamDetach? detach = null;
        var keysTransferred = false;
        var fd = -1;
        try
        {
            serverConnection = await TcpConnectionFactory.GetServerConnectionForInlineOriginTls(
                this, host, port, endPoint, cancellationToken).ConfigureAwait(false);
            if (serverConnection is null)
            {
                return default;
            }

            managed = serverConnection.Stream.Transport as TlsStream;
            if (managed is null)
            {
                return default;
            }

            detach = managed.TryDetach();
            if (detach is null)
            {
                return default;
            }

            var socket = serverConnection.TcpSocket;
            fd = (int)socket.Handle;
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
                return default;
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
            return new InlineOriginTlsDialResult(fd, handoff);
        }
        catch (Exception)
        {
            return default;
        }
        finally
        {
            if (!keysTransferred)
            {
                detach?.Dispose();
            }

            serverConnection?.Dispose();
        }
    }

    /// <summary>
    ///     Dials and handshakes an origin over TLS off the shard thread, detaches the managed traffic keys, and hands
    ///     the origin descriptor back to the shard. A failure is signalled with a null handoff so the shard can return
    ///     the untouched client to the session path.
    /// </summary>
    internal async Task DialOriginTlsForInlineAsync(
        H1InlineConnection connection,
        IH1InlineKernel kernel,
        string host,
        int port,
        ProxyEndPoint endPoint,
        CancellationTokenSource cancellationTokenSource)
    {
        try
        {
            var result = await DialOriginTlsDetachedAsync(host, port, endPoint, cancellationTokenSource.Token)
                .ConfigureAwait(false);
            if (result.Handoff is null || result.Descriptor < 0)
            {
                kernel.OfferOriginTls(connection, -1, null);
                return;
            }

            if (!kernel.OfferOriginTls(connection, result.Descriptor, result.Handoff))
            {
                result.Handoff.DisposeKeys();
                LinuxEpollNative.Close(result.Descriptor);
            }
        }
        catch (Exception)
        {
            kernel.OfferOriginTls(connection, -1, null);
        }
        finally
        {
            cancellationTokenSource.Dispose();
        }
    }
}
