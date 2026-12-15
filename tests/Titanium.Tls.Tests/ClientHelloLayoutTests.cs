using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// The accepted ClientHello is re-sliced from the layout its one parse recorded, rather than parsed and
/// re-validated for every step that needs it.
/// </summary>
[TestClass]
public sealed class ClientHelloLayoutTests
{
    [TestMethod]
    public void AHelloRebuildsFromItsRecordedLayout()
    {
        byte[] message = ClientHelloMessage();
        Assert.IsTrue(HandshakeMessages.TryReadClientHello(message, out ClientHelloView parsed, out ClientHelloLayout layout, out HandshakeAlert alert), alert.ToString());
        Assert.IsTrue(parsed.HasExtensions, "the client hello carries extensions");
        Assert.IsTrue(HandshakeMessages.TryFromLayout(message, layout, out ClientHelloView rebuilt));

        Assert.AreEqual(parsed.LegacyVersion, rebuilt.LegacyVersion);
        Assert.IsTrue(parsed.Random.SequenceEqual(rebuilt.Random));
        Assert.IsTrue(parsed.SessionId.SequenceEqual(rebuilt.SessionId));
        Assert.IsTrue(parsed.CipherSuites.SequenceEqual(rebuilt.CipherSuites));
        Assert.IsTrue(parsed.CompressionMethods.SequenceEqual(rebuilt.CompressionMethods));
        Assert.IsTrue(parsed.Extensions.SequenceEqual(rebuilt.Extensions));
        Assert.AreEqual(parsed.HasExtensions, rebuilt.HasExtensions);
        Assert.IsTrue(rebuilt.Extensions.Length > 0);
    }

    [TestMethod]
    public void AHelloWithoutExtensionsRebuildsAndRejectsATrailingByte()
    {
        byte[] message = BareHello();
        Assert.IsTrue(HandshakeMessages.TryReadClientHello(message, out ClientHelloView parsed, out ClientHelloLayout layout, out HandshakeAlert alert), alert.ToString());
        Assert.IsFalse(parsed.HasExtensions);
        Assert.IsTrue(HandshakeMessages.TryFromLayout(message, layout, out ClientHelloView rebuilt));
        Assert.IsFalse(rebuilt.HasExtensions);
        Assert.IsTrue(rebuilt.Extensions.IsEmpty);
        Assert.IsTrue(parsed.CipherSuites.SequenceEqual(rebuilt.CipherSuites));

        byte[] padded = new byte[message.Length + 1];
        message.CopyTo(padded, 0);
        Assert.IsFalse(HandshakeMessages.TryFromLayout(padded, layout, out _), "a hello with no extension block must not accept trailing bytes");
    }

    [TestMethod]
    public void RebuildingRejectsAShortMessageAndAShortBody()
    {
        byte[] message = ClientHelloMessage();
        Assert.IsTrue(HandshakeMessages.TryReadClientHello(message, out _, out ClientHelloLayout layout, out _));

        Assert.IsFalse(HandshakeMessages.TryFromLayout(message.AsSpan(0, HandshakeFraming.HeaderLength - 1), layout, out _));
        Assert.IsFalse(HandshakeMessages.TryFromLayout(message.AsSpan(0, HandshakeFraming.HeaderLength + 8), layout, out _));
        Assert.IsFalse(HandshakeMessages.TryFromLayout(message.AsSpan(0, message.Length - 1), layout, out _), "a truncated extension block must not rebuild");
    }

    [TestMethod]
    public void AHelloWithExtensionsRejectsALayoutThatClaimsNone()
    {
        byte[] message = ClientHelloMessage();
        Assert.IsTrue(HandshakeMessages.TryReadClientHello(message, out _, out ClientHelloLayout layout, out _));
        var withoutExtensions = new ClientHelloLayout(layout.SessionIdLength, layout.CipherSuitesLength, layout.CompressionLength, 0, false);
        Assert.IsFalse(HandshakeMessages.TryFromLayout(message, withoutExtensions, out _));
    }

    [TestMethod]
    public void AHelloWithoutSignatureAlgorithmsIsRefused()
    {
        using var leaf = ServerHandshakeTests.Certificate();
        byte[] withoutSchemes = WrapRecord(WithoutExtension(ClientHelloMessage(), ExtensionType.SignatureAlgorithms));

        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        server.Advance(withoutSchemes, out _, output);
        Assert.AreEqual(TlsEngineState.WaitClientHelloDecision, server.State, "the trimmed hello must still parse");
        server.Resume(_ => new TlsServerSelection { Certificate = leaf }, output);
        Assert.AreEqual(109, output.Bytes[6], "a hello with no signature_algorithms is missing_extension");
        Assert.AreEqual(TlsEngineState.Closed, server.State);
    }

    [TestMethod]
    public void AHelloWhoseSignatureAlgorithmsVectorIsMalformedIsRefused()
    {
        using var leaf = ServerHandshakeTests.Certificate();
        // A vector16 header that claims three bytes but carries two: unreadable as a scheme list.
        byte[] malformed = WrapRecord(ReplaceExtension(ClientHelloMessage(), ExtensionType.SignatureAlgorithms, [0x00, 0x03, 0x04, 0x03]));

        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        server.Advance(malformed, out _, output);
        Assert.AreEqual(TlsEngineState.WaitClientHelloDecision, server.State, "the malformed list still parses as a hello");
        server.Resume(_ => new TlsServerSelection { Certificate = leaf }, output);
        Assert.AreEqual(50, output.Bytes[6], "an unreadable scheme list is decode_error");
        Assert.AreEqual(TlsEngineState.Closed, server.State);
    }

    /// <summary>One ClientHello message, header included, exactly as a client engine writes it.</summary>
    private static byte[] ClientHelloMessage()
    {
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        var output = new TlsOutput();
        client.Advance([], out _, output);
        byte[] record = output.Bytes.ToArray();
        return record.AsSpan(TlsRecordProtector.HeaderLength).ToArray();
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

    /// <summary>A syntactically complete ClientHello that carries no extension block at all.</summary>
    private static byte[] BareHello()
    {
        const int bodyLength = 2 + 32 + 1 + 2 + 2 + 1 + 1;
        var message = new byte[HandshakeFraming.HeaderLength + bodyLength];
        message[0] = (byte)HandshakeType.ClientHello;
        message[3] = (byte)bodyLength;
        int at = HandshakeFraming.HeaderLength;
        message[at] = 0x03;
        message[at + 1] = 0x03;
        at += 2 + 32;
        message[at] = 0;
        at += 1;
        message[at] = 0;
        message[at + 1] = 2;
        message[at + 2] = 0x13;
        message[at + 3] = 0x01;
        at += 4;
        message[at] = 1;
        message[at + 1] = 0;
        return message;
    }

    /// <summary>Removes one extension from a ClientHello message and rewrites both enclosing lengths.</summary>
    private static byte[] WithoutExtension(byte[] message, ushort type)
    {
        (int at, int total, int extensionsAt, int extensionLength) = LocateExtension(message, type);
        var trimmed = new byte[message.Length - total];
        message.AsSpan(0, at).CopyTo(trimmed);
        message.AsSpan(at + total).CopyTo(trimmed.AsSpan(at));
        int newExtensionLength = extensionLength - total;
        trimmed[extensionsAt] = (byte)(newExtensionLength >> 8);
        trimmed[extensionsAt + 1] = (byte)newExtensionLength;
        int newHandshakeLength = trimmed.Length - HandshakeFraming.HeaderLength;
        trimmed[1] = (byte)(newHandshakeLength >> 16);
        trimmed[2] = (byte)(newHandshakeLength >> 8);
        trimmed[3] = (byte)newHandshakeLength;
        return trimmed;
    }

    /// <summary>Replaces one extension body in a ClientHello message and rewrites both enclosing lengths.</summary>
    private static byte[] ReplaceExtension(byte[] message, ushort type, byte[] body)
    {
        (int at, int total, int extensionsAt, int extensionLength) = LocateExtension(message, type);
        var replaced = new byte[message.Length - total + 4 + body.Length];
        message.AsSpan(0, at).CopyTo(replaced);
        replaced[at] = (byte)(type >> 8);
        replaced[at + 1] = (byte)type;
        replaced[at + 2] = (byte)(body.Length >> 8);
        replaced[at + 3] = (byte)body.Length;
        body.CopyTo(replaced, at + 4);
        message.AsSpan(at + total).CopyTo(replaced.AsSpan(at + 4 + body.Length));
        int newExtensionLength = extensionLength - total + 4 + body.Length;
        replaced[extensionsAt] = (byte)(newExtensionLength >> 8);
        replaced[extensionsAt + 1] = (byte)newExtensionLength;
        int newHandshakeLength = replaced.Length - HandshakeFraming.HeaderLength;
        replaced[1] = (byte)(newHandshakeLength >> 16);
        replaced[2] = (byte)(newHandshakeLength >> 8);
        replaced[3] = (byte)newHandshakeLength;
        return replaced;
    }

    /// <summary>Finds one extension in a ClientHello message and reports where it starts.</summary>
    private static (int At, int Total, int ExtensionsAt, int ExtensionLength) LocateExtension(byte[] message, ushort type)
    {
        int at = HandshakeFraming.HeaderLength + 2 + 32;
        at += 1 + message[at];
        at += 2 + ((message[at] << 8) | message[at + 1]);
        at += 1 + message[at];
        int extensionsAt = at;
        int extensionLength = (message[extensionsAt] << 8) | message[extensionsAt + 1];
        int cursor = extensionsAt + 2;
        int end = cursor + extensionLength;
        while (cursor < end)
        {
            ushort found = (ushort)((message[cursor] << 8) | message[cursor + 1]);
            int length = (message[cursor + 2] << 8) | message[cursor + 3];
            int total = 4 + length;
            if (found == type)
            {
                return (cursor, total, extensionsAt, extensionLength);
            }

            cursor += total;
        }

        throw new InvalidOperationException("The hello does not carry that extension.");
    }
}
