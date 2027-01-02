using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// Pins the proxy-only memory accounting: child-proxy arms (shipped CLI and native peers) must sample
/// the child proxy PID's tree, never the serve-proxy host that wraps it. Library / bare / YARP / MITM
/// arms keep the host tree and are flagged as host-included in the CSV.
/// </summary>
[TestClass]
public class RpsLoadProbeProxyOnlyMemoryTests
{
    [TestMethod]
    public void ProxyMemoryPlanSamplesChildProxyWithoutServeProxyHost()
    {
        var child = ProxyMemorySampling.Plan(proxyHostPid: 4242, proxyChildPid: 5353, originDirectPid: null);
        Assert.AreEqual(5353, child.Pid,
            "a child-proxy arm must sample the child proxy PID, not the serve-proxy host");
        Assert.IsFalse(child.IncludesServeProxyHost);

        var inHost = ProxyMemorySampling.Plan(proxyHostPid: 4242, proxyChildPid: null, originDirectPid: null);
        Assert.AreEqual(4242, inHost.Pid);
        Assert.IsTrue(inHost.IncludesServeProxyHost);

        var originDirect = ProxyMemorySampling.Plan(proxyHostPid: null, proxyChildPid: null, originDirectPid: 6262);
        Assert.AreEqual(6262, originDirect.Pid);
        Assert.IsFalse(originDirect.IncludesServeProxyHost);

        var none = ProxyMemorySampling.Plan(proxyHostPid: null, proxyChildPid: null, originDirectPid: null);
        Assert.IsNull(none.Pid);
        Assert.IsFalse(none.IncludesServeProxyHost);

        Assert.IsTrue(typeof(IProxyChildProcess).IsAssignableFrom(typeof(TitaniumCliHost)),
            "the shipped CLI host must expose its child proxy PID");
        Assert.IsTrue(typeof(IProxyChildProcess).IsAssignableFrom(typeof(NginxHost)));
        Assert.IsTrue(typeof(IProxyChildProcess).IsAssignableFrom(typeof(HaproxyHost)));
        Assert.IsTrue(typeof(IProxyChildProcess).IsAssignableFrom(typeof(EnvoyHost)));
        Assert.IsTrue(typeof(IProxyChildProcess).IsAssignableFrom(typeof(PingoraHost)),
            "the pingora peer host must expose its child proxy PID");
    }

    [TestMethod]
    public void ProxyOnlySamplingExcludesTheHostProcessMemory()
    {
        // This test process plays the serve-proxy host. Give it a resident balloon so its RSS is clearly
        // larger than the idle child proxy's tree; if the host PID were still sampled, the proxy-only
        // figure would carry the balloon too and the gap below would disappear.
        const int balloonBytes = 48 * 1024 * 1024;
        var balloon = GC.AllocateUninitializedArray<byte>(balloonBytes);
        for (var i = 0; i < balloon.Length; i += 4096)
            balloon[i] = 1;

        using var child = StartIdleChild();
        try
        {
            var hostTree = ProcessResourceSampler.Capture(Environment.ProcessId, includeDescendants: true);
            Assert.IsNotNull(hostTree, "host tree capture failed");
            var plan = ProxyMemorySampling.Plan(Environment.ProcessId, child.Id, originDirectPid: null);
            Assert.AreEqual(child.Id, plan.Pid,
                "a child-proxy arm must sample the child PID, not the serve-proxy host");
            Assert.IsFalse(plan.IncludesServeProxyHost);
            var proxyOnly = ProcessResourceSampler.Capture(plan.Pid!.Value, includeDescendants: true);
            Assert.IsNotNull(proxyOnly, "proxy-only capture failed");

            _ = balloon[0];
            GC.KeepAlive(balloon);

            const long minGap = 16L * 1024 * 1024;
            Assert.IsTrue(hostTree.RssBytes >= proxyOnly.RssBytes + minGap,
                string.Create(CultureInfo.InvariantCulture,
                    $"host-inclusive tree ({hostTree.RssBytes} B) must exceed the proxy-only tree ({proxyOnly.RssBytes} B) by at least {minGap} B"));
        }
        finally
        {
            GC.KeepAlive(balloon);
            try
            {
                if (!child.HasExited)
                    child.Kill();
                child.WaitForExit(5000);
            }
            catch
            {
                // Best-effort cleanup of the idle child.
            }
        }
    }

    [TestMethod]
    public async Task CsvWriterAppendsProxyOnlyRssAndHostIncludedFlag()
    {
        using var stream = new MemoryStream();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        await CsvWriter.WriteHeaderAsync(writer);
        var result = new LoadResult(
            Generator: EmbeddedLoadGenerator.DotNetGeneratorName,
            Concurrency: 16,
            DurationSeconds: 8,
            Ok: 1000,
            Errors: 0,
            Rps: 500,
            ErrorRatePercent: 0,
            P50Ms: 1,
            P99Ms: 2,
            MaxMs: 3,
            NegotiatedVersionHint: "1.1");
        var hostTree = new ProcessResourceSample(PeakRssBytes: 900_000, AvgCpuPercent: 5.0);
        var proxyOnly = new ProcessResourceSample(PeakRssBytes: 300_000, AvgCpuPercent: 5.0);

        await CsvWriter.WriteRowAsync(writer, "twp-cli-reverse-http1", result, meetsSlo: true,
            nginxVersion: null, resources: hostTree, proxyOnlyResources: proxyOnly,
            proxyMemoryIncludesHost: false);
        await CsvWriter.WriteRowAsync(writer, "twp-reverse-http1", result, meetsSlo: true,
            nginxVersion: null, resources: hostTree, proxyOnlyResources: hostTree,
            proxyMemoryIncludesHost: true);
        await writer.FlushAsync();

        var lines = Encoding.UTF8.GetString(stream.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.AreEqual(3, lines.Length);
        var header = lines[0].TrimEnd('\r').Split(',');
        var childRow = lines[1].TrimEnd('\r').Split(',');
        var hostRow = lines[2].TrimEnd('\r').Split(',');
        Assert.AreEqual(header.Length, childRow.Length);
        Assert.AreEqual(header.Length, hostRow.Length);

        Assert.AreEqual("proxy_memory_includes_host", header[^1]);
        Assert.AreEqual("proxy_only_rss_peak_bytes", header[^2]);

        int IndexOf(string name) => Array.IndexOf(header, name);
        var oldRss = IndexOf("proxy_rss_peak_bytes");
        var newRss = IndexOf("proxy_only_rss_peak_bytes");
        var includesHost = IndexOf("proxy_memory_includes_host");
        Assert.AreEqual("900000", childRow[oldRss], "the old column keeps the host-inclusive value");
        Assert.AreEqual("300000", childRow[newRss], "the new column carries the proxy-only value");
        Assert.AreEqual("0", childRow[includesHost], "a child-proxy row excludes the host");
        Assert.AreEqual("900000", hostRow[oldRss]);
        Assert.AreEqual("900000", hostRow[newRss], "an in-host proxy repeats the host tree");
        Assert.AreEqual("1", hostRow[includesHost], "an in-host proxy row is flagged host-included");
    }

    private static Process StartIdleChild()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true }
            : new ProcessStartInfo("/bin/sleep", "120") { UseShellExecute = false, CreateNoWindow = true };
        return Process.Start(start)
               ?? throw new InvalidOperationException("Failed to start the idle child process.");
    }
}
