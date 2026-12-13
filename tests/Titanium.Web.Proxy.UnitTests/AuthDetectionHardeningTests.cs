using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Network.WinAuth.Security;
using Titanium.Web.Proxy.ProxySocket.Authentication;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using ProxySock = Titanium.Web.Proxy.ProxySocket.ProxySocket;
using ProxyTypes = Titanium.Web.Proxy.ProxySocket.ProxyTypes;
using SocksProxyException = Titanium.Web.Proxy.ProxySocket.ProxyException;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Phase 1 correctness/security hardening for upstream SOCKS5, downstream proxy
///     authorization, and pass-through NTLM/Negotiate connection pinning.
/// </summary>
[TestClass]
public class AuthDetectionHardeningTests
{
    private const byte Ver5 = 0x05;
    private const byte MethodNoAuth = 0x00;
    private const byte MethodUserPass = 0x02;

    // -------------------------------------------------------------------------------------
    // SOCKS5 upstream: CONNECT reply REP handling
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(20 * 1000)]
    public async Task Socks5_ConnectReply_RepNonZero_ThrowsProxyExceptionCarryingSocksError()
    {
        var peer = new FakeSocksPeer(
            // Greeting, then method selection success, then a CONNECT reply with REP = 5 (refused).
            ReadGreetingThenReply(MethodNoAuth),
            ReadFixedThenReply(10, new byte[] { Ver5, 0x05, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }));

        using var sock = await SocksSocketAsync(peer, user: "", pass: "");
        var ar = sock.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null);

        var ex = Assert.ThrowsExactly<SocksProxyException>(() => sock.EndConnect(ar));
        // The REP byte must survive into the message - a swallowed/garbled REP is the bug.
        StringAssert.Contains(ex.Message, "Connection refused");
        await peer.Completion;
    }

    [TestMethod]
    [Timeout(20 * 1000)]
    public async Task Socks5_ConnectReply_VersionNotFive_ThrowsProtocolViolation()
    {
        var peer = new FakeSocksPeer(
            ReadGreetingThenReply(MethodNoAuth),
            ReadFixedThenReply(10, new byte[] { 0x04, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }));

        using var sock = await SocksSocketAsync(peer, user: "", pass: "");
        var ar = sock.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null);

        Assert.ThrowsExactly<ProtocolViolationException>(() => sock.EndConnect(ar));
        await peer.Completion;
    }

    [TestMethod]
    [Timeout(20 * 1000)]
    public async Task Socks5_ConnectReply_RepNonZero_DoesNotReadBoundAddressOrSucceed()
    {
        // A failed CONNECT must fail immediately: no bound-address bytes are sent, so a handler
        // that ignored REP would block forever waiting for an address that never arrives.
        var peer = new FakeSocksPeer(
            ReadGreetingThenReply(MethodNoAuth),
            ReadFixedThenReply(10, new byte[] { Ver5, 0x04, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }));

        using var sock = await SocksSocketAsync(peer, user: "", pass: "");
        var ar = sock.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null);

        var ex = Assert.ThrowsExactly<SocksProxyException>(() => sock.EndConnect(ar));
        StringAssert.Contains(ex.Message, "Host unreachable");
        await peer.Completion;
    }

    // -------------------------------------------------------------------------------------
    // SOCKS5 upstream: method offer / downgrade resistance
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(20 * 1000)]
    public async Task Socks5_WithoutCredentials_OffersOnlyNoAuthentication()
    {
        var peer = new FakeSocksPeer(
            ReadGreetingThenReply(MethodNoAuth),
            ReadFixedThenReply(10, new byte[] { Ver5, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }));

        using var sock = await SocksSocketAsync(peer, user: "", pass: "");
        sock.EndConnect(sock.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null));

        await peer.Completion;
        Assert.AreEqual(MethodNoAuth, peer.OfferedMethod);
    }

    [TestMethod]
    [Timeout(20 * 1000)]
    public async Task Socks5_WithCredentials_OffersOnlyUsernamePassword()
    {
        var peer = new FakeSocksPeer(
            ReadGreetingThenReply(MethodUserPass),
            ReadUserPassThenReply(0x00),
            ReadFixedThenReply(10, new byte[] { Ver5, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }));

        using var sock = await SocksSocketAsync(peer, user: "alice", pass: "secret");
        sock.EndConnect(sock.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null));

        await peer.Completion;
        Assert.AreEqual(MethodUserPass, peer.OfferedMethod, "credentials must force the 0x02 offer");
        Assert.AreEqual("alice", peer.UserName);
        Assert.AreEqual("secret", peer.Password);
    }

    [TestMethod]
    [Timeout(20 * 1000)]
    public async Task Socks5_ServerSelectsNoAuthentication_WhenCredentialsConfigured_IsRejected()
    {
        // The server "chooses" 0x00 although only 0x02 was offered: honoring that would silently
        // drop the caller's credentials, so the handshake must fail instead.
        var peer = new FakeSocksPeer(ReadGreetingThenReply(MethodNoAuth));

        using var sock = await SocksSocketAsync(peer, user: "alice", pass: "secret");
        var ar = sock.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null);

        var ex = Assert.ThrowsExactly<SocksProxyException>(() => sock.EndConnect(ar));
        StringAssert.Contains(ex.Message, "not offered");
        await peer.Completion;
    }

    [TestMethod]
    [Timeout(20 * 1000)]
    public async Task Socks5_LargeCredentialPayload_DeliversWholeHandshake()
    {
        // 200-byte user + 200-byte password means a ~403-byte RFC 1929 subnegotiation, larger than
        // a single small socket write is guaranteed to accept, so this exercises the drain loop.
        var user = new string('u', 200);
        var pass = new string('p', 200);
        var peer = new FakeSocksPeer(
            ReadGreetingThenReply(MethodUserPass),
            ReadUserPassThenReply(0x00),
            ReadFixedThenReply(10, new byte[] { Ver5, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }));

        using var sock = await SocksSocketAsync(peer, user, pass);
        sock.EndConnect(sock.BeginConnect(IPAddress.Parse("1.2.3.4"), 80, null, null));

        await peer.Completion;
        Assert.AreEqual(user, peer.UserName);
        Assert.AreEqual(pass, peer.Password);
    }

    // -------------------------------------------------------------------------------------
    // RFC 1929 field validation and reply version
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public void AuthUserPass_UsernameOver255Utf8Bytes_Throws()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var ex = Assert.ThrowsExactly<ArgumentException>(() => _ = new AuthUserPass(socket,
            new string('a', 256), "p"));
        StringAssert.Contains(ex.Message, "255");
    }

    [TestMethod]
    public void AuthUserPass_PasswordOver255Utf8Bytes_Throws()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Assert.ThrowsExactly<ArgumentException>(() => _ = new AuthUserPass(socket,
            "u", new string('b', 256)));
    }

    [TestMethod]
    public void AuthUserPass_MultibyteValueUnderCharLimitButOverByteLimit_Throws()
    {
        // 130 characters is well under 255, but each 'é' is 2 UTF-8 bytes -> 260 bytes.
        var value = new string('\u00e9', 130);
        Assert.AreEqual(130, value.Length);
        Assert.AreEqual(260, Encoding.UTF8.GetByteCount(value));

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Assert.ThrowsExactly<ArgumentException>(() => _ = new AuthUserPass(socket, value, "p"));
    }

    [TestMethod]
    public void AuthUserPass_MultibyteValueWithinByteLimit_EncodesByteLengthPrefix()
    {
        // 100 x 'é' = 200 bytes: the length prefix must be the byte count (200), not char count.
        var user = new string('\u00e9', 100);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var auth = new AuthUserPass(socket, user, "pw");

        var length = (int)typeof(AuthUserPass)
            .GetMethod("GetAuthenticationLength", System.Reflection.BindingFlags.Instance |
                                                   System.Reflection.BindingFlags.NonPublic)!
            .Invoke(auth, null)!;
        Assert.AreEqual(3 + 200 + 2, length);

        var buffer = new byte[length];
        typeof(AuthUserPass)
            .GetMethod("GetAuthenticationBytes", System.Reflection.BindingFlags.Instance |
                                                 System.Reflection.BindingFlags.NonPublic)!
            .Invoke(auth, [buffer.AsMemory()]);

        Assert.AreEqual(1, buffer[0], "subnegotiation version");
        Assert.AreEqual(200, buffer[1], "ULEN must be the UTF-8 byte count");
        // Layout: VER(1) ULEN(1) UNAME(200) PLEN(1) PASSWD(2)
        Assert.AreEqual(2, buffer[202], "PLEN must be the UTF-8 byte count");
        Assert.AreEqual("pw", Encoding.UTF8.GetString(buffer, 203, 2));
    }

    [TestMethod]
    [Timeout(20 * 1000)]
    public async Task AuthUserPass_ReplyVersionNotOne_Throws()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var server = await listener.AcceptSocketAsync();

        var result = new TaskCompletionSource<Exception?>();
        var auth = new AuthUserPass(server, "u", "p");
        auth.BeginAuthenticate(ex => result.TrySetResult(ex));

        using var stream = client.GetStream();
        await ReadUserPassAsync(stream);
        // VER = 2: not RFC 1929, so STATUS (here 0) must not be read as success.
        await stream.WriteAsync(new byte[] { 0x02, 0x00 });

        var error = await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsInstanceOfType<SocksProxyException>(error);
        StringAssert.Contains(error!.Message, "version");
    }

    [TestMethod]
    [Timeout(20 * 1000)]
    public async Task AuthUserPass_StatusNonZero_Throws()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var server = await listener.AcceptSocketAsync();

        var result = new TaskCompletionSource<Exception?>();
        var auth = new AuthUserPass(server, "u", "bad");
        auth.BeginAuthenticate(ex => result.TrySetResult(ex));

        using var stream = client.GetStream();
        await ReadUserPassAsync(stream);
        await stream.WriteAsync(new byte[] { 0x01, 0x01 });

        var error = await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsInstanceOfType<SocksProxyException>(error);
    }

    // -------------------------------------------------------------------------------------
    // Pass-through NTLM/Negotiate: detection, pinning, pool hygiene
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public void CarriesPassThroughAuthHandshake_DetectsConnectionOrientedSchemes()
    {
        Assert.IsTrue(HasPassThrough("NTLM abc", null, viaUpstreamProxy: false));
        Assert.IsTrue(HasPassThrough("Negotiate abc", null, viaUpstreamProxy: false));
        Assert.IsTrue(HasPassThrough("Kerberos abc", null, viaUpstreamProxy: false));
        Assert.IsTrue(HasPassThrough("ntlm", null, viaUpstreamProxy: false), "scheme match is case-insensitive");
        Assert.IsTrue(HasPassThrough("  Negotiate tok", null, viaUpstreamProxy: false), "leading whitespace");
    }

    [TestMethod]
    public void CarriesPassThroughAuthHandshake_IgnoresNonConnectionOrientedAndLookalikes()
    {
        Assert.IsFalse(HasPassThrough("Basic dXNlcjpwcw==", null, viaUpstreamProxy: false));
        Assert.IsFalse(HasPassThrough("Bearer token", null, viaUpstreamProxy: false));
        Assert.IsFalse(HasPassThrough("NTLMx abc", null, viaUpstreamProxy: false),
            "a longer token starting with the scheme name is a different scheme");
        Assert.IsFalse(HasPassThrough(null, null, viaUpstreamProxy: false));
        Assert.IsFalse(HasPassThrough("", null, viaUpstreamProxy: false));
    }

    [TestMethod]
    public void CarriesPassThroughAuthHandshake_OriginChallengeIsDetected()
    {
        var request = new Request();
        var response = new Response();
        response.Headers.AddHeader("WWW-Authenticate", "Negotiate TlRMTVNT");

        Assert.IsTrue(ProxyServer.CarriesPassThroughAuthHandshake(request, response, viaUpstreamProxy: false));
    }

    [TestMethod]
    public void CarriesPassThroughAuthHandshake_ProxyHeadersOnlyCountOnUpstreamHop()
    {
        // Titanium's own client-facing proxy auth is a Proxy-Authorization/Proxy-Authenticate
        // exchange in front of the ORIGIN socket; it binds nothing there and must not cost that
        // socket its place in the shared pool.
        var request = new Request();
        request.Headers.AddHeader("Proxy-Authorization", "Negotiate abc");

        Assert.IsFalse(ProxyServer.CarriesPassThroughAuthHandshake(request, null, viaUpstreamProxy: false));
        Assert.IsTrue(ProxyServer.CarriesPassThroughAuthHandshake(request, null, viaUpstreamProxy: true));

        var response = new Response();
        response.Headers.AddHeader("Proxy-Authenticate", "NTLM");
        Assert.IsFalse(ProxyServer.CarriesPassThroughAuthHandshake(new Request(), response,
            viaUpstreamProxy: false));
        Assert.IsTrue(ProxyServer.CarriesPassThroughAuthHandshake(new Request(), response,
            viaUpstreamProxy: true));
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task PassThroughToken_PinsOriginSocket_EvenWhenEnableWinAuthIsFalse()
    {
        using var proxy = new ProxyServer(false, false, false) { EnableWinAuth = false };
        using var session = MakeSession(proxy);
        Assert.IsFalse(session.EnableWinAuth, "precondition: WinAuth termination is off");

        using var connection = await CreateServerConnectionAsync(proxy);
        session.HttpClient.SetConnection(connection);
        session.HttpClient.Request.Headers.AddHeader("Authorization",
            "Negotiate TlRMTVNTUAABAAAAB4IIogAAAAAAAAAAAAAAAAAAAAAGAbEdAAAADw==");

        var pinned = ProxyServer.PinOriginConnectionForPassThroughAuth(session, null);

        Assert.IsTrue(pinned);
        Assert.IsTrue(connection.IsAuthenticationPinned);
        Assert.AreSame(session.ClientStream.Connection, connection.PinnedClientConnection);
        // Marking authenticated is what keeps a mid-handshake socket out of the pool.
        Assert.IsTrue(connection.IsWinAuthenticated);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task PassThroughChallenge_PinsOriginSocket()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy);
        session.HttpClient.SetConnection(connection);

        var response = new Response { StatusCode = 401 };
        response.Headers.AddHeader("WWW-Authenticate", "NTLM");

        Assert.IsTrue(ProxyServer.PinOriginConnectionForPassThroughAuth(session, response));
        Assert.IsTrue(connection.IsAuthenticationPinned);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task PinnedSocket_IsNeverReturnedToTheSharedPool()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy);

        connection.PinToClientConnection(session.ClientStream.Connection);
        await proxy.TcpConnectionFactory.Release(connection);

        Assert.IsTrue(connection.IsDisposalScheduled,
            "a pinned (connection-bound) socket must be disposed, never pooled for another client");
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task UnpinnedSocket_IsPooledNormally()
    {
        // Control case: the pinning check must not turn every release into a disposal.
        using var proxy = new ProxyServer(false, false, false);
        using var connection = await CreateServerConnectionAsync(proxy);

        await proxy.TcpConnectionFactory.Release(connection);

        Assert.IsFalse(connection.IsDisposalScheduled);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task BasicAuthorization_DoesNotPinOriginSocket()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy);
        session.HttpClient.SetConnection(connection);
        session.HttpClient.Request.Headers.AddHeader("Authorization", "Basic dXNlcjpwdw==");

        Assert.IsFalse(ProxyServer.PinOriginConnectionForPassThroughAuth(session, null));
        Assert.IsFalse(connection.IsAuthenticationPinned);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Pinning_WithoutConnection_ReportsNotPinned()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        session.HttpClient.Request.Headers.AddHeader("Authorization", "NTLM abc");

        Assert.IsFalse(ProxyServer.PinOriginConnectionForPassThroughAuth(session, null));
        await Task.CompletedTask;
    }

    // -------------------------------------------------------------------------------------
    // Challenge parsing / state machine / SPN resolution
    // -------------------------------------------------------------------------------------

    [TestMethod]
    [DataRow("NTLM", "NTLM", null)]
    [DataRow("Negotiate", "Negotiate", null)]
    [DataRow("Kerberos", "Kerberos", null)]
    [DataRow("Negotiate abc123", "Negotiate", "abc123")]
    [DataRow("  NTLM   tok  ", "NTLM", "tok")]
    [DataRow("ntlm MiBB", "NTLM", "MiBB")]
    public void TryParseAuthChallenge_RecognizesSchemeAndOptionalToken(string value, string scheme, string? token)
    {
        Assert.IsTrue(ProxyServer.TryParseAuthChallenge(value, out var parsedScheme, out var parsedToken));
        Assert.AreEqual(scheme, parsedScheme);
        Assert.AreEqual(token, parsedToken);
    }

    [TestMethod]
    [DataRow("Basic realm=\"TitaniumProxy\"")]
    [DataRow("Bearer token")]
    [DataRow("NTLMxyz")]
    [DataRow("Negotiate-a")]
    [DataRow("")]
    [DataRow("   ")]
    public void TryParseAuthChallenge_RejectsUnsupportedOrLookalikeValues(string value)
    {
        Assert.IsFalse(ProxyServer.TryParseAuthChallenge(value, out var scheme, out var token));
        Assert.IsNull(scheme);
        Assert.IsNull(token);
    }

    [TestMethod]
    public void ValidateContinuationState_AcceptsFinalTokenForThirdOrLaterLeg()
    {
        // A >2-round Negotiate leaves FinalToken behind; the next challenge continues that context
        // instead of restarting it.
        var data = new InternalDataStore();
        var state = new State { AuthState = State.WinAuthState.FinalToken };
        data["AuthState"] = state;

        Assert.IsTrue(WinAuthEndPoint.ValidateContinuationState(data, State.WinAuthState.InitialToken));
        // A FinalToken context is not a valid starting point for an unrelated fresh (Unauthorized)
        // expectation, so the relaxation stays narrowly scoped to the continuation case.
        Assert.IsFalse(WinAuthEndPoint.ValidateContinuationState(data, State.WinAuthState.Unauthorized));
    }

    [TestMethod]
    public void ValidateContinuationState_RejectsWhenNoContextExists()
    {
        Assert.IsFalse(WinAuthEndPoint.ValidateContinuationState(new InternalDataStore(),
            State.WinAuthState.InitialToken));
    }

    [TestMethod]
    public void ResetAuthState_DropsTheContextForAFreshHandshake()
    {
        var data = new InternalDataStore();
        data["AuthState"] = new State { AuthState = State.WinAuthState.FinalToken };

        WinAuthEndPoint.ResetAuthState(data);

        Assert.IsFalse(data.ContainsKey("AuthState"));
        // After the reset the retry is a legitimate initial leg again.
        Assert.IsTrue(WinAuthEndPoint.ValidateContinuationState(data, State.WinAuthState.Unauthorized));
    }

    [TestMethod]
    public void ResetAuthState_WithoutContext_IsNoOp()
    {
        var data = new InternalDataStore();
        WinAuthEndPoint.ResetAuthState(data);
        Assert.AreEqual(0, data.Count);
    }

    [TestMethod]
    public void ChallengeClosesConnection_DetectsConnectionAndProxyConnectionClose()
    {
        Assert.IsTrue(ClosesConnection(("Connection", "close")));
        Assert.IsTrue(ClosesConnection(("Proxy-Connection", "close")));
        Assert.IsTrue(ClosesConnection(("Connection", "CLOSE")));
        Assert.IsTrue(ClosesConnection(("Connection", "keep-alive, close")),
            "close wins inside a token list");
        Assert.IsFalse(ClosesConnection(("Connection", "keep-alive")));
        Assert.IsFalse(ClosesConnection(("Proxy-Connection", "keep-alive")));
        Assert.IsFalse(ClosesConnection(("Connection", "closed")), "prefix is not a token match");
        Assert.IsFalse(ClosesConnection());
    }

    [TestMethod]
    [DataRow("http://example.com:8443/", "example.com:8443", "HTTP/example.com")]
    [DataRow("http://example.com/", "example.com", "HTTP/example.com")]
    [DataRow("https://origin.example/", "origin.example:443", "HTTP/origin.example")]
    [DataRow("http://[::1]:8080/", "[::1]:8080", "HTTP/[::1]")]
    public void ResolveOriginTargetSpn_UsesServiceClassSpnWithoutPort(string url, string host, string expected)
    {
        var request = new Request { RequestUriString = url, Host = host };

        var spn = ProxyServer.ResolveOriginTargetSpn(request, null);

        Assert.AreEqual(expected, spn);
        Assert.IsFalse(spn.Contains(':') && !spn.Contains('['), "an SPN must not carry a bare port");
    }

    [TestMethod]
    public void ResolveOriginTargetSpn_ExplicitOverrideWins()
    {
        var request = new Request { RequestUriString = "http://example.com/", Host = "example.com" };
        var credentials = new WinAuthCredentials { TargetSpn = "HTTP/origin.cluster.example" };

        Assert.AreEqual("HTTP/origin.cluster.example",
            ProxyServer.ResolveOriginTargetSpn(request, credentials));
    }

    [TestMethod]
    public void ResolveOriginTargetSpn_BlankOverrideFallsBackToHostForm()
    {
        var request = new Request { RequestUriString = "http://example.com/", Host = "example.com" };
        var credentials = new WinAuthCredentials { TargetSpn = "   " };

        Assert.AreEqual("HTTP/example.com", ProxyServer.ResolveOriginTargetSpn(request, credentials));
    }

    [TestMethod]
    public void ResolveOriginTargetSpn_WithoutHost_StillReturnsServiceClassPrefix()
    {
        Assert.AreEqual("HTTP/", ProxyServer.ResolveOriginTargetSpn(new Request(), null));
    }

    // -------------------------------------------------------------------------------------
    // Downstream proxy authorization: Basic + scheme coexistence and Failure => 407
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public async Task CheckAuthorization_BothConfigured_BasicCredentialsReachOnlyTheBasicCallback()
    {
        using var proxy = new ProxyServer(false, false, false);
        var basicCalled = false;
        var schemeCalled = false;
        proxy.ProxyBasicAuthenticateFunc = (_, user, pass) =>
        {
            basicCalled = true;
            return Task.FromResult(user == "alice" && pass == "secret");
        };
        proxy.ProxySchemeAuthenticateFunc = (_, _, _) =>
        {
            schemeCalled = true;
            return Task.FromResult(ProxyAuthenticationContext.Succeeded());
        };
        proxy.ProxyAuthenticationSchemes = new[] { "Negotiate", "NTLM" };

        using var session = MakeSession(proxy);
        session.HttpClient.Request.Headers.AddHeader(KnownHeaders.ProxyAuthorization,
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret")));

        Assert.IsTrue(await CheckAuthorizationAsync(proxy, session));
        Assert.IsTrue(basicCalled, "a Basic credential must reach the Basic callback");
        Assert.IsFalse(schemeCalled,
            "a configured scheme callback must not receive Basic credentials");
    }

    [TestMethod]
    public async Task CheckAuthorization_BothConfigured_SchemeTokenDoesNotForceTheBasicBranch()
    {
        // Before the fix, a configured Basic callback captured every incoming header, so a
        // "Negotiate <token>" request was answered 407 because "Negotiate" is not "basic".
        using var proxy = new ProxyServer(false, false, false);
        var schemeCalled = false;
        proxy.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(false);
        proxy.ProxySchemeAuthenticateFunc = (_, scheme, token) =>
        {
            schemeCalled = true;
            return Task.FromResult(scheme == "Negotiate" && token == "tok"
                ? ProxyAuthenticationContext.Succeeded()
                : ProxyAuthenticationContext.Failed());
        };
        proxy.ProxyAuthenticationSchemes = new[] { "Negotiate" };

        using var session = MakeSession(proxy);
        session.HttpClient.Request.Headers.AddHeader(KnownHeaders.ProxyAuthorization, "Negotiate tok");

        Assert.IsTrue(await CheckAuthorizationAsync(proxy, session));
        Assert.IsTrue(schemeCalled);
        Assert.AreEqual(0, session.HttpClient.Response.StatusCode,
            "an authorized request must not have a 407 staged");
    }

    [TestMethod]
    public async Task CheckAuthorization_SchemeFailure_Writes407BeforeReturningFalse()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxySchemeAuthenticateFunc = (_, _, _) =>
            Task.FromResult(ProxyAuthenticationContext.Failed());
        proxy.ProxyAuthenticationSchemes = new[] { "Negotiate" };

        using var session = MakeSession(proxy);
        session.HttpClient.Request.Headers.AddHeader(KnownHeaders.ProxyAuthorization, "Negotiate bad");

        Assert.IsFalse(await CheckAuthorizationAsync(proxy, session));
        Assert.AreEqual(407, session.HttpClient.Response.StatusCode,
            "returning false without a response let the caller send an empty session instead of a challenge");
        Assert.IsNotNull(session.HttpClient.Response.Headers.GetFirstHeader("Proxy-Authenticate"));
    }

    [TestMethod]
    public async Task CheckAuthorization_SchemeContinuation_Writes407WithTheContinuationChallenge()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxySchemeAuthenticateFunc = (_, _, _) =>
            Task.FromResult(new ProxyAuthenticationContext
            {
                Result = ProxyAuthenticationResult.ContinuationNeeded,
                Continuation = "Negotiate round2"
            });
        proxy.ProxyAuthenticationSchemes = new[] { "Negotiate" };

        using var session = MakeSession(proxy);
        session.HttpClient.Request.Headers.AddHeader(KnownHeaders.ProxyAuthorization, "Negotiate round1");

        Assert.IsFalse(await CheckAuthorizationAsync(proxy, session));
        Assert.AreEqual(407, session.HttpClient.Response.StatusCode);
        var challenges = session.HttpClient.Response.Headers.GetHeaders("Proxy-Authenticate");
        Assert.IsNotNull(challenges);
        var sawContinuation = false;
        foreach (var header in challenges!)
        {
            if (header.Value.Contains("round2", StringComparison.Ordinal)) sawContinuation = true;
        }

        Assert.IsTrue(sawContinuation, "the continuation token must be relayed to the client");
    }

    [TestMethod]
    public async Task CheckAuthorization_BasicOnlyConfigured_ForeignSchemeGets407()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.ProxyBasicAuthenticateFunc = (_, _, _) => Task.FromResult(true);

        using var session = MakeSession(proxy);
        session.HttpClient.Request.Headers.AddHeader(KnownHeaders.ProxyAuthorization, "Bearer token");

        Assert.IsFalse(await CheckAuthorizationAsync(proxy, session));
        Assert.AreEqual(407, session.HttpClient.Response.StatusCode);
        Assert.IsNotNull(session.HttpClient.Response.Headers.GetFirstHeader("Proxy-Authenticate"));
    }

    // -------------------------------------------------------------------------------------
    // helpers
    // -------------------------------------------------------------------------------------

    private static bool HasPassThrough(string? authorization, Response? response, bool viaUpstreamProxy)
    {
        var request = new Request();
        if (authorization != null) request.Headers.AddHeader("Authorization", authorization);
        return ProxyServer.CarriesPassThroughAuthHandshake(request, response, viaUpstreamProxy);
    }

    private static bool ClosesConnection(params (string Name, string Value)[] headers)
    {
        var response = new Response();
        foreach (var (name, value) in headers) response.Headers.AddHeader(name, value);
        return ProxyServer.ChallengeClosesConnection(response);
    }

    private static async Task<bool> CheckAuthorizationAsync(ProxyServer proxy, SessionEventArgs session)
    {
        var method = typeof(ProxyServer).GetMethod("CheckAuthorization",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return await (Task<bool>)method.Invoke(proxy, [session, false])!;
    }

    private static SessionEventArgs MakeSession(ProxyServer proxy)
    {
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var cts = new CancellationTokenSource();
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
        return new SessionEventArgs(proxy, endPoint, clientStream, null, cts);
    }

    private static async Task<TcpServerConnection> CreateServerConnectionAsync(ProxyServer proxy)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connectTask = listener.AcceptSocketAsync();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var accepted = await connectTask;
        accepted.Dispose();

        var stream = new HttpServerStream(proxy, new NetworkStream(client, ownsSocket: true),
            new DefaultBufferPool(), CancellationToken.None);
        return new TcpServerConnection(proxy, client, stream, "origin.test", 80, false,
            default, HttpHeader.Version11, null, null, "cache-key");
    }

    private static async Task<ProxySock> SocksSocketAsync(FakeSocksPeer peer, string user, string pass)
    {
        var sock = new ProxySock(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ProxyType = ProxyTypes.Socks5,
            ProxyEndPoint = peer.EndPoint
        };
        sock.ProxyUser = user;
        sock.ProxyPass = pass;
        await Task.CompletedTask;
        return sock;
    }

    /// <summary>Reads <c>VER NMETHODS</c> then <c>NMETHODS</c> methods, then replies with one.</summary>
    private static Func<NetworkStream, FakeSocksPeer, Task> ReadGreetingThenReply(byte selectedMethod)
    {
        return async (stream, peer) =>
        {
            var header = new byte[2];
            await ReadExactAsync(stream, header);
            Assert.AreEqual(Ver5, header[0], "greeting version");

            var methods = new byte[header[1]];
            await ReadExactAsync(stream, methods);
            Assert.AreEqual(1, header[1], "handler must offer exactly one method");
            peer.RecordOfferedMethod(methods[0]);

            await stream.WriteAsync(new byte[] { Ver5, selectedMethod });
        };
    }

    private static Func<NetworkStream, FakeSocksPeer, Task> ReadUserPassThenReply(byte status)
    {
        return async (stream, peer) =>
        {
            var head = new byte[2];
            await ReadExactAsync(stream, head);
            Assert.AreEqual(1, head[0], "RFC 1929 version");

            var user = new byte[head[1]];
            await ReadExactAsync(stream, user);

            var plen = new byte[1];
            await ReadExactAsync(stream, plen);
            var pass = new byte[plen[0]];
            await ReadExactAsync(stream, pass);

            peer.RecordCredentials(Encoding.UTF8.GetString(user), Encoding.UTF8.GetString(pass), head[1]);
            await stream.WriteAsync(new byte[] { 0x01, status });
        };
    }

    private static Func<NetworkStream, FakeSocksPeer, Task> ReadFixedThenReply(int byteCount, byte[] reply)
    {
        return async (stream, _) =>
        {
            var buffer = new byte[byteCount];
            await ReadExactAsync(stream, buffer);
            await stream.WriteAsync(reply);
        };
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var read = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), cts.Token);
            if (n == 0) throw new IOException("peer closed before the expected request completed");
            read += n;
        }
    }

    /// <summary>Reads and discards one complete RFC 1929 subnegotiation from <paramref name="stream" />.</summary>
    private static async Task ReadUserPassAsync(NetworkStream stream)
    {
        var head = new byte[2];
        await ReadExactAsync(stream, head);

        var user = new byte[head[1]];
        await ReadExactAsync(stream, user);

        var plen = new byte[1];
        await ReadExactAsync(stream, plen);
        var pass = new byte[plen[0]];
        await ReadExactAsync(stream, pass);
    }

    /// <summary>
    ///     Minimal scripted SOCKS5 server. Accepts exactly one connection, runs the scripted steps
    ///     in order, and records the greeting method the client offered plus any RFC 1929
    ///     credentials it sent, so tests can assert on both the wire bytes and the outcome.
    /// </summary>
    private sealed class FakeSocksPeer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<NetworkStream, FakeSocksPeer, Task>[] steps;

        internal FakeSocksPeer(params Func<NetworkStream, FakeSocksPeer, Task>[] steps)
        {
            this.steps = steps;
            listener.Start();
            _ = RunAsync();
        }

        internal IPEndPoint EndPoint => (IPEndPoint)listener.LocalEndpoint;

        /// <summary>Completes when the script finished; faults with the first assertion failure.</summary>
        internal Task Completion => completion.Task;

        internal byte OfferedMethod { get; private set; } = 0xFF;

        internal string? UserName { get; private set; }

        internal string? Password { get; private set; }

        /// <summary>UTF-8 byte length the client declared in the ULEN field.</summary>
        internal int DeclaredUsernameByteLength { get; private set; }

        internal void RecordOfferedMethod(byte method) => OfferedMethod = method;

        internal void RecordCredentials(string user, string pass, int declaredUserByteLength)
        {
            UserName = user;
            Password = pass;
            DeclaredUsernameByteLength = declaredUserByteLength;
        }

        private async Task RunAsync()
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();

                foreach (var step in steps) await step(stream, this);

                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }

        public void Dispose()
        {
            listener.Stop();
        }
    }
}
