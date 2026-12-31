using System;
using System.Threading;
using Titanium.Quic.UdpOffload;
using System.Threading.Tasks;
using Titanium.Tls;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.Http2;

/// <summary>Result of one off-shard origin-TLS dial handed back to the H2 shard thread.</summary>
internal readonly struct H2H1InlineOriginTlsDialResult
{
    internal H2H1InlineOriginTlsDialResult(int descriptor, H1InlineOriginTlsHandoff? handoff)
    {
        Descriptor = descriptor;
        Handoff = handoff;
    }

    internal int Descriptor { get; }

    internal H1InlineOriginTlsHandoff? Handoff { get; }

    internal void DisposeLate(Action<int>? closeDescriptor)
    {
        Handoff?.DisposeKeys();
        if (Descriptor >= 0)
        {
            if (closeDescriptor is not null)
                closeDescriptor(Descriptor);
            else
                LinuxEpollNative.Close(Descriptor);
        }
    }
}

/// <summary>
///     Starts an origin-TLS dial off the shard thread. <see cref="Start" /> must not block; completion is delivered
///     through the callback on any thread and the shard turns it into a shard-thread attach.
/// </summary>
internal interface IH2H1InlineOriginTlsDialer
{
    void Start(int requestId, Action<H2H1InlineOriginTlsDialResult> completed);
}

/// <summary>Optional capability for an origin leg that can be parked in the shard-local idle pool.</summary>
internal interface IH2H1InlineOriginLegPooling
{
    bool CanPool();

    void ParkForPool();
}

/// <summary>
///     Proxy-server backed off-shard origin-TLS dialer. The dial reuses the shared detached dial helper so fd and
///     traffic-key ownership transfer matches the H1 inline TLS-origin path exactly.
/// </summary>
internal sealed class ProxyServerOriginTlsDialer : IH2H1InlineOriginTlsDialer
{
    private readonly ProxyServer server;
    private readonly Models.ProxyEndPoint endPoint;
    private readonly string host;
    private readonly int port;

    internal ProxyServerOriginTlsDialer(ProxyServer server, Models.ProxyEndPoint endPoint, string host, int port)
    {
        this.server = server ?? throw new ArgumentNullException(nameof(server));
        this.endPoint = endPoint ?? throw new ArgumentNullException(nameof(endPoint));
        this.host = host;
        this.port = port;
    }

    public void Start(int requestId, Action<H2H1InlineOriginTlsDialResult> completed)
    {
        _ = Task.Run(async () =>
        {
            H2H1InlineOriginTlsDialResult result;
            try
            {
                var dialled = await server.DialOriginTlsDetachedAsync(host, port, endPoint, CancellationToken.None)
                    .ConfigureAwait(false);
                result = dialled.Handoff is null || dialled.Descriptor < 0
                    ? new H2H1InlineOriginTlsDialResult(-1, null)
                    : new H2H1InlineOriginTlsDialResult(dialled.Descriptor, dialled.Handoff);
            }
            catch (Exception)
            {
                result = new H2H1InlineOriginTlsDialResult(-1, null);
            }

            completed(result);
        });
    }
}

/// <summary>
///     Non-blocking TLS origin leg for the inline H2→H1 shard loop. It decrypts every complete record in the cipher
///     buffer into the caller buffer, skips post-handshake NewSessionTicket records, and fails closed on a KeyUpdate,
///     alert, or malformed record. Outbound plaintext is protected into a TLS record before a non-blocking send; a
///     record is protected exactly once so a TLS sequence number is never reused. Buffers are rented from the
///     small-object-heap wire pool and returned when parked in the idle origin pool or closed.
/// </summary>
internal sealed class H2H1InlineOriginTlsLeg : IH2H1InlineOriginLeg, IH2H1InlineOriginLegPooling, IDisposable
{
    private const int BufferBytes = H2H1InlineConnectionState.BufferBytes;
    private const int HandshakeNewSessionTicket = 4;

    private readonly int descriptor;
    private readonly IH2H1InlineShardOps ops;
    private readonly TlsRecordProtector readProtector;
    private readonly TlsRecordProtector writeProtector;
    private byte[]? cipher;
    private byte[]? plain;
    private byte[]? cipherOut;
    private int cipherStart;
    private int cipherEnd;
    private int plainStart;
    private int plainEnd;
    private int pendingCipherStart;
    private int pendingCipherEnd;
    private int pendingPlain;
    private bool pendingAcknowledged;
    private bool closed;

    internal H2H1InlineOriginTlsLeg(int descriptor, H1InlineOriginTlsHandoff handoff, IH2H1InlineShardOps ops)
    {
        if (handoff is null || handoff.Keys.Read is null || handoff.Keys.Write is null)
            throw new ArgumentException("A detached TLS protector pair is required.", nameof(handoff));
        if (handoff.Ciphertext.Length > BufferBytes || handoff.Plaintext.Length > BufferBytes)
            throw new ArgumentException("Detached TLS read-ahead exceeds the 64 KiB inline buffer.", nameof(handoff));

        this.descriptor = descriptor;
        this.ops = ops ?? throw new ArgumentNullException(nameof(ops));
        readProtector = handoff.Keys.Read;
        writeProtector = handoff.Keys.Write;
        AcquireBuffers();
        handoff.Ciphertext.CopyTo(cipher!, 0);
        cipherEnd = handoff.Ciphertext.Length;
        handoff.Plaintext.CopyTo(plain!, 0);
        plainEnd = handoff.Plaintext.Length;
    }

    internal int Descriptor => descriptor;

    private void AcquireBuffers()
    {
        if (cipher is not null)
            return;

        cipher = Http2WireBufferPool.Shared.Rent(BufferBytes);
        plain = Http2WireBufferPool.Shared.Rent(BufferBytes);
        cipherOut = Http2WireBufferPool.Shared.Rent(BufferBytes);
        cipherStart = 0;
        cipherEnd = 0;
        plainStart = 0;
        plainEnd = 0;
    }

    private void ReturnBuffers()
    {
        var c = cipher;
        var p = plain;
        var o = cipherOut;
        cipher = null;
        plain = null;
        cipherOut = null;
        if (c is not null)
            Http2WireBufferPool.Shared.Return(c);
        if (p is not null)
            Http2WireBufferPool.Shared.Return(p);
        if (o is not null)
            Http2WireBufferPool.Shared.Return(o);
    }

    public H2H1InlineIoStatus Read(Span<byte> destination, out int read)
    {
        read = 0;
        if (closed)
            return H2H1InlineIoStatus.Closed;

        AcquireBuffers();
        while (true)
        {
            if (plainStart < plainEnd)
            {
                var take = Math.Min(destination.Length, plainEnd - plainStart);
                plain!.AsSpan(plainStart, take).CopyTo(destination);
                plainStart += take;
                if (plainStart == plainEnd)
                {
                    plainStart = 0;
                    plainEnd = 0;
                }

                read = take;
                return H2H1InlineIoStatus.Progress;
            }

            if (!DecryptCompleteRecords())
                return Fail();

            if (plainStart < plainEnd)
                continue;

            CompactCipher();
            if (cipherEnd >= cipher!.Length)
                return Fail();

            var recv = ops.Recv(descriptor, cipher.AsSpan(cipherEnd, cipher.Length - cipherEnd), ops.RecvFlags);
            if (recv.Count > 0)
            {
                cipherEnd += (int)recv.Count;
                continue;
            }

            if (recv.Count == 0)
                return Fail();

            if (H1InlineErrors.IsRetry(recv.Error))
                return H2H1InlineIoStatus.WouldBlock;

            return Fail();
        }
    }

    private bool DecryptCompleteRecords()
    {
        while (cipherEnd - cipherStart >= TlsRecordProtector.HeaderLength)
        {
            var start = cipherStart;
            var recordLength = (cipher![start + 3] << 8) | cipher[start + 4];
            if (recordLength > TlsRecordProtector.MaxCiphertext)
                return false;

            var total = TlsRecordProtector.HeaderLength + recordLength;
            if (cipherEnd - start < total)
                break;

            if (plainEnd - plainStart + TlsRecordProtector.MaxPlaintext > plain!.Length)
                break;

            var result = readProtector.TryUnprotect(cipher.AsSpan(start, total));
            if (!result.Success)
                return false;

            if (result.ContentType == 21)
                return false;

            if (result.ContentType == 22)
            {
                if (!IsOnlyNewSessionTicket(cipher.AsSpan(start + result.ContentOffset, result.ContentLength)))
                    return false;
                cipherStart += total;
                continue;
            }

            if (result.ContentType != 23)
                return false;

            if (result.ContentLength > 0)
            {
                cipher.AsSpan(start + result.ContentOffset, result.ContentLength)
                    .CopyTo(plain.AsSpan(plainEnd));
                plainEnd += result.ContentLength;
            }

            cipherStart += total;
        }

        return true;
    }

    private static bool IsOnlyNewSessionTicket(ReadOnlySpan<byte> handshake)
    {
        if (handshake.Length == 0)
            return false;

        var offset = 0;
        while (offset < handshake.Length)
        {
            if (handshake.Length - offset < 4)
                return false;
            var type = handshake[offset];
            var length = (handshake[offset + 1] << 16)
                | (handshake[offset + 2] << 8)
                | handshake[offset + 3];
            if (type != HandshakeNewSessionTicket || length < 0 || offset + 4 + length > handshake.Length)
                return false;
            offset += 4 + length;
        }

        return true;
    }

    public H2H1InlineIoStatus Write(ReadOnlySpan<byte> source, out int written)
    {
        written = 0;
        if (closed)
            return H2H1InlineIoStatus.Closed;

        AcquireBuffers();
        while (true)
        {
            if (pendingCipherStart < pendingCipherEnd)
            {
                var pendingStatus = FlushPendingCipher();
                if (pendingStatus == H2H1InlineIoStatus.Closed)
                    return Fail();
                if (pendingStatus != H2H1InlineIoStatus.Progress)
                    return H2H1InlineIoStatus.WouldBlock;

                if (pendingAcknowledged)
                {
                    ClearPending();
                    continue;
                }

                var acknowledged = pendingPlain;
                ClearPending();
                if (acknowledged > 0)
                {
                    written = acknowledged;
                    return H2H1InlineIoStatus.Progress;
                }

                continue;
            }

            if (source.IsEmpty)
                return H2H1InlineIoStatus.Progress;

            var chunk = Math.Min(source.Length, TlsRecordProtector.MaxPlaintext);
            var protectedLength = writeProtector.Protect(23, source.Slice(0, chunk), cipherOut!);
            if (protectedLength <= 0)
                return Fail();

            var sent = ops.Send(descriptor, cipherOut.AsSpan(0, protectedLength), ops.SendFlags);
            if (sent.Count == protectedLength)
            {
                written = chunk;
                return H2H1InlineIoStatus.Progress;
            }

            if (sent.Count > 0)
            {
                pendingCipherStart = (int)sent.Count;
                pendingCipherEnd = protectedLength;
                pendingPlain = chunk;
                pendingAcknowledged = true;
                written = chunk;
                return H2H1InlineIoStatus.Progress;
            }

            if (sent.Count == 0 || H1InlineErrors.IsRetry(sent.Error))
            {
                pendingCipherStart = 0;
                pendingCipherEnd = protectedLength;
                pendingPlain = chunk;
                pendingAcknowledged = false;
                return H2H1InlineIoStatus.WouldBlock;
            }

            return Fail();
        }
    }

    private H2H1InlineIoStatus FlushPendingCipher()
    {
        while (pendingCipherStart < pendingCipherEnd)
        {
            var sent = ops.Send(
                descriptor,
                cipherOut!.AsSpan(pendingCipherStart, pendingCipherEnd - pendingCipherStart),
                ops.SendFlags);
            if (sent.Count > 0)
            {
                pendingCipherStart += (int)sent.Count;
                continue;
            }

            if (sent.Count == 0 || H1InlineErrors.IsRetry(sent.Error))
                return H2H1InlineIoStatus.WouldBlock;

            return H2H1InlineIoStatus.Closed;
        }

        return H2H1InlineIoStatus.Progress;
    }

    private void ClearPending()
    {
        pendingCipherStart = 0;
        pendingCipherEnd = 0;
        pendingPlain = 0;
        pendingAcknowledged = false;
    }

    private void CompactCipher()
    {
        if (cipherStart == 0)
            return;

        var remaining = cipherEnd - cipherStart;
        if (remaining > 0)
            Buffer.BlockCopy(cipher!, cipherStart, cipher!, 0, remaining);
        cipherStart = 0;
        cipherEnd = remaining;
    }

    private H2H1InlineIoStatus Fail()
    {
        Close();
        return H2H1InlineIoStatus.Closed;
    }

    public bool CanPool() =>
        !closed
        && cipherStart == cipherEnd
        && plainStart == plainEnd
        && pendingCipherStart >= pendingCipherEnd;

    public void ParkForPool()
    {
        ReturnBuffers();
        cipherStart = 0;
        cipherEnd = 0;
        plainStart = 0;
        plainEnd = 0;
        ClearPending();
    }

    public void Close()
    {
        if (closed)
            return;

        closed = true;
        ops.Close(descriptor);
        readProtector.Dispose();
        writeProtector.Dispose();
        ReturnBuffers();
    }

    public void Dispose() => Close();
}
