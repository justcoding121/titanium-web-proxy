#pragma warning disable TWP001
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     Downstream <c>Proxy-Authorization</c> on the self-served MASQUE listener. That listener reads the
///     request line and headers itself, so before this work it accepted Basic only: a configured Bearer,
///     Digest, or scheme authenticator was unreachable, and its 407 advertised Basic regardless.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MasqueListenerProxyAuthTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task NoCredentials_407_AdvertisesEveryConfiguredScheme()
    {
        using var proxy = Start(options =>
        {
            options.AllowHttp11Upgrade = true;
            options.RequireAuth = true;
            options.AuthenticateFunc = (_, _) => Task.FromResult(false);
        }, p =>
        {
            p.ProxyDigestAuthenticateFunc = (_, _, _) =>
                Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "s" });
            p.ProxyBearerAuthenticateFunc = (_, _) => Task.FromResult(true);
        });

        using var client = await ConnectAsync(proxy.Port);
        await client.Stream.WriteAsync(RequestBytes(bearer: null));

        var (status, headers) = await ReadHeadAsync(client.Stream);

        Assert.AreEqual(407, status);
        StringAssert.Contains(headers, "Proxy-Authenticate: Basic realm=");
        StringAssert.Contains(headers, "Proxy-Authenticate: Digest realm=");
        StringAssert.Contains(headers, "Proxy-Authenticate: Bearer realm=");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task BearerToken_IsAccepted_SoTheUpgradeProceeds()
    {
        using var proxy = Start(options =>
        {
            options.AllowHttp11Upgrade = true;
            options.RequireAuth = true;
        }, p => p.ProxyBearerAuthenticateFunc = (_, token) => Task.FromResult(token == "good-token"));

        using var client = await ConnectAsync(proxy.Port);
        await client.Stream.WriteAsync(RequestBytes(bearer: "good-token"));

        var (status, _) = await ReadHeadAsync(client.Stream);

        // The upgrade reached the connect-udp path (and failed later on an unroutable target), which proves
        // the Bearer scheme authorized the request instead of being ignored as an unsupported scheme.
        Assert.AreNotEqual(407, status);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task WrongBearerToken_Is407()
    {
        using var proxy = Start(options =>
        {
            options.AllowHttp11Upgrade = true;
            options.RequireAuth = true;
        }, p => p.ProxyBearerAuthenticateFunc = (_, token) => Task.FromResult(token == "good-token"));

        using var client = await ConnectAsync(proxy.Port);
        await client.Stream.WriteAsync(RequestBytes(bearer: "wrong"));

        var (status, headers) = await ReadHeadAsync(client.Stream);

        Assert.AreEqual(407, status);
        StringAssert.Contains(headers, "Proxy-Authenticate: Bearer realm=");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task DigestResponse_IsVerified_OnTheListener()
    {
        using var proxy = Start(options =>
        {
            options.AllowHttp11Upgrade = true;
            options.RequireAuth = true;
        }, p => p.ProxyDigestAuthenticateFunc = (_, _, _) =>
            Task.FromResult<ProxyDigestCredentials?>(new ProxyDigestCredentials { Password = "secret" }));

        var port = proxy.Port;

        // First leg establishes the nonce the listener minted.
        string challenge;
        using (var first = await ConnectAsync(port))
        {
            await first.Stream.WriteAsync(RequestBytes(bearer: null));
            var (status, headers) = await ReadHeadAsync(first.Stream);
            Assert.AreEqual(407, status);

            challenge = ExtractDigestChallenge(headers);
        }

        Assert.IsTrue(DigestAuthenticationHelper.TryParseChallenge(challenge, out var parsed));

        var authorization = DigestAuthenticationHelper.BuildAuthorization(parsed.Algorithm, "alice",
            parsed.Realm, "GET", "/", parsed.Nonce, parsed.Opaque, 1, "secret");

        using var second = await ConnectAsync(port);
        await second.Stream.WriteAsync(RequestBytes(bearer: null, digest: authorization));

        var (after, _) = await ReadHeadAsync(second.Stream);

        // A 407 here would mean the Digest leg was not verified; anything else means it was accepted.
        Assert.AreNotEqual(407, after);
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task NoSchemeConfigured_FallsBackToBasicChallenge()
    {
        using var proxy = Start(options =>
        {
            options.AllowHttp11Upgrade = true;
            options.RequireAuth = true;
            options.AuthenticateFunc = (_, _) => Task.FromResult(false);
        }, _ => { });

        using var client = await ConnectAsync(proxy.Port);
        await client.Stream.WriteAsync(RequestBytes(bearer: null));

        var (status, headers) = await ReadHeadAsync(client.Stream);

        // The listener's own Basic callback is the credential authority, so Basic must still be offered
        // even with no server-wide callback set.
        Assert.AreEqual(407, status);
        StringAssert.Contains(headers, "Proxy-Authenticate: Basic realm=");
    }

    private static string ExtractDigestChallenge(string headers)
    {
        const string marker = "Proxy-Authenticate: Digest ";

        foreach (var line in headers.Split("\r\n"))
        {
            if (!line.StartsWith(marker, StringComparison.OrdinalIgnoreCase)) continue;

            return line[marker.Length..];
        }

        Assert.Fail($"no Digest challenge in:\n{headers}");
        return string.Empty;
    }

    private static Session Start(Action<MasqueOptions> configure, Action<ProxyServer> configureProxy)
    {
        var proxy = new ProxyServer(false, false, false);
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        configureProxy(proxy);

        var endPoint = new MasqueProxyEndPoint(IPAddress.Loopback, 0)
        {
            GenericCertificate = TestCertificateAuthority.ServerCertificate,
        };
        configure(endPoint.Options);

        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new Session(proxy, endPoint);
    }

    private static async Task<Client> ConnectAsync(int port)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var ssl = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) => certificate is not null);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ApplicationProtocols = [SslApplicationProtocol.Http11],
            EnabledSslProtocols = SslProtocols.None,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        });

        return new Client(tcp, ssl);
    }

    private static byte[] RequestBytes(string? bearer, string? digest = null)
    {
        var authorization = bearer is not null
            ? $"Proxy-Authorization: Bearer {bearer}\r\n"
            : digest is not null
                ? $"Proxy-Authorization: Digest {digest}\r\n"
                : string.Empty;

        var text =
            "GET /.well-known/masque/udp/127.0.0.1/9/ HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Connection: Upgrade\r\n" +
            "Upgrade: connect-udp\r\n" +
            "Capsule-Protocol: ?1\r\n" +
            authorization +
            "\r\n";

        return Encoding.ASCII.GetBytes(text);
    }

    private static async Task<(int Status, string Headers)> ReadHeadAsync(Stream stream)
    {
        using var buffer = new System.IO.MemoryStream();
        var one = new byte[1];
        var deadline = Environment.TickCount64 + 10_000;

        while (Environment.TickCount64 < deadline)
        {
            var read = await stream.ReadAsync(one);
            if (read == 0) break;

            buffer.Write(one, 0, read);
            var text = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (split < 0) continue;

            var head = text[..split];
            var status = int.Parse(head.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
            return (status, head);
        }

        Assert.Fail("no response head received");
        return (0, string.Empty);
    }

    private sealed class Session : IDisposable
    {
        public Session(ProxyServer proxy, MasqueProxyEndPoint listener)
        {
            Proxy = proxy;
            Listener = listener;
        }

        public ProxyServer Proxy { get; }

        private MasqueProxyEndPoint Listener { get; }

        public int Port => Listener.Port;

        public void Dispose()
        {
            Proxy.Stop();
            Proxy.Dispose();
        }
    }

    private sealed class Client : IDisposable
    {
        public Client(TcpClient tcp, SslStream stream)
        {
            Tcp = tcp;
            Stream = stream;
        }

        public TcpClient Tcp { get; }

        public SslStream Stream { get; }

        public void Dispose()
        {
            Stream.Dispose();
            Tcp.Dispose();
        }
    }
}
