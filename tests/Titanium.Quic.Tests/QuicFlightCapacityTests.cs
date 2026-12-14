using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicFlightCapacityTests
{
    [TestMethod]
    public void FlightBuffer_StaysOnTheSmallObjectHeap()
    {
        Assert.AreEqual(64 * 1024, QuicConnectionCore.FlightCapacity);
        Assert.IsTrue(QuicConnectionCore.FlightCapacity <= 65536);
        Assert.IsTrue(QuicConnectionCore.FlightCapacity < 85000);
        var rented = ArrayPool<byte>.Shared.Rent(QuicConnectionCore.FlightCapacity);
        try
        {
            Assert.AreEqual(65536, rented.Length);
            Assert.IsTrue(rented.Length < 85000);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
