using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace Titanium.Tls;

/// <summary>
/// Chain and hostname result for one Certificate message. The stapled OCSP response and the timestamps are copied out and are not checked.
/// </summary>
internal sealed class TlsCertificateCheck : IDisposable
{
    private X509Certificate2[] _certificates;

    internal TlsCertificateCheck(SslPolicyErrors errors, X509Certificate2[] certificates, X509Chain? chain, byte[]? stapledStatus, byte[]? signedTimestamps)
    {
        Errors = errors;
        _certificates = certificates;
        Chain = chain;
        StapledStatus = stapledStatus;
        SignedCertificateTimestamps = signedTimestamps;
    }

    /// <summary>
    /// Hands the leaf to the caller. The check keeps the chain and no longer disposes the leaf.
    /// </summary>
    internal X509Certificate2? DetachLeaf()
    {
        if (_certificates.Length == 0)
        {
            return null;
        }

        X509Certificate2 leaf = _certificates[0];
        _certificates = [];
        return leaf;
    }

    internal SslPolicyErrors Errors { get; }

    internal X509Chain? Chain { get; }

    internal byte[]? StapledStatus { get; }

    internal byte[]? SignedCertificateTimestamps { get; }

    public void Dispose()
    {
        Chain?.Dispose();
        foreach (X509Certificate2 certificate in _certificates)
        {
            certificate.Dispose();
        }
    }
}

/// <summary>
/// Builds an <see cref="X509Chain"/> the way <c>SslStream</c> does and reports <see cref="SslPolicyErrors"/>.
/// A stapled status is not passed to the chain. <see cref="X509Chain"/> cannot consume one.
/// </summary>
internal static class TlsChainValidator
{
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2";

    private const int CacheLimit = 128;

    /// <summary>Entries kept after a trim. Below <see cref="CacheLimit"/> so one insert cannot need another trim.</summary>
    private const int CacheLowWater = CacheLimit * 3 / 4;

    private static readonly ConcurrentDictionary<ChainCacheKey, Lazy<SslPolicyErrors>> Cache = new();

    /// <summary>
    /// Makes room before an insert. Evicting a few entries keeps chains to recently seen origins warm,
    /// while clearing the whole dictionary made every handshake in the burst that triggered it rebuild
    /// its chain, and those rebuilds refilled the dictionary straight back to the limit.
    /// Eviction follows dictionary order, not recency: chains are small and the next burst to the same
    /// origin repopulates the entry on its first handshake.
    /// </summary>
    private static void TrimCache()
    {
        int excess = Cache.Count - CacheLowWater;
        if (excess <= 0)
        {
            return;
        }

        foreach (ChainCacheKey stale in Cache.Keys)
        {
            if (excess-- <= 0)
            {
                return;
            }

            Cache.TryRemove(stale, out _);
        }
    }

    internal static TlsCertificateCheck Evaluate(ReadOnlySpan<byte> certificateList, string? targetHost, X509Certificate2Collection? trustAnchors, bool serverCertificate, X509RevocationMode revocationMode = X509RevocationMode.NoCheck)
    {
        // Online revocation changes, and an empty list has nothing to remember.
        // A burst of handshakes to one origin otherwise builds a full chain on every connection.
        if (revocationMode == X509RevocationMode.Online || certificateList.IsEmpty)
        {
            return EvaluateUncached(certificateList, targetHost, trustAnchors, serverCertificate, revocationMode);
        }

        if (Cache.Count >= CacheLimit)
        {
            TrimCache();
        }

        ChainCacheKey key = KeyFor(certificateList, targetHost, trustAnchors, serverCertificate, revocationMode);
        if (Cache.TryGetValue(key, out Lazy<SslPolicyErrors>? cached))
        {
            return FromCached(cached.Value, certificateList);
        }

        byte[] ownedBytes = certificateList.ToArray();
        var slot = new TlsCertificateCheck?[1];
        var created = new Lazy<SslPolicyErrors>(() =>
        {
            TlsCertificateCheck built = EvaluateUncached(ownedBytes, targetHost, trustAnchors, serverCertificate, revocationMode);
            slot[0] = built;
            return built.Errors;
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        Lazy<SslPolicyErrors> stored = Cache.GetOrAdd(key, created);
        if (!ReferenceEquals(stored, created))
        {
            return FromCached(stored.Value, certificateList);
        }

        SslPolicyErrors errors = stored.Value;
        TlsCertificateCheck? owned = slot[0];
        slot[0] = null;
        return owned ?? FromCached(errors, certificateList);
    }

    private static TlsCertificateCheck EvaluateUncached(ReadOnlySpan<byte> certificateList, string? targetHost, X509Certificate2Collection? trustAnchors, bool serverCertificate, X509RevocationMode revocationMode = X509RevocationMode.NoCheck)
    {
        if (!TryReadCertificates(certificateList, out X509Certificate2[] certificates, out byte[]? stapled, out byte[]? timestamps))
        {
            return LeafOnly(SslPolicyErrors.RemoteCertificateChainErrors, certificates, stapled, timestamps);
        }

        if (certificates.Length == 0)
        {
            return new TlsCertificateCheck(SslPolicyErrors.RemoteCertificateNotAvailable, certificates, null, stapled, timestamps);
        }

        var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = revocationMode;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(serverCertificate ? ServerAuth : ClientAuth));
        if (trustAnchors is not null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(trustAnchors);
        }

        for (int i = 1; i < certificates.Length; i++)
        {
            chain.ChainPolicy.ExtraStore.Add(certificates[i]);
        }

        bool built = false;
        SslPolicyErrors errors;
        using (new IntermediateCertificates(certificates, chain))
        {
            CryptoExecutionPolicy.Run(CryptoExecutionPolicy.Revocation(revocationMode == X509RevocationMode.Online), () => built = chain.Build(certificates[0]));
            errors = built ? SslPolicyErrors.None : SslPolicyErrors.RemoteCertificateChainErrors;
            if (!HostMatches(certificates[0], targetHost))
            {
                errors |= SslPolicyErrors.RemoteCertificateNameMismatch;
            }
        }

        return new TlsCertificateCheck(errors, [certificates[0]], chain, stapled, timestamps);
    }

    private static TlsCertificateCheck FromCached(SslPolicyErrors errors, ReadOnlySpan<byte> certificateList)
    {
        if (!TryReadFirst(certificateList, out ReadOnlySpan<byte> encoded, out ReadOnlySpan<byte> extensions))
        {
            return new TlsCertificateCheck(errors, [], null, null, null);
        }

        X509Certificate2 leaf;
        try
        {
            leaf = X509CertificateLoader.LoadCertificate(encoded);
        }
        catch (CryptographicException)
        {
            return new TlsCertificateCheck(errors | SslPolicyErrors.RemoteCertificateChainErrors, [], null, null, null);
        }

        return new TlsCertificateCheck(errors, [leaf], null, CopyExtension(extensions, ExtensionType.StatusRequest), CopyExtension(extensions, ExtensionType.SignedCertificateTimestamp));
    }

    private static bool TryReadFirst(ReadOnlySpan<byte> list, out ReadOnlySpan<byte> encoded, out ReadOnlySpan<byte> extensions)
    {
        encoded = default;
        extensions = default;
        var reader = new TlsReader(list);
        return reader.TryReadVector24(out encoded) && !encoded.IsEmpty && reader.TryReadVector16(out extensions);
    }

    private static ChainCacheKey KeyFor(ReadOnlySpan<byte> certificateList, string? targetHost, X509Certificate2Collection? trustAnchors, bool serverCertificate, X509RevocationMode revocationMode)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(certificateList);
        Span<byte> flags = stackalloc byte[2];
        flags[0] = (byte)(serverCertificate ? 1 : 0);
        flags[1] = (byte)revocationMode;
        hash.AppendData(flags);
        if (trustAnchors is not null)
        {
            Span<byte> thumb = stackalloc byte[80];
            foreach (X509Certificate2 anchor in trustAnchors)
            {
                int written = Encoding.ASCII.GetBytes(anchor.Thumbprint, thumb);
                hash.AppendData(thumb[..written]);
            }
        }

        Span<byte> digest = stackalloc byte[32];
        hash.GetHashAndReset(digest);
        return new ChainCacheKey(
            BinaryPrimitives.ReadUInt64LittleEndian(digest),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]),
            targetHost ?? string.Empty,
            serverCertificate,
            revocationMode);
    }

    private readonly record struct ChainCacheKey(ulong High, ulong Low, string Host, bool ServerCertificate, X509RevocationMode Revocation);

    private static TlsCertificateCheck LeafOnly(SslPolicyErrors errors, X509Certificate2[] certificates, byte[]? stapled, byte[]? timestamps)
    {
        using (new IntermediateCertificates(certificates))
        {
            X509Certificate2[] owned = certificates.Length == 0 ? certificates : [certificates[0]];
            return new TlsCertificateCheck(errors, owned, null, stapled, timestamps);
        }
    }

    /// <summary>Disposes every certificate after the leaf. The leaf stays with the check.</summary>
    private readonly struct IntermediateCertificates : IDisposable
    {
        private readonly X509Certificate2[] _certificates;
        private readonly X509Chain? _chain;

        internal IntermediateCertificates(X509Certificate2[] certificates, X509Chain? chain = null)
        {
            _certificates = certificates;
            _chain = chain;
        }

        public void Dispose()
        {
            // The chain has its own copies of the built path. Drop the inputs before disposing them.
            _chain?.ChainPolicy.ExtraStore.Clear();
            for (int i = 1; i < _certificates.Length; i++)
            {
                _certificates[i].Dispose();
            }
        }
    }

    internal static TlsCertificateCheck EvaluateTls12(ReadOnlySpan<byte> certificateList, string? targetHost, X509Certificate2Collection? trustAnchors, X509RevocationMode revocationMode = X509RevocationMode.NoCheck)
    {
        if (!TryWrapTls12List(certificateList, out byte[]? wrapped))
        {
            return new TlsCertificateCheck(SslPolicyErrors.RemoteCertificateChainErrors, [], null, null, null);
        }

        return Evaluate(wrapped, targetHost, trustAnchors, serverCertificate: true, revocationMode);
    }

    private static bool TryWrapTls12List(ReadOnlySpan<byte> certificateList, out byte[]? wrapped)
    {
        wrapped = null;
        int size = 0;
        int count = 0;
        TlsReader measure = new(certificateList);
        while (measure.Remaining > 0)
        {
            count++;
            if (count > HandshakeMessages.MaxCertificateEntries || !measure.TryReadVector24(out ReadOnlySpan<byte> encoded) || encoded.IsEmpty)
            {
                return false;
            }

            size += 3 + encoded.Length + 2;
        }

        if (count == 0)
        {
            wrapped = [];
            return true;
        }

        wrapped = new byte[size];
        TlsReader reader = new(certificateList);
        int offset = 0;
        while (reader.Remaining > 0)
        {
            reader.TryReadVector24(out ReadOnlySpan<byte> encoded);
            wrapped[offset] = (byte)(encoded.Length >> 16);
            wrapped[offset + 1] = (byte)(encoded.Length >> 8);
            wrapped[offset + 2] = (byte)encoded.Length;
            encoded.CopyTo(wrapped.AsSpan(offset + 3));
            offset += 3 + encoded.Length + 2;
        }

        return true;
    }

    private static bool HostMatches(X509Certificate2 certificate, string? targetHost)
    {
        if (string.IsNullOrEmpty(targetHost))
        {
            return true;
        }

        return certificate.MatchesHostname(targetHost, allowWildcards: true, allowCommonName: true);
    }

    private static bool TryReadCertificates(ReadOnlySpan<byte> list, out X509Certificate2[] certificates, out byte[]? stapledStatus, out byte[]? signedTimestamps)
    {
        var loaded = new List<X509Certificate2>();
        stapledStatus = null;
        signedTimestamps = null;
        TlsReader reader = new(list);
        bool first = true;
        int count = 0;
        while (reader.Remaining > 0)
        {
            count++;
            if (count > HandshakeMessages.MaxCertificateEntries)
            {
                certificates = loaded.ToArray();
                return false;
            }

            if (!reader.TryReadVector24(out ReadOnlySpan<byte> encoded) || encoded.IsEmpty || !reader.TryReadVector16(out ReadOnlySpan<byte> extensions))
            {
                certificates = loaded.ToArray();
                return false;
            }

            try
            {
                loaded.Add(X509CertificateLoader.LoadCertificate(encoded));
            }
            catch (CryptographicException)
            {
                certificates = loaded.ToArray();
                return false;
            }

            if (first)
            {
                stapledStatus = CopyExtension(extensions, ExtensionType.StatusRequest);
                signedTimestamps = CopyExtension(extensions, ExtensionType.SignedCertificateTimestamp);
                first = false;
            }
        }

        certificates = loaded.ToArray();
        return true;
    }

    private static byte[]? CopyExtension(ReadOnlySpan<byte> extensions, ushort type)
    {
        TlsReader reader = new(extensions);
        while (reader.Remaining > 0)
        {
            if (!reader.TryReadUInt16(out ushort found) || !reader.TryReadVector16(out ReadOnlySpan<byte> body))
            {
                return null;
            }

            if (found == type)
            {
                return body.ToArray();
            }
        }

        return null;
    }
}
