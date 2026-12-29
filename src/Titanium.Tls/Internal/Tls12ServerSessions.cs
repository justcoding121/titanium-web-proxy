using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Titanium.Tls;

/// <summary>
/// One TLS 1.2 session a server can resume. The master secret stays in this object until the
/// entry is replaced or evicted.
/// </summary>
internal sealed class Tls12ServerSession
{
    internal readonly struct Tls12SessionParts
    {
        internal byte[] Master { get; init; }

        internal byte[] ClientVerify { get; init; }

        internal byte[] ServerVerify { get; init; }

        internal ushort Cipher { get; init; }

        internal bool ExtendedMasterSecret { get; init; }

        internal string? Alpn { get; init; }

        internal required string Thumbprint { get; init; }

        internal long ExpiresUnixSeconds { get; init; }
    }

    internal Tls12ServerSession(Tls12SessionParts parts)
    {
        byte[] master = parts.Master;
        byte[] clientVerify = parts.ClientVerify;
        byte[] serverVerify = parts.ServerVerify;
        ushort cipher = parts.Cipher;
        bool extendedMasterSecret = parts.ExtendedMasterSecret;
        string? alpn = parts.Alpn;
        string thumbprint = parts.Thumbprint;
        long expiresUnixSeconds = parts.ExpiresUnixSeconds;
        Master = master;
        ClientVerify = clientVerify;
        ServerVerify = serverVerify;
        Cipher = cipher;
        ExtendedMasterSecret = extendedMasterSecret;
        Alpn = alpn;
        Thumbprint = thumbprint;
        ExpiresUnixSeconds = expiresUnixSeconds;
    }

    internal byte[] Master { get; }

    internal byte[] ClientVerify { get; }

    internal byte[] ServerVerify { get; }

    internal ushort Cipher { get; }

    internal bool ExtendedMasterSecret { get; }

    internal string? Alpn { get; }

    internal string Thumbprint { get; }

    internal long ExpiresUnixSeconds { get; }

    internal void Clear()
    {
        CryptographicOperations.ZeroMemory(Master);
        CryptographicOperations.ZeroMemory(ClientVerify);
        CryptographicOperations.ZeroMemory(ServerVerify);
    }
}

/// <summary>
/// Process-wide TLS 1.2 session ids. Clients that send an id issued here skip the certificate
/// and key exchange, which is what the platform stack does after the first handshake.
/// </summary>
internal static class Tls12ServerSessions
{
    internal const int Capacity = 4096;

    internal const int LifetimeSeconds = 3600;

    private const int ShardCount = 32;

    private const int ShardCapacity = Capacity / ShardCount;

    private static readonly Shard[] Shards = CreateShards();

    private sealed class Shard
    {
        internal readonly Dictionary<Tls12SessionId, Tls12ServerSession> Items = new();

        internal readonly Queue<Tls12SessionId> Order = new();

        internal readonly System.Threading.Lock Gate = new();
    }

    private static Shard[] CreateShards()
    {
        var shards = new Shard[ShardCount];
        for (int i = 0; i < shards.Length; i++)
        {
            shards[i] = new Shard();
        }

        return shards;
    }

    private static Shard ShardFor(Tls12SessionId key) => Shards[(uint)key.GetHashCode() % ShardCount];

    internal readonly struct Tls12Copied
    {
        internal ushort Cipher { get; init; }

        internal bool ExtendedMasterSecret { get; init; }

        internal string? Alpn { get; init; }

        internal string Thumbprint { get; init; }
    }

    internal static bool TryCopy(
        ReadOnlySpan<byte> id,
        long nowUnixSeconds,
        Span<byte> master,
        Span<byte> clientVerify,
        Span<byte> serverVerify,
        out Tls12Copied copied)
    {
        copied = default;
        if (master.Length != 48 || clientVerify.Length != 12 || serverVerify.Length != 12
            || !Tls12SessionId.TryRead(id, out Tls12SessionId key))
        {
            return false;
        }

        Shard shard = ShardFor(key);
        lock (shard.Gate)
        {
            if (!shard.Items.TryGetValue(key, out Tls12ServerSession? stored))
            {
                return false;
            }

            if (nowUnixSeconds > stored.ExpiresUnixSeconds)
            {
                stored.Clear();
                shard.Items.Remove(key);
                return false;
            }

            stored.Master.AsSpan().CopyTo(master);
            stored.ClientVerify.AsSpan().CopyTo(clientVerify);
            stored.ServerVerify.AsSpan().CopyTo(serverVerify);
            copied = new Tls12Copied
            {
                Cipher = stored.Cipher,
                ExtendedMasterSecret = stored.ExtendedMasterSecret,
                Alpn = stored.Alpn,
                Thumbprint = stored.Thumbprint,
            };
            return true;
        }
    }

    internal static void Store(ReadOnlySpan<byte> id, Tls12ServerSession session)
    {
        if (!Tls12SessionId.TryRead(id, out Tls12SessionId key))
        {
            return;
        }

        Shard shard = ShardFor(key);
        lock (shard.Gate)
        {
            if (shard.Items.TryGetValue(key, out Tls12ServerSession? previous))
            {
                previous.Clear();
            }
            else
            {
                shard.Order.Enqueue(key);
            }

            shard.Items[key] = session;
            while (shard.Items.Count > ShardCapacity && shard.Order.TryDequeue(out Tls12SessionId old))
            {
                if (shard.Items.Remove(old, out Tls12ServerSession? evicted))
                {
                    evicted.Clear();
                }
            }
        }
    }
}

internal readonly struct Tls12SessionId : IEquatable<Tls12SessionId>
{
    private readonly ulong _a;
    private readonly ulong _b;
    private readonly ulong _c;
    private readonly ulong _d;

    private Tls12SessionId(ulong a, ulong b, ulong c, ulong d)
    {
        _a = a;
        _b = b;
        _c = c;
        _d = d;
    }

    internal static bool TryRead(ReadOnlySpan<byte> id, out Tls12SessionId key)
    {
        if (id.Length != 32)
        {
            key = default;
            return false;
        }

        key = new Tls12SessionId(
            BinaryPrimitives.ReadUInt64LittleEndian(id),
            BinaryPrimitives.ReadUInt64LittleEndian(id[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(id[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(id[24..]));
        return true;
    }

    public bool Equals(Tls12SessionId other) => _a == other._a && _b == other._b && _c == other._c && _d == other._d;

    public override bool Equals(object? obj) => obj is Tls12SessionId other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_a, _b, _c, _d);
}
