using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicNumberRangesTests
{
    [TestMethod]
    public void AnEmptySetContainsNothing()
    {
        var ranges = new QuicNumberRanges();
        Assert.IsFalse(ranges.ContainsAll(0, 0));
        Assert.IsFalse(ranges.ContainsAll(0, 10));
    }

    [TestMethod]
    public void NumbersSentInOrderStayInOneRange()
    {
        var ranges = new QuicNumberRanges();
        for (ulong number = 0; number < 100_000; number++)
        {
            ranges.Add(number);
        }

        Assert.AreEqual(1, ranges.RangeCount);
        Assert.IsTrue(ranges.ContainsAll(0, 99_999));
        Assert.IsTrue(ranges.ContainsAll(40_000, 40_000));
        Assert.IsFalse(ranges.ContainsAll(0, 100_000));
        Assert.IsFalse(ranges.ContainsAll(100_000, 100_000));
    }

    [TestMethod]
    public void AHoleSplitsTheRangeUntilItIsFilled()
    {
        var ranges = new QuicNumberRanges();
        ranges.Add(0);
        ranges.Add(1);
        ranges.Add(3);
        ranges.Add(4);
        Assert.AreEqual(2, ranges.RangeCount);
        Assert.IsTrue(ranges.ContainsAll(0, 1));
        Assert.IsTrue(ranges.ContainsAll(3, 4));
        Assert.IsFalse(ranges.ContainsAll(0, 4));
        Assert.IsFalse(ranges.ContainsAll(2, 2));
        ranges.Add(2);
        Assert.AreEqual(1, ranges.RangeCount);
        Assert.IsTrue(ranges.ContainsAll(0, 4));
    }

    [TestMethod]
    public void AddingTheSameNumberTwiceChangesNothing()
    {
        var ranges = new QuicNumberRanges();
        ranges.Add(5);
        ranges.Add(5);
        ranges.Add(6);
        ranges.Add(6);
        ranges.Add(5);
        Assert.AreEqual(1, ranges.RangeCount);
        Assert.IsTrue(ranges.ContainsAll(5, 6));
        Assert.IsFalse(ranges.ContainsAll(4, 6));
    }

    [TestMethod]
    public void TheEdgesOfTheNumberSpaceAreHandled()
    {
        var ranges = new QuicNumberRanges();
        ranges.Add(ulong.MaxValue);
        ranges.Add(ulong.MaxValue - 1);
        ranges.Add(0);
        Assert.AreEqual(2, ranges.RangeCount);
        Assert.IsTrue(ranges.ContainsAll(ulong.MaxValue - 1, ulong.MaxValue));
        Assert.IsTrue(ranges.ContainsAll(0, 0));
        Assert.IsFalse(ranges.ContainsAll(0, 1));
    }

    [TestMethod]
    public void RandomOrderMatchesAHashSet()
    {
        var random = new Random(20261129);
        for (int round = 0; round < 200; round++)
        {
            var ranges = new QuicNumberRanges();
            var reference = new HashSet<ulong>();
            for (int i = 0; i < 300; i++)
            {
                ulong number = (ulong)random.Next(0, 400);
                ranges.Add(number);
                reference.Add(number);
            }

            for (int probe = 0; probe < 400; probe++)
            {
                ulong low = (ulong)random.Next(0, 400);
                ulong high = low + (ulong)random.Next(0, 12);
                bool expected = true;
                for (ulong number = low; number <= high; number++)
                {
                    expected &= reference.Contains(number);
                }

                Assert.AreEqual(expected, ranges.ContainsAll(low, high), $"round {round} range {low}..{high}");
            }
        }
    }
}
