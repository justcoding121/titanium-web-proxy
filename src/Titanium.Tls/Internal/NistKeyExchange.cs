using System;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// NIST ECDHE. On Windows, P-256 runs on the constant-time managed implementation
/// (<see cref="ManagedP256"/>) unless FIPS-approved-only mode is active. On Linux and macOS the
/// platform <see cref="ECDiffieHellman"/> provider is used because its native P-256 implementation
/// is faster. P-384 always uses the platform implementation.
/// </summary>
internal sealed class NistKeyExchange : IKeyExchangeGroup
{
    private readonly ECCurveNamed _curve;

    internal NistKeyExchange(NamedGroup group, ECCurveNamed curve)
    {
        Group = group;
        _curve = curve;
    }

    public NamedGroup Group { get; }

    public int PublicKeyLength => FieldSize * 2 + 1;

    public int SharedSecretLength => FieldSize;

    private int FieldSize => _curve == ECCurveNamed.P256 ? 32 : 48;

    private bool UseManaged => OperatingSystem.IsWindows() && _curve == ECCurveNamed.P256 && !FipsEnvironment.IsEnabled();

    public IPrivateKeyShare GenerateKeyShare(IEntropySource entropy)
    {
        ArgumentNullException.ThrowIfNull(entropy);
        return UseManaged
            ? new ManagedP256PrivateShare(entropy)
            : new NistPrivateShare(Curve(), FieldSize);
    }

    public bool TryEncapsulate(ReadOnlySpan<byte> clientShare, IEntropySource entropy, Span<byte> serverShare, Span<byte> secret, out int serverWritten, out int secretWritten)
    {
        ArgumentNullException.ThrowIfNull(entropy);
        serverWritten = 0;
        secretWritten = 0;
        if (clientShare.Length != PublicKeyLength || serverShare.Length < PublicKeyLength || secret.Length < SharedSecretLength)
        {
            return false;
        }

        return UseManaged
            ? TryEncapsulateManaged(clientShare, entropy, serverShare, secret, out serverWritten, out secretWritten)
            : TryEncapsulatePlatform(clientShare, entropy, serverShare, secret, out serverWritten, out secretWritten);
    }

    internal static bool TryEncapsulateManaged(ReadOnlySpan<byte> clientShare, IEntropySource entropy, Span<byte> serverShare, Span<byte> secret, out int serverWritten, out int secretWritten)
    {
        serverWritten = 0;
        secretWritten = 0;
        if (clientShare.Length != ManagedP256.PublicKeySize || serverShare.Length < ManagedP256.PublicKeySize || secret.Length < ManagedP256.FieldSize)
        {
            return false;
        }

        Span<byte> scalar = stackalloc byte[ManagedP256.FieldSize];
        try
        {
            FillManagedScalar(entropy, scalar);
            if (!ManagedP256.TryAgree(scalar, clientShare, secret))
            {
                secret[..ManagedP256.FieldSize].Clear();
                serverShare[..ManagedP256.PublicKeySize].Clear();
                return false;
            }

            ManagedP256.PublicKey(scalar, serverShare);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scalar);
        }

        serverWritten = ManagedP256.PublicKeySize;
        secretWritten = ManagedP256.FieldSize;
        return true;
    }

    internal IPrivateKeyShare Import(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uncompressedPublic)
    {
        return UseManaged
            ? new ManagedP256PrivateShare(scalar, uncompressedPublic)
            : new NistPrivateShare(Curve(), FieldSize, scalar, uncompressedPublic);
    }

    private bool TryEncapsulatePlatform(ReadOnlySpan<byte> clientShare, IEntropySource entropy, Span<byte> serverShare, Span<byte> secret, out int serverWritten, out int secretWritten)
    {
        serverWritten = 0;
        secretWritten = 0;
        using IPrivateKeyShare share = GenerateKeyShare(entropy);
        share.WritePublicKey(serverShare[..PublicKeyLength]);
        if (!share.TryComputeSharedSecret(clientShare, secret, out int written))
        {
            return false;
        }

        serverWritten = PublicKeyLength;
        secretWritten = written;
        return true;
    }

    private static void FillManagedScalar(IEntropySource entropy, Span<byte> destination)
    {
        // Rejection sampling: draw 32 bytes until the value is in [1, n-1].
        Span<byte> candidate = stackalloc byte[ManagedP256.FieldSize];
        while (true)
        {
            entropy.Fill(candidate);
            if (ManagedP256.IsValidScalar(candidate))
            {
                candidate.CopyTo(destination);
                CryptographicOperations.ZeroMemory(candidate);
                return;
            }
        }
    }

    private ECCurve Curve()
    {
        return _curve == ECCurveNamed.P256 ? ECCurve.NamedCurves.nistP256 : ECCurve.NamedCurves.nistP384;
    }

    internal sealed class ManagedP256PrivateShare : IPrivateKeyShare
    {
        private readonly SecretBuffer _scalar = new(ManagedP256.FieldSize);
        private readonly byte[] _public = new byte[ManagedP256.PublicKeySize];
        private bool _disposed;

        internal ManagedP256PrivateShare(IEntropySource entropy)
        {
            FillManagedScalar(entropy, _scalar.Span);
            ManagedP256.PublicKey(_scalar.Span, _public);
        }

        internal ManagedP256PrivateShare(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uncompressedPublic)
        {
            if (scalar.Length != ManagedP256.FieldSize || uncompressedPublic.Length != ManagedP256.PublicKeySize)
            {
                throw new ArgumentException("The NIST private key and public point have the wrong length.");
            }

            scalar.CopyTo(_scalar.Span);
            uncompressedPublic.CopyTo(_public);
        }

        public void WritePublicKey(Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _public.CopyTo(destination);
        }

        public bool TryComputeSharedSecret(ReadOnlySpan<byte> peerShare, Span<byte> secret, out int written)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            written = 0;
            if (peerShare.Length != ManagedP256.PublicKeySize || secret.Length < ManagedP256.FieldSize)
            {
                return false;
            }

            Span<byte> scalar = stackalloc byte[ManagedP256.FieldSize];
            _scalar.Span.CopyTo(scalar);
            try
            {
                if (!ManagedP256.TryAgree(scalar, peerShare, secret))
                {
                    return false;
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(scalar);
            }

            written = ManagedP256.FieldSize;
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _scalar.Dispose();
            CryptographicOperations.ZeroMemory(_public);
        }
    }

    private sealed class NistPrivateShare : IPrivateKeyShare
    {
        private readonly ECCurve _curve;
        private readonly int _fieldSize;
        private readonly byte[] _public;
        private ECDiffieHellman? _key;

        internal NistPrivateShare(ECCurve curve, int fieldSize)
        {
            _curve = curve;
            _fieldSize = fieldSize;
            _key = ECDiffieHellman.Create(curve);
            ECParameters parameters = _key.ExportParameters(includePrivateParameters: false);
            _public = new byte[(fieldSize * 2) + 1];
            _public[0] = 0x04;
            CopyCoordinate(parameters.Q.X, _public.AsSpan(1, fieldSize));
            CopyCoordinate(parameters.Q.Y, _public.AsSpan(1 + fieldSize, fieldSize));
        }

        internal NistPrivateShare(ECCurve curve, int fieldSize, ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uncompressedPublic)
        {
            if (uncompressedPublic.Length != (fieldSize * 2) + 1 || uncompressedPublic[0] != 0x04 || scalar.Length != fieldSize)
            {
                throw new ArgumentException("The NIST private key and public point have the wrong length.");
            }

            _curve = curve;
            _fieldSize = fieldSize;
            _public = uncompressedPublic.ToArray();
            ECParameters parameters = new()
            {
                Curve = curve,
                D = scalar.ToArray(),
                Q = new ECPoint
                {
                    X = uncompressedPublic.Slice(1, fieldSize).ToArray(),
                    Y = uncompressedPublic.Slice(1 + fieldSize, fieldSize).ToArray(),
                },
            };
            _key = ECDiffieHellman.Create(parameters);
        }

        public void WritePublicKey(Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(_key is null, this);
            _public.CopyTo(destination);
        }

        public bool TryComputeSharedSecret(ReadOnlySpan<byte> peerShare, Span<byte> secret, out int written)
        {
            ObjectDisposedException.ThrowIf(_key is null, this);
            written = 0;
            if (peerShare.Length != _public.Length || peerShare[0] != 0x04 || secret.Length < _fieldSize)
            {
                return false;
            }

            byte[] x = peerShare.Slice(1, _fieldSize).ToArray();
            byte[] y = peerShare.Slice(1 + _fieldSize, _fieldSize).ToArray();
            try
            {
                ECParameters peer = new()
                {
                    Curve = _curve,
                    Q = new ECPoint { X = x, Y = y },
                };
                using ECDiffieHellman peerKey = ECDiffieHellman.Create(peer);
                byte[] agreed = _key.DeriveRawSecretAgreement(peerKey.PublicKey);
                try
                {
                    if (agreed.Length > _fieldSize)
                    {
                        return false;
                    }

                    secret[.._fieldSize].Clear();
                    agreed.CopyTo(secret[(_fieldSize - agreed.Length)..]);
                    written = _fieldSize;
                    return true;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(agreed);
                }
            }
            catch (Exception exception) when (exception is CryptographicException or ArgumentException or PlatformNotSupportedException)
            {
                secret[.._fieldSize].Clear();
                return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(x);
                CryptographicOperations.ZeroMemory(y);
            }
        }

        public void Dispose()
        {
            ECDiffieHellman? key = _key;
            _key = null;
            key?.Dispose();
            CryptographicOperations.ZeroMemory(_public);
        }

        private static void CopyCoordinate(byte[]? source, Span<byte> destination)
        {
            destination.Clear();
            if (source is null || source.Length == 0)
            {
                return;
            }

            source.AsSpan(^Math.Min(source.Length, destination.Length)).CopyTo(destination[^Math.Min(source.Length, destination.Length)..]);
        }
    }
}
