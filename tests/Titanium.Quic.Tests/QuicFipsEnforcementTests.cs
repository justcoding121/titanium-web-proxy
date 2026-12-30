#pragma warning disable CA1416 // QuicStreamType is the BCL enum. The loopback listener binds 127.0.0.1 only.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using QuicManagedAesGcm = Titanium.Tls.ManagedAesGcm;

namespace Titanium.Quic.Tests;

[TestClass]
[DoNotParallelize]
public sealed class QuicFipsEnforcementTests
{
    private static readonly byte[] DestinationId = Convert.FromHexString("8394c8f03e515708");
    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];
    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly PathInfo Path = new([127, 0, 0, 1], 443, [127, 0, 0, 1], 50000);

    [TestCleanup]
    public void Cleanup()
    {
        OpenSslAesGcmLibrary.ResetForTest();
        FipsEnvironment.Reset();
        QuicManagedAesGcm.ResetForTest();
    }

    [TestMethod]
    public void HeaderProtectionUsesPlatformAesAndRejectsChaChaUnderFips()
    {
        FipsEnvironment.Use(new EnabledProbe());
        try
        {
            using var probeAes = new QuicHeaderProtection(QuicHeaderCipher.Aes128, new byte[16]);
            Assert.IsTrue(probeAes.UsesPlatformHeaderProtection);
            Assert.ThrowsExactly<NotSupportedException>(() => new QuicHeaderProtection(QuicHeaderCipher.ChaCha20, new byte[32]));
        }
        finally
        {
            FipsEnvironment.Reset();
        }

        FipsEnvironment.Use(new DisabledProbe());
        try
        {
            using var explicitAes = new QuicHeaderProtection(QuicHeaderCipher.Aes256, new byte[32], requireFips: true);
            Assert.IsTrue(explicitAes.UsesPlatformHeaderProtection);
            Assert.ThrowsExactly<NotSupportedException>(() => new QuicHeaderProtection(QuicHeaderCipher.ChaCha20, new byte[32], requireFips: true));
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public void PacketProtectorUsesPlatformAeadAndHeaderProtectionUnderFips()
    {
        FipsEnvironment.Use(new EnabledProbe());
        try
        {
            QuicManagedAesGcm.ResetForTest();
            OpenSslAesGcmLibrary.ResetForTest();
            using var probe = QuicPacketProtector.FromInitial(DestinationId, client: true);
            AssertProtector(probe);
            AssertRoundTrip(probe);
        }
        finally
        {
            FipsEnvironment.Reset();
        }

        FipsEnvironment.Use(new DisabledProbe());
        try
        {
            QuicManagedAesGcm.ResetForTest();
            OpenSslAesGcmLibrary.ResetForTest();
            using var explicitFips = QuicPacketProtector.FromInitial(DestinationId, client: true, requireFips: true);
            AssertProtector(explicitFips);
            AssertRoundTrip(explicitFips);
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public void FipsQuicClientHelloOmitsDisallowedAlgorithmsAndSendsP256Share()
    {
        FipsEnvironment.Use(new EnabledProbe());
        try
        {
            QuicManagedAesGcm.ResetForTest();
            OpenSslAesGcmLibrary.ResetForTest();
            using var client = new QuicConnectionCore();
            client.StartClient(Path, ClientId, ServerId, Parameters(client: true, match: true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"] });
            byte[] hello = CaptureClientHello(client);

            byte[] ciphers = ParseCipherSuites(hello);
            Assert.IsFalse(ContainsPair(ciphers, 0x1303), "ChaCha20 must not be offered under FIPS policy");
            Assert.IsTrue(ContainsPair(ciphers, 0x1301));

            byte[] groups = Extension(hello, 0x000A);
            Assert.IsFalse(ContainsPair(groups, 0x001D), "X25519 must not be offered under FIPS policy");
            Assert.IsFalse(ContainsPair(groups, 0x11EC), "X25519MLKEM768 must not be offered under FIPS policy");
            Assert.IsTrue(ContainsPair(groups, 0x0017));
            Assert.IsTrue(ContainsPair(groups, 0x0018));

            byte[] keyShare = Extension(hello, 0x0033);
            Assert.IsTrue(keyShare.Length >= 6, "the ClientHello must carry one key share");
            ushort shareGroup = (ushort)((keyShare[2] << 8) | keyShare[3]);
            int shareLength = (keyShare[4] << 8) | keyShare[5];
            Assert.AreEqual(0x0017, shareGroup, "the FIPS ClientHello must send a P-256 share");
            Assert.AreEqual(65, shareLength);
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public void FipsQuicServerRejectsX25519OnlyOffer()
    {
        FipsEnvironment.Use(new DisabledProbe());
        try
        {
            var template = new ClientHelloTemplate
            {
                Name = "quic-fips-negative",
                Version = "0",
                Order = ExtensionOrderPolicy.Fixed,
                DatagramTransport = true,
                SessionIdLength = 0,
                Ciphers = [new AdvertisedCode(0x1301, implemented: true)],
                Groups = [new AdvertisedCode(0x001D, implemented: true)],
                Versions = [new AdvertisedCode(0x0304, implemented: true)],
                SignatureAlgorithms = [new AdvertisedCode(0x0403, implemented: true), new AdvertisedCode(0x0804, implemented: true)],
                KeyShares = [new KeyShareSlot(0x001D, 32)],
                ApplicationProtocols = ["h3"],
                Extensions =
                [
                    new ExtensionSpec { Type = ExtensionType.ServerName, Kind = ExtensionKind.ServerName, Implemented = true, Fixed = true },
                    new ExtensionSpec { Type = ExtensionType.KeyShare, Kind = ExtensionKind.KeyShare, Implemented = true },
                    new ExtensionSpec { Type = ExtensionType.SupportedVersions, Kind = ExtensionKind.Versions, Implemented = true },
                    new ExtensionSpec { Type = ExtensionType.SupportedGroups, Kind = ExtensionKind.NamedGroups, Implemented = true },
                    new ExtensionSpec { Type = ExtensionType.SignatureAlgorithms, Kind = ExtensionKind.SignatureAlgorithms, Implemented = true },
                    new ExtensionSpec { Type = ExtensionType.ApplicationLayerProtocolNegotiation, Kind = ExtensionKind.Alpn, Implemented = true },
                    new ExtensionSpec { Type = ExtensionType.QuicTransportParameters, Kind = ExtensionKind.QuicTransportParameters, Implemented = true },
                ],
            };
            using X509Certificate2 certificate = Certificate();
            using var client = new QuicConnectionCore();
            using var server = new QuicConnectionCore();
            client.StartClient(Path, ClientId, ServerId, Parameters(client: true, match: true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"], FingerprintProfile = new TemplateFingerprintProfile(template) });

            FipsEnvironment.Use(new EnabledProbe());
            server.StartServer(ServerId, certificate, Parameters(client: false, match: true));
            Pump(client, server);
            Assert.IsTrue(server.IsClosed, "the FIPS server must reject an X25519-only ClientHello");
            Assert.IsFalse(server.HandshakeComplete);
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public async Task LoopbackManagedQuicEchoSucceedsUnderFipsWithOverride()
    {
        FipsEnvironment.Use(new EnabledProbe());
        try
        {
            QuicManagedAesGcm.ResetForTest();
            OpenSslAesGcmLibrary.ResetForTest();
            using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
            AssertProtector(protector);

            using X509Certificate2 certificate = Certificate();
            await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                AllowManagedStackUnderFips = true,
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    AllowManagedStackUnderFips = true,
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
                }),
            });

            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
            await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                AllowManagedStackUnderFips = true,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    ApplicationProtocols = [SslApplicationProtocol.Http3],
                    RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
                },
            }, cancel.Token);
            await using ManagedQuicConnection server = await accepted;
            Assert.IsTrue(client.HandshakeCompleted);
            Assert.IsTrue(server.HandshakeCompleted);

            ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
            ManagedQuicStream inbound = await server.AcceptInboundStreamAsync(cancel.Token);
            byte[] payload = RandomNumberGenerator.GetBytes(256);
            await outbound.WriteAsync(payload, cancel.Token);
            await outbound.CompleteWritesAsync(cancel.Token);
            byte[] received = new byte[payload.Length];
            int read = 0;
            while (read < received.Length)
            {
                int count = await inbound.ReadAsync(received.AsMemory(read), cancel.Token);
                Assert.IsTrue(count > 0);
                read += count;
            }

            CollectionAssert.AreEqual(payload, received);
            await client.CloseAsync(0, cancel.Token);
            await server.CloseAsync(0, cancel.Token);
        }
        finally
        {
            FipsEnvironment.Reset();
        }
    }

    [TestMethod]
    public async Task ManagedQuicRefusesToStartUnderFipsWithoutOverride()
    {
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE", null);
            FipsEnvironment.Use(new EnabledProbe());

            QuicException listen = await Assert.ThrowsExactlyAsync<QuicException>(async () =>
                await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions()),
                }));
            StringAssert.Contains(listen.Message, "AllowManagedStackUnderFips");

            QuicException connect = await Assert.ThrowsExactlyAsync<QuicException>(async () =>
                await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
                {
                    RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 9),
                    ClientAuthenticationOptions = new SslClientAuthenticationOptions
                    {
                        TargetHost = "localhost",
                        RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
                    },
                }));
            StringAssert.Contains(connect.Message, "AllowManagedStackUnderFips");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK_FIPS_OVERRIDE", previous);
            FipsEnvironment.Reset();
        }
    }

    private static void AssertProtector(QuicPacketProtector protector)
    {
        Assert.IsFalse(protector.UsesManagedAead, "FIPS policy must not use the managed AES-GCM path");
        Assert.IsFalse(protector.UsesOpenSslAead, "FIPS policy must not use the libcrypto AES-GCM path");
        Assert.IsTrue(protector.UsesPlatformHeaderProtection, "FIPS policy must use the platform AES header protection");
    }

    private static void AssertRoundTrip(QuicPacketProtector protector)
    {
        byte[] payload = [0x01, 0x02, 0x03, 0x04];
        byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
        Assert.AreEqual(packet.Length, QuicPackets.SealShort(packet, DestinationId, 1, payload, protector));
        byte[] plain = new byte[payload.Length];
        Assert.IsTrue(protector.Open(packet, 1 + DestinationId.Length, largest: 0, out _, plain, out int plainLength));
        Assert.AreEqual(payload.Length, plainLength);
        CollectionAssert.AreEqual(payload, plain);
    }

    private static byte[] CaptureClientHello(QuicConnectionCore client)
    {
        var flight = new List<byte>();
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 8; i++)
        {
            int count = client.PollTransmit(Now, buffer, out _);
            if (count == 0)
            {
                break;
            }

            flight.Add((byte)count);
            flight.Add((byte)(count >> 8));
            flight.AddRange(buffer.AsSpan(0, count).ToArray());
        }

        return ReadClientHello(flight);
    }

    private static byte[] ReadClientHello(List<byte> flight)
    {
        var crypto = new List<byte>();
        int at = 0;
        byte[] all = flight.ToArray();
        using var protector = QuicPacketProtector.FromInitial(ServerId, client: true);
        while (at + 2 <= all.Length)
        {
            int count = all[at] | (all[at + 1] << 8);
            at += 2;
            if (count <= 0 || at + count > all.Length)
            {
                break;
            }

            byte[] datagram = all.AsSpan(at, count).ToArray();
            at += count;
            if (!TryPacketNumberOffset(datagram, out int packetNumberOffset))
            {
                continue;
            }

            byte[] plain = new byte[datagram.Length];
            if (!protector.Open(datagram, packetNumberOffset, largest: null, out _, plain, out int plainLength))
            {
                continue;
            }

            var reader = new QuicFrameReader(plain.AsSpan(0, plainLength), QuicPacketKind.Initial);
            var ranges = new QuicAckRange[QuicFrameReader.MaxAckRanges];
            while (reader.TryNext(ranges, out QuicFrame frame))
            {
                if (frame.Kind != QuicFrameKind.Crypto)
                {
                    continue;
                }

                int offset = (int)frame.Offset;
                byte[] chunk = frame.Data.ToArray();
                while (crypto.Count < offset + chunk.Length)
                {
                    crypto.Add(0);
                }

                chunk.CopyTo(CollectionsMarshal.AsSpan(crypto).Slice(offset, chunk.Length));
            }
        }

        return crypto.ToArray();
    }

    private static bool TryPacketNumberOffset(ReadOnlySpan<byte> datagram, out int packetNumberOffset)
    {
        packetNumberOffset = 0;
        if (datagram.Length < 7)
        {
            return false;
        }

        int destinationLength = datagram[5];
        int sourceIndex = 6 + destinationLength;
        if (datagram.Length <= sourceIndex)
        {
            return false;
        }

        int sourceLength = datagram[sourceIndex];
        int at = sourceIndex + 1 + sourceLength;
        if (!QuicVarInt.TryDecode(datagram[at..], out ulong token, out int tokenUsed)
            || token > (ulong)(datagram.Length - at - tokenUsed))
        {
            return false;
        }

        at += tokenUsed + (int)token;
        if (!QuicVarInt.TryDecode(datagram[at..], out _, out int lengthUsed))
        {
            return false;
        }

        packetNumberOffset = at + lengthUsed;
        return packetNumberOffset + 4 + 16 <= datagram.Length;
    }

    private static byte[] ParseCipherSuites(byte[] hello)
    {
        int at = 4 + 2 + 32;
        int session = hello[at++];
        at += session;
        int suites = (hello[at] << 8) | hello[at + 1];
        at += 2;
        return hello.AsSpan(at, suites).ToArray();
    }

    private static byte[] Extension(byte[] hello, ushort wanted)
    {
        int at = 4 + 2 + 32;
        int session = hello[at++];
        at += session;
        int suites = (hello[at] << 8) | hello[at + 1];
        at += 2 + suites;
        int compression = hello[at++];
        at += compression;
        int extensions = (hello[at] << 8) | hello[at + 1];
        at += 2;
        int end = at + extensions;
        while (at + 4 <= end)
        {
            int type = (hello[at] << 8) | hello[at + 1];
            int length = (hello[at + 2] << 8) | hello[at + 3];
            at += 4;
            if (type == wanted)
            {
                return hello.AsSpan(at, length).ToArray();
            }

            at += length;
        }

        return [];
    }

    private static bool ContainsPair(ReadOnlySpan<byte> data, ushort value)
    {
        for (int i = 0; i + 1 < data.Length; i++)
        {
            if (((data[i] << 8) | data[i + 1]) == value)
            {
                return true;
            }
        }

        return false;
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 24; i++)
        {
            int count = left.PollTransmit(Now, buffer, out PathInfo path);
            if (count > 0)
            {
                right.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }

            count = right.PollTransmit(Now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(Now, buffer.AsSpan(0, count), path);
            }
        }
    }

    private static byte[] Parameters(bool client, bool match)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = match ? ServerId : [0xFF];
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        return buffer[..written];
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class EnabledProbe : IFipsProbe
    {
        public bool IsWindows => true;

        public bool IsLinux => false;

        public bool IsMacOs => false;

        public int? WindowsEnabled => 1;

        public string? LinuxFile => null;
    }

    private sealed class DisabledProbe : IFipsProbe
    {
        public bool IsWindows => true;

        public bool IsLinux => false;

        public bool IsMacOs => false;

        public int? WindowsEnabled => 0;

        public string? LinuxFile => null;
    }
}
