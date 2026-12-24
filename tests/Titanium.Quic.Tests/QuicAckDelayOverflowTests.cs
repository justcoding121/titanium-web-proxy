using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicAckDelayOverflowTests
{
    [TestMethod]
    public void AHugeAckDelayDoesNotOverflowTimeSpan()
    {
        TimeSpan delay = QuicConnectionCore.DecodeAckDelay((1UL << 62) - 1);
        Assert.IsTrue(delay > TimeSpan.Zero);
        Assert.AreEqual(TimeSpan.FromTicks(long.MaxValue / 80 * 80), delay);
    }

    [TestMethod]
    public void ADefaultAckDelayStillUsesEightyTicksPerUnit()
    {
        Assert.AreEqual(TimeSpan.FromTicks(80), QuicConnectionCore.DecodeAckDelay(1));
        Assert.AreEqual(TimeSpan.Zero, QuicConnectionCore.DecodeAckDelay(0));
    }
}
