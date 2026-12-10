using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class Tls12CryptoAndRecordTests
{
    private static readonly (ushort Cipher, bool Ecdsa)[] Suites =
    [
        (0xC02B, true),
        (0xC02F, false),
        (0xC02C, true),
        (0xC030, false),
        (0xCCA9, true),
        (0xCCA8, false),
    ];

    private static readonly int[] PrfLengths = [12, 48, 88, 100];

    [TestMethod]
    public void PSha256AndPSha384MatchIndependentHmac()
    {
        byte[] secret = Pattern(48, 0xA1);
        byte[] label = Pattern(13, 0x10);
        byte[] seed = Pattern(64, 0x30);
        foreach (HashAlgorithmName hash in new[] { HashAlgorithmName.SHA256, HashAlgorithmName.SHA384 })
        {
            foreach (int length in PrfLengths)
            {
                byte[] expected = ReferencePrf(hash, secret, label, seed, length);
                byte[] actual = new byte[length];
                Tls12Prf.Derive(hash, secret, label, seed, actual);
                Assert.IsTrue(actual.AsSpan().SequenceEqual(expected), hash.Name + " " + length);
            }
        }

        Tls12Prf.Derive(HashAlgorithmName.SHA256, secret, label, seed, Span<byte>.Empty);
    }

    [TestMethod]
    public void LabelsAreTheTls12Utf8Strings()
    {
        Assert.IsTrue(Tls12Prf.MasterSecretLabel.SequenceEqual("master secret"u8));
        Assert.IsTrue(Tls12Prf.ExtendedMasterSecretLabel.SequenceEqual("extended master secret"u8));
        Assert.IsTrue(Tls12Prf.KeyExpansionLabel.SequenceEqual("key expansion"u8));
        Assert.IsTrue(Tls12Prf.ClientFinishedLabel.SequenceEqual("client finished"u8));
        Assert.IsTrue(Tls12Prf.ServerFinishedLabel.SequenceEqual("server finished"u8));
    }

    [TestMethod]
    public void PrfRejectsHashesOtherThanSha256AndSha384()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            Tls12Prf.Derive(HashAlgorithmName.SHA512, [1], "label"u8, [2], new byte[12]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Tls12KeySchedule(HashAlgorithmName.SHA512));
    }

    [TestMethod]
    public void ExtendedMasterSecretDiffersFromTheStandardMaster()
    {
        AssertScheduleFamily(HashAlgorithmName.SHA256, 32);
        AssertScheduleFamily(HashAlgorithmName.SHA384, 48);
    }

    [TestMethod]
    public void KeyBlockAndFinishedMatchEverySuite()
    {
        Assert.IsFalse(Tls12KeySchedule.TryGetSuiteInfo(0xC013, out _, out _, out int keyLength, out _, out _));
        Assert.AreEqual(0, keyLength);
        foreach ((ushort cipher, bool ecdsa) in Suites)
        {
            Assert.IsTrue(Tls12KeySchedule.TryGetSuiteInfo(cipher, out HashAlgorithmName hash, out TlsAeadSuite aead, out int suiteKey, out int ivLength, out bool suiteEcdsa));
            Assert.AreEqual(ecdsa, suiteEcdsa);
            if (cipher is 0xC02C or 0xC030)
            {
                Assert.AreEqual(HashAlgorithmName.SHA384.Name, hash.Name);
                Assert.AreEqual(TlsAeadSuite.Aes256Gcm, aead);
                Assert.AreEqual(32, suiteKey);
                Assert.AreEqual(4, ivLength);
            }
            else if (cipher is 0xCCA8 or 0xCCA9)
            {
                Assert.AreEqual(HashAlgorithmName.SHA256.Name, hash.Name);
                Assert.AreEqual(TlsAeadSuite.ChaCha20Poly1305, aead);
                Assert.AreEqual(32, suiteKey);
                Assert.AreEqual(12, ivLength);
            }
            else
            {
                Assert.AreEqual(HashAlgorithmName.SHA256.Name, hash.Name);
                Assert.AreEqual(TlsAeadSuite.Aes128Gcm, aead);
                Assert.AreEqual(16, suiteKey);
                Assert.AreEqual(4, ivLength);
            }

            AssertKeyBlockAndFinished(hash, suiteKey, ivLength);
        }
    }

    [TestMethod]
    public void DisposeZeroesTheMasterSecret()
    {
        byte[] premaster = Pattern(48, 0x77);
        byte[] client = Pattern(32, 0x01);
        byte[] server = Pattern(32, 0x02);
        var schedule = new Tls12KeySchedule(HashAlgorithmName.SHA256);
        Assert.IsTrue(schedule.MasterIsZeroed);
        schedule.ComputeMasterSecret(premaster, client, server);
        Assert.IsFalse(schedule.MasterIsZeroed);
        schedule.Dispose();
        Assert.IsTrue(schedule.MasterIsZeroed);
        schedule.Dispose();
    }

    [TestMethod]
    public void RoundTripsAesGcmAndChaChaForHandshakeAlertAndApplicationData()
    {
        for (int suite = 0; suite < 3; suite++)
        {
            SuiteAt(suite, out TlsAeadSuite aead, out int keyLength, out int ivLength);
            for (byte contentType = 21; contentType <= 23; contentType++)
            {
                RoundTrip(aead, keyLength, ivLength, contentType, 0, records: 2);
                RoundTrip(aead, keyLength, ivLength, contentType, 32, records: 2);
                RoundTrip(aead, keyLength, ivLength, contentType, TlsRecordProtector.MaxPlaintext, records: 1);
            }
        }
    }

    [TestMethod]
    public void ProtectsPlaintextThatOverlapsTheRecord()
    {
        ProtectOverlap(TlsAeadSuite.Aes128Gcm, 16, 4, 10);
        ProtectOverlap(TlsAeadSuite.Aes128Gcm, 16, 4, 13);
        ProtectOverlap(TlsAeadSuite.Aes256Gcm, 32, 4, 20);
        ProtectOverlap(TlsAeadSuite.ChaCha20Poly1305, 32, 12, 0);
        ProtectOverlap(TlsAeadSuite.ChaCha20Poly1305, 32, 12, 8);
    }

    [TestMethod]
    public void TamperIsRejectedWithoutAdvancingTheSequence()
    {
        AssertTamper(TlsAeadSuite.Aes128Gcm, 16, 4, explicitNonce: true);
        AssertTamper(TlsAeadSuite.Aes256Gcm, 32, 4, explicitNonce: true);
        AssertTamper(TlsAeadSuite.ChaCha20Poly1305, 32, 12, explicitNonce: false);
    }

    [TestMethod]
    public void OversizedPlaintextIsRecordOverflow()
    {
        AssertOverflow(TlsAeadSuite.Aes128Gcm, 16, 4, explicitNonce: true);
        AssertOverflow(TlsAeadSuite.ChaCha20Poly1305, 32, 12, explicitNonce: false);
    }

    [TestMethod]
    public void SequenceWrapIsRejected()
    {
        AssertSequenceWrap(TlsAeadSuite.Aes128Gcm, 16, 4);
        AssertSequenceWrap(TlsAeadSuite.ChaCha20Poly1305, 32, 12);
    }

    [TestMethod]
    public void CreateTls12RejectsMismatchedKeyAndIv()
    {
        Assert.Throws<ArgumentException>(() => TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, new byte[32], new byte[4]));
        Assert.Throws<ArgumentException>(() => TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, new byte[16], new byte[12]));
        Assert.Throws<ArgumentException>(() => TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes256Gcm, new byte[16], new byte[4]));
        Assert.Throws<ArgumentException>(() => TlsRecordProtector.CreateTls12(TlsAeadSuite.ChaCha20Poly1305, new byte[32], new byte[4]));
        Assert.Throws<ArgumentException>(() => TlsRecordProtector.CreateTls12(TlsAeadSuite.ChaCha20Poly1305, new byte[16], new byte[12]));

        using var tls12 = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, new byte[16], new byte[4]);
        Assert.IsTrue(tls12.IsTls12);
        Assert.IsFalse(tls12.KeyUpdateDue);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => tls12.Protect(23, [1], new byte[64], padding: 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => tls12.Protect(20, [1], new byte[64]));
        using var tls13 = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, new byte[16], new byte[12]);
        Assert.IsFalse(tls13.IsTls12);
    }

    [TestMethod]
    public void Tls13UnprotectReportsTheHeaderAsContentOffset()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        key[0] = 4;
        iv[0] = 5;
        byte[] plain = [9, 8, 7];
        using var write = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var read = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        byte[] record = new byte[64];
        int written = write.Protect(23, plain, record);
        RecordResult result = read.TryUnprotect(record.AsSpan(0, written));
        Assert.IsTrue(result.Success);
        Assert.AreEqual(TlsRecordProtector.HeaderLength, result.ContentOffset);
        Assert.IsTrue(record.AsSpan(result.ContentOffset, result.ContentLength).SequenceEqual(plain));
        Assert.AreEqual(plain.Length, result.ContentLength);
        using var tls12 = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, iv.AsSpan(0, 4).ToArray());
        byte[] tls12Record = new byte[80];
        int tls12Written = tls12.Protect(23, plain, tls12Record);
        using var tls12Read = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, iv.AsSpan(0, 4).ToArray());
        RecordResult tls12Result = tls12Read.TryUnprotect(tls12Record.AsSpan(0, tls12Written));
        Assert.IsTrue(tls12Result.Success);
        Assert.AreEqual(TlsRecordProtector.HeaderLength + TlsRecordProtector.Tls12ExplicitNonceLength, tls12Result.ContentOffset);
        Assert.AreEqual(plain.Length, tls12Result.ContentLength);
        Assert.IsTrue(tls12Written <= TlsRecordProtector.Tls12MaxRecordLength);
    }

    [TestMethod]
    public void Tls12ProtectAndUnprotectAllocateNothing()
    {
        AssertAllocFree(TlsAeadSuite.Aes128Gcm, 16, 4);
        AssertAllocFree(TlsAeadSuite.Aes256Gcm, 32, 4);
        AssertAllocFree(TlsAeadSuite.ChaCha20Poly1305, 32, 12);
    }

    private static void AssertScheduleFamily(HashAlgorithmName hash, int hashLength)
    {
        byte[] premaster = Pattern(48, 0x31);
        byte[] client = Pattern(32, 0x11);
        byte[] server = Pattern(32, 0x21);
        byte[] session = Pattern(hashLength, 0x44);
        byte[] master = ReferencePrf(hash, premaster, "master secret"u8.ToArray(), Concat(client, server), 48);
        byte[] extended = ReferencePrf(hash, premaster, "extended master secret"u8.ToArray(), session, 48);
        Assert.IsFalse(master.AsSpan().SequenceEqual(extended));

        const int keyLength = 16;
        const int ivLength = 4;
        int total = (keyLength + ivLength) * 2;
        byte[] expected = ReferencePrf(hash, extended, "key expansion"u8.ToArray(), Concat(server, client), total);
        using var schedule = new Tls12KeySchedule(hash);
        Assert.ThrowsExactly<InvalidOperationException>(() => schedule.ExpandKeyBlock(server, client, new byte[keyLength], new byte[keyLength], new byte[ivLength], new byte[ivLength]));
        Assert.Throws<ArgumentException>(() => schedule.ComputeExtendedMasterSecret(premaster, new byte[hashLength - 1]));
        schedule.ComputeExtendedMasterSecret(premaster, session);
        byte[] clientKey = new byte[keyLength];
        byte[] serverKey = new byte[keyLength];
        byte[] clientIv = new byte[ivLength];
        byte[] serverIv = new byte[ivLength];
        schedule.ExpandKeyBlock(server, client, clientKey, serverKey, clientIv, serverIv);
        Assert.IsTrue(Concat(Concat(clientKey, serverKey), Concat(clientIv, serverIv)).AsSpan().SequenceEqual(expected));

        using var standard = new Tls12KeySchedule(hash);
        standard.ComputeMasterSecret(premaster, client, server);
        byte[] standardBlock = new byte[total];
        standard.ExpandKeyBlock(server, client, standardBlock.AsSpan(0, keyLength), standardBlock.AsSpan(keyLength, keyLength), standardBlock.AsSpan(keyLength * 2, ivLength), standardBlock.AsSpan((keyLength * 2) + ivLength, ivLength));
        byte[] standardExpected = ReferencePrf(hash, master, "key expansion"u8.ToArray(), Concat(server, client), total);
        Assert.IsTrue(standardBlock.AsSpan().SequenceEqual(standardExpected));
        Assert.IsFalse(standardBlock.AsSpan().SequenceEqual(expected));
    }

    private static void AssertKeyBlockAndFinished(HashAlgorithmName hash, int keyLength, int ivLength)
    {
        byte[] premaster = Pattern(32, 0x51);
        byte[] client = Pattern(32, 0x61);
        byte[] server = Pattern(32, 0x71);
        byte[] master = ReferencePrf(hash, premaster, "master secret"u8.ToArray(), Concat(client, server), 48);
        int total = (keyLength + ivLength) * 2;
        byte[] expected = ReferencePrf(hash, master, "key expansion"u8.ToArray(), Concat(server, client), total);
        byte[] reversed = ReferencePrf(hash, master, "key expansion"u8.ToArray(), Concat(client, server), total);
        Assert.IsFalse(expected.AsSpan().SequenceEqual(reversed));

        using var schedule = new Tls12KeySchedule(hash);
        schedule.ComputeMasterSecret(premaster, client, server);
        byte[] clientKey = new byte[keyLength];
        byte[] serverKey = new byte[keyLength];
        byte[] clientIv = new byte[ivLength];
        byte[] serverIv = new byte[ivLength];
        schedule.ExpandKeyBlock(server, client, clientKey, serverKey, clientIv, serverIv);
        Assert.IsTrue(Concat(Concat(clientKey, serverKey), Concat(clientIv, serverIv)).AsSpan().SequenceEqual(expected));

        int hashLength = hash == HashAlgorithmName.SHA256 ? 32 : 48;
        byte[] transcript = Pattern(hashLength, 0x81);
        byte[] clientFinished = new byte[12];
        byte[] serverFinished = new byte[12];
        schedule.ComputeFinishedVerifyData(true, transcript, clientFinished);
        schedule.ComputeFinishedVerifyData(false, transcript, serverFinished);
        Assert.IsTrue(clientFinished.AsSpan().SequenceEqual(ReferencePrf(hash, master, "client finished"u8.ToArray(), transcript, 12)));
        Assert.IsTrue(serverFinished.AsSpan().SequenceEqual(ReferencePrf(hash, master, "server finished"u8.ToArray(), transcript, 12)));
        Assert.IsFalse(clientFinished.AsSpan().SequenceEqual(serverFinished));
        Assert.Throws<ArgumentException>(() => schedule.ComputeFinishedVerifyData(true, transcript, new byte[11]));
    }

    private static void RoundTrip(TlsAeadSuite suite, int keyLength, int ivLength, byte contentType, int length, int records)
    {
        byte[] key = Pattern(keyLength, contentType);
        byte[] iv = Pattern(ivLength, (byte)(length + 1));
        byte[] plain = Pattern(length, 0x5A);
        using var write = TlsRecordProtector.CreateTls12(suite, key, iv);
        using var read = TlsRecordProtector.CreateTls12(suite, key, iv);
        byte[] record = new byte[TlsRecordProtector.Tls12MaxRecordLength];
        bool gcm = suite != TlsAeadSuite.ChaCha20Poly1305;
        Span<byte> expectedNonce = stackalloc byte[8];
        for (int sequence = 0; sequence < records; sequence++)
        {
            int written = write.Protect(contentType, plain, record);
            int payload = (record[3] << 8) | record[4];
            Assert.AreEqual(contentType, record[0]);
            Assert.AreEqual(0x03, record[1]);
            Assert.AreEqual(0x03, record[2]);
            Assert.AreEqual(TlsRecordProtector.HeaderLength + payload, written);
            if (gcm)
            {
                Assert.AreEqual(TlsRecordProtector.Tls12ExplicitNonceLength + length + TlsRecordProtector.TagLength, payload);
                BinaryPrimitives.WriteUInt64BigEndian(expectedNonce, (ulong)sequence);
                Assert.IsTrue(record.AsSpan(TlsRecordProtector.HeaderLength, TlsRecordProtector.Tls12ExplicitNonceLength).SequenceEqual(expectedNonce));
            }
            else
            {
                Assert.AreEqual(length + TlsRecordProtector.TagLength, payload);
            }

            RecordResult result = read.TryUnprotect(record.AsSpan(0, written));
            Assert.IsTrue(result.Success, suite + " type " + contentType + " length " + length);
            Assert.AreEqual(contentType, result.ContentType);
            Assert.AreEqual(length, result.ContentLength);
            Assert.AreEqual(gcm ? TlsRecordProtector.HeaderLength + TlsRecordProtector.Tls12ExplicitNonceLength : TlsRecordProtector.HeaderLength, result.ContentOffset);
            Assert.IsTrue(record.AsSpan(result.ContentOffset, result.ContentLength).SequenceEqual(plain));
            Assert.AreEqual((ulong)sequence + 1, write.Sequence);
            Assert.AreEqual((ulong)sequence + 1, read.Sequence);
        }
    }

    private static void ProtectOverlap(TlsAeadSuite suite, int keyLength, int ivLength, int sourceAt)
    {
        byte[] plain = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        byte[] buffer = new byte[96];
        plain.CopyTo(buffer.AsSpan(sourceAt));
        byte[] key = Pattern(keyLength, 0x14);
        byte[] iv = Pattern(ivLength, 0x24);
        using var write = TlsRecordProtector.CreateTls12(suite, key, iv);
        using var read = TlsRecordProtector.CreateTls12(suite, key, iv);
        int written = write.Protect(23, buffer.AsSpan(sourceAt, plain.Length), buffer);
        byte[] record = buffer[..written];
        RecordResult result = read.TryUnprotect(record);
        Assert.IsTrue(result.Success);
        Assert.IsTrue(record.AsSpan(result.ContentOffset, result.ContentLength).SequenceEqual(plain));
    }

    private static void AssertTamper(TlsAeadSuite suite, int keyLength, int ivLength, bool explicitNonce)
    {
        byte[] key = Pattern(keyLength, 0x42);
        byte[] iv = Pattern(ivLength, 0x43);
        byte[] plain = Pattern(16, 0x44);
        using var write = TlsRecordProtector.CreateTls12(suite, key, iv);
        using var read = TlsRecordProtector.CreateTls12(suite, key, iv);
        byte[] storage = new byte[128];
        int written = write.Protect(23, plain, storage);
        byte[] original = storage[..written];

        Reject(read, original, 0, 22, TlsRecordAlert.BadRecordMac);
        Reject(read, original, 1, 0x02, TlsRecordAlert.UnexpectedMessage);
        Reject(read, original, 0, 0x00, TlsRecordAlert.UnexpectedMessage);
        if (explicitNonce)
        {
            RejectXor(read, original, TlsRecordProtector.HeaderLength, TlsRecordAlert.BadRecordMac);
        }

        int cipherAt = explicitNonce ? TlsRecordProtector.HeaderLength + TlsRecordProtector.Tls12ExplicitNonceLength : TlsRecordProtector.HeaderLength;
        RejectXor(read, original, cipherAt, TlsRecordAlert.BadRecordMac);
        RejectXor(read, original, original.Length - 1, TlsRecordAlert.BadRecordMac);

        int shortPayload = explicitNonce ? TlsRecordProtector.Tls12ExplicitNonceLength + TlsRecordProtector.TagLength - 1 : TlsRecordProtector.TagLength - 1;
        byte[] tiny = new byte[TlsRecordProtector.HeaderLength + shortPayload];
        tiny[0] = 23;
        tiny[1] = 0x03;
        tiny[2] = 0x03;
        tiny[3] = (byte)(shortPayload >> 8);
        tiny[4] = (byte)shortPayload;
        RecordResult shortResult = read.TryUnprotect(tiny);
        Assert.IsFalse(shortResult.Success);
        Assert.AreEqual(TlsRecordAlert.BadRecordMac, shortResult.Alert);
        Assert.AreEqual(0UL, read.Sequence);

        RecordResult opened = read.TryUnprotect(original.AsSpan().ToArray());
        Assert.IsTrue(opened.Success);
        Assert.AreEqual(plain.Length, opened.ContentLength);
        Assert.AreEqual(1UL, read.Sequence);
    }

    private static void AssertOverflow(TlsAeadSuite suite, int keyLength, int ivLength, bool explicitNonce)
    {
        using var write = TlsRecordProtector.CreateTls12(suite, Pattern(keyLength, 1), Pattern(ivLength, 2));
        using var read = TlsRecordProtector.CreateTls12(suite, Pattern(keyLength, 1), Pattern(ivLength, 2));
        byte[] huge = new byte[TlsRecordProtector.MaxPlaintext + 1];
        InvalidOperationException overflow = Assert.ThrowsExactly<InvalidOperationException>(() => write.Protect(23, huge, new byte[huge.Length + 64]));
        Assert.AreEqual(nameof(TlsRecordAlert.RecordOverflow), overflow.Message);
        Assert.AreEqual(0UL, write.Sequence);

        int plainLength = TlsRecordProtector.MaxPlaintext + 1;
        int overhead = explicitNonce ? TlsRecordProtector.Tls12ExplicitNonceLength + TlsRecordProtector.TagLength : TlsRecordProtector.TagLength;
        int payload = overhead + plainLength;
        byte[] record = new byte[TlsRecordProtector.HeaderLength + payload];
        record[0] = 23;
        record[1] = 0x03;
        record[2] = 0x03;
        record[3] = (byte)(payload >> 8);
        record[4] = (byte)payload;
        RecordResult result = read.TryUnprotect(record);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(TlsRecordAlert.RecordOverflow, result.Alert);
        Assert.AreEqual(0UL, read.Sequence);
    }

    private static void AssertSequenceWrap(TlsAeadSuite suite, int keyLength, int ivLength)
    {
        byte[] key = Pattern(keyLength, 7);
        byte[] iv = Pattern(ivLength, 8);
        byte[] plain = [1, 2, 3];
        using var write = TlsRecordProtector.CreateTls12(suite, key, iv);
        using var read = TlsRecordProtector.CreateTls12(suite, key, iv);
        write.SetSequence(ulong.MaxValue - 1);
        read.SetSequence(ulong.MaxValue - 1);
        byte[] record = new byte[64];
        int written = write.Protect(23, plain, record);
        Assert.AreEqual(ulong.MaxValue, write.Sequence);
        RecordResult opened = read.TryUnprotect(record.AsSpan(0, written));
        Assert.IsTrue(opened.Success);
        Assert.AreEqual(ulong.MaxValue, read.Sequence);
        InvalidOperationException protect = Assert.ThrowsExactly<InvalidOperationException>(() => write.Protect(23, plain, record));
        Assert.AreEqual(nameof(TlsRecordAlert.RecordOverflow), protect.Message);
        Assert.AreEqual(ulong.MaxValue, write.Sequence);
        RecordResult blocked = read.TryUnprotect(record.AsSpan(0, written));
        Assert.IsFalse(blocked.Success);
        Assert.AreEqual(TlsRecordAlert.RecordOverflow, blocked.Alert);
        Assert.AreEqual(ulong.MaxValue, read.Sequence);
    }

    private static void AssertAllocFree(TlsAeadSuite suite, int keyLength, int ivLength)
    {
        byte[] key = Pattern(keyLength, 3);
        byte[] iv = Pattern(ivLength, 4);
        using var write = TlsRecordProtector.CreateTls12(suite, key, iv);
        using var read = TlsRecordProtector.CreateTls12(suite, key, iv);
        byte[] plain = Pattern(64, 5);
        byte[] destination = new byte[160];
        AllocationGate.AssertNone(() =>
        {
            int written = write.Protect(23, plain, destination);
            RecordResult result = read.TryUnprotect(destination.AsSpan(0, written));
            if (!result.Success || result.ContentLength != plain.Length)
            {
                throw new InvalidOperationException("TLS 1.2 record round trip failed.");
            }
        });
    }

    private static void Reject(TlsRecordProtector read, byte[] original, int index, byte value, TlsRecordAlert alert)
    {
        byte[] tampered = (byte[])original.Clone();
        tampered[index] = value;
        RecordResult result = read.TryUnprotect(tampered);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(alert, result.Alert);
        Assert.AreEqual(0UL, read.Sequence);
    }

    private static void RejectXor(TlsRecordProtector read, byte[] original, int index, TlsRecordAlert alert)
    {
        byte[] tampered = (byte[])original.Clone();
        tampered[index] ^= 1;
        RecordResult result = read.TryUnprotect(tampered);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(alert, result.Alert);
        Assert.AreEqual(0UL, read.Sequence);
    }

    private static void SuiteAt(int index, out TlsAeadSuite suite, out int keyLength, out int ivLength)
    {
        switch (index)
        {
            case 0:
                suite = TlsAeadSuite.Aes128Gcm;
                keyLength = 16;
                ivLength = 4;
                return;
            case 1:
                suite = TlsAeadSuite.Aes256Gcm;
                keyLength = 32;
                ivLength = 4;
                return;
            default:
                suite = TlsAeadSuite.ChaCha20Poly1305;
                keyLength = 32;
                ivLength = 12;
                return;
        }
    }

    private static byte[] ReferencePrf(HashAlgorithmName hash, byte[] secret, byte[] label, byte[] seed, int length)
    {
        byte[] labelSeed = Concat(label, seed);
        using HMAC hmac = hash == HashAlgorithmName.SHA256 ? new HMACSHA256(secret) : new HMACSHA384(secret);
        byte[] a = hmac.ComputeHash(labelSeed);
        byte[] output = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            byte[] message = Concat(a, labelSeed);
            byte[] block = hmac.ComputeHash(message);
            int take = block.Length < length - offset ? block.Length : length - offset;
            Buffer.BlockCopy(block, 0, output, offset, take);
            offset += take;
            if (offset < length)
            {
                a = hmac.ComputeHash(a);
            }
        }

        return output;
    }

    private static byte[] Pattern(int length, byte seed)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(seed + i);
        }

        return bytes;
    }

    private static byte[] Concat(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        byte[] combined = new byte[left.Length + right.Length];
        left.CopyTo(combined);
        right.CopyTo(combined.AsSpan(left.Length));
        return combined;
    }
}
