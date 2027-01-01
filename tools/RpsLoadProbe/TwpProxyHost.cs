using System.Net;
using System.Net.Quic;
using System.Security.Authentication;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Options;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.RpsLoadProbe;

internal sealed class TwpProxyHost : IDisposable
{
    private readonly ProxyServer proxyServer;

    public int Port { get; }
    public string ListenUrl { get; }
    public bool IsExplicitProxy { get; }
    public ProxyServer Server => proxyServer;

    private TwpProxyHost(ProxyServer proxyServer, int port, string listenUrl, bool isExplicitProxy)
    {
        this.proxyServer = proxyServer;
        Port = port;
        ListenUrl = listenUrl;
        IsExplicitProxy = isExplicitProxy;
    }

    public static TwpProxyHost StartReverseHttp1(int originHttpPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            // Must be explicit: cleartext H1 uses !ForwardCleartext as originIsHttps.
            ForwardCleartext = true,
            MaxCachedConnections = 256
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Cleartext reverse whose origin dial goes through a loopback explicit HTTP hop.
    /// <paramref name="upstreamPort"/> is that hop. Loopback is not bypassed, so the sample
    /// pays for both hops.
    /// </summary>
    public static TwpProxyHost StartReverseHttp1ViaUpstream(int originHttpPort, int upstreamPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: false);
        proxy.UpStreamHttpProxy = new ExternalProxy("127.0.0.1", upstreamPort)
        {
            BypassLocalhost = false,
            ProxyType = ExternalProxyType.Http
        };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            MaxCachedConnections = 256
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// TLS-terminating reverse HTTP/1 — client TLS to cleartext HTTP origin (industry-standard topology).
    /// Cleartext <see cref="StartReverseHttp1"/> is kept as a separate raw-TCP baseline.
    /// </summary>
    public static TwpProxyHost StartReverseHttp1Tls(int originHttpPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Cleartext reverse: client HTTP/1 plain → HTTPS HTTP/1 origin (outbound TLS only; no client decrypt).
    /// Completes the H1 plain/TLS × reverse square with <see cref="StartReverseHttp1"/> /
    /// <see cref="StartReverseHttp1Tls"/>; twin of <see cref="StartReverseH2c"/> for H1.
    /// </summary>
    public static TwpProxyHost StartReverseHttp1ToHttps(int originHttpsPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            ForwardCleartext = false,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// TLS-terminating reverse HTTP/2 matching native reverse peer: client h2 TLS → H2→H1 bridge → cleartext HTTP/1 origin.
    /// </summary>
    /// <summary>
    /// TLS-terminating reverse HTTP/2 → H2→H1 bridge → cleartext HTTP/1 origin.
    /// </summary>
    /// <param name="maxConcurrentStreamsPerConnection">
    /// When set (lossy HOL uses 8), advertised via ResourceLimits so HttpClient spreads connections.
    /// </param>
    public static TwpProxyHost StartReverseHttp2Cleartext(int originHttpPort,
        int? maxConcurrentStreamsPerConnection = null)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false,
            maxConcurrentStreamsPerConnection: maxConcurrentStreamsPerConnection);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// TLS-terminating reverse HTTP/2 → prior-knowledge h2c: client h2 TLS → cleartext HTTP/2 origin.
    /// </summary>
    public static TwpProxyHost StartReverseHttp2ToH2c(int originHttpPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            return Task.CompletedTask;
        };
        endPoint.GenericCertificate = LoopbackCertificateAuthority.ServerCertificate;
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>Cleartext reverse: client prior-knowledge h2c → cleartext HTTP/2 origin.</summary>
    public static TwpProxyHost StartReverseH2cToH2c(int originHttpPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeHttpAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>Cleartext reverse: client prior-knowledge h2c → H2→H1 bridge → cleartext HTTP/1 origin.</summary>
    public static TwpProxyHost StartReverseH2cToH1(int originHttpPort,
        int? maxConcurrentStreamsPerConnection = null)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false,
            maxConcurrentStreamsPerConnection: maxConcurrentStreamsPerConnection);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeHttpAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>Cleartext reverse: client prior-knowledge h2c → HTTPS origin with ALPN h2.</summary>
    public static TwpProxyHost StartReverseH2c(int originHttpsPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            ForwardCleartext = false,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeHttpAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>Cleartext reverse: client prior-knowledge h2c → H2→H3 bridge → QUIC/h3 origin.</summary>
    public static TwpProxyHost StartReverseH2cToH3(int originQuicPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: true);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "localhost",
            ForwardPort = originQuicPort,
            ForwardCleartext = false,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeHttpAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    public static TwpProxyHost StartReverseHttp2(int originHttpsPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        // Native h2↔h2 MITM to an HTTPS origin. TLS-terminate→cleartext (ForwardCleartext + H1 bridge)
        // matches native reverse peer topology but the per-stream H2→H1 bridge still errors under saturation;
        // keep the zero-error native path for publishable numbers until that bridge is hardened.
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            GenericCertificateName = "localhost"
        };
        endPoint.GenericCertificate = LoopbackCertificateAuthority.ServerCertificate;
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    public static TwpProxyHost StartReverseHttp3(int originHttpsPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: true);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            EnableHttp3 = true,
            ForwardHost = "localhost",
            ForwardPort = originHttpsPort,
            GenericCertificateName = "localhost",
            MaxInboundBidirectionalStreams = 256,
            MaxCachedConnections = 256
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://localhost:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Dual-listen reverse: client QUIC/h3 (or TCP H1/H2) TLS terminate → cleartext HTTP/1 origin.
    /// </summary>
    public static TwpProxyHost StartReverseHttp3Cleartext(int originHttpPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: true);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            EnableHttp3 = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxInboundBidirectionalStreams = 256,
            MaxCachedConnections = 256
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            return Task.CompletedTask;
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://localhost:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Client H2 TLS → H2→H1 bridge → origin HTTPS HTTP/1 (MITM: decrypt client, TLS to origin).
    /// </summary>
    /// <summary>
    /// Client H1 TLS → re-encrypt → origin HTTPS HTTP/1 (transparent dual-crypto). Fair twin of
    /// <see cref="StartReverseHttp1Tls"/> for MITM÷pass-through ratios; unlike
    /// <see cref="StartHttpsMitm"/> this avoids explicit CONNECT overhead.
    /// </summary>
    public static TwpProxyHost StartReverseHttp1Mitm(int originHttpsPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            ForwardCleartext = false,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    public static TwpProxyHost StartMitmHttp2ToHttp1(int originHttpsPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Dual-listen reverse: client H3 (HttpClient) → decrypt → origin HTTPS HTTP/1 (MITM dual-crypto).
    /// Fair twin of <see cref="StartReverseHttp3Cleartext"/>; same generator as reverse H3 arms.
    /// </summary>
    public static TwpProxyHost StartMitmHttp3ToHttp1(int originHttpsPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: true);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            EnableHttp3 = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            ForwardCleartext = false,
            GenericCertificateName = "localhost",
            MaxInboundBidirectionalStreams = 256,
            MaxCachedConnections = 256
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://localhost:{endPoint.Port}/", isExplicitProxy: false);
    }

    public static TwpProxyHost StartHttpsMitm(int? maxCachedConnections = null)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false, maxCachedConnections);
        ConfigureSharedTestCa(proxy);

        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            GenericCertificate = LoopbackCertificateAuthority.ServerCertificate
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: true);
    }

    /// <summary>
    /// Explicit intercepting proxy: client speaks cleartext HTTP to the proxy, origin is cleartext HTTP/1.
    /// Plain-client MITM twin of <see cref="StartReverseHttp1"/> (inspectable both legs; no forged cert).
    /// </summary>
    public static TwpProxyHost StartHttpMitm(int? maxCachedConnections = null)
    {
        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: false, maxCachedConnections);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: true);
    }

    /// <summary>
    /// Client H1 TLS → H1→H2 bridge → origin HTTPS with ALPN h2.
    /// </summary>
    public static TwpProxyHost StartReverseHttp11ToHttp2(int originHttpsPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Client H2 TLS → H2→H3 cold bridge → origin QUIC/h3.
    /// </summary>
    public static TwpProxyHost StartReverseHttp2ToHttp3(int originQuicPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: true);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "localhost",
            ForwardPort = originQuicPort,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        endPoint.GenericCertificate = LoopbackCertificateAuthority.ServerCertificate;
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Dual-listen reverse: client H3 → H3→H2 bridge → origin HTTPS with ALPN h2.
    /// </summary>
    public static TwpProxyHost StartReverseHttp3ToHttp2(int originHttpsPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: true);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            EnableHttp3 = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            GenericCertificateName = "localhost",
            MaxInboundBidirectionalStreams = 256,
            MaxCachedConnections = 256
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            return Task.CompletedTask;
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://localhost:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Dual-listen reverse: client H3 → H3→H2 bridge → prior-knowledge h2c origin.
    /// </summary>
    public static TwpProxyHost StartReverseHttp3ToH2c(int originHttpPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: true);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            EnableHttp3 = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxInboundBidirectionalStreams = 256,
            MaxCachedConnections = 256
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            return Task.CompletedTask;
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://localhost:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Client H1 TLS → H1→H2 bridge → prior-knowledge h2c origin.
    /// </summary>
    public static TwpProxyHost StartReverseHttp1ToH2c(int originHttpPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Client H1 plain → H1→H2 bridge → prior-knowledge h2c origin.
    /// </summary>
    public static TwpProxyHost StartReverseHttp1PlainToH2c(int originHttpPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeHttpAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Client H1 plain → H1→H2 bridge → origin HTTPS with ALPN h2.
    /// </summary>
    public static TwpProxyHost StartReverseHttp1PlainToHttp2(int originHttpsPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            ForwardCleartext = false,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeHttpAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http2;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Client H1 plain → H1→H3 bridge → origin QUIC/h3.
    /// </summary>
    public static TwpProxyHost StartReverseHttp1PlainToHttp3(int originQuicPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: true);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "localhost",
            ForwardPort = originQuicPort,
            ForwardCleartext = false,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeHttpAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Cleartext reverse: client prior-knowledge h2c → H2→H1 bridge → origin HTTPS HTTP/1.
    /// </summary>
    public static TwpProxyHost StartReverseH2cToHttps(int originHttpsPort)
    {
        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originHttpsPort,
            ForwardCleartext = false,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeHttpAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Client H1 TLS → H1→H3 bridge → origin QUIC/h3.
    /// </summary>
    public static TwpProxyHost StartReverseHttp1ToHttp3(int originQuicPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        // Clients are H1 TLS; keep EnableHttp2=false so WarmTls fixed-cert terminate engages
        // (fixed path never routes negotiated h2 into H2 bridges).
        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: true);
        ConfigureSharedTestCa(proxy);

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            ForwardHost = "localhost",
            ForwardPort = originQuicPort,
            GenericCertificateName = "localhost",
            MaxCachedConnections = 256
        };
        endPoint.BeforeSslAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
            args.AllowHttpProtocolTranslation = true;
            return Task.CompletedTask;
        };
        proxy.AddEndPoint(endPoint);
        // Warm before Start so fixed-cert H1 path sees CachedServerAuthOptions on first accept.
        WarmTlsTerminateCertificate(proxy, endPoint, "localhost");
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Explicit cleartext proxy with a raw <c>CONNECT</c> relay and no interception: the tunnel arms
    /// send non-HTTP bytes through it, so the arm measures the relay and not an HTTP parse.
    /// </summary>
    public static TwpProxyHost StartConnectTunnel(int? maxCachedConnections = null)
    {
        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: false, maxCachedConnections);
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: true);
    }

    /// <summary>SOCKS5 listener that relays <c>CONNECT</c> to the address the client names.</summary>
    public static TwpProxyHost StartSocks5Tunnel()
    {
        var proxy = CreateBaseProxy(enableHttp2: false, enableHttp3: false);
        var endPoint = new SocksProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        // The listen URL is only for readiness probing and CSV context: a SOCKS listener has no HTTP
        // surface, so the tunnel generator dials host:port directly.
        return new TwpProxyHost(proxy, endPoint.Port, $"http://127.0.0.1:{endPoint.Port}/", isExplicitProxy: true);
    }

    /// <summary>
    /// MASQUE <c>CONNECT-UDP</c> listener with auth and private-target blocking off, and the UDP echo
    /// port allowed, so the client's <c>/.well-known/masque/udp/127.0.0.1/{port}/</c> tunnel opens.
    /// </summary>
    public static TwpProxyHost StartMasqueConnectUdp(int udpEchoPort)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QuicListener is not supported on this platform.");

        var proxy = CreateBaseProxy(enableHttp2: true, enableHttp3: false);
        ConfigureSharedTestCa(proxy);

        var endPoint = new MasqueProxyEndPoint(IPAddress.Loopback, 0)
        {
            GenericCertificate = LoopbackCertificateAuthority.ServerCertificate
        };
        endPoint.Options.RequireAuth = false;
        endPoint.Options.BlockPrivateTargets = false;
        endPoint.Options.AllowedPorts = [udpEchoPort];
        endPoint.Options.MaxDatagramsPerSecond = 1_000_000;
        endPoint.Options.MaxBytesPerSecond = 1_000_000_000;
        endPoint.Options.MaxTunnels = 4096;
        endPoint.Options.MaxTunnelsPerClient = 4096;
        proxy.AddEndPoint(endPoint);
        proxy.Start();
        return new TwpProxyHost(proxy, endPoint.Port, $"https://127.0.0.1:{endPoint.Port}/", isExplicitProxy: false);
    }

    /// <summary>
    /// Lossy H2 HOL: advertise MaxConcurrentStreams=8 so HttpClient opens multiple TCP connections.
    /// Tiny-GET keeps the default (256) — hardcoding 8 on NullOriginStream taxed Win tiny-GET bridges.
    /// </summary>
    internal static int? LossyH2MaxConcurrentStreams(WorkloadOptions? workload) =>
        workload is { IsLossy: true } ? 8 : null;

    private static ProxyServer CreateBaseProxy(bool enableHttp2, bool enableHttp3,
        int? maxCachedConnections = null, int? maxConcurrentStreamsPerConnection = null)
    {
        var proxy = new ProxyServer(false, false, false);
        // RPS TLS rows are TLS 1.3 on every OS unless --tls12 / TWP_RPS_TLS12=1. The product default still allows 1.2.
        proxy.SupportedSslProtocols = TitaniumCliHost.ProbeSslProtocol;
        // Benchmark arms model reverse-style MITM (handler header add only), not explicit-proxy Via.
        proxy.ViaHeaderPseudonym = string.Empty;
        // Saturation runs must not format or enqueue diagnostics on session threads.
        proxy.Logging.Enabled = false;
        // Diagnosis only (never for publishable runs): TWP_H3_ERROR_LOG=<file> writes the proxy's own
        // Warning-and-above log, so a stream reset the client reports as H3_INTERNAL_ERROR has a cause.
        if (Environment.GetEnvironmentVariable("TWP_H3_ERROR_LOG") is { Length: > 0 } errorLog)
        {
            proxy.Logging.Enabled = true;
            proxy.Logging.MinimumLevel = Microsoft.Extensions.Logging.LogLevel.Warning;
            proxy.Logging.EnableConsole = false;
            proxy.Logging.EnableFile = true;
            proxy.Logging.FilePath = errorLog.Length > 1 ? errorLog : "h3-error.log";
        }
        proxy.CertificateManager.SaveFakeCertificates = false;
        // Opt-in for compare-tls-cost handshake arms (child process via env).
        proxy.EnableRequestTimingCapture =
            string.Equals(Environment.GetEnvironmentVariable("TWP_RPS_CAPTURE_TLS"), "1",
                StringComparison.Ordinal);

        // Diagnostic-only stage decomposition (TWP_RPS_STAGE_TIMING=1): prints per-stage latency
        // percentiles to stderr every 20s. Subscribing AfterResponse disables no-interception fast
        // paths, so never enable this for publishable benchmark numbers.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TWP_RPS_STAGE_TIMING")))
        {
            proxy.EnableRequestTimingCapture = true;
            StageTimingCollector.Attach(proxy);
        }

        // True-MITM product arms: child sets TWP_RPS_HTTP_INTERCEPTION=1 so session handlers run.
        // TWP_RPS_HTTP_INTERCEPTION_MUTATE=1 forces non-lite (header mutation refuses unchanged relay).
        // Bare reverse leaves both unset.
        if (string.Equals(Environment.GetEnvironmentVariable("TWP_RPS_HTTP_INTERCEPTION_MUTATE"), "1",
                StringComparison.Ordinal))
        {
            EnableMutatingInterception(proxy);
            Console.Error.WriteLine("rps: EnableMutatingInterception (TWP_RPS_HTTP_INTERCEPTION_MUTATE=1)");
        }
        else if (string.Equals(Environment.GetEnvironmentVariable("TWP_RPS_HTTP_INTERCEPTION"), "1",
                     StringComparison.Ordinal))
        {
            EnableNoopInterception(proxy);
            Console.Error.WriteLine("rps: EnableNoopInterception (TWP_RPS_HTTP_INTERCEPTION=1)");
        }

        proxy.EnableConnectionPool = true;
        proxy.EnableHttp2 = enableHttp2;
        proxy.EnableHttp3 = enableHttp3;
        // Opt-in RFC 8441 for compare-ws-h2 (child sets TWP_RPS_ENABLE_RFC8441=1).
        if (enableHttp2 && string.Equals(Environment.GetEnvironmentVariable("TWP_RPS_ENABLE_RFC8441"), "1",
                StringComparison.Ordinal))
            proxy.EnableRfc8441 = true;
        proxy.EnableHttpsSvcbDnsDiscovery = false;
        // Saturation probe: raise floor so 4-vCPU Linux hosts are not stuck at OS defaults.
        proxy.ThreadPoolWorkerThread = Math.Max(Environment.ProcessorCount * 8, 64);
        if (int.TryParse(Environment.GetEnvironmentVariable("TWP_RPS_THREADPOOL_MIN"), out var tpMin)
            && tpMin >= 1)
            proxy.ThreadPoolWorkerThread = tpMin;

        // Product profiles often use 30s header/request deadlines (linked CTS per request when >0).
        // Probe default stays 0; set TWP_RPS_CLIENT_HEADER_TIMEOUT / TWP_RPS_REQUEST_TIMEOUT to
        // re-measure product-default timeout tax without a code rebuild of Core.
        if (int.TryParse(Environment.GetEnvironmentVariable("TWP_RPS_CLIENT_HEADER_TIMEOUT"), out var cht)
            && cht >= 0)
            proxy.ClientHeaderTimeoutSeconds = cht;
        if (int.TryParse(Environment.GetEnvironmentVariable("TWP_RPS_REQUEST_TIMEOUT"), out var rt)
            && rt >= 0)
            proxy.RequestTimeoutSeconds = rt;

        // Per-role Nagle A/B for sub-plan 11 Part C. Unset keeps the product default (NoDelay on both roles);
        // "0" turns TCP_NODELAY off for that role so the kernel may coalesce back-to-back small writes.
        if (Environment.GetEnvironmentVariable("TWP_RPS_CLIENT_NODELAY") is { Length: > 0 } clientNoDelay)
            proxy.ClientNoDelay = clientNoDelay != "0";
        if (Environment.GetEnvironmentVariable("TWP_RPS_ORIGIN_NODELAY") is { Length: > 0 } originNoDelay)
            proxy.OriginNoDelay = originNoDelay != "0";

        proxy.MaxCachedConnections = maxCachedConnections ?? 256;
        // Set by the expect-100-continue arm only (see Strict100ContinueEnvironmentVariable): that
        // arm measures the strict interim handshake, and the product default drains the body first.
        proxy.Enable100ContinueBehaviour = string.Equals(
            Environment.GetEnvironmentVariable(TitaniumCliHost.Strict100ContinueEnvironmentVariable), "1",
            StringComparison.Ordinal);
        // Lossy H2 HOL: cap client streams so EnableMultipleHttp2Connections spreads across TCP
        // connections (NullOriginStream omits SETTINGS_MAX_CONCURRENT_STREAMS; Http2Helper appends this).
        if (maxConcurrentStreamsPerConnection is { } maxStreams)
            proxy.ResourceLimits = proxy.ResourceLimits.WithMaxConcurrentStreamsPerConnection(maxStreams);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ProxyResourceLimits.MaxOriginQuicConnectionsEnvVar)))
        {
            Console.Error.WriteLine(
                "rps: MaxOriginQuicConnectionsPerAuthority=" +
                proxy.ResourceLimits.EffectiveMaxOriginQuicConnectionsPerAuthority());
        }
        // New-connection TLS arms pay setsockopt keepalive on every accept; Kestrel does not.
        // Keep-alive reverse RPS is unaffected (connections already long-lived).
        proxy.EnableTcpKeepAlive = false;
        // New-connection TLS: skip ConcurrentDictionary session-CTS tracking (Stop still disposes).
        proxy.TrackSessionCancellations = false;

        // TWP_RPS_MANAGED_STACK selects the stacks before Start. "1" forces the managed stacks,
        // "0" forces the platform stacks (SslStream and MsQuic), and unset leaves the product default.
        var managedStack = Environment.GetEnvironmentVariable(TitaniumCliHost.ManagedStackEnvironmentVariable);
        if (managedStack == "0")
        {
            proxy.UseManagedTlsStack = false;
            proxy.UseManagedQuicStack = false;
            Console.Error.WriteLine("rps: UseManagedTlsStack=0 UseManagedQuicStack=0 (SslStream/MsQuic)");
        }
        else if (managedStack == "1")
        {
            proxy.UseManagedTlsStack = true;
            proxy.UseManagedQuicStack = true;
            Console.Error.WriteLine("rps: UseManagedTlsStack=1 UseManagedQuicStack=1");
        }
        else
        {
            Console.Error.WriteLine(
                "rps: UseManagedTlsStack=" + (proxy.UseManagedTlsStack ? "1" : "0") +
                " UseManagedQuicStack=" + (proxy.UseManagedQuicStack ? "1" : "0") +
                " (product default)");
        }

        // FIPS sanity mode. Off leaves the stack choice and policies untouched (shipping default).
        var fipsMode = FipsModeOption.FromEnvironment();
        if (FipsModeOption.ForcesManagedStack(fipsMode))
        {
            proxy.UseManagedTlsStack = true;
            proxy.UseManagedQuicStack = true;
            proxy.AllowManagedStackUnderFips = true;
            Console.Error.WriteLine("rps: FipsMode=fips (managed stacks, AllowManagedStackUnderFips=1)");
        }
        else if (FipsModeOption.ForcesPlatformStack(fipsMode))
        {
            proxy.UseManagedTlsStack = false;
            proxy.UseManagedQuicStack = false;
            Console.Error.WriteLine("rps: FipsMode=strict-fips (platform stacks, SslStream/MsQuic)");
        }

        ApplyLinuxTransport(proxy);

        return proxy;
    }

    private static void ApplyLinuxTransport(ProxyServer proxy)
    {
        if (TitaniumCliHost.ResolveLinuxTransport() is not { } mode)
            return;

        proxy.LinuxTransport = mode;
        Console.Error.WriteLine("rps: LinuxTransport=" + mode);
    }

    /// <summary>
    /// No-op BeforeRequest/BeforeResponse so <see cref="ProxyServer.NeedsHttpInterception"/> is true
    /// (real MITM session path). Hits are counted for smoke verification.
    /// After unchanged-lite finish, this path can still reuse reverse lite/relay.
    /// </summary>
    internal static long NoopInterceptionHits;

    /// <summary>
    /// Mutating handlers that refuse unchanged-lite / compressed-relay (full session re-encode).
    /// </summary>
    internal static long MutatingInterceptionHits;

    private const string RpsProbeHeaderName = "x-twp-rps-probe";

    internal static void EnableNoopInterception(ProxyServer proxy)
    {
        proxy.EnableHttpInterception = true;
        proxy.BeforeRequest += (_, _) =>
        {
            Interlocked.Increment(ref NoopInterceptionHits);
            return Task.CompletedTask;
        };
        proxy.BeforeResponse += (_, _) => Task.CompletedTask;
    }

    internal static void EnableMutatingInterception(ProxyServer proxy)
    {
        proxy.EnableHttpInterception = true;
        proxy.BeforeRequest += (_, args) =>
        {
            Interlocked.Increment(ref MutatingInterceptionHits);
            args.HttpClient.Request.Headers.AddHeader(RpsProbeHeaderName, "1");
            return Task.CompletedTask;
        };
        proxy.BeforeResponse += (_, args) =>
        {
            // Force response-side re-encode too (H2 compressed response relay checks MutationCount).
            args.HttpClient.Response.Headers.AddHeader(RpsProbeHeaderName, "1");
            return Task.CompletedTask;
        };
    }

    private static void ConfigureSharedTestCa(ProxyServer proxy)
    {
        proxy.CertificateManager.RootCertificateName = LoopbackCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = LoopbackCertificateAuthority.RootCertificate;
        proxy.CertificateManager.LeafCertificateKeyAlgorithm = CertificateKeyAlgorithm.EcdsaP256;
        proxy.ServerCertificateValidationCallback += (_, args) =>
        {
            args.IsValid = LoopbackCertificateAuthority.Validate(args.Certificate);
            return Task.CompletedTask;
        };
    }

    /// <summary>
    /// Pin a leaf + warm <see cref="System.Net.Security.SslStreamCertificateContext"/> so the first
    /// handshake does not pay cert creation / chain build on the critical path.
    /// <para>
    /// The leaf is the shared loopback RSA-2048 certificate, the same material YARP's <c>UseHttps</c> and
    /// the native peers serve, so the new-connection rows compare one key type instead of turning into an
    /// ECDSA-vs-RSA handshake bake-off. This holds on both stacks: the managed one, and the platform
    /// <c>SslStream</c> backend that <c>TWP_RPS_MANAGED_STACK=0</c> selects. The CLI twin pins the same
    /// algorithm on its listener (see <c>TitaniumCliHost.AppendPeerLeafKeyAlgorithm</c>), because
    /// <c>ApplyFastColdStartLeafSettings</c> would otherwise mint ECDSA leaves for that row only.
    /// </para>
    /// </summary>
    private static void WarmTlsTerminateCertificate(ProxyServer proxy, TransparentProxyEndPoint endPoint,
        string certName)
    {
        var leaf = LoopbackCertificateAuthority.ServerCertificate;
        endPoint.GenericCertificate = leaf;
        var context = proxy.CertificateManager.CreateSslCertificateContext(leaf);
        endPoint.CachedServerAuthOptions = new System.Net.Security.SslServerAuthenticationOptions
        {
            ServerCertificateContext = context,
            ClientCertificateRequired = false,
            EnabledSslProtocols = proxy.SupportedSslProtocols,
            CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            ApplicationProtocols = [System.Net.Security.SslApplicationProtocol.Http11],
            // Match Kestrel HttpsConnectionMiddleware.ConfigureAlpn (H2 always; harmless for H1).
            AllowRenegotiation = false
        };
        _ = certName;
    }

    public void Dispose()
    {
        proxyServer.Stop();
        proxyServer.Dispose();
    }
}

/// <summary>Owns a front proxy and the loopback hop it dials. The front stops first.</summary>
internal sealed class ProxyAndHop : IDisposable
{
    private readonly IDisposable front;
    private readonly IDisposable hop;

    public ProxyAndHop(IDisposable front, IDisposable hop)
    {
        this.front = front;
        this.hop = hop;
    }

    public void Dispose()
    {
        try
        {
            front.Dispose();
        }
        finally
        {
            hop.Dispose();
        }
    }
}
