using System;

namespace Titanium.Quic;

/// <summary>
///     The receive side of a transport failed while the connection was still live: the Darwin read poller retired this
///     socket's read filter after a callback fault, or the poller stopped serving it altogether. The socket is not
///     necessarily closed, so this is not a disposal — a reader that treated it as one left the connection alive with no
///     receive posted at all, which is a request that hangs instead of a request that fails.
/// </summary>
internal sealed class UdpTransportFaultException : Exception
{
    internal UdpTransportFaultException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
