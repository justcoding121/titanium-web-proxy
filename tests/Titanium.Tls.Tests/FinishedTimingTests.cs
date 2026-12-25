using System;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
[DoNotParallelize]
public sealed class FinishedTimingTests
{
    [TestMethod]
    [TestCategory("TimingSideChannel")]
    public void EqualAndUnequalFinishedPrefixesTakeTheSameShape()
    {
        byte[] left = new byte[32];
        byte[] right = new byte[32];
        left.AsSpan().Fill(0xA5);
        left.AsSpan().CopyTo(right);
        byte[] early = (byte[])right.Clone();
        early[0] ^= 0xFF;
        const int iterations = 4000;
        const int rounds = 25;
        long equal = long.MaxValue;
        long unequal = long.MaxValue;

        // One sample is a few milliseconds, so a single pause of the machine can be longer than the work itself.
        // A pause only ever adds time: the fastest of several alternating rounds is the cost of the comparison.
        for (int round = 0; round < rounds; round++)
        {
            equal = Math.Min(equal, Time(left, right, iterations));
            unequal = Math.Min(unequal, Time(left, early, iterations));
        }

        long slower = Math.Max(equal, unequal);
        long faster = Math.Max(1, Math.Min(equal, unequal));
        Assert.IsTrue(slower < faster * 5, equal + " vs " + unequal);
    }

    private static long Time(byte[] left, byte[] right, int iterations)
    {
        bool match = CryptographicOperations.FixedTimeEquals(left, right);
        var watch = Stopwatch.StartNew();
        int ones = 0;
        for (int i = 0; i < iterations; i++)
        {
            if (CryptographicOperations.FixedTimeEquals(left, right) == match)
            {
                ones++;
            }
        }

        watch.Stop();
        Assert.AreEqual(iterations, ones);
        return watch.ElapsedTicks;
    }
}
