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
    public void BatchCapsStayInsideTheSharedFlightAndSmallObjectLimit()
    {
        Assert.AreEqual(54, QuicConnectionCore.MaxSealsPerStage);
        Assert.AreEqual(64, QuicConnectionSession.MaxPacketsPerDrain);
        Assert.IsTrue(QuicConnectionCore.MaxSealsPerStage <= 64, "within the Linux send batch and drain slice count");
        Assert.IsTrue(QuicConnectionSession.MaxPacketsPerDrain <= 64, "within the Linux send batch and drain slice count");
        Assert.IsTrue(
            QuicConnectionCore.MaxSealsPerStage * QuicPathMtu.Base <= QuicConnectionCore.FlightCapacity,
            "54 full 1200-byte packets fit the 64 KiB flight buffer");
        Assert.IsTrue(
            QuicConnectionCore.MaxSealsPerStage * QuicPathMtu.Base <= 65507,
            "54 full 1200-byte packets fit one segmented send");
        var slices = ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(64);
        try
        {
            Assert.IsTrue(
                slices.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<ReadOnlyMemory<byte>>() <= 65536,
                "the rented slice array stays on the small-object heap");
        }
        finally
        {
            ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(slices);
        }
    }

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
    public void OneRttFlightCap_IsTheApplicationCapOnEveryPlatform()
    {
        Assert.AreEqual(256 * 1024, QuicFlow.ApplicationFlightCap);
        Assert.AreEqual(QuicFlow.ApplicationFlightCap, QuicFlow.OneRttFlightCap);
        Assert.IsTrue(QuicFlow.OneRttFlightCap > 16 * 1024);
    }
}
