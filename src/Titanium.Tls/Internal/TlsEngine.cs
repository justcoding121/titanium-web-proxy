using System;
using System.Buffers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Titanium.Tls;

internal enum TlsRole
{
    Client = 0,
    Server = 1,
}

internal enum TlsEngineState
{
    Start = 0,
    WaitServerHelloOrHrr = 1,
    WaitCertificateRequestOrCertificate = 11,
    WaitEncryptedExtensions = 2,
    WaitCertificate = 3,
    WaitCertificateDecision = 4,
    WaitCertificateVerify = 5,
    WaitClientHello = 6,
    WaitClientHelloDecision = 7,
    WaitClientCertificate = 12,
    WaitClientCertificateVerify = 13,
    WaitClientCertificateDecision = 14,
    WaitFinished = 8,
    Connected = 9,
    Closed = 10,
    WaitTls12Certificate = 15,
    WaitTls12ServerKeyExchange = 16,
    WaitTls12ServerHelloDone = 17,
    WaitTls12ServerChangeCipherSpec = 18,
    WaitTls12ServerFinished = 19,
    WaitTls12ClientKeyExchange = 20,
    WaitTls12ClientChangeCipherSpec = 21,
    WaitTls12ClientFinished = 22,
}

internal enum TlsEventKind
{
    ClientHelloReceived = 1,
    ServerCertificateReceived = 2,
    HandshakeCompleted = 3,
    PeerAlert = 4,
    NeedMoreData = 5,
    TicketReceived = 6,
    KeyUpdateRequired = 7,
    ClientCertificateReceived = 8,
}

internal readonly struct TlsEvent
{
    internal TlsEventKind Kind { get; init; }

    internal byte Alert { get; init; }
}

/// <summary>Bytes to write and events from one <see cref="TlsEngine.Advance"/> or Resume call.</summary>
internal sealed class TlsOutput
{
    // A 0-RTT flight carries the ClientHello plus up to 16 KiB of early records. The ordinary handshake stays well under 16 KiB.
    private const int MaxBytes = 32768;

    private const int InitialBytes = 4096;
    private byte[] _bytes = [];
    private readonly TlsEvent[] _events = new TlsEvent[8];
    private readonly TlsSegment[] _segments = new TlsSegment[8];
    private int _length;
    private int _used;
    private int _eventCount;
    private int _segmentCount;

    private struct TlsSegment
    {
        internal int Level;

        internal int Offset;

        internal int Length;
    }

    internal ReadOnlySpan<byte> Bytes => _bytes.AsSpan(0, _length);

    internal ReadOnlyMemory<byte> WrittenMemory => _bytes.AsMemory(0, _length);

    internal int EventCount => _eventCount;

    internal TlsEvent Event(int index) => _events[index];

    internal void Clear()
    {
        _length = 0;
        _eventCount = 0;
        _segmentCount = 0;
    }

    internal void Release()
    {
        if (_bytes.Length > 0)
        {
            // A socket keeps a reference to the last buffer a write used. Returning the buffer to the
            // shared pool means that reference costs an idle connection nothing.
            CryptographicOperations.ZeroMemory(_bytes.AsSpan(0, _used));
            ArrayPool<byte>.Shared.Return(_bytes);
            _bytes = [];
            _used = 0;
        }

        Clear();
    }

    internal int SegmentCount => _segmentCount;

    internal (int Level, int Offset, int Length) Segment(int index)
    {
        TlsSegment segment = _segments[index];
        return (segment.Level, segment.Offset, segment.Length);
    }

    internal void AddDatagram(int level, ReadOnlySpan<byte> bytes)
    {
        int start = _length;
        AddBytes(bytes);
        if (_segmentCount > 0)
        {
            TlsSegment previous = _segments[_segmentCount - 1];
            if (previous.Level == level && previous.Offset + previous.Length == start)
            {
                previous.Length += bytes.Length;
                _segments[_segmentCount - 1] = previous;
                return;
            }
        }

        if (_segmentCount == _segments.Length)
        {
            throw new InvalidOperationException("The engine produced more datagram segments than the stub buffer holds.");
        }

        _segments[_segmentCount++] = new TlsSegment { Level = level, Offset = start, Length = bytes.Length };
    }

    internal void AddBytes(ReadOnlySpan<byte> bytes)
    {
        Ensure(_length + bytes.Length);
        bytes.CopyTo(_bytes.AsSpan(_length));
        _length += bytes.Length;
        if (_length > _used)
        {
            _used = _length;
        }
    }

    private void Ensure(int length)
    {
        if (length > MaxBytes)
        {
            throw new InvalidOperationException("The engine produced more output than the stub buffer holds.");
        }

        if (_bytes.Length >= length)
        {
            return;
        }

        int size = _bytes.Length == 0 ? InitialBytes : _bytes.Length;
        while (size < length)
        {
            size *= 2;
        }

        byte[] next = ArrayPool<byte>.Shared.Rent(size);
        if (_length > 0)
        {
            _bytes.AsSpan(0, _length).CopyTo(next);
        }

        if (_bytes.Length > 0)
        {
            CryptographicOperations.ZeroMemory(_bytes.AsSpan(0, _used));
            ArrayPool<byte>.Shared.Return(_bytes);
        }

        _bytes = next;
        _used = _length;
    }

    internal void AddEvent(TlsEventKind kind, byte alert = 0)
    {
        if (_eventCount == _events.Length)
        {
            throw new InvalidOperationException("The engine produced more events than the stub buffer holds.");
        }

        _events[_eventCount++] = new TlsEvent { Kind = kind, Alert = alert };
    }
}

/// <summary>
/// Sans-IO handshake driver. The client completes a TLS 1.3 handshake. The server answers one after
/// <see cref="TlsEventKind.ClientHelloReceived"/>.
/// </summary>
internal sealed partial class TlsEngine : IDisposable
{
    internal const int MaxEmptyRecords = 32;

    internal const int MaxKeyUpdates = 32;
    internal const int DefaultMaxBufferedBytes = HandshakeFraming.DefaultMaxMessageBytes + TlsRecordProtector.HeaderLength;

    private readonly TlsRole _role;
    private readonly int _maxBufferedBytes;
    private readonly int _maxHandshakeMessage;
    private byte[] _stash = [];
    private byte[] _body = [];
    private HandshakeReassembler _handshake = null!;
    private bool _buffersReady;
    private bool _keepRecordBuffer;
    private int _stashLength;
    private int _stashHighWater;
    private int _bodyUsed;
    private int _pendingHandshake;
    private int _emptyRecords;

    private int _keyUpdates;
    private int _acceptedChangeCipherSpec;
    private bool _paused;
    private bool _endOfRecord;
    private bool _alertsEncrypted;
    private bool _ignoreEarlyData;
    private int _earlyDataSkipped;
    private const int MaxIgnoredEarlyData = 16384;
    private bool _clientOfferedEarly;
    private bool _acceptEarly;
    private int _earlyReceived;
    private uint _acceptedMaxEarlyData;
    private TlsRecordProtector? _earlyRead;
    private TlsRecordProtector? _earlyWrite;
    private SecretBuffer? _earlyTraffic;
    private byte[]? _earlyPlaintext;
    private int _earlySent;
    private bool _replayEarlyAtApplication;
    private bool _offeringEarly;
    private uint _ticketMaxEarlyData;
    private byte[]? _resumedIdentity;
    private long _ticketExpires;
    private uint _presentedTicketLifetime;

    internal bool EnableEarlyData { get; set; }

    internal EarlyDataAntiReplay? EarlyDataReplay { get; set; }

    internal bool SendOversizedEarlyData { get; set; }

    internal byte[]? EarlyApplicationData
    {
        get => _earlyPlaintext;
        set => _earlyPlaintext = value is { Length: > 0 } ? (byte[])value.Clone() : null;
    }

    internal bool EarlyDataAccepted { get; private set; }

    internal bool EarlyDataLacksForwardSecrecy { get; private set; }

    internal bool OfferedEarlyData => _offeringEarly;

    internal int EarlyOctetsSent => _earlySent;

    internal uint AcceptedMaxEarlyData => _acceptedMaxEarlyData;
    private byte[]? _plaintext;
    private int _plaintextLength;
    private int _plaintextOffset;
    private SecretBuffer? _exporter;
    private TlsCertificateCheck? _serverCheck;
    private X509Certificate2? _remoteCertificate;
    private bool _sentClientCertificate;
    private bool _clientAuthenticated;
    private byte[]? _loggedRandom;
    internal bool KeyUpdateResponseNeeded;

    internal bool SendKeyUpdate;

    /// <summary>The peer sent <c>close_notify</c>. Reads end; this side may still write.</summary>
    private bool _peerReadClosed;

    internal byte LastLocalAlert { get; private set; }

    /// <summary>QUIC carries handshake bytes without TLS records. Packet protection is outside this engine.</summary>
    internal bool DatagramTransport { get; set; }

    internal byte[]? LocalTransportParameters { get; set; }

    internal byte[]? PeerTransportParameters { get; private set; }

    /// <summary>When set, a protected alert is recorded and <see cref="TlsStream"/> writes it under the write lock.</summary>
    internal bool DeferSealedAlerts { get; set; }

    /// <summary>When set, a client offers only these cipher suites, in this order.</summary>
    internal ushort[]? ClientCipherSuites { get; set; }

    internal bool HasDeferredAlert { get; private set; }

    internal void ClearDeferredAlert() => HasDeferredAlert = false;

    private TlsAlgorithmPolicy _algorithmPolicy;

    internal TlsAlgorithmPolicy AlgorithmPolicy
    {
        get => _algorithmPolicy;
        set
        {
            _algorithmPolicy = value;
            if (value == TlsAlgorithmPolicy.FipsApprovedOnly && _shareGroup == (ushort)NamedGroup.X25519)
            {
                _shareGroup = (ushort)NamedGroup.Secp256r1;
            }
        }
    }
    private readonly IEntropySource _entropy;
    private readonly string? _serverName;
    private readonly ITlsSessionCache? _cache;
    private TranscriptStore? _transcript;
    private TlsKeySchedule? _schedule;
    private bool _disposed;

    internal TlsEngine(
        TlsRole role,
        int maxHandshakeMessage = HandshakeFraming.DefaultMaxMessageBytes,
        int maxBufferedBytes = DefaultMaxBufferedBytes,
        IEntropySource? entropy = null,
        string? serverName = null,
        ITlsSessionCache? cache = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBufferedBytes);
        _role = role;
        _maxBufferedBytes = maxBufferedBytes;
        _maxHandshakeMessage = maxHandshakeMessage;
        _entropy = entropy ?? new SystemEntropy();
        _serverName = serverName;
        _cache = cache;
        if (role == TlsRole.Client)
        {
            _transcript = new TranscriptStore(System.Security.Cryptography.HashAlgorithmName.SHA256);
            _schedule = new TlsKeySchedule(System.Security.Cryptography.HashAlgorithmName.SHA256);
            State = TlsEngineState.Start;
        }
        else
        {
            State = TlsEngineState.WaitClientHello;
        }
    }

    internal long UnixTimeSeconds { get; set; }

    internal TlsEngineState State { get; private set; }

    internal void Advance(ReadOnlySpan<byte> input, out int consumed, TlsOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Clear();
        consumed = 0;
        if (!PrepareAdvance(output))
        {
            return;
        }

        int offset = 0;
        bool needMore = false;
        while (State != TlsEngineState.Closed)
        {
            if (!TakeRecord(input, ref offset, output, ref needMore))
            {
                break;
            }
        }

        CompleteAdvance(needMore, output);
        consumed = offset;
    }

    private bool PrepareAdvance(TlsOutput output)
    {
        if (State == TlsEngineState.Closed)
        {
            return false;
        }

        if (_paused)
        {
            return false;
        }

        if (_role == TlsRole.Client && State == TlsEngineState.Start)
        {
            WriteClientHello(output);
            if (State == TlsEngineState.Closed)
            {
                return false;
            }

            State = TlsEngineState.WaitServerHelloOrHrr;
        }

        return true;
    }

    private void CompleteAdvance(bool needMore, TlsOutput output)
    {
        if (needMore && State != TlsEngineState.Closed && !_paused)
        {
            output.AddEvent(TlsEventKind.NeedMoreData);
        }

        // Handshake scratch goes away once the handshake is idle. An empty record stash is
        // returned too; the next partial record rents one again.
        ReleaseHandshakeBuffers();
    }

    private bool TakeRecord(ReadOnlySpan<byte> input, ref int offset, TlsOutput output, ref bool needMore)
    {
        if (!TryFillRecord(input, ref offset, out int recordLength, out bool incomplete, out byte alert))
        {
            Fail(output, alert);
            return false;
        }

        if (incomplete)
        {
            needMore = _stashLength > 0 || offset < input.Length;
            return false;
        }

        if (recordLength == 0)
        {
            Consume(recordLength);
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return false;
        }

        return DispatchRecord(_stash[0], recordLength, output);
    }

    private bool DispatchRecord(byte contentType, int recordLength, TlsOutput output)
    {
        if (contentType == 20)
        {
            return TakeChangeCipherSpec(recordLength, output);
        }

        bool tls12Ciphertext = _read is { IsTls12: true } && contentType is 21 or 22 or 23;
        if (contentType == 21 && !tls12Ciphertext)
        {
            return TakeCleartextAlert(recordLength, output);
        }

        if (contentType == 22 && !tls12Ciphertext)
        {
            return TakeCleartextHandshake(recordLength, output);
        }

        if (contentType == 23 || tls12Ciphertext)
        {
            return TakeCiphertext(recordLength, output);
        }

        Consume(recordLength);
        Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
        return false;
    }

    private bool TakeChangeCipherSpec(int recordLength, TlsOutput output)
    {
        if (TryConsumeTls12ChangeCipherSpec(recordLength, output))
        {
            return State != TlsEngineState.Closed;
        }

        bool beforeHello = _role == TlsRole.Server && _firstHello is null;
        bool accepted = !beforeHello &&
            _pendingHandshake == 0 &&
            State != TlsEngineState.Connected &&
            TlsPlaintextRecord.TryAcceptChangeCipherSpec(_stash.AsSpan(0, TlsRecordProtector.HeaderLength + recordLength), ref _acceptedChangeCipherSpec);
        Consume(recordLength);
        if (!accepted)
        {
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return false;
        }

        return true;
    }

    private bool TakeCleartextAlert(int recordLength, TlsOutput output)
    {
        if (_read != null)
        {
            Consume(recordLength);
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return false;
        }

        byte description = recordLength == 2 ? _stash[6] : (byte)0;
        Consume(recordLength);
        if (recordLength != 2)
        {
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return false;
        }

        output.AddEvent(TlsEventKind.PeerAlert, description);
        State = TlsEngineState.Closed;
        return false;
    }

    private bool TakeCleartextHandshake(int recordLength, TlsOutput output)
    {
        if (_read != null)
        {
            Consume(recordLength);
            byte description = _negotiatedVersion == 0x0303 && State == TlsEngineState.Connected
                ? AlertNoRenegotiation
                : (byte)TlsRecordAlert.UnexpectedMessage;
            Fail(output, description);
            return false;
        }

        bool ok = AppendHandshake(_stash.AsSpan(TlsRecordProtector.HeaderLength, recordLength), output) && DrainHandshake(output);
        Consume(recordLength);
        if (!ok || _paused || State == TlsEngineState.Closed)
        {
            return false;
        }

        return true;
    }

    private bool TakeCiphertext(int recordLength, TlsOutput output)
    {
        if (_read == null)
        {
            return TakeUnreadApplicationData(recordLength, output);
        }

        int recordBytes = TlsRecordProtector.HeaderLength + recordLength;
        byte[]? saved = null;
        if (_earlyRead is not null)
        {
            saved = ArrayPool<byte>.Shared.Rent(recordBytes);
            _stash.AsSpan(0, recordBytes).CopyTo(saved);
        }

        RecordResult result = _read.TryUnprotect(_stash.AsSpan(0, recordBytes));
        if (!result.Success && saved is not null)
        {
            saved.AsSpan(0, recordBytes).CopyTo(_stash);
            result = _earlyRead!.TryUnprotect(_stash.AsSpan(0, recordBytes));
        }

        if (saved is not null)
        {
            ArrayPool<byte>.Shared.Return(saved);
        }

        if (!result.Success)
        {
            return TakeUnprotectFailure(recordLength, result, output);
        }

        return TakeProtectedPlaintext(recordLength, result, output);
    }

    private bool TakeUnreadApplicationData(int recordLength, TlsOutput output)
    {
        if (_ignoreEarlyData &&
            State != TlsEngineState.Connected &&
            _earlyDataSkipped + recordLength <= MaxIgnoredEarlyData)
        {
            _earlyDataSkipped += recordLength;
            Consume(recordLength);
            return true;
        }

        Consume(recordLength);
        if (State != TlsEngineState.Connected)
        {
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
        }

        return true;
    }

    private bool TakeUnprotectFailure(int recordLength, RecordResult result, TlsOutput output)
    {
        if (result.Alert == TlsRecordAlert.BadRecordMac &&
            _ignoreEarlyData &&
            State != TlsEngineState.Connected &&
            _earlyDataSkipped + recordLength <= MaxIgnoredEarlyData)
        {
            _earlyDataSkipped += recordLength;
            _emptyRecords = 0;
            Consume(recordLength);
            return true;
        }

        Consume(recordLength);
        Fail(output, (byte)result.Alert);
        return false;
    }

    private bool TakeProtectedPlaintext(int recordLength, RecordResult result, TlsOutput output)
    {
        _ignoreEarlyData = false;
        if (result.ContentLength == 0 && result.ContentType is 20 or 21 or 22)
        {
            Consume(recordLength);
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return false;
        }

        if (result.ContentType == 23 && result.ContentLength == 0)
        {
            return TakeEmptyApplicationRecord(recordLength, output);
        }

        _emptyRecords = 0;
        if (result.ContentType == 21)
        {
            return TakeProtectedAlert(recordLength, result, output);
        }

        if (result.ContentType == 22)
        {
            return TakeProtectedHandshake(recordLength, result, output);
        }

        if (result.ContentType == 23 && _acceptEarly && State != TlsEngineState.Connected)
        {
            return TakeEarlyApplicationData(recordLength, result, output);
        }

        if (result.ContentType != 23 || State != TlsEngineState.Connected)
        {
            Consume(recordLength);
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return false;
        }

        AppendPlaintext(_stash.AsSpan(result.ContentOffset, result.ContentLength));
        _keepRecordBuffer = true;
        Consume(recordLength);
        if (result.ContentLength > 0)
        {
            return false;
        }

        return true;
    }

    private bool TakeEmptyApplicationRecord(int recordLength, TlsOutput output)
    {
        if (State != TlsEngineState.Connected)
        {
            Consume(recordLength);
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return false;
        }

        _emptyRecords++;
        Consume(recordLength);
        if (_emptyRecords > MaxEmptyRecords)
        {
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return false;
        }

        return true;
    }

    private bool TakeProtectedAlert(int recordLength, RecordResult result, TlsOutput output)
    {
        if (result.ContentLength != 2)
        {
            Consume(recordLength);
            Fail(output, (byte)HandshakeAlert.DecodeError);
            return false;
        }

        byte description = _stash[result.ContentOffset + 1];
        Consume(recordLength);
        NoteCloseNotify(description, output);
        return false;
    }

    private bool TakeProtectedHandshake(int recordLength, RecordResult result, TlsOutput output)
    {
        bool ok = AppendHandshake(_stash.AsSpan(result.ContentOffset, result.ContentLength), output) && DrainHandshake(output);
        Consume(recordLength);
        if (!ok || _paused || State == TlsEngineState.Closed)
        {
            return false;
        }

        return true;
    }

    private bool TakeEarlyApplicationData(int recordLength, RecordResult result, TlsOutput output)
    {
        if ((ulong)_earlyReceived + (ulong)result.ContentLength > _acceptedMaxEarlyData)
        {
            Consume(recordLength);
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return false;
        }

        _earlyReceived += result.ContentLength;
        if (result.ContentLength > 0)
        {
            AppendPlaintext(_stash.AsSpan(result.ContentOffset, result.ContentLength));
            _keepRecordBuffer = true;
        }

        Consume(recordLength);
        return true;
    }

    internal void Resume(bool accepted, TlsOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Clear();
        if (!_paused)
        {
            throw new InvalidOperationException("The engine is not waiting for a decision.");
        }

        _paused = false;
        try
        {
            if (!accepted)
            {
                byte alert = State == TlsEngineState.WaitClientHelloDecision ? (byte)40 : (byte)42;
                Fail(output, alert);
                return;
            }

            if (State == TlsEngineState.WaitClientHelloDecision)
            {
                if (_selection is null)
                {
                    Fail(output, 80);
                    return;
                }

                SendServerFlight(output);
                return;
            }

            if (State == TlsEngineState.WaitClientCertificateDecision)
            {
                State = TlsEngineState.WaitClientCertificateVerify;
                DrainHandshake(output);
                return;
            }

            if (_tls12Handshake && State == TlsEngineState.WaitCertificateDecision)
            {
                State = TlsEngineState.WaitTls12ServerKeyExchange;
                DrainHandshake(output);
                return;
            }

            State = TlsEngineState.WaitCertificateVerify;
            DrainHandshake(output);
        }
        finally
        {
            ReleaseHandshakeBuffers();
        }
    }

    private void EnsureStash()
    {
        if (_stash.Length >= InboundBufferPool.BufferLength)
        {
            return;
        }

        _stash = InboundBufferPool.Rent();
        _stashHighWater = 0;
    }

    private void EnsureBuffers()
    {
        if (_buffersReady)
        {
            return;
        }

        // The body and the reassembler are one page. The record stash is rented only when a
        // record needs it, and returned once that record has been consumed.
        _body = ArrayPool<byte>.Shared.Rent(4096);
        _bodyUsed = 0;
        _handshake = new HandshakeReassembler(_maxHandshakeMessage);
        _buffersReady = true;
    }

    private void EnsureBody(int length)
    {
        if (length <= _body.Length)
        {
            return;
        }

        int size = _body.Length == 0 ? 4096 : _body.Length;
        while (size < length)
        {
            size *= 2;
        }

        if (size > _maxHandshakeMessage)
        {
            size = _maxHandshakeMessage;
        }

        byte[] next = ArrayPool<byte>.Shared.Rent(size);
        if (_body.Length > 0)
        {
            CryptographicOperations.ZeroMemory(_body.AsSpan(0, _bodyUsed));
            ArrayPool<byte>.Shared.Return(_body);
        }

        _body = next;
        _bodyUsed = 0;
    }

    internal void ReleaseIdleBuffers()
    {
        if (State == TlsEngineState.Connected && !DatagramTransport)
        {
            ReleaseHandshakeState();
        }

        ReleaseHandshakeBuffers();
    }

    // After the handshake only the application secrets, the exporter, the resumption master and the record
    // protectors are needed. The key shares, the handshake traffic secrets, the key schedule and the
    // transcript hash (a native handle plus its buffered bytes) are dead weight for every idle connection.
    // A datagram transport keeps them because QUIC copies the handshake secrets out later.
    private void ReleaseHandshakeState()
    {
        ReleaseFlightWriters();
        _share?.Dispose();
        _share = null;
        _extraShare?.Dispose();
        _extraShare = null;
        _clientHandshakeSecret?.Dispose();
        _clientHandshakeSecret = null;
        _serverHandshakeSecret?.Dispose();
        _serverHandshakeSecret = null;
        _schedule?.Dispose();
        _schedule = null;
        _transcript?.Dispose();
        _transcript = null;
        _profileRetry = null;
        // The ClientHello bytes are only needed while the handshake is built. Tickets and the
        // stream's target host keep the server name, not the raw hello.
        _firstHello = null;
        if (_clientHelloInfo is not null)
        {
            _clientHelloInfo = new TlsClientHelloInfo(_clientHelloInfo.ServerName, []);
        }

        ReleaseTls12Material();
    }

    private void ReleaseFlightWriters()
    {
        _flightWriter?.Release();
        _flightWriter = null;
        _joinWriter?.Release();
        _joinWriter = null;
    }

    private void ReleaseHandshakeBuffers()
    {
        bool scratchBusy = _pendingHandshake != 0 || (_buffersReady && _handshake.Pending != 0);
        if (scratchBusy || _stashLength != 0)
        {
            return;
        }

        if (!_buffersReady && _stash.Length == 0)
        {
            return;
        }

        // Early data still needs the scratch until the handshake finishes.
        if (_keepRecordBuffer && State != TlsEngineState.Connected)
        {
            return;
        }

        if (_keepRecordBuffer)
        {
            ReleaseScratch();
            if (State == TlsEngineState.Connected)
            {
                _transcript?.DropRawBytes();
            }

            // Plaintext was copied out. Keeping the ciphertext slab would pin one full record
            // buffer on every connection that has passed application data.
            ReturnStash();
            _keepRecordBuffer = false;
            return;
        }

        ReturnStash();
        ReleaseScratch();
        if (State == TlsEngineState.Connected)
        {
            _transcript?.DropRawBytes();
        }
    }

    private void ReleaseScratch()
    {
        if (_body.Length > 0)
        {
            CryptographicOperations.ZeroMemory(_body.AsSpan(0, _bodyUsed));
            ArrayPool<byte>.Shared.Return(_body);
            _body = [];
            _bodyUsed = 0;
        }

        _handshake?.Return();
        _handshake = null!;
        _buffersReady = false;
    }

    private void ReturnStash()
    {
        if (_stash.Length == 0)
        {
            _stashLength = 0;
            _stashHighWater = 0;
            return;
        }

        CryptographicOperations.ZeroMemory(_stash.AsSpan(0, _stashHighWater));
        if (_stash.Length == InboundBufferPool.BufferLength)
        {
            InboundBufferPool.Return(_stash);
        }

        _stash = [];
        _stashLength = 0;
        _stashHighWater = 0;
    }

    private void ReturnHandshakeBuffers()
    {
        ReturnStash();
        ReleaseScratch();
    }

    private bool TryFillRecord(ReadOnlySpan<byte> input, ref int offset, out int recordLength, out bool incomplete, out byte alert)
    {
        recordLength = 0;
        incomplete = false;
        alert = 0;
        if (!Pull(input, ref offset, TlsRecordProtector.HeaderLength))
        {
            incomplete = true;
            return true;
        }

        int maxLength = _read is null ? TlsRecordProtector.MaxPlaintext : TlsRecordProtector.MaxCiphertext;
        if (!TlsPlaintextRecord.TryReadHeader(_stash, out _, out _, out recordLength, out TlsRecordAlert headerAlert, maxLength))
        {
            alert = (byte)headerAlert;
            return false;
        }

        int total = TlsRecordProtector.HeaderLength + recordLength;
        if (total > _maxBufferedBytes)
        {
            alert = (byte)TlsRecordAlert.RecordOverflow;
            return false;
        }

        if (!Pull(input, ref offset, total))
        {
            incomplete = true;
            return true;
        }

        return true;
    }

    private bool Pull(ReadOnlySpan<byte> input, ref int offset, int total)
    {
        if (_stash.Length < total)
        {
            // An idle connection has no record bytes yet. Rent when the peer sends some.
            if (_stash.Length == 0 && input.Length == offset && _stashLength == 0)
            {
                return false;
            }

            EnsureStash();
        }

        if (total > _stash.Length)
        {
            return false;
        }

        int need = total - _stashLength;
        if (need <= 0)
        {
            return true;
        }

        int available = input.Length - offset;
        int take = need < available ? need : available;
        if (take > 0)
        {
            input.Slice(offset, take).CopyTo(_stash.AsSpan(_stashLength));
            _stashLength += take;
            if (_stashLength > _stashHighWater)
            {
                _stashHighWater = _stashLength;
            }

            offset += take;
        }

        return _stashLength >= total;
    }

    private bool AppendHandshake(ReadOnlySpan<byte> payload, TlsOutput output)
    {
        EnsureBuffers();
        if (_pendingHandshake + payload.Length > _maxBufferedBytes)
        {
            Fail(output, (byte)TlsRecordAlert.RecordOverflow);
            return false;
        }

        if (!_handshake.TryAppend(payload, out HandshakeAlert alert))
        {
            Fail(output, (byte)alert);
            return false;
        }

        _pendingHandshake += payload.Length;
        return true;
    }

    private bool DrainHandshake(TlsOutput output)
    {
        EnsureBuffers();
        while (State != TlsEngineState.Closed && !_paused)
        {
            int declared = _handshake.DeclaredBodyLength();
            if (declared > _body.Length && declared <= _maxHandshakeMessage)
            {
                EnsureBody(declared);
            }

            if (!_handshake.TryTake(_body, out HandshakeType type, out int bodyLength, out bool needMore, out HandshakeAlert alert))
            {
                Fail(output, (byte)alert);
                return false;
            }

            if (needMore)
            {
                return true;
            }

            if (bodyLength > _bodyUsed)
            {
                _bodyUsed = bodyLength;
            }

            _pendingHandshake -= HandshakeFraming.HeaderLength + bodyLength;
            ClampPendingHandshake();
            HandshakeDrain step = DispatchHandshake(type, bodyLength, output);
            if (step == HandshakeDrain.ReturnFalse)
            {
                return false;
            }

            if (step == HandshakeDrain.ReturnTrue)
            {
                return true;
            }
        }

        return State != TlsEngineState.Closed;
    }

    private void ClampPendingHandshake()
    {
        if (_pendingHandshake < 0)
        {
            _pendingHandshake = 0;
        }
    }

    private enum HandshakeDrain
    {
        Continue,
        ReturnFalse,
        ReturnTrue,
    }

    private HandshakeDrain DispatchHandshake(HandshakeType type, int bodyLength, TlsOutput output)
    {
        if (State == TlsEngineState.Connected && _negotiatedVersion == 0x0303 && type is HandshakeType.HelloRequest or HandshakeType.ClientHello)
        {
            Fail(output, AlertNoRenegotiation);
            return HandshakeDrain.ReturnFalse;
        }

        if (!Accepts(type))
        {
            Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
            return HandshakeDrain.ReturnFalse;
        }

        Enter(type, bodyLength, output);
        if (_endOfRecord)
        {
            _endOfRecord = false;
            if (State != TlsEngineState.Closed && _handshake.Pending > 0)
            {
                Fail(output, (byte)TlsRecordAlert.UnexpectedMessage);
                return HandshakeDrain.ReturnFalse;
            }
        }

        if (State == TlsEngineState.Closed || _paused)
        {
            return State != TlsEngineState.Closed ? HandshakeDrain.ReturnTrue : HandshakeDrain.ReturnFalse;
        }

        return HandshakeDrain.Continue;
    }

    private bool Accepts(HandshakeType type)
    {
        if (_role == TlsRole.Client)
        {
            return State switch
            {
                TlsEngineState.WaitServerHelloOrHrr => type == HandshakeType.ServerHello,
                TlsEngineState.WaitEncryptedExtensions => type == HandshakeType.EncryptedExtensions,
                // A CompressedCertificate is admitted in both certificate states and decided in the handler, which
                // knows whether this client offered compress_certificate and with which algorithms. That keeps the
                // "not offered" answer (unexpected_message) and the "unlisted algorithm" answer (illegal_parameter)
                // distinguishable instead of both collapsing into the state check.
                TlsEngineState.WaitCertificateRequestOrCertificate => type is HandshakeType.CertificateRequest or HandshakeType.Certificate or HandshakeType.CompressedCertificate,
                TlsEngineState.WaitCertificate => type is HandshakeType.Certificate or HandshakeType.CompressedCertificate,
                TlsEngineState.WaitCertificateVerify => type == HandshakeType.CertificateVerify,
                TlsEngineState.WaitFinished => type == HandshakeType.Finished,
                TlsEngineState.WaitTls12Certificate => type == HandshakeType.Certificate,
                TlsEngineState.WaitTls12ServerKeyExchange => type is HandshakeType.CertificateStatus or HandshakeType.ServerKeyExchange,
                TlsEngineState.WaitTls12ServerHelloDone => type is HandshakeType.CertificateRequest or HandshakeType.ServerHelloDone,
                TlsEngineState.WaitTls12ServerChangeCipherSpec => type == HandshakeType.NewSessionTicket,
                TlsEngineState.WaitTls12ServerFinished => type == HandshakeType.Finished,
                TlsEngineState.Connected => _negotiatedVersion != 0x0303 && type is HandshakeType.NewSessionTicket or HandshakeType.KeyUpdate,
                _ => false,
            };
        }

        return State switch
        {
            TlsEngineState.WaitClientHello => type == HandshakeType.ClientHello,
            TlsEngineState.WaitClientCertificate => type == HandshakeType.Certificate,
            TlsEngineState.WaitClientCertificateVerify => type == HandshakeType.CertificateVerify,
            TlsEngineState.WaitFinished => type == HandshakeType.Finished || (_acceptEarly && type == HandshakeType.EndOfEarlyData),
            TlsEngineState.WaitTls12ClientKeyExchange => type == HandshakeType.ClientKeyExchange,
            TlsEngineState.WaitTls12ClientFinished => type == HandshakeType.Finished,
            TlsEngineState.Connected => _negotiatedVersion != 0x0303 && type == HandshakeType.KeyUpdate,
            _ => false,
        };
    }

    private void Enter(HandshakeType type, int bodyLength, TlsOutput output)
    {
        if (_role == TlsRole.Client)
        {
            HandleClient(type, bodyLength, output);
            return;
        }

        HandleServer(type, bodyLength, output);
    }

    internal void AdvanceDatagram(ReadOnlySpan<byte> handshake, TlsOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Clear();
        if (State == TlsEngineState.Closed || _paused)
        {
            return;
        }

        if (_role == TlsRole.Client && State == TlsEngineState.Start)
        {
            WriteClientHello(output);
            if (State == TlsEngineState.Closed)
            {
                return;
            }

            State = TlsEngineState.WaitServerHelloOrHrr;
        }

        if (handshake.IsEmpty || !AppendHandshake(handshake, output))
        {
            return;
        }

        DrainHandshake(output);
    }

    private void NoteCloseNotify(byte description, TlsOutput output)
    {
        output.AddEvent(TlsEventKind.PeerAlert, description);
        _paused = false;
        if (description == 0 && State == TlsEngineState.Connected)
        {
            // The peer will not send more. This side can still write the reply.
            _peerReadClosed = true;
        }

        State = TlsEngineState.Closed;
    }

    private void Fail(TlsOutput output, byte description)
    {
        State = TlsEngineState.Closed;
        _paused = false;
        LastLocalAlert = description;
        if (DatagramTransport)
        {
            return;
        }

        if (_alertsEncrypted && _write != null)
        {
            if (DeferSealedAlerts)
            {
                HasDeferredAlert = true;
                return;
            }

            Span<byte> plain = stackalloc byte[2];
            plain[0] = 2;
            plain[1] = description;
            Span<byte> encrypted = stackalloc byte[32];
            int written = _write.Protect(21, plain, encrypted);
            output.AddBytes(encrypted[..written]);
            return;
        }

        Span<byte> alert = stackalloc byte[7];
        alert[0] = 21;
        alert[1] = 3;
        alert[2] = 3;
        alert[3] = 0;
        alert[4] = 2;
        alert[5] = 2;
        alert[6] = description;
        output.AddBytes(alert);
    }

    private void Consume(int recordLength)
    {
        int total = TlsRecordProtector.HeaderLength + recordLength;
        int tail = _stashLength - total;
        if (tail > 0)
        {
            Buffer.BlockCopy(_stash, total, _stash, 0, tail);
            _stashLength = tail;
            return;
        }

        _stashLength = 0;
        ReleaseHandshakeBuffers();
    }
}
