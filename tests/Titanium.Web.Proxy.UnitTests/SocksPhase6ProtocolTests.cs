using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Socks;
using Titanium.Web.Proxy.ProxySocket.Authentication;
using SocksProxyException = Titanium.Web.Proxy.ProxySocket.ProxyException;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Phase 6 protocol-level coverage for the shared SOCKS framing helpers: SOCKS4a addressing, reply
///     construction, socket-error mapping, RFC 1928 §7 datagram encapsulation, and the address choice each
///     relay advertises. No socket is opened, so nothing here can trip a firewall prompt.
/// </summary>
[TestClass]
public class SocksPhase6ProtocolTests
{
    // -------------------------------------------------------------------------------------
    // SOCKS4a addressing
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [DataRow("0.0.0.1", true)]
    [DataRow("0.0.0.255", true)]
    [DataRow("0.0.0.0", false)]
    [DataRow("127.0.0.1", false)]
    [DataRow("1.2.3.4", false)]
    public void IsSocks4aAddress_FollowsZeroPrefixPlusNonZeroOctet(string address, bool expected)
    {
        Assert.AreEqual(expected, ProxyServer.IsSocks4aAddress(IPAddress.Parse(address)));
    }

    [TestMethod]
    public void Socks4Request_ForDomain_UsesSocks4aFormWithNullTerminatedName()
    {
        var frame = SocksFrames.BuildSocks4Request(SocksCommand.Connect, "example.test", 443, "alice");

        Assert.AreEqual(4, frame[0]);
        Assert.AreEqual(SocksCommand.Connect, frame[1]);
        Assert.AreEqual(0x01, frame[2]);
        Assert.AreEqual(0xBB, frame[3]);

        // 0.0.0.x with x != 0 is the SOCKS4a marker that says "resolve the domain that follows".
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 1 }, frame[4..8]);
        Assert.AreEqual(0, frame[8 + "alice".Length], "USERID must be NUL terminated.");

        var domainOffset = 9 + "alice".Length;
        var domain = Encoding.ASCII.GetString(frame, domainOffset, frame.Length - domainOffset - 1);
        Assert.AreEqual("example.test", domain);
        Assert.AreEqual(0, frame[^1], "the domain must be NUL terminated.");
    }

    [TestMethod]
    public void Socks4Request_ForLiteralAddress_EmbedsTheAddressDirectly()
    {
        var frame = SocksFrames.BuildSocks4Request(SocksCommand.Connect, "10.1.2.3", 8080, string.Empty);

        CollectionAssert.AreEqual(new byte[] { 10, 1, 2, 3 }, frame[4..8]);
        Assert.AreEqual(9, frame.Length, "a literal address needs no 4a domain tail.");
        Assert.AreEqual(0, frame[8]);
    }

    [TestMethod]
    public void Socks5Request_ForDomain_LimitsNameToTheSingleOctetLength()
    {
        var tooLong = new string('a', 256);
        Assert.ThrowsExactly<SocksProxyException>(() =>
            SocksFrames.BuildSocks5Request(SocksCommand.Connect, tooLong, 80));

        var frame = SocksFrames.BuildSocks5Request(SocksCommand.Connect, "origin.test", 8443);
        Assert.AreEqual(5, frame[0]);
        Assert.AreEqual(SocksCommand.Connect, frame[1]);
        Assert.AreEqual(Socks5AddressType.Domain, frame[3]);
        Assert.AreEqual("origin.test".Length, frame[4]);
        Assert.AreEqual(0x20, frame[^2]);
        Assert.AreEqual(0xFB, frame[^1]);
    }

    // -------------------------------------------------------------------------------------
    // Reply construction and error mapping
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public void Socks5Reply_FailureCarriesZeroAddressAndTheRequestedCode()
    {
        var frame = SocksReplies.BuildSocks5(Socks5Reply.HostUnreachable, null);

        CollectionAssert.AreEqual(new byte[] { 5, 4, 0, 1, 0, 0, 0, 0, 0, 0 }, frame);
    }

    [TestMethod]
    public void Socks5Reply_SuccessCarriesTheBoundEndpoint()
    {
        var bound = new IPEndPoint(IPAddress.Loopback, 10800);
        var frame = SocksReplies.BuildSocks5(Socks5Reply.Succeeded, bound);

        Assert.AreEqual(5, frame[0]);
        Assert.AreEqual(0, frame[1]);
        Assert.AreEqual(Socks5AddressType.IPv4, frame[3]);
        CollectionAssert.AreEqual(IPAddress.Loopback.GetAddressBytes(), frame[4..8]);
        Assert.AreEqual((byte)(10800 >> 8), frame[8]);
        Assert.AreEqual((byte)(10800 & 0xFF), frame[9]);
    }

    [TestMethod]
    public void Socks5Reply_IPv6BoundEndpointUsesATypFour()
    {
        var frame = SocksReplies.BuildSocks5(Socks5Reply.Succeeded, new IPEndPoint(IPAddress.IPv6Loopback, 7));

        Assert.AreEqual(Socks5AddressType.IPv6, frame[3]);
        Assert.AreEqual(22, frame.Length);
        Assert.AreEqual(7, frame[^1]);
    }

    [TestMethod]
    public void Socks4Reply_IsTheFixedEightByteGrantOrReject()
    {
        CollectionAssert.AreEqual(new byte[] { 0, 90, 0, 0, 0, 0, 0, 0 },
            SocksReplies.BuildSocks4(SocksReplies.Socks4Granted, null));

        var rejected = SocksReplies.BuildSocks4(SocksReplies.Socks4Rejected, new IPEndPoint(IPAddress.Loopback, 1));
        Assert.AreEqual(0, rejected[0]);
        Assert.AreEqual(91, rejected[1], "a SOCKS4 failure must be reported as CD=91, never a silent drop.");
    }

    [TestMethod]
    [DataRow(SocketError.ConnectionRefused, 0x05)]
    [DataRow(SocketError.ConnectionReset, 0x05)]
    [DataRow(SocketError.HostUnreachable, 0x04)]
    [DataRow(SocketError.HostDown, 0x04)]
    [DataRow(SocketError.HostNotFound, 0x04)]
    [DataRow(SocketError.NetworkUnreachable, 0x03)]
    [DataRow(SocketError.NetworkDown, 0x03)]
    [DataRow(SocketError.TimedOut, 0x06)]
    [DataRow(SocketError.AddressFamilyNotSupported, 0x08)]
    [DataRow(SocketError.NoBufferSpaceAvailable, 0x01)]
    public void FromSocketError_MapsOntoRfc1928ReplyCodes(SocketError error, int expectedReply)
    {
        Assert.AreEqual((byte)expectedReply, Socks5Reply.FromSocketError(error));
    }

    [TestMethod]
    public void FromException_MapsSocketTimeoutAndFallback()
    {
        Assert.AreEqual(Socks5Reply.ConnectionRefused,
            Socks5Reply.FromException(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.AreEqual(Socks5Reply.TtlExpired, Socks5Reply.FromException(new TimeoutException()));
        Assert.AreEqual(Socks5Reply.TtlExpired, Socks5Reply.FromException(new OperationCanceledException()));
        Assert.AreEqual(Socks5Reply.GeneralFailure, Socks5Reply.FromException(new InvalidOperationException()));
    }

    [TestMethod]
    [DataRow((byte)1, true)]
    [DataRow((byte)3, true)]
    [DataRow((byte)4, true)]
    [DataRow((byte)0, false)]
    [DataRow((byte)2, false)]
    [DataRow((byte)0x99, false)]
    public void IsSupportedSocks5AddressType_RejectsEverythingOutsideIpv4DomainIpv6(byte addressType, bool expected)
    {
        Assert.AreEqual(expected, ProxyServer.IsSupportedSocks5AddressType(addressType));
    }

    // -------------------------------------------------------------------------------------
    // UDP ASSOCIATE encapsulation (RFC 1928 §7)
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public void UdpDatagram_IPv4Target_RoundTripsThroughDecapsulation()
    {
        var target = new IPEndPoint(IPAddress.Loopback, 5353);
        var payload = new byte[] { 9, 8, 7 };
        var buffer = new byte[64];
        var written = Socks5UdpAssociateClient.WriteDatagram(buffer, target, payload);

        Assert.AreEqual(13, written);
        Assert.AreEqual(0, buffer[2], "FRAG must be zero: this client never fragments.");

        Assert.IsTrue(Socks5UdpAssociateClient.TryDecapsulate(buffer.AsSpan(0, written), out var source,
            out var offset, out var length));
        Assert.AreEqual(target, source);
        CollectionAssert.AreEqual(payload, buffer.AsSpan(offset, length).ToArray());
    }

    [TestMethod]
    public void UdpDatagram_IPv6Target_UsesATypFour()
    {
        var target = new IPEndPoint(IPAddress.IPv6Loopback, 443);
        var buffer = new byte[64];
        var written = Socks5UdpAssociateClient.WriteDatagram(buffer, target, new byte[] { 1 });

        Assert.AreEqual(23, written);
        Assert.AreEqual(Socks5AddressType.IPv6, buffer[3]);
        Assert.IsTrue(Socks5UdpAssociateClient.TryDecapsulate(buffer.AsSpan(0, written), out var source,
            out _, out _));
        Assert.AreEqual(target, source);
    }

    [TestMethod]
    public void UdpDatagram_FragmentedReply_IsRejectedRatherThanPartiallyDelivered()
    {
        // FRAG = 1 means "first fragment of a set"; handing the payload to a caller would be a corrupted body.
        var datagram = new byte[] { 0, 0, 1, 1, 127, 0, 0, 1, 0, 80, 42 };
        Assert.IsFalse(Socks5UdpAssociateClient.TryDecapsulate(datagram, out _, out _, out _));
    }

    [TestMethod]
    public void UdpDatagram_MalformedHeaders_AreRejected()
    {
        Assert.IsFalse(Socks5UdpAssociateClient.TryDecapsulate(new byte[] { 0, 0, 0 }, out _, out _, out _),
            "a datagram shorter than the fixed header cannot be parsed.");
        Assert.IsFalse(Socks5UdpAssociateClient.TryDecapsulate(
            new byte[] { 0, 0, 0, 9, 1, 2, 3, 4, 0, 80 }, out _, out _, out _),
            "an unknown ATYP must be rejected, not guessed at.");
        Assert.IsFalse(Socks5UdpAssociateClient.TryDecapsulate(
            new byte[] { 0, 0, 0, 3, 0, 0, 80 }, out _, out _, out _),
            "a zero-length domain is not a target.");
    }

    [TestMethod]
    public void UdpDatagram_DomainTarget_IsParsedWhenItNamesAnAddress()
    {
        var datagram = new byte[] { 0, 0, 0, 3, 9 };
        var name = Encoding.ASCII.GetBytes("127.0.0.1");
        var full = new byte[4 + 1 + name.Length + 2 + 1];
        datagram.CopyTo(full, 0);
        name.CopyTo(full, 5);
        full[^3] = 0;
        full[^2] = 53;
        full[^1] = 0x7F;

        Assert.IsTrue(Socks5UdpAssociateClient.TryDecapsulate(full, out var source, out var offset, out var length));
        Assert.AreEqual(new IPEndPoint(IPAddress.Loopback, 53), source);
        Assert.AreEqual(1, length);
        Assert.AreEqual(full.Length - 1, offset);
    }

    [TestMethod]
    public void UdpDatagram_UndersizedDestinationBufferReportsZeroInsteadOfOverrunning()
    {
        Assert.AreEqual(0, Socks5UdpAssociateClient.WriteDatagram(new byte[5],
            new IPEndPoint(IPAddress.Loopback, 53), new byte[] { 1, 2, 3, 4 }));
    }

    // -------------------------------------------------------------------------------------
    // Address selection for relays
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public void ResolveUdpBindAddress_NeverAdvertisesAWildcard()
    {
        Assert.AreEqual(IPAddress.Loopback, ProxyServer.ResolveUdpBindAddress(IPAddress.Any,
            AddressFamily.InterNetwork));
        Assert.AreEqual(IPAddress.IPv6Loopback, ProxyServer.ResolveUdpBindAddress(IPAddress.IPv6Any,
            AddressFamily.InterNetworkV6));
        Assert.AreEqual(IPAddress.Loopback, ProxyServer.ResolveUdpBindAddress(null, AddressFamily.InterNetwork));
    }

    [TestMethod]
    public void ResolveUdpBindAddress_UsesTheInterfaceTheClientReached()
    {
        var interfaceAddress = IPAddress.Parse("10.20.30.40");
        Assert.AreEqual(interfaceAddress,
            ProxyServer.ResolveUdpBindAddress(interfaceAddress, AddressFamily.InterNetwork));

        // A mapped form has to be unwrapped before it is advertised to an IPv4 client.
        Assert.AreEqual(interfaceAddress,
            ProxyServer.ResolveUdpBindAddress(interfaceAddress.MapToIPv6(), AddressFamily.InterNetwork));

        // A local address from the other family cannot serve this socket, so loopback is the safe answer.
        Assert.AreEqual(IPAddress.Loopback,
            ProxyServer.ResolveUdpBindAddress(IPAddress.IPv6Loopback, AddressFamily.InterNetwork));
    }

    [TestMethod]
    public void ResolveBindAddress_PrefersTheReachedInterfaceOverWildcard()
    {
        var interfaceAddress = IPAddress.Parse("192.0.2.10");
        Assert.AreEqual(interfaceAddress, ProxyServer.ResolveBindAddress(interfaceAddress));
        Assert.AreEqual(IPAddress.Loopback, ProxyServer.ResolveBindAddress(IPAddress.Any));
        Assert.AreEqual(IPAddress.IPv6Loopback, ProxyServer.ResolveBindAddress(IPAddress.IPv6Any));
        Assert.AreEqual(IPAddress.Loopback, ProxyServer.ResolveBindAddress(null));
    }

    [TestMethod]
    public void MatchesExpectedBindPeer_ComparesAcrossMappedForms()
    {
        Assert.IsTrue(ProxyServer.MatchesExpectedBindPeer(IPAddress.Loopback, IPAddress.Parse("127.0.0.1")));
        Assert.IsTrue(ProxyServer.MatchesExpectedBindPeer(IPAddress.Parse("127.0.0.1").MapToIPv6(),
            IPAddress.Loopback));
        Assert.IsFalse(ProxyServer.MatchesExpectedBindPeer(IPAddress.IPv6Loopback, IPAddress.Loopback));
    }

    // -------------------------------------------------------------------------------------
    // RFC 1961 framing
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public async Task GssapiFrames_WriteVerOneTypeOneWithBigEndianLength()
    {
        using var stream = new MemoryStream();
        await SocksGssapi.WriteFrameAsync(stream, SocksGssapi.MessageAuthentication,
            new byte[] { 0xAA, 0xBB, 0xCC }, CancellationToken.None);

        var written = stream.ToArray();
        CollectionAssert.AreEqual(new byte[] { 1, 1, 0, 3, 0xAA, 0xBB, 0xCC }, written);
    }

    [TestMethod]
    public async Task GssapiFrames_TokenLongerThanTheLengthFieldIsRejectedNotTruncated()
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksGssapi.WriteFrameAsync(stream, SocksGssapi.MessageAuthentication,
                new byte[ushort.MaxValue + 1], CancellationToken.None));

        Assert.AreEqual(0, stream.Length, "nothing may reach the wire for a rejected frame.");
    }

    [TestMethod]
    public void DefaultTargetName_UsesRcmdServiceForNamesAndNeutralizesLiterals()
    {
        Assert.AreEqual("rcmd/socks.example.test", AuthGssapi.DefaultTargetName("SOCKS.Example.Test"));

        // An address literal is not a Kerberos name, so the provider is given the neutral local form.
        Assert.AreEqual("rcmd/localhost", AuthGssapi.DefaultTargetName("127.0.0.1"));
        Assert.AreEqual("rcmd/localhost", AuthGssapi.DefaultTargetName("::1"));
    }

    // -------------------------------------------------------------------------------------
    // Endpoint defaults
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public void SocksProxyEndPoint_DefaultsToBoundedHandshakeAndBindWaits()
    {
        var endPoint = new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);

        Assert.AreEqual(TimeSpan.FromSeconds(30), endPoint.EffectiveHandshakeTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(60), endPoint.EffectiveBindTimeout);
        Assert.IsFalse(endPoint.EnableGssapiAuthentication);
        Assert.IsFalse(endPoint.BindRequiresExpectedAddress);
        Assert.IsFalse(endPoint.VerifyConnectBeforeReply);
    }

    [TestMethod]
    public void SocksProxyEndPoint_ZeroOrNegativeWaitsFallBackToTheDefaults()
    {
        var endPoint = new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            HandshakeTimeout = TimeSpan.Zero,
            BindTimeout = TimeSpan.FromSeconds(-1)
        };

        Assert.AreEqual(TimeSpan.FromSeconds(30), endPoint.EffectiveHandshakeTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(60), endPoint.EffectiveBindTimeout);
    }

    [TestMethod]
    public async Task ReadNullTerminated_CapRejectsAnOverlongFieldButStillDrainsToTheTerminator()
    {
        var payload = Encoding.ASCII.GetBytes(new string('x', 300) + "\0" + "tail");

        using var stream = new MemoryStream(payload);
        var (ok, value) = await SocksIo.ReadNullTerminatedAsync(stream, 255, CancellationToken.None);

        Assert.IsFalse(ok, "a 300-byte field must be rejected, not truncated into a valid-looking value.");
        Assert.AreEqual(string.Empty, value);

        // The reader drained to the NUL, so the next field is still correctly framed.
        var tail = new byte[4];
        Assert.IsTrue(await SocksIo.ReadExactAsync(stream, tail, 0, 4, CancellationToken.None));
        Assert.AreEqual("tail", Encoding.ASCII.GetString(tail));
    }

    [TestMethod]
    public async Task ReadNullTerminated_AtExactlyTheCapIsAccepted()
    {
        var payload = Encoding.ASCII.GetBytes(new string('y', 255) + "\0");
        using var stream = new MemoryStream(payload);

        var (ok, value) = await SocksIo.ReadNullTerminatedAsync(stream, 255, CancellationToken.None);
        Assert.IsTrue(ok);
        Assert.AreEqual(255, value.Length);
    }
}
