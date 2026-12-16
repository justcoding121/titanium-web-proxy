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
        // The flight cap is a byte bound on bytes in flight, not a buffer: every buffer on the send path stays small
        // (a 2 KiB slab slot, a 64 KiB flight, 65536-byte receive slots), so the cap itself may be wide.
        Assert.AreEqual(4 * 1024 * 1024, QuicFlow.ApplicationFlightCap);
        Assert.IsTrue(QuicConnectionCore.FlightCapacity < 85000);
        Assert.IsTrue(QuicBufferCache.SmallBytes < 85000);
        Assert.IsTrue(QuicBufferCache.LargeBytes < 85000);
    }

    [TestMethod]
    public void OneRttFlightCap_IsTheApplicationCapOnEveryPlatform()
    {
        Assert.AreEqual(4 * 1024 * 1024, QuicFlow.ApplicationFlightCap);
        Assert.AreEqual(QuicFlow.ApplicationFlightCap, QuicFlow.OneRttFlightCap);
        Assert.IsTrue(QuicFlow.OneRttFlightCap > 16 * 1024);
        // A wide cap still fits a signed int, which is the width Allows and StagingRoom compute in.
        Assert.IsTrue(QuicFlow.OneRttFlightCap <= int.MaxValue / 2);
    }
}
