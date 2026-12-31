using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Regression (2026-10-07): an HTTP/1.1-only origin rejects the h2-only ALPN probe
///     (SEC_E_NO_APPLICATION_PROTOCOL). That is an expected, definitive answer — the client must still get
///     its response over HTTP/1.1 and the proxy must not log it as a warning or error.
/// </summary>
[TestClass]
public class AlpnRejectedByOriginTests
{
    [TestMethod]
    [TestCategory("Regression-2026-10-07")]
    [Timeout(30 * 1000)]
    public async Task AlpnRejectedByOrigin_ClientStillGetsResponse_WithoutWarningsOrErrors()
    {
        SpikeAlpnDiag.Event("TEST start");
        var logs = new LevelCapturingLoggerFactory();
        using var watchdogCts = new CancellationTokenSource();
        var watchdog = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(25000, watchdogCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            SpikeAlpnDiag.DumpPending("WATCHDOG-25s pending wait");
            var entries = logs.Entries;
            var start = Math.Max(0, entries.Length - 40);
            for (var i = start; i < entries.Length; i++)
                SpikeAlpnDiag.Event($"log[{entries[i].Level}] {entries[i].Message}");
        });

        try
        {
            SpikeAlpnDiag.Begin("test-setup");
            using var origin = new Http11OnlyOriginServer(TestCertificateAuthority.ServerCertificate);

            using var testSuite = new TestSuite();
            var proxy = testSuite.GetProxy();
            proxy.Logging.LoggerFactory = logs;
            proxy.EnableHttp2 = true;
            proxy.EnableTcpServerConnectionPrefetch = false;

            using var client = TestHelper.GetHttpClient(proxy.ProxyEndPoints[0].Port);
            SpikeAlpnDiag.End("test-setup");
            if (SpikeAlpnDiag.Enabled)
                SpikeAlpnDiag.Event(
                    $"test proxy port={proxy.ProxyEndPoints[0].Port} origin port={origin.Port}");

            SpikeAlpnDiag.Begin("GetAsync");
            using var response = await client.GetAsync($"https://localhost:{origin.Port}/");
            SpikeAlpnDiag.End("GetAsync");
            SpikeAlpnDiag.Event($"response status={(int)response.StatusCode}");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            SpikeAlpnDiag.Event(
                $"response headers received; errors={logs.Count(LogLevel.Error)} warnings={logs.Count(LogLevel.Warning)}");
            Assert.AreEqual(0, logs.Count(LogLevel.Error), logs.Describe(LogLevel.Error));
            Assert.AreEqual(0, logs.Count(LogLevel.Warning), logs.Describe(LogLevel.Warning));
            SpikeAlpnDiag.Event("TEST passed");
        }
        finally
        {
            watchdogCts.Cancel();
            try
            {
                await watchdog;
            }
            catch
            {
                // Watchdog cancellation is expected when the test completes before 25 s.
            }
        }
    }
}
