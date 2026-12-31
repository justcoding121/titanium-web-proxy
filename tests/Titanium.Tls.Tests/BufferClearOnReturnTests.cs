using System;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class BufferClearOnReturnTests
{
    [TestMethod]
    public void HandshakeReassemblerClearsUsedBytesOnReturn()
    {
        var reassembler = new HandshakeReassembler();
        byte[] message = Message(HandshakeType.ClientHello, 64, 0xA5);
        Assert.IsTrue(reassembler.TryAppend(message, out HandshakeAlert alert));
        Assert.AreEqual(default, alert);
        byte[] buffer = Field<byte[]>(reassembler, "_buffer");
        AssertNonZero(buffer, message.Length);

        reassembler.Return();

        AssertZero(buffer, message.Length);
    }

    [TestMethod]
    public void HandshakeReassemblerClearsUsedBytesWhenGrowing()
    {
        var reassembler = new HandshakeReassembler();
        byte[] first = new byte[64];
        first.AsSpan().Fill(0x77);
        first[0] = (byte)HandshakeType.ClientHello;
        first[1] = 0;
        first[2] = 0x13;
        first[3] = 0x88;
        Assert.IsTrue(reassembler.TryAppend(first, out HandshakeAlert alert));
        Assert.AreEqual(default, alert);
        byte[] old = Field<byte[]>(reassembler, "_buffer");
        AssertNonZero(old, first.Length);

        byte[] rest = new byte[4940];
        rest.AsSpan().Fill(0x33);
        Assert.IsTrue(reassembler.TryAppend(rest, out alert));
        Assert.AreEqual(default, alert);

        AssertZero(old, first.Length);
        reassembler.Return();
    }

    [TestMethod]
    public void TlsOutputClearsEveryWrittenByteOnRelease()
    {
        var output = new TlsOutput();
        byte[] first = new byte[32];
        first.AsSpan().Fill(0xAB);
        output.AddBytes(first);
        byte[] buffer = Field<byte[]>(output, "_bytes");
        output.Clear();
        output.AddBytes([1, 2, 3, 4]);
        AssertNonZero(buffer, first.Length);

        output.Release();

        AssertZero(buffer, first.Length);
    }

    [TestMethod]
    public void TlsOutputClearsUsedBytesWhenGrowing()
    {
        var output = new TlsOutput();
        byte[] first = new byte[3000];
        first.AsSpan().Fill(0x5A);
        output.AddBytes(first);
        byte[] old = Field<byte[]>(output, "_bytes");
        AssertNonZero(old, first.Length);

        byte[] second = new byte[3000];
        second.AsSpan().Fill(0x6B);
        output.AddBytes(second);

        AssertZero(old, first.Length);
        output.Release();
    }

    [TestMethod]
    public void TranscriptStoreClearsUsedBytesOnDrop()
    {
        var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
        byte[] data = new byte[64];
        data.AsSpan().Fill(0xC3);
        transcript.Append(data);
        byte[] buffer = Field<byte[]>(transcript, "_buffer");
        AssertNonZero(buffer, data.Length);

        transcript.DropRawBytes();

        AssertZero(buffer, data.Length);
        transcript.Dispose();
    }

    [TestMethod]
    public void TranscriptStoreClearsUsedBytesOnDispose()
    {
        var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
        byte[] data = new byte[64];
        data.AsSpan().Fill(0xD4);
        transcript.Append(data);
        byte[] buffer = Field<byte[]>(transcript, "_buffer");
        AssertNonZero(buffer, data.Length);

        transcript.Dispose();

        AssertZero(buffer, data.Length);
    }

    [TestMethod]
    public void TranscriptStoreClearsUsedBytesWhenGrowing()
    {
        var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
        byte[] first = new byte[4000];
        first.AsSpan().Fill(0x9D);
        transcript.Append(first);
        byte[] old = Field<byte[]>(transcript, "_buffer");
        AssertNonZero(old, first.Length);

        transcript.Append(new byte[256]);

        AssertZero(old, first.Length);
        transcript.Dispose();
    }

    [TestMethod]
    public void TlsEngineClearsBodyBytesWhenScratchIsReleased()
    {
        TlsEngine client = new(TlsRole.Client, serverName: "localhost");
        var output = new TlsOutput();
        try
        {
            client.Advance([], out _, output);
            using ScriptedServer server = ScriptedServer.Accept(output.Bytes.ToArray());
            client.Advance(server.Flight(), out _, output);
            Assert.AreEqual(TlsEngineState.WaitCertificateDecision, client.State);

            int bodyLength = server.CertificateWireMessage.Length - HandshakeFraming.HeaderLength;
            byte[] body = Field<byte[]>(client, "_body");
            Assert.IsTrue(body.Length >= 4096);
            AssertNonZero(body, bodyLength);

            client.Dispose();

            AssertZero(body, bodyLength);
        }
        finally
        {
            client.Dispose();
        }
    }

    [TestMethod]
    public void TlsEngineClearsBodyBytesWhenGrowing()
    {
        TlsEngine client = new(TlsRole.Client, serverName: "localhost");
        var output = new TlsOutput();
        try
        {
            client.Advance([], out _, output);
            using ScriptedServer server = ScriptedServer.Accept(output.Bytes.ToArray());
            byte[] flight = FlightWithLargeCertificateVerify(server);
            client.Advance(flight, out _, output);
            Assert.AreEqual(TlsEngineState.WaitCertificateDecision, client.State);

            int bodyLength = server.CertificateWireMessage.Length - HandshakeFraming.HeaderLength;
            byte[] oldBody = Field<byte[]>(client, "_body");
            Assert.IsTrue(oldBody.Length >= 4096);
            AssertNonZero(oldBody, bodyLength);

            client.Resume(true, output);

            AssertZero(oldBody, bodyLength);
        }
        finally
        {
            client.Dispose();
        }
    }

    private static byte[] FlightWithLargeCertificateVerify(ScriptedServer server)
    {
        byte[] extensions = [8, 0, 0, 2, 0, 0];
        byte[] certificate = server.CertificateWireMessage;
        const int hugeBody = 6000;
        byte[] huge = new byte[HandshakeFraming.HeaderLength + hugeBody];
        huge[0] = (byte)HandshakeType.CertificateVerify;
        huge[1] = (byte)(hugeBody >> 16);
        huge[2] = (byte)(hugeBody >> 8);
        huge[3] = (byte)(hugeBody & 0xFF);
        huge.AsSpan(HandshakeFraming.HeaderLength).Fill(0x6E);
        byte[] plaintext = new byte[extensions.Length + certificate.Length + huge.Length];
        int offset = 0;
        extensions.CopyTo(plaintext, offset);
        offset += extensions.Length;
        certificate.CopyTo(plaintext, offset);
        offset += certificate.Length;
        huge.CopyTo(plaintext, offset);
        byte[] encrypted = server.EncryptHandshake(plaintext);
        byte[] hello = server.ServerHelloRecord();
        byte[] flight = new byte[hello.Length + 6 + encrypted.Length];
        hello.CopyTo(flight, 0);
        int at = hello.Length;
        flight[at] = 20;
        flight[at + 1] = 3;
        flight[at + 2] = 3;
        flight[at + 4] = 1;
        flight[at + 5] = 1;
        encrypted.CopyTo(flight, at + 6);
        return flight;
    }

    private static byte[] Message(HandshakeType type, int bodyLength, byte fill)
    {
        byte[] message = new byte[HandshakeFraming.HeaderLength + bodyLength];
        message[0] = (byte)type;
        message[1] = (byte)(bodyLength >> 16);
        message[2] = (byte)(bodyLength >> 8);
        message[3] = (byte)bodyLength;
        message.AsSpan(HandshakeFraming.HeaderLength).Fill(fill);
        return message;
    }

    private static T Field<T>(object instance, string name)
    {
        FieldInfo? field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, name);
        object? value = field.GetValue(instance);
        return value is null ? default! : (T)value;
    }

    private static void AssertNonZero(byte[] buffer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (buffer[i] != 0)
            {
                return;
            }
        }

        Assert.Fail("expected the used bytes to hold data before return");
    }

    private static void AssertZero(byte[] buffer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Assert.AreEqual(0, buffer[i], "byte " + i);
        }
    }
}
