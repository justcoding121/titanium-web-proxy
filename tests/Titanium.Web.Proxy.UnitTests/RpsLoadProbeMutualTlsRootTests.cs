using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
/// The harness CA signs both the server leaf (TLS arms) and the client-auth leaf (mTLS arm).
/// The product root maker stamps serverAuth on the root, which makes a client-auth chain fail
/// with "unsuitable certificate purpose"; these tests pin the harness root as an unrestricted CA
/// and verify that a cached serverAuth-only root is replaced rather than served.
/// </summary>
[TestClass]
public class RpsLoadProbeMutualTlsRootTests
{
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    [TestMethod]
    public void HarnessRootIsUnrestrictedCaWithoutServerAuthOnlyEku()
    {
        var root = LoopbackCertificateAuthority.RootCertificate;

        Assert.IsTrue(root.HasPrivateKey, "The harness root must carry its private key to sign leaves.");
        var basicConstraints = FindExtension<X509BasicConstraintsExtension>(root);
        Assert.IsNotNull(basicConstraints, "The harness root must have a BasicConstraints extension.");
        Assert.IsTrue(basicConstraints!.CertificateAuthority, "The harness root must be a CA.");

        var keyUsage = FindExtension<X509KeyUsageExtension>(root);
        Assert.IsNotNull(keyUsage, "The harness root must have a KeyUsage extension.");
        Assert.IsTrue((keyUsage!.KeyUsages & X509KeyUsageFlags.KeyCertSign) != 0,
            "The harness root must allow keyCertSign.");
        Assert.IsTrue((keyUsage.KeyUsages & X509KeyUsageFlags.CrlSign) != 0,
            "The harness root must allow cRLSign.");

        var eku = FindExtension<X509EnhancedKeyUsageExtension>(root);
        Assert.IsNull(eku,
            "The harness root must not restrict EKU; a serverAuth-only root rejects a client-auth chain.");
        Assert.IsTrue(LoopbackCertificateAuthority.IsRootUsableForClientAuth(root),
            "The harness root must be usable for a client-auth chain.");
    }

    [TestMethod]
    public void HarnessClientCertificateBuildsChainWithClientAuthApplicationPolicy()
    {
        var root = LoopbackCertificateAuthority.RootCertificate;
        using var client = LoopbackCertificateAuthority.ClientCertificate;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = DateTime.UtcNow;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthOid));

        Assert.IsTrue(chain.Build(client), DescribeChainFailure(chain));
    }

    [TestMethod]
    public void SeedDirectoryReplacesCachedServerAuthOnlyRootAndItsLeaves()
    {
        var directory = Path.Combine(Path.GetTempPath(),
            "twp-rps-mtls-root-test-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable(LoopbackCertificateAuthority.CertDirEnvironmentVariable);
        Directory.CreateDirectory(directory);
        try
        {
            var oldRoot = CreateServerAuthOnlyRoot();
            var oldRootBytes = oldRoot.Export(X509ContentType.Pkcs12);
            var oldRootRaw = oldRoot.RawData;
            File.WriteAllBytes(Path.Combine(directory, LoopbackCertificateAuthority.RootPfxFileName), oldRootBytes);
            File.WriteAllText(Path.Combine(directory, LoopbackCertificateAuthority.RootPemFileName),
                new string(PemEncoding.Write("CERTIFICATE", oldRootRaw)));
            File.WriteAllBytes(Path.Combine(directory, LoopbackCertificateAuthority.ClientPfxFileName),
                CreateClientCertificateSignedBy(oldRoot));
            oldRoot.Dispose();

            using var cachedOldRoot = X509CertificateLoader.LoadPkcs12(oldRootBytes, null,
                X509KeyStorageFlags.Exportable);
            Assert.IsFalse(LoopbackCertificateAuthority.IsRootUsableForClientAuth(cachedOldRoot),
                "A serverAuth-only root must be rejected as a client-auth anchor.");

            var seeded = LoopbackCertificateAuthority.SeedDirectory(directory);
            Assert.AreEqual(directory, seeded);

            using var newRoot = X509CertificateLoader.LoadPkcs12(
                File.ReadAllBytes(Path.Combine(directory, LoopbackCertificateAuthority.RootPfxFileName)),
                null, X509KeyStorageFlags.Exportable);
            Assert.AreNotEqual(Convert.ToHexString(oldRootRaw), Convert.ToHexString(newRoot.RawData),
                "The stale serverAuth-only root must be replaced, not served from the shared cache.");
            Assert.IsTrue(LoopbackCertificateAuthority.IsRootUsableForClientAuth(newRoot),
                "The seeded root must support a client-auth chain.");
            Assert.IsNull(FindExtension<X509EnhancedKeyUsageExtension>(newRoot),
                "The seeded root must not restrict EKU.");

            var expectedPem = new string(PemEncoding.Write("CERTIFICATE", newRoot.RawData));
            Assert.AreEqual(expectedPem,
                File.ReadAllText(Path.Combine(directory, LoopbackCertificateAuthority.RootPemFileName)),
                "The PEM trust anchor must be rewritten to the new root.");

            using var client = X509CertificateLoader.LoadPkcs12(
                File.ReadAllBytes(Path.Combine(directory, LoopbackCertificateAuthority.ClientPfxFileName)),
                null, X509KeyStorageFlags.Exportable);
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(newRoot);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.VerificationTime = DateTime.UtcNow;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthOid));
            Assert.IsTrue(chain.Build(client),
                "A client certificate signed by the replaced stale root must be re-minted: " +
                DescribeChainFailure(chain));

            using var server = X509CertificateLoader.LoadPkcs12(
                File.ReadAllBytes(Path.Combine(directory, LoopbackCertificateAuthority.ServerPfxFileName)),
                null, X509KeyStorageFlags.Exportable);
            using var serverChain = new X509Chain();
            serverChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            serverChain.ChainPolicy.CustomTrustStore.Add(newRoot);
            serverChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            serverChain.ChainPolicy.DisableCertificateDownloads = true;
            serverChain.ChainPolicy.VerificationTime = DateTime.UtcNow;
            serverChain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthOid));
            Assert.IsTrue(serverChain.Build(server),
                "The seeded server leaf must still build a server-auth chain: " +
                DescribeChainFailure(serverChain));
        }
        finally
        {
            Environment.SetEnvironmentVariable(LoopbackCertificateAuthority.CertDirEnvironmentVariable, previous);
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // best-effort temp cleanup
            }
        }
    }

    private static X509Certificate2 CreateServerAuthOnlyRoot()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={LoopbackCertificateAuthority.RootCertificateName}", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(ServerAuthOid) }, critical: false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddYears(1));
    }

    private static byte[] CreateClientCertificateSignedBy(X509Certificate2 issuer)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=twp-rps-stale-client", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(ClientAuthOid) }, critical: false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var serial = new byte[16];
        RandomNumberGenerator.Fill(serial);
        using var client = request.Create(issuer, DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddDays(1), serial);
        using var withKey = client.CopyWithPrivateKey(key);
        return withKey.Export(X509ContentType.Pkcs12);
    }

    private static T? FindExtension<T>(X509Certificate2 certificate) where T : X509Extension
    {
        foreach (var extension in certificate.Extensions)
        {
            if (extension is T match)
                return match;
        }

        return null;
    }

    private static string DescribeChainFailure(X509Chain chain)
    {
        var builder = new StringBuilder();
        foreach (var status in chain.ChainStatus)
            builder.Append(status.Status).Append(": ").AppendLine(status.StatusInformation);
        return builder.ToString();
    }
}
