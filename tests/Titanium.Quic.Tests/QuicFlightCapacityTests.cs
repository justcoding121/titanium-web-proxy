using System;
using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicFlightCapacityTests
{
    [TestMethod]
    public void FlightBuffer_StaysOnTheSmallObjectHeap()
    {
        int flightCapacity = QuicConnectionCore.FlightCapacity;
        Assert.AreEqual(64 * 1024, flightCapacity);
        Assert.IsTrue(flightCapacity <= 65536);
        Assert.IsTrue(flightCapacity < 85000);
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

    [TestMethod]
    public void ReceiveSlots_StayAtOrBelowTheSmallObjectLimit()
    {
        int sliceBytes = LinuxUdp.ReceiveBatch.SliceBytes;
        Assert.AreEqual(65536, sliceBytes);
        Assert.IsTrue(sliceBytes < 85000);
        Assert.AreEqual(65527UL, new QuicTransportParameters().MaxUdpPayloadSize);
        Assert.IsTrue(sliceBytes >= 65527);
        int flightCap = QuicFlow.ApplicationFlightCap;
        Assert.AreEqual(256 * 1024, flightCap);
        Assert.IsTrue(flightCap <= 512 * 1024);
        int coreCapacity = QuicConnectionCore.FlightCapacity;
        Assert.IsTrue(coreCapacity < 85000);
    }

    [TestMethod]
    public void OneRttFlightCap_IsTheApplicationCapOnEveryPlatform()
    {
        int flightCap = QuicFlow.ApplicationFlightCap;
        Assert.AreEqual(256 * 1024, flightCap);
        Assert.AreEqual(flightCap, QuicFlow.OneRttFlightCap);
        Assert.IsTrue(QuicFlow.OneRttFlightCap > 16 * 1024);
    }
}
