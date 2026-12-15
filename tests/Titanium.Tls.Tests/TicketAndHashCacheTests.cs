using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// The leaf digest a ticket binds itself to is stored per certificate, and the ticket fields are compared
/// as the bytes they are, so a resumed handshake decodes no temporary strings.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class TicketAndHashCacheTests
{
    [TestMethod]
    public void TheLeafDigestIsHashedOncePerCertificate()
    {
        using var first = ServerHandshakeTests.Certificate();
        using var second = ServerHandshakeTests.Certificate();

        ReadOnlySpan<byte> digest = CertificateKeys.LeafHash(first);
        Assert.AreEqual(32, digest.Length);
        Span<byte> expected = stackalloc byte[32];
        SHA256.HashData(first.RawData, expected);
        Assert.IsTrue(digest.SequenceEqual(expected), "the cached digest must be SHA-256 over the DER encoding");

        ReadOnlySpan<byte> again = CertificateKeys.LeafHash(first);
        Assert.IsTrue(again.SequenceEqual(digest), "a second read must return the same digest");
        Assert.IsTrue(
            Unsafe.AreSame(ref MemoryMarshal.GetReference(digest), ref MemoryMarshal.GetReference(again)),
            "the digest must be cached, not rehashed per ticket");

        ReadOnlySpan<byte> other = CertificateKeys.LeafHash(second);
        Assert.IsFalse(
            Unsafe.AreSame(ref MemoryMarshal.GetReference(digest), ref MemoryMarshal.GetReference(other)),
            "a different certificate must have its own cached digest");
        Assert.IsFalse(other.SequenceEqual(digest));
    }

    [TestMethod]
    public void TheTicketFieldsCompareAsAscii()
    {
        Assert.IsTrue(TlsEngine.AsciiEquals("localhost"u8, "localhost"));
        Assert.IsTrue(TlsEngine.AsciiEquals(ReadOnlySpan<byte>.Empty, string.Empty));
        Assert.IsTrue(TlsEngine.AsciiEquals(ReadOnlySpan<byte>.Empty, null));
        Assert.IsFalse(TlsEngine.AsciiEquals("h2"u8, "http/1.1"));
        Assert.IsFalse(TlsEngine.AsciiEquals("h2"u8, null));
        Assert.IsFalse(TlsEngine.AsciiEquals(ReadOnlySpan<byte>.Empty, "h2"));
        Assert.IsFalse(TlsEngine.AsciiEquals("localhost"u8, "localhos"));
        Assert.IsFalse(TlsEngine.AsciiEquals("localhosX"u8, "localhost"), "a same-length difference must be refused");
        Assert.IsFalse(TlsEngine.AsciiEquals([0xE9], "\u00E9"), "a non-ASCII character never matches a stored byte");
    }

    [TestMethod]
    public void ATicketResumesUnderTheSameLeafAndIsRefusedUnderAnother()
    {
        using var leaf = ServerHandshakeTests.Certificate();
        using var other = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        var cache = new MemoryTlsSessionCache();

        using (HandshakePair primed = Run(leaf, tickets, cache, 1_000))
        {
            Assert.AreEqual(TlsEngineState.Connected, primed.Server.State);
            Assert.IsFalse(primed.Server.IsResumption, "the first handshake must be a full one");
            Assert.IsTrue(cache.TryGet("localhost", "tls", 1_000, out _), "the server must issue a ticket the client can store");
        }

        using (HandshakePair resumed = Run(leaf, tickets, cache, 1_001))
        {
            Assert.AreEqual(TlsEngineState.Connected, resumed.Server.State);
            Assert.IsTrue(resumed.Server.IsResumption, "the stored ticket must resume against the same leaf");
        }

        using (HandshakePair swapped = Run(other, tickets, cache, 1_002))
        {
            Assert.AreEqual(TlsEngineState.Connected, swapped.Server.State, "a refused ticket must fall back to a full handshake");
            Assert.IsFalse(swapped.Server.IsResumption, "a ticket bound to another leaf must be refused");
        }
    }

    [TestMethod]
    public void ATicketWhoseBinderLengthDoesNotMatchTheSuiteIsIllegalParameter()
    {
        using var leaf = ServerHandshakeTests.Certificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        var cache = new MemoryTlsSessionCache();
        using (HandshakePair primed = Run(leaf, tickets, cache, 1_000))
        {
            Assert.AreEqual(TlsEngineState.Connected, primed.Server.State);
        }

        // The stored ticket was issued under SHA-256, so its binder is 32 bytes. Offering only the
        // SHA-384 suite makes the negotiated hash 48 bytes, which the binder length cannot satisfy.
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = 1_001 };
        var helloOutput = new TlsOutput();
        client.Advance([], out _, helloOutput);
        byte[] message = helloOutput.Bytes[TlsRecordProtector.HeaderLength..].ToArray();
        byte[] patched = WrapRecord(WithSingleCipher(message, 0x1302));

        using var server = new TlsEngine(TlsRole.Server) { UnixTimeSeconds = 1_001 };
        var output = new TlsOutput();
        server.Advance(patched, out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = leaf, Tickets = tickets }, output);
        Assert.AreEqual(47, output.Bytes[6], "a binder of the wrong hash length is illegal_parameter");
        Assert.AreEqual(TlsEngineState.Closed, server.State);
    }

    /// <summary>Wraps a handshake message in one cleartext handshake record.</summary>
    private static byte[] WrapRecord(byte[] message)
    {
        var record = new byte[TlsRecordProtector.HeaderLength + message.Length];
        record[0] = 22;
        record[1] = 3;
        record[2] = 1;
        record[3] = (byte)(message.Length >> 8);
        record[4] = (byte)message.Length;
        message.CopyTo(record, TlsRecordProtector.HeaderLength);
        return record;
    }

    /// <summary>Replaces a ClientHello's cipher list with one suite and rewrites the handshake length.</summary>
    private static byte[] WithSingleCipher(byte[] message, ushort cipher)
    {
        int at = HandshakeFraming.HeaderLength + 2 + 32;
        at += 1 + message[at];
        int listLength = (message[at] << 8) | message[at + 1];
        var patched = new byte[message.Length - listLength + 2];
        message.AsSpan(0, at + 1).CopyTo(patched);
        patched[at] = 0;
        patched[at + 1] = 2;
        patched[at + 2] = (byte)(cipher >> 8);
        patched[at + 3] = (byte)cipher;
        message.AsSpan(at + 2 + listLength).CopyTo(patched.AsSpan(at + 4));
        int handshakeLength = patched.Length - HandshakeFraming.HeaderLength;
        patched[1] = (byte)(handshakeLength >> 16);
        patched[2] = (byte)(handshakeLength >> 8);
        patched[3] = (byte)handshakeLength;
        return patched;
    }

    private static HandshakePair Run(System.Security.Cryptography.X509Certificates.X509Certificate2 leaf, MemoryTicketProtector tickets, MemoryTlsSessionCache cache, long clock)
    {
        var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = clock };
        var server = new TlsEngine(TlsRole.Server) { UnixTimeSeconds = clock };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = leaf, Tickets = tickets }, output);
        client.Advance(output.Bytes.ToArray(), out _, output);
        if (client.State == TlsEngineState.WaitCertificateDecision)
        {
            client.Resume(true, output);
        }

        server.Advance(output.Bytes.ToArray(), out _, output);
        if (output.Bytes.Length > 0)
        {
            client.Advance(output.Bytes.ToArray(), out _, output);
        }

        return new HandshakePair(client, server, leaf, ownCertificate: false);
    }
}
