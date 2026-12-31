using System;
using System.Buffers.Binary;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Descriptor operations the inline H2→H1c shard needs: epoll registration and non-blocking socket I/O.
///     The Linux implementation reuses <see cref="LinuxEpollNative" />, <see cref="H1InlineNative" /> and
///     <see cref="H1InlineLibcIo" />; unit tests supply a fake so the loop and TLS leg stay testable without sockets.
/// </summary>
internal interface IH2H1InlineShardOps
{
    bool Register(int descriptor, uint events);

    bool Modify(int descriptor, uint events);

    void Remove(int descriptor);

    void Close(int descriptor);

    H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags);

    H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags);

    int RecvFlags { get; }

    int SendFlags { get; }

    /// <summary>Creates and registers a shard wake event descriptor, or returns -1 when unsupported.</summary>
    int CreateWake() => -1;

    /// <summary>Signals the shard wake event from any thread.</summary>
    void Wake(int wakeDescriptor)
    {
    }

    /// <summary>Empties the shard wake event counter on the shard thread.</summary>
    void DrainWake(int wakeDescriptor)
    {
    }
}

/// <summary>
///     Linux <c>epoll</c> + libc implementation of <see cref="IH2H1InlineShardOps" />. Interest is level-triggered,
///     matching <see cref="LinuxEpollKernel" />: <c>EPOLLIN</c> stays armed while the leg can consume bytes and
///     <c>EPOLLOUT</c> is added while a send or non-blocking connect is pending.
/// </summary>
internal sealed class H2H1InlineLinuxShardOps : IH2H1InlineShardOps, IDisposable
{
    private int epoll;
    private int wake = -1;

    internal H2H1InlineLinuxShardOps()
    {
        epoll = LinuxEpollNative.EpollCreate(LinuxEpollNative.EpollCloExec);
    }

    internal int EpollDescriptor => epoll;

    internal int Wait(Span<byte> events, int maxEvents, int timeout) =>
        epoll >= 0 ? H1InlineNative.EpollWait(epoll, events, maxEvents, timeout) : -1;

    public int RecvFlags => LinuxEpollNative.MsgDontWait;

    public int SendFlags => LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal;

    public bool Register(int descriptor, uint events) =>
        epoll >= 0 && LinuxEpollNative.Control(epoll, LinuxEpollNative.EpollCtlAdd, descriptor, events, (ulong)descriptor) == 0;

    public bool Modify(int descriptor, uint events) =>
        epoll >= 0 && LinuxEpollNative.Control(epoll, 3, descriptor, events, (ulong)descriptor) == 0;

    public void Remove(int descriptor)
    {
        if (epoll >= 0 && descriptor >= 0)
            LinuxEpollNative.Control(epoll, LinuxEpollNative.EpollCtlDel, descriptor, 0, 0);
    }

    public void Close(int descriptor)
    {
        if (descriptor >= 0)
            LinuxEpollNative.Close(descriptor);
    }

    public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags) =>
        H1InlineLibcIo.Recv(descriptor, buffer, flags);

    public H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags) =>
        H1InlineLibcIo.Send(descriptor, buffer, flags);

    public int CreateWake()
    {
        if (epoll < 0)
            return -1;

        var created = LinuxEpollNative.EventFd(0, LinuxEpollNative.EfdNonBlock | LinuxEpollNative.EfdCloExec);
        if (created < 0 || !Register(created, LinuxEpollNative.EpollIn))
        {
            if (created >= 0)
                LinuxEpollNative.Close(created);
            return -1;
        }

        wake = created;
        return created;
    }

    public void Wake(int wakeDescriptor)
    {
        if (wakeDescriptor < 0)
            return;

        Span<byte> value = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(value, 1);
        H1InlineNative.Write(wakeDescriptor, value);
    }

    public void DrainWake(int wakeDescriptor)
    {
        if (wakeDescriptor < 0)
            return;

        Span<byte> sink = stackalloc byte[8];
        while (H1InlineNative.Read(wakeDescriptor, sink) > 0)
        {
        }
    }

    public void Dispose()
    {
        if (wake >= 0)
        {
            LinuxEpollNative.Close(wake);
            wake = -1;
        }

        if (epoll >= 0)
        {
            LinuxEpollNative.Close(epoll);
            epoll = -1;
        }
    }
}

/// <summary>
///     Detached downstream TLS/H2 leg for the inline loop. It owns the client descriptor, the detached
///     <see cref="TlsRecordProtector" /> pair and the small-object-heap ciphertext/plaintext buffers. Inbound records
///     are read non-blocking and decrypted inline; a partial record returns <see cref="H2H1InlineIoStatus.WouldBlock" />
///     so the loop arms <c>EPOLLIN</c> and returns to the epoll set. Outbound plaintext H2 frames are protected into a
///     TLS application-data record before <c>send()</c>. There is no await and no blocking call.
/// </summary>
internal sealed class H2H1InlineClientTlsLeg : IH2H1InlineDownstreamLeg
{
    private const int BufferBytes = H2H1InlineConnectionState.BufferBytes;

    private readonly int descriptor;
    private readonly TlsRecordProtector readProtector;
    private readonly TlsRecordProtector writeProtector;
    private readonly IH2H1InlineShardOps ops;
    private readonly byte[] cipher;
    private readonly byte[] plain;
    private readonly byte[] cipherOut;
    private int cipherStart;
    private int cipherEnd;
    private int plainStart;
    private int plainEnd;
    private int pendingCipherStart;
    private int pendingCipherEnd;
    private int pendingPlain;
    private bool closed;

    internal H2H1InlineClientTlsLeg(int descriptor, H1InlineTlsHandoff handoff, IH2H1InlineShardOps ops)
    {
        if (handoff.Keys.Read is null || handoff.Keys.Write is null)
            throw new ArgumentException("A detached TLS protector pair is required.", nameof(handoff));

        this.descriptor = descriptor;
        this.ops = ops ?? throw new ArgumentNullException(nameof(ops));
        readProtector = handoff.Keys.Read;
        writeProtector = handoff.Keys.Write;
        cipher = Http2WireBufferPool.Shared.Rent(BufferBytes);
        plain = Http2WireBufferPool.Shared.Rent(BufferBytes);
        cipherOut = Http2WireBufferPool.Shared.Rent(BufferBytes);

        if (handoff.Ciphertext.Length > cipher.Length || handoff.Plaintext.Length > plain.Length)
            throw new ArgumentException("Detached TLS read-ahead exceeds the 64 KiB inline buffer.", nameof(handoff));

        handoff.Ciphertext.CopyTo(cipher, 0);
        cipherEnd = handoff.Ciphertext.Length;
        handoff.Plaintext.CopyTo(plain, 0);
        plainEnd = handoff.Plaintext.Length;
    }

    public H2H1InlineIoStatus ReadPlaintext(Span<byte> destination, out int read)
    {
        read = 0;
        if (closed)
            return H2H1InlineIoStatus.Closed;

        while (true)
        {
            if (plainStart < plainEnd)
            {
                var take = Math.Min(destination.Length, plainEnd - plainStart);
                plain.AsSpan(plainStart, take).CopyTo(destination);
                plainStart += take;
                if (plainStart == plainEnd)
                {
                    plainStart = 0;
                    plainEnd = 0;
                }

                read = take;
                return H2H1InlineIoStatus.Progress;
            }

            var available = cipherEnd - cipherStart;
            if (available >= TlsRecordProtector.HeaderLength)
            {
                var recordLength = (cipher[cipherStart + 3] << 8) | cipher[cipherStart + 4];
                if (recordLength > TlsRecordProtector.MaxCiphertext)
                    return Fail();

                var total = TlsRecordProtector.HeaderLength + recordLength;
                if (available >= total)
                {
                    var result = readProtector.TryUnprotect(cipher.AsSpan(cipherStart, total));
                    var contentOffset = cipherStart + result.ContentOffset;
                    cipherStart += total;
                    if (!result.Success)
                        return Fail();

                    if (result.ContentType == 21)
                        return Fail();

                    if (result.ContentType == 23 && result.ContentLength > 0)
                    {
                        if (result.ContentLength > plain.Length)
                            return Fail();

                        cipher.AsSpan(contentOffset, result.ContentLength).CopyTo(plain);
                        plainStart = 0;
                        plainEnd = result.ContentLength;
                    }

                    CompactCipher();
                    continue;
                }
            }

            if (cipherStart > 0)
                CompactCipher();

            if (cipherEnd >= cipher.Length)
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

    public H2H1InlineIoStatus WritePlaintext(ReadOnlySpan<byte> source, out int written)
    {
        written = 0;
        if (closed)
            return H2H1InlineIoStatus.Closed;

        if (pendingCipherStart < pendingCipherEnd)
        {
            var pendingStatus = FlushPendingCipher();
            if (pendingStatus != H2H1InlineIoStatus.Progress)
                return pendingStatus;

            written = pendingPlain;
            pendingPlain = 0;
            return H2H1InlineIoStatus.Progress;
        }

        if (source.IsEmpty)
            return H2H1InlineIoStatus.Progress;

        var chunk = Math.Min(source.Length, TlsRecordProtector.MaxPlaintext);
        var protectedLength = writeProtector.Protect(23, source.Slice(0, chunk), cipherOut);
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
            return H2H1InlineIoStatus.Progress;
        }

        if (sent.Count == 0 || H1InlineErrors.IsRetry(sent.Error))
        {
            pendingCipherStart = 0;
            pendingCipherEnd = protectedLength;
            pendingPlain = chunk;
            return H2H1InlineIoStatus.WouldBlock;
        }

        return Fail();
    }

    private H2H1InlineIoStatus FlushPendingCipher()
    {
        while (pendingCipherStart < pendingCipherEnd)
        {
            var sent = ops.Send(
                descriptor,
                cipherOut.AsSpan(pendingCipherStart, pendingCipherEnd - pendingCipherStart),
                ops.SendFlags);
            if (sent.Count > 0)
            {
                pendingCipherStart += (int)sent.Count;
                continue;
            }

            if (sent.Count == 0 || H1InlineErrors.IsRetry(sent.Error))
                return H2H1InlineIoStatus.WouldBlock;

            return Fail();
        }

        pendingCipherStart = 0;
        pendingCipherEnd = 0;
        return H2H1InlineIoStatus.Progress;
    }

    private void CompactCipher()
    {
        if (cipherStart == 0)
            return;

        var remaining = cipherEnd - cipherStart;
        if (remaining > 0)
            Buffer.BlockCopy(cipher, cipherStart, cipher, 0, remaining);
        cipherStart = 0;
        cipherEnd = remaining;
    }

    private H2H1InlineIoStatus Fail()
    {
        Release();
        return H2H1InlineIoStatus.Closed;
    }

    public void Close() => Release();

    private void Release()
    {
        if (closed)
            return;

        closed = true;
        ops.Close(descriptor);
        readProtector.Dispose();
        writeProtector.Dispose();
        Http2WireBufferPool.Shared.Return(cipher);
        Http2WireBufferPool.Shared.Return(plain);
        Http2WireBufferPool.Shared.Return(cipherOut);
    }
}

/// <summary>
///     Real Linux socket h1c origin leg behind <see cref="IH2H1InlineOriginLeg" />. Every read and write is a
///     non-blocking <c>recv</c>/<c>send</c> through the shard's descriptor operations; <c>EAGAIN</c> maps to
///     <see cref="H2H1InlineIoStatus.WouldBlock" /> so the loop arms the matching epoll interest.
/// </summary>
internal sealed class H2H1InlineSocketOriginLeg : IH2H1InlineOriginLeg
{
    private readonly IH2H1InlineShardOps ops;
    private int descriptor;

    internal H2H1InlineSocketOriginLeg(int descriptor, IH2H1InlineShardOps ops)
    {
        this.descriptor = descriptor;
        this.ops = ops ?? throw new ArgumentNullException(nameof(ops));
    }

    public H2H1InlineIoStatus Write(ReadOnlySpan<byte> source, out int written)
    {
        if (descriptor < 0)
        {
            written = 0;
            return H2H1InlineIoStatus.Closed;
        }

        var sent = ops.Send(descriptor, source, ops.SendFlags);
        if (sent.Count > 0)
        {
            written = (int)sent.Count;
            return H2H1InlineIoStatus.Progress;
        }

        written = 0;
        if (sent.Count == 0 || H1InlineErrors.IsRetry(sent.Error))
            return H2H1InlineIoStatus.WouldBlock;

        return H2H1InlineIoStatus.Closed;
    }

    public H2H1InlineIoStatus Read(Span<byte> destination, out int read)
    {
        if (descriptor < 0)
        {
            read = 0;
            return H2H1InlineIoStatus.Closed;
        }

        var received = ops.Recv(descriptor, destination, ops.RecvFlags);
        if (received.Count > 0)
        {
            read = (int)received.Count;
            return H2H1InlineIoStatus.Progress;
        }

        read = 0;
        if (received.Count == 0)
            return H2H1InlineIoStatus.Closed;

        return H1InlineErrors.IsRetry(received.Error)
            ? H2H1InlineIoStatus.WouldBlock
            : H2H1InlineIoStatus.Closed;
    }

    public void Close()
    {
        var fd = descriptor;
        if (fd < 0)
            return;

        descriptor = -1;
        ops.Close(fd);
    }
}
