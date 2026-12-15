using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// A TLS 1.3 server drops its handshake keys for application keys at the end of the flight. Rekeying the
/// protector in place keeps the two instances, resets the record sequence against the new IV, and drops the
/// platform cipher that was built over the retired key.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class RecordProtectorRekeyTests
{
    [TestMethod]
    public void RekeyRestartsTheSequenceAndSealsUnderTheNewKey()
    {
        byte[] firstKey = new byte[16];
        firstKey[0] = 1;
        byte[] firstIv = new byte[12];
        firstIv[0] = 2;
        byte[] secondKey = new byte[16];
        secondKey[0] = 3;
        byte[] secondIv = new byte[12];
        secondIv[0] = 4;

        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, firstKey, firstIv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, firstKey, firstIv);
        byte[] plain = [1, 2, 3, 4, 5];
        byte[] record = new byte[64];
        int written = write.Protect(23, plain, record);
        Assert.AreEqual(1UL, write.Sequence);
        Assert.AreEqual(23, read.Unprotect(record.AsSpan(0, written), out int length));
        Assert.IsTrue(record.AsSpan(TlsRecordProtector.HeaderLength, length).SequenceEqual(plain));

        byte[] underFirstKey = record.AsSpan(0, written).ToArray();
        write.Rekey(secondKey, secondIv);
        read.Rekey(secondKey, secondIv);
        Assert.AreEqual(0UL, write.Sequence, "a rekey restarts the record sequence");
        Assert.AreEqual(0UL, read.Sequence);
        Assert.AreEqual(TlsAeadSuite.Aes128Gcm, write.Suite);
        Assert.IsFalse(write.IvIsZeroed);

        Assert.IsFalse(read.TryUnprotect(underFirstKey).Success, "a record sealed under the retired key must not verify");

        int resealed = write.Protect(23, plain, record);
        Assert.AreEqual(1UL, write.Sequence);
        Assert.IsTrue(read.TryUnprotect(record.AsSpan(0, resealed)).Success);
        Assert.IsTrue(record.AsSpan(TlsRecordProtector.HeaderLength, plain.Length).SequenceEqual(plain));
    }

    [TestMethod]
    public void RekeyRoundTripsChaCha()
    {
        byte[] key = new byte[32];
        key[0] = 11;
        byte[] iv = new byte[12];
        iv[0] = 12;
        byte[] nextKey = new byte[32];
        nextKey[0] = 13;
        byte[] nextIv = new byte[12];
        nextIv[0] = 14;
        byte[] plain = [9, 8, 7, 6];
        byte[] record = new byte[64];

        using var write = new TlsRecordProtector(TlsAeadSuite.ChaCha20Poly1305, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.ChaCha20Poly1305, key, iv);
        int written = write.Protect(23, plain, record);
        Assert.IsTrue(read.TryUnprotect(record.AsSpan(0, written)).Success);
        byte[] retired = record.AsSpan(0, written).ToArray();

        write.Rekey(nextKey, nextIv);
        read.Rekey(nextKey, nextIv);
        Assert.AreEqual(TlsAeadSuite.ChaCha20Poly1305, read.Suite);
        Assert.AreEqual(0UL, read.Sequence);
        Assert.IsFalse(read.TryUnprotect(retired).Success);

        int resealed = write.Protect(23, plain, record);
        Assert.IsTrue(read.TryUnprotect(record.AsSpan(0, resealed)).Success);
    }

    [TestMethod]
    public void RekeyRejectsWhatItCannotHonour()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        using var protector = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        Assert.ThrowsExactly<ArgumentException>(() => protector.Rekey(new byte[15], iv));
        Assert.ThrowsExactly<ArgumentException>(() => protector.Rekey(new byte[32], iv));
        Assert.ThrowsExactly<ArgumentException>(() => protector.Rekey(key, new byte[11]));

        using var tls12 = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, new byte[4]);
        Assert.ThrowsExactly<InvalidOperationException>(() => tls12.Rekey(key, iv));

        var disposed = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        disposed.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => disposed.Rekey(key, iv));
    }

    [TestMethod]
    public void RekeyDropsThePlatformCipherBuiltForAFullRecord()
    {
        if (!ManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("The managed AES-GCM cipher needs AES-NI and PCLMULQDQ, or the Arm equivalents.");
        }

        byte[] key = new byte[16];
        key[0] = 5;
        byte[] iv = new byte[12];
        byte[] nextKey = new byte[16];
        nextKey[0] = 6;
        byte[] nextIv = new byte[12];
        nextIv[0] = 7;
        ManagedAesGcm.UseForTest(true);
        BulkAesGcmPolicy.UseForTest(true);
        try
        {
            using var seal = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            using var open = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            byte[] plain = new byte[8192];
            byte[] record = new byte[TlsRecordProtector.HeaderLength + plain.Length + 1 + TlsRecordProtector.TagLength];
            int written = seal.Protect(23, plain, record);
            Assert.IsTrue(open.TryUnprotect(record.AsSpan(0, written)).Success);
            Assert.IsNotNull(open.BulkCipher, "a full-size record must have built the platform cipher");

            open.Rekey(nextKey, nextIv);
            Assert.IsNull(open.BulkCipher, "a rekey must drop the platform cipher built for the old key");
        }
        finally
        {
            ManagedAesGcm.UseForTest(null);
            BulkAesGcmPolicy.UseForTest(null);
        }
    }

    [TestMethod]
    public void APlatformCipherProtectorStillBuildsItsTrailerCipher()
    {
        if (!ManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("The managed AES-GCM cipher needs AES-NI and PCLMULQDQ, or the Arm equivalents.");
        }

        byte[] key = new byte[16];
        key[0] = 21;
        byte[] iv = new byte[12];
        iv[0] = 22;
        byte[] plain = [5, 6, 7];
        byte[] record = new byte[64];
        ManagedAesGcm.UseForTest(false);
        try
        {
            using var seal = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            using var open = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
            int written = seal.Protect(23, plain, record);
            Assert.IsTrue(open.TryUnprotect(record.AsSpan(0, written)).Success);
            Assert.IsTrue(record.AsSpan(TlsRecordProtector.HeaderLength, plain.Length).SequenceEqual(plain));
        }
        finally
        {
            ManagedAesGcm.UseForTest(null);
        }
    }

    [TestMethod]
    public void TheApplicationKeyStepRekeysAMatchingProtectorAndRebuildsAMismatchedOne()
    {
        byte[] key = new byte[16];
        key[0] = 1;
        byte[] iv = new byte[12];
        iv[0] = 2;
        byte[] nextKey = new byte[16];
        nextKey[0] = 3;
        byte[] nextIv = new byte[12];
        nextIv[0] = 4;

        using (var handshake = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
        {
            byte[] plain = [1, 2, 3];
            byte[] record = new byte[64];
            handshake.Protect(23, plain, record);
            Assert.AreEqual(1UL, handshake.Sequence);

            TlsRecordProtector reused = TlsEngine.InstallDirection(handshake, TlsAeadSuite.Aes128Gcm, nextKey, nextIv);
            Assert.AreSame(handshake, reused, "a protector carrying this suite must be reused");
            Assert.AreEqual(0UL, reused.Sequence, "the application key restarts the record sequence");
        }

        using (var handshake = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv))
        {
            TlsRecordProtector replaced = TlsEngine.InstallDirection(handshake, TlsAeadSuite.ChaCha20Poly1305, new byte[32], nextIv);
            Assert.AreNotSame(handshake, replaced, "a protector carrying another suite must be replaced");
            Assert.AreEqual(TlsAeadSuite.ChaCha20Poly1305, replaced.Suite);
            replaced.Dispose();
        }

        TlsRecordProtector fresh = TlsEngine.InstallDirection(null, TlsAeadSuite.Aes128Gcm, key, iv);
        Assert.AreEqual(TlsAeadSuite.Aes128Gcm, fresh.Suite);
        fresh.Dispose();
    }
}
