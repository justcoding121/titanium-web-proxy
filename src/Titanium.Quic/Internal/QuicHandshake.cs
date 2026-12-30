using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.InteropServices;
using Titanium.Tls;

namespace Titanium.Quic;

internal sealed partial class QuicConnectionCore : IDisposable
{
    // A TLS 1.3 traffic secret is 48 bytes under SHA-384, the longest a suite gives.
    private readonly byte[] _secretScratch = new byte[48];

    private readonly QuicLossRecovery _loss;

    private readonly QuicDatagramInbox _datagrams = new();

    private ulong _localMaxDatagramFrameSize;

    private ulong _peerMaxDatagramFrameSize;

    // RFC 9000 sections 18.2 and 19.3: Initial and Handshake ACK Delay uses exponent 3 until the peer's
    // ack_delay_exponent is known. 1-RTT ACK Delay uses the peer's value. The default is 3.
    private ulong _peerAckDelayExponent = 3;

    /// <summary>Test hook. The next 1-RTT ACK writes this delay in units, then clears the hook.</summary>
    internal ulong ForceAckDelayUnitsForTest;

    private int _datagramPacketBudget;

    internal QuicConnectionCore()
        : this(new QuicCubic())
    {
    }

    internal QuicConnectionCore(ICongestionController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        _flow = new QuicFlow(_buffers);
        _loss = new QuicLossRecovery(controller, _buffers);
    }

    private DateTimeOffset _now;

    private TlsEngine? _engine;

    private RemoteCertificateValidationCallback? _validateServerCertificate;

    private X509RevocationMode _revocationMode = X509RevocationMode.NoCheck;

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

    private readonly QuicFlow _flow;

    // One scratch for the ACK ranges of every frame in a payload. A fresh array per datagram put
    // 1 KiB on the heap for each packet a bulk transfer received.
    private readonly QuicAckRange[] _frameRanges = new QuicAckRange[QuicFrameReader.MaxAckRanges];

    private readonly QuicAckRange[] _ackRanges = new QuicAckRange[QuicFrameReader.MaxAckRanges];

    private readonly QuicPathMtu _mtu = new();

    // One frame scratch per connection. StageReady used to rent and wipe a buffer on every packet.
    private byte[]? _stageScratch;

    private int _stageScratchBusy;

    // While the owning one-thread loop is inside a turn, stream writes queue bytes and leave packing to the
    // end-of-turn flush. Staging after every write sealed one tiny packet per STREAM frame (HEADERS, then DATA)
    // before the rest of the turn's streams had queued anything.
    /// <summary>True while writes queue stream bytes without sealing packets. The owning loop sets this for the turn.</summary>
    internal bool HoldStaging { get; set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void StageReadyUnlessHeld()
    {
        if (!HoldStaging)
        {
            StageReady();
        }
    }

    // Scratch spans for sealing one compact STREAM packet. Allocated once per connection; never grown past 16.
    private readonly QuicPlaintextSpan[] _compactSealSpans = new QuicPlaintextSpan[16];

    private ulong? _probeNumber;

    private readonly List<(PathInfo Path, byte[] Data)> _challenges = [];

    private byte[] _localId = [];

    private byte[] _remoteId = [];

    private byte[] _originalDestinationId = [];

    private byte[] _initialToken = [];

    private byte[]? _clientHelloCrypto;

    private byte[]? _expectedRetryToken;

    private byte[]? _peerSourceId;

    private bool _retryArmed;

    private bool _retryAccepted;

    private byte[] _retryToken = [];

    private PathInfo _path;

    private bool _hasPath;

    // Listener short-header match already knows the destination CID length. Zero falls back to LongestOwnedPrefix.
    private int _locateCidLength;

    private bool _deferIdleArm;

    private bool _batchPeerPacket;

    private bool _peerAbortNoted;

    private bool _client;

    private bool _limitAmplification = true;

    private bool _parametersChecked;

    private bool _disposed;

    private bool _closedResourcesReleased;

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

    // In-order 1-RTT packets are acknowledged every second ack-eliciting packet.
    private const int AckEveryPackets = 2;

    // Optional wider threshold. Off unless configured, and ignored when a fingerprint profile is set.
    // After a gap the threshold returns to AckEveryPackets until AckRunToRestore in-order packets have passed.
    private const int AckEveryPacketsExperiment = 4;

    private const int AckRunToRestore = 64;

    /// <summary>True when in-order packets are acknowledged every fourth packet.</summary>
    internal bool AcknowledgeEveryFourthInOrderPacket { get; private set; }

    /// <summary>Applies the acknowledgement option. A fingerprint profile keeps the default policy.</summary>
    /// <param name="requested">Whether every-fourth acknowledgement was requested.</param>
    /// <param name="fingerprintProfileConfigured">Whether the connection options carry a fingerprint profile.</param>
    internal void ConfigureAcknowledgementExperiment(bool requested, bool fingerprintProfileConfigured) =>
        AcknowledgeEveryFourthInOrderPacket = requested && !fingerprintProfileConfigured;

    // Application-space acknowledgements are held back: the first packets wait for the threshold above, for
    // the next 1-RTT packet this endpoint sends, or for the delay below, whichever comes first.
    private int _applicationUnacked;

    // Set when MAX_DATA / MAX_STREAM_DATA was just queued. The listener flush must not wait out max_ack_delay.
    private bool _flowCreditPending;

    // Stream payload received since the last sealed 1-RTT acknowledgement. A peer whose upload passes this
    // is past a safe fraction of a small UDP send buffer, so the listener must not hold the acknowledgement.
    internal const int UploadPromptBytes = 4096;

    private int _uploadSinceAck;

    private bool _uploadFlowActive;

    // Set when a 1-RTT acknowledgement freed bytes in flight, or peer flow control made stream bytes ready.
    // The listener sends the next flight in this turn instead of waiting for the acknowledgement timer.
    private bool _sendRoomOpened;

    // In-order ack-eliciting 1-RTT packets since the last gap. A new connection starts at the restore count, so it starts at the full threshold.
    private int _applicationInOrderRun = AckRunToRestore;

    // Set by a receive loop that hands the core several datagrams before it sends: the packets then wait for the end of the
    // batch instead of staging an acknowledgement of their own, so the batch is acknowledged once.
    private bool _holdAcknowledgement;

    // Set when an out-of-order or duplicate 1-RTT packet must be acknowledged regardless of the threshold. Cleared only
    // when a packet carrying the acknowledgement is sealed.
    private bool _applicationAckImmediate;

    private DateTimeOffset? _applicationAckDeadline;

    private DateTimeOffset _applicationLargestAt;

    internal DateTimeOffset? AckDeadline => _applicationAckDeadline;

    /// <summary>Test hook. Ack-eliciting 1-RTT packets received since the last acknowledgement was sealed into a packet.</summary>
    internal int ApplicationUnacked => _applicationUnacked;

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

    /// <summary>
    /// True once the handshake is confirmed (RFC 9001 section 4.1.2): a server when its TLS handshake completes, a client
    /// when the peer's <c>HANDSHAKE_DONE</c> arrives. A path-MTU probe needs 1-RTT keys in both directions, so it waits for this.
    /// </summary>
    internal bool HandshakeConfirmed => _loss.HandshakeConfirmed;

    /// <summary>Live compact sent-packet records, for a test that asserts the ring returns to idle.</summary>
    internal int LiveCompactRecords => _loss.LiveCompactRecords;

    internal int CompactRingCapacity => _loss.CompactRingCapacity;

    internal byte? ReceivedStreamByte { get; private set; }

    internal bool CorruptNextHandshakePayload { get; set; }

    /// <summary>Test hook. 1 throws before an owned buffer is accepted, 2 after it is accepted.</summary>
    internal int SendStreamOwnedThrowForTest { get; set; }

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

    internal readonly struct ClientStartOptions
    {
        internal ReadOnlyMemory<byte> Token { get; init; }
        internal string? ServerName { get; init; }
        internal string[]? ApplicationProtocols { get; init; }
        internal TlsFingerprintProfile? FingerprintProfile { get; init; }
        internal IEntropySource? Entropy { get; init; }
        internal TlsAlgorithmPolicy AlgorithmPolicy { get; init; }
    }

    internal void StartClient(in PathInfo path, ReadOnlySpan<byte> localId, ReadOnlySpan<byte> remoteId, ReadOnlySpan<byte> transportParameters, ClientStartOptions options = default)
    {
        ReadOnlySpan<byte> token = options.Token.Span;
        string? serverName = options.ServerName;
        string[]? applicationProtocols = options.ApplicationProtocols;
        TlsFingerprintProfile? fingerprintProfile = options.FingerprintProfile;
        IEntropySource? entropy = options.Entropy;
        TlsAlgorithmPolicy algorithmPolicy = options.AlgorithmPolicy;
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
        bool offerEarly = _zeroRtt && fingerprintProfile is null;
        _engine = new TlsEngine(TlsRole.Client, entropy: entropy, serverName: string.IsNullOrEmpty(serverName) ? "localhost" : serverName, cache: _zeroRtt ? _sessionCache : null)
        {
            DatagramTransport = true,
            LocalTransportParameters = transportParameters.ToArray(),
            ApplicationProtocols = applicationProtocols,
            FingerprintProfile = fingerprintProfile,
            EnableEarlyData = offerEarly,
            EarlyDataReplay = offerEarly ? _earlyReplay : null,
            EarlyApplicationData = offerEarly ? _earlyPayload : null,
            RevocationMode = _revocationMode,
            AlgorithmPolicy = algorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly || FipsEnvironment.IsEnabled() ? TlsAlgorithmPolicy.FipsApprovedOnly : TlsAlgorithmPolicy.Default,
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

    internal void StartServer(ReadOnlySpan<byte> localId, X509Certificate2? certificate, ReadOnlySpan<byte> transportParameters, ReadOnlySpan<byte> originalDestinationId = default)
    {
        _localId = localId.ToArray();
        _originalDestinationId = originalDestinationId.IsEmpty ? localId.ToArray() : originalDestinationId.ToArray();
        _ids.AddIssued(localId);
        if (!originalDestinationId.IsEmpty && !originalDestinationId.SequenceEqual(localId))
        {
            _ids.AddOwnedExtra(originalDestinationId);
        }

        _certificate = certificate;
        InstallInitial(_originalDestinationId, clientSend: false);
        RememberLocalLimits(transportParameters, fromServer: true);
        _engine = new TlsEngine(TlsRole.Server)
        {
            DatagramTransport = true,
            LocalTransportParameters = transportParameters.ToArray(),
            EnableEarlyData = _zeroRtt,
            EarlyDataReplay = _zeroRtt ? _earlyReplay : null,
            RevocationMode = _revocationMode,
            AlgorithmPolicy = FipsEnvironment.IsEnabled() ? TlsAlgorithmPolicy.FipsApprovedOnly : TlsAlgorithmPolicy.Default,
        };
    }

    internal void ConfigureScidShardRouting(int shardIndex, int shardCount, byte mask) =>
        _ids.ConfigureShardRouting(shardIndex, shardCount, mask);

    internal void SendStreamByte(byte value)
    {
        if (!HandshakeComplete || IsClosed || !_hasPath || _applicationSend is null)
        {
            return;
        }

        SendStream(0, [value]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int SendStream(ulong streamId, ReadOnlySpan<byte> data, bool completeWrites = false)
    {
        if (!HandshakeComplete || IsClosed || !_hasPath || _applicationSend is null)
        {
            return 0;
        }

        if (data.IsEmpty)
        {
            // A completion with no payload has nothing to attach FIN to, so it takes the zero-length STREAM frame path.
            if (completeWrites)
            {
                FinishStream(streamId);
            }

            return 0;
        }

        // A completion ride-along is requested in the same queue call, so the last byte of the payload leaves with FIN set in a
        // single STREAM frame in a single packet. The two-call form (WriteAsync then CompleteWritesAsync) sealed a data packet
        // and then a second zero-length STREAM-only packet for the FIN, which doubled the datagrams per request on every
        // request/response exchange.
        int queued = _flow.Queue(streamId, data, out _, finish: completeWrites);

        // StageReady packs every stream that is ready into each packet, so bytes another stream queued before this call share the
        // packet this call stages instead of sealing one of their own. A held turn skips this and packs once at flush.
        StageReadyUnlessHeld();
        return queued;
    }

    /// <summary>
    /// Same as <see cref="SendStream(ulong, ReadOnlySpan{byte}, bool)"/> for a buffer copied outside the connection gate.
    /// Takes ownership of <paramref name="rented"/> on every path.
    /// </summary>
    internal int SendStreamOwned(ulong streamId, byte[] rented, int length, bool completeWrites = false) =>
        SendStreamOwned(streamId, rented, 0, length, completeWrites, null);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int SendStreamOwned(ulong streamId, byte[] rented, int offset, int length, bool completeWrites = false, Action<byte[]>? returner = null)
    {
        bool handled = false;
        try
        {
            return SendStreamOwnedCore(streamId, rented, offset, length, completeWrites, returner, out handled);
        }
        catch
        {
            if (!handled)
            {
                ReturnOwned(rented, returner);
            }

            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int SendStreamOwnedCore(ulong streamId, byte[] rented, int offset, int length, bool completeWrites, Action<byte[]>? returner, out bool handled)
    {
        handled = false;
        if (!HandshakeComplete || IsClosed || !_hasPath || _applicationSend is null)
        {
            handled = true;
            ReturnOwned(rented, returner);
            return 0;
        }

        if (length <= 0)
        {
            handled = true;
            ReturnOwned(rented, returner);
            if (completeWrites)
            {
                FinishStream(streamId);
            }

            return 0;
        }

        if (SendStreamOwnedThrowForTest == 1)
        {
            throw new InvalidOperationException("owned send failed before acceptance");
        }

        int queued = _flow.QueueOwned(streamId, rented, offset, length, out _, finish: completeWrites, returner);
        handled = true;
        if (SendStreamOwnedThrowForTest == 2)
        {
            throw new InvalidOperationException("owned send failed after acceptance");
        }

        StageReadyUnlessHeld();
        return queued;
    }

    private void ReturnOwned(byte[] rented, Action<byte[]>? returner)
    {
        if (returner is not null)
        {
            returner(rented);
            return;
        }

        _buffers.ReturnStream(rented);
    }

    /// <summary>
    /// Copies stream bytes into the send buffer without sealing a packet. The connection actor queues every dirty stream,
    /// then one <see cref="StageReady"/> packs them. Sealing here would close the packet before the other streams arrived.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int QueueOutgoing(ulong streamId, ReadOnlySpan<byte> data, bool completeWrites = false)
    {
        if (!HandshakeComplete || IsClosed || !_hasPath || _applicationSend is null || data.IsEmpty)
        {
            return 0;
        }

        return _flow.Queue(streamId, data, out _, finish: completeWrites);
    }

    /// <summary>Test hook. Queues bytes without staging them, so a test can stage several streams in one <c>StageReady</c> pass.</summary>
    internal int QueueStreamForTest(ulong streamId, ReadOnlySpan<byte> data) => _flow.Queue(streamId, data, out _);

    /// <summary>Test hook. Runs one packing pass over every stream that is ready.</summary>
    internal void StageAllReadyForTest() => StageReady();

    internal bool TryAllocateLocal(bool unidirectional, out ulong id) => _flow.TryAllocateLocal(unidirectional, out id);

    internal bool TryAllocateRemote(bool unidirectional, out ulong id) => _flow.TryAllocateRemote(unidirectional, out id);

    internal ulong LocalBidirectionalAllocated => _flow.LocalBidirectionalAllocated;

    internal void CatchUpLocalBidirectional(ulong claimed) => _flow.CatchUpLocalBidirectional(claimed);

    internal int CopyDelivered(ulong streamId, long offset, Span<byte> destination) => _flow.CopyDelivered(streamId, offset, destination);

    internal int AvailableDelivered(ulong streamId, long offset) => _flow.AvailableDelivered(streamId, offset);

    internal void PeekDelivery(ulong streamId, out int available, out bool fin, out bool reset) =>
        _flow.PeekDelivery(streamId, out available, out fin, out reset);

    internal int NewlyDelivered(ulong streamId) => _flow.NewlyDelivered(streamId);

    internal int TakeNewDelivery(ulong streamId, Span<byte> destination, out bool fin, out bool reset) =>
        _flow.TakeNewDelivery(streamId, destination, out fin, out reset);

    internal bool TryDequeuePeerOpened(out ulong streamId) => _flow.TryDequeuePeerOpened(out streamId);

    internal bool IsStreamReadClosed(ulong streamId, long offset) => _flow.IsStreamReadClosed(streamId, offset);

    internal bool TryGetPeerReset(ulong streamId, long offset, out long applicationError) =>
        _flow.TryGetPeerReset(streamId, offset, out applicationError);

    internal bool TryGetPeerStop(ulong streamId, out long applicationError) =>
        _flow.TryGetPeerStop(streamId, out applicationError);

    internal bool PeerResetSeen(ulong streamId) => _flow.PeerResetSeen(streamId);

    internal bool TryGetLocalReset(ulong streamId, out long applicationError) =>
        _flow.TryGetLocalReset(streamId, out applicationError);

    internal void NotePeerStopForTest(ulong streamId, long applicationError)
    {
        _flow.ForcePeerStopForTest(streamId, applicationError);
        _peerAbortNoted = true;
    }

    /// <summary>Takes the streams that became readable since the last drain. See `QuicFlow.DrainWake`.</summary>
    internal void DrainReadable(List<ulong> destination) => _flow.DrainWake(destination);

    /// <summary>Moves on every peer `MAX_STREAMS` that raised a limit. See `QuicFlow.PeerStreamCreditGeneration`.</summary>
    internal long PeerStreamCreditGeneration => _flow.PeerStreamCreditGeneration;

    internal void FastForwardReceiveForTest(ulong streamId, long offset, ulong ahead) => _flow.FastForwardReceiveForTest(streamId, offset, ahead);

    internal void FastForwardSendForTest(ulong streamId, long offset, ulong ahead) => _flow.FastForwardSendForTest(streamId, offset, ahead);

    internal int MaxStreamsBidiFramesSent { get; private set; }

    internal int MaxStreamsUniFramesSent { get; private set; }

    /// <summary>
    /// Control frames that are ready but not yet on the wire: <c>MAX_DATA</c>, <c>MAX_STREAM_DATA</c>, <c>MAX_STREAMS</c> and the
    /// connection-identifier and token frames. They are encoded here in order, and the next packet that
    /// <see cref="StageReady"/> fills copies as much as fits at the front, behind any pending acknowledgement, so a window update
    /// or a stream-count update rides an outgoing data packet instead of sealing a tiny packet of its own. A packet that is not
    /// sealed keeps the bytes queued.
    /// </summary>
    private readonly byte[] _controlFrames = new byte[1024];

    private int _controlLength;

    /// <summary>
    /// Encodes one control frame and queues it. This is where an update stops being a packet of its own: the frame leaves with the
    /// next data packet, or in one packet of its own when a drain runs and nothing else is ready.
    /// </summary>
    private bool QueueControlFrame(ReadOnlySpan<byte> encoded)
    {
        if (encoded.IsEmpty)
        {
            return false;
        }

        // The queue holds at most one packet's worth. When a frame does not fit, what is queued goes out in a packet of its own
        // first, so the queue can never grow with the number of retired streams.
        if (_controlLength + encoded.Length > _controlFrames.Length)
        {
            FlushControlFrames();
        }

        if (_controlLength + encoded.Length > _controlFrames.Length)
        {
            // A single frame larger than the whole queue. It goes out on its own rather than being dropped.
            return SealAndStage(QuicPacketKind.OneRtt, _applicationSend!, encoded, 0) > 0;
        }

        encoded.CopyTo(_controlFrames.AsSpan(_controlLength));
        _controlLength += encoded.Length;
        return true;
    }

    /// <summary>Seals the queued control frames into one packet, if any are queued and the 1-RTT keys are ready.</summary>
    private void FlushControlFrames()
    {
        if (_controlLength == 0 || _applicationSend is null || IsClosed)
        {
            return;
        }

        int length = _controlLength;
        ReadOnlySpan<byte> payload = _controlFrames.AsSpan(0, length);

        // A control packet is a ride for an acknowledgement that has not reached the standalone threshold yet. The frame is
        // reserved up front, the same way a stream packet does it: appending it after the control bytes can miss when the
        // datagram is already full, and that miss is a 58-byte ACK-only packet on the next threshold.
        Span<byte> ack = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
        int ackLength = _applicationUnacked > 0 ? WriteApplicationAck(ack) : 0;
        if (ackLength > 0 && !AcknowledgementFits(ackLength, length, 0))
        {
            ackLength = 0;
        }

        if (ackLength > 0)
        {
            Span<byte> combined = stackalloc byte[ackLength + length];
            ack[..ackLength].CopyTo(combined);
            payload.CopyTo(combined[ackLength..]);
            if (SealAndStage(QuicPacketKind.OneRtt, _applicationSend, combined, 0) > 0)
            {
                _controlLength = 0;
                AcknowledgementSent(QuicPacketKind.OneRtt);
            }

            return;
        }

        if (SealAndStage(QuicPacketKind.OneRtt, _applicationSend, payload, 0) > 0)
        {
            _controlLength = 0;
        }

        // On a refusal (a closed key limit, or a closed core) the bytes stay queued. Nothing is sent on a connection that is gone,
        // and a packet the window would not take is retried by the next drain. SealAndStage still rides a pending acknowledgement
        // when this packet did not reserve one.
    }

    internal ulong LastMaxStreamsBidiSent { get; private set; }

    internal ulong LastMaxStreamsUniSent { get; private set; }

    internal ulong PeerBidirectionalStreamLimit => _flow.PeerMaxBidirectional;

    internal ulong PeerInitialBidirectionalStreamLimit => _flow.PeerInitialBidirectional;

    internal ulong PeerUnidirectionalStreamLimit => _flow.PeerMaxUnidirectional;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void FinishStream(ulong streamId)
    {
        if (!HandshakeComplete || IsClosed || !_hasPath || _applicationSend is null)
        {
            return;
        }

        // A single-frame write (SendStream with completeWrites) already put FIN on the last byte of the payload, and the stream
        // records the closed send side or retires with that packet. A second, zero-length STREAM frame carrying FIN after the
        // final size is a FINAL_SIZE_ERROR to the peer, so a completion that follows such a write stages nothing.
        if (_flow.IsSendClosed(streamId))
        {
            return;
        }

        if (!_flow.TryFinishOffset(streamId, out ulong offset))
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

        // Both windows are encoded, then sealed below so the credit is not held for max_ack_delay.
        // Only the connection window is sent as MAX_DATA: the same call raises the stream window as MAX_STREAM_DATA.
        Span<byte> frame = stackalloc byte[32];
        var maxData = new QuicFrame { Kind = QuicFrameKind.MaxData, Limit = connectionLimit };
        int count = QuicFrameWriter.Write(in maxData, default, frame);
        if (count > 0)
        {
            QueueControlFrame(frame[..count]);
        }

        var maxStream = new QuicFrame { Kind = QuicFrameKind.MaxStreamData, StreamId = streamId, Limit = streamLimit };
        count = QuicFrameWriter.Write(in maxStream, default, frame);
        if (count > 0)
        {
            QueueControlFrame(frame[..count]);
        }

        // Stream-count credit uses the same queue as the byte windows. A retirement raises the
        // cumulative limit; this queues that MAX_STREAMS behind the windows already queued.
        EmitPendingMaxStreams();
        // Seal the credit into a packet now. Leaving it queued behind a deferred acknowledgement
        // holds the peer for max_ack_delay while 64 streams wait on MAX_DATA.
        FlushControlFrames();
        _flowCreditPending = true;
    }

    /// <summary>True once, after flow-control credit was sealed, so the caller flushes it immediately.</summary>
    internal bool TakeFlowCreditPending()
    {
        if (!_flowCreditPending)
        {
            return false;
        }

        _flowCreditPending = false;
        return true;
    }

    /// <summary>True once, after an upload passed <see cref="UploadPromptBytes"/>, so the listener does not defer that acknowledgement.</summary>
    internal bool TakeUploadFlowActive()
    {
        if (!_uploadFlowActive)
        {
            return false;
        }

        _uploadFlowActive = false;
        return true;
    }

    /// <summary>True once, after an acknowledgement or a flow-control update opened room for another send flight.</summary>
    internal bool TakeSendRoomOpened()
    {
        if (!_sendRoomOpened)
        {
            return false;
        }

        _sendRoomOpened = false;
        return true;
    }

    private bool TryAppendPendingMaxStreams(ref StageCursor cursor)
    {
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
            int room = cursor.FrameRoom - cursor.PacketAt;
            if (count <= 0 || count > room)
            {
                return false;
            }

            if (cursor.Compact)
            {
                HoldCompact(ref cursor);
                UpgradeCompact(ref cursor);
            }

            frame[..count].CopyTo(cursor.Frame.AsSpan(cursor.FrameAt));
            cursor.Spans!.AddHeader(cursor.Frame, cursor.FrameAt, count);
            cursor.FrameAt += count;
            cursor.PacketAt += count;
            if (cursor.PacketAt > cursor.Dirty)
            {
                cursor.Dirty = cursor.PacketAt;
            }

            CommitMaxStreams(unidirectional, limit);
        }

        return true;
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
            if (count == 0 || !QueueControlFrame(frame[..count]))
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

    internal int StreamSendPending(ulong streamId) => _flow.StreamSendPending(streamId);

    internal int StreamSendUnsent(ulong streamId) => _flow.StreamSendUnsent(streamId);

    internal void GetStreamSendBacklog(ulong streamId, out int unsent, out int pending) =>
        _flow.GetStreamSendBacklog(streamId, out unsent, out pending);

    internal void CollectAcknowledgedSends() => _flow.CollectAcknowledgedSends();

    internal int StreamUnsent(ulong streamId) => _flow.StreamUnsent(streamId);

    internal void SetSendOffsetsForTest(ulong streamId, long framed, long end) => _flow.SetSendOffsetsForTest(streamId, framed, end);

    internal void SetUnsentForTest(ulong streamId, long unsent) => _flow.SetUnsentForTest(streamId, unsent);

    internal int ConnectionUnsent => _flow.ConnectionUnsent();

    internal int ConnectionUnsentWalk => _flow.ConnectionUnsentWalk();

    internal bool ShouldPauseWrite(ulong streamId, bool resume) => _flow.ShouldPauseWrite(streamId, resume);

    internal int ReceivedStreamLength => _flow.ReceivedCount;

    internal byte[] ReceivedStream => _flow.Received;

    /// <summary>The number of streams still in the flow table. A connection that reuses streams keeps this near its credit.</summary>
    internal int LiveStreamCount => _flow.LiveStreamCount;

    /// <summary>The number of streams that still owe send work.</summary>
    internal int SendingStreamCount => _flow.SendingStreamCount;

    internal int ResetsDelivered => _flow.ResetsDelivered;

    internal int StopsDelivered => _flow.StopsDelivered;

    /// <summary>Releases the connection's send, loss, flow, and buffer resources once a closed connection has drained its last close packet and holds no in-flight flight slices or aliased drain buffers.</summary>
    internal void ReleaseAfterClose()
    {
        if (!IsClosed || _stagedCount > 0 || _flightHolds > 0 || _drainedOwned.Count > 0)
        {
            return;
        }

        ReleaseClosedResources();
    }

    /// <summary>Releases pooled send buffers and the flight buffer when the connection is idle, so a reused connection can rent them again on its next send.</summary>
    internal void TrimIdle()
    {
        if (IsClosed || _stagedCount > 0 || _flightHolds > 0)
        {
            return;
        }

        if (_flight is not null)
        {
            ArrayPool<byte>.Shared.Return(_flight);
            _flight = null;
            _flightUsed = 0;
        }

        _buffers.TrimAll();
    }

    /// <summary>Test hook. True once <see cref="ReleaseAfterClose"/> or <see cref="Dispose"/> released the closed resources.</summary>
    internal bool ClosedResourcesReleasedForTest => _closedResourcesReleased;

    /// <summary>Test hook. True while the connection still holds its shared flight buffer.</summary>
    internal bool FlightBufferRetainedForTest => _flight is not null;

    private void ReleaseClosedResources()
    {
        if (_closedResourcesReleased)
        {
            return;
        }

        _closedResourcesReleased = true;
        ReleaseStaged();
        _loss.ReleaseRemaining();
        _flow.DiscardAfterClose();
        if (_flight is not null)
        {
            ArrayPool<byte>.Shared.Return(_flight);
            _flight = null;
            _flightUsed = 0;
        }

        if (_stageScratch is not null && Volatile.Read(ref _stageScratchBusy) == 0)
        {
            CryptographicOperations.ZeroMemory(_stageScratch);
            _buffers.Return(_stageScratch);
            _stageScratch = null;
        }

        _buffers.TrimAll();
    }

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
        ReleaseClosedResources();
        _flow.Discard();
        if (_stageScratch is not null)
        {
            CryptographicOperations.ZeroMemory(_stageScratch);
            _buffers.Return(_stageScratch);
            _stageScratch = null;
        }

        _buffers.TrimAll();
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
            int consumed = AcceptLocated(datagram);
            if (consumed < 0)
            {
                return;
            }

            datagram = datagram[consumed..];
        }
    }

    private int AcceptLocated(ReadOnlySpan<byte> datagram)
    {
        if (_client && datagram[0] == 0xF0)
        {
            AcceptRetry(datagram);
            return -1;
        }

        if (!TryLocate(datagram, out PacketLocation located))
        {
            if (_ids.MatchesReset(datagram))
            {
                DrainReset();
            }

            return -1;
        }

        return OpenAndTake(datagram, located);
    }

    private int OpenAndTake(ReadOnlySpan<byte> datagram, PacketLocation located)
    {
        QuicPacketKind kind = located.Kind;
        int packetLength = located.PacketLength;
        byte[] plain = OpenPlain(packetLength);
        if (!TryOpen(kind, datagram[..packetLength], located.PacketNumberOffset, plain, out ulong packetNumber, out int plainLength))
        {
            // The frame was decrypted but the replay window refused it: a duplicate or an old packet. An ack-eliciting
            // one still gets an acknowledgement, without applying its frames a second time.
            if (plainLength > 0 && _openError == 0 && kind == QuicPacketKind.OneRtt && HandshakeComplete && !IsClosed
                && HasAckElicitingFrame(plain.AsSpan(0, plainLength), kind))
            {
                AcknowledgeEliciting(kind, inOrder: false, newLargest: false);
            }

            return RejectUnopened(datagram, packetLength);
        }

        if (StopForInitialToken(datagram, kind, located))
        {
            return -1;
        }

        if (kind == QuicPacketKind.Handshake || (kind == QuicPacketKind.OneRtt && _sawInitialPath && _path.Equals(_initialPath)))
        {
            MarkAddressValidated(_path);
        }

        if (kind == QuicPacketKind.ZeroRtt)
        {
            return TakeZeroRtt(datagram, packetLength, plain, plainLength);
        }

        TakeOrHold(kind, packetNumber, plain, plainLength);
        if (packetLength >= datagram.Length)
        {
            return -1;
        }

        return packetLength;
    }

    private int RejectUnopened(ReadOnlySpan<byte> datagram, int packetLength)
    {
        if (_openError != 0)
        {
            MarkClosed(_openError, send: true);
            return -1;
        }

        if (packetLength < datagram.Length)
        {
            return packetLength;
        }

        if (_ids.MatchesReset(datagram))
        {
            DrainReset();
        }

        return -1;
    }

    private bool StopForInitialToken(ReadOnlySpan<byte> datagram, QuicPacketKind kind, PacketLocation located)
    {
        if (kind == QuicPacketKind.Initial && _peerSourceId is null)
        {
            _peerSourceId = datagram.Slice(located.SourceOffset, located.SourceLength).ToArray();
            _ids.AddPeer(_peerSourceId);
        }

        if (kind == QuicPacketKind.Initial && _retryArmed && located.TokenLength == 0)
        {
            SendRetry();
            return true;
        }

        if (!AcceptInitialToken(datagram, kind, located))
        {
            return true;
        }

        if (kind == QuicPacketKind.Initial && !_sawInitialPath)
        {
            _initialPath = _path;
            _sawInitialPath = true;
        }

        return false;
    }

    private bool AcceptInitialToken(ReadOnlySpan<byte> datagram, QuicPacketKind kind, PacketLocation located)
    {
        if (kind != QuicPacketKind.Initial || _expectedRetryToken is null)
        {
            return true;
        }

        ReadOnlySpan<byte> token = datagram.Slice(located.TokenOffset, located.TokenLength);
        if (token.Length != _expectedRetryToken.Length || !CryptographicOperations.FixedTimeEquals(token, _expectedRetryToken))
        {
            return false;
        }

        ReceivedInitialToken = token.ToArray();
        _expectedRetryToken = null;
        return true;
    }

    private int TakeZeroRtt(ReadOnlySpan<byte> datagram, int packetLength, byte[] plain, int plainLength)
    {
        TakePayload(QuicPacketKind.ZeroRtt, plain.AsSpan(0, plainLength));
        if (!IsClosed)
        {
            NotePeerPacket();
        }

        if (packetLength >= datagram.Length)
        {
            return -1;
        }

        return packetLength;
    }

    private void TakeOrHold(QuicPacketKind kind, ulong packetNumber, byte[] plain, int plainLength)
    {
        bool hold = kind == QuicPacketKind.OneRtt && !HandshakeComplete;
        if (hold && _heldApplication.Count >= HeldApplicationLimit)
        {
            if (!IsClosed)
            {
                NotePeerPacket();
            }

            return;
        }

        AcceptPacketPayload(kind, packetNumber, plain, plainLength, hold);
        if (!IsClosed)
        {
            NotePeerPacket();
        }
    }

    private void AcceptPacketPayload(QuicPacketKind kind, ulong packetNumber, byte[] plain, int plainLength, bool hold)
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
            return;
        }

        bool eliciting = TakePayload(kind, plain.AsSpan(0, plainLength));
        if (eliciting && !IsClosed)
        {
            AcknowledgeEliciting(kind, inOrder, newLargest);
        }
    }

    private readonly struct PacketLocation
    {
        internal readonly QuicPacketKind Kind;
        internal readonly int PacketLength;
        internal readonly int PacketNumberOffset;
        internal readonly int SourceOffset;
        internal readonly int SourceLength;
        internal readonly int TokenOffset;
        internal readonly int TokenLength;

        internal PacketLocation(QuicPacketKind kind, int packetLength, int packetNumberOffset, int sourceOffset, int sourceLength, int tokenOffset, int tokenLength)
        {
            Kind = kind;
            PacketLength = packetLength;
            PacketNumberOffset = packetNumberOffset;
            SourceOffset = sourceOffset;
            SourceLength = sourceLength;
            TokenOffset = tokenOffset;
            TokenLength = tokenLength;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TryLocate(ReadOnlySpan<byte> datagram, out PacketLocation located)
    {
        if ((datagram[0] & 0x40) == 0)
        {
            located = default;
            return false;
        }

        if ((datagram[0] & 0x80) == 0)
        {
            return TryLocateShort(datagram, out located);
        }

        return TryLocateLong(datagram, out located);
    }

    private bool TryLocateShort(ReadOnlySpan<byte> datagram, out PacketLocation located)
    {
        located = default;
        int cidLength = _locateCidLength;
        if (cidLength <= 0)
        {
            byte[]? owned = _ids.LongestOwnedPrefix(datagram[1..]);
            if (owned is null)
            {
                return false;
            }

            cidLength = owned.Length;
        }
        else if (datagram.Length <= 1 + cidLength)
        {
            return false;
        }

        int packetNumberOffset = 1 + cidLength;
        if (datagram.Length <= packetNumberOffset)
        {
            return false;
        }

        located = new PacketLocation(QuicPacketKind.OneRtt, datagram.Length, packetNumberOffset, 0, 0, 0, 0);
        return true;
    }

    private bool TryLocateLong(ReadOnlySpan<byte> datagram, out PacketLocation located)
    {
        located = default;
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

        int sourceLength = datagram[sourceIndex];
        int sourceOffset = sourceIndex + 1;
        if (sourceLength > QuicDatagramReader.MaxConnectionIdLength || datagram.Length < sourceOffset + sourceLength)
        {
            return false;
        }

        return TryLocateLongBody(datagram, sourceOffset, sourceLength, out located);
    }

    private static bool TryLocateLongBody(ReadOnlySpan<byte> datagram, int sourceOffset, int sourceLength, out PacketLocation located)
    {
        located = default;
        int at = sourceOffset + sourceLength;
        QuicPacketKind kind = (QuicPacketKind)((datagram[0] >> 4) & 0x03);
        int tokenOffset = 0;
        int tokenLength = 0;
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
        else if (kind != QuicPacketKind.ZeroRtt && kind != QuicPacketKind.Handshake)
        {
            return false;
        }

        // 0-RTT is located even when this connection will not decrypt it. The length then skips the packet.
        // Refusing to locate it used to drop every coalesced packet behind it, including Handshake, so a
        // peer that offered a stale ticket never finished.

        if (!QuicVarInt.TryDecode(datagram[at..], out ulong bodyLength, out int lengthUsed)
            || bodyLength > (ulong)(datagram.Length - at - lengthUsed))
        {
            return false;
        }

        at += lengthUsed;
        int packetNumberOffset = at;
        int packetLength = at + (int)bodyLength;
        if (packetLength > datagram.Length)
        {
            return false;
        }

        located = new PacketLocation(kind, packetLength, packetNumberOffset, sourceOffset, sourceLength, tokenOffset, tokenLength);
        return true;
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
            // Probe timeout is only consumed when previous keys are live or a phase change promotes the next keys.
            TimeSpan probeTimeout = _keys.PreviousReceiveKeysLive ? _loss.CurrentProbeTimeout() : default;
            var context = new QuicKeyUpdate.ReceiveContext(packetNumberOffset, Largest(kind), _now, probeTimeout, _loss);
            if (!_keys.TryReceive(packet, plaintext, in context, out QuicKeyUpdate.ReceiveOpen opened))
            {
                _openError = opened.Error;
                packetNumber = 0;
                plaintextLength = 0;
                return false;
            }

            packetNumber = opened.PacketNumber;
            plaintextLength = opened.PlaintextLength;
            firstByte = opened.FirstByte;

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
    private bool HasAckElicitingFrame(ReadOnlySpan<byte> plaintext, QuicPacketKind kind)
    {
        var reader = new QuicFrameReader(plaintext, kind);
        Span<QuicAckRange> ranges = _frameRanges;
        while (reader.TryNext(ranges, out QuicFrame frame))
        {
            if (frame.Kind is not (QuicFrameKind.Ack or QuicFrameKind.Padding or QuicFrameKind.ConnectionClose))
            {
                return true;
            }
        }

        return false;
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

            if (!ApplyFrame(kind, in frame, ranges))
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

    private bool ApplyFrame(QuicPacketKind kind, in QuicFrame frame, Span<QuicAckRange> ranges)
    {
        switch (frame.Kind)
        {
            case QuicFrameKind.Ack:
                return ApplyAckFrame(kind, in frame, ranges);
            case QuicFrameKind.ConnectionClose:
                NotePeerClose(frame);
                MarkClosed(frame.ErrorCode, send: false);
                return false;
            case QuicFrameKind.Stream:
                return ApplyStreamFrame(kind, in frame);
            case QuicFrameKind.ResetStream:
                return ApplyResetFrame(in frame);
            case QuicFrameKind.StopSending:
                return ApplyStopSendingFrame(in frame);
            case QuicFrameKind.MaxData:
                _flow.RaiseSend(frame.Limit, null, null);
                NoteFlowControlRoom();
                StageReadyUnlessHeld();
                return true;
            case QuicFrameKind.MaxStreamData:
                return ApplyMaxStreamDataFrame(in frame);
            case QuicFrameKind.MaxStreams:
                return ApplyMaxStreamsFrame(in frame);
            case QuicFrameKind.NewConnectionId:
                return ApplyNewConnectionIdFrame(in frame);
            case QuicFrameKind.RetireConnectionId:
                return ApplyRetireConnectionIdFrame(in frame);
            case QuicFrameKind.NewToken:
                return ApplyNewTokenFrame(in frame);
            case QuicFrameKind.HandshakeDone:
                return ApplyHandshakeDoneFrame();
            case QuicFrameKind.PathChallenge:
                StagePathResponse(frame.Data);
                return true;
            case QuicFrameKind.PathResponse:
                return ApplyPathResponseFrame(in frame);
            case QuicFrameKind.Datagram:
                return AcceptFrameDatagram(in frame);
            case QuicFrameKind.Crypto:
                return TakeCrypto(kind, frame.Offset, frame.Data);
            default:
                return true;
        }
    }

    private bool ApplyAckFrame(QuicPacketKind kind, in QuicFrame frame, Span<QuicAckRange> ranges)
    {
        long flightBefore = _loss.BytesInFlight;
        int exponent = kind == QuicPacketKind.OneRtt ? (int)_peerAckDelayExponent : 3;
        TimeSpan delay = DecodeAckDelay(frame.AckDelay, exponent);
        if (!_loss.OnAck(kind, frame.LargestAcknowledged, delay, ranges, frame.AckRangeCount, _now, IsPathValidated(_path)))
        {
            MarkClosed(QuicFrameReader.ProtocolViolation, send: true);
            return false;
        }

        if (kind == QuicPacketKind.OneRtt && _loss.BytesInFlight < flightBefore)
        {
            _sendRoomOpened = true;
        }

        if (kind == QuicPacketKind.OneRtt && _keys is { Ready: true })
        {
            _keys.ObserveAcknowledgement(_now, _loss.LargestAcked(QuicPacketKind.OneRtt), _loss.CurrentProbeTimeout());
        }

        ObservePathMtu();
        RetransmitPending();
        _loss.Pending.Clear();
        StageReadyUnlessHeld();
        return true;
    }

    private void RetransmitPending()
    {
        foreach (QuicRetransmit item in _loss.Pending)
        {
            if (item.Compact)
            {
                QuicCompactSentRecord lost = item.Record;
                RetransmitCompact(in lost);
                if (item.ReleaseAfterSeal)
                {
                    item.Record.Buffer?.ReleaseRange(item.Record.Offset, item.Record.Length);
                }
            }
            else
            {
                Retransmit(item.Kind, item.Payload!);
                if (item.ReleaseAfterSeal)
                {
                    item.Payload!.Release(_buffers);
                }
            }
        }
    }

    private bool ApplyStreamFrame(QuicPacketKind kind, in QuicFrame frame)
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

        NoteUpload(frame.Data.Length);
        GrantUnreadCredit();
        ReceivedStreamByte ??= _flow.FirstDelivered;
        return true;
    }

    private void NoteUpload(int length)
    {
        if (length <= 0)
        {
            return;
        }

        int room = int.MaxValue - _uploadSinceAck;
        _uploadSinceAck = length >= room ? int.MaxValue : _uploadSinceAck + length;
        if (_uploadSinceAck >= UploadPromptBytes)
        {
            _uploadFlowActive = true;
        }
    }

    private void NoteFlowControlRoom()
    {
        if (_flow.HasReady())
        {
            _sendRoomOpened = true;
        }
    }

    private bool ApplyResetFrame(in QuicFrame frame)
    {
        if (!_flow.NoteReset(frame.StreamId, frame.Limit, frame.ErrorCode, out ulong error))
        {
            MarkClosed(error, send: true);
            return false;
        }

        GrantUnreadCredit();
        _peerAbortNoted = true;
        return true;
    }

    // Announces the connection window that came back from bytes no read will return: a reset or an abandoned stream.
    private void GrantUnreadCredit()
    {
        if (_applicationSend is null || !_flow.TryTakeUnreadCredit(out ulong connectionLimit))
        {
            return;
        }

        Span<byte> frame = stackalloc byte[16];
        var maxData = new QuicFrame { Kind = QuicFrameKind.MaxData, Limit = connectionLimit };
        int count = QuicFrameWriter.Write(in maxData, default, frame);
        if (count > 0)
        {
            QueueControlFrame(frame[..count]);
        }

        FlushControlFrames();
        _flowCreditPending = true;
    }

    private bool ApplyStopSendingFrame(in QuicFrame frame)
    {
        long appError = frame.ErrorCode > long.MaxValue ? 0 : (long)frame.ErrorCode;
        if (!_flow.NoteStopSending(frame.StreamId, appError, out ulong error))
        {
            MarkClosed(error, send: true);
            return false;
        }

        // RFC 9000 section 3.5: STOP_SENDING asks us to abandon the send side. MsQuic does not
        // finish QuicStream.DisposeAsync until that RESET_STREAM arrives (RemoteCloseAcked), so a
        // peer that aborts its read after a successful response waits forever if we only ACK.
        if (_flow.TryAbandonSend(frame.StreamId, out ulong finalSize))
        {
            ResetStream(frame.StreamId, appError, finalSize);
        }

        _peerAbortNoted = true;
        return true;
    }

    private bool ApplyMaxStreamDataFrame(in QuicFrame frame)
    {
        if (!_flow.RaiseSend(null, frame.StreamId, frame.Limit))
        {
            MarkClosed(QuicFlow.StreamStateError, send: true);
            return false;
        }

        NoteFlowControlRoom();
        StageReadyUnlessHeld();
        return true;
    }

    private bool ApplyMaxStreamsFrame(in QuicFrame frame)
    {
        if (!_flow.RaisePeerStreams(frame.Unidirectional, frame.Limit, out ulong error))
        {
            MarkClosed(error, send: true);
            return false;
        }

        return true;
    }

    private bool ApplyNewConnectionIdFrame(in QuicFrame frame)
    {
        var retire = new List<ulong>();
        if (!_ids.TryAddPeer(frame.Sequence, frame.RetirePriorTo, frame.Data, frame.Token, retire, out ulong error))
        {
            MarkClosed(error, send: true);
            return false;
        }

        if (retire.Count > 0)
        {
            ResealStagedForRetiredDestination();
        }

        foreach (ulong sequence in retire)
        {
            StageRetire(sequence);
        }

        return true;
    }

    /// <summary>
    /// Re-seals staged packets that were sealed with a peer connection ID that has just been retired.
    /// An exempt (ACK-only) packet can be sent after the RETIRE_CONNECTION_ID packet that retires its
    /// destination ID, and the peer answers a packet on a retired ID with a stateless reset.
    /// </summary>
    private void ResealStagedForRetiredDestination()
    {
        byte[]? active = _ids.ActivePeer();
        if (active is null)
        {
            return;
        }

        for (int i = 0; i < _stagedCount; i++)
        {
            int physical = StagedSlot(i);
            Staged staged = _staged[physical];
            if (staged.Buffer is null || staged.DestinationId is null || (staged.Payload is null && !staged.Compact))
            {
                continue;
            }

            if (staged.DestinationId.AsSpan().SequenceEqual(active) || !_ids.IsRetiredPeer(staged.DestinationId))
            {
                continue;
            }

            ResealStaged(physical, staged, active);
        }
    }

    private void ResealStaged(int physical, Staged staged, byte[] destinationId)
    {
        QuicPacketProtector? protector = Protector(staged.Kind, send: true);
        if (protector is null)
        {
            return;
        }

        if (staged.Kind == QuicPacketKind.OneRtt && _keys is { Ready: true } && _keys.SendPhase != staged.KeyPhase)
        {
            return;
        }

        ResealStagedCore(physical, staged, protector, destinationId);
    }

    private void ResealStagedCore(int physical, Staged staged, QuicPacketProtector protector, byte[] destinationId)
    {
        byte[] buffer = _buffers.Rent(staged.Length + 64);
        ReadOnlySpan<QuicPlaintextSpan> payload;
        byte[]? compactHeader = null;
        if (staged.Compact)
        {
            compactHeader = _buffers.Rent(QuicBufferCache.SmallBytes);
            int spanCount = FillCompactSealSpans(in staged.Record, compactHeader);
            if (spanCount <= 0)
            {
                _buffers.Return(compactHeader);
                _buffers.Return(buffer);
                return;
            }

            payload = _compactSealSpans.AsSpan(0, spanCount);
        }
        else
        {
            payload = staged.Payload!.Spans;
        }

        int written = SealResealedPacket(staged, protector, destinationId, buffer, payload);
        if (compactHeader is not null)
        {
            CryptographicOperations.ZeroMemory(compactHeader);
            _buffers.Return(compactHeader);
        }

        if (!CommitResealedPacket(physical, staged, buffer, written, protector, destinationId))
        {
            _buffers.Return(buffer);
        }
    }

    private int SealResealedPacket(Staged staged, QuicPacketProtector protector, byte[] destinationId, byte[] buffer, ReadOnlySpan<QuicPlaintextSpan> payload)
    {
        if (staged.Kind == QuicPacketKind.OneRtt)
        {
            return QuicPackets.SealShort(buffer, destinationId, staged.Number, payload, protector, staged.KeyPhase);
        }

        ReadOnlySpan<byte> token = staged.Kind == QuicPacketKind.Initial ? _initialToken : default;
        return QuicPackets.SealLong(buffer, staged.Kind, new QuicPackets.LongHeaderIds(destinationId, _localId, token), staged.Number, payload, protector, 0);
    }

    private bool CommitResealedPacket(int physical, Staged staged, byte[] buffer, int written, QuicPacketProtector protector, byte[] destinationId)
    {
        if (written == 0)
        {
            if (protector.SealFailed)
            {
                MarkClosed(0x01, send: true);
            }

            return false;
        }

        if (staged.Shared)
        {
            _stagedSharedCount--;
        }
        else if (staged.Buffer is not null)
        {
            _buffers.Return(staged.Buffer);
        }

        bool counts = staged.Track && !staged.Probe && !staged.Exempt;
        if (counts && !staged.Pmtu)
        {
            _stagedCountedBytes += written - staged.Length;
        }

        staged.Buffer = buffer;
        staged.Offset = 0;
        staged.Length = written;
        staged.Shared = false;
        staged.DestinationId = destinationId;
        _staged[physical] = staged;
        return true;
    }

    private bool ApplyRetireConnectionIdFrame(in QuicFrame frame)
    {
        if (!_ids.TryRetire(frame.Sequence, out ulong error))
        {
            MarkClosed(error, send: true);
            return false;
        }

        return true;
    }

    private bool ApplyNewTokenFrame(in QuicFrame frame)
    {
        if (!_client)
        {
            MarkClosed(QuicFrameReader.ProtocolViolation, send: true);
            return false;
        }

        IssuedNewToken = frame.Data.ToArray();
        return true;
    }

    private bool ApplyHandshakeDoneFrame()
    {
        if (!_client)
        {
            MarkClosed(QuicFrameReader.ProtocolViolation, send: true);
            return false;
        }

        _loss.HandshakeConfirmed = true;
        _loss.DiscardHandshake();
        return true;
    }

    private bool ApplyPathResponseFrame(in QuicFrame frame)
    {
        if (MatchesChallenge(frame.Data))
        {
            MarkAddressValidated(_path);
        }

        return true;
    }

    private bool TakeCrypto(QuicPacketKind kind, ulong offset, ReadOnlySpan<byte> data)
    {
        if (kind == QuicPacketKind.OneRtt)
        {
            return TakeOneRttCrypto(offset, data);
        }

        if (kind is not (QuicPacketKind.Initial or QuicPacketKind.Handshake) || _engine is null)
        {
            return true;
        }

        if (CryptoExceedsLimit(offset, data.Length))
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

        return AdvanceHandshakeCrypto(ready);
    }

    private bool TakeOneRttCrypto(ulong offset, ReadOnlySpan<byte> data)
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

    private static bool CryptoExceedsLimit(ulong offset, int length)
    {
        return offset > (ulong)HandshakeFraming.DefaultMaxMessageBytes
            || (ulong)length > (ulong)HandshakeFraming.DefaultMaxMessageBytes
            || offset + (ulong)length > (ulong)HandshakeFraming.DefaultMaxMessageBytes;
    }

    private bool AdvanceHandshakeCrypto(ReadOnlySpan<byte> ready)
    {
        var output = new TlsOutput();
        _engine!.AdvanceDatagram(ready, output);
        if (_engine.State == TlsEngineState.Closed)
        {
            MarkClosed(CryptoError(_engine.LastLocalAlert), send: true);
            return false;
        }

        bool hello = _engine.State == TlsEngineState.WaitClientHelloDecision;
        bool certificate = _engine.State == TlsEngineState.WaitCertificateDecision;
        if (hello || certificate)
        {
            CryptoResume resume = ResumeHelloOrCertificate(hello, output);
            if (resume == CryptoResume.Failed)
            {
                return false;
            }

            if (resume == CryptoResume.Done)
            {
                return true;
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

    private enum CryptoResume
    {
        Failed = 0,
        Done = 1,
        Continue = 2,
    }

    private CryptoResume ResumeHelloOrCertificate(bool hello, TlsOutput output)
    {
        if (!AcceptParameters())
        {
            return CryptoResume.Failed;
        }

        if (hello && _certificate is null)
        {
            PendingHello = true;
            return CryptoResume.Done;
        }

        if (hello)
        {
            _engine!.Resume(
                _ => new TlsServerSelection
                {
                    Certificate = _certificate!,
                    Tickets = _zeroRtt ? _tickets : null,
                },
                output);
        }
        else
        {
            // In-process cores pass no callback and accept the peer certificate, which is what the
            // handshake tests rely on. ConnectAsync always installs one, including the SslStream
            // default that rejects any policy error when the caller did not supply a callback.
            bool accepted = !_client || _validateServerCertificate is null || AcceptServerCertificate();
            _engine!.Resume(accepted, output);
            _engine.ReleaseServerCheck();
        }

        if (_engine.State == TlsEngineState.Closed)
        {
            MarkClosed(CryptoError(_engine.LastLocalAlert), send: true);
            return CryptoResume.Failed;
        }

        return CryptoResume.Continue;
    }

    internal void UseServerCertificateValidation(RemoteCertificateValidationCallback callback) =>
        _validateServerCertificate = callback;

    internal void UseRevocationMode(X509RevocationMode mode)
    {
        _revocationMode = mode;
        if (_engine is not null)
        {
            _engine.RevocationMode = mode;
        }
    }

    private bool AcceptServerCertificate()
    {
        try
        {
            TlsEngine engine = _engine!;
            return _validateServerCertificate!(
                this,
                engine.RemoteCertificate,
                engine.ServerChain,
                engine.ServerCertificateErrors);
        }
        catch (Exception)
        {
            // A throwing callback rejects the certificate, matching SslStream.
            return false;
        }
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
            _peerMaxDatagramFrameSize = parsed.MaxDatagramFrameSize;
            _peerAckDelayExponent = parsed.AckDelayExponent;
            // RFC 9000 section 18.2 declares max_ack_delay in milliseconds. Recovery clamps it, because a peer at either end
            // of the valid range either removes the allowance for an acknowledgement in flight or stretches every timer.
            _loss.SetPeerMaxAckDelay(TimeSpan.FromMilliseconds(parsed.MaxAckDelay));
            NotePeerIdle(parsed.MaxIdleTimeout);
            if (parsed.MaxUdpPayloadSize <= int.MaxValue)
            {
                _mtu.SetMaximum((int)parsed.MaxUdpPayloadSize);
            }
        }

        if (match)
        {
            if (_client && parsed.StatelessResetToken is byte[] token && _peerSourceId is not null)
            {
                _ids.RememberResetToken(_peerSourceId, token);
            }

            return true;
        }

        MarkClosed(QuicTransportParametersCodec.TransportParameterError, send: true);
        return false;
    }

    private void Emit(TlsOutput output)
    {
        InstallSecrets();
        StageEmitted(output);
        SendOfferedEarlyData();
        SendEarlyFallback();
    }

    private void StageEmitted(TlsOutput output)
    {
        for (int i = 0; i < output.SegmentCount && !IsClosed; i++)
        {
            (int level, int offset, int length) = output.Segment(i);
            ReadOnlySpan<byte> bytes = output.Bytes.Slice(offset, length);
            if (level == 0)
            {
                // RFC 9000 section 14.1: every UDP datagram carrying an ack-eliciting Initial packet is expanded to at
                // least 1200 bytes, from either endpoint, and not just the first one. A peer drops an undersized
                // datagram, so a hello split over several Initial packets would otherwise lose the tail of its
                // CRYPTO stream.
                StageCrypto(QuicPacketKind.Initial, _initialSend, ref _sentInitial, bytes, 1200, corrupt: false);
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
    }

    private void SendOfferedEarlyData()
    {
        if (!_client || !_zeroRtt || _zeroSend is null || _zeroRttSent || _engine is null || !_engine.OfferedEarlyData || _engine.EarlyOctetsSent <= 0)
        {
            return;
        }

        var early = new byte[_engine.EarlyOctetsSent];
        if (_engine.CopyEarlyApplicationData(early) == early.Length)
        {
            SendZeroRtt(early);
            _zeroRttSent = true;
        }
    }

    private void SendEarlyFallback()
    {
        if (!_client || !_zeroRtt || !HandshakeComplete || _earlyFallbackDone || _earlyPayload is not { Length: > 0 } || _engine is null)
        {
            return;
        }

        _earlyFallbackDone = true;
        if (_engine.EarlyDataAccepted)
        {
            _flow.FastForwardSendForTest(0, _engine.EarlyOctetsSent, 1 << 20);
            if (_engine.EarlyOctetsSent < _earlyPayload.Length)
            {
                SendStream(0, _earlyPayload.AsSpan(_engine.EarlyOctetsSent));
            }

            return;
        }

        // Rejected, or never offered because there was no ticket. Send the bytes once, after the handshake.
        SendStream(0, _earlyPayload);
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

        // A profile ClientHello with ECH GREASE, compress_certificate, and transport parameters is larger than
        // one Initial datagram (RFC 9000 section 14.1 keeps an Initial at or below the 1200-byte path ceiling
        // until a probe confirms more). A TLS handshake message is a byte stream on the CRYPTO stream, so it is
        // split across packets: each chunk carries its own stream offset (RFC 9000 section 19.6).
        int budget = CryptoPayloadBudget(kind);
        if (kind == QuicPacketKind.Initial && _client && cursor == 0)
        {
            // A Retry discards the Initial flight and asks for the whole ClientHello again, so the bytes are
            // kept here and re-staged across packets once the token arrives.
            _clientHelloCrypto = handshake.ToArray();
        }

        int offset = cursor;
        for (int sent = 0; sent < handshake.Length;)
        {
            int chunk = CryptoChunkLength(offset, handshake.Length - sent, budget);
            if (chunk <= 0)
            {
                return;
            }

            bool last = sent + chunk == handshake.Length;
            // RFC 9000 section 14.1: a datagram that carries an Initial packet is expanded to at least 1200 bytes,
            // and this endpoint seals one packet per datagram. So every Initial chunk carries the caller's floor,
            // not only the first: a peer discards an undersized datagram, which would drop the tail of a hello
            // split over several packets. A Handshake, 1-RTT, or 0-RTT caller passes zero and is not padded.
            if (!StageCryptoChunk(kind, protector, offset, handshake.Slice(sent, chunk), minimumDatagram, corrupt && last))
            {
                return;
            }

            sent += chunk;
            offset += chunk;
            cursor = offset;
        }
    }

    /// <summary>
    /// The plaintext a CRYPTO frame may occupy in one packet of <paramref name="kind"/> without the sealed
    /// datagram passing the confirmed path ceiling. The header, the packet number, and the AEAD tag are
    /// deducted, so what is left is room for the frame.
    /// </summary>
    private int CryptoPayloadBudget(QuicPacketKind kind)
    {
        if (kind == QuicPacketKind.OneRtt)
        {
            return Math.Max(0, _mtu.Ceiling - ShortPacketOverhead(DestinationId().Length));
        }

        // The long header is the first byte, the version, the two length-prefixed connection ids, the Initial
        // token (Initial only), the length field, the two-byte packet number, and the 16-byte AEAD tag. The
        // length field is taken at its widest so a chunk that fills the budget cannot grow the header past
        // the ceiling.
        int header = 7 + DestinationId().Length + _localId.Length + 2 + 2 + 16;
        if (kind == QuicPacketKind.Initial)
        {
            header += VarIntSize((ulong)_initialToken.Length) + _initialToken.Length;
        }

        int budget = _mtu.Ceiling - header;
        return budget > 2 ? budget : 0;
    }

    // The largest CRYPTO payload at this stream offset whose frame (type, offset, length, and data) fits the budget.
    private static int CryptoChunkLength(int offset, int remaining, int budget)
    {
        int chunk = Math.Min(remaining, budget - 1 - 1);
        while (chunk > 0)
        {
            int framed = 1 + VarIntSize((ulong)offset) + VarIntSize((ulong)chunk) + chunk;
            if (framed <= budget)
            {
                return chunk;
            }

            int shrink = framed - budget;
            chunk = Math.Min(chunk - shrink, chunk - 1);
        }

        return 0;
    }

    private bool StageCryptoChunk(QuicPacketKind kind, QuicPacketProtector protector, int offset, ReadOnlySpan<byte> data, int minimumDatagram, bool corrupt)
    {
        byte[] frame = ArrayPool<byte>.Shared.Rent(data.Length + 32);
        int used = 0;
        try
        {
            var crypto = new QuicFrame
            {
                Kind = QuicFrameKind.Crypto,
                Offset = (ulong)offset,
                Data = data,
            };
            int written = QuicFrameWriter.Write(in crypto, default, frame);
            if (written == 0)
            {
                return false;
            }

            used = written;
            Span<byte> payload = frame.AsSpan(0, written);
            if (corrupt)
            {
                payload[^1] ^= 0xFF;
                CorruptNextHandshakePayload = false;
            }

            return SealAndStage(kind, protector, payload, minimumDatagram) > 0;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame.AsSpan(0, used));
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    private void Retransmit(QuicPacketKind kind, QuicPlaintextSpans payload, bool countCongestion = true)
    {
        if (kind == QuicPacketKind.Handshake && _loss.HandshakeConfirmed)
        {
            return;
        }

        QuicPacketProtector? protector = Protector(kind, send: true);
        if (payload is null || protector is null || payload.TotalLength == 0 || !_hasPath || IsClosed)
        {
            return;
        }

        byte[] plaintext = payload.Assemble(_buffers);
        SealAndStage(kind, protector, plaintext.AsSpan(0, payload.TotalLength), kind == QuicPacketKind.Initial ? 1200 : 0, new SealExtras(probe: true, countCongestion: countCongestion), plaintext);
    }

    private void RetransmitCompact(in QuicCompactSentRecord record)
    {
        QuicPacketProtector? protector = Protector(QuicPacketKind.OneRtt, send: true);
        if (protector is null || record.Buffer is null || !_hasPath || IsClosed)
        {
            return;
        }

        int headerBudget = 16 * (StreamFrameHeaderMaximum);
        int need = record.Length + headerBudget;
        byte[] plaintext = _buffers.Rent(need);
        int written = WriteCompactPlaintext(in record, plaintext);
        if (written <= 0)
        {
            CryptographicOperations.ZeroMemory(plaintext.AsSpan(0, Math.Min(need, plaintext.Length)));
            _buffers.Return(plaintext);
            return;
        }

        SealAndStage(QuicPacketKind.OneRtt, protector, plaintext.AsSpan(0, written), 0, new SealExtras(probe: true), plaintext);
    }

    private static int WriteCompactPlaintext(in QuicCompactSentRecord record, Span<byte> destination)
    {
        QuicSendBuffer buffer = record.Buffer!;
        int written = 0;
        long at = record.Offset;
        int left = record.Length;
        if (left == 0)
        {
            var fin = new QuicFrame
            {
                Kind = QuicFrameKind.Stream,
                StreamId = record.StreamId,
                Offset = (ulong)at,
                HasLength = true,
                Fin = record.Fin,
            };
            return QuicFrameWriter.WriteStreamHeader(in fin, destination);
        }

        while (left > 0)
        {
            int chunk = Math.Min(left, buffer.UntilBlockEnd(at));
            bool last = left == chunk;
            var stream = new QuicFrame
            {
                Kind = QuicFrameKind.Stream,
                StreamId = record.StreamId,
                Offset = (ulong)at,
                HasLength = true,
                Fin = last && record.Fin,
                Data = buffer.Read(at, chunk),
            };
            int header = QuicFrameWriter.WriteStreamHeader(in stream, destination[written..]);
            if (header == 0 || written + header + chunk > destination.Length)
            {
                return 0;
            }

            written += header;
            buffer.CopyTo(at, destination.Slice(written, chunk));
            written += chunk;
            at += chunk;
            left -= chunk;
        }

        return written;
    }

    private readonly struct SealExtras
    {
        internal readonly bool Probe;
        internal readonly PathInfo? Path;
        internal readonly bool Pmtu;
        internal readonly bool CountCongestion;

        internal bool Riding { get; init; }

        internal readonly bool Unreliable;
        internal readonly bool Prepared;
        internal readonly bool KeyPhase;

        internal SealExtras(bool probe = false, PathInfo? path = null, bool pmtu = false, bool countCongestion = true, bool unreliable = false, bool prepared = false, bool keyPhase = false)
        {
            Probe = probe;
            Path = path;
            Pmtu = pmtu;
            CountCongestion = countCongestion;
            Unreliable = unreliable;
            Prepared = prepared;
            KeyPhase = keyPhase;
        }
    }

    private int SealAndStage(QuicPacketKind kind, QuicPacketProtector protector, ReadOnlySpan<byte> payload, int minimumDatagram)
        => SealAndStage(kind, protector, payload, minimumDatagram, new SealExtras(countCongestion: true));

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int SealAndStage(QuicPacketKind kind, QuicPacketProtector protector, ReadOnlySpan<byte> payload, int minimumDatagram, SealExtras extras, byte[]? ownedPayload = null)
    {
        // An adopted payload is already the retransmission copy, so an acknowledgement cannot be prepended to it
        // without a second copy. Leave the ride for a packet that is not adopted.
        if (ownedPayload is null && TryRideApplicationAck(kind, protector, payload, minimumDatagram, extras, out int ridden))
        {
            return ridden;
        }

        SealBuffer buffer = ReserveSealBuffer(kind, payload.Length, minimumDatagram, extras);
        try
        {
            byte[] copy;
            bool copyPooled;
            if (ownedPayload is not null)
            {
                copy = ownedPayload;
                copyPooled = true;
            }
            else
            {
                copy = QuicPayloadCopies.Copy(_buffers, payload, out copyPooled);
            }

            QuicPlaintextSpans retransmit = QuicPlaintextSpans.FromCopy(_buffers, copy, payload.Length, copyPooled);
            var single = new QuicPlaintextSpan(copy, 0, payload.Length, null, 0, null);
            int result = SealReserved(kind, protector, MemoryMarshal.CreateReadOnlySpan(ref single, 1), minimumDatagram, extras, ref buffer, new SealRequest { Retransmit = retransmit });
            if (result == 0)
            {
                // The span list was not adopted: a pre-seal failure left it holding plaintext. Release it exactly once.
                retransmit.Release(_buffers);
            }

            return result;
        }
        finally
        {
            // The sealed packet is ciphertext. The plaintext stays with the caller. A staged packet keeps its buffer.
            // The flight buffer is the connection's, shared by every direct packet, and is not returned here.
            if (!buffer.Shared && buffer.Packet is not null)
            {
                _buffers.Return(buffer.Packet);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int SealAndStageSpans(QuicPacketKind kind, QuicPacketProtector protector, QuicPlaintextSpans payload, int minimumDatagram, SealExtras extras, in OpenSslAesGcm.EncryptBatch batch)
    {
        SealBuffer buffer = ReserveSealBuffer(kind, payload.TotalLength, minimumDatagram, extras);
        try
        {
            int result = SealReserved(kind, protector, payload.Spans, minimumDatagram, extras, ref buffer, new SealRequest { Retransmit = payload, Batch = batch });
            if (result == 0)
            {
                payload.Release(_buffers);
            }

            return result;
        }
        finally
        {
            if (!buffer.Shared && buffer.Packet is not null)
            {
                _buffers.Return(buffer.Packet);
            }
        }
    }

    private readonly record struct SealBuffer
    {
        internal readonly byte[]? Packet;
        internal readonly bool Shared;
        internal readonly int FlightAt;

        internal SealBuffer(byte[]? packet, bool shared, int flightAt)
        {
            Packet = packet;
            Shared = shared;
            FlightAt = flightAt;
        }
    }

    [SkipLocalsInit]
    private bool TryRideApplicationAck(
        QuicPacketKind kind,
        QuicPacketProtector protector,
        ReadOnlySpan<byte> payload,
        int minimumDatagram,
        SealExtras extras,
        out int written)
    {
        written = 0;
        if (extras.Riding || kind != QuicPacketKind.OneRtt || extras.Pmtu || _applicationUnacked <= 0)
        {
            return false;
        }

        if (payload.Length != 0 && (payload[0] == 0x02 || payload[0] == 0x03))
        {
            return false;
        }

        // An in-order acknowledgement waits for the delay or for a packet to ride in. Every 1-RTT packet is that ride,
        // including a finish or a keepalive, so the peer is not held for MaxAckDelay while a packet is already going out.
        // A path-MTU probe stays the size it was built at. A payload that already starts with an ACK is left alone.
        // A ride that would pass the confirmed path maximum is left for a later packet. The send path does not
        // transmit a larger datagram, and the bytes of a full packet have already left the send buffer.
        Span<byte> ack = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
        int ackLength = WriteApplicationAck(ack);
        if (ackLength <= 0 || !AcknowledgementFits(ackLength, payload.Length, minimumDatagram))
        {
            return false;
        }

        int total = ackLength + payload.Length;
        byte[] joined = _buffers.Rent(total);
        try
        {
            ack[..ackLength].CopyTo(joined);
            payload.CopyTo(joined.AsSpan(ackLength));
            int ridden = SealAndStage(kind, protector, joined.AsSpan(0, total), minimumDatagram, new SealExtras(extras.Probe, extras.Path, false, extras.CountCongestion, extras.Unreliable) { Riding = true });
            if (ridden > 0)
            {
                AcknowledgementSent(QuicPacketKind.OneRtt);
                written = ridden;
                return true;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(joined.AsSpan(0, total));
            _buffers.Return(joined);
        }

        if (IsClosed)
        {
            return true;
        }

        return false;
    }

    private SealBuffer ReserveSealBuffer(QuicPacketKind kind, int payloadLength, int minimumDatagram, SealExtras extras)
    {
        if (CanSealDirect(kind, payloadLength, minimumDatagram, extras.Probe, extras.Path, extras.Pmtu, extras.CountCongestion)
            && TryReserveFlight(payloadLength, out byte[] flight, out int flightAt))
        {
            return new SealBuffer(flight, true, flightAt);
        }

        byte[] packet = _buffers.Rent(Math.Max(minimumDatagram, payloadLength) + 128 + _initialToken.Length);
        return new SealBuffer(packet, false, 0);
    }

    private readonly ref struct SealRequest
    {
        internal QuicPlaintextSpans? Retransmit { get; init; }
        internal OpenSslAesGcm.EncryptBatch Batch { get; init; }
        internal bool Compact { get; init; }
        internal QuicCompactSentRecord Record { get; init; }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private int SealReserved(
        QuicPacketKind kind,
        QuicPacketProtector protector,
        ReadOnlySpan<QuicPlaintextSpan> payload,
        int minimumDatagram,
        SealExtras extras,
        ref SealBuffer buffer,
        in SealRequest request)
    {
        ulong number = NextPacketNumber(kind);
        if (!extras.CountCongestion && ExemptOutrunsStagedData(number))
        {
            // Assigning this number and sending the exempt packet before the older staged
            // data would push the peer's replay window past those packets. Leave the number
            // unconsumed so a later drain can seal the acknowledgement once the data has moved.
            RewindShared(buffer);
            return 0;
        }

        bool keyPhase;
        if (!PrepareSealKeyPhase(kind, extras, ref protector, buffer, out keyPhase))
        {
            return 0;
        }

        byte[] packet = buffer.Packet!;
        Span<byte> sealDest = buffer.Shared ? packet.AsSpan(buffer.FlightAt) : packet;
        byte[] destinationId = _batchDestinationId ?? DestinationId();
        int written = kind == QuicPacketKind.OneRtt
            ? QuicPackets.SealShort(sealDest, destinationId, number, payload, protector, keyPhase, request.Batch)
            : QuicPackets.SealLong(sealDest, kind, new QuicPackets.LongHeaderIds(destinationId, _localId, _initialToken), number, payload, protector, minimumDatagram);
        if (written == 0)
        {
            if (buffer.Shared)
            {
                RewindFlight(buffer.FlightAt);
            }

            // A native seal failure zeros the packet and poisons the protector. The packet number is not
            // advanced, so a retry would reuse the nonce. Close instead of sealing again.
            if (protector.SealFailed)
            {
                MarkClosed(0x01, send: true);
            }

            return 0;
        }

        if (buffer.Shared)
        {
            CommitFlight(buffer.FlightAt, written);
        }

        var stage = new SealStage
        {
            Number = number,
            Written = written,
            DestinationId = destinationId,
            KeyPhase = keyPhase,
            Compact = request.Compact,
            Record = request.Record,
        };
        if (!StageSealed(kind, request.Retransmit, extras, ref buffer, in stage))
        {
            return 0;
        }

        AdvancePacketNumber(kind, number);
        if (kind == QuicPacketKind.OneRtt)
            _stageSeals++;
        return written;
    }

    private bool PrepareSealKeyPhase(QuicPacketKind kind, SealExtras extras, ref QuicPacketProtector protector, SealBuffer buffer, out bool keyPhase)
    {
        if (!extras.Prepared)
        {
            return TryPrepareOneRttSend(kind, ref protector, buffer, out keyPhase);
        }

        keyPhase = extras.KeyPhase;
        // The batch snapshot is valid only while this phase can still seal. Crossing the confidentiality
        // limit mid-batch must rotate keys or close, the same as the per-packet check.
        if (kind == QuicPacketKind.OneRtt && _keys is { Ready: true } && !_keys.CanSealOneMore()
            && !TryPrepareOneRttSend(kind, ref protector, buffer, out keyPhase))
        {
            return false;
        }

        if (_applicationSend is not null)
        {
            protector = _applicationSend;
        }

        return true;
    }

    private ulong NextPacketNumber(QuicPacketKind kind)
    {
        if (kind == QuicPacketKind.Handshake)
        {
            return _pnHandshake;
        }

        if (kind == QuicPacketKind.OneRtt)
        {
            return _pnApplication;
        }

        if (kind == QuicPacketKind.ZeroRtt)
        {
            return _pnZeroRtt;
        }

        return _pnInitial;
    }

    private bool TryPrepareOneRttSend(QuicPacketKind kind, ref QuicPacketProtector protector, SealBuffer buffer, out bool keyPhase)
    {
        keyPhase = false;
        if (kind != QuicPacketKind.OneRtt || _keys is not { Ready: true })
        {
            return true;
        }

        QuicKeyUpdate keys = _keys;

        if (!IsClosed)
        {
            if (!keys.PrepareSend(NextPacketNumber(kind), _now, _loss.LargestAcked(QuicPacketKind.OneRtt), _loss.HandshakeConfirmed, _loss.CurrentProbeTimeout(), out ulong limitError))
            {
                _aeadLimitClosed = true;
                RewindShared(buffer);
                MarkClosed(limitError, send: false);
                return false;
            }
        }
        else if (!keys.CanSealOneMore())
        {
            RewindShared(buffer);
            return false;
        }

        protector = keys.Send;
        _applicationSend = protector;
        keyPhase = keys.SendPhase;
        return true;
    }

    // Batch-level key/phase check: the clock, largest-acked, handshake-confirmed and probe-timeout inputs do not
    // change while one StageReady pass packs a batch of packets, so the check runs once per batch instead of per packet.
    private bool TryPrepareBatchSend(out QuicPacketProtector protector, out bool keyPhase)
    {
        protector = _applicationSend!;
        keyPhase = false;
        if (_keys is not { Ready: true })
        {
            return true;
        }

        QuicKeyUpdate keys = _keys;
        if (!IsClosed)
        {
            if (!keys.PrepareSend(NextPacketNumber(QuicPacketKind.OneRtt), _now, _loss.LargestAcked(QuicPacketKind.OneRtt), _loss.HandshakeConfirmed, _loss.CurrentProbeTimeout(), out ulong limitError))
            {
                _aeadLimitClosed = true;
                MarkClosed(limitError, send: false);
                return false;
            }
        }
        else if (!keys.CanSealOneMore())
        {
            return false;
        }

        protector = keys.Send;
        _applicationSend = protector;
        keyPhase = keys.SendPhase;
        return true;
    }

    private void RewindShared(SealBuffer buffer)
    {
        if (buffer.Shared)
        {
            RewindFlight(buffer.FlightAt);
        }
    }

    private readonly struct SealStage
    {
        internal ulong Number { get; init; }
        internal int Written { get; init; }
        internal byte[] DestinationId { get; init; }
        internal bool KeyPhase { get; init; }
        internal bool Compact { get; init; }
        internal QuicCompactSentRecord Record { get; init; }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private bool StageSealed(
        QuicPacketKind kind,
        QuicPlaintextSpans? retransmit,
        SealExtras extras,
        ref SealBuffer buffer,
        in SealStage stage)
    {
        var staged = new QuicConnectionCore.SealedPacket
        {
            Kind = kind,
            Number = stage.Number,
            Payload = retransmit,
            Compact = stage.Compact,
            Record = stage.Record,
            Probe = extras.Probe,
            Pmtu = extras.Pmtu,
            Exempt = !extras.CountCongestion,
            Unreliable = extras.Unreliable,
            Offset = buffer.FlightAt,
            Shared = buffer.Shared,
            DestinationId = stage.DestinationId,
            KeyPhase = stage.KeyPhase,
        };
        byte[] packet = buffer.Packet!;
        if (!TryStageSealed(extras.Path ?? _path, packet, stage.Written, in staged))
        {
            RewindShared(buffer);
            return false;
        }

        // The staged packet owns the span list from here.
        buffer = new SealBuffer(null, buffer.Shared, buffer.FlightAt);
        return true;
    }

    private void AdvancePacketNumber(QuicPacketKind kind, ulong number)
    {
        if (kind == QuicPacketKind.ZeroRtt)
        {
            _pnZeroRtt++;
            return;
        }

        if (kind == QuicPacketKind.Handshake)
        {
            _pnHandshake++;
            return;
        }

        if (kind == QuicPacketKind.OneRtt)
        {
            if (_keys is { Ready: true })
            {
                _keys.NoteSealed(number);
            }

            _pnApplication++;
            return;
        }

        _pnInitial++;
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
        if (!TryNegotiatedProtection(out QuicProtection protection))
        {
            // RFC 9001 section 5.1: only the three TLS 1.3 suites have QUIC key expansions. The engine refuses any
            // other suite during the handshake, so this guard only turns a future mismatch into a clean close.
            MarkClosed(QuicFrameReader.ProtocolViolation, send: false);
            return;
        }

        InstallHandshakeSecret(secret, protection, send: true);
        InstallHandshakeSecret(secret, protection, send: false);
        InstallApplicationSecret(secret, protection, send: true);
        InstallApplicationSecret(secret, protection, send: false);
        InstallZeroRttSecret(secret);
        CryptographicOperations.ZeroMemory(secret);
    }

    /// <summary>
    /// The packet protection the negotiated TLS suite needs. A handshake that has not selected a suite yet keeps the
    /// Initial protection.
    /// </summary>
    /// <param name="protection">The protection of the negotiated suite.</param>
    /// <returns>True when the selected suite is one QUIC can protect packets with.</returns>
    private bool TryNegotiatedProtection(out QuicProtection protection)
    {
        ushort suite = _engine?.SelectedCipher ?? 0;
        if (suite == 0)
        {
            protection = QuicProtection.Initial;
            return true;
        }

        return QuicProtection.TryFromCipherSuite(suite, out protection);
    }

    private void InstallHandshakeSecret(Span<byte> secret, in QuicProtection protection, bool send)
    {
        // The scratch is sized for the longest suite, so each secret is cut to the negotiated suite's hash length.
        // HKDF treats the whole span as the key, so trailing zeros would change every derived key.
        ReadOnlySpan<byte> exact = secret[..protection.HashLength];
        if (send)
        {
            if (_handshakeSend is null && Copy(application: false, client: _client, secret))
            {
                _handshakeSend = QuicPacketProtector.FromSecret(exact, protection, _engine?.AlgorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
            }

            return;
        }

        if (_handshakeRecv is null && Copy(application: false, client: !_client, secret))
        {
            _handshakeRecv = QuicPacketProtector.FromSecret(exact, protection, _engine?.AlgorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly);
        }
    }

    private void InstallApplicationSecret(Span<byte> secret, in QuicProtection protection, bool send)
    {
        ReadOnlySpan<byte> exact = secret[..protection.HashLength];
        if (send)
        {
            if (_applicationSend is null && Copy(application: true, client: _client, secret))
            {
                _keys ??= new QuicKeyUpdate();
                ApplyTestLimits();
                _keys.InstallSend(exact, protection);
                _applicationSend = _keys.Send;
            }

            return;
        }

        if (_applicationRecv is null && Copy(application: true, client: !_client, secret))
        {
            _keys ??= new QuicKeyUpdate();
            ApplyTestLimits();
            _keys.InstallRecv(exact, protection);
            _applicationRecv = _keys.Recv;
        }
    }

    private void InstallZeroRttSecret(Span<byte> secret)
    {
        if (!_zeroRtt || _engine is null || !_engine.TryCopyEarlyTrafficSecret(secret))
        {
            return;
        }

        // 0-RTT keys are always the resumed PSK's suite, and the only PSK a ticket can hold is AES-128-GCM-SHA256
        // (RFC 9001 section 4.6.1 and the ticket check in the client engine).
        QuicProtection early = QuicProtection.Initial;
        ReadOnlySpan<byte> exact = secret[..early.HashLength];

        if (_client && _zeroSend is null)
        {
            _zeroSend = QuicPacketProtector.FromSecret(exact, early, FipsEnvironment.IsEnabled());
        }

        if (!_client && _zeroRecv is null && _engine.EarlyDataAccepted)
        {
            _zeroRecv = QuicPacketProtector.FromSecret(exact, early, FipsEnvironment.IsEnabled());
        }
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
        if (HandshakeComplete)
        {
            ArmIdle(_now);
        }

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
        _datagrams.Cancel();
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
            if (!_zeroRtt)
            {
                return null;
            }

            return send ? _zeroSend : _zeroRecv;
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
                // The packet has already waited for the handshake, so it is acknowledged at once.
                AcknowledgeEliciting(QuicPacketKind.OneRtt, inOrder: false, newLargest: true);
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

    internal void IssueConnectionId(ulong retirePriorTo = 0)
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
            RetirePriorTo = retirePriorTo,
            Data = id,
            Token = token,
        };
        int count = QuicFrameWriter.Write(in written, default, frame);
        if (count > 0)
        {
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0);
        }
    }

    internal void RetireConnectionId(ulong sequence) => StageRetire(sequence);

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
        SealAndStage(QuicPacketKind.OneRtt, _applicationSend, body, 1200, new SealExtras(probe: true, path: path));
    }

    private void RememberLocalLimits(ReadOnlySpan<byte> encoded, bool fromServer)
    {
        if (QuicTransportParametersCodec.TryRead(encoded, fromServer, retryReceived: false, out QuicTransportParameters parsed, out _))
        {
            _flow.SetLocal(parsed, _client);
            _localMaxDatagramFrameSize = parsed.MaxDatagramFrameSize;
            _localIdleMs = parsed.MaxIdleTimeout;
            ArmIdle(_now);
        }
    }

    internal void ReportTunnelMaximum(int bytes) => _mtu.SetMaximum(bytes);

    /// <summary>True while a path-MTU probe is sent and not yet acknowledged or lost.</summary>
    internal bool PathMtuProbeInFlight => _mtu.InFlight;

    /// <summary>True when the path-MTU search has no size left to try.</summary>
    internal bool PathMtuSearchFinished => _mtu.Finished;

    /// <summary>Test hook. Restarts the path-MTU search and stages one probe.</summary>
    internal bool RestartPathMtuProbeForTest()
    {
        _mtu.RestartForTest();
        return SendPathMtuProbe();
    }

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
        if (SealAndStage(QuicPacketKind.OneRtt, _applicationSend, body, 0, new SealExtras(probe: true, pmtu: true)) == 0)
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
            bool acked = _loss.AckedPmtu.Contains(number);
            bool lost = _loss.LostPmtu.Contains(number);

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

    internal ulong PeerMaxDatagramFrameSize => _peerMaxDatagramFrameSize;

    internal ulong LocalMaxDatagramFrameSize => _localMaxDatagramFrameSize;

    internal bool TryReceiveDatagram(out byte[] payload) => _datagrams.TryDequeue(out payload);

    internal Task ArmDatagramWait() => _datagrams.Arm();

    internal void DisarmDatagramWait(Task wait) => _datagrams.Disarm(wait);

    /// <summary>
    /// Raises the packet budget used for DATAGRAM frames when the path can carry more than the unprobed 1200-byte minimum.
    /// A loopback socket can. An unprobed wide-area path stays at <see cref="PathMtu"/>.
    /// </summary>
    internal void UseDatagramPacketBudget(int bytes)
    {
        if (bytes > _datagramPacketBudget)
        {
            _datagramPacketBudget = bytes;
        }
    }

    /// <summary>
    /// Rewrites the local transport parameters before the server's first flight so <c>max_datagram_frame_size</c> is advertised.
    /// The listener learns the value from the connection-options callback, which runs after <see cref="StartServer"/>.
    /// </summary>
    internal void SetLocalMaxDatagramFrameSize(ulong size)
    {
        _localMaxDatagramFrameSize = size;
        if (size == 0 || _engine?.LocalTransportParameters is not byte[] current)
        {
            return;
        }

        if (!QuicTransportParametersCodec.TryRead(current, fromServer: !_client, retryReceived: false, out QuicTransportParameters parsed, out _))
        {
            return;
        }

        parsed.MaxDatagramFrameSize = size;
        byte[] buffer = new byte[current.Length + 32];
        int written = QuicTransportParametersCodec.Write(parsed, buffer);
        if (written > 0)
        {
            _engine.LocalTransportParameters = buffer[..written];
        }
    }

    /// <summary>
    /// Rewrites the local transport parameters before the server's first flight so <c>max_idle_timeout</c> is advertised
    /// and enforced. The listener learns the value from the connection-options callback, which runs after <see cref="StartServer"/>.
    /// Zero keeps the timeout disabled.
    /// </summary>
    internal void SetLocalIdleTimeout(ulong milliseconds)
    {
        _localIdleMs = milliseconds;
        ArmIdle(_now);
        if (_engine?.LocalTransportParameters is not byte[] current)
        {
            return;
        }

        if (!QuicTransportParametersCodec.TryRead(current, fromServer: !_client, retryReceived: false, out QuicTransportParameters parsed, out _))
        {
            return;
        }

        parsed.MaxIdleTimeout = milliseconds;
        byte[] buffer = new byte[current.Length + 32];
        int written = QuicTransportParametersCodec.Write(parsed, buffer);
        if (written > 0)
        {
            _engine.LocalTransportParameters = buffer[..written];
        }
    }

    internal DatagramSendStatus TrySendDatagram(ReadOnlySpan<byte> payload, bool enforcePeerLimit = true)
    {
        if (IsClosed || _applicationSend is null || !HandshakeComplete)
        {
            return DatagramSendStatus.NotReady;
        }

        int frameLength = DatagramFrameLength(payload.Length);
        if (enforcePeerLimit)
        {
            if (_peerMaxDatagramFrameSize == 0)
            {
                return DatagramSendStatus.NotNegotiated;
            }

            if ((ulong)frameLength > _peerMaxDatagramFrameSize)
            {
                return DatagramSendStatus.TooLarge;
            }
        }

        int overhead = 1 + DestinationId().Length + 4 + 16;
        int budget = _datagramPacketBudget > PathMtu ? _datagramPacketBudget : PathMtu;
        if (frameLength + overhead > budget)
        {
            return DatagramSendStatus.TooLarge;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(frameLength);
        try
        {
            var frame = new QuicFrame { Kind = QuicFrameKind.Datagram, HasLength = true, Data = payload };
            int count = QuicFrameWriter.Write(in frame, default, rented);
            if (count == 0)
            {
                return DatagramSendStatus.TooLarge;
            }

            if (SealAndStage(QuicPacketKind.OneRtt, _applicationSend, rented.AsSpan(0, count), 0, new SealExtras(unreliable: true)) == 0)
            {
                return DatagramSendStatus.NotReady;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        return DatagramSendStatus.Sent;
    }

    private bool AcceptFrameDatagram(in QuicFrame frame)
    {
        if (_localMaxDatagramFrameSize == 0)
        {
            MarkClosed(QuicFrameReader.ProtocolViolation, send: true);
            return false;
        }

        int frameLength = frame.HasLength ? DatagramFrameLength(frame.Data.Length) : 1 + frame.Data.Length;
        if ((ulong)frame.Data.Length > _localMaxDatagramFrameSize || (ulong)frameLength > _localMaxDatagramFrameSize)
        {
            MarkClosed(QuicFrameReader.ProtocolViolation, send: true);
            return false;
        }

        _datagrams.Enqueue(frame.Data);
        return true;
    }

    private static int DatagramFrameLength(int payloadLength)
    {
        Span<byte> encoded = stackalloc byte[8];
        int lengthBytes = QuicVarInt.Encode((ulong)payloadLength, encoded);
        return 1 + lengthBytes + payloadLength;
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
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame, 0, new SealExtras(probe: true));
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

        // Bytes the application queued but the peer's limits never admitted are dropped, not announced.
        if (_flow.TryAbandonSend(streamId, out ulong counted))
        {
            finalSize = counted;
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
        if (count > 0 && SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0, new SealExtras(probe: true)) > 0)
        {
            _flow.NoteLocalReset(streamId, errorCode);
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
            SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..count], 0, new SealExtras(probe: true));
        }

        _flow.AbandonReceive(streamId);
        GrantUnreadCredit();
        EmitPendingMaxStreams();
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
        if (_deferIdleArm)
        {
            _batchPeerPacket = true;
            return;
        }

        ArmIdle(_now);
    }

    /// <summary>Holds idle and keep-alive re-arm until the receive batch ends.</summary>
    internal void BeginReceiveBatch()
    {
        _deferIdleArm = true;
        _batchPeerPacket = false;
    }

    /// <summary>Re-arms idle and keep-alive once for the packets accepted in this batch.</summary>
    internal void EndReceiveBatch()
    {
        _deferIdleArm = false;
        if (_batchPeerPacket)
        {
            ArmIdle(_now);
            _batchPeerPacket = false;
        }

        ArmKeepAlive();
    }

    internal bool TakePeerAbortNoted()
    {
        bool noted = _peerAbortNoted;
        _peerAbortNoted = false;
        return noted;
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

        // A peer may announce up to 2^62-1 ms. TimeSpan.FromMilliseconds throws above TimeSpan.MaxValue,
        // and now + period can overflow DateTimeOffset. Clamp so neither a local nor a peer value throws.
        double milliseconds = chosen;
        double maxMilliseconds = TimeSpan.MaxValue.TotalMilliseconds;
        if (milliseconds > maxMilliseconds)
        {
            milliseconds = maxMilliseconds;
        }

        TimeSpan period = TimeSpan.FromMilliseconds(milliseconds);
        TimeSpan floor = TimeSpan.FromTicks(_loss.CurrentProbeTimeout().Ticks * 3);
        if (period < floor)
        {
            period = floor;
        }

        TimeSpan room = DateTimeOffset.MaxValue - now;
        if (period > room)
        {
            period = room;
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

        List<Outgoing> ready = _flow.TakeReady();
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

        byte[] frame = RentStageScratch(frameRoom, out bool sharedScratch);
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

            if (count == 0 || SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame.AsSpan(0, count), 0, new SealExtras(probe: true)) == 0)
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
            ReturnStageScratch(frame, sharedScratch, dirty);
        }
    }

    // How many 1-RTT packets one StageReady seals before it hands the lock back. The rest of the
    // stream bytes stay in the send buffer for the next pass, so ACK processing can run between batches.\n    // 32 full-MTU packets fit the 64 KiB flight buffer, so a bulk body is staged in one pass.
    private const int MaxSealsPerStage = 32;

    private int _stageSeals;

    private byte[]? _batchDestinationId;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private void StageReady()
    {
        _stageSeals = 0;
        if (_applicationSend is null || IsClosed)
        {
            return;
        }

        // A packet number is assigned when a packet is staged, so a packet staged beyond what the
        // window will release stays in the queue while ACK-only packets staged later take higher
        // numbers and leave first. Stage only what the window still has room for, counting what
        // is already staged and unsent.
        long held = StagedCountedBytes();

        // A packet is the path's largest datagram (1200 until a probe validates more) less the short header and the AEAD tag.
        // Every frame that is ready is written into that room until the packet is full, and only then is it sealed, so several
        // streams' STREAM frames, the pending acknowledgement and any queued control frames travel in one packet. Before this
        // the loop sealed one packet per STREAM frame, which is where the three or four tiny datagrams per HTTP/3 exchange came
        // from at concurrency 64 on one origin connection.
        byte[] batchDestinationId = DestinationId();
        _batchDestinationId = batchDestinationId;
        int frameRoom = _mtu.Ceiling - ShortPacketOverhead(batchDestinationId.Length);
        if (frameRoom <= StreamFrameHeaderMaximum)
        {
            return;
        }

        List<Outgoing> ready = _flow.TakeReady();

        // The acknowledgement is encoded once and rides at the front of the first packet this call stages. One outstanding
        // ack-eliciting packet is enough: the two-packet threshold still decides when an idle connection sends an ACK-only
        // datagram, and a packet that is already going out carries the frame even when that threshold has not been reached.
        // Reserving the bytes here is what lets a full datagram keep the acknowledgement. Appending it after the packet is
        // filled does not fit, and the acknowledgement then waits until the next packet forces a 58-byte datagram of its own.
        // The count is cleared only when a packet carrying the frame is sealed.
        Span<byte> pendingAck = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
        int ackLength = _applicationUnacked > 0 ? WriteApplicationAck(pendingAck) : 0;
        if (frameRoom - ackLength <= StreamFrameHeaderMaximum)
        {
            ackLength = 0;
        }

        // The stage buffer is the retransmission copy: frames are written straight into it and it is adopted by the sealed
        // packet, so the payload is never copied a second time. It must be a dedicated pooled buffer, never the shared
        // _stageScratch, because it leaves this method as the packet's retransmission copy.
        // The key/phase check and the congestion-window room do not change while this pass packs its batch of
        // packets, so they are computed once here instead of once per sealed packet.
        QuicPacketProtector? batchProtector = null;
        bool batchKeyPhase = false;
        if (ready.Count > 0)
        {
            if (!TryPrepareBatchSend(out QuicPacketProtector prepared, out batchKeyPhase))
            {
                return;
            }

            batchProtector = prepared;
        }

        long batchStagingRoom = _loss.StagingRoom();
        long readyBytes = 0;
        long readyHeaders = 0;
        for (int i = 0; i < ready.Count; i++)
        {
            readyBytes += ready[i].Length;
            readyHeaders += ready[i].HeaderBytes();
        }

        byte[] frame = _buffers.Rent(frameRoom);
        StageCursor cursor = new(frame, frameRoom, pendingAck, ackLength, held)
        {
            PreparedProtector = batchProtector,
            PreparedKeyPhase = batchKeyPhase,
            PreparedDestinationId = batchDestinationId,
            StagingRoom = batchStagingRoom,
            ReadyBytes = readyBytes,
            ReadyHeaders = readyHeaders,
        };
        try
        {
            if (batchProtector is not null)
            {
                cursor.Batch = batchProtector.BeginEncryptBatch();
            }

            if (PackReady(ready, ref cursor))
            {
                // A retirement discovered while packing queued its MAX_STREAMS after the last packet was filled. One packet carries
                // the rest, and only when there is one: a stream that finishes on the client leg retires locally and never raises
                // the advertised limit.
                FlushControlFrames();
            }
        }
        finally
        {
            _batchDestinationId = null;
            cursor.Batch.Dispose();

            // Every sealed packet's span list was adopted (or released) by SealAndStageSpans. Only the current, unsealed
            // span list is still held here, and it is empty because a packet is sealed before the cursor moves on.
            DropCompactHold(ref cursor);
            if (cursor.Spans is not null)
            {
                cursor.Spans.Release(_buffers);
            }
            else if (cursor.Frame is not null)
            {
                if (cursor.Dirty > 0)
                {
                    CryptographicOperations.ZeroMemory(cursor.Frame.AsSpan(0, Math.Min(cursor.Dirty, cursor.Frame.Length)));
                }

                _buffers.Return(cursor.Frame);
            }
        }
    }

    private byte[] RentStageScratch(int frameRoom, out bool shared)
    {
        if (Interlocked.CompareExchange(ref _stageScratchBusy, 1, 0) == 0)
        {
            byte[] buf = _stageScratch ?? _buffers.Rent(Math.Max(frameRoom, QuicBufferCache.SmallBytes));
            if (buf.Length < frameRoom)
            {
                CryptographicOperations.ZeroMemory(buf);
                _buffers.Return(buf);
                buf = _buffers.Rent(frameRoom);
            }

            _stageScratch = buf;
            shared = true;
            return buf;
        }

        shared = false;
        return _buffers.Rent(frameRoom);
    }

    private void ReturnStageScratch(byte[] frame, bool shared, int dirty)
    {
        if (shared)
        {
            Volatile.Write(ref _stageScratchBusy, 0);
            return;
        }

        if (dirty > 0)
        {
            CryptographicOperations.ZeroMemory(frame.AsSpan(0, Math.Min(dirty, frame.Length)));
        }

        _buffers.Return(frame);
    }

    private ref struct StageCursor
    {
        internal byte[] Frame;
        internal readonly int FrameRoom;
        internal readonly Span<byte> PendingAck;
        internal int AckLength;
        internal int Dirty;
        internal int PacketAt;
        internal int FrameAt;
        internal int ControlAt;
        internal long Headroom;
        internal long Held;
        internal long ReadyBytes;
        internal long ReadyHeaders;
        internal QuicPlaintextSpans? Spans;
        internal QuicPacketProtector? PreparedProtector;
        internal bool PreparedKeyPhase;
        internal byte[]? PreparedDestinationId;
        internal long StagingRoom;
        internal bool Compact;
        internal ulong CompactStream;
        internal long CompactOffset;
        internal int CompactLength;
        internal bool CompactFin;
        internal QuicSendBuffer? CompactBuffer;
        internal int CompactChunks;
        internal bool CompactHeld;
        internal OpenSslAesGcm.EncryptBatch Batch;

        internal StageCursor(byte[] frame, int frameRoom, Span<byte> pendingAck, int ackLength, long held)
        {
            Frame = frame;
            FrameRoom = frameRoom;
            PendingAck = pendingAck;
            AckLength = ackLength;
            Dirty = 0;
            PacketAt = 0;
            FrameAt = 0;
            ControlAt = 0;
            Held = held;
            Headroom = 0;
            ReadyBytes = 0;
            ReadyHeaders = 0;
            Spans = null;
            PreparedProtector = null;
            PreparedKeyPhase = false;
            PreparedDestinationId = null;
            StagingRoom = 0;
            Compact = false;
            CompactStream = 0;
            CompactOffset = 0;
            CompactLength = 0;
            CompactFin = false;
            CompactBuffer = null;
            CompactChunks = 0;
            CompactHeld = false;
            Batch = default;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private bool PackReady(List<Outgoing> ready, ref StageCursor cursor)
    {
        cursor.Headroom = cursor.StagingRoom - cursor.Held - WindowSlack;
        for (int i = 0; i < ready.Count; i++)
        {
            Outgoing outgoing = ready[i];
            long at = outgoing.Offset;
            long end = outgoing.Offset + outgoing.Length;
            bool lastOutgoing = LastOutgoing(ready, i);
            while (at < end)
            {
                if (!PackChunk(ready, i, outgoing, ref at, end, lastOutgoing, ref cursor))
                {
                    return false;
                }
            }
        }

        return FinishStagedPacket(ref cursor);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private bool PackChunk(List<Outgoing> ready, int index, Outgoing outgoing, ref long at, long end, bool lastOutgoing, ref StageCursor cursor)
    {
        if (cursor.PacketAt == 0 && _stageSeals >= MaxSealsPerStage)
        {
            ReturnUnsent(ready, index, at);
            return false;
        }

        if (cursor.PacketAt == 0 && !BeginFreshPacket(ready, index, at, ref cursor))
        {
            return false;
        }

        int header = StreamFrameHeaderSize(outgoing.StreamId, (ulong)at);
        int blockEnd = outgoing.UntilBlockEnd(at);
        int segment = (int)Math.Min(blockEnd, end - at);
        // The window bounds the whole packet, so what the packet already holds counts against it as well.
        long limit = Math.Min(cursor.FrameRoom, cursor.Headroom) - cursor.PacketAt;
        if (limit - header <= 0)
        {
            return SealAndRestart(ref cursor);
        }

        // The header reserves two bytes for the length. A chunk under 64 bytes needs one, so the other carries data.
        long room = limit - header;
        room = room < 63 ? room + 1 : room;
        int chunk = (int)Math.Min(Math.Min(room, end - at), blockEnd);
        int chunkHeader = QuicFrameWriter.StreamHeaderSize(outgoing.StreamId, (ulong)at, chunk);
        bool lastByte = at + chunk == end && lastOutgoing && outgoing.FinishPending;
        if (!TryWriteStreamChunk(outgoing, at, chunk, lastByte, chunkHeader, ref cursor))
        {
            ReturnUnsent(ready, index, at);
            return false;
        }

        cursor.ReadyBytes -= chunk;
        if (chunk == segment)
        {
            cursor.ReadyHeaders -= chunkHeader;
        }
        else
        {
            long headerBefore = QuicFrameWriter.StreamHeaderSize(outgoing.StreamId, (ulong)at, segment);
            cursor.ReadyHeaders += QuicFrameWriter.StreamHeaderSize(outgoing.StreamId, (ulong)(at + chunk), segment - chunk) - headerBefore;
        }

        if (lastByte)
        {
            // Retirement can return the send blocks as soon as both directions finish. Hold the compact
            // range first: the old path already retained each payload span while packing.
            HoldCompact(ref cursor);
            _flow.ClearFinish(outgoing.StreamId);
            _flow.NoteLocalSendClosed(outgoing.StreamId);
            // A MAX_STREAMS that this close released rides the packet already holding STREAM(FIN) when it fits.
            // Otherwise it stays queued for the next packet instead of forcing a second datagram every time.
            if (!TryAppendPendingMaxStreams(ref cursor))
            {
                EmitPendingMaxStreams();
            }
        }

        at += chunk;
        return true;
    }

    private bool BeginFreshPacket(List<Outgoing> ready, int index, long at, ref StageCursor cursor)
    {
        // A fresh packet: the pending acknowledgement, then as many queued control frames as fit. The control
        // bytes leave the queue only when this packet is sealed. A packet that ends up carrying nothing but an
        // acknowledgement is exempt from the window, as it always was; a packet that carries stream bytes is
        // bounded by the window below.
        if (cursor.Headroom <= cursor.AckLength + Math.Min(_controlLength, cursor.FrameRoom - cursor.AckLength) + StreamFrameHeaderMaximum)
        {
            ReturnUnsent(ready, index, at);
            return false;
        }

        if (cursor.Headroom < cursor.FrameRoom && !RoomAllowsData(ref cursor))
        {
            ReturnUnsent(ready, index, at);
            return false;
        }

        cursor.Compact = cursor.AckLength == 0 && _controlLength == 0;
        cursor.CompactBuffer = null;
        cursor.CompactChunks = 0;
        cursor.CompactLength = 0;
        cursor.CompactFin = false;
        cursor.CompactHeld = false;
        if (!cursor.Compact)
        {
            BeginNonCompactCursor(ref cursor);
        }

        cursor.FrameAt = cursor.PacketAt;
        return true;
    }

    private bool RoomAllowsData(ref StageCursor cursor)
    {
        int prefix = cursor.AckLength + Math.Min(_controlLength, cursor.FrameRoom - cursor.AckLength);
        bool dataFits = prefix + cursor.ReadyBytes + cursor.ReadyHeaders <= cursor.Headroom;
        bool idle = _loss.BytesInFlight == 0 && _stagedCount == 0;
        return dataFits || idle;
    }

    private void BeginNonCompactCursor(ref StageCursor cursor)
    {
        cursor.Spans = _buffers.RentSpans();
        if (cursor.AckLength > 0)
        {
            cursor.PendingAck[..cursor.AckLength].CopyTo(cursor.Frame);
            cursor.PacketAt = cursor.AckLength;
        }

        cursor.ControlAt = _controlLength;
        if (cursor.ControlAt > cursor.FrameRoom - cursor.PacketAt)
        {
            cursor.ControlAt = cursor.FrameRoom - cursor.PacketAt;
        }

        if (cursor.ControlAt > 0)
        {
            _controlFrames.AsSpan(0, cursor.ControlAt).CopyTo(cursor.Frame.AsSpan(cursor.PacketAt));
            cursor.PacketAt += cursor.ControlAt;
        }

        if (cursor.PacketAt > 0)
        {
            cursor.Spans!.AddHeader(cursor.Frame, 0, cursor.PacketAt);
        }
    }

    // Seals the packet the cursor is building, adopting its buffer as the retransmission copy so the payload is never
    // copied a second time. On success a fresh buffer is rented for the next packet; on failure SealAndStage has already
    // zeroed and returned the buffer, so the cursor holds none.
    private int SealCursorPacket(ref StageCursor cursor)
    {
        if (cursor.Compact)
        {
            return SealCompactCursor(ref cursor);
        }

        QuicPlaintextSpans spans = cursor.Spans!;
        bool prepared = cursor.PreparedProtector is not null;
        QuicPacketProtector protector = cursor.PreparedProtector ?? _applicationSend!;
        int sealedLength = SealAndStageSpans(QuicPacketKind.OneRtt, protector, spans, 0, new SealExtras(countCongestion: true, prepared: prepared, keyPhase: cursor.PreparedKeyPhase), cursor.Batch);
        cursor.Spans = null;
        cursor.Frame = null!;
        if (prepared && _applicationSend is not null)
        {
            cursor.PreparedProtector = _applicationSend;
            cursor.PreparedKeyPhase = SendKeyPhase;
        }

        if (sealedLength > 0)
        {
            cursor.Frame = _buffers.Rent(cursor.FrameRoom);
        }
        cursor.PacketAt = 0;
        cursor.FrameAt = 0;
        cursor.Dirty = 0;
        return sealedLength;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private int SealCompactCursor(ref StageCursor cursor)
    {
        QuicSendBuffer? send = cursor.CompactBuffer;
        if (send is null)
        {
            return 0;
        }

        var record = new QuicCompactSentRecord
        {
            StreamId = cursor.CompactStream,
            Buffer = send,
            Offset = cursor.CompactOffset,
            Length = cursor.CompactLength,
            Flags = cursor.CompactFin ? QuicCompactSentRecord.FlagFin : (byte)0,
        };
        HoldCompact(ref cursor);
        int headerBytes = WriteCompactStreamHeaders(in record, cursor.Frame);
        if (headerBytes <= 0)
        {
            DropCompactHold(ref cursor);
            return 0;
        }

        bool prepared = cursor.PreparedProtector is not null;
        QuicPacketProtector protector = cursor.PreparedProtector ?? _applicationSend!;
        var extras = new SealExtras(countCongestion: true, prepared: prepared, keyPhase: cursor.PreparedKeyPhase);
        SealBuffer buffer = ReserveSealBuffer(QuicPacketKind.OneRtt, cursor.PacketAt, 0, extras);
        int sealedLength;
        try
        {
            if (protector.CanSealCompact(cursor.Batch))
            {
                sealedLength = SealReservedCompact(
                    protector,
                    extras,
                    ref buffer,
                    new CompactSealSource
                    {
                        StreamHeaders = cursor.Frame,
                        StreamHeaderLength = headerBytes,
                        Record = record,
                    },
                    cursor.Batch,
                    cursor.PreparedDestinationId);
            }
            else
            {
                int spanCount = FillCompactSealSpans(in record, cursor.Frame);
                if (spanCount <= 0)
                {
                    DropCompactHold(ref cursor);
                    RewindShared(buffer);
                    return 0;
                }

                sealedLength = SealReserved(
                    QuicPacketKind.OneRtt,
                    protector,
                    _compactSealSpans.AsSpan(0, spanCount),
                    0,
                    extras,
                    ref buffer,
                    new SealRequest
                    {
                        Retransmit = null,
                        Batch = cursor.Batch,
                        Compact = true,
                        Record = record,
                    });
            }
        }
        finally
        {
            if (!buffer.Shared && buffer.Packet is not null)
            {
                _buffers.Return(buffer.Packet);
            }
        }

        if (sealedLength == 0)
        {
            DropCompactHold(ref cursor);
            return 0;
        }

        if (headerBytes > cursor.Dirty)
        {
            cursor.Dirty = headerBytes;
        }

        cursor.Compact = false;
        cursor.CompactBuffer = null;
        cursor.CompactHeld = false;
        cursor.PacketAt = 0;
        cursor.FrameAt = 0;
        return sealedLength;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private static int WriteCompactStreamHeaders(in QuicCompactSentRecord record, byte[] frame)
    {
        QuicSendBuffer buffer = record.Buffer!;
        int headerAt = 0;
        long at = record.Offset;
        int left = record.Length;
        if (left == 0)
        {
            return QuicFrameWriter.WriteStreamHeader(record.StreamId, (ulong)at, 0, record.Fin, frame);
        }

        while (left > 0)
        {
            int untilEnd = buffer.UntilBlockEnd(at);
            int chunk = Math.Min(left, untilEnd);
            bool last = left == chunk;
            int header = QuicFrameWriter.WriteStreamHeader(record.StreamId, (ulong)at, chunk, last && record.Fin, frame.AsSpan(headerAt));
            if (header == 0)
            {
                return 0;
            }

            headerAt += header;
            at += chunk;
            left -= chunk;
        }

        return headerAt;
    }

    private readonly struct CompactSealSource
    {
        internal byte[] StreamHeaders { get; init; }
        internal int StreamHeaderLength { get; init; }
        internal QuicCompactSentRecord Record { get; init; }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private int SealReservedCompact(
        QuicPacketProtector protector,
        SealExtras extras,
        ref SealBuffer buffer,
        in CompactSealSource source,
        in OpenSslAesGcm.EncryptBatch batch,
        byte[]? destinationId)
    {
        byte[] streamHeaders = source.StreamHeaders;
        int streamHeaderLength = source.StreamHeaderLength;
        QuicCompactSentRecord record = source.Record;
        ulong number = _pnApplication;
        bool keyPhase;
        if (!PrepareSealKeyPhase(QuicPacketKind.OneRtt, extras, ref protector, buffer, out keyPhase))
        {
            return 0;
        }

        if (!protector.CanSealCompact(batch))
        {
            return SealCompactFallback(protector, streamHeaders, extras, ref buffer, record, batch);
        }

        byte[] packet = buffer.Packet!;
        Span<byte> sealDest = buffer.Shared ? packet.AsSpan(buffer.FlightAt) : packet;
        destinationId ??= _batchDestinationId ?? DestinationId();
        const int packetNumberLength = 2;
        int headerLength = 1 + destinationId.Length + packetNumberLength;
        int plaintextLength = streamHeaderLength + record.Length;
        if (sealDest.Length < headerLength + plaintextLength + 16)
        {
            RewindShared(buffer);
            return 0;
        }

        sealDest[0] = (byte)(0x40 | (packetNumberLength - 1));
        if (keyPhase)
        {
            sealDest[0] |= 0x04;
        }

        destinationId.CopyTo(sealDest[1..]);
        int at = 1 + destinationId.Length;
        sealDest[at] = (byte)(number >> 8);
        sealDest[at + 1] = (byte)number;

        int written = protector.SealCompactOneRtt(
            sealDest,
            headerLength,
            number,
            streamHeaders,
            streamHeaderLength,
            record.StreamId,
            record.Buffer!,
            record.Offset,
            record.Length,
            batch);
        if (written == 0)
        {
            if (buffer.Shared)
            {
                RewindFlight(buffer.FlightAt);
            }

            if (protector.SealFailed)
            {
                MarkClosed(0x01, send: true);
            }

            return 0;
        }

        if (buffer.Shared)
        {
            CommitFlight(buffer.FlightAt, written);
        }

        packet = buffer.Packet!;
        var info = new QuicConnectionCore.CompactSealedInfo(number, extras.Pmtu, buffer.Shared, destinationId, keyPhase);
        if (!TryStageCompactSealed(extras.Path ?? _path, packet, buffer.FlightAt, written, in record, in info))
        {
            RewindShared(buffer);
            return 0;
        }

        buffer = new SealBuffer(null, buffer.Shared, buffer.FlightAt);

        AdvancePacketNumber(QuicPacketKind.OneRtt, number);
        _stageSeals++;
        return written;
    }

    private int SealCompactFallback(QuicPacketProtector protector, byte[] streamHeaders, SealExtras extras, ref SealBuffer buffer, QuicCompactSentRecord record, in OpenSslAesGcm.EncryptBatch batch)
    {
        int spanCount = FillCompactSealSpans(in record, streamHeaders);
        if (spanCount <= 0)
        {
            RewindShared(buffer);
            return 0;
        }

        return SealReserved(
            QuicPacketKind.OneRtt,
            protector,
            _compactSealSpans.AsSpan(0, spanCount),
            0,
            extras,
            ref buffer,
            new SealRequest { Batch = batch, Compact = true, Record = record });
    }

    // Holds every block the compact packet still names. Collect and stream retirement return a block only when
    // its reference count is zero, so this has to run before FIN retirement and before the scratch headers are rebuilt.
    private static void HoldCompact(ref StageCursor cursor)
    {
        if (cursor.CompactHeld || cursor.CompactBuffer is null)
        {
            return;
        }

        cursor.CompactBuffer.RetainRange(cursor.CompactOffset, cursor.CompactLength);
        cursor.CompactHeld = true;
    }

    private static void DropCompactHold(ref StageCursor cursor)
    {
        if (!cursor.CompactHeld || cursor.CompactBuffer is null)
        {
            cursor.CompactHeld = false;
            return;
        }

        cursor.CompactBuffer.ReleaseRange(cursor.CompactOffset, cursor.CompactLength);
        cursor.CompactHeld = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private int FillCompactSealSpans(in QuicCompactSentRecord record, byte[] frame)
    {
        QuicSendBuffer buffer = record.Buffer!;
        int spanCount = 0;
        int headerAt = 0;
        long at = record.Offset;
        int left = record.Length;
        if (left == 0)
        {
            int header = QuicFrameWriter.WriteStreamHeader(record.StreamId, (ulong)at, 0, record.Fin, frame);
            if (header == 0)
            {
                return 0;
            }

            _compactSealSpans[0] = new QuicPlaintextSpan(frame, 0, header, null, 0, null);
            return 1;
        }

        while (left > 0)
        {
            if (spanCount + 2 > _compactSealSpans.Length)
            {
                return 0;
            }

            int untilEnd = buffer.PayloadView(at, out byte[] array, out int blockOffset);
            int chunk = Math.Min(left, untilEnd);
            bool last = left == chunk;
            int header = QuicFrameWriter.WriteStreamHeader(record.StreamId, (ulong)at, chunk, last && record.Fin, frame.AsSpan(headerAt));
            if (header == 0)
            {
                return 0;
            }

            _compactSealSpans[spanCount++] = new QuicPlaintextSpan(frame, headerAt, header, null, 0, null);
            _compactSealSpans[spanCount++] = new QuicPlaintextSpan(array, blockOffset, chunk, buffer, at, null);
            headerAt += header;
            at += chunk;
            left -= chunk;
        }

        return spanCount;
    }

    private void UpgradeCompact(ref StageCursor cursor)
    {
        if (!cursor.Compact)
        {
            return;
        }

        cursor.Spans = _buffers.RentSpans();
        QuicSendBuffer? send = cursor.CompactBuffer;
        if (send is not null)
        {
            HoldCompact(ref cursor);
            var record = new QuicCompactSentRecord
            {
                StreamId = cursor.CompactStream,
                Buffer = send,
                Offset = cursor.CompactOffset,
                Length = cursor.CompactLength,
                Flags = cursor.CompactFin ? QuicCompactSentRecord.FlagFin : (byte)0,
            };
            int spanCount = FillCompactSealSpans(in record, cursor.Frame);
            QuicPlaintextSpans spans = cursor.Spans!;
            for (int i = 0; i < spanCount; i++)
            {
                QuicPlaintextSpan span = _compactSealSpans[i];
                if (span.Source is not null)
                {
                    spans.AddPayload(span.Source, span.SourceOffset, span.Length);
                }
                else
                {
                    spans.AddHeader(span.Array, span.Offset, span.Length);
                }
            }

            DropCompactHold(ref cursor);
        }

        cursor.Compact = false;
        cursor.CompactBuffer = null;
        cursor.CompactHeld = false;
    }

    private bool SealAndRestart(ref StageCursor cursor)
    {
        // The packet cannot take a whole frame header any more. Seal it (the frames it holds belong to streams whose
        // hand-out cursors have already moved) and start the next one with this frame.
        int packetAt = cursor.PacketAt;
        if (packetAt > cursor.Dirty)
        {
            cursor.Dirty = packetAt;
        }

        int sealedLength = SealCursorPacket(ref cursor);
        if (sealedLength == 0)
        {
            // The connection is closing (a key limit or a closed core). The frames the packet already holds
            // have left the flow's hand-out cursor, and nothing more can be sent on this connection.
            return false;
        }

        // The window counts whole packets. Counting only the frames would seal one packet more than the window releases at the
        // end of a batch, and acknowledgements with higher numbers would then leave before it.
        cursor.Held += sealedLength;
        if (cursor.AckLength > 0)
        {
            AcknowledgementSent(QuicPacketKind.OneRtt);
            cursor.AckLength = 0;
        }

        ConsumeControl(cursor.ControlAt);
        cursor.ControlAt = 0;
        cursor.Headroom = cursor.StagingRoom - cursor.Held - WindowSlack;
        return true;
    }

    private bool TryWriteStreamChunk(Outgoing outgoing, long at, int chunk, bool lastByte, int compactHeader, ref StageCursor cursor)
    {
        // A second stream, or a ninth chunk, leaves the compact path before this frame header is written, so the
        // upgrade can rebuild the headers already in the scratch buffer without overwriting the new one.
        if (cursor.Compact && cursor.CompactBuffer is not null && (outgoing.StreamId != cursor.CompactStream || cursor.CompactChunks >= 8))
        {
            HoldCompact(ref cursor);
            UpgradeCompact(ref cursor);
        }

        int headerLen = StreamChunkHeaderLength(outgoing, at, chunk, lastByte, compactHeader, ref cursor);
        if (headerLen == 0)
        {
            SealPartialPacket(ref cursor);
            return false;
        }

        if (cursor.Compact)
        {
            AccumulateCompactChunk(outgoing, at, chunk, lastByte, headerLen, ref cursor);
            return true;
        }

        cursor.Spans!.AddHeader(cursor.Frame, cursor.FrameAt, headerLen);
        cursor.Spans.AddPayload(outgoing.Buffer, at, chunk);
        cursor.FrameAt += headerLen;
        cursor.PacketAt += headerLen + chunk;
        return true;
    }

    private static int StreamChunkHeaderLength(Outgoing outgoing, long at, int chunk, bool lastByte, int compactHeader, ref StageCursor cursor)
    {
        if (cursor.Compact)
        {
            // FillCompactSealSpans encodes the STREAM header once when the packet is sealed.
            return compactHeader > cursor.FrameRoom - cursor.FrameAt ? 0 : compactHeader;
        }

        // Frame straight out of the stream's pooled block, so no intermediate array holds
        // the payload. A frame never spans two blocks because the writer needs one span.
        var stream = new QuicFrame
        {
            Kind = QuicFrameKind.Stream,
            StreamId = outgoing.StreamId,
            Offset = (ulong)at,
            HasLength = true,
            Fin = lastByte,
            Data = outgoing.Slice(at, chunk),
        };
        return QuicFrameWriter.WriteStreamHeader(in stream, cursor.Frame.AsSpan(cursor.FrameAt, cursor.FrameRoom - cursor.FrameAt));
    }

    private void SealPartialPacket(ref StageCursor cursor)
    {
        // The frame did not fit in what is left of the packet. Seal what the packet already holds, because those
        // frames belong to streams whose hand-out cursors have already moved, then give this stream's bytes back
        // for the next pass.
        if (cursor.PacketAt > cursor.Dirty)
        {
            cursor.Dirty = cursor.PacketAt;
        }

        if (cursor.PacketAt <= 0 || SealCursorPacket(ref cursor) <= 0)
        {
            return;
        }

        if (cursor.AckLength > 0)
        {
            AcknowledgementSent(QuicPacketKind.OneRtt);
        }

        ConsumeControl(cursor.ControlAt);
    }

    private static void AccumulateCompactChunk(Outgoing outgoing, long at, int chunk, bool lastByte, int headerLen, ref StageCursor cursor)
    {
        if (cursor.CompactBuffer is null)
        {
            cursor.CompactStream = outgoing.StreamId;
            cursor.CompactOffset = at;
            cursor.CompactBuffer = outgoing.Buffer;
        }

        cursor.CompactLength += chunk;
        cursor.CompactFin = lastByte;
        cursor.CompactChunks++;
        cursor.FrameAt += headerLen;
        cursor.PacketAt += headerLen + chunk;
    }

    private bool FinishStagedPacket(ref StageCursor cursor)
    {
        if (cursor.PacketAt <= 0)
        {
            return true;
        }

        if (cursor.PacketAt > cursor.Dirty)
        {
            cursor.Dirty = cursor.PacketAt;
        }

        if (SealCursorPacket(ref cursor) > 0)
        {
            if (cursor.AckLength > 0)
            {
                AcknowledgementSent(QuicPacketKind.OneRtt);
            }

            ConsumeControl(cursor.ControlAt);
        }

        return true;
    }

    private void FlushPending()
    {
        FlushApplicationAck();
        FlushControlFrames();
    }

    /// <summary>
    /// Takes the first <paramref name="count"/> queued control bytes out of the queue. Called once the packet that carried them is
    /// sealed, so a refused packet leaves them for the next one.
    /// </summary>
    private void ConsumeControl(int count)
    {
        if (count <= 0 || _controlLength == 0)
        {
            return;
        }

        if (count >= _controlLength)
        {
            _controlLength = 0;
            return;
        }

        _controlFrames.AsSpan(count, _controlLength - count).CopyTo(_controlFrames);
        _controlLength -= count;
    }

    // The sealed short-header datagram, including a minimum-size pad. A path-MTU probe is the caller's size and is not checked here.
    private bool AcknowledgementFits(int ackLength, int payloadLength, int minimumDatagram)
    {
        int sealedLength = ShortPacketOverhead(DestinationId().Length) + ackLength + payloadLength;
        if (minimumDatagram > sealedLength)
        {
            sealedLength = minimumDatagram;
        }

        return sealedLength <= _mtu.Ceiling;
    }

    // Type byte, a stream id and an offset of up to eight bytes each, and a two-byte length for a full frame.
    private const int StreamFrameHeaderMaximum = 1 + 8 + 8 + 2;

    // The short header and the AEAD tag a packet grows by beyond the bytes a caller counts when it asks the congestion window for
    // room, so a packet at the window's edge still fits.
    private const int WindowSlack = 64;

    // First byte, the destination connection id, a two-byte packet number, and the 16-byte AEAD tag.
    private static int ShortPacketOverhead(int destinationIdLength) => 1 + destinationIdLength + 2 + 16;

    // The writer leaves the offset out at zero, and a full frame always carries a two-byte length.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int StreamFrameHeaderSize(ulong streamId, ulong offset) =>
        1 + QuicVarInt.Size(streamId) + (offset == 0 ? 0 : QuicVarInt.Size(offset)) + 2;

    private static int VarIntSize(ulong value) => QuicVarInt.Size(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool LastOutgoing(List<Outgoing> ready, int index)
    {
        if (ready.Count == 1)
        {
            return true;
        }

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
    private void ReturnUnsent(List<Outgoing> ready, int index, long at)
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
            if (kind == QuicPacketKind.OneRtt && HandshakeComplete)
            {
                // Out-of-order and duplicate 1-RTT packets are acknowledged at once (RFC 9000 section 13.2.1).
                // Count the packet so QueueApplicationAck queues the frame even below the threshold.
                if (newLargest)
                {
                    _applicationLargestAt = _now;
                }

                _applicationInOrderRun = 0;
                _applicationUnacked++;
                _applicationAckImmediate = true;
                _applicationAckDeadline ??= _now + QuicLossRecovery.MaxAckDelay;
                if (_holdAcknowledgement)
                {
                    return;
                }

                StageAck(kind);
                return;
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
        if ((_applicationUnacked >= AckThreshold() || _applicationAckImmediate) && !IsClosed)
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
            _applicationAckQueued = false;
            _applicationAckImmediate = false;
            _uploadSinceAck = 0;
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

    // ACK Delay is a varint. One unit is 2^exponent microseconds, or 10 << exponent TimeSpan ticks.
    // A delay near 2^62 overflows that multiply. Cap the units so TimeSpan.FromTicks cannot throw.
    internal static TimeSpan DecodeAckDelay(ulong units) => DecodeAckDelay(units, 3);

    internal static TimeSpan DecodeAckDelay(ulong units, int exponent)
    {
        if ((uint)exponent > 20)
        {
            exponent = 3;
        }

        long ticksPerUnit = 10L << exponent;
        ulong maxUnits = (ulong)(long.MaxValue / ticksPerUnit);
        if (units > maxUnits)
        {
            units = maxUnits;
        }

        return TimeSpan.FromTicks((long)units * ticksPerUnit);
    }

    internal ulong PeerAckDelayExponent => _peerAckDelayExponent;

    // The peer's ack_delay_exponent is the default of 3, so one unit is 8 microseconds, or 80 ticks.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ulong AckDelayUnits()
    {
        if (_applicationUnacked == 0 || _applicationLargestAt == default || _now <= _applicationLargestAt)
        {
            return 0;
        }

        if (ForceAckDelayUnitsForTest != 0)
        {
            ulong forced = ForceAckDelayUnitsForTest;
            ForceAckDelayUnitsForTest = 0;
            return forced;
        }

        long ticks = (_now - _applicationLargestAt).Ticks;
        long units = ticks / 80;
        long cap = QuicLossRecovery.MaxAckDelay.Ticks / 80;
        return (ulong)(units > cap ? cap : units);
    }

    /// <summary>
    /// Records that a 1-RTT acknowledgement is due. The acknowledgement itself is written by the next pass that fills a packet, so
    /// it rides at the front of a data packet; a pass with no data sends it as one ACK-only packet. <see cref="AcknowledgementSent"/>
    /// is what clears the pending count, and it runs only when a packet carrying the frame has been sealed.
    /// </summary>
    private void QueueApplicationAck() => _applicationAckQueued = _applicationUnacked > 0;

    /// <summary>
    /// Sends the queued 1-RTT acknowledgement as an ACK-only packet when nothing else staged it. A drain calls this after it has
    /// filled its data packets, so the frame leaves with data whenever there is data.
    /// </summary>
    private void FlushApplicationAck()
    {
        if (!_applicationAckQueued || IsClosed)
        {
            return;
        }

        _applicationAckQueued = false;
        if (_applicationUnacked == 0)
        {
            return;
        }

        StageApplicationAckOnly();
    }

    /// <summary>
    /// Seals an ACK-only 1-RTT packet. The packet is exempt from the congestion window, exactly as it was when the frame was staged
    /// inside the receive path: two peers that both hold data behind a closed window open each other's window only through
    /// acknowledgements.
    /// </summary>
    [SkipLocalsInit]
    private void StageApplicationAckOnly()
    {
        if (_applicationSend is null)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
        int written = WriteApplicationAck(frame);
        if (written <= 0)
        {
            return;
        }

        if (SealAndStage(QuicPacketKind.OneRtt, _applicationSend, frame[..written], 0, new SealExtras(countCongestion: false)) > 0)
        {
            AcknowledgementSent(QuicPacketKind.OneRtt);
            return;
        }

        // The seal was refused so the acknowledgement stays due. A deadline makes the timer retry it,
        // and a drain retries it after older staged data has moved the replay window.
        _applicationAckQueued = true;
        _applicationAckDeadline ??= _now + QuicLossRecovery.MaxAckDelay;
    }

    private bool _applicationAckQueued;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [SkipLocalsInit]
    private void StageAck(QuicPacketKind kind)
    {
        QuicPacketProtector? protector = Protector(kind, send: true);
        if (protector is null)
        {
            return;
        }

        if (kind == QuicPacketKind.OneRtt)
        {
            // The 1-RTT acknowledgement is queued, not sealed. The next packet StageReady fills carries it at the front, so an
            // acknowledgement never costs a datagram of its own while stream bytes are going out; a drain that stages no data
            // sends it as one ACK-only packet.
            QueueApplicationAck();
            return;
        }

        Span<byte> frame = stackalloc byte[16 + (QuicFrameReader.MaxAckRanges * 16)];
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
        int written = QuicFrameWriter.Write(in ack, ranges, frame);

        if (written > 0)
        {
            SealAndStage(kind, protector, frame[..written], 0, new SealExtras(countCongestion: false));
            AcknowledgementSent(kind);
        }

        // The peer repeats an Initial when the ServerHello is lost. Answer that repeat immediately.
        // Waiting for the doubled probe timeout lets a 5s idle timer win.
        if (kind == QuicPacketKind.Initial && _loss.TryOldestPayload(0, out QuicPacketKind carried, out QuicPlaintextSpans? flight))
        {
            // Another copy on every repeated Initial. It must not occupy the congestion window,
            // or the file stays queued behind copies the peer will never acknowledge.
            Retransmit(carried, flight!, countCongestion: false);
        }
    }

    private void InstallInitial(ReadOnlySpan<byte> destinationId, bool clientSend)
    {
        _initialSend?.Dispose();
        _initialRecv?.Dispose();
        _initialSend = QuicPacketProtector.FromInitial(destinationId, clientSend, FipsEnvironment.IsEnabled());
        _initialRecv = QuicPacketProtector.FromInitial(destinationId, !clientSend, FipsEnvironment.IsEnabled());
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
        // The flight is staged again under the new keys, in as many Initial packets as the hello needs.
        if (_clientHelloCrypto is { Length: > 0 } hello && _initialSend is not null)
        {
            _sentInitial = 0;
            StageCrypto(QuicPacketKind.Initial, _initialSend, ref _sentInitial, hello, 1200, corrupt: false);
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
        _ids.StampIfConfigured(source);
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
