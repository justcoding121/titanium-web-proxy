#pragma warning disable CA1416 // The tool names the BCL stream type. It does not open a platform listener.
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Titanium.Quic;

namespace QuicInterop;

static class InteropServer
{
    internal static async Task RunAsync(IPEndPoint endpoint, string www, Action<IPEndPoint> ready, CancellationToken cancellationToken)
    {
        using X509Certificate2 certificate = Certificate();
        string root = Path.GetFullPath(www);
        await using ManagedQuicListener listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = endpoint,
            AllowManagedStackUnderFips = true,
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                AllowManagedStackUnderFips = true,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = [new SslApplicationProtocol("hq-interop")],
                },
            }),
        }, cancellationToken).ConfigureAwait(false);
        ready(listener.LocalEndPoint);
        while (!cancellationToken.IsCancellationRequested)
        {
            ManagedQuicConnection connection;
            try
            {
                connection = await listener.AcceptConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
                break;
            }

            await ServeAsync(connection, root, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ServeAsync(ManagedQuicConnection connection, string root, CancellationToken cancellationToken)
    {
        await using ManagedQuicConnection server = connection;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ManagedQuicStream stream = await server.AcceptInboundStreamAsync(cancellationToken).ConfigureAwait(false);
                if (!await ReplyAsync(stream, root, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static async Task<bool> ReplyAsync(ManagedQuicStream stream, string root, CancellationToken cancellationToken)
    {
        var request = new byte[2048];
        int used = 0;
        int line = -1;
        while (line < 0 && used < request.Length)
        {
            int count = await stream.ReadAsync(request.AsMemory(used), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            used += count;
            line = request.AsSpan(0, used).IndexOf((byte)'\n');
        }

        if (used == 0)
        {
            return false;
        }

        if (line < 0 || !TryMap(root, request.AsSpan(0, line), out string file))
        {
            await stream.CompleteWritesAsync(cancellationToken).ConfigureAwait(false);
            Console.Error.WriteLine("rejected");
            return true;
        }

        await using FileStream body = File.OpenRead(file);
        var buffer = new byte[16384];
        while (true)
        {
            int count = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }

        await stream.CompleteWritesAsync(cancellationToken).ConfigureAwait(false);
        Console.Error.WriteLine("served " + Path.GetFileName(file));
        return true;
    }

    private static bool TryMap(string root, ReadOnlySpan<byte> line, out string file)
    {
        file = string.Empty;
        string text = System.Text.Encoding.ASCII.GetString(line).TrimEnd('\r');
        if (!text.StartsWith("GET ", StringComparison.Ordinal))
        {
            return false;
        }

        string path = text[4..].Split(' ')[0];
        if (path.Length == 0 || path[0] != '/' || path.Contains('\\') || path.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        string relative = path[1..].Replace('/', Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(Path.Combine(root, relative));
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            return false;
        }

        file = full;
        return true;
    }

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
