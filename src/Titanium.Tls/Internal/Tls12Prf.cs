using System;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// TLS 1.2 PRF (RFC 5246 section 5): <c>P_SHA256</c> and <c>P_SHA384</c>.
/// </summary>
internal static class Tls12Prf
{
    internal static ReadOnlySpan<byte> MasterSecretLabel => "master secret"u8;

    internal static ReadOnlySpan<byte> ExtendedMasterSecretLabel => "extended master secret"u8;

    internal static ReadOnlySpan<byte> KeyExpansionLabel => "key expansion"u8;

    internal static ReadOnlySpan<byte> ClientFinishedLabel => "client finished"u8;

    internal static ReadOnlySpan<byte> ServerFinishedLabel => "server finished"u8;

    internal static void Derive(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> label, ReadOnlySpan<byte> seed, Span<byte> output)
    {
        int hashLength;
        if (hash == HashAlgorithmName.SHA256)
        {
            hashLength = 32;
        }
        else if (hash == HashAlgorithmName.SHA384)
        {
            hashLength = 48;
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(hash));
        }

        if (output.IsEmpty)
        {
            return;
        }

        int labelSeedLength = label.Length + seed.Length;
        Span<byte> labelSeed = labelSeedLength <= 256 ? stackalloc byte[labelSeedLength] : new byte[labelSeedLength];
        int messageLength = hashLength + labelSeedLength;
        Span<byte> message = messageLength <= 512 ? stackalloc byte[messageLength] : new byte[messageLength];
        Span<byte> a = stackalloc byte[hashLength];
        Span<byte> block = stackalloc byte[hashLength];
        try
        {
            label.CopyTo(labelSeed);
            seed.CopyTo(labelSeed[label.Length..]);
            // The first block mixes the secret with the label and the seed.
            Hmac(hash, secret, labelSeed, a);
            int written = 0;
            while (written < output.Length)
            {
                a.CopyTo(message);
                labelSeed.CopyTo(message[hashLength..]);
                Hmac(hash, secret, message[..messageLength], block);
                int remaining = output.Length - written;
                int take = block.Length < remaining ? block.Length : remaining;
                block[..take].CopyTo(output[written..]);
                written += take;
                if (written < output.Length)
                {
                    Hmac(hash, secret, a, block);
                    block.CopyTo(a);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(labelSeed);
            CryptographicOperations.ZeroMemory(message);
            CryptographicOperations.ZeroMemory(a);
            CryptographicOperations.ZeroMemory(block);
        }
    }

    private static void Hmac(HashAlgorithmName hash, ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (hash == HashAlgorithmName.SHA256)
        {
            HMACSHA256.HashData(key, data, destination);
            return;
        }

        HMACSHA384.HashData(key, data, destination);
    }
}
