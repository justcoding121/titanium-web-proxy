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
    public void PacketsInsideTheWideWindowAreNewAndAFullSpanIsNot()
    {
        var window = new QuicPacketReplayWindow();
        const ulong largest = 5000;
        Assert.IsTrue(window.TryAccept(largest));
        Assert.IsTrue(window.TryAccept(largest - 64));
        Assert.IsTrue(window.TryAccept(largest - 1023));
        Assert.IsFalse(window.TryAccept(largest - 64));
        Assert.IsFalse(window.TryAccept(largest - 1023));
        Assert.IsTrue(window.IsDuplicate(largest - 64));
        Assert.IsFalse(window.IsDuplicate(largest - 100));
        Assert.IsTrue(window.TryAccept(largest - 100));
        Assert.IsFalse(window.TryAccept(largest - 100));
        Assert.IsFalse(window.TryAccept(largest - QuicPacketReplayWindow.Span));
        Assert.IsTrue(window.IsDuplicate(largest - QuicPacketReplayWindow.Span));
    }

    [TestMethod]
    public void AMultipleOf64PacketsShiftsWholeWords()
    {
        var window = new QuicPacketReplayWindow();
        Assert.IsTrue(window.TryAccept(0));
        Assert.IsTrue(window.TryAccept(1));
        Assert.IsTrue(window.TryAccept(64));
        Assert.IsFalse(window.TryAccept(0));
        Assert.IsTrue(window.IsDuplicate(1));
        Assert.IsTrue(window.TryAccept(128));
        Assert.IsTrue(window.IsDuplicate(64));
        Assert.IsTrue(window.IsDuplicate(0));
        Assert.IsTrue(window.TryAccept(192));
        Assert.AreEqual(192UL, window.Largest);
        Assert.IsTrue(window.TryAccept(192 - 63));
        Assert.IsFalse(window.TryAccept(192 - 63));
    }

    [TestMethod]
    public void AJumpOfAFullWindowForgetsTheOlderNumbers()
    {
        var window = new QuicPacketReplayWindow();
        Assert.IsTrue(window.TryAccept(5));
        Assert.IsTrue(window.TryAccept(5 + (ulong)QuicPacketReplayWindow.Span));
        Assert.IsFalse(window.TryAccept(5));
        Assert.IsFalse(window.IsDuplicate(5 + (ulong)QuicPacketReplayWindow.Span - 1));
        Assert.IsTrue(window.TryAccept(5 + (ulong)QuicPacketReplayWindow.Span - 1));
        Assert.IsFalse(window.TryAccept(5 + (ulong)QuicPacketReplayWindow.Span - 1));
        Assert.AreEqual(5UL + (ulong)QuicPacketReplayWindow.Span, window.Largest);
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
