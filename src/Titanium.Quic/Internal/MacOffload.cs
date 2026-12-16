using System;
using System.Net.Sockets;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic;

/// <summary>
///     The process-wide Darwin read poller a UDP socket registers with. One shard set is created on first use, from the
///     physical core count clamped to <see cref="KqueueUdpPoller.MaxShards" />, and every socket is hashed onto one of its
///     shards. There is no switch: a shipping Darwin process always reads through the poller, and a host that cannot create
///     a queue falls back to the portable read by itself.
/// </summary>
internal static class MacOffload
{
    /// <summary>
    ///     Registers a socket's read filter on its shard. Returns false, leaving the caller on the portable read, when the
    ///     host has no queue or the socket's handle is not a descriptor this process can wait on.
    /// </summary>
    internal static bool TryRegister(Socket socket, out KqueueUdpRegistration? registration)
    {
        registration = null;
        if (!MacUdp.TryDescriptor(socket, out int descriptor))
        {
            return false;
        }

        registration = KqueuePollerSet.Install()?.Register(descriptor);
        return registration is not null;
    }
}
