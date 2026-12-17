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
        if (!UseManagedTlsStack || !endPoint.DecryptSsl || !endPoint.ForwardCleartext)
        {
            return false;
        }

        if (HasInlineBlockingFeature || InlineListenerBlocked(endPoint))
        {
            return false;
        }

        if (!H1InlineEndpoint.IsEligible(this, endPoint, out _, out _, out _))
        {
            return false;
        }

        var reactor = inlineReactor;
        var macReactor = macInlineReactor;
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

        var fd = (int)socket.Handle;
        var dup = OperatingSystem.IsMacOS() ? MacKqueueInterop.Dup(fd) : H1InlineNative.Dup(fd);
        if (dup < 0)
        {
            fallbackStream = new TlsRecordLayerStream(detach);
            return false;
        }

        var keys = detach.TakeKeys();
        detach.ReleaseTransportOwnership();
        var cipher = new byte[detach.CiphertextTail.Length];
        detach.CiphertextTail.Span.CopyTo(cipher);
        var plain = new byte[detach.PlaintextTail.Length];
        detach.PlaintextTail.Span.CopyTo(plain);
        var protocol = detach.Protocol;
        var suite = detach.CipherSuite;
        detach.Dispose();

        var handoff = new H1InlineTlsHandoff(keys, cipher, plain, protocol, suite);
        var offered = reactor is not null
            ? reactor.OfferTls(dup, handoff)
            : macReactor!.OfferTls(dup, handoff);
        if (!offered)
        {
            handoff.DisposeKeys();
            if (OperatingSystem.IsMacOS())
            {
                MacKqueueInterop.Close(dup);
            }
            else
            {
                LinuxEpollNative.Close(dup);
            }

            return false;
        }

        return true;
    }

    /// <summary>
    ///     Returns a detached TLS connection from an inline shard to the session path, which continues it
    ///     through a <see cref="TlsRecordLayerStream" />.
    /// </summary>
    internal void QueueInlineTlsHandOff(ProxyEndPoint endPoint, int descriptor, H1InlineTlsHandoff handoff,
        H1InlineHandoffReason reason)
    {
        _ = Task.Run(() => HandleInlineTlsHandOffAsync(endPoint, descriptor, handoff), CancellationToken.None);
    }

    private async Task HandleInlineTlsHandOffAsync(ProxyEndPoint endPoint, int descriptor,
        H1InlineTlsHandoff handoff)
    {
        var socket = new Socket(new SafeSocketHandle((IntPtr)descriptor, ownsHandle: true));
        using var clientConnection = new TcpClientConnection(this, socket);
        var cancellationTokenSource = RentSessionCancellation();
        var cancellationToken = cancellationTokenSource.Token;
        RegisterSessionCancellation(cancellationTokenSource);
        HttpClientStream? clientStream = null;
        try
        {
            var networkStream = clientConnection.GetStream();
            var detach = new TlsStreamDetach(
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
                handoff.CipherSuite);
            var recordStream = new TlsRecordLayerStream(detach);
            clientStream = new HttpClientStream(this, clientConnection, recordStream, BufferPool, cancellationToken);
            await HandleHttpSessionRequest(endPoint, clientStream, cancellationTokenSource,
                prefetchConnectionTask: null, isHttps: false, upstreamHttpProtocol: null);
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

            ReleaseClientConnection(endPoint);
        }
    }
}
