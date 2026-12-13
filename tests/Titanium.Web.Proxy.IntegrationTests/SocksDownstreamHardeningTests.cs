using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Phase 6 downstream SOCKS hardening: SOCKS4a resolution, capped fields, protocol error replies instead
///     of silent drops, handshake timeout, SOCKS4/SOCKS5 BIND, and the endpoint configuration surface.
///     Every listener and peer here is bound to loopback so no Windows Firewall prompt is possible.
/// </summary>
[DoNotParallelize]
[TestClass]
public class SocksDownstreamHardeningTests
{
    private static TestServer sharedServer = null!;

    [ClassInitialize]
    public static void ClassSetup(TestContext _) =>
        sharedServer = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void ClassCleanup() => sharedServer?.Dispose();

    // -------------------------------------------------------------------------------------
    // SOCKS4a
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4a_DomainRequest_ResolvesThroughTheListenerAndRelays()
    {
        using var suite = new TestSuite(sharedServer);
        var server = suite.GetServer();
        server.HandleTcpRequest(async context =>
        {
            var result = await context.Transport.Input.ReadAsync();
            if (!result.Buffer.IsEmpty)
                foreach (var segment in result.Buffer)
                    await context.Transport.Output.WriteAsync(segment.ToArray());
            context.Transport.Input.AdvanceTo(result.Buffer.End);
            context.Transport.Output.Complete();
        });

        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        // SOCKS4a: 0.0.0.1 with a non-zero fourth octet plus a NUL-terminated domain after the USERID.
        var request = new List<byte> { 0x04, 0x01, 0x00, 0x00 };
        request.AddRange(new byte[] { 0, 0, 0, 1 });
        request.AddRange(Encoding.ASCII.GetBytes("user"));
        request.Add(0);
        request.AddRange(Encoding.ASCII.GetBytes("localhost"));
        request.Add(0);
        var port = server.TcpListeningPort;
        request[2] = (byte)(port >> 8);
        request[3] = (byte)port;

        await stream.WriteAsync(request.ToArray());

        var reply = new byte[8];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(90, reply[1], "SOCKS4a CONNECT must be granted.");

        var payload = new byte[] { 1, 2, 3, 4 };
        await stream.WriteAsync(payload);
        var echoed = await ReadAvailableAsync(stream, payload.Length);
        CollectionAssert.AreEqual(payload, echoed, "the SOCKS4a tunnel must relay the payload unchanged.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4_OverlongUserId_IsRejectedWithCd91()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        var request = new List<byte> { 0x04, 0x01, 0x00, 0x50, 127, 0, 0, 1 };
        request.AddRange(Encoding.ASCII.GetBytes(new string('u', 400)));
        request.Add(0);
        await stream.WriteAsync(request.ToArray());

        var reply = new byte[8];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(91, reply[1],
            "a USERID past the 255-byte cap must be rejected with CD=91 instead of exhausting the reader.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4_OverlongDomain_IsRejectedWithCd91()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        var request = new List<byte> { 0x04, 0x01, 0x00, 0x50, 0, 0, 0, 1, 0 };
        request.AddRange(Encoding.ASCII.GetBytes(new string('d', 300)));
        request.Add(0);
        await stream.WriteAsync(request.ToArray());

        var reply = new byte[8];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(91, reply[1], "a domain past the 255-byte cap must be rejected with CD=91.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4_UnsupportedCommand_IsRejectedWithCd91()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await stream.WriteAsync(new byte[] { 0x04, 0x09, 0x00, 0x50, 127, 0, 0, 1, 0x00 });

        var reply = new byte[8];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(91, reply[1], "an unknown SOCKS4 command must answer CD=91, not drop the connection.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4_WhenAuthIsConfigured_RejectsWithCd91()
    {
        using var proxy = BuildSocksProxy(endpoint => endpoint.AuthenticateUserFunc = _ => Task.FromResult(true));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        var request = new List<byte> { 0x04, 0x01, 0x00, 0x50 };
        request.AddRange(IPAddress.Loopback.GetAddressBytes());
        request.Add(0);
        await stream.WriteAsync(request.ToArray());

        var reply = new byte[8];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(91, reply[1], "SOCKS4 cannot carry a password, so an authenticated listener must reject it.");
    }

    // -------------------------------------------------------------------------------------
    // SOCKS5 protocol error replies
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_UnsupportedAddressType_RepliesRep08()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        // CMD=CONNECT, ATYP=0x09 (not defined by RFC 1928).
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x09 });

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(5, reply[0]);
        Assert.AreEqual(0x08, reply[1], "an unsupported ATYP must answer REP=0x08.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_UnsupportedCommand_RepliesRep07()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        // CMD=0x05 is not one of CONNECT/BIND/UDP ASSOCIATE.
        await stream.WriteAsync(new byte[] { 0x05, 0x05, 0x00, 0x01, 127, 0, 0, 1, 0, 80 });

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(0x07, reply[1], "an unsupported command must answer REP=0x07.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_VerifyConnectBeforeReply_MapsRefusedToRep05()
    {
        // A port nothing listens on: verification then has to answer 0x05 instead of granting.
        var deadPort = await GetClosedLoopbackPortAsync();
        using var proxy = BuildSocksProxy(endpoint => endpoint.VerifyConnectBeforeReply = true);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        await stream.WriteAsync(new byte[]
        {
            0x05, 0x01, 0x00, 0x01, 127, 0, 0, 1, (byte)(deadPort >> 8), (byte)(deadPort & 0xFF)
        });

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(0x05, reply[1], "a refused CONNECT target must answer REP=0x05.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_VerifyConnectBeforeReply_GrantsWhenTheTargetListens()
    {
        using var suite = new TestSuite(sharedServer);
        var server = suite.GetServer();
        server.HandleTcpRequest(async context =>
        {
            var result = await context.Transport.Input.ReadAsync();
            context.Transport.Input.AdvanceTo(result.Buffer.End);
            context.Transport.Output.Complete();
        });

        var port = server.TcpListeningPort;
        using var proxy = BuildSocksProxy(endpoint => endpoint.VerifyConnectBeforeReply = true);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        await stream.WriteAsync(new byte[]
        {
            0x05, 0x01, 0x00, 0x01, 127, 0, 0, 1, (byte)(port >> 8), (byte)(port & 0xFF)
        });

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(0x00, reply[1], "a listening target must still be granted.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_VerifyConnectBeforeReply_MapsUnknownHostToRep04()
    {
        using var proxy = BuildSocksProxy(endpoint =>
        {
            endpoint.VerifyConnectBeforeReply = true;
            endpoint.HandshakeTimeout = TimeSpan.FromSeconds(20);
        });
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        var host = Encoding.ASCII.GetBytes("no-such-host.invalid");
        var request = new List<byte> { 0x05, 0x01, 0x00, 0x03, (byte)host.Length };
        request.AddRange(host);
        request.AddRange(new byte[] { 0x00, 0x50 });
        await stream.WriteAsync(request.ToArray());

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(0x04, reply[1], "an unresolvable host must answer REP=0x04 (host unreachable).");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_ZeroPort_IsRejectedBeforeAnyGrant()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 127, 0, 0, 1, 0, 0 });

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.AreNotEqual(0x00, reply[1], "DST.PORT 0 cannot name a TCP target and must not be granted.");
    }

    // -------------------------------------------------------------------------------------
    // Handshake timeout
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public async Task HandshakeTimeout_ClosesASilentClient()
    {
        using var proxy = BuildSocksProxy(endpoint => endpoint.HandshakeTimeout = TimeSpan.FromMilliseconds(300));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        // Say nothing at all: the listener must give up rather than hold the socket forever. Either a clean
        // EOF or a reset proves it closed; the failure this guards against is a read that never returns.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[16];
        try
        {
            var read = await stream.ReadAsync(buffer, cts.Token);
            Assert.AreEqual(0, read, "the silent client must be closed by the handshake timeout.");
        }
        catch (IOException)
        {
            // A reset close is the same outcome: the listener did not keep the socket.
        }
    }

    // -------------------------------------------------------------------------------------
    // BIND
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_Bind_RepliesTwiceThenRelaysBothDirections()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        await stream.WriteAsync(new byte[] { 0x05, 0x02, 0x00, 0x01, 0, 0, 0, 0, 0, 0 });

        var first = new byte[10];
        await ReadExactAsync(stream, first);
        Assert.AreEqual(0x00, first[1], "the first BIND reply must grant the request.");
        var bindPort = (first[8] << 8) | first[9];
        Assert.AreNotEqual(0, bindPort, "the first BIND reply must name the port the listener bound.");

        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, bindPort);
        var peerStream = peer.GetStream();

        var second = new byte[10];
        await ReadExactAsync(stream, second);
        Assert.AreEqual(0x00, second[1], "the second BIND reply arrives once the peer connected.");
        Assert.AreEqual(1, second[3]);

        var outbound = Encoding.ASCII.GetBytes("hello-peer");
        await stream.WriteAsync(outbound);
        var atPeer = await ReadAvailableAsync(peerStream, outbound.Length);
        CollectionAssert.AreEqual(outbound, atPeer);

        var inbound = Encoding.ASCII.GetBytes("hello-client");
        await peerStream.WriteAsync(inbound);
        var atClient = await ReadAvailableAsync(stream, inbound.Length);
        CollectionAssert.AreEqual(inbound, atClient);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks4_Bind_AnswersBothRepliesAndRelays()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        var request = new List<byte> { 0x04, 0x02, 0x00, 0x00 };
        request.AddRange(IPAddress.Loopback.GetAddressBytes());
        request.Add(0);
        await stream.WriteAsync(request.ToArray());

        var first = new byte[8];
        await ReadExactAsync(stream, first);
        Assert.AreEqual(90, first[1], "the first SOCKS4 BIND reply must grant the request.");
        var bindPort = (first[2] << 8) | first[3];
        Assert.AreNotEqual(0, bindPort);

        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, bindPort);
        var peerStream = peer.GetStream();

        var second = new byte[8];
        await ReadExactAsync(stream, second);
        Assert.AreEqual(90, second[1], "the second SOCKS4 BIND reply must also grant.");

        var payload = new byte[] { 0x55, 0x66 };
        await peerStream.WriteAsync(payload);
        CollectionAssert.AreEqual(payload, await ReadAvailableAsync(stream, payload.Length));
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_Bind_TimesOutWithAFailureReplyWhenNoPeerConnects()
    {
        using var proxy = BuildSocksProxy(endpoint => endpoint.BindTimeout = TimeSpan.FromMilliseconds(400));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        await stream.WriteAsync(new byte[] { 0x05, 0x02, 0x00, 0x01, 0, 0, 0, 0, 0, 0 });

        var first = new byte[10];
        await ReadExactAsync(stream, first);
        Assert.AreEqual(0x00, first[1]);

        var failure = new byte[10];
        await ReadExactAsync(stream, failure);
        Assert.AreNotEqual(0x00, failure[1],
            "a BIND with no inbound peer must fail with a SOCKS reply, not hang or drop silently.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_Bind_WithExpectedAddress_AcceptsTheMatchingPeer()
    {
        using var proxy = BuildSocksProxy(endpoint =>
        {
            endpoint.BindRequiresExpectedAddress = true;
            endpoint.BindTimeout = TimeSpan.FromSeconds(10);
        });
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);
        var expected = IPAddress.Loopback.GetAddressBytes();
        await stream.WriteAsync(new byte[]
        {
            0x05, 0x02, 0x00, 0x01, expected[0], expected[1], expected[2], expected[3], 0, 80
        });

        var first = new byte[10];
        await ReadExactAsync(stream, first);
        var bindPort = (first[8] << 8) | first[9];

        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Loopback, bindPort);

        var second = new byte[10];
        await ReadExactAsync(stream, second);
        Assert.AreEqual(0x00, second[1], "the peer from the expected address must be accepted.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_Bind_WithExpectedAddress_IgnoresAPeerFromAnotherAddress()
    {
        using var proxy = BuildSocksProxy(endpoint =>
        {
            endpoint.BindRequiresExpectedAddress = true;
            endpoint.BindTimeout = TimeSpan.FromMilliseconds(500);
        });
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await NegotiateNoAuthAsync(stream);

        // Expect 192.0.2.10, which no loopback peer can present: a 127.0.0.1 connection must be refused and
        // the BIND must then time out with a failure reply rather than hand the tunnel to the wrong peer.
        await stream.WriteAsync(new byte[] { 0x05, 0x02, 0x00, 0x01, 192, 0, 2, 10, 0, 80 });

        var first = new byte[10];
        await ReadExactAsync(stream, first);
        var bindPort = (first[8] << 8) | first[9];

        using (var stray = new TcpClient())
        {
            await stray.ConnectAsync(IPAddress.Loopback, bindPort);
        }

        var failure = new byte[10];
        await ReadExactAsync(stream, failure);
        Assert.AreNotEqual(0x00, failure[1],
            "a peer that is not the expected address must never receive the grant.");
    }

    // -------------------------------------------------------------------------------------
    // Configuration surface
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public void SocksProxyEndPoint_SurfacesHandshakeGssapiAndBindKnobs()
    {
        var endPoint = new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            HandshakeTimeout = TimeSpan.FromSeconds(5),
            BindTimeout = TimeSpan.FromSeconds(9),
            BindRequiresExpectedAddress = true,
            VerifyConnectBeforeReply = true,
            EnableGssapiAuthentication = true,
            GssapiPackage = "Kerberos"
        };

        Assert.AreEqual(TimeSpan.FromSeconds(5), endPoint.EffectiveHandshakeTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(9), endPoint.EffectiveBindTimeout);
        Assert.IsTrue(endPoint.BindRequiresExpectedAddress);
        Assert.IsTrue(endPoint.VerifyConnectBeforeReply);
        Assert.IsTrue(endPoint.EnableGssapiAuthentication);
        Assert.AreEqual("Kerberos", endPoint.GssapiPackage);
    }

    // -------------------------------------------------------------------------------------
    // SOCKS5 GSS-API (RFC 1961) greeting
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_Gssapi_IsOfferedOnlyWhenEnabled()
    {
        using var proxy = BuildSocksProxy();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        // A client that can only do GSS-API must be told there is no acceptable method by default.
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x01 });
        var reply = new byte[2];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(0xFF, reply[1], "GSS-API must not be offered unless the endpoint opts in.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_Gssapi_CompletesAnRfc1961GreetingWhenEnabled()
    {
        using var suite = new TestSuite(sharedServer);
        var server = suite.GetServer();
        server.HandleRequest(context => context.Response.WriteAsync("gssapi-ok"));

        using var proxy = BuildSocksProxy(endpoint => endpoint.EnableGssapiAuthentication = true);
        var port = server.HttpListeningPort;

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x01 });
        var method = new byte[2];
        await ReadExactAsync(stream, method);
        Assert.AreEqual(0x01, method[1], "an opted-in listener must select RFC 1961 method 0x01.");

        // Drive the client half of RFC 1961 with the platform provider, exactly as a SOCKS5 client would.
        using var authentication = new System.Net.Security.NegotiateAuthentication(
            new System.Net.Security.NegotiateAuthenticationClientOptions
            {
                Package = "Negotiate",
                TargetName = "rcmd/localhost",
                Credential = CredentialCache.DefaultNetworkCredentials,
                RequiredProtectionLevel = System.Net.Security.ProtectionLevel.None
            });

        byte[]? incoming = null;
        for (var round = 0; round < 8; round++)
        {
            var outgoing = authentication.GetOutgoingBlob(incoming, out var status);
            if (status is not (System.Net.Security.NegotiateAuthenticationStatusCode.Completed
                or System.Net.Security.NegotiateAuthenticationStatusCode.ContinueNeeded))
            {
                Assert.Fail($"the client provider could not continue the RFC 1961 greeting: {status}");
            }

            if (outgoing is { Length: > 0 })
            {
                var frame = new byte[4 + outgoing.Length];
                frame[0] = 1;
                frame[1] = 1;
                frame[2] = (byte)(outgoing.Length >> 8);
                frame[3] = (byte)(outgoing.Length & 0xFF);
                outgoing.CopyTo(frame, 4);
                await stream.WriteAsync(frame);
            }

            // A completed provider has already consumed the acceptor's last token, so there is no further
            // frame to read: the next bytes on the wire are the reply to the SOCKS request below.
            if (status == System.Net.Security.NegotiateAuthenticationStatusCode.Completed) break;

            var header = new byte[4];
            await ReadExactAsync(stream, header);
            Assert.AreEqual(1, header[0], "RFC 1961 frames use version 1.");
            Assert.AreEqual(1, header[1], "the acceptor answers with MTYP 1 (authentication).");

            var length = (header[2] << 8) | header[3];
            incoming = new byte[length];
            if (length > 0) await ReadExactAsync(stream, incoming);
        }

        Assert.IsTrue(authentication.IsAuthenticated,
            "the RFC 1961 greeting must complete against the platform provider.");

        var host = Encoding.ASCII.GetBytes("localhost");
        var connect = new List<byte> { 0x05, 0x01, 0x00, 0x03, (byte)host.Length };
        connect.AddRange(host);
        connect.AddRange(new byte[] { (byte)(port >> 8), (byte)(port & 0xFF) });
        await stream.WriteAsync(connect.ToArray());

        var granted = new byte[10];
        await ReadExactAsync(stream, granted);
        Assert.AreEqual(0x00, granted[1], "the request after a completed greeting must be granted.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task Socks5_UserPass_IsPreferredOverGssapiWhenBothAreConfigured()
    {
        var sawUser = string.Empty;
        using var proxy = BuildSocksProxy(endpoint =>
        {
            endpoint.EnableGssapiAuthentication = true;
            endpoint.AuthenticateUserFunc = args =>
            {
                sawUser = args.UserName;
                return Task.FromResult(args.UserName == "ada" && args.Password == "pw");
            };
        });

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        // The client offers both. Credentials win, because a validator is an explicit operator decision.
        await stream.WriteAsync(new byte[] { 0x05, 0x02, 0x01, 0x02 });
        var method = new byte[2];
        await ReadExactAsync(stream, method);
        Assert.AreEqual(0x02, method[1]);

        var user = Encoding.ASCII.GetBytes("ada");
        var password = Encoding.ASCII.GetBytes("pw");
        var frame = new List<byte> { 0x01, (byte)user.Length };
        frame.AddRange(user);
        frame.Add((byte)password.Length);
        frame.AddRange(password);
        await stream.WriteAsync(frame.ToArray());

        var status = new byte[2];
        await ReadExactAsync(stream, status);
        Assert.AreEqual(0x00, status[1]);
        Assert.AreEqual("ada", sawUser);
    }

    private static ProxyServer BuildSocksProxy(Action<SocksProxyEndPoint>? configure = null)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        var endPoint = new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        configure?.Invoke(endPoint);
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return proxy;
    }

    private static async Task NegotiateNoAuthAsync(NetworkStream stream)
    {
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
        var reply = new byte[2];
        await ReadExactAsync(stream, reply);
        Assert.AreEqual(0x00, reply[1], "the listener must select no-auth when nothing is configured.");
    }

    private static async Task<int> GetClosedLoopbackPortAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await Task.Yield();
        return port;
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cts.Token);
            if (read == 0) throw new IOException("the SOCKS connection closed early.");
            offset += read;
        }
    }

    private static async Task<byte[]> ReadAvailableAsync(NetworkStream stream, int expected)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new byte[expected];
        var offset = 0;
        while (offset < expected)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cts.Token);
            if (read == 0) break;
            offset += read;
        }

        return offset == expected ? buffer : buffer[..offset];
    }
}
