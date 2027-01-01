using System;
using System.Buffers;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Titanium.Tls;

/// <summary>A TLS 1.3 stream with the same shape as <see cref="SslStream"/>.</summary>
public sealed class TlsStream : Stream
{
    private const string AuthenticatedContext = "This operation is only allowed using a successfully authenticated context.";
    private const string ShutdownWrite = "Write operations are not allowed after the channel was shutdown.";
    private const string RecordTooLargeMessage = "The TLS record is larger than the receive buffer.";

    private readonly Stream _inner;

    /// <summary>The transport this stream seals records onto.</summary>
    internal Stream Inner => _inner;

    private int _ciphertextBatchRents;
    private bool _ciphertextBatchOutstanding;
    private readonly bool _batchWrites;
    private readonly bool _leaveInnerOpen;
    private readonly TlsStreamOptions _options;
    private readonly SingleFlightGate _readGate = new();
    private readonly SingleFlightGate _writeGate = new();
    private int _slowReadClaim;
    private int _slowReadFallbacks;
    private SlowReadSource? _slowRead;

    /// <summary>Times a read fell back to the async state machine because the reusable source was busy.</summary>
    internal int SlowReadFallbacks => _slowReadFallbacks;
    private byte[]? _encryptStorage;
    private byte[] _encrypt => _encryptStorage ??= InboundBufferPool.Rent();

    /// <summary>
    /// TLS 1.3 application records are plaintext + 22 bytes (5-byte header, inner content type, 16-byte tag).
    /// TLS 1.2 AEAD records add an 8-byte explicit nonce, so the overhead is 29 bytes.
    /// Four such records are exactly 65,536 bytes, the largest small-object pool bucket.
    /// </summary>
    internal const int RecordsPerTransportWrite = 4;
    internal const int Tls13RecordOverhead = TlsRecordProtector.HeaderLength + 1 + TlsRecordProtector.TagLength;
    internal const int Tls12RecordOverhead = TlsRecordProtector.HeaderLength + TlsRecordProtector.Tls12ExplicitNonceLength + TlsRecordProtector.TagLength;
    internal const int BatchCapacity = 65536;
    internal const int Tls13BatchedPlaintext = (BatchCapacity / RecordsPerTransportWrite) - Tls13RecordOverhead;
    internal const int Tls12BatchedPlaintext = (BatchCapacity / RecordsPerTransportWrite) - Tls12RecordOverhead;

    /// <summary>Plaintext that seals into one transport write on TLS 1.3.</summary>
    internal const int Tls13BatchPlaintext = RecordsPerTransportWrite * Tls13BatchedPlaintext;

    /// <summary>
    ///     Times a ciphertext batch was rented. One rent per <c>Write</c> that needs batching; the batch
    ///     goes straight back to <see cref="ArrayPool{T}.Shared" /> when the write completes, so no
    ///     connection holds a 64 KiB slab between writes.
    /// </summary>
    internal int CiphertextSlabRents => _ciphertextBatchRents;

    /// <summary>True while this connection holds a ciphertext batch. Always false between writes.</summary>
    internal bool CiphertextBatchOutstanding => _ciphertextBatchOutstanding;
    private readonly TlsOutput _pull = new();
    private TlsOutput? _resume;
    private TlsEngine? _engine;
    private SslClientAuthenticationOptions? _clientOptions;
    private SslServerAuthenticationOptions? _serverOptions;
    private byte[]? _inboundStorage;
    private byte[] _inbound => _inboundStorage ??= InboundBufferPool.Rent();
    private int _inboundCount;
    private int _inboundUsed;
    private bool _authenticated;
    private bool _server;
    private bool _shutdown;
    private bool _readClosed;
    private bool _disposed;
    private bool _broken;
    private bool _detached;
    private int _disposeStarted;

    /// <summary>Creates a stream that closes <paramref name="inner"/> on dispose.</summary>
    /// <param name="inner">The transport.</param>
    public TlsStream(Stream inner)
        : this(inner, false, null)
    {
    }

    /// <summary>Creates a stream and chooses whether dispose closes <paramref name="inner"/>.</summary>
    /// <param name="inner">The transport.</param>
    /// <param name="leaveInnerStreamOpen">True to leave <paramref name="inner"/> open.</param>
    public TlsStream(Stream inner, bool leaveInnerStreamOpen)
        : this(inner, leaveInnerStreamOpen, null)
    {
    }

    /// <summary>Creates a stream that closes <paramref name="inner"/> on dispose.</summary>
    /// <param name="inner">The transport.</param>
    /// <param name="options">Extra options. Null uses the defaults.</param>
    public TlsStream(Stream inner, TlsStreamOptions? options)
        : this(inner, false, options)
    {
    }

    /// <summary>Creates a stream.</summary>
    /// <param name="inner">The transport.</param>
    /// <param name="leaveInnerStreamOpen">True to leave <paramref name="inner"/> open.</param>
    /// <param name="options">Extra options. Null uses the defaults.</param>
    public TlsStream(Stream inner, bool leaveInnerStreamOpen, TlsStreamOptions? options)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _batchWrites = inner is NetworkStream or ISyscallTransport;
        _leaveInnerOpen = leaveInnerStreamOpen;
        _options = options ?? new TlsStreamOptions();
    }

    /// <summary>True after a finished handshake.</summary>
    public bool IsAuthenticated => _authenticated && !_disposed;

    /// <summary>True after a finished handshake. The record layer is always encrypted.</summary>
    public bool IsEncrypted => IsAuthenticated;

    /// <summary>True after a finished handshake. TLS 1.3 authenticates the transcript.</summary>
    public bool IsSigned => IsAuthenticated;

    /// <summary>True when this side authenticated as the server.</summary>
    public bool IsServer => _server;

    /// <summary>True when a client certificate was authenticated.</summary>
    public bool IsMutuallyAuthenticated => _engine?.IsMutuallyAuthenticated == true;

    /// <summary>The negotiated protocol. <see cref="SslProtocols.None"/> until the handshake finishes.</summary>
    public SslProtocols SslProtocol => _authenticated ? _engine!.NegotiatedProtocol : SslProtocols.None;

    /// <summary>The negotiated cipher suite.</summary>
    public TlsCipherSuite NegotiatedCipherSuite => _authenticated ? (TlsCipherSuite)_engine!.SelectedCipher : TlsCipherSuite.TLS_AES_128_GCM_SHA256;

    /// <summary>The negotiated application protocol, or the empty protocol.</summary>
    public SslApplicationProtocol NegotiatedApplicationProtocol
    {
        get
        {
            string? protocol = _engine?.SelectedApplicationProtocol;
            return string.IsNullOrEmpty(protocol) ? default : new SslApplicationProtocol(protocol);
        }
    }

    /// <summary>The peer leaf, or null before the handshake produces one.</summary>
    public X509Certificate? RemoteCertificate => _engine?.RemoteCertificate;

    /// <summary>The local leaf used for authentication, or null.</summary>
    public X509Certificate? LocalCertificate => _engine?.LocalCertificate;

    /// <summary>The name passed to client authentication, or the server name from the ClientHello.</summary>
    public string TargetHostName => _clientOptions?.TargetHost ?? _engine?.ClientHello?.ServerName ?? string.Empty;

    /// <summary>True when the peer accepted 0-RTT early data on this handshake.</summary>
    public bool EarlyDataAccepted => _engine?.EarlyDataAccepted == true;

    /// <summary>
    /// True when this connection put 0-RTT bytes on the wire or accepted them.
    /// Those bytes are encrypted under the resumption PSK and are not forward secret.
    /// </summary>
    public bool EarlyDataLacksForwardSecrecy => _engine?.EarlyDataLacksForwardSecrecy == true;

    /// <summary>The fingerprint profile's fidelity, or the built-in hello's fidelity when no profile is set. FIPS policy reports <see cref="TlsFingerprintFidelity.ReducedFipsPolicy"/>.</summary>
    public TlsFingerprintFidelity FingerprintFidelity =>
        EffectivePolicy == TlsAlgorithmPolicy.FipsApprovedOnly
            ? TlsFingerprintFidelity.ReducedFipsPolicy
            : _options.FingerprintProfile?.Fidelity ?? TlsFingerprintFidelity.ReducedNoPostQuantum;

    internal bool AcceptedResumption => _engine?.AcceptedResumption == true;

    /// <inheritdoc />
    public override bool CanRead => !_disposed && _inner.CanRead;

    /// <inheritdoc />
    public override bool CanWrite => !_disposed && !_shutdown && _inner.CanWrite;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Authenticates as the client.</summary>
    /// <param name="options">The client authentication options.</param>
    public void AuthenticateAsClient(SslClientAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        LockBoth();
        try
        {
            PrepareClient(options);
            DriveSync();
        }
        finally
        {
            UnlockBoth();
        }
    }

    /// <summary>
    ///     Prepares a client handshake without running it, so a caller that owns a non-blocking transport can
    ///     step the handshake from readiness events on its own thread.
    /// </summary>
    internal void BeginClientHandshakeNonBlocking(SslClientAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        PrepareClient(options);
    }

    /// <summary>
    ///     Advances a prepared client handshake until it completes or its transport has no more input. The
    ///     transport writes into an <see cref="ITlsHandshakeReadSource" /> when it has one, so a non-blocking
    ///     caller never blocks a thread in a socket read.
    /// </summary>
    internal bool AdvanceClientHandshakeNonBlocking()
    {
        while (_engine!.State != TlsEngineState.Connected)
        {
            int consumed = Pump(WriteSync);
            if (_engine.State == TlsEngineState.Connected)
            {
                return true;
            }

            if (consumed == 0 || _inboundUsed >= _inboundCount)
            {
                if (!TryFillNonBlocking())
                {
                    return false;
                }
            }
        }

        return true;
    }

    private bool TryFillNonBlocking()
    {
        CompactInbound();
        if (_inboundCount == _inbound.Length)
        {
            throw new IOException(RecordTooLargeMessage);
        }

        if (_inner is not ITlsHandshakeReadSource source)
        {
            FillSync();
            return true;
        }

        if (!source.TryReadHandshakeInput(_inbound.AsSpan(_inboundCount), out int read))
        {
            return false;
        }

        if (read == 0)
        {
            NoteTransportEof();
            return true;
        }

        _inboundCount += read;
        return true;
    }
    /// <summary>Authenticates as the client.</summary>
    /// <param name="options">The client authentication options.</param>
    /// <param name="cancellationToken">Cancels the transport reads and writes.</param>
    /// <returns>A task that completes when the handshake finishes.</returns>
    public Task AuthenticateAsClientAsync(SslClientAuthenticationOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return AuthenticateClientAsync(options, cancellationToken);
    }

    /// <summary>Authenticates as the server with one set of options.</summary>
    /// <param name="options">The server authentication options.</param>
    public void AuthenticateAsServer(SslServerAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        LockBoth();
        try
        {
            PrepareServer(options);
            DriveSync();
        }
        finally
        {
            UnlockBoth();
        }
    }

    /// <summary>Authenticates as the server with one set of options.</summary>
    /// <param name="options">The server authentication options.</param>
    /// <returns>A task that completes when the handshake finishes.</returns>
    public Task AuthenticateAsServerAsync(SslServerAuthenticationOptions options)
    {
        return AuthenticateAsServerAsync(options, default);
    }

    /// <summary>Authenticates as the server with one set of options.</summary>
    /// <param name="options">The server authentication options.</param>
    /// <param name="cancellationToken">Cancels the transport reads and writes.</param>
    /// <returns>A task that completes when the handshake finishes.</returns>
    public Task AuthenticateAsServerAsync(SslServerAuthenticationOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return AuthenticateServerAsync(options, null, null, cancellationToken);
    }

    /// <summary>Authenticates as the server and selects options after the ClientHello.</summary>
    /// <param name="callback">The selection callback.</param>
    /// <param name="state">State passed to <paramref name="callback"/>.</param>
    /// <param name="cancellationToken">Cancels the transport reads and writes.</param>
    /// <returns>A task that completes when the handshake finishes.</returns>
    public Task AuthenticateAsServerAsync(TlsServerOptionsSelectionCallback callback, object? state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return AuthenticateServerAsync(null, callback, state, cancellationToken);
    }

    /// <summary>Sends <c>close_notify</c> and refuses further writes.</summary>
    /// <returns>A task that completes when the alert has been written.</returns>
    public async Task ShutdownAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _writeGate.EnterAsync().ConfigureAwait(false);
        try
        {
            EnsureAuthenticated();
            if (_shutdown)
            {
                return;
            }

            int written = _engine!.ProtectAlert(1, 0, _encrypt);
            await _inner.WriteAsync(_encrypt.AsMemory(0, written)).ConfigureAwait(false);
            _shutdown = true;
        }
        finally
        {
            ExitWrite();
        }
    }

    /// <summary>Post-handshake client authentication is not supported.</summary>
    /// <param name="cancellationToken">Unused.</param>
    /// <returns>This method does not return.</returns>
    public Task NegotiateClientCertificateAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        throw new NotSupportedException("Post-handshake client authentication is not supported.");
    }

    /// <summary>Exports keying material from the TLS 1.3 exporter master secret.</summary>
    /// <param name="destination">The buffer that receives the material.</param>
    /// <param name="label">The exporter label.</param>
    /// <param name="context">The exporter context. Empty is allowed.</param>
    public void ExportKeyingMaterial(Span<byte> destination, string label, ReadOnlySpan<byte> context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(label);
        EnsureAuthenticated();
        _engine!.ExportKeyingMaterial(label, context, destination);
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _readGate.Enter();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureAuthenticated();
            ThrowIfBroken();
            if (buffer.Length == 0)
            {
                WaitForRecordSync();
                return 0;
            }

            while (_engine!.PlaintextAvailable == 0 && !_readClosed && _engine.State != TlsEngineState.Closed)
            {
                if (NeedsMoreSocketBytes())
                {
                    FillSync();
                }

                if (TryConsumeBuffered(buffer, out int produced, out bool control))
                {
                    if (TryFinishConsumed(buffer, produced, control, out int done))
                    {
                        return done;
                    }

                    continue;
                }

                PumpOneSync();
            }

            if (_engine.PlaintextAvailable == 0)
            {
                return 0;
            }

            return _engine.ReadPlaintext(buffer);
        }
        finally
        {
            ReleaseInboundIfDrained();
            _readGate.Exit();
        }
    }

    private bool TryFinishConsumed(Span<byte> buffer, int produced, bool control, out int done)
    {
        if (control)
        {
            ApplyDirectControlSync();
        }

        if (produced > 0)
        {
            done = produced;
            return true;
        }

        if (_engine!.PlaintextAvailable > 0)
        {
            done = _engine.ReadPlaintext(buffer);
            return true;
        }

        done = 0;
        return false;
    }

    /// <inheritdoc />
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(cancellationToken);
        }

        if (buffer.Length > 0 && _authenticated && !_disposed && !_broken && _readGate.TryEnter())
        {
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                while (_engine!.PlaintextAvailable > 0 || !NeedsMoreSocketBytes())
                {
                    BufferedRead step = TakeBuffered(buffer.Span, out int produced);
                    if (step == BufferedRead.Done)
                    {
                        return new ValueTask<int>(produced);
                    }

                    if (step == BufferedRead.Break)
                    {
                        break;
                    }
                }
            }
            finally
            {
                ReleaseInboundIfDrained();
                _readGate.Exit();
            }
        }

        return ReadAsyncSlowReusable(buffer, cancellationToken);
    }

    /// <summary>
    /// One reusable read operation per stream. A second read that overlaps the first keeps the async method.
    /// </summary>
    private ValueTask<int> ReadAsyncSlowReusable(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _slowReadClaim, 1, 0) != 0)
        {
            Interlocked.Increment(ref _slowReadFallbacks);
            return ReadAsyncSlow(buffer, cancellationToken);
        }

        try
        {
            SlowReadSource source = _slowRead ??= new SlowReadSource(this);
            return source.Run(buffer, cancellationToken);
        }
        catch
        {
            ReleaseSlowReadClaim();
            throw;
        }
    }

    private void ReleaseSlowReadClaim() => Interlocked.Exchange(ref _slowReadClaim, 0);

    private enum BufferedRead
    {
        Continue,
        Break,
        Done,
    }

    private BufferedRead TakeBuffered(Span<byte> buffer, out int produced)
    {
        TlsEngine engine = _engine!;
        if (_readClosed || engine.State == TlsEngineState.Closed)
        {
            produced = engine.PlaintextAvailable > 0 ? engine.ReadPlaintext(buffer) : 0;
            return BufferedRead.Done;
        }

        if (engine.PlaintextAvailable > 0)
        {
            produced = engine.ReadPlaintext(buffer);
            return BufferedRead.Done;
        }

        if (!TryConsumeBuffered(buffer, out produced, out bool control))
        {
            return BufferedRead.Break;
        }

        if (control)
        {
            ApplyDirectControlSync();
        }

        if (produced > 0)
        {
            return BufferedRead.Done;
        }

        if (engine.PlaintextAvailable > 0)
        {
            produced = engine.ReadPlaintext(buffer);
            return BufferedRead.Done;
        }

        return BufferedRead.Continue;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReadAsyncSlow(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _readGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureAuthenticated();
            ThrowIfBroken();
            while (_engine!.PlaintextAvailable == 0 && !_readClosed && _engine.State != TlsEngineState.Closed)
            {
                if (NeedsMoreSocketBytes())
                {
                    CompactInbound();
                    if (_inboundCount == _inbound.Length)
                    {
                        throw new IOException(RecordTooLargeMessage);
                    }

                    int read;
                    try
                    {
                        read = await _inner.ReadAsync(_inbound.AsMemory(_inboundCount), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        _broken = true;
                        throw;
                    }

                    NoteSocketRead(read);
                }

                if (TryConsumeBuffered(buffer.Span, out int produced, out bool control))
                {
                    if (control)
                    {
                        await FlushReadControlAsync(cancellationToken).ConfigureAwait(false);
                    }

                    if (produced > 0)
                    {
                        return produced;
                    }

                    if (_engine.PlaintextAvailable > 0)
                    {
                        return _engine.ReadPlaintext(buffer.Span);
                    }

                    continue;
                }

                _pull.Clear();
                _engine.Advance(Unconsumed(), out int consumed, _pull);
                _inboundUsed += consumed;
                await FlushReadControlAsync(cancellationToken).ConfigureAwait(false);
                if (consumed == 0 && _engine.PlaintextAvailable == 0 && !_readClosed && NeedsMoreSocketBytes())
                {
                    CompactInbound();
                    if (_inboundCount == _inbound.Length)
                    {
                        throw new IOException(RecordTooLargeMessage);
                    }

                    int read;
                    try
                    {
                        read = await _inner.ReadAsync(_inbound.AsMemory(_inboundCount), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        _broken = true;
                        throw;
                    }

                    NoteSocketRead(read);
                }
            }

            if (buffer.Length == 0 || _engine.PlaintextAvailable == 0)
            {
                return 0;
            }

            return _engine.ReadPlaintext(buffer.Span);
        }
        finally
        {
            ReleaseInboundIfDrained();
            _readGate.Exit();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FlushReadControlAsync(CancellationToken cancellationToken)
    {
        if (_pull.Bytes.Length > 0)
        {
            await _inner.WriteAsync(_pull.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }

        if (_engine!.HasDeferredAlert)
        {
            await SealDeferredAlertAsync(cancellationToken).ConfigureAwait(false);
        }

        NoteReadEvents(_pull);
        if (_engine.KeyUpdateResponseNeeded)
        {
            await TrySendKeyUpdateFromReaderAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void NoteSocketRead(int read)
    {
        if (read == 0)
        {
            NoteTransportEof();
            return;
        }

        _inboundCount += read;
    }

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        Write(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _writeGate.Enter();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            WriteLocked(buffer);
        }
        finally
        {
            ExitWrite();
        }
    }

    /// <inheritdoc />
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        if (buffer.Length == 0 && !_disposed && _authenticated && !_shutdown && !_broken)
        {
            return default;
        }

        if (buffer.Length is > 0 and <= TlsRecordProtector.MaxPlaintext
            && _authenticated
            && !_disposed
            && !_broken
            && !_shutdown
            && _engine is not null
            && !_engine.KeyUpdateResponseNeeded
            && !_engine.WriteKeyUpdateDue
            && !_engine.SendKeyUpdate
            && _writeGate.TryEnter())
        {
            bool release = true;
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                int written = _engine.ProtectApplication(buffer.Span, _encrypt);
                ValueTask write;
                try
                {
                    write = _inner.WriteAsync(_encrypt.AsMemory(0, written), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    _broken = true;
                    throw;
                }

                if (write.IsCompletedSuccessfully)
                {
                    write.GetAwaiter().GetResult();
                    return default;
                }

                release = false;
                return FinishWriteAsync(write);
            }
            finally
            {
                if (release)
                {
                    ExitWrite();
                }
            }
        }

        return WriteAsyncSlow(buffer, cancellationToken);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FinishWriteAsync(ValueTask write)
    {
        try
        {
            await write.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _broken = true;
            throw;
        }
        finally
        {
            ExitWrite();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteAsyncSlow(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _writeGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureAuthenticated();
            if (_shutdown)
            {
                throw new InvalidOperationException(ShutdownWrite);
            }

            if (buffer.Length == 0)
            {
                return;
            }

            if (_batchWrites && buffer.Length > TlsRecordProtector.MaxPlaintext)
            {
                await WriteBatchedAsync(buffer, cancellationToken).ConfigureAwait(false);
                return;
            }

            ReadOnlyMemory<byte> rest = buffer;
            while (rest.Length > 0)
            {
                await SendPendingKeyUpdateAsync(cancellationToken).ConfigureAwait(false);
                int count = rest.Length < TlsRecordProtector.MaxPlaintext ? rest.Length : TlsRecordProtector.MaxPlaintext;
                int written = _engine!.ProtectApplication(rest.Span[..count], _encrypt);
                try
                {
                    await _inner.WriteAsync(_encrypt.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _broken = true;
                    throw;
                }

                rest = rest[count..];
            }
        }
        finally
        {
            ExitWrite();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteBatchedAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        byte[] batch = RentCiphertextBatch();
        int used = 0;
        int plainCap = BatchedPlaintext();
        int overhead = BatchedOverhead();
        ReadOnlyMemory<byte> rest = buffer;
        try
        {
            while (rest.Length > 0)
            {
                if (KeyUpdatePending())
                {
                    used = await FlushBatchAsync(batch, used, cancellationToken).ConfigureAwait(false);
                    await SendPendingKeyUpdateAsync(cancellationToken).ConfigureAwait(false);
                }

                int count = rest.Length < plainCap ? rest.Length : plainCap;
                if (used > 0 && used + count + overhead > BatchCapacity)
                {
                    used = await FlushBatchAsync(batch, used, cancellationToken).ConfigureAwait(false);
                }

                used += _engine!.ProtectApplication(rest.Span[..count], batch.AsSpan(used));
                rest = rest[count..];
            }

            await FlushBatchAsync(batch, used, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReturnCiphertextBatch(batch);
        }
    }

    /// <summary>
    ///     Rents one 64 KiB ciphertext batch for a single <c>Write</c>. The batch is returned to the
    ///     shared pool as soon as that write completes, so a connection that bulk-writes once and then
    ///     idles — or one of many connections each writing one body — never holds a slab between
    ///     writes. The buffer is not cleared on return: it only ever holds sealed records.
    /// </summary>
    private byte[] RentCiphertextBatch()
    {
        _ciphertextBatchRents++;
        _ciphertextBatchOutstanding = true;
        return ArrayPool<byte>.Shared.Rent(BatchCapacity);
    }

    /// <summary>
    /// Returns a ciphertext slab to the shared pool without clearing it. The bytes are sealed TLS
    /// records — public wire material with no plaintext and no key material in them — so wiping
    /// 64 KiB per batch would cost a memset per write and buy nothing.
    /// </summary>
    private void ReturnCiphertextBatch(byte[] batch)
    {
        _ciphertextBatchOutstanding = false;
        ArrayPool<byte>.Shared.Return(batch, clearArray: false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> FlushBatchAsync(byte[] batch, int used, CancellationToken cancellationToken)
    {
        if (used > 0)
        {
            try
            {
                await _inner.WriteAsync(batch.AsMemory(0, used), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _broken = true;
                throw;
            }
        }

        return 0;
    }
    /// <inheritdoc />
    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _inner.Flush();
    }

    /// <inheritdoc />
    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _inner.FlushAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) == 0)
        {
            _disposed = true;
            if (!_leaveInnerOpen && !_detached)
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }

            await _readGate.EnterAsync().ConfigureAwait(false);
            await _writeGate.EnterAsync().ConfigureAwait(false);
            _engine?.Dispose();
            ReleaseInbound();
            ReturnEncrypt();
            _writeGate.Exit();
            _readGate.Exit();
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposeStarted, 1) == 0)
        {
            _disposed = true;
            if (!_leaveInnerOpen && !_detached)
            {
                _inner.Dispose();
            }

            _readGate.Enter();
            _writeGate.Enter();
            _engine?.Dispose();
            ReleaseInbound();
            ReturnEncrypt();
            _writeGate.Exit();
            _readGate.Exit();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Transfers the record-layer state to the caller so the inline reactor or a
    /// <see cref="TlsRecordLayerStream"/> can take over. Returns null when the stream is not in a
    /// detachable state. On success this stream leaves the transport open on dispose and no longer
    /// disposes the traffic protectors.
    /// </summary>
    internal TlsStreamDetach? TryDetach()
    {
        if (!_authenticated
            || _disposed
            || _broken
            || _shutdown
            || _readClosed
            || _ciphertextBatchOutstanding
            || _engine is null
            || _engine.KeyUpdateResponseNeeded
            || _engine.WriteKeyUpdateDue
            || _engine.SendKeyUpdate)
        {
            return null;
        }

        TlsTrafficKeys? keys = _engine.DetachTraffic();
        if (keys is null)
        {
            return null;
        }

        byte[]? ciphertext = _inboundStorage;
        int ciphertextOffset = _inboundUsed;
        int ciphertextLength = _inboundCount - _inboundUsed;
        _inboundStorage = null;
        _inboundCount = 0;
        _inboundUsed = 0;

        byte[]? plaintext = _engine.DetachPlaintext(out int plaintextOffset, out int plaintextLength);
        _detached = true;
        return new TlsStreamDetach(
            keys.Value,
            _inner,
            _leaveInnerOpen,
            ciphertext,
            ciphertextOffset,
            ciphertextLength,
            plaintext,
            plaintextOffset,
            plaintextLength,
            _engine.NegotiatedProtocol,
            (TlsCipherSuite)_engine.SelectedCipher);
    }

    internal void UpdateKeys()
    {
        if (_engine is not null)
        {
            _engine.SendKeyUpdate = true;
        }
    }

    private async Task AuthenticateClientAsync(SslClientAuthenticationOptions options, CancellationToken cancellationToken)
    {
        await LockBothAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PrepareClient(options);
            await DriveAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            UnlockBoth();
        }
    }

    private async Task AuthenticateServerAsync(SslServerAuthenticationOptions? options, TlsServerOptionsSelectionCallback? callback, object? state, CancellationToken cancellationToken)
    {
        await LockBothAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PrepareServer(options ?? new SslServerAuthenticationOptions());
            _selectionCallback = callback;
            _selectionState = state;
            await DriveAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _selectionCallback = null;
            UnlockBoth();
        }
    }

    private TlsServerOptionsSelectionCallback? _selectionCallback;
    private object? _selectionState;

    private void PrepareClient(SslClientAuthenticationOptions options)
    {
        if (_engine is not null)
        {
            throw new InvalidOperationException("The stream is already authenticated.");
        }

        TlsAlgorithmPolicy policy = RequirePolicy();
        ValidateProtocols(options.EnabledSslProtocols);
        SslProtocols protocols = EffectiveProtocols(options.EnabledSslProtocols);
        if (options.CipherSuitesPolicy is not null && !AllowsAes128(options.CipherSuitesPolicy, protocols))
        {
            throw new AuthenticationException(protocols == SslProtocols.Tls12
                ? "The cipher suite policy does not include a TLS 1.2 ECDHE AEAD suite."
                : "The cipher suite policy does not include TLS_AES_128_GCM_SHA256.");
        }

        _clientOptions = options;
        _engine = new TlsEngine(TlsRole.Client, serverName: options.TargetHost, entropy: _options.Entropy, cache: _options.SessionCache)
        {
            ClientCipherSuites = _options.CipherSuites ?? CipherIds(options.CipherSuitesPolicy),
            TrustAnchors = _options.TrustAnchors,
            RevocationMode = options.CertificateRevocationCheckMode,
            LocalCertificate = FirstCertificate(options.ClientCertificates),
            ApplicationProtocols = ProtocolNames(options.ApplicationProtocols),
            OfferStatusRequest = true,
            AlgorithmPolicy = policy,
            EnabledProtocols = protocols,
            DeferSealedAlerts = true,
            FingerprintProfile = _options.FingerprintProfile,
            EnableEarlyData = _options.EnableEarlyData && _options.FingerprintProfile is null,
            EarlyDataReplay = _options.EarlyDataReplay,
            EarlyApplicationData = _options.EnableEarlyData && _options.FingerprintProfile is null ? _options.EarlyData : null,
            SendOversizedEarlyData = _options.SendOversizedEarlyData,
        };
        if (options.LocalCertificateSelectionCallback is { } select)
        {
            TlsEngine engine = _engine;
            X509CertificateCollection localCertificates = options.ClientCertificates ?? new X509CertificateCollection();
            string targetHost = options.TargetHost ?? string.Empty;
            engine.ChooseLocalCertificate = issuers =>
            {
                X509Certificate? chosen = select(this, targetHost, localCertificates, engine.RemoteCertificate, issuers ?? []);
                return chosen as X509Certificate2;
            };
        }
    }

    private void PrepareServer(SslServerAuthenticationOptions options)
    {
        if (_engine is not null)
        {
            throw new InvalidOperationException("The stream is already authenticated.");
        }

        TlsAlgorithmPolicy policy = RequirePolicy();
        ValidateProtocols(options.EnabledSslProtocols);
        _serverOptions = options;
        _server = true;
        _engine = new TlsEngine(TlsRole.Server, entropy: _options.Entropy, cache: _options.SessionCache)
        {
            AlgorithmPolicy = policy,
            EnabledProtocols = EffectiveProtocols(options.EnabledSslProtocols),
            RevocationMode = options.CertificateRevocationCheckMode,
            SuppressExtendedMasterSecret = _options.SuppressExtendedMasterSecret,
            DeferSealedAlerts = true,
            EnableEarlyData = _options.EnableEarlyData && _options.EarlyDataReplay is not null,
            EarlyDataReplay = _options.EarlyDataReplay,
        };
    }

    private TlsAlgorithmPolicy EffectivePolicy =>
        FipsEnvironment.IsEnabled() || _options.AlgorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly
            ? TlsAlgorithmPolicy.FipsApprovedOnly
            : TlsAlgorithmPolicy.Default;

    private TlsAlgorithmPolicy RequirePolicy()
    {
        if (FipsEnvironment.IsEnabled() && !_options.AllowManagedStackUnderFips && !FipsEnvironment.OverrideIsSet())
        {
            throw new NotSupportedException(
                "The managed TLS stack is disabled while FIPS mode is on. Set TlsStreamOptions.AllowManagedStackUnderFips or TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1.");
        }

        return EffectivePolicy;
    }

    private void DriveSync()
    {
        while (_engine!.State != TlsEngineState.Connected)
        {
            int consumed = Pump(WriteSync);
            if (_engine.State == TlsEngineState.Connected)
            {
                return;
            }

            if (consumed == 0 || _inboundUsed >= _inboundCount)
            {
                FillSync();
            }
        }
    }

    private async Task DriveAsync(CancellationToken cancellationToken)
    {
        while (_engine!.State != TlsEngineState.Connected)
        {
            int consumed = await PumpAsync(cancellationToken).ConfigureAwait(false);
            if (_engine.State == TlsEngineState.Connected)
            {
                return;
            }

            if (consumed == 0 || _inboundUsed >= _inboundCount)
            {
                await FillAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private int Pump(Action<ReadOnlySpan<byte>> write)
    {
        TlsOutput output = _pull;
        _engine!.Advance(Unconsumed(), out int consumed, output);
        _inboundUsed += consumed;
        if (output.Bytes.Length > 0)
        {
            write(output.Bytes);
        }

        WriteDeferredAlert();
        Apply(output, write);
        WriteDeferredAlert();
        FinishDrive();
        return consumed;
    }

    private async Task<int> PumpAsync(CancellationToken cancellationToken)
    {
        TlsOutput output = _pull;
        _engine!.Advance(Unconsumed(), out int consumed, output);
        _inboundUsed += consumed;
        if (output.Bytes.Length > 0)
        {
            await _inner.WriteAsync(output.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }

        await WriteDeferredAlertAsync(cancellationToken).ConfigureAwait(false);
        await ApplyAsync(output, cancellationToken).ConfigureAwait(false);
        await WriteDeferredAlertAsync(cancellationToken).ConfigureAwait(false);
        FinishDrive();
        return consumed;
    }

    private bool _releasedAfterHandshake;

    // The output of a decision the handshake paused for. It is separate from the pump output because
    // the pump events are still being walked while the engine resumes. Reused across decisions and
    // dropped with the other handshake scratch.
    private TlsOutput ResumeOutput() => _resume ??= new TlsOutput();

    private void FinishDrive()
    {
        if (_engine!.State == TlsEngineState.Connected)
        {
            if (!_authenticated)
            {
                _authenticated = true;
                if (_options.KeyLog is not null)
                {
                    _engine.WriteKeyLog(_options.KeyLog);
                }
            }

            // Once, after the handshake record has been consumed. Later records keep
            // the receive and encrypt buffers they rent on first use.
            if (!_releasedAfterHandshake)
            {
                _releasedAfterHandshake = true;
                _pull.Release();
                _resume?.Release();
                _resume = null;
                _engine.ReleaseIdleBuffers();
                if (_inboundUsed >= _inboundCount)
                {
                    ReleaseInbound();
                }

                ReturnEncrypt();
            }

            return;
        }

        if (_engine.State == TlsEngineState.Closed)
        {
            throw new TlsAlertException(_engine.LastLocalAlert, sent: true);
        }
    }

    private Span<byte> Unconsumed()
    {
        if (_inboundStorage is null || _inboundUsed >= _inboundCount)
        {
            return Span<byte>.Empty;
        }

        return _inboundStorage.AsSpan(_inboundUsed, _inboundCount - _inboundUsed);
    }

    private void FillSync()
    {
        CompactInbound();
        if (_inboundCount == _inbound.Length)
        {
            throw new IOException(RecordTooLargeMessage);
        }

        int read = _inner.Read(_inbound.AsSpan(_inboundCount));
        if (read == 0)
        {
            NoteTransportEof();
            return;
        }

        _inboundCount += read;
    }

    private async Task FillAsync(CancellationToken cancellationToken)
    {
        CompactInbound();
        if (_inboundCount == _inbound.Length)
        {
            throw new IOException(RecordTooLargeMessage);
        }

        int read;
        try
        {
            read = await _inner.ReadAsync(_inbound.AsMemory(_inboundCount), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _broken = true;
            throw;
        }
        if (read == 0)
        {
            NoteTransportEof();
            return;
        }

        _inboundCount += read;
    }

    private void ReleaseInbound()
    {
        byte[]? storage = _inboundStorage;
        _inboundStorage = null;
        if (storage is not null)
        {
            InboundBufferPool.Return(storage);
        }

        _inboundCount = 0;
        _inboundUsed = 0;
    }

    private void CompactInbound()
    {
        if (_inboundUsed >= _inboundCount)
        {
            _inboundCount = 0;
            _inboundUsed = 0;
            return;
        }

        if (_inboundUsed == 0)
        {
            return;
        }

        int rest = _inboundCount - _inboundUsed;
        if (rest > 0)
        {
            Buffer.BlockCopy(_inbound, _inboundUsed, _inbound, 0, rest);
        }

        _inboundCount = rest;
        _inboundUsed = 0;
    }

    private void Apply(TlsOutput output, Action<ReadOnlySpan<byte>> write)
    {
        for (int i = 0; i < output.EventCount; i++)
        {
            TlsEvent ev = output.Event(i);
            if (ev.Kind == TlsEventKind.ServerCertificateReceived)
            {
                ApplyServerCertificate(write);
            }
            else if (ev.Kind == TlsEventKind.ClientCertificateReceived)
            {
                ApplyClientCertificate(write);
            }
            else if (ev.Kind == TlsEventKind.ClientHelloReceived)
            {
                ApplyClientHello(write);
            }
            else if (ev.Kind == TlsEventKind.PeerAlert)
            {
                throw new TlsAlertException(ev.Alert, sent: false);
            }
            else
            {
                _ = ev.Kind;
            }
        }
    }

    private void ApplyServerCertificate(Action<ReadOnlySpan<byte>> write)
    {
        TlsOutput resumed = ResumeOutput();
        try
        {
            TlsCertificateDecision.ThrowIfRejected(_engine!.ServerCertificateErrors, _clientOptions?.RemoteCertificateValidationCallback, this, _engine.RemoteCertificate, _engine.ServerChain);
            _engine.Resume(true, resumed);
        }
        catch (AuthenticationException)
        {
            _engine!.Resume(false, resumed);
            WriteResumed(resumed, write);
            WriteDeferredAlert();
            _engine.ReleaseServerCheck();
            throw;
        }

        _engine.ReleaseServerCheck();
        WriteResumed(resumed, write);
        WriteDeferredAlert();
        NoteCompleted(resumed);
    }

    private void ApplyClientCertificate(Action<ReadOnlySpan<byte>> write)
    {
        TlsOutput resumed = ResumeOutput();
        try
        {
            TlsCertificateDecision.ThrowIfRejected(_engine!.ClientCertificateErrors, _serverOptions?.RemoteCertificateValidationCallback, this, _engine.RemoteCertificate, _engine.ClientChain);
            _engine.Resume(true, resumed);
        }
        catch (AuthenticationException)
        {
            _engine!.Resume(false, resumed);
            WriteResumed(resumed, write);
            WriteDeferredAlert();
            _engine.ReleaseClientCheck();
            throw;
        }

        _engine.ReleaseClientCheck();
        WriteResumed(resumed, write);
        WriteDeferredAlert();
        NoteCompleted(resumed);
    }

    private static void WriteResumed(TlsOutput resumed, Action<ReadOnlySpan<byte>> write)
    {
        if (resumed.Bytes.Length > 0)
        {
            write(resumed.Bytes);
        }
    }

    private void ApplyClientHello(Action<ReadOnlySpan<byte>> write)
    {
        if (_selectionCallback is not null)
        {
            throw new InvalidOperationException("The selection callback requires AuthenticateAsServerAsync.");
        }

        TlsOutput resumed = ResumeOutput();
        _engine!.Resume(_ => BuildSelection(_serverOptions!), resumed);
        WriteResumed(resumed, write);
        WriteDeferredAlert();
        NoteCompleted(resumed);
    }

    private async Task ApplyAsync(TlsOutput output, CancellationToken cancellationToken)
    {
        for (int i = 0; i < output.EventCount; i++)
        {
            TlsEvent ev = output.Event(i);
            if (ev.Kind == TlsEventKind.ServerCertificateReceived)
            {
                await ApplyServerCertificateAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (ev.Kind == TlsEventKind.ClientCertificateReceived)
            {
                await ApplyClientCertificateAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (ev.Kind == TlsEventKind.ClientHelloReceived)
            {
                await ApplyClientHelloAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (ev.Kind == TlsEventKind.PeerAlert)
            {
                throw new TlsAlertException(ev.Alert, sent: false);
            }
            else
            {
                _ = ev.Kind;
            }
        }
    }

    private async Task ApplyServerCertificateAsync(CancellationToken cancellationToken)
    {
        TlsOutput resumed = ResumeOutput();
        try
        {
            TlsCertificateDecision.ThrowIfRejected(_engine!.ServerCertificateErrors, _clientOptions?.RemoteCertificateValidationCallback, this, _engine.RemoteCertificate, _engine.ServerChain);
            _engine.Resume(true, resumed);
        }
        catch (AuthenticationException)
        {
            _engine!.Resume(false, resumed);
            await WriteResumedAsync(resumed, cancellationToken).ConfigureAwait(false);
            _engine.ReleaseServerCheck();
            throw;
        }

        _engine.ReleaseServerCheck();
        await WriteResumedAsync(resumed, cancellationToken).ConfigureAwait(false);
        NoteCompleted(resumed);
    }

    private async Task ApplyClientCertificateAsync(CancellationToken cancellationToken)
    {
        TlsOutput resumed = ResumeOutput();
        try
        {
            TlsCertificateDecision.ThrowIfRejected(_engine!.ClientCertificateErrors, _serverOptions?.RemoteCertificateValidationCallback, this, _engine.RemoteCertificate, _engine.ClientChain);
            _engine.Resume(true, resumed);
        }
        catch (AuthenticationException)
        {
            _engine!.Resume(false, resumed);
            await WriteResumedAsync(resumed, cancellationToken).ConfigureAwait(false);
            _engine.ReleaseClientCheck();
            throw;
        }

        _engine.ReleaseClientCheck();
        await WriteResumedAsync(resumed, cancellationToken).ConfigureAwait(false);
        NoteCompleted(resumed);
    }

    private async Task WriteResumedAsync(TlsOutput resumed, CancellationToken cancellationToken)
    {
        if (resumed.Bytes.Length > 0)
        {
            await _inner.WriteAsync(resumed.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }

        await WriteDeferredAlertAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyClientHelloAsync(CancellationToken cancellationToken)
    {
        if (_selectionCallback is not null)
        {
            string name = _engine!.ClientHello?.ServerName ?? string.Empty;
            SslServerAuthenticationOptions chosen = await _selectionCallback(this, new SslClientHelloInfo(name, _engine.ClientOfferedProtocols), _selectionState, cancellationToken).ConfigureAwait(false);
            _serverOptions = chosen;
            _engine.RevocationMode = chosen.CertificateRevocationCheckMode;
        }

        TlsOutput resumed = ResumeOutput();
        _engine!.Resume(_ => BuildSelection(_serverOptions!), resumed);
        await WriteResumedAsync(resumed, cancellationToken).ConfigureAwait(false);
        NoteCompleted(resumed);
    }

    private void SealDeferredAlertSync()
    {
        if (_engine is not { HasDeferredAlert: true })
        {
            return;
        }

        _writeGate.Enter();
        try
        {
            WriteDeferredAlert();
        }
        finally
        {
            ExitWrite();
        }
    }

    private async Task SealDeferredAlertAsync(CancellationToken cancellationToken)
    {
        if (_engine is not { HasDeferredAlert: true })
        {
            return;
        }

        await _writeGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteDeferredAlertAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitWrite();
        }
    }

    // The handshake already holds the write lock. Taking it again deadlocks,
    // so the alert never reaches the socket.
    private void WriteDeferredAlert()
    {
        if (_engine is not { HasDeferredAlert: true })
        {
            return;
        }

        int written = _engine.ProtectAlert(2, _engine.LastLocalAlert, _encrypt);
        _engine.ClearDeferredAlert();
        try
        {
            _inner.Write(_encrypt.AsSpan(0, written));
        }
        catch (Exception error) when (IsPeerDisconnect(error))
        {
            // The peer already reset the transport. A fatal alert still has to surface as the TLS
            // failure; a broken pipe while the handshake is open is the caller's error.
            _broken = true;
            if (_engine.State != TlsEngineState.Closed)
            {
                throw;
            }
        }
    }

    private async Task WriteDeferredAlertAsync(CancellationToken cancellationToken)
    {
        if (_engine is not { HasDeferredAlert: true })
        {
            return;
        }

        int written = _engine.ProtectAlert(2, _engine.LastLocalAlert, _encrypt);
        _engine.ClearDeferredAlert();
        try
        {
            await _inner.WriteAsync(_encrypt.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsPeerDisconnect(error))
        {
            _broken = true;
            if (_engine.State != TlsEngineState.Closed)
            {
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            _broken = true;
            throw;
        }
    }

    private static bool IsPeerDisconnect(Exception error) => error is IOException or SocketException;

    private void NoteCompleted(TlsOutput output)
    {
        for (int i = 0; i < output.EventCount; i++)
        {
            if (output.Event(i).Kind == TlsEventKind.HandshakeCompleted)
            {
                _authenticated = true;
                if (_options.KeyLog is not null)
                {
                    _engine!.WriteKeyLog(_options.KeyLog);
                }

                _engine!.ReleaseIdleBuffers();
            }
        }
    }

    private void PullSync()
    {
        ThrowIfBroken();
        while (_engine!.PlaintextAvailable == 0 && !_readClosed && _engine.State != TlsEngineState.Closed)
        {
            PumpOneSync();
        }
    }

    private void PumpOneSync()
    {
        if (NeedsMoreSocketBytes())
        {
            FillSync();
        }

        _pull.Clear();
        _engine!.Advance(Unconsumed(), out int consumed, _pull);
        _inboundUsed += consumed;
        if (_pull.Bytes.Length > 0)
        {
            _inner.Write(_pull.Bytes);
        }

        SealDeferredAlertSync();
        NoteReadEvents(_pull);
        TrySendKeyUpdateFromReaderSync();
        if (consumed == 0 && _engine.PlaintextAvailable == 0 && !_readClosed && NeedsMoreSocketBytes())
        {
            FillSync();
        }
    }

    private bool ShouldPullAnotherRecord(int callerLength)
    {
        if (HasBufferedPlaintext())
        {
            return true;
        }

        // An ioctl on every small read costs a tiny keep-alive GET. Only a body-sized
        // caller buffer is worth another socket read of bytes the kernel already has.
        return callerLength > TlsRecordProtector.MaxPlaintext && HasPendingTransportBytes();
    }

    private bool HasPendingTransportBytes()
    {
        if (_inner is NetworkStream network)
        {
            return network.Socket.Available > 0;
        }

        if (_inner is IPendingByteSource pending)
        {
            return pending.HasPendingBytes();
        }

        return false;
    }

    private bool HasBufferedPlaintext()
    {
        if (_engine is { PlaintextAvailable: > 0 })
        {
            return true;
        }

        return !NeedsMoreSocketBytes();
    }

    private bool NeedsMoreSocketBytes()
    {
        int available = _inboundCount - _inboundUsed;
        if (available < TlsRecordProtector.HeaderLength)
        {
            return true;
        }

        ReadOnlySpan<byte> header = Unconsumed();
        int cipherLength = (header[3] << 8) | header[4];
        if ((uint)cipherLength > TlsRecordProtector.MaxCiphertext)
        {
            return false;
        }

        return available < TlsRecordProtector.HeaderLength + cipherLength;
    }

    private bool TryConsumeBuffered(Span<byte> destination, out int produced, out bool control)
    {
        produced = 0;
        control = false;
        if (_engine is null)
        {
            return false;
        }

        DirectRecordKind kind = _engine.TryDirectRecord(Unconsumed(), destination, _pull, out produced, out int consumed);
        if (kind == DirectRecordKind.Skip)
        {
            return false;
        }

        _inboundUsed += consumed;
        control = kind == DirectRecordKind.Control;
        return true;
    }

    private void ApplyDirectControlSync()
    {
        if (_pull.Bytes.Length > 0)
        {
            _inner.Write(_pull.Bytes);
        }

        SealDeferredAlertSync();
        NoteReadEvents(_pull);
        TrySendKeyUpdateFromReaderSync();
    }

    private void ExitWrite()
    {
        ReturnEncrypt();
        _writeGate.Exit();
    }

    private void ReturnEncrypt()
    {
        byte[]? storage = _encryptStorage;
        _encryptStorage = null;
        if (storage is not null)
        {
            InboundBufferPool.Return(storage);
        }
    }

    private void ReleaseInboundIfDrained()
    {
        if (_inboundStorage is not null && _inboundUsed >= _inboundCount)
        {
            ReleaseInbound();
        }
    }

    private void WaitForRecordSync()
    {
        if (_engine!.PlaintextAvailable > 0 || _readClosed)
        {
            return;
        }

        PullSync();
    }

    private void NoteReadEvents(TlsOutput output)
    {
        for (int i = 0; i < output.EventCount; i++)
        {
            TlsEvent ev = output.Event(i);
            if (ev.Kind == TlsEventKind.PeerAlert)
            {
                if (ev.Alert == 0)
                {
                    _readClosed = true;
                    return;
                }

                throw new IOException("The remote party sent TLS alert " + ev.Alert + ".", new TlsAlertException(ev.Alert, sent: false));
            }
        }

        if (_engine!.State == TlsEngineState.Closed && !_readClosed)
        {
            throw ClosedAlert(output);
        }
    }

    private void WriteLocked(ReadOnlySpan<byte> buffer)
    {
        EnsureAuthenticated();
        if (_shutdown)
        {
            throw new InvalidOperationException(ShutdownWrite);
        }

        if (buffer.Length == 0)
        {
            return;
        }

        if (_batchWrites && buffer.Length > TlsRecordProtector.MaxPlaintext)
        {
            WriteBatchedLocked(buffer);
            return;
        }

        ReadOnlySpan<byte> rest = buffer;
        while (rest.Length > 0)
        {
            SendPendingKeyUpdateSync();
            int count = rest.Length < TlsRecordProtector.MaxPlaintext ? rest.Length : TlsRecordProtector.MaxPlaintext;
            int written = _engine!.ProtectApplication(rest[..count], _encrypt);
            _inner.Write(_encrypt.AsSpan(0, written));
            rest = rest[count..];
        }
    }

    private int BatchedPlaintext() =>
        _engine!.NegotiatedProtocol == SslProtocols.Tls12 ? Tls12BatchedPlaintext : Tls13BatchedPlaintext;

    private int BatchedOverhead() =>
        _engine!.NegotiatedProtocol == SslProtocols.Tls12 ? Tls12RecordOverhead : Tls13RecordOverhead;

    /// <summary>
    /// A write that spans several records over a socket stream, where each transport write is a system call, seals up to <see cref="RecordsPerTransportWrite"/> of them into one rented buffer and hands that to the transport in one call.
    /// A pending key update flushes the batch first, so the records leave in the order they were sealed.
    /// </summary>
    private void WriteBatchedLocked(ReadOnlySpan<byte> buffer)
    {
        byte[] batch = RentCiphertextBatch();
        int used = 0;
        int plainCap = BatchedPlaintext();
        int overhead = BatchedOverhead();
        ReadOnlySpan<byte> rest = buffer;
        try
        {
            while (rest.Length > 0)
            {
                if (KeyUpdatePending())
                {
                    FlushBatchSync(batch, ref used);
                    SendPendingKeyUpdateSync();
                }

                int count = rest.Length < plainCap ? rest.Length : plainCap;
                if (used > 0 && used + count + overhead > BatchCapacity)
                {
                    FlushBatchSync(batch, ref used);
                }

                used += _engine!.ProtectApplication(rest[..count], batch.AsSpan(used));
                rest = rest[count..];
            }

            FlushBatchSync(batch, ref used);
        }
        finally
        {
            ReturnCiphertextBatch(batch);
        }
    }

    private void FlushBatchSync(byte[] batch, ref int used)
    {
        if (used > 0)
        {
            int length = used;
            used = 0;
            _inner.Write(batch.AsSpan(0, length));
        }
    }

    private bool KeyUpdatePending() => _engine!.KeyUpdateResponseNeeded || _engine.WriteKeyUpdateDue || _engine.SendKeyUpdate;

    private void SendPendingKeyUpdateSync()
    {
        if (_engine!.KeyUpdateResponseNeeded || _engine.WriteKeyUpdateDue || _engine.SendKeyUpdate)
        {
            byte request = _engine.KeyUpdateResponseNeeded ? (byte)0 : (byte)1;
            int written = _engine.ProtectKeyUpdate(request, _encrypt);
            _engine.SendKeyUpdate = false;
            _inner.Write(_encrypt.AsSpan(0, written));
        }
    }

    private async Task SendPendingKeyUpdateAsync(CancellationToken cancellationToken)
    {
        if (_engine!.KeyUpdateResponseNeeded || _engine.WriteKeyUpdateDue || _engine.SendKeyUpdate)
        {
            byte request = _engine.KeyUpdateResponseNeeded ? (byte)0 : (byte)1;
            int written = _engine.ProtectKeyUpdate(request, _encrypt);
            _engine.SendKeyUpdate = false;
            try
            {
                await _inner.WriteAsync(_encrypt.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _broken = true;
                throw;
            }
        }
    }

    private void TrySendKeyUpdateFromReaderSync()
    {
        if (!_engine!.KeyUpdateResponseNeeded)
        {
            return;
        }

        _writeGate.Enter();
        try
        {
            if (_shutdown || !_engine.KeyUpdateResponseNeeded)
            {
                return;
            }

            int written = _engine.ProtectKeyUpdate(0, _encrypt);
            _inner.Write(_encrypt.AsSpan(0, written));
        }
        finally
        {
            ExitWrite();
        }
    }

    private async Task TrySendKeyUpdateFromReaderAsync(CancellationToken cancellationToken)
    {
        if (!_engine!.KeyUpdateResponseNeeded)
        {
            return;
        }

        await _writeGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_shutdown || !_engine.KeyUpdateResponseNeeded)
            {
                return;
            }

            int written = _engine.ProtectKeyUpdate(0, _encrypt);
            try
            {
                await _inner.WriteAsync(_encrypt.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _broken = true;
                throw;
            }
        }
        finally
        {
            ExitWrite();
        }
    }

    private void WriteSync(ReadOnlySpan<byte> bytes)
    {
        _inner.Write(bytes);
    }

    private TlsServerSelection BuildSelection(SslServerAuthenticationOptions options)
    {
        X509Certificate2 certificate = CertificateOf(options) ?? throw new InvalidOperationException("A server certificate is required.");
        string[]? protocols = ProtocolNames(options.ApplicationProtocols);
        // An explicit CipherSuites policy is the caller's order, and the default prefers the server's own
        // order over the client's: RFC 8446 section 4.1.3 leaves the choice to the server, and every
        // production proxy prefers AES-128-GCM-SHA256 ahead of the wider and slower suites.
        ushort[]? ciphers = _options.CipherSuites ?? CipherIds(options.CipherSuitesPolicy);
        return new TlsServerSelection
        {
            Certificate = certificate,
            ApplicationProtocols = protocols,
            RequireApplicationProtocol = protocols is { Length: > 0 },
            RequestClientCertificate = options.ClientCertificateRequired || _options.RequestClientCertificate,
            RequireClientCertificate = options.ClientCertificateRequired,
            ClientCertificateCallback = options.RemoteCertificateValidationCallback,
            ClientTrustAnchors = _options.ClientTrustAnchors,
            Groups = _options.Groups,
            CipherSuites = ciphers,
            PreferServerCipherOrder = true,
            Tickets = _options.Tickets,
        };
    }

    private static X509Certificate2? CertificateOf(SslServerAuthenticationOptions options)
    {
        if (options.ServerCertificate is X509Certificate2 certificate)
        {
            return certificate;
        }

        return options.ServerCertificateContext?.TargetCertificate;
    }

    private static X509Certificate2? FirstCertificate(X509CertificateCollection? certificates)
    {
        if (certificates is null)
        {
            return null;
        }

        foreach (X509Certificate certificate in certificates)
        {
            if (certificate is X509Certificate2 current && current.HasPrivateKey)
            {
                return current;
            }
        }

        return null;
    }

    private static string[]? ProtocolNames(System.Collections.Generic.List<SslApplicationProtocol>? protocols)
    {
        if (protocols is null || protocols.Count == 0)
        {
            return null;
        }

        var names = new string[protocols.Count];
        for (int i = 0; i < protocols.Count; i++)
        {
            names[i] = System.Text.Encoding.ASCII.GetString(protocols[i].Protocol.Span);
        }

        return names;
    }

    internal static ushort[]? CipherIds(CipherSuitesPolicy? policy)
    {
        if (policy is null)
        {
            return null;
        }

        var ids = new System.Collections.Generic.List<ushort>();
        try
        {
#pragma warning disable CA1416
            foreach (TlsCipherSuite suite in policy.AllowedCipherSuites)
            {
                ushort id = (ushort)suite;
                if (id is 0x1301 or 0x1302 or 0x1303 or 0xC02B or 0xC02F or 0xC02C or 0xC030 or 0xCCA9 or 0xCCA8)
                {
                    ids.Add(id);
                }
            }
#pragma warning restore CA1416
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }

        return ids.ToArray();
    }

    private static bool AllowsAes128(CipherSuitesPolicy policy, SslProtocols protocols)
    {
        bool tls12Only = protocols == SslProtocols.Tls12;
        try
        {
#pragma warning disable CA1416
            foreach (TlsCipherSuite suite in policy.AllowedCipherSuites)
            {
                ushort id = (ushort)suite;
                if (tls12Only)
                {
                    if (id is 0xC02B or 0xC02F or 0xC02C or 0xC030 or 0xCCA9 or 0xCCA8)
                    {
                        return true;
                    }
                }
                else if (suite == TlsCipherSuite.TLS_AES_128_GCM_SHA256)
                {
                    return true;
                }
            }
#pragma warning restore CA1416
        }
        catch (PlatformNotSupportedException)
        {
            return true;
        }

        return false;
    }

    private static SslProtocols EffectiveProtocols(SslProtocols protocols)
    {
        return protocols == SslProtocols.None ? SslProtocols.Tls12 | SslProtocols.Tls13 : protocols;
    }

    private static void ValidateProtocols(SslProtocols protocols)
    {
        if (protocols == SslProtocols.None)
        {
            return;
        }

        const SslProtocols allowed = SslProtocols.Tls12 | SslProtocols.Tls13;
        if ((protocols & ~allowed) != 0 || (protocols & allowed) == 0)
        {
            throw new TlsVersionNotSupportedException();
        }
    }

    private void EnsureAuthenticated()
    {
        ThrowIfBroken();
        if (!_authenticated || _engine is null)
        {
            throw new InvalidOperationException(AuthenticatedContext);
        }
    }

    private void ThrowIfBroken()
    {
        if (_broken)
        {
            throw new IOException("The stream can no longer be used after a cancelled operation.");
        }
    }

    private void NoteTransportEof()
    {
        // An HTTP/1.1 origin often FINs the TCP connection after the response and skips
        // close_notify. SslStream reports that as a zero-length read once the handshake is done
        // and no partial record is buffered. A truncated record, or EOF during the handshake,
        // is still a broken stream.
        if (_options.StrictCloseNotify || !_authenticated || _inboundCount != _inboundUsed)
        {
            _broken = true;
            throw new IOException("The remote party closed the connection without a close_notify alert.");
        }

        _readClosed = true;
    }

    private IOException ClosedAlert(TlsOutput output)
    {
        for (int i = 0; i < output.EventCount; i++)
        {
            TlsEvent ev = output.Event(i);
            if (ev.Kind == TlsEventKind.PeerAlert)
            {
                if (ev.Alert == 0)
                {
                    _readClosed = true;
                    return new IOException("The remote party closed the connection.");
                }

                return new IOException("The remote party sent TLS alert " + ev.Alert + ".", new TlsAlertException(ev.Alert, sent: false));
            }
        }

        if (_engine!.LastLocalAlert != 0)
        {
            return new IOException("The handshake failed.", new TlsAlertException(_engine.LastLocalAlert, sent: true));
        }

        return new IOException("The handshake failed.");
    }

    private void LockBoth()
    {
        _readGate.Enter();
        try
        {
            _writeGate.Enter();
        }
        catch
        {
            _readGate.Exit();
            throw;
        }
    }

    private async Task LockBothAsync(CancellationToken cancellationToken)
    {
        await _readGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _writeGate.EnterAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _readGate.Exit();
            throw;
        }
    }

    private void UnlockBoth()
    {
        ExitWrite();
        _readGate.Exit();
    }

    /// <summary>
    /// Drives <see cref="ReadAsyncSlow"/> without a new state-machine box. The async method remains the
    /// overlap fallback. Completions run inline. <see cref="GetResult"/> releases the claim before it
    /// returns, so that continuation can start another read on this same source.
    /// </summary>
    private sealed class SlowReadSource : IValueTaskSource<int>
    {
        private enum Step : byte
        {
            Gate,
            Ready,
            Loop,
            AfterRead,
            Consume,
            AfterFlush,
            Advance,
            AfterAdvanceFlush,
            AfterSecondRead,
            Done,
        }

        private readonly TlsStream _owner;
        private readonly Action _resume;
        private ManualResetValueTaskSourceCore<int> _core;
        private Memory<byte> _buffer;
        private CancellationToken _token;
        private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _voidAwaiter;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _readAwaiter;
        private Step _step;
        private int _produced;
        private int _filled;
        private int _callerLength;
        private int _consumed;
        private int _readResult;
        private bool _entered;
        private bool _waitRead;

        internal SlowReadSource(TlsStream owner)
        {
            _owner = owner;
            _resume = Resume;
            _core.RunContinuationsAsynchronously = false;
        }

        internal ValueTask<int> Run(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            _core.Reset();
            _buffer = buffer;
            _token = cancellationToken;
            _entered = false;
            _waitRead = false;
            _produced = 0;
            _filled = 0;
            _callerLength = buffer.Length;
            _consumed = 0;
            _step = Step.Gate;
            short version = _core.Version;
            try
            {
                Pump();
            }
            catch (Exception ex)
            {
                Fail(ex);
            }

            return new ValueTask<int>(this, version);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);

        public int GetResult(short token)
        {
            // Release the claim before returning. An inline continuation calls ReadAsync on this
            // same stack, and it must be able to claim the source again.
            int result;
            try
            {
                result = _core.GetResult(token);
            }
            finally
            {
                _owner.ReleaseSlowReadClaim();
            }

            return result;
        }

        private void Resume()
        {
            try
            {
                if (_waitRead)
                {
                    try
                    {
                        _readResult = _readAwaiter.GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        _owner._broken = true;
                        throw;
                    }
                }
                else
                {
                    _voidAwaiter.GetResult();
                    if (_step == Step.Ready)
                    {
                        _entered = true;
                    }
                }

                Pump();
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        private bool Pause(ValueTask pending, Step next)
        {
            if (pending.IsCompletedSuccessfully)
            {
                return false;
            }

            if (pending.IsCompleted)
            {
                pending.GetAwaiter().GetResult();
                return false;
            }

            _waitRead = false;
            _step = next;
            _voidAwaiter = pending.ConfigureAwait(false).GetAwaiter();
            _voidAwaiter.UnsafeOnCompleted(_resume);
            return true;
        }

        private bool PauseRead(ValueTask<int> pending, Step next)
        {
            if (pending.IsCompletedSuccessfully)
            {
                _readResult = pending.Result;
                return false;
            }

            if (pending.IsCompleted)
            {
                try
                {
                    _readResult = pending.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    _owner._broken = true;
                    throw;
                }

                return false;
            }

            _waitRead = true;
            _step = next;
            _readAwaiter = pending.ConfigureAwait(false).GetAwaiter();
            _readAwaiter.UnsafeOnCompleted(_resume);
            return true;
        }

        private void Finish(int result)
        {
            Cleanup();
            _core.SetResult(result);
        }

        private void Fail(Exception exception)
        {
            Cleanup();
            _core.SetException(exception);
        }

        private void Cleanup()
        {
            if (!_entered)
            {
                return;
            }

            _owner.ReleaseInboundIfDrained();
            _owner._readGate.Exit();
            _entered = false;
        }

        private void Pump()
        {
            TlsStream stream = _owner;
            while (true)
            {
                switch (_step)
                {
                    case Step.Gate:
                        ObjectDisposedException.ThrowIf(stream._disposed, stream);
                        if (Pause(stream._readGate.EnterAsync(_token), Step.Ready))
                        {
                            return;
                        }

                        _entered = true;
                        _step = Step.Ready;
                        continue;
                    case Step.Ready:
                        ObjectDisposedException.ThrowIf(stream._disposed, stream);
                        stream.EnsureAuthenticated();
                        stream.ThrowIfBroken();
                        _step = Step.Loop;
                        continue;
                    case Step.Loop:
                        if (stream._engine!.PlaintextAvailable != 0 || stream._readClosed || stream._engine.State == TlsEngineState.Closed)
                        {
                            _step = Step.Done;
                            continue;
                        }

                        if (!stream.NeedsMoreSocketBytes())
                        {
                            _step = Step.Consume;
                            continue;
                        }

                        stream.CompactInbound();
                        if (stream._inboundCount == stream._inbound.Length)
                        {
                            throw new IOException(RecordTooLargeMessage);
                        }

                        if (PauseRead(stream._inner.ReadAsync(stream._inbound.AsMemory(stream._inboundCount), _token), Step.AfterRead))
                        {
                            return;
                        }

                        _step = Step.AfterRead;
                        continue;
                    case Step.AfterRead:
                        stream.NoteSocketRead(_readResult);
                        _step = Step.Consume;
                        continue;
                    case Step.Consume:
                        if (!stream.TryConsumeBuffered(_buffer.Span, out int produced, out bool control))
                        {
                            _step = Step.Advance;
                            continue;
                        }

                        _produced = produced;
                        if (control && Pause(stream.FlushReadControlAsync(_token), Step.AfterFlush))
                        {
                            return;
                        }

                        _step = Step.AfterFlush;
                        continue;
                    case Step.AfterFlush:
                        if (_produced > 0)
                        {
                            _filled += _produced;
                            if (_produced < _buffer.Length && stream.ShouldPullAnotherRecord(_callerLength))
                            {
                                _buffer = _buffer[_produced..];
                                _produced = 0;
                                _step = stream.HasBufferedPlaintext() ? Step.Consume : Step.Loop;
                                continue;
                            }

                            Finish(_filled);
                            return;
                        }

                        if (stream._engine!.PlaintextAvailable > 0)
                        {
                            Finish(stream._engine.ReadPlaintext(_buffer.Span));
                            return;
                        }

                        _step = Step.Loop;
                        continue;
                    case Step.Advance:
                        stream._pull.Clear();
                        stream._engine!.Advance(stream.Unconsumed(), out int consumed, stream._pull);
                        _consumed = consumed;
                        stream._inboundUsed += consumed;
                        if (Pause(stream.FlushReadControlAsync(_token), Step.AfterAdvanceFlush))
                        {
                            return;
                        }

                        _step = Step.AfterAdvanceFlush;
                        continue;
                    case Step.AfterAdvanceFlush:
                        if (_consumed == 0 && stream._engine!.PlaintextAvailable == 0 && !stream._readClosed && stream.NeedsMoreSocketBytes())
                        {
                            stream.CompactInbound();
                            if (stream._inboundCount == stream._inbound.Length)
                            {
                                throw new IOException(RecordTooLargeMessage);
                            }

                            if (PauseRead(stream._inner.ReadAsync(stream._inbound.AsMemory(stream._inboundCount), _token), Step.AfterSecondRead))
                            {
                                return;
                            }

                            _step = Step.AfterSecondRead;
                            continue;
                        }

                        _step = Step.Loop;
                        continue;
                    default:
                        if (_buffer.Length > 0 && stream._engine!.PlaintextAvailable > 0)
                        {
                            Finish(_filled + stream._engine.ReadPlaintext(_buffer.Span));
                        }
                        else
                        {
                            Finish(_filled);
                        }

                        return;
                }
            }
        }
    }
}
