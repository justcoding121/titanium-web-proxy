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

    [TestMethod]
    public void ReceiveSlots_StayAtOrBelowTheSmallObjectLimit()
    {
        Assert.AreEqual(65536, LinuxUdp.ReceiveBatch.SliceBytes);
        Assert.IsTrue(LinuxUdp.ReceiveBatch.SliceBytes < 85000);
        Assert.AreEqual(65527UL, new QuicTransportParameters().MaxUdpPayloadSize);
        Assert.IsTrue(LinuxUdp.ReceiveBatch.SliceBytes >= 65527);
        Assert.AreEqual(256 * 1024, QuicFlow.ApplicationFlightCap);
        Assert.IsTrue(QuicFlow.ApplicationFlightCap <= 512 * 1024);
        Assert.IsTrue(QuicConnectionCore.FlightCapacity < 85000);
    }

    [TestMethod]
    public void DarwinFlightCap_KeepsThirtyTwoConnectionsInsideASharedReceiveBuffer()
    {
        Assert.AreEqual(16 * 1024, QuicFlow.FlightCap(darwinSharedReceiveBuffer: true));
        Assert.AreEqual(QuicFlow.ApplicationFlightCap, QuicFlow.FlightCap(darwinSharedReceiveBuffer: false));
        Assert.IsTrue(QuicFlow.DarwinFlightCap * 32 < 786 * 1024);
        Assert.AreEqual(QuicFlow.FlightCap(OperatingSystem.IsMacOS()), QuicFlow.OneRttFlightCap);
    }
}
