using System;
using System.Collections.Generic;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class TlsCommit9STests
{
    [TestMethod]
    public void HandshakeScratchIsRentedAndCanBeReusedAfterReturn()
    {
        var reassembler = new HandshakeReassembler(8192);
        Assert.IsTrue(reassembler.TryAppend(new byte[] { 1, 0, 0, 1, 9 }, out HandshakeAlert alert));
        Assert.AreEqual(default, alert);
        Assert.AreEqual(5, reassembler.Pending);
        reassembler.Return();
        Assert.AreEqual(0, reassembler.Pending);
        Assert.IsTrue(reassembler.TryAppend(new byte[] { 2, 0, 0, 0 }, out alert));
        Assert.AreEqual(default, alert);
        Assert.AreEqual(4, reassembler.Pending);
        reassembler.Return();
    }

    [TestMethod]
    public void EncodedCertificateMessageIsCachedPerCertificate()
    {
        using X509Certificate2 certificate = Leaf();
        MethodInfo? method = typeof(TlsEngine).GetMethod(
            "CertificateMessage",
            BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(X509Certificate2)]);
        Assert.IsNotNull(method);
        byte[] first = (byte[])method.Invoke(null, [certificate])!;
        byte[] second = (byte[])method.Invoke(null, [certificate])!;
        Assert.AreSame(first, second);
        Assert.AreEqual(11, first[0]);
        Assert.IsTrue(first.Length > certificate.RawData.Length);
    }

    [TestMethod]
    public void AnEmptyListAndABrokenCertificateSkipTheCachedChain()
    {
        using TlsCertificateCheck empty = TlsChainValidator.Evaluate([], "localhost", null, serverCertificate: true);
        Assert.AreEqual(SslPolicyErrors.RemoteCertificateNotAvailable, empty.Errors);

        using X509Certificate2 certificate = Leaf();
        byte[] list = CertificateList(certificate.RawData);
        using TlsCertificateCheck first = TlsChainValidator.Evaluate(list, "localhost", new X509Certificate2Collection(certificate), serverCertificate: true, X509RevocationMode.Offline);
        using TlsCertificateCheck online = TlsChainValidator.Evaluate(list, "localhost", null, serverCertificate: true, X509RevocationMode.Online);
        Assert.AreEqual(first.Errors, TlsChainValidator.Evaluate(list, "localhost", new X509Certificate2Collection(certificate), serverCertificate: true, X509RevocationMode.Offline).Errors);

        var broken = new byte[] { 0, 0, 3, 1, 2, 3, 0, 0 };
        using TlsCertificateCheck cached = TlsChainValidator.Evaluate(broken, "localhost", null, serverCertificate: true);
        using TlsCertificateCheck again = TlsChainValidator.Evaluate(broken, "localhost", null, serverCertificate: true);
        Assert.AreNotEqual(SslPolicyErrors.None, cached.Errors);
        Assert.AreEqual(cached.Errors, again.Errors);
    }

    [TestMethod]
    public void ARepeatedChainEvaluationAllocatesFarLessThanTheFirst()
    {
        using X509Certificate2 certificate = Leaf();
        byte[] list = CertificateList(certificate.RawData);
        long before = GC.GetAllocatedBytesForCurrentThread();
        using TlsCertificateCheck first = TlsChainValidator.Evaluate(list, "localhost", null, serverCertificate: true);
        long mid = GC.GetAllocatedBytesForCurrentThread();
        using TlsCertificateCheck second = TlsChainValidator.Evaluate(list, "localhost", null, serverCertificate: true);
        long after = GC.GetAllocatedBytesForCurrentThread();

        long cold = mid - before;
        long warm = after - mid;
        Assert.AreEqual(first.Errors, second.Errors);
        Assert.IsNotNull(first.Chain);
        Assert.IsNull(second.Chain);
        Assert.IsTrue(warm < cold / 2, "warm " + warm + " cold " + cold);
        Assert.IsTrue(warm < 64 * 1024, "warm " + warm);
    }

    [TestMethod]
    public void AChainHitAtTheCacheLimitDoesNotEvictCachedChains()
    {
        using X509Certificate2 certificate = Leaf();
        byte[] target = CertificateList(certificate.RawData);
        using (TlsCertificateCheck _ = TlsChainValidator.Evaluate(target, "localhost", null, serverCertificate: true))
        {
        }

        while (ChainCacheCount() < ChainCacheLimit)
        {
            using X509Certificate2 extra = Leaf();
            using TlsCertificateCheck _ = TlsChainValidator.Evaluate(
                CertificateList(extra.RawData), "localhost", null, serverCertificate: true);
        }

        Assert.AreEqual(ChainCacheLimit, ChainCacheCount());
        using TlsCertificateCheck hit = TlsChainValidator.Evaluate(target, "localhost", null, serverCertificate: true);
        Assert.IsNull(hit.Chain);
        Assert.AreEqual(ChainCacheLimit, ChainCacheCount(), "a cache hit trimmed the cache");
    }

    private static int ChainCacheCount()
    {
        FieldInfo field = typeof(TlsChainValidator).GetField("Cache", BindingFlags.NonPublic | BindingFlags.Static)!;
        object cache = field.GetValue(null)!;
        return (int)cache.GetType().GetProperty("Count")!.GetValue(cache)!;
    }

    [TestMethod]
    public void InsertingPastTheCacheLimitKeepsTheChainsAlreadyKnown()
    {
        // Fill to the limit with distinct chains, then insert one more. Clearing the dictionary on the
        // boundary made every later handshake rebuild, which is what a burst to a single origin does.
        var keys = new List<byte[]>();
        for (int i = 0; i < ChainCacheLimit; i++)
        {
            using X509Certificate2 certificate = Leaf();
            byte[] list = CertificateList(certificate.RawData);
            keys.Add(list);
            using TlsCertificateCheck _ = TlsChainValidator.Evaluate(list, "localhost", null, serverCertificate: true);
        }

        using (X509Certificate2 overflow = Leaf())
        {
            using TlsCertificateCheck _ = TlsChainValidator.Evaluate(
                CertificateList(overflow.RawData), "localhost", null, serverCertificate: true);
        }

        // A chain from the first batch is still remembered: warm, and no chain object on the hit.
        int survivors = 0;
        foreach (byte[] known in keys)
        {
            using TlsCertificateCheck hit = TlsChainValidator.Evaluate(known, "localhost", null, serverCertificate: true);
            if (hit.Chain is null)
            {
                survivors++;
            }
        }

        Assert.AreNotEqual(0, survivors, "every cached chain was discarded when the limit was passed");
    }

    /// <summary>Must match <c>TlsChainValidator.CacheLimit</c>; the limit itself is not part of the contract.</summary>
    private const int ChainCacheLimit = 128;

    [TestMethod]
    public void ACachedChainWhoseLeafWillNotLoadReportsAChainError()
    {
        // A length-prefixed blob that is not a certificate. The first evaluation fails and is cached;
        // the second is served from the cache and still must not throw while reloading the leaf.
        byte[] notACertificate = [0, 0, 3, 1, 2, 3, 0, 0];
        using (TlsCertificateCheck cold = TlsChainValidator.Evaluate(notACertificate, "localhost", null, serverCertificate: true))
        {
            Assert.AreNotEqual(SslPolicyErrors.None, cold.Errors);
            Assert.IsNull(cold.DetachLeaf());
        }

        using TlsCertificateCheck warm = TlsChainValidator.Evaluate(notACertificate, "localhost", null, serverCertificate: true);
        Assert.IsTrue(warm.Errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.IsNull(warm.DetachLeaf());
    }

    [TestMethod]
    public void ACachedListWithNoExtensionsSectionStillReportsTheCachedErrors()
    {
        // A bare DER blob with no trailing extensions vector: the cached path cannot read the leaf,
        // so it must return the errors it remembers instead of throwing.
        using X509Certificate2 certificate = Leaf();
        byte[] der = certificate.RawData;
        byte[] bare = new byte[3 + der.Length];
        bare[0] = (byte)(der.Length >> 16);
        bare[1] = (byte)(der.Length >> 8);
        bare[2] = (byte)der.Length;
        der.CopyTo(bare, 3);

        using (TlsCertificateCheck cold = TlsChainValidator.Evaluate(bare, "localhost", null, serverCertificate: true))
        {
            Assert.AreNotEqual(SslPolicyErrors.None, cold.Errors);
        }

        using TlsCertificateCheck warm = TlsChainValidator.Evaluate(bare, "localhost", null, serverCertificate: true);
        Assert.IsTrue(warm.Errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.IsNull(warm.DetachLeaf());
    }



    private static byte[] CertificateList(byte[] der)
    {
        var list = new byte[3 + der.Length + 2];
        list[0] = (byte)(der.Length >> 16);
        list[1] = (byte)(der.Length >> 8);
        list[2] = (byte)der.Length;
        der.CopyTo(list, 3);
        return list;
    }

    private static X509Certificate2 Leaf()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
