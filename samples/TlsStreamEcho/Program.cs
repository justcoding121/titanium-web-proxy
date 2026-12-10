using System;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Titanium.Tls;

namespace TlsStreamEcho;

/// <summary>Echoes two bytes between a loopback <see cref="TlsStream"/> client and server.</summary>
public static class Program
{
    /// <summary>Returns zero when the client reads the same two bytes it wrote.</summary>
    /// <returns>Zero on a matching echo.</returns>
    public static async Task<int> Main()
    {
        using X509Certificate2 certificate = Certificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<TcpClient> accepted = listener.AcceptTcpClientAsync();
        using var clientTcp = new TcpClient();
        await clientTcp.ConnectAsync((IPEndPoint)listener.LocalEndpoint!).ConfigureAwait(false);
        using TcpClient serverTcp = await accepted.ConfigureAwait(false);
        await using var server = new TlsStream(serverTcp.GetStream(), Options());
        await using var client = new TlsStream(clientTcp.GetStream(), Options());
        Task serverAuth = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13,
        });
        Task clientAuth = client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13,
            RemoteCertificateValidationCallback = (_, presented, _, errors) =>
                AcceptLoopbackCertificate(presented, errors, certificate),
        });
        await Task.WhenAll(serverAuth, clientAuth).ConfigureAwait(false);
        byte[] payload = [0x6F, 0x6B];
        await client.WriteAsync(payload).ConfigureAwait(false);
        var echoed = new byte[2];
        int read = 0;
        while (read < echoed.Length)
        {
            int count = await server.ReadAsync(echoed.AsMemory(read)).ConfigureAwait(false);
            if (count == 0)
            {
                return 1;
            }

            read += count;
        }

        await server.WriteAsync(echoed).ConfigureAwait(false);
        var roundTrip = new byte[2];
        read = 0;
        while (read < roundTrip.Length)
        {
            int count = await client.ReadAsync(roundTrip.AsMemory(read)).ConfigureAwait(false);
            if (count == 0)
            {
                return 1;
            }

            read += count;
        }

        listener.Stop();
        bool match = roundTrip[0] == payload[0] && roundTrip[1] == payload[1];
        Console.WriteLine(match ? "ok" : "mismatch");
        return match ? 0 : 1;
    }

    private static TlsStreamOptions Options() => new() { AllowManagedStackUnderFips = true };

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
