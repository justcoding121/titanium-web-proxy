using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Net.Http.Tests;

[TestClass]
public sealed class Http2PoolTests
{
    [TestMethod]
    public async Task RentAfterDisposeThrowsObjectDisposedException()
    {
        using TitaniumHttpHandler handler = new();
        Http2Pool pool = new();
        pool.Dispose();
        using CancellationTokenSource cancel = new(TimeSpan.FromSeconds(10));

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            () => pool.RentAsync(handler, new Uri("https://example.test/"), 443, cancel.Token));
    }

    [TestMethod]
    public void RetireIgnoresNullAndUnknownAuthorityAndDisposeIsIdempotent()
    {
        Http2Pool pool = new();
        pool.Retire(null);
        pool.Retire(new Uri("https://unknown.test/"));
        pool.Dispose();
        pool.Dispose();
    }
}
