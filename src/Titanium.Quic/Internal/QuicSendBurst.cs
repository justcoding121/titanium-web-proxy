using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

internal sealed partial class QuicConnectionCore
{
    // Sequential sealed packets of one eligible burst. Drain walks this by index, so a bulk
    // response never searches or shifts the staged ring.
    private BurstSlot[] _burst = new BurstSlot[MaxBurstSlots];

    private int _burstHead;

    private int _burstCount;

    private long _burstCountedBytes;

    private bool _burstPacking;

    private const int MaxBurstSlots = 32;

    /// <summary>Test hook. When true, StageReady always uses the per-packet packer.</summary>
    internal bool DisableSendBurstForTest;

    /// <summary>Packets this connection sealed on the burst path. Test and proof counter.</summary>
    internal int BurstPacketsSealed;

    /// <summary>Packets this connection emitted from the burst queue.</summary>
    internal int BurstPacketsSent;

    internal int BurstQueuedForTest => _burstCount;

    private bool BurstHoldsFlight()
    {
        for (int i = 0; i < _burstCount; i++)
        {
            if (_burst[(_burstHead + i) % _burst.Length].Shared)
            {
                return true;
            }
        }

        return false;
    }

    private struct BurstSlot
    {
        internal byte[] Buffer;

        internal int Offset;

        internal int Length;

        internal PathInfo Path;

        internal ulong Number;

        internal QuicPlaintextSpans? Payload;

        internal bool Shared;

        internal byte[]? DestinationId;

        internal bool KeyPhase;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryStageBurst(IReadOnlyList<Outgoing> ready, int frameRoom, long held)
    {
        if (!BurstEligible(ready))
        {
            return false;
        }

        if (!TryPrepareBatchSend(out QuicPacketProtector protector, out bool keyPhase))
        {
            _flow.ReturnReady(ready[0].StreamId, (ulong)ready[0].Offset);
            return true;
        }

        Outgoing outgoing = ready[0];
        long at = outgoing.Offset;
        long end = outgoing.Offset + outgoing.Length;
        int seals = 0;
        long stagingRoom = _loss.StagingRoom();
        long heldNow = held;
        long packetStart = at;
        Span<byte> pendingAck = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
        int ackLength = _applicationUnacked > 0 ? WriteApplicationAck(pendingAck) : 0;
        if (frameRoom - ackLength <= StreamFrameHeaderMaximum)
        {
            ackLength = 0;
        }

        byte[] frame = _buffers.Rent(frameRoom);
        bool frameLive = true;
        int dirty = 0;
        _burstPacking = true;
        try
        {
            while (at < end && seals < MaxSealsPerStage && _burstCount < MaxBurstSlots)
            {
                long headroom = stagingRoom - heldNow - WindowSlack;
                if (headroom <= 0)
                {
                    break;
                }

                QuicPlaintextSpans spans = _buffers.RentSpans();
                int packetAt = 0;
                if (ackLength > 0)
                {
                    pendingAck[..ackLength].CopyTo(frame);
                    packetAt = ackLength;
                    spans.AddHeader(frame, 0, ackLength);
                }

                int frameAt = packetAt;
                bool wroteStream = false;
                packetStart = at;
                while (at < end)
                {
                    int header = StreamFrameHeaderSize(outgoing.StreamId, (ulong)at);
                    long room = frameRoom - packetAt - header;
                    if (headroom - room < 0)
                    {
                        room += headroom - room;
                    }

                    if (room <= 0)
                    {
                        break;
                    }

                    int chunk = (int)Math.Min(Math.Min(room, end - at), outgoing.UntilBlockEnd(at));
                    if (chunk <= 0)
                    {
                        break;
                    }

                    bool lastByte = at + chunk == end && _flow.FinishPending(outgoing.StreamId);
                    int headerLen = WriteBurstStreamHeader(frame.AsSpan(frameAt, frameRoom - frameAt), outgoing.StreamId, (ulong)at, outgoing.Slice(at, chunk), lastByte);
                    if (headerLen == 0)
                    {
                        break;
                    }

                    spans.AddHeader(frame, frameAt, headerLen);
                    spans.AddPayload(outgoing.Buffer, at, chunk);
                    frameAt += headerLen;
                    packetAt += headerLen + chunk;
                    at += chunk;
                    wroteStream = true;
                    if (lastByte)
                    {
                        _flow.ClearFinish(outgoing.StreamId);
                        _flow.NoteLocalSendClosed(outgoing.StreamId);
                        if (!TryAppendBurstMaxStreams(frame, frameRoom, spans, ref frameAt, ref packetAt))
                        {
                            EmitPendingMaxStreams();
                        }
                    }
                }

                if (!wroteStream || packetAt <= 0)
                {
                    spans.Release(_buffers);
                    frameLive = false;
                    at = packetStart;
                    break;
                }

                if (packetAt > dirty)
                {
                    dirty = packetAt;
                }

                int sealedLength = SealAndStageSpans(
                    QuicPacketKind.OneRtt,
                    protector,
                    spans,
                    0,
                    new SealExtras(countCongestion: true, prepared: true, keyPhase: keyPhase));
                if (sealedLength <= 0)
                {
                    frameLive = false;
                    at = packetStart;
                    break;
                }

                frameLive = false;
                if (_applicationSend is not null)
                {
                    protector = _applicationSend;
                    keyPhase = SendKeyPhase;
                }

                seals++;
                BurstPacketsSealed++;
                heldNow += packetAt;
                if (ackLength > 0)
                {
                    AcknowledgementSent(QuicPacketKind.OneRtt);
                    ackLength = 0;
                }

                frame = _buffers.Rent(frameRoom);
                frameLive = true;
                dirty = 0;
            }
        }
        finally
        {
            _burstPacking = false;
            if (frameLive)
            {
                if (dirty > 0)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(frame.AsSpan(0, Math.Min(dirty, frame.Length)));
                }

                _buffers.Return(frame);
            }
        }

        if (at < end)
        {
            _flow.ReturnReady(outgoing.StreamId, (ulong)at);
        }

        // Eligible bursts own the ready bytes. A miss that sealed nothing still returns true so
        // PackReady does not rewrite frames TakeReady already handed out and then rewound.
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool BurstEligible(IReadOnlyList<Outgoing> ready)
    {
        if (DisableSendBurstForTest || ready.Count != 1)
        {
            return false;
        }

        if (!HandshakeComplete || IsClosed || _applicationSend is null || !_hasPath)
        {
            return false;
        }

        // A held flight cannot take another shared seal, but the burst can still pack into
        // rented buffers. Falling back to PackReady here sent a third of a bulk body on the
        // old path, because receive ran StageReady while the previous drain still held the flight.
        if (_controlLength > 0 || _stagedCount > 0 || _burstCount > 0)
        {
            return false;
        }

        if (_loss.Pending.Count > 0 || _loss.DatagramProbePending || _probeNumber is not null || _challenges.Count > 0)
        {
            return false;
        }

        if (_mtu.InFlight || _paths.Count != 1 || !IsPathValidated(_path))
        {
            return false;
        }

        Outgoing outgoing = ready[0];
        int frameRoom = _mtu.Ceiling - ShortPacketOverhead(DestinationId().Length);
        if (outgoing.Length < frameRoom)
        {
            return false;
        }

        if (_keys is { Ready: true } && !_keys.CanSealOneMore())
        {
            return false;
        }

        return true;
    }

    private bool TryAppendBurstMaxStreams(byte[] frame, int frameRoom, QuicPlaintextSpans spans, ref int frameAt, ref int packetAt)
    {
        Span<byte> encoded = stackalloc byte[16];
        while (_flow.TryPeekMaxStreams(out bool unidirectional, out ulong limit))
        {
            var maxStreams = new QuicFrame
            {
                Kind = QuicFrameKind.MaxStreams,
                Unidirectional = unidirectional,
                Limit = limit,
            };
            int count = QuicFrameWriter.Write(in maxStreams, default, encoded);
            int room = frameRoom - packetAt;
            if (count <= 0 || count > room)
            {
                return false;
            }

            encoded[..count].CopyTo(frame.AsSpan(frameAt));
            spans.AddHeader(frame, frameAt, count);
            frameAt += count;
            packetAt += count;
            CommitMaxStreams(unidirectional, limit);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int WriteBurstStreamHeader(Span<byte> destination, ulong streamId, ulong offset, ReadOnlySpan<byte> data, bool fin)
    {
        var stream = new QuicFrame
        {
            Kind = QuicFrameKind.Stream,
            StreamId = streamId,
            Offset = offset,
            HasLength = true,
            Fin = fin,
            Data = data,
        };
        return QuicFrameWriter.WriteStreamHeader(in stream, destination);
    }

    private bool TryStageBurstSlot(in PathInfo path, byte[] sealedBuffer, int length, in SealedPacket sealedPacket)
    {
        int offset = sealedPacket.Offset;
        if (_burstCount == _burst.Length || length <= 0 || length > 65535
            || (uint)offset > (uint)sealedBuffer.Length || length > sealedBuffer.Length - offset)
        {
            return false;
        }

        int slot = (_burstHead + _burstCount) % _burst.Length;
        _burst[slot] = new BurstSlot
        {
            Buffer = sealedBuffer,
            Offset = sealedPacket.Offset,
            Length = length,
            Path = path,
            Number = sealedPacket.Number,
            Payload = sealedPacket.Payload,
            Shared = sealedPacket.Shared,
            DestinationId = sealedPacket.DestinationId,
            KeyPhase = sealedPacket.KeyPhase,
        };
        _burstCount++;
        _burstCountedBytes += length;
        return true;
    }

    private void ReleaseBurst()
    {
        for (int i = 0; i < _burstCount; i++)
        {
            BurstSlot slot = _burst[(_burstHead + i) % _burst.Length];
            if (!slot.Shared && slot.Buffer is not null)
            {
                _buffers.Return(slot.Buffer);
            }

            slot.Payload?.Release(_buffers);
            _burst[(_burstHead + i) % _burst.Length] = default;
        }

        _burstHead = 0;
        _burstCount = 0;
        _burstCountedBytes = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool PreviewBurst(int budget, out bool shared, out int length)
    {
        shared = false;
        length = 0;
        if (_burstCount == 0)
        {
            return false;
        }

        BurstSlot slot = _burst[_burstHead];
        if (budget < slot.Length || !Fits(slot.Path, slot.Length, out _))
        {
            return false;
        }

        if (IsPathValidated(slot.Path) && slot.Length > _mtu.Ceiling)
        {
            return false;
        }

        if (!_loss.Allows(slot.Length, QuicPacketKind.OneRtt))
        {
            return false;
        }

        if (!_pacer.Allows(_now, slot.Length, _loss.SmoothedRtt, _loss.HasRoundTripSample,
                _loss.CongestionWindow, _loss.Controller.MinimumWindow, _loss.Controller.InSlowStart))
        {
            return false;
        }

        shared = slot.Shared;
        length = slot.Length;
        _prepared = BurstPrepared;
        return true;
    }

    private const int BurstPrepared = -2;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int EmitBurst(int budget, Span<byte> copyDest, bool allowAlias, out PathInfo path, out ReadOnlyMemory<byte> slice, out bool aliased)
    {
        path = default;
        slice = default;
        aliased = false;
        if (_burstCount == 0)
        {
            return 0;
        }

        BurstSlot slot = _burst[_burstHead];
        if (slot.Length > budget || !Fits(slot.Path, slot.Length, out int pathIndex))
        {
            return 0;
        }

        var staged = new Staged
        {
            Buffer = slot.Buffer,
            Offset = slot.Offset,
            Length = slot.Length,
            Path = slot.Path,
            Track = true,
            Kind = QuicPacketKind.OneRtt,
            Number = slot.Number,
            Payload = slot.Payload,
            Shared = slot.Shared,
            DestinationId = slot.DestinationId,
            KeyPhase = slot.KeyPhase,
        };
        if (!WriteStaged(staged, allowAlias, copyDest, ref slice, ref aliased))
        {
            return 0;
        }

        _burst[_burstHead] = default;
        _burstHead = (_burstHead + 1) % _burst.Length;
        _burstCount--;
        if (_burstCount == 0)
        {
            _burstHead = 0;
        }

        _burstCountedBytes -= slot.Length;
        BurstPacketsSent++;
        NoteSent(staged, pathIndex, out path);
        return slot.Length;
    }

    /// <summary>
    /// Opens a packet this connection sealed, so a test can compare plaintext frames of two paths.
    /// </summary>
    internal bool TryOpenSentForTest(Span<byte> packet, Span<byte> plaintext, out int plaintextLength)
    {
        plaintextLength = 0;
        if (_applicationSend is null || packet.Length < 3)
        {
            return false;
        }

        int idLength = DestinationId().Length;
        int packetNumberOffset = 1 + idLength;
        return _applicationSend.Open(packet, packetNumberOffset, null, out _, plaintext, out plaintextLength);
    }
}
