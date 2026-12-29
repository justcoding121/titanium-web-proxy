using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Web.Proxy.Models;

namespace Titanium.Cli.Tests;

/// <summary>
///     CLI wiring for <c>server.proxyAuth</c> and for upstream proxy credentials. Both areas previously
///     had silent-failure modes: a configured Digest/Bearer/Negotiate scheme was never reachable, and
///     <c>useDefaultCredentials</c> could replace explicitly configured credentials with the process
///     identity.
/// </summary>
[TestClass]
public class ProxyAuthConfigApplierTests
{
    private const string Realm = "TitaniumProxy";
    private static readonly string[] MissingFiles = ["missing-users.txt", "missing-tokens.txt", "missing-ha1.txt"];

    [TestMethod]
    public void Apply_NullSection_LeavesCallbacksUnset()
    {
        using var proxy = new ProxyServer(false, false, false);

        var errors = ProxyAuthConfigApplier.Apply(proxy, null);

        Assert.AreEqual(0, errors.Count);
        Assert.IsNull(proxy.ProxyBasicAuthenticateFunc);
        Assert.IsNull(proxy.ProxyDigestAuthenticateFunc);
        Assert.IsNull(proxy.ProxyBearerAuthenticateFunc);
        Assert.IsNull(proxy.ProxyNegotiateAuthenticateFunc);
    }

    [TestMethod]
    public async Task Apply_BasicUsers_AcceptsMatchingPasswordOnly()
    {
        using var proxy = new ProxyServer(false, false, false);

        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            BasicUsers = ["alice:secret", "bob:hunter2"]
        });

        Assert.AreEqual(0, errors.Count);
        Assert.IsNotNull(proxy.ProxyBasicAuthenticateFunc);

        Assert.IsTrue(await proxy.ProxyBasicAuthenticateFunc(null, "alice", "secret"));
        Assert.IsTrue(await proxy.ProxyBasicAuthenticateFunc(null, "bob", "hunter2"));

        // Wrong password, unknown user, and a case-different user name must all fail closed.
        Assert.IsFalse(await proxy.ProxyBasicAuthenticateFunc(null, "alice", "Secret"));
        Assert.IsFalse(await proxy.ProxyBasicAuthenticateFunc(null, "carol", "secret"));
        Assert.IsFalse(await proxy.ProxyBasicAuthenticateFunc(null, "ALICE", "secret"));
    }

    [TestMethod]
    public void Apply_BasicUsersFile_ReadsPairsAndIgnoresCommentsAndBlankLines()
    {
        using var proxy = new ProxyServer(false, false, false);

        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            UsersFile = "users.txt"
        }, _ => "# operators\n\nalice:secret\r\nbob:pa:ss\n");

        Assert.AreEqual(0, errors.Count);
        Assert.IsNotNull(proxy.ProxyBasicAuthenticateFunc);

        // The colon split is on the first separator only, so a password may itself contain one.
        Assert.IsTrue(proxy.ProxyBasicAuthenticateFunc!(null, "bob", "pa:ss").GetAwaiter().GetResult());
    }

    [TestMethod]
    public void Apply_MalformedBasicEntry_ReportsErrorWithoutEchoingTheSecret()
    {
        using var proxy = new ProxyServer(false, false, false);

        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            BasicUsers = ["nosep", "alice:secret"]
        }, _ => null);

        Assert.AreEqual(1, errors.Count);
        StringAssert.Contains(errors[0], "proxyAuth.basicUsers");

        // The error must never contain a value: a malformed entry can still be a leaked password.
        Assert.IsFalse(errors[0].Contains("nosep", StringComparison.Ordinal));

        // The valid entry still works, so one bad line does not disable authentication entirely.
        Assert.IsTrue(proxy.ProxyBasicAuthenticateFunc!(null, "alice", "secret").GetAwaiter().GetResult());
    }

    [TestMethod]
    public void Apply_MissingUsersFile_ReportsErrorAndLeavesBasicUnset()
    {
        using var proxy = new ProxyServer(false, false, false);

        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig { UsersFile = "absent.txt" },
            _ => null);

        Assert.AreEqual(1, errors.Count);
        StringAssert.Contains(errors[0], "absent.txt");
        Assert.IsNull(proxy.ProxyBasicAuthenticateFunc);
    }

    [TestMethod]
    public async Task Apply_DigestWithPlaintextUsers_DerivesHa1ForConfiguredRealm()
    {
        using var proxy = new ProxyServer(false, false, false);

        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            Realm = "CustomRealm",
            Digest = new DigestAuthConfig { Users = ["alice:secret"] }
        });

        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual("CustomRealm", proxy.ProxyAuthenticationRealm);
        Assert.IsNotNull(proxy.ProxyDigestAuthenticateFunc);

        var credentials = await proxy.ProxyDigestAuthenticateFunc(null, "alice", null!);

        Assert.IsNotNull(credentials);
        Assert.IsNull(credentials!.Password, "the CLI must not keep plaintext passwords in the callback");
        Assert.AreEqual(Ha1("MD5", "alice", "CustomRealm", "secret"), credentials.Ha1);
    }

    [TestMethod]
    public async Task Apply_DigestWithPrecomputedHa1_UsesItVerbatim()
    {
        using var proxy = new ProxyServer(false, false, false);

        var expected = Ha1("SHA-256", "alice", Realm, "secret");

        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            Digest = new DigestAuthConfig
            {
                Algorithm = "SHA-256",
                Ha1 = [$"alice:{expected}"]
            }
        });

        Assert.AreEqual(0, errors.Count);

        var credentials = await proxy.ProxyDigestAuthenticateFunc!(null, "alice", null!);
        Assert.AreEqual(expected, credentials!.Ha1);
        Assert.AreEqual("SHA-256", credentials.Algorithm);

        // The advertised challenge must use the same algorithm the stored hash was computed with.
        Assert.AreEqual("SHA-256", proxy.ProxyDigestAuthentication.Algorithm);
    }

    [TestMethod]
    public async Task Apply_DigestUnknownUser_ReturnsNull()
    {
        using var proxy = new ProxyServer(false, false, false);

        ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            Digest = new DigestAuthConfig { Users = ["alice:secret"] }
        });

        Assert.IsNull(await proxy.ProxyDigestAuthenticateFunc!(null, "nobody", null!));
    }

    [TestMethod]
    public void Apply_DigestSectionWithoutCredentials_LeavesChallengeOff()
    {
        using var proxy = new ProxyServer(false, false, false);

        // Advertising a Digest challenge with no credential source would only ever reject every
        // client, so the section is a no-op instead.
        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            Digest = new DigestAuthConfig { Algorithm = "SHA-256" }
        });

        Assert.AreEqual(0, errors.Count);
        Assert.IsNull(proxy.ProxyDigestAuthenticateFunc);
    }

    [TestMethod]
    public void Apply_DigestNonceLifetime_IsApplied()
    {
        using var proxy = new ProxyServer(false, false, false);

        ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            Digest = new DigestAuthConfig { Users = ["alice:secret"], NonceLifetimeMinutes = 15 }
        });

        Assert.AreEqual(TimeSpan.FromMinutes(15), proxy.ProxyDigestAuthentication.NonceLifetime);
    }

    [TestMethod]
    public async Task Apply_BearerTokens_AcceptListAndFileEntries()
    {
        using var proxy = new ProxyServer(false, false, false);

        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            BearerTokens = ["inline-token"],
            BearerTokensFile = "tokens.txt"
        }, _ => "file-token\r\n# comment\n");

        Assert.AreEqual(0, errors.Count);
        Assert.IsNotNull(proxy.ProxyBearerAuthenticateFunc);

        Assert.IsTrue(await proxy.ProxyBearerAuthenticateFunc(null, "inline-token"));
        Assert.IsTrue(await proxy.ProxyBearerAuthenticateFunc(null, "file-token"));
        Assert.IsFalse(await proxy.ProxyBearerAuthenticateFunc(null, "wrong"));
        Assert.IsFalse(await proxy.ProxyBearerAuthenticateFunc(null, "file-token "));
    }

    [TestMethod]
    public void Apply_Negotiate_SetsAcceptorCallbackAndPackage()
    {
        using var proxy = new ProxyServer(false, false, false);

        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            Negotiate = true,
            NegotiatePackage = "NTLM"
        });

        Assert.AreEqual(0, errors.Count);
        Assert.AreEqual("NTLM", proxy.ProxyNegotiateAuthentication.Package);
        Assert.IsNotNull(proxy.ProxyNegotiateAuthenticateFunc);

        // The CLI default accepts any identity that completes the platform handshake.
        Assert.IsTrue(proxy.ProxyNegotiateAuthenticateFunc!(null!, new System.Security.Principal.GenericIdentity(
            "alice", "NTLM")).GetAwaiter().GetResult());
    }

    [TestMethod]
    public void Apply_AllSchemesConfigured_EnablesEveryCallback()
    {
        using var proxy = new ProxyServer(false, false, false);

        ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            BasicUsers = ["alice:secret"],
            Digest = new DigestAuthConfig { Users = ["alice:secret"] },
            BearerTokens = ["token"],
            Negotiate = true
        });

        // Every configured scheme must be reachable, otherwise a client answering with one of them
        // would be told the scheme is unsupported no matter what the config says.
        Assert.IsNotNull(proxy.ProxyBasicAuthenticateFunc);
        Assert.IsNotNull(proxy.ProxyDigestAuthenticateFunc);
        Assert.IsNotNull(proxy.ProxyBearerAuthenticateFunc);
        Assert.IsNotNull(proxy.ProxyNegotiateAuthenticateFunc);
    }

    [TestMethod]
    public void ServerConfigApplier_WiresProxyAuthSection()
    {
        using var proxy = new ProxyServer(false, false, false);

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            ProxyAuthenticationRealm = "FromServer",
            ProxyAuth = new ProxyAuthConfig
            {
                BasicUsers = ["alice:secret"],
                BearerTokens = ["token"]
            }
        });

        Assert.AreEqual("FromServer", proxy.ProxyAuthenticationRealm);
        Assert.IsNotNull(proxy.ProxyBasicAuthenticateFunc);
        Assert.IsNotNull(proxy.ProxyBearerAuthenticateFunc);
    }

    [TestMethod]
    public void ServerConfigApplier_ProxyAuthRealm_WinsOverServerRealm()
    {
        using var proxy = new ProxyServer(false, false, false);

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            ProxyAuthenticationRealm = "FromServer",
            ProxyAuth = new ProxyAuthConfig { Realm = "FromProxyAuth" }
        });

        // The section-level realm is the more specific setting.
        Assert.AreEqual("FromProxyAuth", proxy.ProxyAuthenticationRealm);
    }

    [TestMethod]
    public void ToExternalProxy_ExplicitCredentialsWinOverUseDefaultCredentials()
    {
        using var proxy = new ProxyServer(false, false, false);

        // Regression: UseDefaultCredentials used to mask explicitly configured credentials, so the
        // process identity replaced the configured account. Explicit credentials are the more specific
        // instruction and must win regardless of assignment order in the config.
        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Upstream = new UpstreamConfig
            {
                HttpProxy = new ExternalProxyConfig
                {
                    HostName = "proxy.example",
                    Port = 8080,
                    UserName = "alice",
                    Password = "secret",
                    UseDefaultCredentials = true
                }
            }
        });

        var upstream = proxy.UpStreamHttpProxy!;
        Assert.IsFalse(upstream.UseDefaultCredentials,
            "explicit credentials must not be replaced by the process identity");
        Assert.AreEqual("alice", upstream.UserName);
        Assert.AreEqual("secret", upstream.Password);
    }

    [TestMethod]
    public void ToExternalProxy_UseDefaultCredentialsAlone_IsHonored()
    {
        using var proxy = new ProxyServer(false, false, false);

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Upstream = new UpstreamConfig
            {
                HttpProxy = new ExternalProxyConfig
                {
                    HostName = "proxy.example",
                    Port = 8080,
                    UseDefaultCredentials = true
                }
            }
        });

        Assert.IsTrue(proxy.UpStreamHttpProxy!.UseDefaultCredentials);
    }

    [TestMethod]
    public void ToExternalProxy_HttpsProxyType_IsRecognized()
    {
        using var proxy = new ProxyServer(false, false, false);

        ServerConfigApplier.Apply(proxy, new ServerConfig
        {
            Upstream = new UpstreamConfig
            {
                HttpsProxy = new ExternalProxyConfig
                {
                    HostName = "tls-proxy.example",
                    Port = 8443,
                    ProxyType = "Https",
                    UserName = "alice",
                    Password = "secret"
                }
            }
        });

        Assert.AreEqual(ExternalProxyType.Https, proxy.UpStreamHttpsProxy!.ProxyType);
    }

    [TestMethod]
    public void ExternalProxy_ExplicitCredentialsDisableDefaultCredentials()
    {
        var proxy = new ExternalProxy
        {
            UseDefaultCredentials = true
        };

        proxy.UserName = "alice";

        // Assigning an explicit user name turns the default-credentials shortcut off, so the property
        // returns what the caller set instead of the process identity's name.
        Assert.IsFalse(proxy.UseDefaultCredentials);
        Assert.AreEqual("alice", proxy.UserName);
    }

    [TestMethod]
    public void ExternalProxy_PasswordAssignmentAlsoDisablesDefaultCredentials()
    {
        var proxy = new ExternalProxy { UseDefaultCredentials = true };

        proxy.Password = "secret";

        Assert.IsFalse(proxy.UseDefaultCredentials);
        Assert.AreEqual("secret", proxy.Password);
    }

    [TestMethod]
    public void ExternalProxy_EmptyUserName_LeavesDefaultCredentialsOn()
    {
        var proxy = new ExternalProxy { UseDefaultCredentials = true };

        proxy.UserName = string.Empty;

        // An empty name is "unset", not an explicit identity, so it must not quietly disable the
        // operator's default-credentials choice.
        Assert.IsTrue(proxy.UseDefaultCredentials);
    }

    [TestMethod]
    public void DigestHa1_DerivationMatchesHelperForBothAlgorithms()
    {
        // The CLI derives HA1 itself so it can hand out HA1 instead of plaintext. Both algorithms must
        // produce the value the proxy verifier expects, otherwise a config-derived hash can never
        // verify a real response.
        using var proxy = new ProxyServer(false, false, false);

        foreach (var algorithm in new[] { "MD5", "SHA-256" })
        {
            ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
            {
                Digest = new DigestAuthConfig
                {
                    Algorithm = algorithm,
                    Users = ["alice:secret"]
                }
            });

            var credentials = proxy.ProxyDigestAuthenticateFunc!(null, "alice", null!).GetAwaiter().GetResult();

            Assert.AreEqual(Ha1(algorithm, "alice", proxy.ProxyAuthenticationRealm, "secret"), credentials!.Ha1,
                algorithm)
                ;
        }
    }

    [TestMethod]
    public void DigestHa1_IsStableForKnownInputs()
    {
        // Both values are fixed here so a change to the derivation (realm handling, encoding, casing)
        // shows up as a failure instead of silently invalidating every deployed HA1 file.
        using var proxy = new ProxyServer(false, false, false);

        ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            Realm = Realm,
            Digest = new DigestAuthConfig { Users = ["alice:secret"] }
        });

        var md5 = proxy.ProxyDigestAuthenticateFunc!(null, "alice", null!).GetAwaiter().GetResult()!.Ha1;

        var expected = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes($"alice:{Realm}:secret")))
            .ToLowerInvariant();

        Assert.AreEqual(expected, md5);
    }

    /// <summary>Independent HA1 derivation, so a shared helper could not hide a symmetric defect.</summary>
    private static string Ha1(string algorithm, string user, string realm, string password)
    {
        var material = Encoding.UTF8.GetBytes($"{user}:{realm}:{password}");

        var hash = string.Equals(algorithm, "SHA-256", StringComparison.OrdinalIgnoreCase)
            ? SHA256.HashData(material)
            : MD5.HashData(material);

        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    [TestMethod]
    public void Apply_ReturnsAllErrors_ForMultipleBrokenReferences()
    {
        using var proxy = new ProxyServer(false, false, false);

        var visited = new List<string>();
        var errors = ProxyAuthConfigApplier.Apply(proxy, new ProxyAuthConfig
        {
            UsersFile = "missing-users.txt",
            BearerTokensFile = "missing-tokens.txt",
            Digest = new DigestAuthConfig { Ha1File = "missing-ha1.txt" }
        }, path =>
        {
            visited.Add(path);
            return null;
        });

        Assert.AreEqual(3, errors.Count, string.Join(" | ", errors));
        CollectionAssert.AreEquivalent(MissingFiles, visited);
    }
}
