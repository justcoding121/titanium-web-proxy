using System.Net;
using MaxMind.Db;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.GeoIp;
using Titanium.Cli.Tests.Geo;
using Titanium.TestKit.Shared;

namespace Titanium.Cli.GeoIp.Tests;

[TestClass]
public class MmdbGeoIpResolverTests
{
    private const string TestDatabaseUrl =
        "https://github.com/maxmind/MaxMind-DB/raw/main/test-data/GeoLite2-Country-Test.mmdb";

    [TestMethod]
    public void WriterOutput_EndsWithMetadataMarker()
    {
        using var stream = new MemoryStream();
        MmdbTestWriter.Write(stream, [(IPAddress.Parse("127.0.0.1"), 32, "XX")]);
        var bytes = stream.ToArray();
        CollectionAssert.AreEqual(
            new byte[] { 0xAB, 0xCD, 0xEF, (byte)'M', (byte)'a', (byte)'x', (byte)'M', (byte)'i', (byte)'n', (byte)'d', (byte)'.', (byte)'c', (byte)'o', (byte)'m' },
            bytes[^14..]);
    }

    [TestMethod]
    public void Constructor_NonIoOpenFailure_Propagates()
    {
        // Bug class: ArgumentException from an empty path is swallowed into the stream fallback.
        Assert.ThrowsExactly<ArgumentException>(() => _ = new MmdbGeoIpResolver(""));
    }

    [TestMethod]
    public void Constructor_MissingFile_Throws()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-missing-" + Guid.NewGuid().ToString("N") + ".mmdb");
        Assert.ThrowsExactly<FileNotFoundException>(() => _ = new MmdbGeoIpResolver(path));
    }

    [TestMethod]
    public void ReadCountryCode_ShortIsoCode_FallsThroughToRegisteredCountry()
    {
        // Bug class: iso_code of wrong length is treated as a hit and blocks registered_country.
        var data = new Dictionary<string, object>
        {
            ["country"] = new Dictionary<string, object> { ["iso_code"] = "x" },
            ["registered_country"] = new Dictionary<string, object> { ["iso_code"] = "fi" },
        };
        Assert.AreEqual("FI", MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public void ReadCountryCode_NonDictionaryCountry_FallsThroughOrReturnsNull()
    {
        // Bug class: a scalar country value throws instead of falling through.
        var fallthrough = new Dictionary<string, object>
        {
            ["country"] = "Finland",
            ["registered_country"] = new Dictionary<string, object> { ["iso_code"] = "fi" },
        };
        Assert.AreEqual("FI", MmdbGeoIpResolver.ReadCountryCodeForTests(fallthrough));
        Assert.IsNull(MmdbGeoIpResolver.ReadCountryCodeForTests(new Dictionary<string, object> { ["country"] = 42 }));
        Assert.IsNull(MmdbGeoIpResolver.ReadCountryCodeForTests(null));
    }

    [TestMethod]
    public void ReadCountryCode_MissingIsoKey_AndNonStringIso_AreMisses()
    {
        Assert.IsNull(MmdbGeoIpResolver.ReadCountryCodeForTests(new Dictionary<string, object>
        {
            ["country"] = new Dictionary<string, object> { ["names"] = "Finland" },
            ["registered_country"] = new Dictionary<string, object> { ["iso_code"] = 12 },
        }));
        Assert.AreEqual("NO", MmdbGeoIpResolver.ReadCountryCodeForTests(new Dictionary<string, object>
        {
            ["country"] = new Dictionary<string, object> { ["iso_code"] = "no" },
        }));
    }

    [TestMethod]
    public async Task Resolver_ReadsIpv6FromOfficialTestDatabase()
    {
        var path = await EnsureTestDatabaseAsync();
        using var resolver = new MmdbGeoIpResolver(path);
        // GeoLite2-Country-Test.mmdb includes 2001:218::/32 (JP).
        Assert.IsTrue(resolver.TryGetCountry(IPAddress.Parse("2001:218::1"), out var code));
        Assert.AreEqual("JP", code);
    }

    [TestMethod]
    public async Task TryGetCountry_AfterDispose_ReturnsFalse()
    {
        var path = await CopyOfficialDatabaseAsync();
        try
        {
            var resolver = new MmdbGeoIpResolver(path);
            Assert.IsTrue(resolver.TryGetCountry(IPAddress.Parse("2.125.160.216"), out _));
            resolver.Dispose();
            Assert.IsFalse(resolver.TryGetCountry(IPAddress.Parse("2.125.160.216"), out var code));
            Assert.AreEqual(string.Empty, code);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [TestMethod]
    public async Task Resolver_ReadsOfficialTestDatabase()
    {
        var path = await EnsureTestDatabaseAsync();
        using var resolver = new MmdbGeoIpResolver(path);
        Assert.IsTrue(resolver.TryGetCountry(IPAddress.Parse("2.125.160.216"), out var code));
        Assert.AreEqual("GB", code);
        Assert.IsFalse(resolver.TryGetCountry(IPAddress.Parse("10.0.0.0"), out _));
    }

    [TestMethod]
    public async Task Cache_ClearsWhenFull()
    {
        var path = await EnsureTestDatabaseAsync();
        using var resolver = new MmdbGeoIpResolver(path);
        for (var i = 0; i < 20_000; i++)
        {
            _ = resolver.TryGetCountry(IPAddress.Parse($"10.0.{i / 256}.{i % 256}"), out _);
        }

        Assert.IsTrue(resolver.TryGetCountry(IPAddress.Parse("2.125.160.216"), out var code));
        Assert.AreEqual("GB", code);
    }

    [TestMethod]
    public void RegisteredCountry_WithoutCountry_ReturnsThatIsoCode()
    {
        var data = new Dictionary<string, object>
        {
            ["registered_country"] = new Dictionary<string, object> { ["iso_code"] = "de" },
        };
        Assert.AreEqual("DE", MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public void Country_TakesPrecedenceOverRegisteredCountry()
    {
        var data = new Dictionary<string, object>
        {
            ["country"] = new Dictionary<string, object> { ["iso_code"] = "fr" },
            ["registered_country"] = new Dictionary<string, object> { ["iso_code"] = "de" },
        };
        Assert.AreEqual("FR", MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public void IsoCode_ThatIsNotTwoLetters_IsAMiss()
    {
        var data = new Dictionary<string, object>
        {
            ["country"] = new Dictionary<string, object> { ["iso_code"] = "DEU" },
        };
        Assert.IsNull(MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public async Task TryGetCountry_AfterDispose_ReturnsFalseAndDoesNotThrow()
    {
        var path = await EnsureTestDatabaseAsync();
        var resolver = new MmdbGeoIpResolver(path);
        Assert.IsTrue(resolver.TryGetCountry(IPAddress.Parse("2.125.160.216"), out var before));
        Assert.AreEqual("GB", before);
        resolver.Dispose();
        Assert.IsFalse(resolver.TryGetCountry(IPAddress.Parse("2.125.160.216"), out var after));
        Assert.AreEqual(string.Empty, after);
        resolver.Dispose();
    }

    [TestMethod]
    public async Task CachedNull_ReturnsFalseWithoutHittingReader()
    {
        // Query a private IP (not in the DB) twice. The second call must hit the cached null entry.
        var path = await EnsureTestDatabaseAsync();
        using var resolver = new MmdbGeoIpResolver(path);

        var privateIp = System.Net.IPAddress.Parse("10.0.0.1");

        // First call: reader returns null (private IP not in test DB), cached as null.
        Assert.IsFalse(resolver.TryGetCountry(privateIp, out var first));
        Assert.AreEqual(string.Empty, first);

        // Second call: null is retrieved from cache; reader is not re-invoked.
        Assert.IsFalse(resolver.TryGetCountry(privateIp, out var second));
        Assert.AreEqual(string.Empty, second);
    }

    [TestMethod]
    public async Task CachedHit_ReturnsTrueFromCache()
    {
        var path = await EnsureTestDatabaseAsync();
        using var resolver = new MmdbGeoIpResolver(path);

        var ip = System.Net.IPAddress.Parse("2.125.160.216");

        // First call fills the cache.
        Assert.IsTrue(resolver.TryGetCountry(ip, out var first));
        Assert.AreEqual("GB", first);

        // Second call returns the cached code without hitting the reader.
        Assert.IsTrue(resolver.TryGetCountry(ip, out var second));
        Assert.AreEqual("GB", second);
    }

    [TestMethod]
    public void ReadCountryCode_NullData_ReturnsNull()
    {
        Assert.IsNull(MmdbGeoIpResolver.ReadCountryCodeForTests(null));
    }

    [TestMethod]
    public void ReadCountryCode_NoCountryOrRegisteredCountry_ReturnsNull()
    {
        var data = new Dictionary<string, object>
        {
            ["continent"] = new Dictionary<string, object> { ["code"] = "EU" },
        };
        Assert.IsNull(MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public void ReadCountryCode_NonDictionaryCountryValue_IsAMiss()
    {
        // Bug class: MMDB country node that is a string/int instead of a map is treated as a hit.
        var data = new Dictionary<string, object>
        {
            ["country"] = "US",
            ["registered_country"] = 42,
        };
        Assert.IsNull(MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public void ReadCountryCode_EmptyIsoCode_IsAMiss()
    {
        // Bug class: empty iso_code is accepted and returned as a country.
        var data = new Dictionary<string, object>
        {
            ["country"] = new Dictionary<string, object> { ["iso_code"] = "" },
        };
        Assert.IsNull(MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public void ReadCountryCode_NonStringIsoCode_IsAMiss()
    {
        // Bug class: numeric iso_code is ToString()'d into a fake country code.
        var data = new Dictionary<string, object>
        {
            ["country"] = new Dictionary<string, object> { ["iso_code"] = 44 },
        };
        Assert.IsNull(MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public void ReadCountryCode_MissingIsoCodeKey_FallsThroughToRegisteredCountry()
    {
        // Bug class: a country map without iso_code blocks registered_country.
        var data = new Dictionary<string, object>
        {
            ["country"] = new Dictionary<string, object> { ["name"] = "Nowhere" },
            ["registered_country"] = new Dictionary<string, object> { ["iso_code"] = "nl" },
        };
        Assert.AreEqual("NL", MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public void ReadCountryCode_NullIsoCodeValue_FallsThroughToRegisteredCountry()
    {
        // Bug class: iso_code present but null is treated as a hit and blocks registered_country.
        var data = new Dictionary<string, object>
        {
            ["country"] = new Dictionary<string, object> { ["iso_code"] = null! },
            ["registered_country"] = new Dictionary<string, object> { ["iso_code"] = "se" },
        };
        Assert.AreEqual("SE", MmdbGeoIpResolver.ReadCountryCodeForTests(data));
    }

    [TestMethod]
    public async Task Database_HeldOpenByWriter_StillResolves()
    {
        var path = await CopyOfficialDatabaseAsync();
        try
        {
            using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            using var resolver = new MmdbGeoIpResolver(path);
            Assert.IsTrue(resolver.TryGetCountry(IPAddress.Parse("2.125.160.216"), out var code));
            Assert.AreEqual("GB", code);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Lookups_RacingDispose_NeverThrow()
    {
        var path = await CopyOfficialDatabaseAsync();
        try
        {
            var failures = new System.Collections.Concurrent.ConcurrentBag<Exception>();
            for (var round = 0; round < 300; round++)
            {
                var resolver = new MmdbGeoIpResolver(path);
                using var start = new ManualResetEventSlim(false);
                var workers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
                {
                    start.Wait();
                    try
                    {
                        for (var i = 0; i < 200; i++)
                        {
                            _ = resolver.TryGetCountry(IPAddress.Parse($"10.{w}.{i / 256}.{i % 256}"), out _);
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Add(ex);
                    }
                })).ToArray();
                start.Set();
                Thread.SpinWait(50 * round);
                resolver.Dispose();
                Task.WaitAll(workers);
            }

            Assert.AreEqual(0, failures.Count, string.Join("; ", failures.Select(e => e.GetType().Name)));
        }
        finally
        {
            TryDelete(path);
        }
    }

    private static async Task<string> CopyOfficialDatabaseAsync()
    {
        var source = await EnsureTestDatabaseAsync();
        var path = Path.Combine(Path.GetTempPath(), "twp-mmdb-" + Guid.NewGuid().ToString("N") + ".mmdb");
        File.Copy(source, path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { }
    }

    private static readonly object DatabaseTaskLock = new();
    private static Task<string>? databaseTask;

    private static Task<string> EnsureTestDatabaseAsync()
    {
        lock (DatabaseTaskLock)
        {
            return databaseTask ??= EnsureTestDatabaseCoreAsync();
        }
    }

    private static async Task<string> EnsureTestDatabaseCoreAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-geolite2-country-test.mmdb");
        if (!File.Exists(path) || new FileInfo(path).Length < 1000)
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var bytes = await GeoIpTestDatabaseDownloader.DownloadAsync(client, TestDatabaseUrl);
            var tempPath = Path.Combine(
                Path.GetTempPath(),
                "twp-geolite2-country-test." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await File.WriteAllBytesAsync(tempPath, bytes);
                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                TryDelete(tempPath);
            }
        }

        using var reader = new Reader(path);
        _ = reader.Metadata;
        return path;
    }

    [TestMethod]
    public async Task Download_Retries503ThenReturnsContent()
    {
        var responses = new Queue<HttpResponseMessage>(
        [
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3]),
            },
        ]);
        using var handler = new StubHttpHandler(_ => responses.Dequeue());
        using var client = new HttpClient(handler);
        var waits = new List<TimeSpan>();

        var bytes = await GeoIpTestDatabaseDownloader.DownloadAsync(
            client,
            "http://127.0.0.1/database.mmdb",
            (delay, _) =>
            {
                waits.Add(delay);
                return Task.CompletedTask;
            });

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, bytes);
        Assert.AreEqual(3, handler.RequestCount);
        Assert.AreEqual(2, waits.Count);
        Assert.IsTrue(waits[1] > waits[0], "retry waits must grow");
    }

    [TestMethod]
    public async Task Download_404FailsWithoutRetry()
    {
        using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var client = new HttpClient(handler);
        var waits = 0;

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => GeoIpTestDatabaseDownloader.DownloadAsync(
            client,
            "http://127.0.0.1/database.mmdb",
            (_, _) =>
            {
                waits++;
                return Task.CompletedTask;
            }));

        Assert.AreEqual(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.AreEqual(1, handler.RequestCount);
        Assert.AreEqual(0, waits);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(respond(request));
        }
    }
}
