using System;
using System.Collections.Generic;
using System.Text;

namespace Titanium.Web.Proxy.Network;

/// <summary>The transport family a PROXY protocol v2 preamble describes.</summary>
public enum ProxyProtocolAddressFamily
{
    /// <summary>The preamble carries no addresses (a LOCAL command, or UNSPEC).</summary>
    Unspecified = 0,

    /// <summary>An IPv4 source and destination.</summary>
    IPv4 = 1,

    /// <summary>An IPv6 source and destination.</summary>
    IPv6 = 2,

    /// <summary>A Unix-domain source and destination.</summary>
    Unix = 3,
}

/// <summary>The transport a PROXY protocol v2 preamble describes.</summary>
public enum ProxyProtocolTransport
{
    /// <summary>No transport is named.</summary>
    Unspecified = 0,

    /// <summary>A stream (TCP) connection.</summary>
    Stream = 1,

    /// <summary>A datagram (UDP) connection.</summary>
    Datagram = 2,
}

/// <summary>The client TLS state a v2 <c>PP2_TYPE_SSL</c> TLV reports.</summary>
[Flags]
public enum ProxyProtocolSslFlags
{
    /// <summary>No TLS information.</summary>
    None = 0,

    /// <summary>The client connected over TLS.</summary>
    ClientSsl = 0x01,

    /// <summary>The client presented a certificate that the frontend verified.</summary>
    ClientCertConn = 0x02,

    /// <summary>The client certificate was verified successfully.</summary>
    ClientCertSession = 0x04,
}

/// <summary>
///     One decoded TLV from a PROXY protocol v2 preamble.
///     <para>
///         A v2 preamble may carry a length-prefixed block of type-length-value extensions after the
///         addresses. The four this proxy understands are <c>ALPN</c> (the negotiated application
///         protocol), <c>AUTHORITY</c> (the request authority the frontend observed, which is the SNI or
///         <c>Host</c> it saw), <c>SSL</c> (whether the client hop was TLS, plus the certificate
///         verification outcome), and <c>NETNS</c> (the network namespace the connection arrived in).
///         Unknown types are preserved in <see cref="ProxyProtocolHeader.Tlvs" /> so a caller can read
///         them without a parser change.
///     </para>
/// </summary>
public sealed class ProxyProtocolTlv
{
    /// <summary><c>PP2_TYPE_ALPN</c>: the ALPN protocol identifier.</summary>
    public const byte AlpnType = 0x01;

    /// <summary><c>PP2_TYPE_AUTHORITY</c>: the authority (SNI / Host) the frontend observed.</summary>
    public const byte AuthorityType = 0x02;

    /// <summary><c>PP2_TYPE_SSL</c>: the client TLS state.</summary>
    public const byte SslType = 0x20;

    /// <summary><c>PP2_TYPE_NETNS</c>: the network namespace name.</summary>
    public const byte NetNsType = 0x30;

    /// <summary>Creates a TLV.</summary>
    /// <param name="type">The 1-byte type code.</param>
    /// <param name="value">The raw value bytes.</param>
    public ProxyProtocolTlv(byte type, byte[] value)
    {
        Type = type;
        Value = value ?? [];
    }

    /// <summary>The type code.</summary>
    public byte Type { get; }

    /// <summary>The raw value.</summary>
    public byte[] Value { get; }

    /// <summary>
    ///     The value decoded as ASCII text, for <c>ALPN</c>, <c>AUTHORITY</c>, and <c>NETNS</c>.
    /// </summary>
    /// <returns>The text, or an empty string for a binary value.</returns>
    public string AsText() => Value.Length == 0 ? string.Empty : Encoding.ASCII.GetString(Value);

    /// <summary>
    ///     Decodes a <c>PP2_TYPE_SSL</c> value: the first byte is the client flags, then a 4-byte
    ///     verification result (validated when the high bit is set), then optional sub-TLVs.
    /// </summary>
    /// <returns>The flags and whether the client certificate was verified and valid.</returns>
    public (ProxyProtocolSslFlags Flags, bool CertificateVerified, bool CertificateValid) AsSslInfo()
    {
        if (Type != SslType || Value.Length < 1) return (ProxyProtocolSslFlags.None, false, false);

        var flags = (ProxyProtocolSslFlags)Value[0];
        var verified = false;
        var valid = false;
        if (Value.Length >= 5)
        {
            var result = (uint)((Value[1] << 24) | (Value[2] << 16) | (Value[3] << 8) | Value[4]);
            verified = (result & 0x80000000u) != 0;
            valid = verified && (result & 0x7FFFFFFFu) == 0;
        }

        return (flags, verified, valid);
    }

    /// <inheritdoc />
    public override string ToString() => Type switch
    {
        AlpnType => $"ALPN={AsText()}",
        AuthorityType => $"AUTHORITY={AsText()}",
        NetNsType => $"NETNS={AsText()}",
        SslType => $"SSL={AsSslInfo().Flags}",
        _ => $"0x{Type:x2}({Value.Length})",
    };
}

/// <summary>
///     A fully decoded PROXY protocol preamble: the command, the address family and transport, the
///     client and proxy endpoints, and every TLV the preamble carried.
/// </summary>
public sealed class ProxyProtocolHeader
{
    /// <summary>Creates a header.</summary>
    /// <param name="isVersion2">True for a v2 preamble, false for v1.</param>
    /// <param name="isProxyCommand">
    ///     True when the preamble carries connection information; false for LOCAL, which means "use the
    ///     real socket peer".
    /// </param>
    /// <param name="source">The client endpoint the preamble reports.</param>
    /// <param name="destination">The proxy endpoint the preamble reports.</param>
    /// <param name="family">The address family.</param>
    /// <param name="transport">The transport.</param>
    /// <param name="tlvs">The TLVs, in wire order.</param>
    public ProxyProtocolHeader(bool isVersion2, bool isProxyCommand, System.Net.IPEndPoint? source,
        System.Net.IPEndPoint? destination, ProxyProtocolAddressFamily family, ProxyProtocolTransport transport,
        IReadOnlyList<ProxyProtocolTlv>? tlvs = null)
    {
        IsVersion2 = isVersion2;
        IsProxyCommand = isProxyCommand;
        Source = source;
        Destination = destination;
        Family = family;
        Transport = transport;
        Tlvs = tlvs ?? [];
    }

    /// <summary>True for a v2 preamble.</summary>
    public bool IsVersion2 { get; }

    /// <summary>True when the preamble carries a source and destination; false for a LOCAL command.</summary>
    public bool IsProxyCommand { get; }

    /// <summary>The client endpoint, or <see langword="null" /> for LOCAL / UNSPEC.</summary>
    public System.Net.IPEndPoint? Source { get; }

    /// <summary>The proxy endpoint the preamble reports, or <see langword="null" />.</summary>
    public System.Net.IPEndPoint? Destination { get; }

    /// <summary>The address family.</summary>
    public ProxyProtocolAddressFamily Family { get; }

    /// <summary>The transport.</summary>
    public ProxyProtocolTransport Transport { get; }

    /// <summary>Every TLV the preamble carried, in wire order.</summary>
    public IReadOnlyList<ProxyProtocolTlv> Tlvs { get; }

    /// <summary>The <c>PP2_TYPE_ALPN</c> value, or <see langword="null" /> when absent.</summary>
    public string? Alpn => FindFirst(ProxyProtocolTlv.AlpnType)?.AsText();

    /// <summary>The <c>PP2_TYPE_AUTHORITY</c> value, or <see langword="null" /> when absent.</summary>
    public string? Authority => FindFirst(ProxyProtocolTlv.AuthorityType)?.AsText();

    /// <summary>The <c>PP2_TYPE_NETNS</c> value, or <see langword="null" /> when absent.</summary>
    public string? NetworkNamespace => FindFirst(ProxyProtocolTlv.NetNsType)?.AsText();

    /// <summary>The client TLS flags from <c>PP2_TYPE_SSL</c>, or <see cref="ProxyProtocolSslFlags.None" />.</summary>
    public ProxyProtocolSslFlags SslFlags => FindFirst(ProxyProtocolTlv.SslType)?.AsSslInfo().Flags
                                             ?? ProxyProtocolSslFlags.None;

    /// <summary>True when the preamble reports that the client hop was TLS.</summary>
    public bool ClientUsedTls => (SslFlags & ProxyProtocolSslFlags.ClientSsl) != 0;

    /// <summary>True when the preamble reports a verified, valid client certificate.</summary>
    public bool ClientCertificateValid
    {
        get
        {
            var ssl = FindFirst(ProxyProtocolTlv.SslType)?.AsSslInfo();
            return ssl is { CertificateValid: true };
        }
    }

    /// <summary>The first TLV of the given type, or <see langword="null" />.</summary>
    /// <param name="type">The type code.</param>
    /// <returns>The TLV, or <see langword="null" />.</returns>
    public ProxyProtocolTlv? FindFirst(byte type)
    {
        foreach (var tlv in Tlvs)
        {
            if (tlv.Type == type) return tlv;
        }

        return null;
    }

    /// <inheritdoc />
    public override string ToString()
    {
        var builder = new StringBuilder("PROXY ");
        builder.Append(IsVersion2 ? "v2" : "v1").Append(' ').Append(Family).Append('/').Append(Transport);
        if (Source is not null) builder.Append(" src=").Append(Source);
        if (Destination is not null) builder.Append(" dst=").Append(Destination);
        if (Tlvs.Count > 0) builder.Append(" tlvs=[").Append(string.Join(",", Tlvs)).Append(']');
        return builder.ToString();
    }
}
