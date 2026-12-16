#pragma warning disable CA1416 // The managed stack uses QuicStreamType from the platform QUIC API; the tests run on a host with QUIC.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Quic.Tests;

/// <summary>
///     The Darwin read poller under the shape a loaded proxy produces: repeated handshakes, then several connections
///     handshaking and streaming on one shard set at once. A poller that loses a report, or parks a reader whose result has
///     already been published, shows up here as a handshake or a read that never completes — the ten-second stall a lossy
///     benchmark reports and a single-connection test never reaches.
/// </summary>
[TestClass]
public sealed class MacPollerHandshakeStressTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);

    [TestMethod]
    public async Task TwentySequentialHandshakesAllComplete()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(Budget);

        for (int i = 0; i < 20; i++)
        {
            Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync(cancel.Token).AsTask();
            await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token);
            await using ManagedQuicConnection server = await accepted;
            Assert.IsTrue(client.HandshakeCompleted, "client handshake completed on iteration " + i);
            Assert.IsTrue(server.HandshakeCompleted, "server handshake completed on iteration " + i);

            await client.CloseAsync(0, cancel.Token);
            await server.CloseAsync(0, cancel.Token);
        }
    }

    [TestMethod]
    public async Task SixParallelConnectionsHandshakeAndCarryBytesWithoutStalling()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await Listen(certificate);
        using var cancel = new CancellationTokenSource(Budget);

        const int peers = 6;
        var accepting = new List<Task<ManagedQuicConnection>>(peers);
        for (int i = 0; i < peers; i++)
        {
            accepting.Add(listener.AcceptConnectionAsync(cancel.Token).AsTask());
        }

        var clients = new List<ManagedQuicConnection>(peers);
        try
        {
            for (int i = 0; i < peers; i++)
            {
                clients.Add(await ManagedQuicConnection.ConnectAsync(Client(listener.LocalEndPoint), cancel.Token));
            }

            // All six clients open their stream first, so every server has exactly one to accept. Matching by position
            // would be wrong: the listener's accept queue does not promise the same order the clients connected in.
            var outbound = new ManagedQuicStream[peers];
            var servers = new ManagedQuicConnection[peers];
            for (int i = 0; i < peers; i++)
            {
                outbound[i] = await clients[i].OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancel.Token);
                await outbound[i].WriteAsync(new byte[] { 1, 2, 3 }, completeWrites: true, cancel.Token);
            }

            try
            {
                int total = 0;
                for (int i = 0; i < peers; i++)
                {
                    servers[i] = await accepting[i];
                    Assert.IsTrue(servers[i].HandshakeCompleted, "server " + i + " completed its handshake");

                    ManagedQuicStream inbound = await servers[i].AcceptPeerInitiatedStreamAsync(cancel.Token);
                    byte[] buffer = new byte[16];
                    int read = await inbound.ReadAsync(buffer, cancel.Token);
                    Assert.AreEqual(3, read, "server " + i + " read the three bytes a client sent");
                    CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, buffer.AsSpan(0, 3).ToArray());
                    inbound.Dispose();
                    total++;
                }

                Assert.AreEqual(peers, total, "every server carried its client's payload");
            }
            finally
            {
                foreach (ManagedQuicConnection server in servers)
                {
                    if (server is not null)
                    {
                        await server.CloseAsync(0, CancellationToken.None);
                        await server.DisposeAsync();
                    }
                }

                foreach (ManagedQuicStream stream in outbound)
                {
                    stream?.Dispose();
                }
            }
        }
        finally
        {
            foreach (ManagedQuicConnection client in clients)
            {
                await client.DisposeAsync();
            }
        }
    }

    private static ValueTask<ManagedQuicListener> Listen(X509Certificate2 certificate) =>
        ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            HandshakeTimeout = TimeSpan.Zero,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = SslStreamCertificateContext.Create(certificate, null),
                },
            }),
        });

    private static ManagedQuicClientConnectionOptions Client(IPEndPoint remote) => new()
    {
        RemoteEndPoint = remote,
        HandshakeTimeout = TimeSpan.FromSeconds(10),
        ClientAuthenticationOptions = new SslClientAuthenticationOptions
        {
            TargetHost = "example.test",
            RemoteCertificateValidationCallback = QuicTestCertificates.Accept,
        },
    };

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
