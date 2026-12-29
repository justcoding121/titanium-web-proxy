using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Titanium.Quic;

/// <summary>
/// RFC 9001 section 6 key update for the 1-RTT packet number space.
/// The next secret is <see cref="QuicInitial.DeriveUpdate"/> (<c>quic ku</c>) under the negotiated suite's hash.
/// Header protection is not updated.
/// </summary>
internal sealed class QuicKeyUpdate : IDisposable
{
    internal const ulong AesGcmConfidentialityLimit = 1UL << 23;

    internal const ulong AesGcmIntegrityLimit = 1UL << 52;

    internal const ulong KeyUpdateError = 0x0e;

    internal const ulong AeadLimitReached = 0x0f;

    // A traffic secret is 48 bytes under SHA-384, the longest a TLS 1.3 suite gives.
    private const int MaxSecretLength = 48;

    private readonly byte[] _sendSecret = new byte[MaxSecretLength];

    private readonly byte[] _recvSecret = new byte[MaxSecretLength];

    private readonly byte[] _nextRecvSecret = new byte[MaxSecretLength];

    private readonly byte[] _headerSend = new byte[32];

    private readonly byte[] _headerRecv = new byte[32];

    private QuicProtection _protection = QuicProtection.Initial;

    private int _secretLength;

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

    private bool _limitsOverridden;

    private int _generation;

    private DateTimeOffset? _nextInitiateAt;

    private DateTimeOffset? _previousDiscardAt;

    private bool _disposed;

    internal bool Ready => _sendInstalled && _recvInstalled && _send is not null && _recv is not null;

    /// <summary>True while previous receive keys are still live after a key update.</summary>
    internal bool PreviousReceiveKeysLive => _previousRecv is not null;

    internal bool SendPhase => _sendPhase;

    internal QuicPacketProtector Send => _send!;

    internal QuicPacketProtector Recv => _recv!;

    internal void SetLimits(ulong confidentiality, ulong integrity)
    {
        _limitsOverridden = true;
        _confidentialityLimit = confidentiality;
        _integrityLimit = integrity;
    }

    /// <summary>
    /// Installs the sending keys for the negotiated suite. The suite is passed with the secret because RFC 9001
    /// section 5.1 derives <c>quic key</c>, <c>quic iv</c>, and <c>quic hp</c> under that suite's hash.
    /// </summary>
    /// <param name="secret">The client or server 1-RTT traffic secret.</param>
    /// <param name="protection">The negotiated suite.</param>
    internal void InstallSend(ReadOnlySpan<byte> secret, in QuicProtection protection)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        UseProtection(protection);
        int length = SecretLength(secret);
        if (_sendInstalled || length == 0)
        {
            return;
        }

        secret[..length].CopyTo(_sendSecret);
        DeriveHeader(_sendSecret.AsSpan(0, length), _headerSend);
        _send = QuicPacketProtector.FromTraffic(_sendSecret.AsSpan(0, length), protection, _headerSend.AsSpan(0, protection.KeyLength));
        _sendInstalled = true;
    }

    /// <summary>
    /// Installs the receiving keys for the negotiated suite.
    /// </summary>
    /// <param name="secret">The client or server 1-RTT traffic secret.</param>
    /// <param name="protection">The negotiated suite.</param>
    internal void InstallRecv(ReadOnlySpan<byte> secret, in QuicProtection protection)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        UseProtection(protection);
        int length = SecretLength(secret);
        if (_recvInstalled || length == 0)
        {
            return;
        }

        secret[..length].CopyTo(_recvSecret);
        DeriveHeader(_recvSecret.AsSpan(0, length), _headerRecv);
        _recv = QuicPacketProtector.FromTraffic(_recvSecret.AsSpan(0, length), protection, _headerRecv.AsSpan(0, protection.KeyLength));
        _recvInstalled = true;
        PrecomputeNext();
    }

    /// <summary>
    /// Records the negotiated suite. The protection levels are fixed for the connection, so a later call is the same
    /// suite and changes nothing. A limit a test set explicitly wins over the suite default.
    /// </summary>
    private void UseProtection(in QuicProtection protection)
    {
        _protection = protection;
        _secretLength = protection.HashLength;
        if (!_limitsOverridden)
        {
            _confidentialityLimit = protection.ConfidentialityLimit;
            _integrityLimit = protection.IntegrityLimit;
        }
    }

    /// <summary>The traffic secret length the selected suite gives, or zero when the secret is too short for it.</summary>
    private int SecretLength(ReadOnlySpan<byte> secret)
    {
        int length = _secretLength == 0 ? QuicProtection.Initial.HashLength : _secretLength;
        return secret.Length < length ? 0 : length;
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

    internal readonly struct ReceiveContext
    {
        internal readonly int PacketNumberOffset;
        internal readonly ulong? Largest;
        internal readonly DateTimeOffset Now;
        internal readonly TimeSpan ProbeTimeout;
        internal readonly QuicLossRecovery? Loss;

        internal ReceiveContext(
            int packetNumberOffset,
            ulong? largest,
            DateTimeOffset now,
            TimeSpan probeTimeout,
            QuicLossRecovery? loss = null)
        {
            PacketNumberOffset = packetNumberOffset;
            Largest = largest;
            Now = now;
            ProbeTimeout = probeTimeout;
            Loss = loss;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    internal bool TryReceive(
        ReadOnlySpan<byte> packet,
        Span<byte> plaintext,
        in ReceiveContext context,
        out ReceiveOpen opened)
    {
        opened = default;
        // Previous keys stay until the discard deadline. With none live, skip the clock check.
        if (_previousRecv is not null)
        {
            DiscardPrevious(context.Now);
        }

        if (_recv!.OpenFrom(packet, context.PacketNumberOffset, context.Largest, out ulong packetNumber, plaintext, out int plaintextLength, out byte firstByte))
        {
            NoteCurrentReceive(packetNumber, context.Now, context.ProbeTimeout);
            opened = new ReceiveOpen(packetNumber, plaintextLength, firstByte, 0);
            return true;
        }

        int copy = context.PacketNumberOffset + 4;
        if (copy <= 128)
        {
            Span<byte> header = stackalloc byte[128];
            return TryReceiveShort(packet, header[..copy], plaintext, in context, out opened);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(copy);
        try
        {
            return TryReceiveShort(packet, rented.AsSpan(0, copy), plaintext, in context, out opened);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryReceiveShort(
        ReadOnlySpan<byte> packet,
        Span<byte> header,
        Span<byte> plaintext,
        in ReceiveContext context,
        out ReceiveOpen opened)
    {
        opened = default;
        ulong error = 0;
        ulong packetNumber = 0;
        int plaintextLength = 0;
        byte firstByte = 0;
        ReceiveOpen Snap() => new(packetNumber, plaintextLength, firstByte, error);
        if (!_recv!.ReadShortHeader(packet, context.PacketNumberOffset, context.Largest, header, out int headerLength, out packetNumber, out bool phase))
        {
            packetNumber = 0;
            opened = Snap();
            return false;
        }

        firstByte = header[0];
        bool previous = false;
        QuicPacketProtector? chosen = null;
        TimeSpan probeTimeout = context.ProbeTimeout;
        QuicLossRecovery? loss = context.Loss;
        if (phase != _recvPhase)
        {
            previous = _previousRecv is not null && (!_recvUsed || packetNumber < _firstRecv);
            chosen = previous ? _previousRecv : _nextRecv;
            if (probeTimeout == default && loss is not null)
            {
                probeTimeout = loss.CurrentProbeTimeout();
            }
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

        PromoteNext(packetNumber, context.Now, probeTimeout);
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
        int length = SecretLength(_sendSecret);
        Span<byte> next = stackalloc byte[MaxSecretLength];
        QuicInitial.DeriveUpdate(_protection.Hash, _sendSecret.AsSpan(0, length), next[..length]);
        next[..length].CopyTo(_sendSecret);
        CryptographicOperations.ZeroMemory(next);
        QuicPacketProtector? old = _send;
        _send = QuicPacketProtector.FromTraffic(_sendSecret.AsSpan(0, length), _protection, _headerSend.AsSpan(0, _protection.KeyLength));
        old?.Dispose();
        _sendPhase = !_sendPhase;
    }

    private void RotateReceive()
    {
        int length = SecretLength(_recvSecret);
        _previousRecv?.Dispose();
        _previousRecv = _recv;
        _recv = _nextRecv;
        _nextRecv = null;
        _nextRecvSecret.AsSpan(0, length).CopyTo(_recvSecret);
        _recvPhase = !_recvPhase;
        _recvUsed = false;
        _previousDiscardAt = null;
        PrecomputeNext();
    }

    private void PrecomputeNext()
    {
        int length = SecretLength(_recvSecret);
        QuicInitial.DeriveUpdate(_protection.Hash, _recvSecret.AsSpan(0, length), _nextRecvSecret.AsSpan(0, length));
        _nextRecv?.Dispose();
        _nextRecv = QuicPacketProtector.FromTraffic(_nextRecvSecret.AsSpan(0, length), _protection, _headerRecv.AsSpan(0, _protection.KeyLength));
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

    // RFC 9001 section 5.4.3: the header protection key is the same length as the packet protection key, and every
    // expansion uses the negotiated suite's hash.
    private void DeriveHeader(ReadOnlySpan<byte> secret, Span<byte> header)
    {
        Span<byte> key = stackalloc byte[32];
        Span<byte> iv = stackalloc byte[12];
        QuicInitial.DeriveTraffic(_protection.Hash, secret, key[.._protection.KeyLength], iv, header[.._protection.KeyLength]);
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
