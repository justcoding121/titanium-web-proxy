using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Web.Proxy.Models;

namespace Titanium.Cli.Tests;

/// <summary>
///     Phase 6 wiring for <c>listeners[].auth</c> and <c>listeners[].socks</c>: the SOCKS greeting accepts the
///     configured users, offers RFC 1961 GSS-API when asked, and carries the protocol knobs onto the endpoint.
///     The only listener these tests start is bound to 127.0.0.1.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RunCommandSocksListenerAuthWiringTests
{
    private static readonly BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Static;

    [TestMethod]
    [Timeout(30_000)]
    public async Task CreateSocksEndPoint_UsersAcceptTheConfiguredCredentialsThroughTheGreeting()
    {
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = CreateSocks(new ListenerConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            Type = "socks",
            Auth = new ListenerAuthConfig { Users = ["alice:secret", "bob:hunter2"] }
        });

        Assert.IsNotNull(endPoint.AuthenticateUserFunc);
        Assert.IsFalse(endPoint.EnableGssapiAuthentication,
            "a username/password listener does not offer GSS-API unless it asks to.");

        proxy.AddEndPoint(endPoint);
        proxy.Start();

        Assert.AreEqual(0x00, await AttemptGreetingAsync(proxy, "alice", "secret"),
            "a configured user must be granted.");
        Assert.AreEqual(0x00, await AttemptGreetingAsync(proxy, "bob", "hunter2"),
            "every configured user must be granted.");
        Assert.AreEqual(0x01, await AttemptGreetingAsync(proxy, "alice", "wrong"),
            "a wrong password must be refused.");
        Assert.AreEqual(0x01, await AttemptGreetingAsync(proxy, "carol", "secret"),
            "an unknown user must be refused.");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task CreateSocksEndPoint_UsersFileIsReadAndCommentsAreSkipped()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-socks-users-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllLines(path, ["# managed by ops", "carol:pa55word", string.Empty, "dave:letmein"]);
        try
        {
            using var proxy = new ProxyServer(false, false, false);
            var endPoint = CreateSocks(new ListenerConfig
            {
                Host = "127.0.0.1",
                Port = 0,
                Type = "socks",
                Auth = new ListenerAuthConfig { UsersFile = path }
            });

            Assert.IsNotNull(endPoint.AuthenticateUserFunc);
            proxy.AddEndPoint(endPoint);
            proxy.Start();

            Assert.AreEqual(0x00, await AttemptGreetingAsync(proxy, "carol", "pa55word"));
            Assert.AreEqual(0x00, await AttemptGreetingAsync(proxy, "dave", "letmein"));
            Assert.AreEqual(0x01, await AttemptGreetingAsync(proxy, "carol", "nope"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void CreateSocksEndPoint_MissingUsersFile_FailsLoudlyAtStartup()
    {
        var missing = Path.Combine(Path.GetTempPath(), "twp-socks-missing-" + Guid.NewGuid().ToString("N") + ".txt");

        var ex = Assert.ThrowsExactly<TargetInvocationException>(() => CreateSocks(new ListenerConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            Type = "socks",
            Auth = new ListenerAuthConfig { UsersFile = missing }
        }));

        Assert.IsInstanceOfType<InvalidOperationException>(ex.InnerException);
        StringAssert.Contains(ex.InnerException!.Message, "usersFile");
    }

    [TestMethod]
    public void CreateSocksEndPoint_MalformedUserEntry_FailsInsteadOfSilentlyIgnoring()
    {
        var ex = Assert.ThrowsExactly<TargetInvocationException>(() => CreateSocks(new ListenerConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            Type = "socks",
            Auth = new ListenerAuthConfig { Users = ["no-separator"] }
        }));

        Assert.IsInstanceOfType<InvalidOperationException>(ex.InnerException);
        StringAssert.Contains(ex.InnerException!.Message, "username:password");
    }

    [TestMethod]
    public void CreateSocksEndPoint_GssapiOptInIsOfferedWithItsPackage()
    {
        var endPoint = CreateSocks(new ListenerConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            Type = "socks",
            Auth = new ListenerAuthConfig { Gssapi = true, GssapiPackage = "Kerberos" }
        });

        Assert.IsTrue(endPoint.EnableGssapiAuthentication);
        Assert.AreEqual("Kerberos", endPoint.GssapiPackage);
        Assert.IsNull(endPoint.AuthenticateUserFunc,
            "GSS-API alone must not install a username/password validator.");
    }

    [TestMethod]
    public void CreateSocksEndPoint_GssapiPackageAloneAlsoEnablesTheMethod()
    {
        var endPoint = CreateSocks(new ListenerConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            Type = "socks",
            Auth = new ListenerAuthConfig { GssapiPackage = "Negotiate" }
        });

        Assert.IsTrue(endPoint.EnableGssapiAuthentication,
            "naming a package is itself a request to offer the method.");
    }

    [TestMethod]
    public void CreateSocksEndPoint_ProtocolBlockCarriesEveryKnob()
    {
        var endPoint = CreateSocks(new ListenerConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            Type = "socks",
            Socks = new SocksListenerConfig
            {
                HandshakeTimeoutSeconds = 12,
                BindTimeoutSeconds = 45,
                BindRequiresExpectedAddress = true,
                VerifyConnectBeforeReply = true
            }
        });

        Assert.AreEqual(TimeSpan.FromSeconds(12), endPoint.HandshakeTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(45), endPoint.BindTimeout);
        Assert.IsTrue(endPoint.BindRequiresExpectedAddress);
        Assert.IsTrue(endPoint.VerifyConnectBeforeReply);
    }

    [TestMethod]
    public void CreateSocksEndPoint_WithoutBlocks_KeepsDocumentedDefaults()
    {
        var endPoint = CreateSocks(new ListenerConfig { Host = "127.0.0.1", Port = 0, Type = "socks" });

        Assert.IsNull(endPoint.AuthenticateUserFunc);
        Assert.IsFalse(endPoint.EnableGssapiAuthentication);
        Assert.AreEqual(TimeSpan.FromSeconds(30), endPoint.HandshakeTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(60), endPoint.BindTimeout);
        Assert.IsFalse(endPoint.BindRequiresExpectedAddress);
        Assert.IsFalse(endPoint.VerifyConnectBeforeReply);
    }

    [TestMethod]
    public void CreateSocksEndPoint_StillAppliesCertificateNameAndForwardTarget()
    {
        var endPoint = CreateSocks(new ListenerConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            Type = "socks",
            GenericCertificateName = "socks.local",
            ForwardHost = "10.0.0.5",
            ForwardPort = 8443
        });

        Assert.AreEqual("socks.local", endPoint.GenericCertificateName);
        Assert.AreEqual("10.0.0.5", endPoint.ForwardHost);
        Assert.AreEqual(8443, endPoint.ForwardPort);
    }

    private static SocksProxyEndPoint CreateSocks(ListenerConfig listener) =>
        (SocksProxyEndPoint)Invoke("CreateSocksEndPoint", IPAddress.Loopback, listener)!;

    /// <summary>
    ///     Performs the SOCKS5 greeting with username/password and returns the RFC 1929 status octet
    ///     (0 accepted, 1 rejected) for the credentials.
    /// </summary>
    private static async Task<byte> AttemptGreetingAsync(ProxyServer proxy, string user, string password)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x02 }, cts.Token);
        var method = new byte[2];
        await ReadExactAsync(stream, method, cts.Token);
        Assert.AreEqual(0x02, method[1], "a listener with users must select username/password.");

        var userBytes = Encoding.ASCII.GetBytes(user);
        var passwordBytes = Encoding.ASCII.GetBytes(password);
        var frame = new byte[3 + userBytes.Length + passwordBytes.Length];
        frame[0] = 0x01;
        frame[1] = (byte)userBytes.Length;
        userBytes.CopyTo(frame, 2);
        frame[2 + userBytes.Length] = (byte)passwordBytes.Length;
        passwordBytes.CopyTo(frame, 3 + userBytes.Length);
        await stream.WriteAsync(frame, cts.Token);

        var status = new byte[2];
        await ReadExactAsync(stream, status, cts.Token);
        Assert.AreEqual(0x01, status[0], "the RFC 1929 subnegotiation version must be 1.");
        return status[1];
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            if (read == 0) throw new IOException("the SOCKS listener closed early.");
            offset += read;
        }
    }

    private static object? Invoke(string name, params object?[] args)
    {
        var method = typeof(RunCommand).GetMethod(name, Priv)
                     ?? throw new InvalidOperationException($"RunCommand.{name} not found");
        return method.Invoke(null, args);
    }
}
