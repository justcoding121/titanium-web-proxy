using System.Net;

namespace Titanium.Web.Proxy.Network.Socks;

/// <summary>RFC 1928 §3 authentication methods.</summary>
internal static class Socks5AuthMethod
{
    internal const byte None = 0x00;
    internal const byte Gssapi = 0x01;
    internal const byte UserPassword = 0x02;
    internal const byte NoAcceptable = 0xFF;
}

/// <summary>RFC 1928 §5 address types.</summary>
internal static class Socks5AddressType
{
    internal const byte IPv4 = 0x01;
    internal const byte Domain = 0x03;
    internal const byte IPv6 = 0x04;

    internal static bool IsSupported(byte addressType) => addressType is IPv4 or Domain or IPv6;
}

/// <summary>What a SOCKS greeting asked the listener to do.</summary>
internal enum SocksRequestKind
{
    Connect,
    Bind,
    UdpAssociate
}

/// <summary>A parsed SOCKS request, carrying only what the relay needs.</summary>
internal sealed class SocksRequest
{
    private SocksRequest(SocksRequestKind kind)
    {
        Kind = kind;
    }

    internal SocksRequestKind Kind { get; }

    /// <summary>The protocol version the client used, which selects the reply frame.</summary>
    internal byte Version { get; private init; }

    /// <summary>Target host: a literal address or a name the server must resolve.</summary>
    internal string Host { get; private init; } = string.Empty;

    internal int Port { get; private init; }

    /// <summary>
    ///     Address the client expects its BIND peer (or its UDP datagrams) to come from. Null when the
    ///     client did not name one, which is <c>0.0.0.0:0</c> in both protocols.
    /// </summary>
    internal IPAddress? ExpectedPeer { get; private init; }

    internal static SocksRequest Connect(byte version, string host, int port) =>
        new(SocksRequestKind.Connect) { Version = version, Host = host, Port = port };

    internal static SocksRequest Bind(byte version, string host, int port, IPAddress? expectedPeer) =>
        new(SocksRequestKind.Bind) { Version = version, Host = host, Port = port, ExpectedPeer = expectedPeer };

    internal static SocksRequest UdpAssociate(IPAddress? expectedPeer) =>
        new(SocksRequestKind.UdpAssociate) { ExpectedPeer = expectedPeer };
}
