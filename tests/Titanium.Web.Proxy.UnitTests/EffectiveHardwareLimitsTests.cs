using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Web.Proxy.UnitTests;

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
    [DataRow("999999999999 1", int.MaxValue)]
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
    [DataRow(null, null)]
    [DataRow("", null)]
    [DataRow("0::/", "/")]
    [DataRow("0::/system.slice/titanium.service\n", "/system.slice/titanium.service")]
    [DataRow("12:cpuset:/legacy\n0::/user.slice/user-1000.slice\n", "/user.slice/user-1000.slice")]
    [DataRow("0::/system.slice/titanium.service/", "/system.slice/titanium.service")]
    [DataRow("0::/kubepods.slice//pod123", "/kubepods.slice/pod123")]
    [DataRow("0::relative", null)]
    [DataRow("0::", null)]
    [DataRow("0::/system.slice/../escape", null)]
    [DataRow("0::/system.slice/./here", null)]
    [DataRow("1::/not-v2\n2::/also-not\n", null)]
    public void ParseCgroupV2Path_ResolvesUnifiedHierarchyPathAndRejectsInvalid(string? content, string? expected)
    {
        Assert.AreEqual(expected, EffectiveHardwareLimits.ParseCgroupV2Path(content));
    }

    [TestMethod]
    public void Probe_WalksNestedCgroupHierarchyForTightestLimits()
    {
        const string service = "/system.slice/titanium.service";
        var files = new Dictionary<string, string?>
        {
            [EffectiveHardwareLimits.ProcSelfCgroupPath] = $"12:cpuset:/ignored\n0::{service}\n",
            [EffectiveHardwareLimits.CgroupRoot + service + "/cpuset.cpus.effective"] = "0-1",
            [EffectiveHardwareLimits.CgroupRoot + service + "/cpu.max"] = "max 100000",
            [EffectiveHardwareLimits.CgroupRoot + service + "/memory.max"] = "max",
            [EffectiveHardwareLimits.CgroupRoot + "/system.slice/cpu.max"] = "300000 100000",
            [EffectiveHardwareLimits.CgroupRoot + "/system.slice/memory.max"] = "268435456",
            [EffectiveHardwareLimits.CpuMaxPath] = "400000 100000",
            [EffectiveHardwareLimits.MemoryMaxPath] = "1073741824",
        };

        var limits = EffectiveHardwareLimits.Probe(path => files.GetValueOrDefault(path), 8, 4L * 1024 * 1024 * 1024);

        Assert.AreEqual(2, limits.EffectiveCpuCount, "own cpuset and the tightest quota across the hierarchy win");
        Assert.AreEqual(268435456L, limits.EffectiveMemoryBytes, "the tightest memory limit across the hierarchy wins");
    }

    [TestMethod]
    public void Probe_UsesTighterChildLimitAndFallsBackToRootCpuset()
    {
        const string pod = "/kubepods.slice/kubepods-burstable.slice/pod123";
        var files = new Dictionary<string, string?>
        {
            [EffectiveHardwareLimits.ProcSelfCgroupPath] = $"0::{pod}\n",
            [EffectiveHardwareLimits.CgroupRoot + pod + "/cpu.max"] = "200000 100000",
            [EffectiveHardwareLimits.CgroupRoot + pod + "/memory.max"] = "134217728",
            [EffectiveHardwareLimits.CgroupRoot + "/system.slice/burstable/cpu.max"] = "max 100000",
            [EffectiveHardwareLimits.CpuSetPath] = "0-3",
            [EffectiveHardwareLimits.MemoryMaxPath] = "1073741824",
        };

        var limits = EffectiveHardwareLimits.Probe(path => files.GetValueOrDefault(path), 16, 4L * 1024 * 1024 * 1024);

        Assert.AreEqual(2, limits.EffectiveCpuCount, "the child quota wins and a missing own cpuset falls back to root");
        Assert.AreEqual(134217728L, limits.EffectiveMemoryBytes);
    }

    [TestMethod]
    public void Probe_InvalidCgroupPathFallsBackToRootHierarchy()
    {
        var files = new Dictionary<string, string?>
        {
            [EffectiveHardwareLimits.ProcSelfCgroupPath] = "0::../escape\n",
            [EffectiveHardwareLimits.CpuMaxPath] = "300000 100000",
            [EffectiveHardwareLimits.CpuSetPath] = "0-1",
            [EffectiveHardwareLimits.MemoryMaxPath] = "536870912",
        };

        var limits = EffectiveHardwareLimits.Probe(path => files.GetValueOrDefault(path), 8, 4L * 1024 * 1024 * 1024);

        Assert.AreEqual(2, limits.EffectiveCpuCount);
        Assert.AreEqual(536870912L, limits.EffectiveMemoryBytes);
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

    [TestMethod]
    public void ReadTextFileOrNull_ReadsExistingFileAndReturnsNullWhenMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"twp-cgroup-{Guid.NewGuid():N}");
        File.WriteAllText(path, "200000 100000");
        try
        {
            Assert.AreEqual("200000 100000", EffectiveHardwareLimits.ReadTextFileOrNull(path));
            Assert.IsNull(EffectiveHardwareLimits.ReadTextFileOrNull(path + ".missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
