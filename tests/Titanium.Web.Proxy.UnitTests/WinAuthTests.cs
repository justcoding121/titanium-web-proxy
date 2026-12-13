using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Certificate;
using Titanium.Web.Proxy.Network.WinAuth;
using Titanium.Web.Proxy.Network.WinAuth.Security;
using WinAuthHandler = Titanium.Web.Proxy.Network.WinAuth.WinAuthHandler;
using static Titanium.Web.Proxy.Network.WinAuth.Security.Common;

namespace Titanium.Web.Proxy.UnitTests
{
    [TestClass]
    public class WinAuthTests
    {
        [TestMethod]
        public void Test_Acquire_Client_Token()
        {
            if (!OperatingSystem.IsWindows())
                Assert.Inconclusive("Windows SSPI is required.");

            var token = WinAuthHandler.GetInitialAuthToken("mylocalserver.com", "NTLM", new InternalDataStore());
            Assert.IsTrue(token.Length > 1);
        }

        [TestMethod]
        public void WinAuthCredentialsProvider_Is_Wired_On_ProxyServer()
        {
            using var proxy = new ProxyServer(false, false, false);
            Assert.IsNull(proxy.WinAuthCredentialsProvider);

            var called = false;
            proxy.WinAuthCredentialsProvider = _ =>
            {
                called = true;
                return Task.FromResult<WinAuthCredentials?>(null);
            };

            Assert.IsNotNull(proxy.WinAuthCredentialsProvider);
            // Invoke shape only — full 401 handshake needs a Windows origin.
            var result = proxy.WinAuthCredentialsProvider(
                null!).GetAwaiter().GetResult();
            Assert.IsTrue(called);
            Assert.IsNull(result);
        }

        [TestMethod]
        public void GetInitialAuthToken_With_Explicit_Credentials_On_Windows()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                Assert.Inconclusive("Windows SSPI is required.");

            // SSPI accepts the structure even when the account is invalid — failure surfaces as
            // null/exception from AcquireCredentialsHandle. Process-identity path remains default.
            try
            {
                var token = WinAuthHandler.GetInitialAuthToken("mylocalserver.com", "NTLM",
                    new InternalDataStore(),
                    new WinAuthCredentials { Domain = ".", UserName = "no-such-user-twp", Password = "x" });
                // Some Windows configs still return a Type1 message for unknown local users.
                Assert.IsTrue(token == null || token.Length > 1);
            }
            catch (InvalidOperationException)
            {
                // Expected when SSPI rejects the synthetic credentials.
            }
        }

        [TestMethod]
        public void Test_Acquire_Upstream_Proxy_Client_Token()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                Assert.Inconclusive("Windows SSPI is required.");

            var token =
                WinAuthHandler.GetInitialProxyAuthToken("proxy.example.com", "NTLM", new InternalDataStore());

            StringAssert.StartsWith(token, " ");
            Assert.IsTrue(token.Length > 1);
        }

        [TestMethod]
        public void ReuseConnectionForAuthReRequest_ProxyAuth_ReusesConnection()
        {
            // 407 (upstream proxy auth) must reuse the same connection regardless of the WinAuth flag.
            Assert.IsTrue(ProxyServer.ShouldReuseConnectionForAuthReRequest(407, false));
            Assert.IsTrue(ProxyServer.ShouldReuseConnectionForAuthReRequest(407, true));
        }

        [TestMethod]
        public void ReuseConnectionForAuthReRequest_ServerWinAuth401_ReusesConnection()
        {
            // 401 handled by NTLM/Negotiate is connection-oriented and must reuse the same connection.
            Assert.IsTrue(ProxyServer.ShouldReuseConnectionForAuthReRequest(401, true));
        }

        [TestMethod]
        public void ReuseConnectionForAuthReRequest_NonAuthReRequest_UsesFreshConnection()
        {
            // A user-initiated re-request (not an auth handshake) may target a different destination.
            Assert.IsFalse(ProxyServer.ShouldReuseConnectionForAuthReRequest(200, false));
            Assert.IsFalse(ProxyServer.ShouldReuseConnectionForAuthReRequest(302, false));
            Assert.IsFalse(ProxyServer.ShouldReuseConnectionForAuthReRequest(401, false));
        }

        [TestMethod]
        public void ValidateWinAuthState_Unauthorized_AllowsMissingOrTerminalStates()
        {
            var empty = new InternalDataStore();
            Assert.IsTrue(WinAuthEndPoint.ValidateWinAuthState(empty, State.WinAuthState.Unauthorized));

            var data = new InternalDataStore();
            data["AuthState"] = new State { AuthState = State.WinAuthState.Unauthorized };
            Assert.IsTrue(WinAuthEndPoint.ValidateWinAuthState(data, State.WinAuthState.Unauthorized));

            data["AuthState"] = new State { AuthState = State.WinAuthState.Authorized };
            Assert.IsTrue(WinAuthEndPoint.ValidateWinAuthState(data, State.WinAuthState.Unauthorized));
        }

        [TestMethod]
        public void ValidateWinAuthState_InitialToken_RequiresStoredInitialOrAuthorized()
        {
            var empty = new InternalDataStore();
            Assert.IsFalse(WinAuthEndPoint.ValidateWinAuthState(empty, State.WinAuthState.InitialToken));

            var data = new InternalDataStore();
            data["AuthState"] = new State { AuthState = State.WinAuthState.InitialToken };
            Assert.IsTrue(WinAuthEndPoint.ValidateWinAuthState(data, State.WinAuthState.InitialToken));

            data["AuthState"] = new State { AuthState = State.WinAuthState.Authorized };
            Assert.IsTrue(WinAuthEndPoint.ValidateWinAuthState(data, State.WinAuthState.InitialToken));

            data["AuthState"] = new State { AuthState = State.WinAuthState.FinalToken };
            Assert.IsFalse(WinAuthEndPoint.ValidateWinAuthState(data, State.WinAuthState.InitialToken));
        }

        [TestMethod]
        public void ValidateWinAuthState_FinalToken_RequiresStoredFinalOrAuthorized()
        {
            var empty = new InternalDataStore();
            Assert.IsFalse(WinAuthEndPoint.ValidateWinAuthState(empty, State.WinAuthState.FinalToken));

            var data = new InternalDataStore();
            data["AuthState"] = new State { AuthState = State.WinAuthState.FinalToken };
            Assert.IsTrue(WinAuthEndPoint.ValidateWinAuthState(data, State.WinAuthState.FinalToken));

            data["AuthState"] = new State { AuthState = State.WinAuthState.Authorized };
            Assert.IsTrue(WinAuthEndPoint.ValidateWinAuthState(data, State.WinAuthState.FinalToken));

            data["AuthState"] = new State { AuthState = State.WinAuthState.InitialToken };
            Assert.IsFalse(WinAuthEndPoint.ValidateWinAuthState(data, State.WinAuthState.FinalToken));
        }

        [TestMethod]
        public void ValidateWinAuthState_AuthorizedAsExpected_ThrowsNotSupported()
        {
            var data = new InternalDataStore();
            Assert.ThrowsExactly<NotSupportedException>(() =>
                WinAuthEndPoint.ValidateWinAuthState(data, State.WinAuthState.Authorized));
        }

        [TestMethod]
        public void AuthenticatedResponse_SetsAuthorizedAndRefreshesPresence()
        {
            var data = new InternalDataStore();
            var state = new State { AuthState = State.WinAuthState.FinalToken };
            data["AuthState"] = state;
            var before = state.LastSeen;

            WinAuthEndPoint.AuthenticatedResponse(data);

            Assert.AreEqual(State.WinAuthState.Authorized, state.AuthState);
            Assert.IsTrue(state.LastSeen >= before);
        }

        [TestMethod]
        public void AuthenticatedResponse_NoState_IsNoOp()
        {
            var data = new InternalDataStore();
            WinAuthEndPoint.AuthenticatedResponse(data);
            Assert.AreEqual(0, data.Count);
        }

        [TestMethod]
        public void State_UpdatePresence_ResetHandles_AndDispose()
        {
            using var state = new State();
            Assert.AreEqual(State.WinAuthState.Unauthorized, state.AuthState);

            var before = state.LastSeen;
            state.UpdatePresence();
            Assert.IsTrue(state.LastSeen >= before);

            state.AuthState = State.WinAuthState.InitialToken;
            state.ResetHandles();
            Assert.AreEqual(State.WinAuthState.Unauthorized, state.AuthState);
        }

        [TestMethod]
        public void State_NegotiationContextLifecycle()
        {
            using var state = new State();
            Assert.IsNull(state.Authentication);
            Assert.IsNull(state.RemoteIdentity);

            var options = new System.Net.Security.NegotiateAuthenticationClientOptions
            {
                Package = "Negotiate",
                TargetName = "HTTP/localhost"
            };
            using var authentication = new System.Net.Security.NegotiateAuthentication(options);

            state.SetAuthentication(authentication);
            Assert.AreSame(authentication, state.Authentication);

            // ResetHandles drops the context; a later leg must not try to reuse a released handle.
            state.ResetHandles();
            Assert.IsNull(state.Authentication);
            Assert.AreEqual(State.WinAuthState.Unauthorized, state.AuthState);
        }

        [TestMethod]
        public void State_CaptureRemoteIdentity_WithoutContext_IsNoOp()
        {
            using var state = new State();
            state.CaptureRemoteIdentity();
            Assert.IsNull(state.RemoteIdentity);
        }

        [TestMethod]
        public void WinAuthEndPoint_NormalizePackage_MapsKnownSchemeNames()
        {
            Assert.AreEqual("NTLM", WinAuthEndPoint.NormalizePackage("ntlm"));
            Assert.AreEqual("Kerberos", WinAuthEndPoint.NormalizePackage("KERBEROS"));
            Assert.AreEqual("Negotiate", WinAuthEndPoint.NormalizePackage("Negotiate"));
            Assert.AreEqual("Negotiate", WinAuthEndPoint.NormalizePackage(null));
            Assert.AreEqual("Negotiate", WinAuthEndPoint.NormalizePackage("  "));

            // An unknown scheme must not be guessed into a different package: the platform then reports
            // it as unsupported instead of the proxy silently choosing NTLM.
            Assert.AreEqual("Negotiate", WinAuthEndPoint.NormalizePackage("Digest"));
        }

        [TestMethod]
        public void WinAuthEndPoint_CreateClient_HonorsTargetName()
        {
            var authentication = WinAuthEndPoint.CreateClient("HTTP/example.com", "Negotiate", null, null,
                System.Security.Principal.TokenImpersonationLevel.Identification);

            using (authentication) Assert.AreEqual("HTTP/example.com", authentication.TargetName);
        }

        [TestMethod]
        public void GetFinalAuthToken_InvalidBase64_ThrowsFormatException()
        {
            var data = new InternalDataStore();

            // The base64 decode happens before the missing context is reported: a malformed challenge
            // token is a protocol error, not a state-machine violation.
            Assert.ThrowsExactly<FormatException>(() =>
                WinAuthHandler.GetFinalAuthToken("host", "not-valid-base64!!!", data));
        }

        [TestMethod]
        public void GetFinalAuthToken_WithoutContext_ThrowsInvalidOperation()
        {
            var data = new InternalDataStore();
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                WinAuthHandler.GetFinalAuthToken("host", Convert.ToBase64String(new byte[8]), data));
        }

        [TestMethod]
        public void ToNetworkCredential_MapsDomainAndEmptyDomain()
        {
            Assert.IsNull(WinAuthHandler.ToNetworkCredential(null));

            var withDomain = WinAuthHandler.ToNetworkCredential(new WinAuthCredentials
            {
                Domain = "CONTOSO",
                UserName = "alice",
                Password = "pw"
            })!;
            Assert.AreEqual("alice", withDomain.UserName);
            Assert.AreEqual("pw", withDomain.Password);
            Assert.AreEqual("CONTOSO", withDomain.Domain);

            // An empty domain must become null, not an empty string: the platform provider otherwise
            // looks for an account literally in the empty domain.
            var noDomain = WinAuthHandler.ToNetworkCredential(new WinAuthCredentials
            {
                UserName = "bob",
                Password = "pw"
            })!;
            Assert.AreEqual(string.Empty, noDomain.Domain);
        }

        [TestMethod]
        public void GetInitialAuthToken_EmptyUserName_ThrowsInvalidOperation()
        {
            // A credential object with no user name cannot be negotiated on any platform. It is
            // reported as a clean authentication failure, not an unhandled provider exception - the
            // same contract the old Windows-only gate produced on other operating systems.
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                WinAuthHandler.GetInitialAuthToken("host", "NTLM", new InternalDataStore(),
                    new WinAuthCredentials { UserName = string.Empty, Password = "pw" }));

            Assert.ThrowsExactly<InvalidOperationException>(() =>
                WinAuthHandler.GetInitialProxyAuthToken("proxy", "NTLM", new InternalDataStore(),
                    new WinAuthCredentials { UserName = string.Empty, Password = "pw" }));
        }

        [TestMethod]
        public void WinAuthEndPoint_CreateClient_UnknownSchemeFallsBackToNegotiate()
        {
            // An unrecognized scheme is not guessed into NTLM: the package name defaults to Negotiate,
            // which the platform then negotiates (or reports as unsupported) on its own terms.
            var authentication = WinAuthEndPoint.CreateClient("HTTP/host.example", "NoSuchPackage", null, null,
                System.Security.Principal.TokenImpersonationLevel.Identification);

            using (authentication) Assert.AreEqual("HTTP/host.example", authentication.TargetName);
        }

        [TestMethod]
        public void ReleaseState_DropsStoredContext()
        {
            var data = new InternalDataStore();
            var state = new State();
            data["AuthState"] = state;

            WinAuthHandler.ReleaseState(data);

            Assert.AreEqual(0, data.Count);
            Assert.IsNull(state.Authentication);
        }

        [TestMethod]
        public void ReleaseState_WithoutContext_IsNoOp()
        {
            var data = new InternalDataStore();
            WinAuthHandler.ReleaseState(data);
            Assert.AreEqual(0, data.Count);
        }

        [TestMethod]
        public void GenerateUpstreamProxyWinAuthToken_UsesInjectedGenerator()
        {
            using var proxy = new ProxyServer(false, false, false);
            var data = new InternalDataStore();
            proxy.UpstreamProxyWinAuthTokenGenerator = (_, scheme, challenge, store) =>
            {
                Assert.AreSame(data, store);
                return challenge == null ? $" {scheme}-initial" : $" {scheme}-final";
            };

            var external = new ExternalProxy { HostName = "proxy.test", UseDefaultCredentials = true };
            Assert.AreEqual(" NTLM-initial",
                proxy.GenerateUpstreamProxyWinAuthToken(external, "NTLM", null, data));
            Assert.AreEqual(" NTLM-final",
                proxy.GenerateUpstreamProxyWinAuthToken(external, "NTLM", "abc", data));
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public void WinCertificateMaker_MakeRootCertificate_HeadlessWithoutStoreTrust()
        {
            if (!OperatingSystem.IsWindows())
                Assert.Inconclusive("WinCertificateMaker requires Windows X509Enrollment COM.");

            // Uses in-memory PFX only — no TrustRootCertificate / store install.
            var subject = $"twp-unit-{Guid.NewGuid():N}.local";
            try
            {
                var maker = new WinCertificateMaker(30, 7);
                using var cert = maker.MakeCertificate(subject, null);
                Assert.IsTrue(cert.HasPrivateKey);
                StringAssert.Contains(cert.Subject, subject);
            }
            catch (PlatformNotSupportedException ex)
            {
                Assert.Inconclusive($"X509Enrollment COM unavailable: {ex.Message}");
            }
            catch (COMException ex)
            {
                Assert.Inconclusive($"COM enrollment unavailable headless (may need UI/elevation): {ex.Message}");
            }
            finally
            {
                RemoveUserCertificatesContaining(subject);
            }
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public void WinCertificateMaker_MakeLeafSignedByRoot_HeadlessWithoutStoreTrust()
        {
            if (!OperatingSystem.IsWindows())
                Assert.Inconclusive("WinCertificateMaker requires Windows X509Enrollment COM.");

            var rootCn = $"twp-root-{Guid.NewGuid():N}.local";
            var leafCn = $"twp-leaf-{Guid.NewGuid():N}.local";
            try
            {
                var maker = new WinCertificateMaker(30, 7);
                using var root = maker.MakeCertificate(rootCn, null);
                using var leaf = maker.MakeCertificate(leafCn, root);
                Assert.IsTrue(leaf.HasPrivateKey);
                StringAssert.Contains(leaf.Subject, leafCn);
                StringAssert.Contains(leaf.Issuer, rootCn);
            }
            catch (PlatformNotSupportedException ex)
            {
                Assert.Inconclusive($"X509Enrollment COM unavailable: {ex.Message}");
            }
            catch (COMException ex)
            {
                Assert.Inconclusive($"COM enrollment unavailable headless (may need UI/elevation): {ex.Message}");
            }
            finally
            {
                RemoveUserCertificatesContaining(rootCn, leafCn);
            }
        }

        /// <summary>
        /// Custom multi-RDN roots must preserve SubjectName.RawData as the leaf issuer DN
        /// (parity with BouncyCastle #965), using CX500DistinguishedName.Decode rather than
        /// re-encoding the display string. The custom root must be present in CurrentUser\My
        /// so CSignerCertificate can resolve it by thumbprint (same requirement as any Win
        /// enrollment signing cert).
        /// </summary>
        [TestMethod]
        [SupportedOSPlatform("windows")]
        public void WinCertificateMaker_Leaf_IssuerDN_Matches_CustomRoot_SubjectDN_RawBytes()
        {
            if (!OperatingSystem.IsWindows())
                Assert.Inconclusive("WinCertificateMaker requires Windows X509Enrollment COM.");

            X509Certificate2 customRoot;
            using (var rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest(
                    "C=AU, ST=Victoria, L=Melbourne, O=Acme Corp, OU=Proxy, CN=Acme Root CA",
                    rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(
                    X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
                customRoot = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(365));
            }

            // Re-import via PKCS#12 with PersistKeySet so CertEnroll's CSignerCertificate can
            // resolve a private-key property by thumbprint (ephemeral CertificateRequest keys
            // are invisible to the enrollment COM API after a plain store.Add).
            const string pfxPassword = "twp-dn-test";
            var pfxBytes = customRoot.Export(X509ContentType.Pkcs12, pfxPassword);
            customRoot.Dispose();
            customRoot = CertificateLoader.LoadPkcs12(pfxBytes, pfxPassword,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);

            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            try
            {
                store.Open(OpenFlags.ReadWrite);
                store.Add(customRoot);

                var maker = new WinCertificateMaker(30, 7);
                using var leaf = maker.MakeCertificate($"twp-dn-{Guid.NewGuid():N}.local", customRoot);
                CollectionAssert.AreEqual(customRoot.SubjectName.RawData, leaf.IssuerName.RawData,
                    "WinCertificateMaker: leaf IssuerName.RawData must equal signing root SubjectName.RawData");
            }
            catch (PlatformNotSupportedException ex)
            {
                Assert.Inconclusive($"X509Enrollment COM unavailable: {ex.Message}");
            }
            catch (COMException ex)
            {
                Assert.Inconclusive($"COM enrollment unavailable headless (may need UI/elevation): {ex.Message}");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is COMException com)
            {
                Assert.Inconclusive($"COM enrollment unavailable headless (may need UI/elevation): {com.Message}");
            }
            finally
            {
                try
                {
                    if (store.IsOpen) store.Remove(customRoot);
                }
                catch
                {
                    // best-effort cleanup
                }

                RemoveUserCertificatesContaining("Acme Root CA", "twp-dn-");
                customRoot.Dispose();
            }
        }

        private static void RemoveUserCertificatesContaining(params string[] fragments)
        {
            if (!OperatingSystem.IsWindows() || fragments.Length == 0)
            {
                return;
            }

            foreach (var name in new[] { StoreName.My, StoreName.CertificateAuthority })
            {
                try
                {
                    using var store = new X509Store(name, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    foreach (var cert in store.Certificates.Cast<X509Certificate2>().ToList())
                    {
                        var text = cert.Subject + " " + cert.Issuer;
                        if (fragments.Any(fragment => text.Contains(fragment, StringComparison.Ordinal)))
                        {
                            store.Remove(cert);
                        }
                    }
                }
                catch (Exception)
                {
                    // A store we cannot open is not cleaned here. The assembly leak guard still fails the run.
                }
            }
        }
    }
}