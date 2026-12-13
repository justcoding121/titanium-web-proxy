using System;
using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests.PreambleParsing;

/// <summary>
///     The outbound v1 writer and the inbound v2 TLV block. Both are pure byte transforms, so every case
///     runs without a socket.
/// </summary>
[TestClass]
public class ProxyProtocolV1AndTlvTests
{
    private static IPEndPoint Endpoint(string address, int port) => new(IPAddress.Parse(address), port);

    [TestMethod]
    public void BuildV1_Ipv4_PairsFollowTheSpecification()
    {
        var header = ProxyProtocolWriter.BuildV1(Endpoint("192.0.2.1", 56324), Endpoint("198.51.100.2", 443));
        Assert.AreEqual("PROXY TCP4 192.0.2.1 198.51.100.2 56324 443\r\n", Encoding.ASCII.GetString(header));
    }

    [TestMethod]
    public void BuildV1_Ipv6_UsesTcp6()
    {
        var header = ProxyProtocolWriter.BuildV1(Endpoint("2001:db8::1", 4000), Endpoint("2001:db8::2", 443));
        var text = Encoding.ASCII.GetString(header);
        StringAssert.StartsWith(text, "PROXY TCP6 2001:db8::1 2001:db8::2 4000 443\r\n");
    }

    [TestMethod]
    public void BuildV1_MixedFamilies_AreCarriedAsIpv6SoBothAddressesSurvive()
    {
        var header = ProxyProtocolWriter.BuildV1(Endpoint("192.0.2.1", 1000), Endpoint("2001:db8::2", 443));
        var text = Encoding.ASCII.GetString(header);
        StringAssert.StartsWith(text, "PROXY TCP6 ");
        StringAssert.Contains(text, "::ffff:192.0.2.1");
    }

    [TestMethod]
    public void BuildV1_UnknownEndpoint_EmitsTheUnknownForm()
    {
        Assert.AreEqual("PROXY UNKNOWN\r\n",
            Encoding.ASCII.GetString(ProxyProtocolWriter.BuildV1(null, Endpoint("10.0.0.1", 80))));
        Assert.AreEqual("PROXY UNKNOWN\r\n",
            Encoding.ASCII.GetString(ProxyProtocolWriter.BuildV1(Endpoint("10.0.0.1", 80), null)));
        Assert.AreEqual("PROXY UNKNOWN\r\n", Encoding.ASCII.GetString(ProxyProtocolWriter.BuildV1(null, null)));
    }

    [TestMethod]
    public void BuildV1_Ipv4MappedSource_IsNormalizedToIpv4()
    {
        var source = new IPEndPoint(IPAddress.Parse("::ffff:192.0.2.9"), 1234);
        var text = Encoding.ASCII.GetString(ProxyProtocolWriter.BuildV1(source, Endpoint("198.51.100.2", 443)));
        StringAssert.StartsWith(text, "PROXY TCP4 192.0.2.9 ");
    }

    [TestMethod]
    public void BuildV1_NeverExceedsTheMaximumLineLength()
    {
        var header = ProxyProtocolWriter.BuildV1(
            Endpoint("2001:0db8:85a3:0000:0000:8a2e:0370:7334", 65535),
            Endpoint("2001:0db8:85a3:0000:0000:8a2e:0370:7335", 65535));

        Assert.IsTrue(header.Length <= ProxyProtocolWriter.MaxV1LineLength,
            $"A v1 line is at most {ProxyProtocolWriter.MaxV1LineLength} bytes; got {header.Length}.");
        StringAssert.EndsWith(Encoding.ASCII.GetString(header), "\r\n");
    }

    [TestMethod]
    public void CanWriteV1_RequiresBothEndpointsWithAUsablePort()
    {
        Assert.IsTrue(ProxyProtocolWriter.CanWriteV1(Endpoint("10.0.0.1", 1), Endpoint("10.0.0.2", 65535)));
        Assert.IsFalse(ProxyProtocolWriter.CanWriteV1(null, Endpoint("10.0.0.2", 80)));
        Assert.IsFalse(ProxyProtocolWriter.CanWriteV1(Endpoint("10.0.0.1", 80), null));
        Assert.IsFalse(ProxyProtocolWriter.CanWriteV1(Endpoint("10.0.0.1", 0), Endpoint("10.0.0.2", 80)));
    }

    [TestMethod]
    public void BuildV1_RoundTripsThroughTheReader()
    {
        var wire = ProxyProtocolWriter.BuildV1(Endpoint("203.0.113.7", 5555), Endpoint("10.0.0.2", 443));
        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(wire, out var header, out var consumed));

        Assert.AreEqual(wire.Length, consumed);
        Assert.IsFalse(header.IsVersion2);
        Assert.IsTrue(header.IsProxyCommand);
        Assert.AreEqual(ProxyProtocolAddressFamily.IPv4, header.Family);
        Assert.AreEqual(ProxyProtocolTransport.Stream, header.Transport);
        Assert.AreEqual(IPAddress.Parse("203.0.113.7"), header.Source!.Address);
        Assert.AreEqual(5555, header.Source.Port);
        Assert.AreEqual(IPAddress.Parse("10.0.0.2"), header.Destination!.Address);
        Assert.AreEqual(443, header.Destination.Port);
    }

    [TestMethod]
    public void BuildV2_RoundTripsThroughTheReader()
    {
        var wire = ProxyProtocolWriter.BuildV2(Endpoint("198.51.100.7", 40000), Endpoint("10.0.0.2", 443));
        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(wire, out var header, out var consumed));

        Assert.AreEqual(wire.Length, consumed);
        Assert.IsTrue(header.IsVersion2);
        Assert.AreEqual(40000, header.Source!.Port);
        Assert.AreEqual(0, header.Tlvs.Count);
    }

    [TestMethod]
    public void BuildV2_Local_HasNoClientAndNoTlvs()
    {
        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(ProxyProtocolWriter.BuildV2(null, null), out var header,
            out var consumed));
        Assert.AreEqual(16, consumed);
        Assert.IsFalse(header.IsProxyCommand);
        Assert.IsNull(header.Source);
    }

    private static byte[] V2WithTlvs(params (byte Type, byte[] Value)[] tlvs)
    {
        var length = 12 + tlvs.Length * 3;
        foreach (var (_, value) in tlvs) length += value.Length;

        var payload = new byte[length];
        IPAddress.Parse("198.51.100.7").GetAddressBytes().CopyTo(payload, 0);
        IPAddress.Parse("10.0.0.2").GetAddressBytes().CopyTo(payload, 4);
        payload[8] = 0x9c;
        payload[9] = 0x40;
        payload[10] = 0x01;
        payload[11] = 0xbb;

        var offset = 12;
        foreach (var (type, value) in tlvs)
        {
            payload[offset] = type;
            payload[offset + 1] = (byte)(value.Length >> 8);
            payload[offset + 2] = (byte)value.Length;
            value.CopyTo(payload, offset + 3);
            offset += 3 + value.Length;
        }

        var header = new byte[16 + payload.Length];
        ReadOnlySpan<byte> signature = [0x0d, 0x0a, 0x0d, 0x0a, 0x00, 0x0d, 0x0a, 0x51, 0x55, 0x49, 0x54, 0x0a];
        signature.CopyTo(header);
        header[12] = 0x21;
        header[13] = 0x11;
        header[14] = (byte)(payload.Length >> 8);
        header[15] = (byte)payload.Length;
        payload.CopyTo(header, 16);
        return header;
    }

    [TestMethod]
    public void Tlvs_AlpnAuthoritySslAndNetNs_AreDecoded()
    {
        var ssl = new byte[5];
        ssl[0] = 0x03; // client TLS + verified certificate
        ssl[1] = 0x80; // verification result present, value 0 (valid)

        var wire = V2WithTlvs(
            (ProxyProtocolTlv.AlpnType, "h2"u8.ToArray()),
            (ProxyProtocolTlv.AuthorityType, "api.example.com"u8.ToArray()),
            (ProxyProtocolTlv.SslType, ssl),
            (ProxyProtocolTlv.NetNsType, "netns-blue"u8.ToArray()));

        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(wire, out var header, out _));

        Assert.AreEqual("h2", header.Alpn);
        Assert.AreEqual("api.example.com", header.Authority);
        Assert.AreEqual("netns-blue", header.NetworkNamespace);
        Assert.AreEqual(ProxyProtocolSslFlags.ClientSsl | ProxyProtocolSslFlags.ClientCertConn, header.SslFlags);
        Assert.IsTrue(header.ClientUsedTls);
        Assert.IsTrue(header.ClientCertificateValid);
        Assert.AreEqual(4, header.Tlvs.Count);
        Assert.AreEqual(40000, header.Source!.Port);
    }

    [TestMethod]
    public void Tlvs_MissingOptionalEntries_ReportNullWithoutThrowing()
    {
        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(
            V2WithTlvs((ProxyProtocolTlv.AlpnType, "h3"u8.ToArray())), out var header, out _));

        Assert.AreEqual("h3", header.Alpn);
        Assert.IsNull(header.Authority);
        Assert.IsNull(header.NetworkNamespace);
        Assert.AreEqual(ProxyProtocolSslFlags.None, header.SslFlags);
        Assert.IsFalse(header.ClientUsedTls);
        Assert.IsFalse(header.ClientCertificateValid);
    }

    [TestMethod]
    public void Tlvs_UnknownType_IsPreservedForTheCaller()
    {
        var wire = V2WithTlvs((0xEE, [1, 2, 3]));
        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(wire, out var header, out _));

        Assert.AreEqual(1, header.Tlvs.Count);
        Assert.AreEqual(0xEE, header.Tlvs[0].Type);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, header.Tlvs[0].Value);
        StringAssert.Contains(header.Tlvs[0].ToString(), "0xee");
    }

    [TestMethod]
    public void Tlvs_TruncatedTrailingEntry_EndsTheBlockWithoutFailingThePreamble()
    {
        var wire = V2WithTlvs((ProxyProtocolTlv.AlpnType, "h2"u8.ToArray()));

        // Append the start of a TLV whose declared length runs past the buffer.
        var extended = new byte[wire.Length + 3];
        wire.CopyTo(extended, 0);
        extended[wire.Length] = 0x02;
        extended[wire.Length + 1] = 0x00;
        extended[wire.Length + 2] = 0x40;
        var declaredLength = ((extended[14] << 8) | extended[15]) + 3;
        extended[14] = (byte)(declaredLength >> 8);
        extended[15] = (byte)declaredLength;

        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(extended, out var header, out _),
            "The addresses are usable even when a trailing TLV is truncated.");
        Assert.AreEqual(1, header.Tlvs.Count);
        Assert.AreEqual("h2", header.Alpn);
    }

    [TestMethod]
    public void ParseTlvs_NoBlock_IsEmpty()
    {
        Assert.AreEqual(0, ProxyProtocolReader.ParseTlvs([]).Count);
        Assert.AreEqual(0, ProxyProtocolReader.ParseTlvs([0x01, 0x00]).Count);
    }

    [TestMethod]
    public void FindFirst_ReturnsTheFirstMatch()
    {
        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(V2WithTlvs(
            (ProxyProtocolTlv.AlpnType, "h2"u8.ToArray()),
            (ProxyProtocolTlv.AlpnType, "h3"u8.ToArray())), out var header, out _));

        Assert.AreEqual("h2", header.FindFirst(ProxyProtocolTlv.AlpnType)!.AsText());
        Assert.IsNull(header.FindFirst(0x7F));
    }

    [TestMethod]
    public void AsSslInfo_SelfSignedCertificate_IsVerifiedButInvalid()
    {
        var ssl = new byte[5];
        ssl[0] = 0x03;
        ssl[1] = 0x80;
        ssl[4] = 0x01; // verification result 1: not valid

        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(
            V2WithTlvs((ProxyProtocolTlv.SslType, ssl)), out var header, out _));
        Assert.IsFalse(header.ClientCertificateValid, "A non-zero verification result means not valid.");
    }

    [TestMethod]
    public void AsSslInfo_WithoutVerificationResult_IsUnverified()
    {
        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(
            V2WithTlvs((ProxyProtocolTlv.SslType, [0x01])), out var header, out _));

        Assert.AreEqual(ProxyProtocolSslFlags.ClientSsl, header.SslFlags);
        Assert.IsTrue(header.ClientUsedTls);
        Assert.IsFalse(header.ClientCertificateValid);
    }

    [TestMethod]
    public void AsSslInfo_ShortOrWrongType_ReportsNothing()
    {
        var tlv = new ProxyProtocolTlv(ProxyProtocolTlv.SslType, []);
        Assert.AreEqual((ProxyProtocolSslFlags.None, false, false), tlv.AsSslInfo());

        var alpn = new ProxyProtocolTlv(ProxyProtocolTlv.AlpnType, [0x01, 0x02]);
        Assert.AreEqual((ProxyProtocolSslFlags.None, false, false), alpn.AsSslInfo());
    }

    [TestMethod]
    public void AsText_EmptyValue_IsEmpty()
    {
        Assert.AreEqual(string.Empty, new ProxyProtocolTlv(ProxyProtocolTlv.AlpnType, []).AsText());
    }

    [TestMethod]
    public void ToString_DescribesTheHeader()
    {
        Assert.IsTrue(ProxyProtocolReader.TryParseHeader(
            V2WithTlvs((ProxyProtocolTlv.AlpnType, "h2"u8.ToArray())), out var header, out _));

        var text = header.ToString();
        StringAssert.Contains(text, "PROXY v2");
        StringAssert.Contains(text, "IPv4");
        StringAssert.Contains(text, "ALPN=h2");
    }
}
