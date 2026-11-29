#pragma warning disable CA1416 // The probe names the BCL stream type. It does not open a platform listener.
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Titanium.Http3;
using Titanium.Quic;

namespace H3Probe;

static class Probe
{
    // QPACK header block for :status 200 (static index 25): Required Insert Count 0, Delta Base 0, indexed static field.
    internal static ReadOnlyMemory<byte> HeadersFrame { get; } = new byte[] { 0x01, 0x03, 0x00, 0x00, 0xD9 };

    private static ReadOnlyMemory<byte> DataFrame { get; } = new byte[] { 0x00, 0x02, (byte)'o', (byte)'k' };

    private static ReadOnlyMemory<byte> SettingsFrame { get; } = new byte[] { 0x04, 0x00 };

    internal static async Task RunAsync(IPEndPoint endpoint, Action<IPEndPoint> ready, CancellationToken cancellationToken)
    {
        using X509Certificate2 certificate = Certificate();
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
                    ApplicationProtocols = [new SslApplicationProtocol("h3")],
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

            await ServeAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task WriteControlAsync(ManagedQuicConnection connection, CancellationToken cancellationToken)
    {
        await OpenUniAsync(connection, Http3StreamType.Control, SettingsFrame, cancellationToken).ConfigureAwait(false);
        await OpenUniAsync(connection, Http3StreamType.QpackEncoder, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        await OpenUniAsync(connection, Http3StreamType.QpackDecoder, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ServeAsync(ManagedQuicConnection connection, CancellationToken cancellationToken)
    {
        await using ManagedQuicConnection server = connection;
        try
        {
            await WriteControlAsync(server, cancellationToken).ConfigureAwait(false);
            Task<ManagedQuicStream>? bidirectional = null;
            Task<ManagedQuicStream>? unidirectional = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                bidirectional ??= server.AcceptInboundStreamAsync(cancellationToken).AsTask();
                unidirectional ??= server.AcceptInboundUnidirectionalStreamAsync(cancellationToken).AsTask();
                Task finished = await Task.WhenAny(bidirectional, unidirectional).ConfigureAwait(false);
                if (finished == bidirectional)
                {
                    ManagedQuicStream stream = await bidirectional.ConfigureAwait(false);
                    bidirectional = null;
                    await ReplyAsync(stream, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    ManagedQuicStream stream = await unidirectional.ConfigureAwait(false);
                    unidirectional = null;
                    ulong? type = await Http3VarInt.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
                    Console.Error.WriteLine("uni=" + (type?.ToString() ?? "eof"));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static async Task ReplyAsync(ManagedQuicStream stream, CancellationToken cancellationToken)
    {
        bool headers = false;
        while (!headers)
        {
            ulong? type = await Http3VarInt.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
            ulong? length = type is null ? null : await Http3VarInt.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
            if (type is null || length is null)
            {
                return;
            }

            if (length > 65536)
            {
                Console.Error.WriteLine("frame=" + type + " length=" + length);
                return;
            }

            await DiscardAsync(stream, (int)length.Value, cancellationToken).ConfigureAwait(false);
            headers = type == Http3FrameType.Headers;
        }

        await stream.WriteAsync(HeadersFrame, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(DataFrame, cancellationToken).ConfigureAwait(false);
        await stream.CompleteWritesAsync(cancellationToken).ConfigureAwait(false);
        Console.Error.WriteLine("replied");
    }

    private static async Task DiscardAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Min(length, 8192)];
        int left = length;
        while (left > 0)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, left)), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return;
            }

            left -= count;
        }
    }

    private static async Task OpenUniAsync(ManagedQuicConnection connection, ulong type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        ManagedQuicStream stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken).ConfigureAwait(false);
        var typeBytes = new byte[8];
        int written = Http3VarInt.Write(typeBytes, type);
        await stream.WriteAsync(typeBytes.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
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
