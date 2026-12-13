using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Localization;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Auth tab wiring: the proxy's <c>AuthDiagnostic</c> events and the per-session channel-binding flag reach the
/// captured snapshot, and the ViewModel exposes the decoded headers, the banner, and the one-click host action.
/// Every proxy object here is built in memory over loopback sockets; the desktop Inspector is never launched.
/// </summary>
[TestClass]
[DoNotParallelize]
public class AuthInspectWiringTests
{
    private static readonly BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    // ---------------------------------------------------------------- capture -> snapshot

    [TestMethod]
    public void CreatePreviewSnapshot_StampsTheCapturedDiagnostic()
    {
        using var interception = NewInterception();
        var (proxy, session, cts) = CreateBareSession();
        using (cts)
        using (session)
        {
            session.HttpClient.Request.Method = "POST";
            session.HttpClient.Request.RequestUriString = "https://web.example.com/app";
            session.HttpClient.Request.Host = "web.example.com";

            RaiseDiagnostic(interception, session,
                AuthDiagnosticKind.ChannelBindingMismatch, "web.example.com", "Negotiate", 401, "origin rejected the relayed token");

            var preview = CreatePreviewSnapshot(interception, session);
            Assert.IsNotNull(preview.AuthDiagnostics);
            Assert.AreEqual(1, preview.AuthDiagnostics!.Count);
            Assert.AreEqual(AuthDiagnosticKinds.ChannelBindingMismatch, preview.AuthDiagnostics[0].Kind);
            Assert.AreEqual("Negotiate", preview.AuthDiagnostics[0].Scheme);
            Assert.AreEqual(401, preview.AuthDiagnostics[0].StatusCode);
            Assert.IsTrue(preview.AuthDiagnostics[0].IsFailure);
            Assert.IsTrue(preview.SuspectedChannelBindingMismatch);
        }
    }

    [TestMethod]
    public void AuthDiagnostic_WithoutASessionIsIgnored()
    {
        using var interception = NewInterception();
        var handler = typeof(InterceptionService).GetMethod("OnProxyAuthDiagnostic", Private)!;
        var args = new AuthDiagnosticEventArgs(AuthDiagnosticKind.Http11Required, "web.example.com", "no session");
        handler.Invoke(interception, [null, args]);
        Assert.AreEqual(0, interception.AuthDiagnostics.SessionCount);
    }

    [TestMethod]
    public void AuthDiagnostic_OnALiveSessionPublishesAnUpdate()
    {
        using var interception = NewInterception();
        var (proxy, session, cts) = CreateBareSession();
        using (cts)
        using (session)
        {
            session.HttpClient.Request.RequestUriString = "https://live.example.com/";
            var preview = CreatePreviewSnapshot(interception, session);
            LiveSessions(interception)[session.HttpClient] = preview;

            SessionSnapshot? published = null;
            interception.SessionUpdated += (_, s) => published = s;
            RaiseDiagnostic(interception, session,
                AuthDiagnosticKind.DelegationDenied, "live.example.com", "Negotiate", 401, "directory refused delegation");

            Assert.IsNotNull(published);
            Assert.AreSame(preview, published);
            Assert.AreEqual(1, published!.AuthDiagnostics!.Count);
        }
    }

    [TestMethod]
    public void AuthDiagnosticCapture_CapsEntriesPerSession()
    {
        var capture = new AuthDiagnosticCapture();
        var key = new object();
        for (var i = 0; i < AuthDiagnosticCapture.MaxPerSession + 4; i++)
        {
            capture.Add(key, AuthDiagnosticCapture.Describe(
                AuthDiagnosticKind.Http11Required, "h" + i, "Negotiate", 401, "detail " + i));
        }

        var entries = capture.Get(key);
        Assert.AreEqual(AuthDiagnosticCapture.MaxPerSession, entries.Count);
        // Oldest dropped, newest kept.
        Assert.AreEqual("h" + (AuthDiagnosticCapture.MaxPerSession + 3), entries[^1].Host);

        capture.Remove(key);
        Assert.AreEqual(0, capture.Get(key).Count);
        Assert.AreEqual(0, capture.SessionCount);
    }

    [TestMethod]
    public void AuthDiagnosticCapture_ApplyDoesNotClearAnExistingSuspicion()
    {
        var capture = new AuthDiagnosticCapture();
        var key = new object();
        capture.Add(key, AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.Http11Required, "h", "Negotiate", 401, "detail"));

        var snapshot = new SessionSnapshot { SuspectedChannelBindingMismatch = true };
        capture.Apply(snapshot, key);
        Assert.IsTrue(snapshot.SuspectedChannelBindingMismatch, "an earlier mismatch flag must survive a later note");
        Assert.AreEqual(1, snapshot.AuthDiagnostics!.Count);

        // Nothing recorded for this key: the snapshot is left untouched.
        var untouched = new SessionSnapshot();
        capture.Apply(untouched, new object());
        Assert.IsNull(untouched.AuthDiagnostics);
        Assert.IsFalse(untouched.SuspectedChannelBindingMismatch);
    }

    [TestMethod]
    public void AuthDiagnosticCapture_DescribeMarksFailures()
    {
        Assert.IsTrue(AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.ChannelBindingMismatch, "h", "Negotiate", 401, "x").IsFailure);
        Assert.IsTrue(AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.DelegationDenied, "h", "Negotiate", 401, "x").IsFailure);
        Assert.IsTrue(AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.ChannelBindingUnavailable, "h", "Negotiate", 0, "x").IsFailure);
        Assert.IsFalse(AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.Http11Required, "h", "Negotiate", 401, "x").IsFailure);
        Assert.IsTrue(AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.DelegationUnavailable, "h", "Negotiate", 401, "x").IsDelegation);
        Assert.IsFalse(AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.Http11Required, "h", "Negotiate", 401, "x").IsDelegation);
    }

    [TestMethod]
    public void AuthDiagnosticCapture_RejectsNullArguments()
    {
        var capture = new AuthDiagnosticCapture();
        Assert.ThrowsExactly<ArgumentNullException>(() => capture.Add(null!, AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.Http11Required, "h", "N", 401, "d")));
        Assert.ThrowsExactly<ArgumentNullException>(() => capture.Add(new object(), null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => capture.Apply(null!, new object()));
        Assert.ThrowsExactly<ArgumentNullException>(() => capture.Apply(new SessionSnapshot(), null!));
    }

    [TestMethod]
    public void AuthDiagnosticCapture_ClearDropsEverything()
    {
        var capture = new AuthDiagnosticCapture();
        capture.Add(new object(), AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.Http11Required, "h", "Negotiate", 401, "detail"));
        Assert.AreEqual(1, capture.SessionCount);
        capture.Clear();
        Assert.AreEqual(0, capture.SessionCount);
    }

    [TestMethod]
    public void AuthDiagnosticCapture_ApplyRaisesMismatchFromEntries()
    {
        var capture = new AuthDiagnosticCapture();
        var key = new object();
        capture.Add(key, AuthDiagnosticCapture.Describe(
            AuthDiagnosticKind.ChannelBindingMismatch, "h", "Negotiate", 401, "detail"));

        var snapshot = new SessionSnapshot();
        capture.Apply(snapshot, key);
        Assert.IsTrue(snapshot.SuspectedChannelBindingMismatch);
    }

    [TestMethod]
    public void SnapshotCloneForDisk_KeepsAuthState()
    {
        var store = new SessionStore(new SessionStoreOptions { SpillBodiesToDisk = false });
        var snapshot = new SessionSnapshot
        {
            Id = 42,
            Method = "GET",
            Url = "https://web.example.com/",
            SuspectedChannelBindingMismatch = true,
            AuthDiagnostics =
            [
                AuthDiagnosticCapture.Describe(AuthDiagnosticKind.DelegationDenied, "h", "Negotiate", 401, "d"),
            ],
        };

        var clone = typeof(SessionStore)
            .GetMethod("CloneForDisk", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [snapshot]) as SessionSnapshot;

        Assert.IsNotNull(clone);
        Assert.IsTrue(clone!.SuspectedChannelBindingMismatch);
        Assert.AreEqual(1, clone.AuthDiagnostics!.Count);
        Assert.AreEqual(AuthDiagnosticKinds.DelegationDenied, clone.AuthDiagnostics[0].Kind);
        // The store is only constructed to reach the static clone; nothing was added to it.
        Assert.AreEqual(0, store.Sessions.Count);
    }

    // ---------------------------------------------------------------- ViewModel

    [TestMethod]
    public async Task AuthTab_ShowsDecodedBasicAndAddsTheHostToWinAuth()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, picker: new ScriptedInspectorPathPicker(), async (vm, settings) =>
            {
                var snapshot = Sess(1, "web.example.com");
                snapshot.RequestHeadersText = AuthTokenFactory.Headers(AuthTokenFactory.BasicHeader());
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];

                Assert.IsTrue(vm.ShowAuthTab);
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                StringAssert.Contains(vm.AuthHeadersText, "Username: alice");
                StringAssert.Contains(vm.AuthHeadersText, BasicTokenInfo.RedactedDisplayMask);
                Assert.IsFalse(vm.AuthHeadersText.Contains("s3cret", StringComparison.Ordinal));
                StringAssert.Contains(vm.AuthDiagnosticText, LanguageService.Get("auth.noDiagnostics"));
                Assert.IsFalse(vm.ShowAuthDiagnosticBanner);

                Assert.IsTrue(vm.AddAuthHostToWinAuthCommand.CanExecute(null));
                vm.AddAuthHostToWinAuthCommand.Execute(null);
                await WaitUntil(() => settings.Current.WinAuthHosts.Length > 0);
                Assert.AreEqual("web.example.com", settings.Current.WinAuthHosts);
                StringAssert.Contains(vm.StatusText, "web.example.com");
                Assert.AreEqual("web.example.com", vm.Interception.WinAuthHosts);

                // A second click reports that the host is already listed and does not duplicate it.
                vm.AddAuthHostToWinAuthCommand.Execute(null);
                await WaitUntil(() => vm.StatusText.Contains("web.example.com", StringComparison.Ordinal));
                Assert.AreEqual("web.example.com", settings.Current.WinAuthHosts);
                Assert.AreEqual(
                    LanguageService.Format("auth.alreadyInWinAuth", "web.example.com"),
                    vm.StatusText);
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_HostActionKeepsExistingEntriesAndRejectsAnUnusableHost()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, picker: new ScriptedInspectorPathPicker(), async (vm, settings) =>
            {
                settings.Current.WinAuthHosts = "*.corp.example";
                var snapshot = Sess(1, "Intranet.Example.COM.");
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];

                vm.AddAuthHostToWinAuthCommand.Execute(null);
                await WaitUntil(() => settings.Current.WinAuthHosts.Contains("intranet.example.com", StringComparison.Ordinal));
                Assert.AreEqual("*.corp.example\nintranet.example.com", settings.Current.WinAuthHosts);

                // A session with no host cannot be added.
                var anonymous = new SessionSnapshot { Id = 2, Method = "GET", Url = "" };
                vm.SeedSession(anonymous);
                vm.SelectedSession = anonymous;
                vm.AddAuthHostToWinAuthCommand.Execute(null);
                await WaitUntil(() => vm.StatusText.Contains(LanguageService.Get("auth.hostUnknown"), StringComparison.Ordinal));
                Assert.AreEqual("*.corp.example\nintranet.example.com", settings.Current.WinAuthHosts);
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_HostActionRefusesWhenTheWinAuthListIsFull()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, new ScriptedInspectorPathPicker(), (vm, settings) =>
            {
                settings.Current.WinAuthHosts = string.Join('\n',
                    Enumerable.Range(0, WinAuthHostList.MaxEntries).Select(i => "h" + i + ".example"));
                var snapshot = Sess(1, "web.example.com");
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];

                vm.AddAuthHostToWinAuthCommand.Execute(null);
                Assert.AreEqual(
                    LanguageService.Get(WinAuthHostList.TooMany),
                    vm.StatusText);
                Assert.AreEqual(WinAuthHostList.MaxEntries, settings.Current.WinAuthHosts.Split('\n').Length);
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_ChannelBindingMismatchShowsTheErrorBanner()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, picker: new ScriptedInspectorPathPicker(), (vm, _) =>
            {
                var snapshot = Sess(1, "web.example.com");
                snapshot.ResponseHeadersText = AuthTokenFactory.Headers("WWW-Authenticate: Negotiate");
                snapshot.SuspectedChannelBindingMismatch = true;
                snapshot.AuthDiagnostics =
                [
                    AuthDiagnosticCapture.Describe(
                        AuthDiagnosticKind.ChannelBindingMismatch, "web.example.com", "Negotiate", 401,
                        "the origin rejected the relayed token"),
                ];

                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;

                Assert.IsTrue(vm.ShowAuthDiagnosticBanner);
                Assert.AreEqual(BodyInspectNoticeSeverity.Error, vm.AuthDiagnosticSeverity);
                Assert.AreEqual(LanguageService.Get("auth.banner.channelBinding"), vm.AuthDiagnosticBanner);
                StringAssert.Contains(vm.AuthDiagnosticText, "ChannelBindingMismatch");
                StringAssert.Contains(vm.AuthDiagnosticText, "web.example.com");
                StringAssert.Contains(vm.AuthDiagnosticText, "HTTP 401");
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_BannerPrefersDelegationThenWarnsForSoftConditions()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, picker: new ScriptedInspectorPathPicker(), (vm, _) =>
            {
                var delegation = Sess(1, "web.example.com");
                delegation.AuthDiagnostics =
                [
                    AuthDiagnosticCapture.Describe(AuthDiagnosticKind.DelegationDenied, "web.example.com", "Negotiate", 401, "denied"),
                ];
                vm.SeedSession(delegation);
                vm.SelectedSession = vm.Sessions[0];
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                Assert.AreEqual(LanguageService.Get("auth.banner.delegation"), vm.AuthDiagnosticBanner);
                Assert.AreEqual(BodyInspectNoticeSeverity.Error, vm.AuthDiagnosticSeverity);

                var unavailable = Sess(2, "web.example.com");
                unavailable.AuthDiagnostics =
                [
                    AuthDiagnosticCapture.Describe(AuthDiagnosticKind.ChannelBindingUnavailable, "web.example.com", "Negotiate", 401, "no binding"),
                ];
                vm.SeedSession(unavailable);
                vm.SelectedSession = vm.Sessions[1];
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                Assert.AreEqual(LanguageService.Get("auth.banner.channelBindingUnavailable"), vm.AuthDiagnosticBanner);
                Assert.AreEqual(BodyInspectNoticeSeverity.Warning, vm.AuthDiagnosticSeverity);

                var http11 = Sess(3, "web.example.com");
                http11.AuthDiagnostics =
                [
                    AuthDiagnosticCapture.Describe(AuthDiagnosticKind.Http11Required, "web.example.com", "NTLM", 401, "downgrade"),
                ];
                vm.SeedSession(http11);
                vm.SelectedSession = vm.Sessions[2];
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                Assert.AreEqual(LanguageService.Get("auth.banner.http11"), vm.AuthDiagnosticBanner);
                Assert.AreEqual(BodyInspectNoticeSeverity.Warning, vm.AuthDiagnosticSeverity);

                // A diagnostic the tab has no banner for clears it.
                var other = Sess(4, "web.example.com");
                other.AuthDiagnostics =
                [
                    new AuthDiagnosticEntry { Kind = "SomethingElse", Detail = "x" },
                ];
                vm.SeedSession(other);
                vm.SelectedSession = vm.Sessions[3];
                Assert.IsFalse(vm.ShowAuthDiagnosticBanner);
                Assert.AreEqual("", vm.AuthDiagnosticBanner);
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_SuspicionWithoutDiagnosticsStillBanners()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, picker: new ScriptedInspectorPathPicker(), (vm, _) =>
            {
                var snapshot = Sess(1, "web.example.com");
                snapshot.SuspectedChannelBindingMismatch = true;
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];

                Assert.IsTrue(vm.ShowAuthTab);
                Assert.IsTrue(vm.ShowAuthDiagnosticBanner);
                Assert.AreEqual(LanguageService.Get("auth.banner.channelBinding"), vm.AuthDiagnosticBanner);
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_IsHiddenUntilASessionCarriesAuth()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, picker: new ScriptedInspectorPathPicker(), (vm, _) =>
            {
                var plain = Sess(1, "web.example.com");
                plain.RequestHeadersText = "Host: web.example.com\r\nAccept: */*\r\n";
                vm.SeedSession(plain);
                vm.SelectedSession = vm.Sessions[0];
                Assert.IsFalse(vm.ShowAuthTab);

                var withAuth = Sess(2, "web.example.com");
                withAuth.RequestHeadersText = AuthTokenFactory.BasicHeader();
                vm.SeedSession(withAuth);
                vm.SelectedSession = vm.Sessions[1];
                Assert.IsTrue(vm.ShowAuthTab);

                // Selecting a session without auth while the Auth tab is showing returns to the core tab.
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                vm.SelectedSession = vm.Sessions[0];
                Assert.IsFalse(vm.ShowAuthTab);
                Assert.AreEqual((int)InspectTab.Request, vm.SelectedInspectTabIndex);

                vm.SelectedSession = null;
                Assert.IsFalse(vm.ShowAuthTab);
                Assert.AreEqual("", vm.AuthHeadersText);
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_KeyTabPathDecodesTheTicketAndIsPersisted()
    {
        var settingsPath = TempSettingsPath();
        var keyTabPath = Path.Combine(Path.GetTempPath(), "twp-auth-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            AuthTokenFactory.WriteKeyTab(keyTabPath);
            var picker = new ScriptedInspectorPathPicker { OpenPath = keyTabPath };
            await WithVm(settingsPath, picker, async (vm, settings) =>
            {
                var snapshot = Sess(1, "web.example.com");
                snapshot.RequestHeadersText = AuthTokenFactory.Headers(
                    "Authorization: " + AuthTokenFactory.NegotiateApReqHeader());
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;

                StringAssert.Contains(vm.AuthHeadersText, "encrypted (supply a keytab to decrypt)");
                Assert.AreEqual("", vm.AuthKeyTabPath);

                vm.BrowseAuthKeyTabCommand.Execute(null);
                await WaitUntil(() => vm.AuthKeyTabPath.Length > 0);
                Assert.AreEqual(keyTabPath, settings.Current.AuthKeyTabPath);
                Assert.IsFalse(vm.AuthKeyTabError);

                StringAssert.Contains(vm.AuthHeadersText, AuthTokenFactory.ClientPrincipal);
                StringAssert.Contains(vm.AuthHeadersText, "Decrypted: yes (keytab)");
                StringAssert.Contains(vm.AuthHeadersText, AuthTokenFactory.PacGroupSids[0]);

                vm.ClearAuthKeyTabCommand.Execute(null);
                Assert.AreEqual("", vm.AuthKeyTabPath);
                Assert.IsNull(settings.Current.AuthKeyTabPath);
                StringAssert.Contains(vm.AuthHeadersText, "encrypted (supply a keytab to decrypt)");

                // A keytab that cannot be read is flagged rather than silently ignored.
                vm.SetAuthKeyTabPath(keyTabPath + ".missing");
                Assert.IsTrue(vm.AuthKeyTabError);
            });
        }
        finally
        {
            Delete(settingsPath);
            Delete(keyTabPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_BrowseCancelLeavesThePathAlone()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, new ScriptedInspectorPathPicker { OpenPath = null }, async (vm, settings) =>
            {
                vm.BrowseAuthKeyTabCommand.Execute(null);
                await Task.Delay(50);
                Assert.AreEqual("", vm.AuthKeyTabPath);
                Assert.IsNull(settings.Current.AuthKeyTabPath);
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_RefreshesWhenTheSelectedSessionGainsAuth()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, new ScriptedInspectorPathPicker(), (vm, _) =>
            {
                var snapshot = Sess(1, "web.example.com");
                snapshot.RequestHeadersText = AuthTokenFactory.BasicHeader("alice");
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                StringAssert.Contains(vm.AuthHeadersText, "Username: alice");

                snapshot.RequestHeadersText = AuthTokenFactory.BasicHeader("bob");
                vm.ApplySessionUpdated(snapshot);
                StringAssert.Contains(vm.AuthHeadersText, "Username: bob");
                Assert.IsFalse(vm.AuthHeadersText.Contains("Username: alice", StringComparison.Ordinal));
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_RepeatedRefreshReusesTheDecodedResult()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, new ScriptedInspectorPathPicker(), (vm, _) =>
            {
                var snapshot = Sess(1, "web.example.com");
                snapshot.RequestHeadersText = AuthTokenFactory.Headers(AuthTokenFactory.BasicHeader());
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];

                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                var first = vm.AuthHeadersText;
                // Leaving and re-entering the tab decodes the same headers again; the cache must return
                // the identical text rather than an empty or duplicated result.
                vm.SelectedInspectTabIndex = (int)InspectTab.Request;
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                Assert.AreEqual(first, vm.AuthHeadersText);
                StringAssert.Contains(vm.AuthHeadersText, "Username: alice");
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_NullKeyTabPathAndUnlistedSettingsAreTolerated()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, new ScriptedInspectorPathPicker(), (vm, settings) =>
            {
                vm.SetAuthKeyTabPath(null);
                Assert.AreEqual("", vm.AuthKeyTabPath);
                Assert.IsNull(settings.Current.AuthKeyTabPath);

                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;

                // A settings object whose list is null must not throw on the one-click host action.
                settings.Current.WinAuthHosts = null!;
                var snapshot = new SessionSnapshot { Id = 1, Method = "GET", Url = "https://web.example.com/", Host = null };
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];
                vm.SetAuthKeyTabPath(null);
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                vm.AddAuthHostToWinAuthCommand.Execute(null);
                Assert.AreEqual(LanguageService.Get("auth.hostUnknown"), vm.StatusText);

                // No diagnostics: the text says so rather than showing an empty box.
                Assert.AreEqual(LanguageService.Get("auth.noDiagnostics"), vm.AuthDiagnosticText);
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_RefreshIsSkippedWhileAnotherTabIsShowing()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, new ScriptedInspectorPathPicker(), (vm, _) =>
            {
                var snapshot = Sess(1, "web.example.com");
                snapshot.RequestHeadersText = AuthTokenFactory.BasicHeader("alice");
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                var before = vm.AuthHeadersText;

                vm.SelectedInspectTabIndex = (int)InspectTab.Request;
                snapshot.RequestHeadersText = AuthTokenFactory.BasicHeader("bob");
                vm.ApplySessionUpdated(snapshot);
                Assert.AreEqual(before, vm.AuthHeadersText, "the Auth tab must not rebuild while it is hidden");

                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;
                StringAssert.Contains(vm.AuthHeadersText, "Username: bob");
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_ShowsBothSectionsAndTheCopyCommandIsAvailable()
    {
        var settingsPath = TempSettingsPath();
        try
        {
            await WithVm(settingsPath, new ScriptedInspectorPathPicker(), (vm, _) =>
            {
                var snapshot = Sess(1, "web.example.com");
                snapshot.RequestHeadersText = AuthTokenFactory.Headers(AuthTokenFactory.BasicHeader());
                snapshot.ResponseHeadersText = AuthTokenFactory.Headers(AuthTokenFactory.DigestChallengeHeader());
                vm.SeedSession(snapshot);
                vm.SelectedSession = vm.Sessions[0];
                vm.SelectedInspectTabIndex = (int)InspectTab.Auth;

                StringAssert.Contains(vm.AuthHeadersText, LanguageService.Get("auth.request"));
                StringAssert.Contains(vm.AuthHeadersText, LanguageService.Get("auth.response"));
                StringAssert.Contains(vm.AuthHeadersText, "Scheme: Basic");
                StringAssert.Contains(vm.AuthHeadersText, "Scheme: Digest");
                Assert.IsTrue(vm.CopyAuthDetailCommand.CanExecute(null));
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
        }
    }

    [TestMethod]
    public async Task AuthTab_AppliesTheSavedKeyTabAtStartup()
    {
        var settingsPath = TempSettingsPath();
        var keyTabPath = Path.Combine(Path.GetTempPath(), "twp-auth-" + Guid.NewGuid().ToString("N") + ".keytab");
        try
        {
            AuthTokenFactory.WriteKeyTab(keyTabPath);
            var settings = new SettingsService(settingsPath);
            settings.Current.AuthKeyTabPath = keyTabPath;
            settings.Current.AutoStartCapture = false;
            settings.Save();

            await WithVm(settingsPath, new ScriptedInspectorPathPicker(), (vm, _) =>
            {
                Assert.AreEqual(keyTabPath, vm.AuthKeyTabPath);
                return Task.CompletedTask;
            });
        }
        finally
        {
            Delete(settingsPath);
            Delete(keyTabPath);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static InterceptionService NewInterception() =>
        new(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
            Capturing = true,
        };

    private static SessionSnapshot Sess(long id, string host) => new()
    {
        Id = id,
        Method = "GET",
        Url = "https://" + host + "/",
        Host = host,
        StatusCode = 200,
    };

    private static readonly MethodInfo CreatePreview = typeof(InterceptionService)
        .GetMethod("CreatePreviewSnapshot", Private)!;

    private static readonly FieldInfo LiveField = typeof(InterceptionService)
        .GetField("_live", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static SessionSnapshot CreatePreviewSnapshot(InterceptionService interception, SessionEventArgs session) =>
        (SessionSnapshot)CreatePreview.Invoke(interception, [session, true])!;

    private static System.Collections.IDictionary LiveSessions(InterceptionService interception) =>
        (System.Collections.IDictionary)LiveField.GetValue(interception)!;

    private static void RaiseDiagnostic(
        InterceptionService interception,
        SessionEventArgs session,
        AuthDiagnosticKind kind,
        string host,
        string scheme,
        int status,
        string detail)
    {
        var args = new AuthDiagnosticEventArgs(kind, host, detail)
        {
            Scheme = scheme,
            StatusCode = status,
            Session = session,
        };

        typeof(InterceptionService)
            .GetMethod("OnProxyAuthDiagnostic", Private)!
            .Invoke(interception, [null, args]);
    }

    private static (ProxyServer Proxy, SessionEventArgs Session, CancellationTokenSource Cts) CreateBareSession()
    {
        var proxy = new ProxyServer(userTrustRootCertificate: false);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var cts = new CancellationTokenSource();
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
        var session = new SessionEventArgs(proxy, endPoint, clientStream, null, cts);
        session.HttpClient.Request.Method = "GET";
        return (proxy, session, cts);
    }

    private static async Task WithVm(
        string settingsPath,
        IInspectorPathPicker picker,
        Func<MainWindowViewModel, SettingsService, Task> body)
    {
        LanguageService.Apply("en");
        var settings = new SettingsService(settingsPath);
        settings.Current.AutoStartCapture = false;
        settings.Save();

        var registry = new SessionRegistry(new SessionStoreOptions { SpillBodiesToDisk = false });
        var vm = new MainWindowViewModel(
            new SessionStreamBuffer(registry),
            registry,
            new UpdateService(settings),
            settings,
            new InterceptionService(new RecordingSystemProxyController()) { UseInMemoryTrustState = true },
            pathPicker: picker);
        await body(vm, settings).ConfigureAwait(false);
    }

    private static string TempSettingsPath() =>
        Path.Combine(Path.GetTempPath(), "twp-auth-vm-" + Guid.NewGuid().ToString("N") + ".json");

    private static void Delete(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static async Task WaitUntil(Func<bool> predicate, int timeoutMs = 12_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 >= deadline)
            {
                Assert.Fail("Timed out waiting for condition.");
            }

            await Task.Delay(25);
        }
    }
}
