using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Authentication.ExtendedProtection;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Network.WinAuth;
using Titanium.Web.Proxy.Network.WinAuth.Security;
using Titanium.Web.Proxy.StreamExtended.BufferPool;
using Titanium.Web.Proxy.TestSupport;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Phase 3 coverage: origin TLS channel binding (EPA/CBT), Active Directory delegation
///     (S4U2Proxy / S4U2Self protocol transition) with its denial diagnostics, and the HTTP/2
///     <c>HTTP_1_1_REQUIRED</c> downgrade for connection-bound authentication.
///     <para>
///         Every socket in this file binds <see cref="IPAddress.Loopback" /> only, so the suite never
///         raises a Windows Firewall or UAC prompt.
///     </para>
/// </summary>
[TestClass]
public class Phase3OriginAuthAndDelegationTests
{
    private static readonly string[] ExpectedNormalizedWinAuthHosts = new[] { "a.corp.example", ".b.corp.example" };
    private const int AuthChallengeRoundLimit = 3;

    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    // ---------------------------------------------------------------------------------------------
    // 1. Channel binding: capture, injection, lifetime
    // ---------------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(60 * 1000)]
    public async Task CaptureOriginChannelBinding_ReadsTheTlsEndpointBinding()
    {
        using var proxy = new ProxyServer(false, false, false);
        var captured = await CaptureLoopbackBindingAsync(proxy).ConfigureAwait(false);
        using (captured.Binding)
        using (captured.Dispose)
        {
            Assert.IsNotNull(captured.Binding);
            Assert.IsFalse(captured.Binding!.IsInvalid, "a completed handshake must yield a usable binding");
            Assert.IsTrue(captured.Binding.Size > 0, "a TLS endpoint binding always carries bytes");
        }
    }

    [TestMethod]
    [Timeout(60 * 1000)]
    public async Task CaptureOriginChannelBinding_RespectsTheDisableSwitch()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.EnableWinAuthChannelBinding = false;

        var binding = await CaptureLoopbackBindingAsync(proxy).ConfigureAwait(false);
        using (binding.Binding)
        using (binding.Dispose)
        {
            Assert.IsNull(binding.Binding, "capture must be skipped entirely when the switch is off");
        }
    }

    [TestMethod]
    public void CaptureOriginChannelBinding_IgnoresANonAuthenticatedStream()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var inner = new MemoryStream();
        using var ssl = new SslStream(inner);

        // A handshake never ran on this stream: there is no endpoint to bind to.
        Assert.IsNull(TcpConnectionFactory.TryCaptureOriginChannelBinding(ssl, proxy));
    }

    [TestMethod]
    [Timeout(60 * 1000)]
    public async Task OriginChannelBinding_IsDisposedWithTheServerConnection()
    {
        using var proxy = new ProxyServer(false, false, false);
        var captured = await CaptureLoopbackBindingAsync(proxy).ConfigureAwait(false);
        captured.Dispose.Dispose();

        var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        connection.OriginChannelBinding = captured.Binding;

        Assert.IsTrue(connection.HasOriginChannelBinding);

        connection.Dispose();

        Assert.IsTrue(captured.Binding!.IsClosed,
            "the binding wraps a platform handle and must be released with the connection");
        Assert.IsFalse(connection.HasOriginChannelBinding);
    }

    [TestMethod]
    [Timeout(60 * 1000)]
    public async Task NegotiateClientOptions_InjectTheOriginChannelBinding()
    {
        using var proxy = new ProxyServer(false, false, false);
        var captured = await CaptureLoopbackBindingAsync(proxy).ConfigureAwait(false);
        using (captured.Binding)
        using (captured.Dispose)
        {
            Assert.IsNotNull(captured.Binding);

            var options = WinAuthEndPoint.CreateClientOptions("HTTP/origin.test", "Negotiate", null,
                captured.Binding, TokenImpersonationLevel.Identification);

            Assert.AreSame(captured.Binding, options.Binding,
                "the token must be bound to the origin TLS endpoint");
            Assert.AreEqual("HTTP/origin.test", options.TargetName);
            Assert.AreEqual("Negotiate", options.Package);
        }
    }

    [TestMethod]
    public void NegotiateClientOptions_WithoutABindingLeaveBindingUnset()
    {
        var options = WinAuthEndPoint.CreateClientOptions("HTTP/origin.test", "NTLM", null, null,
            TokenImpersonationLevel.Identification);

        Assert.IsNull(options.Binding);
        Assert.AreEqual("NTLM", options.Package);
    }

    [TestMethod]
    public async Task ResolveOriginChannelBinding_ReportsUnavailableOncePerConnection()
    {
        using var proxy = new ProxyServer(false, false, false);
        var reports = new List<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, e) => reports.Add(e);

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);

        Assert.IsNull(proxy.ResolveOriginChannelBinding(session));
        Assert.IsNull(proxy.ResolveOriginChannelBinding(session));

        var report = reports.Single();
        Assert.AreEqual(AuthDiagnosticKind.ChannelBindingUnavailable, report.Kind);
        StringAssert.Contains(report.Detail, "extended protection");
    }

    [TestMethod]
    public async Task ResolveOriginChannelBinding_IsSilentForACleartextHop()
    {
        using var proxy = new ProxyServer(false, false, false);
        var reports = new List<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, e) => reports.Add(e);

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: false).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);

        Assert.IsNull(proxy.ResolveOriginChannelBinding(session));
        Assert.AreEqual(0, reports.Count, "a cleartext hop has no endpoint to bind, which is not a problem");
    }

    // ---------------------------------------------------------------------------------------------
    // 2. MITM channel-binding (extended protection) mismatch detection
    // ---------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task MitmChannelBindingMismatch_IsDetectedForARejectedRelayedToken()
    {
        using var proxy = new ProxyServer(false, false, false);
        var reports = new List<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, e) => reports.Add(e);

        using var session = MakeSession(proxy);
        PrepareHttpsOriginMismatch(session);

        Assert.IsTrue(proxy.DetectMitmChannelBindingMismatch(session));
        Assert.IsTrue(session.SuspectedChannelBindingMismatch);
        Assert.IsTrue(session.HttpClient.SuspectedChannelBindingMismatch);

        var report = reports.Single();
        Assert.AreEqual(AuthDiagnosticKind.ChannelBindingMismatch, report.Kind);
        Assert.AreEqual(401, report.StatusCode);
        Assert.AreEqual("NTLM", report.Scheme);
        Assert.AreSame(session, report.Session);
        StringAssert.Contains(report.Detail, "extended protection");
    }

    [TestMethod]
    public async Task MitmChannelBindingMismatch_SecondCallDoesNotRaiseAgain()
    {
        using var proxy = new ProxyServer(false, false, false);
        var reports = new List<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, e) => reports.Add(e);

        using var session = MakeSession(proxy);
        PrepareHttpsOriginMismatch(session);

        Assert.IsTrue(proxy.DetectMitmChannelBindingMismatch(session));
        Assert.IsTrue(proxy.DetectMitmChannelBindingMismatch(session));
        Assert.AreEqual(1, reports.Count, "the flag is sticky, so the diagnostic must not repeat");
    }

    [TestMethod]
    public async Task MitmChannelBindingMismatch_IgnoresATerminatedHandshake()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        session.EnableWinAuth = true;
        PrepareHttpsOriginMismatch(session);

        Assert.IsFalse(proxy.DetectMitmChannelBindingMismatch(session));
        Assert.IsFalse(session.SuspectedChannelBindingMismatch,
            "when the proxy mints the token the rejection is a credential problem, not a binding mismatch");
    }

    [TestMethod]
    public async Task MitmChannelBindingMismatch_IgnoresATokenlessProbe()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        PrepareHttpsOriginMismatch(session, authorization: "NTLM");

        Assert.IsFalse(proxy.DetectMitmChannelBindingMismatch(session),
            "a bare scheme name is the client's first leg, not a rejected token");
    }

    [TestMethod]
    public async Task MitmChannelBindingMismatch_IgnoresAPasswordScheme()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        session.HttpClient.Request.IsHttps = true;
        session.HttpClient.Request.Host = "origin.test";
        session.HttpClient.Request.Headers.AddHeader(KnownHeaders.Authorization, "Basic dXNlcjpwdw==");
        session.HttpClient.Response.StatusCode = 401;
        session.HttpClient.Response.Headers.AddHeader("WWW-Authenticate", "NTLM");

        Assert.IsFalse(proxy.DetectMitmChannelBindingMismatch(session));
    }

    [TestMethod]
    public async Task MitmChannelBindingMismatch_IgnoresANonChallengeStatus()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        PrepareHttpsOriginMismatch(session);
        session.HttpClient.Response.StatusCode = 403;

        Assert.IsFalse(proxy.DetectMitmChannelBindingMismatch(session));
    }

    [TestMethod]
    public async Task MitmChannelBindingMismatch_IgnoresACleartextOrigin()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        PrepareHttpsOriginMismatch(session);
        session.HttpClient.Request.IsHttps = false;

        Assert.IsFalse(proxy.DetectMitmChannelBindingMismatch(session),
            "only a TLS origin has an endpoint a token could be bound to");
    }

    // ---------------------------------------------------------------------------------------------
    // 3. Delegation: constrained delegation and protocol transition
    // ---------------------------------------------------------------------------------------------

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_ConstrainedDelegation_ProducesTheOriginTokenAndPinsTheSocket()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ConstrainedDelegation;

        UpstreamImpersonationContext? seen = null;
        byte[]? seenChallenge = null;
        proxy.UpstreamImpersonationProvider = new DelegateUpstreamImpersonationProvider((context, challenge, _) =>
        {
            seen = context;
            seenChallenge = challenge;
            return ValueTask.FromResult<string?>("ZGVsaWdhdGVkLXRva2Vu");
        });

        using var session = MakeSession(proxy, remoteIdentity: new GenericIdentity("CORP\\alice"));
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.IsTrue(session.ReRequest, "a delegated token must be sent as a re-request");
        Assert.AreEqual("Negotiate ZGVsaWdhdGVkLXRva2Vu",
            session.HttpClient.Request.Headers.GetFirstHeader(KnownHeaders.Authorization)?.Value);

        Assert.IsNotNull(seen);
        Assert.AreEqual(KerberosDelegationMode.ConstrainedDelegation, seen!.Mode);
        Assert.AreEqual("HTTP/origin.test", seen.TargetSpn);
        Assert.AreEqual("origin.test", seen.OriginHost);
        Assert.IsNull(seenChallenge, "the first leg carries no server challenge");
        Assert.AreEqual("CORP\\alice", seen.ClientIdentity?.Name);

        // A delegated socket carries a per-client Kerberos context, so it must never be pooled.
        Assert.IsTrue(connection.IsWinAuthenticated);
        Assert.IsTrue(connection.IsAuthenticationPinned);
        Assert.AreSame(session.ClientStream.Connection, connection.PinnedClientConnection);

        await proxy.TcpConnectionFactory.Release(connection).ConfigureAwait(false);
        Assert.IsTrue(connection.IsDisposalScheduled, "a delegated origin socket must be closed, not pooled");
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_ProtocolTransition_ResolvesTheUpnAndForwardsTheChallenge()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ProtocolTransition;
        proxy.ClientUpnResolverFunc = _ => "alice@corp.example";

        UpstreamImpersonationContext? seen = null;
        byte[]? seenChallenge = null;
        proxy.UpstreamImpersonationProvider = new DelegateUpstreamImpersonationProvider((context, challenge, _) =>
        {
            seen = context;
            seenChallenge = challenge;
            return ValueTask.FromResult<string?>("UzRVLTJQUk9YWS10b2tlbg==");
        });

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);

        var serverChallenge = new byte[] { 1, 2, 3, 4 };
        PrepareOriginChallenge(session, Convert.ToBase64String(serverChallenge));

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.IsTrue(session.ReRequest);
        Assert.AreEqual("Negotiate UzRVLTJQUk9YWS10b2tlbg==",
            session.HttpClient.Request.Headers.GetFirstHeader(KnownHeaders.Authorization)?.Value);

        Assert.IsNotNull(seen);
        Assert.AreEqual(KerberosDelegationMode.ProtocolTransition, seen!.Mode);
        Assert.AreEqual("alice@corp.example", seen.ClientUpn);
        CollectionAssert.AreEqual(serverChallenge, seenChallenge);

        Assert.IsTrue(connection.IsAuthenticationPinned);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_ProtocolTransition_UpnResolverFuncWinsOverTheDefaultName()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ProtocolTransition;
        proxy.ClientUpnResolverFunc = _ => "resolved@corp.example";

        UpstreamImpersonationContext? seen = null;
        proxy.UpstreamImpersonationProvider = new DelegateUpstreamImpersonationProvider((context, _, _) =>
        {
            seen = context;
            return ValueTask.FromResult<string?>("dG9rZW4=");
        });

        // The session identity would also normalize to a UPN; the configured resolver must win.
        using var session = MakeSession(proxy, remoteIdentity: new GenericIdentity("CORP\\fallback"));
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.AreEqual("resolved@corp.example", seen!.ClientUpn);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_DeniedByTheDirectory_ReportsAndStopsInsteadOfLooping()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ConstrainedDelegation;

        var reports = new List<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, e) => reports.Add(e);

        proxy.UpstreamImpersonationProvider = new DelegateUpstreamImpersonationProvider((_, _, _) =>
            throw new Win32Exception(KerberosDelegationFailure.SecENoImpersonation,
                "No impersonation token is available for the requested operation."));

        using var session = MakeSession(proxy, remoteIdentity: new GenericIdentity("CORP\\alice"));
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.IsFalse(session.ReRequest, "a delegation denial is terminal: retrying would loop on 401");

        // The synthetic TLS connection exposes no endpoint binding, so an unavailable-binding diagnostic
        // accompanies the denial; the denial itself is what this test is about.
        var report = reports.Single(r => r.Kind == AuthDiagnosticKind.DelegationDenied);
        Assert.AreEqual(KerberosDelegationFailure.SecENoImpersonation, report.NativeStatus);
        Assert.AreEqual("Negotiate", report.Scheme);
        StringAssert.Contains(report.Detail, "delegation");

        // The client still receives the proxy's authentication-failure page.
        var body = Encoding.UTF8.GetString(session.HttpClient.Response.Body);
        StringAssert.Contains(body, "inserted-by-proxy");
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_UnavailableProvider_ReportsAndStops()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ProtocolTransition;

        var reports = new List<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, e) => reports.Add(e);

        proxy.UpstreamImpersonationProvider =
            new DelegateUpstreamImpersonationProvider((_, _, _) => ValueTask.FromResult<string?>(null),
                isAvailable: () => false);

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.IsFalse(session.ReRequest);
        var report = reports.Single();
        Assert.AreEqual(AuthDiagnosticKind.DelegationUnavailable, report.Kind);
        StringAssert.Contains(report.Detail, "unavailable");
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_ProviderFault_ReportsUnavailableRatherThanCrashing()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ConstrainedDelegation;

        var reports = new List<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, e) => reports.Add(e);

        proxy.UpstreamImpersonationProvider = new DelegateUpstreamImpersonationProvider((_, _, _) =>
            throw new PlatformNotSupportedException("No GSSAPI delegation on this host."));

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.IsFalse(session.ReRequest);
        Assert.AreEqual(AuthDiagnosticKind.DelegationUnavailable,
            reports.Single(r => r.Kind == AuthDiagnosticKind.DelegationUnavailable).Kind);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_EmptyToken_StopsWithoutAReRequest()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ConstrainedDelegation;
        proxy.UpstreamImpersonationProvider =
            new DelegateUpstreamImpersonationProvider((_, _, _) => ValueTask.FromResult<string?>(null));

        using var session = MakeSession(proxy, remoteIdentity: new GenericIdentity("CORP\\alice"));
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.IsFalse(session.ReRequest);
        Assert.IsNull(session.HttpClient.Request.Headers.GetFirstHeader(KnownHeaders.Authorization));
    }

    [TestMethod]
    public void Delegation_ModeNone_ResolvesNoProvider()
    {
        using var proxy = new ProxyServer(false, false, false);

        Assert.AreEqual(KerberosDelegationMode.None, proxy.KerberosDelegationMode);
        Assert.IsNull(proxy.ResolveUpstreamImpersonationProvider());
    }

    [TestMethod]
    public void Delegation_ConfiguredMode_FallsBackToTheBuiltInProvider()
    {
        using var proxy = new ProxyServer(false, false, false)
        {
            KerberosDelegationMode = KerberosDelegationMode.ConstrainedDelegation
        };

        var provider = proxy.ResolveUpstreamImpersonationProvider();
        Assert.IsInstanceOfType<WindowsKerberosDelegationProvider>(provider);

        // Availability is platform truth, not a guess: the probe must agree with the OS.
        Assert.AreEqual(OperatingSystem.IsWindows(), provider!.IsAvailable);
    }

    [TestMethod]
    public void WindowsProvider_PackageNormalizationAndUpnShapes()
    {
        Assert.AreEqual("NTLM", WindowsKerberosDelegationProvider.NormalizePackage(" ntlm "));
        Assert.AreEqual("Kerberos", WindowsKerberosDelegationProvider.NormalizePackage("KERBEROS"));
        Assert.AreEqual("Negotiate", WindowsKerberosDelegationProvider.NormalizePackage("Negotiate"));
        Assert.AreEqual("Negotiate", WindowsKerberosDelegationProvider.NormalizePackage(null));

        Assert.AreEqual("alice@corp.example",
            WindowsKerberosDelegationProvider.NormalizeIdentityName("alice@corp.example"));
        Assert.AreEqual("alice@CORP", WindowsKerberosDelegationProvider.NormalizeIdentityName("CORP\\alice"));
        Assert.IsNull(WindowsKerberosDelegationProvider.NormalizeIdentityName("bareuser"),
            "a bare account name is not a UPN and must not be guessed into one");
        Assert.IsNull(WindowsKerberosDelegationProvider.NormalizeIdentityName("  "));
        Assert.IsNull(WindowsKerberosDelegationProvider.NormalizeIdentityName("CORP\\"));
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public async Task WindowsProvider_ProtocolTransitionWithoutAUpn_FailsWithAClearReason()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows identity support is required to exercise the S4U2Self path.");
            return;
        }

        var provider = new WindowsKerberosDelegationProvider(_ => null);
        if (!provider.IsAvailable)
        {
            Assert.Inconclusive("This Windows process identity cannot obtain a logon token.");
            return;
        }

        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);

        var context = new UpstreamImpersonationContext
        {
            TargetSpn = "HTTP/origin.test",
            Mode = KerberosDelegationMode.ProtocolTransition,
            Session = session
        };

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await provider.AcquireAuthorizationTokenAsync(context, null, CancellationToken.None)).ConfigureAwait(false);

        StringAssert.Contains(ex.Message, "user principal name");
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public async Task WindowsProvider_ConstrainedDelegationWithoutAnIdentity_FailsWithAClearReason()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows identity support is required to exercise the S4U2Proxy path.");
            return;
        }

        var provider = new WindowsKerberosDelegationProvider();
        if (!provider.IsAvailable)
        {
            Assert.Inconclusive("This Windows process identity cannot obtain a logon token.");
            return;
        }

        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);

        var context = new UpstreamImpersonationContext
        {
            TargetSpn = "HTTP/origin.test",
            Mode = KerberosDelegationMode.ConstrainedDelegation,
            // A GenericIdentity is not a WindowsIdentity, so there is no token to impersonate.
            ClientIdentity = new GenericIdentity("CORP\\alice"),
            Session = session
        };

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await provider.AcquireAuthorizationTokenAsync(context, null, CancellationToken.None)).ConfigureAwait(false);

        StringAssert.Contains(ex.Message, "downstream Windows identity");
    }

    [TestMethod]
    public void DelegationFailure_RecognizesEveryDocumentedDenial()
    {
        foreach (var status in new[]
                 {
                     KerberosDelegationFailure.SecENoImpersonation,
                     KerberosDelegationFailure.SecELogonDenied,
                     KerberosDelegationFailure.SecEBadBindings,
                     KerberosDelegationFailure.SecEWrongPrincipal,
                     KerberosDelegationFailure.SecETargetUnknown,
                     KerberosDelegationFailure.ErrorPrivilegeNotHeld,
                     KerberosDelegationFailure.KrbErrPolicy,
                     KerberosDelegationFailure.KrbErrClientRevoked,
                     KerberosDelegationFailure.KrbErrS4uDelegationDenied
                 })
        {
            Assert.IsTrue(KerberosDelegationFailure.IsDelegationDenialStatus(status), $"0x{status:X}");
            Assert.IsTrue(KerberosDelegationFailure.IsDelegationDenial(new Win32Exception(status)), $"0x{status:X}");
        }

        // An ordinary authentication failure must not be mistaken for a delegation denial.
        Assert.IsFalse(KerberosDelegationFailure.IsDelegationDenialStatus(unchecked((int)0x80090308)));
        Assert.IsFalse(KerberosDelegationFailure.IsDelegationDenial(new InvalidOperationException("bad token")));
        Assert.IsFalse(KerberosDelegationFailure.IsDelegationDenial(null));
    }

    [TestMethod]
    public void DelegationFailure_MatchesTextAndExtractsTheNativeStatus()
    {
        Assert.IsTrue(KerberosDelegationFailure.LooksLikeDelegationDenialText(
            "The account is sensitive and cannot be delegated."));
        Assert.IsTrue(KerberosDelegationFailure.LooksLikeDelegationDenialText(
            "KDC_ERR_POLICY: delegation is forbidden for Protected Users members"));
        Assert.IsFalse(KerberosDelegationFailure.LooksLikeDelegationDenialText("The password is expired."));
        Assert.IsFalse(KerberosDelegationFailure.LooksLikeDelegationDenialText(null));

        var inner = new Win32Exception(KerberosDelegationFailure.ErrorPrivilegeNotHeld);
        var wrapped = new InvalidOperationException("delegation failed", inner);
        Assert.AreEqual(KerberosDelegationFailure.ErrorPrivilegeNotHeld,
            KerberosDelegationFailure.TryGetNativeStatus(wrapped));
    }

    // ---------------------------------------------------------------------------------------------
    // 4. HTTP/2 HTTP_1_1_REQUIRED downgrade
    // ---------------------------------------------------------------------------------------------

    [TestMethod]
    public void Http2Downgrade_TriggersOnAnOriginNegotiateChallenge()
    {
        using var proxy = new ProxyServer(false, false, false);

        foreach (var scheme in new[] { "NTLM", "Negotiate", "Kerberos" })
        {
            var response = new Response { StatusCode = 401 };
            response.Headers.AddHeader("WWW-Authenticate", scheme + " TlRMTVNT");
            Assert.IsTrue(proxy.ShouldDowngradeHttp2ForConnectionBoundAuth(response), scheme);
        }
    }

    [TestMethod]
    public void Http2Downgrade_TriggersOnAnUpstreamProxyChallenge()
    {
        using var proxy = new ProxyServer(false, false, false);
        var response = new Response { StatusCode = 407 };
        response.Headers.AddHeader("Proxy-Authenticate", "Negotiate");

        Assert.IsTrue(proxy.ShouldDowngradeHttp2ForConnectionBoundAuth(response));
    }

    [TestMethod]
    public void Http2Downgrade_IgnoresPasswordChallengesAndOtherStatuses()
    {
        using var proxy = new ProxyServer(false, false, false);

        var basic = new Response { StatusCode = 401 };
        basic.Headers.AddHeader("WWW-Authenticate", "Basic realm=\"proxy\"");
        Assert.IsFalse(proxy.ShouldDowngradeHttp2ForConnectionBoundAuth(basic));

        var digest = new Response { StatusCode = 407 };
        digest.Headers.AddHeader("Proxy-Authenticate", "Digest realm=\"proxy\", nonce=\"n\"");
        Assert.IsFalse(proxy.ShouldDowngradeHttp2ForConnectionBoundAuth(digest));

        var ok = new Response { StatusCode = 200 };
        ok.Headers.AddHeader("WWW-Authenticate", "NTLM");
        Assert.IsFalse(proxy.ShouldDowngradeHttp2ForConnectionBoundAuth(ok));

        var schemePrefix = new Response { StatusCode = 401 };
        schemePrefix.Headers.AddHeader("WWW-Authenticate", "NTLMish abc");
        Assert.IsFalse(proxy.ShouldDowngradeHttp2ForConnectionBoundAuth(schemePrefix),
            "a longer token merely starting with the scheme name is not that scheme");
    }

    [TestMethod]
    public void Http2Downgrade_IsDisabledByTheServerSwitch()
    {
        using var proxy = new ProxyServer(false, false, false) { DowngradeHttp2OnConnectionBoundAuth = false };
        var response = new Response { StatusCode = 401 };
        response.Headers.AddHeader("WWW-Authenticate", "NTLM");

        Assert.IsFalse(proxy.ShouldDowngradeHttp2ForConnectionBoundAuth(response));
    }

    [TestMethod]
    public async Task Http2Downgrade_WritesRstStreamWithHttp11Required()
    {
        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(7, cts);
        var client = new MemoryStream();

        ProxyServer.QueueHttp11RequiredReset(state, client, 5);
        await state.ClientWriteChain.ConfigureAwait(false);

        var wire = client.ToArray();
        Assert.AreEqual(13, wire.Length, $"wire hex={Convert.ToHexString(wire)}");

        // RST_STREAM header: length 4, type 0x3, no flags, stream id 5.
        Assert.AreEqual(0, wire[0]);
        Assert.AreEqual(0, wire[1]);
        Assert.AreEqual(4, wire[2]);
        Assert.AreEqual((byte)Http2FrameType.RstStream, wire[3]);
        Assert.AreEqual(0, wire[4]);
        Assert.AreEqual(5, (wire[5] << 24) | (wire[6] << 16) | (wire[7] << 8) | wire[8]);

        var errorCode = (wire[9] << 24) | (wire[10] << 16) | (wire[11] << 8) | wire[12];
        Assert.AreEqual(0x0d, errorCode, "the reset must carry HTTP_1_1_REQUIRED");
        Assert.AreEqual((int)Http2ErrorCode.Http11Required, errorCode);
    }

    [TestMethod]
    public async Task Http2Downgrade_BridgeResetsTheStreamAndReportsTheDiagnostic()
    {
        using var proxy = new ProxyServer(false, false, false);
        var reports = new List<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, e) => reports.Add(e);

        using var session = MakeSession(proxy);
        session.HttpClient.Request.Host = "origin.test";
        session.HttpClient.Response.StatusCode = 401;
        session.HttpClient.Response.Headers.AddHeader("WWW-Authenticate", "Negotiate");

        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(9, cts);
        var client = new MemoryStream();

        Assert.IsTrue(proxy.TryDowngradeHttp2ForConnectionBoundAuth(session, 3, state, client));
        await state.ClientWriteChain.ConfigureAwait(false);

        var wire = client.ToArray();
        Assert.AreEqual(13, wire.Length);
        Assert.AreEqual((byte)Http2FrameType.RstStream, wire[3]);
        Assert.AreEqual(0x0d, (wire[9] << 24) | (wire[10] << 16) | (wire[11] << 8) | wire[12]);

        var report = reports.Single();
        Assert.AreEqual(AuthDiagnosticKind.Http11Required, report.Kind);
        Assert.AreEqual("origin.test", report.Host);
        Assert.AreEqual("Negotiate", report.Scheme);
        Assert.AreEqual(401, report.StatusCode);
        StringAssert.Contains(report.Detail, "WinAuthHosts");
    }

    [TestMethod]
    public async Task Http2Downgrade_LeavesAnUnrelatedStreamAlone()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        session.HttpClient.Response.StatusCode = 200;

        using var cts = new CancellationTokenSource();
        var state = new Http2ConnectionState(11, cts);
        var client = new MemoryStream();

        Assert.IsFalse(proxy.TryDowngradeHttp2ForConnectionBoundAuth(session, 1, state, client));
        Assert.AreEqual(0, client.Length);
    }

    // ---------------------------------------------------------------------------------------------
    // 5. WinAuthHosts: ALPN http/1.1 forcing
    // ---------------------------------------------------------------------------------------------

    [TestMethod]
    public void AuthDiagnosticEventArgs_FormatsThePayloadForLogs()
    {
        using var proxy = new ProxyServer(false, false, false);
        var args = new AuthDiagnosticEventArgs(AuthDiagnosticKind.DelegationDenied, "intranet.corp.example",
            "delegation was refused")
        {
            Scheme = "Negotiate",
            StatusCode = 401,
            NativeStatus = KerberosDelegationFailure.SecENoImpersonation
        };

        var text = args.ToString();
        StringAssert.Contains(text, nameof(AuthDiagnosticKind.DelegationDenied));
        StringAssert.Contains(text, "intranet.corp.example");
        StringAssert.Contains(text, "(Negotiate)");
        StringAssert.Contains(text, "[HTTP 401]");
        StringAssert.Contains(text, "delegation was refused");

        // The optional parts collapse to nothing rather than printing empty brackets.
        var bare = new AuthDiagnosticEventArgs(AuthDiagnosticKind.ChannelBindingUnavailable, null, "no binding");
        Assert.AreEqual("ChannelBindingUnavailable: origin - no binding", bare.ToString());
        Assert.IsNull(bare.Scheme);
        Assert.IsNull(bare.Session);
    }

    [TestMethod]
    public void AuthDiagnostic_AThrowingSubscriberDoesNotFailTheSession()
    {
        using var proxy = new ProxyServer(false, false, false);
        var invoked = false;
        proxy.AuthDiagnostic += (_, _) =>
        {
            invoked = true;
            throw new InvalidOperationException("subscriber blew up");
        };

        // Must not propagate: a diagnostic never fails the session it describes.
        proxy.RaiseAuthDiagnostic(new AuthDiagnosticEventArgs(AuthDiagnosticKind.Http11Required, "origin.test",
            "downgraded"));
        Assert.IsTrue(invoked, "the diagnostic was dispatched without escaping the subscriber failure");
    }

    [TestMethod]
    public void DelegateUpstreamImpersonationProvider_DefaultAvailabilityIsTrue()
    {
        var provider = new DelegateUpstreamImpersonationProvider((_, _, _) =>
            ValueTask.FromResult<string?>(null));

        Assert.IsTrue(provider.IsAvailable);
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            new DelegateUpstreamImpersonationProvider(null!));
    }

    [TestMethod]
    public void WinAuthHosts_RejectUnusableEntries()
    {
        using var proxy = new ProxyServer(false, false, false)
        {
            WinAuthHosts = new[] { "*", "*.", "host name", "http://bad host/" }
        };

        Assert.AreEqual(0, proxy.WinAuthHosts.Count, "an unusable entry is dropped, not matched loosely");
        Assert.IsFalse(proxy.IsWinAuthHost("anything.example"));
    }

    [TestMethod]
    public void WindowsProvider_ReadsTheUpnFromACertificateSubjectAlternativeName()
    {
        using var certificate = CreateCertificateWithUpnSan("alice@corp.example");

        Assert.AreEqual("alice@corp.example",
            WindowsKerberosDelegationProvider.TryGetCertificateUpn(certificate));
        Assert.IsNull(WindowsKerberosDelegationProvider.TryGetCertificateUpn(null));
    }

    [TestMethod]
    public void WindowsProvider_IgnoresACertificateWithoutAUpnSan()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new CertificateRequest("CN=no-upn", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509Extension("2.5.29.17", new byte[]
        {
            // GeneralNames { dNSName [2] "no-upn.example" }
            0x30, 0x10, 0x82, 0x0E,
            (byte)'n', (byte)'o', (byte)'-', (byte)'u', (byte)'p', (byte)'n',
            (byte)'.', (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e'
        }, critical: false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));

        Assert.IsNull(WindowsKerberosDelegationProvider.TryGetCertificateUpn(certificate),
            "a DNS-only SAN carries no UPN");
    }

    [TestMethod]
    public void WinAuthHosts_MatchExactWildcardAndNormalizedForms()
    {
        using var proxy = new ProxyServer(false, false, false)
        {
            WinAuthHosts = new[]
            {
                "intranet.corp.example",
                "*.apps.corp.example",
                "  https://Portals.Corp.Example:8443/login  ",
                "portal.corp.example.",
                "[::1]"
            }
        };

        Assert.IsTrue(proxy.IsWinAuthHost("intranet.corp.example"));
        Assert.IsTrue(proxy.IsWinAuthHost("INTRANET.CORP.EXAMPLE"), "matching is case-insensitive");

        Assert.IsTrue(proxy.IsWinAuthHost("a.apps.corp.example"));
        Assert.IsTrue(proxy.IsWinAuthHost("a.b.apps.corp.example"));
        Assert.IsFalse(proxy.IsWinAuthHost("apps.corp.example"),
            "a wildcard entry lists subdomains, not the parent domain itself");
        Assert.IsFalse(proxy.IsWinAuthHost("evilapps.corp.example"),
            "the wildcard boundary must be a dot");

        Assert.IsTrue(proxy.IsWinAuthHost("portals.corp.example"), "a pasted URL and port are stripped");
        Assert.IsTrue(proxy.IsWinAuthHost("portal.corp.example"), "a trailing root dot is ignored");
        Assert.IsTrue(proxy.IsWinAuthHost("::1"), "an IPv6 literal matches without brackets");

        Assert.IsFalse(proxy.IsWinAuthHost("other.corp.example"));
        Assert.IsFalse(proxy.IsWinAuthHost(null));
        Assert.IsFalse(proxy.IsWinAuthHost(""));
    }

    [TestMethod]
    public void WinAuthHosts_EmptyConfigurationMatchesNothing()
    {
        using var proxy = new ProxyServer(false, false, false);

        Assert.AreEqual(0, proxy.WinAuthHosts.Count);
        Assert.IsFalse(proxy.IsWinAuthHost("intranet.corp.example"));

        proxy.WinAuthHosts = null!;
        Assert.AreEqual(0, proxy.WinAuthHosts.Count);
    }

    [TestMethod]
    public void WinAuthHosts_ReturnsTheNormalizedEntries()
    {
        using var proxy = new ProxyServer(false, false, false)
        {
            WinAuthHosts = new[] { "https://A.Corp.Example:443/", "*.b.corp.example", "  ", "" }
        };

        CollectionAssert.AreEquivalent(ExpectedNormalizedWinAuthHosts,
            proxy.WinAuthHosts.ToArray());
    }

    [TestMethod]
    public void WinAuthHosts_ForceHttp11OnlyForHttpsOriginsThatMatch()
    {
        using var proxy = new ProxyServer(false, false, false) { WinAuthHosts = new[] { "intranet.corp.example" } };

        Assert.IsTrue(TcpConnectionFactory.TryForceHttp11ForWinAuthHost(proxy, "intranet.corp.example",
            isHttps: true));
        Assert.IsFalse(TcpConnectionFactory.TryForceHttp11ForWinAuthHost(proxy, "intranet.corp.example",
            isHttps: false), "a cleartext hop has no ALPN to force");
        Assert.IsFalse(TcpConnectionFactory.TryForceHttp11ForWinAuthHost(proxy, "public.example",
            isHttps: true));
    }

    [TestMethod]
    public void WinAuthHosts_ArePerServerInstance()
    {
        using var first = new ProxyServer(false, false, false) { WinAuthHosts = new[] { "only.first.example" } };
        using var second = new ProxyServer(false, false, false);

        Assert.IsTrue(first.IsWinAuthHost("only.first.example"));
        Assert.IsFalse(second.IsWinAuthHost("only.first.example"),
            "one server's allow-list must never leak into another in the same process");
    }

    // ---------------------------------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    ///     Runs a loopback TLS handshake and captures the client-side endpoint channel binding exactly as
    ///     <see cref="TcpConnectionFactory.TryCaptureOriginChannelBinding" /> does for a real origin hop.
    /// </summary>
    private static async Task<(ChannelBinding? Binding, IDisposable Dispose)> CaptureLoopbackBindingAsync(
        ProxyServer proxy)
    {
        var pki = new UpstreamTlsTestPki();
        using var serverCertificate = pki.IssueServer("localhost");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            await using var serverSsl = new SslStream(accepted.GetStream(), false);
            await serverSsl.AuthenticateAsServerAsync(serverCertificate).ConfigureAwait(false);
        });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);

        // The throwaway CA is not in any trust store, so the handshake is accepted explicitly: only the
        // resulting endpoint binding matters here, not the certificate's chain.
        await using var clientSsl = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await clientSsl.AuthenticateAsClientAsync("localhost").ConfigureAwait(false);

        var binding = TcpConnectionFactory.TryCaptureOriginChannelBinding(clientSsl, proxy);

        await serverTask.ConfigureAwait(false);

        return (binding, pki);
    }

    private static SessionEventArgs MakeSession(ProxyServer proxy, IIdentity? remoteIdentity = null)
    {
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var cts = new CancellationTokenSource();
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);

        var session = new SessionEventArgs(proxy, endPoint, clientStream, null, cts);

        // The proxy is the "server" for this synthetic hop, so IsHttps is set on the request itself.
        session.HttpClient.Request.IsHttps = true;
        session.HttpClient.Request.Host = "origin.test";
        session.HttpClient.Request.Method = "GET";
        session.HttpClient.Request.Locked = true;

        if (remoteIdentity != null) session.SetRemoteIdentity(remoteIdentity);
        return session;
    }

    private static async Task<TcpServerConnection> CreateServerConnectionAsync(ProxyServer proxy, bool isHttps)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connectTask = listener.AcceptSocketAsync();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port)
            .ConfigureAwait(false);
        var accepted = await connectTask.ConfigureAwait(false);
        accepted.Dispose();

        var stream = new HttpServerStream(proxy, new NetworkStream(client, ownsSocket: true),
            new DefaultBufferPool(), CancellationToken.None);

        return new TcpServerConnection(proxy, client, stream, "origin.test", isHttps ? 443 : 80, isHttps,
            default, HttpHeader.Version11, null, null, "phase3-cache-key");
    }

    private static void PrepareHttpsOriginMismatch(SessionEventArgs session, string authorization =
        "NTLM TlRMTVNTUAADAAAAGAAYAIgAAAAYABgAoAAAABAAEABYAAAA")
    {
        session.HttpClient.Request.IsHttps = true;
        session.HttpClient.Request.Host = "origin.test";
        session.HttpClient.Request.Headers.SetOrAddHeaderValue(KnownHeaders.Authorization, authorization);

        session.HttpClient.Response.StatusCode = 401;
        session.HttpClient.Response.Headers.AddHeader("WWW-Authenticate", "NTLM");
    }

    private static void PrepareOriginChallenge(SessionEventArgs session, string? challengeToken)
    {
        session.HttpClient.Response.StatusCode = 401;
        session.HttpClient.Response.Headers.AddHeader("WWW-Authenticate",
            challengeToken == null ? "Negotiate" : "Negotiate " + challengeToken);

        // Keep the failure-page rewrite free of body bookkeeping; the challenge itself carries no body.
        session.HttpClient.Response.IsBodyRead = true;
        session.HttpClient.Response.Body = Array.Empty<byte>();
        session.HttpClient.Data["WinAuthRoundCount"] = AuthChallengeRoundLimit - 1;
    }

    [TestMethod]
    public void SuspectedChannelBindingMismatch_IsClearedWhenTheSessionIsRecycled()
    {
        var webClient = new HttpWebClient(null, new Request(), new Lazy<int>(() => 0));
        webClient.SuspectedChannelBindingMismatch = true;
        webClient.FinishSession();
        Assert.IsFalse(webClient.SuspectedChannelBindingMismatch,
            "a recycled session must not inherit the previous exchange's diagnostic flag");

        webClient.SuspectedChannelBindingMismatch = true;
        webClient.ResetForKeepAlive();
        Assert.IsFalse(webClient.SuspectedChannelBindingMismatch);

        webClient.SuspectedChannelBindingMismatch = true;
        webClient.RebindForTerminateLite(new Request());
        Assert.IsFalse(webClient.SuspectedChannelBindingMismatch);
    }

    [TestMethod]
    public void UpstreamDelegationState_KeepsOneContextPerTargetAndResets()
    {
        var data = new InternalDataStore();
        var options = new System.Net.Security.NegotiateAuthenticationClientOptions
        {
            Package = "Negotiate",
            TargetName = "HTTP/origin.test"
        };

        var first = UpstreamDelegationState.Acquire(data, "HTTP/origin.test", options);
        var again = UpstreamDelegationState.Acquire(data, "HTTP/origin.test", options);
        Assert.AreSame(first, again, "a multi-leg handshake must continue the same platform context");

        var other = UpstreamDelegationState.Acquire(data, "HTTP/other.test", options);
        Assert.AreNotSame(first, other, "a different SPN needs its own context");

        UpstreamDelegationState.Reset(data);
        Assert.AreEqual(0, data.Count, "every delegation context is released with the session");

        // Reset is idempotent, and a store that never held one is a no-op.
        UpstreamDelegationState.Reset(data);
        UpstreamDelegationState.Reset(null);
    }

    [TestMethod]
    public void UpstreamDelegationState_WithoutASessionStoreYieldsAStandaloneContext()
    {
        var options = new System.Net.Security.NegotiateAuthenticationClientOptions
        {
            Package = "Negotiate",
            TargetName = "HTTP/origin.test"
        };

        var entry = UpstreamDelegationState.Acquire(null, "HTTP/origin.test", options);
        using (entry.Authentication) Assert.AreEqual("HTTP/origin.test", entry.Authentication.TargetName);
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public async Task WindowsProvider_RefusesToRunWithoutWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The non-Windows guard only runs off Windows.");
            return;
        }

        var provider = new WindowsKerberosDelegationProvider();
        Assert.IsFalse(provider.IsAvailable);

        var context = new UpstreamImpersonationContext { TargetSpn = "HTTP/origin.test" };
        await Assert.ThrowsExactlyAsync<PlatformNotSupportedException>(async () =>
            await provider.AcquireAuthorizationTokenAsync(context, null, CancellationToken.None))
            .ConfigureAwait(false);
    }

    [TestMethod]
    [Timeout(60 * 1000)]
    public async Task ProcessIdentityOriginAuth_InjectsTheChannelBindingAndPinsTheSocket()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.EnableWinAuth = true;

        // A real TLS endpoint binding, captured from a loopback handshake the same way an origin hop does.
        var captured = await CaptureLoopbackBindingAsync(proxy).ConfigureAwait(false);
        using (captured.Binding)
        using (captured.Dispose)
        {
            Assert.IsNotNull(captured.Binding);

            ChannelBinding? seenBinding = null;
            string? seenChallenge = null;

            // The generator stands in for the platform provider, which cannot be driven without a directory.
            proxy.OriginWinAuthTokenGenerator = (_, scheme, challenge, _, binding) =>
            {
                seenBinding = binding;
                seenChallenge = challenge;
                Assert.AreEqual("Negotiate", scheme);
                return " cHJvY2Vzcy10b2tlbg==";
            };

            using var session = MakeSession(proxy);
            using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
            connection.OriginChannelBinding = captured.Binding;
            session.HttpClient.SetConnection(connection);
            PrepareOriginChallenge(session, challengeToken: null);

            await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

            Assert.IsTrue(session.ReRequest);
            Assert.AreEqual("Negotiate cHJvY2Vzcy10b2tlbg==",
                session.HttpClient.Request.Headers.GetFirstHeader(KnownHeaders.Authorization)?.Value);
            Assert.IsNull(seenChallenge, "the first leg carries no challenge token");

            Assert.AreSame(captured.Binding, seenBinding,
                "the binding resolved for this TLS hop must reach the token generator (extended protection)");

            Assert.IsTrue(connection.IsAuthenticationPinned);
        }
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task ProcessIdentityOriginAuth_SkipsBindingWhenTheSwitchIsOff()
    {
        using var proxy = new ProxyServer(false, false, false)
        {
            EnableWinAuth = true,
            EnableWinAuthChannelBinding = false
        };

        var generatorCalls = 0;
        proxy.OriginWinAuthTokenGenerator = (_, _, _, _, binding) =>
        {
            generatorCalls++;
            Assert.IsNull(binding, "capture is disabled, so no binding may be resolved");
            return " dG9rZW4=";
        };

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.AreEqual(1, generatorCalls);
        Assert.IsTrue(session.ReRequest);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task ProcessIdentityOriginAuth_ContinuationLegForwardsTheChallengeToken()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.EnableWinAuth = true;

        string? seenChallenge = null;
        proxy.OriginWinAuthTokenGenerator = (_, _, challenge, _, _) =>
        {
            seenChallenge = challenge;
            return " ZmluYWw=";
        };

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);

        // A continuation needs a stored initial context, which the challenge-token expectation checks.
        var token = Convert.ToBase64String(new byte[] { 9, 8, 7 });
        session.HttpClient.Data["AuthState"] = new State { AuthState = State.WinAuthState.InitialToken };
        PrepareOriginChallenge(session, token);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.AreEqual(token, seenChallenge);
        Assert.IsTrue(session.ReRequest);
        Assert.AreEqual("Negotiate ZmluYWw=",
            session.HttpClient.Request.Headers.GetFirstHeader(KnownHeaders.Authorization)?.Value);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task ProcessIdentityOriginAuth_OversizedTokenStopsTheHandshake()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.EnableWinAuth = true;

        // MaxWinAuthTokenBytes is 12288 decoded bytes by default; a token well past that must be refused
        // rather than written to the origin.
        proxy.OriginWinAuthTokenGenerator = (_, _, _, _, _) =>
            " " + Convert.ToBase64String(new byte[64 * 1024]);

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await InvokeHandle401Async(proxy, session)).ConfigureAwait(false);

        Assert.IsFalse(session.ReRequest);
    }

    [TestMethod]
    public void Delegation_BuiltInProviderIsCreatedAndReadsTheCurrentUpnResolver()
    {
        using var proxy = new ProxyServer(false, false, false);
        var provider = proxy.CreateBuiltInImpersonationProvider();

        Assert.IsInstanceOfType<WindowsKerberosDelegationProvider>(provider);
        Assert.AreEqual(OperatingSystem.IsWindows(), provider.IsAvailable);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_ContinuationLegReplaysTheBody()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ConstrainedDelegation;

        byte[]? seenChallenge = null;
        proxy.UpstreamImpersonationProvider = new DelegateUpstreamImpersonationProvider((_, challenge, _) =>
        {
            seenChallenge = challenge;
            return ValueTask.FromResult<string?>("ZmluYWw=");
        });

        using var session = MakeSession(proxy, remoteIdentity: new GenericIdentity("CORP\\alice"));
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);

        session.HttpClient.Request.Method = "POST";
        var body = Encoding.UTF8.GetBytes("payload");
        session.HttpClient.Request.Body = body;
        session.HttpClient.Request.ContentLength = body.Length;

        // A continuation leg only replays a body the exchange originally had.
        session.HttpClient.Request.OriginalHasBody = true;

        var challengeBytes = new byte[] { 4, 5, 6 };
        PrepareOriginChallenge(session, Convert.ToBase64String(challengeBytes));

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.IsTrue(session.ReRequest);
        CollectionAssert.AreEqual(challengeBytes, seenChallenge);
        Assert.AreEqual(body.Length, session.HttpClient.Request.ContentLength,
            "a delegated continuation leg must replay the buffered request body");
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_MalformedChallengeToken_StopsWithoutAProviderCall()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ConstrainedDelegation;

        var providerCalls = 0;
        proxy.UpstreamImpersonationProvider = new DelegateUpstreamImpersonationProvider((_, _, _) =>
        {
            providerCalls++;
            return ValueTask.FromResult<string?>("dG9rZW4=");
        });

        using var session = MakeSession(proxy, remoteIdentity: new GenericIdentity("CORP\\alice"));
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, "not-valid-base64!!");

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.AreEqual(0, providerCalls, "a malformed challenge cannot be answered under any identity");
        Assert.IsFalse(session.ReRequest);
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task Delegation_CredentialsProviderSuppliesTheTargetSpn()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ConstrainedDelegation;
        proxy.WinAuthCredentialsProvider = _ => Task.FromResult<WinAuthCredentials?>(new WinAuthCredentials
        {
            UserName = "alice",
            TargetSpn = "HTTP/explicit.corp.example"
        });

        string? seenSpn = null;
        proxy.UpstreamImpersonationProvider = new DelegateUpstreamImpersonationProvider((context, _, _) =>
        {
            seenSpn = context.TargetSpn;
            return ValueTask.FromResult<string?>("dG9rZW4=");
        });

        using var session = MakeSession(proxy, remoteIdentity: new GenericIdentity("CORP\\alice"));
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.AreEqual("HTTP/explicit.corp.example", seenSpn);
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    [Timeout(60 * 1000)]
    public async Task WindowsProvider_ConstrainedDelegation_ProducesARealOriginToken()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The Windows SSPI delegation pipeline only runs on Windows.");
            return;
        }

        var provider = new WindowsKerberosDelegationProvider();
        if (!provider.IsAvailable)
        {
            Assert.Inconclusive("This Windows process identity cannot obtain a logon token.");
            return;
        }

        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);

        // The process identity stands in for the downstream client; SSPI mints an initial NTLM/Negotiate
        // token for the origin SPN on the client side without needing a reachable KDC, which is exactly the
        // token-production path the provider owns.
        using var downstream = WindowsIdentity.GetCurrent();
        var context = new UpstreamImpersonationContext
        {
            TargetSpn = "HTTP/localhost",
            OriginHost = "localhost",
            OriginPort = 80,
            Scheme = "Negotiate",
            Mode = KerberosDelegationMode.ConstrainedDelegation,
            ClientIdentity = downstream,
            Session = session
        };

        var token = await provider.AcquireAuthorizationTokenAsync(context, null, CancellationToken.None)
            .ConfigureAwait(false);

        Assert.IsNotNull(token, "an initial origin token must be produced under the impersonated identity");
        Assert.IsTrue(Convert.FromBase64String(token!).Length > 0,
            "the token must be valid base64 carrying a real SSPI blob");
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    [Timeout(60 * 1000)]
    public async Task WindowsProvider_ReleasesTheNegotiationContextOnDispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The Windows SSPI delegation pipeline only runs on Windows.");
            return;
        }

        var provider = new WindowsKerberosDelegationProvider();
        if (!provider.IsAvailable)
        {
            Assert.Inconclusive("This Windows process identity cannot obtain a logon token.");
            return;
        }

        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);
        using var downstream = WindowsIdentity.GetCurrent();

        var context = new UpstreamImpersonationContext
        {
            TargetSpn = "HTTP/localhost",
            Scheme = "Negotiate",
            Mode = KerberosDelegationMode.ConstrainedDelegation,
            ClientIdentity = downstream,
            Session = session
        };

        await provider.AcquireAuthorizationTokenAsync(context, null, CancellationToken.None).ConfigureAwait(false);

        // The session's outbound context is held on the session store so a continuation leg can resume it.
        Assert.IsTrue(session.HttpClient.Data.Count > 0,
            "the outbound negotiation context must be kept for the next leg");

        provider.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            provider.AcquireAuthorizationTokenAsync(context, null, CancellationToken.None).AsTask()
                .GetAwaiter().GetResult());

        provider.Dispose(); // idempotent
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    [Timeout(60 * 1000)]
    public async Task WindowsProvider_ProtocolTransitionWithAnUnknownUpn_SurfacesAsUnavailable()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The Windows S4U2Self logon only runs on Windows.");
            return;
        }

        var provider = new WindowsKerberosDelegationProvider();
        if (!provider.IsAvailable)
        {
            Assert.Inconclusive("This Windows process identity cannot obtain a logon token.");
            return;
        }

        using var proxy = new ProxyServer(false, false, false);
        proxy.KerberosDelegationMode = KerberosDelegationMode.ProtocolTransition;
        proxy.UpstreamImpersonationProvider = provider;

        var reports = new List<AuthDiagnosticEventArgs>();
        proxy.AuthDiagnostic += (_, e) => reports.Add(e);

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        session.SetRemoteIdentity(new GenericIdentity("no-such-user@invalid.example"));

        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.IsFalse(session.ReRequest,
            "an S4U2Self logon for an unknown account cannot produce a token, so nothing may be retried");
        Assert.IsTrue(reports.Any(r => r.Kind is AuthDiagnosticKind.DelegationUnavailable
            or AuthDiagnosticKind.DelegationDenied),
            "the failure must be reported as a structured delegation diagnostic");
    }

    [TestMethod]
    public void AcceptCapturedBinding_NullAndInvalidHandlesBecomeNoBinding()
    {
        Assert.IsNull(TcpConnectionFactory.AcceptCapturedBinding(null));

        using var invalid = new InvalidChannelBinding();
        Assert.IsTrue(invalid.IsInvalid, "precondition: an unset handle is invalid");
        Assert.IsNull(TcpConnectionFactory.AcceptCapturedBinding(invalid),
            "an unusable handle must never be attached to a connection");
    }

    [TestMethod]
    [Timeout(60 * 1000)]
    public async Task AcceptCapturedBinding_KeepsAUsableHandle()
    {
        using var proxy = new ProxyServer(false, false, false);
        var captured = await CaptureLoopbackBindingAsync(proxy).ConfigureAwait(false);
        using (captured.Binding)
        using (captured.Dispose)
        {
            Assert.AreSame(captured.Binding, TcpConnectionFactory.AcceptCapturedBinding(captured.Binding));
        }
    }

    [TestMethod]
    public void WinAuthHostMatcher_ReportsEmptiness()
    {
        var matcher = new WinAuthHostMatcher();
        Assert.IsTrue(matcher.IsEmpty);

        matcher.Hosts = new[] { "intranet.corp.example" };
        Assert.IsFalse(matcher.IsEmpty);

        matcher.Hosts = null!;
        Assert.IsTrue(matcher.IsEmpty);
    }

    [TestMethod]
    public void WindowsProvider_ReadsALongFormUpnSan()
    {
        // A UPN longer than 127 bytes forces the DER long-form length encoding inside the otherName
        // wrapper, which is the path a realistic enterprise UPN takes.
        var upn = new string('a', 140) + "@corp.example";
        using var certificate = CreateCertificateWithUpnSan(upn);

        Assert.AreEqual(upn, WindowsKerberosDelegationProvider.TryGetCertificateUpn(certificate));
    }

    [TestMethod]
    public void WindowsProvider_DisposeAcceptsALogger()
    {
        var provider = new WindowsKerberosDelegationProvider(null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        provider.Dispose();
        provider.Dispose(); // idempotent
        var disposed = (int)typeof(WindowsKerberosDelegationProvider)
            .GetField("disposed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(provider)!;
        Assert.AreEqual(1, disposed, "Dispose marks the provider disposed once");
    }

    [TestMethod]
    public void WindowsProvider_RejectsATruncatedSanExtension()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new CertificateRequest("CN=truncated", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);

        // The UPN OID is present but every length octet after it is missing, so the DER walk must stop
        // instead of reading past the buffer.
        var oidOnly = new byte[] { 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x14, 0x02, 0x03 };
        request.CertificateExtensions.Add(new X509Extension("2.5.29.17", oidOnly, critical: false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));

        Assert.IsNull(WindowsKerberosDelegationProvider.TryGetCertificateUpn(certificate));
    }

    [TestMethod]
    public void WindowsProvider_RejectsAnOtherNameThatIsNotAUtf8String()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new CertificateRequest("CN=non-utf8", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);

        // otherName whose value is an IA5String (0x16) rather than the UTF8String a UPN must use.
        var oid = new byte[] { 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x14, 0x02, 0x03 };
        var ia5 = Concat([0x16], DerLength(5), Encoding.ASCII.GetBytes("alice"));
        var wrapper = Concat([0xA0], DerLength(ia5.Length), ia5);
        var withOid = Concat([0x06], DerLength(oid.Length), oid, wrapper);
        var otherName = Concat([0xA0], DerLength(withOid.Length), withOid);
        var san = Concat([0x30], DerLength(otherName.Length), otherName);

        request.CertificateExtensions.Add(new X509Extension("2.5.29.17", san, critical: false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));

        Assert.IsNull(WindowsKerberosDelegationProvider.TryGetCertificateUpn(certificate),
            "a non-UTF8 otherName is not a UPN");
    }

    [TestMethod]
    public void WindowsProvider_RejectsAnOverlongDerLengthPrefix()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new CertificateRequest("CN=overlong", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);

        // A 0x84 length prefix claims a 4-byte length, which the reader refuses (it accepts up to 3), so a
        // malformed extension cannot drive a huge allocation.
        var oid = new byte[] { 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x14, 0x02, 0x03 };
        var san = Concat([0x30], [0x84], [0x00, 0x00, 0x00, 0x01], oid);
        request.CertificateExtensions.Add(new X509Extension("2.5.29.17", san, critical: false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));

        Assert.IsNull(WindowsKerberosDelegationProvider.TryGetCertificateUpn(certificate));
    }

    [TestMethod]
    public void WindowsProvider_ReadsAPlainStringUpnFromTheSubject()
    {
        // A certificate whose subject carries a UPN-shaped CN still has no SAN UPN, which is what
        // protocol transition needs: it must not guess one from the subject.
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new CertificateRequest("CN=alice@corp.example", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));

        Assert.IsNull(WindowsKerberosDelegationProvider.TryGetCertificateUpn(certificate));
    }

    [TestMethod]
    [Timeout(30 * 1000)]
    public async Task ProcessIdentityOriginAuth_InvalidContinuationStateRewritesTheFailurePage()
    {
        using var proxy = new ProxyServer(false, false, false);
        proxy.EnableWinAuth = true;
        proxy.OriginWinAuthTokenGenerator = (_, _, _, _, _) => " dG9rZW4=";

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);

        // A continuation challenge expects an initial context, but the session never acquired one, so the
        // state machine refuses the leg and answers with the authentication-failure page.
        session.HttpClient.Data["AuthState"] = new State { AuthState = State.WinAuthState.Unauthorized };
        PrepareOriginChallenge(session, Convert.ToBase64String(new byte[] { 1, 2, 3 }));

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        Assert.IsFalse(session.ReRequest);
        StringAssert.Contains(Encoding.UTF8.GetString(session.HttpClient.Response.Body), "inserted-by-proxy");
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    [Timeout(30 * 1000)]
    public async Task ProcessIdentityOriginAuth_RealProviderMintsAnInitialToken()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("SSPI is required to mint a real origin token.");
            return;
        }

        using var proxy = new ProxyServer(false, false, false);
        proxy.EnableWinAuth = true;

        using var session = MakeSession(proxy);
        using var connection = await CreateServerConnectionAsync(proxy, isHttps: true).ConfigureAwait(false);
        session.HttpClient.SetConnection(connection);
        PrepareOriginChallenge(session, challengeToken: null);

        await InvokeHandle401Async(proxy, session).ConfigureAwait(false);

        // The SSPI provider produces a real initial blob; the session must stage it for the origin.
        Assert.IsTrue(session.ReRequest, "the platform provider must produce an initial token to send");
        var authorization = session.HttpClient.Request.Headers.GetFirstHeader(KnownHeaders.Authorization)?.Value;
        Assert.IsNotNull(authorization);
        StringAssert.StartsWith(authorization, "Negotiate ");
        Assert.IsTrue(Convert.FromBase64String(authorization!["Negotiate ".Length..]).Length > 0);
    }

    private static async Task InvokeHandle401Async(ProxyServer proxy, SessionEventArgs session)
    {
        var method = typeof(ProxyServer).GetMethod("Handle401UnAuthorized", PrivateInstance)
                     ?? throw new InvalidOperationException("Handle401UnAuthorized was not found.");
        await ((Task)method.Invoke(proxy, [session])!).ConfigureAwait(false);
    }

    /// <summary>
    ///     A <see cref="ChannelBinding" /> whose handle was never set, so it reports
    ///     <see cref="System.Runtime.InteropServices.SafeHandle.IsInvalid" />. Used to prove the acceptance
    ///     rule rejects an unusable handle without needing a broken provider.
    /// </summary>
    private sealed class InvalidChannelBinding : ChannelBinding
    {
        public override int Size => 0;

        protected override bool ReleaseHandle() => true;
    }

    /// <summary>
    ///     Builds a self-signed certificate whose subjectAlternativeName carries a UPN otherName
    ///     (<c>1.3.6.1.4.1.311.20.2.3</c>), the way a domain-issued smart-card logon certificate does.
    /// </summary>
    private static X509Certificate2 CreateCertificateWithUpnSan(string upn)
    {
        var oid = new byte[]
        {
            0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x14, 0x02, 0x03
        };
        var name = Encoding.UTF8.GetBytes(upn);

        // GeneralNames ::= SEQUENCE OF GeneralName, with otherName ([0] IMPLICIT OtherName):
        //   A0 <len> { OID, A0 <len> { UTF8String } }
        // Each length switches to DER long form once its content exceeds 127 bytes, which a realistic
        // enterprise UPN does - the short form alone would truncate the length octet.
        var utf8 = Concat([0x0C], DerLength(name.Length), name);
        var wrapper = Concat([0xA0], DerLength(utf8.Length), utf8);
        var withOid = Concat([0x06], DerLength(oid.Length), oid, wrapper);
        var otherName = Concat([0xA0], DerLength(withOid.Length), withOid);
        var san = Concat([0x30], DerLength(otherName.Length), otherName);

        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new CertificateRequest("CN=upn-client", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509Extension("2.5.29.17", san, critical: false));

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    /// <summary>DER definite-length octets: one byte under 128, otherwise the long form.</summary>
    private static byte[] DerLength(int length)
    {
        if (length < 0x80) return [(byte)length];
        if (length <= 0xFF) return [0x81, (byte)length];

        return [0x82, (byte)(length >> 8), (byte)(length & 0xFF)];
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var part in parts) total += part.Length;

        var result = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }

        return result;
    }
}
