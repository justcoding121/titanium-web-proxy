using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;

namespace Titanium.Cli.Tests;

[TestClass]
public class EffectiveHardwareLimitsTests
{
    [TestMethod]
    [DataRow(null, null)]
    [DataRow("", null)]
    [DataRow("max 100000", null)]
    [DataRow("MAX 100000", null)]
    [DataRow("200000 100000", 2)]
    [DataRow("50000 100000", 1)]
    [DataRow("150000 100000", 2)]
    [DataRow("100000 100000", 1)]
    [DataRow("10000 100000", 1)]
    [DataRow("0 100000", null)]
    [DataRow("200000 0", null)]
    [DataRow("-100000 100000", null)]
    [DataRow("abc 100000", null)]
    [DataRow("200000 abc", null)]
    [DataRow("200000", null)]
    [DataRow("200000 100000 extra", null)]
    [DataRow(" 200000  100000 \n", 2)]
    public void ParseCpuMaxCpuCount_ParsesQuotaAndFallsBackOnMalformed(string? content, int? expected)
    {
        Assert.AreEqual(expected, EffectiveHardwareLimits.ParseCpuMaxCpuCount(content));
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("", null)]
    [DataRow("0-3", 4)]
    [DataRow("0,2,4-5", 4)]
    [DataRow("3", 1)]
    [DataRow(" 0 - 1 ", 2)]
    [DataRow("0-1,3", 3)]
    [DataRow("0,0-1", 2)]
    [DataRow("3-1", null)]
    [DataRow("a", null)]
    [DataRow("0-", null)]
    [DataRow("-1", null)]
    [DataRow("0,,1", null)]
    [DataRow("0-1-2", null)]
    [DataRow("0-1000000", null)]
    public void ParseCpusetCpuCount_ParsesRangesAndRejectsMalformed(string? content, int? expected)
    {
        Assert.AreEqual(expected, EffectiveHardwareLimits.ParseCpusetCpuCount(content));
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("", null)]
    [DataRow("max", null)]
    [DataRow("MAX", null)]
    [DataRow("536870912", 536870912L)]
    [DataRow(" 536870912\n", 536870912L)]
    [DataRow("0", null)]
    [DataRow("-1", null)]
    [DataRow("abc", null)]
    [DataRow("123abc", null)]
    public void ParseMemoryMaxBytes_ParsesNumericLimitAndIgnoresMaxOrMalformed(string? content, long? expected)
    {
        Assert.AreEqual(expected, EffectiveHardwareLimits.ParseMemoryMaxBytes(content));
    }

    [TestMethod]
    public void Probe_BoundsCpuByCpusetAndQuota()
    {
        var files = new Dictionary<string, string?>
        {
            [EffectiveHardwareLimits.CpuMaxPath] = "300000 100000",
            [EffectiveHardwareLimits.CpuSetPath] = "0-3",
            [EffectiveHardwareLimits.MemoryMaxPath] = "536870912",
        };

        var limits = EffectiveHardwareLimits.Probe(path => files.GetValueOrDefault(path), 8, 4L * 1024 * 1024 * 1024);

        Assert.AreEqual(3, limits.EffectiveCpuCount);
        Assert.AreEqual(536870912L, limits.EffectiveMemoryBytes);
    }

    [TestMethod]
    public void Probe_UsesProcessorCountWhenCgroupReportsUnlimitedOrMalformed()
    {
        var files = new Dictionary<string, string?>
        {
            [EffectiveHardwareLimits.CpuMaxPath] = "max 100000",
            [EffectiveHardwareLimits.CpuSetPath] = "not-a-cpuset",
            [EffectiveHardwareLimits.MemoryMaxPath] = "max",
        };

        var limits = EffectiveHardwareLimits.Probe(path => files.GetValueOrDefault(path), 6, 2L * 1024 * 1024 * 1024);

        Assert.AreEqual(6, limits.EffectiveCpuCount);
        Assert.AreEqual(2L * 1024 * 1024 * 1024, limits.EffectiveMemoryBytes);
    }

    [TestMethod]
    public void Probe_MissingFilesFallBackToRuntimeValues()
    {
        var requested = new List<string>();
        var limits = EffectiveHardwareLimits.Probe(
            path =>
            {
                requested.Add(path);
                return null;
            },
            4,
            3L * 1024 * 1024 * 1024);

        Assert.AreEqual(4, limits.EffectiveCpuCount);
        Assert.AreEqual(3L * 1024 * 1024 * 1024, limits.EffectiveMemoryBytes);
        CollectionAssert.Contains(requested, EffectiveHardwareLimits.CpuMaxPath);
        CollectionAssert.Contains(requested, EffectiveHardwareLimits.CpuSetPath);
        CollectionAssert.Contains(requested, EffectiveHardwareLimits.MemoryMaxPath);
    }

    [TestMethod]
    public void Probe_NeverReturnsZeroCpuAndUsesCgroupMemoryWhenRuntimeReportsZero()
    {
        var files = new Dictionary<string, string?>
        {
            [EffectiveHardwareLimits.CpuMaxPath] = "50000 100000",
            [EffectiveHardwareLimits.CpuSetPath] = "0",
            [EffectiveHardwareLimits.MemoryMaxPath] = "268435456",
        };

        var limits = EffectiveHardwareLimits.Probe(path => files.GetValueOrDefault(path), 0, 0);

        Assert.AreEqual(1, limits.EffectiveCpuCount);
        Assert.AreEqual(268435456L, limits.EffectiveMemoryBytes);
    }

    [TestMethod]
    public void Probe_ClampsToRuntimeMemoryAndHandlesUnknownMemory()
    {
        var files = new Dictionary<string, string?>
        {
            [EffectiveHardwareLimits.CpuMaxPath] = "max 100000",
            [EffectiveHardwareLimits.CpuSetPath] = null,
            [EffectiveHardwareLimits.MemoryMaxPath] = "536870912",
        };

        var bounded = EffectiveHardwareLimits.Probe(path => files.GetValueOrDefault(path), 2, 1024 * 1024 * 1024);
        Assert.AreEqual(536870912L, bounded.EffectiveMemoryBytes, "a lower cgroup limit wins over runtime memory");

        files[EffectiveHardwareLimits.MemoryMaxPath] = "max";
        var unknown = EffectiveHardwareLimits.Probe(path => files.GetValueOrDefault(path), 2, 0);
        Assert.AreEqual(0L, unknown.EffectiveMemoryBytes);
    }

    [TestMethod]
    public void Probe_Default_ReadsHostWithoutThrowing()
    {
        var limits = EffectiveHardwareLimits.Probe();

        Assert.IsTrue(limits.EffectiveCpuCount >= 1);
        Assert.IsTrue(limits.EffectiveMemoryBytes >= 0);
    }
}
