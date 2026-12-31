using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;

namespace Titanium.Quic.Tests;

[TestClass]
[DoNotParallelize]
public sealed class PlainReceiveBatchPoolTests
{
    [TestMethod]
    public void SixteenBatchesReturnedToThePoolAreRentedAgainWithoutFreshAllocation()
    {
        const int Count = 16;

        var first = new UdpSocketTransport.PlainReceiveBatch[Count];
        for (int i = 0; i < Count; i++)
        {
            first[i] = UdpSocketTransport.PlainReceiveBatch.Rent();
        }

        for (int i = 0; i < Count; i++)
        {
            UdpSocketTransport.PlainReceiveBatch.Return(first[i]);
        }

        var returned = new HashSet<UdpSocketTransport.PlainReceiveBatch>(first);
        for (int i = 0; i < Count; i++)
        {
            UdpSocketTransport.PlainReceiveBatch again = UdpSocketTransport.PlainReceiveBatch.Rent();
            Assert.IsTrue(returned.Remove(again),
                "a batch returned to the pool must be handed out again before any fresh batch is allocated");
        }

        Assert.AreEqual(0, returned.Count, "every returned batch must have been reused");
    }
}
