using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// Pins the Linux tree unique set size method (USS + shared-once) from full smaps text: private buckets
/// are summed per process, shared pages are counted once per distinct mapping at the tree maximum.
/// </summary>
[TestClass]
public class RpsLoadProbeTreeUniqueRssTests
{
    [TestMethod]
    public void OneProcessCollapsesToUssPlusSharedEqualsRss()
    {
        const string smaps = """
            00400000-00401000 r-xp 00000000 08:01 1234 /usr/bin/app
            Size:                  4 kB
            Rss:                  16 kB
            Shared_Clean:         12 kB
            Shared_Dirty:          4 kB
            Private_Clean:         2 kB
            Private_Dirty:         6 kB
            7f0000000000-7f0000004000 rw-s 00000000 00:00 0
            Size:                  4 kB
            Rss:                  16 kB
            Shared_Clean:          8 kB
            Shared_Dirty:          0 kB
            Private_Clean:         0 kB
            Private_Dirty:         8 kB
            """;

        var unique = LinuxTreeUniqueRss.Compute([smaps]);

        // private = 2 + 6 + 0 + 8 = 16 kB; shared = 12 + 4 + 8 + 0 = 24 kB; total = 40 kB = sum(Rss).
        Assert.AreEqual(40L * 1024, unique);
    }

    [TestMethod]
    public void SharedMappingAcrossTwoProcessesIsCountedOnceAtTreeMaximum()
    {
        var file = """
            f0000000-f0001000 r--p 00000000 08:01 9999 /usr/lib/libshared.so
            Shared_Clean:        100 kB
            Shared_Dirty:          0 kB
            Private_Clean:         1 kB
            Private_Dirty:         2 kB
            """;
        var fileCopy = """
            e0000000-e0001000 r--p 00000000 08:01 9999 /usr/lib/libshared.so
            Shared_Clean:        140 kB
            Shared_Dirty:         20 kB
            Private_Clean:         3 kB
            Private_Dirty:         4 kB
            """;

        var unique = LinuxTreeUniqueRss.Compute([file, fileCopy]);

        // private = (1+2) + (3+4) = 10 kB; shared once at max(100, 160) = 160 kB; total = 170 kB.
        Assert.AreEqual(170L * 1024, unique);
    }

    [TestMethod]
    public void OneProcessWithTwoVmasSharingDevInodeOffsetSumsBoth()
    {
        const string twoVmas = """
            7f0000000000-7f0000001000 rw-s 00000000 08:01 999 /memfd:shared (deleted)
            Shared_Clean:        100 kB
            Shared_Dirty:          0 kB
            Private_Clean:         1 kB
            Private_Dirty:         0 kB
            7f1000000000-7f1000001000 r--s 00000000 08:01 999 /memfd:shared (deleted)
            Shared_Clean:         50 kB
            Shared_Dirty:          0 kB
            Private_Clean:         2 kB
            Private_Dirty:         0 kB
            """;

        var unique = LinuxTreeUniqueRss.Compute([twoVmas]);

        // Both VMAs count toward this process RSS: private = 1 + 2 = 3 kB; shared = 100 + 50 = 150 kB.
        Assert.AreEqual(153L * 1024, unique);
    }

    [TestMethod]
    public void TwoProcessesSharingOneMappingCountSharedOnce()
    {
        const string first = """
            f0000000-f0001000 r--s 00000000 08:01 999 /memfd:shared (deleted)
            Shared_Clean:        100 kB
            Shared_Dirty:          0 kB
            Private_Clean:         5 kB
            Private_Dirty:         0 kB
            """;
        const string second = """
            e0000000-e0001000 r--s 00000000 08:01 999 /memfd:shared (deleted)
            Shared_Clean:        120 kB
            Shared_Dirty:          0 kB
            Private_Clean:         7 kB
            Private_Dirty:         0 kB
            """;

        var unique = LinuxTreeUniqueRss.Compute([first, second]);

        // private = 5 + 7 = 12 kB; shared once at max(100, 120) = 120 kB; total = 132 kB.
        Assert.AreEqual(132L * 1024, unique);
    }

    [TestMethod]
    public void AnonymousSharedRegionAcrossForkedWorkersIsCountedOnce()
    {
        const string anon = """
            7f0000000000-7f0000010000 rw-s 00000000 00:00 0
            Shared_Clean:         20 kB
            Shared_Dirty:        300 kB
            Private_Clean:         0 kB
            Private_Dirty:        10 kB
            """;
        const string otherAnon = """
            7f1000000000-7f1000010000 rw-s 00000000 00:00 0
            Shared_Clean:          5 kB
            Shared_Dirty:         50 kB
            Private_Clean:         1 kB
            Private_Dirty:         2 kB
            """;

        var unique = LinuxTreeUniqueRss.Compute([anon, anon, otherAnon]);

        // private = 10 + 10 + 3 = 23 kB; shared = 320 kB (counted once) + 55 kB = 375 kB; total = 398 kB.
        Assert.AreEqual(398L * 1024, unique);
    }

    [TestMethod]
    public void CsvPlacesTreeUniqueColumnBeforeTheProxyOnlyColumns()
    {
        var header = CsvWriter.Header.Split(',');
        Assert.AreEqual("proxy_memory_includes_host", header[^1]);
        Assert.AreEqual("proxy_only_rss_peak_bytes", header[^2]);
        Assert.AreEqual("proxy_tree_unique_rss_peak_bytes", header[^3]);
    }
}
