using System;
using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// FIPS 203 known answers from NIST ACVP-Server internalProjection at
/// 975de31eb83d87039ec88934fdc47d8c312b892d, ML-KEM-768 only.
/// </summary>
[TestClass]
public sealed class MlKem768AcvpTests
{
    [TestMethod]
    public void KeyGenerationMatchesNistAcvp()
    {
        int count = 0;
        foreach (JsonElement test in Group("keyGen").EnumerateArray())
        {
            byte[] ek = new byte[ManagedMlKem768.EncapsulationKeyLength];
            byte[] dk = new byte[ManagedMlKem768.DecapsulationKeyLength];
            ManagedMlKem768.Instance.GenerateKeyPair(ek, dk, Hex(test, "d"), Hex(test, "z"));
            Assert.IsTrue(ek.AsSpan().SequenceEqual(Hex(test, "ek")), "tcId " + test.GetProperty("tcId").GetInt32());
            Assert.IsTrue(dk.AsSpan().SequenceEqual(Hex(test, "dk")), "tcId " + test.GetProperty("tcId").GetInt32());
            count++;
        }

        Assert.AreEqual(25, count);
    }

    [TestMethod]
    public void EncapsulationMatchesNistAcvp()
    {
        int count = 0;
        foreach (JsonElement test in Group("encapsulation").EnumerateArray())
        {
            byte[] ciphertext = new byte[ManagedMlKem768.CiphertextLength];
            byte[] secret = new byte[ManagedMlKem768.SharedSecretLength];
            Assert.IsTrue(ManagedMlKem768.Instance.TryEncapsulate(Hex(test, "ek"), Hex(test, "m"), ciphertext, secret), "tcId " + test.GetProperty("tcId").GetInt32());
            Assert.IsTrue(ciphertext.AsSpan().SequenceEqual(Hex(test, "c")), "tcId " + test.GetProperty("tcId").GetInt32());
            Assert.IsTrue(secret.AsSpan().SequenceEqual(Hex(test, "k")), "tcId " + test.GetProperty("tcId").GetInt32());
            count++;
        }

        Assert.AreEqual(25, count);
    }

    [TestMethod]
    public void DecapsulationMatchesNistAcvp()
    {
        int valid = 0;
        int modified = 0;
        foreach (JsonElement test in Group("decapsulation").EnumerateArray())
        {
            byte[] secret = new byte[ManagedMlKem768.SharedSecretLength];
            string reason = test.GetProperty("reason").GetString()!;
            Assert.IsTrue(ManagedMlKem768.Instance.TryDecapsulate(Hex(test, "dk"), Hex(test, "c"), secret), reason + " tcId " + test.GetProperty("tcId").GetInt32());
            Assert.IsTrue(secret.AsSpan().SequenceEqual(Hex(test, "k")), reason + " tcId " + test.GetProperty("tcId").GetInt32());
            if (reason == "valid decapsulation")
            {
                valid++;
            }
            else if (reason == "modified ciphertext")
            {
                modified++;
            }
            else
            {
                Assert.Fail(reason);
            }
        }

        Assert.AreEqual(5, valid);
        Assert.AreEqual(5, modified);
    }

    [TestMethod]
    public void KeyChecksMatchNistAcvp()
    {
        int decapsulation = 0;
        foreach (JsonElement test in Group("decapsulationKeyCheck").EnumerateArray())
        {
            byte[] secret = new byte[ManagedMlKem768.SharedSecretLength];
            byte[] ciphertext = new byte[ManagedMlKem768.CiphertextLength];
            bool opened = ManagedMlKem768.Instance.TryDecapsulate(Hex(test, "dk"), ciphertext, secret);
            Assert.AreEqual(test.GetProperty("testPassed").GetBoolean(), opened, "tcId " + test.GetProperty("tcId").GetInt32());
            decapsulation++;
        }

        int encapsulation = 0;
        foreach (JsonElement test in Group("encapsulationKeyCheck").EnumerateArray())
        {
            byte[] ciphertext = new byte[ManagedMlKem768.CiphertextLength];
            byte[] secret = new byte[ManagedMlKem768.SharedSecretLength];
            bool encapsulated = ManagedMlKem768.Instance.TryEncapsulate(Hex(test, "ek"), ciphertext, secret);
            Assert.AreEqual(test.GetProperty("testPassed").GetBoolean(), encapsulated, "tcId " + test.GetProperty("tcId").GetInt32());
            encapsulation++;
        }

        Assert.AreEqual(10, decapsulation);
        Assert.AreEqual(10, encapsulation);
    }

    private static JsonElement Group(string name)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(FindFixture()));
        return document.RootElement.GetProperty(name).Clone();
    }

    private static byte[] Hex(JsonElement test, string name)
    {
        return Convert.FromHexString(test.GetProperty(name).GetString()!);
    }

    private static string FindFixture()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "tests", "Titanium.Tls.Tests", "Fixtures", "mlkem", "acvp-mlkem768.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        Assert.Fail("acvp-mlkem768.json was not found.");
        return string.Empty;
    }
}
