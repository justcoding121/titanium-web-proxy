using System.Globalization;

namespace Titanium.Cli.Config;

/// <summary>
///     Effective CPU and memory ceilings for the process: Linux cgroup v2 quota, cpuset and memory limits bounded
///     against <see cref="Environment.ProcessorCount" /> and the runtime's total available memory.
/// </summary>
internal readonly record struct EffectiveHardwareLimits(int EffectiveCpuCount, long EffectiveMemoryBytes)
{
    internal const string CpuMaxPath = "/sys/fs/cgroup/cpu.max";
    internal const string CpuSetPath = "/sys/fs/cgroup/cpuset.cpus.effective";
    internal const string MemoryMaxPath = "/sys/fs/cgroup/memory.max";

    internal static EffectiveHardwareLimits Probe() =>
        Probe(ReadCgroupFile, Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    internal static EffectiveHardwareLimits Probe(
        Func<string, string?> readFile,
        int processorCount,
        long gcAvailableMemoryBytes)
    {
        var cpuCount = Math.Max(1, processorCount);

        if (ParseCpusetCpuCount(readFile(CpuSetPath)) is { } cpusetCount)
        {
            cpuCount = Math.Min(cpuCount, cpusetCount);
        }

        if (ParseCpuMaxCpuCount(readFile(CpuMaxPath)) is { } quotaCount)
        {
            cpuCount = Math.Min(cpuCount, quotaCount);
        }

        cpuCount = Math.Max(1, cpuCount);

        var memoryBytes = gcAvailableMemoryBytes > 0 ? gcAvailableMemoryBytes : 0;
        if (ParseMemoryMaxBytes(readFile(MemoryMaxPath)) is { } cgroupBytes)
        {
            memoryBytes = memoryBytes > 0 ? Math.Min(memoryBytes, cgroupBytes) : cgroupBytes;
        }

        return new EffectiveHardwareLimits(cpuCount, memoryBytes);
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

        return cpus.Count > 0 ? cpus.Count : null;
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

    private static bool TryParseCpuId(string token, out int cpu) =>
        int.TryParse(token.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out cpu) && cpu >= 0;

    private static string? ReadCgroupFile(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
