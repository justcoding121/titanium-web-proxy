using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Titanium.Web.Proxy.Helpers;

/// <summary>
///     Effective CPU and memory ceilings for the process: Linux cgroup v2 quota, cpuset and memory limits bounded
///     against <see cref="Environment.ProcessorCount" /> and the runtime's total available memory.
/// </summary>
public readonly record struct EffectiveHardwareLimits(int EffectiveCpuCount, long EffectiveMemoryBytes)
{
    internal const string CgroupRoot = "/sys/fs/cgroup";
    internal const string ProcSelfCgroupPath = "/proc/self/cgroup";
    internal const string CpuMaxPath = CgroupRoot + "/cpu.max";
    internal const string CpuSetPath = CgroupRoot + "/cpuset.cpus.effective";
    internal const string MemoryMaxPath = CgroupRoot + "/memory.max";

    /// <summary>
    ///     Probes the current effective hardware limits of this process: the tightest Linux cgroup v2 CPU
    ///     (cpuset and quota) and memory ceiling bounded by the runtime's processor count and available memory.
    /// </summary>
    public static EffectiveHardwareLimits Probe() =>
        Probe(ReadCgroupFile, Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    internal static EffectiveHardwareLimits Probe(
        Func<string, string?> readFile,
        int processorCount,
        long gcAvailableMemoryBytes)
    {
        var cpuCount = Math.Max(1, processorCount);
        var relativePath = ParseCgroupV2Path(readFile(ProcSelfCgroupPath)) ?? "/";

        var cpuset = ParseCpusetCpuCount(readFile(CgroupFile(relativePath, "cpuset.cpus.effective")));
        if (cpuset is null && relativePath != "/")
        {
            cpuset = ParseCpusetCpuCount(readFile(CpuSetPath));
        }

        if (cpuset is { } cpusetCount)
        {
            cpuCount = Math.Min(cpuCount, cpusetCount);
        }

        int? quotaCount = null;
        long? memoryLimit = null;
        for (var directory = relativePath; ;)
        {
            quotaCount = MinPositive(quotaCount, ParseCpuMaxCpuCount(readFile(CgroupFile(directory, "cpu.max"))));
            memoryLimit = MinPositive(memoryLimit, ParseMemoryMaxBytes(readFile(CgroupFile(directory, "memory.max"))));
            if (directory == "/")
            {
                break;
            }

            var slash = directory.LastIndexOf('/');
            directory = slash <= 0 ? "/" : directory[..slash];
        }

        if (quotaCount is { } quota)
        {
            cpuCount = Math.Min(cpuCount, quota);
        }

        cpuCount = Math.Max(1, cpuCount);

        var memoryBytes = Math.Max(0, gcAvailableMemoryBytes);
        if (memoryLimit is { } cgroupBytes)
        {
            memoryBytes = memoryBytes > 0 ? Math.Min(memoryBytes, cgroupBytes) : cgroupBytes;
        }

        return new EffectiveHardwareLimits(cpuCount, memoryBytes);
    }

    internal static string? ParseCgroupV2Path(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("0::", StringComparison.Ordinal))
            {
                continue;
            }

            var path = line[3..];
            if (path.Length == 0 || path[0] != '/')
            {
                return null;
            }

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (var segment in segments)
            {
                if (segment is "." or "..")
                {
                    return null;
                }
            }

            return segments.Length == 0 ? "/" : "/" + string.Join('/', segments);
        }

        return null;
    }

    internal static int? ParseCpuMaxCpuCount(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var tokens = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != 2)
        {
            return null;
        }

        if (string.Equals(tokens[0], "max", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!long.TryParse(tokens[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota) || quota <= 0)
        {
            return null;
        }

        if (!long.TryParse(tokens[1], NumberStyles.None, CultureInfo.InvariantCulture, out var period) || period <= 0)
        {
            return null;
        }

        var cpus = Math.Ceiling((double)quota / period);
        return cpus >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)cpus);
    }

    internal static int? ParseCpusetCpuCount(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var cpus = new HashSet<int>();
        foreach (var part in content.Split(','))
        {
            var token = part.Trim();
            if (token.Length == 0)
            {
                return null;
            }

            var dash = token.IndexOf('-');
            if (dash < 0)
            {
                if (!TryParseCpuId(token, out var cpu))
                {
                    return null;
                }

                cpus.Add(cpu);
                continue;
            }

            if (token.IndexOf('-', dash + 1) >= 0)
            {
                return null;
            }

            if (!TryParseCpuId(token[..dash], out var start)
                || !TryParseCpuId(token[(dash + 1)..], out var end)
                || start > end
                || (long)end - start >= 1_000_000)
            {
                return null;
            }

            for (var cpu = start; ; cpu++)
            {
                cpus.Add(cpu);
                if (cpu == end)
                {
                    break;
                }
            }
        }

        return cpus.Count;
    }

    internal static long? ParseMemoryMaxBytes(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var token = content.Trim();
        if (string.Equals(token, "max", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) && bytes > 0
            ? bytes
            : null;
    }

    internal static string? ReadTextFileOrNull(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryParseCpuId(string token, out int cpu) =>
        int.TryParse(token.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out cpu) && cpu >= 0;

    private static string CgroupFile(string relativePath, string fileName) =>
        relativePath == "/" ? CgroupRoot + "/" + fileName : CgroupRoot + relativePath + "/" + fileName;

    private static int? MinPositive(int? current, int? candidate) =>
        current is null ? candidate : candidate is null ? current : Math.Min(current.Value, candidate.Value);

    private static long? MinPositive(long? current, long? candidate) =>
        current is null ? candidate : candidate is null ? current : Math.Min(current.Value, candidate.Value);

    private static string? ReadCgroupFile(string path) =>
        OperatingSystem.IsLinux() ? ReadTextFileOrNull(path) : null;
}
