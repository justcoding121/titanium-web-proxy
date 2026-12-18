using System;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// A detached TLS 1.3 protector keeps the application traffic secret so a post-handshake KeyUpdate can
/// rotate its key without the engine. These tests drive the retention and rotation directly, including
/// the TLS 1.2 and empty-secret refusals and the dispose wipe.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class RecordProtectorKeyUpdateTests
{
    private static byte[] Secret(int length, byte seed)
    {
        byte[] secret = new byte[length];
        for (int i = 0; i < secret.Length; i++)
        {
            secret[i] = (byte)(seed + i * 13);
        }

        return secret;
    }

    [TestMethod]
    public void AttachKeyUpdateState_IgnoresTls12AndEmptySecret()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        byte[] secret = Secret(32, 1);

        using var tls12 = TlsRecordProtector.CreateTls12(TlsAeadSuite.Aes128Gcm, key, new byte[4]);
        tls12.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
        Assert.IsFalse(tls12.TryRotateKey(), "a TLS 1.2 protector keeps its key for the life of the connection");

        using var empty = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        empty.AttachKeyUpdateState(ReadOnlySpan<byte>.Empty, HashAlgorithmName.SHA256);
        Assert.IsFalse(empty.TryRotateKey(), "an empty secret is not retained");

        using var unattached = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        Assert.IsFalse(unattached.TryRotateKey(), "a protector that was never detached has no secret to rotate");
    }

    [TestMethod]
    public void TryRotateKey_DerivesTheNextSecretAndRekeysBothDirections()
    {
        byte[] key = new byte[16];
        key[0] = 7;
        byte[] iv = new byte[12];
        iv[0] = 9;
        byte[] secret = Secret(32, 3);

        using var sender = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var receiver = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        using var stale = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        sender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
        receiver.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
        stale.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);

        byte[] plain = [1, 2, 3, 4, 5];
        byte[] record = new byte[64];
        int before = sender.Protect(23, plain, record);
        Assert.IsTrue(receiver.TryUnprotect(record.AsSpan(0, before)).Success);
        byte[] underOldKey = record.AsSpan(0, before).ToArray();

        Assert.IsTrue(sender.TryRotateKey());
        Assert.IsTrue(receiver.TryRotateKey());
        Assert.AreEqual(0UL, sender.Sequence, "a rotation restarts the record sequence");
        Assert.AreEqual(0UL, receiver.Sequence);

        Assert.IsFalse(receiver.TryUnprotect(underOldKey).Success,
            "a record sealed under the retired key must not verify");

        int after = sender.Protect(23, plain, record);
        Assert.IsTrue(receiver.TryUnprotect(record.AsSpan(0, after)).Success,
            "the rotated receiver must open the rotated sender's record");
        Assert.IsFalse(stale.TryUnprotect(record.AsSpan(0, after)).Success,
            "a receiver that did not rotate must not open the rotated record");
    }

    [TestMethod]
    public void TryRotateKey_HandlesAes256AndSha384()
    {
        byte[] key = new byte[32];
        key[0] = 11;
        byte[] iv = new byte[12];
        iv[0] = 12;
        byte[] secret = Secret(48, 5);

        using var sender = new TlsRecordProtector(TlsAeadSuite.Aes256Gcm, key, iv);
        using var receiver = new TlsRecordProtector(TlsAeadSuite.Aes256Gcm, key, iv);
        sender.AttachKeyUpdateState(secret, HashAlgorithmName.SHA384);
        receiver.AttachKeyUpdateState(secret, HashAlgorithmName.SHA384);

        Assert.IsTrue(sender.TryRotateKey());
        Assert.IsTrue(receiver.TryRotateKey());

        byte[] plain = [9, 8, 7];
        byte[] record = new byte[64];
        int written = sender.Protect(23, plain, record);
        Assert.IsTrue(receiver.TryUnprotect(record.AsSpan(0, written)).Success);
        Assert.IsTrue(record.AsSpan(TlsRecordProtector.HeaderLength, plain.Length).SequenceEqual(plain));
    }

    [TestMethod]
    public void Dispose_ClearsTheRetainedTrafficSecret()
    {
        byte[] key = new byte[16];
        byte[] iv = new byte[12];
        byte[] secret = Secret(32, 7);

        var protector = new TlsRecordProtector(TlsAeadSuite.Aes128Gcm, key, iv);
        protector.AttachKeyUpdateState(secret, HashAlgorithmName.SHA256);
        protector.Dispose();

        Assert.IsFalse(protector.TryRotateKey(),
            "dispose must wipe the retained secret so a later rotation cannot derive a key from it");
    }
}
