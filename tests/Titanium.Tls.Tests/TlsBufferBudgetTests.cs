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
        Assert.AreEqual(4, TlsStream.RecordsPerTransportWrite);
        Assert.AreEqual(22, TlsStream.Tls13RecordOverhead);
        Assert.AreEqual(29, TlsStream.Tls12RecordOverhead);
        Assert.AreEqual(16362, TlsStream.Tls13BatchedPlaintext);
        Assert.AreEqual(16355, TlsStream.Tls12BatchedPlaintext);
        Assert.AreEqual(65448, TlsStream.Tls13BatchPlaintext);
        Assert.AreEqual(65536, TlsStream.BatchCapacity);
        Assert.AreEqual(65536, TlsStream.RecordsPerTransportWrite * (TlsStream.Tls13BatchedPlaintext + TlsStream.Tls13RecordOverhead));
        Assert.AreEqual(65536, TlsStream.RecordsPerTransportWrite * (TlsStream.Tls12BatchedPlaintext + TlsStream.Tls12RecordOverhead));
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
    public void BatchedRecordOverheadMatchesTheProtector()
    {
        var key = new byte[16];
        var iv = new byte[12];
        for (var i = 0; i < key.Length; i++)
            key[i] = (byte)(i + 3);
        using var tls13 = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        var plain = new byte[TlsStream.Tls13BatchedPlaintext];
        plain[0] = 1;
        plain[^1] = 2;
        var record = new byte[plain.Length + 64];
        var written = tls13.Protect(23, plain, record);
        Assert.AreEqual(plain.Length + TlsStream.Tls13RecordOverhead, written);
        Assert.AreEqual(TlsStream.BatchCapacity / TlsStream.RecordsPerTransportWrite, written);

        var iv12 = new byte[4];
        using var tls12 = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, iv12);
        var plain12 = new byte[TlsStream.Tls12BatchedPlaintext];
        var written12 = tls12.Protect(23, plain12, record);
        Assert.AreEqual(plain12.Length + TlsStream.Tls12RecordOverhead, written12);
        Assert.AreEqual(TlsStream.BatchCapacity / TlsStream.RecordsPerTransportWrite, written12);
        Assert.IsTrue(TlsStream.RecordsPerTransportWrite * written <= 65536);
        Assert.IsTrue(TlsStream.RecordsPerTransportWrite * written12 <= 65536);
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

[TestClass]
public sealed class SignerSlotPoolTests
{
    private sealed class Token : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    [TestMethod]
    public void Normalize_IsAtLeastOne()
    {
        Assert.AreEqual(1, SlotPool<Token>.Normalize(0));
        Assert.AreEqual(1, SlotPool<Token>.Normalize(-3));
        Assert.AreEqual(4, SlotPool<Token>.Normalize(4));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Pooled, CertificateKeys.ChooseEcdsaLease(windows: true, macOs: false));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.PerThread, CertificateKeys.ChooseEcdsaLease(windows: false, macOs: true));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Shared, CertificateKeys.ChooseEcdsaLease(windows: false, macOs: false));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Pooled, CertificateKeys.ChooseEcdsaLease(windows: true, macOs: true));
    }

    [TestMethod]
    public void TryBorrow_ReusesASlotAndRefusesAThirdWhileBothAreHeld()
    {
        var created = 0;
        var pool = new SlotPool<Token>(() =>
        {
            created++;
            return new Token();
        }, 2);

        Assert.IsTrue(pool.TryBorrow(out Token? first));
        Assert.IsTrue(pool.TryBorrow(out Token? second));
        Assert.IsFalse(pool.TryBorrow(out Token? blocked));
        Assert.IsNull(blocked);
        Assert.AreEqual(2, created);

        pool.Return(first!);
        Assert.IsTrue(pool.TryBorrow(out Token? again));
        Assert.AreSame(first, again);
        Assert.AreEqual(2, created);
        pool.Return(second!);
        pool.Return(again!);
    }
}
