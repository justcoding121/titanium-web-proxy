using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Titanium.Tls;

if (args.Length != 2 || args[0] != "127.0.0.1" || !int.TryParse(args[1], out int port) || port < 0)
{
    Console.Error.WriteLine("usage: TlsProbe 127.0.0.1 <port>");
    return 2;
}

using X509Certificate2 certificate = Certificate();
using var listener = new TcpListener(IPAddress.Loopback, port);
listener.Start();
Console.WriteLine("port=" + ((IPEndPoint)listener.LocalEndpoint).Port);
Console.Out.Flush();
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};

while (!stop.IsCancellationRequested)
{
    TcpClient tcp;
    try
    {
        tcp = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        break;
    }

    await ServeAsync(tcp, certificate).ConfigureAwait(false);
}

return 0;

static async Task ServeAsync(TcpClient tcp, X509Certificate2 certificate)
{
    using var _ = tcp;
    try
    {
        NetworkStream raw = tcp.GetStream();
        var header = new byte[5];
        int got = await raw.ReadAsync(header).ConfigureAwait(false);
        Console.Error.WriteLine("first=" + Convert.ToHexString(header.AsSpan(0, got)));
        await using var stream = new TlsStream(new PrefixStream(raw, header.AsSpan(0, got).ToArray()), new TlsStreamOptions { AllowManagedStackUnderFips = true });
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13,
        }).ConfigureAwait(false);
        var buffer = new byte[4096];
        while (true)
        {
            int count = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            await stream.WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
    }
}

static X509Certificate2 Certificate()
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

sealed class PrefixStream : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _prefix;
    private int _used;

    public PrefixStream(Stream inner, byte[] prefix)
    {
        _inner = inner;
        _prefix = prefix;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _inner.Flush();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_used < _prefix.Length)
        {
            int countFromPrefix = Math.Min(count, _prefix.Length - _used);
            Buffer.BlockCopy(_prefix, _used, buffer, offset, countFromPrefix);
            _used += countFromPrefix;
            return countFromPrefix;
        }

        return _inner.Read(buffer, offset, count);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_used < _prefix.Length)
        {
            int countFromPrefix = Math.Min(buffer.Length, _prefix.Length - _used);
            _prefix.AsSpan(_used, countFromPrefix).CopyTo(buffer.Span);
            _used += countFromPrefix;
            return countFromPrefix;
        }

        return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }
}
