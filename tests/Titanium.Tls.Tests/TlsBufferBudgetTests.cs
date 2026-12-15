using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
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
public sealed class PooledFlightWriterTests
{
    [TestMethod]
    public void TheWritersCapIsOnePooledBucket()
    {
        // A flight that fits one 64 KiB pool bucket never reaches the large object heap, whatever the
        // certificate chain size.
        Assert.AreEqual(65536, PooledBufferWriter.MaxLength);
        Assert.AreEqual(TlsStream.BatchCapacity, PooledBufferWriter.MaxLength);
    }

    [TestMethod]
    public void ASmallWriteRentsNoSlabUntilTheFirstBytesArrive()
    {
        var writer = new PooledBufferWriter();
        try
        {
            Assert.AreEqual(0, writer.WrittenCount);
            Assert.IsTrue(writer.WrittenSpan.IsEmpty);
            writer.Write([1, 2, 3]);
            Assert.AreEqual(3, writer.WrittenCount);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, writer.WrittenSpan.ToArray());
            writer.Clear();
            Assert.AreEqual(0, writer.WrittenCount);
        }
        finally
        {
            writer.Release();
        }
    }

    [TestMethod]
    public void GrowthKeepsTheWrittenBytesAndTheMutableSpanPatchesInPlace()
    {
        var writer = new PooledBufferWriter();
        try
        {
            byte[] head = new byte[1500];
            head[0] = 0xAB;
            writer.Write(head);
            writer.Write([7, 8, 9]);
            Assert.AreEqual(1503, writer.WrittenCount);
            Assert.AreEqual(0xAB, writer.WrittenSpan[0]);

            writer.MutableWrittenSpan[1] = 0xCD;
            Assert.AreEqual(0xCD, writer.WrittenSpan[1], "a patched length must be visible through the read span");
        }
        finally
        {
            writer.Release();
        }
    }

    [TestMethod]
    public void AWritePastTheBucketIsRefusedRatherThanRented()
    {
        var writer = new PooledBufferWriter();
        try
        {
            // One byte short of the cap still fits a pooled bucket.
            writer.Write(new byte[PooledBufferWriter.MaxLength - 1]);
            Assert.AreEqual(PooledBufferWriter.MaxLength - 1, writer.WrittenCount);
            Assert.ThrowsExactly<InvalidOperationException>(() => writer.Write([1, 2]));
            Assert.AreEqual(PooledBufferWriter.MaxLength - 1, writer.WrittenCount, "a refused write leaves the buffer intact");
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => writer.GetSpan(-1));
        }
        finally
        {
            writer.Release();
        }
    }

    [TestMethod]
    public void ReleaseReturnsTheSlabAndAFurtherWriteStartsFresh()
    {
        var writer = new PooledBufferWriter();
        writer.Write(new byte[4096]);
        Assert.AreEqual(4096, writer.WrittenCount);
        writer.Release();
        Assert.AreEqual(0, writer.WrittenCount);
        Assert.IsTrue(writer.WrittenSpan.IsEmpty);
        writer.Release();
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
    }

    [TestMethod]
    public void AnImportedSignerPoolIsBoundedToEightAndTheSharedHandleIsNot()
    {
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Pooled, CertificateKeys.ChooseEcdsaLease(windows: true, macOs: false));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Pooled, CertificateKeys.ChooseEcdsaLease(windows: false, macOs: true));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Shared, CertificateKeys.ChooseEcdsaLease(windows: false, macOs: false));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Pooled, CertificateKeys.ChooseEcdsaLease(windows: true, macOs: true));
        Assert.IsTrue(CertificateKeys.SignerSlots is >= 1 and <= 8, CertificateKeys.SignerSlots.ToString());
    }

    [TestMethod]
    public void TryBorrow_ReusesASlotAndRefusesAThirdWhileBothAreHeld()
    {
        var created = 0;
        using var pool = new SlotPool<Token>(() =>
        {
            created++;
            return new Token();
        }, 2);

        Assert.IsTrue(pool.TryBorrow(out Token? first));
        Assert.IsTrue(pool.TryBorrow(out Token? second));
        Assert.IsFalse(pool.TryBorrow(out Token? blocked));
        Assert.IsNull(blocked);
        Assert.AreEqual(2, created);
        Assert.AreEqual(2, pool.Capacity, "Capacity reports the configured slots");
        Assert.AreEqual(0, pool.IdleCount);

        pool.Return(first!);
        Assert.AreEqual(1, pool.IdleCount);
        Assert.IsTrue(pool.TryBorrow(out Token? again));
        Assert.AreSame(first, again);
        Assert.AreEqual(2, created);
        pool.Return(second!);
        pool.Return(again!);
        Assert.AreEqual(2, pool.IdleCount);
    }

    [TestMethod]
    public void ABorrowThatNeverGetsASlotImportsOneAndTheReturnDisposesIt()
    {
        // Saturation is proved without waiting out the production budget: a zero-length wait is the
        // state a caller reaches only when a lease was lost rather than contended.
        var created = 0;
        using var pool = new SlotPool<Token>(() =>
        {
            created++;
            return new Token();
        }, 1) { SaturationWait = TimeSpan.Zero };

        Assert.IsTrue(pool.TryBorrow(out Token? held));
        var stray = pool.Borrow();
        Assert.AreEqual(2, created, "a saturated pool imports one signer rather than blocking");
        Assert.AreNotSame(held, stray);

        pool.Return(stray);
        Assert.IsTrue(stray.Disposed, "a signer imported under saturation belongs to its handshake");
        Assert.AreEqual(0, pool.IdleCount, "the stray signer must not take a pool slot");
        pool.Return(held!);
        Assert.AreEqual(1, pool.IdleCount);
    }

    [TestMethod]
    public void ADuplicateReturnDoesNotFreeTheSlotTwice()
    {
        using var pool = new SlotPool<Token>(static () => new Token(), 1);
        Assert.IsTrue(pool.TryBorrow(out Token? first));
        pool.Return(first!);
        Assert.AreEqual(1, pool.IdleCount);
        pool.Return(first!);
        Assert.AreEqual(1, pool.IdleCount, "a second return of the same signer must be ignored");
        Assert.IsFalse(first!.Disposed, "a signer the pool still holds must stay open");
    }

    [TestMethod]
    public void Dispose_ReleasesEveryImportedSignerAndRefusesFurtherBorrows()
    {
        var pool = new SlotPool<Token>(static () => new Token(), 2);
        Assert.IsTrue(pool.TryBorrow(out Token? first));
        Assert.IsTrue(pool.TryBorrow(out Token? second));
        pool.Return(first!);
        pool.Return(second!);

        pool.Dispose();
        Assert.IsTrue(first!.Disposed);
        Assert.IsTrue(second!.Disposed);
        Assert.AreEqual(0, pool.IdleCount);
        Assert.IsFalse(pool.TryBorrow(out _));
        pool.Dispose();
    }

    [TestMethod]
    [Timeout(30000)]
    public void SixtyFourConcurrentBorrowsOnAFourSlotPoolAllFinishWithoutSpinning()
    {
        // The burst shape the fix exists for: more handshakes than signers. Every caller must get a signer
        // promptly, and the pool must never import more than its own capacity however many callers contend.
        var created = 0;
        using var pool = new SlotPool<Token>(() =>
        {
            Interlocked.Increment(ref created);
            return new Token();
        }, 4);

        long started = Environment.TickCount64;
        Parallel.For(0, 64, _ =>
        {
            Token token = pool.Borrow();
            Thread.SpinWait(200);
            pool.Return(token);
        });
        long elapsed = Environment.TickCount64 - started;

        Assert.IsTrue(created <= 4, "a contended burst imported " + created + " signers for a four-slot pool");
        Assert.IsTrue(created >= 1, "the burst must have imported at least one signer");
        Assert.AreEqual(4, pool.IdleCount, "every slot must be back in the pool");
        Assert.IsTrue(elapsed < 20000, "sixty-four borrows took " + elapsed + " ms, which is a spin, not a wait");
    }
}
