using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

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
    // This is a byte limit, not a buffer: packet copies stay small (a 2 KiB slab slot, a 64 KiB flight, 65536-byte
    // receive slots), and the congestion window remains the real governor.
    // A 4 MiB cap was measured on the h3-h1c-lossy row on a local Apple Silicon macOS runner and rejected: it put 55 rps against 403-511 rps for
    // this 256 KiB cap on the same host, because a wide flight on a dropping path is a deeper queue to drop.
    internal const int ApplicationFlightCap = 256 * 1024;

    /// <summary>
    /// Unsent stream bytes that pause the writer. Twice the application flight cap, so a 256 KiB response to a fast
    /// client never waits, while a slow reader still stops the next origin read instead of holding the whole response.
    /// </summary>
    internal const int StreamSendPauseBytes = 512 * 1024;

    /// <summary>Resume a paused stream once unsent bytes fall below half the pause mark, so the wait does not flip on every packet.</summary>
    internal const int StreamSendResumeBytes = StreamSendPauseBytes / 2;

    /// <summary>
    /// Unsent bytes across every stream of one connection. 4 MiB is twice the advertised receive window: many slow
    /// streams share that budget instead of the stream mark times the stream count. Fast responses frame immediately,
    /// so this stays well above <see cref="ApplicationFlightCap"/>.
    /// </summary>
    internal const int ConnectionSendPauseBytes = 4 * 1024 * 1024;

    /// <summary>Resume connection-paused writers once total unsent bytes fall below half the connection pause mark.</summary>
    internal const int ConnectionSendResumeBytes = ConnectionSendPauseBytes / 2;

    /// <summary>
    /// A stream whose own unsent bytes are below this floor may always write, even when the connection total is
    /// over the connection pause mark. Healthy streams then keep moving while stalled streams fill the connection.
    /// </summary>
    internal const int StreamSendFloorBytes = 64 * 1024;

    /// <summary>1-RTT bytes one connection may have in flight.</summary>
    internal static int OneRttFlightCap => ApplicationFlightCap;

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

    private bool _unreadCredited;

    private readonly List<Outgoing> _readyScratch = [];

    private readonly QuicBufferCache? _buffers;

    internal QuicFlow(QuicBufferCache? buffers = null) => _buffers = buffers;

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

    private ulong _peerInitialBidi;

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

    internal int StreamSendPending(ulong streamId) =>
        _streams.TryGetValue(streamId, out StreamFlow? stream) ? stream.Send.Pending : 0;

    internal int StreamSendUnsent(ulong streamId) =>
        _streams.TryGetValue(streamId, out StreamFlow? stream) ? stream.Send.Pending + stream.Send.Ready : 0;

    internal void GetStreamSendBacklog(ulong streamId, out int unsent, out int pending)
    {
        if (_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            pending = stream.Send.Pending;
            unsent = pending + stream.Send.Ready;
            return;
        }

        unsent = 0;
        pending = 0;
    }

    /// <summary>
    /// Returns owned send buffers whose frames the peer has acknowledged. A stream leaves the sending
    /// list once nothing is unsent, so the next <see cref="TakeReady"/> would never collect those blocks.
    /// </summary>
    internal void CollectAcknowledgedSends()
    {
        foreach (StreamFlow stream in _streams.Values)
        {
            stream.Send.Collect();
        }
    }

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

        if (parameters.InitialMaxStreamsBidi > _peerInitialBidi)
        {
            _peerInitialBidi = parameters.InitialMaxStreamsBidi;
        }

        if (parameters.InitialMaxStreamsUni > _peerMaxUni)
        {
            _peerMaxUni = parameters.InitialMaxStreamsUni;
        }

        Flush();
    }

    /// <summary>
    /// Returns every pooled block once the connection is gone, while keeping the final-size records of the streams that were
    /// still live so a read observing the close still sees the peer FIN, reset, or peer stop that arrived before it.
    /// </summary>
    internal void Discard()
    {
        foreach (KeyValuePair<ulong, StreamFlow> entry in _streams)
        {
            Record(entry.Key, entry.Value);
            entry.Value.Retire();
        }

        _sending.Clear();
        _streams.Clear();
        _initialCrypto.Discard();
        _handshakeCrypto.Discard();
        for (int i = 0; i < _shellCount; i++)
        {
            _shells[i]?.Retire();
            _shells[i] = null;
        }

        _shellCount = 0;
    }

    /// <summary>
    /// Releases the connection's send, crypto, and pooled resources once it has closed, while keeping any stream that still
    /// holds unread received bytes so a reader can drain what arrived before the close. A stream with no unread bytes retires
    /// here; a kept stream keeps its receive ring and its FIN/reset state until it is drained or the connection is disposed.
    /// The out-of-order reassembly buffer of a kept stream is dropped, because no frame can complete it after the close.
    /// </summary>
    internal void DiscardAfterClose()
    {
        _initialCrypto.Discard();
        _handshakeCrypto.Discard();
        for (int i = 0; i < _shellCount; i++)
        {
            _shells[i]?.Retire();
            _shells[i] = null;
        }

        _shellCount = 0;
        _sending.Clear();

        List<ulong>? retired = null;
        foreach (KeyValuePair<ulong, StreamFlow> entry in _streams)
        {
            StreamFlow stream = entry.Value;
            stream.Send.Discard();
            stream.InSending = false;
            stream.Incoming?.Discard();
            stream.Incoming = null;
            if (!stream.Reset && stream.Receive.End > (long)stream.AppConsumed)
            {
                continue;
            }

            (retired ??= new List<ulong>(_streams.Count)).Add(entry.Key);
        }

        if (retired is null)
        {
            return;
        }

        for (int i = 0; i < retired.Count; i++)
        {
            ulong streamId = retired[i];
            if (_streams.Remove(streamId, out StreamFlow? stream))
            {
                Record(streamId, stream);
                stream.Retire();
            }
        }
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
    private void ReturnOwned(byte[] rented, Action<byte[]>? returner)
    {
        if (returner is not null)
        {
            returner(rented);
            return;
        }

        if (_buffers is not null)
        {
            _buffers.ReturnStream(rented);
            return;
        }

        ArrayPool<byte>.Shared.Return(rented);
    }

    internal int QueueOwned(ulong streamId, byte[] rented, int length, out bool blocked, bool finish = false) =>
        QueueOwned(streamId, rented, 0, length, out blocked, finish, null);

    internal int QueueOwned(ulong streamId, byte[] rented, int offset, int length, out bool blocked, bool finish = false, Action<byte[]>? returner = null)
    {
        blocked = false;
        if (rented is null)
        {
            blocked = true;
            SendBlocked = true;
            return 0;
        }

        if (length <= 0 || offset < 0 || offset + length > rented.Length || !CanSend(streamId))
        {
            ReturnOwned(rented, returner);
            blocked = true;
            SendBlocked = true;
            return 0;
        }

        StreamFlow stream = Open(streamId);
        if (stream.LocalSendClosed)
        {
            ReturnOwned(rented, returner);
            blocked = false;
            SendBlocked = false;
            return 0;
        }

        int pendingBefore = stream.Send.Pending;
        stream.Send.Adopt(rented, offset, length, returner);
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
            if (ReceiveOnly(id))
            {
                return false;
            }

            if (LocallyInitiated(id) && !_streams.ContainsKey(id))
            {
                // A MAX_STREAM_DATA for a locally initiated stream this endpoint already retired has nothing left to
                // send, so the credit is dropped rather than reopening the stream (RFC 9000 section 19.10). A local id
                // this endpoint never allocated is a peer error, and one the fast open path claimed but has not ingested
                // yet falls through and is opened below.
                if (IsRetired(id))
                {
                    return true;
                }

                if (!AllocatedLocally(id))
                {
                    return false;
                }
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

    internal ulong PeerInitialBidirectional => _peerInitialBidi;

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
            if (stream.ReceiveAbandoned)
            {
                CreditUnread(stream);
            }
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
    internal ulong LocalBidirectionalAllocated => Volatile.Read(ref _nextLocalBidi);

    /// <summary>
    /// Advances the local bidirectional counter to ids already claimed outside the gate. Safe to call without the connection
    /// gate: every writer advances monotonically, so a concurrent opener can publish its claim before an inbound frame is
    /// checked against <see cref="AllocatedLocally"/>.
    /// </summary>
    internal void CatchUpLocalBidirectional(ulong claimed)
    {
        while (true)
        {
            ulong seen = Volatile.Read(ref _nextLocalBidi);
            if (seen >= claimed)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _nextLocalBidi, claimed, seen) == seen)
            {
                return;
            }
        }
    }

    private bool AllocatedLocally(ulong streamId)
    {
        ulong sequence = streamId >> 2;
        bool uni = (streamId & 2) != 0;
        ulong next = uni ? Volatile.Read(ref _nextLocalUni) : Volatile.Read(ref _nextLocalBidi);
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
    /// True when the peer reset this stream, whatever the read offset.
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
            if (_retired.TryGetValue(streamId, out FinalSize gone) && gone.Reset)
            {
                applicationError = gone.ApplicationError;
                return true;
            }

            return false;
        }

        if (!stream.Reset)
        {
            return false;
        }

        applicationError = stream.ApplicationError;
        return true;
    }

    internal bool NoteReset(ulong streamId, ulong finalSize, ulong applicationError, out ulong error)
    {
        error = 0;
        if (!CheckResetPreconditions(streamId, finalSize, ref error))
        {
            return error == 0;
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

        if (stream.PeerFinished && stream.FinalSize != finalSize)
        {
            error = FinalSizeError;
            return false;
        }

        if (finalSize < stream.ReceivedEnd)
        {
            error = FinalSizeError;
            return false;
        }

        if (stream.PeerFinished && (ulong)stream.Receive.End >= stream.FinalSize)
        {
            return true;
        }

        // The final size counts against both windows, also for bytes that never arrived (RFC 9000 section 4.5).
        if (finalSize > stream.ReceiveLimit || _dataReceived - stream.ReceivedEnd + finalSize > _localMaxData)
        {
            error = FlowControlError;
            return false;
        }

        _dataReceived = _dataReceived - stream.ReceivedEnd + finalSize;
        stream.ReceivedEnd = finalSize;
        CreditUnread(stream);
        stream.Reset = true;
        stream.FinalSize = finalSize;
        stream.ApplicationError = applicationError > long.MaxValue ? long.MaxValue : (long)applicationError;
        ResetsDelivered++;
        MarkWake(streamId);
        ConsiderRetirement(streamId, stream);
        return true;
    }

    private bool CheckResetPreconditions(ulong streamId, ulong finalSize, ref ulong error)
    {
        if (SendOnly(streamId))
        {
            error = StreamStateError;
            return false;
        }

        // A reset that arrives after the stream retired is checked against the recorded final size and then dropped, which is
        // how RFC 9000 section 4.5 keeps a final size from moving. Reopening the stream would also take a stream slot again.
        if (_streams.ContainsKey(streamId) || !IsRetired(streamId))
        {
            return true;
        }

        if (_retired.TryGetValue(streamId, out FinalSize gone) && gone.Size != finalSize)
        {
            error = FinalSizeError;
        }

        return false;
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
        MarkWake(streamId);
        return true;
    }

    /// <summary>
    /// The application gave up reading this stream. What has arrived, and what still arrives, goes back to the connection
    /// window at once, because no read will ever return it.
    /// </summary>
    internal void AbandonReceive(ulong streamId)
    {
        if (SendOnly(streamId) || !_streams.TryGetValue(streamId, out StreamFlow? stream) || stream.ReceiveAbandoned)
        {
            return;
        }

        stream.ReceiveAbandoned = true;
        CreditUnread(stream);
        ConsiderRetirement(streamId, stream);
    }

    // Bytes nobody will read still used the connection window. Without this every cancelled upload shrinks the window for good,
    // until the peer cannot send on any stream of the connection.
    private void CreditUnread(StreamFlow stream)
    {
        if (stream.ReceivedEnd <= stream.AppConsumed)
        {
            return;
        }

        _consumedAll += stream.ReceivedEnd - stream.AppConsumed;
        stream.AppConsumed = stream.ReceivedEnd;
        _unreadCredited = true;
    }

    /// <summary>True when unread bytes were given back and the connection window is low enough to announce a new limit.</summary>
    internal bool TryTakeUnreadCredit(out ulong connectionLimit)
    {
        connectionLimit = 0;
        if (!_unreadCredited)
        {
            return false;
        }

        _unreadCredited = false;
        if (_localMaxData > _consumedAll && _localMaxData - _consumedAll >= (ulong)ReceiveCreditRefreshAt)
        {
            return false;
        }

        ulong limit = _consumedAll + ReceiveWindowBytes;
        if (limit <= _localMaxData)
        {
            return false;
        }

        _localMaxData = limit;
        connectionLimit = limit;
        return true;
    }

    internal void ForcePeerStopForTest(ulong streamId, long applicationError)
    {
        StreamFlow stream = OpenObserved(streamId);
        stream.StopSending = true;
        stream.StopError = applicationError;
    }

    internal bool TryGetPeerStop(ulong streamId, out long applicationError)
    {
        applicationError = 0;
        if (_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            if (!stream.StopSending)
            {
                return false;
            }

            applicationError = stream.StopError;
            return true;
        }

        if (_retired.TryGetValue(streamId, out FinalSize gone) && gone.StopSending)
        {
            applicationError = gone.ApplicationError;
            return true;
        }

        return false;
    }

    internal bool PeerResetSeen(ulong streamId)
    {
        if (_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            return stream.Reset;
        }

        return _retired.TryGetValue(streamId, out FinalSize gone) && gone.Reset;
    }

    internal void NoteLocalReset(ulong streamId, long applicationError)
    {
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            return;
        }

        stream.LocalReset = true;
        stream.LocalResetError = applicationError;
    }

    internal bool TryGetLocalReset(ulong streamId, out long applicationError)
    {
        applicationError = 0;
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || !stream.LocalReset)
        {
            return false;
        }

        applicationError = stream.LocalResetError;
        return true;
    }

    /// <summary>
    /// Drops anything not yet framed and closes the send side. The returned final size is every byte that was counted
    /// against the peer's limits, which is the size a <c>RESET_STREAM</c> must advertise: the peer may already have any
    /// prefix of it, so a smaller size is a <c>FINAL_SIZE_ERROR</c>, and a larger one could pass a limit the peer set.
    /// </summary>
    internal bool TryAbandonSend(ulong streamId, out ulong finalSize)
    {
        finalSize = 0;
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || stream.LocalSendClosed)
        {
            return false;
        }

        finalSize = (ulong)stream.Send.Credited;
        stream.Send.Abandon();
        stream.LocalSendClosed = true;
        RemoveSending(stream);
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

        _retired[streamId] = new FinalSize(stream.FinalSize, stream.Reset, stream.PeerFinished, stream.ReceiveLimit, stream.ApplicationError, stream.StopSending);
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
        // One live sender is the common HTTP/3 response path. Checking that stream skips the list walk
        // HasPendingTransmit pays on every exclusive turn.
        if (_sending.Count == 1)
        {
            StreamFlow only = _sending[0];
            return only.Send.Ready > 0 && !only.Send.Simulated;
        }

        for (int i = 0; i < _sending.Count; i++)
        {
            if (_sending[i].Send.Ready > 0 && !_sending[i].Send.Simulated)
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal List<Outgoing> TakeReady()
    {
        // One list per flow, cleared on each call: the result is valid until the next call, and the one caller
        // (StageReady) finishes with it before then. A new list and its growing array per call was an allocation per datagram.
        // The concrete list keeps Count and the indexer off the IReadOnlyList dispatch stub on the pack path.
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
            if (count == 0 || stream.Send.Simulated)
            {
                continue;
            }

            long offset = stream.Send.Framed;
            stream.Send.Frame(count);
            ready.Add(new Outgoing(stream.Id, stream.Send, offset, count, stream.FinishRequested && stream.Send.Pending == 0));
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

    /// <summary>Bytes queued on <paramref name="streamId"/> that have not been handed to a STREAM frame.</summary>
    internal int StreamUnsent(ulong streamId)
    {
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            return 0;
        }

        return Saturate(UnsentOf(stream));
    }

    /// <summary>Test hook. Moves framed and end so a test can observe a send buffer larger than <see cref="int.MaxValue"/>.</summary>
    internal void SetSendOffsetsForTest(ulong streamId, long framed, long end)
    {
        StreamFlow stream = Open(streamId);
        stream.Send.SetOffsetsForTest(framed, end);
        AddSending(stream);
    }

    /// <summary>Test hook. Reports <paramref name="unsent"/> unsent bytes without making those bytes ready to frame.</summary>
    internal void SetUnsentForTest(ulong streamId, long unsent)
    {
        StreamFlow stream = Open(streamId);
        stream.Send.SetUnsentForTest(unsent);
    }

    /// <summary>Bytes queued on every sending stream that have not been handed to a STREAM frame.</summary>
    internal int ConnectionUnsent() => Saturate(WalkUnsent());

    /// <summary>Test hook. Walks every stream and sums unsent bytes. The write path uses the same walk.</summary>
    internal int ConnectionUnsentWalk() => Saturate(WalkUnsent());

    /// <summary>
    /// True when a write on <paramref name="streamId"/> must wait. A stream with nothing unsent always accepts
    /// the write, including a write larger than the pause mark. A stream below <see cref="StreamSendFloorBytes"/>
    /// may always write, so a healthy stream is not held by stalled siblings. Unidirectional streams ignore the
    /// connection mark so control and QPACK cannot deadlock behind paused request streams. <paramref name="resume"/>
    /// uses the lower resume marks. A stream paused by the connection limit resumes when its own unsent bytes
    /// fall below the floor or the connection total falls below the connection resume mark.
    /// </summary>
    internal bool ShouldPauseWrite(ulong streamId, bool resume)
    {
        long streamUnsent = 0;
        if (_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            streamUnsent = UnsentOf(stream);
        }

        if (streamUnsent <= 0)
        {
            return false;
        }

        int streamMark = resume ? StreamSendResumeBytes : StreamSendPauseBytes;
        if (streamUnsent >= streamMark)
        {
            return true;
        }

        if ((streamId & 2) != 0 || streamUnsent < StreamSendFloorBytes)
        {
            return false;
        }

        int connectionMark = resume ? ConnectionSendResumeBytes : ConnectionSendPauseBytes;
        return ConnectionUnsent() >= connectionMark;
    }

    private static long UnsentOf(StreamFlow stream)
    {
        long unsent = stream.Send.End - stream.Send.Framed;
        return unsent < 0 ? 0 : unsent;
    }

    private static int Saturate(long value) => value > int.MaxValue ? int.MaxValue : (int)value;

    private long WalkUnsent()
    {
        long count = 0;
        foreach (StreamFlow stream in _streams.Values)
        {
            count += UnsentOf(stream);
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
            next = Volatile.Read(ref _nextLocalBidi);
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
            CatchUpLocalBidirectional(updated);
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

        return new StreamFlow(receive, _buffers) { Id = streamId, SendLimit = send };
    }

    private bool TryRecycle(StreamFlow stream)
    {
        // Client-initiated bidirectional ids are 0, 4, 8, … A server request stream and a client
        // request stream are both that shape. Other kinds stay unpooled.
        // A send buffer whose blocks are still referenced by in-flight span lists cannot be scrubbed
        // and reused: the offsets would restart under the live spans. Let it retire instead.
        if ((stream.Id & 3) != 0 || _shellCount >= ShellCap || stream.Send.HasReferences)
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
        internal StreamFlow(ulong receiveLimit, QuicBufferCache? buffers = null)
        {
            ReceiveLimit = receiveLimit;
            Send = new QuicSendBuffer(buffers);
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
            ReceiveAbandoned = false;
            HandedOff = 0;
            Reset = false;
            ApplicationError = 0;
            StopSending = false;
            StopError = 0;
            FinishRequested = false;
            LocalSendClosed = false;
            LocalReset = false;
            LocalResetError = 0;
            Retired = false;
            CreditReturned = false;
            PeerFinished = false;
            InSending = false;
            WakeQueued = false;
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

        internal bool ReceiveAbandoned;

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

        internal bool LocalReset;

        /// <summary>Application error of a locally sent RESET_STREAM. Zero until this endpoint resets the send side.</summary>
        internal long LocalResetError;

        internal bool Retired;

        /// <summary>True once the stream-count credit has gone back and a MAX_STREAMS may be staged for it.</summary>
        internal bool CreditReturned;

        internal bool PeerFinished;

        /// <summary>True while this stream is on <see cref="QuicFlow._sending"/>.</summary>
        internal bool InSending;

        /// <summary>True while this stream is on the flow's wake list, so one datagram queues it once.</summary>
        internal bool WakeQueued;

        internal QuicSendBuffer Send { get; }

        internal QuicReceiveRing Receive { get; } = new();

        internal QuicReassembly? Incoming;

        /// <summary>Returns every pooled block this stream holds. Called once, as the stream leaves the map.</summary>
        internal void Retire()
        {
            Send.Discard();
            Receive.ReturnArray();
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
    private readonly struct FinalSize(ulong size, bool reset, bool finished, ulong limit, long applicationError, bool stopSending = false)
    {
        internal ulong Size { get; } = size;

        internal bool Reset { get; } = reset;

        internal bool Finished { get; } = finished;

        internal ulong Limit { get; } = limit;

        internal long ApplicationError { get; } = applicationError;

        internal bool StopSending { get; } = stopSending;

        internal FinalSize WithLimit(ulong limit) => new(Size, Reset, Finished, limit, ApplicationError, StopSending);
    }
}

/// <summary>Bytes a STREAM frame still has to send, held as views over the stream's pooled blocks.</summary>
internal readonly struct Outgoing
{
    private readonly QuicSendBuffer _buffer;

    private readonly int _length;

    internal Outgoing(ulong streamId, QuicSendBuffer buffer, long offset, int length, bool finishPending = false)
    {
        StreamId = streamId;
        _buffer = buffer;
        Offset = offset;
        _length = length;
        FinishPending = finishPending;
    }

    internal ulong StreamId { get; }

    /// <summary>True when this slice is the last unsent bytes and the stream asked to finish.</summary>
    internal bool FinishPending { get; }

    /// <summary>Absolute stream offset of the first byte this slice covers.</summary>
    internal long Offset { get; }

    internal int Length => _length;

    /// <summary>The send buffer this slice views, for a span list that references the block without copying.</summary>
    internal QuicSendBuffer Buffer => _buffer;

    /// <summary>Bytes from <paramref name="at"/> up to the end of the block that holds it.</summary>
    internal int UntilBlockEnd(long at) => _buffer.UntilBlockEnd(at);

    internal long HeaderBytes() => _buffer.HeaderBytes(StreamId, Offset, _length);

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
    private readonly QuicBufferCache? _buffers;

    internal QuicSendBuffer(QuicBufferCache? buffers = null) => _buffers = buffers;

    /// <summary>Largest stream slab. Bulk transfers grow to this. Tiny writes do not start here.</summary>
    internal const int BlockSize = 16 * 1024;

    internal const int SmallSlab = 1024;

    internal const int MidSlab = 4096;

    /// <summary>Adopts shorter than this copy into the tail; longer adopts seal the tail and take the buffer whole.</summary>
    internal const int AdoptCopyThreshold = 4096;

    private readonly List<Block> _blocks = new(16);

    private long _framed;

    private long _credited;

    private long _end;

    private bool _simulated;

    // Sequential STREAM packing stays inside one block for many chunks. Remembering that block lets
    // UntilBlockEnd, PayloadView, and Read skip the binary search and the extra list load.
    private Block? _active;

    private int _activeIndex;

    private long _activeStart;

    private long _activeLimit;

    private long _activeEnd;

    /// <summary>True for offsets a test hook fabricated without backing bytes, so the framer must leave them alone.</summary>
    internal bool Simulated => _simulated;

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

    internal int Pending => SaturateCount(_end - _credited);

    internal int Ready => SaturateCount(_credited - _framed);

    private static int SaturateCount(long value)
    {
        if (value > int.MaxValue)
        {
            return int.MaxValue;
        }

        return value < 0 ? 0 : (int)value;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Write(ReadOnlySpan<byte> data)
    {
        _simulated = false;
        // Blocks the frames have finished with go back to the pool before this write asks for more,
        // so a steady stream reuses them instead of renting a fresh set on every write.
        Collect();
        long at = _end;
        while (!data.IsEmpty)
        {
            int index = FindTailBlock(at);
            if (index < 0)
            {
                index = AppendBlock(at, data.Length);
            }

            Block block = _blocks[index];
            int used = (int)(at - block.Start);
            int take = Math.Min(block.Capacity - used, data.Length);
            data[..take].CopyTo(block.Data.AsSpan(block.DataOffset + used, take));
            block.Length = used + take;
            if (ReferenceEquals(_active, block))
            {
                _activeEnd = block.Start + block.Length;
            }

            data = data[take..];
            at += take;
        }

        _end = at;
    }

    private int FindTailBlock(long at)
    {
        if (_blocks.Count == 0)
        {
            return -1;
        }

        Block tail = _blocks[^1];
        return at < tail.Start + tail.Capacity ? _blocks.Count - 1 : -1;
    }

    private int AppendBlock(long at, int needed)
    {
        int previous = _blocks.Count == 0 ? 0 : _blocks[^1].Capacity;
        long buffered = _blocks.Count == 0 ? 0 : at - _blocks[0].Start;
        int slab = SlabSize(needed, previous, buffered);
        _blocks.Add(new Block(ArrayPool<byte>.Shared.Rent(slab), at, slab));
        return _blocks.Count - 1;
    }

    /// <summary>
    /// Takes ownership of a buffer that was filled outside the connection gate, so the memcpy is not inside the lock.
    /// <paramref name="length"/> is the readable prefix; the rented array may be longer and is returned as a whole later.
    /// The block is sealed at <paramref name="length"/>, not the rent size, so a frame that nearly fills a 64 KiB rent
    /// leaves no phantom tail and the next adopt can take the same fast path instead of copying.
    /// A tail slab that still has unused capacity is filled by copying instead. A new block at
    /// <see cref="End"/> would overlap that capacity, and the packer would send the unfilled tail as stream bytes.
    /// </summary>
    internal void Adopt(byte[] rented, int length) => Adopt(rented, 0, length, null);

    internal void Adopt(byte[] rented, int offset, int length, Action<byte[]>? returner = null)
    {
        _simulated = false;
        Collect();
        if (_blocks.Count > 0)
        {
            Block tail = _blocks[^1];
            if (_end < tail.Start + tail.Capacity)
            {
                if (length < AdoptCopyThreshold)
                {
                    Write(rented.AsSpan(offset, length));
                    ReturnBlock(rented, returner);
                    return;
                }

                // Seal the tail at the bytes it actually holds so the new block starts exactly at End
                // without overlapping the tail's unused capacity.
                tail.Capacity = (int)(_end - tail.Start);
                if (ReferenceEquals(_active, tail))
                {
                    _activeLimit = tail.Start + tail.Capacity;
                }
            }
        }

        long at = _end;
        var block = new Block(rented, at, length, offset, returner);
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

        if (previousCapacity > BlockSize)
        {
            // An adopted block is sealed at its frame length, which can exceed the largest slab.
            previousCapacity = BlockSize;
        }

        if (previousCapacity <= 0)
        {
            int upper = needed > BlockSize ? BlockSize : needed;
            int clamped = needed < SmallSlab ? SmallSlab : upper;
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
        _simulated = false;
        _framed = offset;
        _credited = offset;
        _end = offset;
        InvalidateActive();
    }

    /// <summary>Test hook. Sets the send cursors without allocating the bytes they name.</summary>
    internal void SetOffsetsForTest(long framed, long end)
    {
        Discard();
        _simulated = true;
        _framed = framed;
        _credited = end;
        _end = end;
    }

    /// <summary>Test hook. Moves the end cursor so unsent accounting sees <paramref name="unsent"/> bytes, and leaves nothing ready to frame.</summary>
    internal void SetUnsentForTest(long unsent)
    {
        _end = _framed + unsent;
        _credited = _framed;
    }

    /// <summary>Marks bytes up to the end of the pending region as counted against flow control.</summary>
    internal void Credit(int count) => _credited += count;

    /// <summary>Hands the ready region to a frame and reports the offset it started at.</summary>
    internal void Frame(int count) => _framed += count;

    /// <summary>Puts bytes a frame refused back at the front of the ready region.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Rewind(long offset)
    {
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
            if (_blocks[0].Refs > 0)
            {
                break;
            }

            ReturnBlock(_blocks[0].Data, _blocks[0].Returner);
            _blocks.RemoveAt(0);
            InvalidateActive();
        }
    }

    /// <summary>
    /// Marks the block that holds <paramref name="offset"/> as referenced by a span list, so <see cref="Collect"/> keeps it
    /// pooled until <see cref="Release(Block)"/> is called. A span never crosses a block boundary, so one block is enough;
    /// <paramref name="length"/> is the span's length within that block. The returned block is the owner the span keeps
    /// so releasing needs no search.
    /// </summary>
    internal Block Retain(long offset, int length)
    {
        Block block = BlockAt(offset);
        block.Refs++;
        return block;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Remember(int index, Block block)
    {
        _active = block;
        _activeIndex = index;
        _activeStart = block.Start;
        _activeLimit = block.Start + block.Capacity;
        _activeEnd = block.Start + block.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidateActive()
    {
        _active = null;
        _activeIndex = 0;
        _activeStart = 0;
        _activeLimit = 0;
        _activeEnd = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Block BlockAt(long at)
    {
        Block? active = _active;
        if (active is not null && at >= _activeStart && at < _activeLimit)
        {
            return active;
        }

        int index = BlockOf(at);
        Block block = _blocks[index];
        Remember(index, block);
        return block;
    }

    /// <summary>
    /// Finds the block that holds <paramref name="offset"/>, marks it referenced, and returns both the view into it and
    /// the owner for later release. One search serves the span construction and the reference.
    /// </summary>
    internal (byte[] Array, int Offset, Block Block) RetainPayload(long offset, int length)
    {
        Block block = BlockAt(offset);
        block.Refs++;
        return (block.Data, block.DataOffset + (int)(offset - block.Start), block);
    }

    /// <summary>Holds every block covering [<paramref name="offset"/>, <paramref name="offset"/> + <paramref name="length"/>).</summary>
    internal void RetainRange(long offset, int length)
    {
        if (_blocks.Count == 0)
        {
            return;
        }

        if (length <= 0)
        {
            Retain(offset > 0 ? offset - 1 : offset, 0);
            return;
        }

        Block first = BlockAt(offset);
        int firstUsed = (int)(offset - first.Start);
        int firstTake = Math.Min(Math.Max(first.Length - firstUsed, 0), length);
        if (firstTake == length)
        {
            first.Refs++;
            return;
        }

        long at = offset;
        int left = length;
        int index = BlockOf(at);
        while (left > 0 && index < _blocks.Count)
        {
            Block block = _blocks[index];
            block.Refs++;
            int used = (int)(at - block.Start);
            int take = Math.Min(Math.Max(block.Length - used, 0), left);
            if (take <= 0)
            {
                break;
            }

            at += take;
            left -= take;
            index++;
        }
    }

    /// <summary>Drops one hold on every block covering the range. The matching <see cref="RetainRange"/> ran on send.</summary>
    internal void ReleaseRange(long offset, int length)
    {
        if (_blocks.Count == 0)
        {
            return;
        }

        if (length <= 0)
        {
            Release(offset > 0 ? offset - 1 : offset, 0);
            return;
        }

        Block first = BlockAt(offset);
        int firstUsed = (int)(offset - first.Start);
        int firstTake = Math.Min(Math.Max(first.Length - firstUsed, 0), length);
        if (firstTake == length)
        {
            DropRef(_activeIndex);
            return;
        }

        long at = offset;
        int left = length;
        int index = BlockOf(at);
        while (left > 0 && index < _blocks.Count)
        {
            Block block = _blocks[index];
            int used = (int)(at - block.Start);
            int take = Math.Min(Math.Max(block.Length - used, 0), left);
            bool removed = block.Discarded && block.Refs == 1;
            DropRef(index);
            if (take <= 0)
            {
                break;
            }

            at += take;
            left -= take;
            if (!removed)
            {
                index++;
            }
        }
    }

    private void DropRef(int index)
    {
        Block block = _blocks[index];
        block.Refs--;
        if (block.Discarded && block.Refs == 0)
        {
            ReturnBlock(block.Data, block.Returner);
            _blocks.RemoveAt(index);
            InvalidateActive();
        }
    }

    /// <summary>Drops one span-list reference from the block that holds <paramref name="offset"/>.</summary>
    internal void Release(long offset, int length) => Release(_blocks[BlockOf(offset)]);

    /// <summary>Drops one span-list reference from the block its span retained, with no search.</summary>
    internal void Release(Block block)
    {
        block.Refs--;
        if (block.Discarded && block.Refs == 0)
        {
            ReturnBlock(block.Data, block.Returner);
            _blocks.Remove(block);
            InvalidateActive();
        }
    }

    /// <summary>True when any block is still referenced by an in-flight span list.</summary>
    internal bool HasReferences
    {
        get
        {
            for (int i = 0; i < _blocks.Count; i++)
            {
                if (_blocks[i].Refs > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The pooled array and its offset that hold the byte at <paramref name="at"/>, for a span list that references the block without copying.</summary>
    internal (byte[] Array, int Offset) PayloadSpan(long at)
    {
        Block block = BlockAt(at);
        return (block.Data, block.DataOffset + (int)(at - block.Start));
    }

    /// <summary>
    /// One block search for a payload span: the pooled array, the offset of <paramref name="at"/>, and the bytes
    /// remaining in that block.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int PayloadView(long at, out byte[] array, out int offset)
    {
        Block? active = _active;
        if (active is not null && at >= _activeStart && at < _activeEnd)
        {
            array = active.Data;
            offset = active.DataOffset + (int)(at - _activeStart);
            return (int)(_activeEnd - at);
        }

        Block block = BlockAt(at);
        array = block.Data;
        offset = block.DataOffset + (int)(at - block.Start);
        return (int)(block.Start + block.Length - at);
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
        InvalidateActive();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int UntilBlockEnd(long at)
    {
        if (_active is not null && at >= _activeStart && at < _activeEnd)
        {
            return (int)(_activeEnd - at);
        }

        BlockAt(at);
        return (int)(_activeEnd - at);
    }

    internal long HeaderBytes(ulong streamId, long offset, int length)
    {
        long headers = 0;
        long at = offset;
        long end = offset + length;
        while (at < end)
        {
            Block block = BlockAt(at);
            long blockEnd = block.Start + block.Length;
            long next = Math.Min(end, blockEnd);
            headers += QuicFrameWriter.StreamHeaderSize(streamId, (ulong)at, (int)(next - at));
            at = next;
        }

        return headers;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal ReadOnlySpan<byte> Read(long at, int count)
    {
        Block block = BlockAt(at);
        return block.Data.AsSpan(block.DataOffset + (int)(at - block.Start), count);
    }

    internal byte[] ToArray(long at, int count)
    {
        var copy = new byte[count];
        Copy(at, copy);
        return copy;
    }

    /// <summary>Copies bytes starting at <paramref name="at"/> into <paramref name="destination"/>.</summary>
    internal int CopyTo(long at, Span<byte> destination)
    {
        int count = Math.Min(destination.Length, (int)Math.Max(0, _end - at));
        if (count <= 0)
        {
            return 0;
        }

        Copy(at, destination[..count]);
        return count;
    }

    private void ReturnBlock(byte[] data, Action<byte[]>? returner)
    {
        if (returner is not null)
        {
            returner(data);
            return;
        }

        if (_buffers is not null && data.Length == QuicBufferCache.StreamBytes)
        {
            _buffers.ReturnStream(data);
            return;
        }

        ArrayPool<byte>.Shared.Return(data);
    }

    internal void Discard()
    {
        for (int i = _blocks.Count - 1; i >= 0; i--)
        {
            Block block = _blocks[i];
            if (block.Refs > 0)
            {
                // An in-flight span list still views this block. Keep it until Release drops the last reference.
                block.Discarded = true;
                continue;
            }

            ReturnBlock(block.Data, block.Returner);
            _blocks.RemoveAt(i);
        }

        InvalidateActive();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Copy(long at, Span<byte> destination)
    {
        int written = 0;
        while (written < destination.Length)
        {
            Block block = BlockAt(at + written);
            int used = (int)(at + written - block.Start);
            int take = Math.Min(block.Length - used, destination.Length - written);
            block.Data.AsSpan(block.DataOffset + used, take).CopyTo(destination[written..]);
            written += take;
        }
    }

    private bool TryResolveHint(long at, int hint, int count, out int resolved)
    {
        resolved = 0;
        if (_active is null || (uint)hint >= (uint)count)
        {
            return false;
        }

        if (at >= _activeStart && at < _activeLimit)
        {
            resolved = hint;
            return true;
        }

        int candidate = at >= _activeLimit ? hint + 1 : hint - 1;
        if ((uint)candidate >= (uint)count)
        {
            return false;
        }

        Block block = _blocks[candidate];
        if (at < block.Start || at >= block.Start + block.Capacity)
        {
            return false;
        }

        Remember(candidate, block);
        resolved = candidate;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int BlockOf(long at)
    {
        int count = _blocks.Count;
        if (count <= 1)
        {
            return 0;
        }

        int hint = _activeIndex;
        if (TryResolveHint(at, hint, count, out int resolved))
        {
            return resolved;
        }

        int lo = 0;
        int hi = count - 1;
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

        Remember(lo, _blocks[lo]);
        return lo;
    }

    internal sealed class Block
    {
        internal Block(byte[] data, long start, int capacity, int dataOffset = 0, Action<byte[]>? returner = null)
        {
            Data = data;
            Start = start;
            Capacity = capacity;
            Length = 0;
            Refs = 0;
            Discarded = false;
            DataOffset = dataOffset;
            Returner = returner;
        }

        internal byte[] Data;

        internal long Start;

        internal int Capacity;

        internal int Length;

        /// <summary>Span lists that still reference this block. <see cref="QuicSendBuffer.Collect"/> keeps it until zero.</summary>
        internal int Refs;

        /// <summary>True once <see cref="QuicSendBuffer.Discard"/> has retired this block, so <see cref="QuicSendBuffer.Release(Block)"/> returns it when the last reference drops.</summary>
        internal bool Discarded;

        /// <summary>Index in <see cref="Data"/> where the block's first byte lives. Non-zero for an adopted buffer whose payload starts after a frame header.</summary>
        internal int DataOffset;

        /// <summary>Returns an adopted buffer to the pool it was rented from; null uses the connection's stream pool.</summary>
        internal Action<byte[]>? Returner;
    }
}

/// <summary>
/// Bytes delivered to the application but not read yet, held in pooled blocks.
/// The ring keeps at most the receive window, because the application releases what it read.
/// </summary>
internal sealed class QuicReceiveRing : IReceiveSink
{
    private Block[] _blocks = ArrayPool<Block>.Shared.Rent(16);

    private int _blockCount;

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
            int index = ResolveReceiveBlock(offset, data.Length);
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

    private int ResolveReceiveBlock(long offset, int needed)
    {
        if (_blockCount > 0)
        {
            Block tail = _blocks[_blockCount - 1];
            if (offset < tail.Start + tail.Capacity)
            {
                return _blockCount - 1;
            }
        }

        int previous = _blockCount == 0 ? 0 : _blocks[_blockCount - 1].Capacity;
        long buffered = _blockCount == 0 ? 0 : offset - _blocks[0].Start;
        int slab = QuicSendBuffer.SlabSize(needed, previous, buffered);
        AddBlock(new Block(ArrayPool<byte>.Shared.Rent(slab), offset, slab));
        return _blockCount - 1;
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
        while (_blockCount > 0 && (_base >= _end || _blocks[0].Start + _blocks[0].Capacity <= _base))
        {
            ArrayPool<byte>.Shared.Return(_blocks[0].Data);
            RemoveFirstBlock();
        }
    }

    internal int PooledBlockCount => _blockCount;

    internal int BlockListCapacityForTest => _blocks.Length;

    internal int TailCapacity => _blockCount == 0 ? 0 : _blocks[_blockCount - 1].Capacity;

    internal int FirstCapacity => _blockCount == 0 ? 0 : _blocks[0].Capacity;

    internal void ResetState()
    {
        Discard();
        _base = 0;
        _end = 0;
        _first = 0;
    }

    internal void Discard()
    {
        for (int i = 0; i < _blockCount; i++)
        {
            ArrayPool<byte>.Shared.Return(_blocks[i].Data);
            _blocks[i] = default;
        }

        _blockCount = 0;
    }

    /// <summary>
    ///     Returns the pooled block array to <see cref="ArrayPool{T}.Shared" />. Called once when the owning
    ///     stream retires for good; a recycled shell keeps its array so the next request reuses it.
    /// </summary>
    internal void ReturnArray()
    {
        Discard();
        if (_blocks.Length > 0)
        {
            ArrayPool<Block>.Shared.Return(_blocks, clearArray: true);
            _blocks = Array.Empty<Block>();
        }
    }

    private void AddBlock(Block block)
    {
        if (_blockCount == _blocks.Length)
        {
            int nextLength = _blocks.Length == 0 ? 16 : _blocks.Length * 2;
            Block[] next = ArrayPool<Block>.Shared.Rent(nextLength);
            Array.Copy(_blocks, next, _blockCount);
            if (_blocks.Length > 0)
            {
                ArrayPool<Block>.Shared.Return(_blocks, clearArray: true);
            }

            _blocks = next;
        }

        _blocks[_blockCount++] = block;
    }

    private void RemoveFirstBlock()
    {
        _blockCount--;
        if (_blockCount > 0)
        {
            Array.Copy(_blocks, 1, _blocks, 0, _blockCount);
        }

        _blocks[_blockCount] = default;
    }

    private int BlockOf(long at)
    {
        int lo = 0;
        int hi = _blockCount - 1;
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
    // A reassembly keeps its own released piece buffers up to this many bytes, so a lossy upload reuses them
    // instead of renting from the shared pool on every gap. The shared pool trims on a Gen2 collection, and a
    // 4 MiB upload that keeps losing a packet was allocating a fresh array for most of its out-of-order pieces.
    // The budget also keeps every retained buffer at or below 65,536 bytes, off the LOH.
    private const int MaxRetainedBytes = 65536;

    private const int MaxRetainedPieces = 16;

    private readonly List<Piece> _pieces = [];

    private readonly List<byte[]> _free = [];

    private int _cap;

    private ulong _cursor;

    private int _held;

    private int _retainedBytes;

    internal QuicReassembly(int cap) => _cap = cap;

    /// <summary>Test hook. Buffers the reassembly is holding for reuse.</summary>
    internal int RetainedPieceCount => _free.Count;

    /// <summary>Test hook. Bytes the reassembly is holding for reuse.</summary>
    internal int RetainedBytes => _retainedBytes;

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
        for (int i = 0; i < _free.Count; i++)
        {
            ArrayPool<byte>.Shared.Return(_free[i]);
        }

        _free.Clear();
        _retainedBytes = 0;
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

        _pieces.Add(new Piece(RentPiece(data.Length), data.Length, offset));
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
                    ReleasePiece(piece.Data);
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
                ReleasePiece(piece.Data);
                moved = true;
                break;
            }
        }
    }

    private byte[] RentPiece(int length)
    {
        int best = -1;
        for (int i = 0; i < _free.Count; i++)
        {
            byte[] candidate = _free[i];
            if (candidate.Length >= length && (best < 0 || candidate.Length < _free[best].Length))
            {
                best = i;
            }
        }

        if (best >= 0)
        {
            byte[] chosen = _free[best];
            _free.RemoveAt(best);
            _retainedBytes -= chosen.Length;
            return chosen;
        }

        return ArrayPool<byte>.Shared.Rent(length);
    }

    private void ReleasePiece(byte[] data)
    {
        if (_free.Count < MaxRetainedPieces && data.Length <= MaxRetainedBytes && _retainedBytes + data.Length <= MaxRetainedBytes)
        {
            _free.Add(data);
            _retainedBytes += data.Length;
            return;
        }

        ArrayPool<byte>.Shared.Return(data);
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
