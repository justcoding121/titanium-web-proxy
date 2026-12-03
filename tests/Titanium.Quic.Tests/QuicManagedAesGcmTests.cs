using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ArmAdvSimd = System.Runtime.Intrinsics.Arm.AdvSimd;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;

namespace Titanium.Quic.Tests;

/// <summary>
/// The managed AES-128-GCM on the hardware instructions must agree with the platform cipher on every input, reject what the platform cipher
/// rejects, and stay out of the way when the CPU, the switch or FIPS mode says to use the platform cipher.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicManagedAesGcmTests
{
    [TestCleanup]
    public void Restore() => QuicManagedAesGcm.UseForTest(null);

    // The test cases of the GCM specification (McGrew and Viega), numbers 1 to 4, which NIST SP 800-38D and its validation vectors carry. AES-128.
    [TestMethod]
    public void TheNistGcmTestCasesPass()
    {
        Skip();
        (string Key, string Iv, string Plain, string Aad, string Cipher, string Tag)[] cases =
        [
            ("00000000000000000000000000000000", "000000000000000000000000", string.Empty, string.Empty, string.Empty, "58e2fccefa7e3061367f1d57a4e7455a"),
            ("00000000000000000000000000000000", "000000000000000000000000", "00000000000000000000000000000000", string.Empty, "0388dace60b6a392f328c2b971b2fe78", "ab6e47d42cec13bdf53a67b21257bddf"),
            (
                "feffe9928665731c6d6a8f9467308308",
                "cafebabefacedbaddecaf888",
                "d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b391aafd255",
                string.Empty,
                "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091473f5985",
                "4d5c2af327cd64a62cf35abd2ba6fab4"),
            (
                "feffe9928665731c6d6a8f9467308308",
                "cafebabefacedbaddecaf888",
                "d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b39",
                "feedfacedeadbeeffeedfacedeadbeefabaddad2",
                "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091",
                "5bc94fbc3221a5db94fae95ae7121a47"),
        ];

        foreach ((string key, string iv, string plain, string aad, string cipher, string tag) in cases)
        {
            using QuicManagedAesGcm gcm = QuicManagedAesGcm.Create(Convert.FromHexString(key));
            byte[] nonce = Convert.FromHexString(iv);
            byte[] plaintext = Convert.FromHexString(plain);
            byte[] associated = Convert.FromHexString(aad);
            byte[] sealedCipher = new byte[plaintext.Length];
            byte[] sealedTag = new byte[16];
            gcm.Encrypt(nonce, plaintext, sealedCipher, sealedTag, associated);
            Assert.AreEqual(cipher, Convert.ToHexString(sealedCipher).ToLowerInvariant(), "ciphertext of " + key + " " + plain.Length);
            Assert.AreEqual(tag, Convert.ToHexString(sealedTag).ToLowerInvariant(), "tag of " + key + " " + plain.Length);

            byte[] opened = new byte[plaintext.Length];
            Assert.IsTrue(gcm.Decrypt(nonce, sealedCipher, sealedTag, opened, associated));
            CollectionAssert.AreEqual(plaintext, opened);
        }
    }

    // Wycheproof's AES-GCM vectors for a 128-bit key, a 96-bit nonce and a 128-bit tag, the shape QUIC uses. The valid vectors must seal and open to
    // the listed bytes, and every vector that is not valid must be refused, as the platform cipher refuses it.
    [TestMethod]
    public void TheWycheproofAesGcmVectorsPass()
    {
        Skip();
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(FindFixture("aes_gcm_test.json")));
        int valid = 0;
        int refused = 0;
        foreach (JsonElement group in document.RootElement.GetProperty("testGroups").EnumerateArray())
        {
            if (group.GetProperty("keySize").GetInt32() != 128 || group.GetProperty("ivSize").GetInt32() != 96 || group.GetProperty("tagSize").GetInt32() != 128)
            {
                continue;
            }

            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                string label = "tcId " + test.GetProperty("tcId").GetInt32();
                byte[] key = Convert.FromHexString(test.GetProperty("key").GetString()!);
                byte[] nonce = Convert.FromHexString(test.GetProperty("iv").GetString()!);
                byte[] aad = Convert.FromHexString(test.GetProperty("aad").GetString()!);
                byte[] cipher = Convert.FromHexString(test.GetProperty("ct").GetString()!);
                byte[] tag = Convert.FromHexString(test.GetProperty("tag").GetString()!);
                byte[] message = Convert.FromHexString(test.GetProperty("msg").GetString()!);
                string result = test.GetProperty("result").GetString()!;
                using QuicManagedAesGcm gcm = QuicManagedAesGcm.Create(key);
                byte[] plaintext = new byte[cipher.Length];
                bool opened = gcm.Decrypt(nonce, cipher, tag, plaintext, aad);
                if (result == "valid")
                {
                    Assert.IsTrue(opened, label);
                    CollectionAssert.AreEqual(message, plaintext, label);
                    byte[] sealedCipher = new byte[message.Length];
                    byte[] sealedTag = new byte[16];
                    gcm.Encrypt(nonce, message, sealedCipher, sealedTag, aad);
                    CollectionAssert.AreEqual(cipher, sealedCipher, label);
                    CollectionAssert.AreEqual(tag, sealedTag, label);
                    valid++;
                }
                else if (result == "invalid")
                {
                    Assert.IsFalse(opened, label);
                    CollectionAssert.AreEqual(new byte[cipher.Length], plaintext, label + " leaves no plaintext");
                    refused++;
                }
                else
                {
                    // An acceptable vector may go either way. It must agree with the platform cipher.
                    using var platform = new AesGcm(key, 16);
                    bool platformOpened;
                    try
                    {
                        platform.Decrypt(nonce, cipher, tag, new byte[cipher.Length], aad);
                        platformOpened = true;
                    }
                    catch (AuthenticationTagMismatchException)
                    {
                        platformOpened = false;
                    }

                    Assert.AreEqual(platformOpened, opened, label);
                }
            }
        }

        Assert.IsTrue(valid >= 30, "valid vectors " + valid);
        Assert.IsTrue(refused > 10, "refused vectors " + refused);
    }

    [TestMethod]
    public void TheWideProductMatchesScalarAndALongBufferAgrees()
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            Assert.IsTrue(ArmAes.IsSupported && ArmAdvSimd.IsSupported, "Arm64 must execute AESE and PMULL, not a compiled-only path");
            Assert.IsTrue(QuicManagedAesGcm.IsSupported);
        }
        else
        {
            Skip();
        }

        QuicManagedAesGcm.VerifyWideGhashMatchesScalar();
        var random = new Random(2401);
        foreach (int length in new[] { 64, 65, 128, 1440, 4096 })
        {
            byte[] key = new byte[16];
            byte[] nonce = new byte[12];
            byte[] aad = new byte[21];
            byte[] plaintext = new byte[length];
            random.NextBytes(key);
            random.NextBytes(nonce);
            random.NextBytes(aad);
            random.NextBytes(plaintext);
            using QuicManagedAesGcm managed = QuicManagedAesGcm.Create(key);
            using var platform = new AesGcm(key, 16);
            byte[] expectedCipher = new byte[length];
            byte[] expectedTag = new byte[16];
            platform.Encrypt(nonce, plaintext, expectedCipher, expectedTag, aad);
            byte[] cipher = new byte[length];
            byte[] tag = new byte[16];
            managed.Encrypt(nonce, plaintext, cipher, tag, aad);
            CollectionAssert.AreEqual(expectedCipher, cipher, "cipher " + length);
            CollectionAssert.AreEqual(expectedTag, tag, "tag " + length);
            byte[] opened = (byte[])expectedCipher.Clone();
            Assert.IsTrue(managed.Decrypt(nonce, opened, expectedTag, opened, aad), "open " + length);
            CollectionAssert.AreEqual(plaintext, opened, "plain " + length);
        }
    }

    [TestMethod]
    public void EveryLengthAgreesWithThePlatformCipherBothWays()
    {
        Skip();
        var random = new Random(8419);
        for (int round = 0; round < 4; round++)
        {
            byte[] key = new byte[16];
            random.NextBytes(key);
            using QuicManagedAesGcm managed = QuicManagedAesGcm.Create(key);
            using var platform = new AesGcm(key, 16);
            for (int length = 0; length <= 300; length++)
            {
                int aadLength = (length * 7 + round) % 41;
                byte[] nonce = new byte[12];
                byte[] aad = new byte[aadLength];
                byte[] plaintext = new byte[length];
                random.NextBytes(nonce);
                random.NextBytes(aad);
                random.NextBytes(plaintext);

                byte[] expectedCipher = new byte[length];
                byte[] expectedTag = new byte[16];
                platform.Encrypt(nonce, plaintext, expectedCipher, expectedTag, aad);

                byte[] cipher = new byte[length];
                byte[] tag = new byte[16];
                managed.Encrypt(nonce, plaintext, cipher, tag, aad);
                CollectionAssert.AreEqual(expectedCipher, cipher, "cipher " + length + "/" + aadLength);
                CollectionAssert.AreEqual(expectedTag, tag, "tag " + length + "/" + aadLength);

                byte[] opened = new byte[length];
                Assert.IsTrue(managed.Decrypt(nonce, expectedCipher, expectedTag, opened, aad), "open " + length + "/" + aadLength);
                CollectionAssert.AreEqual(plaintext, opened);

                // A packet the platform cipher sealed opens here, and one sealed here opens there.
                byte[] viaPlatform = new byte[length];
                platform.Decrypt(nonce, cipher, tag, viaPlatform, aad);
                CollectionAssert.AreEqual(plaintext, viaPlatform);

                // In place.
                byte[] inPlace = (byte[])expectedCipher.Clone();
                Assert.IsTrue(managed.Decrypt(nonce, inPlace, expectedTag, inPlace, aad));
                CollectionAssert.AreEqual(plaintext, inPlace);
                byte[] sealedInPlace = (byte[])plaintext.Clone();
                byte[] inPlaceTag = new byte[16];
                managed.Encrypt(nonce, sealedInPlace, sealedInPlace, inPlaceTag, aad);
                CollectionAssert.AreEqual(expectedCipher, sealedInPlace);
                CollectionAssert.AreEqual(expectedTag, inPlaceTag);
            }
        }
    }

    [TestMethod]
    public void AnyChangeToTheTagTheDataTheNonceOrTheAssociatedDataIsRefusedAndClearsThePlaintext()
    {
        Skip();
        byte[] key = new byte[16];
        new Random(77).NextBytes(key);
        using QuicManagedAesGcm gcm = QuicManagedAesGcm.Create(key);
        byte[] nonce = new byte[12];
        byte[] aad = [1, 2, 3, 4, 5, 6, 7];
        byte[] plaintext = new byte[133];
        new Random(78).NextBytes(plaintext);
        byte[] cipher = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        gcm.Encrypt(nonce, plaintext, cipher, tag, aad);

        for (int i = 0; i < tag.Length; i++)
        {
            byte[] bad = (byte[])tag.Clone();
            bad[i] ^= 0x80;
            byte[] output = new byte[cipher.Length];
            Array.Fill(output, (byte)0xAA);
            Assert.IsFalse(gcm.Decrypt(nonce, cipher, bad, output, aad), "tag byte " + i);
            CollectionAssert.AreEqual(new byte[cipher.Length], output);
        }

        for (int i = 0; i < cipher.Length; i += 9)
        {
            byte[] bad = (byte[])cipher.Clone();
            bad[i] ^= 0x01;
            Assert.IsFalse(gcm.Decrypt(nonce, bad, tag, new byte[cipher.Length], aad), "cipher byte " + i);
        }

        byte[] otherNonce = (byte[])nonce.Clone();
        otherNonce[11] ^= 1;
        Assert.IsFalse(gcm.Decrypt(otherNonce, cipher, tag, new byte[cipher.Length], aad));
        Assert.IsFalse(gcm.Decrypt(nonce, cipher, tag, new byte[cipher.Length], aad[..6]));
        Assert.IsFalse(gcm.Decrypt(nonce, cipher, tag, new byte[cipher.Length], []));
        Assert.IsTrue(gcm.Decrypt(nonce, cipher, tag, new byte[cipher.Length], aad));
    }

    [TestMethod]
    public void TheCipherRefusesWrongSizesAndAfterDispose()
    {
        Skip();
        Assert.ThrowsExactly<ArgumentException>(() => QuicManagedAesGcm.Create(new byte[32]));
        Assert.IsNull(QuicManagedAesGcm.TryCreate(new byte[32]));
        QuicManagedAesGcm gcm = QuicManagedAesGcm.Create(new byte[16]);
        Assert.ThrowsExactly<ArgumentException>(() => gcm.Encrypt(new byte[8], new byte[4], new byte[4], new byte[16], []));
        Assert.ThrowsExactly<ArgumentException>(() => gcm.Encrypt(new byte[12], new byte[4], new byte[5], new byte[16], []));
        Assert.ThrowsExactly<ArgumentException>(() => gcm.Encrypt(new byte[12], new byte[4], new byte[4], new byte[12], []));
        gcm.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => gcm.Encrypt(new byte[12], new byte[4], new byte[4], new byte[16], []));
        gcm.Dispose();
    }

    [TestMethod]
    public void ThePolicyFollowsThePlatformDefaultTheSwitchTheCpuAndFips()
    {
        const bool Linux = true;
        const bool Windows = false;
        const bool MacOS = true;

        // Per-platform default when the switch is unset: managed on Linux, platform on Windows, managed on macOS. The platform is passed in, so
        // one machine asserts all three.
        Assert.IsTrue(QuicManagedAesGcm.PolicyAllows(supported: true, null, fipsEnabled: false, managedByDefault: Linux), "Linux unset is managed");
        Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: true, null, fipsEnabled: false, managedByDefault: Windows), "Windows unset is platform");
        Assert.IsTrue(QuicManagedAesGcm.PolicyAllows(supported: true, null, fipsEnabled: false, managedByDefault: MacOS), "macOS unset is managed");

        // Empty, blank and unrecognised values are the same as unset: the platform default.
        foreach (string? value in new string?[] { string.Empty, "  ", "2", "enabled", "y", "maybe" })
        {
            Assert.IsTrue(QuicManagedAesGcm.PolicyAllows(supported: true, value, fipsEnabled: false, managedByDefault: true), $"Linux '{value}' keeps the managed default");
            Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: true, value, fipsEnabled: false, managedByDefault: false), $"non-Linux '{value}' keeps the platform default");
        }

        // The switch on forces managed where the instructions exist and FIPS is off, on every OS including Windows and macOS.
        foreach (string on in new[] { "1", " 1 ", "true", "TRUE", "on", "On", "yes", "YES" })
        {
            Assert.IsTrue(QuicManagedAesGcm.PolicyAllows(supported: true, on, fipsEnabled: false, managedByDefault: Linux), $"Linux '{on}'");
            Assert.IsTrue(QuicManagedAesGcm.PolicyAllows(supported: true, on, fipsEnabled: false, managedByDefault: Windows), $"Windows '{on}' forces managed");
            Assert.IsTrue(QuicManagedAesGcm.PolicyAllows(supported: true, on, fipsEnabled: false, managedByDefault: MacOS), $"macOS '{on}' forces managed");
        }

        // The switch off forces the platform cipher everywhere, including Linux where the default is managed.
        foreach (string off in new[] { "0", " 0 ", "false", "FALSE", "off", "Off", "no", "NO" })
        {
            Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: true, off, fipsEnabled: false, managedByDefault: Linux), $"Linux '{off}' forces platform");
            Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: true, off, fipsEnabled: false, managedByDefault: Windows), $"Windows '{off}'");
            Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: true, off, fipsEnabled: false, managedByDefault: MacOS), $"macOS '{off}'");
        }

        // Unsupported CPU is a hard gate: platform cipher on every OS, with the switch unset, on, off or odd.
        foreach (bool platformManaged in new[] { Linux, Windows, MacOS })
        {
            foreach (string? value in new string?[] { null, string.Empty, "1", "true", "on", "yes", "0", "2" })
            {
                Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: false, value, fipsEnabled: false, managedByDefault: platformManaged),
                    $"no instructions, default={platformManaged}, switch '{value ?? "(unset)"}': the switch cannot turn it on without them");
            }
        }

        // FIPS is checked first and is hard: platform cipher on all three platforms regardless of the platform default and of the switch.
        foreach (bool platformManaged in new[] { Linux, Windows, MacOS })
        {
            foreach (string? value in new string?[] { null, string.Empty, "1", " 1 ", "true", "TRUE", "on", "yes", "0", "off", "2" })
            {
                Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: true, value, fipsEnabled: true, managedByDefault: platformManaged),
                    $"FIPS on, default={platformManaged}, switch '{value ?? "(unset)"}': the platform cipher");
            }
        }

        Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: true, null, fipsEnabled: true, managedByDefault: Linux), "FIPS beats the Linux managed default");
        Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: true, "1", fipsEnabled: true, managedByDefault: Windows), "FIPS beats the switch on Windows");
        Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: true, "1", fipsEnabled: true, managedByDefault: MacOS), "FIPS beats the switch on macOS");
        Assert.IsFalse(QuicManagedAesGcm.PolicyAllows(supported: false, "1", fipsEnabled: true, managedByDefault: Linux));
    }

    [TestMethod]
    public void AProtectorUsesTheManagedCipherOnlyWhenThePolicyAllowsAndEachOpensTheOther()
    {
        Skip();
        byte[] secret = new byte[32];
        new Random(5).NextBytes(secret);
        byte[] header = [0x41, 1, 2, 3, 4, 0, 0];
        byte[] payload = new byte[400];
        new Random(6).NextBytes(payload);

        QuicManagedAesGcm.UseForTest(true);
        using QuicPacketProtector managed = QuicPacketProtector.FromSecret(secret);
        Assert.IsTrue(managed.UsesManagedAead);
        QuicManagedAesGcm.UseForTest(false);
        using QuicPacketProtector platform = QuicPacketProtector.FromSecret(secret);
        Assert.IsFalse(platform.UsesManagedAead, "a policy that says no (the switch not explicitly on, no instructions, or FIPS) builds the platform cipher");

        // The real, unforced policy is per platform with the switch as a two-way override: unset (or unrecognised) is managed on Linux and macOS and
        // the platform cipher on Windows; 1/true/on/yes forces managed and 0/false/off/no forces platform on every OS. The instructions and FIPS
        // stay hard gates, and FIPS is checked first. This holds in a run with the switch unset, with =1 and with =0.
        QuicManagedAesGcm.UseForTest(null);
        string? switchValue = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_AESGCM");
        string? trimmedSwitch = switchValue?.Trim();
        bool switchOn = trimmedSwitch is not null && Array.Exists(["1", "true", "on", "yes"], v => string.Equals(v, trimmedSwitch, StringComparison.OrdinalIgnoreCase));
        bool switchOff = trimmedSwitch is not null && Array.Exists(["0", "false", "off", "no"], v => string.Equals(v, trimmedSwitch, StringComparison.OrdinalIgnoreCase));
        bool platformDefault = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
        bool wantsManaged = switchOn || (!switchOff && platformDefault);
        bool expectManaged = wantsManaged && QuicManagedAesGcm.IsSupported && !Titanium.Tls.FipsEnvironment.IsEnabled();
        using QuicPacketProtector real = QuicPacketProtector.FromSecret(secret);
        Assert.AreEqual(expectManaged, real.UsesManagedAead, $"unforced policy with TITANIUM_MANAGED_AESGCM={(switchValue ?? "(unset)")} on {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
        Assert.AreEqual(QuicManagedAesGcm.ManagedByDefault, platformDefault, "the one place that computes the platform default is Linux and macOS");

        Assert.AreEqual(expectManaged, QuicManagedAesGcm.Enabled);

        foreach (ulong number in new ulong[] { 0, 1, 77, 70000 })
        {
            byte[] fromManaged = Seal(managed, header, number, payload);
            byte[] fromPlatform = Seal(platform, header, number, payload);
            CollectionAssert.AreEqual(fromPlatform, fromManaged, "the same packet, number " + number);
            foreach (QuicPacketProtector opener in new[] { managed, platform })
            {
                byte[] plain = new byte[fromManaged.Length];
                Assert.IsTrue(opener.OpenFrom(fromManaged, 5, number == 0 ? null : number - 1, out ulong decoded, plain, out int length, out _));
                Assert.AreEqual(number & 0xffff, decoded & 0xffff);
                CollectionAssert.AreEqual(payload, plain[..length]);

                byte[] bad = (byte[])fromManaged.Clone();
                bad[^1] ^= 1;
                Assert.IsFalse(opener.OpenFrom(bad, 5, number == 0 ? null : number - 1, out _, plain, out _, out _));
            }
        }
    }

    private static byte[] Seal(QuicPacketProtector protector, byte[] header, ulong number, byte[] payload)
    {
        byte[] packet = new byte[header.Length + payload.Length + 16];
        header.CopyTo(packet, 0);
        packet[0] = 0x41;
        packet[5] = (byte)(number >> 8);
        packet[6] = (byte)number;
        int written = protector.Seal(packet, header.Length, number, payload);
        Assert.AreEqual(packet.Length, written);
        return packet;
    }

    private static void Skip()
    {
        if (!QuicManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("This CPU does not have the instructions.");
        }
    }

    private static string FindFixture(string name)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "tests", "Titanium.Tls.Tests", "Fixtures", "wycheproof", name);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(name);
    }
}
