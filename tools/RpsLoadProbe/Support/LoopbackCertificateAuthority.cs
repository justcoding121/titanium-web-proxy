using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Titanium.Web.Proxy;

namespace Titanium.Web.Proxy.RpsLoadProbe.Support;

/// <summary>
/// Shared test CA for the load probe. When <see cref="CertDirEnvironmentVariable"/> is set
/// and the directory already contains PFX files, children load the parent-seeded root/leaf
/// so HTTPS/QUIC origin and proxy can trust each other across processes. Otherwise a
/// process-local root is minted (leftover in-proc <c>--serve</c> / unit use).
/// Nothing is persisted or trusted system-wide unless the parent writes a temp dir.
/// </summary>
internal static class LoopbackCertificateAuthority
{
    public const string RootCertificateName = "Titanium RPS LoadProbe Root CA";
    public const string CertDirEnvironmentVariable = "TWP_RPS_CERT_DIR";
    public const string RootPfxFileName = "root.pfx";
    public const string ServerPfxFileName = "server.pfx";
    public const string ClientPfxFileName = "client.pfx";
    public const string RootPemFileName = "root.pem";
    private const string ClientAuthEkuOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthEkuOid = "1.3.6.1.5.5.7.3.1";

    private static readonly Lazy<X509Certificate2> rootCertificate = new(CreateRootCertificate);
    private static readonly Lazy<byte[]> serverCertificateBytes = new(CreateServerCertificateBytes);
    private static readonly Lazy<byte[]> clientCertificateBytes = new(CreateClientCertificateBytes);

    public static X509Certificate2 RootCertificate => rootCertificate.Value;

    public static X509Certificate2 ServerCertificate =>
        X509CertificateLoader.LoadPkcs12(serverCertificateBytes.Value, null, X509KeyStorageFlags.Exportable);

    /// <summary>
    /// Client certificate for the mTLS arms: issued by the same shared root, carrying the
    /// client-authentication EKU the listener's custom-root check requires.
    /// </summary>
    public static X509Certificate2 ClientCertificate =>
        X509CertificateLoader.LoadPkcs12(clientCertificateBytes.Value, null, X509KeyStorageFlags.Exportable);

    /// <summary>
    /// Materialize root + server PFX into a directory and point <see cref="CertDirEnvironmentVariable"/> at it.
    /// Safe to call more than once in the same process; existing files are reused when they are usable
    /// with the current root, including the client-authentication chain the mTLS arm needs.
    /// </summary>
    public static string SeedDirectory(string? directory = null)
    {
        directory = string.IsNullOrWhiteSpace(directory)
            ? Environment.GetEnvironmentVariable(CertDirEnvironmentVariable)
            : directory;
        if (string.IsNullOrWhiteSpace(directory))
            directory = Path.Combine(Path.GetTempPath(), "twp-rps-certs-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(CertDirEnvironmentVariable, directory);

        var rootPath = Path.Combine(directory, RootPfxFileName);
        var serverPath = Path.Combine(directory, ServerPfxFileName);
        var clientPath = Path.Combine(directory, ClientPfxFileName);
        var rootPemPath = Path.Combine(directory, RootPemFileName);

        using var root = LoadOrCreateDirectoryRoot(rootPath);
        var rootPem = new string(PemEncoding.Write("CERTIFICATE", root.RawData));
        if (!File.Exists(rootPemPath) ||
            !string.Equals(File.ReadAllText(rootPemPath), rootPem, StringComparison.Ordinal))
            File.WriteAllText(rootPemPath, rootPem);

        if (!IsPfxLeafForRoot(serverPath, root, ServerAuthEkuOid))
            File.WriteAllBytes(serverPath, CreateServerCertificateBytes(root));
        if (!IsPfxLeafForRoot(clientPath, root, ClientAuthEkuOid))
            File.WriteAllBytes(clientPath, CreateClientCertificateBytes(root));

        return directory;
    }

    public static bool Validate(X509Certificate? certificate)
    {
        if (certificate is null) return false;

        var loaded = certificate as X509Certificate2
                     ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(RootCertificate);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            return chain.Build(loaded);
        }
        finally
        {
            if (!ReferenceEquals(loaded, certificate)) loaded.Dispose();
        }
    }

    private static bool TryReadSharedPfx(string fileName, out byte[] bytes)
    {
        bytes = [];
        var dir = Environment.GetEnvironmentVariable(CertDirEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(dir))
            return false;

        var path = Path.Combine(dir, fileName);
        if (!File.Exists(path))
            return false;

        bytes = File.ReadAllBytes(path);
        return bytes.Length > 0;
    }

    private static byte[] CreateServerCertificateBytes()
    {
        if (TryReadSharedPfx(ServerPfxFileName, out var shared) &&
            TryLoadSharedLeaf(RootCertificate, shared, ServerAuthEkuOid))
            return shared;

        return CreateServerCertificateBytes(RootCertificate);
    }

    private static byte[] CreateServerCertificateBytes(X509Certificate2 root)
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.CertificateManager.RootCertificateName = RootCertificateName;
        proxy.CertificateManager.RootCertificate = root;
        using var cert = proxy.CertificateManager.CreateServerCertificate("localhost").GetAwaiter().GetResult()
                   ?? throw new InvalidOperationException("Could not create the load-probe server certificate.");
        return cert.Export(X509ContentType.Pkcs12);
    }

    /// <summary>
    /// Client certificate signed by the shared root with only the client-authentication EKU. The
    /// listener's custom-root check refuses a certificate with no EKU or with the server EKU, so
    /// this has to be built explicitly rather than reused from the server leaf.
    /// </summary>
    private static byte[] CreateClientCertificateBytes()
    {
        if (TryReadSharedPfx(ClientPfxFileName, out var shared) &&
            TryLoadSharedLeaf(RootCertificate, shared, ClientAuthEkuOid))
            return shared;

        return CreateClientCertificateBytes(RootCertificate);
    }

    private static byte[] CreateClientCertificateBytes(X509Certificate2 root)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=twp-rps-client", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(ClientAuthEkuOid) }, critical: false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var serial = new byte[16];
        RandomNumberGenerator.Fill(serial);
        // Backdate by a minute so a clock skew between the two processes cannot reject the client.
        using var client = request.Create(root, DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddDays(1), serial);
        using var withKey = client.CopyWithPrivateKey(key);
        return withKey.Export(X509ContentType.Pkcs12);
    }

    private static X509Certificate2 CreateRootCertificate()
    {
        if (TryReadSharedPfx(RootPfxFileName, out var shared))
        {
            var cached = X509CertificateLoader.LoadPkcs12(shared, null, X509KeyStorageFlags.Exportable);
            if (IsRootUsableForClientAuth(cached))
                return cached;
            cached.Dispose();
        }

        return CreateSelfSignedRootCertificate();
    }

    /// <summary>
    /// A CA with no EKU restriction, CA:TRUE and keyCertSign/cRLSign so it can sign both the
    /// server leaf (TLS arms) and the client-authentication leaf (mTLS arm). The product maker stamps
    /// serverAuth on the root, which makes a client-auth chain fail with unsuitable certificate purpose.
    /// </summary>
    private static X509Certificate2 CreateSelfSignedRootCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={RootCertificateName}", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        using var root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddYears(10));
        var bytes = root.Export(X509ContentType.Pkcs12);
        return X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 LoadOrCreateDirectoryRoot(string rootPath)
    {
        if (File.Exists(rootPath))
        {
            var shared = File.ReadAllBytes(rootPath);
            if (shared.Length > 0)
            {
                var cached = X509CertificateLoader.LoadPkcs12(shared, null, X509KeyStorageFlags.Exportable);
                if (IsRootUsableForClientAuth(cached))
                    return cached;
                cached.Dispose();
            }
        }

        using var minted = CreateSelfSignedRootCertificate();
        var bytes = minted.Export(X509ContentType.Pkcs12);
        File.WriteAllBytes(rootPath, bytes);
        return X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.Exportable);
    }

    internal static bool IsRootUsableForClientAuth(X509Certificate2 certificate)
    {
        if (!certificate.HasPrivateKey)
            return false;

        var basicConstraints = FindExtension<X509BasicConstraintsExtension>(certificate);
        if (basicConstraints is not { CertificateAuthority: true })
            return false;

        var keyUsage = FindExtension<X509KeyUsageExtension>(certificate);
        if (keyUsage is not null &&
            ((keyUsage.KeyUsages & X509KeyUsageFlags.KeyCertSign) == 0 ||
             (keyUsage.KeyUsages & X509KeyUsageFlags.CrlSign) == 0))
            return false;

        var eku = FindExtension<X509EnhancedKeyUsageExtension>(certificate);
        if (eku is null)
            return true;

        foreach (Oid oid in eku.EnhancedKeyUsages)
        {
            if (oid.Value == ClientAuthEkuOid)
                return true;
        }

        return false;
    }

    private static bool IsPfxLeafForRoot(string path, X509Certificate2 root, string requiredEkuOid)
    {
        if (!File.Exists(path))
            return false;

        var bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0)
            return false;

        return TryLoadSharedLeaf(root, bytes, requiredEkuOid);
    }

    private static bool TryLoadSharedLeaf(X509Certificate2 root, byte[] pfxBytes, string requiredEkuOid)
    {
        var leaf = X509CertificateLoader.LoadPkcs12(pfxBytes, null, X509KeyStorageFlags.Exportable);
        try
        {
            return IsLeafForRoot(root, leaf, requiredEkuOid);
        }
        finally
        {
            leaf.Dispose();
        }
    }

    private static bool IsLeafForRoot(X509Certificate2 root, X509Certificate2 leaf, string requiredEkuOid)
    {
        if (!leaf.HasPrivateKey)
            return false;

        var eku = FindExtension<X509EnhancedKeyUsageExtension>(leaf);
        if (eku is null)
            return false;

        var hasEku = false;
        foreach (Oid oid in eku.EnhancedKeyUsages)
        {
            if (oid.Value == requiredEkuOid)
            {
                hasEku = true;
                break;
            }
        }

        if (!hasEku)
            return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = DateTime.UtcNow;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(requiredEkuOid));
        return chain.Build(leaf);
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
}
