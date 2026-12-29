using System;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// The size-based dispatch from the managed AES-GCM to the platform <see cref="AesGcm"/> for full-size records: where the
/// threshold sits, that the platform instance is built only once a record reaches it, that it is strictly disposed, and that a
/// record is byte-identical on either side of the split.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class BulkAesGcmDispatchTests
{
    [TestCleanup]
    public void Restore()
    {
        BulkAesGcmPolicy.ResetForTest();
        ManagedAesGcm.ResetForTest();
    }

    [TestMethod]
    public void WideAesNeedsBothFeatureBitsAndTheLeaf()
    {
        const int Vaes = 1 << 9;
        const int Vpclmulqdq = 1 << 10;
        Assert.IsTrue(BulkAesGcmPolicy.HasWideAes(7, Vaes | Vpclmulqdq));
        Assert.IsTrue(BulkAesGcmPolicy.HasWideAes(16, Vaes | Vpclmulqdq | 1));

        // Only one of the pair is not enough: the library needs both the wide AES and the wide carry-less multiply.
        Assert.IsFalse(BulkAesGcmPolicy.HasWideAes(7, Vaes));
        Assert.IsFalse(BulkAesGcmPolicy.HasWideAes(7, Vpclmulqdq));
        Assert.IsFalse(BulkAesGcmPolicy.HasWideAes(7, 0));

        // Leaf 7 does not exist on a CPU whose maximum basic leaf is 6, so its bits cannot be read there.
        Assert.IsFalse(BulkAesGcmPolicy.HasWideAes(6, Vaes | Vpclmulqdq));
        Assert.IsFalse(BulkAesGcmPolicy.HasWideAes(0, -1));
    }

    [TestMethod]
    public void ThresholdIsFourKilobytesOfInnerPlaintext()
    {
        int threshold = BulkAesGcmPolicy.Threshold;
        Assert.AreEqual(4096, threshold);
        ForceManagedWithDispatch(true);

        byte[] key = Random(16);
        byte[] iv = Random(12);
        using var protector = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);

        // One byte below the threshold is still the managed cipher's record, so nothing is built.
        Record(protector, BulkAesGcmPolicy.Threshold - 2);
        Assert.IsNull(protector.BulkCipher, "a record below the threshold built the platform cipher");

        // The inner plaintext is the payload plus the one-byte content type, so a payload one short of the threshold reaches it.
        Record(protector, BulkAesGcmPolicy.Threshold - 1);
        Assert.IsNotNull(protector.BulkCipher, "a record at the threshold did not build the platform cipher");
    }

    [TestMethod]
    public void SmallRecordsNeverBuildThePlatformCipher()
    {
        ForceManagedWithDispatch(true);

        byte[] key = Random(32);
        byte[] iv = Random(12);
        using var protector = new TlsRecordProtector(TlsAeadSuite.Aes256Gcm, key, iv);

        // A tiny-GET connection is a stream of small records; none of them may allocate a platform cipher.
        for (int i = 0; i < 64; i++)
        {
            Record(protector, 120);
            Record(protector, 1440);
        }

        Assert.IsNull(protector.BulkCipher);
    }

    [TestMethod]
    public void ThePlatformCipherIsBuiltOnceAndDisposedWithTheProtector()
    {
        ForceManagedWithDispatch(true);

        byte[] key = Random(16);
        byte[] iv = Random(12);
        var protector = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);

        Record(protector, 16384);
        AesGcm? first = protector.BulkCipher;
        Assert.IsNotNull(first, "a full-size record did not build the platform cipher");

        // The next full-size records reuse it rather than building another.
        Record(protector, 16384);
        Record(protector, 16384);
        Assert.AreSame(first, protector.BulkCipher, "the platform cipher was rebuilt per record");

        protector.Dispose();
        Assert.IsNull(protector.BulkCipher, "Dispose left the platform cipher reachable");

        // The instance is strictly disposed, not merely dropped: its own guard rejects the next use.
        Assert.ThrowsExactly<ObjectDisposedException>(
            () => first.Encrypt(new byte[12], new byte[16], new byte[16], new byte[16], ReadOnlySpan<byte>.Empty));
        protector.Dispose();
    }

    [TestMethod]
    public void ARecordRoundTripsAcrossTheThresholdWithTheDispatchOnAndOff()
    {
        ForceManagedWithDispatch(null);

        foreach (bool dispatch in new[] { false, true })
        {
            BulkAesGcmPolicy.UseForTest(dispatch);
            foreach (int keyLength in new[] { 16, 32 })
            {
                TlsAeadSuite suite = keyLength == 16 ? TlsAeadSuite.Aes128Gcm : TlsAeadSuite.Aes256Gcm;
                byte[] key = Random(keyLength);
                byte[] iv = Random(12);

                // Both sides of the threshold, and two full-size records, each through a fresh protector pair.
                foreach (int length in new[] { BulkAesGcmPolicy.Threshold - 1, BulkAesGcmPolicy.Threshold, 16384, TlsRecordProtector.MaxPlaintext })
                {
                    using var write = new TlsRecordProtector(suite, key, iv);
                    using var read = new TlsRecordProtector(suite, key, iv);
                    byte[] plain = Random(length);
                    byte[] record = new byte[length + 64];
                    int written = write.Protect(23, plain, record);

                    Assert.AreEqual(dispatch && length + 1 >= BulkAesGcmPolicy.Threshold, write.BulkCipher is not null,
                        $"dispatch={dispatch} length={length}");

                    RecordResult result = read.TryUnprotect(record.AsSpan(0, written));
                    Assert.IsTrue(result.Success, $"dispatch={dispatch} length={length}");
                    CollectionAssert.AreEqual(plain, record.AsSpan(result.ContentOffset, result.ContentLength).ToArray(),
                        $"dispatch={dispatch} length={length}");

                    // The read side reaches the same decision at the same length, so the record it opened went through the same
                    // cipher the write side used.
                    Assert.AreEqual(write.BulkCipher is not null, read.BulkCipher is not null,
                        $"dispatch={dispatch} length={length} write and read disagreed");
                }
            }
        }
    }

    [TestMethod]
    public void APaddedBulkRecordMatchesThePlatformCipherByteForByte()
    {
        ForceManagedWithDispatch(null);

        foreach (bool dispatch in new[] { false, true })
        {
            BulkAesGcmPolicy.UseForTest(dispatch);
            byte[] key = Random(16);
            byte[] iv = Random(12);
            byte[] plain = Random(8192);

            using var protector = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            byte[] record = new byte[plain.Length + 64];
            int written = protector.Protect(23, plain, record, padding: 5);

            Assert.AreEqual(dispatch, protector.BulkCipher is not null, $"dispatch={dispatch}");

            // Reproduce the same record with the platform cipher and the record's own nonce and AAD: the sequence is 0, so the
            // nonce is the IV unchanged, and the AAD is the five-byte header.
            byte[] inner = new byte[plain.Length + 1 + 5];
            plain.CopyTo(inner, 0);
            inner[plain.Length] = 23;
            byte[] expected = new byte[inner.Length];
            byte[] expectedTag = new byte[TlsRecordProtector.TagLength];
            using (var platform = new AesGcm(key, TlsRecordProtector.TagLength))
            {
                platform.Encrypt(iv, inner, expected, expectedTag, record.AsSpan(0, TlsRecordProtector.HeaderLength));
            }

            Assert.AreEqual(inner.Length + TlsRecordProtector.TagLength, written - TlsRecordProtector.HeaderLength);
            CollectionAssert.AreEqual(expected, record.AsSpan(TlsRecordProtector.HeaderLength, inner.Length).ToArray(),
                $"dispatch={dispatch}");
            CollectionAssert.AreEqual(
                expectedTag,
                record.AsSpan(TlsRecordProtector.HeaderLength + inner.Length, TlsRecordProtector.TagLength).ToArray(),
                $"dispatch={dispatch}");
        }
    }

    [TestMethod]
    public void ABulkRecordWithAWrongTagIsRejected()
    {
        ForceManagedWithDispatch(true);

        byte[] key = Random(16);
        byte[] iv = Random(12);
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        byte[] plain = Random(12000);
        byte[] record = new byte[plain.Length + 64];
        int written = write.Protect(23, plain, record);
        Assert.IsNotNull(write.BulkCipher);

        // Flip one byte of the tag the platform cipher wrote, on a read side that is on the bulk path too.
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        byte[] tampered = record[..written];
        tampered[^1] ^= 1;
        RecordResult result = read.TryUnprotect(tampered);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(TlsRecordAlert.BadRecordMac, result.Alert);
    }

    [TestMethod]
    public void ATls12BulkRecordRoundTripsWithTheSameDispatch()
    {
        ForceManagedWithDispatch(true);

        byte[] key = Random(16);
        byte[] iv = Random(4);
        using var write = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, iv);
        byte[] plain = Random(8192);
        byte[] record = new byte[plain.Length + 64];
        int written = write.Protect(23, plain, record);

        // TLS 1.2 AEAD is the same cipher with a different nonce and AAD shape, so a full-size record takes the same decision.
        Assert.IsNotNull(write.BulkCipher);

        RecordResult result = read.TryUnprotect(record.AsSpan(0, written));
        Assert.IsTrue(result.Success);
        CollectionAssert.AreEqual(plain, record.AsSpan(result.ContentOffset, result.ContentLength).ToArray());

        // A small TLS 1.2 record leaves the platform cipher alone.
        using var smallWrite = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, iv);
        Record(smallWrite, 1200);
        Assert.IsNull(smallWrite.BulkCipher);
    }

    [TestMethod]
    public void TheCipherKeyIsReadBackOutOfTheScheduleForBothKeySizes()
    {
        ForceManagedWithDispatch(null);

        foreach (int keyLength in new[] { 16, 32 })
        {
            byte[] key = Random(keyLength);
            using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
            Assert.AreEqual(keyLength, gcm.KeyLength);

            byte[] recovered = new byte[keyLength];
            Assert.AreEqual(keyLength, gcm.CopyKey(recovered));
            CollectionAssert.AreEqual(key, recovered, "key length " + keyLength);

            Assert.ThrowsExactly<ArgumentException>(() => gcm.CopyKey(new byte[keyLength - 1]));
        }
    }

    [TestMethod]
    public void TheDispatchStaysOffWhereTheCpuCannotUseIt()
    {
        ForceManagedWithDispatch(false);

        byte[] key = Random(16);
        byte[] iv = Random(12);
        using var protector = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        Record(protector, TlsRecordProtector.MaxPlaintext);
        Assert.IsNull(protector.BulkCipher);
    }

    [TestMethod]
    public void APolicySwitchLeavesNoCachedDecisionBehind()
    {
        ForceManagedWithDispatch(true);
        Assert.IsTrue(BulkAesGcmPolicy.PlatformIsFaster);

        BulkAesGcmPolicy.UseForTest(false);
        Assert.IsFalse(BulkAesGcmPolicy.PlatformIsFaster);

        // Back to the real CPU reading, which is whatever this machine has rather than the forced value.
        BulkAesGcmPolicy.UseForTest(null);
        bool onThisCpu = BulkAesGcmPolicy.PlatformIsFaster;
        Assert.AreEqual(onThisCpu, BulkAesGcmPolicy.PlatformIsFaster, "the CPU reading was not cached");
    }

    // Forcing the managed cipher is what puts a test on the dispatch at all: the platform default on Windows is the platform
    // cipher, where there is nothing to dispatch.
    private static void ForceManagedWithDispatch(bool? dispatch)
    {
        if (!ManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("This CPU does not have the instructions.");
        }

        ManagedAesGcm.UseForTest(true);
        BulkAesGcmPolicy.UseForTest(dispatch);
    }

    private static int Record(TlsRecordProtector protector, int length)
    {
        byte[] plain = Random(length);
        byte[] destination = new byte[length + 64];
        return protector.Protect(23, plain, destination);
    }

    private static byte[] Random(int count)
    {
        byte[] buffer = new byte[count];
        if (count > 0)
        {
            RandomNumberGenerator.Fill(buffer);
        }

        return buffer;
    }
}
