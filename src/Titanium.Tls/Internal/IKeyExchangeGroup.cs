using System;

namespace Titanium.Tls;

internal interface IKeyExchangeGroup
{
    NamedGroup Group { get; }

    int PublicKeyLength { get; }

    int SharedSecretLength { get; }

    IPrivateKeyShare GenerateKeyShare(IEntropySource entropy);

    bool TryEncapsulate(ReadOnlySpan<byte> clientShare, IEntropySource entropy, Span<byte> serverShare, Span<byte> secret, out int serverWritten, out int secretWritten);
}

internal interface IPrivateKeyShare : IDisposable
{
    void WritePublicKey(Span<byte> destination);

    bool TryComputeSharedSecret(ReadOnlySpan<byte> peerShare, Span<byte> secret, out int written);
}

internal static class KeyExchangeGroups
{
    internal static IKeyExchangeGroup Create(NamedGroup group)
    {
        return group switch
        {
            NamedGroup.X25519 => new X25519KeyExchange(),
            NamedGroup.Secp256r1 => new NistKeyExchange(group, ECCurveNamed.P256),
            NamedGroup.Secp384r1 => new NistKeyExchange(group, ECCurveNamed.P384),
            // Managed key generation keeps a per-handshake key object out of the platform provider,
            // whose working set would otherwise stay resident. Encapsulation and decapsulation run on
            // the platform implementation where it exists: both are import, one operation, dispose, and
            // they are the two multi-hundred-microsecond steps on the handshake path.
            NamedGroup.X25519MlKem768 => new HybridKeyExchange(forceManaged: true, platformOperations: true),
            _ => throw new ArgumentOutOfRangeException(nameof(group)),
        };
    }
}

internal enum ECCurveNamed
{
    P256,
    P384,
}
