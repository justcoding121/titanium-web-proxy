using System.Net.Sockets;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.AccessLog;
using Titanium.Cli.Config;
using Titanium.Web.Proxy.Configuration;
using Titanium.Web.Proxy.Configuration.Models;

namespace Titanium.Cli.Tests;

[TestClass]
public class JsonAccessLogTests
{
    [TestMethod]
    public void FormatRecord_ProducesNdjsonShape()
    {
        var json = JsonAccessLogWriter.FormatRecord(new AccessLogEntry
        {
            Method = "GET",
            Url = "http://example/x",
            Host = "example",
            Status = 200,
            DurationMs = 12.5,
            ClientIp = "127.0.0.1",
        });
        using var doc = JsonDocument.Parse(json);
        Assert.AreEqual("GET", doc.RootElement.GetProperty("method").GetString());
        Assert.AreEqual(200, doc.RootElement.GetProperty("status").GetInt32());
        Assert.IsFalse(json.Contains("body", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void ReadClientIp_ReturnsNullWhenTheSocketIsAlreadyGone()
    {
        Assert.IsNull(JsonAccessLogWriter.ReadClientIp(() => throw new ObjectDisposedException("socket")));
        Assert.IsNull(JsonAccessLogWriter.ReadClientIp(() => throw new SocketException()));
        Assert.IsNull(JsonAccessLogWriter.ReadClientIp(() => throw new InvalidOperationException("closed")));
        Assert.AreEqual("127.0.0.1", JsonAccessLogWriter.ReadClientIp(() => "127.0.0.1"));
    }

    [TestMethod]
    public void SampleRate_Zero_SkipsWrites()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-access-" + Guid.NewGuid().ToString("N") + ".ndjson");
        try
        {
            using (var writer = new JsonAccessLogWriter(path, sampleRate: 0))
            {
                writer.TryWriteRecord("GET", "http://x/", "x", 200, null, "127.0.0.1");
            }

            var text = File.Exists(path) ? File.ReadAllText(path) : "";
            Assert.AreEqual("", text.Trim());
        }
        finally
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }

    [TestMethod]
    public void LiteSink_WritesAJsonLineWithoutASession()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-access-" + Guid.NewGuid().ToString("N") + ".ndjson");
        try
        {
            using (var writer = new JsonAccessLogWriter(path, sampleRate: 1))
            {
                writer.Sink.Record(new Titanium.Web.Proxy.Network.LiteAccessLogRecord(
                    DateTimeOffset.UtcNow, "GET", "/ping", "HTTP/1.1", 204, 1.5, 20, 40, "127.0.0.1", "all", "origin", "d1"));
            }

            var text = File.ReadAllText(path);
            StringAssert.Contains(text, "\"method\":\"GET\"");
            StringAssert.Contains(text, "/ping");
            StringAssert.Contains(text, "\"status\":204");
        }
        finally
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }

    [TestMethod]
    public void LiteSink_SampleRateZero_DropsTheRecord()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-access-" + Guid.NewGuid().ToString("N") + ".ndjson");
        try
        {
            using (var writer = new JsonAccessLogWriter(path, sampleRate: 0))
            {
                writer.Sink.Record(new Titanium.Web.Proxy.Network.LiteAccessLogRecord(
                    DateTimeOffset.UtcNow, "GET", "/skip", "HTTP/1.1", 204, 1, 0, 0, null, null, null, null));
            }

            Assert.IsFalse(File.Exists(path) && File.ReadAllText(path).Contains("/skip", StringComparison.Ordinal));
        }
        finally
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }

    [TestMethod]
    public void SampleRate_One_AppendsLine()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-access-" + Guid.NewGuid().ToString("N") + ".ndjson");
        try
        {
            using (var writer = new JsonAccessLogWriter(path, sampleRate: 1))
            {
                writer.TryWriteRecord("GET", "http://x/access-log", "x", 200, 1.2, "127.0.0.1");
            }

            var text = File.ReadAllText(path);
            Assert.IsTrue(text.Contains("access-log", StringComparison.Ordinal));
        }
        finally
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }

    [TestMethod]
    public void ConfigNeedsSessionPath_True_ForAccessLog()
    {
        var cfg = new TwpConfig
        {
            Server = new ServerConfig
            {
                AccessLog = new AccessLogConfig { Path = "/tmp/access.ndjson", SampleRate = 1 },
            },
        };
        Assert.IsFalse(RunCommand.ConfigNeedsSessionPath(cfg));
    }

    [TestMethod]
    public void Validator_Rejects_InvalidSampleRate()
    {
        var cfg = new TwpConfig
        {
            Server = new ServerConfig
            {
                AccessLog = new AccessLogConfig { Path = "a.ndjson", SampleRate = 1.5 },
            },
        };
        var errors = TwpConfigValidator.Validate(cfg);
        Assert.IsTrue(errors.Any(e => e.Contains("sampleRate", StringComparison.OrdinalIgnoreCase)));
    }
}
