using System;
using System.Buffers;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class HandshakeBurstRssTests
{
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";

    [TestMethod]
    public void LeafIsParsedOnceAndOutlivesTheChain()
    {
        using X509Certificate2 root = Authority("CN=Burst Root");
        using X509Certificate2 intermediate = Issue(root, "CN=Burst Intermediate", ca: true, dns: null, eku: null);
        using X509Certificate2 leaf = Issue(intermediate, "CN=localhost", ca: false, dns: "localhost", eku: ServerAuth);
        var trust = new X509Certificate2Collection(root);
        TlsCertificateCheck check = TlsChainValidator.Evaluate(CertificateList(leaf, intermediate), "localhost", trust, serverCertificate: true);
        Assert.AreEqual(1, OwnedCertificates(check).Length);
        X509Certificate2 parsed = check.DetachLeaf()!;
        X509Chain? chain = check.Chain;
        try
        {
            Assert.AreEqual(SslPolicyErrors.None, check.Errors, ChainStatus(chain));
            Assert.IsNotNull(chain);
            Assert.AreEqual(0, OwnedCertificates(check).Length);
            FieldInfo palField = typeof(X509Chain).GetField("_pal", BindingFlags.Instance | BindingFlags.NonPublic)!;
            object? pal = palField.GetValue(chain);
            Assert.IsNotNull(pal);
            check.Dispose();
            Assert.IsNull(palField.GetValue(chain));
            Assert.AreEqual("localhost", parsed.GetNameInfo(X509NameType.DnsName, false));
        }
        finally
        {
            parsed.Dispose();
        }
    }

    [TestMethod]
    public void EmptyCheckDetachesNothing()
    {
        using TlsCertificateCheck empty = TlsChainValidator.Evaluate([], "localhost", new X509Certificate2Collection(), serverCertificate: true);
        Assert.AreEqual(SslPolicyErrors.RemoteCertificateNotAvailable, empty.Errors);
        Assert.IsNull(empty.DetachLeaf());
    }

    [TestMethod]
    public void RemoteCertificateIsTheHandshakeLeafAndDisposalStaysOnTheEngine()
    {
        X509Certificate2 certificate;
        using (HandshakePair pair = HandshakePair.Run())
        {
            certificate = pair.Client.RemoteCertificate!;
            Assert.IsNotNull(certificate);
            Assert.AreSame(certificate, Field<X509Certificate2>(pair.Client, "_remoteCertificate"));
            Assert.AreSame(certificate, pair.Client.RemoteCertificate);
            Assert.IsNotNull(pair.Client.ServerChain);
            string subject = certificate.Subject;
            pair.Client.ReleaseServerCheck();
            Assert.IsNull(pair.Client.ServerChain);
            Assert.AreEqual(subject, certificate.Subject);
            Assert.AreSame(certificate, pair.Client.RemoteCertificate);
        }

        Assert.ThrowsExactly<CryptographicException>(() => _ = certificate.Subject);
    }

    [TestMethod]
    public void StashIsRentedLazilyAndReturnedWithTheHandshakeScratch()
    {
        using (var idle = new TlsEngine(TlsRole.Client, serverName: "localhost"))
        {
            Assert.AreEqual(0, Field<byte[]>(idle, "_stash").Length);
            Assert.AreEqual(0, Field<byte[]>(idle, "_body").Length);
        }

        byte[] parked = InboundBufferPool.Rent();
        byte[] stash;
        using (var engine = new TlsEngine(TlsRole.Client, serverName: "localhost"))
        {
            engine.Advance([22, 3, 3], out _, new TlsOutput());
            stash = Field<byte[]>(engine, "_stash");
            Assert.AreEqual(InboundBufferPool.BufferLength, stash.Length);
            Assert.AreNotSame(parked, stash);
        }

        byte[] returned = InboundBufferPool.Rent();
        Assert.AreSame(stash, returned);
        InboundBufferPool.Return(returned);
        InboundBufferPool.Return(parked);

        using HandshakePair pair = HandshakePair.Run();
        Assert.AreEqual(0, Field<byte[]>(pair.Client, "_stash").Length);
        Assert.AreEqual(0, Field<byte[]>(pair.Client, "_body").Length);
        Assert.IsNull(Field<object>(pair.Client, "_handshake"));
        Assert.AreEqual(0, Field<byte[]>(pair.Server, "_stash").Length);
        Assert.AreEqual(0, Field<byte[]>(pair.Server, "_body").Length);
        Assert.IsNull(Field<object>(pair.Server, "_handshake"));

        byte[] payload = [9, 8, 7, 6, 5];
        byte[] record = new byte[128];
        int written = pair.Client.ProtectApplication(payload, record);
        pair.Server.Advance(record.AsSpan(0, written), out _, new TlsOutput());
        Assert.AreEqual(InboundBufferPool.BufferLength, Field<byte[]>(pair.Server, "_stash").Length);
        Assert.AreEqual(0, Field<byte[]>(pair.Server, "_body").Length);
        Assert.IsNull(Field<object>(pair.Server, "_handshake"));
        Assert.IsTrue(Field<bool>(pair.Server, "_keepRecordBuffer"));

        byte[] plain = Field<byte[]>(pair.Server, "_plaintext");
        Assert.IsNotNull(plain);
        Assert.AreEqual(1, pair.Server.ReadPlaintext(new byte[1]));
        Assert.AreSame(plain, Field<byte[]>(pair.Server, "_plaintext"));
        Assert.AreEqual(payload.Length - 1, pair.Server.ReadPlaintext(new byte[payload.Length - 1]));
        Assert.IsNull(Field<byte[]>(pair.Server, "_plaintext"));
        Assert.AreEqual(0, plain[0]);
        byte[] again = ArrayPool<byte>.Shared.Rent(TlsRecordProtector.MaxPlaintext);
        Assert.AreSame(plain, again);
        ArrayPool<byte>.Shared.Return(again);
    }

    [TestMethod]
    public void TranscriptAndOutputStartAtOnePage()
    {
        using var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
        byte[] initial = Field<byte[]>(transcript, "_buffer");
        Assert.IsTrue(initial.Length >= 4096);
        transcript.Append(new byte[initial.Length + 8]);
        byte[] grown = Field<byte[]>(transcript, "_buffer");
        Assert.IsTrue(grown.Length >= initial.Length + 8);
        transcript.DropRawBytes();
        Assert.AreEqual(0, Field<byte[]>(transcript, "_buffer").Length);
        transcript.Append(new byte[32]);
        Assert.IsTrue(Field<byte[]>(transcript, "_buffer").Length >= 4096);

        var output = new TlsOutput();
        output.AddBytes(new byte[24]);
        Assert.IsTrue(Field<byte[]>(output, "_bytes").Length >= 4096);
        output.Release();
    }

    private static X509Certificate2[] OwnedCertificates(TlsCertificateCheck check) =>
        Field<X509Certificate2[]>(check, "_certificates");

    private static T Field<T>(object instance, string name)
    {
        FieldInfo? field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, name);
        object? value = field.GetValue(instance);
        return value is null ? default! : (T)value;
    }

    private static string ChainStatus(X509Chain? chain)
    {
        if (chain is null)
        {
            return "no chain";
        }

        var text = new System.Text.StringBuilder();
        foreach (X509ChainStatus status in chain.ChainStatus)
        {
            text.Append(status.Status).Append(' ');
        }

        return text.Length == 0 ? "empty status" : text.ToString();
    }

    private static X509Certificate2 Authority(string subject)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using X509Certificate2 created = request.CreateSelfSigned(NotBefore, NotAfter);
        return Persist(created);
    }

    private static X509Certificate2 Issue(X509Certificate2 issuer, string subject, bool ca, string? dns, string? eku)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (dns is not null)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(dns);
            request.CertificateExtensions.Add(names.Build());
        }

        if (eku is not null)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(eku) }, false));
        }

        using X509Certificate2 issued = request.Create(issuer, NotBefore, NotAfter, [1, 2, 3, 4]);
        using X509Certificate2 withKey = issued.CopyWithPrivateKey(key);
        return Persist(withKey);
    }

    private static X509Certificate2 Persist(X509Certificate2 certificate)
    {
        byte[] pfx = certificate.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
    }

    private static byte[] CertificateList(params X509Certificate2[] certificates)
    {
        var list = new System.Collections.Generic.List<byte>();
        foreach (X509Certificate2 certificate in certificates)
        {
            byte[] der = certificate.RawData;
            list.Add((byte)(der.Length >> 16));
            list.Add((byte)(der.Length >> 8));
            list.Add((byte)der.Length);
            list.AddRange(der);
            list.Add(0);
            list.Add(0);
        }

        return list.ToArray();
    }

    private static readonly DateTimeOffset NotBefore = DateTimeOffset.UtcNow.AddDays(-2);
    private static readonly DateTimeOffset NotAfter = DateTimeOffset.UtcNow.AddYears(1);
}
