using System;
using Titanium.Quic.UdpOffload;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     The <c>epoll</c> shard seen through <see cref="IH1InlineKernel" />, so the one relay state machine in
///     <see cref="H1InlineConnection" /> runs unchanged on Linux and a Darwin implementation can be added beside it
///     without touching a single Linux code path.
/// </summary>
/// <remarks>
///     Interest here is level-triggered: <c>EPOLLIN</c> stays armed for the life of the descriptor and <c>EPOLLOUT</c>
///     is added or removed as the relay's need changes. That is why <see cref="WriteInterestIsOneShot" /> is false —
///     the relay must not re-arm a bit the kernel is still reporting.
/// </remarks>
internal sealed class LinuxEpollKernel : IH1InlineKernel
{
    private readonly H1InlineReactor.Shard _shard;

    internal LinuxEpollKernel(H1InlineReactor.Shard shard)
    {
        _shard = shard;
    }

    /// <inheritdoc />
    public bool WriteInterestIsOneShot => false;

    public int SendFlags => LinuxEpollNative.MsgDontWait | LinuxEpollNative.MsgNoSignal;

    public int PeekFlags => LinuxEpollNative.MsgDontWait | 2;

    public int RecvFlags => LinuxEpollNative.MsgDontWait;

    public bool RegisterRead(int descriptor) => _shard.Register(descriptor, LinuxEpollNative.EpollIn);

    public bool ApplyInterest(int descriptor, bool readEnabled, bool writeWanted)
    {
        var events = readEnabled ? LinuxEpollNative.EpollIn : 0u;
        if (writeWanted)
        {
            events |= LinuxEpollNative.EpollOut;
        }

        return _shard.Modify(descriptor, events);
    }

    public void PrepareDescriptor(int descriptor) => H1InlineNative.PrepareDescriptor(descriptor);

    public void Detach(H1InlineConnection connection, int client, int origin) =>
        _shard.Detach(connection, client, origin);

    /// <summary>
    ///     Removes <paramref name="descriptor" /> from the <c>epoll</c> set without closing it. <c>ENOENT</c> and
    ///     <c>EINVAL</c> both mean the kernel does not have this entry, which is the desired end state for a descriptor
    ///     leaving this shard, so neither is treated as a failure.
    /// </summary>
    public void Release(int descriptor) => _shard.ReleaseDescriptor(descriptor);

    /// <summary>Shuts the descriptor's write side so the peer reads an orderly FIN rather than a reset.</summary>
    public void ShutdownWrite(int descriptor) => H1InlineNative.Shutdown(descriptor, H1InlineNative.ShutWr);

    /// <inheritdoc />
    /// <remarks>
    ///     One implementation of the <c>struct linger</c> pair, shared with the drain's refusal path, so the two close
    ///     paths cannot end up asking for different options.
    /// </remarks>
    public bool SetLinger(int descriptor, int seconds) => H1InlineReactor.Shard.SetLinger(descriptor, seconds);

    public void Attach(H1InlineConnection connection, int client, int origin) =>
        _shard.Attach(connection, client, origin);

    public bool OfferOriginTls(H1InlineConnection connection, int originFd, H1InlineOriginTlsHandoff? handoff) =>
        _shard.OfferOriginTls(connection, originFd, handoff);

    public H1InlineIoResult Recv(int descriptor, Span<byte> buffer, int flags) =>
        H1InlineLibcIo.Recv(descriptor, buffer, flags);

    public H1InlineIoResult Send(int descriptor, ReadOnlySpan<byte> buffer, int flags) =>
        H1InlineLibcIo.Send(descriptor, buffer, flags);

    public int Close(int descriptor) => LinuxEpollNative.Close(descriptor);
}
