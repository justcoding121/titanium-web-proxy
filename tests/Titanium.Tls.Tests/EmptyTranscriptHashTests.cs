using System;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// The transcript hash of the empty message, which RFC 8446 section 7.1 feeds to every "derived" step, is
/// stored for both suites instead of being hashed again on each key-schedule transition.
/// </summary>
[TestClass]
public sealed class EmptyTranscriptHashTests
{
    [TestMethod]
    public void TheStoredSha256EmptyHashMatchesTheHashOfNothing()
    {
        Span<byte> expected = stackalloc byte[32];
        SHA256.HashData(ReadOnlySpan<byte>.Empty, expected);
        ReadOnlySpan<byte> stored = TlsHkdf.EmptyHash(HashAlgorithmName.SHA256);
        Assert.AreEqual(32, stored.Length);
        Assert.IsTrue(stored.SequenceEqual(expected));
    }

    [TestMethod]
    public void TheStoredSha384EmptyHashMatchesTheHashOfNothing()
    {
        Span<byte> expected = stackalloc byte[48];
        SHA384.HashData(ReadOnlySpan<byte>.Empty, expected);
        ReadOnlySpan<byte> stored = TlsHkdf.EmptyHash(HashAlgorithmName.SHA384);
        Assert.AreEqual(48, stored.Length);
        Assert.IsTrue(stored.SequenceEqual(expected));
    }

    [TestMethod]
    public void AnUnsupportedSuiteHasNoStoredHash()
    {
        Assert.ThrowsExactly<ArgumentException>(() => _ = TlsHkdf.EmptyHash(HashAlgorithmName.SHA512).Length);
        Assert.ThrowsExactly<ArgumentException>(() => _ = TlsHkdf.EmptyHash(HashAlgorithmName.MD5).Length);
    }

    [TestMethod]
    public void TheReturnedSpanIsTheSameStaticBufferEachTime()
    {
        Assert.IsTrue(TlsHkdf.EmptyHash(HashAlgorithmName.SHA256).SequenceEqual(TlsHkdf.EmptyHash(HashAlgorithmName.SHA256)));
        Assert.IsTrue(TlsHkdf.EmptyHash(HashAlgorithmName.SHA384).SequenceEqual(TlsHkdf.EmptyHash(HashAlgorithmName.SHA384)));
        Assert.IsFalse(TlsHkdf.EmptyHash(HashAlgorithmName.SHA256).SequenceEqual(TlsHkdf.EmptyHash(HashAlgorithmName.SHA384)));
    }
}
