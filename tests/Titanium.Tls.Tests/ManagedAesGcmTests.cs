using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// AES-128-GCM and AES-256-GCM on the hardware instructions, the word-schedule path, and TLS record protection with the managed cipher forced on and off.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ManagedAesGcmTests
{
    [TestCleanup]
    public void Restore() => ManagedAesGcm.ResetForTest();

    [TestMethod]
    public void NistVectorsMatchForBothKeySizes()
    {
        SkipWithoutInstructions();
        (int KeyBytes, string Key, string Iv, string Plain, string Aad, string Cipher, string Tag)[] cases =
        [
            (16, "00000000000000000000000000000000", "000000000000000000000000", "", "", "", "58e2fccefa7e3061367f1d57a4e7455a"),
            (16, "feffe9928665731c6d6a8f9467308308", "cafebabefacedbaddecaf888",
                "d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b391aafd255",
                "",
                "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091473f5985",
                "4d5c2af327cd64a62cf35abd2ba6fab4"),
            (32, "0000000000000000000000000000000000000000000000000000000000000000", "000000000000000000000000", "", "", "", "530f8afbc74536b9a963b4f1c4cb738b"),
        ];

        byte[] aes256Key = Convert.FromHexString("feffe9928665731c6d6a8f9467308308feffe9928665731c6d6a8f9467308308");
        byte[] aes256Nonce = Convert.FromHexString("cafebabefacedbaddecaf888");
        byte[] aes256Plain = Convert.FromHexString("d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b391aafd255");
        byte[] aes256Aad = Convert.FromHexString("feedfacedeadbeeffeedfacedeadbeefabaddad2");
        using (ManagedAesGcm aes256 = ManagedAesGcm.Create(aes256Key))
        {
            byte[] aes256Cipher = new byte[aes256Plain.Length];
            byte[] aes256Tag = new byte[16];
            aes256.Encrypt(aes256Nonce, aes256Plain, aes256Cipher, aes256Tag, aes256Aad);
            AssertMatchesPlatform(aes256Key, aes256Nonce, aes256Plain, aes256Aad, aes256Cipher, aes256Tag);
            byte[] aes256Open = new byte[aes256Plain.Length];
            Assert.IsTrue(aes256.Decrypt(aes256Nonce, aes256Cipher, aes256Tag, aes256Open, aes256Aad));
            CollectionAssert.AreEqual(aes256Plain, aes256Open);
        }

        foreach (var item in cases)
        {
            byte[] key = Convert.FromHexString(item.Key);
            Assert.AreEqual(item.KeyBytes, key.Length);
            using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
            byte[] plain = Convert.FromHexString(item.Plain);
            byte[] cipher = new byte[plain.Length];
            byte[] tag = new byte[16];
            gcm.Encrypt(Convert.FromHexString(item.Iv), plain, cipher, tag, Convert.FromHexString(item.Aad));
            CollectionAssert.AreEqual(Convert.FromHexString(item.Cipher), cipher, item.Key);
            CollectionAssert.AreEqual(Convert.FromHexString(item.Tag), tag, item.Key);
            byte[] opened = new byte[plain.Length];
            Assert.IsTrue(gcm.Decrypt(Convert.FromHexString(item.Iv), cipher, tag, opened, Convert.FromHexString(item.Aad)));
            CollectionAssert.AreEqual(plain, opened);
        }
    }

    [TestMethod]
    public void WordScheduleMatchesThePlatformCipherForBothKeySizes()
    {
        SkipWithoutInstructions();
        foreach (int keyLength in new[] { 16, 32 })
        {
            byte[] key = Random(keyLength);
            using ManagedAesGcm scheduled = ManagedAesGcm.CreateWithWordSchedule(key);
            using ManagedAesGcm native = ManagedAesGcm.Create(key);
            byte[] plain = Random(300);
            byte[] aad = Random(20);
            byte[] nonce = Random(12);
            byte[] fromSchedule = new byte[plain.Length];
            byte[] fromNative = new byte[plain.Length];
            byte[] tagSchedule = new byte[16];
            byte[] tagNative = new byte[16];
            scheduled.Encrypt(nonce, plain, fromSchedule, tagSchedule, aad);
            native.Encrypt(nonce, plain, fromNative, tagNative, aad);
            CollectionAssert.AreEqual(fromNative, fromSchedule, "key " + keyLength);
            CollectionAssert.AreEqual(tagNative, tagSchedule, "tag " + keyLength);
            AssertMatchesPlatform(key, nonce, plain, aad, fromSchedule, tagSchedule);
        }
    }

    [TestMethod]
    public void ChunkedPayloadsAndPartialBlocksMatchThePlatformCipher()
    {
        SkipWithoutInstructions();
        int[] lengths = [0, 1, 15, 16, 17, 31, 32, 63, 64, 65, 80, 127, 128, 129, 200, 255, 256, 1000, 1200, 4095, 4096, 8192, 16384, 20000];
        foreach (int keyLength in new[] { 16, 32 })
        {
            byte[] key = Random(keyLength);
            using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
            foreach (int length in lengths)
            {
                byte[] plain = Random(length);
                byte[] aad = length % 2 == 0 ? Random(length % 40) : [];
                byte[] nonce = Random(12);
                byte[] cipher = new byte[length];
                byte[] tag = new byte[16];
                gcm.Encrypt(nonce, plain, cipher, tag, aad);
                AssertMatchesPlatform(key, nonce, plain, aad, cipher, tag);

                byte[] inplace = (byte[])plain.Clone();
                byte[] inplaceTag = new byte[16];
                gcm.Encrypt(nonce, inplace, inplace, inplaceTag, aad);
                CollectionAssert.AreEqual(cipher, inplace);
                Assert.IsTrue(gcm.Decrypt(nonce, inplace, inplaceTag, inplace, aad));
                CollectionAssert.AreEqual(plain, inplace);
            }
        }
    }

    [TestMethod]
    public void BulkLengthsAcrossTheEightBlockGroupMatchThePlatformCipher()
    {
        SkipWithoutInstructions();

        // The counter mode runs eight blocks per group and then four, and the GHASH reduction has to agree with the platform cipher at every
        // remainder in between: one byte either side of each group, and the group boundary itself. A wrong power on any lane of the group shows up
        // here and nowhere else, because below 128 bytes only the four-block loop runs.
        int[] lengths =
        [
            128, 129, 191, 192, 193, 255, 256, 257, 383, 384, 385, 511, 512, 513,
            1023, 1024, 1025, 1200, 1440, 2047, 2048, 2049, 16383, 16384, 16385,
            65535, 65536, 65537,
        ];
        foreach (int keyLength in new[] { 16, 32 })
        {
            byte[] key = Random(keyLength);
            using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
            foreach (int length in lengths)
            {
                byte[] plain = Random(length);
                byte[] nonce = Random(12);

                // Alternate the associated data so both the empty-AAD and the padded-AAD paths are crossed with a bulk payload.
                byte[] aad = length % 3 == 0 ? [] : Random(length % 37);
                byte[] cipher = new byte[length];
                byte[] tag = new byte[16];
                gcm.Encrypt(nonce, plain, cipher, tag, aad);
                AssertMatchesPlatform(key, nonce, plain, aad, cipher, tag);

                byte[] opened = new byte[length];
                Assert.IsTrue(gcm.Decrypt(nonce, cipher, tag, opened, aad), "length " + length + " key " + keyLength);
                CollectionAssert.AreEqual(plain, opened, "length " + length + " key " + keyLength);
            }
        }
    }

    [TestMethod]
    public void BulkRecordsInPlaceAndWithATrailerMatchThePlatformCipher()
    {
        SkipWithoutInstructions();

        // The TLS record path encrypts from and into one buffer through EncryptWithTrailer, which runs the same eight-block group over the
        // aligned prefix and must produce the same bytes as a contiguous plaintext of the same inner length.
        byte[] key = Random(16);
        using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
        foreach (int length in new[] { 127, 128, 129, 1200, 1500, 16384, 20000 })
        {
            byte[] plain = Random(length);
            byte[] nonce = Random(12);
            byte[] aad = Random(5);
            const byte trailer = 0x17;
            int padding = length % 5;

            byte[] inner = new byte[length + 1 + padding];
            plain.CopyTo(inner, 0);
            inner[length] = trailer;

            byte[] split = new byte[inner.Length];
            byte[] splitTag = new byte[16];
            gcm.EncryptWithTrailer(nonce, plain, trailer, padding, split, splitTag, aad);

            byte[] whole = new byte[inner.Length];
            byte[] wholeTag = new byte[16];
            gcm.Encrypt(nonce, inner, whole, wholeTag, aad);
            CollectionAssert.AreEqual(whole, split, "length " + length);
            CollectionAssert.AreEqual(wholeTag, splitTag, "tag length " + length);
            AssertMatchesPlatform(key, nonce, inner, aad, whole, wholeTag);

            // The split form must open back to the same inner plaintext, trailer and padding included.
            byte[] fromSplit = new byte[inner.Length];
            Assert.IsTrue(gcm.Decrypt(nonce, split, splitTag, fromSplit, aad), "open length " + length);
            CollectionAssert.AreEqual(inner, fromSplit, "open length " + length);
        }
    }

    [TestMethod]
    public void EncryptWithTrailerMatchesContiguousPlaintextAcrossAFullAadBlock()
    {
        SkipWithoutInstructions();
        byte[] key = Random(16);
        using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
        byte[] plain = Random(40);
        byte[] nonce = Random(12);
        byte[] aad = Random(20);
        const byte trailer = 0x17;
        const int padding = 3;
        byte[] inner = new byte[plain.Length + 1 + padding];
        plain.CopyTo(inner, 0);
        inner[plain.Length] = trailer;
        byte[] split = new byte[inner.Length];
        byte[] splitTag = new byte[16];
        gcm.EncryptWithTrailer(nonce, plain, trailer, padding, split, splitTag, aad);
        byte[] whole = new byte[inner.Length];
        byte[] wholeTag = new byte[16];
        gcm.Encrypt(nonce, inner, whole, wholeTag, aad);
        CollectionAssert.AreEqual(whole, split);
        CollectionAssert.AreEqual(wholeTag, splitTag);
    }

    [TestMethod]
    public void StreamingEncryptMatchesContiguousAcrossSplitPoints()
    {
        SkipWithoutInstructions();
        int[] lengths = [0, 1, 15, 16, 17, 31, 32, 63, 64, 65, 127, 128, 129, 200, 1000, 4096, 65536];
        foreach (int keyLength in new[] { 16, 32 })
        {
            byte[] key = Random(keyLength);
            using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
            foreach (int length in lengths)
            {
                byte[] plain = Random(length);
                byte[] nonce = Random(12);
                byte[] aad = length % 2 == 0 ? Random(length % 40) : [];

                byte[] expected = new byte[length];
                byte[] expectedTag = new byte[16];
                gcm.Encrypt(nonce, plain, expected, expectedTag, aad);

                foreach (int[] splits in SplitPoints(length))
                {
                    byte[] actual = new byte[length];
                    byte[] actualTag = new byte[16];
                    ManagedAesGcm.Stream stream = gcm.CreateStream();
                    stream.Init(nonce, aad);
                    int at = 0;
                    foreach (int split in splits)
                    {
                        int take = split - at;
                        stream.Process(plain.AsSpan(at, take), actual.AsSpan(at, take));
                        at = split;
                    }

                    stream.Finish(actualTag);
                    CollectionAssert.AreEqual(expected, actual, $"length {length} key {keyLength} splits {string.Join(',', splits)}");
                    CollectionAssert.AreEqual(expectedTag, actualTag, $"tag length {length} key {keyLength} splits {string.Join(',', splits)}");
                }
            }
        }
    }

    [TestMethod]
    public void StreamingEncryptInPlaceMatchesContiguous()
    {
        SkipWithoutInstructions();
        byte[] key = Random(16);
        using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
        byte[] plain = Random(1000);
        byte[] nonce = Random(12);
        byte[] aad = Random(13);

        byte[] expected = new byte[plain.Length];
        byte[] expectedTag = new byte[16];
        gcm.Encrypt(nonce, plain, expected, expectedTag, aad);

        byte[] inplace = (byte[])plain.Clone();
        byte[] tag = new byte[16];
        ManagedAesGcm.Stream stream = gcm.CreateStream();
        stream.Init(nonce, aad);
        stream.Process(inplace.AsSpan(0, 17), inplace.AsSpan(0, 17));
        stream.Process(inplace.AsSpan(17), inplace.AsSpan(17));
        stream.Finish(tag);
        CollectionAssert.AreEqual(expected, inplace);
        CollectionAssert.AreEqual(expectedTag, tag);
    }

    [TestMethod]
    public void StreamingEncryptMatchesNistVector()
    {
        SkipWithoutInstructions();
        byte[] key = Convert.FromHexString("feffe9928665731c6d6a8f9467308308");
        byte[] nonce = Convert.FromHexString("cafebabefacedbaddecaf888");
        byte[] plain = Convert.FromHexString("d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b391aafd255");
        byte[] aad = [];
        byte[] expectedCipher = Convert.FromHexString("42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091473f5985");
        byte[] expectedTag = Convert.FromHexString("4d5c2af327cd64a62cf35abd2ba6fab4");

        using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];
        ManagedAesGcm.Stream stream = gcm.CreateStream();
        stream.Init(nonce, aad);
        stream.Process(plain.AsSpan(0, 17), cipher.AsSpan(0, 17));
        stream.Process(plain.AsSpan(17, 3), cipher.AsSpan(17, 3));
        stream.Process(plain.AsSpan(20), cipher.AsSpan(20));
        stream.Finish(tag);
        CollectionAssert.AreEqual(expectedCipher, cipher);
        CollectionAssert.AreEqual(expectedTag, tag);
    }

    [TestMethod]
    public void TamperedTagClearsThePlaintextAndWrongSizesThrow()
    {
        SkipWithoutInstructions();
        byte[] key = Random(32);
        using ManagedAesGcm gcm = ManagedAesGcm.Create(key);
        byte[] plain = Random(40);
        byte[] nonce = Random(12);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];
        byte[] aad = Random(7);
        gcm.Encrypt(nonce, plain, cipher, tag, aad);

        byte[] badTag = (byte[])tag.Clone();
        badTag[3] ^= 0x80;
        byte[] output = new byte[plain.Length];
        Array.Fill(output, (byte)0xA5);
        Assert.IsFalse(gcm.Decrypt(nonce, cipher, badTag, output, aad));
        CollectionAssert.AreEqual(new byte[plain.Length], output);

        byte[] badCipher = (byte[])cipher.Clone();
        badCipher[0] ^= 1;
        Assert.IsFalse(gcm.Decrypt(nonce, badCipher, tag, new byte[plain.Length], aad));

        // The same rejection over an eight-block group: a flipped byte in the middle lane and a flipped tag byte both fail, and the
        // plaintext is cleared rather than left holding a partial decrypt of the good blocks.
        byte[] bulkPlain = Random(4096 + 96);
        byte[] bulkNonce = Random(12);
        byte[] bulkCipher = new byte[bulkPlain.Length];
        byte[] bulkTag = new byte[16];
        gcm.Encrypt(bulkNonce, bulkPlain, bulkCipher, bulkTag, aad);
        byte[] bulkOut = new byte[bulkPlain.Length];
        Array.Fill(bulkOut, (byte)0x5A);
        byte[] bulkBadTag = (byte[])bulkTag.Clone();
        bulkBadTag[^1] ^= 0x01;
        Assert.IsFalse(gcm.Decrypt(bulkNonce, bulkCipher, bulkBadTag, bulkOut, aad));
        CollectionAssert.AreEqual(new byte[bulkPlain.Length], bulkOut);

        byte[] bulkBadCipher = (byte[])bulkCipher.Clone();
        bulkBadCipher[(8 * 16) + 7] ^= 0x10;
        Assert.IsFalse(gcm.Decrypt(bulkNonce, bulkBadCipher, bulkTag, new byte[bulkPlain.Length], aad));

        Assert.ThrowsExactly<ArgumentException>(() => ManagedAesGcm.Create(new byte[24]));
        Assert.ThrowsExactly<ArgumentException>(() => ManagedAesGcm.Create(Array.Empty<byte>()));
        Assert.IsNull(ManagedAesGcm.TryCreate(new byte[31]));
        Assert.IsNull(ManagedAesGcm.TryCreate(new byte[33]));
        Assert.ThrowsExactly<ArgumentException>(() => ManagedAesGcm.WriteArmRoundKeys(new byte[24], new System.Runtime.Intrinsics.Vector128<byte>[15]));
        Assert.ThrowsExactly<ArgumentException>(() => ManagedAesGcm.WriteArmRoundKeys(key, new System.Runtime.Intrinsics.Vector128<byte>[4]));
        Assert.ThrowsExactly<ArgumentException>(() => gcm.Encrypt(new byte[11], plain, cipher, tag, aad));
        Assert.ThrowsExactly<ArgumentException>(() => gcm.Encrypt(nonce, plain, new byte[plain.Length - 1], tag, aad));
        Assert.ThrowsExactly<ArgumentException>(() => gcm.Encrypt(nonce, plain, cipher, new byte[8], aad));
        gcm.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => gcm.Encrypt(nonce, plain, cipher, tag, aad));
        gcm.Dispose();
    }

    [TestMethod]
    public void PlatformPrefersManaged_IncludesWindowsWhenAesAndCarrylessMultiplyExist()
    {
        Assert.IsTrue(ManagedAesGcm.PlatformPrefersManaged(linux: true, macOs: false, windows: false, aesNi: false, pclmulqdq: false));
        Assert.IsTrue(ManagedAesGcm.PlatformPrefersManaged(linux: false, macOs: true, windows: false, aesNi: false, pclmulqdq: false));
        Assert.IsTrue(ManagedAesGcm.PlatformPrefersManaged(linux: false, macOs: false, windows: true, aesNi: true, pclmulqdq: true));
        Assert.IsFalse(ManagedAesGcm.PlatformPrefersManaged(linux: false, macOs: false, windows: true, aesNi: true, pclmulqdq: false));
        Assert.IsFalse(ManagedAesGcm.PlatformPrefersManaged(linux: false, macOs: false, windows: true, aesNi: false, pclmulqdq: true));
        Assert.IsFalse(ManagedAesGcm.PlatformPrefersManaged(linux: false, macOs: false, windows: false, aesNi: true, pclmulqdq: true));
        Assert.IsFalse(ManagedAesGcm.PolicyAllows(supported: true, switchValue: null, fipsEnabled: true, managedByDefault: ManagedAesGcm.PlatformPrefersManaged(false, false, true, true, true)));
    }

    [TestMethod]
    public void FipsAndDisabledPolicyFallBackToThePlatformCipher()
    {
        Assert.IsFalse(ManagedAesGcm.PolicyAllows(supported: true, "1", fipsEnabled: true, managedByDefault: true));
        Assert.IsFalse(ManagedAesGcm.PolicyAllows(supported: true, null, fipsEnabled: true, managedByDefault: true));
        Assert.IsFalse(ManagedAesGcm.PolicyAllows(supported: false, "yes", fipsEnabled: false, managedByDefault: true));

        byte[] key = Random(16);
        byte[] iv = Random(12);
        ManagedAesGcm.UseForTest(false);
        Assert.IsNull(ManagedAesGcm.TryCreate(key));
        byte[] viaPlatform = Protect13(key, iv, "platform"u8.ToArray());
        ManagedAesGcm.UseForTest(true);
        if (!ManagedAesGcm.IsSupported)
        {
            Assert.IsNull(ManagedAesGcm.TryCreate(key));
            return;
        }

        byte[] viaManaged = Protect13(key, iv, "platform"u8.ToArray());
        CollectionAssert.AreEqual(viaPlatform, viaManaged);
        RoundTrip12(TlsAeadSuite.Aes128Gcm, key, Random(4), Random(50));
        RoundTrip12(TlsAeadSuite.Aes256Gcm, Random(32), Random(4), Random(90));
        RoundTrip13(TlsAeadSuite.Aes256Gcm, Random(32), Random(12), Random(1200));
    }

    [TestMethod]
    public async Task TlsStreamsTransferWithManagedAesForcedOnAndOff()
    {
        using X509Certificate2 certificate = Certificate();
        await Transfer(certificate, SslProtocols.Tls13, null, TlsCipherSuite.TLS_AES_128_GCM_SHA256, managed: true);
        await Transfer(certificate, SslProtocols.Tls13, null, TlsCipherSuite.TLS_AES_128_GCM_SHA256, managed: false);
        await Transfer(certificate, SslProtocols.Tls12, null, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, managed: true);
        await Transfer(certificate, SslProtocols.Tls12, null, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, managed: false);
        await Transfer(certificate, SslProtocols.Tls12, [0xC02C], TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384, managed: true);
        await Transfer(certificate, SslProtocols.Tls12, [0xC02C], TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384, managed: false);
    }

    private static async Task Transfer(X509Certificate2 certificate, SslProtocols protocol, ushort[]? serverCiphers, TlsCipherSuite expected, bool managed)
    {
        if (managed && !ManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("This CPU does not have the instructions.");
        }

        ManagedAesGcm.UseForTest(managed);
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            Task<TcpClient> accepted = listener.AcceptTcpClientAsync();
            using var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using TcpClient serverTcp = await accepted;
            var serverOptions = new TlsStreamOptions { CipherSuites = serverCiphers };
            await using var client = new TlsStream(clientTcp.GetStream());
            await using var server = new TlsStream(serverTcp.GetStream(), serverOptions);
            var clientAuth = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = protocol,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            };
            var serverAuth = new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = protocol,
            };
            Task serverTask = server.AuthenticateAsServerAsync(serverAuth);
            await client.AuthenticateAsClientAsync(clientAuth);
            await serverTask;
            Assert.AreEqual(protocol, client.SslProtocol);
            Assert.AreEqual(expected, client.NegotiatedCipherSuite);
            Assert.AreEqual(expected, server.NegotiatedCipherSuite);

            byte[] payload = Random(18000);
            await client.WriteAsync(payload);
            byte[] echoed = await ReadExact(server, payload.Length);
            CollectionAssert.AreEqual(payload, echoed);
            await server.WriteAsync(payload);
            byte[] back = await ReadExact(client, payload.Length);
            CollectionAssert.AreEqual(payload, back);
        }
        finally
        {
            listener.Stop();
            ManagedAesGcm.ResetForTest();
        }
    }

    private static byte[] Protect13(byte[] key, byte[] iv, byte[] plain)
    {
        using var protector = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        byte[] destination = new byte[plain.Length + 64];
        int written = protector.Protect(23, plain, destination);
        return destination[..written];
    }

    private static void RoundTrip13(TlsAeadSuite suite, byte[] key, byte[] iv, byte[] plain)
    {
        using var write = new TlsRecordProtector(suite, key, iv);
        using var read = new TlsRecordProtector(suite, key, iv);
        byte[] record = new byte[plain.Length + 64];
        int written = write.Protect(23, plain, record);
        RecordResult result = read.TryUnprotect(record.AsSpan(0, written));
        Assert.IsTrue(result.Success);
        CollectionAssert.AreEqual(plain, record.AsSpan(result.ContentOffset, result.ContentLength).ToArray());

        record[record.Length / 2] ^= 1;
        using var rejected = new TlsRecordProtector(suite, key, iv);
        RecordResult bad = rejected.TryUnprotect(record.AsSpan(0, written));
        Assert.IsFalse(bad.Success);
        Assert.AreEqual(TlsRecordAlert.BadRecordMac, bad.Alert);
    }

    private static void RoundTrip12(TlsAeadSuite suite, byte[] key, byte[] iv, byte[] plain)
    {
        using var write = TlsRecordProtector.CreateTls12(suite, key, iv);
        using var read = TlsRecordProtector.CreateTls12(suite, key, iv);
        byte[] record = new byte[plain.Length + 64];
        int written = write.Protect(23, plain, record);
        RecordResult result = read.TryUnprotect(record.AsSpan(0, written));
        Assert.IsTrue(result.Success);
        CollectionAssert.AreEqual(plain, record.AsSpan(result.ContentOffset, result.ContentLength).ToArray());
    }

    private static void AssertMatchesPlatform(byte[] key, byte[] nonce, byte[] plain, byte[] aad, byte[] cipher, byte[] tag)
    {
        byte[] expected = new byte[plain.Length];
        byte[] expectedTag = new byte[16];
        using var platform = new AesGcm(key, 16);
        platform.Encrypt(nonce, plain, expected, expectedTag, aad);
        CollectionAssert.AreEqual(expected, cipher);
        CollectionAssert.AreEqual(expectedTag, tag);
    }

    private static void SkipWithoutInstructions()
    {
        if (!ManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("This CPU does not have the instructions.");
        }
    }

    private static IEnumerable<int[]> SplitPoints(int length)
    {
        yield return [length];
        if (length > 0)
        {
            yield return [0, length];
            yield return [length, length];
            yield return [1, length];
            if (length >= 15)
            {
                yield return [15, length];
            }

            if (length >= 16)
            {
                yield return [16, length];
            }

            if (length >= 17)
            {
                yield return [17, length];
            }

            if (length >= 33)
            {
                yield return [1, 15, 16, 17, 31, 32, 33, length];
            }

            if (length >= 64)
            {
                yield return [1, 2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37, 41, 43, 47, 53, 59, 61, 64, length];
            }
        }
    }

    private static async Task<byte[]> ReadExact(System.IO.Stream stream, int count)
    {
        byte[] buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset));
            if (read == 0)
            {
                throw new System.IO.IOException("The stream ended after " + offset + " bytes.");
            }

            offset += read;
        }

        return buffer;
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

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
