using System;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Titanium.Quic;

/// <summary>
/// RFC 9001 section 6 key update for the 1-RTT packet number space.
/// The next secret is <see cref="QuicInitial.DeriveUpdate"/> (<c>quic ku</c>). Header protection is not updated.
/// </summary>
internal sealed class QuicKeyUpdate : IDisposable
{
    internal const ulong AesGcmConfidentialityLimit = 1UL << 23;

    internal const ulong AesGcmIntegrityLimit = 1UL << 52;

    internal const ulong KeyUpdateError = 0x0e;

    internal const ulong AeadLimitReached = 0x0f;

    private readonly byte[] _sendSecret = new byte[32];

    private readonly byte[] _recvSecret = new byte[32];

    private readonly byte[] _nextRecvSecret = new byte[32];

    private readonly byte[] _headerSend = new byte[16];

    private readonly byte[] _headerRecv = new byte[16];

    private QuicPacketProtector? _send;

    private QuicPacketProtector? _recv;

    private QuicPacketProtector? _previousRecv;

    private QuicPacketProtector? _nextRecv;

    private bool _sendInstalled;

    private bool _recvInstalled;

    private bool _sendPhase;

    private bool _recvPhase;

    private bool _sendUsed;

    private bool _recvUsed;

    private ulong _firstSend;

    private ulong _firstRecv;

    private ulong _sealed;

    private ulong _authFailures;

    private ulong _confidentialityLimit = AesGcmConfidentialityLimit;

    private ulong _integrityLimit = AesGcmIntegrityLimit;

    private int _generation;

    private DateTimeOffset? _nextInitiateAt;

    private DateTimeOffset? _previousDiscardAt;

    private bool _disposed;

    internal bool Ready => _sendInstalled && _recvInstalled && _send is not null && _recv is not null;

    internal bool SendPhase => _sendPhase;

    internal QuicPacketProtector Send => _send!;

    internal QuicPacketProtector Recv => _recv!;

    internal void SetLimits(ulong confidentiality, ulong integrity)
    {
        _confidentialityLimit = confidentiality;
        _integrityLimit = integrity;
    }

    internal void InstallSend(ReadOnlySpan<byte> secret)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_sendInstalled || secret.Length < 32)
        {
            return;
        }

        secret[..32].CopyTo(_sendSecret);
        DeriveHeader(_sendSecret, _headerSend);
        _send = QuicPacketProtector.FromTraffic(_sendSecret, _headerSend);
        _sendInstalled = true;
    }

    internal void InstallRecv(ReadOnlySpan<byte> secret)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_recvInstalled || secret.Length < 32)
        {
            return;
        }

        secret[..32].CopyTo(_recvSecret);
        DeriveHeader(_recvSecret, _headerRecv);
        _recv = QuicPacketProtector.FromTraffic(_recvSecret, _headerRecv);
        _recvInstalled = true;
        PrecomputeNext();
    }

    internal bool CanSealOneMore() => _sealed < _confidentialityLimit;

    /// <summary>
    /// RFC 9001 section 6.6: initiate an update before the next seal would exceed the confidentiality limit.
    /// When an update is not allowed, the caller closes with <see cref="AeadLimitReached"/>.
    /// </summary>
    internal bool PrepareSend(ulong nextPacketNumber, DateTimeOffset now, ulong? largestAcked, bool handshakeConfirmed, TimeSpan probeTimeout, out ulong error)
    {
        error = 0;
        NotePhaseAcknowledged(now, largestAcked, probeTimeout);
        if (_sealed < _confidentialityLimit)
        {
            return true;
        }

        if (TryInitiate(now, largestAcked, handshakeConfirmed, probeTimeout, nextPacketNumber) && _sealed < _confidentialityLimit)
        {
            return true;
        }

        error = AeadLimitReached;
        return false;
    }

    /// <summary>
    /// RFC 9001 section 6.1. A later update waits until a packet from this phase is acknowledged,
    /// and until three probe timeouts after that acknowledgement (section 6.5).
    /// </summary>
    internal bool TryInitiate(DateTimeOffset now, ulong? largestAcked, bool handshakeConfirmed, TimeSpan probeTimeout, ulong nextPacketNumber)
    {
        NotePhaseAcknowledged(now, largestAcked, probeTimeout);
        if (!Ready || !handshakeConfirmed || !_sendUsed)
        {
            return false;
        }

        if (largestAcked is null || largestAcked.Value < _firstSend)
        {
            return false;
        }

        if (_generation > 0 && (_nextInitiateAt is null || now < _nextInitiateAt.Value))
        {
            return false;
        }

        RotateSend();
        RotateReceive();
        _generation++;
        _nextInitiateAt = null;
        _sendUsed = false;
        _sealed = 0;
        _firstSend = nextPacketNumber;
        return true;
    }

    internal void NoteSealed(ulong packetNumber)
    {
        if (!_sendUsed)
        {
            _sendUsed = true;
            _firstSend = packetNumber;
        }

        _sealed++;
    }

    internal readonly struct ReceiveOpen
    {
        internal readonly ulong PacketNumber;
        internal readonly int PlaintextLength;
        internal readonly byte FirstByte;
        internal readonly ulong Error;

        internal ReceiveOpen(ulong packetNumber, int plaintextLength, byte firstByte, ulong error)
        {
            PacketNumber = packetNumber;
            PlaintextLength = plaintextLength;
            FirstByte = firstByte;
            Error = error;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool TryReceive(
        ReadOnlySpan<byte> packet,
        int packetNumberOffset,
        ulong? largest,
        Span<byte> plaintext,
        DateTimeOffset now,
        TimeSpan probeTimeout,
        out ReceiveOpen opened)
    {
        opened = default;
        ulong error = 0;
        ulong packetNumber = 0;
        int plaintextLength = 0;
        byte firstByte = 0;
        ReceiveOpen Snap() => new(packetNumber, plaintextLength, firstByte, error);
        DiscardPrevious(now);
        if (_recv!.OpenFrom(packet, packetNumberOffset, largest, out packetNumber, plaintext, out plaintextLength, out firstByte))
        {
            NoteCurrentReceive(packetNumber, now, probeTimeout);
            opened = Snap();
            return true;
        }

        int copy = packetNumberOffset + 4;
        Span<byte> header = copy <= 64 ? stackalloc byte[64] : new byte[copy];
        if (!_recv.ReadShortHeader(packet, packetNumberOffset, largest, header, out int headerLength, out packetNumber, out bool phase))
        {
            packetNumber = 0;
            opened = Snap();
            return false;
        }

        firstByte = header[0];
        bool previous = false;
        QuicPacketProtector? chosen = null;
        if (phase != _recvPhase)
        {
            previous = _previousRecv is not null && (!_recvUsed || packetNumber < _firstRecv);
            chosen = previous ? _previousRecv : _nextRecv;
        }

        if (chosen is null || !chosen.DecryptBody(packet, header, headerLength, packetNumber, plaintext, out plaintextLength))
        {
            NoteAuthenticationFailure(out error);
            packetNumber = 0;
            plaintextLength = 0;
            opened = Snap();
            return false;
        }

        if (previous)
        {
            // RFC 9001 section 6.4: old keys must not successfully open a packet once a lower packet number used newer keys.
            if (_recvUsed && packetNumber >= _firstRecv)
            {
                error = KeyUpdateError;
                plaintextLength = 0;
                opened = Snap();
                return false;
            }

            opened = Snap();
            return true;
        }

        PromoteNext(packetNumber, now, probeTimeout);
        opened = Snap();
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _send?.Dispose();
        _recv?.Dispose();
        _previousRecv?.Dispose();
        _nextRecv?.Dispose();
        _send = null;
        _recv = null;
        _previousRecv = null;
        _nextRecv = null;
        CryptographicOperations.ZeroMemory(_sendSecret);
        CryptographicOperations.ZeroMemory(_recvSecret);
        CryptographicOperations.ZeroMemory(_nextRecvSecret);
        CryptographicOperations.ZeroMemory(_headerSend);
        CryptographicOperations.ZeroMemory(_headerRecv);
    }

    internal void ObserveAcknowledgement(DateTimeOffset now, ulong? largestAcked, TimeSpan probeTimeout)
        => NotePhaseAcknowledged(now, largestAcked, probeTimeout);

    private void NotePhaseAcknowledged(DateTimeOffset now, ulong? largestAcked, TimeSpan probeTimeout)
    {
        if (_generation == 0 || !_sendUsed || _nextInitiateAt is not null)
        {
            return;
        }

        if (largestAcked is null || largestAcked.Value < _firstSend)
        {
            return;
        }

        _nextInitiateAt = now + Three(probeTimeout);
    }

    private void NoteCurrentReceive(ulong packetNumber, DateTimeOffset now, TimeSpan probeTimeout)
    {
        if (!_recvUsed)
        {
            _recvUsed = true;
            _firstRecv = packetNumber;
            if (_generation > 0 && _previousRecv is not null && _previousDiscardAt is null)
            {
                _previousDiscardAt = now + Three(probeTimeout);
            }

            return;
        }

        if (packetNumber < _firstRecv)
        {
            _firstRecv = packetNumber;
        }
    }

    private void NoteAuthenticationFailure(out ulong error)
    {
        error = 0;
        if (_authFailures < ulong.MaxValue)
        {
            _authFailures++;
        }

        if (_authFailures > _integrityLimit)
        {
            error = AeadLimitReached;
        }
    }

    private void PromoteNext(ulong packetNumber, DateTimeOffset now, TimeSpan probeTimeout)
    {
        RotateReceive();
        _recvUsed = true;
        _firstRecv = packetNumber;
        _previousDiscardAt = now + Three(probeTimeout);
        if (_sendPhase != _recvPhase)
        {
            RotateSend();
        }

        _generation++;
        _nextInitiateAt = null;
        _sendUsed = false;
        _sealed = 0;
    }

    private void RotateSend()
    {
        Span<byte> next = stackalloc byte[32];
        QuicInitial.DeriveUpdate(HashAlgorithmName.SHA256, _sendSecret, next);
        next.CopyTo(_sendSecret);
        CryptographicOperations.ZeroMemory(next);
        QuicPacketProtector? old = _send;
        _send = QuicPacketProtector.FromTraffic(_sendSecret, _headerSend);
        old?.Dispose();
        _sendPhase = !_sendPhase;
    }

    private void RotateReceive()
    {
        _previousRecv?.Dispose();
        _previousRecv = _recv;
        _recv = _nextRecv;
        _nextRecv = null;
        _nextRecvSecret.AsSpan(0, 32).CopyTo(_recvSecret);
        _recvPhase = !_recvPhase;
        _recvUsed = false;
        _previousDiscardAt = null;
        PrecomputeNext();
    }

    private void PrecomputeNext()
    {
        QuicInitial.DeriveUpdate(HashAlgorithmName.SHA256, _recvSecret, _nextRecvSecret);
        _nextRecv?.Dispose();
        _nextRecv = QuicPacketProtector.FromTraffic(_nextRecvSecret, _headerRecv);
    }

    private void DiscardPrevious(DateTimeOffset now)
    {
        if (_previousDiscardAt is DateTimeOffset due && now >= due)
        {
            _previousRecv?.Dispose();
            _previousRecv = null;
            _previousDiscardAt = null;
        }
    }

    private static void DeriveHeader(ReadOnlySpan<byte> secret, Span<byte> header)
    {
        Span<byte> key = stackalloc byte[16];
        Span<byte> iv = stackalloc byte[12];
        QuicInitial.DeriveTraffic(HashAlgorithmName.SHA256, secret, key, iv, header);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(iv);
    }

    private static TimeSpan Three(TimeSpan probeTimeout)
    {
        long ticks = probeTimeout.Ticks;
        if (ticks < 0)
        {
            ticks = 0;
        }

        if (ticks > long.MaxValue / 3)
        {
            ticks = long.MaxValue / 3;
        }

        return TimeSpan.FromTicks(ticks * 3);
    }
}
