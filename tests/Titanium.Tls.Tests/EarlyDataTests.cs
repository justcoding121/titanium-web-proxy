using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class EarlyDataTests
{
    [TestMethod]
    public void AntiReplayAdmitsATicketOnceUntilItExpires()
    {
        var replay = new EarlyDataAntiReplay();
        byte[] ticket = [1, 2, 3, 4];
        Assert.IsTrue(replay.TryAdmit(ticket, nowUnixSeconds: 100, expiresUnixSeconds: 200));
        Assert.IsFalse(replay.TryAdmit(ticket, nowUnixSeconds: 150, expiresUnixSeconds: 200));
        Assert.IsTrue(replay.TryAdmit(ticket, nowUnixSeconds: 200, expiresUnixSeconds: 300));
        Assert.IsFalse(replay.TryAdmit(ReadOnlySpan<byte>.Empty, 100, 200));
        Assert.IsFalse(replay.TryAdmit(ticket, nowUnixSeconds: 300, expiresUnixSeconds: 300));
    }

    [TestMethod]
    public void AntiReplayFailsClosedWhenTheRegisterIsFull()
    {
        var replay = new EarlyDataAntiReplay();
        for (int i = 0; i < EarlyDataAntiReplay.Capacity; i++)
        {
            Assert.IsTrue(replay.TryAdmit(BitConverter.GetBytes(i), nowUnixSeconds: 1, expiresUnixSeconds: 10_000), i.ToString());
        }

        Assert.IsFalse(replay.TryAdmit([9, 9, 9, 9], nowUnixSeconds: 1, expiresUnixSeconds: 10_000));
    }

    [TestMethod]
    public void EarlyDataPolicyKeepsUnsafeMethodsOutOfZeroRtt()
    {
        Assert.IsTrue(TlsEarlyData.MaySendAsEarlyData("GET", callerAsked: true));
        Assert.IsTrue(TlsEarlyData.IsSafeMethod("HEAD"));
        Assert.IsFalse(TlsEarlyData.MaySendAsEarlyData("POST", callerAsked: true));
        Assert.IsFalse(TlsEarlyData.MaySendAsEarlyData("GET", callerAsked: false));
        Assert.IsTrue(TlsEarlyData.ShouldAnswerTooEarly("POST", receivedAsEarlyData: true, upstreamRejectedEarlyData: false));
        Assert.IsTrue(TlsEarlyData.ShouldAnswerTooEarly("GET", receivedAsEarlyData: true, upstreamRejectedEarlyData: true));
        Assert.IsFalse(TlsEarlyData.ShouldAnswerTooEarly("GET", receivedAsEarlyData: true, upstreamRejectedEarlyData: false));
        int tooEarly = TlsEarlyData.ShouldAnswerTooEarly("POST", receivedAsEarlyData: true, upstreamRejectedEarlyData: false)
            ? TlsEarlyData.TooEarlyStatusCode
            : 200;
        Assert.AreEqual(int.Parse("425"), tooEarly);
        Assert.AreEqual(string.Concat("Early", "-", "Data"), TlsEarlyData.HeaderName);
        Assert.AreEqual(string.Concat("1"), TlsEarlyData.HeaderValue);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ResumedConnectionSendsEarlyDataAndThePeerAcceptsIt()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector();
        var cache = new MemoryTlsSessionCache();
        var replay = new EarlyDataAntiReplay();
        await using (await Exchange(certificate, tickets, cache, replay, enableServer: true, clientEarly: null, capture: false))
        {
        }

        byte[] early = [0xA5, 0x5A];
        await using Pair second = await Exchange(certificate, tickets, cache, replay, enableServer: true, clientEarly: early, capture: false);
        TlsStream clientStream = second.Client;
        TlsStream serverStream = second.Server;
        Assert.IsTrue(clientStream.AcceptedResumption);
        Assert.IsTrue(serverStream.AcceptedResumption);
        Assert.IsTrue(clientStream.EarlyDataAccepted);
        Assert.IsTrue(serverStream.EarlyDataAccepted);
        Assert.IsTrue(clientStream.EarlyDataLacksForwardSecrecy);
        Assert.IsTrue(serverStream.EarlyDataLacksForwardSecrecy);
        byte[] got = new byte[early.Length];
        Assert.AreEqual(early.Length, await ReadExact(serverStream, got));
        CollectionAssert.AreEqual(early, got);
        await clientStream.WriteAsync(new byte[] { 0xFF });
        byte[] marker = new byte[1];
        Assert.AreEqual(1, await ReadExact(serverStream, marker));
        Assert.AreEqual(0xFF, marker[0]);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AServerThatRejectsEarlyDataFallsBackAfterTheHandshake()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector();
        var cache = new MemoryTlsSessionCache();
        var replay = new EarlyDataAntiReplay();
        await using (await Exchange(certificate, tickets, cache, replay, enableServer: true, clientEarly: null, capture: false))
        {
        }

        byte[] early = [0x11, 0x22, 0x33];
        await using Pair second = await Exchange(certificate, tickets, cache, replay, enableServer: false, clientEarly: early, capture: false);
        TlsStream clientStream = second.Client;
        TlsStream serverStream = second.Server;
        Assert.IsTrue(clientStream.AcceptedResumption);
        Assert.IsTrue(serverStream.AcceptedResumption);
        Assert.IsFalse(clientStream.EarlyDataAccepted);
        Assert.IsFalse(serverStream.EarlyDataAccepted);
        Assert.IsTrue(clientStream.EarlyDataLacksForwardSecrecy);
        Assert.IsFalse(serverStream.EarlyDataLacksForwardSecrecy);
        byte[] got = new byte[early.Length + 1];
        await clientStream.WriteAsync(new byte[] { 0xFF });
        Assert.AreEqual(got.Length, await ReadExact(serverStream, got));
        CollectionAssert.AreEqual(new byte[] { 0x11, 0x22, 0x33, 0xFF }, got);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task AReplayedTicketRejectsEarlyDataAndStillResumes()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector();
        var cache = new StickyCache();
        var replay = new EarlyDataAntiReplay();
        await using (await Exchange(certificate, tickets, cache, replay, enableServer: true, clientEarly: null, capture: false))
        {
        }

        byte[] early = [0x44];
        await using (Pair accepted = await Exchange(certificate, tickets, cache, replay, enableServer: true, clientEarly: early, capture: false))
        {
            Assert.IsTrue(accepted.Client.EarlyDataAccepted);
            byte[] once = new byte[1];
            Assert.AreEqual(1, await ReadExact(accepted.Server, once));
            Assert.AreEqual(0x44, once[0]);
        }

        await using Pair replayed = await Exchange(certificate, tickets, cache, replay, enableServer: true, clientEarly: early, capture: false);
        TlsStream clientStream = replayed.Client;
        TlsStream serverStream = replayed.Server;
        Assert.IsTrue(clientStream.AcceptedResumption);
        Assert.IsFalse(clientStream.EarlyDataAccepted);
        Assert.IsFalse(serverStream.EarlyDataAccepted);
        Assert.IsTrue(clientStream.EarlyDataLacksForwardSecrecy);
        byte[] got = new byte[1];
        Assert.AreEqual(1, await ReadExact(serverStream, got));
        Assert.AreEqual(0x44, got[0]);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task EarlyDataIsNotOfferedWhenTheCallerDoesNotAsk()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector();
        var cache = new MemoryTlsSessionCache();
        var replay = new EarlyDataAntiReplay();
        await using (Pair first = await ExchangeCaptured(certificate, tickets, cache, replay, enableClient: true, enableServer: true, clientEarly: null, profile: null))
        {
            Assert.IsFalse(OffersEarlyData(first.Hello));
        }

        await using (Pair silent = await ExchangeCaptured(certificate, tickets, cache, replay, enableClient: false, enableServer: true, clientEarly: [0x01], profile: null))
        {
            Assert.IsTrue(silent.Client.AcceptedResumption);
            Assert.IsFalse(OffersEarlyData(silent.Hello));
            Assert.IsFalse(silent.Client.EarlyDataAccepted);
            Assert.IsFalse(silent.Client.EarlyDataLacksForwardSecrecy);
        }

        await using (Pair empty = await ExchangeCaptured(certificate, tickets, cache, replay, enableClient: true, enableServer: true, clientEarly: null, profile: null))
        {
            Assert.IsFalse(OffersEarlyData(empty.Hello));
        }

        await using (Pair hidden = await ExchangeCaptured(certificate, tickets, cache, replay, enableClient: true, enableServer: true, clientEarly: [0x02], profile: TlsFingerprintProfiles.Chrome))
        {
            Assert.IsFalse(OffersEarlyData(hidden.Hello));
            Assert.IsFalse(hidden.Client.EarlyDataLacksForwardSecrecy);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task EarlyDataPastTheTicketLimitIsAnUnexpectedMessage()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector();
        var cache = new MemoryTlsSessionCache();
        var replay = new EarlyDataAntiReplay();
        await using (await Exchange(certificate, tickets, cache, replay, enableServer: true, clientEarly: null, capture: false))
        {
        }

        byte[] early = new byte[TlsEarlyData.MaxEarlyDataSize + 1];
        early[0] = 1;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        byte serverAlert = 0;
        Task server = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using var stream = new TlsStream(accepted.GetStream(), ServerOptions(tickets, replay, enable: true));
            try
            {
                await stream.AuthenticateAsServerAsync(Authentication(certificate));
            }
            catch (TlsAlertException alert)
            {
                serverAlert = alert.Description;
            }
        });
        using var tcp = new TcpClient();
        tcp.Connect((IPEndPoint)listener.LocalEndpoint);
        var clientOptions = ClientOptions(cache, early);
        clientOptions.SendOversizedEarlyData = true;
        await using var client = new TlsStream(tcp.GetStream(), clientOptions);
        try
        {
            await client.AuthenticateAsClientAsync(ClientAuthentication());
        }
        catch (TlsAlertException)
        {
        }

        await server;
        Assert.AreEqual(10, serverAlert);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task HelloRetryDropsEarlyDataAndTheSecondHelloDoesNotOfferIt()
    {
        using X509Certificate2 certificate = Certificate();
        using var tickets = new MemoryTicketProtector();
        var cache = new MemoryTlsSessionCache();
        var replay = new EarlyDataAntiReplay();
        await using (await Exchange(certificate, tickets, cache, replay, enableServer: true, clientEarly: null, capture: false))
        {
        }

        byte[] early = [0x77];
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<Pair> server = Accept(listener, certificate, tickets, replay, enable: true, groups: [NamedGroup.Secp256r1]);
        var capture = new CaptureStream();
        var tcp = new TcpClient();
        tcp.Connect((IPEndPoint)listener.LocalEndpoint);
        capture.Bind(tcp);
        var client = new TlsStream(capture, ClientOptions(cache, early));
        await client.AuthenticateAsClientAsync(ClientAuthentication());
        await using Pair serverPair = await server;
        TlsStream serverStream = serverPair.Server;
        Assert.IsFalse(client.EarlyDataAccepted);
        List<bool> offers = Offers(capture.Written);
        Assert.HasCount(2, offers);
        Assert.IsTrue(offers[0]);
        Assert.IsFalse(offers[1]);
        byte[] got = new byte[1];
        Assert.AreEqual(1, await ReadExact(serverStream, got));
        Assert.AreEqual(0x77, got[0]);
        await client.DisposeAsync();
    }

    private static Task<Pair> Exchange(
        X509Certificate2 certificate,
        MemoryTicketProtector tickets,
        ITlsSessionCache cache,
        EarlyDataAntiReplay replay,
        bool enableServer,
        byte[]? clientEarly,
        bool capture) =>
        ExchangeCaptured(certificate, tickets, cache, replay, enableClient: true, enableServer, clientEarly, profile: null);

    private static async Task<Pair> ExchangeCaptured(
        X509Certificate2 certificate,
        MemoryTicketProtector tickets,
        ITlsSessionCache cache,
        EarlyDataAntiReplay replay,
        bool enableClient,
        bool enableServer,
        byte[]? clientEarly,
        TlsFingerprintProfile? profile)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<Pair> serverTask = Accept(listener, certificate, tickets, replay, enableServer, groups: null);
        var captureStream = new CaptureStream();
        var tcp = new TcpClient();
        tcp.Connect((IPEndPoint)listener.LocalEndpoint);
        captureStream.Bind(tcp);
        var options = new TlsStreamOptions
        {
            SessionCache = cache,
            EnableEarlyData = enableClient,
            EarlyData = clientEarly,
            FingerprintProfile = profile,
        };
        var client = new TlsStream(captureStream, options);
        await client.AuthenticateAsClientAsync(ClientAuthentication());
        Pair server = await serverTask;
        if (clientEarly is null)
        {
            await client.WriteAsync(new byte[] { 9 });
            byte[] ping = new byte[1];
            Assert.AreEqual(1, await ReadExact(server.Server, ping));
            await server.Server.WriteAsync(new byte[] { 8 });
            Assert.AreEqual(1, await ReadExact(client, ping));
        }

        return new Pair(client, server.Server, server.ServerTcp, captureStream.Written);
    }

    private static Task<Pair> Accept(TcpListener listener, X509Certificate2 certificate, MemoryTicketProtector tickets, EarlyDataAntiReplay replay, bool enable, NamedGroup[]? groups)
    {
        return Task.Run(async () =>
        {
            TcpClient accepted = await listener.AcceptTcpClientAsync();
            var options = ServerOptions(tickets, replay, enable);
            options.Groups = groups;
            var stream = new TlsStream(accepted.GetStream(), options);
            await stream.AuthenticateAsServerAsync(Authentication(certificate));
            return new Pair(null!, stream, accepted, []);
        });
    }

    private static TlsStreamOptions ServerOptions(MemoryTicketProtector tickets, EarlyDataAntiReplay replay, bool enable) => new()
    {
        Tickets = tickets,
        EnableEarlyData = enable,
        EarlyDataReplay = enable ? replay : null,
    };

    private static TlsStreamOptions ClientOptions(ITlsSessionCache cache, byte[]? early) => new()
    {
        SessionCache = cache,
        EnableEarlyData = true,
        EarlyData = early,
    };

    private static SslClientAuthenticationOptions ClientAuthentication() => new()
    {
        TargetHost = "localhost",
        EnabledSslProtocols = SslProtocols.Tls13,
        RemoteCertificateValidationCallback = static (_, _, _, _) => true,
    };

    private static SslServerAuthenticationOptions Authentication(X509Certificate2 certificate) => new()
    {
        ServerCertificate = certificate,
        EnabledSslProtocols = SslProtocols.Tls13,
    };

    private static async Task<int> ReadExact(Stream stream, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(read));
            if (count == 0)
            {
                break;
            }

            read += count;
        }

        return read;
    }

    private static bool OffersEarlyData(byte[] written)
    {
        List<bool> offers = Offers(written);
        Assert.HasCount(1, offers);
        return offers[0];
    }

    private static List<bool> Offers(byte[] written)
    {
        var offers = new List<bool>();
        int at = 0;
        while (at + 5 <= written.Length)
        {
            int length = (written[at + 3] << 8) | written[at + 4];
            if (at + 5 + length > written.Length)
            {
                break;
            }

            if (written[at] == 22 && length >= 4 && written[at + 5] == 1)
            {
                int helloLength = (written[at + 6] << 16) | (written[at + 7] << 8) | written[at + 8];
                int message = 4 + helloLength;
                if (message <= length && HandshakeMessages.TryReadClientHello(written.AsSpan(at + 5, message), out ClientHelloView hello, out _))
                {
                    offers.Add(HasExtension(hello.Extensions, 42));
                }
            }

            at += 5 + length;
        }

        return offers;
    }

    private static bool HasExtension(ReadOnlySpan<byte> extensions, ushort type)
    {
        int at = 0;
        while (at + 4 <= extensions.Length)
        {
            ushort found = (ushort)((extensions[at] << 8) | extensions[at + 1]);
            int length = (extensions[at + 2] << 8) | extensions[at + 3];
            if (at + 4 + length > extensions.Length)
            {
                break;
            }

            if (found == type)
            {
                return true;
            }

            at += 4 + length;
        }

        return false;
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private sealed class StickyCache : ITlsSessionCache
    {
        private TlsResumptionTicket? _ticket;

        public bool TryGet(string serverName, string profileName, long nowUnixSeconds, out TlsResumptionTicket ticket)
        {
            ticket = _ticket!;
            return _ticket is not null && _ticket.LifetimeSeconds != 0 && nowUnixSeconds <= _ticket.IssuedUnixSeconds + _ticket.LifetimeSeconds;
        }

        public void Store(string serverName, string profileName, TlsResumptionTicket ticket) => _ticket ??= ticket;

        public void Forget(string serverName, string profileName)
        {
        }
    }

    private sealed class Pair : IAsyncDisposable
    {
        internal Pair(TlsStream? client, TlsStream server, TcpClient serverTcp, byte[] hello)
        {
            Client = client!;
            Server = server;
            ServerTcp = serverTcp;
            Hello = hello;
        }

        internal TlsStream Client { get; }

        internal TlsStream Server { get; }

        internal TcpClient ServerTcp { get; }

        internal byte[] Hello { get; }

        public async ValueTask DisposeAsync()
        {
            if (Client is not null)
            {
                await Client.DisposeAsync();
            }

            await Server.DisposeAsync();
            ServerTcp.Dispose();
        }
    }

    private sealed class CaptureStream : Stream
    {
        private TcpClient? _tcp;

        internal Stream? Inner { get; set; }

        internal void Bind(TcpClient tcp)
        {
            _tcp = tcp;
            Inner = tcp.GetStream();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Inner?.Dispose();
                _tcp?.Dispose();
            }

            base.Dispose(disposing);
        }

        internal byte[] Written => _written.ToArray();

        private readonly List<byte> _written = new();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => Inner!.Flush();

        public override int Read(byte[] buffer, int offset, int count) => Inner!.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _written.AddRange(buffer);
            Inner!.Write(buffer);
        }
    }
}
