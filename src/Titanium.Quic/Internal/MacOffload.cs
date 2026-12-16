using System;
using System.Net.Sockets;
using System.Threading;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic;

/// <summary>
///     The process-wide Darwin read poller a UDP socket registers with. One shard set is created on first use, from the
///     physical core count clamped to <see cref="KqueueUdpPoller.MaxShards" />, and every socket is hashed onto one of its
///     shards.
/// </summary>
internal static class MacOffload
{
    /// <summary>
    ///     <c>TITANIUM_MAC_KQUEUE=0</c> puts the sockets back on the portable receive. The default is on, so a shipping
    ///     process always runs the poller; the switch exists so one build can be A/B'd against the path it replaces.
    /// </summary>
    internal const string DisableVariable = "TITANIUM_MAC_KQUEUE";

    private static int _disabled = -1;

    /// <summary>True unless the environment switched the poller off.</summary>
    internal static bool ReadsEnabled
    {
        get
        {
            int disabled = Volatile.Read(ref _disabled);
            if (disabled < 0)
            {
                disabled = string.Equals(Environment.GetEnvironmentVariable(DisableVariable), "0", StringComparison.Ordinal) ? 1 : 0;
                Volatile.Write(ref _disabled, disabled);
            }

            return disabled == 0;
        }
    }

    /// <summary>Clears the cached switch. Test hook.</summary>
    internal static void ResetForTest() => Volatile.Write(ref _disabled, -1);

    /// <summary>
    ///     Registers a socket's read filter on its shard. Returns false, leaving the caller on the portable read, when the
    ///     host has no queue or the socket's handle is not a descriptor this process can wait on.
    /// </summary>
    internal static bool TryRegister(Socket socket, out KqueueUdpRegistration? registration)
    {
        registration = null;
        if (!ReadsEnabled || !MacUdp.TryDescriptor(socket, out int descriptor))
        {
            return false;
        }

        registration = KqueuePollerSet.Install()?.Register(descriptor);
        return registration is not null;
    }
}
