using System;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// Decode and encode rejects the happy-path codec never builds: short buffers, illegal
/// parameters, and empty vectors. Each case is one branch in the handshake readers.
/// </summary>
[TestClass]
public sealed class HandshakeGapTests
{
    [TestMethod]
    public void WritersRejectABufferThatCannotHoldTheMessage()
    {
        var hello = new ClientHelloView(0x0303, new byte[32], [], [0x13, 0x01], [0], default, false);
        Assert.IsFalse(hello.TryWrite([], out _));
        Assert.IsFalse(hello.TryWrite(new byte[4], out _));

        var serverHello = new ServerHelloView(0x0303, new byte[32], [], 0x1301, 0, default, false);
        Assert.IsFalse(serverHello.TryWrite([], out _));
        Assert.IsFalse(serverHello.TryWrite(new byte[4], out _));

        Assert.IsFalse(CertificateView.WriteFramed([], HandshakeType.Certificate, [], [], out _));
        Assert.IsFalse(CertificateView.WriteFramed(new byte[4], HandshakeType.Certificate, [], [1, 2, 3], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteCertificateV12([], [], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteCertificateV12(new byte[4], [1, 2, 3], out _));
        Assert.IsTrue(HandshakeMessages.TryWriteCertificateV12(new byte[16], [], out int certificateWritten));
        Assert.IsTrue(certificateWritten >= 7);

        Assert.IsFalse(HandshakeMessages.TryWriteServerKeyExchangeEcdhe(new byte[64], 0x001D, [], 0x0403, [1], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteServerKeyExchangeEcdhe(new byte[64], 0x001D, new byte[256], 0x0403, [1], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteServerKeyExchangeEcdhe(new byte[4], 0x001D, [0x04], 0x0403, [1, 2], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteClientKeyExchangeEcdhe(new byte[32], [], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteClientKeyExchangeEcdhe(new byte[4], [0x04], out _));

        Assert.IsFalse(HandshakeMessages.TryWriteServerHelloDone([], out _));
        Assert.IsTrue(HandshakeMessages.TryWriteServerHelloDone(new byte[4], out int done));
        Assert.AreEqual(4, done);
        Assert.IsFalse(HandshakeMessages.TryWriteFinishedV12(new byte[32], new byte[11], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteFinishedV12(new byte[4], new byte[12], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteEncryptedExtensions([], [], out _));
        Assert.IsFalse(HandshakeMessages.TryWriteEncryptedExtensions(new byte[4], [0, 0], out _));
    }

    [TestMethod]
    public void ReadersRejectMalformedFlights()
    {
        Assert.IsFalse(HandshakeMessages.TryReadServerHello(Message(HandshakeType.ServerHello, [0x03]), out _, out HandshakeAlert alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerHello(ServerHello(sessionId: 33, compression: 0), out _, out alert));
        Assert.AreEqual(HandshakeAlert.IllegalParameter, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerHello(ServerHello(sessionId: 0, compression: 1), out _, out alert));
        Assert.AreEqual(HandshakeAlert.IllegalParameter, alert);

        Assert.IsFalse(HandshakeMessages.TryReadServerHelloV12(Message(HandshakeType.ClientHello, []), out _, out alert));
        Assert.AreEqual(HandshakeAlert.UnexpectedMessage, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerHelloV12(Message(HandshakeType.ServerHello, [0x03]), out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerHelloV12(ServerHello(sessionId: 0, compression: 1, extensions: false), out _, out alert));
        Assert.AreEqual(HandshakeAlert.IllegalParameter, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerHelloV12(ServerHello(sessionId: 0, compression: 0, trailing: [0x00]), out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);

        Assert.IsFalse(HandshakeMessages.TryReadCertificateV12(Message(HandshakeType.ClientHello, []), out _, out alert));
        Assert.AreEqual(HandshakeAlert.UnexpectedMessage, alert);
        Assert.IsFalse(HandshakeMessages.TryReadCertificateV12(Message(HandshakeType.Certificate, [0x00, 0x00, 0x03, 0x00, 0x00, 0x00]), out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);

        Assert.IsFalse(HandshakeMessages.TryReadServerKeyExchangeEcdhe(Message(HandshakeType.ClientHello, []), out _, out _, out _, out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.UnexpectedMessage, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerKeyExchangeEcdhe(Message(HandshakeType.ServerKeyExchange, []), out _, out _, out _, out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerKeyExchangeEcdhe(Message(HandshakeType.ServerKeyExchange, [0x01]), out _, out _, out _, out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.IllegalParameter, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerKeyExchangeEcdhe(Message(HandshakeType.ServerKeyExchange, [0x03]), out _, out _, out _, out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerKeyExchangeEcdhe(Message(HandshakeType.ServerKeyExchange, [0x03, 0x00, 0x1D, 0x01, 0x04]), out _, out _, out _, out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);

        Assert.IsFalse(HandshakeMessages.TryReadClientKeyExchangeEcdhe(Message(HandshakeType.ClientKeyExchange, [0x00]), out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadServerHelloDone(Message(HandshakeType.ServerHelloDone, [0x00]), out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadFinishedV12(Message(HandshakeType.Finished, new byte[11]), out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);

        Assert.IsFalse(HandshakeMessages.TryReadNewSessionTicketV12(Message(HandshakeType.ClientHello, []), out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.UnexpectedMessage, alert);
        Assert.IsFalse(HandshakeMessages.TryReadNewSessionTicketV12(Message(HandshakeType.NewSessionTicket, [0x00]), out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsTrue(HandshakeMessages.TryReadNewSessionTicketV12(Message(HandshakeType.NewSessionTicket, [0x00, 0x00, 0x00, 0x0A, 0x00, 0x01, 0x22]), out uint lifetime, out ReadOnlySpan<byte> ticket, out alert));
        Assert.AreEqual(10U, lifetime);
        Assert.AreEqual(1, ticket.Length);
        Assert.AreEqual(default, alert);

        Assert.IsFalse(HandshakeMessages.TryReadEncryptedExtensions(Message(HandshakeType.EncryptedExtensions, [0x00]), out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadCertificate(Message(HandshakeType.Certificate, [0x00]), out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadCertificate(CertificateWithDisallowedExtension(), out _, out alert));
        Assert.AreEqual(HandshakeAlert.IllegalParameter, alert);
        Assert.IsFalse(HandshakeMessages.TryReadCertificateRequest(Message(HandshakeType.CertificateRequest, [0x00, 0x00, 0x01, 0xFF]), out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadCertificateVerify(Message(HandshakeType.CertificateVerify, [0x04, 0x03]), out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadFinished(Message(HandshakeType.Finished, new byte[16]), out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadNewSessionTicket(Message(HandshakeType.NewSessionTicket, new byte[13]), out _, out _, out _, out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadEndOfEarlyData(Message(HandshakeType.EndOfEarlyData, [0x00]), out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadCompressedCertificate(Message(HandshakeType.CompressedCertificate, []), out _, out _, out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);
        Assert.IsFalse(HandshakeMessages.TryReadMessageHash(Message(HandshakeType.MessageHash, [0x01]), out _, out alert));
        Assert.AreEqual(HandshakeAlert.DecodeError, alert);

        Assert.IsFalse(HandshakeMessages.TryReadHostName([], out _));
        Assert.IsFalse(HandshakeMessages.TryReadHostName([0x00, 0x03, 0x01, 0x00, 0x00], out _));
        Assert.IsFalse(HandshakeMessages.TryReadHostName([0x00, 0x03, 0x00, 0x00, 0x00], out _));

        var name = new X500DistinguishedName("CN=example");
        byte[] raw = name.RawData;
        int bodyLength = 4 + raw.Length;
        var authorities = new byte[4 + bodyLength];
        authorities[0] = (byte)(ExtensionType.CertificateAuthorities >> 8);
        authorities[1] = (byte)ExtensionType.CertificateAuthorities;
        authorities[2] = (byte)(bodyLength >> 8);
        authorities[3] = (byte)bodyLength;
        authorities[4] = (byte)((2 + raw.Length) >> 8);
        authorities[5] = (byte)(2 + raw.Length);
        authorities[6] = (byte)(raw.Length >> 8);
        authorities[7] = (byte)raw.Length;
        raw.CopyTo(authorities.AsSpan(8));
        string[]? parsed = TlsEngine.ReadCertificateAuthorities(authorities);
        Assert.IsNotNull(parsed);
        Assert.AreEqual(name.Name, parsed[0]);
        Assert.IsNull(TlsEngine.ReadCertificateAuthorities([]));
        Assert.IsNull(TlsEngine.ReadCertificateAuthorities([0x00, 0x2F, 0x00, 0x01, 0x00]));
        Assert.IsNull(TlsEngine.ReadCertificateAuthorities([0x00, 0x2F, 0x00, 0x04, 0x00, 0x02, 0x00, 0x00]));
        Assert.IsNull(TlsEngine.ReadCertificateAuthorities([0x00, 0x2F, 0x00, 0x04, 0x00, 0x02, 0x01, 0x02]));
    }

    private static byte[] Message(HandshakeType type, ReadOnlySpan<byte> body)
    {
        var message = new byte[4 + body.Length];
        message[0] = (byte)type;
        message[1] = (byte)(body.Length >> 16);
        message[2] = (byte)(body.Length >> 8);
        message[3] = (byte)body.Length;
        body.CopyTo(message.AsSpan(4));
        return message;
    }

    private static byte[] ServerHello(int sessionId, byte compression, bool extensions = true, byte[]? trailing = null)
    {
        int tail = trailing?.Length ?? (extensions ? 2 : 0);
        var body = new byte[2 + 32 + 1 + sessionId + 2 + 1 + tail];
        body[0] = 0x03;
        body[1] = 0x03;
        body[2 + 32] = (byte)sessionId;
        int at = 2 + 32 + 1 + sessionId;
        body[at++] = 0x13;
        body[at++] = 0x01;
        body[at++] = compression;
        if (trailing is not null)
        {
            trailing.CopyTo(body.AsSpan(at));
        }

        return Message(HandshakeType.ServerHello, body);
    }

    private static byte[] CertificateWithDisallowedExtension()
    {
        // One certificate byte, then a key_share extension, which a Certificate message may not carry.
        byte[] body =
        [
            0x00,
            0x00, 0x00, 0x0A,
            0x00, 0x00, 0x01, 0xAA,
            0x00, 0x04,
            0x00, 0x33, 0x00, 0x00,
        ];
        return Message(HandshakeType.Certificate, body);
    }
}
