using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Titanium.Quic;

/// <summary>Datagrams a caller has already read, by index. The core reads each one in place and keeps no span past the call.</summary>
internal interface IQuicDatagramList
{
    ReadOnlySpan<byte> this[int index] { get; }
}

internal sealed partial class QuicConnectionCore
{
    // Plaintext of one chunk of a batch is laid back to back in the core's open buffer, so that the frame parse reads it where it lies.
    private const int BatchScratchBytes = 65536;

    // Packets one chunk takes. The chunk also ends when the next packet would not fit in the scratch.
    private const int BatchPackets = 64;

    // Slices one contiguous run of stream bytes holds before it is written.
    private const int RunSegmentLimit = 64;

    private BatchPacket[]? _batchPackets;

    private QuicSegment[]? _runSegments;

    private int _runCount;

    private long _runTotal;

    private ulong _runStream;

    private ulong _runOffset;

    private ulong _runNext;

    private bool _runFin;

    private struct BatchPacket
    {
        internal int Start;

        internal int Length;

        internal ulong Number;

        internal int DatagramLength;
    }

    /// <summary>
    /// Takes datagrams <paramref name="first"/> up to <paramref name="first"/> plus <paramref name="count"/> of one connection as a batch and returns how many it took, from the first.
    /// Only a 1-RTT packet after the handshake is taken, one packet to a datagram. It stops, without taking it, at the first datagram that is anything else or that does
    /// not open; the caller hands that datagram to <see cref="HandleDatagram"/>, which makes every decision it made before, and asks for the rest again.
    /// The work is done a pass at a time: one pass opens every packet (header protection off, AEAD open into the shared scratch), and the second pass parses
    /// the frames of each packet in order. Stream bytes that continue one another are written to the stream's ring once per run. Acknowledgement bookkeeping runs
    /// per packet, in packet order, exactly as <see cref="HandleDatagram"/> runs it, so when an acknowledgement is staged and what it holds do not change.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int HandleBatch<TList>(DateTimeOffset now, in TList list, int first, int count, in PathInfo path)
        where TList : struct, IQuicDatagramList
    {
        if (count < 1 || _engine is null || IsClosed || !HandshakeComplete)
        {
            return 0;
        }

        QuicPacketProtector? protector = Protector(QuicPacketKind.OneRtt, send: false);
        if (protector is null)
        {
            return 0;
        }

        int done = 0;
        while (done < count)
        {
            int packets = OpenChunk(protector, list, first + done, count - done, out int bytes, out bool exhausted);
            if (packets == 0)
            {
                break;
            }

            // What HandleDatagram does for each datagram before it reads one, once for the chunk.
            _now = now;
            _loss.HandshakeConfirmed = true;
            AddReceived(path, bytes);
            _path = path;
            _hasPath = true;
            done += packets;
            TakeChunk(packets);
            if (IsClosed || !exhausted)
            {
                break;
            }
        }

        if (done > 0)
        {
            ArmKeepAlive();
        }

        return done;
    }

    // First pass. Header protection is removed and the AEAD is opened for each datagram in turn, the plaintexts landing back to back in the scratch.
    // The replay window is advanced as each packet opens, so the next packet number is decoded against the right largest, as it was one datagram at a time.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int OpenChunk<TList>(QuicPacketProtector protector, in TList list, int first, int count, out int bytes, out bool exhausted)
        where TList : struct, IQuicDatagramList
    {
        byte[] scratch = OpenPlain(BatchScratchBytes);
        BatchPacket[] packets = _batchPackets ??= new BatchPacket[BatchPackets];
        int limit = Math.Min(count, BatchPackets);
        int used = 0;
        int taken = 0;
        bytes = 0;
        exhausted = true;
        while (taken < limit)
        {
            ReadOnlySpan<byte> datagram = list[first + taken];
            if (datagram.IsEmpty || (datagram[0] & 0xC0) != 0x40)
            {
                exhausted = false;
                break;
            }

            byte[]? owned = _ids.LongestOwnedPrefix(datagram[1..]);
            if (owned is null)
            {
                exhausted = false;
                break;
            }

            int packetNumberOffset = 1 + owned.Length;
            if (datagram.Length <= packetNumberOffset)
            {
                exhausted = false;
                break;
            }

            if (scratch.Length - used < datagram.Length)
            {
                // The chunk is full, not broken: the packets after it are taken by the next chunk.
                break;
            }

            if (!protector.OpenFrom(datagram, packetNumberOffset, Window(QuicPacketKind.OneRtt).Largest, out ulong number, scratch.AsSpan(used), out int length, out byte firstByte)
                || QuicPacket.ReservedBitsSet(firstByte)
                || !Window(QuicPacketKind.OneRtt).TryAccept(number))
            {
                exhausted = false;
                break;
            }

            packets[taken] = new BatchPacket { Start = used, Length = length, Number = number, DatagramLength = datagram.Length };
            used += length;
            bytes += datagram.Length;
            taken++;
        }

        return taken;
    }

    // Second pass. Each packet's frames are read in packet order. A packet's STREAM frames are held as a run while the next one continues it.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void TakeChunk(int packets)
    {
        byte[] scratch = _openPlain;
        BatchPacket[] chunk = _batchPackets!;
        _runSegments ??= new QuicSegment[RunSegmentLimit];
        _runCount = 0;
        _runTotal = 0;
        _runFin = false;
        if (_sawInitialPath && _path.Equals(_initialPath))
        {
            MarkAddressValidated(_path);
        }

        bool completed = false;
        for (int i = 0; i < packets; i++)
        {
            BatchPacket packet = chunk[i];
            ulong? previousLargest = _acksApplication.Largest;
            bool inOrder = previousLargest is null ? packet.Number == 0 : packet.Number == previousLargest.Value + 1;
            _acksApplication.Accept(packet.Number);
            bool eliciting = TakePayload(QuicPacketKind.OneRtt, scratch.AsSpan(packet.Start, packet.Length), batch: true, packet.Start);
            if (IsClosed)
            {
                break;
            }

            if (eliciting)
            {
                AcknowledgeEliciting(QuicPacketKind.OneRtt, inOrder);
            }

            if (IsClosed)
            {
                break;
            }

            completed = true;
        }

        if (!IsClosed)
        {
            FlushRun();
        }

        if (completed && !IsClosed)
        {
            NotePeerPacket();
        }
    }

    // Adds a STREAM frame's bytes to the run, or ends the run and starts a new one when the frame is another stream, does not continue
    // the offset, or would overflow the slice list. A frame with no data, or whose end overflows, is taken at once so that its checks run in order.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool DeferStream(ulong streamId, ulong offset, ReadOnlySpan<byte> data, bool fin, ReadOnlySpan<byte> plaintext, int plaintextStart)
    {
        ulong end = offset + (ulong)data.Length;
        if (data.IsEmpty || end < offset)
        {
            if (!FlushRun())
            {
                return false;
            }

            if (!_flow.AcceptStream(streamId, offset, data, out ulong error, fin))
            {
                MarkClosed(error, send: true);
                return false;
            }

            ReceivedStreamByte ??= _flow.FirstDelivered;
            return true;
        }

        if (_runCount > 0 && (_runStream != streamId || _runNext != offset || _runCount == RunSegmentLimit))
        {
            if (!FlushRun())
            {
                return false;
            }
        }

        if (_runCount == 0)
        {
            _runStream = streamId;
            _runOffset = offset;
            _runTotal = 0;
        }

        int start = plaintextStart + (int)Unsafe.ByteOffset(ref MemoryMarshal.GetReference(plaintext), ref MemoryMarshal.GetReference(data));
        _runSegments![_runCount++] = new QuicSegment(start, data.Length);
        _runTotal += data.Length;
        _runNext = end;
        if (fin)
        {
            _runFin = true;
            return FlushRun();
        }

        return true;
    }

    // Writes the held run, if any. A refusal closes the connection with the error the frame by frame path would have reported.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool FlushRun()
    {
        if (_runCount == 0)
        {
            return true;
        }

        int count = _runCount;
        bool fin = _runFin;
        long total = _runTotal;
        _runCount = 0;
        _runTotal = 0;
        _runFin = false;
        if (!_flow.AcceptStreamRun(_runStream, _runOffset, _openPlain, _runSegments.AsSpan(0, count), total, out ulong error, fin))
        {
            MarkClosed(error, send: true);
            return false;
        }

        ReceivedStreamByte ??= _flow.FirstDelivered;
        return true;
    }
}
