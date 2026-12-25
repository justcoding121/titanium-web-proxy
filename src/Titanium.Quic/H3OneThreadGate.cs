using System;
using System.IO;

namespace Titanium.Quic;

/// <summary>Throwaway gate for the one-thread HTTP/3 loop prototype. Off unless the environment variable is set.</summary>
internal static class H3OneThreadGate
{
    internal const string EnableVariable = "TITANIUM_H3_ONE_THREAD_LOOP";

    internal const string LoopCountVariable = "TITANIUM_H3_ONE_THREAD_LOOPS";

    internal const string PlaceVariable = "TITANIUM_H3_ONE_THREAD_PLACE";

    internal const string StickyVariable = "TITANIUM_H3_ONE_THREAD_STICKY";

    internal static readonly bool Enabled =
        OperatingSystem.IsLinux()
        && string.Equals(Environment.GetEnvironmentVariable(EnableVariable), "1", StringComparison.Ordinal);

    internal static readonly bool PlaceEnabled =
        Enabled
        && string.Equals(Environment.GetEnvironmentVariable(PlaceVariable), "1", StringComparison.Ordinal);

    internal static readonly bool StickyEnabled =
        Enabled
        && string.Equals(Environment.GetEnvironmentVariable(StickyVariable), "1", StringComparison.Ordinal);

    internal static readonly int LoopCount = Enabled ? ResolveLoopCount() : 0;

    [ThreadStatic]
    internal static int LoopIndex;

    [ThreadStatic]
    internal static bool OnLoop;

    [ThreadStatic]
    internal static object? CurrentLoop;

    private static int ResolveLoopCount()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable(LoopCountVariable), out int forced) && forced > 0)
        {
            return Math.Clamp(forced, 1, 8);
        }

        int allowed = AllowedCpuCount();
        int physical = PhysicalCoreCount();
        int n = physical > 0 ? Math.Min(allowed, physical) : allowed;
        return Math.Clamp(n, 1, 8);
    }

    private static int AllowedCpuCount()
    {
        try
        {
            foreach (string line in File.ReadLines("/proc/self/status"))
            {
                if (!line.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal))
                {
                    continue;
                }

                int bits = CountCpuList(line.AsSpan("Cpus_allowed_list:".Length).Trim());
                if (bits > 0)
                {
                    return bits;
                }
            }
        }
        catch (IOException)
        {
        }

        return Math.Max(1, Environment.ProcessorCount);
    }

    private static int CountCpuList(ReadOnlySpan<char> list)
    {
        int bits = 0;
        while (!list.IsEmpty)
        {
            int comma = list.IndexOf(',');
            ReadOnlySpan<char> part = comma < 0 ? list : list[..comma];
            list = comma < 0 ? default : list[(comma + 1)..];
            int dash = part.IndexOf('-');
            if (dash < 0)
            {
                if (int.TryParse(part, out _))
                {
                    bits++;
                }
            }
            else if (int.TryParse(part[..dash], out int start) && int.TryParse(part[(dash + 1)..], out int end) && end >= start)
            {
                bits += end - start + 1;
            }
        }

        return bits;
    }

    private static int PhysicalCoreCount()
    {
        try
        {
            int coresPerSocket = 0;
            int sockets = 0;
            int lastSocket = int.MinValue;
            foreach (string line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("cpu cores", StringComparison.Ordinal))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        _ = int.TryParse(line.AsSpan(colon + 1).Trim(), out coresPerSocket);
                    }
                }
                else if (line.StartsWith("physical id", StringComparison.Ordinal))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0 && int.TryParse(line.AsSpan(colon + 1).Trim(), out int id) && id != lastSocket)
                    {
                        lastSocket = id;
                        sockets++;
                    }
                }
            }

            int physical = coresPerSocket * Math.Max(1, sockets);
            return physical > 0 ? physical : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }
}
