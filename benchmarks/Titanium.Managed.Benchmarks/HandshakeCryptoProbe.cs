using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Titanium.Tls;

namespace Titanium.Managed.Benchmarks;

/// <summary>
/// <c>probe handshake-crypto</c>: the individual cryptographic operations of one managed handshake, timed alone in a plain Release
/// console host. A handshake without a fingerprint profile does two X25519 public keys, two X25519 agreements, one ECDSA or RSA
/// signature on the server and one verification on the client. The signature and the verification go to the platform
/// (<see cref="ECDsa"/> or <see cref="RSA"/>); only X25519 is managed code. Diagnostic only: the harness certificate is not changed.
/// </summary>
internal static class HandshakeCryptoProbe
{
    public static void Run(string[] args)
    {
        int iterations = args.Length > 0 && int.TryParse(args[0], out int parsed) ? parsed : 2000;
        Console.WriteLine($"handshake-crypto os={Environment.OSVersion} arch={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} runtime={Environment.Version} MLKem.IsSupported={MLKem.IsSupported} iterations={iterations}");

        byte[] scalar = new byte[32];
        byte[] peer = new byte[32];
        byte[] pub = new byte[32];
        byte[] shared = new byte[32];
        new Random(7).NextBytes(scalar);
        X25519.PublicKey(scalar, peer);

        Time("x25519-public-key (fixed base)", iterations, () => X25519.PublicKey(scalar, pub));
        Time("x25519-scalar-mult (agreement)", iterations, () => X25519.TryAgree(scalar, peer, shared));

        foreach (bool rsa in new[] { false, true })
        {
            using X509Certificate2 certificate = rsa ? TlsBenchHarness.CreateRsa() : TlsBenchHarness.CreateEcdsa();
            byte[] content = new byte[130];
            new Random(3).NextBytes(content);
            if (!rsa)
            {
                using ECDsa key = certificate.GetECDsaPrivateKey()!;
                using ECDsa verify = certificate.GetECDsaPublicKey()!;
                byte[] signature = key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                Console.WriteLine($"handshake-crypto cert=ECDSA key-size={key.KeySize} impl={key.GetType().Name} sigalg={certificate.SignatureAlgorithm.FriendlyName}");
                Time("ecdsa-p256 sign", iterations, () => key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
                Time("ecdsa-p256 verify", iterations, () => verify.VerifyData(content, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
                Time("ecdsa-p256 GetECDsaPrivateKey (per call)", Math.Max(50, iterations / 20), () => { using ECDsa k = certificate.GetECDsaPrivateKey()!; });
                int signIterations = Math.Max(100, iterations / 4);
                using ECDsa generated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                Time($"ecdsa-p256 sign, ECDsa.Create(curve) [{generated.GetType().Name}]", signIterations, () => generated.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
                try
                {
                    ECParameters parameters = key.ExportParameters(includePrivateParameters: true);
                    using ECDsa reimported = ECDsa.Create(parameters);
                    Time($"ecdsa-p256 sign, re-imported parameters [{reimported.GetType().Name}]", signIterations, () => reimported.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
                    CryptographicOperations.ZeroMemory(parameters.D);
                }
                catch (CryptographicException exception)
                {
                    Console.WriteLine($"handshake-crypto key is not exportable: {exception.Message}");
                }

                Time("ecdsa-p256 sign, cert key, on a thread-pool thread", signIterations, () => System.Threading.Tasks.Task.Run(() => key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)).GetAwaiter().GetResult());
                Time("ecdsa-p256 sign, cert key, on a new thread each time", Math.Max(50, signIterations / 4), () =>
                {
                    var thread = new System.Threading.Thread(() => key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
                    thread.Start();
                    thread.Join();
                });
                Time("ecdsa-p256 ExportParameters(false), cert key", signIterations, () => key.ExportParameters(false));
                Time("ecdsa-p256 ExportParameters(false), generated", signIterations, () => generated.ExportParameters(false));
                byte[] hash = SHA256.HashData(content);
                Time("ecdsa-p256 SignHash, cert key", signIterations, () => key.SignHash(hash, DSASignatureFormat.Rfc3279DerSequence));
            }
            else
            {
                using RSA key = certificate.GetRSAPrivateKey()!;
                using RSA verify = certificate.GetRSAPublicKey()!;
                byte[] signature = key.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
                Console.WriteLine($"handshake-crypto cert=RSA key-size={key.KeySize} impl={key.GetType().Name}");
                Time("rsa-2048 pss sign", Math.Max(50, iterations / 4), () => key.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
                Time("rsa-2048 pss verify", iterations, () => verify.VerifyData(content, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
                try
                {
                    RSAParameters parameters = key.ExportParameters(includePrivateParameters: true);
                    using RSA reimported = RSA.Create(parameters);
                    Time($"rsa-2048 pss sign, re-imported parameters [{reimported.GetType().Name}]", Math.Max(50, iterations / 4), () => reimported.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
                }
                catch (CryptographicException exception)
                {
                    Console.WriteLine($"handshake-crypto key is not exportable: {exception.Message}");
                }
            }
        }

        using (X509Certificate2 listenerCertificate = TlsBenchHarness.CreateEcdsa())
        {
            Time("managed listener create+dispose (per handshake)", Math.Max(100, iterations / 4), () =>
            {
                Titanium.Quic.ManagedQuicListener listener = Titanium.Quic.ManagedQuicListener.ListenAsync(new Titanium.Quic.ManagedQuicListenerOptions
                {
                    ListenEndPoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
                    ConnectionOptionsCallback = (_, _, _) => System.Threading.Tasks.ValueTask.FromResult(new Titanium.Quic.ManagedQuicServerConnectionOptions
                    {
                        ServerAuthenticationOptions = QuicBenchHarness.ServerOptions(listenerCertificate),
                    }),
                }).AsTask().GetAwaiter().GetResult();
                listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
            });
        }

        if (QuicBenchHarness.PlatformListenerAllowed)
        {
            PrintPlatformNegotiation().GetAwaiter().GetResult();
        }

        byte[] ikm = new byte[32];
        byte[] salt = new byte[32];
        byte[] okm = new byte[32];
        Time("hkdf-extract+expand sha256 (platform)", iterations, () => { byte[] prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt); HKDF.Expand(HashAlgorithmName.SHA256, prk, okm, ikm); });
        byte[] data = new byte[1200];
        Time("sha256 1200 bytes (platform)", iterations, () => SHA256.HashData(data));
        Time("aesgcm new+encrypt 1200 (platform)", iterations, () =>
        {
            using var gcm = new AesGcm(new byte[16], 16);
            byte[] ct = new byte[1200];
            byte[] tag = new byte[16];
            gcm.Encrypt(new byte[12], data, ct, tag);
        });
    }

#pragma warning disable CA1416 // The platform stack is an optional peer, started only when the listener flag is set.
    private static async System.Threading.Tasks.Task PrintPlatformNegotiation()
    {
        if (!System.Net.Quic.QuicListener.IsSupported)
        {
            Console.WriteLine("handshake-crypto platform QUIC is not supported on this machine.");
            return;
        }

        using X509Certificate2 certificate = TlsBenchHarness.CreateEcdsa();
        await using System.Net.Quic.QuicListener listener = await System.Net.Quic.QuicListener.ListenAsync(new System.Net.Quic.QuicListenerOptions
        {
            ListenEndPoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
            ApplicationProtocols = new System.Collections.Generic.List<System.Net.Security.SslApplicationProtocol> { QuicBenchHarness.Protocol },
            ConnectionOptionsCallback = (_, _, _) => System.Threading.Tasks.ValueTask.FromResult(new System.Net.Quic.QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 0,
                DefaultStreamErrorCode = 0,
                ServerAuthenticationOptions = QuicBenchHarness.ServerOptions(certificate),
            }),
        }).ConfigureAwait(false);
        System.Threading.Tasks.Task<System.Net.Quic.QuicConnection> accepted = listener.AcceptConnectionAsync().AsTask();
        await using System.Net.Quic.QuicConnection client = await System.Net.Quic.QuicConnection.ConnectAsync(new System.Net.Quic.QuicClientConnectionOptions
        {
            RemoteEndPoint = listener.LocalEndPoint,
            DefaultCloseErrorCode = 0,
            DefaultStreamErrorCode = 0,
            ClientAuthenticationOptions = QuicBenchHarness.ClientOptions(),
        }).ConfigureAwait(false);
        await using System.Net.Quic.QuicConnection server = await accepted.ConfigureAwait(false);
        Console.WriteLine($"handshake-crypto platform-arm client-cipher={client.NegotiatedCipherSuite} server-cipher={server.NegotiatedCipherSuite} alpn={client.NegotiatedApplicationProtocol} msquic={System.Net.Quic.QuicConnection.IsSupported}");
        X509Certificate2? remote = client.RemoteCertificate is null ? null : new X509Certificate2(client.RemoteCertificate);
        Console.WriteLine($"handshake-crypto platform-arm server-certificate key={remote?.PublicKey.Oid.FriendlyName} sigalg={remote?.SignatureAlgorithm.FriendlyName}");
    }
#pragma warning restore CA1416

    private static void Time(string name, int iterations, Action action)
    {
        for (int i = 0; i < Math.Min(iterations, 200); i++)
        {
            action();
        }

        var watch = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            action();
        }

        watch.Stop();
        Console.WriteLine($"handshake-crypto {name,-44} {watch.Elapsed.TotalMicroseconds / iterations,10:F2} us/op");
    }
}
