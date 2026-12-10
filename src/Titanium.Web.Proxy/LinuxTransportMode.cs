namespace Titanium.Web.Proxy;

/// <summary>
///     Linux socket transport for one <see cref="ProxyServer"/>.
///     Other operating systems keep the socket stream.
/// </summary>
public enum LinuxTransportMode
{
    /// <summary>
    ///     <c>io_uring</c> when <c>TITANIUM_IO_URING=1</c> and the probe accepts the kernel,
    ///     the socket stream when <c>TITANIUM_LINUX_EPOLL=0</c>, otherwise epoll.
    /// </summary>
    Auto = 0,

    /// <summary>Edge-triggered epoll. A failed registration uses the socket stream.</summary>
    Epoll = 1,

    /// <summary>
    ///     <c>io_uring</c> when the probe accepts the kernel.
    ///     A miss uses epoll, then the socket stream.
    /// </summary>
    IoUring = 2,

    /// <summary>The runtime socket stream.</summary>
    NetworkStream = 3,
}
