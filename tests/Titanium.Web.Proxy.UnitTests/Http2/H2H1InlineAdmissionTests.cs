using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.RpsLoadProbe;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
[DoNotParallelize]
public class H2H1InlineAdmissionTests
{
    private static TransparentProxyEndPoint EligibleEndpoint(X509Certificate2? cert = null) =>
        new(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
            GenericCertificate = cert,
        };

    private static X509Certificate2 CreateCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null,
            X509KeyStorageFlags.Exportable);
    }

    [TestMethod]
    public void FlagOff_Http2AlpnIsStillDeclined()
    {
        ProxyServer.SetInlineH2AdmissionForTests(null);
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = EligibleEndpoint();

        Assert.IsFalse(ProxyServer.InlineH2AdmissionEnabled, "the temporary H2 admission flag is off by default");
        Assert.IsFalse(ProxyServer.InlineAdmitsProtocol(SslApplicationProtocol.Http2),
            "HTTP/1 admission must keep declining h2 when the flag is off");
        Assert.IsFalse(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2),
            "flag off must decline h2 admission");
    }

    [TestMethod]
    public void Promoted_AdmitsEligibleLaneWithFlagOff()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 shard admission is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(null);
        try
        {
            using var server = new ProxyServer(false, false, false)
            {
                EnableHttp2 = true,
                UseManagedTlsStack = true,
            };
            var endpoint = EligibleEndpoint();
            Assert.IsFalse(ProxyServer.InlineH2AdmissionEnabled);
            Assert.IsFalse(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2),
                "flag off keeps an unpromoted lane on the session path");
            Assert.IsTrue(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2, promoted: true),
                "a promoted h2tls→h1c lane is admitted with the flag off");
            Assert.IsFalse(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http11, promoted: true),
                "promotion does not admit the h1.1 protocol lane");
        }
        finally
        {
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    public void FlagOn_AdmitsOnlyEligibleLinuxH2TlsToH1cLane()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 shard admission is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        try
        {
            using var server = new ProxyServer(false, false, false)
            {
                EnableHttp2 = true,
                UseManagedTlsStack = true,
            };
            var endpoint = EligibleEndpoint();
            Assert.IsTrue(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2),
                "an eligible Linux h2tls→h1c lane must be admitted when the flag is on");
            Assert.IsFalse(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http11),
                "h1.1 keeps the existing HTTP/1 admission path");
            Assert.IsFalse(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http3),
                "h3 is not admitted to the H2 shard");

            var reEncrypt = EligibleEndpoint();
            reEncrypt.ForwardCleartext = false;
            Assert.IsFalse(server.InlineAdmitsH2(reEncrypt, SslApplicationProtocol.Http2),
                "a re-encrypting origin is not an h1c lane");

            var noDecrypt = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
            {
                ForwardHost = "127.0.0.1",
                ForwardPort = 80,
                ForwardCleartext = true,
            };
            Assert.IsFalse(server.InlineAdmitsH2(noDecrypt, SslApplicationProtocol.Http2),
                "a cleartext client listener is not an h2tls lane");

            var noHost = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
            {
                ForwardHost = "",
                ForwardPort = 80,
                ForwardCleartext = true,
            };
            Assert.IsFalse(server.InlineAdmitsH2(noHost, SslApplicationProtocol.Http2),
                "a listener without an inline lane must decline");

            using var unmanaged = new ProxyServer(false, false, false)
            {
                EnableHttp2 = true,
                UseManagedTlsStack = false,
            };
            Assert.IsFalse(unmanaged.InlineAdmitsH2(EligibleEndpoint(), SslApplicationProtocol.Http2),
                "the managed TLS stack is required");
        }
        finally
        {
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    public void FlagOn_BlockingFeatureOrBlockedListenerStillDeclines()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 shard admission is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        try
        {
            using var server = new ProxyServer(false, false, false)
            {
                EnableHttp2 = true,
                UseManagedTlsStack = true,
            };
            var endpoint = EligibleEndpoint();
            Assert.IsTrue(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2));

            var blockedEndpoint = EligibleEndpoint();
            blockedEndpoint.BeforeSslAuthenticate += static (_, _) => Task.CompletedTask;
            Assert.IsFalse(server.InlineAdmitsH2(blockedEndpoint, SslApplicationProtocol.Http2),
                "a listener blocked by an authenticate callback must decline");

            server.BeforeRequest += static (_, _) => Task.CompletedTask;
            Assert.IsFalse(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2),
                "a blocking server feature must decline");
        }
        finally
        {
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    public void FlagOn_StartsAndStopsTheLinuxH2ShardRegistry()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 shard registry is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        using var cert = CreateCert();
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = EligibleEndpoint(cert);
        server.AddEndPoint(endpoint);
        try
        {
            server.Start();
            Assert.IsTrue(server.HasInlineH2ReactorFor(endpoint), "the H2 shard registry starts for an eligible listener");
            Assert.AreEqual(1, server.InlineH2ReactorCount);
            Thread.Sleep(150);
            var stop = Stopwatch.StartNew();
            server.Stop();
            stop.Stop();
            Assert.IsTrue(stop.ElapsedMilliseconds < 5_000,
                "An idle H2 shard must wake and stop promptly instead of waiting out a poll interval.");
            Assert.IsFalse(server.HasInlineH2ReactorFor(endpoint), "Stop unregisters the H2 shard registry");
            Assert.AreEqual(0, server.InlineH2ReactorCount);
        }
        finally
        {
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FlagOn_OfferTlsFalse_KeepsExistingDetachedFallback()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 handoff is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        using var cert = CreateCert();
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = EligibleEndpoint(cert);
        server.AddEndPoint(endpoint);
        server.Start();
        Socket? acceptedClient = null;
        var handedOff = false;
        try
        {
            var field = typeof(ProxyServer).GetField("inlineH2Reactors", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var reactors = (ConcurrentDictionary<ProxyEndPoint, H2H1InlineReactor>)field.GetValue(server)!;
            Assert.IsTrue(reactors.TryGetValue(endpoint, out var h2Reactor) && h2Reactor is not null,
                "an eligible listener must start its H2 shard registry");
            h2Reactor!.Stop();

            using var pairListener = new TcpListener(IPAddress.Loopback, 0);
            pairListener.Start();
            using var pairClient = new TcpClient();
            pairClient.Connect(IPAddress.Loopback, ((IPEndPoint)pairListener.LocalEndpoint).Port);
            var acceptedSocket = pairListener.AcceptSocket();
            acceptedClient = acceptedSocket;
            using var connection = new TcpClientConnection(server, acceptedSocket);
            var transport = connection.GetStream();
            using var managed = new TlsStream(transport, leaveInnerStreamOpen: false);
            using var clientTls = new TlsStream(pairClient.GetStream(), leaveInnerStreamOpen: false);
            var serverAuth = managed.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
            });
            var clientAuth = clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            });
            await Task.WhenAll(serverAuth, clientAuth);

            byte[] payload = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray();
            await clientTls.WriteAsync(payload);
            await clientTls.FlushAsync();

            connection.NegotiatedApplicationProtocol = SslApplicationProtocol.Http2;
            Assert.IsFalse(server.TryHandOffManagedTlsToInline(endpoint, connection, managed, out var fallback),
                "a stopped H2 shard declines OfferTls");
            Assert.IsNotNull(fallback, "a declined H2 OfferTls must return the detached fallback stream");

            var got = new byte[payload.Length];
            var filled = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (filled < got.Length)
            {
                var read = await fallback!.ReadAsync(got.AsMemory(filled), cts.Token);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            Assert.AreEqual(payload.Length, filled, "the fallback must decrypt the client bytes after a declined offer");
            CollectionAssert.AreEqual(payload, got);
            await fallback!.DisposeAsync();
        }
        finally
        {
            if (acceptedClient is not null && !handedOff)
            {
                acceptedClient.Dispose();
            }

            server.Stop();
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    public void StaticTranslationProperties_ApplyHttp11TranslationWithoutAuthenticateHandler()
    {
        using var server = new ProxyServer(false, false, false);
        var endpoint = EligibleEndpoint();
        endpoint.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        endpoint.AllowHttpProtocolTranslation = true;
        Assert.IsFalse(endpoint.HasBeforeSslAuthenticateHandlers, "no authenticate handler is attached");

        using var cts = new CancellationTokenSource();
        var sslArgs = new BeforeSslAuthenticateEventArgs(server, null!, cts, "localhost");
        endpoint.ApplyProtocolDefaults(sslArgs);
        Assert.AreEqual(UpstreamHttpProtocol.Http11, sslArgs.UpstreamHttpProtocol);
        Assert.IsTrue(sslArgs.AllowHttpProtocolTranslation);

        var httpArgs = new BeforeHttpAuthenticateEventArgs(server, null!, cts, "localhost", 80);
        endpoint.ApplyProtocolDefaults(httpArgs);
        Assert.AreEqual(UpstreamHttpProtocol.Http11, httpArgs.UpstreamHttpProtocol);
        Assert.IsTrue(httpArgs.AllowHttpProtocolTranslation);
    }

    [TestMethod]
    public void InlineListenerBlocked_StillDeclinesSubscribedBeforeSslAuthenticate()
    {
        using var server = new ProxyServer(false, false, false);
        var endpoint = EligibleEndpoint();
        endpoint.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
        endpoint.AllowHttpProtocolTranslation = true;
        Assert.IsFalse(server.InlineListenerBlocked(endpoint));

        endpoint.BeforeSslAuthenticate += static (_, _) => Task.CompletedTask;
        Assert.IsTrue(server.InlineListenerBlocked(endpoint),
            "a subscribed BeforeSslAuthenticate must still take the listener off the inline path");
    }

    [TestMethod]
    public void StaticTranslationProperties_UnsetKeepCurrentDefaults()
    {
        using var server = new ProxyServer(false, false, false);
        var endpoint = EligibleEndpoint();
        Assert.IsFalse(endpoint.HasBeforeSslAuthenticateHandlers);

        using var cts = new CancellationTokenSource();
        var sslArgs = new BeforeSslAuthenticateEventArgs(server, null!, cts, "localhost");
        endpoint.ApplyProtocolDefaults(sslArgs);
        Assert.AreEqual(UpstreamHttpProtocol.Auto, sslArgs.UpstreamHttpProtocol);
        Assert.IsFalse(sslArgs.AllowHttpProtocolTranslation);

        var httpArgs = new BeforeHttpAuthenticateEventArgs(server, null!, cts, "localhost", 80);
        endpoint.ApplyProtocolDefaults(httpArgs);
        Assert.AreEqual(UpstreamHttpProtocol.Auto, httpArgs.UpstreamHttpProtocol);
        Assert.IsFalse(httpArgs.AllowHttpProtocolTranslation);
    }

    [TestMethod]
    public void StartReverseHttp2Cleartext_ConfiguresStaticTranslationWithoutBeforeSslAuthenticate()
    {
        using var host = TwpProxyHost.StartReverseHttp2Cleartext(80);
        var endpoint = (TransparentProxyEndPoint)host.Server.ProxyEndPoints[0];
        Assert.IsFalse(endpoint.HasBeforeSslAuthenticateHandlers,
            "the probe host must not subscribe BeforeSslAuthenticate");
        Assert.AreEqual(UpstreamHttpProtocol.Http11, endpoint.UpstreamHttpProtocol);
        Assert.IsTrue(endpoint.AllowHttpProtocolTranslation);
    }

    [TestMethod]
    public void FlagOn_StaticTranslationListener_IsNotDeclinedForMissingAuthenticateHandler()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 shard admission is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        try
        {
            using var server = new ProxyServer(false, false, false)
            {
                EnableHttp2 = true,
                UseManagedTlsStack = true,
            };
            var endpoint = EligibleEndpoint();
            endpoint.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            endpoint.AllowHttpProtocolTranslation = true;

            Assert.IsFalse(endpoint.HasBeforeSslAuthenticateHandlers);
            Assert.IsFalse(server.InlineListenerBlocked(endpoint),
                "a static translation listener without an authenticate callback must not be blocked");
            Assert.IsTrue(server.InlineAdmitsH2(endpoint, SslApplicationProtocol.Http2),
                "an eligible h2 listener with static translation must still be admitted");
        }
        finally
        {
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FlagOn_SuccessfulInlineH2HandoffIncrementsAdmissionMarker()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 handoff is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        using var cert = CreateCert();
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = EligibleEndpoint(cert);
        server.AddEndPoint(endpoint);
        server.Start();
        Socket? acceptedClient = null;
        var handedOff = false;
        try
        {
            Assert.IsTrue(server.HasInlineH2ReactorFor(endpoint), "an eligible listener must start its H2 shard registry");
            Assert.AreEqual(0, server.InlineH2AdmittedConnectionCount);

            using var pairListener = new TcpListener(IPAddress.Loopback, 0);
            pairListener.Start();
            using var pairClient = new TcpClient();
            pairClient.Connect(IPAddress.Loopback, ((IPEndPoint)pairListener.LocalEndpoint).Port);
            var acceptedSocket = pairListener.AcceptSocket();
            acceptedClient = acceptedSocket;
            using var connection = new TcpClientConnection(server, acceptedSocket);
            var transport = connection.GetStream();
            using var managed = new TlsStream(transport, leaveInnerStreamOpen: false);
            using var clientTls = new TlsStream(pairClient.GetStream(), leaveInnerStreamOpen: false);
            var serverAuth = managed.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
            });
            var clientAuth = clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            });
            await Task.WhenAll(serverAuth, clientAuth);

            byte[] payload = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray();
            await clientTls.WriteAsync(payload);
            await clientTls.FlushAsync();

            connection.NegotiatedApplicationProtocol = SslApplicationProtocol.Http2;
            var capturedError = new StringWriter();
            var previousError = Console.Error;
            Stream? fallback;
            Console.SetError(capturedError);
            try
            {
                handedOff = server.TryHandOffManagedTlsToInline(endpoint, connection, managed, out fallback);
            }
            finally
            {
                Console.SetError(previousError);
            }

            Assert.IsTrue(handedOff, "an eligible h2 connection must hand off to the inline H2 shard");
            Assert.IsNull(fallback, "a successful handoff must not return a session fallback stream");
            Assert.AreEqual(1, server.InlineH2AdmittedConnectionCount,
                "the proof marker must count the successful inline H2 handoff");
            StringAssert.Contains(capturedError.ToString(), "inline-h2-admitted count=1",
                "the flag must emit the inline H2 admission marker on stderr with the new count");
        }
        finally
        {
            if (acceptedClient is not null && !handedOff)
            {
                acceptedClient.Dispose();
            }

            server.Stop();
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task FlagOff_PromotedGate_AdmitsH2HandoffAndStartsReactorLazily()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 handoff is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(null);
        using var cert = CreateCert();
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = EligibleEndpoint(cert);
        server.AddEndPoint(endpoint);
        server.Start();
        Socket? acceptedClient = null;
        var handedOff = false;
        try
        {
            Assert.IsFalse(ProxyServer.InlineH2AdmissionEnabled, "the admission flag stays off by default");
            Assert.IsFalse(server.HasInlineH2ReactorFor(endpoint),
                "flag-off boot must not start the H2 reactor before any promotion");
            Assert.AreEqual(0, server.InlineH2LazyStartAttempts);

            var gate = server.GetInlineH2PromotionGate(endpoint);
            Assert.IsTrue(gate.ObserveClientWindowStall(), "backpressure must promote the lane gate");
            Assert.IsTrue(server.InlineH2HandoffPromoted(endpoint));
            Assert.IsFalse(server.HasInlineH2ReactorFor(endpoint));

            using var pairListener = new TcpListener(IPAddress.Loopback, 0);
            pairListener.Start();
            using var pairClient = new TcpClient();
            pairClient.Connect(IPAddress.Loopback, ((IPEndPoint)pairListener.LocalEndpoint).Port);
            var acceptedSocket = pairListener.AcceptSocket();
            acceptedClient = acceptedSocket;
            using var connection = new TcpClientConnection(server, acceptedSocket);
            var transport = connection.GetStream();
            using var managed = new TlsStream(transport, leaveInnerStreamOpen: false);
            using var clientTls = new TlsStream(pairClient.GetStream(), leaveInnerStreamOpen: false);
            var serverAuth = managed.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = cert,
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
            });
            var clientAuth = clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            });
            await Task.WhenAll(serverAuth, clientAuth);

            byte[] payload = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray();
            await clientTls.WriteAsync(payload);
            await clientTls.FlushAsync();

            connection.NegotiatedApplicationProtocol = SslApplicationProtocol.Http2;
            Stream? fallback;
            handedOff = server.TryHandOffManagedTlsToInline(endpoint, connection, managed, out fallback);

            Assert.IsTrue(server.HasInlineH2ReactorFor(endpoint),
                "the promoted handshake must lazily start the inline H2 reactor with the flag off");
            Assert.IsTrue(handedOff, "a promoted h2 connection must hand off to the inline shard with the flag off");
            Assert.IsNull(fallback, "the promoted connection must be admitted, not dropped or returned to the session path");
            Assert.AreEqual(1, server.InlineH2AdmittedConnectionCount);
            Assert.IsTrue(server.InlineH2LazyStartAttempts >= 1);
        }
        finally
        {
            if (acceptedClient is not null && !handedOff)
            {
                acceptedClient.Dispose();
            }

            server.Stop();
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    public void FlagOn_H2OriginTlsListenerWithAuthenticateHandler_IsLinuxInlineHandoffListener()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 origin-TLS handoff is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        try
        {
            using var server = new ProxyServer(false, false, false)
            {
                EnableHttp2 = true,
                UseManagedTlsStack = true,
            };
            var endpoint = EligibleEndpoint();
            endpoint.ForwardCleartext = false;
            endpoint.ForwardPort = 443;
            endpoint.BeforeSslAuthenticate += static (_, _) => Task.CompletedTask;

            Assert.IsTrue(server.IsLinuxInlineHandoffListener(endpoint),
                "an admitted H2 origin-TLS listener must wait on the inline epoll engine");
        }
        finally
        {
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    public void FlagOff_H2OriginTlsListenerWithAuthenticateHandler_IsNotLinuxInlineHandoffListener()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline H2 origin-TLS handoff is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(null);
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = EligibleEndpoint();
        endpoint.ForwardCleartext = false;
        endpoint.ForwardPort = 443;
        endpoint.BeforeSslAuthenticate += static (_, _) => Task.CompletedTask;

        Assert.IsFalse(server.IsLinuxInlineHandoffListener(endpoint),
            "with the admission flag off, an authenticate callback keeps the reject");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task EligibleLinuxAcceptedClient_FirstBytesWaitUsesEpollNotRuntimeReceive()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline epoll first-bytes wait is Linux-only.");
            return;
        }

        ProxyServer.SetInlineH2AdmissionForTests(true);
        using var cert = CreateCert();
        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = EligibleEndpoint(cert);
        server.AddEndPoint(endpoint);
        try
        {
            Assert.IsTrue(server.IsLinuxInlineHandoffListener(endpoint),
                "the loopback listener must be eligible for inline handoff");

            // Identify the runtime socket engine's epoll set by parking one ReceiveAsync on a control socket.
            using var controlListener = new TcpListener(IPAddress.Loopback, 0);
            controlListener.Start();
            using var controlClient = new TcpClient();
            controlClient.Connect(IPAddress.Loopback, ((IPEndPoint)controlListener.LocalEndpoint).Port);
            using var controlAccepted = controlListener.AcceptSocket();
            Task<int> controlReceive = controlAccepted.ReceiveAsync(new byte[1], SocketFlags.None);
            HashSet<int> runtimeEpolls = await WaitForEpollSetsContainingAsync(
                (int)controlAccepted.Handle, TimeSpan.FromSeconds(5));
            Assert.IsTrue(runtimeEpolls.Count > 0,
                "the control ReceiveAsync must register its socket in the runtime epoll set");
            controlAccepted.Dispose();
            try
            {
                await controlReceive;
            }
            catch (Exception)
            {
                // The control receive was only used to locate the runtime epoll set.
            }

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using Socket accepted = listener.AcceptSocket();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var arm = typeof(ProxyServer).GetMethod("TryArmAcceptedClient",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            object?[] armArgs = { accepted, endpoint, timeout.Token, null };
            Assert.IsTrue((bool)arm.Invoke(server, armArgs)!,
                "arming the accepted client must succeed");
            var wait = (Task<int>)armArgs[3]!;

            // A zero-byte runtime ReceiveAsync registers the accepted fd in the runtime epoll set.
            DateTime quietUntil = DateTime.UtcNow.AddMilliseconds(500);
            do
            {
                HashSet<int> memberships = EpollSetsContaining((int)accepted.Handle);
                Assert.IsFalse(memberships.Overlaps(runtimeEpolls),
                    "an inline-eligible accepted client must not be armed with a runtime socket receive");
                await Task.Delay(10);
            }
            while (DateTime.UtcNow < quietUntil);

            byte[] payload = { 1, 2, 3 };
            await client.GetStream().WriteAsync(payload);
            Task finished = await Task.WhenAny(wait, Task.Delay(5000));
            Assert.AreSame(wait, finished, "the epoll first-bytes wait must complete when client data arrives");
            Assert.AreEqual(0, await wait);
            Assert.AreEqual(payload.Length, accepted.Available,
                "the wait must not consume the client bytes");
        }
        finally
        {
            ProxyServer.SetInlineH2AdmissionForTests(null);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task EligibleLinuxAcceptedClient_FailedEpollRegistrationDoesNotUseRuntimeReceive()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The inline epoll first-bytes wait is Linux-only.");
            return;
        }

        using var server = new ProxyServer(false, false, false)
        {
            EnableHttp2 = true,
            UseManagedTlsStack = true,
        };
        var endpoint = EligibleEndpoint();
        server.AddEndPoint(endpoint);
        var noHost = new TransparentProxyEndPoint(IPAddress.Loopback, 0, true)
        {
            ForwardHost = "",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsFalse(server.IsLinuxInlineHandoffListener(noHost),
            "a listener without an inline lane must keep the runtime wait");

        var accepted = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        accepted.Dispose();
        var arm = typeof(ProxyServer).GetMethod("TryArmAcceptedClient",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        object?[] armArgs = { accepted, endpoint, CancellationToken.None, null };
        Assert.IsTrue((bool)arm.Invoke(server, armArgs)!,
            "a failed epoll registration must not reject the accepted client");
        var wait = (Task<int>)armArgs[3]!;
        Assert.AreEqual(0, await wait.WaitAsync(TimeSpan.FromSeconds(5)),
            "a failed epoll registration must finish the wait without a runtime receive");
    }

    private static async Task<HashSet<int>> WaitForEpollSetsContainingAsync(int descriptor, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            HashSet<int> sets = EpollSetsContaining(descriptor);
            if (sets.Count > 0 || DateTime.UtcNow >= deadline)
            {
                return sets;
            }

            await Task.Delay(10);
        }
    }

    private static HashSet<int> EpollSetsContaining(int descriptor)
    {
        var sets = new HashSet<int>();
        foreach (string entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            if (!int.TryParse(Path.GetFileName(entry), NumberStyles.None, CultureInfo.InvariantCulture,
                    out int epollFd))
            {
                continue;
            }

            string fdInfo = "/proc/self/fdinfo/" + epollFd.ToString(CultureInfo.InvariantCulture);
            string[] lines;
            try
            {
                lines = File.ReadAllLines(fdInfo);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string line in lines)
            {
                if (!line.StartsWith("tfd:", StringComparison.Ordinal))
                {
                    continue;
                }

                string value = line[4..].TrimStart();
                int separator = value.IndexOf(' ');
                string token = separator < 0 ? value : value[..separator];
                if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int tfd)
                    && tfd == descriptor)
                {
                    sets.Add(epollFd);
                    break;
                }
            }
        }

        return sets;
    }
}
