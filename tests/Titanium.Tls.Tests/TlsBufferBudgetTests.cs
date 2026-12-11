using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class TlsBufferBudgetTests
{
    [TestMethod]
    public void BatchCapacity_FitsThe64KiBSmallObjectBucket()
    {
        Assert.AreEqual(3, TlsStream.RecordsPerTransportWrite);
        Assert.AreEqual(3 * TlsRecordProtector.Tls12MaxRecordLength, TlsStream.BatchCapacity);
        Assert.IsTrue(TlsStream.BatchCapacity <= 65536);
        Assert.AreEqual(16645, InboundBufferPool.BufferLength);
        Assert.AreEqual(
            TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext,
            InboundBufferPool.BufferLength);
        Assert.AreEqual(256, InboundBufferPool.MaxPooled);
    }

    [TestMethod]
    public void EncryptBuffer_RoundTripsThroughTheThreadLocalSlot()
    {
        var rented = InboundBufferPool.Rent();
        Assert.AreEqual(InboundBufferPool.BufferLength, rented.Length);
        rented[0] = 42;
        InboundBufferPool.Return(rented);
        var again = InboundBufferPool.Rent();
        Assert.AreSame(rented, again);
        Assert.AreEqual(42, again[0]);
        InboundBufferPool.Return(again);
    }
}
