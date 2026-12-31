using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Web.Proxy.Network;

/// <summary>Why an inline connection was returned to the session path.</summary>
internal enum H1InlineHandoffReason : byte
{
    None = 0,
    NotSimple = 1,
    ChunkedRequest = 2,
    Upgrade = 3,
    ExpectContinue = 4,
    BodyTooLarge = 5,
    CloseRequested = 6,
    ProtocolError = 7,
    RequiresRewrite = 8,
    SplitHead = 9,
    PartialBody = 10,
    OriginUnavailable = 11,
    NoInlineRoute = 12,
}

/// <summary>How the byte count of the current response body is delimited.</summary>
internal enum H1InlineBodyMode : byte
{
    None = 0,
    ContentLength = 1,
    Chunked = 2,
    UntilClose = 3,
}

/// <summary>
///     What a non-blocking <c>send</c> or <c>recv</c> result means for the relay.
///     <para>
///         This is separated from the syscall on purpose. The interesting cases â€” a short write, <c>EAGAIN</c>, or a
///         fatal error â€” are exactly the ones normal traffic does not produce, so the decision is a pure function that
///         a test can drive through every branch, while the hot path stays a single inlined call with no indirection.
///     </para>
/// </summary>
internal enum H1InlineIoOutcome : byte
{
    /// <summary>Every requested byte moved.</summary>
    Complete = 0,

    /// <summary>Some but not all bytes moved; the remainder must be staged.</summary>
    Partial = 1,

    /// <summary>Nothing moved and the call should be retried when the descriptor is ready again.</summary>
    Retry = 2,

    /// <summary>The peer is gone; the connection cannot continue.</summary>
    Fatal = 3,

    /// <summary>The peer closed its side cleanly (a zero-byte read).</summary>
    Closed = 4,
}

/// <summary>
///     One client/origin descriptor pair owned by an inline reactor shard.
///     <para>
///         Eligibility is decided with <c>MSG_PEEK</c>, so a connection that is not a simple keep-alive exchange is
///         returned to the session path with <em>zero</em> bytes consumed. That makes the handoff lossless by
///         construction and needs no injection seam on the session stream type.
///     </para>
///     <para>
///         Both descriptors live on the same shard, so a relayed exchange runs on one thread with no locks. Head and
///         any already-buffered body leave in a single <c>send</c>; a body larger than the buffer streams in
///         <see cref="ReadBufferBytes" /> chunks with a write interest as the resume signal.
///     </para>
///     <para>
///         Readiness is reached through <see cref="IH1InlineKernel" />, so this one state machine serves both the
///         <c>epoll</c> shard on Linux and the <c>kqueue</c> shard on macOS. Nothing here knows which it is talking
///         to beyond the platform's flag values, so the two paths cannot drift in framing, backpressure, or handoff
///         behaviour.
///     </para>
/// </summary>
internal sealed class H1InlineConnection
{
    internal const int ReadBufferBytes = 65536;

    /// <summary>
    ///     Ciphertext buffer size for the inline TLS legs. Three full-size records (3 * 16,645 = 49,935 bytes) fit in
    ///     one small-object-heap allocation, so a body chunk leaves in one send instead of one send per record.
    /// </summary>
    private const int TlsCipherBufferBytes = 65536;

    /// <summary>The client may be read.</summary>
    private const byte ReadInterest = 1;

    /// <summary>The client may be written, because a previous send could not finish.</summary>
    private const byte WriteInterest = 2;

    private readonly IH1InlineKernel _kernel;
    private readonly ProxyServer _server;
    private readonly H1InlineRelayTarget _target;

    private readonly byte[] _clientRead;
    private readonly byte[] _originRead;

    /// <summary>
    ///     Staging for a request whose Host value has to be replaced. Only used when the listener carries a Host
    ///     override and the request's Host differs from it; the steady-state path sends straight from
    ///     <see cref="_clientRead" />.
    /// </summary>
    private readonly byte[] _originWrite;

    /// <summary>
    ///     Staging buffer for bytes queued to the client. Separate from <see cref="_originRead" /> because the
    ///     response bytes are read *from* that buffer; staging into it would overlap the very range being copied.
    /// </summary>
    private readonly byte[] _clientWrite;

    private int _buffersReleased;

    // TLS mode: the detached traffic protectors and the ciphertext buffers. Null on the cleartext path.
    private readonly TlsRecordProtector? _tlsRead;
    private readonly TlsRecordProtector? _tlsWrite;
    private readonly byte[]? _clientCipher;
    private readonly byte[]? _tlsCipherOut;
    private readonly SslProtocols _tlsProtocol;
    private readonly TlsCipherSuite _tlsCipherSuite;
    private int _cipherLength;
    private int _cipherOffset;
    private int _plainLength;
    private bool _decryptGuardStalled;
    private int _tlsPendingCipherLength;
    private int _tlsPendingCipherOffset;
    private byte[] _tlsPlainBuffer;
    private int _tlsPlainOffset;
    private int _tlsPlainEnd;
    private readonly bool _clientCipherPooled;
    private int _tlsDisposed;
    private bool _tlsKeysTransferred;

    // Origin TLS mode: the detached origin protectors and ciphertext buffers, installed on the shard thread once the
    // on-shard dial+handshake completes. Null on the cleartext-origin path.
    private TlsRecordProtector? _originTlsRead;
    private TlsRecordProtector? _originTlsWrite;
    private byte[]? _originCipher;
    private byte[]? _originCipherOut;
    private int _originCipherLength;
    private int _originCipherOffset;
    private int _originPlainLength;
    private int _originTlsPendingCipherLength;
    private int _originTlsPendingCipherOffset;
    private int _originTlsDisposed;

    /// <summary>True while an on-shard origin-TLS dial+handshake is in flight.</summary>
    private bool _originHandshakePending;

    /// <summary>The reason the last handoff returned the client to the session path, for diagnostics and tests.</summary>
    internal H1InlineHandoffReason LastHandoffReason { get; private set; }

    /// <summary>The on-shard origin TLS connect and handshake, null when no origin-TLS handshake is in flight.</summary>
    private H1InlineOriginTlsClient? _originTlsClient;

    private long _originHandshakeDeadline;
    private int _originHandshakeCounted;
    private bool _originConnectPending;
    private bool _originHandshakeFinalizing;

    private int _client;
    private int _origin;
    private int _toOriginLength;
    private int _toOriginOffset;
    private byte[] _toOriginBuffer;
    private int _toClientLength;
    private int _toClientOffset;
    private bool _clientCloseAfter;
    private bool _clientRequestedClose;
    private bool _originCloseAfter;
    private bool _cleanClose;

    private bool _lingerArmed;
    private bool _requestPending;

    /// <summary>
    ///     True when this request's <c>Connection</c> header has to be removed before it reaches the origin, which is
    ///     what <see cref="H1FlatWireRelay.BaseRewrite" /> decides for the session path. Recorded per request because the
    ///     decision depends on the request's version and Connection value, not only on the lane: an HTTP/1.0
    ///     <c>Connection: keep-alive</c> request keeps that header, while <c>close</c> loses it.
    /// </summary>
    private bool _stripConnectionForOrigin;

    /// <summary>
    ///     True when the current request was a HEAD, whose response never carries a body regardless of the
    ///     Content-Length it advertises. Without this the relay would wait for a body the origin will not send.
    /// </summary>
    private bool _requestIsHead;

    /// <summary>True when the current request asked for a WebSocket upgrade, so a 101 switches to a raw tunnel.</summary>
    private bool _requestIsWebSocketUpgrade;

    /// <summary>True once the origin answered 101 to a WebSocket upgrade and the pair is relaying raw bytes.</summary>
    private bool _tunnel;

    private bool _tunnelClientEof;
    private bool _tunnelOriginEof;
    private bool _tunnelClientSocketEof;
    private bool _tunnelOriginSocketEof;
    private bool _tunnelClientWriteClosed;
    private bool _tunnelOriginWriteClosed;
    private bool _tunnelOriginShutdownPending;
    private bool _originCloseNotifySent;
    private bool _clientCloseNotifySent;
    private long _tunnelDrainDeadline;
    private int _tunnelDrainCounted;

    /// <summary>How long the surviving direction may run after its peer half-closed.</summary>
    private const int TunnelDrainTimeoutMilliseconds = 5000;

    private int _released;

    /// <summary>
    ///     True once this pair has contributed to <see cref="H1InlineCounters.InFlightExchanges" />, so the decrement
    ///     happens exactly once however the exchange ends â€” completed, failed, dropped, or swept by a shutdown.
    /// </summary>
    private int _inFlightCounted;

    // Readability stays registered on both descriptors for the life of the connection, so a keep-alive exchange issues
    // no registration change at all: the interest genuinely does not change between "request in flight" and "waiting
    // for one". A write interest is the only thing that toggles, and it toggles only on a real short write. The parked
    // flags exist for the one case permanent arming cannot cover â€” an event that arrives while the side cannot be
    // consumed, such as a pipelined request this relay deliberately does not serve â€” where the read interest is
    // disabled until the blocking state clears. That conversion is rare, so the amortised cost on a steady connection
    // is zero.
    private byte _clientInterest;

    private byte _originInterest;

    private bool _clientReadParked;

    // Request-body streaming state. A Content-Length body larger than the flat slab streams inline in chunks
    // through the same 64 KiB buffer and EPOLLOUT backpressure the response path uses, instead of handing the
    // connection to the session path.
    private bool _requestBodyStreaming;
    private long _requestBodyRemaining;
    private bool _requestHeadSent;
    private bool _requestBodyAborted;

    // Response framing progress.
    private H1InlineBodyMode _bodyMode;
    private long _bodyRemaining;
    private ChunkPhase _chunkPhase;
    private long _chunkRemaining;
    private bool _awaitingInterimHead;

    /// <summary>
    ///     Bytes at the front of <see cref="_originRead" /> that are an incomplete response head carried over from the
    ///     previous read. The origin can end a read in the middle of a head â€” typically the final head right after an
    ///     interim one â€” and discarding those bytes would leave the client waiting for a response that already arrived.
    /// </summary>
    private int _pendingOriginStart;

    // Request accounting for the metrics sink, mirroring what the asynchronous relay records per exchange.
    private long _exchangeStarted;
    private long _requestBytes;
    private long _responseBytes;
    private int _responseStatus;
    private bool _exchangeRecorded;
    private string? _requestMethod;
    private string? _requestTarget;
    private string _requestProtocol = "HTTP/1.1";
    private string? _clientIp;
    private bool _clientIpResolved;
    private string _exchangeError = nameof(Abstractions.Diagnostics.ForwarderError.None);

    // Origin-reuse recovery. The origin descriptor is dedicated to this pair, but the origin may still close it
    // between requests; a request already buffered here can then be replayed on a fresh dial, but only when repeating
    // it is safe and when no response byte has been forwarded yet.
    private bool _requestIdempotent;
    private bool _retriedOrigin;
    private bool _originResponseStarted;
    /// <summary>
    ///     Trailer section progress, tracking whether the current line is empty.
    ///     <c>0</c> at the start of a line, <c>1</c> mid-line with content, <c>2</c> after a CR that closed a
    ///     non-empty line, <c>3</c> after a CR at the start of a line. The section ends only on the LF that closes
    ///     an <em>empty</em> line, which is state <c>3</c>.
    /// </summary>
    private int TrailerIndex { get; set; }

    private const int TrailerComplete = 4;

    /// <summary>
    ///     Advances the trailer-section state machine one byte. Static and pure so a test can walk every state
    ///     transition directly: the arms that only appear when a trailer section carries real lines are hard to reach
    ///     through a socket, but they are the logic that decides whether a chunked body ever terminates.
    /// </summary>
    internal static int AdvanceTrailer(int state, byte b)
    {
        return state switch
        {
            // Start of a line: a CR may be opening the terminating empty line, anything else is trailer content.
            0 when b == (byte)'\r' => 3,
            0 => 1,
            // Mid-line: a CR may end this trailer line.
            1 when b == (byte)'\r' => 2,
            1 => 1,
            // A non-empty trailer line closed; the next byte begins a new line.
            2 when b == (byte)'\n' => 0,
            2 => 1,
            // An empty line closed: this LF terminates the trailer section.
            3 when b == (byte)'\n' => TrailerComplete,
            3 => 3,
            _ => 0,
        };
    }

    private enum ChunkPhase : byte
    {
        SizeLine = 0,
        SizeLineLf = 1,
        Data = 2,
        DataCr = 3,
        DataLf = 4,
        Trailer = 5,
        Done = 6,
        SizeLineExtension = 7,
    }

    internal H1InlineConnection(IH1InlineKernel kernel, ProxyServer server, H1InlineRelayTarget target, int client)
        : this(kernel, server, target, client, null)
    {
    }

    internal H1InlineConnection(IH1InlineKernel kernel, ProxyServer server, H1InlineRelayTarget target, int client,
        H1InlineTlsHandoff? handoff)
    {
        _clientRead = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        _originRead = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        _originWrite = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        _clientWrite = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        _kernel = kernel;
        _server = server;
        _target = target;
        _client = client;
        _origin = -1;
        _toOriginBuffer = _clientRead;
        _tlsPlainBuffer = _clientWrite;
        if (handoff is null)
        {
            return;
        }

        _tlsRead = handoff.Keys.Read;
        _tlsWrite = handoff.Keys.Write;
        _tlsProtocol = handoff.Protocol;
        _tlsCipherSuite = handoff.CipherSuite;
        _clientCipher = ArrayPool<byte>.Shared.Rent(TlsCipherBufferBytes);
        _clientCipherPooled = true;
        if (handoff.Ciphertext.Length > _clientCipher.Length)
        {
            ArrayPool<byte>.Shared.Return(_clientCipher);
            _clientCipher = new byte[handoff.Ciphertext.Length];
            _clientCipherPooled = false;
        }

        _tlsCipherOut = ArrayPool<byte>.Shared.Rent(TlsCipherBufferBytes);
        if (handoff.Ciphertext.Length > 0)
        {
            handoff.Ciphertext.CopyTo(_clientCipher, 0);
            _cipherLength = handoff.Ciphertext.Length;
        }

        if (handoff.Plaintext.Length > 0)
        {
            handoff.Plaintext.CopyTo(_clientRead, 0);
            _plainLength = handoff.Plaintext.Length;
        }
    }

    internal int Client => _client;

    internal int Origin => _origin;

    internal bool Register()
    {
        // Only the client is registered up front: the origin dial is deferred to the first request, so a connection
        // that turns out to need the session path costs no origin accept at all.
        if (!_kernel.RegisterRead(_client))
        {
            return false;
        }

        _clientInterest = ReadInterest;
        _originInterest = 0;
        if ((_cipherLength > 0 || _plainLength > 0) && !HasPendingSocketData())
        {
            // The handoff may carry bytes already read from the socket (io_uring read-ahead). The socket
            // is empty, so no readiness event will arrive for them; process them now. On the epoll path
            // the socket can still hold unread bytes; leave those to the level-triggered event so the
            // shard does not process a synthetic read while the descriptor stays readable.
            OnEvent(_client, H1InlineReady.Read);
        }

        return true;
    }

    /// <summary>
    ///     True when the client socket still has unread bytes. A non-blocking peek leaves them in place for the
    ///     level-triggered event that will deliver them.
    /// </summary>
    private bool HasPendingSocketData()
    {
        Span<byte> probe = stackalloc byte[1];
        return _kernel.Recv(_client, probe, _kernel.PeekFlags).Count > 0;
    }

    internal void Close()
    {
        RecordExchange();
        SettleInFlight();
        if (Interlocked.Exchange(ref _tunnelDrainCounted, 0) != 0)
        {
            H1InlineCounters.DecrementTunnelDrains();
        }

        var originTls = _originTlsRead is not null;
        ReleaseOriginTlsClient();
        _originHandshakePending = false;
        _clientReadParked = false;
        DisposeOriginTls();

        if (_client >= 0)
        {
            if (_tlsRead is not null && !_lingerArmed)
            {
                // The session path's TcpClientConnection.Dispose sets SO_LINGER(0) on the shared socket; clear it
                // before the last descriptor closes so the peer reads a FIN rather than a reset. A graceful close
                // that already armed the one-second linger deliberately keeps it for the final flush.
                ClearLinger(_client);
            }

            _kernel.Close(_client);
            _client = -1;
        }

        if (_origin >= 0)
        {
            if (TryReturnOrigin(originTls))
            {
                _target.ReturnOrigin(_origin);
                _origin = -1;
            }
            else
            {
                if (originTls)
                {
                    // The origin-TLS dial shares the session path's socket disposal, which sets SO_LINGER(0); clear it
                    // before the last descriptor closes so the origin reads a FIN rather than a reset.
                    ClearLinger(_origin);
                }

                _kernel.Close(_origin);
                _origin = -1;
            }
        }

        if (Interlocked.Exchange(ref _tlsDisposed, 1) == 0 && !_tlsKeysTransferred)
        {
            _tlsRead?.Dispose();
            _tlsWrite?.Dispose();
        }

        ReleaseBuffers();

        // Admission is released exactly once: a connection can be closed by its own path and again by the shard's
        // shutdown sweep, and a second release would decrement the server counters twice.
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _server.ReleaseInlineClient(_target.EndPoint);
        }
    }

    private void ReleaseBuffers()
    {
        if (Interlocked.Exchange(ref _buffersReleased, 1) != 0)
        {
            return;
        }

        ArrayPool<byte>.Shared.Return(_clientRead);
        ArrayPool<byte>.Shared.Return(_originRead);
        ArrayPool<byte>.Shared.Return(_originWrite);
        ArrayPool<byte>.Shared.Return(_clientWrite);
        if (_clientCipher is not null && _clientCipherPooled)
        {
            ArrayPool<byte>.Shared.Return(_clientCipher);
        }

        if (_tlsCipherOut is not null)
        {
            ArrayPool<byte>.Shared.Return(_tlsCipherOut);
        }
    }
    private static void ClearLinger(int descriptor)
    {
        Span<int> option = stackalloc int[2];
        option[0] = 0;
        option[1] = 0;
        if (OperatingSystem.IsMacOS())
        {
            MacKqueueInterop.SetSockOpt(descriptor, MacKqueueInterop.SolSocket, MacKqueueInterop.SoLinger,
                ref option[0], sizeof(int) * 2);
        }
        else
        {
            H1InlineNative.SetSockOpt(descriptor, H1InlineNative.SolSocket, H1InlineNative.SoLinger,
                ref option[0], sizeof(int) * 2);
        }
    }

    /// <summary>
    ///     Closes this pair the way a drain or a shutdown must: whatever the client already sent is read first, so the
    ///     close cannot abort the socket into a reset, then the write side is half-closed so the peer reads an empty
    ///     response and an orderly FIN. A pair whose response is still outstanding keeps the bytes it already queued for
    ///     the client before the FIN.
    /// </summary>
    /// <remarks>
    ///     Bounded on purpose: a client that keeps streaming cannot hold a shutdown open. The window is the same one
    ///     <see cref="H1InlineDrain" /> uses for a queued accept, so both refusal paths behave alike.
    /// </remarks>
    internal void ShutdownGracefully()
    {
        if (_client >= 0)
        {
            try
            {
                // Flush anything already queued for the client first: those bytes are part of a response the drain
                // promised to let finish, and a FIN in front of them would truncate it.
                if (HasPendingClientWrite)
                {
                    FlushToClient();
                }

                var deadline = Environment.TickCount64 + (long)H1InlineDrain.QuietWindow.TotalMilliseconds;
                while (Environment.TickCount64 < deadline)
                {
                    var result = _kernel.Recv(_client, _clientRead.AsSpan(0, ReadBufferBytes), _kernel.RecvFlags);
                    if (result.Count > 0)
                    {
                        continue;
                    }

                    if (result.Count == 0)
                    {
                        // A clean EOF: there is nothing a reset could lose.
                        break;
                    }

                    Thread.Sleep(1);
                }

                _kernel.ShutdownWrite(_client);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // The peer is already gone; the close below is still the right end state.
            }
        }

        Drop();
    }

    internal void OnEvent(int descriptor, H1InlineReady ready)
    {
        if (_originTlsClient is not null && descriptor == _origin)
        {
            OnOriginTlsHandshakeEvent(ready);
            return;
        }

        if ((ready & H1InlineReady.Closed) != 0 && (ready & H1InlineReady.Read) == 0)
        {
            Drop();
            return;
        }

        if (_tunnel)
        {
            if (descriptor == _origin)
            {
                OnTunnelOriginEvent(ready);
            }
            else
            {
                OnTunnelClientEvent(ready);
            }

            return;
        }

        if (descriptor == _origin)
        {
            OnOriginEvent(ready);
            return;
        }

        OnClientEvent(ready);
    }

    private void OnOriginEvent(H1InlineReady ready)
    {
        if ((ready & H1InlineReady.Write) != 0 && HasPendingOriginWrite)
        {
            // A one-shot writable signal is spent the moment it fires, whatever the flush manages to move, so the
            // stored interest drops that bit and the recompute below re-arms only if the write is still blocked.
            if (_kernel.WriteInterestIsOneShot)
            {
                _originInterest &= unchecked((byte)~WriteInterest);
            }

            FlushToOrigin();
            FinishRequestBodyIfDrained();
        }

        // The origin is read once the request has left, and also while a request body is still streaming: an origin
        // may answer early (a 413, or a 100 Continue followed by a final head), and gating the read on the request
        // having fully left would deadlock a client that is waiting for that answer.
        if (_origin >= 0 && (ready & H1InlineReady.Read) != 0 && (!HasPendingOriginWrite || _requestBodyStreaming))
        {
            if (_requestPending || _requestBodyStreaming)
            {
                ReadOrigin();
                DrainBufferedPlaintext();
            }
            else
            {
                // No request is outstanding, so the origin is idle-closing its end. That is normal for a dedicated
                // descriptor and must not take the client down with it: close just this descriptor and dial a
                // fresh one on the next request, which is what a pooled origin connection would do.
                CloseOriginForRedial();
            }
        }

        if (_origin >= 0)
        {
            UpdateInterest();
        }
    }

    private void OnClientEvent(H1InlineReady ready)
    {
        if ((ready & H1InlineReady.Write) != 0 && HasPendingClientWrite)
        {
            // A one-shot writable signal is spent the moment it fires, so the stored interest drops it here and the
            // recompute at the end of this method re-arms only if the client is still blocked.
            if (_kernel.WriteInterestIsOneShot)
            {
                _clientInterest &= unchecked((byte)~WriteInterest);
            }

            FlushToClient();
            if (_client >= 0 && !HasPendingClientWrite && _clientCloseAfter && !_requestPending)
            {
                // A staged remainder drains once per short write, so this site runs several times in the middle of a
                // large body. Only the drain that follows the response's completion ends the connection: closing on
                // any earlier one truncates the body at whichever chunk the client's buffer first filled, which is
                // exactly what a slow client produces. The completion itself clears <see cref="_requestPending" />,
                // so it is the "whole body is queued" signal this site needs.
                CloseAfterDelivery();
                return;
            }
        }

        if (_client >= 0 && (ready & H1InlineReady.Read) != 0 && !HasPendingClientWrite)
        {
            if (_requestBodyStreaming)
            {
                // A request body is still arriving; pump the next chunk to the origin. The read is not parked while
                // streaming, because the body is exactly what the client is expected to send.
                PumpRequestBody();
            }
            else if (_requestPending)
            {
                // The response is still outstanding, so a readable client is either a pipelined request or a
                // half-close. Parking the read side is what stops a level-triggered backend re-reporting it on every
                // wait; CompleteResponse re-arms it, and a half-close then surfaces as a zero-byte read that drops the
                // pair.
                _clientReadParked = true;
            }
            else
            {
                ReadClient();
            }
        }

        DrainBufferedPlaintext();

        if (_client >= 0)
        {
            UpdateInterest();
        }
    }

    /// <summary>
    ///     Processes a pipelined TLS request that was already decrypted into the plaintext buffer while the previous
    ///     response was outstanding. The client socket is empty, so no readiness event will arrive for it; the buffered
    ///     bytes must be consumed directly once the exchange is over and nothing is still queued to the client.
    /// </summary>
    private void DrainBufferedPlaintext()
    {
        if (_tlsRead is not null && _client >= 0 && !_requestPending && !_requestBodyStreaming
            && !HasPendingClientWrite && (_plainLength > 0 || _cipherLength > _cipherOffset))
        {
            ReadClient();
        }
    }

    // ---- WebSocket tunnel --------------------------------------------------

    private bool HasPendingOriginWrite =>
        _toOriginLength > _toOriginOffset || _originTlsPendingCipherLength > _originTlsPendingCipherOffset;

    /// <summary>
    ///     Switches the pair to a raw byte tunnel after the origin answered 101 to a WebSocket upgrade. The 101 head
    ///     and any bytes the origin already sent past it go to the client verbatim; any client plaintext already
    ///     decrypted past the upgrade request goes to the origin. From here on the HTTP framing state machine is
    ///     bypassed and both directions are relayed as opaque bytes.
    /// </summary>
    private void BeginTunnel(int offset, int read, in H1FlatResponseHead head)
    {
        _tunnel = true;
        _responseStatus = head.StatusCode;
        _originResponseStarted = true;
        _requestPending = false;
        _bodyMode = H1InlineBodyMode.None;
        _awaitingInterimHead = false;
        _requestBodyStreaming = false;
        _requestBodyRemaining = 0;
        _requestBodyAborted = false;
        _requestHeadSent = false;

        // The 101 head and any tunnelled bytes that arrived with it leave in one write, verbatim.
        Send(_originRead, offset, read - offset);
        if (_client < 0)
        {
            return;
        }

        FlushTunnelClientPlaintext();
        UpdateTunnelInterest();
    }

    private void OnTunnelClientEvent(H1InlineReady ready)
    {
        if (TunnelDrainExpired())
        {
            return;
        }

        if ((ready & H1InlineReady.Write) != 0 && HasPendingClientWrite)
        {
            HandleTunnelClientWrite();
        }

        if (_client >= 0 && (ready & H1InlineReady.Read) != 0 && !_tunnelClientEof && !HasPendingOriginWrite)
        {
            TunnelReadClient();
        }

        if (_client >= 0)
        {
            TryFinishTunnel();
            UpdateTunnelInterest();
        }
    }

    private void HandleTunnelClientWrite()
    {
        if (_kernel.WriteInterestIsOneShot)
        {
            _clientInterest &= unchecked((byte)~WriteInterest);
        }

        FlushToClient();

        if (CanResumeClientTlsTunnelRead())
        {
            TunnelReadClient();
        }

        if (CanResumeOriginTlsTunnelRead())
        {
            TunnelReadOrigin();
        }
    }

    private bool CanResumeClientTlsTunnelRead() =>
        _client >= 0 && _tlsRead is not null && !HasPendingClientWrite && !HasPendingOriginWrite
        && (_cipherLength > _cipherOffset || _plainLength > 0 || _tunnelClientSocketEof);

    private bool CanResumeOriginTlsTunnelRead() =>
        _origin >= 0 && _originTlsRead is not null && !HasPendingClientWrite && !HasPendingOriginWrite
        && (_originCipherLength > _originCipherOffset || _originPlainLength > 0 || _tunnelOriginSocketEof);

    private void OnTunnelOriginEvent(H1InlineReady ready)
    {
        if (TunnelDrainExpired())
        {
            return;
        }

        if ((ready & H1InlineReady.Write) != 0 && HasPendingOriginWrite)
        {
            HandleTunnelOriginWrite();
        }

        if (_origin >= 0 && (ready & H1InlineReady.Read) != 0 && !_tunnelOriginEof && !HasPendingClientWrite)
        {
            TunnelReadOrigin();
        }

        if (_origin >= 0)
        {
            TryFinishTunnel();
            UpdateTunnelInterest();
        }
    }

    private void HandleTunnelOriginWrite()
    {
        if (_kernel.WriteInterestIsOneShot)
        {
            _originInterest &= unchecked((byte)~WriteInterest);
        }

        FlushToOrigin();
        if (_origin >= 0 && _tunnelOriginShutdownPending && !HasPendingOriginWrite)
        {
            FinishOriginWriteShutdown();
        }

        if (_origin >= 0 && !HasPendingOriginWrite)
        {
            FlushTunnelClientPlaintext();
            if (CanResumeClientTlsTunnelReadAfterOriginWrite())
            {
                TunnelReadClient();
            }

            if (CanResumeOriginTlsTunnelReadAfterOriginWrite())
            {
                TunnelReadOrigin();
            }
        }
    }

    private bool CanResumeClientTlsTunnelReadAfterOriginWrite() =>
        _tlsRead is not null && !HasPendingOriginWrite
        && (_cipherLength > _cipherOffset || _plainLength > 0 || _tunnelClientSocketEof);

    private bool CanResumeOriginTlsTunnelReadAfterOriginWrite() =>
        _originTlsRead is not null && !HasPendingOriginWrite && !HasPendingClientWrite
        && (_originCipherLength > _originCipherOffset || _originPlainLength > 0 || _tunnelOriginSocketEof);

    private bool TunnelDrainExpired()
    {
        if (_tunnelDrainDeadline != 0 && Environment.TickCount64 >= _tunnelDrainDeadline)
        {
            Drop();
            return true;
        }

        return false;
    }

    /// <summary>Called by the shard's periodic sweep while a tunnel is draining.</summary>
    internal void CheckTunnelDrainDeadline()
    {
        if (_tunnelDrainDeadline != 0 && Environment.TickCount64 >= _tunnelDrainDeadline)
        {
            Drop();
        }
    }

    private void UpdateTunnelInterest()
    {
        var clientWrite = HasPendingClientWrite;
        var clientRead = !_tunnelClientEof && !HasPendingOriginWrite && !_tunnelOriginWriteClosed;
        if (!ApplyInterest(_client, ref _clientInterest, clientRead, clientWrite))
        {
            return;
        }

        var originWrite = HasPendingOriginWrite;
        var originRead = !_tunnelOriginEof && !clientWrite;
        ApplyInterest(_origin, ref _originInterest, originRead, originWrite);
    }

    private void FlushTunnelClientPlaintext()
    {
        if (_plainLength <= 0 || HasPendingOriginWrite)
        {
            return;
        }

        _toOriginBuffer = _clientRead;
        _toOriginLength = _plainLength;
        _toOriginOffset = 0;
        _plainLength = 0;
        FlushToOrigin();
    }

    private void TunnelReadClient()
    {
        if (_tlsRead is not null)
        {
            TunnelReadClientTls();
            return;
        }

        var result = _kernel.Recv(_client, _clientRead.AsSpan(0, ReadBufferBytes), _kernel.RecvFlags);
        if (result.Count > 0)
        {
            _toOriginBuffer = _clientRead;
            _toOriginLength = (int)result.Count;
            _toOriginOffset = 0;
            FlushToOrigin();
            return;
        }

        if (result.Count == 0)
        {
            TunnelClientEof();
            return;
        }

        if (!H1InlineErrors.IsRetry(result.Error))
        {
            Drop();
        }
    }

    private void TunnelReadClientTls()
    {
        FlushTunnelClientPlaintext();

        if (!TunnelDecryptRecords())
        {
            return;
        }

        if (_tunnelClientSocketEof)
        {
            if (!HasPendingOriginWrite && _plainLength == 0 && _cipherLength == _cipherOffset)
            {
                TunnelClientEof();
            }

            return;
        }

        CompactCipher();
        if (_cipherLength >= _clientCipher!.Length)
        {
            // A record that cannot fit in the ciphertext buffer is malformed.
            Drop();
            return;
        }

        var result = _kernel.Recv(_client, _clientCipher.AsSpan(_cipherLength), _kernel.RecvFlags);
        if (result.Count > 0)
        {
            _cipherLength += (int)result.Count;
            TunnelDecryptRecords();
            return;
        }

        if (result.Count == 0)
        {
            _tunnelClientSocketEof = true;
            if (!TunnelDecryptRecords())
            {
                return;
            }

            if (!HasPendingOriginWrite && _plainLength == 0 && _cipherLength == _cipherOffset)
            {
                TunnelClientEof();
            }

            return;
        }

        if (!H1InlineErrors.IsRetry(result.Error))
        {
            Drop();
        }
    }

    /// <summary>
    ///     Decrypts buffered TLS records for the tunnel, streaming each application-data record straight to the
    ///     origin. Unlike the HTTP-phase decryptor this never hands off on a control record or a full plaintext
    ///     buffer: a long-lived tunnel can see KeyUpdate/NewSessionTicket, and a record is forwarded before the next
    ///     is decrypted so the plaintext buffer never accumulates.
    /// </summary>
    private enum TunnelRecordOutcome
    {
        Continue,
        StopSuccess,
        StopFailure,
    }

    private bool TunnelDecryptRecords()
    {
        while (_cipherLength - _cipherOffset >= TlsRecordProtector.HeaderLength)
        {
            if (HasPendingOriginWrite || HasPendingClientWrite)
            {
                return true;
            }

            var recordLength = (_clientCipher![_cipherOffset + 3] << 8) | _clientCipher[_cipherOffset + 4];
            if (recordLength > TlsRecordProtector.MaxCiphertext)
            {
                Drop();
                return false;
            }

            var total = TlsRecordProtector.HeaderLength + recordLength;
            if (_cipherLength - _cipherOffset < total)
            {
                break;
            }

            switch (ProcessNextClientRecord(total))
            {
                case TunnelRecordOutcome.Continue:
                    continue;
                case TunnelRecordOutcome.StopSuccess:
                    return true;
                default:
                    return false;
            }
        }

        return true;
    }

    private TunnelRecordOutcome ProcessNextClientRecord(int total)
    {
        var recordStart = _cipherOffset;
        var result = _tlsRead!.TryUnprotect(_clientCipher.AsSpan(recordStart, total));
        _cipherOffset += total;
        if (!result.Success)
        {
            Drop();
            return TunnelRecordOutcome.StopFailure;
        }

        if (result.ContentType == 23)
        {
            return ForwardTunnelClientRecord(result, recordStart);
        }

        return HandleTunnelControlRecord(result, recordStart)
            ? TunnelRecordOutcome.Continue
            : TunnelRecordOutcome.StopFailure;
    }

    private TunnelRecordOutcome ForwardTunnelClientRecord(in RecordResult result, int recordStart)
    {
        if (result.ContentLength <= 0)
        {
            return TunnelRecordOutcome.Continue;
        }

        _clientCipher.AsSpan(recordStart + result.ContentOffset, result.ContentLength)
            .CopyTo(_clientRead.AsSpan(0));
        _toOriginBuffer = _clientRead;
        _toOriginLength = result.ContentLength;
        _toOriginOffset = 0;
        FlushToOrigin();
        return HasPendingOriginWrite ? TunnelRecordOutcome.StopSuccess : TunnelRecordOutcome.Continue;
    }

    private bool HandleTunnelControlRecord(in RecordResult result, int recordStart)
    {
        if (result.ContentType == 20)
        {
            // TLS 1.3 middlebox-compatibility ChangeCipherSpec: no application meaning.
            return true;
        }

        if (result.ContentType == 21)
        {
            // The peer sent a TLS alert; the connection is ending.
            Drop();
            return false;
        }

        if (result.ContentType == 22 && result.ContentLength >= 1)
        {
            var content = _clientCipher.AsSpan(recordStart + result.ContentOffset, result.ContentLength);
            if (content[0] == 24)
            {
                return HandleClientKeyUpdate(content);
            }
        }

        // NewSessionTicket and other post-handshake messages carry no application data; ignore them.
        return true;
    }

    private bool HandleClientKeyUpdate(ReadOnlySpan<byte> content)
    {
        if (content.Length < 5)
        {
            Drop();
            return false;
        }

        // KeyUpdate: rotate the read key, and answer a request=1 with request=0 under the old write key
        // before rotating the write key (RFC 8446 section 4.6.3).
        if (!_tlsRead!.TryRotateKey())
        {
            Drop();
            return false;
        }

        if (content[4] != 1)
        {
            return true;
        }

        if (!SendClientKeyUpdateResponse())
        {
            return false;
        }

        if (!_tlsWrite!.TryRotateKey())
        {
            Drop();
            return false;
        }

        return true;
    }

    private bool SendClientKeyUpdateResponse()
    {
        Span<byte> message = stackalloc byte[5];
        message[0] = 24;
        message[1] = 0;
        message[2] = 0;
        message[3] = 1;
        message[4] = 0;
        var written = _tlsWrite!.Protect(22, message, _tlsCipherOut);
        var send = _kernel.Send(_client, _tlsCipherOut.AsSpan(0, written), _kernel.SendFlags);
        switch (ClassifySend(send.Count, written, send.Error))
        {
            case H1InlineIoOutcome.Complete:
                return true;
            case H1InlineIoOutcome.Partial:
                _tlsPendingCipherLength = written;
                _tlsPendingCipherOffset = (int)send.Count;
                return true;
            case H1InlineIoOutcome.Retry:
                _tlsPendingCipherLength = written;
                _tlsPendingCipherOffset = 0;
                return true;
            default:
                Drop();
                return false;
        }
    }

    private void TunnelReadOrigin()
    {
        if (_originTlsRead is not null)
        {
            TunnelReadOriginTls();
            return;
        }

        var result = _kernel.Recv(_origin, _originRead.AsSpan(0, ReadBufferBytes), _kernel.RecvFlags);
        if (result.Count > 0)
        {
            SendTunnel(_originRead, 0, (int)result.Count);
            return;
        }

        if (result.Count == 0)
        {
            TunnelOriginEof();
            return;
        }

        if (!H1InlineErrors.IsRetry(result.Error))
        {
            Drop();
        }
    }

    /// <summary>
    ///     Reads and decrypts the origin's TLS records for the tunnel, mirroring <see cref="TunnelReadClientTls" /> for
    ///     the origin direction. Application data is re-encrypted to the client (or sent verbatim on a cleartext client
    ///     leg); control records are handled by <see cref="HandleTunnelOriginControlRecord" />.
    /// </summary>
    private void TunnelReadOriginTls()
    {
        FlushTunnelOriginPlaintext();

        if (!TunnelDecryptOriginRecords())
        {
            return;
        }

        if (_tunnelOriginSocketEof)
        {
            if (!HasPendingClientWrite && _originPlainLength == 0 && _originCipherLength == _originCipherOffset)
            {
                TunnelOriginEof();
            }

            return;
        }

        CompactOriginCipher();
        if (_originCipherLength >= _originCipher!.Length)
        {
            // A record that cannot fit in the ciphertext buffer is malformed.
            Drop();
            return;
        }

        var result = _kernel.Recv(_origin, _originCipher.AsSpan(_originCipherLength), _kernel.RecvFlags);
        if (result.Count > 0)
        {
            _originCipherLength += (int)result.Count;
            TunnelDecryptOriginRecords();
            return;
        }

        if (result.Count == 0)
        {
            _tunnelOriginSocketEof = true;
            if (!TunnelDecryptOriginRecords())
            {
                return;
            }

            if (!HasPendingClientWrite && _originPlainLength == 0 && _originCipherLength == _originCipherOffset)
            {
                TunnelOriginEof();
            }

            return;
        }

        if (!H1InlineErrors.IsRetry(result.Error))
        {
            Drop();
        }
    }

    /// <summary>
    ///     Decrypts buffered origin TLS records for the tunnel, streaming each application-data record straight to the
    ///     client. Mirrors <see cref="TunnelDecryptRecords" /> for the origin direction.
    /// </summary>
    private bool TunnelDecryptOriginRecords()
    {
        while (_originCipherLength - _originCipherOffset >= TlsRecordProtector.HeaderLength)
        {
            if (HasPendingClientWrite || HasPendingOriginWrite)
            {
                return true;
            }

            var recordLength = (_originCipher![_originCipherOffset + 3] << 8) | _originCipher[_originCipherOffset + 4];
            if (recordLength > TlsRecordProtector.MaxCiphertext)
            {
                Drop();
                return false;
            }

            var total = TlsRecordProtector.HeaderLength + recordLength;
            if (_originCipherLength - _originCipherOffset < total)
            {
                break;
            }

            switch (ProcessNextOriginRecord(total))
            {
                case TunnelRecordOutcome.Continue:
                    continue;
                case TunnelRecordOutcome.StopSuccess:
                    return true;
                default:
                    return false;
            }
        }

        return true;
    }

    private TunnelRecordOutcome ProcessNextOriginRecord(int total)
    {
        var recordStart = _originCipherOffset;
        var result = _originTlsRead!.TryUnprotect(_originCipher.AsSpan(recordStart, total));
        _originCipherOffset += total;
        if (!result.Success)
        {
            Drop();
            return TunnelRecordOutcome.StopFailure;
        }

        if (result.ContentType == 23)
        {
            return ForwardTunnelOriginRecord(result, recordStart);
        }

        return HandleTunnelOriginControlRecord(result, recordStart)
            ? TunnelRecordOutcome.Continue
            : TunnelRecordOutcome.StopFailure;
    }

    private TunnelRecordOutcome ForwardTunnelOriginRecord(in RecordResult result, int recordStart)
    {
        if (result.ContentLength <= 0)
        {
            return TunnelRecordOutcome.Continue;
        }

        _originCipher.AsSpan(recordStart + result.ContentOffset, result.ContentLength)
            .CopyTo(_originRead.AsSpan(0));
        SendTunnel(_originRead, 0, result.ContentLength);
        return HasPendingClientWrite ? TunnelRecordOutcome.StopSuccess : TunnelRecordOutcome.Continue;
    }

    private bool HandleTunnelOriginControlRecord(in RecordResult result, int recordStart)
    {
        if (result.ContentType == 20)
        {
            // TLS 1.3 middlebox-compatibility ChangeCipherSpec: no application meaning.
            return true;
        }

        if (result.ContentType == 21)
        {
            // The origin sent a TLS alert; the connection is ending.
            Drop();
            return false;
        }

        if (result.ContentType == 22 && result.ContentLength >= 1)
        {
            var content = _originCipher.AsSpan(recordStart + result.ContentOffset, result.ContentLength);
            if (content[0] == 24)
            {
                return HandleOriginKeyUpdate(content);
            }
        }

        // NewSessionTicket and other post-handshake messages carry no application data; ignore them.
        return true;
    }

    private bool HandleOriginKeyUpdate(ReadOnlySpan<byte> content)
    {
        if (content.Length < 5)
        {
            Drop();
            return false;
        }

        // KeyUpdate: rotate the read key, and answer a request=1 with request=0 under the old write key
        // before rotating the write key (RFC 8446 section 4.6.3).
        if (!_originTlsRead!.TryRotateKey())
        {
            Drop();
            return false;
        }

        if (content[4] != 1)
        {
            return true;
        }

        if (!SendOriginKeyUpdateResponse())
        {
            return false;
        }

        if (!_originTlsWrite!.TryRotateKey())
        {
            Drop();
            return false;
        }

        return true;
    }

    private bool SendOriginKeyUpdateResponse()
    {
        Span<byte> message = stackalloc byte[5];
        message[0] = 24;
        message[1] = 0;
        message[2] = 0;
        message[3] = 1;
        message[4] = 0;
        var written = _originTlsWrite!.Protect(22, message, _originCipherOut);
        var send = _kernel.Send(_origin, _originCipherOut.AsSpan(0, written), _kernel.SendFlags);
        switch (ClassifySend(send.Count, written, send.Error))
        {
            case H1InlineIoOutcome.Complete:
                return true;
            case H1InlineIoOutcome.Partial:
                _originTlsPendingCipherLength = written;
                _originTlsPendingCipherOffset = (int)send.Count;
                return true;
            case H1InlineIoOutcome.Retry:
                _originTlsPendingCipherLength = written;
                _originTlsPendingCipherOffset = 0;
                return true;
            default:
                Drop();
                return false;
        }
    }

    /// <summary>
    ///     Flushes any origin plaintext already decrypted into <see cref="_originRead" /> to the client. In the tunnel
    ///     application data is streamed straight through, so this only covers a tail carried over from the HTTP phase.
    /// </summary>
    private void FlushTunnelOriginPlaintext()
    {
        if (_originPlainLength <= 0 || HasPendingClientWrite)
        {
            return;
        }

        var length = _originPlainLength;
        _originPlainLength = 0;
        SendTunnel(_originRead, 0, length);
    }

    /// <summary>
    ///     Sends tunnelled bytes to the client. Mirrors <see cref="Send" /> but drops on a conflict or fatal error
    ///     instead of answering with a 502 the origin never produced.
    /// </summary>
    private void SendTunnel(byte[] buffer, int offset, int count)
    {
        _responseBytes += count;

        if (_tlsWrite is not null)
        {
            _tlsPlainBuffer = buffer;
            _tlsPlainOffset = offset;
            _tlsPlainEnd = offset + count;
            FlushToClientTls();
            return;
        }

        var result = _kernel.Send(_client, buffer.AsSpan(offset, count), _kernel.SendFlags);
        var outcome = ClassifySend(result.Count, count, result.Error);
        if (outcome == H1InlineIoOutcome.Complete)
        {
            return;
        }

        if (outcome == H1InlineIoOutcome.Fatal)
        {
            Drop();
            return;
        }

        var sent = outcome == H1InlineIoOutcome.Retry ? 0 : (int)result.Count;
        var pending = count - sent;
        Buffer.BlockCopy(buffer, offset + sent, _clientWrite, 0, pending);
        _toClientLength = pending;
        _toClientOffset = 0;
    }

    private void TunnelClientEof()
    {
        if (_tunnelClientEof)
        {
            return;
        }

        _tunnelClientEof = true;
        if (_origin >= 0 && !_tunnelOriginWriteClosed)
        {
            FinishOriginWriteShutdown();
        }

        StartTunnelDrain();
        TryFinishTunnel();
    }

    private void TunnelOriginEof()
    {
        if (_tunnelOriginEof)
        {
            return;
        }

        _tunnelOriginEof = true;

        // Mirror the asynchronous tunnel: always deliver a FIN to the origin first, so its read side observes EOF
        // even when the client never closes. Then half-close the client's write side so it reads the end of the
        // origin's stream.
        if (_origin >= 0 && !_tunnelOriginWriteClosed)
        {
            FinishOriginWriteShutdown();
        }

        if (_client >= 0 && !_tunnelClientWriteClosed)
        {
            _tunnelClientWriteClosed = true;
            _kernel.ShutdownWrite(_client);
        }

        StartTunnelDrain();
        TryFinishTunnel();
    }

    /// <summary>
    ///     Finishes the origin write side. For a TLS origin this sends a <c>close_notify</c> alert and flushes it
    ///     before the transport half-close; if the alert cannot leave yet, the shutdown stays pending until the write
    ///     drains. A cleartext origin is half-closed directly.
    /// </summary>
    private void FinishOriginWriteShutdown()
    {
        if (_origin < 0 || _tunnelOriginWriteClosed)
        {
            return;
        }

        if (HasPendingOriginWrite)
        {
            _tunnelOriginShutdownPending = true;
            return;
        }

        if (_originTlsWrite is not null && !_originCloseNotifySent)
        {
            _originCloseNotifySent = true;
            Span<byte> alert = stackalloc byte[2];
            alert[0] = 1;
            alert[1] = 0;
            var written = _originTlsWrite.Protect(21, alert, _originCipherOut);
            _originTlsPendingCipherLength = written;
            _originTlsPendingCipherOffset = 0;
            FlushToOriginTls();
            if (HasPendingOriginWrite)
            {
                _tunnelOriginShutdownPending = true;
                return;
            }
        }

        _tunnelOriginShutdownPending = false;
        _tunnelOriginWriteClosed = true;
        if (_origin >= 0)
        {
            _kernel.ShutdownWrite(_origin);
        }
    }

    private void StartTunnelDrain()
    {
        if (_tunnelDrainDeadline != 0)
        {
            return;
        }

        _tunnelDrainDeadline = Environment.TickCount64 + TunnelDrainTimeoutMilliseconds;
        if (Interlocked.Exchange(ref _tunnelDrainCounted, 1) == 0)
        {
            H1InlineCounters.IncrementTunnelDrains();
        }
    }

    private void TryFinishTunnel()
    {
        if (_tunnelClientEof && _tunnelOriginEof && !HasPendingClientWrite && !HasPendingOriginWrite)
        {
            Drop();
        }
    }

    /// <summary>
    ///     Recomputes what both descriptors need and applies it only where it actually changed.
    /// </summary>
    /// <remarks>
    ///     A steady keep-alive exchange must not cost a registration call at all, so each side's need below is "what can
    ///     this side do right now" and comes out identical on every request of a healthy connection: the client is
    ///     always readable, and once the request has fully left, so is the origin. Only a genuinely rare transition
    ///     changes it â€” a write that hit <c>EAGAIN</c> and needs a writable signal, or a pipelined request this serial
    ///     relay parks.
    ///     <para>
    ///         A half-close needs no separate interest: it is reported by readability followed by a zero-byte read, and
    ///         a level-triggered half-close flag would re-fire on a descriptor intentionally not being read yet (a
    ///         response still outstanding), which is a spin loop rather than a signal.
    ///     </para>
    /// </remarks>
    private void UpdateInterest()
    {
        if (_client < 0)
        {
            return;
        }

        // The client is readable whenever nothing of a previous response is still queued. A parked read stays off
        // until the response completes, because re-arming it would only re-report the pipelined bytes. While response
        // bytes are still queued the read must stay off too: the relay cannot consume a request mid-response, so a
        // readable byte would re-fire on every wait. The flush recomputes this and re-arms the read. While a request
        // body is streaming, the client read is also off whenever the previous chunk is still queued to the origin:
        // the chunk lives in _clientRead, so reading the next one would overwrite bytes the origin has not taken yet.
        var clientWrite = HasPendingClientWrite;
        var clientRead = !clientWrite && !_clientReadParked && !(_requestBodyStreaming && HasPendingOriginWrite);
        if (!ApplyInterest(_client, ref _clientInterest, clientRead, clientWrite))
        {
            return;
        }

        // No origin descriptor means the origin idle-closed its end and a replacement is dialed on the next request;
        // there is nothing to arm until then.
        if (_origin < 0)
        {
            return;
        }

        if (_originTlsClient is not null)
        {
            UpdateOriginHandshakeInterest();
            return;
        }

        // The origin is read whenever nothing is still queued for the client. Reading a response while unsent client
        // bytes remain would need a second staging buffer and, without one, the relay would have to drop the pair on
        // the next send â€” which loses body bytes under sustained backpressure. Gating the read here is what makes a
        // slow client throttle the origin instead. The request write is deliberately not part of this gate: an origin
        // may answer before the request body finishes, and the relay must observe that early response.
        var originWrite = HasPendingOriginWrite;
        var originRead = !clientWrite && (!originWrite || _requestBodyStreaming);
        if (_originTlsClient is not null)
        {
            Diag($"UpdateInterest during handshake: applied={_originInterest} connectPending={_originConnectPending} pendingOut={_originTlsClient.HasPendingOutput} finalizing={_originHandshakeFinalizing} clientWrite={clientWrite} originWrite={originWrite} originRead={originRead}");
        }

        ApplyInterest(_origin, ref _originInterest, originRead, originWrite);
    }

    private static void Diag(string message)
    {
        try
        {
            System.IO.File.AppendAllText("/tmp/origin-tls-diag.txt", message + "\n");
        }
        catch
        {
        }
    }

    /// <summary>
    ///     Brings one side's interest to the state it needs, and reports whether the connection is still usable. The
    ///     stored byte is the interest the kernel currently has, so an unchanged need costs a comparison rather than a
    ///     syscall â€” which is what makes a steady keep-alive exchange registration-free.
    /// </summary>
    private bool ApplyInterest(int descriptor, ref byte applied, bool readEnabled, bool writeWanted)
    {
        var wanted = readEnabled ? ReadInterest : (byte)0;
        if (writeWanted)
        {
            wanted |= WriteInterest;
        }

        if (_originTlsClient is not null && descriptor == _origin)
        {
            Diag($"ApplyInterest origin applied={applied} wanted={wanted} readEnabled={readEnabled} writeWanted={writeWanted}");
        }

        if (wanted == applied)
        {
            return true;
        }

        if (!_kernel.ApplyInterest(descriptor, readEnabled, writeWanted))
        {
            Drop();
            return false;
        }

        applied = wanted;
        return true;
    }

    private void Drop()
    {
        _kernel.Detach(this, _client, _origin);
        Close();
    }

    /// <summary>
    ///     Ends a connection the client asked to close, once its whole response is queued.
    /// </summary>
    /// <remarks>
    ///     A bare <c>close</c> is not enough here. The response bytes are only in the socket's send queue, and
    ///     <c>_clientCloseAfter</c> means "queued", never "acknowledged". Closing while those bytes are unsent, with the
    ///     client's own final request still unread in the receive queue, is the condition the kernel answers with a
    ///     reset, and the peer reports it as a connection reset instead of reading a complete response. A linger with a
    ///     positive timeout followed by a write-side shutdown is what turns that into an orderly FIN.
    /// </remarks>
    private void CloseAfterDelivery()
    {
        if (_client >= 0)
        {
            if (_tlsWrite is not null && !_clientCloseNotifySent)
            {
                SendClientCloseNotify();
                if (_client < 0)
                {
                    return;
                }

                if (HasPendingClientWrite)
                {
                    UpdateInterest();
                    return;
                }
            }

            // The same one-second linger the drain's refusal uses: long enough for the last write to leave, short
            // enough that a peer which stopped reading cannot hold this shard's thread. Both calls report a failure
            // through their return value rather than by throwing, so a peer that already went away needs no guard here.
            _lingerArmed = true;
            _kernel.SetLinger(_client, 1);
            _kernel.ShutdownWrite(_client);
            // Drain any unread client bytes (a TLS close_notify or buffered request tail) so the final close
            // cannot turn the pending receive queue into a reset.
            for (int i = 0; i < 8; i++)
            {
                if (_kernel.Recv(_client, _clientRead.AsSpan(0, ReadBufferBytes), _kernel.RecvFlags).Count <= 0)
                {
                    break;
                }
            }
        }

        Drop();
    }

    /// <summary>
    ///     Seals this side's TLS <c>close_notify</c> and queues it on the client leg before the
    ///     write-side shutdown, so an orderly TLS end precedes the TCP FIN.
    /// </summary>
    private void SendClientCloseNotify()
    {
        if (_tlsWrite is null || _clientCloseNotifySent)
        {
            return;
        }

        _clientCloseNotifySent = true;
        Span<byte> alert = stackalloc byte[2];
        alert[0] = 1;
        alert[1] = 0;
        var written = _tlsWrite.Protect(21, alert, _tlsCipherOut);
        _tlsPendingCipherLength = written;
        _tlsPendingCipherOffset = 0;
        FlushToClientTls();
    }

    // ---- client -> origin -------------------------------------------------

    private void ReadClient()
    {
        // One request in flight per connection: a pipelined second request waits for this response.
        if (_requestPending || _originHandshakePending)
        {
            return;
        }

        if (_tlsRead is not null)
        {
            ReadClientTls();
            return;
        }

        var peeked = PeekClient();
        if (peeked <= 0)
        {
            return;
        }

        var head = H1FlatWireRelay.TryScanRequestHead(_clientRead.AsSpan(0, peeked));
        if (head.Kind == H1FlatHeadKind.Fallback)
        {
            HandOff(H1InlineHandoffReason.ProtocolError);
            return;
        }

        if (head.Kind == H1FlatHeadKind.NeedMore)
        {
            // A head still arriving is ordinary; the next edge peeks again. Only a head that fills the whole
            // buffer without a terminator can never fit here.
            if (peeked >= ReadBufferBytes)
            {
                HandOff(H1InlineHandoffReason.SplitHead);
            }

            return;
        }

        if (_target.Routes is { } routes && !routes.AllowsRequest(head, _clientRead.AsSpan(0, peeked)))
        {
            HandOff(H1InlineHandoffReason.NoInlineRoute);
            return;
        }

        if (!RequestIsRelayable(head, peeked))
        {
            return;
        }

        // The origin may have idle-closed its end after the previous exchange; dial a replacement before consuming the
        // request, so a dial failure can still hand the untouched client to the session path for its 502.
        if (_origin < 0)
        {
            var outcome = TryDialOriginNow(ResolveOriginTlsHost(head, peeked));
            if (outcome == OriginDialOutcome.Failed)
            {
                HandOff(H1InlineHandoffReason.OriginUnavailable);
                return;
            }

            if (outcome == OriginDialOutcome.Pending)
            {
                // The non-blocking origin TLS handshake is in flight on the shard thread. The request stays in
                // _clientRead and completion resumes this path once the detached origin state is installed.
                return;
            }
        }

        ConsumeClientRequest(head, peeked);
    }

    /// <summary>
    ///     Peeks the client's buffered bytes without consuming them. Returns the peeked count, or <c>0</c> when there
    ///     is nothing to do yet; a fatal error or a peer close drops the pair.
    /// </summary>
    private int PeekClient()
    {
        var peek = _kernel.Recv(_client, _clientRead.AsSpan(0, ReadBufferBytes), _kernel.PeekFlags);
        var peeked = (int)peek.Count;
        if (peeked > 0)
        {
            return peeked;
        }

        if (peeked < 0 && H1InlineErrors.IsRetry(peek.Error))
        {
            return 0;
        }

        Drop();
        return 0;
    }

    /// <summary>
    ///     Decides whether the peeked head is a request this relay can forward verbatim. Every refusal hands the
    ///     untouched client to the session path, which owns request streaming, upgrades, and any real rewrite.
    /// </summary>
    private bool RequestIsRelayable(in H1FlatRequestHead head, int peeked)
    {
        if (RejectUnsupportedRequestShape(head, peeked))
        {
            return false;
        }

        if (RejectRewriteRequired(head, out var stripsConnection))
        {
            return false;
        }

        // Remembered for the build below: the session path strips Connection only when BaseRewrite says so, which is a
        // per-request decision (an HTTP/1.0 keep-alive request keeps the header, a close request loses it).
        _stripConnectionForOrigin = stripsConnection;

        return !RejectOversizedRequest(head, peeked, stripsConnection);
    }

    private bool RejectUnsupportedRequestShape(in H1FlatRequestHead head, int peeked)
    {
        if (head.IsChunked)
        {
            HandOff(H1InlineHandoffReason.ChunkedRequest);
            return true;
        }

        // The asterisk form (`OPTIONS *`) names the server, not a resource, and the asynchronous relay hands it to the
        // session path. Relaying it verbatim would send a request line the origin's router cannot place.
        if (IsAsteriskTarget(head, peeked))
        {
            HandOff(H1InlineHandoffReason.RequiresRewrite);
            return true;
        }

        // A WebSocket upgrade is the one protocol switch this relay carries itself: the 101 and the raw frames are
        // relayed verbatim on the shard thread. Any other upgrade (h2c, an arbitrary protocol) still asks for a
        // connection shape the session path owns, so it goes there with nothing consumed.
        if (head.HasUpgrade && !head.IsWebSocketUpgrade)
        {
            HandOff(H1InlineHandoffReason.Upgrade);
            return true;
        }

        // Any other request on an origin-TLS lane is a simple HTTP/1 exchange over the encrypted origin fd: the origin
        // handshake ran non-blocking on the shard thread, the detached record keys encrypt the request and decrypt the
        // response on the shard, and a non-supported handshake result hands the untouched client to the session path.

        if (_server.InlineHeaderCountExceeded(head.HeaderCount))
        {
            HandOff(H1InlineHandoffReason.ProtocolError);
            return true;
        }

        return false;
    }

    private bool RejectRewriteRequired(in H1FlatRequestHead head, out bool stripsConnection)
    {
        // Exactly one rewrite implementation decides whether the head can leave verbatim. With no Connection
        // header on an HTTP/1.1 request this is all-false, which is the shape the reverse-proxy workloads send.
        var rewrite = H1FlatWireRelay.BaseRewrite(_server, head, H1FlatModeKind.Transparent);

        // The lane's one permitted edit is the removal of the client's Connection header, which is exactly what the
        // session path does for a cleartext forward listener. It is reproduced byte for byte in
        // BuildRequestForOrigin, so a keep-alive request whose Connection field the session path would delete stays
        // here instead of paying a session handoff for a single line. A Connection field that also names hop-by-hop
        // headers is a different edit â€” those headers have to disappear too â€” so that shape still hands off.
        stripsConnection = rewrite.StripConnection
                           && _target.Lane.StripsCloseConnection
                           && head.HopCount == 0;

        // A connection-close request stays on the inline path too: the pair owns one origin per request, so it closes
        // both legs once the response is delivered, and on a lane that does not reproduce the session path's removal
        // the Connection header is relayed verbatim so the origin closes its own side. Only a real hop-by-hop edit, a
        // version rewrite, or an injected keep-alive still needs the session path.
        var connectionEditRequiresSession = rewrite.StripConnection && !stripsConnection && !head.CloseAfter;
        if (connectionEditRequiresSession
            || (rewrite.StripHopByHop && head.HopCount > 0)
            || rewrite.ForceHttp11
            || rewrite.AddKeepAlive)
        {
            HandOff(H1InlineHandoffReason.RequiresRewrite);
            return true;
        }

        return false;
    }

    private bool RejectOversizedRequest(in H1FlatRequestHead head, int peeked, bool stripsConnection)
    {
        // A known length past 2 GiB cannot be addressed as one flat prefix; the session path owns it (mirrors
        // H1FlatWireRelay.Loop's guard). Without this the inline path casts ContentLength to int and overflows.
        if (head.ContentLength > int.MaxValue - head.HeadLength)
        {
            HandOff(H1InlineHandoffReason.BodyTooLarge);
            return true;
        }

        var stagedHost = EffectiveHostOverride(head);

        if (head.ContentLength > 0)
        {
            // A Content-Length body streams inline in chunks, so only the head has to fit the slab. The body is
            // consumed from the client as the origin accepts it, which is what lets an early response be observed
            // without deadlocking the client.
            if (head.HeadLength > ReadBufferBytes)
            {
                HandOff(H1InlineHandoffReason.SplitHead);
                return true;
            }

            // The staged head is the request minus its Connection line, plus the lane's Host value. A Host override
            // longer than the client's own value can grow the head past the staging buffer even when the raw head
            // fits, so the edited head length is what is bounded here.
            if (H1InlineOriginHead.Length(head, head.HeadLength, stagedHost, stripsConnection) > ReadBufferBytes)
            {
                HandOff(H1InlineHandoffReason.BodyTooLarge);
                return true;
            }

            return false;
        }

        var total = head.HeadLength + (head.ContentLength < 0 ? 0 : (int)head.ContentLength);
        if (total > peeked)
        {
            // A bodyless request whose head is complete always fits the peeked buffer; reaching here means the
            // scanner and the peek disagree, so hand the untouched client over rather than guess.
            HandOff(H1InlineHandoffReason.PartialBody);
            return true;
        }

        if (H1InlineOriginHead.Length(head, total, stagedHost, stripsConnection) > ReadBufferBytes)
        {
            HandOff(H1InlineHandoffReason.BodyTooLarge);
            return true;
        }

        return false;
    }

    /// <summary>
    ///     The lane's Host value when it actually differs from the client's, or an empty span when the request already
    ///     carries the target. The substitution is what makes the relayed head byte-identical to the session path's; a
    ///     request that already matches costs nothing.
    /// </summary>
    private ReadOnlySpan<byte> EffectiveHostOverride(in H1FlatRequestHead head)
    {
        if (_target.Lane.HostOverrideBytes is not { Length: > 0 } hostOverride || head.HostValueOffset < 0)
        {
            return default;
        }

        var actual = _clientRead.AsSpan(head.HostValueOffset, head.HostValueLength);
        return H1FlatWireRelay.HostBytesEqual(actual, hostOverride) ? default : hostOverride;
    }

    private bool IsAsteriskTarget(in H1FlatRequestHead head, int peeked) =>
        head.TargetLength == 1
        && head.TargetOffset >= 0
        && head.TargetOffset < peeked
        && _clientRead[head.TargetOffset] == (byte)'*';

    /// <summary>Consumes exactly one relayable request and starts the exchange it describes.</summary>
    private void ConsumeClientRequest(in H1FlatRequestHead head, int peeked)
    {
        CaptureAccessLogRequest(head);
        var total = head.HeadLength + (head.ContentLength < 0 ? 0 : (int)head.ContentLength);
        if (head.ContentLength > 0 && total > peeked)
        {
            // The body is larger than what is already buffered, so stream it inline instead of waiting for the whole
            // request or handing the connection to the session path.
            BeginStreamingExchange(head, peeked);
            return;
        }

        // Consume exactly the request now, so head and body leave in one send.
        var read = (int)_kernel.Recv(_client, _clientRead.AsSpan(0, total), _kernel.RecvFlags).Count;
        if (read != total)
        {
            // The peer changed state between peek and read. Nothing has been relayed, so return it untouched.
            HandOff(H1InlineHandoffReason.NotSimple);
            return;
        }

        BeginExchange(head, total);
    }

    /// <summary>
    ///     Starts an exchange whose Content-Length body is not fully buffered. The head and whatever body bytes are
    ///     already in the slab leave in one send; the rest streams in chunks as the origin accepts them.
    /// </summary>
    private void BeginStreamingExchange(in H1FlatRequestHead head, int peeked)
    {
        // A Host substitution can grow the head, so the initial body prefix is capped to what still fits the staging
        // buffer alongside the edited head. The rest of the body is pumped in chunks.
        var stagedHost = EffectiveHostOverride(head);
        var stripConnection = _stripConnectionForOrigin && head.ConnectionLineOffset >= 0;
        var editedHeadLength = H1InlineOriginHead.Length(head, head.HeadLength, stagedHost, stripConnection);
        var maxInitialBody = ReadBufferBytes - editedHeadLength;
        var initialBody = (int)Math.Min(Math.Min(peeked - head.HeadLength, head.ContentLength), maxInitialBody);
        var consume = head.HeadLength + initialBody;
        var read = (int)_kernel.Recv(_client, _clientRead.AsSpan(0, consume), _kernel.RecvFlags).Count;
        if (read != consume)
        {
            HandOff(H1InlineHandoffReason.NotSimple);
            return;
        }

        var buffer = BuildRequestForOrigin(head, consume, out var sendLength);
        _requestBodyRemaining = head.ContentLength - initialBody;
        _requestBodyStreaming = _requestBodyRemaining > 0;
        _requestBodyAborted = false;
        BeginExchange(head, head.HeadLength + (int)head.ContentLength, buffer, sendLength);
        _requestHeadSent = true;
    }

    /// <summary>
    ///     Pumps the next chunk of a streaming request body from the client to the origin. The chunk is read into
    ///     <see cref="_clientRead" /> and sent from there, so the read is gated on the previous chunk having drained
    ///     to the origin; a short origin write leaves <see cref="HasPendingOriginWrite" /> true and
    ///     <see cref="UpdateInterest" /> disables the client read until the origin is writable again.
    /// </summary>
    private void PumpRequestBody()
    {
        if (!_requestBodyStreaming || _requestBodyAborted || !_requestHeadSent
            || HasPendingOriginWrite || HasPendingClientWrite)
        {
            return;
        }

        if (_requestBodyRemaining <= 0)
        {
            _requestBodyStreaming = false;
            return;
        }

        if (_tlsRead is not null)
        {
            PumpRequestBodyTls();
            return;
        }

        var want = (int)Math.Min(ReadBufferBytes, _requestBodyRemaining);
        var result = _kernel.Recv(_client, _clientRead.AsSpan(0, want), _kernel.RecvFlags);
        if (result.Count > 0)
        {
            var count = (int)result.Count;
            _toOriginBuffer = _clientRead;
            _toOriginLength = count;
            _toOriginOffset = 0;
            _requestBodyRemaining -= count;
            FlushToOrigin();
            FinishRequestBodyIfDrained();
            return;
        }

        if (result.Count == 0)
        {
            // The client half-closed before sending the whole Content-Length body: the request is truncated.
            // If the origin already sent a final response (early response), do not emit a second one; just close
            // after the already-forwarded response. Otherwise answer with the same 502 the session path produces.
            if (_originResponseStarted)
            {
                _clientCloseAfter = true;
                if (!HasPendingClientWrite)
                {
                    CloseAfterDelivery();
                }
            }
            else
            {
                Fail();
            }
            return;
        }

        if (!H1InlineErrors.IsRetry(result.Error))
        {
            Drop();
        }
    }

    /// <summary>
    ///     Pumps a streaming request body on the TLS client leg. Ciphertext is read into the record buffer and
    ///     decrypted one record at a time; each record's plaintext is forwarded to the origin bounded by the bytes
    ///     still owed, so the plaintext buffer never accumulates a whole body.
    /// </summary>
    private void PumpRequestBodyTls()
    {
        if (_plainLength > 0)
        {
            // A capped initial prefix left some already-decrypted body bytes in the plaintext buffer; forward them
            // before decrypting more records.
            var take = (int)Math.Min(_plainLength, _requestBodyRemaining);
            if (take < _plainLength)
            {
                Buffer.BlockCopy(_clientRead, 0, _originWrite, 0, take);
                Buffer.BlockCopy(_clientRead, take, _clientRead, 0, _plainLength - take);
                _toOriginBuffer = _originWrite;
            }
            else
            {
                _toOriginBuffer = _clientRead;
            }

            _toOriginLength = take;
            _toOriginOffset = 0;
            _requestBodyRemaining -= take;
            _plainLength -= take;
            FlushToOrigin();
            FinishRequestBodyIfDrained();
            if (HasPendingOriginWrite || _plainLength > 0)
            {
                return;
            }
        }

        if (!DecryptStreamingRecords())
        {
            return;
        }

        if (!_requestBodyStreaming || _requestBodyRemaining <= 0
            || HasPendingOriginWrite || HasPendingClientWrite)
        {
            return;
        }

        CompactCipher();
        if (_cipherLength >= _clientCipher!.Length)
        {
            // A record that cannot fit in the ciphertext buffer is malformed.
            Drop();
            return;
        }

        var result = _kernel.Recv(_client, _clientCipher.AsSpan(_cipherLength), _kernel.RecvFlags);
        if (result.Count > 0)
        {
            _cipherLength += (int)result.Count;
            DecryptStreamingRecords();
            return;
        }

        if (result.Count == 0)
        {
            // The client half-closed before sending the whole Content-Length body: the request is truncated.
            // If the origin already sent a final response (early response), do not emit a second one; just close
            // after the already-forwarded response. Otherwise answer with the same 502 the session path produces.
            if (_originResponseStarted)
            {
                _clientCloseAfter = true;
                if (!HasPendingClientWrite)
                {
                    CloseAfterDelivery();
                }
            }
            else
            {
                Fail();
            }
            return;
        }

        if (!H1InlineErrors.IsRetry(result.Error))
        {
            Drop();
        }
    }

    /// <summary>
    ///     Decrypts buffered TLS records for a streaming request body, coalescing the plaintext of consecutive
    ///     application-data records into <see cref="_clientRead" /> before forwarding it to the origin in one send.
    ///     Returns <see langword="false" /> when the pair was closed.
    /// </summary>
    private bool DecryptStreamingRecords()
    {
        var tlsRead = _tlsRead!;
        var clientCipher = _clientCipher!;
        var plainLength = 0;
        while (_cipherLength - _cipherOffset >= TlsRecordProtector.HeaderLength)
        {
            if (HasPendingOriginWrite || HasPendingClientWrite)
            {
                break;
            }

            var recordLength = (clientCipher[_cipherOffset + 3] << 8) | clientCipher[_cipherOffset + 4];
            if (recordLength > TlsRecordProtector.MaxCiphertext)
            {
                Drop();
                return false;
            }

            var total = TlsRecordProtector.HeaderLength + recordLength;
            if (_cipherLength - _cipherOffset < total)
            {
                break;
            }

            // Flush the accumulated plaintext before decrypting a record that would not fit in _clientRead. The
            // plaintext is at most the ciphertext length minus the record overhead, so this bound is safe.
            var maxPlaintext = Math.Max(0, recordLength - TlsRecordOverhead(tlsRead));
            if (plainLength > 0 && plainLength + maxPlaintext > ReadBufferBytes)
            {
                if (!FlushStreamingPlaintext(plainLength))
                {
                    return false;
                }

                plainLength = 0;
                if (HasPendingOriginWrite || HasPendingClientWrite)
                {
                    break;
                }
            }

            var recordStart = _cipherOffset;
            var result = tlsRead.TryUnprotect(clientCipher.AsSpan(recordStart, total));
            _cipherOffset += total;
            if (!result.Success)
            {
                Drop();
                return false;
            }

            if (result.ContentType != 23)
            {
                // A post-handshake control record mid-body cannot be handed off (request bytes are already at the
                // origin), so the pair is closed rather than mis-decrypted.
                Drop();
                return false;
            }

            if (result.ContentLength <= 0)
            {
                continue;
            }

            var take = (int)Math.Min(result.ContentLength, _requestBodyRemaining);
            if (take <= 0)
            {
                continue;
            }

            clientCipher.AsSpan(recordStart + result.ContentOffset, take)
                .CopyTo(_clientRead.AsSpan(plainLength));
            plainLength += take;
            _requestBodyRemaining -= take;
            if (result.ContentLength > take)
            {
                // The record carried bytes past Content-Length (a pipelined request or a protocol violation). The
                // connection cannot be reused safely, so close it after the response.
                _requestBodyAborted = true;
            }

            if (_requestBodyRemaining == 0)
            {
                // The body is complete. Any remaining ciphertext belongs to the next request, so leave it buffered
                // for the normal head path rather than decrypting and discarding it here.
                break;
            }
        }

        if (plainLength > 0 && !FlushStreamingPlaintext(plainLength))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    ///     The largest per-record framing overhead for the negotiated suite: the plaintext of a record is at most
    ///     <c>recordLength - overhead</c> bytes.
    /// </summary>
    private static int TlsRecordOverhead(TlsRecordProtector protector) =>
        protector.IsTls12
            ? (protector.Suite == TlsAeadSuite.ChaCha20Poly1305
                ? TlsRecordProtector.TagLength
                : TlsRecordProtector.Tls12ExplicitNonceLength + TlsRecordProtector.TagLength)
            : TlsRecordProtector.TagLength + 1;

    /// <summary>
    ///     Forwards coalesced streaming request-body plaintext from <see cref="_clientRead" /> to the origin. Returns
    ///     <see langword="false" /> when the pair was dropped.
    /// </summary>
    private bool FlushStreamingPlaintext(int length)
    {
        _toOriginBuffer = _clientRead;
        _toOriginLength = length;
        _toOriginOffset = 0;
        FlushToOrigin();
        FinishRequestBodyIfDrained();
        return _client >= 0;
    }

    /// <summary>Clears the streaming state once the whole body has been read and the last chunk has left.</summary>
    private void FinishRequestBodyIfDrained()
    {
        if (_requestBodyStreaming && _requestBodyRemaining == 0 && !HasPendingOriginWrite)
        {
            _requestBodyStreaming = false;
            if (_requestBodyAborted && !_requestPending)
            {
                // The response already completed while the body was still streaming; the connection cannot be
                // reused, so close it now that the last chunk has left.
                _clientCloseAfter = true;
                if (!HasPendingClientWrite)
                {
                    CloseAfterDelivery();
                }
            }
        }
    }

    /// <summary>Drops any request bytes still queued to the origin.</summary>
    private void DiscardPendingOriginWrite()
    {
        _toOriginOffset = _toOriginLength;
        _originTlsPendingCipherOffset = _originTlsPendingCipherLength;
    }

    private void BeginExchange(in H1FlatRequestHead head, int total)
    {
        var buffer = BuildRequestForOrigin(head, total, out var sendLength);
        BeginExchange(head, total, buffer, sendLength);
    }

    private void BeginExchange(in H1FlatRequestHead head, int total, byte[] toOriginBuffer, int sendLength)
    {
        // The listener's lane substitutes the Host value the session path would send. Applying it here is what makes
        // the verbatim relay byte-identical to that path; a request already carrying the target Host costs nothing.
        _clientCloseAfter = head.CloseAfter;
        _clientRequestedClose = head.CloseAfter;
        _originCloseAfter = false;
        _cleanClose = false;
        _requestPending = true;
        _requestIsHead = head.IsHead;
        _requestIsWebSocketUpgrade = head.IsWebSocketUpgrade;
        _requestIdempotent = head.IsIdempotent;
        _retriedOrigin = false;
        _originResponseStarted = false;
        _pendingOriginStart = 0;
        _tunnel = false;
        _tunnelClientEof = false;
        _tunnelOriginEof = false;
        _tunnelClientSocketEof = false;
        _tunnelOriginSocketEof = false;
        _tunnelClientWriteClosed = false;
        _tunnelOriginWriteClosed = false;
        _tunnelOriginShutdownPending = false;
        _originCloseNotifySent = false;
        _clientCloseNotifySent = false;
        _tunnelDrainDeadline = 0;
        _requestHeadSent = false;

        // Always stamped: the exchange counter is observable state an operator and the tests both read, so it must
        // not depend on whether a metrics sink happens to be attached.
        _exchangeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        _requestBytes = total;
        _responseBytes = 0;
        _responseStatus = 0;
        _exchangeRecorded = false;
        _exchangeError = nameof(Abstractions.Diagnostics.ForwarderError.None);
        MarkInFlight();
        _toOriginBuffer = toOriginBuffer;
        _toOriginLength = sendLength;
        _toOriginOffset = 0;
        FlushToOrigin();
        UpdateInterest();
    }

    /// <summary>
    ///     Returns the buffer holding the request bytes for the origin, appending the listener's Host substitution
    ///     when the request needs one, and reports how many of those bytes to send.
    /// </summary>
    /// <remarks>
    ///     A request whose Host already matches goes out straight from the read buffer. So does an equal-length
    ///     substitution, because rewriting the value in place preserves the head length, every later offset, and the
    ///     single-send shape. Only a length change needs the staging buffer, and it is still one copy, not a head
    ///     reassembly.
    /// </remarks>
    /// <summary>
    ///     True when the origin descriptor can be handed back to the shared pool: cleartext, no pending framing on either
    ///     side, an origin response that stays keep-alive, and an exchange that completed cleanly. The client's own
    ///     <c>Connection: close</c> is deliberately not part of this decision.
    /// </summary>
    private bool TryReturnOrigin(bool originTls)
    {
        // The close path disposes the origin TLS keys before asking for the return, so the captured flag is the
        // durable indicator that this descriptor belongs to a TLS origin and can never be pooled.
        if (_origin < 0 || originTls || _tunnel)
        {
            return false;
        }

        if (!_cleanClose || _originCloseAfter || _requestPending || _requestBodyStreaming || _requestBodyAborted)
        {
            return false;
        }

        if (_bodyMode != H1InlineBodyMode.None || _pendingOriginStart != 0)
        {
            return false;
        }

        return _toOriginLength == _toOriginOffset && _originPlainLength == 0
            && _originCipherLength == _originCipherOffset;
    }

    /// <summary>
    ///     Releases the origin descriptor after the origin closed it while idle, leaving the client side untouched.
    ///     The next request dials a replacement, so a keep-alive client survives an origin idle timeout exactly as it
    ///     would through a pooled origin connection.
    /// </summary>
    private void CloseOriginForRedial()
    {
        if (_origin < 0)
        {
            return;
        }

        var originTls = _originTlsRead is not null;
        DisposeOriginTls();
        var stale = _origin;
        _origin = -1;
        _originInterest = 0;
        _kernel.Detach(this, client: -1, origin: stale);

        // The replacement dial gets a fresh number, and a filter the kernel still holds for the stale one would be
        // reported to this shard after that number is reused. Releasing explicitly is what keeps the redial clean.
        _kernel.Release(stale);
        if (originTls)
        {
            ClearLinger(stale);
        }

        _kernel.Close(stale);
    }

    private byte[] BuildRequestForOrigin(in H1FlatRequestHead head, int length, out int sendLength, bool stage = false)
    {
        sendLength = length;
        var hostOverride = EffectiveHostOverride(head);

        // The client's Connection header is removed exactly as the session path removes it for a cleartext forward
        // listener. Without this an HTTP/1.0 close request could only be served by handing the connection off, which
        // is the one shape the churn workload sends on every request.
        var stripConnection = _stripConnectionForOrigin && head.ConnectionLineOffset >= 0;
        if (hostOverride.IsEmpty && !stripConnection)
        {
            if (!stage)
            {
                return _clientRead;
            }

            // A pipelined request is about to overwrite _clientRead, so the verbatim request is staged out of it.
            Buffer.BlockCopy(_clientRead, 0, _originWrite, 0, length);
            return _originWrite;
        }

        // An equal-length Host substitution with nothing to remove is applied in place: that preserves the head
        // length, every later offset, and the single-send shape.
        if (!hostOverride.IsEmpty && !stripConnection && head.HostValueLength == hostOverride.Length)
        {
            if (!stage)
            {
                hostOverride.CopyTo(_clientRead.AsSpan(head.HostValueOffset, hostOverride.Length));
                return _clientRead;
            }

            Buffer.BlockCopy(_clientRead, 0, _originWrite, 0, length);
            hostOverride.CopyTo(_originWrite.AsSpan(head.HostValueOffset, hostOverride.Length));
            return _originWrite;
        }

        var message = _clientRead.AsSpan(0, length);
        sendLength = H1InlineOriginHead.Length(head, length, hostOverride, stripConnection);
        H1InlineOriginHead.Write(_originWrite.AsSpan(0, sendLength), message, head, hostOverride, stripConnection);
        return _originWrite;
    }

    // ---- origin -> client -------------------------------------------------

    private void ReadOrigin()
    {
        if (_originTlsRead is not null)
        {
            ReadOriginTls();
            return;
        }

        // Start the read after any head fragment carried over from the previous read, so that fragment is not
        // overwritten and can be completed rather than lost.
        var carry = _pendingOriginStart;
        var result = _kernel.Recv(_origin, _originRead.AsSpan(carry, ReadBufferBytes - carry), _kernel.RecvFlags);
        var received = (int)result.Count;

        if (received == 0)
        {
            HandleOriginClose();
            return;
        }

        if (received < 0)
        {
            if (!H1InlineErrors.IsRetry(result.Error))
            {
                Drop();
            }

            return;
        }

        var read = carry + received;
        _pendingOriginStart = 0;

        // The origin may answer an interim head and the final head in one read (a `100 Continue` written immediately
        // before the response is the common case). Processing the buffer as a stream, rather than assuming one head
        // per read, is what keeps the final response from being discarded with the interim one.
        FrameFromOriginRead(read);
    }

    /// <summary>Handles a zero-byte origin read: replay an idempotent request on a fresh dial, or end the pair.</summary>
    private void HandleOriginClose()
    {
        // The origin closed without answering. A dedicated origin descriptor goes stale the moment the origin
        // idles it out, so an idempotent request that has had nothing forwarded yet is replayed on a fresh dial
        // instead of failing the client. A non-idempotent request is never repeated.
        if (TryReplayOnFreshOrigin())
        {
            return;
        }

        // A close-delimited body ends here; everything buffered has already been forwarded.
        Drop();
    }

    // ---- TLS origin leg (HTTP phase) ---------------------------------------

    /// <summary>
    ///     Reads and decrypts the origin's TLS records for the HTTP phase, then frames the plaintext response. Mirrors
    ///     <see cref="ReadClientTls" /> for the origin direction.
    /// </summary>
    private void ReadOriginTls()
    {
        if (!EnsureOriginPlaintext())
        {
            return;
        }

        if (_originPlainLength == 0)
        {
            return;
        }

        var read = _originPlainLength;
        _originPlainLength = 0;
        _pendingOriginStart = 0;
        FrameFromOriginRead(read);
    }

    private enum OriginPlaintextOutcome
    {
        Ready,
        NeedMore,
        Failed,
    }

    private bool EnsureOriginPlaintext()
    {
        PreservePendingOriginHead();

        if (!DecryptOriginBufferedRecords())
        {
            return false;
        }

        while (true)
        {
            CompactOriginCipher();
            if (_originCipherLength >= _originCipher!.Length)
            {
                return FinishOriginPlaintextOrDrop();
            }

            var result = _kernel.Recv(_origin, _originCipher.AsSpan(_originCipherLength), _kernel.RecvFlags);
            if (result.Count > 0)
            {
                switch (ReceiveOriginCiphertext((int)result.Count))
                {
                    case OriginPlaintextOutcome.Ready:
                        return true;
                    case OriginPlaintextOutcome.NeedMore:
                        continue;
                    default:
                        return false;
                }
            }

            if (result.Count == 0)
            {
                return HandleOriginPlaintextClose();
            }

            if (H1InlineErrors.IsRetry(result.Error))
            {
                return _originPlainLength > 0;
            }

            Drop();
            return false;
        }
    }

    private void PreservePendingOriginHead()
    {
        // Preserve an incomplete response head carried over from the previous read at the front of _originRead.
        if (_originPlainLength == 0 && _pendingOriginStart > 0)
        {
            _originPlainLength = _pendingOriginStart;
            _pendingOriginStart = 0;
        }
    }

    private OriginPlaintextOutcome ReceiveOriginCiphertext(int count)
    {
        _originCipherLength += count;
        if (!DecryptOriginBufferedRecords())
        {
            return OriginPlaintextOutcome.Failed;
        }

        return _originPlainLength > 0 ? OriginPlaintextOutcome.Ready : OriginPlaintextOutcome.NeedMore;
    }

    private bool FinishOriginPlaintextOrDrop()
    {
        if (_originPlainLength > 0)
        {
            return true;
        }

        Drop();
        return false;
    }

    private bool HandleOriginPlaintextClose()
    {
        if (_originPlainLength > 0)
        {
            return true;
        }

        HandleOriginClose();
        return false;
    }

    private void CompactOriginCipher()
    {
        if (_originCipherOffset == 0)
        {
            return;
        }

        var remaining = _originCipherLength - _originCipherOffset;
        if (remaining > 0)
        {
            Buffer.BlockCopy(_originCipher!, _originCipherOffset, _originCipher!, 0, remaining);
        }

        _originCipherLength = remaining;
        _originCipherOffset = 0;
    }

    private bool DecryptOriginBufferedRecords()
    {
        while (_originCipherLength - _originCipherOffset >= TlsRecordProtector.HeaderLength)
        {
            var recordLength = (_originCipher![_originCipherOffset + 3] << 8) | _originCipher[_originCipherOffset + 4];
            if (recordLength > TlsRecordProtector.MaxCiphertext)
            {
                Drop();
                return false;
            }

            var total = TlsRecordProtector.HeaderLength + recordLength;
            if (_originCipherLength - _originCipherOffset < total)
            {
                break;
            }

            if (!ProcessNextOriginHttpRecord(total))
            {
                return false;
            }
        }

        return true;
    }

    private bool ProcessNextOriginHttpRecord(int total)
    {
        var recordStart = _originCipherOffset;
        var result = _originTlsRead!.TryUnprotect(_originCipher.AsSpan(recordStart, total));
        _originCipherOffset += total;
        if (!result.Success)
        {
            Drop();
            return false;
        }

        if (result.ContentType != 23)
        {
            return HandleOriginHttpControlRecord(result, recordStart);
        }

        return AppendOriginPlaintext(result, recordStart);
    }

    private bool HandleOriginHttpControlRecord(in RecordResult result, int recordStart)
    {
        // ChangeCipherSpec and post-handshake messages (NewSessionTicket) carry no application data. A
        // KeyUpdate would need the tunnel state machine, so hand the connection back rather than mis-decrypt.
        if (result.ContentType == 20)
        {
            return true;
        }

        if (result.ContentType == 22)
        {
            if (result.ContentLength >= 1
                && _originCipher![recordStart + result.ContentOffset] == 24)
            {
                HandOff(H1InlineHandoffReason.ProtocolError);
                return false;
            }

            return true;
        }

        Drop();
        return false;
    }

    private bool AppendOriginPlaintext(in RecordResult result, int recordStart)
    {
        if (result.ContentLength <= 0)
        {
            return true;
        }

        if (_originPlainLength + result.ContentLength > ReadBufferBytes)
        {
            HandOff(H1InlineHandoffReason.BodyTooLarge);
            return false;
        }

        _originCipher.AsSpan(recordStart + result.ContentOffset, result.ContentLength)
            .CopyTo(_originRead.AsSpan(_originPlainLength));
        _originPlainLength += result.ContentLength;
        return true;
    }

    /// <summary>Frames every response record in the current read, starting at offset zero.</summary>
    private void FrameFromOriginRead(int read)
    {
        var offset = 0;
        while (offset < read)
        {
            if (_bodyMode != H1InlineBodyMode.None && !_awaitingInterimHead)
            {
                // Forward treats its third argument as the absolute end offset within the buffer.
                Forward(_originRead, offset, read);
                return;
            }

            if (!FrameNextHead(ref offset, read))
            {
                return;
            }
        }
    }

    /// <summary>
    ///     Frames the next response head at <paramref name="offset" />. Returns <see langword="true" /> when the
    ///     caller should keep scanning the same read, and <see langword="false" /> when the read has been consumed or
    ///     the pair was closed.
    /// </summary>
    private bool FrameNextHead(ref int offset, int read)
    {
        var remaining = read - offset;
        var head = H1FlatWireRelay.TryScanResponseHead(_originRead.AsSpan(offset, remaining));
        if (head.Kind == H1FlatHeadKind.NeedMore)
        {
            HoldIncompleteHead(offset, remaining);
            return false;
        }

        if (head.Kind == H1FlatHeadKind.Fallback)
        {
            Fail();
            return false;
        }

        if (head.IsInterim && head.StatusCode != 101)
        {
            // Forward the interim head and keep scanning this same read for the final one.
            Send(_originRead, offset, head.HeadLength);
            offset += head.HeadLength;
            _awaitingInterimHead = true;
            return true;
        }

        if (head.IsInterim)
        {
            if (head.StatusCode == 101 && _requestIsWebSocketUpgrade)
            {
                BeginTunnel(offset, read, head);
                return false;
            }

            // 101 Switching Protocols for a request that did not ask for a WebSocket upgrade: the client must see
            // the origin's head exactly as sent, but this relay cannot frame a tunnelled byte stream and the request
            // is already spent, so the pair is closed after the head rather than answered with an error the origin
            // never produced.
            Send(_originRead, offset, head.HeadLength);
            _responseStatus = head.StatusCode;
            Drop();
            return false;
        }

        ApplyFinalHead(head, offset, read);
        return false;
    }

    /// <summary>
    ///     Deals with a head that continues past the end of this read: a fragment is moved to the front so the next
    ///     read completes it, and a head that fills the whole buffer is failed because it can never be framed here.
    /// </summary>
    private void HoldIncompleteHead(int offset, int remaining)
    {
        if (remaining >= ReadBufferBytes)
        {
            // A head that fills the whole buffer without a terminator can never be framed here, and the request is
            // spent, so the pair cannot go back to the session path; fail rather than mis-frame.
            Fail();
            return;
        }

        // A head that continues past this read is ordinary, whether it is the first head or the final one after an
        // interim head. Move the fragment to the front so the next read completes it instead of losing it.
        if (offset > 0)
        {
            Buffer.BlockCopy(_originRead, offset, _originRead, 0, remaining);
        }

        _pendingOriginStart = remaining;
    }

    /// <summary>Records the final head's framing and starts forwarding its body.</summary>
    private void ApplyFinalHead(in H1FlatResponseHead head, int offset, int read)
    {
        _awaitingInterimHead = false;
        _responseStatus = head.StatusCode;
        _originResponseStarted = true;
        _bodyMode = ResolveBodyMode(head);
        _bodyRemaining = head.ContentLength;
        _chunkPhase = ChunkPhase.SizeLine;
        _chunkRemaining = 0;
        TrailerIndex = 0;
        if (head.CloseAfter)
        {
            _originCloseAfter = true;
            _clientCloseAfter = true;
        }

        // A final response does not stop a streaming request body: the origin may answer early and keep reading the
        // body (the full-duplex shape the session path supports). Only a non-streaming request whose bytes are still
        // queued is dropped, because the origin has already answered and will not read the rest.
        if (!_requestBodyStreaming && HasPendingOriginWrite)
        {
            DiscardPendingOriginWrite();
        }

        if (_bodyMode == H1InlineBodyMode.None)
        {
            // A bodiless response completes the exchange as soon as its head is out. This relay serves one request
            // at a time, so anything after the head is not a response to a request we sent; stop here rather than
            // try to frame it.
            SendResponseHeadAndBody(offset, head, 0);
            CompleteResponse();
            return;
        }

        ForwardHeadAndBody(head, offset, read);
    }

    /// <summary>
    ///     How the response body is delimited.
    ///     <para>
    ///         204 and 304 are bodiless by definition (RFC 9110 Â§6.4.1): no Content-Length and no chunked framing
    ///         follows, so treating a missing length as "until close" would park the client until the origin happened
    ///         to hang up. The same applies to a response to a HEAD request, which never carries a body regardless of
    ///         what its Content-Length advertises.
    ///     </para>
    /// </summary>
    private H1InlineBodyMode ResolveBodyMode(in H1FlatResponseHead head)
    {
        if (head.StatusCode is 204 or 304 || _requestIsHead)
        {
            return H1InlineBodyMode.None;
        }

        if (head.IsChunked)
        {
            return H1InlineBodyMode.Chunked;
        }

        return head.ContentLength switch
        {
            > 0 => H1InlineBodyMode.ContentLength,
            0 => H1InlineBodyMode.None,
            _ => H1InlineBodyMode.UntilClose,
        };
    }

    /// <summary>
    ///     Sends the response head plus whatever body bytes arrived with it, in one write. Sending the body alone
    ///     would drop the head whenever the origin's head and body land in separate reads.
    /// </summary>
    /// <param name="head">The scanned head, whose lengths are relative to <paramref name="offset" />.</param>
    /// <param name="offset">Where the head starts, which is non-zero after an interim head in the same read.</param>
    /// <param name="read">Total bytes valid in the read buffer.</param>
    private void ForwardHeadAndBody(in H1FlatResponseHead head, int offset, int read)
    {
        var available = read - offset;
        var bodyAvailable = available - head.HeadLength;
        switch (_bodyMode)
        {
            case H1InlineBodyMode.ContentLength:
            {
                var take = (int)Math.Min(bodyAvailable, _bodyRemaining);
                SendResponseHeadAndBody(offset, head, take);
                _bodyRemaining -= take;
                if (_bodyRemaining <= 0)
                {
                    CompleteResponse();
                }

                return;
            }

            case H1InlineBodyMode.UntilClose:
                SendResponseHeadAndBody(offset, head, available - head.HeadLength);
                return;

            case H1InlineBodyMode.Chunked:
                SendResponseHeadAndBody(offset, head, 0);
                if (bodyAvailable > 0)
                {
                    ConsumeChunked(_originRead, offset + head.HeadLength, bodyAvailable);
                }

                return;
        }
    }

    private static ReadOnlySpan<byte> CloseConnectionHeader => "Connection: close"u8;

    private static readonly byte[] CloseConnectionLine = "Connection: close\r\n"u8.ToArray();

    /// <summary>
    ///     Sends the final response head and any body bytes that arrived with it, forcing
    ///     <c>Connection: close</c> when the client asked to close so the hop-by-hop framing matches the close that
    ///     follows the response (RFC 9112 Â§9.6).
    /// </summary>
    private void SendResponseHeadAndBody(int offset, in H1FlatResponseHead head, int bodyLength)
    {
        if (!_clientRequestedClose)
        {
            Send(_originRead, offset, head.HeadLength + bodyLength);
            return;
        }

        if (head.ConnectionLineCount == 1 && head.ConnectionLineLength >= CloseConnectionHeader.Length + 2)
        {
            WriteCloseConnectionInPlace(offset + head.ConnectionLineOffset, head.ConnectionLineLength);
            Send(_originRead, offset, head.HeadLength + bodyLength);
            return;
        }

        var rewritten = CloseResponseHeadLength(offset, head);
        byte[]? rented = null;
        byte[] stage;
        if (!HasPendingOriginWrite && rewritten <= _originWrite.Length)
        {
            stage = _originWrite;
        }
        else
        {
            rented = ArrayPool<byte>.Shared.Rent(rewritten);
            stage = rented;
        }

        try
        {
            var written = WriteCloseResponseHead(offset, head, stage);
            if (bodyLength > 0 && written + bodyLength <= stage.Length)
            {
                Buffer.BlockCopy(_originRead, offset + head.HeadLength, stage, written, bodyLength);
                Send(stage, 0, written + bodyLength);
            }
            else
            {
                Send(stage, 0, written);
                if (bodyLength > 0)
                {
                    Send(_originRead, offset + head.HeadLength, bodyLength);
                }
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private void WriteCloseConnectionInPlace(int lineStart, int lineLength)
    {
        CloseConnectionHeader.CopyTo(_originRead.AsSpan(lineStart));
        var padStart = lineStart + CloseConnectionHeader.Length;
        var crlf = lineStart + lineLength - 2;
        if (crlf > padStart)
        {
            _originRead.AsSpan(padStart, crlf - padStart).Fill((byte)' ');
        }

        _originRead[crlf] = (byte)'\r';
        _originRead[crlf + 1] = (byte)'\n';
    }

    private int CloseResponseHeadLength(int offset, in H1FlatResponseHead head)
    {
        if (head.ConnectionLineCount == 0)
        {
            return head.HeadLength + CloseConnectionLine.Length;
        }

        if (head.ConnectionLineCount == 1)
        {
            return head.HeadLength - head.ConnectionLineLength + CloseConnectionLine.Length;
        }

        var pos = IndexOfLineEnd(offset, offset + head.HeadLength) + 2;
        var end = offset + head.HeadLength - 2;
        var removed = 0;
        while (pos < end)
        {
            var next = IndexOfLineEnd(pos, end);
            if (IsConnectionLine(pos, next))
            {
                removed += next + 2 - pos;
            }

            pos = next + 2;
        }

        return head.HeadLength - removed + CloseConnectionLine.Length;
    }

    private int WriteCloseResponseHead(int offset, in H1FlatResponseHead head, byte[] dest)
    {
        if (head.ConnectionLineCount == 0)
        {
            var prefix = head.HeadLength - 2;
            Buffer.BlockCopy(_originRead, offset, dest, 0, prefix);
            CloseConnectionLine.CopyTo(dest.AsSpan(prefix));
            dest[prefix + CloseConnectionLine.Length] = (byte)'\r';
            dest[prefix + CloseConnectionLine.Length + 1] = (byte)'\n';
            return prefix + CloseConnectionLine.Length + 2;
        }

        if (head.ConnectionLineCount == 1)
        {
            var lineStart = head.ConnectionLineOffset;
            var lineEnd = lineStart + head.ConnectionLineLength;
            Buffer.BlockCopy(_originRead, offset, dest, 0, lineStart);
            CloseConnectionLine.CopyTo(dest.AsSpan(lineStart));
            var tailStart = lineStart + CloseConnectionLine.Length;
            var tailLength = head.HeadLength - lineEnd;
            Buffer.BlockCopy(_originRead, offset + lineEnd, dest, tailStart, tailLength);
            return tailStart + tailLength;
        }

        var pos = IndexOfLineEnd(offset, offset + head.HeadLength) + 2;
        var end = offset + head.HeadLength - 2;
        var written = pos - offset;
        Buffer.BlockCopy(_originRead, offset, dest, 0, written);
        while (pos < end)
        {
            var next = IndexOfLineEnd(pos, end);
            var lineLength = next + 2 - pos;
            if (!IsConnectionLine(pos, next))
            {
                Buffer.BlockCopy(_originRead, pos, dest, written, lineLength);
                written += lineLength;
            }

            pos = next + 2;
        }

        CloseConnectionLine.CopyTo(dest.AsSpan(written));
        written += CloseConnectionLine.Length;
        dest[written++] = (byte)'\r';
        dest[written++] = (byte)'\n';
        return written;
    }

    private int IndexOfLineEnd(int start, int limit)
    {
        for (var i = start; i + 1 < limit; i++)
        {
            if (_originRead[i] == (byte)'\r' && _originRead[i + 1] == (byte)'\n')
            {
                return i;
            }
        }

        return limit - 1;
    }

    private bool IsConnectionLine(int lineStart, int lineEnd)
    {
        ReadOnlySpan<byte> name = "connection"u8;
        if (lineEnd - lineStart <= name.Length)
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var b = _originRead[lineStart + i];
            if (b >= (byte)'A' && b <= (byte)'Z')
            {
                b = (byte)(b + 32);
            }

            if (b != name[i])
            {
                return false;
            }
        }

        return _originRead[lineStart + name.Length] == (byte)':';
    }

    /// <summary>Forwards <paramref name="count" /> bytes from <paramref name="buffer" /> and advances framing state.</summary>
    private void Forward(byte[] buffer, int offset, int count)
    {
        var length = count - offset;
        if (length <= 0)
        {
            return;
        }

        switch (_bodyMode)
        {
            case H1InlineBodyMode.ContentLength:
            {
                // A body longer than the requested amount cannot happen: the origin sends exactly CL bytes.
                var take = (int)Math.Min(length, _bodyRemaining);
                Send(buffer, offset, take);
                _bodyRemaining -= take;
                if (_bodyRemaining <= 0)
                {
                    CompleteResponse();
                }

                return;
            }

            case H1InlineBodyMode.UntilClose:
                Send(buffer, offset, length);
                return;

            case H1InlineBodyMode.Chunked:
                ConsumeChunked(buffer, offset, length);
                return;
        }
    }

    /// <summary>
    ///     Streams a chunked body through a size/CRLF state machine. Every byte is forwarded verbatim, so the
    ///     client sees exactly what the origin sent; the state machine only decides when the body terminated.
    ///     <para>
    ///         Each stop consumes one byte, or one run of chunk data, and hands the next index back. A <c>-1</c>
    ///         return is the single "this framing cannot be followed" signal: what has arrived is forwarded and the
    ///         pair closes, rather than the state machine mis-framing every later boundary.
    ///     </para>
    /// </summary>
    private void ConsumeChunked(byte[] buffer, int offset, int count)
    {
        var index = offset;
        var end = offset + count;
        var runStart = index;

        while (index < end && _chunkPhase != ChunkPhase.Done)
        {
            var before = index;
            index = _chunkPhase == ChunkPhase.Data
                ? ConsumeChunkData(index, end)
                : StepChunkPhase(buffer[index], index + 1);

            if (index >= 0)
            {
                continue;
            }

            // Forward what has arrived, including the byte that could not be framed, then close.
            Send(buffer, runStart, before + 1 - runStart);
            Drop();
            return;
        }

        if (index > runStart)
        {
            Send(buffer, runStart, index - runStart);
        }

        if (_chunkPhase == ChunkPhase.Done)
        {
            CompleteResponse();
        }
    }

    /// <summary>
    ///     Consumes as much of the current chunk's data as this buffer holds. Returns the next index; never fails,
    ///     because a chunk's payload carries no framing of its own.
    /// </summary>
    private int ConsumeChunkData(int index, int end)
    {
        var take = (int)Math.Min(end - index, _chunkRemaining);
        _chunkRemaining -= take;
        index += take;
        if (_chunkRemaining == 0)
        {
            _chunkPhase = ChunkPhase.DataCr;
        }

        return index;
    }

    /// <summary>
    ///     Advances one non-data phase by one byte. Returns the next index, or <c>-1</c> when the byte cannot appear
    ///     where it did.
    /// </summary>
    private int StepChunkPhase(byte b, int next)
    {
        switch (_chunkPhase)
        {
            case ChunkPhase.Trailer:
                return StepTrailer(b, next);
            case ChunkPhase.SizeLineLf:
                // After the size line's CR the LF follows; a zero size starts the trailer section.
                _chunkPhase = _chunkRemaining == 0 ? ChunkPhase.Trailer : ChunkPhase.Data;
        TrailerIndex = 0;
                return next;
            case ChunkPhase.DataCr:
                _chunkPhase = ChunkPhase.DataLf;
                return next;
            case ChunkPhase.DataLf:
                // After the data CRLF a new size line begins.
                _chunkRemaining = 0;
                _chunkPhase = ChunkPhase.SizeLine;
                return next;
            case ChunkPhase.SizeLineExtension:
                return StepSizeExtension(b, next);
            default:
                return StepSizeLine(b, next);
        }
    }

    /// <summary>The trailer section is forwarded verbatim until its terminating empty line.</summary>
    private int StepTrailer(byte b, int next)
    {
        TrailerIndex = AdvanceTrailer(TrailerIndex, b);
        if (TrailerIndex == TrailerComplete)
        {
            _chunkPhase = ChunkPhase.Done;
        }

        return next;
    }

    /// <summary>
    ///     Accumulates one hex digit of the chunk size.
    ///     <para>
    ///         A bare LF is not a chunk-size terminator. The rest of this codebase already refuses bare LF in HTTP/1
    ///         framing (the scanner rejects such a head outright, and chunked framing is the classic smuggling vector),
    ///         so it falls through to the hex check and ends the connection rather than being half-tolerated here:
    ///         DataCr/DataLf consume one byte each, so a single LF would make the state machine eat the first byte of
    ///         the next size line and hang the client.
    ///     </para>
    /// </summary>
    private int StepSizeLine(byte b, int next)
    {
        if (b == (byte)'\r')
        {
            _chunkPhase = ChunkPhase.SizeLineLf;
            return next;
        }

        if (b == (byte)';')
        {
            // Chunk extensions follow the size (`5;foo=bar`). They are forwarded verbatim and carry no framing meaning
            // here, but treating the whole line as hex would drop the connection.
            _chunkPhase = ChunkPhase.SizeLineExtension;
            return next;
        }

        var digit = HexValue(b);
        if (digit < 0)
        {
            return -1;
        }

        _chunkRemaining = (_chunkRemaining << 4) | (uint)digit;
        return next;
    }

    /// <summary>
    ///     Skips the extension bytes up to the line terminator; the size already recorded is what counts. Only CR is a
    ///     terminator, matching the strict CRLF requirement everywhere else in this machine.
    /// </summary>
    private int StepSizeExtension(byte b, int next)
    {
        if (b == (byte)'\r')
        {
            _chunkPhase = ChunkPhase.SizeLineLf;
            return next;
        }

        // A bare LF inside an extension is not a terminator either; entering Data a byte early would mis-frame every
        // subsequent chunk boundary.
        return b == (byte)'\n' ? -1 : next;
    }

    /// <summary>
    ///     Hex digit value for a chunk-size byte, or <c>-1</c> when the byte is not a hex digit. Internal so a test can
    ///     assert the digit table directly: a wrong value here silently corrupts every chunked body.
    /// </summary>
    internal static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1,
    };

    /// <summary>
    ///     Classifies a <c>send</c> result. <paramref name="sent" /> is the return value and <paramref name="errno" />
    ///     the value of <c>errno</c> when it was negative.
    /// </summary>
    internal static H1InlineIoOutcome ClassifySend(nint sent, int count, int errno)
    {
        if (sent > 0)
        {
            return sent == count ? H1InlineIoOutcome.Complete : H1InlineIoOutcome.Partial;
        }

        if (sent < 0)
        {
            // EAGAIN/EWOULDBLOCK and EINTR are "try again when the descriptor is ready"; anything else is fatal.
            return H1InlineErrors.IsRetry(errno) ? H1InlineIoOutcome.Retry : H1InlineIoOutcome.Fatal;
        }

        // A zero-byte send is not a documented result; treat it as retry rather than a silent success.
        return H1InlineIoOutcome.Retry;
    }

    /// <summary>Classifies a <c>recv</c> result. A zero-byte read is a clean peer close.</summary>
    internal static H1InlineIoOutcome ClassifyRecv(nint received, int errno)
    {
        if (received > 0)
        {
            return H1InlineIoOutcome.Complete;
        }

        if (received == 0)
        {
            return H1InlineIoOutcome.Closed;
        }

        return H1InlineErrors.IsRetry(errno) ? H1InlineIoOutcome.Retry : H1InlineIoOutcome.Fatal;
    }

    /// <summary>
    ///     Counts this pair as carrying a request, so a drain can see that a response is still owed. Incremented exactly
    ///     once per pair however many requests it serves: the drain closes a pair, not an exchange, and a keep-alive
    ///     connection between requests holds nothing that a close would lose.
    /// </summary>
    private void MarkInFlight()
    {
        if (Interlocked.Exchange(ref _inFlightCounted, 1) == 0)
        {
            Interlocked.Increment(ref H1InlineCounters.InFlightExchanges);
        }
    }

    /// <summary>Releases the in-flight contribution exactly once, whichever path ended the pair.</summary>
    private void SettleInFlight()
    {
        if (Interlocked.Exchange(ref _inFlightCounted, 0) != 0)
        {
            Interlocked.Decrement(ref H1InlineCounters.InFlightExchanges);
        }
    }

    /// <summary>
    ///     True while a request on this pair has no complete response yet. An idle keep-alive connection is not holding
    ///     anything back, so a drain can close it immediately instead of spending its whole deadline on it.
    /// </summary>
    internal bool HasInFlightExchange => Volatile.Read(ref _inFlightCounted) != 0;

    /// <summary>
    ///     Records the exchange in the metrics sink exactly once. Every terminal path funnels through here â€” normal
    ///     completion, the 502 fallback, and the shard's shutdown sweep â€” so a connection that ends early is still
    ///     attributed, and one that never relayed a request records nothing at all.
    /// </summary>
    private void RecordExchange()
    {
        if (_exchangeRecorded || _exchangeStarted == 0)
        {
            return;
        }

        _exchangeRecorded = true;
        Interlocked.Increment(ref H1InlineCounters.Exchanges);
        var clientIp = _server.LiteAccessLogSink == null ? null : ResolveClientIp();
        H1FlatWireRelay.NoteInlineExchange(_server, _responseStatus, _exchangeStarted,
            _requestBytes, _responseBytes, _target.Lane.RouteId, _target.Lane.ClusterId,
            _requestMethod, _requestTarget, _requestProtocol, clientIp, _target.Lane.DestinationId,
            _exchangeError);
    }

    /// <summary>
    ///     Captures the request method, target, and protocol for the access log. Only the method and target strings are
    ///     allocated, and only when a sink is configured; the source offsets are read before the request bytes are
    ///     consumed or compacted.
    /// </summary>
    private void CaptureAccessLogRequest(in H1FlatRequestHead head)
    {
        if (_server.LiteAccessLogSink == null)
        {
            _requestMethod = null;
            _requestTarget = null;
            _requestProtocol = "HTTP/1.1";
            return;
        }

        _requestMethod = head.MethodLength > 0 && head.MethodOffset + head.MethodLength <= _clientRead.Length
            ? Encoding.ASCII.GetString(_clientRead, head.MethodOffset, head.MethodLength)
            : string.Empty;
        _requestTarget = head.TargetLength > 0 && head.TargetOffset + head.TargetLength <= _clientRead.Length
            ? Encoding.ASCII.GetString(_clientRead, head.TargetOffset, head.TargetLength)
            : "/";
        _requestProtocol = head.IsHttp10 ? "HTTP/1.0" : "HTTP/1.1";
    }

    private string? ResolveClientIp()
    {
        if (_clientIpResolved)
        {
            return _clientIp;
        }

        _clientIpResolved = true;
        _clientIp = ReadClientAddress(_client);
        return _clientIp;
    }

    private static string? ReadClientAddress(int descriptor)
    {
        if (descriptor < 0 || (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()))
            return null;

        Span<byte> address = stackalloc byte[H1InlineNative.SockAddrInBytes];
        var length = address.Length;
        var result = OperatingSystem.IsMacOS()
            ? MacKqueueInterop.GetPeerName(descriptor, ref address[0], ref length)
            : H1InlineNative.GetPeerName(descriptor, address, ref length);
        if (result != 0 || length < 8)
            return null;

        return new IPAddress(new[] { address[4], address[5], address[6], address[7] }).ToString();
    }

    private enum OriginDialOutcome : byte
    {
        /// <summary>The origin descriptor is installed and the request can be consumed.</summary>
        Dialed = 0,

        /// <summary>An origin-TLS dial+handshake is in flight; the request stays parked until it completes.</summary>
        Pending = 1,

        /// <summary>The dial failed; the caller hands the untouched client to the session path.</summary>
        Failed = 2,
    }

    /// <summary>
    ///     Dials a fresh origin descriptor, replacing the one this pair owns. A cleartext origin dials synchronously;
    ///     an origin-TLS lane starts the non-blocking on-shard dial+handshake and reports <see cref="OriginDialOutcome.Pending" />.
    /// </summary>
    private OriginDialOutcome TryDialOriginNow(string? originTlsHost = null)
    {
        if (_target.Lane.OriginHttps)
        {
            return StartOriginTlsDial(originTlsHost);
        }

        var fresh = _target.TryRentOrigin();
        if (fresh < 0)
        {
            fresh = _target.DialOrigin();
            if (fresh < 0)
            {
                return OriginDialOutcome.Failed;
            }
        }

        _kernel.PrepareDescriptor(fresh);

        var stale = _origin;
        if (stale >= 0)
        {
            _kernel.Detach(this, client: -1, origin: stale);
            _kernel.Release(stale);
            _kernel.Close(stale);
        }

        _origin = fresh;
        _originInterest = ReadInterest;
        if (!_kernel.RegisterRead(fresh))
        {
            _kernel.Close(fresh);
            _origin = -1;
            _originInterest = 0;
            return OriginDialOutcome.Failed;
        }

        _kernel.Attach(this, _client, fresh);
        return OriginDialOutcome.Dialed;
    }

    /// <summary>
    ///     Resolves the origin TLS SNI/Host from the peeked request head's authority, falling back to the lane's Host
    ///     override and then the listener's forward host. The fixed forward host is deliberately last: the origin
    ///     certificate is validated against the authority the client asked for.
    /// </summary>
    private string ResolveOriginTlsHost(in H1FlatRequestHead head, int length)
    {
        if (head.HostValueOffset >= 0 && head.HostValueLength > 0
            && head.HostValueOffset + head.HostValueLength <= length)
        {
            var text = Encoding.ASCII.GetString(_clientRead, head.HostValueOffset, head.HostValueLength);
            if (AuthorityParser.TryParse(text, 443, out var host, out _) && host.Length > 0)
            {
                return host;
            }

            return text;
        }

        if (_target.Lane.HostOverrideBytes is { Length: > 0 } overrideBytes)
        {
            var overrideText = Encoding.ASCII.GetString(overrideBytes);
            if (AuthorityParser.TryParse(overrideText, 443, out var overrideHost, out _)
                && overrideHost.Length > 0)
            {
                return overrideHost;
            }

            return overrideText;
        }

        return _target.EndPoint.ForwardHost ?? string.Empty;
    }

    /// <summary>
    ///     Starts the origin connect and TLS handshake on the shard thread: a non-blocking connect yields to
    ///     EPOLLOUT/kqueue write readiness, then the handshake is stepped by origin read/write events. No
    ///     pool thread or socket-async engine is involved, and the client read stays parked until it completes.
    /// </summary>
    private OriginDialOutcome StartOriginTlsDial(string? host)
    {
        if (_originHandshakePending)
        {
            return OriginDialOutcome.Pending;
        }

        if (string.IsNullOrEmpty(host))
        {
            return OriginDialOutcome.Failed;
        }

        if (!H1InlineOriginConnect.TryStart(_target.EndPoint, out var originFd, out var connected))
        {
            return OriginDialOutcome.Failed;
        }

        var client = H1InlineOriginTlsClient.TryCreate(_server, host!, _target.EndPoint);
        if (client is null)
        {
            CloseUnregisteredOrigin(originFd);
            return OriginDialOutcome.Failed;
        }

        _origin = originFd;
        _originInterest = ReadInterest;
        if (!_kernel.RegisterRead(originFd))
        {
            _origin = -1;
            _originInterest = 0;
            client.Dispose();
            CloseUnregisteredOrigin(originFd);
            return OriginDialOutcome.Failed;
        }

        _kernel.Attach(this, _client, originFd);
        _originTlsClient = client;
        _originHandshakePending = true;
        _clientReadParked = true;
        _originConnectPending = !connected;
        _originHandshakeFinalizing = false;
        ArmOriginHandshakeDeadline();
        Diag($"StartOriginTlsDial connected={connected} origin={originFd} host={host} timeoutSeconds={_server.ConnectTimeOutSeconds} handshakes={H1InlineCounters.OriginHandshakes}");

        if (connected)
        {
            // The SYN completed immediately; step the handshake and arm whichever readiness it now needs.
            if (!AdvanceOriginTlsHandshake())
            {
                return OriginDialOutcome.Pending;
            }

            UpdateOriginHandshakeInterest();
        }
        else
        {
            UpdateOriginHandshakeInterest();
        }

        return OriginDialOutcome.Pending;
    }

    private void CloseUnregisteredOrigin(int originFd)
    {
        if (originFd < 0)
        {
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            MacKqueueInterop.Close(originFd);
        }
        else
        {
            LinuxEpollNative.Close(originFd);
        }
    }

    /// <summary>
    ///     Drives one origin handshake step on the shard thread: checks connect completion, feeds received
    ///     ciphertext to the managed handshake, flushes its output, and installs the detached keys once done.
    /// </summary>
    private void OnOriginTlsHandshakeEvent(H1InlineReady ready)
    {
        var client = _originTlsClient;
        if (client is null || _origin < 0)
        {
            return;
        }

        if (_kernel.WriteInterestIsOneShot && (ready & H1InlineReady.Write) != 0)
        {
            _originInterest &= unchecked((byte)~WriteInterest);
        }

        if (_originConnectPending)
        {
            var error = H1InlineOriginConnect.GetSocketError(_origin);
            if (error != 0 || (ready & H1InlineReady.Closed) != 0)
            {
                FailOriginTlsHandshake();
                return;
            }

            _originConnectPending = false;
        }
        else if ((ready & (H1InlineReady.Read | H1InlineReady.Closed)) != 0 && !_originHandshakeFinalizing)
        {
            while (true)
            {
                var result = _kernel.Recv(_origin, _originRead.AsSpan(0, ReadBufferBytes), _kernel.RecvFlags);
                if (result.Count > 0)
                {
                    client.AppendInput(_originRead.AsSpan(0, (int)result.Count));
                    continue;
                }

                if (result.Count < 0 && H1InlineErrors.IsRetry(result.Error))
                {
                    break;
                }

                // A read error or EOF before the handshake finishes cannot produce a usable origin.
                FailOriginTlsHandshake();
                return;
            }
        }

        if (!AdvanceOriginTlsHandshake())
        {
            return;
        }

        UpdateOriginHandshakeInterest();
    }

    private bool AdvanceOriginTlsHandshake()
    {
        var client = _originTlsClient;
        if (client is null || _origin < 0)
        {
            return false;
        }

        try
        {
            if (_originConnectPending)
            {
                var error = H1InlineOriginConnect.GetSocketError(_origin);
                if (error != 0)
                {
                    FailOriginTlsHandshake();
                    return false;
                }

                _originConnectPending = false;
            }

            if (!_originHandshakeFinalizing)
            {
                if (client.Advance())
                {
                    _originHandshakeFinalizing = true;
                }
            }

            if (!FlushOriginHandshakeOutput())
            {
                return false;
            }

            if (_originHandshakeFinalizing && !client.HasPendingOutput)
            {
                return FinalizeOriginTlsHandshake(client);
            }

            return true;
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or TlsAlertException
                                       or NotSupportedException or InvalidOperationException or ObjectDisposedException)
        {
            FailOriginTlsHandshake();
            return false;
        }
    }

    private bool FlushOriginHandshakeOutput()
    {
        var client = _originTlsClient;
        if (client is null || _origin < 0)
        {
            return false;
        }

        while (client.HasPendingOutput)
        {
            var pending = client.PendingOutput;
            var result = _kernel.Send(_origin, pending, _kernel.SendFlags);
            switch (ClassifySend(result.Count, pending.Length, result.Error))
            {
                case H1InlineIoOutcome.Complete:
                case H1InlineIoOutcome.Partial:
                    client.ConsumeOutput((int)result.Count);
                    continue;
                case H1InlineIoOutcome.Retry:
                    return true;
                default:
                    FailOriginTlsHandshake();
                    return false;
            }
        }

        return true;
    }

    private void UpdateOriginHandshakeInterest()
    {
        if (_origin < 0 || _originTlsClient is null)
        {
            return;
        }

        var writeWanted = _originConnectPending || _originTlsClient.HasPendingOutput;
        var readEnabled = !_originConnectPending && !_originHandshakeFinalizing;
        Diag($"UpdateOriginHandshakeInterest readEnabled={readEnabled} writeWanted={writeWanted} applied={_originInterest} connectPending={_originConnectPending} finalizing={_originHandshakeFinalizing}");
        ApplyInterest(_origin, ref _originInterest, readEnabled, writeWanted);
    }

    private bool FinalizeOriginTlsHandshake(H1InlineOriginTlsClient client)
    {
        TlsStreamDetach? detach;
        try
        {
            detach = client.TryDetach();
        }
        catch (Exception)
        {
            detach = null;
        }

        if (detach is null)
        {
            FailOriginTlsHandshake();
            return false;
        }

        var cipher = new byte[detach.CiphertextTail.Length];
        detach.CiphertextTail.Span.CopyTo(cipher);
        var plain = new byte[detach.PlaintextTail.Length];
        detach.PlaintextTail.Span.CopyTo(plain);
        var handoff = new H1InlineOriginTlsHandoff(detach.Keys, cipher, plain, detach.Protocol,
            detach.CipherSuite);
        detach.TakeKeys();
        detach.ReleaseTransportOwnership();
        detach.Dispose();

        if (!IsSupportedOriginTlsHandoff(handoff, out var failureReason))
        {
            handoff.DisposeKeys();
            FailOriginTlsHandshake(failureReason);
            return false;
        }

        InstallOriginTlsState(handoff);
        _originTlsClient = null;
        client.Dispose();
        _originHandshakePending = false;
        _clientReadParked = false;
        _originHandshakeFinalizing = false;
        _originConnectPending = false;
        _originHandshakeDeadline = 0;
        ReleaseOriginHandshakeCount();

        if (_tlsRead is not null)
        {
            ReadClientTls();
        }
        else
        {
            ReadClient();
        }

        if (_client >= 0)
        {
            UpdateInterest();
        }

        return true;
    }

    private void ArmOriginHandshakeDeadline()
    {
        _originHandshakeDeadline = 0;
        var seconds = _server.ConnectTimeOutSeconds;
        if (seconds > 0)
        {
            var milliseconds = (long)seconds * 1000L;
            if (milliseconds > int.MaxValue)
            {
                milliseconds = int.MaxValue;
            }

            _originHandshakeDeadline = Environment.TickCount64 + milliseconds;
            if (Interlocked.Exchange(ref _originHandshakeCounted, 1) == 0)
            {
                Interlocked.Increment(ref H1InlineCounters.OriginHandshakes);
            }
        }
    }

    private void ReleaseOriginHandshakeCount()
    {
        if (Interlocked.Exchange(ref _originHandshakeCounted, 0) != 0)
        {
            Interlocked.Decrement(ref H1InlineCounters.OriginHandshakes);
        }
    }

    private void ReleaseOriginTlsClient()
    {
        _originHandshakeDeadline = 0;
        _originConnectPending = false;
        _originHandshakeFinalizing = false;
        ReleaseOriginHandshakeCount();
        var client = _originTlsClient;
        _originTlsClient = null;
        client?.Dispose();
    }

    internal void CheckOriginHandshakeDeadline()
    {
        if (_originTlsClient is null || _originHandshakeDeadline == 0
            || Environment.TickCount64 < _originHandshakeDeadline)
        {
            return;
        }

        FailOriginTlsHandshake();
    }

    private void FailOriginTlsHandshake(H1InlineHandoffReason reason = H1InlineHandoffReason.OriginUnavailable)
    {
        _originHandshakePending = false;
        _originHandshakeFinalizing = false;
        _originHandshakeDeadline = 0;
        _originConnectPending = false;
        ReleaseOriginHandshakeCount();
        var client = _originTlsClient;
        _originTlsClient = null;
        client?.Dispose();

        var origin = _origin;
        _origin = -1;
        _originInterest = 0;
        if (origin >= 0)
        {
            _kernel.Detach(this, client: -1, origin: origin);
            _kernel.Release(origin);
            _kernel.Close(origin);
        }

        OnOriginTlsDialFailed(reason);
    }

    /// <summary>Installs detached origin TLS traffic keys and buffered tails on the shard thread.</summary>
    private void InstallOriginTlsState(H1InlineOriginTlsHandoff handoff)
    {
        _originTlsRead = handoff.Keys.Read;
        _originTlsWrite = handoff.Keys.Write;
        _originTlsDisposed = 0;
        _originCipher = InboundBufferPool.Rent();
        if (handoff.Ciphertext.Length > _originCipher.Length)
        {
            InboundBufferPool.Return(_originCipher);
            _originCipher = new byte[handoff.Ciphertext.Length];
        }

        _originCipherOut = InboundBufferPool.Rent();
        _originCipherLength = handoff.Ciphertext.Length;
        _originCipherOffset = 0;
        if (handoff.Ciphertext.Length > 0)
        {
            handoff.Ciphertext.CopyTo(_originCipher, 0);
        }

        _originPlainLength = handoff.Plaintext.Length;
        if (handoff.Plaintext.Length > 0)
        {
            handoff.Plaintext.CopyTo(_originRead, 0);
        }

        _originTlsPendingCipherLength = 0;
        _originTlsPendingCipherOffset = 0;
    }
    /// <summary>
    ///     Installs the detached origin TLS state and origin descriptor from a completed handshake, then resumes the
    ///     parked request-consume path. Runs on the shard thread.
    /// </summary>
    internal void AttachOriginTls(int originFd, H1InlineOriginTlsHandoff handoff)
    {
        if (_client < 0)
        {
            handoff.DisposeKeys();
            _kernel.Close(originFd);
            return;
        }

        // Only a TLS 1.3 AES-GCM origin can stay inline; any other handshake result falls back losslessly to the
        // session path, which owns the full origin TLS exchange. The client was never consumed.
        if (!IsSupportedOriginTlsHandoff(handoff, out var failureReason))
        {
            handoff.DisposeKeys();
            ClearLinger(originFd);
            _kernel.Close(originFd);
            OnOriginTlsDialFailed(failureReason);
            return;
        }

        _originTlsRead = handoff.Keys.Read;
        _originTlsWrite = handoff.Keys.Write;
        _originTlsDisposed = 0;
        _originCipher = InboundBufferPool.Rent();
        if (handoff.Ciphertext.Length > _originCipher.Length)
        {
            InboundBufferPool.Return(_originCipher);
            _originCipher = new byte[handoff.Ciphertext.Length];
        }

        _originCipherOut = InboundBufferPool.Rent();
        if (handoff.Ciphertext.Length > 0)
        {
            handoff.Ciphertext.CopyTo(_originCipher, 0);
            _originCipherLength = handoff.Ciphertext.Length;
        }

        if (handoff.Plaintext.Length > 0)
        {
            handoff.Plaintext.CopyTo(_originRead, 0);
            _originPlainLength = handoff.Plaintext.Length;
        }

        _kernel.PrepareDescriptor(originFd);
        _origin = originFd;
        _originInterest = ReadInterest;
        if (!_kernel.RegisterRead(originFd))
        {
            _kernel.Close(originFd);
            _origin = -1;
            _originInterest = 0;
            _originHandshakePending = false;
            _clientReadParked = false;
            Drop();
            return;
        }

        _kernel.Attach(this, _client, originFd);
        _originHandshakePending = false;
        _clientReadParked = false;

        if (_tlsRead is not null)
        {
            ReadClientTls();
        }
        else
        {
            ReadClient();
        }

        UpdateInterest();
    }

    /// <summary>
    ///     True when the detached origin handshake is one the inline record layer can carry: TLS 1.3 with an AES-GCM
    ///     suite, and record buffers that fit the small-object-heap ceiling.
    /// </summary>
    internal static bool IsSupportedOriginTlsHandoff(H1InlineOriginTlsHandoff handoff,
        out H1InlineHandoffReason failureReason)
    {
        if (handoff.Protocol != SslProtocols.Tls13
            || handoff.Keys.IsTls12
            || handoff.Keys.Suite is not (TlsAeadSuite.Aes128Gcm or TlsAeadSuite.Aes256Gcm))
        {
            failureReason = H1InlineHandoffReason.RequiresRewrite;
            return false;
        }

        if (handoff.Ciphertext.Length > TlsCipherBufferBytes || handoff.Plaintext.Length > ReadBufferBytes)
        {
            failureReason = H1InlineHandoffReason.BodyTooLarge;
            return false;
        }

        failureReason = H1InlineHandoffReason.None;
        return true;
    }

    /// <summary>Handles a failed origin-TLS dial on the shard thread by returning the untouched client to the session path.</summary>
    internal void OnOriginTlsDialFailed(H1InlineHandoffReason reason = H1InlineHandoffReason.OriginUnavailable)
    {
        _originHandshakePending = false;
        _clientReadParked = false;
        if (_client < 0)
        {
            return;
        }

        HandOff(reason);
    }

    private void DisposeOriginTls()
    {
        if (Interlocked.Exchange(ref _originTlsDisposed, 1) != 0)
        {
            return;
        }

        _originTlsRead?.Dispose();
        _originTlsWrite?.Dispose();

        if (_originCipher is not null)
        {
            InboundBufferPool.Return(_originCipher);
            _originCipher = null;
        }

        if (_originCipherOut is not null)
        {
            InboundBufferPool.Return(_originCipherOut);
            _originCipherOut = null;
        }

        _originTlsRead = null;
        _originTlsWrite = null;
        _originCipherLength = 0;
        _originCipherOffset = 0;
        _originPlainLength = 0;
        _originTlsPendingCipherLength = 0;
        _originTlsPendingCipherOffset = 0;
    }

    /// <summary>
    ///     Re-dials the origin and replays the buffered request when that is provably safe: the request is idempotent,
    ///     it has not been replayed yet, and no response byte has reached the client. Any other case leaves the pair
    ///     to close, which is what the session path does for a non-repeatable request.
    /// </summary>
    private bool TryReplayOnFreshOrigin()
    {
        if (_retriedOrigin || !_requestIdempotent || _originResponseStarted || !_requestPending
            || _requestBodyStreaming || _requestHeadSent)
        {
            // A streamed request is no longer contiguous in one buffer, so it cannot be replayed from the slab.
            return false;
        }

        if (TryDialOriginNow() != OriginDialOutcome.Dialed)
        {
            return false;
        }

        _retriedOrigin = true;

        // The request bytes are still in the buffer they were sent from, so the replay is a straight re-send.
        _toOriginOffset = 0;
        FlushToOrigin();
        UpdateInterest();
        return true;
    }

    private void CompleteResponse()
    {
        _bodyMode = H1InlineBodyMode.None;
        _requestPending = false;

        // A request body that is no longer streaming but was not fully consumed (the client stopped short, or a TLS
        // record carried bytes past Content-Length) leaves the connection in an unknown framing state, so it cannot
        // be reused for a keep-alive request. A body that is still streaming continues to be pumped; the connection
        // is reusable once it finishes.
        var requestBodyIncomplete = _requestBodyAborted || (!_requestBodyStreaming && _requestBodyRemaining > 0);
        if (requestBodyIncomplete)
        {
            _clientCloseAfter = true;
        }
        else
        {
            _cleanClose = true;
        }

        if (!_requestBodyStreaming)
        {
            _requestBodyRemaining = 0;
            _requestBodyAborted = false;
            _requestHeadSent = false;
        }

        // A pipelined request parked the client's read bit while this response was outstanding; the exchange is over,
        // so the next request can be read again. When the request body was incomplete, keep the read parked so the
        // remaining body bytes are not parsed as a new request before the close.
        _clientReadParked = requestBodyIncomplete;

        // Same accounting the asynchronous relay writes, so an inline listener does not silently lose its requests.
        RecordExchange();

        // The response the pair owed has been delivered, so it no longer holds a drain open. A keep-alive connection
        // between requests is closed immediately by a drain rather than waited on, which is what stops an idle client
        // from consuming the whole drain deadline.
        SettleInFlight();

        if (_clientCloseAfter)
        {
            // Everything is queued; the send path closes once it drains.
            if (!HasPendingClientWrite)
            {
                CloseAfterDelivery();
            }

            return;
        }

        _awaitingInterimHead = false;
    }

    /// <summary>
    ///     Sends <paramref name="count" /> bytes to the client. The common case â€” the whole read fits in the socket
    ///     buffer â€” goes out directly from the origin read buffer with no copy. Only a short write stages the
    ///     remainder, because the read buffer is about to be reused for the next read.
    /// </summary>
    private void Send(byte[] buffer, int offset, int count)
    {
        if (count <= 0)
        {
            return;
        }

        _responseBytes += count;

        if (_tlsWrite is not null)
        {
            SendTls(buffer, offset, count);
            return;
        }

        // A previous batch must drain before anything new is written, or the client would see bytes out of order.
        if (_toClientLength > _toClientOffset)
        {
            FlushToClient();
            if (_toClientLength > _toClientOffset)
            {
                Fail();
                return;
            }
        }

        var result = _kernel.Send(_client, buffer.AsSpan(offset, count), _kernel.SendFlags);
        var outcome = ClassifySend(result.Count, count, result.Error);
        if (outcome == H1InlineIoOutcome.Complete)
        {
            // Fully written: no copy, no queued state, and the interest recompute finds nothing to change.
            return;
        }

        if (outcome == H1InlineIoOutcome.Fatal)
        {
            Drop();
            return;
        }

        var sent = outcome == H1InlineIoOutcome.Retry ? 0 : (int)result.Count;

        // Partial: stage the rest so the read buffer is free for the next read, and arm a writable interest for the
        // remainder.
        var pending = count - sent;
        Buffer.BlockCopy(buffer, offset + sent, _clientWrite, 0, pending);
        _toClientLength = pending;
        _toClientOffset = 0;
        UpdateInterest();
    }

    private void FlushToOrigin()
    {
        if (_originTlsWrite is not null)
        {
            FlushToOriginTls();
            return;
        }

        var source = _toOriginBuffer;
        while (_toOriginOffset < _toOriginLength)
        {
            var result = _kernel.Send(_origin, source.AsSpan(_toOriginOffset, _toOriginLength - _toOriginOffset),
                _kernel.SendFlags);
            switch (ClassifySend(result.Count, _toOriginLength - _toOriginOffset, result.Error))
            {
                case H1InlineIoOutcome.Complete:
                case H1InlineIoOutcome.Partial:
                    _toOriginOffset += (int)result.Count;
                    continue;
                case H1InlineIoOutcome.Retry:
                    return;
                default:
                    Drop();
                    return;
            }
        }
    }

    /// <summary>
    ///     Encrypts the staged request into TLS records and sends them to the origin, mirroring
    ///     <see cref="FlushToClientTls" /> for the origin direction.
    /// </summary>
    private void FlushToOriginTls()
    {
        while (true)
        {
            if (_originTlsPendingCipherLength > _originTlsPendingCipherOffset)
            {
                var remaining = _originTlsPendingCipherLength - _originTlsPendingCipherOffset;
                var result = _kernel.Send(_origin,
                    _originCipherOut.AsSpan(_originTlsPendingCipherOffset, remaining), _kernel.SendFlags);
                switch (ClassifySend(result.Count, remaining, result.Error))
                {
                    case H1InlineIoOutcome.Complete:
                    case H1InlineIoOutcome.Partial:
                        _originTlsPendingCipherOffset += (int)result.Count;
                        if (_originTlsPendingCipherLength > _originTlsPendingCipherOffset)
                        {
                            return;
                        }

                        _originTlsPendingCipherLength = 0;
                        _originTlsPendingCipherOffset = 0;
                        break;
                    case H1InlineIoOutcome.Retry:
                        return;
                    default:
                        Drop();
                        return;
                }
            }

            if (_toOriginOffset >= _toOriginLength)
            {
                return;
            }

            var chunk = Math.Min(_toOriginLength - _toOriginOffset, TlsRecordProtector.MaxPlaintext);
            var written = _originTlsWrite!.Protect(23, _toOriginBuffer.AsSpan(_toOriginOffset, chunk),
                _originCipherOut);
            _toOriginOffset += chunk;
            _originTlsPendingCipherLength = written;
            _originTlsPendingCipherOffset = 0;
        }
    }

    private void FlushToClient()
    {
        if (_tlsWrite is not null)
        {
            FlushToClientTls();
            return;
        }

        while (_toClientOffset < _toClientLength)
        {
            var remaining = _toClientLength - _toClientOffset;
            var result = _kernel.Send(_client, _clientWrite.AsSpan(_toClientOffset, remaining), _kernel.SendFlags);
            switch (ClassifySend(result.Count, remaining, result.Error))
            {
                case H1InlineIoOutcome.Complete:
                case H1InlineIoOutcome.Partial:
                    _toClientOffset += (int)result.Count;
                    continue;
                case H1InlineIoOutcome.Retry:
                    return;
                default:
                    Drop();
                    return;
            }
        }
    }

    /// <summary>
    ///     The origin answered something the inline relay cannot frame after the request was already spent, so the
    ///     pair cannot go back to the session path. Answer the client and close rather than mis-frame.
    /// </summary>
    private void Fail()
    {
        var status = "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
        if (_tlsWrite is not null)
        {
            var written = _tlsWrite.Protect(23, status, _tlsCipherOut);
            _kernel.Send(_client, _tlsCipherOut.AsSpan(0, written), _kernel.SendFlags);
        }
        else
        {
            _kernel.Send(_client, status, _kernel.SendFlags);
        }

        // The exchange ended without a usable origin response, so record it as a failure rather than losing it.
        _responseStatus = 502;
        _exchangeError = nameof(Abstractions.Diagnostics.ForwarderError.Other);
        Drop();
    }

    private bool HasPendingClientWrite =>
        _toClientLength > _toClientOffset
        || _tlsPendingCipherLength > _tlsPendingCipherOffset
        || _tlsPlainOffset < _tlsPlainEnd;

    // ---- TLS client leg ----------------------------------------------------

    private void ReadClientTls()
    {
        if (_originHandshakePending)
        {
            return;
        }

        if (!EnsurePlaintext())
        {
            return;
        }

        if (_plainLength == 0)
        {
            return;
        }

        var head = H1FlatWireRelay.TryScanRequestHead(_clientRead.AsSpan(0, _plainLength));
        if (head.Kind == H1FlatHeadKind.Fallback)
        {
            HandOff(H1InlineHandoffReason.ProtocolError);
            return;
        }

        if (head.Kind == H1FlatHeadKind.NeedMore)
        {
            // DecryptBufferedRecords refuses to append a record once the plaintext buffer cannot hold its full
            // plaintext, so an incomplete head can stall below ReadBufferBytes. Hand off only when that guard is
            // actually blocking a buffered record; a complete large head that is still arriving must stay inline.
            if (_decryptGuardStalled)
            {
                HandOff(H1InlineHandoffReason.SplitHead);
            }

            return;
        }

        if (!RequestIsRelayable(head, _plainLength))
        {
            return;
        }

        if (_origin < 0)
        {
            var outcome = TryDialOriginNow(ResolveOriginTlsHost(head, _plainLength));
            if (outcome == OriginDialOutcome.Failed)
            {
                HandOff(H1InlineHandoffReason.OriginUnavailable);
                return;
            }

            if (outcome == OriginDialOutcome.Pending)
            {
                return;
            }
        }

        ConsumeClientRequestTls(head);
    }

    private bool EnsurePlaintext()
    {
        if (!DecryptBufferedRecords())
        {
            return false;
        }

        // Always try to drain the socket, so a request head split across TLS records completes even when
        // an earlier record already produced some plaintext.
        while (true)
        {
            CompactCipher();
            if (_cipherLength >= _clientCipher!.Length)
            {
                if (_plainLength > 0)
                {
                    return true;
                }

                HandOff(H1InlineHandoffReason.ProtocolError);
                return false;
            }

            var result = _kernel.Recv(_client, _clientCipher.AsSpan(_cipherLength), _kernel.RecvFlags);
            if (result.Count > 0)
            {
                _cipherLength += (int)result.Count;
                if (!DecryptBufferedRecords())
                {
                    return false;
                }

                if (_plainLength > 0)
                {
                    return true;
                }

                continue;
            }

            if (result.Count == 0)
            {
                if (_plainLength > 0)
                {
                    return true;
                }

                Drop();
                return false;
            }

            if (H1InlineErrors.IsRetry(result.Error))
            {
                return _plainLength > 0;
            }

            Drop();
            return false;
        }
    }

    private void CompactCipher()
    {
        if (_cipherOffset == 0)
        {
            return;
        }

        var remaining = _cipherLength - _cipherOffset;
        if (remaining > 0)
        {
            Buffer.BlockCopy(_clientCipher!, _cipherOffset, _clientCipher!, 0, remaining);
        }

        _cipherLength = remaining;
        _cipherOffset = 0;
    }

    private bool DecryptBufferedRecords()
    {
        _decryptGuardStalled = false;
        while (_cipherLength - _cipherOffset >= TlsRecordProtector.HeaderLength)
        {
            var recordLength = (_clientCipher![_cipherOffset + 3] << 8) | _clientCipher[_cipherOffset + 4];
            if (recordLength > TlsRecordProtector.MaxCiphertext)
            {
                Drop();
                return false;
            }

            var total = TlsRecordProtector.HeaderLength + recordLength;
            if (_cipherLength - _cipherOffset < total)
            {
                break;
            }

            // Leave the remaining ciphertext buffered when the plaintext buffer already holds a complete head (or
            // enough of one to consume); the caller will consume it and come back for the rest.
            var maxPlaintext = Math.Max(0, recordLength - TlsRecordOverhead(_tlsRead!));
            if (_plainLength > 0 && _plainLength + maxPlaintext > ReadBufferBytes)
            {
                _decryptGuardStalled = true;
                break;
            }

            var recordStart = _cipherOffset;
            var result = _tlsRead!.TryUnprotect(_clientCipher.AsSpan(recordStart, total));
            _cipherOffset += total;
            if (!result.Success)
            {
                Drop();
                return false;
            }

            if (result.ContentType != 23)
            {
                if (result.ContentType == 21)
                {
                    // A TLS alert (close_notify or fatal) is terminal. The streaming path drops it, and a pre-stream
                    // alert must match so a request record coalesced with close_notify in one read drops inline
                    // instead of being handed back to the session path.
                    Drop();
                    return false;
                }

                // A post-handshake control record (KeyUpdate, etc.) is not application data; the session path
                // owns that state machine, so hand the connection back.
                HandOff(H1InlineHandoffReason.ProtocolError);
                return false;
            }

            if (result.ContentLength > 0)
            {
                if (_plainLength + result.ContentLength > ReadBufferBytes)
                {
                    HandOff(H1InlineHandoffReason.BodyTooLarge);
                    return false;
                }

                _clientCipher.AsSpan(recordStart + result.ContentOffset, result.ContentLength)
                    .CopyTo(_clientRead.AsSpan(_plainLength));
                _plainLength += result.ContentLength;
            }
        }

        return true;
    }

    private void ConsumeClientRequestTls(in H1FlatRequestHead head)
    {
        CaptureAccessLogRequest(head);
        var total = head.HeadLength + (head.ContentLength < 0 ? 0 : (int)head.ContentLength);
        if (head.ContentLength > 0 && total > _plainLength)
        {
            BeginStreamingExchangeTls(head);
            return;
        }

        if (total > _plainLength)
        {
            HandOff(H1InlineHandoffReason.PartialBody);
            return;
        }

        var remaining = _plainLength - total;
        if (remaining == 0)
        {
            _plainLength = 0;
            BeginExchange(head, total);
            return;
        }

        // A pipelined request follows this one in the same plaintext buffer. The request bytes must stay valid for
        // the origin send (and a possible replay), so build them into the staging buffer before moving the next
        // request to the front of _clientRead. Building first is what keeps the head's offsets pointing at this
        // request rather than the one that follows it.
        var buffer = BuildRequestForOrigin(head, total, out var sendLength, stage: true);
        Buffer.BlockCopy(_clientRead, total, _clientRead, 0, remaining);
        _plainLength = remaining;
        BeginExchange(head, total, buffer, sendLength);
    }

    /// <summary>
    ///     Starts a TLS-client exchange whose Content-Length body is not fully decrypted yet. The head and the
    ///     plaintext already decrypted leave in one send; the remaining records are decrypted and forwarded one at a
    ///     time by <see cref="PumpRequestBodyTls" />.
    /// </summary>
    private void BeginStreamingExchangeTls(in H1FlatRequestHead head)
    {
        // A Host substitution can grow the head, so the initial body prefix is capped to what still fits the staging
        // buffer alongside the edited head. Any plaintext left over stays in _clientRead for the pump to forward.
        var stagedHost = EffectiveHostOverride(head);
        var stripConnection = _stripConnectionForOrigin && head.ConnectionLineOffset >= 0;
        var editedHeadLength = H1InlineOriginHead.Length(head, head.HeadLength, stagedHost, stripConnection);
        var maxInitialBody = ReadBufferBytes - editedHeadLength;
        var initialBody = Math.Min(_plainLength - head.HeadLength, maxInitialBody);
        var consume = head.HeadLength + initialBody;
        var remaining = _plainLength - consume;
        var buffer = BuildRequestForOrigin(head, consume, out var sendLength, stage: remaining > 0);
        if (remaining > 0)
        {
            Buffer.BlockCopy(_clientRead, consume, _clientRead, 0, remaining);
        }

        _plainLength = remaining;
        _requestBodyRemaining = head.ContentLength - initialBody;
        _requestBodyStreaming = _requestBodyRemaining > 0;
        _requestBodyAborted = false;
        BeginExchange(head, head.HeadLength + (int)head.ContentLength, buffer, sendLength);
        _requestHeadSent = true;
    }

    private void SendTls(byte[] buffer, int offset, int count)
    {
        if (HasPendingClientWrite)
        {
            FlushToClientTls();
            if (HasPendingClientWrite)
            {
                Fail();
                return;
            }
        }

        _tlsPlainBuffer = buffer;
        _tlsPlainOffset = offset;
        _tlsPlainEnd = offset + count;
        FlushToClientTls();
    }

    private void FlushToClientTls()
    {
        while (true)
        {
            if (_tlsPendingCipherLength > _tlsPendingCipherOffset)
            {
                var remaining = _tlsPendingCipherLength - _tlsPendingCipherOffset;
                var result = _kernel.Send(_client, _tlsCipherOut.AsSpan(_tlsPendingCipherOffset, remaining),
                    _kernel.SendFlags);
                switch (ClassifySend(result.Count, remaining, result.Error))
                {
                    case H1InlineIoOutcome.Complete:
                    case H1InlineIoOutcome.Partial:
                        _tlsPendingCipherOffset += (int)result.Count;
                        if (_tlsPendingCipherLength > _tlsPendingCipherOffset)
                        {
                            StageRemainingTlsPlaintext();
                            return;
                        }

                        _tlsPendingCipherLength = 0;
                        _tlsPendingCipherOffset = 0;
                        break;
                    case H1InlineIoOutcome.Retry:
                        StageRemainingTlsPlaintext();
                        return;
                    default:
                        Drop();
                        return;
                }
            }

            if (_tlsPlainOffset >= _tlsPlainEnd)
            {
                return;
            }

            // Seal as many records as fit in the ciphertext buffer before one send. A full record is at most
            // HeaderLength + MaxCiphertext bytes, so the check below guarantees Protect cannot overflow.
            var cipherLength = 0;
            while (_tlsPlainOffset < _tlsPlainEnd)
            {
                if (_tlsCipherOut!.Length - cipherLength
                    < TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext)
                {
                    break;
                }

                var chunk = Math.Min(_tlsPlainEnd - _tlsPlainOffset, TlsRecordProtector.MaxPlaintext);
                var written = _tlsWrite!.Protect(23, _tlsPlainBuffer.AsSpan(_tlsPlainOffset, chunk),
                    _tlsCipherOut.AsSpan(cipherLength));
                _tlsPlainOffset += chunk;
                cipherLength += written;
            }

            _tlsPendingCipherLength = cipherLength;
            _tlsPendingCipherOffset = 0;
        }
    }

    /// <summary>
    ///     Copies any plaintext not yet sealed into <see cref="_clientWrite" /> before returning to the caller, whose
    ///     source buffer may be reused for the next read. Mirrors the cleartext <see cref="Send" /> staging rule.
    /// </summary>
    private void StageRemainingTlsPlaintext()
    {
        var remaining = _tlsPlainEnd - _tlsPlainOffset;
        if (remaining <= 0 || ReferenceEquals(_tlsPlainBuffer, _clientWrite))
        {
            return;
        }

        Buffer.BlockCopy(_tlsPlainBuffer, _tlsPlainOffset, _clientWrite, 0, remaining);
        _tlsPlainBuffer = _clientWrite;
        _tlsPlainOffset = 0;
        _tlsPlainEnd = remaining;
    }

    private void HandOff(H1InlineHandoffReason reason)
    {
        _originHandshakePending = false;
        ReleaseOriginTlsClient();
        LastHandoffReason = reason;
        if (_tlsRead is not null)
        {
            HandOffTls(reason);
            return;
        }

        HandOffCleartext(reason);
    }

    private void HandOffTls(H1InlineHandoffReason reason)
    {
        Interlocked.Increment(ref H1InlineCounters.Handoffs);
        var originTls = _originTlsRead is not null;
        ReleaseOriginTlsClient();
        _originHandshakePending = false;
        _clientReadParked = false;
        DisposeOriginTls();
        var client = _client;
        var origin = _origin;
        _client = -1;
        _origin = -1;
        _kernel.Detach(this, client, origin);
        if (origin >= 0)
        {
            _kernel.Release(origin);
            if (originTls)
            {
                ClearLinger(origin);
            }

            _kernel.Close(origin);
        }

        if (client >= 0)
        {
            _kernel.Release(client);
        }

        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            ProxyServer.TransferInlineAdmissionToSessionPath(_server);
        }

        var cipher = new byte[_cipherLength - _cipherOffset];
        if (cipher.Length > 0)
        {
            Buffer.BlockCopy(_clientCipher!, _cipherOffset, cipher, 0, cipher.Length);
        }

        var plain = new byte[_plainLength];
        if (plain.Length > 0)
        {
            Buffer.BlockCopy(_clientRead, 0, plain, 0, plain.Length);
        }

        _tlsKeysTransferred = true;
        var handoff = new H1InlineTlsHandoff(
            new TlsTrafficKeys(_tlsRead!, _tlsWrite!, _tlsRead!.IsTls12, _tlsRead.Suite),
            cipher, plain, _tlsProtocol, _tlsCipherSuite);
        ReleaseBuffers();
        _server.QueueInlineTlsHandOff(_target.EndPoint, client, handoff, reason);
    }

    /// <summary>
    ///     Returns the untouched client descriptor to the session path. Only reached before any request byte was
    ///     consumed, so the session relay reads the stream from its first byte.
    /// </summary>
    private void HandOffCleartext(H1InlineHandoffReason reason)
    {
        // Inline's own counter: the shared flat counter measures the asynchronous relay's handoffs, and a test that
        // asserts it stayed at zero must not be perturbed by this path declining a connection.
        Interlocked.Increment(ref H1InlineCounters.Handoffs);
        var client = _client;
        var origin = _origin;
        _client = -1;
        _origin = -1;

        // Explicit descriptors: the fields are already cleared, so a detach that read them would otherwise leave both
        // table entries behind.
        _kernel.Detach(this, client, origin);
        if (origin >= 0)
        {
            // The origin pair is finished with, so its registration goes with it before the descriptor is closed.
            _kernel.Release(origin);
            _kernel.Close(origin);
        }

        // The client outlives this shard: the session path now owns the descriptor. Its registration has to go first,
        // because a filter the kernel already holds survives the close and the next descriptor to take that number â€”
        // possibly the session path's own â€” would have its readiness delivered to this shard instead.
        if (client >= 0)
        {
            _kernel.Release(client);
        }

        // The admission slot passes to the session handler, which releases it when it returns. Only the inline share of
        // the count moves, so a drain stops treating this connection as inline work without ever decrementing the
        // global cap twice â€” and marking it released here keeps a later Close from doing so as well.
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            ProxyServer.TransferInlineAdmissionToSessionPath(_server);
        }

        ReleaseBuffers();
        _server.QueueInlineHandOff(_target.EndPoint, client, reason);
    }
}

