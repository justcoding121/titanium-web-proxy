using System;
using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public sealed class PooledBodyTests
{
    [TestMethod]
    public void AMatchingPoolBucketStaysRentedUntilReturned()
    {
        var rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        Assert.AreEqual(64 * 1024, rented.Length);
        rented.AsSpan(0, 4).Fill(7);
        var response = new Response { HttpVersion = HttpHeader.Version20, StatusCode = 200 };
        response.AdoptPooledBody(rented, rented.Length);

        Assert.IsTrue(response.ReleaseBodyToArrayPool);
        Assert.AreEqual(64 * 1024, response.ContentLength);
        Assert.AreSame(rented, response.Body);
        Assert.AreEqual(7, response.Body[0]);

        response.ReturnPooledBody();
        Assert.IsFalse(response.ReleaseBodyToArrayPool);
        Assert.IsFalse(response.BodyAvailable);
    }

    [TestMethod]
    public void ALongerPoolBucketIsCopiedToTheExactPrefix()
    {
        var rented = ArrayPool<byte>.Shared.Rent(17);
        Assert.IsTrue(rented.Length > 17);
        rented.AsSpan().Fill(0xFF);
        rented[0] = (byte)'o';
        rented[1] = (byte)'k';
        var response = new Response { HttpVersion = HttpHeader.Version11, StatusCode = 200 };
        response.AdoptPooledBody(rented, 2);

        Assert.IsFalse(response.ReleaseBodyToArrayPool);
        Assert.AreEqual(2, response.Body.Length);
        Assert.AreEqual(2, response.ContentLength);
        Assert.AreEqual((byte)'o', response.Body[0]);
        Assert.AreEqual((byte)'k', response.Body[1]);
        response.ReturnPooledBody();
        Assert.AreEqual(2, response.Body.Length);
    }

    [TestMethod]
    public void ACountPastTheBufferIsClamped()
    {
        var rented = ArrayPool<byte>.Shared.Rent(8);
        var response = new Response { HttpVersion = HttpHeader.Version11, StatusCode = 200 };
        response.AdoptPooledBody(rented, rented.Length + 5);
        Assert.AreEqual(rented.Length, response.ContentLength);
        Assert.AreEqual(rented.Length, response.Body.Length);
        if (response.ReleaseBodyToArrayPool)
        {
            response.ReturnPooledBody();
        }
    }
}
