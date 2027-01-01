using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// Pins the direct client-handler origin modes (H1 TLS, H2 TLS, H3) and their client-process
/// metric columns so a ramp cannot silently fall back to the origin child's proxy_* numbers.
/// </summary>
[TestClass]
public class RpsLoadProbeOriginDirectHandlerTests
{
    [TestMethod]
    public void HandlerDirectModesHaveStableNamesAndWireKeys()
    {
        Assert.AreEqual("origin-direct-h1tls", ServeProxyHost.ModeName(ProbeMode.OriginDirectH1Tls));
        Assert.AreEqual("origin-direct-h2tls", ServeProxyHost.ModeName(ProbeMode.OriginDirectH2Tls));
        Assert.AreEqual("origin-direct-h3", ServeProxyHost.ModeName(ProbeMode.OriginDirectH3));
        Assert.AreEqual("compare-handler", ServeProxyHost.ModeName(ProbeMode.CompareHandler));

        Assert.AreEqual("origin-direct-h1tls",
            ComparisonGroup.Key(ProbeMode.OriginDirectH1Tls, "origin-direct-h1tls"));
        Assert.AreEqual("origin-direct-h2tls",
            ComparisonGroup.Key(ProbeMode.OriginDirectH2Tls, "origin-direct-h2tls"));
        Assert.AreEqual("origin-direct-h3",
            ComparisonGroup.Key(ProbeMode.OriginDirectH3, "origin-direct-h3"));

        Assert.IsTrue(ComparisonGroup.KeyUsesTcpTls("origin-direct-h1tls"));
        Assert.IsTrue(ComparisonGroup.KeyUsesTcpTls("origin-direct-h2tls"));
        Assert.IsFalse(ComparisonGroup.KeyUsesTcpTls("origin-direct-h3"));
    }

    [TestMethod]
    public async Task CsvWriterRecordsClientProcessMetricsAndLeavesOriginColumnsBlank()
    {
        using var stream = new MemoryStream();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        await CsvWriter.WriteHeaderAsync(writer);
        var result = new LoadResult(
            Generator: EmbeddedLoadGenerator.ManagedGeneratorName,
            Concurrency: 1,
            DurationSeconds: 1,
            Ok: 1000,
            Errors: 0,
            Rps: 1000,
            ErrorRatePercent: 0,
            P50Ms: 1,
            P99Ms: 2,
            MaxMs: 3,
            NegotiatedVersionHint: "2.0:1000");
        var client = new ProcessResourceSample(PeakRssBytes: 123_456, AvgCpuPercent: 12.5);

        await CsvWriter.WriteRowAsync(writer, "origin-direct-h2tls", result, meetsSlo: true,
            nginxVersion: null, clientResources: client);
        await writer.FlushAsync();

        var lines = Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.AreEqual(2, lines.Length);
        var header = lines[0].TrimEnd('\r').Split(',');
        var row = lines[1].TrimEnd('\r').Split(',');
        Assert.AreEqual(header.Length, row.Length);

        int IndexOf(string name) => Array.IndexOf(header, name);
        var proxyRss = IndexOf("proxy_rss_peak_bytes");
        var proxyCpu = IndexOf("proxy_cpu_avg_pct");
        var proxyCpuUs = IndexOf("proxy_cpu_us");
        var clientRss = IndexOf("client_rss_peak_bytes");
        var clientCpu = IndexOf("client_cpu_avg_pct");
        var clientCpuUs = IndexOf("client_cpu_us");
        Assert.IsTrue(proxyRss >= 0 && proxyCpu >= 0 && proxyCpuUs >= 0);
        Assert.IsTrue(clientRss >= 0 && clientCpu >= 0 && clientCpuUs >= 0);

        Assert.AreEqual("", row[proxyRss], "origin-direct handler arms must not report the origin child as proxy RSS");
        Assert.AreEqual("", row[proxyCpu], "origin-direct handler arms must not report the origin child as proxy CPU");
        Assert.AreEqual("", row[proxyCpuUs]);
        Assert.AreEqual("123456", row[clientRss]);
        Assert.AreEqual("12.50", row[clientCpu]);

        var busyCores = 12.5 / 100.0 * Environment.ProcessorCount;
        var expectedCpuUs = busyCores / 1000.0 * 1_000_000.0;
        var actualCpuUs = double.Parse(row[clientCpuUs], CultureInfo.InvariantCulture);
        Assert.AreEqual(expectedCpuUs, actualCpuUs, 0.01);
    }
}
