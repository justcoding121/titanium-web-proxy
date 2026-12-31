using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class SystemEntropyTests
{
    [TestMethod]
    public void FillProducesDistinctNonZeroSmallBuffers()
    {
        var entropy = new SystemEntropy();
        var first = new byte[32];
        var second = new byte[32];

        entropy.Fill(first);
        entropy.Fill(second);

        Assert.IsFalse(first.All(b => b == 0));
        Assert.IsFalse(second.All(b => b == 0));
        Assert.IsFalse(first.AsSpan().SequenceEqual(second));
    }

    [TestMethod]
    public void FillEmptyBufferReturnsWithoutCorruptingCachedEntropy()
    {
        var entropy = new SystemEntropy();
        var first = new byte[32];
        var second = new byte[32];

        entropy.Fill(Array.Empty<byte>());
        entropy.Fill(first);
        entropy.Fill(second);

        Assert.IsFalse(first.All(b => b == 0));
        Assert.IsFalse(second.All(b => b == 0));
        Assert.IsFalse(first.AsSpan().SequenceEqual(second),
            "an empty fill must return without consuming or resetting the cached batch");
    }

    [TestMethod]
    public void FillLargeBufferBypassesCacheAndIsNonZero()
    {
        var entropy = new SystemEntropy();
        var buffer = new byte[512];

        entropy.Fill(buffer);

        Assert.IsFalse(buffer.All(b => b == 0));
    }

    [TestMethod]
    public void FillManySmallBuffersRefillsCacheAndStaysNonZero()
    {
        var entropy = new SystemEntropy();
        var buffers = new byte[300][];
        for (int i = 0; i < buffers.Length; i++)
        {
            var buffer = new byte[32];
            entropy.Fill(buffer);
            Assert.IsFalse(buffer.All(b => b == 0), $"Buffer {i} was all zeros");
            buffers[i] = buffer;
        }

        Assert.IsTrue(buffers.Any(b => !b.AsSpan().SequenceEqual(buffers[0])));
    }
}
