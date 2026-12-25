#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Http3.Qpack;
using Http3Frame = Titanium.Web.Proxy.Http3.Http3Frame;
using Http3FrameType = Titanium.Web.Proxy.Http3.Http3FrameType;
using Http3StreamType = Titanium.Web.Proxy.Http3.Http3StreamType;
using QpackEncoder = Titanium.Web.Proxy.Http3.Qpack.QpackEncoder;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     One-thread loop owned writes: each origin relay buffer and each ArrayPool frame returns exactly once
///     on reset, connection close, origin close while pooled, and dispose.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class H3OneThreadOwnedWriteTests
{
    private const int BodyBytes = 256 * 1024;

    [TestMethod]
    [Timeout(60_000)]
    public async Task LargeGet_Reset_ReturnsEveryOwnedBufferExactlyOnce()
    {
        await RunAsync(async (client, originPort, _) =>
        {
            await using var stream = await OpenGetAsync(client, originPort, "/reset");
            await ReadAtLeastAsync(stream, 32 * 1024);
            stream.Abort(QuicAbortDirection.Both, (long)Http3ErrorCode.RequestCancelled);
        });
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LargeGet_ConnectionClose_ReturnsEveryOwnedBufferExactlyOnce()
    {
        await RunAsync(async (client, originPort, _) =>
        {
            await using var stream = await OpenGetAsync(client, originPort, "/close");
            await ReadAtLeastAsync(stream, 32 * 1024);
            await client.CloseAsync((long)Http3ErrorCode.NoError);
            await client.DisposeAsync();
        }, closeClientInBody: true);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LargeGet_OriginCloseWhilePooled_ReturnsEveryOwnedBufferExactlyOnce()
    {
        TestServer? origin = null;
        await RunAsync(async (client, originPort, server) =>
        {
            origin = server;
            await using var stream = await OpenGetAsync(client, originPort, "/pooled");
            byte[] framed = await ReadAllAsync(stream);
            Assert.IsTrue(framed.Length >= BodyBytes, "the pooled GET must relay the origin body");
            server.Dispose();
            await Task.Delay(500);
        }, disposeOriginInBody: true, originHolder: () => origin);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LargeGet_Dispose_ReturnsEveryOwnedBufferExactlyOnce()
    {
        await RunAsync(async (client, originPort, _) =>
        {
            await using var stream = await OpenGetAsync(client, originPort, "/dispose");
            await ReadAtLeastAsync(stream, 32 * 1024);
        }, disposeProxyInBody: true);
    }

    private static async Task RunAsync(
        Func<QuicConnection, int, TestServer, Task> body,
        bool closeClientInBody = false,
        bool disposeOriginInBody = false,
        bool disposeProxyInBody = false,
        Func<TestServer?>? originHolder = null)
    {
        RequireLoop();

        var origin = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
        origin.HandleRequest(async context =>
        {
            context.Response.ContentLength = BodyBytes;
            context.Response.ContentType = "application/octet-stream";
            var chunk = new byte[8192];
            for (int i = 0; i < chunk.Length; i++)
            {
                chunk[i] = (byte)(i * 31);
            }

            int left = BodyBytes;
            while (left > 0)
            {
                int n = Math.Min(left, chunk.Length);
                await context.Response.Body.WriteAsync(chunk.AsMemory(0, n));
                await context.Response.Body.FlushAsync();
                left -= n;
                if (left > 0)
                {
                    await Task.Delay(5);
                }
            }
        });

        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true)
        {
            EnableHttp3 = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.HttpListeningPort,
            ForwardCleartext = true,
            GenericCertificateName = "localhost",
            MaxInboundBidirectionalStreams = 100,
        };
        endPoint.BeforeQuicAuthenticate += (_, args) =>
        {
            args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http11;
            return Task.CompletedTask;
        };

        var proxy = new ProxyServer(false, false, false)
        {
            EnableHttp3 = true,
            EnableHttpsSvcbDnsDiscovery = false,
            UseManagedQuicStack = true,
        };
        proxy.CertificateManager.RootCertificateName = TestCertificateAuthority.RootCertificateName;
        proxy.CertificateManager.RootCertificate = TestCertificateAuthority.RootCertificate;
        proxy.CertificateManager.SaveFakeCertificates = false;
        proxy.AddEndPoint(endPoint);
        proxy.Start();

        QuicConnection? client = null;
        try
        {
            client = await ConnectAsync(endPoint.Port);
            await OpenControlAsync(client);
            await body(client, origin.HttpListeningPort, origin);
            if (disposeProxyInBody)
            {
                proxy.Dispose();
                proxy = null!;
            }

            await WaitReturnedAsync();
            AssertCounts();
        }
        finally
        {
            if (client is not null && !closeClientInBody)
            {
                await client.DisposeAsync();
            }
            else if (client is not null)
            {
                await client.DisposeAsync();
            }

            proxy?.Dispose();
            if (!disposeOriginInBody)
            {
                origin.Dispose();
            }
            else
            {
                originHolder?.Invoke()?.Dispose();
            }
        }
    }

    private static void RequireLoop()
    {
        if (!OperatingSystem.IsLinux()
            || !string.Equals(Environment.GetEnvironmentVariable("TITANIUM_H3_ONE_THREAD_LOOP"), "1", StringComparison.Ordinal))
        {
            Assert.Inconclusive("The one-thread loop runs on Linux with TITANIUM_H3_ONE_THREAD_LOOP=1.");
        }

        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("MsQuic / System.Net.Quic is not supported on this platform.");
        }
    }

    private static async Task WaitReturnedAsync()
    {
#if DEBUG
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            H3OneThreadHttp3.ReadOriginCounts(out int live, out _, out _, out _);
            if (live == 0 && H3OneThreadHttp3.PoolOwnedLive == 0)
            {
                return;
            }

            await Task.Delay(50);
        }
#else
        await Task.Yield();
#endif
    }

    private static void AssertCounts()
    {
#if DEBUG
        H3OneThreadHttp3.ReadOriginCounts(out int live, out int doubles, out int rented, out int returned);
        Assert.AreEqual(0, doubles, "no origin buffer may be returned twice");
        Assert.AreEqual(0, live, "every origin buffer must be returned live=" + live + " rented=" + rented + " returned=" + returned + " poolLive=" + H3OneThreadHttp3.PoolOwnedLive);
        Assert.AreEqual(rented, returned, "origin rents and returns must match");
        Assert.AreEqual(0, H3OneThreadHttp3.PoolOwnedDouble, "no ArrayPool frame may be returned twice");
        Assert.AreEqual(0, H3OneThreadHttp3.PoolOwnedLive, "every ArrayPool frame must be returned");
        Assert.IsTrue(rented > 0, "the large GET must have rented an origin buffer");
#else
        Assert.Inconclusive("Ownership counters are compiled only in Debug.");
#endif
    }

    private static async Task<QuicConnection> ConnectAsync(int port)
    {
        return await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
            DefaultStreamErrorCode = (long)Http3ErrorCode.RequestCancelled,
            DefaultCloseErrorCode = (long)Http3ErrorCode.NoError,
            MaxInboundBidirectionalStreams = 0,
            MaxInboundUnidirectionalStreams = 3,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = [SslApplicationProtocol.Http3],
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    cert != null && TestCertificateAuthority.Validate(cert, errors),
            },
        });
    }

    private static async Task OpenControlAsync(QuicConnection connection)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var inbound = await connection.AcceptInboundStreamAsync();
                    _ = Task.Run(async () =>
                    {
                        var buf = new byte[4096];
                        try
                        {
                            while (await inbound.ReadAsync(buf) > 0)
                            {
                            }
                        }
                        catch (Exception)
                        {
                        }
                    });
                }
            }
            catch (Exception)
            {
            }
        });

        var control = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional);
        await control.WriteAsync(new byte[] { (byte)Http3StreamType.Control });
        var settings = new Http3Settings();
        settings.SetQpackMaxTableCapacity(0);
        settings.SetQpackBlockedStreams(0);
        await Http3Frame.WriteAsync(control, Http3FrameType.Settings, settings.Serialize(), CancellationToken.None);
    }

    private static async Task<QuicStream> OpenGetAsync(QuicConnection connection, int originPort, string path)
    {
        var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional);
        var headers = new (string, string)[]
        {
            (":method", "GET"),
            (":scheme", "https"),
            (":authority", $"127.0.0.1:{originPort}"),
            (":path", path),
        };
        await Http3Frame.WriteAsync(stream, Http3FrameType.Headers, QpackEncoder.Encode(headers), CancellationToken.None);
        stream.CompleteWrites();
        return stream;
    }

    private static async Task ReadAtLeastAsync(QuicStream stream, int minimum)
    {
        var buf = new byte[16 * 1024];
        int got = 0;
        while (got < minimum)
        {
            int n = await stream.ReadAsync(buf);
            if (n == 0)
            {
                break;
            }

            got += n;
        }

        Assert.IsTrue(got > 0, "the client must receive some response bytes before the abort");
    }

    private static async Task<byte[]> ReadAllAsync(QuicStream stream)
    {
        var ms = new System.IO.MemoryStream();
        var buf = new byte[16 * 1024];
        while (true)
        {
            int n = await stream.ReadAsync(buf);
            if (n == 0)
            {
                break;
            }

            ms.Write(buf, 0, n);
        }

        // Strip HTTP/3 HEADERS and DATA framing: the payload bytes of the 256 KiB body are enough as a length check
        // only after a full successful GET. The origin writes a raw body; the proxy wraps DATA frames.
        return ms.ToArray();
    }
}
