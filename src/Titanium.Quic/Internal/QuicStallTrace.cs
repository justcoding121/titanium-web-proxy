using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
///     Throwaway stall dump. Off unless TWP_STALL_TRACE=1. The data path stores two timestamps
///     per connection and otherwise pays one branch.
/// </summary>
internal static class QuicStallTrace
{
    internal static readonly bool Enabled =
        string.Equals(Environment.GetEnvironmentVariable("TWP_STALL_TRACE"), "1", StringComparison.Ordinal);

    private static readonly ConcurrentDictionary<ManagedQuicListener, byte> Listeners = new();

    private static long _datagrams;

    internal static long Datagrams => Volatile.Read(ref _datagrams);

    internal static void Register(ManagedQuicListener listener)
    {
        if (Enabled)
        {
            Listeners[listener] = 0;
        }
    }

    internal static void Unregister(ManagedQuicListener listener) => Listeners.TryRemove(listener, out _);

    internal static void NoteDatagram()
    {
        if (Enabled)
        {
            Interlocked.Increment(ref _datagrams);
        }
    }

    internal static string Capture()
    {
        var now = TimeProvider.System.GetUtcNow();
        var sb = new StringBuilder(4096);
        sb.Append("stall-trace utc=").Append(now.UtcDateTime.ToString("o", CultureInfo.InvariantCulture));
        sb.Append(" datagrams=").Append(Datagrams);
        sb.Append(" tpPending=").Append(ThreadPool.PendingWorkItemCount);
        sb.Append(" tpThreads=").Append(ThreadPool.ThreadCount);
        sb.Append(" tpCompleted=").Append(ThreadPool.CompletedWorkItemCount);
        sb.AppendLine();
        AppendProcNet(sb);
        foreach (ManagedQuicListener listener in Listeners.Keys)
        {
            listener.AppendStallDump(sb, now);
        }

        return sb.ToString();
    }

    internal static void WriteDump(string reason)
    {
        if (!Enabled)
        {
            return;
        }

        string text = reason + Environment.NewLine + Capture();
        try
        {
            string? dir = Environment.GetEnvironmentVariable("TWP_STALL_TRACE_DIR");
            if (string.IsNullOrEmpty(dir))
            {
                dir = Path.Combine(Path.GetTempPath(), "twp-stall-trace");
            }

            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "stall-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".log");
            File.AppendAllText(path, text + Environment.NewLine);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void AppendProcNet(StringBuilder sb)
    {
        AppendFileHead(sb, "/proc/net/snmp", "Udp:");
        AppendFileHead(sb, "/proc/net/udp", "udp-sockets");
    }

    private static void AppendFileHead(StringBuilder sb, string path, string prefix)
    {
        try
        {
            if (!File.Exists(path))
            {
                sb.Append(prefix).Append(" missing").AppendLine();
                return;
            }

            int kept = 0;
            foreach (string line in File.ReadLines(path))
            {
                if (prefix == "Udp:")
                {
                    if (!line.StartsWith("Udp:", StringComparison.Ordinal))
                    {
                        continue;
                    }
                }

                sb.Append(line).AppendLine();
                kept++;
                if (kept >= 8)
                {
                    break;
                }
            }
        }
        catch (IOException)
        {
            sb.Append(prefix).Append(" unreadable").AppendLine();
        }
    }
}
