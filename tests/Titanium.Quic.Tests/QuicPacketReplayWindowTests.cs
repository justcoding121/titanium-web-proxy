using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicPacketReplayWindowTests
{
    [TestMethod]
    public void AFirstNumberIsAcceptedAndRepeatsAreNot()
    {
        var window = new QuicPacketReplayWindow();
        Assert.IsTrue(window.TryAccept(7));
        Assert.AreEqual(7UL, window.Largest);
        Assert.IsFalse(window.TryAccept(7));
        Assert.AreEqual(7UL, window.Largest);
    }

    [TestMethod]
    public void AnOutOfOrderNumberIsNewUntilItRepeats()
    {
        var window = new QuicPacketReplayWindow();
        Assert.IsTrue(window.TryAccept(5));
        Assert.IsTrue(window.TryAccept(3));
        Assert.IsTrue(window.TryAccept(4));
        Assert.IsFalse(window.TryAccept(3));
        Assert.IsFalse(window.TryAccept(4));
        Assert.AreEqual(5UL, window.Largest);
    }

    [TestMethod]
    public void ANumberOlderThanTheWindowIsRejected()
    {
        var window = new QuicPacketReplayWindow();
        Assert.IsTrue(window.TryAccept(QuicPacketReplayWindow.Span + 10));
        Assert.IsFalse(window.TryAccept(1));
        Assert.IsTrue(window.TryAccept(QuicPacketReplayWindow.Span + 9));
    }

    [TestMethod]
    public void AJumpForwardBeyondTheWindowForgetsTheOlderNumbers()
    {
        var window = new QuicPacketReplayWindow();
        Assert.IsTrue(window.TryAccept(0));
        Assert.IsTrue(window.TryAccept(1000));
        Assert.IsFalse(window.TryAccept(0));
        Assert.IsTrue(window.TryAccept(999));
        Assert.IsFalse(window.TryAccept(999));
    }

    [TestMethod]
    public void ResetClearsTheWindow()
    {
        var window = new QuicPacketReplayWindow();
        Assert.IsTrue(window.TryAccept(4));
        window.Reset();
        Assert.IsNull(window.Largest);
        Assert.IsTrue(window.TryAccept(0));
    }
}
