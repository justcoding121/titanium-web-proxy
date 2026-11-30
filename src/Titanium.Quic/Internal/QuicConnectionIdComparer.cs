using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Titanium.Quic;

/// <summary>
///     Compares connection IDs by their bytes. A dictionary keyed by <c>byte[]</c> with this comparer can be probed with a
///     <see cref="ReadOnlySpan{T}"/> slice of a datagram, so a lookup builds no key.
/// </summary>
internal sealed class QuicConnectionIdComparer : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
{
    internal static readonly QuicConnectionIdComparer Instance = new();

    private QuicConnectionIdComparer()
    {
    }

    public bool Equals(byte[]? x, byte[]? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        return x is not null && y is not null && x.AsSpan().SequenceEqual(y);
    }

    public int GetHashCode(byte[] obj) => Hash(obj);

    public bool Equals(ReadOnlySpan<byte> alternate, byte[] other) => alternate.SequenceEqual(other);

    public int GetHashCode(ReadOnlySpan<byte> alternate) => Hash(alternate);

    public byte[] Create(ReadOnlySpan<byte> alternate) => alternate.ToArray();

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Hash(ReadOnlySpan<byte> id)
    {
        // The client chooses the destination ID of its first packet, and that ID is the server's key. HashCode is
        // seeded per process, so a peer cannot pick IDs that collide.
        var hash = new HashCode();
        hash.AddBytes(id);
        return hash.ToHashCode();
    }
}