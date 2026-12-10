using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class CertificateKeysTests
{
    private static readonly byte[] Content = new byte[130];

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AnExportableEcdsaKeySignsAndTheCertificateVerifies(bool exportable)
    {
        using X509Certificate2 certificate = CreateEcdsa(exportable);
        ECDsa key = CertificateKeys.Ecdsa(certificate)!;
        Assert.IsNotNull(key);
        byte[] signature = key.SignData(Content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        using ECDsa verify = certificate.GetECDsaPublicKey()!;
        Assert.IsTrue(verify.VerifyData(Content, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        Assert.AreSame(key, CertificateKeys.Ecdsa(certificate));
    }

    [TestMethod]
    public void AP384EcdsaKeyKeepsItsCurve()
    {
        using X509Certificate2 certificate = CreateEcdsa(exportable: true, ECCurve.NamedCurves.nistP384);
        ECDsa key = CertificateKeys.Ecdsa(certificate)!;
        Assert.AreEqual("1.3.132.0.34", key.ExportParameters(false).Curve.Oid.Value);
        byte[] signature = key.SignData(Content, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence);
        using ECDsa verify = certificate.GetECDsaPublicKey()!;
        Assert.IsTrue(verify.VerifyData(Content, signature, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AnRsaKeySignsAndTheCertificateVerifies(bool exportable)
    {
        using X509Certificate2 certificate = CreateRsa(exportable);
        RSA key = CertificateKeys.Rsa(certificate)!;
        Assert.IsNotNull(key);
        byte[] signature = key.SignData(Content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        using RSA verify = certificate.GetRSAPublicKey()!;
        Assert.IsTrue(verify.VerifyData(Content, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        Assert.AreSame(key, CertificateKeys.Rsa(certificate));
    }

    [TestMethod]
    public void ACertificateWithoutThatKeyTypeReturnsNull()
    {
        using X509Certificate2 certificate = CreateEcdsa(exportable: true);
        Assert.IsNull(CertificateKeys.Rsa(certificate));
    }

    // A keychain-backed P-256 signature costs about 5.7 ms on macOS and the same key held in process costs about 0.14 ms. The bound is far above the second
    // and far below the first, so it separates the two and does not depend on the machine's speed.
    [TestMethod]
    public void OnMacOsTheCachedEcdsaKeySignsInProcess()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("The keychain signing cost is specific to macOS.");
        }

        using X509Certificate2 certificate = CreateEcdsa(exportable: true);
        ECDsa key = CertificateKeys.Ecdsa(certificate)!;
        for (int i = 0; i < 20; i++)
        {
            key.SignData(Content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }

        const int Signatures = 100;
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < Signatures; i++)
        {
            key.SignData(Content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }

        double microseconds = watch.Elapsed.TotalMicroseconds / Signatures;
        Assert.IsTrue(microseconds < 2500, $"A cached P-256 signature took {microseconds:F0} microseconds.");
    }

    [TestMethod]
    public void OnMacOsTheCachedRsaKeySignsInProcess()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("The keychain signing cost is specific to macOS.");
        }

        using X509Certificate2 certificate = CreateRsa(exportable: true);
        RSA key = CertificateKeys.Rsa(certificate)!;
        for (int i = 0; i < 5; i++)
        {
            key.SignData(Content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }

        const int Signatures = 20;
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < Signatures; i++)
        {
            key.SignData(Content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }

        double microseconds = watch.Elapsed.TotalMicroseconds / Signatures;
        Assert.IsTrue(microseconds < 9000, $"A cached RSA 2048 signature took {microseconds:F0} microseconds.");
    }

    [TestMethod]
    public void OnWindowsTheCachedRsaKeySignsInProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The certificate-provider signing cost is specific to Windows.");
        }

        using X509Certificate2 certificate = CreateRsa(exportable: true);
        RSA key = CertificateKeys.Rsa(certificate)!;
        for (int i = 0; i < 5; i++)
        {
            key.SignData(Content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }

        const int Signatures = 20;
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < Signatures; i++)
        {
            key.SignData(Content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }

        double microseconds = watch.Elapsed.TotalMicroseconds / Signatures;
        Assert.IsTrue(microseconds < 2500, $"A cached RSA 2048 signature took {microseconds:F0} microseconds.");
    }

    private static X509Certificate2 CreateEcdsa(bool exportable, ECCurve? curve = null)
    {
        using ECDsa key = ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, curve is null ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA384);
        return Load(request, exportable);
    }

    private static X509Certificate2 CreateRsa(bool exportable)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return Load(request, exportable);
    }

    private static X509Certificate2 Load(CertificateRequest request, bool exportable)
    {
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, exportable ? X509KeyStorageFlags.Exportable : X509KeyStorageFlags.DefaultKeySet);
    }
}
