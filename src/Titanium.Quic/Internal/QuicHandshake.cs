using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Titanium.Tls;

namespace Titanium.Quic;

internal sealed partial class QuicConnectionCore : IDisposable
{
    private readonly byte[] _secretScratch = new byte[32];

    private readonly QuicLossRecovery _loss;

    internal QuicConnectionCore()
        : this(new QuicNewReno())
    {
    }

    internal QuicConnectionCore(ICongestionController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        _loss = new QuicLossRecovery(controller);
    }

    private DateTimeOffset _now;

    private TlsEngine? _engine;

    private X509Certificate2? _certificate;

    private QuicPacketProtector? _initialSend;

    private QuicPacketProtector? _initialRecv;

    private QuicPacketProtector? _handshakeSend;

    private QuicPacketProtector? _handshakeRecv;

    private QuicPacketProtector? _applicationSend;

    private QuicPacketProtector? _applicationRecv;

    private QuicKeyUpdate? _keys;

    private bool _aeadLimitClosed;

    private ulong? _testConfidentialityLimit;

    private ulong? _testIntegrityLimit;

    private readonly QuicIdentity _ids = new();

    private readonly QuicFlow _flow = new();

    // One scratch for the ACK ranges of every frame in a payload. A fresh array per datagram put
    // 1 KiB on the heap for each packet a bulk transfer received.
    private readonly QuicAckRange[] _frameRanges = new QuicAckRange[QuicFrameReader.MaxAckRanges];

    private readonly QuicAckRange[] _ackRanges = new QuicAckRange[QuicFrameReader.MaxAckRanges];

    private readonly QuicPathMtu _mtu = new();

    private ulong? _probeNumber;

    private readonly List<(PathInfo Path, byte[] Data)> _challenges = [];

    private byte[] _localId = [];

    private byte[] _remoteId = [];

    private byte[] _originalDestinationId = [];

    private byte[] _initialToken = [];

    private byte[]? _initialFlight;

    private byte[]? _expectedRetryToken;

    private byte[]? _peerSourceId;

    private bool _retryArmed;

    private bool _retryAccepted;

    private byte[] _retryToken = [];

    private PathInfo _path;

    private bool _hasPath;

    private bool _client;

    private bool _limitAmplification = true;

    private bool _parametersChecked;

    private bool _disposed;

    private int _recvInitial;

    private int _recvHandshake;

    private int _sentInitial;

    private int _sentHandshake;

    private ulong _pnInitial;

    private ulong _pnHandshake;

    private ulong _pnApplication;

    private ulong _pnZeroRtt;

    private bool _zeroRtt;

    private bool _zeroRttSent;

    private bool _earlyFallbackDone;

    private int _zeroRttBytes;

    private int _appCryptoReceived;

    private int _appCryptoSent;

    private ITlsSessionCache? _sessionCache;

    private ITicketProtector? _tickets;

    private EarlyDataAntiReplay? _earlyReplay;

    private byte[]? _earlyPayload;

    private QuicPacketProtector? _zeroSend;

    private QuicPacketProtector? _zeroRecv;

    private QuicPacketReplayWindow _replayZeroRtt;

    private QuicAckTracker _acksZeroRtt = new();

    private QuicPacketReplayWindow _replayInitial;

    private QuicPacketReplayWindow _replayHandshake;

    private QuicPacketReplayWindow _replayApplication;

    private QuicAckTracker _acksInitial = new();

    private QuicAckTracker _acksHandshake = new();

    private QuicAckTracker _acksApplication = new();

    // The shipping policy: in-order 1-RTT packets are acknowledged every AckEveryPackets-th ack-eliciting packet, which is two (RFC 9000
    // section 13.2.2 and RFC 9002 section 6.2) and what a Chrome client puts on the wire.
    private const int AckEveryPackets = 2;

    // The experiment, reachable only through AcknowledgeEveryFourthInOrderPacket, which is off by default: every fourth packet. RFC 9002
    // section 6.2 allows a receiver to wait for more than two, but the packet spacing is visible to a peer that fingerprints the transport.
    // After a gap, or a packet that arrived late, the threshold drops back to AckEveryPackets (two) until AckRunToRestore in-order
    // packets have passed: a sender that has just lost packets can be down to the two-packet minimum window, and a window of two or
    // three packets would otherwise stall for the whole MaxAckDelay each round.
    private const int AckEveryPacketsExperiment = 4;

    private const int AckRunToRestore = 64;

    /// <summary>
    /// Whether the 1-RTT acknowledgement threshold is the experiment: in-order ack-eliciting packets are acknowledged every fourth instead
    /// of every second. Off by default, and with it off the behaviour is exactly the two-packet policy. Measured, fingerprint-visible,
    /// not on by default: it is not the shipping policy. The only way to turn it on is <see cref="ConfigureAcknowledgementExperiment"/>,
    /// which refuses it for a connection that has a fingerprint profile.
    /// </summary>
    internal bool AcknowledgeEveryFourthInOrderPacket { get; private set; }

    /// <summary>
    /// Applies the connection options' acknowledgement experiment. A connection with a fingerprint profile keeps the Chrome-compatible
    /// two-packet policy whatever was asked for: the combination cannot be reached, because this is the only writer of the switch.
    /// </summary>
    /// <param name="requested">The experiment switch on the connection options.</param>
    /// <param name="fingerprintProfileConfigured">Whether the connection options carry a fingerprint profile.</param>
    internal void ConfigureAcknowledgementExperiment(bool requested, bool fingerprintProfileConfigured) =>
        AcknowledgeEveryFourthInOrderPacket = requested && !fingerprintProfileConfigured;

    // Application-space acknowledgements are held back: the first packets wait for the threshold above, for
    // the next 1-RTT packet this endpoint sends, or for the delay below, whichever comes first.
    private int _applicationUnacked;

    // In-order ack-eliciting 1-RTT packets since the last gap. A new connection starts at the restore count, so it starts at the full threshold.
    private int _applicationInOrderRun = AckRunToRestore;

    // Set by a receive loop that hands the core several datagrams before it sends: the packets then wait for the end of the
    // batch instead of staging an acknowledgement of their own, so the batch is acknowledged once.
    private bool _holdAcknowledgement;

    private DateTimeOffset? _applicationAckDeadline;

    private DateTimeOffset _applicationLargestAt;

    internal DateTimeOffset? AckDeadline => _applicationAckDeadline;

    internal bool IsClosed { get; private set; }

    internal bool ClosedByStatelessReset { get; private set; }

    internal ulong CloseError { get; private set; }

    internal bool PeerClosed { get; private set; }

    internal bool ApplicationClose { get; private set; }

    internal ulong TriggeringFrame { get; private set; }

    internal string? CloseReason { get; private set; }

    internal byte[]? ReceivedInitialToken { get; private set; }

    internal byte[]? IssuedNewToken { get; private set; }

    internal int PeerConnectionIds => _ids.PeerActive;

    internal bool HandshakeComplete => _engine?.State == TlsEngineState.Connected;

    internal byte? ReceivedStreamByte { get; private set; }

    internal bool CorruptNextHandshakePayload { get; set; }

    internal void UseEarlyData(ITlsSessionCache cache, ITicketProtector tickets, EarlyDataAntiReplay replay, ReadOnlySpan<byte> payload, bool fingerprintProfile)
    {
        if (fingerprintProfile)
        {
            DisableEarlyData();
            return;
        }

        _zeroRtt = true;
        _sessionCache = cache;
        _tickets = tickets;
        _earlyReplay = replay;
        _earlyPayload = payload.Length == 0 ? null : payload.ToArray();
        if (_engine is null)
        {
            return;
        }

        _engine.EnableEarlyData = true;
        _engine.EarlyDataReplay = replay;
        _engine.EarlyApplicationData = _earlyPayload;
    }

    internal void DisableEarlyData()
    {
        _zeroRtt = false;
        _earlyPayload = null;
        if (_engine is null)
        {
            return;
        }

        _engine.EnableEarlyData = false;
        _engine.EarlyDataReplay = null;
        _engine.EarlyApplicationData = null;
    }

    internal bool EarlyDataAccepted => _engine?.EarlyDataAccepted == true;

    internal bool OfferedEarlyData => _engine?.OfferedEarlyData == true;

    internal bool EarlyDataLacksForwardSecrecy => _engine?.EarlyDataLacksForwardSecrecy == true;

    internal void StartClient(in PathInfo path, ReadOnlySpan<byte> localId, ReadOnlySpan<byte> remoteId, ReadOnlySpan<byte> transportParameters, ReadOnlySpan<byte> token = default, string? serverName = null, string[]? applicationProtocols = null)
    {
        _client = true;
        _limitAmplification = false;
        _localId = localId.ToArray();
        _remoteId = remoteId.ToArray();
        _originalDestinationId = remoteId.ToArray();
        _initialToken = token.ToArray();
        _ids.AddIssued(localId);
        _path = path;
        _hasPath = true;
        AddReceived(path, 0);
        InstallInitial(remoteId, clientSend: true);
        RememberLocalLimits(transportParameters, fromServer: false);
        _engine = new TlsEngine(TlsRole.Client, serverName: string.IsNullOrEmpty(serverName) ? "localhost" : serverName, cache: _zeroRtt ? _sessionCache : null)
        {
            DatagramTransport = true,
            LocalTransportParameters = transportParameters.ToArray(),
            ApplicationProtocols = applicationProtocols,
            EnableEarlyData = _zeroRtt,
            EarlyDataReplay = _zeroRtt ? _earlyReplay : null,
            EarlyApplicationData = _zeroRtt ? _earlyPayload : null,
        };
        var output = new TlsOutput();
        _engine.AdvanceDatagram([], output);
        if (_engine.State == TlsEngineState.Closed)
        {
            MarkClosed(CryptoError(_engine.LastLocalAlert), send: false);
            return;
        }

        Emit(output);
    }

    internal void StartServer(ReadOnlySpan<byte> localId, X509Certificate2? certificate, ReadOnlySpan<byte> transportParameters)
    {
        _localId = localId.ToArray();
        _originalDestinationId = localId.ToArray();
        _ids.AddIssued(localId);
        _certificate = certificate;
        InstallInitial(localId, clientSend: false);
        RememberLocalLimits(transportParameters, fromServer: true);
        _engine = new TlsEngine(TlsRole.Server)
        {
            DatagramTransport = true,
            LocalTransportParameters = transportParameters.ToArray(),
            EnableEarlyData = _zeroRtt,
            EarlyDataReplay = _zeroRtt ? _earlyReplay : null,
        };
    }

    internal void SendStreamByte(byte value)
    {
        if (!HandshakeComplete || IsClosed || !_hasPath || _applicationSend is null)
        {
            return;
        }

        SendStream(0, [value]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int SendStream(ulong streamId, ReadOnlySpan<byte> data)
    {
        if (!HandshakeComplete || IsClosed || !_hasPath || _applicationSend is null)
        {
            return 0;
        }

        int queued = _flow.Queue(streamId, data, out _);
        StageReady();
        return queued;
    }

    internal bool TryAllocateLocal(bool unidirectional, out ulong id) => _flow.TryAllocateLocal(unidirectional, out id);

    internal bool TryAllocateRemote(bool unidirectional, out ulong id) => _flow.TryAllocateRemote(unidirectional, out id);

    internal int CopyDelivered(ulong streamId, long offset, Span<byte> destination) => _flow.CopyDelivered(streamId, offset, destination);

    internal bool TryDequeuePeerOpened(out ulong streamId) => _flow.TryDequeuePeerOpened(out streamId);

    internal bool IsStreamReadClosed(ulong streamId, long offset) => _flow.IsStreamReadClosed(streamId, offset);

    internal void FastForwardReceiveForTest(ulong streamId, long offset, ulong ahead) => _flow.FastForwardReceiveForTest(streamId, offset, ahead);

    internal void FastForwardSendForTest(ulong streamId, long offset, ulong ahead) => _flow.FastForwardSendForTest(streamId, offset, ahead);

    internal int MaxStreamsBidiFramesSent { get; private set; }

    internal int MaxStreamsUniFramesSent { get; private set; }

    internal ulong LastMaxStreamsBidiSent { get; private set; }

    internal ulong LastMaxStreamsUniSent { get; private set; }

    internal ulong PeerBidirectionalStreamLimit => _flow.PeerMaxBidirectional;

    internal ulong PeerUnidirectionalStreamLimit => _flow.PeerMaxUnidirectional;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void FinishStream(ulong streamId)
    {
        if (!HandshakeComplete || IsClosed || !_hasPath || _applicationSend is null || !_flow.TryFinishOffset(streamId, out ulong offset))
        {
            return;
        }

        Span<byte> frame = stackalloc byte[48];
        var stream = new QuicFrame
        {
            Kind = QuicFrameKind.Stream,
            StreamId = streamId,
            Offset = offset,
            HasLength = true,
            Fin = true,
        };
        int count = QuicFrameWriter.Write(in stream, default, frame);
        if (count == 0)
        {
            return;
        }

        bool include = _flow.PreviewSendCloseCredit(streamId, out ulong limit);
        if (include)
        {
            var maxStreams = new QuicFrame { Kind = QuicFrameKind.MaxStreams, Limit = limit };
            int extra = QuicFrameWriter.Write(in maxStreams, default, frame[count..]);
            if (extra == 0)
            {
                include = false;
            }
            else
            {
                count += extra;
            }
        }

        if (SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0) == 0)
        {
            return;
        }

        _flow.NoteLocalSendClosed(streamId);
        if (include)
        {
            CommitMaxStreams(unidirectional: false, limit);
        }
        else
        {
            EmitPendingMaxStreams();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void GrantStreamCredit(ulong streamId, ulong streamLimit, ulong connectionLimit)
    {
        if (_applicationSend is null)
        {
            return;
        }

        _flow.Grant(streamId, streamLimit, connectionLimit);

        Span<byte> frame = stackalloc byte[32];
        var maxData = new QuicFrame { Kind = QuicFrameKind.MaxData, Limit = connectionLimit };
        int count = QuicFrameWriter.Write(in maxData, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0);
        }

        var maxStream = new QuicFrame { Kind = QuicFrameKind.MaxStreamData, StreamId = streamId, Limit = streamLimit };
        count = QuicFrameWriter.Write(in maxStream, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0);
        }

        // Stream-count credit uses the same staging as the byte windows. A retirement raises the
        // cumulative limit; this sends that MAX_STREAMS when a byte-window grant is the next flight.
        EmitPendingMaxStreams();
    }

    private void EmitPendingMaxStreams()
    {
        if (_applicationSend is null || IsClosed)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[16];
        while (_flow.TryPeekMaxStreams(out bool unidirectional, out ulong limit))
        {
            var maxStreams = new QuicFrame
            {
                Kind = QuicFrameKind.MaxStreams,
                Unidirectional = unidirectional,
                Limit = limit,
            };
            int count = QuicFrameWriter.Write(in maxStreams, default, frame);
            if (count == 0 || SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0) == 0)
            {
                return;
            }

            CommitMaxStreams(unidirectional, limit);
        }
    }

    private void CommitMaxStreams(bool unidirectional, ulong limit)
    {
        _flow.CommitAdvertised(unidirectional, limit);
        if (unidirectional)
        {
            MaxStreamsUniFramesSent++;
            if (limit > LastMaxStreamsUniSent)
            {
                LastMaxStreamsUniSent = limit;
            }
        }
        else
        {
            MaxStreamsBidiFramesSent++;
            if (limit > LastMaxStreamsBidiSent)
            {
                LastMaxStreamsBidiSent = limit;
            }
        }
    }

    internal bool TryExtendReadWindow(ulong streamId, long consumed, out ulong streamLimit, out ulong connectionLimit) =>
        _flow.TryExtendReadWindow(streamId, consumed, out streamLimit, out connectionLimit);

    internal void InjectApplicationPayload(ReadOnlySpan<byte> payload) => TakePayload(QuicPacketKind.OneRtt, payload);

    internal bool StreamSendBlocked => _flow.SendBlocked;

    internal int ReceivedStreamLength => _flow.ReceivedCount;

    internal byte[] ReceivedStream => _flow.Received;

    internal int ResetsDelivered => _flow.ResetsDelivered;

    internal int StopsDelivered => _flow.StopsDelivered;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine?.Dispose();
        _engine = null;
        _initialSend?.Dispose();
        _initialRecv?.Dispose();
        _handshakeSend?.Dispose();
        _handshakeRecv?.Dispose();
        _keys?.Dispose();
        _keys = null;
        _applicationSend?.Dispose();
        _applicationRecv?.Dispose();
        _zeroSend?.Dispose();
        _zeroRecv?.Dispose();
        CryptographicOperations.ZeroMemory(_secretScratch);
        CryptographicOperations.ZeroMemory(_openPlain);
        _flow.Discard();
        ReleaseStaged();
        if (_flight is not null)
        {
            ArrayPool<byte>.Shared.Return(_flight);
            _flight = null;
        }
        for (int i = 0; i < _heldApplication.Count; i++)
        {
            CryptographicOperations.ZeroMemory(_heldApplication[i].Payload);
        }

        _heldApplication.Clear();
    }

    private bool _sawInitialPath;

    private PathInfo _initialPath;

    // The plaintext of the packet being taken. Packets are taken one at a time under the session's gate, nothing keeps a span of it past
    // TakePayload, and it never leaves this core, so it is wiped when the core is disposed and not after every packet.
    private byte[] _openPlain = [];

    private byte[] OpenPlain(int length)
    {
        if (_openPlain.Length < length)
        {
            CryptographicOperations.ZeroMemory(_openPlain);
            _openPlain = new byte[Math.Max(length, 2048)];
        }

        return _openPlain;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AcceptDatagram(ReadOnlySpan<byte> datagram)
    {
        while (_hasPath && !datagram.IsEmpty && !IsClosed && _engine is not null)
        {
            if (_client && datagram[0] == 0xF0)
            {
                AcceptRetry(datagram);
                return;
            }

            if (!TryLocate(datagram, out QuicPacketKind kind, out int packetLength, out int packetNumberOffset, out int sourceOffset, out int sourceLength, out int tokenOffset, out int tokenLength))
            {
                if (_ids.MatchesReset(datagram))
                {
                    DrainReset();
                }

                return;
            }

            // The packet is opened straight from the caller's datagram: only its header is copied, and the plaintext goes to a buffer this core owns.
            byte[] plain = OpenPlain(packetLength);
            bool opened = false;
            int plainLength = 0;
            {
                if (!TryOpen(kind, datagram[..packetLength], packetNumberOffset, plain, out ulong packetNumber, out plainLength))
                {
                    if (_openError != 0)
                    {
                        MarkClosed(_openError, send: true);
                        return;
                    }

                    if (packetLength < datagram.Length)
                    {
                        datagram = datagram[packetLength..];
                        continue;
                    }

                    if (_ids.MatchesReset(datagram))
                    {
                        DrainReset();
                    }

                    return;
                }

                opened = true;
                if (kind == QuicPacketKind.Initial && _peerSourceId is null)
                {
                    _peerSourceId = datagram.Slice(sourceOffset, sourceLength).ToArray();
                    _ids.AddPeer(_peerSourceId);
                }

                if (kind == QuicPacketKind.Initial && _retryArmed && tokenLength == 0)
                {
                    SendRetry();
                    return;
                }

                if (kind == QuicPacketKind.Initial && _expectedRetryToken is not null)
                {
                    ReadOnlySpan<byte> token = datagram.Slice(tokenOffset, tokenLength);
                    if (token.Length != _expectedRetryToken.Length || !CryptographicOperations.FixedTimeEquals(token, _expectedRetryToken))
                    {
                        return;
                    }

                    ReceivedInitialToken = token.ToArray();
                    _expectedRetryToken = null;
                }

                if (kind == QuicPacketKind.Initial && !_sawInitialPath)
                {
                    _initialPath = _path;
                    _sawInitialPath = true;
                }

                if (kind == QuicPacketKind.Handshake || (kind == QuicPacketKind.OneRtt && _sawInitialPath && _path.Equals(_initialPath)))
                {
                    MarkAddressValidated(_path);
                }

                // Acknowledging 1-RTT before the handshake finishes lets the peer drop handshake
                // keys and stop resending the packet that would complete this handshake.
                if (kind == QuicPacketKind.ZeroRtt)
                {
                    TakePayload(kind, plain.AsSpan(0, plainLength));
                    if (!IsClosed)
                    {
                        NotePeerPacket();
                    }

                    if (!opened || packetLength >= datagram.Length)
                    {
                        return;
                    }

                    datagram = datagram[packetLength..];
                    continue;
                }

                bool hold = kind == QuicPacketKind.OneRtt && !HandshakeComplete;
                if (hold && _heldApplication.Count >= HeldApplicationLimit)
                {
                    if (!IsClosed)
                    {
                        NotePeerPacket();
                    }
                }
                else
                {
                    ulong? previousLargest = Acks(kind).Largest;
                    bool inOrder = previousLargest is null ? packetNumber == 0 : packetNumber == previousLargest.Value + 1;
                    bool newLargest = previousLargest is null || packetNumber > previousLargest.Value;
                    Acks(kind).Accept(packetNumber);
                    if (hold)
                    {
                        var saved = new byte[plainLength];
                        plain.AsSpan(0, plainLength).CopyTo(saved);
                        _heldApplication.Add(new HeldApplication(packetNumber, saved));
                    }
                    else
                    {
                        bool eliciting = TakePayload(kind, plain.AsSpan(0, plainLength));
                        if (eliciting && !IsClosed)
                        {
                            AcknowledgeEliciting(kind, inOrder, newLargest);
                        }
                    }

                    if (!IsClosed)
                    {
                        NotePeerPacket();
                    }
                }
            }

            if (!opened || packetLength >= datagram.Length)
            {
                return;
            }

            datagram = datagram[packetLength..];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryLocate(
        ReadOnlySpan<byte> datagram,
        out QuicPacketKind kind,
        out int packetLength,
        out int packetNumberOffset,
        out int sourceOffset,
        out int sourceLength,
        out int tokenOffset,
        out int tokenLength)
    {
        kind = default;
        packetLength = 0;
        packetNumberOffset = 0;
        sourceOffset = 0;
        sourceLength = 0;
        tokenOffset = 0;
        tokenLength = 0;
        if ((datagram[0] & 0x40) == 0)
        {
            return false;
        }

        if ((datagram[0] & 0x80) == 0)
        {
            byte[]? owned = _ids.LongestOwnedPrefix(datagram[1..]);
            if (owned is null)
            {
                return false;
            }

            kind = QuicPacketKind.OneRtt;
            packetNumberOffset = 1 + owned.Length;
            packetLength = datagram.Length;
            return packetLength > packetNumberOffset;
        }

        if (datagram.Length < 7)
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(datagram[1..]) != 1)
        {
            return false;
        }

        int destinationLength = datagram[5];
        if (destinationLength > QuicDatagramReader.MaxConnectionIdLength || datagram.Length < 6 + destinationLength)
        {
            return false;
        }

        if (!_ids.Owns(datagram.Slice(6, destinationLength)))
        {
            return false;
        }

        int sourceIndex = 6 + destinationLength;
        if (datagram.Length <= sourceIndex)
        {
            return false;
        }

        sourceLength = datagram[sourceIndex];
        sourceOffset = sourceIndex + 1;
        if (sourceLength > QuicDatagramReader.MaxConnectionIdLength || datagram.Length < sourceOffset + sourceLength)
        {
            return false;
        }

        int at = sourceOffset + sourceLength;
        kind = (QuicPacketKind)((datagram[0] >> 4) & 0x03);
        if (kind == QuicPacketKind.Initial)
        {
            if (!QuicVarInt.TryDecode(datagram[at..], out ulong encodedToken, out int tokenUsed)
                || encodedToken > (ulong)(datagram.Length - at - tokenUsed))
            {
                return false;
            }

            tokenOffset = at + tokenUsed;
            tokenLength = (int)encodedToken;
            at += tokenUsed + tokenLength;
        }
        else if (kind == QuicPacketKind.ZeroRtt)
        {
            if (!_zeroRtt)
            {
                return false;
            }
        }
        else if (kind != QuicPacketKind.Handshake)
        {
            return false;
        }

        if (!QuicVarInt.TryDecode(datagram[at..], out ulong bodyLength, out int lengthUsed)
            || bodyLength > (ulong)(datagram.Length - at - lengthUsed))
        {
            return false;
        }

        at += lengthUsed;
        packetNumberOffset = at;
        packetLength = at + (int)bodyLength;
        return packetLength <= datagram.Length;
    }

    private ulong _openError;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryOpen(QuicPacketKind kind, ReadOnlySpan<byte> packet, int packetNumberOffset, Span<byte> plaintext, out ulong packetNumber, out int plaintextLength)
    {
        _openError = 0;
        QuicPacketProtector? protector = Protector(kind, send: false);
        byte firstByte = 0;
        if (kind == QuicPacketKind.OneRtt && _keys is { Ready: true })
        {
            if (!_keys.TryReceive(packet, packetNumberOffset, Largest(kind), plaintext, out packetNumber, out plaintextLength, out firstByte, _now, _loss.CurrentProbeTimeout(), out _openError))
            {
                packetNumber = 0;
                plaintextLength = 0;
                return false;
            }

            _applicationSend = _keys.Send;
            _applicationRecv = _keys.Recv;
        }
        else if (protector is null
            || !protector.OpenFrom(packet, packetNumberOffset, Largest(kind), out packetNumber, plaintext, out plaintextLength, out firstByte))
        {
            packetNumber = 0;
            plaintextLength = 0;
            return false;
        }

        if (QuicPacket.ReservedBitsSet(firstByte))
        {
            _openError = QuicFrameReader.ProtocolViolation;
            packetNumber = 0;
            plaintextLength = 0;
            return false;
        }

        // The network may reorder packets, so a number below the largest is only a problem
        // when it has already arrived. A number the window no longer holds is too old to judge.
        return Window(kind).TryAccept(packetNumber);
    }

    private ref QuicAckTracker Acks(QuicPacketKind kind)
    {
        if (kind == QuicPacketKind.ZeroRtt)
        {
            return ref _acksZeroRtt;
        }

        if (kind == QuicPacketKind.Handshake)
        {
            return ref _acksHandshake;
        }

        if (kind == QuicPacketKind.OneRtt)
        {
            return ref _acksApplication;
        }

        return ref _acksInitial;
    }

    private ref QuicPacketReplayWindow Window(QuicPacketKind kind)
    {
        if (kind == QuicPacketKind.ZeroRtt)
        {
            return ref _replayZeroRtt;
        }

        if (kind == QuicPacketKind.Handshake)
        {
            return ref _replayHandshake;
        }

        if (kind == QuicPacketKind.OneRtt)
        {
            return ref _replayApplication;
        }

        return ref _replayInitial;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TakePayload(QuicPacketKind kind, ReadOnlySpan<byte> plaintext)
    {
        bool eliciting = false;
        var reader = new QuicFrameReader(plaintext, kind);
        Span<QuicAckRange> ranges = _frameRanges;
        while (reader.TryNext(ranges, out QuicFrame frame))
        {
            if (IsClosed)
            {
                return false;
            }

            if (frame.Kind is not (QuicFrameKind.Ack or QuicFrameKind.Padding or QuicFrameKind.ConnectionClose))
            {
                eliciting = true;
            }

            if (frame.Kind == QuicFrameKind.Ack)
            {
                TimeSpan delay = TimeSpan.FromTicks((long)frame.AckDelay * 80);
                if (!_loss.OnAck(kind, frame.LargestAcknowledged, delay, ranges, frame.AckRangeCount, _now, IsPathValidated(_path)))
                {
                    MarkClosed(QuicFrameReader.ProtocolViolation, send: true);
                    return false;
                }

                if (kind == QuicPacketKind.OneRtt && _keys is { Ready: true })
                {
                    _keys.ObserveAcknowledgement(_now, _loss.LargestAcked(QuicPacketKind.OneRtt), _loss.CurrentProbeTimeout());
                }

                ObservePathMtu();
                foreach (QuicRetransmit item in _loss.Pending)
                {
                    Retransmit(item.Kind, item.Payload, item.Length);
                }

                StageReady();
                continue;
            }

            if (frame.Kind == QuicFrameKind.ConnectionClose)
            {
                // An application close is how a finished transfer ends. Keepalives after it
                // are undecryptable on the next connection that reuses an empty connection id.
                NotePeerClose(frame);
                MarkClosed(frame.ErrorCode, send: false);
                return false;
            }

            if (frame.Kind == QuicFrameKind.Stream)
            {
                if (kind == QuicPacketKind.ZeroRtt)
                {
                    _zeroRttBytes += frame.Data.Length;
                    if (_engine is not null && (ulong)_zeroRttBytes > _engine.AcceptedMaxEarlyData)
                    {
                        MarkClosed(CryptoError(10), send: true);
                        return false;
                    }
                }

                if (!_flow.AcceptStream(frame.StreamId, frame.Offset, frame.Data, out ulong error, frame.Fin))
                {
                    MarkClosed(error, send: true);
                    return false;
                }

                ReceivedStreamByte ??= _flow.FirstDelivered;

                continue;
            }

            if (frame.Kind == QuicFrameKind.ResetStream)
            {
                if (!_flow.NoteReset(frame.StreamId, frame.Limit, out ulong error))
                {
                    MarkClosed(error, send: true);
                    return false;
                }

                continue;
            }

            if (frame.Kind == QuicFrameKind.StopSending)
            {
                if (!_flow.NoteStopSending(frame.StreamId, out ulong error))
                {
                    MarkClosed(error, send: true);
                    return false;
                }

                continue;
            }

            if (frame.Kind == QuicFrameKind.MaxData)
            {
                _flow.RaiseSend(frame.Limit, null, null);
                StageReady();
                continue;
            }

            if (frame.Kind == QuicFrameKind.MaxStreamData)
            {
                if (!_flow.RaiseSend(null, frame.StreamId, frame.Limit))
                {
                    MarkClosed(QuicFlow.StreamStateError, send: true);
                    return false;
                }

                StageReady();
                continue;
            }

            if (frame.Kind == QuicFrameKind.MaxStreams)
            {
                if (!_flow.RaisePeerStreams(frame.Unidirectional, frame.Limit, out ulong error))
                {
                    MarkClosed(error, send: true);
                    return false;
                }

                continue;
            }

            if (frame.Kind == QuicFrameKind.NewConnectionId)
            {
                var retire = new List<ulong>();
                if (!_ids.TryAddPeer(frame.Sequence, frame.RetirePriorTo, frame.Data, frame.Token, retire, out ulong error))
                {
                    MarkClosed(error, send: true);
                    return false;
                }

                foreach (ulong sequence in retire)
                {
                    StageRetire(sequence);
                }

                continue;
            }

            if (frame.Kind == QuicFrameKind.RetireConnectionId)
            {
                if (!_ids.TryRetire(frame.Sequence, out ulong error))
                {
                    MarkClosed(error, send: true);
                    return false;
                }

                continue;
            }

            if (frame.Kind == QuicFrameKind.NewToken)
            {
                if (!_client)
                {
                    MarkClosed(QuicFrameReader.ProtocolViolation, send: true);
                    return false;
                }

                IssuedNewToken = frame.Data.ToArray();
                continue;
            }

            if (frame.Kind == QuicFrameKind.HandshakeDone)
            {
                if (!_client)
                {
                    MarkClosed(QuicFrameReader.ProtocolViolation, send: true);
                    return false;
                }

                _loss.HandshakeConfirmed = true;
                _loss.DiscardHandshake();
                continue;
            }

            if (frame.Kind == QuicFrameKind.PathChallenge)
            {
                StagePathResponse(frame.Data);
                continue;
            }

            if (frame.Kind == QuicFrameKind.PathResponse && MatchesChallenge(frame.Data))
            {
                MarkAddressValidated(_path);
                continue;
            }

            if (frame.Kind == QuicFrameKind.Datagram)
            {
                MarkClosed(QuicFrameReader.ProtocolViolation, send: true);
                return false;
            }

            if (frame.Kind == QuicFrameKind.Crypto && !TakeCrypto(kind, frame.Offset, frame.Data))
            {
                return false;
            }
        }

        if (reader.Error != 0)
        {
            MarkClosed(reader.Error, send: true);
            return false;
        }

        EmitPendingMaxStreams();
        return eliciting;
    }

    private bool TakeCrypto(QuicPacketKind kind, ulong offset, ReadOnlySpan<byte> data)
    {
        if (kind == QuicPacketKind.OneRtt)
        {
            if (!_zeroRtt || _engine is null || offset != (ulong)_appCryptoReceived)
            {
                MarkClosed(CryptoError(10), send: true);
                return false;
            }

            _appCryptoReceived += data.Length;
            var application = new TlsOutput();
            _engine.AdvanceDatagram(data, application);
            if (_engine.State == TlsEngineState.Closed)
            {
                MarkClosed(CryptoError(_engine.LastLocalAlert), send: true);
                return false;
            }

            Emit(application);
            return true;
        }

        if (kind is not (QuicPacketKind.Initial or QuicPacketKind.Handshake) || _engine is null)
        {
            return true;
        }

        if (offset > (ulong)HandshakeFraming.DefaultMaxMessageBytes
            || (ulong)data.Length > (ulong)HandshakeFraming.DefaultMaxMessageBytes
            || offset + (ulong)data.Length > (ulong)HandshakeFraming.DefaultMaxMessageBytes)
        {
            MarkClosed(QuicFlow.CryptoBufferExceeded, send: true);
            return false;
        }

        if (!_flow.PushCrypto(kind, offset, data, out ReadOnlySpan<byte> ready, out ulong flowError))
        {
            MarkClosed(flowError, send: true);
            return false;
        }

        if (ready.Length == 0)
        {
            return true;
        }

        if (kind == QuicPacketKind.Initial)
        {
            _recvInitial += ready.Length;
        }
        else
        {
            _recvHandshake += ready.Length;
        }

        var output = new TlsOutput();
        _engine.AdvanceDatagram(ready, output);
        if (_engine.State == TlsEngineState.Closed)
        {
            MarkClosed(CryptoError(_engine.LastLocalAlert), send: true);
            return false;
        }

        bool hello = _engine.State == TlsEngineState.WaitClientHelloDecision;
        bool certificate = _engine.State == TlsEngineState.WaitCertificateDecision;
        if (hello || certificate)
        {
            if (!AcceptParameters())
            {
                return false;
            }

            if (hello && _certificate is null)
            {
                PendingHello = true;
                return true;
            }

            if (hello)
            {
                _engine.Resume(_ => new TlsServerSelection
                {
                    Certificate = _certificate!,
                    Tickets = _zeroRtt ? _tickets : null,
                }, output);
            }
            else
            {
                _engine.Resume(true, output);
            }

            if (_engine.State == TlsEngineState.Closed)
            {
                MarkClosed(CryptoError(_engine.LastLocalAlert), send: true);
                return false;
            }
        }
        else if (!AcceptParameters())
        {
            return false;
        }

        if (!IsClosed)
        {
            Emit(output);
            SendHandshakeDoneOnce();
        }

        return !IsClosed;
    }

    private bool AcceptParameters()
    {
        if (_parametersChecked || _engine?.PeerTransportParameters is not byte[] encoded)
        {
            return true;
        }

        if (!QuicTransportParametersCodec.TryRead(encoded, fromServer: _client, retryReceived: false, out QuicTransportParameters parsed, out ulong error))
        {
            MarkClosed(error, send: true);
            return false;
        }

        bool match = _client
            ? Same(parsed.OriginalDestinationConnectionId, _originalDestinationId) && Same(parsed.InitialSourceConnectionId, _peerSourceId)
            : Same(parsed.InitialSourceConnectionId, _peerSourceId);
        _parametersChecked = true;
        if (match)
        {
            _flow.SetPeer(parsed);
            NotePeerIdle(parsed.MaxIdleTimeout);
            if (parsed.MaxUdpPayloadSize <= int.MaxValue)
            {
                _mtu.SetMaximum((int)parsed.MaxUdpPayloadSize);
            }
        }

        if (match)
        {
            if (_client && parsed.StatelessResetToken is byte[] token)
            {
                _ids.RememberResetToken(_originalDestinationId, token);
            }

            return true;
        }

        MarkClosed(QuicTransportParametersCodec.TransportParameterError, send: true);
        return false;
    }

    private void Emit(TlsOutput output)
    {
        InstallSecrets();
        for (int i = 0; i < output.SegmentCount && !IsClosed; i++)
        {
            (int level, int offset, int length) = output.Segment(i);
            ReadOnlySpan<byte> bytes = output.Bytes.Slice(offset, length);
            if (level == 0)
            {
                StageCrypto(QuicPacketKind.Initial, _initialSend, ref _sentInitial, bytes, _client && _pnInitial == 0 ? 1200 : 0, corrupt: false);
            }
            else if (level == 2)
            {
                StageCrypto(QuicPacketKind.Handshake, _handshakeSend, ref _sentHandshake, bytes, 0, CorruptNextHandshakePayload);
            }
            else if (level == 3 && _zeroRtt && _applicationSend is not null)
            {
                StageCrypto(QuicPacketKind.OneRtt, _applicationSend, ref _appCryptoSent, bytes, 0, false);
            }
        }

        if (_client && _zeroRtt && _zeroSend is not null && !_zeroRttSent && _engine is not null && _engine.OfferedEarlyData && _engine.EarlyOctetsSent > 0)
        {
            var early = new byte[_engine.EarlyOctetsSent];
            if (_engine.CopyEarlyApplicationData(early) == early.Length)
            {
                SendZeroRtt(early);
                _zeroRttSent = true;
            }
        }

        if (_client && _zeroRtt && HandshakeComplete && !_earlyFallbackDone && _earlyPayload is { Length: > 0 } && _engine is not null)
        {
            _earlyFallbackDone = true;
            if (_engine.EarlyDataAccepted)
            {
                _flow.FastForwardSendForTest(0, _engine.EarlyOctetsSent, 1 << 20);
                if (_engine.EarlyOctetsSent < _earlyPayload.Length)
                {
                    SendStream(0, _earlyPayload.AsSpan(_engine.EarlyOctetsSent));
                }
            }
            else
            {
                // Rejected, or never offered because there was no ticket. Send the bytes once, after the handshake.
                SendStream(0, _earlyPayload);
            }
        }
    }

    private void SendZeroRtt(ReadOnlySpan<byte> data)
    {
        if (_zeroSend is null || data.IsEmpty)
        {
            return;
        }

        byte[] frame = ArrayPool<byte>.Shared.Rent(data.Length + 32);
        try
        {
            var stream = new QuicFrame
            {
                Kind = QuicFrameKind.Stream,
                StreamId = 0,
                Offset = 0,
                HasLength = true,
                Data = data,
            };
            int written = QuicFrameWriter.Write(in stream, default, frame);
            if (written > 0)
            {
                SealAndStage(QuicPacketKind.ZeroRtt, _zeroSend, frame.AsSpan(0, written), 0);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    private void StageCrypto(QuicPacketKind kind, QuicPacketProtector? protector, ref int cursor, ReadOnlySpan<byte> handshake, int minimumDatagram, bool corrupt)
    {
        if (protector is null || handshake.IsEmpty)
        {
            return;
        }

        byte[] frame = ArrayPool<byte>.Shared.Rent(handshake.Length + 32);
        int used = 0;
        try
        {
            var crypto = new QuicFrame
            {
                Kind = QuicFrameKind.Crypto,
                Offset = (ulong)cursor,
                Data = handshake,
            };
            int written = QuicFrameWriter.Write(in crypto, default, frame);
            if (written == 0)
            {
                return;
            }

            used = written;
            Span<byte> payload = frame.AsSpan(0, written);
            if (corrupt)
            {
                payload[^1] ^= 0xFF;
                CorruptNextHandshakePayload = false;
            }

            if (SealAndStage(kind, protector, payload, minimumDatagram) > 0)
            {
                cursor += handshake.Length;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame.AsSpan(0, used));
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    private void Retransmit(QuicPacketKind kind, byte[] payload, int length, bool countCongestion = true)
    {
        if (kind == QuicPacketKind.Handshake && _loss.HandshakeConfirmed)
        {
            return;
        }

        QuicPacketProtector? protector = Protector(kind, send: true);
        if (protector is null || length == 0 || !_hasPath || IsClosed)
        {
            return;
        }

        SealAndStage(kind, protector, payload.AsSpan(0, length), kind == QuicPacketKind.Initial ? 1200 : 0, probe: true, countCongestion: countCongestion);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int SealAndStage(QuicPacketKind kind, QuicPacketProtector protector, ReadOnlySpan<byte> payload, int minimumDatagram, bool probe = false, PathInfo? path = null, bool pmtu = false, bool countCongestion = true, bool riding = false)
    {
        // An in-order acknowledgement waits for the delay or for a packet to ride in. Every 1-RTT packet is that ride,
        // including a finish or a keepalive, so the peer is not held for MaxAckDelay while a packet is already going out.
        // A path-MTU probe stays the size it was built at. A payload that already starts with an ACK is left alone.
        if (!riding
            && kind == QuicPacketKind.OneRtt
            && !pmtu
            && _applicationUnacked > 0
            && (payload.Length == 0 || (payload[0] != 0x02 && payload[0] != 0x03)))
        {
            Span<byte> ack = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
            int ackLength = WriteApplicationAck(ack);
            if (ackLength > 0)
            {
                int total = ackLength + payload.Length;
                byte[] rented = ArrayPool<byte>.Shared.Rent(total);
                try
                {
                    ack[..ackLength].CopyTo(rented);
                    payload.CopyTo(rented.AsSpan(ackLength));
                    int ridden = SealAndStage(kind, protector, rented.AsSpan(0, total), minimumDatagram, probe, path, pmtu: false, countCongestion, riding: true);
                    if (ridden > 0)
                    {
                        AcknowledgementSent(QuicPacketKind.OneRtt);
                        return ridden;
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(rented.AsSpan(0, total));
                    ArrayPool<byte>.Shared.Return(rented);
                }

                if (IsClosed)
                {
                    return 0;
                }
            }
        }

        bool shared = false;
        int flightAt = 0;
        byte[]? packet;
        if (CanSealDirect(kind, payload.Length, minimumDatagram, probe, path, pmtu, countCongestion)
            && TryReserveFlight(payload.Length, out byte[] flight, out flightAt))
        {
            packet = flight;
            shared = true;
        }
        else
        {
            packet = ArrayPool<byte>.Shared.Rent(Math.Max(minimumDatagram, payload.Length) + 128 + _initialToken.Length);
        }

        try
        {
            ulong number = kind switch
            {
                QuicPacketKind.Handshake => _pnHandshake,
                QuicPacketKind.OneRtt => _pnApplication,
                QuicPacketKind.ZeroRtt => _pnZeroRtt,
                _ => _pnInitial,
            };
            bool keyPhase = false;
            if (kind == QuicPacketKind.OneRtt && _keys is { Ready: true })
            {
                if (!IsClosed)
                {
                    if (!_keys.PrepareSend(number, _now, _loss.LargestAcked(QuicPacketKind.OneRtt), _loss.HandshakeConfirmed, _loss.CurrentProbeTimeout(), out ulong limitError))
                    {
                        _aeadLimitClosed = true;
                        if (shared)
                        {
                            RewindFlight(flightAt);
                        }

                        MarkClosed(limitError, send: false);
                        return 0;
                    }
                }
                else if (!_keys.CanSealOneMore())
                {
                    if (shared)
                    {
                        RewindFlight(flightAt);
                    }

                    return 0;
                }

                protector = _keys.Send;
                _applicationSend = protector;
                keyPhase = _keys.SendPhase;
            }

            Span<byte> sealDest = shared ? packet.AsSpan(flightAt) : packet;
            int written = kind == QuicPacketKind.OneRtt
                ? QuicPackets.SealShort(sealDest, DestinationId(), number, payload, protector, keyPhase)
                : QuicPackets.SealLong(sealDest, kind, DestinationId(), _localId, number, payload, protector, minimumDatagram, _initialToken);
            if (written == 0)
            {
                if (shared)
                {
                    RewindFlight(flightAt);
                }

                return 0;
            }

            if (shared)
            {
                CommitFlight(flightAt, written);
            }

            // Application packets keep their retransmission copy in a pooled buffer. Initial and Handshake copies stay exact arrays: the client keeps its first Initial flight.
            byte[] copy = QuicPayloadCopies.Copy(payload, kind == QuicPacketKind.OneRtt, out bool copyPooled);
            if (!TryStageSealed(path ?? _path, packet, written, kind, number, copy, payload.Length, copyPooled, probe, pmtu, exempt: !countCongestion, flightAt, shared))
            {
                QuicPayloadCopies.Release(copy, payload.Length, copyPooled);
                if (shared)
                {
                    RewindFlight(flightAt);
                }

                return 0;
            }

            // The staged packet owns the sealed buffer from here.
            packet = null;
            if (_client && kind == QuicPacketKind.Initial && _initialFlight is null)
            {
                _initialFlight = copy;
            }

            if (kind == QuicPacketKind.ZeroRtt)
            {
                _pnZeroRtt++;
            }
            else if (kind == QuicPacketKind.Handshake)
            {
                _pnHandshake++;
            }
            else if (kind == QuicPacketKind.OneRtt)
            {
                if (_keys is { Ready: true })
                {
                    _keys.NoteSealed(number);
                }

                _pnApplication++;
            }
            else
            {
                _pnInitial++;
            }

            return written;
        }
        finally
        {
            // The sealed packet is ciphertext. The plaintext stays with the caller. A staged packet keeps its buffer.
            // The flight buffer is the connection's, shared by every direct packet, and is not returned here.
            if (!shared && packet is not null)
            {
                ArrayPool<byte>.Shared.Return(packet);
            }
        }
    }

    internal bool SendKeyPhase => _keys is not null && _keys.SendPhase;

    internal void SetAeadLimitsForTests(ulong confidentiality, ulong integrity)
    {
        _testConfidentialityLimit = confidentiality;
        _testIntegrityLimit = integrity;
        ApplyTestLimits();
    }

    /// <summary>RFC 9001 section 6.1. False until the handshake is confirmed and the current phase has been acknowledged, and three probe timeouts have passed since that acknowledgement when this is not the first update.</summary>
    internal bool TryInitiateKeyUpdate()
    {
        if (_keys is not { Ready: true } || IsClosed || _aeadLimitClosed)
        {
            return false;
        }

        if (!_keys.TryInitiate(_now, _loss.LargestAcked(QuicPacketKind.OneRtt), _loss.HandshakeConfirmed, _loss.CurrentProbeTimeout(), _pnApplication))
        {
            return false;
        }

        _applicationSend = _keys.Send;
        _applicationRecv = _keys.Recv;
        return true;
    }

    private void ApplyTestLimits()
    {
        if (_keys is not null && _testConfidentialityLimit is ulong confidentiality && _testIntegrityLimit is ulong integrity)
        {
            _keys.SetLimits(confidentiality, integrity);
        }
    }

    private void InstallSecrets()
    {
        Span<byte> secret = _secretScratch;
        if (_handshakeSend is null && Copy(application: false, client: _client, secret))
        {
            _handshakeSend = QuicPacketProtector.FromSecret(secret);
        }

        if (_handshakeRecv is null && Copy(application: false, client: !_client, secret))
        {
            _handshakeRecv = QuicPacketProtector.FromSecret(secret);
        }

        if (_applicationSend is null && Copy(application: true, client: _client, secret))
        {
            _keys ??= new QuicKeyUpdate();
            ApplyTestLimits();
            _keys.InstallSend(secret);
            _applicationSend = _keys.Send;
        }

        if (_applicationRecv is null && Copy(application: true, client: !_client, secret))
        {
            _keys ??= new QuicKeyUpdate();
            ApplyTestLimits();
            _keys.InstallRecv(secret);
            _applicationRecv = _keys.Recv;
        }

        if (_zeroRtt && _engine is not null && _engine.TryCopyEarlyTrafficSecret(secret))
        {
            if (_client && _zeroSend is null)
            {
                _zeroSend = QuicPacketProtector.FromSecret(secret);
            }

            if (!_client && _zeroRecv is null && _engine.EarlyDataAccepted)
            {
                _zeroRecv = QuicPacketProtector.FromSecret(secret);
            }
        }

        CryptographicOperations.ZeroMemory(secret);
    }

    private bool Copy(bool application, bool client, Span<byte> secret)
    {
        secret.Clear();
        return _engine is not null && _engine.TryCopyTrafficSecret(application, client, secret);
    }

    internal bool PendingHello { get; private set; }

    internal string PendingServerName => _engine?.ClientHello?.ServerName ?? string.Empty;

    internal bool CompleteHello(X509Certificate2 certificate, string[]? applicationProtocols = null)
    {
        if (!PendingHello || _engine is null)
        {
            return false;
        }

        _certificate = certificate;
        PendingHello = false;
        var output = new TlsOutput();
        _engine.Resume(_ => new TlsServerSelection
        {
            Certificate = certificate,
            ApplicationProtocols = applicationProtocols,
            RequireApplicationProtocol = applicationProtocols is { Length: > 0 },
            Tickets = _zeroRtt ? _tickets : null,
        }, output);
        if (_engine.State == TlsEngineState.Closed)
        {
            MarkClosed(CryptoError(_engine.LastLocalAlert), send: true);
            return false;
        }

        Emit(output);
        return !IsClosed;
    }

    internal void Close(ulong error) => MarkClosed(error, send: true);

    internal string HandshakeCloseDetail()
    {
        string code = "0x" + CloseError.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        string alert = CloseError is >= 0x100 and <= 0x1ff
            ? " alert " + (CloseError - 0x100).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "";
        if (!PeerClosed)
        {
            return "local transport " + code + alert;
        }

        string kind = ApplicationClose
            ? "peer application " + code
            : "peer transport " + code + " frame 0x" + TriggeringFrame.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        return CloseReason is null ? kind + alert : kind + alert + " reason " + CloseReason;
    }

    private void NotePeerClose(in QuicFrame frame)
    {
        if (IsClosed)
        {
            return;
        }

        PeerClosed = true;
        ApplicationClose = frame.ApplicationClose;
        TriggeringFrame = frame.TriggeringFrame;
        CloseReason = ReasonText(frame.Data);
    }

    private static string? ReasonText(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return null;
        }

        int count = Math.Min(data.Length, 80);
        for (int i = 0; i < count; i++)
        {
            if (data[i] is < 0x20 or > 0x7e)
            {
                return null;
            }
        }

        return System.Text.Encoding.ASCII.GetString(data[..count]);
    }

    private void MarkClosed(ulong error, bool send)
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        CloseError = error;
        if (!send || !_hasPath)
        {
            return;
        }

        InstallSecrets();
        QuicPacketProtector? protector;
        QuicPacketKind kind;
        if (_applicationSend is not null)
        {
            protector = _applicationSend;
            kind = QuicPacketKind.OneRtt;
        }
        else if (_handshakeSend is not null)
        {
            protector = _handshakeSend;
            kind = QuicPacketKind.Handshake;
        }
        else if (_initialSend is not null)
        {
            protector = _initialSend;
            kind = QuicPacketKind.Initial;
        }
        else
        {
            return;
        }

        Span<byte> frame = stackalloc byte[24];
        var close = new QuicFrame { Kind = QuicFrameKind.ConnectionClose, ErrorCode = error };
        int written = QuicFrameWriter.Write(in close, default, frame);
        if (written > 0)
        {
            SealAndStage(kind, protector, frame[..written], 0);
        }
    }

    private ulong? Largest(QuicPacketKind kind) => Window(kind).Largest;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private QuicPacketProtector? Protector(QuicPacketKind kind, bool send)
    {
        if (kind == QuicPacketKind.Handshake)
        {
            return send ? _handshakeSend : _handshakeRecv;
        }

        if (kind == QuicPacketKind.OneRtt)
        {
            return send ? _applicationSend : _applicationRecv;
        }

        if (kind == QuicPacketKind.ZeroRtt)
        {
            return _zeroRtt ? (send ? _zeroSend : _zeroRecv) : null;
        }

        return send ? _initialSend : _initialRecv;
    }

    internal void ArmRetry(ReadOnlySpan<byte> token)
    {
        _retryToken = token.ToArray();
        _retryArmed = true;
    }

    internal void SendApplicationCrypto(ReadOnlySpan<byte> data)
    {
        if (_applicationSend is null || data.IsEmpty)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[data.Length + 16];
        var written = new QuicFrame { Kind = QuicFrameKind.Crypto, Offset = 0, Data = data };
        int count = QuicFrameWriter.Write(in written, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0);
        }
    }

    private bool _sentHandshakeDone;

    private const int HeldApplicationLimit = 16;

    private readonly List<HeldApplication> _heldApplication = new();

    private readonly struct HeldApplication
    {
        internal HeldApplication(ulong number, byte[] payload)
        {
            Number = number;
            Payload = payload;
        }

        internal ulong Number { get; }

        internal byte[] Payload { get; }
    }

    private void SendHandshakeDoneOnce()
    {
        if (!HandshakeComplete || _applicationSend is null)
        {
            return;
        }

        if (!_client && !_sentHandshakeDone)
        {
            _sentHandshakeDone = true;
            SendHandshakeDone();
            // The peer already has this flight: it had to, to send Finished. Leaving the
            // packets in flight fills the congestion window, so the file never goes out.
            _loss.DiscardHandshake();
        }

        ReleaseHeldApplication();
    }

    private void ReleaseHeldApplication()
    {
        if (_heldApplication.Count == 0)
        {
            return;
        }

        HeldApplication[] held = _heldApplication.ToArray();
        _heldApplication.Clear();
        for (int i = 0; i < held.Length; i++)
        {
            if (IsClosed)
            {
                return;
            }

            Acks(QuicPacketKind.OneRtt).Accept(held[i].Number);
            bool eliciting = TakePayload(QuicPacketKind.OneRtt, held[i].Payload);
            if (eliciting && !IsClosed)
            {
                StageAck(QuicPacketKind.OneRtt);
            }
        }
    }

    internal void SendHandshakeDone()
    {
        if (_applicationSend is null)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[8];
        var written = new QuicFrame { Kind = QuicFrameKind.HandshakeDone };
        int count = QuicFrameWriter.Write(in written, default, frame);
        if (count > 0)
        {
            // Header protection needs four bytes of ciphertext after the packet number.
            frame[count] = 0;
            frame[count + 1] = 0;
            frame[count + 2] = 0;
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..(count + 3)], 0);
        }
    }

    internal void SendNewToken(ReadOnlySpan<byte> token)
    {
        if (token.IsEmpty || _applicationSend is null)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[token.Length + 8];
        var written = new QuicFrame { Kind = QuicFrameKind.NewToken, Data = token };
        int count = QuicFrameWriter.Write(in written, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0);
        }
    }

    internal void IssueConnectionId()
    {
        if (_applicationSend is null)
        {
            return;
        }

        (ulong sequence, byte[] id, byte[] token) = _ids.Issue();
        Span<byte> frame = stackalloc byte[64];
        var written = new QuicFrame
        {
            Kind = QuicFrameKind.NewConnectionId,
            Sequence = sequence,
            Data = id,
            Token = token,
        };
        int count = QuicFrameWriter.Write(in written, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0);
        }
    }

    internal void RetireConnectionId(ulong sequence)
    {
        if (_applicationSend is null)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[16];
        var written = new QuicFrame { Kind = QuicFrameKind.RetireConnectionId, Sequence = sequence };
        int count = QuicFrameWriter.Write(in written, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0);
        }
    }

    internal void SendPathChallenge(in PathInfo path)
    {
        if (_applicationSend is null)
        {
            return;
        }

        byte[] data = new byte[8];
        RandomNumberGenerator.Fill(data);
        _challenges.Add((path, data));
        AddReceived(path, 0);
        Span<byte> frame = stackalloc byte[16];
        var challenge = new QuicFrame { Kind = QuicFrameKind.PathChallenge, Data = data };
        int count = QuicFrameWriter.Write(in challenge, default, frame);
        if (count == 0)
        {
            return;
        }

        int overhead = 1 + DestinationId().Length + 2 + 16;
        byte[] body = new byte[Math.Max(count, 1200 - overhead)];
        frame[..count].CopyTo(body);
        SealAndStage(QuicPacketKind.OneRtt, _applicationSend, body, 1200, probe: true, path);
    }

    private void RememberLocalLimits(ReadOnlySpan<byte> encoded, bool fromServer)
    {
        if (QuicTransportParametersCodec.TryRead(encoded, fromServer, retryReceived: false, out QuicTransportParameters parsed, out _))
        {
            _flow.SetLocal(parsed, _client);
            _localIdleMs = parsed.MaxIdleTimeout;
            ArmIdle(_now);
        }
    }

    internal void ReportTunnelMaximum(int bytes) => _mtu.SetMaximum(bytes);

    /// <summary>True while a path-MTU probe is sent and not yet acknowledged or lost.</summary>
    internal bool PathMtuProbeInFlight => _mtu.InFlight;

    /// <summary>True when the path-MTU search has no size left to try.</summary>
    internal bool PathMtuSearchFinished => _mtu.Finished;

    internal bool SendPathMtuProbe(bool confirm = false)
    {
        if (IsClosed || _applicationSend is null)
        {
            return false;
        }

        int size = _mtu.BeginProbe(confirm);
        if (size < QuicPathMtu.Base)
        {
            return false;
        }

        int overhead = 1 + DestinationId().Length + 2 + 16;
        if (size <= overhead + 1)
        {
            _mtu.Cancel();
            return false;
        }

        byte[] body = new byte[size - overhead];
        body[0] = 0x01;
        ulong number = _pnApplication;
        if (SealAndStage(QuicPacketKind.OneRtt, _applicationSend, body, 0, probe: true, pmtu: true) == 0)
        {
            _mtu.Cancel();
            return false;
        }

        _probeNumber = number;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void AcknowledgeApplication(ulong number, DateTimeOffset now)
    {
        _now = now;
        ConfirmServerHandshake();

        Span<byte> frame = stackalloc byte[16];
        var ranges = new QuicAckRange[1];
        var ack = new QuicFrame
        {
            Kind = QuicFrameKind.Ack,
            LargestAcknowledged = number,
            AckRangeCount = 1,
        };
        int written = QuicFrameWriter.Write(in ack, ranges, frame);
        if (written > 0)
        {
            TakePayload(QuicPacketKind.OneRtt, frame[..written]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ObservePathMtu()
    {
        if (_probeNumber is ulong number)
        {
            bool acked = false;
            bool lost = false;
            foreach (ulong item in _loss.AckedPmtu)
            {
                if (item == number)
                {
                    acked = true;
                }
            }

            foreach (ulong item in _loss.LostPmtu)
            {
                if (item == number)
                {
                    lost = true;
                }
            }

            if (acked)
            {
                _mtu.Acknowledge();
                _probeNumber = null;
            }
            else if (lost)
            {
                _mtu.Lose();
                _probeNumber = null;
            }
        }

        _loss.AckedPmtu.Clear();
        _loss.LostPmtu.Clear();
    }

    internal void SendKeepAlive()
    {
        if (IsClosed || _applicationSend is null)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[4];
        var ping = new QuicFrame { Kind = QuicFrameKind.Ping };
        int count = QuicFrameWriter.Write(in ping, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame, 0, probe: true);
        }
    }

    private TimeSpan _keepAliveInterval = Timeout.InfiniteTimeSpan;

    private DateTimeOffset? _keepAliveDeadline;

    internal int KeepAlivesSent { get; private set; }

    internal void SetKeepAlive(TimeSpan interval) => _keepAliveInterval = interval;

    internal void ResetStream(ulong streamId, long errorCode, ulong finalSize)
    {
        if (IsClosed || _applicationSend is null || errorCode < 0)
        {
            return;
        }

        var reset = new QuicFrame
        {
            Kind = QuicFrameKind.ResetStream,
            StreamId = streamId,
            ErrorCode = (ulong)errorCode,
            Limit = finalSize,
        };
        Span<byte> frame = stackalloc byte[32];
        int count = QuicFrameWriter.Write(in reset, default, frame);
        if (count > 0 && SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0, probe: true) > 0)
        {
            _flow.NoteLocalSendClosed(streamId);
            EmitPendingMaxStreams();
        }
    }

    internal void StopSending(ulong streamId, long errorCode)
    {
        if (IsClosed || _applicationSend is null || errorCode < 0)
        {
            return;
        }

        var stop = new QuicFrame
        {
            Kind = QuicFrameKind.StopSending,
            StreamId = streamId,
            ErrorCode = (ulong)errorCode,
        };
        Span<byte> frame = stackalloc byte[32];
        int count = QuicFrameWriter.Write(in stop, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0, probe: true);
        }
    }

    private bool KeepAliveDue(DateTimeOffset now) =>
        _keepAliveInterval > TimeSpan.Zero
        && _keepAliveInterval != Timeout.InfiniteTimeSpan
        && HandshakeComplete
        && !IsClosed
        && _keepAliveDeadline is DateTimeOffset due
        && now >= due;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ArmKeepAlive()
    {
        if (_keepAliveDeadline is not null
            || _keepAliveInterval <= TimeSpan.Zero
            || _keepAliveInterval == Timeout.InfiniteTimeSpan
            || !HandshakeComplete
            || IsClosed
            || _now == default)
        {
            return;
        }

        _keepAliveDeadline = _now + _keepAliveInterval;
    }

    private ulong _localIdleMs;

    private ulong _peerIdleMs;

    private bool _havePeerIdle;

    private bool _sentSinceReceive;

    private DateTimeOffset? _idleDeadline;

    internal bool IdleTimedOut { get; private set; }

    internal int PathMtu => _mtu.Ceiling;

    internal ulong LastSentApplication { get; private set; }

    private void NotePeerIdle(ulong milliseconds)
    {
        _peerIdleMs = milliseconds;
        _havePeerIdle = true;
        ArmIdle(_now);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void NotePeerPacket()
    {
        _sentSinceReceive = false;
        ArmIdle(_now);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void NoteAckElicitingSend()
    {
        if (_sentSinceReceive)
        {
            return;
        }

        _sentSinceReceive = true;
        ArmIdle(_now);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ArmIdle(DateTimeOffset now)
    {
        ulong chosen = _localIdleMs;
        if (_havePeerIdle && _peerIdleMs != 0 && (_localIdleMs == 0 || _peerIdleMs < chosen))
        {
            chosen = _peerIdleMs;
        }
        if (chosen == 0 || now == default)
        {
            _idleDeadline = null;
            return;
        }

        TimeSpan period = TimeSpan.FromMilliseconds(chosen);
        TimeSpan floor = TimeSpan.FromTicks(_loss.CurrentProbeTimeout().Ticks * 3);
        if (period < floor)
        {
            period = floor;
        }

        _idleDeadline = now + period;
    }

    /// <summary>
    /// Sends one packet of stream data the congestion window is refusing.
    /// Returns false when the window still has room or there is nothing new to send, so the caller retransmits the oldest payload.
    /// </summary>
    private bool StageCongestionProbe()
    {
        if (_applicationSend is null || IsClosed || _loss.Allows(64))
        {
            return false;
        }

        IReadOnlyList<Outgoing> ready = _flow.TakeReady();
        if (ready.Count == 0)
        {
            return false;
        }

        int maxDatagram = _mtu.Ceiling;
        int frameRoom = maxDatagram - ShortPacketOverhead(DestinationId().Length);
        if (frameRoom <= StreamFrameHeaderMaximum)
        {
            ReturnUnsent(ready, 0, ready[0].Offset);
            return false;
        }

        byte[] frame = ArrayPool<byte>.Shared.Rent(frameRoom);
        int dirty = 0;
        try
        {
            Outgoing outgoing = ready[0];
            long at = outgoing.Offset;
            long end = outgoing.Offset + outgoing.Length;
            int header = StreamFrameHeaderSize(outgoing.StreamId, (ulong)at);
            int chunk = (int)Math.Min(Math.Min(frameRoom - header, end - at), outgoing.UntilBlockEnd(at));
            if (chunk <= 0)
            {
                ReturnUnsent(ready, 0, at);
                return false;
            }

            bool lastByte = at + chunk == end && LastOutgoing(ready, 0) && _flow.FinishPending(outgoing.StreamId);
            var stream = new QuicFrame
            {
                Kind = QuicFrameKind.Stream,
                StreamId = outgoing.StreamId,
                Offset = (ulong)at,
                HasLength = true,
                Fin = lastByte,
                Data = outgoing.Slice(at, chunk),
            };
            int count = QuicFrameWriter.Write(in stream, default, frame.AsSpan(0, frameRoom));
            if (count > dirty)
            {
                dirty = count;
            }

            if (count == 0 || SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame.AsSpan(0, count), 0, probe: true) == 0)
            {
                ReturnUnsent(ready, 0, at);
                return false;
            }

            if (lastByte)
            {
                _flow.ClearFinish(outgoing.StreamId);
                _flow.NoteLocalSendClosed(outgoing.StreamId);
                EmitPendingMaxStreams();
            }

            long next = at + chunk;
            if (next < end)
            {
                ReturnUnsent(ready, 0, next);
            }
            else if (ready.Count > 1)
            {
                ReturnUnsent(ready, 1, ready[1].Offset);
            }

            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame.AsSpan(0, dirty));
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void StageReady()
    {
        if (_applicationSend is null || IsClosed)
        {
            return;
        }

        // A packet number is assigned when a packet is staged, so a packet staged beyond what the
        // window will release stays in the queue while ACK-only packets staged later take higher
        // numbers and leave first. Stage only what the window still has room for, counting what
        // is already staged and unsent.
        long held = StagedCountedBytes();
        IReadOnlyList<Outgoing> ready = _flow.TakeReady();
        if (ready.Count == 0)
        {
            return;
        }

        // A full packet is the path's largest datagram (1200 until a probe validates more) less the
        // short header, the AEAD tag, and the STREAM frame header. The frame is written into one
        // rented buffer of exactly the frame size the packet can carry.
        int maxDatagram = _mtu.Ceiling;
        int frameRoom = maxDatagram - ShortPacketOverhead(DestinationId().Length);
        if (frameRoom <= StreamFrameHeaderMaximum)
        {
            ReturnUnsent(ready, 0, ready[0].Offset);
            return;
        }

        byte[] frame = ArrayPool<byte>.Shared.Rent(frameRoom);
        // The next packet overwrites this buffer, so the plaintext is cleared once, over the longest frame, when the buffer goes back.
        int dirty = 0;

        // A pending acknowledgement rides in the first packet this call stages. It stays pending
        // until that packet is staged, so a packet the window refuses does not lose it.
        Span<byte> pendingAck = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
        int ackLength = _applicationUnacked > 0 ? WriteApplicationAck(pendingAck) : 0;
        if (frameRoom - ackLength <= StreamFrameHeaderMaximum)
        {
            ackLength = 0;
        }

        try
        {
            for (int i = 0; i < ready.Count; i++)
            {
                Outgoing outgoing = ready[i];
                long at = outgoing.Offset;
                long end = outgoing.Offset + outgoing.Length;
                while (at < end)
                {
                    // Frame straight out of the stream's pooled block, so no intermediate array holds
                    // the payload. A frame never spans two blocks because the writer needs one span.
                    int header = StreamFrameHeaderSize(outgoing.StreamId, (ulong)at);
                    int chunk = (int)Math.Min(Math.Min(frameRoom - ackLength - header, end - at), outgoing.UntilBlockEnd(at));
                    bool lastByte = at + chunk == end && LastOutgoing(ready, i) && _flow.FinishPending(outgoing.StreamId);
                    var stream = new QuicFrame
                    {
                        Kind = QuicFrameKind.Stream,
                        StreamId = outgoing.StreamId,
                        Offset = (ulong)at,
                        HasLength = true,
                        Fin = lastByte,
                        Data = outgoing.Slice(at, chunk),
                    };
                    int count = QuicFrameWriter.Write(in stream, default, frame.AsSpan(ackLength, frameRoom - ackLength));
                    if (count > 0 && ackLength > 0)
                    {
                        pendingAck[..ackLength].CopyTo(frame);
                        count += ackLength;
                    }

                    if (count > dirty)
                    {
                        dirty = count;
                    }

                    if (count == 0 || !_loss.Allows(held + count + 64))
                    {
                        ReturnUnsent(ready, i, at);
                        return;
                    }

                    int stagedBytes = SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame.AsSpan(0, count), 0);
                    if (stagedBytes == 0)
                    {
                        ReturnUnsent(ready, i, at);
                        return;
                    }

                    if (ackLength > 0)
                    {
                        AcknowledgementSent(QuicPacketKind.OneRtt);
                        ackLength = 0;
                    }

                    held += stagedBytes;

                    if (lastByte)
                    {
                        _flow.ClearFinish(outgoing.StreamId);
                        _flow.NoteLocalSendClosed(outgoing.StreamId);
                        EmitPendingMaxStreams();
                    }

                    at += chunk;
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame.AsSpan(0, dirty));
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    // Type byte, a stream id and an offset of up to eight bytes each, and a two-byte length for a full frame.
    private const int StreamFrameHeaderMaximum = 1 + 8 + 8 + 2;

    // First byte, the destination connection id, a two-byte packet number, and the 16-byte AEAD tag.
    private static int ShortPacketOverhead(int destinationIdLength) => 1 + destinationIdLength + 2 + 16;

    // The writer leaves the offset out at zero, and a full frame always carries a two-byte length.
    private static int StreamFrameHeaderSize(ulong streamId, ulong offset) => 1 + VarIntSize(streamId) + (offset == 0 ? 0 : VarIntSize(offset)) + 2;

    private static int VarIntSize(ulong value) => value < 64 ? 1 : value < 16384 ? 2 : value < 1073741824 ? 4 : 8;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool LastOutgoing(IReadOnlyList<Outgoing> ready, int index)
    {
        ulong streamId = ready[index].StreamId;
        for (int i = index + 1; i < ready.Count; i++)
        {
            if (ready[i].StreamId == streamId)
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ReturnUnsent(IReadOnlyList<Outgoing> ready, int index, long at)
    {
        // A refused packet only moves the stream's hand-out cursor back, so the bytes it would
        // have carried are still in the pooled blocks and are framed by the next attempt.
        _flow.ReturnReady(ready[index].StreamId, (ulong)at);
        for (int i = index + 1; i < ready.Count; i++)
        {
            _flow.ReturnReady(ready[i].StreamId, (ulong)ready[i].Offset);
        }
    }

    // Handshake packets and the Initial space are acknowledged at once, as is any 1-RTT packet that
    // arrives out of order (RFC 9000 section 13.2.1). Otherwise the AckEveryPackets-th unacknowledged packet is
    // acknowledged at once and the ones before it wait for the delay below or for a packet to ride in.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AcknowledgeEliciting(QuicPacketKind kind, bool inOrder, bool newLargest)
    {
        if (kind != QuicPacketKind.OneRtt || !HandshakeComplete || !inOrder)
        {
            if (AcknowledgeEveryFourthInOrderPacket && kind == QuicPacketKind.OneRtt && HandshakeComplete)
            {
                // Experiment only. The acknowledgement still goes out at once. A packet that moves the largest number up (a gap) is the one
                // the delay is measured from, so a held batch before it cannot make the reported delay stale. The threshold falls back for a while.
                if (newLargest)
                {
                    _applicationLargestAt = _now;
                }

                _applicationInOrderRun = 0;
            }

            StageAck(kind);
            return;
        }

        _applicationLargestAt = _now;
        _applicationUnacked++;
        if (_applicationInOrderRun < AckRunToRestore)
        {
            _applicationInOrderRun++;
        }

        if (_applicationUnacked >= AckThreshold() && !_holdAcknowledgement)
        {
            StageAck(kind);
            return;
        }

        // A held packet keeps the deadline the first one set, so a batch that is never released is still acknowledged on time.
        _applicationAckDeadline = _applicationUnacked == 1 ? _now + QuicLossRecovery.MaxAckDelay : _applicationAckDeadline ?? _now + QuicLossRecovery.MaxAckDelay;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int AckThreshold() => AcknowledgeEveryFourthInOrderPacket && _applicationInOrderRun >= AckRunToRestore ? AckEveryPacketsExperiment : AckEveryPackets;

    /// <summary>Makes in-order 1-RTT packets wait for <see cref="ReleaseAcknowledgement"/> instead of acknowledging each time the threshold is reached.</summary>
    internal void HoldAcknowledgement() => _holdAcknowledgement = true;

    /// <summary>
    /// Ends a hold. One acknowledgement covers the packets taken since the last one, once as many are waiting as the threshold asks.
    /// Fewer than that stay pending under the deadline the first of them set.
    /// </summary>
    internal void ReleaseAcknowledgement()
    {
        if (!_holdAcknowledgement)
        {
            return;
        }

        _holdAcknowledgement = false;
        if (_applicationUnacked >= AckThreshold() && !IsClosed)
        {
            StageAck(QuicPacketKind.OneRtt);
        }
    }

    internal void SendDueAcknowledgement(DateTimeOffset now)
    {
        if (_applicationAckDeadline is DateTimeOffset due && now >= due)
        {
            StageAck(QuicPacketKind.OneRtt);

            // A deadline that outlives a refused acknowledgement would make the timer loop spin.
            _applicationAckDeadline = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AcknowledgementSent(QuicPacketKind kind)
    {
        if (kind == QuicPacketKind.OneRtt)
        {
            _applicationUnacked = 0;
            _applicationAckDeadline = null;
        }
    }

    // The ACK frame for the 1-RTT space with the delay since the largest packet arrived, or 0 when there is nothing to say.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int WriteApplicationAck(Span<byte> frame)
    {
        Span<QuicAckRange> ranges = _ackRanges;
        int rangeCount = _acksApplication.Fill(ranges, out ulong largest);
        if (rangeCount == 0)
        {
            return 0;
        }

        var ack = new QuicFrame
        {
            Kind = QuicFrameKind.Ack,
            LargestAcknowledged = largest,
            AckDelay = AckDelayUnits(),
            AckRangeCount = rangeCount,
        };
        return QuicFrameWriter.Write(in ack, ranges, frame);
    }

    // The peer's ack_delay_exponent is the default of 3, so one unit is 8 microseconds, or 80 ticks.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ulong AckDelayUnits()
    {
        if (_applicationUnacked == 0 || _applicationLargestAt == default || _now <= _applicationLargestAt)
        {
            return 0;
        }

        long ticks = (_now - _applicationLargestAt).Ticks;
        long units = ticks / 80;
        long cap = (long)(QuicLossRecovery.MaxAckDelay.Ticks / 80);
        return (ulong)(units > cap ? cap : units);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void StageAck(QuicPacketKind kind)
    {
        QuicPacketProtector? protector = Protector(kind, send: true);
        if (protector is null)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
        int written;
        if (kind == QuicPacketKind.OneRtt)
        {
            written = WriteApplicationAck(frame);
        }
        else
        {
            Span<QuicAckRange> ranges = _ackRanges;
            int rangeCount = Acks(kind).Fill(ranges, out ulong largest);
            if (rangeCount == 0)
            {
                return;
            }

            var ack = new QuicFrame
            {
                Kind = QuicFrameKind.Ack,
                LargestAcknowledged = largest,
                AckRangeCount = rangeCount,
            };
            written = QuicFrameWriter.Write(in ack, ranges, frame);
        }

        if (written > 0)
        {
            SealAndStage(kind, protector, frame[..written], 0, countCongestion: false);
            AcknowledgementSent(kind);
        }

        // The peer repeats an Initial when the ServerHello is lost. Answer that repeat immediately.
        // Waiting for the doubled probe timeout lets a 5s idle timer win.
        if (kind == QuicPacketKind.Initial && _loss.TryOldestPayload(0, out QuicPacketKind carried, out byte[] flight, out int flightLength))
        {
            // Another copy on every repeated Initial. It must not occupy the congestion window,
            // or the file stays queued behind copies the peer will never acknowledge.
            Retransmit(carried, flight, flightLength, countCongestion: false);
        }
    }

    private void InstallInitial(ReadOnlySpan<byte> destinationId, bool clientSend)
    {
        _initialSend?.Dispose();
        _initialRecv?.Dispose();
        _initialSend = QuicPacketProtector.FromInitial(destinationId, clientSend);
        _initialRecv = QuicPacketProtector.FromInitial(destinationId, !clientSend);
    }

    private void AcceptRetry(ReadOnlySpan<byte> datagram)
    {
        if (_retryAccepted || _peerSourceId is not null || datagram.Length < 23 || BinaryPrimitives.ReadUInt32BigEndian(datagram[1..]) != 1)
        {
            return;
        }

        int destinationLength = datagram[5];
        if (destinationLength != _localId.Length || !datagram.Slice(6, destinationLength).SequenceEqual(_localId))
        {
            return;
        }

        int sourceIndex = 6 + destinationLength;
        if (datagram.Length <= sourceIndex)
        {
            return;
        }

        int sourceLength = datagram[sourceIndex];
        int sourceOffset = sourceIndex + 1;
        if (sourceLength is < 1 or > QuicDatagramReader.MaxConnectionIdLength || datagram.Length < sourceOffset + sourceLength + 16)
        {
            return;
        }

        if (!QuicRetry.TryVerify(_originalDestinationId, datagram))
        {
            return;
        }

        _retryAccepted = true;
        int tokenStart = sourceOffset + sourceLength;
        _initialToken = datagram[tokenStart..^16].ToArray();
        _remoteId = datagram.Slice(sourceOffset, sourceLength).ToArray();
        _ids.AddPeer(_remoteId);
        InstallInitial(_remoteId, clientSend: true);
        _replayInitial.Reset();
        _pnInitial = 0;
        _loss.DiscardInitial();
        if (_initialFlight is not null && _initialSend is not null)
        {
            SealAndStage(QuicPacketKind.Initial, _initialSend, _initialFlight, 1200, probe: true);
        }
    }

    private void SendRetry()
    {
        if (_peerSourceId is null)
        {
            return;
        }

        byte[] source = new byte[8];
        RandomNumberGenerator.Fill(source);
        int body = 6 + _peerSourceId.Length + 1 + source.Length + _retryToken.Length;
        byte[] packet = new byte[body + 16];
        packet[0] = 0xF0;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(1), 1);
        int at = 5;
        packet[at++] = (byte)_peerSourceId.Length;
        _peerSourceId.CopyTo(packet.AsSpan(at));
        at += _peerSourceId.Length;
        packet[at++] = (byte)source.Length;
        source.CopyTo(packet.AsSpan(at));
        at += source.Length;
        _retryToken.CopyTo(packet.AsSpan(at));
        if (!QuicRetry.TryWriteTag(_originalDestinationId, packet.AsSpan(0, body), packet.AsSpan(body)))
        {
            return;
        }

        TryStageTransmit(_path, packet);
        _expectedRetryToken = _retryToken;
        _retryArmed = false;
        _ids.AddIssued(source);
        InstallInitial(source, clientSend: false);
        _replayInitial.Reset();
        _pnInitial = 0;
        _loss.DiscardInitial();
    }

    private void DrainReset()
    {
        if (ClosedByStatelessReset)
        {
            return;
        }

        IsClosed = true;
        ClosedByStatelessReset = true;
        ReleaseStaged();
    }

    private void StageRetire(ulong sequence)
    {
        if (_applicationSend is null)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[16];
        var written = new QuicFrame { Kind = QuicFrameKind.RetireConnectionId, Sequence = sequence };
        int count = QuicFrameWriter.Write(in written, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0);
        }
    }

    private void StagePathResponse(ReadOnlySpan<byte> data)
    {
        if (data.Length != 8 || _applicationSend is null)
        {
            return;
        }

        byte[] copy = data.ToArray();
        Span<byte> frame = stackalloc byte[16];
        var written = new QuicFrame { Kind = QuicFrameKind.PathResponse, Data = copy };
        int count = QuicFrameWriter.Write(in written, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0);
        }
    }

    private bool MatchesChallenge(ReadOnlySpan<byte> data)
    {
        bool match = false;
        for (int i = 0; i < _challenges.Count; i++)
        {
            if (!_challenges[i].Path.Equals(_path))
            {
                continue;
            }

            match |= CryptographicOperations.FixedTimeEquals(_challenges[i].Data, data);
        }

        if (!match)
        {
            return false;
        }

        for (int i = _challenges.Count - 1; i >= 0; i--)
        {
            if (_challenges[i].Path.Equals(_path) && CryptographicOperations.FixedTimeEquals(_challenges[i].Data, data))
            {
                _challenges.RemoveAt(i);
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private byte[] DestinationId()
    {
        if (!_client)
        {
            return _peerSourceId ?? [];
        }

        return _ids.ActivePeer() ?? _peerSourceId ?? _remoteId;
    }

    private static bool Same(byte[]? value, byte[]? expected)
    {
        return value is not null && expected is not null && value.AsSpan().SequenceEqual(expected);
    }

    private static ulong CryptoError(byte alert) => 0x0100UL + alert;
}
