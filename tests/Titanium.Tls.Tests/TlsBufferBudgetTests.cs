using System;
using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class TlsBufferBudgetTests
{
    [TestMethod]
    public void BatchCapacity_StaysInTheSixtyFourKibibytePoolBucket()
    {
        Assert.AreEqual(3, TlsStream.RecordsPerTransportWrite);
        Assert.AreEqual(3 * TlsRecordProtector.Tls12MaxRecordLength, TlsStream.BatchCapacity);
        Assert.AreEqual(49239, TlsStream.BatchCapacity);
        Assert.IsTrue(TlsStream.BatchCapacity <= 65536);
        var rented = ArrayPool<byte>.Shared.Rent(TlsStream.BatchCapacity);
        try
        {
            Assert.IsTrue(rented.Length <= 65536);
            Assert.AreEqual(65536, rented.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
        Assert.AreEqual(16645, InboundBufferPool.BufferLength);
        Assert.AreEqual(
            TlsRecordProtector.HeaderLength + TlsRecordProtector.MaxCiphertext,
            InboundBufferPool.BufferLength);
        Assert.AreEqual(64, InboundBufferPool.MaxPooled);
    }

    [TestMethod]
    public void Protect_RoundTripsAFullRecordFromTheCallerSpan()
    {
        var key = new byte[16];
        var iv = new byte[12];
        for (var i = 0; i < key.Length; i++)
            key[i] = (byte)(i + 1);
        for (var i = 0; i < iv.Length; i++)
            iv[i] = (byte)(i + 9);
        var plain = new byte[16384];
        for (var i = 0; i < plain.Length; i++)
            plain[i] = (byte)i;
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var record = new byte[plain.Length + 64];
        var written = write.Protect(23, plain, record);
        var result = read.TryUnprotect(record.AsSpan(0, written));
        Assert.IsTrue(result.Success);
        Assert.IsTrue(record.AsSpan(result.ContentOffset, result.ContentLength).SequenceEqual(plain));
    }

    [TestMethod]
    public void EncryptBuffer_RoundTripsThroughTheThreadLocalSlot()
    {
        var rented = InboundBufferPool.Rent();
        Assert.AreEqual(InboundBufferPool.BufferLength, rented.Length);
        rented[0] = 42;
        InboundBufferPool.Return(rented);
        var again = InboundBufferPool.Rent();
        Assert.AreSame(rented, again);
        Assert.AreEqual(42, again[0]);
        InboundBufferPool.Return(again);
    }
}
