using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Network.Transparent;

namespace Titanium.Web.Proxy.UnitTests.TransparentRedirect;

/// <summary>
///     The transparent-redirect resolvers. The struct encoders and parsers are pure and fully covered
///     here; the kernel-bound paths are only asserted to decline gracefully, because a unit test must
///     never require a NAT rule, <c>CAP_NET_ADMIN</c>, root, or <c>/dev/pf</c>.
/// </summary>
[TestClass]
public class LinuxOriginalDestinationResolverTests
{
    private static byte[] SockAddrIn(string address, int port, ushort family = 2)
    {
        var bytes = new byte[16];
        bytes[0] = (byte)family;
        bytes[1] = (byte)(family >> 8);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)port);
        IPAddress.Parse(address).GetAddressBytes().CopyTo(bytes, 4);
        return bytes;
    }

    private static byte[] SockAddrIn6(string address, int port, ushort family = 10)
    {
        var bytes = new byte[28];
        bytes[0] = (byte)family;
        bytes[1] = (byte)(family >> 8);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)port);
        IPAddress.Parse(address).GetAddressBytes().CopyTo(bytes, 8);
        return bytes;
    }

    [TestMethod]
    public void ParseSockAddr_Ipv4_ReadsAddressAndPort()
    {
        var parsed = LinuxOriginalDestinationResolver.ParseSockAddr(SockAddrIn("203.0.113.7", 8443), false);

        Assert.IsNotNull(parsed);
        Assert.AreEqual("203.0.113.7", parsed.Value.hostName);
        Assert.AreEqual(8443, parsed.Value.port);
    }

    [TestMethod]
    public void ParseSockAddr_Ipv6_ReadsAddressAndPort()
    {
        var parsed = LinuxOriginalDestinationResolver.ParseSockAddr(SockAddrIn6("2001:db8::7", 443), true);

        Assert.IsNotNull(parsed);
        Assert.AreEqual(IPAddress.Parse("2001:db8::7").ToString(), parsed.Value.hostName);
        Assert.AreEqual(443, parsed.Value.port);
    }

    [DataTestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(7)]
    public void ParseSockAddr_TruncatedBuffer_IsNull(int length)
    {
        Assert.IsNull(LinuxOriginalDestinationResolver.ParseSockAddr(new byte[length], false));
    }

    [TestMethod]
    public void ParseSockAddr_ZeroPortOrUnspecifiedAddress_IsNull()
    {
        Assert.IsNull(LinuxOriginalDestinationResolver.ParseSockAddr(SockAddrIn("203.0.113.7", 0), false));
        Assert.IsNull(LinuxOriginalDestinationResolver.ParseSockAddr(SockAddrIn("0.0.0.0", 443), false));
        Assert.IsNull(LinuxOriginalDestinationResolver.ParseSockAddr(SockAddrIn6("::", 443), true));
    }

    [TestMethod]
    public void ParseSockAddr_UnknownFamily_IsNull()
    {
        Assert.IsNull(LinuxOriginalDestinationResolver.ParseSockAddr(SockAddrIn("203.0.113.7", 443, family: 0x99),
            false));
    }

    [TestMethod]
    public void ParseSockAddr_Ipv4LayoutTooShortForIpv6_IsRejected()
    {
        // Family says IPv6 but the buffer is only a sockaddr_in: reading it would run off the end.
        Assert.IsNull(LinuxOriginalDestinationResolver.ParseSockAddr(SockAddrIn("203.0.113.7", 443, family: 10),
            true));
    }

    [TestMethod]
    public void ResolveFromSocket_OnADirectConnection_ReturnsNullInsteadOfThrowing()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accept = listener.AcceptSocketAsync();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        using var server = accept.GetAwaiter().GetResult();

        var resolver = new LinuxOriginalDestinationResolver();
        var resolved = resolver.ResolveFromSocket(server);

        // A loopback connection has no NAT entry. Outside Linux the resolver must decline, and on Linux
        // the option is simply absent for a non-redirected socket - either way, null, never a throw.
        Assert.IsNull(resolved);
        listener.Stop();
    }

    [TestMethod]
    public void ResolveAsync_AlwaysDeclinesBecauseItHasNoSocket()
    {
        var resolver = new LinuxOriginalDestinationResolver();
        var task = resolver.ResolveAsync(new IPEndPoint(IPAddress.Loopback, 8080),
            new IPEndPoint(IPAddress.Loopback, 5555), "example.com", CancellationToken.None);
        Assert.IsNull(task.AsTask().GetAwaiter().GetResult());
    }

    [TestMethod]
    public void ResolveAsync_Cancelled_Throws()
    {
        var resolver = new LinuxOriginalDestinationResolver();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            resolver.ResolveAsync(new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
                null, cts.Token).AsTask().GetAwaiter().GetResult());
    }

    [TestMethod]
    public void ResolveFromSocket_NullSocket_IsRejected()
    {
        var resolver = new LinuxOriginalDestinationResolver();
        Assert.ThrowsExactly<ArgumentNullException>(() => resolver.ResolveFromSocket(null!));
    }

    [TestMethod]
    public void Constants_MatchTheLinuxKernelValues()
    {
        var actual1 = LinuxOriginalDestinationResolver.SoOriginalDst;
        Assert.AreEqual(80, actual1);
        var actual2 = LinuxOriginalDestinationResolver.Ip6tSoOriginalDst;
        Assert.AreEqual(80, actual2);
        var actual3 = LinuxOriginalDestinationResolver.IpTransparent;
        Assert.AreEqual(19, actual3);
        var actual4 = LinuxOriginalDestinationResolver.IpRecvOrigDstAddr;
        Assert.AreEqual(20, actual4);
        var actual5 = LinuxOriginalDestinationResolver.Ipv6Transparent;
        Assert.AreEqual(75, actual5);
        var actual6 = LinuxOriginalDestinationResolver.Ipv6RecvOrigDstAddr;
        Assert.AreEqual(74, actual6);
    }

    [TestMethod]
    public void EnableOptions_DeclineOnANonLinuxHostWithoutThrowing()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

        // On Linux this needs CAP_NET_ADMIN, which a unit test must not require; everywhere else it is
        // simply unsupported. Either way the answer is a bool, never an exception.
        _ = LinuxOriginalDestinationResolver.EnableTransparent(socket);
        _ = LinuxOriginalDestinationResolver.EnableReceiveOriginalDestination(socket);
        _ = LinuxOriginalDestinationResolver.HasUdpTransparentPrivilege();
        Assert.IsTrue(socket.Handle != IntPtr.Zero, "probing socket options leaves the socket usable");
    }

    [TestMethod]
    public void EnableOptions_RejectANullSocket()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            LinuxOriginalDestinationResolver.EnableTransparent(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            LinuxOriginalDestinationResolver.EnableReceiveOriginalDestination(null!));
    }
}

[TestClass]
public class MacOsPfOriginalDestinationResolverTests
{
    [TestMethod]
    public void DiocNatLook_IsTheDerivedBsdControlCode()
    {
        // _IOWR('D', 23, 0x54) = 0xC0000000 | (0x54 << 16) | ('D' << 8) | 23
        var actual7 = MacOsPfOriginalDestinationResolver.DiocNatLook;
        Assert.AreEqual(0xC0544400u | 23u, actual7);
        var actual8 = MacOsPfOriginalDestinationResolver.NatLookStructSize;
        Assert.AreEqual(0x54, actual8);
    }

    [TestMethod]
    public void BuildNatLookRequest_EncodesTheFiveTuple()
    {
        var request = MacOsPfOriginalDestinationResolver.BuildNatLookRequest(
            IPAddress.Parse("203.0.113.9"), 5555, IPAddress.Parse("127.0.0.1"), 8080, protocol: 6);

        Assert.AreEqual(MacOsPfOriginalDestinationResolver.NatLookStructSize, request.Length);

        // saddr at offset 0, daddr at 16 (each pf_addr is 16 bytes).
        CollectionAssert.AreEqual(IPAddress.Parse("203.0.113.9").GetAddressBytes(),
            request.AsSpan(0, 4).ToArray());
        CollectionAssert.AreEqual(IPAddress.Parse("127.0.0.1").GetAddressBytes(),
            request.AsSpan(16, 4).ToArray());

        Assert.AreEqual(2, request[70], "AF_INET");
        Assert.AreEqual(6, request[71], "IPPROTO_TCP");
        Assert.AreEqual(MacOsPfOriginalDestinationResolver.DirectionOut, request[72]);
        Assert.AreEqual(5555, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(76)));
        Assert.AreEqual(8080, BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(78)));
    }

    [TestMethod]
    public void BuildNatLookRequest_Ipv6_UsesTheIpv6FamilyCode()
    {
        var request = MacOsPfOriginalDestinationResolver.BuildNatLookRequest(
            IPAddress.Parse("2001:db8::9"), 5555, IPAddress.Parse("2001:db8::1"), 8080, protocol: 17);

        Assert.AreEqual(30, request[70], "AF_INET6 on macOS");
        Assert.AreEqual(17, request[71], "IPPROTO_UDP");
        Assert.AreEqual(16, request.AsSpan(0, 16).ToArray().Length);
    }

    [TestMethod]
    public void BuildNatLookRequest_RejectsOutOfRangePortsAndNullAddresses()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => MacOsPfOriginalDestinationResolver.BuildNatLookRequest(
            null!, 1, IPAddress.Loopback, 2, 6));
        Assert.ThrowsExactly<ArgumentNullException>(() => MacOsPfOriginalDestinationResolver.BuildNatLookRequest(
            IPAddress.Loopback, 1, null!, 2, 6));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => MacOsPfOriginalDestinationResolver.BuildNatLookRequest(
            IPAddress.Loopback, 0, IPAddress.Loopback, 2, 6));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => MacOsPfOriginalDestinationResolver.BuildNatLookRequest(
            IPAddress.Loopback, 1, IPAddress.Loopback, 65536, 6));
    }

    [TestMethod]
    public void TryParseNatLookResult_ReadsTheRedirectSourceAddress()
    {
        var reply = new byte[MacOsPfOriginalDestinationResolver.NatLookStructSize];
        reply[70] = 2; // AF_INET
        IPAddress.Parse("198.51.100.77").GetAddressBytes().CopyTo(reply, 32); // rsaddr
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(76), 443);

        var parsed = MacOsPfOriginalDestinationResolver.TryParseNatLookResult(reply);

        Assert.IsNotNull(parsed);
        Assert.AreEqual("198.51.100.77", parsed.Value.hostName);
        Assert.AreEqual(443, parsed.Value.port);
    }

    [TestMethod]
    public void TryParseNatLookResult_FallsBackToTheRedirectDestinationAddress()
    {
        var reply = new byte[MacOsPfOriginalDestinationResolver.NatLookStructSize];
        reply[70] = 2;
        IPAddress.Parse("198.51.100.88").GetAddressBytes().CopyTo(reply, 48); // rdaddr
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(78), 8443);

        var parsed = MacOsPfOriginalDestinationResolver.TryParseNatLookResult(reply);

        Assert.IsNotNull(parsed);
        Assert.AreEqual("198.51.100.88", parsed.Value.hostName);
        Assert.AreEqual(8443, parsed.Value.port, "With no source port, the destination port is used.");
    }

    [TestMethod]
    public void TryParseNatLookResult_TruncatedOrEmptyAddress_IsNull()
    {
        Assert.IsNull(MacOsPfOriginalDestinationResolver.TryParseNatLookResult(new byte[4]));

        var zeroed = new byte[MacOsPfOriginalDestinationResolver.NatLookStructSize];
        zeroed[70] = 2;
        Assert.IsNull(MacOsPfOriginalDestinationResolver.TryParseNatLookResult(zeroed));
    }

    [TestMethod]
    public void TryParseNatLookResult_UnknownFamily_IsNull()
    {
        var reply = new byte[MacOsPfOriginalDestinationResolver.NatLookStructSize];
        reply[70] = 0xEE;
        IPAddress.Parse("198.51.100.1").GetAddressBytes().CopyTo(reply, 32);
        Assert.IsNull(MacOsPfOriginalDestinationResolver.TryParseNatLookResult(reply));
    }

    [TestMethod]
    public void TryParseNatLookResult_ZeroPorts_IsNull()
    {
        var reply = new byte[MacOsPfOriginalDestinationResolver.NatLookStructSize];
        reply[70] = 2;
        IPAddress.Parse("198.51.100.1").GetAddressBytes().CopyTo(reply, 32);
        Assert.IsNull(MacOsPfOriginalDestinationResolver.TryParseNatLookResult(reply));
    }

    [TestMethod]
    public void ReadFromSocket_OutsideMacOs_DeclinesWithoutThrow()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accept = listener.AcceptSocketAsync();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        using var server = accept.GetAwaiter().GetResult();

        Assert.IsNull(MacOsPfOriginalDestinationResolver.ReadFromSocket(server));
        listener.Stop();
    }

    [TestMethod]
    public void ResolveAsync_DeclinesBecauseItHasNoSocket()
    {
        var resolver = new MacOsPfOriginalDestinationResolver();
        var resolved = resolver.ResolveAsync(new IPEndPoint(IPAddress.Loopback, 8080),
            new IPEndPoint(IPAddress.Loopback, 5555), null, CancellationToken.None).AsTask().GetAwaiter()
            .GetResult();
        Assert.IsNull(resolved);
    }

    [TestMethod]
    public void ResolveAsync_Cancelled_Throws()
    {
        var resolver = new MacOsPfOriginalDestinationResolver();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            resolver.ResolveAsync(new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2),
                null, cts.Token).AsTask().GetAwaiter().GetResult());
    }

    [TestMethod]
    public void ResolveFromSocket_NullSocket_IsRejected()
    {
        var resolver = new MacOsPfOriginalDestinationResolver();
        Assert.ThrowsExactly<ArgumentNullException>(() => resolver.ResolveFromSocket(null!));
    }

    [TestMethod]
    public void HasNatLookPrivilege_OutsideMacOs_IsFalse()
    {
        if (OperatingSystem.IsMacOS()) return;
        Assert.IsFalse(MacOsPfOriginalDestinationResolver.HasNatLookPrivilege());
    }

    [TestMethod]
    public void PfDevicePath_IsTheSystemPath()
    {
        var actual9 = MacOsPfOriginalDestinationResolver.PfDevicePath;
        Assert.AreEqual("/dev/pf", actual9);
    }
}

[TestClass]
public class OriginalDestinationResolverFactoryTests
{
    [TestMethod]
    public void Create_PlatformOverride_ReturnsTheExpectedResolverOrNull()
    {
        Assert.IsInstanceOfType<LinuxOriginalDestinationResolver>(OriginalDestinationResolverFactory.Create(
            OriginalDestinationResolverFactory.ResolverPlatform.Linux));
        Assert.IsInstanceOfType<MacOsPfOriginalDestinationResolver>(OriginalDestinationResolverFactory.Create(
            OriginalDestinationResolverFactory.ResolverPlatform.MacOs));

        // Windows has no built-in resolver: a deployment supplies one from its redirect driver.
        Assert.IsNull(OriginalDestinationResolverFactory.Create(
            OriginalDestinationResolverFactory.ResolverPlatform.Windows));
    }

    [TestMethod]
    public void Detect_MatchesTheRunningHost()
    {
        var detected = OriginalDestinationResolverFactory.Detect();
        if (OperatingSystem.IsMacOS())
            Assert.AreEqual(OriginalDestinationResolverFactory.ResolverPlatform.MacOs, detected);
        else if (OperatingSystem.IsLinux())
            Assert.AreEqual(OriginalDestinationResolverFactory.ResolverPlatform.Linux, detected);
        else
            Assert.AreEqual(OriginalDestinationResolverFactory.ResolverPlatform.Windows, detected);
    }

    [TestMethod]
    public void IsAvailable_Windows_IsFalse()
    {
        Assert.IsFalse(OriginalDestinationResolverFactory.IsAvailable(
            platformOverride: OriginalDestinationResolverFactory.ResolverPlatform.Windows));
    }

    [TestMethod]
    public void IsAvailable_Linux_IsTrueWithoutExtraPrivilege()
    {
        Assert.IsTrue(OriginalDestinationResolverFactory.IsAvailable(
            platformOverride: OriginalDestinationResolverFactory.ResolverPlatform.Linux),
            "Reading a redirected TCP socket's NAT state needs no capability.");
    }

    [TestMethod]
    public void IsAvailable_MacOs_ReflectsThePacketFilterDevice()
    {
        var available = OriginalDestinationResolverFactory.IsAvailable(
            platformOverride: OriginalDestinationResolverFactory.ResolverPlatform.MacOs);
        Assert.AreEqual(OperatingSystem.IsMacOS() && MacOsPfOriginalDestinationResolver.HasNatLookPrivilege(),
            available);
    }

    [TestMethod]
    public void TryAssign_LeavesAnExplicitResolverAlone()
    {
        var endPoint = new Models.TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        var explicitResolver = new RecordingResolver();
        endPoint.OriginalDestinationResolver = explicitResolver;

        var assigned = OriginalDestinationResolverFactory.TryAssign(endPoint,
            platformOverride: OriginalDestinationResolverFactory.ResolverPlatform.Linux);

        Assert.IsFalse(assigned);
        Assert.AreSame(explicitResolver, endPoint.OriginalDestinationResolver);
    }

    [TestMethod]
    public void TryAssign_OnWindowsWithNothingConfigured_AssignsNothing()
    {
        var endPoint = new Models.TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        var assigned = OriginalDestinationResolverFactory.TryAssign(endPoint,
            platformOverride: OriginalDestinationResolverFactory.ResolverPlatform.Windows);

        Assert.IsFalse(assigned);
        Assert.IsNull(endPoint.OriginalDestinationResolver);
    }

    [TestMethod]
    public void TryAssign_OnLinux_AssignsThePlatformResolver()
    {
        var endPoint = new Models.TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        var assigned = OriginalDestinationResolverFactory.TryAssign(endPoint,
            platformOverride: OriginalDestinationResolverFactory.ResolverPlatform.Linux);

        Assert.IsTrue(assigned);
        Assert.IsInstanceOfType<LinuxOriginalDestinationResolver>(endPoint.OriginalDestinationResolver);
    }

    [TestMethod]
    public void TryAssign_RejectsANullEndPoint()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => OriginalDestinationResolverFactory.TryAssign(null!));
    }

    /// <summary>A resolver that records its calls, so a test can assert who was consulted.</summary>
    private sealed class RecordingResolver : Network.Quic.IOriginalDestinationResolver
    {
        public ValueTask<(string hostName, int port)?> ResolveAsync(IPEndPoint localEndPoint,
            IPEndPoint remoteEndPoint, string? sniHostName, CancellationToken cancellationToken) =>
            new(((string, int)?)null);
    }
}
