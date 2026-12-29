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
        int recordsPerWrite = TlsStream.RecordsPerTransportWrite;
        int tls13Overhead = TlsStream.Tls13RecordOverhead;
        int tls12Overhead = TlsStream.Tls12RecordOverhead;
        int tls13BatchedPlaintext = TlsStream.Tls13BatchedPlaintext;
        int tls12BatchedPlaintext = TlsStream.Tls12BatchedPlaintext;
        int tls13BatchPlaintext = TlsStream.Tls13BatchPlaintext;
        int batchCapacity = TlsStream.BatchCapacity;
        Assert.AreEqual(4, recordsPerWrite);
        Assert.AreEqual(22, tls13Overhead);
        Assert.AreEqual(29, tls12Overhead);
        Assert.AreEqual(16362, tls13BatchedPlaintext);
        Assert.AreEqual(16355, tls12BatchedPlaintext);
        Assert.AreEqual(65448, tls13BatchPlaintext);
        Assert.AreEqual(65536, batchCapacity);
        Assert.AreEqual(65536, recordsPerWrite * (tls13BatchedPlaintext + tls13Overhead));
        Assert.AreEqual(65536, recordsPerWrite * (tls12BatchedPlaintext + tls12Overhead));
        Assert.IsTrue(batchCapacity <= 65536);
        var rented = ArrayPool<byte>.Shared.Rent(batchCapacity);
        try
        {
            Assert.IsTrue(rented.Length <= 65536);
            Assert.AreEqual(65536, rented.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
        int inboundBufferLength = InboundBufferPool.BufferLength;
        int recordHeaderLength = TlsRecordProtector.HeaderLength;
        int maxCiphertext = TlsRecordProtector.MaxCiphertext;
        Assert.AreEqual(16645, inboundBufferLength);
        Assert.AreEqual(recordHeaderLength + maxCiphertext, inboundBufferLength);
        int maxPooled = InboundBufferPool.MaxPooled;
        Assert.AreEqual(512, maxPooled);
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
        int maxLength = PooledBufferWriter.MaxLength;
        int batchCapacity = TlsStream.BatchCapacity;
        Assert.AreEqual(65536, maxLength);
        Assert.AreEqual(batchCapacity, maxLength);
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
    public void AnImportedSignerPoolIsBoundedToThirtyTwoAndTheSharedHandleIsNot()
    {
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Pooled, CertificateKeys.ChooseEcdsaLease(windows: true, macOs: false));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Pooled, CertificateKeys.ChooseEcdsaLease(windows: false, macOs: true));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Shared, CertificateKeys.ChooseEcdsaLease(windows: false, macOs: false));
        Assert.AreEqual(CertificateKeys.EcdsaLeaseKind.Pooled, CertificateKeys.ChooseEcdsaLease(windows: true, macOs: true));
        Assert.IsTrue(CertificateKeys.SignerSlots is >= 4 and <= 32, CertificateKeys.SignerSlots.ToString());
    }

    [TestMethod]
    [DataRow(1, 4)]
    [DataRow(2, 8)]
    [DataRow(4, 16)]
    [DataRow(8, 32)]
    [DataRow(16, 32)]
    [DataRow(128, 32)]
    public void SignerSlotsFollowTheHandshakeConcurrencyCeiling(int processors, int expected)
    {
        // Bug class: the pool was sized to min(cores, 8), which on an eight-vCPU host is half the 32 handshakes the crypto
        // policy admits at once. Every queued handshake then paid a fresh CNG key import. The size now follows that
        // ceiling, floored at four so a one- or two-vCPU host is not narrower than a single handshake flight, and capped
        // at 32 so a very wide host does not import a key per admitted handshake.
        Assert.AreEqual(expected, CertificateKeys.SignerSlotsFor(processors));
    }

    [TestMethod]
    public void SignerSlotsRejectANonPositiveProcessorCount()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => CertificateKeys.SignerSlotsFor(0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => CertificateKeys.SignerSlotsFor(-1));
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
    public void ASaturatedPoolWaitsForAReleasedSlotInsteadOfImportingOne()
    {
        // Bug class: a saturated pool fell through to a fresh CNG key import for the handshake that lost the race, which
        // on Windows is about 1 ms of provider work per queued handshake. The fix is that a waiter takes the slot the
        // completing handshake returns, so a burst of 64 handshakes against one slot imports exactly one signer.
        var created = 0;
        using var pool = new SlotPool<Token>(() =>
        {
            created++;
            return new Token();
        }, 1);

        Assert.IsTrue(pool.TryBorrow(out Token? held));
        Assert.AreEqual(1, created, "the first borrow creates the pool's only signer");

        Token? taken = null;
        var waiter = new Thread(() => taken = pool.Borrow());
        waiter.Start();
        Assert.IsFalse(waiter.Join(TimeSpan.FromMilliseconds(200)), "the waiter must park while the slot is held");

        pool.Return(held!);
        Assert.IsTrue(waiter.Join(TimeSpan.FromSeconds(10)), "a released slot must wake the waiter");

        Assert.AreSame(held, taken, "the waiter must take the slot that was handed back");
        Assert.AreEqual(1, created, "a saturated pool must not import a signer of its own");
        Assert.AreEqual(0, pool.IdleCount, "the waiting borrow holds the slot now");
        pool.Return(taken!);
        Assert.AreEqual(1, pool.IdleCount);
        Assert.IsFalse(held!.Disposed, "a leased pool signer is never disposed by a return");
    }

    [TestMethod]
    [Timeout(30000)]
    public void ABorrowThatNeverGetsASlotReportsALostLeaseInsteadOfImporting()
    {
        // A lease that is never returned leaves the pool permanently saturated. The caller is told, because importing a
        // private signer would hide the leak behind a cost that looks like ordinary handshake work.
        var created = 0;
        using var pool = new SlotPool<Token>(() =>
        {
            created++;
            return new Token();
        }, 1) { SaturationWait = TimeSpan.FromMilliseconds(50) };

        Assert.IsTrue(pool.TryBorrow(out Token? held));
        Assert.AreEqual(1, created);

        Assert.ThrowsExactly<TimeoutException>(() => pool.Borrow());
        Assert.AreEqual(1, created, "a wait that runs out must not import a signer");

        // The slot is still usable once the lost lease comes back.
        pool.Return(held!);
        Token again = pool.Borrow();
        Assert.AreSame(held, again);
        Assert.AreEqual(1, created);
        Assert.AreEqual(0, pool.IdleCount);
        pool.Return(again);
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
