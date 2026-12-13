using System;
using System.Threading;

namespace Titanium.Http3;

/// <summary>
///     One-entry cache of a connection's <c>:authority</c> literal. A repeated request with the same
///     raw bytes reuses the decoded authority and host and allocates neither string.
/// </summary>
internal sealed class Http3AuthorityCache
{
    private Entry? _entry;

    internal bool TryResolve(ReadOnlySpan<byte> raw, bool huffman, out string authority, out string host)
    {
        Entry? entry = Volatile.Read(ref _entry);
        if (entry != null && entry.Huffman == huffman && entry.Raw.AsSpan().SequenceEqual(raw))
        {
            authority = entry.Authority;
            host = entry.Host;
            return true;
        }

        authority = string.Empty;
        host = string.Empty;
        return false;
    }

    internal bool TryGetHost(string authority, out string host)
    {
        Entry? entry = Volatile.Read(ref _entry);
        if (entry != null && ReferenceEquals(entry.Authority, authority))
        {
            host = entry.Host;
            return true;
        }

        host = string.Empty;
        return false;
    }

    internal void Remember(ReadOnlySpan<byte> raw, bool huffman, string authority)
    {
        var copy = new byte[raw.Length];
        raw.CopyTo(copy);
        Volatile.Write(ref _entry, new Entry(copy, huffman, authority, HostOf(authority)));
    }

    internal static string HostOf(string authority)
    {
        if (authority.Length > 0 && authority[0] == '[')
        {
            int closing = authority.IndexOf(']');
            if (closing > 1)
                return authority.Substring(1, closing - 1);
        }

        int colon = authority.LastIndexOf(':');
        if (colon > 0 && int.TryParse(authority.AsSpan(colon + 1), out _))
            return authority[..colon];
        return authority;
    }

    private sealed class Entry(byte[] raw, bool huffman, string authority, string host)
    {
        internal byte[] Raw { get; } = raw;

        internal bool Huffman { get; } = huffman;

        internal string Authority { get; } = authority;

        internal string Host { get; } = host;
    }
}
