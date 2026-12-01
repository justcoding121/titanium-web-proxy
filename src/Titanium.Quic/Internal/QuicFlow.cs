using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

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

    // Most application bytes in flight at once. The peer's advertised windows bound it as well. 64 KiB keeps one burst of datagrams inside a default UDP receive buffer.
    internal const int ApplicationFlightCap = 65536;

    private readonly CryptoLevel _initialCrypto = new();

    private readonly CryptoLevel _handshakeCrypto = new();

    private readonly Dictionary<ulong, StreamFlow> _streams = [];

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
            foreach (StreamFlow stream in _streams.Values)
            {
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
    }

    internal void SetPeer(QuicTransportParameters parameters)
    {
        _peerMaxData = parameters.InitialMaxData;
        _peerBidiLocal = parameters.InitialMaxStreamDataBidiLocal;
        _peerBidiRemote = parameters.InitialMaxStreamDataBidiRemote;
        _peerUni = parameters.InitialMaxStreamDataUni;
        _peerMaxBidi = parameters.InitialMaxStreamsBidi;
        _peerMaxUni = parameters.InitialMaxStreamsUni;
        Flush();
    }

    /// <summary>Returns every pooled block once the connection is gone.</summary>
    internal void Discard()
    {
        foreach (StreamFlow stream in _streams.Values)
        {
            stream.Send.Discard();
            stream.Receive.Discard();
            stream.Incoming.Discard();
        }

        _streams.Clear();
        _initialCrypto.Discard();
        _handshakeCrypto.Discard();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int Queue(ulong streamId, ReadOnlySpan<byte> data, out bool blocked)
    {
        blocked = false;
        if (data.IsEmpty || !CanOpen(streamId, peer: true))
        {
            blocked = true;
            SendBlocked = true;
            return 0;
        }

        StreamFlow stream = Open(streamId);
        int pendingBefore = stream.Send.Pending;
        stream.Send.Write(data);

        Flush();
        blocked = stream.Send.Pending > 0;
        SendBlocked = blocked;
        return pendingBefore + data.Length - stream.Send.Pending;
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

        stream.AppConsumed = end;

        // Bytes the application already read no longer need a pooled block, so the ring holds
        // the window rather than every byte the stream has ever received.
        stream.Receive.Release((long)end);

        const ulong window = 1UL << 20;
        ulong half = window / 2;
        bool streamTight = stream.ReceiveLimit <= end || stream.ReceiveLimit - end < half;
        ulong consumedAll = 0;
        foreach (StreamFlow item in _streams.Values)
        {
            consumedAll += item.AppConsumed;
        }

        bool connectionTight = _localMaxData <= consumedAll || _localMaxData - consumedAll < half;
        if (!streamTight && !connectionTight)
        {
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

        return streamLimit > stream.ReceiveLimit || connectionLimit > _localMaxData;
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

            StreamFlow stream = Open(id);
            if (streamLimit > stream.SendLimit)
            {
                stream.SendLimit = streamLimit;
            }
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

        StreamFlow stream = Open(streamId);
        stream.RaiseReceiveLimit(streamLimit);

        return true;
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
        if (SendOnly(streamId) || (LocallyInitiated(streamId) && !_streams.ContainsKey(streamId)))
        {
            error = StreamStateError;
            return false;
        }

        if (!CanOpen(streamId, peer: false))
        {
            error = StreamLimitError;
            return false;
        }

        ulong end = offset + (ulong)data.Length;
        if (end < offset)
        {
            error = QuicFrameReader.ProtocolViolation;
            return false;
        }

        StreamFlow stream = Open(streamId);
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
        if (!stream.Incoming.Push(offset, data, FlowControlError, stream.Receive, out error))
        {
            return false;
        }

        if (end > stream.ReceivedEnd)
        {
            _dataReceived = _dataReceived - stream.ReceivedEnd + end;
            stream.ReceivedEnd = end;
        }

        if (FirstDelivered is null && stream.Receive.End > deliveredBefore)
        {
            FirstDelivered = stream.Receive.First();
        }

        if (fin)
        {
            stream.PeerFinished = true;
            stream.FinalSize = end;
        }

        return true;
    }

    /// <summary>
    /// Takes one contiguous run of STREAM bytes for a stream in a single step: the checks that <see cref="AcceptStream"/> makes for a frame are made once
    /// for the whole run, and the bytes (several slices of <paramref name="source"/>, one per frame) are written into the stream's ring in one fill.
    /// A run of frames that each pass the checks passes them as a run, because every limit compared is monotonic in the end offset.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool AcceptStreamRun(ulong streamId, ulong offset, byte[] source, ReadOnlySpan<QuicSegment> segments, long total, out ulong error, bool fin = false)
    {
        error = 0;
        if (SendOnly(streamId) || (LocallyInitiated(streamId) && !_streams.ContainsKey(streamId)))
        {
            error = StreamStateError;
            return false;
        }

        if (!CanOpen(streamId, peer: false))
        {
            error = StreamLimitError;
            return false;
        }

        ulong end = offset + (ulong)total;
        if (end < offset)
        {
            error = QuicFrameReader.ProtocolViolation;
            return false;
        }

        StreamFlow stream = Open(streamId);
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
        if (!stream.Incoming.PushRun(offset, source, segments, total, FlowControlError, stream.Receive, out error))
        {
            return false;
        }

        if (end > stream.ReceivedEnd)
        {
            _dataReceived = _dataReceived - stream.ReceivedEnd + end;
            stream.ReceivedEnd = end;
        }

        if (FirstDelivered is null && stream.Receive.End > deliveredBefore)
        {
            FirstDelivered = stream.Receive.First();
        }

        if (fin)
        {
            stream.PeerFinished = true;
            stream.FinalSize = end;
        }

        return true;
    }

    internal bool TryAllocateLocal(bool unidirectional, out ulong id) =>
        TryAllocate(unidirectional, local: true, out id);

    internal bool TryAllocateRemote(bool unidirectional, out ulong id) =>
        TryAllocate(unidirectional, local: false, out id);

    /// <summary>
    /// Test hook. Moves a stream's receive side to <paramref name="offset"/>, as if the application had read that many bytes,
    /// so a test crosses a 2 GiB offset without moving 2 GiB. The window ahead of the offset is <paramref name="ahead"/> bytes.
    /// </summary>
    internal void FastForwardReceiveForTest(ulong streamId, long offset, ulong ahead)
    {
        StreamFlow stream = Open(streamId);
        stream.Incoming.FastForward((ulong)offset);
        stream.Receive.FastForward(offset);
        _dataReceived = _dataReceived - stream.ReceivedEnd + (ulong)offset;
        stream.ReceivedEnd = (ulong)offset;
        stream.AppConsumed = (ulong)offset;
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

    internal bool IsStreamReadClosed(ulong streamId, long offset)
    {
        if (!_streams.TryGetValue(streamId, out StreamFlow? stream) || offset < stream.Receive.End)
        {
            return false;
        }

        if (stream.Reset)
        {
            return true;
        }

        return stream.PeerFinished && (ulong)offset >= stream.FinalSize;
    }

    internal bool NoteReset(ulong streamId, ulong finalSize, out ulong error)
    {
        error = 0;
        if (SendOnly(streamId))
        {
            error = StreamStateError;
            return false;
        }

        StreamFlow stream = Open(streamId);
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
        ResetsDelivered++;
        return true;
    }

    internal bool NoteStopSending(ulong streamId, out ulong error)
    {
        error = 0;
        if (ReceiveOnly(streamId) || (LocallyInitiated(streamId) && !_streams.ContainsKey(streamId)))
        {
            error = StreamStateError;
            return false;
        }

        StreamFlow stream = Open(streamId);
        if (stream.StopSending)
        {
            return true;
        }

        stream.StopSending = true;
        StopsDelivered++;
        return true;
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

    internal void ClearFinish(ulong streamId)
    {
        if (_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            stream.FinishRequested = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal IReadOnlyList<Outgoing> TakeReady()
    {
        var ready = new List<Outgoing>();
        foreach (KeyValuePair<ulong, StreamFlow> pair in _streams)
        {
            StreamFlow stream = pair.Value;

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
            ready.Add(new Outgoing(pair.Key, stream.Send, offset, count));
        }

        return ready;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Flush()
    {
        foreach (KeyValuePair<ulong, StreamFlow> pair in _streams)
        {
            StreamFlow stream = pair.Value;
            if (stream.SendLimit == 0)
            {
                stream.SendLimit = PeerStreamLimit(pair.Key);
            }

            while (stream.Send.Pending > 0)
            {
                ulong credited = (ulong)stream.Send.Credited;
                ulong streamRoom = stream.SendLimit > credited ? stream.SendLimit - credited : 0;
                ulong connectionRoom = _peerMaxData > _dataSent ? _peerMaxData - _dataSent : 0;
                if (streamRoom == 0 || connectionRoom == 0)
                {
                    break;
                }

                ulong room = streamRoom < connectionRoom ? streamRoom : connectionRoom;
                if ((ulong)stream.Send.Pending < room)
                {
                    room = (ulong)stream.Send.Pending;
                }

                int take = (int)room;
                stream.Send.Credit(take);
                _dataSent += (ulong)take;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int PendingBytes()
    {
        int count = 0;
        foreach (StreamFlow stream in _streams.Values)
        {
            count += stream.Send.Pending;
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
        ulong next = unidirectional
            ? (local ? _nextLocalUni : _nextRemoteUni)
            : (local ? _nextLocalBidi : _nextRemoteBidi);
        ulong limit = unidirectional
            ? (local ? _peerMaxUni : _localMaxUni)
            : (local ? _peerMaxBidi : _localMaxBidi);
        if (next >= limit)
        {
            id = 0;
            return false;
        }

        int low = unidirectional
            ? (local ? (_client ? 2 : 3) : (_client ? 3 : 2))
            : (local ? (_client ? 0 : 1) : (_client ? 1 : 0));
        id = (next << 2) | (uint)low;
        Open(id);
        if (unidirectional)
        {
            if (local)
            {
                _nextLocalUni = next + 1;
            }
            else
            {
                _nextRemoteUni = next + 1;
            }
        }
        else if (local)
        {
            _nextLocalBidi = next + 1;
        }
        else
        {
            _nextRemoteBidi = next + 1;
        }

        return true;
    }

    private bool CanOpen(ulong streamId, bool peer)
    {
        int low = (int)(streamId & 3);
        bool uni = low >= 2;
        ulong sequence = streamId >> 2;
        ulong limit = uni
            ? (peer ? _peerMaxUni : _localMaxUni)
            : (peer ? _peerMaxBidi : _localMaxBidi);
        return sequence < limit;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private StreamFlow Open(ulong streamId)
    {
        if (_streams.TryGetValue(streamId, out StreamFlow? stream))
        {
            return stream;
        }

        stream = new StreamFlow(LocalStreamLimit(streamId)) { SendLimit = PeerStreamLimit(streamId) };
        _streams.Add(streamId, stream);
        return stream;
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
            Incoming = new QuicReassembly(CapFor(receiveLimit));
        }

        internal ulong SendLimit;

        internal ulong ReceiveLimit;

        internal void RaiseReceiveLimit(ulong limit)
        {
            if (limit <= ReceiveLimit)
            {
                return;
            }

            ReceiveLimit = limit;
            Incoming.RaiseCap(CapFor(limit));
        }

        internal ulong ReceivedEnd;

        internal ulong FinalSize;

        internal ulong AppConsumed;

        internal bool Reset;

        internal bool StopSending;

        internal bool FinishRequested;

        internal bool PeerFinished;

        internal QuicSendBuffer Send { get; } = new();

        internal QuicReceiveRing Receive { get; } = new();

        internal QuicReassembly Incoming { get; }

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
    internal const int BlockSize = 16 * 1024;

    private readonly List<Block> _blocks = [];

    private long _framed;

    private long _credited;

    private long _end;

    /// <summary>Absolute offset of the next byte handed to a frame.</summary>
    internal long Framed => _framed;

    /// <summary>Absolute offset up to which bytes count against the peer's limits.</summary>
    internal long Credited => _credited;

    internal int Pending => (int)(_end - _credited);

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
            int index = _blocks.Count == 0 || at >= _blocks[^1].Start + BlockSize ? -1 : _blocks.Count - 1;
            if (index < 0)
            {
                _blocks.Add(new Block(ArrayPool<byte>.Shared.Rent(BlockSize), at));
                index = _blocks.Count - 1;
            }

            Block block = _blocks[index];
            int used = (int)(at - block.Start);
            int take = Math.Min(BlockSize - used, data.Length);
            data[..take].CopyTo(block.Data.AsSpan(used, take));
            block.Length = used + take;
            _blocks[index] = block;
            data = data[take..];
            at += take;
        }

        _end = at;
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
    internal void Rewind(long offset)
    {
        if (_blocks.Count > 0 && offset < _framed && offset >= _blocks[0].Start)
        {
            _framed = offset;
        }
    }

    /// <summary>Returns blocks the frames no longer need.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Collect()
    {
        while (_blocks.Count > 0 && _blocks[0].Start + BlockSize <= _framed)
        {
            ArrayPool<byte>.Shared.Return(_blocks[0].Data);
            _blocks.RemoveAt(0);
        }
    }

    internal int UntilBlockEnd(long at)
    {
        Block block = _blocks[BlockOf(at)];
        return (int)(block.Start + BlockSize - at);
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

    private int BlockOf(long at) => (int)((at - _blocks[0].Start) / BlockSize);

    private struct Block
    {
        internal Block(byte[] data, long start)
        {
            Data = data;
            Start = start;
            Length = 0;
        }

        internal byte[] Data;

        internal long Start;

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

    /// <summary>Writes several slices of one array back to back, starting at <paramref name="offset"/>, with one pass over the blocks and one update of the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void WriteRun(long offset, byte[] source, ReadOnlySpan<QuicSegment> segments)
    {
        if (segments.IsEmpty)
        {
            return;
        }

        if (offset == 0 && segments[0].Length > 0)
        {
            _first = source[segments[0].Start];
        }

        int index = -1;
        Block block = default;
        for (int s = 0; s < segments.Length; s++)
        {
            ReadOnlySpan<byte> data = source.AsSpan(segments[s].Start, segments[s].Length);
            while (!data.IsEmpty)
            {
                if (index < 0 || offset >= block.Start + QuicSendBuffer.BlockSize)
                {
                    if (index >= 0)
                    {
                        _blocks[index] = block;
                    }

                    index = _blocks.Count == 0 || offset >= _blocks[^1].Start + QuicSendBuffer.BlockSize ? -1 : _blocks.Count - 1;
                    if (index < 0)
                    {
                        _blocks.Add(new Block(ArrayPool<byte>.Shared.Rent(QuicSendBuffer.BlockSize), offset));
                        index = _blocks.Count - 1;
                    }

                    block = _blocks[index];
                }

                int used = (int)(offset - block.Start);
                int take = Math.Min(QuicSendBuffer.BlockSize - used, data.Length);
                data[..take].CopyTo(block.Data.AsSpan(used, take));
                block.Length = used + take;
                data = data[take..];
                offset += take;
            }
        }

        if (index >= 0)
        {
            _blocks[index] = block;
        }

        _end = offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (offset == 0 && !data.IsEmpty)
        {
            _first = data[0];
        }

        while (!data.IsEmpty)
        {
            int index = _blocks.Count == 0 || offset >= _blocks[^1].Start + QuicSendBuffer.BlockSize ? -1 : _blocks.Count - 1;
            if (index < 0)
            {
                _blocks.Add(new Block(ArrayPool<byte>.Shared.Rent(QuicSendBuffer.BlockSize), offset));
                index = _blocks.Count - 1;
            }

            Block block = _blocks[index];
            int used = (int)(offset - block.Start);
            int take = Math.Min(QuicSendBuffer.BlockSize - used, data.Length);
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

    /// <summary>Drops blocks the application already read.</summary>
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
        while (_blocks.Count > 0 && _blocks[0].Start + QuicSendBuffer.BlockSize <= _base)
        {
            ArrayPool<byte>.Shared.Return(_blocks[0].Data);
            _blocks.RemoveAt(0);
        }
    }

    internal void Discard()
    {
        for (int i = 0; i < _blocks.Count; i++)
        {
            ArrayPool<byte>.Shared.Return(_blocks[i].Data);
        }

        _blocks.Clear();
    }

    private int BlockOf(long at) => (int)((at - _blocks[0].Start) / QuicSendBuffer.BlockSize);

    private struct Block
    {
        internal Block(byte[] data, long start)
        {
            Data = data;
            Start = start;
            Length = 0;
        }

        internal byte[] Data;

        internal long Start;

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

    /// <summary>Writes slices of one array back to back from <paramref name="offset"/>.</summary>
    void WriteRun(long offset, byte[] source, ReadOnlySpan<QuicSegment> segments)
    {
        for (int i = 0; i < segments.Length; i++)
        {
            Write(offset, source.AsSpan(segments[i].Start, segments[i].Length));
            offset += segments[i].Length;
        }
    }
}

/// <summary>A slice of a plaintext buffer: where it starts and how long it is.</summary>
internal readonly struct QuicSegment
{
    internal QuicSegment(int start, int length)
    {
        Start = start;
        Length = length;
    }

    internal int Start { get; }

    internal int Length { get; }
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

    /// <summary>
    /// Takes one contiguous run, several slices of <paramref name="source"/> that are back to back in the stream starting at <paramref name="offset"/>.
    /// A run that continues the in-order cursor, with nothing held out of order, goes to the sink in one write. Any other run goes slice by slice
    /// through <see cref="Push"/>, so reassembly keeps its rules.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool PushRun(ulong offset, byte[] source, ReadOnlySpan<QuicSegment> segments, long total, ulong overflowError, IReceiveSink sink, out ulong error)
    {
        error = 0;
        if (total <= 0)
        {
            return true;
        }

        if (offset == _cursor && _pieces.Count == 0)
        {
            sink.WriteRun((long)_cursor, source, segments);
            _cursor = offset + (ulong)total;
            return true;
        }

        for (int i = 0; i < segments.Length; i++)
        {
            if (!Push(offset, source.AsSpan(segments[i].Start, segments[i].Length), overflowError, sink, out error))
            {
                return false;
            }

            offset += (ulong)segments[i].Length;
        }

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
