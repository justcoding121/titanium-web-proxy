using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Quic;

/// <summary>
/// Stream and connection flow control, plus reassembly for CRYPTO and STREAM.
/// A limit that does not increase is ignored. Reset and stop-sending are reported once.
/// </summary>
internal sealed class QuicFlow
{
    internal const ulong FlowControlError = 0x03;

    internal const ulong StreamLimitError = 0x04;

    internal const ulong StreamStateError = 0x05;

    internal const ulong FinalSizeError = 0x06;

    internal const ulong CryptoBufferExceeded = 0x0d;

    internal const int ReassemblyCap = 16384;

    // Application bytes in flight above the congestion window. The peer's advertised windows still bound it.
    // 256 KiB lets a 256 KiB body and a duplex upload share one window once slow start passes 64 KiB.
    // This is a byte limit, not a buffer: packet copies stay small.
    // A 16 KiB Darwin cap was measured against the shared UDP receive buffer. It did not stop the
    // cross-repeat loss spiral and it cut a 256 KiB body, so every platform uses this cap.
    internal const int ApplicationFlightCap = 256 * 1024;

    /// <summary>1-RTT bytes one connection may have in flight.</summary>
    internal static int OneRttFlightCap => ApplicationFlightCap;

    /// <summary>
    /// Bytes one stream may queue that no frame has taken before its reader parks. The bound is on the reader that refills the
    /// queue, never on the write: a parked reader can only be slow, while the last write of a response carries <c>FIN</c> and has
    /// nothing after it that a wait could be released by.
    /// </summary>
    internal const int SendDrainMarkBytes = 256 * 1024;

    /// <summary>The reader is not parked.</summary>
    internal const byte DrainOpen = 0;

    /// <summary>The reader is parked, waiting for a pass to frame the bytes it already queued.</summary>
    internal const byte DrainAwaiting = 1;

    /// <summary>Local receive window advertised in transport parameters and again by each <c>MAX_DATA</c> / <c>MAX_STREAM_DATA</c>. Kept inside the 4 MiB socket receive buffer.</summary>
    internal const ulong ReceiveWindowBytes = 2UL << 20;

    /// <summary>Half of <see cref="ReceiveWindowBytes"/>. Kept for callers that still name the midpoint.</summary>
    internal const long ReceiveWindowHalfBytes = (long)(ReceiveWindowBytes / 2);

    /// <summary>
    /// Credit is staged once the unread remainder drops below three quarters of the window, so
    /// <c>MAX_DATA</c> / <c>MAX_STREAM_DATA</c> leave before the peer has drained half of what was advertised.
    /// </summary>
    internal const long ReceiveCreditRefreshAt = (long)(ReceiveWindowBytes / 4 * 3);

    private readonly CryptoLevel _initialCrypto = new();

    private readonly CryptoLevel _handshakeCrypto = new();

    private readonly Dictionary<ulong, StreamFlow> _streams = [];

    // Streams that still owe send work, in the order they first owed it. TakeReady, Flush, HasReady and PendingBytes walk this
    // list instead of the whole map, so the cost of a pass follows the work and not the number of streams the connection has
    // ever carried. A stream joins it when it has bytes to send and leaves it when it has none.
    private readonly List<StreamFlow> _sending = [];

    // Streams whose reader is parked at the send-drain mark. The reader is the bound, never the write: a parked reader can only
    // be slow, while a write that waits is the one carrying FIN and has nothing after it that could release it.
    private readonly List<StreamFlow> _drainParked = [];

    // Parks a pass released that the connection has not dispatched yet. The connection turns each into one write signal, so a
    // parked reader wakes on the pass that framed its bytes, on the pool item the connection already uses for completions.
    private readonly List<SendDrainWait> _drainReady = [];

    // Set when room to send opened while a reader was parked at the mark. The listener then sends in that turn instead of waiting
    // out max_ack_delay, which is the pass that frames the parked reader's bytes and so the pass that releases it. This is the wake
    // the previous attempt lacked: the acknowledgement path calls NoteSendRoomOpened where it already computes that it freed room.
    private bool _sendDrainPending;

    // How many streams currently hold more unframed bytes than the mark. Published so the relay's per-slice check is one volatile
    // read and no gate: zero, which is every connection whose responses fit a window, means the reader cannot be over the mark and
    // nothing needs to be parked.
    private int _drainOverMark;

    // Streams this endpoint has closed, with what closed them. A late duplicate STREAM or RESET_STREAM frame for one of these
    // is checked against the record instead of reopening the stream, which is what keeps RFC 9000 section 4.5 (a final size
    // never changes, and a stream never reopens).
    private readonly Dictionary<ulong, FinalSize> _retired = [];

    private readonly Queue<ulong> _retiredOrder = [];

    // The highest contiguous evicted sequence, plus one, for each of the four stream kinds.
    private readonly ulong[] _retiredFloor = new ulong[4];

    // Enough to cover the reordering window of a sender that is still holding a stream's frames, and small enough that a
    // connection at tens of thousands of requests per second does not pay for the history.
    internal const int RetiredLimit = 4096;

    // Every stream byte the application has consumed, over the life of the connection. A retired stream leaves the map, so the
    // connection window cannot be computed from the map: this total only grows.
    private ulong _consumedAll;

    private readonly List<Outgoing> _readyScratch = [];

    // Streams that have become readable, read-closed, or reset since the last drain, in the order it happened. The reader wake
    // used to wake every stream the connection carried on every datagram: at concurrency 64 on one shared origin connection that
    // was 64 parked readers resumed per datagram, about 2.5 million thread-pool work items a second for 8.5 thousand requests a
    // second. A stream joins this list the first time a datagram makes it worth a look and leaves it on the next drain.
    private readonly List<ulong> _wake = [];

    // Peer-initiated streams, in the order a STREAM, RESET_STREAM, or STOP_SENDING frame first opened them.
    // Eager AcceptInboundStreamAsync does not use this queue. The queue itself is created on the first peer open.
    private Queue<ulong>? _peerOpened;

    // Completed client-initiated bidirectional streams, scrubbed and ready to rebind. Capped so a long
    // connection does not keep every shell it has ever retired.
    private const int ShellCap = 64;

    private StreamFlow?[] _shells = new StreamFlow?[8];

    private int _shellCount;

    /// <summary>Scrubbed client-initiated bidirectional shells waiting for the next stream id.</summary>
    internal int PooledClientBidiShells => _shellCount;

    private ulong _nextLocalBidi;

    private ulong _nextLocalUni;

    private ulong _nextRemoteBidi;

    private ulong _nextRemoteUni;

    private bool _client;

    private ulong _peerMaxData;

    private ulong _peerBidiLocal;

    private ulong _peerBidiRemote;

    private ulong _peerUni;

    private ulong _peerMaxBidi;

    private ulong _peerMaxUni;

    private ulong _localMaxData;

    private ulong _localBidiLocal;

    private ulong _localBidiRemote;

    private ulong _localUni;

    private ulong _localMaxBidi;

    private ulong _localMaxUni;

    // The last MAX_STREAMS value staged for the peer. It starts equal to the transport parameter, so the
    // handshake stays the advertised initial limit and a later frame is sent only when the limit rises.
    private ulong _sentLocalBidi;

    private ulong _sentLocalUni;

    private ulong _initialLocalBidi;

    private ulong _initialLocalUni;

    // Retired peer streams not yet folded into the advertised MAX_STREAMS limit. A busy connection
    // advertises a batch instead of one frame (and one datagram) per finished stream.
    private ulong _pendingRetiredBidi;

    private ulong _pendingRetiredUni;

    private ulong _peerOpenedBidi;

    private ulong _peerOpenedUni;

    private ulong _dataSent;

    private ulong _dataReceived;

    internal bool SendBlocked { get; private set; }

    internal int ResetsDelivered { get; private set; }

    internal int StopsDelivered { get; private set; }

    internal byte? FirstDelivered { get; private set; }

    internal int ReceivedCount
    {
        get
        {
            int count = 0;
            foreach (StreamFlow stream in _streams.Values)
            {
                count += stream.Receive.Held;
            }

            return count;
        }
    }
    internal byte[] Received
    {
        get
        {
            int count = ReceivedCount;
            if (count == 0)
            {
                return [];
            }

            var all = new byte[count];
            int offset = 0;
            // Dictionary<T>.ValueCollection.Enumerator is a struct. Select would allocate on this copy.
            Dictionary<ulong, StreamFlow>.ValueCollection.Enumerator streams = _streams.Values.GetEnumerator();
            while (streams.MoveNext())
            {
                StreamFlow stream = streams.Current;
                offset += stream.Receive.CopyTo(stream.Receive.Base, all.AsSpan(offset));
            }

            return all;
        }
    }

    internal void SetLocal(QuicTransportParameters parameters, bool client)
    {
        _client = client;
        _localMaxData = parameters.InitialMaxData;
        _localBidiLocal = parameters.InitialMaxStreamDataBidiLocal;
        _localBidiRemote = parameters.InitialMaxStreamDataBidiRemote;
        _localUni = parameters.InitialMaxStreamDataUni;
        _localMaxBidi = parameters.InitialMaxStreamsBidi;
        _localMaxUni = parameters.InitialMaxStreamsUni;
        _initialLocalBidi = _localMaxBidi;
        _initialLocalUni = _localMaxUni;
        _sentLocalBidi = _localMaxBidi;
        _sentLocalUni = _localMaxUni;
    }

    internal void SetPeer(QuicTransportParameters parameters)
    {
        _peerMaxData = parameters.InitialMaxData;
        _peerBidiLocal = parameters.InitialMaxStreamDataBidiLocal;
        _peerBidiRemote = parameters.InitialMaxStreamDataBidiRemote;
        _peerUni = parameters.InitialMaxStreamDataUni;
        // A limit that does not increase is ignored, including a transport parameter that arrives after a MAX_STREAMS frame.
        if (parameters.InitialMaxStreamsBidi > _peerMaxBidi)
        {
            _peerMaxBidi = parameters.InitialMaxStreamsBidi;
        }

        if (parameters.InitialMaxStreamsUni > _peerMaxUni)
        {
            _peerMaxUni = parameters.InitialMaxStreamsUni;
        }

        Flush();
    }

    /// <summary>Returns every pooled block once the connection is gone.</summary>
    internal void Discard()
    {
        foreach (StreamFlow stream in _streams.Values)
        {
            stream.Retire();
        }

        _sending.Clear();
        _streams.Clear();
        _retired.Clear();
        _retiredOrder.Clear();
        _initialCrypto.Discard();
        _handshakeCrypto.Discard();
        for (int i = 0; i < _shellCount; i++)
        {
            _shells[i]?.Retire();
            _shells[i] = null;
        }

        _shellCount = 0;
    }

    /// <param name="streamId">The stream the bytes belong to.</param>
    /// <param name="data">The bytes to append to the stream's send buffer.</param>
    /// <param name="blocked">Whether the peer's credit did not cover every byte that was queued.</param>
    /// <param name="finish">
    /// Requests the end of the stream in the same call. The flag is set before any frame is framed, so the last byte of
    /// <paramref name="data"/> leaves with <c>FIN</c> set inside one STREAM frame in one packet instead of a separate
    /// zero-length STREAM frame once the write has already been sent. A write the peer's credit only partly covers keeps the
    /// request, and the FIN then rides the last byte whenever that byte is finally credited and framed.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int Queue(ulong streamId, ReadOnlySpan<byte> data, out bool blocked, bool finish = false)
    {
        blocked = false;
        if (data.IsEmpty || !CanSend(streamId))
        {
            blocked = true;
            SendBlocked = true;
            return 0;
        }

        StreamFlow stream = Open(streamId);
        if (stream.LocalSendClosed)
        {
            blocked = false;
            SendBlocked = false;
            return 0;
        }

        int pendingBefore = stream.Send.Pending;
        stream.Send.Write(data);
        if (finish)
        {
            // Set before the frame pass, so StageReady's last-byte check sees it and seals one STREAM frame with FIN.
            stream.FinishRequested = true;
        }

        AddSending(stream);

        // The write ended in the same call that closed the stream, or the peer had already ended it. Nothing is left to send
        // when the credit covers the bytes, so the stream can retire here.
        Flush();
        blocked = stream.Send.Pending > 0;
        SendBlocked = blocked;
        ConsiderRetirement(streamId, stream);
        return pendingBefore + data.Length - stream.Send.Pending;
    }

    /// <summary>
    /// Queues bytes that were copied outside the connection gate. The send buffer adopts <paramref name="rented"/>
    /// and returns it to the pool when the bytes have been framed. Every path, including a rejected write, returns the array.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int QueueOwned(ulong streamId, byte[] rented, int length, out bool blocked, bool finish = false)
    {
        blocked = false;
        if (rented is null)
        {
            blocked = true;
            SendBlocked = true;
            return 0;
        }

        if (length <= 0 || length > rented.Length || !CanSend(streamId))
        {
            ArrayPool<byte>.Shared.Return(rented);
            blocked = true;
            SendBlocked = true;
            return 0;
        }

        StreamFlow stream = Open(streamId);
        if (stream.LocalSendClosed)
        {
            ArrayPool<byte>.Shared.Return(rented);
            blocked = false;
            SendBlocked = false;
            return 0;
        }

        int pendingBefore = stream.Send.Pending;
        stream.Send.Adopt(rented, length);
        if (finish)
        {
            stream.FinishRequested = true;
        }

        AddSending(stream);
        Flush();
        blocked = stream.Send.Pending > 0;
        SendBlocked = blocked;
        ConsiderRetirement(streamId, stream);
        return pendingBefore + length - stream.Send.Pending;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool TryExtendReadWindow(ulong streamId, long consumed, out ulong streamLimit, out ulong connectionLimit)
    {
        streamLimit = 0;
        connectionLimit = 0;
        if (consumed <= 0 || !_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            return false;
        }

        ulong end = (ulong)consumed;
        if (end <= stream.AppConsumed)
        {
            return false;
        }

        _consumedAll += end - stream.AppConsumed;
        stream.AppConsumed = end;

        // Bytes the application already read no longer need a pooled block, so the ring holds
        // the window rather than every byte the stream has ever received.
        stream.Receive.Release((long)end);

        const ulong window = ReceiveWindowBytes;
        ulong refresh = (ulong)ReceiveCreditRefreshAt;
        bool streamTight = stream.ReceiveLimit <= end || stream.ReceiveLimit - end < refresh;
        ulong consumedAll = _consumedAll;

        bool connectionTight = _localMaxData <= consumedAll || _localMaxData - consumedAll < refresh;
        if (!streamTight && !connectionTight)
        {
            // The window is not tight, so no credit is staged. A stream that is finished still retires here.
            ConsiderRetirement(streamId, stream);
            return false;
        }

        streamLimit = end + window;
        if (streamLimit < stream.ReceiveLimit)
        {
            streamLimit = stream.ReceiveLimit;
        }

        connectionLimit = consumedAll + window;
        if (connectionLimit < _localMaxData)
        {
            connectionLimit = _localMaxData;
        }

        // The credit is staged first, from the live stream's own limit, because the retirement below would drop the stream
        // that Grant looks up to raise the limit. The caller stages MAX_STREAM_DATA from the values returned here.
        bool raised = streamLimit > stream.ReceiveLimit || connectionLimit > _localMaxData;
        ConsiderRetirement(streamId, stream);
        return raised;
    }

    internal bool RaiseSend(ulong? maxData, ulong? streamId, ulong? maxStreamData)
    {
        if (maxData is ulong data && data > _peerMaxData)
        {
            _peerMaxData = data;
        }

        if (streamId is ulong id && maxStreamData is ulong streamLimit)
        {
            if (ReceiveOnly(id) || (LocallyInitiated(id) && !_streams.ContainsKey(id)))
            {
                return false;
            }

            // The peer's stream may have retired on this side: the FIN went out and the peer's FIN was read. There is nothing
            // left to send, so the credit is dropped rather than reopening the stream.
            if (!_streams.TryGetValue(id, out StreamFlow? stream))
            {
                return true;
            }

            if (streamLimit > stream.SendLimit)
            {
                stream.SendLimit = streamLimit;
            }

            AddSending(stream);
        }

        Flush();
        SendBlocked = PendingBytes() > 0;
        return true;
    }

    internal bool Grant(ulong streamId, ulong streamLimit, ulong connectionLimit)
    {
        if (connectionLimit > _localMaxData)
        {
            _localMaxData = connectionLimit;
        }

        // The stream may have retired in the same call that reported the credit: its last byte was read and both directions
        // are closed. The credit that was just returned still names it, so the limit is raised on the record instead of
        // reopening the stream, which would undo the retirement.
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            if (_retired.TryGetValue(streamId, out FinalSize gone))
            {
                _retired[streamId] = gone.WithLimit(streamLimit);
            }

            return false;
        }

        stream.RaiseReceiveLimit(streamLimit);

        return true;
    }

    internal ulong PeerMaxBidirectional => _peerMaxBidi;

    internal ulong PeerMaxUnidirectional => _peerMaxUni;

    internal ulong SentMaxBidirectional => _sentLocalBidi;

    internal ulong SentMaxUnidirectional => _sentLocalUni;

    /// <summary>
    /// Applies a received MAX_STREAMS value. A value above <see cref="QuicFrameReader.MaxStreamsLimit"/> is a frame encoding error.
    /// A value that does not increase the limit is ignored: loss and reordering deliver an older frame after a newer one.
    /// </summary>
    internal bool RaisePeerStreams(bool unidirectional, ulong limit, out ulong error)
    {
        error = 0;
        if (limit > QuicFrameReader.MaxStreamsLimit)
        {
            error = QuicFrameReader.FrameEncodingError;
            return false;
        }

        if (unidirectional)
        {
            if (limit > _peerMaxUni)
            {
                _peerMaxUni = limit;
                PeerStreamCreditGeneration++;
            }
        }
        else if (limit > _peerMaxBidi)
        {
            _peerMaxBidi = limit;
            PeerStreamCreditGeneration++;
        }

        return true;
    }

    /// <summary>
    /// Moves on every `MAX_STREAMS` that raises a peer limit, so the session can tell a datagram that freed stream
    /// credit from one that did not and wake only the waiting opens. See `QuicConnectionSession.OpenLocalAsync`.
    /// </summary>
    internal long PeerStreamCreditGeneration { get; private set; }

    /// <summary>
    /// The MAX_STREAMS value a FIN on <paramref name="streamId"/> would advertise. The transport parameter stays the initial credit.
    /// Each retired peer stream adds one, so the cumulative limit is the initial value plus the number of retired streams, and it never falls.
    /// </summary>
    internal bool PreviewSendCloseCredit(ulong streamId, out ulong limit)
    {
        limit = 0;
        if ((streamId & 2) != 0
            || LocallyInitiated(streamId)
            || !_streams.TryGetValue(streamId, out StreamFlow? stream)
            || stream.Retired
            || stream.LocalSendClosed
            || (!stream.PeerFinished && !stream.Reset)
            || _localMaxBidi >= QuicFrameReader.MaxStreamsLimit
            || _localMaxBidi + _pendingRetiredBidi >= QuicFrameReader.MaxStreamsLimit)
        {
            return false;
        }

        ulong pending = _pendingRetiredBidi + 1;
        if (!ShouldAdvertiseStreams(_initialLocalBidi, pending, _sentLocalBidi, _peerOpenedBidi))
        {
            return false;
        }

        limit = _localMaxBidi + pending;
        if (limit > QuicFrameReader.MaxStreamsLimit)
        {
            limit = QuicFrameReader.MaxStreamsLimit;
        }

        return true;
    }

    /// <summary>
    /// A small initial limit (1–7) advertises on every retirement. A larger limit waits until a quarter of
    /// that limit has retired (capped at 32) or the peer has at most half of its original credit left.
    /// </summary>
    internal static bool ShouldAdvertiseStreams(ulong initial, ulong pending, ulong sent, ulong opened)
    {
        if (pending == 0)
        {
            return false;
        }

        ulong quarter = initial / 4;
        if (quarter < 1)
        {
            quarter = 1;
        }
        else if (quarter > 32)
        {
            quarter = 32;
        }

        if (pending >= quarter)
        {
            return true;
        }

        ulong remaining = sent > opened ? sent - opened : 0;
        return remaining <= initial / 2;
    }

    internal void NoteLocalSendClosed(ulong streamId)
    {
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || stream.LocalSendClosed)
        {
            return;
        }

        stream.LocalSendClosed = true;
        ConsiderRetirement(streamId, stream);
    }
    internal bool TryPeekMaxStreams(out bool unidirectional, out ulong limit)
    {
        if (_localMaxBidi > _sentLocalBidi)
        {
            unidirectional = false;
            limit = _localMaxBidi;
            return true;
        }

        if (_localMaxUni > _sentLocalUni)
        {
            unidirectional = true;
            limit = _localMaxUni;
            return true;
        }

        unidirectional = false;
        limit = 0;
        return false;
    }

    internal void CommitAdvertised(bool unidirectional, ulong limit)
    {
        if (unidirectional)
        {
            if (limit > _sentLocalUni)
            {
                _sentLocalUni = limit;
            }
        }
        else if (limit > _sentLocalBidi)
        {
            _sentLocalBidi = limit;
        }
    }

    internal bool PushCrypto(QuicPacketKind kind, ulong offset, ReadOnlySpan<byte> data, out ReadOnlySpan<byte> ready, out ulong error)
    {
        CryptoLevel level = kind == QuicPacketKind.Initial ? _initialCrypto : _handshakeCrypto;
        long before = level.Writer.End;
        ready = default;
        if (!level.Reassembly.Push(offset, data, CryptoBufferExceeded, level.Writer, out error))
        {
            return false;
        }

        ready = level.Writer.Advanced(before);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool AcceptStream(ulong streamId, ulong offset, ReadOnlySpan<byte> data, out ulong error, bool fin = false)
    {
        error = 0;
        ulong end = offset + (ulong)data.Length;
        if (end < offset)
        {
            error = QuicFrameReader.ProtocolViolation;
            return false;
        }

        // A duplicate frame for a stream this endpoint already retired is checked against the record it left behind and then
        // dropped. Reopening the stream would take a stream slot again and would let a retransmitted frame move the final size.
        if (SendOnly(streamId))
        {
            error = StreamStateError;
            return false;
        }

        if (!EnsureStream(streamId, end, fin, out error))
        {
            return error == 0;
        }

        // MAX_STREAMS counts streams the peer opens. A frame on a stream this endpoint already
        // opened, including one the fast path claimed before its first write was ingested, is not
        // a new peer stream. Charging it against the local inbound limit closed the connection with
        // STREAM_LIMIT_ERROR once the id passed that small credit.
        if (!PeerStreamAllowed(streamId, out error))
        {
            return false;
        }

        StreamFlow stream = OpenObserved(streamId);
        return AcceptInbound(streamId, stream, offset, data, end, fin, out error);
    }

    private bool EnsureStream(ulong streamId, ulong end, bool fin, out ulong error)
    {
        error = 0;
        if (_streams.ContainsKey(streamId))
        {
            return true;
        }

        if (IsRetired(streamId))
        {
            if (_retired.TryGetValue(streamId, out FinalSize retired)
                && (end > retired.Size || (fin && retired.Size != end)))
            {
                error = FinalSizeError;
                return false;
            }

            return false;
        }

        if (LocallyInitiated(streamId) && !AllocatedLocally(streamId))
        {
            // A frame for a local id this endpoint has not claimed is a peer error. An id the fast
            // path claimed is allocated, so it falls through and is opened below.
            error = StreamStateError;
            return false;
        }

        return true;
    }

    private bool AcceptInbound(ulong streamId, StreamFlow stream, ulong offset, ReadOnlySpan<byte> data, ulong end, bool fin, out ulong error)
    {
        error = 0;
        if (fin && ((stream.PeerFinished && stream.FinalSize != end) || end < stream.ReceivedEnd))
        {
            error = FinalSizeError;
            return false;
        }

        if (end > stream.ReceiveLimit || _dataReceived - stream.ReceivedEnd + end > _localMaxData)
        {
            error = FlowControlError;
            return false;
        }

        long deliveredBefore = stream.Receive.End;
        if (!stream.AcceptBytes(offset, data, FlowControlError, out error))
        {
            return false;
        }

        if (end > stream.ReceivedEnd)
        {
            _dataReceived = _dataReceived - stream.ReceivedEnd + end;
            stream.ReceivedEnd = end;
        }

        // A reader parked on this stream has something to read now. The test is the ring's own end, not the highest offset
        // received: a frame that fills a gap hands bytes over without moving ReceivedEnd. Only this stream is woken; see _wake.
        bool delivered = stream.Receive.End > deliveredBefore;
        if (delivered)
        {
            MarkWake(streamId);
            if (FirstDelivered is null)
            {
                FirstDelivered = stream.Receive.First();
            }
        }

        if (fin)
        {
            stream.PeerFinished = true;
            stream.FinalSize = end;
            // A parked read must see end-of-stream even when the FIN frame carried no new bytes.
            MarkWake(streamId);
            ConsiderRetirement(streamId, stream);
        }

        return true;
    }

    internal bool TryAllocateLocal(bool unidirectional, out ulong id) =>
        TryAllocate(unidirectional, local: true, out id);

    /// <summary>The next local bidirectional sequence (<c>0</c>, then <c>1</c>, …) this flow will allocate.</summary>
    internal ulong LocalBidirectionalAllocated => _nextLocalBidi;

    /// <summary>
    /// Advances the local bidirectional counter to ids already claimed outside the gate. Does not create stream entries;
    /// those appear on the first send or the first inbound frame.
    /// </summary>
    internal void CatchUpLocalBidirectional(ulong claimed)
    {
        if (claimed > _nextLocalBidi)
        {
            _nextLocalBidi = claimed;
        }
    }

    private bool AllocatedLocally(ulong streamId)
    {
        ulong sequence = streamId >> 2;
        bool uni = (streamId & 2) != 0;
        ulong next = uni ? _nextLocalUni : _nextLocalBidi;
        return sequence < next;
    }

    /// <summary>Bytes and terminal flags not yet copied out to the stream object. Does not advance the handoff point.</summary>
    internal void PeekDelivery(ulong streamId, out int available, out bool fin, out bool reset)
    {
        available = 0;
        fin = false;
        reset = false;
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            if (_retired.TryGetValue(streamId, out FinalSize gone))
            {
                fin = gone.Finished || gone.Reset;
                reset = gone.Reset;
            }
            else if (IsRetired(streamId))
            {
                fin = true;
            }

            return;
        }

        long pending = stream.Receive.End - stream.HandedOff;
        if (pending > 0)
        {
            available = pending > int.MaxValue ? int.MaxValue : (int)pending;
        }

        reset = stream.Reset;
        fin = DeliveryFinished(stream);
    }

    internal int NewlyDelivered(ulong streamId)
    {
        PeekDelivery(streamId, out int available, out _, out _);
        return available;
    }

    /// <summary>
    /// Copies the next contiguous bytes into <paramref name="destination"/> and drops them from the receive ring.
    /// <paramref name="fin"/> is set only once every contiguous byte has been taken.
    /// </summary>
    internal int TakeNewDelivery(ulong streamId, Span<byte> destination, out bool fin, out bool reset)
    {
        fin = false;
        reset = false;
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            if (_retired.TryGetValue(streamId, out FinalSize gone))
            {
                fin = gone.Finished || gone.Reset;
                reset = gone.Reset;
            }
            else if (IsRetired(streamId))
            {
                fin = true;
            }

            return 0;
        }

        int count = 0;
        if (!destination.IsEmpty && stream.HandedOff < stream.Receive.End)
        {
            count = stream.Receive.CopyTo(stream.HandedOff, destination);
            if (count > 0)
            {
                stream.HandedOff += count;
                stream.Receive.Release(stream.HandedOff);
            }
        }

        reset = stream.Reset;
        fin = DeliveryFinished(stream);
        return count;
    }

    private static bool DeliveryFinished(StreamFlow stream)
    {
        if (stream.HandedOff < stream.Receive.End)
        {
            return false;
        }

        if (stream.Reset)
        {
            return true;
        }

        return stream.PeerFinished && (ulong)stream.Receive.End >= stream.FinalSize;
    }

    internal bool TryAllocateRemote(bool unidirectional, out ulong id) =>
        TryAllocate(unidirectional, local: false, out id);

    /// <summary>
    /// Test hook. Moves a stream's receive side to <paramref name="offset"/>, as if the application had read that many bytes,
    /// so a test crosses a 2 GiB offset without moving 2 GiB. The window ahead of the offset is <paramref name="ahead"/> bytes.
    /// </summary>
    internal void FastForwardReceiveForTest(ulong streamId, long offset, ulong ahead)
    {
        StreamFlow stream = Open(streamId);
        stream.InOrder = (ulong)offset;
        stream.Incoming?.FastForward((ulong)offset);
        stream.Receive.FastForward(offset);
        _dataReceived = _dataReceived - stream.ReceivedEnd + (ulong)offset;
        _consumedAll = _consumedAll - stream.AppConsumed + (ulong)offset;
        stream.ReceivedEnd = (ulong)offset;
        stream.AppConsumed = (ulong)offset;
        stream.HandedOff = offset;
        stream.RaiseReceiveLimit((ulong)offset + ahead);
        if (_localMaxData < _dataReceived + ahead)
        {
            _localMaxData = _dataReceived + ahead;
        }
    }

    /// <summary>Test hook. Moves a stream's send side to <paramref name="offset"/> with <paramref name="ahead"/> bytes of credit.</summary>
    internal void FastForwardSendForTest(ulong streamId, long offset, ulong ahead)
    {
        StreamFlow stream = Open(streamId);
        long before = stream.Send.Credited;
        stream.Send.FastForward(offset);
        stream.SendLimit = (ulong)offset + ahead;
        _dataSent += (ulong)(offset - before);
        if (_peerMaxData < _dataSent + ahead)
        {
            _peerMaxData = _dataSent + ahead;
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int CopyDelivered(ulong streamId, long offset, Span<byte> destination)
    {
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || offset < 0 || destination.IsEmpty)
        {
            return 0;
        }

        return stream.Receive.CopyTo(offset, destination);
    }

    /// <summary>Contiguous delivered bytes at <paramref name="offset"/> that a reader could copy. Does not release them.</summary>
    internal int AvailableDelivered(ulong streamId, long offset)
    {
        if (offset < 0 || !_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            return 0;
        }

        long end = stream.Receive.End;
        if (offset < stream.Receive.Base || offset >= end)
        {
            return 0;
        }

        long count = end - offset;
        return count > int.MaxValue ? int.MaxValue : (int)count;
    }

    internal bool IsStreamReadClosed(ulong streamId, long offset)
    {
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || offset < stream.Receive.End)
        {
            if (!_streams.ContainsKey(streamId) && IsRetired(streamId))
            {
                // The stream retired after the application read it to the end. A later read is at EOF, which is what the
                // caller would have seen from the live stream. Below the contiguous watermark the record itself is gone.
                if (_retired.TryGetValue(streamId, out FinalSize gone))
                {
                    return gone.Reset || (gone.Finished && (ulong)offset >= gone.Size);
                }

                return true;
            }

            return false;
        }

        if (stream.Reset)
        {
            return true;
        }

        return stream.PeerFinished && (ulong)offset >= stream.FinalSize;
    }

    /// <summary>
    /// True when the peer reset this stream and every byte before the reset has already been copied.
    /// <paramref name="applicationError"/> is the RESET_STREAM application error code.
    /// </summary>
    internal bool TryGetPeerReset(ulong streamId, long offset, out long applicationError)
    {
        applicationError = 0;
        if (offset < 0)
        {
            return false;
        }

        if (!_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            if (_retired.TryGetValue(streamId, out FinalSize gone) && gone.Reset && (ulong)offset >= gone.Size)
            {
                applicationError = gone.ApplicationError;
                return true;
            }

            return false;
        }

        if (!stream.Reset || offset < stream.Receive.End)
        {
            return false;
        }

        applicationError = stream.ApplicationError;
        return true;
    }

    internal bool NoteReset(ulong streamId, ulong finalSize, ulong applicationError, out ulong error)
    {
        error = 0;
        if (SendOnly(streamId))
        {
            error = StreamStateError;
            return false;
        }

        // A reset that arrives after the stream retired is checked against the recorded final size and then dropped, which is
        // how RFC 9000 section 4.5 keeps a final size from moving. Reopening the stream would also take a stream slot again.
        if (!_streams.ContainsKey(streamId) && IsRetired(streamId))
        {
            if (_retired.TryGetValue(streamId, out FinalSize gone) && gone.Size != finalSize)
            {
                error = FinalSizeError;
                return false;
            }

            return true;
        }

        if (!PeerStreamAllowed(streamId, out error))
        {
            return false;
        }

        StreamFlow stream = OpenObserved(streamId);
        if (stream.Reset)
        {
            if (stream.FinalSize != finalSize)
            {
                error = FinalSizeError;
            }

            return error == 0;
        }

        if (finalSize < stream.ReceivedEnd)
        {
            error = FinalSizeError;
            return false;
        }

        stream.Reset = true;
        stream.FinalSize = finalSize;
        stream.ApplicationError = applicationError > long.MaxValue ? long.MaxValue : (long)applicationError;
        ResetsDelivered++;
        MarkWake(streamId);
        ConsiderRetirement(streamId, stream);
        return true;
    }

    internal bool NoteStopSending(ulong streamId, out ulong error) => NoteStopSending(streamId, 0, out error);

    internal bool NoteStopSending(ulong streamId, long applicationError, out ulong error)
    {
        error = 0;
        if (ReceiveOnly(streamId))
        {
            error = StreamStateError;
            return false;
        }

        // A stop-sending for a stream that already retired has nothing left to stop. Reopening it would take a slot back.
        // A local id the fast open path claimed but has not ingested yet is opened, so the stop is not a connection error.
        if (!_streams.ContainsKey(streamId) && (LocallyInitiated(streamId) || IsRetired(streamId)))
        {
            if (IsRetired(streamId))
            {
                return true;
            }

            if (!AllocatedLocally(streamId))
            {
                error = StreamStateError;
                return false;
            }
        }

        if (!PeerStreamAllowed(streamId, out error))
        {
            return false;
        }

        StreamFlow stream = OpenObserved(streamId);
        if (stream.StopSending)
        {
            return true;
        }

        stream.StopSending = true;
        stream.StopError = applicationError;
        StopsDelivered++;
        return true;
    }

    internal bool TryGetPeerStop(ulong streamId, out long applicationError)
    {
        applicationError = 0;
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || !stream.StopSending)
        {
            return false;
        }

        applicationError = stream.StopError;
        return true;
    }

    /// <summary>
    /// Drops anything not yet framed and closes the send side. The returned final size is every byte the
    /// application already queued, which is the size a <c>RESET_STREAM</c> must advertise: the peer may
    /// already have any prefix of it, and a smaller final size is a <c>FINAL_SIZE_ERROR</c>.
    /// </summary>
    internal bool TryAbandonSend(ulong streamId, out ulong finalSize)
    {
        finalSize = 0;
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || stream.LocalSendClosed)
        {
            return false;
        }

        finalSize = (ulong)stream.Send.End;
        stream.Send.Abandon();
        stream.LocalSendClosed = true;
        RemoveSending(stream);
        // A reader parked at the mark has nothing left to wait for: the queue it was bounded on is gone.
        ReleaseDrain(stream);
        RecomputeDrainPressure();
        ConsiderRetirement(streamId, stream);
        return true;
    }

    // A stream is retired when both of its directions are done and nothing is left to send. For a peer-initiated stream the
    // cumulative limit then grows by one from the transport parameter, which keeps about that many streams open at once and lets
    // a long-lived connection open a new stream for every one that closes. Either way the stream leaves the map once the
    // application has also read what arrived: the map is the set of live streams, not the set of streams the connection has
    // ever seen, and a stream the reader has not finished with is still live.
    //
    // A locally initiated stream matters here more than the credit does. An HTTP/3 client opens one request stream per request on
    // a connection it keeps, so without this the map grew by one stream per request for the life of the connection, and every
    // pass over it (TakeReady, Flush, HasReady, PendingBytes, the read-window sum) grew with it.
    private void ConsiderRetirement(ulong streamId, StreamFlow stream)
    {
        if (stream.Retired)
        {
            return;
        }

        bool receiveOnly = ReceiveOnly(streamId);
        bool sendDone = receiveOnly || stream.LocalSendClosed;
        bool receiveDone = SendOnly(streamId) || stream.PeerFinished || stream.Reset;
        if (!receiveDone || !sendDone)
        {
            return;
        }

        ReturnStreamCredit(streamId, stream);
        if (!ReadyToRetire(streamId, stream))
        {
            return;
        }

        stream.Retired = true;
        // A reader parked at the send-drain mark has no stream left to wait for. Releasing it here means a recycled shell never
        // carries an armed waiter into its next lease.
        ReleaseDrain(stream);
        _streams.Remove(streamId);
        RemoveSending(stream);
        Record(streamId, stream);
        if (!TryRecycle(stream))
        {
            stream.Retire();
        }
    }

    // Both directions are terminal, so the stream credit goes back now, as RFC 9000 section 4.6 describes: the peer may
    // open another stream while this one still holds bytes the application has not read.
    private void ReturnStreamCredit(ulong streamId, StreamFlow stream)
    {
        if (stream.CreditReturned)
        {
            return;
        }

        stream.CreditReturned = true;
        if (LocallyInitiated(streamId))
        {
            return;
        }

        if ((streamId & 2) != 0)
        {
            HoldPeerStreamCredit(unidirectional: true);
            return;
        }

        HoldPeerStreamCredit(unidirectional: false);
    }

    // The application still owns the bytes that arrived. A stream whose receive side was ended but not read stays in the
    // map until the reader has taken everything, so nothing is dropped out from under a read that is still coming. A
    // reset stream delivered nothing more to read, so it does not wait.
    private bool ReadyToRetire(ulong streamId, StreamFlow stream)
    {
        if (!SendOnly(streamId) && !stream.Reset && stream.AppConsumed < stream.FinalSize)
        {
            return false;
        }

        if (stream.Send.Pending > 0 || stream.Send.Ready > 0)
        {
            return false;
        }

        return true;
    }

    // The final size and how the stream closed, kept after the stream itself is gone, so a duplicate frame that arrives after the
    // retirement is answered from the record. The record is bounded. The floor below it only moves when retirements are
    // contiguous, so it never claims a stream this endpoint has not closed: a locally initiated stream that is still open at a
    // lower sequence must not be treated as closed.
    private void Record(ulong streamId, StreamFlow stream)
    {
        // Contiguous client bidi ids (0, 4, 8, …) are the steady state of one HTTP/3 connection.
        // The floor is the contiguous retired watermark. Only the newest tail, plus gaps and resets,
        // stay in the dictionary, so a long connection does not resize it once per request.
        // A frame for an id below the floor is still "retired" (it must not reopen). Its exact final
        // size is no longer stored: the peer was already told those streams are done. Active streams
        // and anything still above the floor keep the RFC 9000 final-size check.
        ulong sequence = (streamId >> 2) + 1;
        int kind = (int)(streamId & 3);
        if (sequence <= _retiredFloor[kind])
        {
            return;
        }

        _retired[streamId] = new FinalSize(stream.FinalSize, stream.Reset, stream.PeerFinished, stream.ReceiveLimit, stream.ApplicationError);
        if (sequence != _retiredFloor[kind] + 1)
        {
            _retiredOrder.Enqueue(streamId);
            TrimRetired();
            return;
        }

        ulong previous = _retiredFloor[kind];
        _retiredFloor[kind] = sequence;
        if (previous > 0)
        {
            ForgetContiguousTail(kind, previous);
        }

        AbsorbRetired(kind);
    }

    private void ForgetContiguousTail(int kind, ulong previousSequence)
    {
        ulong previousId = ((previousSequence - 1) << 2) | (uint)kind;
        if (!_retired.TryGetValue(previousId, out FinalSize previous))
        {
            return;
        }

        // A reset can still be read after the stream leaves the live map. Keep it until the cap.
        if (previous.Reset)
        {
            _retiredOrder.Enqueue(previousId);
            TrimRetired();
            return;
        }

        _retired.Remove(previousId);
    }

    private void AbsorbRetired(int kind)
    {
        while (true)
        {
            ulong nextSequence = _retiredFloor[kind] + 1;
            ulong nextId = ((nextSequence - 1) << 2) | (uint)kind;
            if (!_retired.ContainsKey(nextId))
            {
                return;
            }

            ulong previous = _retiredFloor[kind];
            _retiredFloor[kind] = nextSequence;
            if (previous > 0)
            {
                ForgetContiguousTail(kind, previous);
            }
        }
    }

    private void TrimRetired()
    {
        while (_retiredOrder.Count > RetiredLimit)
        {
            ulong old = _retiredOrder.Dequeue();
            int kind = (int)(old & 3);
            ulong floor = _retiredFloor[kind];
            ulong tailId = floor == 0 ? ulong.MaxValue : ((floor - 1) << 2) | (uint)kind;
            if (old == tailId)
            {
                continue;
            }

            _retired.Remove(old);
        }
    }

    private bool IsRetired(ulong streamId) =>
        _retired.ContainsKey(streamId) || (streamId >> 2) < _retiredFloor[(int)(streamId & 3)];

    /// <summary>The number of streams still in the table. A connection that reuses streams stays near the credit it advertises.</summary>
    internal int LiveStreamCount => _streams.Count;

    /// <summary>The number of streams the connection still owes send work on.</summary>
    internal int SendingStreamCount
    {
        get
        {
            PruneSending();
            return _sending.Count;
        }
    }

    /// <summary>Test hook. The number of retired stream records kept.</summary>
    internal int RetiredStreamsRecorded => _retired.Count;

    // Streams that still have send work. A stream joins once and leaves when nothing is left, so the cost of TakeReady, Flush,
    // HasReady and PendingBytes follows the streams that are sending and not the streams the connection has carried.
    private void AddSending(StreamFlow stream)
    {
        if (stream.Send.Pending <= 0 && stream.Send.Ready <= 0)
        {
            RemoveSending(stream);
            return;
        }

        if (!stream.InSending)
        {
            stream.InSending = true;
            _sending.Add(stream);
        }
    }

    private void RemoveSending(StreamFlow stream)
    {
        if (!stream.InSending)
        {
            return;
        }

        stream.InSending = false;
        for (int i = 0; i < _sending.Count; i++)
        {
            if (ReferenceEquals(_sending[i], stream))
            {
                // RemoveAt keeps the order the streams joined in, which is the order the first bytes of each go out.
                _sending.RemoveAt(i);
                return;
            }
        }
    }

    // Records that a stream a reader may be parked on changed. The id joins the wake list once and leaves on the next drain.
    private void MarkWake(ulong streamId)
    {
        if (_streams.TryGetValue(streamId, out StreamFlow? stream) && !stream.WakeQueued)
        {
            stream.WakeQueued = true;
            _wake.Add(streamId);
        }
    }

    /// <summary>
    /// Takes the streams that became readable since the last drain, so the caller wakes only the readers that have work.
    /// An empty result costs one length check and no allocation.
    /// </summary>
    internal void DrainWake(List<ulong> destination)
    {
        if (_wake.Count == 0)
        {
            return;
        }

        for (int i = 0; i < _wake.Count; i++)
        {
            ulong id = _wake[i];
            if (_streams.TryGetValue(id, out StreamFlow? stream))
            {
                stream.WakeQueued = false;
            }

            destination.Add(id);
        }

        _wake.Clear();
    }

    private void PruneSending()
    {
        // Forward compaction, so the order the streams joined in is kept: the first stream to have bytes is the first framed.
        int write = 0;
        for (int read = 0; read < _sending.Count; read++)
        {
            StreamFlow stream = _sending[read];
            if (stream.Retired || (stream.Send.Pending == 0 && stream.Send.Ready == 0))
            {
                stream.InSending = false;
                continue;
            }

            if (write != read)
            {
                _sending[write] = stream;
            }

            write++;
        }

        if (write < _sending.Count)
        {
            _sending.RemoveRange(write, _sending.Count - write);
        }
    }

    private bool LocallyInitiated(ulong streamId) => _client ? (streamId & 1) == 0 : (streamId & 1) == 1;

    private bool SendOnly(ulong streamId) => (streamId & 2) != 0 && LocallyInitiated(streamId);

    private bool ReceiveOnly(ulong streamId) => (streamId & 2) != 0 && !LocallyInitiated(streamId);

    /// <summary>Puts unframed bytes back at the front of the stream's ready region.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void ReturnReady(ulong streamId, ulong offset)
    {
        if (_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            stream.Send.Rewind((long)offset);

            // The refused bytes are ready again, so the stream owes send work once more. It may have left the send list when
            // the previous pass framed everything it had.
            AddSending(stream);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool TryFinishOffset(ulong streamId, out ulong offset)
    {
        offset = 0;
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            return true;
        }

        if (stream.Send.Pending > 0 || stream.Send.Ready > 0)
        {
            stream.FinishRequested = true;
            return false;
        }

        offset = (ulong)stream.Send.Credited;
        return true;
    }

    internal bool FinishPending(ulong streamId) =>
        _streams.TryGetValue(streamId, out StreamFlow? stream) && stream.FinishRequested && stream.Send.Pending == 0;

    /// <summary>
    /// Records that room to send opened: an acknowledgement freed congestion window, or the peer raised a send limit. While a
    /// reader is parked at the mark, the latch makes the listener send in this turn instead of waiting out <c>max_ack_delay</c>,
    /// which is the pass that frames the parked reader's bytes and so the pass that releases it.
    /// </summary>
    internal void NoteSendRoomOpened()
    {
        if (_drainParked.Count > 0)
        {
            _sendDrainPending = true;
        }
    }

    /// <summary>True once after room to send opened while a reader was parked.</summary>
    internal bool TakeSendDrainPending()
    {
        if (!_sendDrainPending)
        {
            return false;
        }

        _sendDrainPending = false;
        return true;
    }

    /// <summary>
    /// Parks this stream's reader at the send-drain mark. False when nothing is parked: the stream is gone, a park is already
    /// outstanding, or the bytes queued and not yet framed are below the mark, which is the common case.
    /// </summary>
    internal bool TryParkSendDrain(ulong streamId, DateTimeOffset now, out ValueTask pending)
    {
        pending = default;
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || stream.DrainState != DrainOpen)
        {
            return false;
        }

        if (stream.Send.DrainLevel < SendDrainMarkBytes)
        {
            return false;
        }

        SendDrainWait wait = stream.Drain ??= new SendDrainWait();
        if (!wait.TryArm())
        {
            return false;
        }

        stream.DrainState = DrainAwaiting;
        stream.DrainSince = now;
        stream.DrainFramedAtPark = stream.Send.Framed;
        _drainParked.Add(stream);
        pending = wait.Pending;
        return true;
    }

    /// <summary>
    /// Releases every park this pass can serve. A park is served once the bytes the reader queued have fallen back under the mark,
    /// which is exactly what a pass that the acknowledgement made possible does by framing them, or once the park is older than
    /// <paramref name="stale"/>, so a wake this pass did not raise costs one probe timeout rather than a hang. Called under the
    /// connection gate, so the completion rides the write-signal batch the pass dispatches anyway.
    /// </summary>
    /// <remarks>
    /// The condition is progress, never the arrival of room. Releasing on room alone would free a reader whose bytes a pass could
    /// not frame, and the reader would queue another slice straight back past the mark: a spin paid for by every acknowledgement,
    /// with the bound no longer bounding anything.
    /// </remarks>
    internal void CollectSendDrains(DateTimeOffset now, TimeSpan stale)
    {
        int count = _drainParked.Count;
        if (count == 0)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            StreamFlow stream = _drainParked[i];
            if (stream.DrainState != DrainAwaiting)
            {
                continue;
            }

            // The packer's cursor moving means a pass had room and framed bytes for this stream: the credit, congestion window or
            // stream limit that was missing arrived. Comparing a monotone cursor cannot spin, because a pass with no room frames
            // nothing and leaves it alone.
            bool framed = stream.Send.Framed > stream.DrainFramedAtPark;
            bool expired = stale > TimeSpan.Zero && now - stream.DrainSince >= stale;
            if (!framed && !expired)
            {
                continue;
            }

            ReleaseDrain(stream);
        }

        PruneDrains();
    }

    private void ReleaseDrain(StreamFlow stream)
    {
        stream.DrainState = DrainOpen;
        if (stream.Drain is SendDrainWait wait && wait.IsArmed)
        {
            _drainReady.Add(wait);
        }
    }

    /// <summary>
    /// The earliest moment a park must be released on, or null when no reader is parked. The connection publishes it as its own
    /// deadline, so the loop wakes for a park the send path could not serve.
    /// </summary>
    internal DateTimeOffset? SendDrainDeadline(TimeSpan stale)
    {
        if (_drainParked.Count == 0 || stale <= TimeSpan.Zero)
        {
            return null;
        }

        DateTimeOffset? earliest = null;
        for (int i = 0; i < _drainParked.Count; i++)
        {
            StreamFlow stream = _drainParked[i];
            if (stream.DrainState != DrainAwaiting)
            {
                continue;
            }

            DateTimeOffset due = stream.DrainSince + stale;
            if (earliest is null || due < earliest.Value)
            {
                earliest = due;
            }
        }

        return earliest;
    }

    /// <summary>
    /// Fails every park. A closed connection has no reader that could be served slowly, so every park completes with
    /// <paramref name="error"/> in the caller's own turn.
    /// </summary>
    internal void FailAllSendDrains(Exception error)
    {
        if (_drainParked.Count == 0)
        {
            return;
        }

        for (int i = 0; i < _drainParked.Count; i++)
        {
            StreamFlow stream = _drainParked[i];
            if (stream.DrainState == DrainAwaiting)
            {
                stream.DrainState = DrainOpen;
                stream.Drain?.Fail(error);
            }
        }

        _drainParked.Clear();
        _sendDrainPending = false;
    }

    /// <summary>Fails one stream's park, for the reset and stop-sending paths that end a send side.</summary>
    internal void FailSendDrain(ulong streamId, Exception? error)
    {
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || stream.DrainState != DrainAwaiting)
        {
            return;
        }

        stream.DrainState = DrainOpen;
        if (error is null)
        {
            if (stream.Drain is SendDrainWait released && released.IsArmed)
            {
                _drainReady.Add(released);
            }
        }
        else
        {
            stream.Drain?.Fail(error);
        }

        PruneDrains();
    }

    /// <summary>True while this stream's reader is parked, so a caller builds the abort exception only when it is needed.</summary>
    internal bool HasSendDrain(ulong streamId) =>
        _streams.TryGetValue(streamId, out StreamFlow? stream) && stream.DrainState == DrainAwaiting;

    /// <summary>True while a reader is parked at the mark, so a pass knows whether it owes a release at all.</summary>
    internal bool HasParkedSendDrains => _drainParked.Count > 0;

    /// <summary>
    /// True when some stream on this connection holds more unframed bytes than the mark, which is the only case a relay's reader can
    /// be over the mark. Read without the gate: zero means the reader has nothing to wait for, and it is the answer for every
    /// connection whose responses fit a window.
    /// </summary>
    internal bool OverSendDrainMark => Volatile.Read(ref _drainOverMark) > 0;

    /// <summary>Bytes <paramref name="streamId"/> queued that no frame has taken yet. Zero for a stream that is gone.</summary>
    internal int SendDrainLevel(ulong streamId) =>
        _streams.TryGetValue(streamId, out StreamFlow? stream) ? stream.Send.DrainLevel : 0;

    /// <summary>Test hook. Bytes queued and not yet counted against the peer's limits, which is the old park's predicate.</summary>
    internal int StreamPendingForTest(ulong streamId) =>
        _streams.TryGetValue(streamId, out StreamFlow? stream) ? stream.Send.Pending : 0;

    /// <summary>The parks a pass released, appended in the order they were served. Emptied by the take.</summary>
    internal void TakeSendDrains(List<SendDrainWait> destination)
    {
        if (_drainReady.Count == 0)
        {
            return;
        }

        for (int i = 0; i < _drainReady.Count; i++)
        {
            destination.Add(_drainReady[i]);
        }

        _drainReady.Clear();
    }

    private void PruneDrains()
    {
        int write = 0;
        for (int read = 0; read < _drainParked.Count; read++)
        {
            StreamFlow stream = _drainParked[read];
            if (stream.DrainState != DrainAwaiting)
            {
                continue;
            }

            if (write != read)
            {
                _drainParked[write] = stream;
            }

            write++;
        }

        if (write < _drainParked.Count)
        {
            _drainParked.RemoveRange(write, _drainParked.Count - write);
        }
    }

    /// <summary>
    /// Whether this endpoint has already closed its send side of <paramref name="streamId"/>, either on the live stream or on the
    /// record a retired stream leaves behind. A completion request that follows a single-frame write (payload and FIN in one
    /// STREAM frame) then stages nothing, because the final size has already been sent and a second FIN would be a
    /// <c>FINAL_SIZE_ERROR</c> at the peer.
    /// </summary>
    internal bool IsSendClosed(ulong streamId) =>
        _streams.TryGetValue(streamId, out StreamFlow? stream)
            ? stream.LocalSendClosed
            : _retired.ContainsKey(streamId) || IsRetired(streamId);

    internal void ClearFinish(ulong streamId)
    {
        if (_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            stream.FinishRequested = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool HasReady()
    {
        for (int i = 0; i < _sending.Count; i++)
        {
            if (_sending[i].Send.Ready > 0)
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal IReadOnlyList<Outgoing> TakeReady()
    {
        // One list per flow, cleared on each call: the result is valid until the next call, and the one caller
        // (StageReady) finishes with it before then. A new list and its growing array per call was an allocation per datagram.
        List<Outgoing> ready = _readyScratch;
        ready.Clear();
        PruneSending();
        for (int i = 0; i < _sending.Count; i++)
        {
            StreamFlow stream = _sending[i];

            // Every byte below the hand-out cursor survived the previous frame, so its block can
            // go back to the pool. A rewind from the last attempt already moved that cursor down.
            stream.Send.Collect();

            int count = stream.Send.Ready;
            if (count == 0)
            {
                continue;
            }

            long offset = stream.Send.Framed;
            stream.Send.Frame(count);
            ready.Add(new Outgoing(stream.Id, stream.Send, offset, count));
        }

        // The pass just took bytes off these streams' queues, so the pressure a relay's reader reads has to follow. Republished here
        // rather than at the end of the drain: a rewind returns the bytes and the next pass sees them again.
        if (ready.Count > 0)
        {
            RecomputeDrainPressure();
        }

        return ready;
    }

    private bool CreditPending(StreamFlow stream)
    {
        ulong credited = (ulong)stream.Send.Credited;
        ulong streamRoom = stream.SendLimit > credited ? stream.SendLimit - credited : 0;
        ulong connectionRoom = _peerMaxData > _dataSent ? _peerMaxData - _dataSent : 0;
        if (streamRoom == 0 || connectionRoom == 0)
        {
            return false;
        }

        ulong room = streamRoom < connectionRoom ? streamRoom : connectionRoom;
        if ((ulong)stream.Send.Pending < room)
        {
            room = (ulong)stream.Send.Pending;
        }

        int take = (int)room;
        stream.Send.Credit(take);
        _dataSent += (ulong)take;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Flush()
    {
        for (int i = 0; i < _sending.Count; i++)
        {
            StreamFlow stream = _sending[i];
            if (stream.SendLimit == 0)
            {
                stream.SendLimit = PeerStreamLimit(stream.Id);
            }

            while (stream.Send.Pending > 0)
            {
                if (!CreditPending(stream))
                {
                    break;
                }
            }
        }

        RecomputeDrainPressure();
    }

    /// <summary>
    /// Republishes how many streams hold more unframed bytes than the mark. A relay asks this once per slice and, on a connection where
    /// nothing is over the mark, that is one volatile read and no gate.
    /// </summary>
    private void RecomputeDrainPressure()
    {
        int over = 0;
        for (int i = 0; i < _sending.Count; i++)
        {
            if (_sending[i].Send.DrainLevel >= SendDrainMarkBytes)
            {
                over++;
            }
        }

        Volatile.Write(ref _drainOverMark, over);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int PendingBytes()
    {
        int count = 0;
        for (int i = 0; i < _sending.Count; i++)
        {
            count += _sending[i].Send.Pending;
        }

        return count;
    }

    private ulong PeerStreamLimit(ulong streamId)
    {
        int low = (int)(streamId & 3);
        bool localBidi = _client ? low == 0 : low == 1;
        bool remoteBidi = _client ? low == 1 : low == 0;
        if (localBidi)
        {
            return _peerBidiRemote;
        }

        if (remoteBidi)
        {
            return _peerBidiLocal;
        }

        return _peerUni;
    }

    private bool TryAllocate(bool unidirectional, bool local, out ulong id)
    {
        ReadStreamCursor(unidirectional, local, out ulong next, out ulong limit);
        if (next >= limit)
        {
            id = 0;
            return false;
        }

        id = (next << 2) | (uint)StreamIdLowBits(unidirectional, local);
        Open(id);
        CommitStreamCursor(unidirectional, local, next);
        return true;
    }

    private void ReadStreamCursor(bool unidirectional, bool local, out ulong next, out ulong limit)
    {
        if (unidirectional && local)
        {
            next = _nextLocalUni;
            limit = _peerMaxUni;
            return;
        }

        if (unidirectional)
        {
            next = _nextRemoteUni;
            limit = _localMaxUni;
            return;
        }

        if (local)
        {
            next = _nextLocalBidi;
            limit = _peerMaxBidi;
            return;
        }

        next = _nextRemoteBidi;
        limit = _localMaxBidi;
    }

    private int StreamIdLowBits(bool unidirectional, bool local)
    {
        if (unidirectional && local)
        {
            return _client ? 2 : 3;
        }

        if (unidirectional)
        {
            return _client ? 3 : 2;
        }

        if (local)
        {
            return _client ? 0 : 1;
        }

        return _client ? 1 : 0;
    }

    private void CommitStreamCursor(bool unidirectional, bool local, ulong next)
    {
        ulong updated = next + 1;
        if (unidirectional && local)
        {
            _nextLocalUni = updated;
            return;
        }

        if (unidirectional)
        {
            _nextRemoteUni = updated;
            return;
        }

        if (local)
        {
            _nextLocalBidi = updated;
            return;
        }

        _nextRemoteBidi = updated;
    }

    private bool CanSend(ulong streamId)
    {
        if (_streams.ContainsKey(streamId))
        {
            return true;
        }

        return CanOpen(streamId, peer: true);
    }

    private bool CanOpen(ulong streamId, bool peer)
    {
        int low = (int)(streamId & 3);
        bool uni = low >= 2;
        ulong sequence = streamId >> 2;
        ulong limit;
        if (uni)
        {
            limit = peer ? _peerMaxUni : _localMaxUni;
        }
        else
        {
            limit = peer ? _peerMaxBidi : _localMaxBidi;
        }
        return sequence < limit;
    }

    /// <summary>
    /// A stream the peer is opening has to sit inside the <c>MAX_STREAMS</c> credit this endpoint advertised.
    /// A stream this endpoint opened, one it already has, or one it has retired does not.
    /// </summary>
    private bool PeerStreamAllowed(ulong streamId, out ulong error)
    {
        error = 0;
        if (_streams.ContainsKey(streamId) || IsRetired(streamId) || LocallyInitiated(streamId))
        {
            return true;
        }

        if (CanOpen(streamId, peer: false))
        {
            return true;
        }

        error = StreamLimitError;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private StreamFlow Open(ulong streamId)
    {
        if (_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            return stream;
        }

        stream = RentFlow(streamId);
        _streams.Add(streamId, stream);
        if (!LocallyInitiated(streamId))
        {
            if ((streamId & 2) != 0)
            {
                _peerOpenedUni++;
            }
            else
            {
                _peerOpenedBidi++;
            }
        }

        return stream;
    }

    private void HoldPeerStreamCredit(bool unidirectional)
    {
        if (unidirectional)
        {
            if (_localMaxUni >= QuicFrameReader.MaxStreamsLimit
                || _localMaxUni + _pendingRetiredUni >= QuicFrameReader.MaxStreamsLimit)
            {
                return;
            }

            _pendingRetiredUni++;
            if (ShouldAdvertiseStreams(_initialLocalUni, _pendingRetiredUni, _sentLocalUni, _peerOpenedUni))
            {
                ApplyPendingStreamCredit(ref _localMaxUni, ref _pendingRetiredUni);
            }

            return;
        }

        if (_localMaxBidi >= QuicFrameReader.MaxStreamsLimit
            || _localMaxBidi + _pendingRetiredBidi >= QuicFrameReader.MaxStreamsLimit)
        {
            return;
        }

        _pendingRetiredBidi++;
        if (ShouldAdvertiseStreams(_initialLocalBidi, _pendingRetiredBidi, _sentLocalBidi, _peerOpenedBidi))
        {
            ApplyPendingStreamCredit(ref _localMaxBidi, ref _pendingRetiredBidi);
        }
    }

    private static void ApplyPendingStreamCredit(ref ulong limit, ref ulong pending)
    {
        ulong room = QuicFrameReader.MaxStreamsLimit - limit;
        ulong grant = pending < room ? pending : room;
        limit += grant;
        pending -= grant;
    }

    private StreamFlow RentFlow(ulong streamId)
    {
        ulong receive = LocalStreamLimit(streamId);
        ulong send = PeerStreamLimit(streamId);
        if ((streamId & 3) == 0 && _shellCount > 0)
        {
            StreamFlow shell = _shells[--_shellCount]!;
            _shells[_shellCount] = null;
            shell.Rebind(streamId, receive, send);
            return shell;
        }

        return new StreamFlow(receive) { Id = streamId, SendLimit = send };
    }

    private bool TryRecycle(StreamFlow stream)
    {
        // Client-initiated bidirectional ids are 0, 4, 8, … A server request stream and a client
        // request stream are both that shape. Other kinds stay unpooled.
        if ((stream.Id & 3) != 0 || _shellCount >= ShellCap)
        {
            return false;
        }

        stream.Scrub();
        if (_shellCount == _shells.Length)
        {
            int next = Math.Min(ShellCap, _shells.Length * 2);
            Array.Resize(ref _shells, next);
        }

        _shells[_shellCount++] = stream;
        return true;
    }

    // A remote stream is queued once, when the first frame opens it. Local allocation does not.
    private StreamFlow OpenObserved(ulong streamId)
    {
        bool created = !_streams.ContainsKey(streamId);
        StreamFlow stream = Open(streamId);
        if (created && !LocallyInitiated(streamId))
        {
            (_peerOpened ??= new Queue<ulong>(4)).Enqueue(streamId);
        }

        return stream;
    }

    internal bool TryDequeuePeerOpened(out ulong streamId)
    {
        if (_peerOpened is null || _peerOpened.Count == 0)
        {
            streamId = 0;
            return false;
        }

        streamId = _peerOpened.Dequeue();
        return true;
    }

    private ulong LocalStreamLimit(ulong streamId)
    {
        int low = (int)(streamId & 3);
        bool localBidi = _client ? low == 0 : low == 1;
        bool remoteBidi = _client ? low == 1 : low == 0;
        if (localBidi)
        {
            return _localBidiLocal;
        }

        if (remoteBidi)
        {
            return _localBidiRemote;
        }

        return _localUni;
    }

    private sealed class CryptoLevel
    {
        internal QuicReassembly Reassembly { get; } = new(ReassemblyCap);

        internal QuicCryptoWriter Writer { get; } = new();

        internal void Discard()
        {
            Reassembly.Discard();
            Writer.Discard();
        }
    }

    private sealed class StreamFlow
    {
        internal StreamFlow(ulong receiveLimit)
        {
            ReceiveLimit = receiveLimit;
        }

        internal ulong Id;

        internal ulong SendLimit;

        internal ulong ReceiveLimit;

        /// <summary>Next in-order receive offset. The reassembly object exists only after a gap.</summary>
        internal ulong InOrder;

        internal void RaiseReceiveLimit(ulong limit)
        {
            if (limit <= ReceiveLimit)
            {
                return;
            }

            ReceiveLimit = limit;
            Incoming?.RaiseCap(CapFor(limit));
        }

        /// <summary>Drops buffers and flags so the shell can be pooled. The id is left for the caller to overwrite.</summary>
        internal void Scrub()
        {
            Send.ResetState();
            Receive.ResetState();
            Incoming?.Discard();
            Incoming = null;
            InOrder = 0;
            ReceivedEnd = 0;
            FinalSize = 0;
            AppConsumed = 0;
            HandedOff = 0;
            Reset = false;
            ApplicationError = 0;
            StopSending = false;
            StopError = 0;
            FinishRequested = false;
            LocalSendClosed = false;
            Retired = false;
            CreditReturned = false;
            PeerFinished = false;
            InSending = false;
            WakeQueued = false;
            DrainState = DrainOpen;
            DrainSince = default;
        }

        internal void Rebind(ulong id, ulong receiveLimit, ulong sendLimit)
        {
            Scrub();
            Id = id;
            ReceiveLimit = receiveLimit;
            SendLimit = sendLimit;
        }

        internal bool AcceptBytes(ulong offset, ReadOnlySpan<byte> data, ulong overflowError, out ulong error)
        {
            error = 0;
            if (Incoming is not null)
            {
                bool through = Incoming.Push(offset, data, overflowError, Receive, out error);
                if (through)
                {
                    InOrder = Incoming.Cursor;
                }

                return through;
            }

            if (data.IsEmpty)
            {
                return true;
            }

            ulong end = offset + (ulong)data.Length;
            if (end < offset)
            {
                error = QuicFrameReader.ProtocolViolation;
                return false;
            }

            if (end <= InOrder)
            {
                return true;
            }

            if (offset > InOrder)
            {
                int cap = CapFor(ReceiveLimit);
                if (offset - InOrder > (ulong)cap || data.Length > cap)
                {
                    error = overflowError;
                    return false;
                }

                Incoming = new QuicReassembly(cap);
                if (InOrder != 0)
                {
                    Incoming.FastForward(InOrder);
                }

                bool queued = Incoming.Push(offset, data, overflowError, Receive, out error);
                if (queued)
                {
                    InOrder = Incoming.Cursor;
                }

                return queued;
            }

            int skip = (int)(InOrder - offset);
            Receive.Write((long)InOrder, data[skip..]);
            InOrder = end;
            return true;
        }

        internal ulong ReceivedEnd;

        internal ulong FinalSize;

        internal ulong AppConsumed;

        /// <summary>Absolute offset already copied to the stream object. The ring does not keep those bytes.</summary>
        internal long HandedOff;

        internal bool Reset;

        /// <summary>Application error from the peer's RESET_STREAM. Zero until a reset arrives.</summary>
        internal long ApplicationError;

        internal bool StopSending;

        /// <summary>Application error from the peer's STOP_SENDING. Zero until that frame arrives.</summary>
        internal long StopError;

        internal bool FinishRequested;

        internal bool LocalSendClosed;

        internal bool Retired;

        /// <summary>True once the stream-count credit has gone back and a MAX_STREAMS may be staged for it.</summary>
        internal bool CreditReturned;

        internal bool PeerFinished;

        /// <summary>
        /// Send-drain gate. <see cref="QuicFlow.DrainOpen"/> until the stream's reader parks at
        /// <see cref="QuicFlow.SendDrainMarkBytes"/>, and <see cref="QuicFlow.DrainAwaiting"/> until a pass frames enough of the
        /// queued bytes for the level to fall back under the mark.
        /// </summary>
        internal byte DrainState;

        /// <summary>When the reader parked, so a park a whole probe timeout old is released rather than held.</summary>
        internal DateTimeOffset DrainSince;

        /// <summary>
        /// The packer's frame cursor when the reader parked. The park is released once it advances, which happens exactly when a pass
        /// had room to frame bytes: an acknowledgement freeing congestion window, or the peer raising a send limit. Comparing a
        /// monotone cursor also means a pass that framed nothing leaves the park alone, so the bound cannot spin.
        /// </summary>
        internal long DrainFramedAtPark;

        /// <summary>The one waiter this stream's reader parks on. Allocated on the first park and reused for the stream's life.</summary>
        internal SendDrainWait? Drain;

        /// <summary>True while this stream is on <see cref="QuicFlow._sending"/>.</summary>
        internal bool InSending;

        /// <summary>True while this stream is on the flow's wake list, so one datagram queues it once.</summary>
        internal bool WakeQueued;

        internal QuicSendBuffer Send { get; } = new();

        internal QuicReceiveRing Receive { get; } = new();

        internal QuicReassembly? Incoming;

        /// <summary>Returns every pooled block this stream holds. Called once, as the stream leaves the map.</summary>
        internal void Retire()
        {
            Send.Discard();
            Receive.Discard();
            Incoming?.Discard();
            Incoming = null;
        }

        // A sender that fills the window we advertised can leave every byte of it out of
        // order, so holding that much is normal rather than an attack. A smaller window
        // keeps the older, tighter bound.
        private static int CapFor(ulong receiveLimit)
        {
            if (receiveLimit <= (ulong)ReassemblyCap)
            {
                return ReassemblyCap;
            }

            return receiveLimit > int.MaxValue ? int.MaxValue : (int)receiveLimit;
        }
    }

    /// <summary>What a retired stream left behind: the size that closed it, how it closed, and its last advertised window.</summary>
    private readonly struct FinalSize(ulong size, bool reset, bool finished, ulong limit, long applicationError)
    {
        internal ulong Size { get; } = size;

        internal bool Reset { get; } = reset;

        internal bool Finished { get; } = finished;

        internal ulong Limit { get; } = limit;

        internal long ApplicationError { get; } = applicationError;

        internal FinalSize WithLimit(ulong limit) => new(Size, Reset, Finished, limit, ApplicationError);
    }
}

/// <summary>
/// One stream's send-drain park. The reader awaits this instead of a write, and the connection completes it from the same
/// write-signal batch that completes captured writes, so a park costs no rent and no extra pool item. It lives on the stream's
/// flow record and is reused for that stream's life, the way the reusable read and write operations are.
/// </summary>
internal sealed class SendDrainWait : IValueTaskSource
{
    private ManualResetValueTaskSourceCore<bool> _core;

    private int _armed;

    /// <summary>The await a reader parked on. Only valid while <see cref="IsArmed"/>.</summary>
    internal ValueTask Pending { get; private set; }

    /// <summary>True while a reader is parked on this waiter.</summary>
    internal bool IsArmed => Volatile.Read(ref _armed) != 0;

    /// <summary>Arms this waiter for one await. False when a park is already outstanding on it.</summary>
    internal bool TryArm()
    {
        if (Interlocked.CompareExchange(ref _armed, 1, 0) != 0)
        {
            Pending = default;
            return false;
        }

        Pending = new ValueTask(this, _core.Version);
        return true;
    }

    /// <summary>Completes a park. Safe to call more than once, and a no-op on a waiter nobody is parked on.</summary>
    internal void Succeed()
    {
        if (Interlocked.Exchange(ref _armed, 0) == 0)
        {
            return;
        }

        _core.RunContinuationsAsynchronously = true;
        _core.SetResult(true);
    }

    /// <summary>Fails a park, which is what a reset, an abort and a connection close do to it.</summary>
    internal void Fail(Exception error)
    {
        if (Interlocked.Exchange(ref _armed, 0) == 0)
        {
            return;
        }

        _core.RunContinuationsAsynchronously = true;
        _core.SetException(error);
    }

    void IValueTaskSource.GetResult(short token)
    {
        try
        {
            _core.GetResult(token);
        }
        finally
        {
            _core.Reset();
        }
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}

/// <summary>Bytes a STREAM frame still has to send, held as views over the stream's pooled blocks.</summary>
internal readonly struct Outgoing
{
    private readonly QuicSendBuffer _buffer;

    private readonly int _length;

    internal Outgoing(ulong streamId, QuicSendBuffer buffer, long offset, int length)
    {
        StreamId = streamId;
        _buffer = buffer;
        Offset = offset;
        _length = length;
    }

    internal ulong StreamId { get; }

    /// <summary>Absolute stream offset of the first byte this slice covers.</summary>
    internal long Offset { get; }

    internal int Length => _length;

    /// <summary>Bytes from <paramref name="at"/> up to the end of the block that holds it.</summary>
    internal int UntilBlockEnd(long at) => _buffer.UntilBlockEnd(at);

    internal ReadOnlySpan<byte> Slice(long at, int count) => _buffer.Read(at, count);

    /// <summary>Copies the ready bytes out. Used by tests and diagnostics, never by the send path.</summary>
    internal byte[] ToArray() => _buffer.ToArray(Offset, _length);
}

/// <summary>
/// Stream bytes the application wrote, held in pooled blocks until a STREAM frame frames them.
/// Flow control only moves a cursor, and a refused packer rewinds that cursor.
/// </summary>
internal sealed class QuicSendBuffer
{
    /// <summary>Largest stream slab. Bulk transfers grow to this. Tiny writes do not start here.</summary>
    internal const int BlockSize = 16 * 1024;

    internal const int SmallSlab = 1024;

    internal const int MidSlab = 4096;

    private readonly List<Block> _blocks = [];

    private long _framed;

    private long _credited;

    private long _end;

    /// <summary>Absolute offset of the next byte handed to a frame.</summary>
    internal long Framed => _framed;

    /// <summary>Absolute offset up to which bytes count against the peer's limits.</summary>
    internal long Credited => _credited;

    /// <summary>Absolute offset one past the last byte the application queued.</summary>
    internal long End => _end;

    /// <summary>Forgets bytes that have not been framed yet so a later pass cannot send them.</summary>
    internal void Abandon()
    {
        _framed = _end;
        _credited = _end;
    }

    internal int Pending => (int)(_end - _credited);

    /// <summary>
    /// Bytes the application queued that no frame has taken yet. This is what bounds the reader: it falls when the packer
    /// frames bytes onto the wire, which an acknowledgement and a congestion-window update both make possible, and it does
    /// not need the peer's flow-control credit to fall the way <see cref="Pending"/> does.
    /// </summary>
    internal int DrainLevel
    {
        get
        {
            long level = _end - _framed;
            return level <= 0 ? 0 : level > int.MaxValue ? int.MaxValue : (int)level;
        }
    }

    internal int Ready => (int)(_credited - _framed);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Write(ReadOnlySpan<byte> data)
    {
        // Blocks the frames have finished with go back to the pool before this write asks for more,
        // so a steady stream reuses them instead of renting a fresh set on every write.
        Collect();
        long at = _end;
        while (!data.IsEmpty)
        {
            int index = -1;
            if (_blocks.Count > 0)
            {
                Block tail = _blocks[^1];
                if (at < tail.Start + tail.Capacity)
                {
                    index = _blocks.Count - 1;
                }
            }

            if (index < 0)
            {
                int previous = _blocks.Count == 0 ? 0 : _blocks[^1].Capacity;
                long buffered = _blocks.Count == 0 ? 0 : at - _blocks[0].Start;
                int slab = SlabSize(data.Length, previous, buffered);
                _blocks.Add(new Block(ArrayPool<byte>.Shared.Rent(slab), at, slab));
                index = _blocks.Count - 1;
            }

            Block block = _blocks[index];
            int used = (int)(at - block.Start);
            int take = Math.Min(block.Capacity - used, data.Length);
            data[..take].CopyTo(block.Data.AsSpan(used, take));
            block.Length = used + take;
            _blocks[index] = block;
            data = data[take..];
            at += take;
        }

        _end = at;
    }

    /// <summary>
    /// Takes ownership of a buffer that was filled outside the connection gate, so the memcpy is not inside the lock.
    /// <paramref name="length"/> is the readable prefix; the rented array may be longer and is returned as a whole later.
    /// A tail slab that still has unused capacity is filled by copying instead. A new block at
    /// <see cref="End"/> would overlap that capacity, and the packer would send the unfilled tail as stream bytes.
    /// </summary>
    internal void Adopt(byte[] rented, int length)
    {
        Collect();
        if (_blocks.Count > 0)
        {
            Block tail = _blocks[^1];
            if (_end < tail.Start + tail.Capacity)
            {
                Write(rented.AsSpan(0, length));
                ArrayPool<byte>.Shared.Return(rented);
                return;
            }
        }

        long at = _end;
        var block = new Block(rented, at, rented.Length);
        block.Length = length;
        _blocks.Add(block);
        _end = at + length;
    }

    /// <summary>
    /// First slab is a power of two in [1 KiB, 16 KiB]. Later slabs grow 4 KiB then 16 KiB only once
    /// the stream is actually holding more than 1 KiB, so a 100-byte H3 frame does not memset 16 KiB.
    /// </summary>
    internal static int SlabSize(int needed, int previousCapacity, long buffered)
    {
        if (needed < 1)
        {
            needed = 1;
        }

        if (previousCapacity <= 0)
        {
            int clamped = needed < SmallSlab ? SmallSlab : (needed > BlockSize ? BlockSize : needed);
            return RoundUpPowerOfTwo(clamped);
        }

        if (buffered <= SmallSlab && needed <= previousCapacity)
        {
            return previousCapacity;
        }

        if (previousCapacity < MidSlab)
        {
            return MidSlab;
        }

        return BlockSize;
    }

    private static int RoundUpPowerOfTwo(int value)
    {
        int size = SmallSlab;
        while (size < value && size < BlockSize)
        {
            size <<= 1;
        }

        return size;
    }

    /// <summary>Test hook. Drops every held block and restarts the offsets at <paramref name="offset"/>.</summary>
    internal void FastForward(long offset)
    {
        Discard();
        _framed = offset;
        _credited = offset;
        _end = offset;
    }

    /// <summary>Marks bytes up to the end of the pending region as counted against flow control.</summary>
    internal void Credit(int count) => _credited += count;

    /// <summary>Hands the ready region to a frame and reports the offset it started at.</summary>
    internal void Frame(int count) => _framed += count;

    /// <summary>Puts bytes a frame refused back at the front of the ready region.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Rewind(long offset)    {
        if (_blocks.Count > 0 && offset < _framed && offset >= _blocks[0].Start)
        {
            _framed = offset;
        }
    }

    /// <summary>
    /// Returns blocks the frames no longer need. Once every written byte has been handed to a frame, the tail
    /// block goes back too: retransmission keeps its own copy, and a later write rents again.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Collect()
    {
        while (_blocks.Count > 0 && (_framed >= _end || _blocks[0].Start + _blocks[0].Capacity <= _framed))
        {
            ArrayPool<byte>.Shared.Return(_blocks[0].Data);
            _blocks.RemoveAt(0);
        }
    }

    internal int PooledBlockCount => _blocks.Count;

    internal int TailCapacity => _blocks.Count == 0 ? 0 : _blocks[^1].Capacity;

    internal int FirstCapacity => _blocks.Count == 0 ? 0 : _blocks[0].Capacity;

    internal void ResetState()
    {
        Discard();
        _framed = 0;
        _credited = 0;
        _end = 0;
    }

    internal int UntilBlockEnd(long at)
    {
        Block block = _blocks[BlockOf(at)];
        return (int)(block.Start + block.Length - at);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal ReadOnlySpan<byte> Read(long at, int count)
    {
        Block block = _blocks[BlockOf(at)];
        return block.Data.AsSpan((int)(at - block.Start), count);
    }

    internal byte[] ToArray(long at, int count)
    {
        var copy = new byte[count];
        Copy(at, copy);
        return copy;
    }

    internal void Discard()
    {
        for (int i = 0; i < _blocks.Count; i++)
        {
            ArrayPool<byte>.Shared.Return(_blocks[i].Data);
        }

        _blocks.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Copy(long at, Span<byte> destination)
    {
        int written = 0;
        while (written < destination.Length)
        {
            Block block = _blocks[BlockOf(at + written)];
            int used = (int)(at + written - block.Start);
            int take = Math.Min(block.Length - used, destination.Length - written);
            block.Data.AsSpan(used, take).CopyTo(destination[written..]);
            written += take;
        }
    }

    private int BlockOf(long at)
    {
        int lo = 0;
        int hi = _blocks.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (at >= _blocks[mid].Start + _blocks[mid].Capacity)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private struct Block
    {
        internal Block(byte[] data, long start, int capacity)
        {
            Data = data;
            Start = start;
            Capacity = capacity;
            Length = 0;
        }

        internal byte[] Data;

        internal long Start;

        internal int Capacity;

        internal int Length;
    }
}

/// <summary>
/// Bytes delivered to the application but not read yet, held in pooled blocks.
/// The ring keeps at most the receive window, because the application releases what it read.
/// </summary>
internal sealed class QuicReceiveRing : IReceiveSink
{
    private readonly List<Block> _blocks = [];

    private long _base;

    private long _end;

    private byte _first;

    /// <summary>Absolute offset of the oldest byte still held.</summary>
    internal long Base => _base;

    public long End => _end;

    internal int Held => (int)(_end - _base);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (offset == 0 && !data.IsEmpty)
        {
            _first = data[0];
        }

        while (!data.IsEmpty)
        {
            int index = -1;
            if (_blocks.Count > 0)
            {
                Block tail = _blocks[^1];
                if (offset < tail.Start + tail.Capacity)
                {
                    index = _blocks.Count - 1;
                }
            }

            if (index < 0)
            {
                int previous = _blocks.Count == 0 ? 0 : _blocks[^1].Capacity;
                long buffered = _blocks.Count == 0 ? 0 : offset - _blocks[0].Start;
                int slab = QuicSendBuffer.SlabSize(data.Length, previous, buffered);
                _blocks.Add(new Block(ArrayPool<byte>.Shared.Rent(slab), offset, slab));
                index = _blocks.Count - 1;
            }

            Block block = _blocks[index];
            int used = (int)(offset - block.Start);
            int take = Math.Min(block.Capacity - used, data.Length);
            data[..take].CopyTo(block.Data.AsSpan(used, take));
            block.Length = used + take;
            _blocks[index] = block;
            data = data[take..];
            offset += take;
        }

        _end = offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int CopyTo(long offset, Span<byte> destination)
    {
        if (offset < _base || offset >= _end || destination.IsEmpty)
        {
            return 0;
        }

        int count = (int)Math.Min(destination.Length, _end - offset);
        int written = 0;
        while (written < count)
        {
            Block block = _blocks[BlockOf(offset + written)];
            int used = (int)(offset + written - block.Start);
            int take = Math.Min(block.Length - used, count - written);
            block.Data.AsSpan(used, take).CopyTo(destination[written..]);
            written += take;
        }

        return count;
    }

    /// <summary>Test hook. Drops every held block and restarts the offsets at <paramref name="offset"/>.</summary>
    internal void FastForward(long offset)
    {
        Discard();
        _base = offset;
        _end = offset;
    }

    /// <summary>The first byte the stream ever delivered, kept after the ring releases it.</summary>
    internal byte First() => _first;

    /// <summary>Drops blocks the application already read. Once every delivered byte has been read, the tail block goes back too.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Release(long below)
    {
        if (below > _end)
        {
            below = _end;
        }

        if (below <= _base)
        {
            return;
        }

        _base = below;
        while (_blocks.Count > 0 && (_base >= _end || _blocks[0].Start + _blocks[0].Capacity <= _base))
        {
            ArrayPool<byte>.Shared.Return(_blocks[0].Data);
            _blocks.RemoveAt(0);
        }
    }

    internal int PooledBlockCount => _blocks.Count;

    internal int TailCapacity => _blocks.Count == 0 ? 0 : _blocks[^1].Capacity;

    internal int FirstCapacity => _blocks.Count == 0 ? 0 : _blocks[0].Capacity;

    internal void ResetState()
    {
        Discard();
        _base = 0;
        _end = 0;
        _first = 0;
    }

    internal void Discard()
    {
        for (int i = 0; i < _blocks.Count; i++)
        {
            ArrayPool<byte>.Shared.Return(_blocks[i].Data);
        }

        _blocks.Clear();
    }

    private int BlockOf(long at)
    {
        int lo = 0;
        int hi = _blocks.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (at >= _blocks[mid].Start + _blocks[mid].Capacity)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private struct Block
    {
        internal Block(byte[] data, long start, int capacity)
        {
            Data = data;
            Start = start;
            Capacity = capacity;
            Length = 0;
        }

        internal byte[] Data;

        internal long Start;

        internal int Capacity;

        internal int Length;
    }
}

/// <summary>Grows as handshake bytes arrive in order, so the TLS engine reads them without a copy.</summary>
internal sealed class QuicCryptoWriter : IReceiveSink
{
    private byte[]? _buffer;

    private int _length;

    public long End => _length;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        int at = (int)offset;
        int need = at + data.Length;
        if (_buffer is null || need > _buffer.Length)
        {
            Grow(need);
        }

        data.CopyTo(_buffer.AsSpan(at));
        _length = need;
    }

    /// <summary>Bytes that became contiguous since <paramref name="from"/>.</summary>
    internal ReadOnlySpan<byte> Advanced(long from) =>
        _buffer is null ? default : _buffer.AsSpan((int)from, _length - (int)from);

    internal void Discard()
    {
        if (_buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
            _buffer = null;
        }

        _length = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Grow(int need)
    {
        int size = _buffer is null ? 4096 : _buffer.Length * 2;
        if (size < need)
        {
            size = need;
        }

        byte[] grown = ArrayPool<byte>.Shared.Rent(size);
        if (_buffer is not null)
        {
            _buffer.AsSpan(0, _length).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        }

        _buffer = grown;
    }
}

/// <summary>Where contiguous bytes land once the reassembly can hand them out.</summary>
internal interface IReceiveSink
{
    long End { get; }

    void Write(long offset, ReadOnlySpan<byte> data);
}

/// <summary>
/// Ordering for CRYPTO and STREAM data. In-order bytes go straight into the sink.
/// Out-of-order bytes wait in pooled pieces, bounded by the advertised window.
/// </summary>
internal sealed class QuicReassembly
{
    private readonly List<Piece> _pieces = [];

    private int _cap;

    private ulong _cursor;

    private int _held;

    internal QuicReassembly(int cap) => _cap = cap;

    internal ulong Cursor => _cursor;

    /// <summary>Grows the cap after the receive window grew, so held bytes stay bounded by what was advertised.</summary>
    internal void RaiseCap(int cap)
    {
        if (cap > _cap)
        {
            _cap = cap;
        }
    }

    /// <summary>Test hook. Drops held pieces and moves the in-order cursor to <paramref name="offset"/>.</summary>
    internal void FastForward(ulong offset)
    {
        Discard();
        _cursor = offset;
    }

    internal void Discard()
    {
        for (int i = 0; i < _pieces.Count; i++)
        {
            ArrayPool<byte>.Shared.Return(_pieces[i].Data);
        }

        _pieces.Clear();
        _held = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool Push(ulong offset, ReadOnlySpan<byte> data, ulong overflowError, IReceiveSink sink, out ulong error)
    {
        error = 0;
        if (data.IsEmpty)
        {
            return true;
        }

        ulong end = offset + (ulong)data.Length;
        if (end < offset)
        {
            error = QuicFrameReader.ProtocolViolation;
            return false;
        }

        if (end <= _cursor)
        {
            return true;
        }

        if (offset < _cursor)
        {
            int skip = (int)(_cursor - offset);
            data = data[skip..];
            offset = _cursor;
        }

        if (offset > _cursor && offset - _cursor > (ulong)_cap)
        {
            error = overflowError;
            return false;
        }

        if (offset != _cursor && _held + data.Length > _cap)
        {
            error = overflowError;
            return false;
        }

        if (offset == _cursor)
        {
            sink.Write((long)_cursor, data);
            _cursor = end;
            Drain(sink);
            return true;
        }

        _pieces.Add(new Piece(ArrayPool<byte>.Shared.Rent(data.Length), data.Length, offset));
        data.CopyTo(_pieces[^1].Data);
        _held += data.Length;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Drain(IReceiveSink sink)
    {
        bool moved = true;
        while (moved)
        {
            moved = false;
            for (int i = 0; i < _pieces.Count; i++)
            {
                Piece piece = _pieces[i];
                ulong end = piece.Offset + (ulong)piece.Length;
                if (end <= _cursor)
                {
                    _held -= piece.Length;
                    _pieces.RemoveAt(i);
                    ArrayPool<byte>.Shared.Return(piece.Data);
                    moved = true;
                    break;
                }

                if (piece.Offset > _cursor)
                {
                    continue;
                }

                int skip = (int)(_cursor - piece.Offset);
                sink.Write((long)_cursor, piece.Data.AsSpan(skip, piece.Length - skip));
                _cursor = end;
                _held -= piece.Length;
                _pieces.RemoveAt(i);
                ArrayPool<byte>.Shared.Return(piece.Data);
                moved = true;
                break;
            }
        }
    }

    private struct Piece
    {
        internal Piece(byte[] data, int length, ulong offset)
        {
            Data = data;
            Length = length;
            Offset = offset;
        }

        internal byte[] Data;

        internal int Length;

        internal ulong Offset;
    }
}
