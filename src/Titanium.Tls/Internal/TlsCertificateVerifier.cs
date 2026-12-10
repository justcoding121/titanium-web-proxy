using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Titanium.Tls;

/// <summary>
/// Checks a TLS 1.3 CertificateVerify signature. SHA-1 and PKCS#1 v1.5 schemes are rejected.
/// </summary>
internal static class TlsCertificateVerifier
{
    private const int MinimumRsaBits = 2048;
    private const string P256 = "1.2.840.10045.3.1.7";
    private const string P384 = "1.3.132.0.34";
    private const string P521 = "1.3.132.0.35";
    private const string RsaPss = "1.2.840.113549.1.1.10";

    internal static bool Verify(X509Certificate2 certificate, ushort scheme, ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        try
        {
            return scheme switch
            {
                0x0403 => VerifyEcdsa(certificate, content, signature, HashAlgorithmName.SHA256, P256),
                0x0503 => VerifyEcdsa(certificate, content, signature, HashAlgorithmName.SHA384, P384),
                0x0804 => VerifyRsaPss(certificate, content, signature, HashAlgorithmName.SHA256, rsaPssKey: false),
                0x0805 => VerifyRsaPss(certificate, content, signature, HashAlgorithmName.SHA384, rsaPssKey: false),
                0x0806 => VerifyRsaPss(certificate, content, signature, HashAlgorithmName.SHA512, rsaPssKey: false),
                0x0809 => VerifyRsaPss(certificate, content, signature, HashAlgorithmName.SHA256, rsaPssKey: true),
                0x080A => VerifyRsaPss(certificate, content, signature, HashAlgorithmName.SHA384, rsaPssKey: true),
                0x080B => VerifyRsaPss(certificate, content, signature, HashAlgorithmName.SHA512, rsaPssKey: true),
                _ => false,
            };
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool VerifyEcdsa(X509Certificate2 certificate, ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature, HashAlgorithmName hash, string curveOid)
    {
        using ECDsa? key = certificate.GetECDsaPublicKey();
        if (key is null || !string.Equals(key.ExportParameters(false).Curve.Oid.Value, curveOid, StringComparison.Ordinal))
        {
            return false;
        }

        return key.VerifyData(content, signature, hash, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static bool VerifyRsaPss(X509Certificate2 certificate, ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature, HashAlgorithmName hash, bool rsaPssKey)
    {
        bool pssKey = string.Equals(certificate.PublicKey.Oid.Value, RsaPss, StringComparison.Ordinal);
        if (pssKey != rsaPssKey)
        {
            return false;
        }

        using RSA? key = certificate.GetRSAPublicKey();
        if (key is null || key.KeySize < MinimumRsaBits)
        {
            return false;
        }

        return key.VerifyData(content, signature, hash, RSASignaturePadding.Pss);
    }

    /// <summary>
    /// Verifies a TLS 1.2 ServerKeyExchange signature over <c>client_random || server_random || ServerECDHParams</c>.
    /// The scheme family must match both the leaf key and the cipher's authentication family.
    /// </summary>
    internal static bool VerifyTls12(X509Certificate2 certificate, ushort scheme, bool ecdsaSuite, ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (signature.IsEmpty)
        {
            return false;
        }

        try
        {
            bool ecdsaScheme = scheme is 0x0403 or 0x0503 or 0x0603;
            bool rsaScheme = scheme is 0x0804 or 0x0805 or 0x0806 or 0x0401 or 0x0501 or 0x0601;
            if (ecdsaScheme != ecdsaSuite || ecdsaScheme == rsaScheme)
            {
                return false;
            }

            if (ecdsaScheme)
            {
                return scheme switch
                {
                    0x0403 => VerifyEcdsa(certificate, content, signature, HashAlgorithmName.SHA256, P256),
                    0x0503 => VerifyEcdsa(certificate, content, signature, HashAlgorithmName.SHA384, P384),
                    _ => VerifyEcdsa(certificate, content, signature, HashAlgorithmName.SHA512, P521),
                };
            }

            return VerifyTls12Rsa(certificate, scheme, content, signature);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool VerifyTls12Rsa(X509Certificate2 certificate, ushort scheme, ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature)
    {
        using RSA? key = certificate.GetRSAPublicKey();
        if (key is null || key.KeySize < MinimumRsaBits)
        {
            return false;
        }

        bool pssKey = string.Equals(certificate.PublicKey.Oid.Value, RsaPss, StringComparison.Ordinal);
        HashAlgorithmName hash;
        if (scheme is 0x0804 or 0x0401)
        {
            hash = HashAlgorithmName.SHA256;
        }
        else if (scheme is 0x0805 or 0x0501)
        {
            hash = HashAlgorithmName.SHA384;
        }
        else
        {
            hash = HashAlgorithmName.SHA512;
        }

        if (scheme is 0x0804 or 0x0805 or 0x0806)
        {
            if (pssKey)
            {
                return false;
            }

            return key.VerifyData(content, signature, hash, RSASignaturePadding.Pss);
        }

        if (pssKey)
        {
            return false;
        }

        return key.VerifyData(content, signature, hash, RSASignaturePadding.Pkcs1);
    }
}
