using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Setup;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Reverse-proxy HTTP/1.1 origin reuse through the per-thread pool fast path.
/// </summary>
[TestClass]
[DoNotParallelize]
public class TcpConnectionFactoryThreadLocalOriginTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task SequentialReverseProxyRequests_ReuseOneOriginConnection()
    {
        using var testSuite = new TestSuite();
        var server = testSuite.GetServer();
        var hits = 0;
        var connectionIds = new ConcurrentQueue<string>();
        server.HandleRequest(ctx =>
        {
            Interlocked.Increment(ref hits);
            connectionIds.Enqueue(ctx.Connection.Id);
            return ctx.Response.WriteAsync("tl-origin");
        });

        var proxy = testSuite.GetReverseProxy();
        proxy.EnableConnectionPool = true;
        proxy.BeforeRequest += (_, e) =>
        {
            e.HttpClient.Request.Url = server.ListeningHttpUrl;
            return Task.CompletedTask;
        };

        using var client = testSuite.GetReverseProxyClient();
        var proxyUrl = $"http://localhost:{proxy.ProxyEndPoints[0].Port}/";
        using var first = await client.GetAsync(proxyUrl);
        using var second = await client.GetAsync(proxyUrl);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual("tl-origin", await first.Content.ReadAsStringAsync());
        Assert.AreEqual("tl-origin", await second.Content.ReadAsStringAsync());
        Assert.AreEqual(2, hits);

        var ids = connectionIds.ToArray();
        Assert.AreEqual(2, ids.Length);
        Assert.IsFalse(string.IsNullOrEmpty(ids[0]));
        Assert.AreEqual(ids[0], ids[1], "Both sequential requests must reuse the same origin TCP connection.");

        proxy.Stop();
        Assert.AreEqual(0, proxy.TcpConnectionFactory.ThreadLocalParkedCountForTests);
    }
}
