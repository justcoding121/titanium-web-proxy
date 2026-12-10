#pragma warning disable CA1416 // QuicStreamType is the BCL name. This sample does not start the platform QUIC stack.
using System;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Titanium.Quic;

namespace QuicEcho;

/// <summary>Echoes two bytes on one loopback managed QUIC stream.</summary>
public static class Program
{
    /// <summary>Returns zero when the client reads the same two bytes it wrote.</summary>
    /// <returns>Zero on a matching echo.</returns>
    public static async Task<int> Main()
    {
        using X509Certificate2 certificate = Certificate();
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            AllowManagedStackUnderFips = true,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                AllowManagedStackUnderFips = true,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                },
            }),
        }).ConfigureAwait(false);
        Task<ManagedQuicConnection> accepted = listener.AcceptConnectionAsync().AsTask();
        await using ManagedQuicConnection client = await ManagedQuicConnection.ConnectAsync(new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            AllowManagedStackUnderFips = true,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = (_, presented, _, errors) =>
                    AcceptLoopbackCertificate(presented, errors, certificate),
            },
        }).ConfigureAwait(false);
        await using ManagedQuicConnection server = await accepted.ConfigureAwait(false);
        ManagedQuicStream outbound = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional).ConfigureAwait(false);
        ManagedQuicStream inbound = await server.AcceptInboundStreamAsync().ConfigureAwait(false);
        byte[] payload = [0x6F, 0x6B];
        await outbound.WriteAsync(payload).ConfigureAwait(false);
        var echoed = new byte[2];
        int read = 0;
        while (read < echoed.Length)
        {
            int count = await inbound.ReadAsync(echoed.AsMemory(read)).ConfigureAwait(false);
            if (count == 0)
            {
                return 1;
            }

            read += count;
        }

        await inbound.WriteAsync(echoed).ConfigureAwait(false);
        var roundTrip = new byte[2];
        read = 0;
        while (read < roundTrip.Length)
        {
            int count = await outbound.ReadAsync(roundTrip.AsMemory(read)).ConfigureAwait(false);
            if (count == 0)
            {
                return 1;
            }

            read += count;
        }

        bool match = roundTrip[0] == payload[0] && roundTrip[1] == payload[1];
        Console.WriteLine(match ? "ok" : "mismatch");
        await client.CloseAsync(0).ConfigureAwait(false);
        await server.CloseAsync(0).ConfigureAwait(false);
        return match ? 0 : 1;
    }

    /// <summary>
    /// Accepts the system verdict, or the self-signed certificate this sample just created for loopback.
    /// Any other certificate is rejected.
    /// </summary>
    private static bool AcceptLoopbackCertificate(X509Certificate? presented, SslPolicyErrors errors, X509Certificate2 expected) =>
        errors == SslPolicyErrors.None
        || (presented != null
            && string.Equals(presented.GetCertHashString(), expected.GetCertHashString(), StringComparison.OrdinalIgnoreCase));

    private static X509Certificate2 Certificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        X509KeyStorageFlags flags = X509KeyStorageFlags.Exportable;
        if (OperatingSystem.IsWindows())
        {
            flags |= X509KeyStorageFlags.EphemeralKeySet;
        }

        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, flags);
    }
}
