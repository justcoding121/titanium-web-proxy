using System;
using System.IO;
using System.Net.Security;
using Titanium.Tls;
using Titanium.Web.Proxy.Exceptions;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.WebTransport;

/// <summary>Opens an HTTP/1.1 WebTransport upgrade to a pinned origin and copies capsule bytes.</summary>
internal static class WebTransportOrigin
{
    public static async Task<WebTransportOriginSession?> OpenHttp11Async(
        string host, int port, bool https, string path, CancellationToken cancellationToken, bool useManagedTls = false, TlsStreamOptions? tlsOptions = null,
        TimeSpan? connectTimeout = null)
    {
        if (HttpHeaderHasDelimiter(path) || HttpHeaderHasDelimiter(host))
        {
            return null;
        }

        var tcp = new TcpClient();
        try
        {
            using (var connectBudget = new ConnectHandshakeBudget(cancellationToken, connectTimeout))
            {
                await tcp.ConnectAsync(host, port, connectBudget.Token).ConfigureAwait(false);
            }

            Stream stream = tcp.GetStream();
            if (https)
            {
                stream = await AuthenticateOriginAsync(tcp, stream, useManagedTls,
                    new OriginTlsTarget(host, port, tlsOptions, connectTimeout), cancellationToken).ConfigureAwait(false);
            }

            var request = Encoding.ASCII.GetBytes(
                $"GET {path} HTTP/1.1\r\nHost: {host}:{port}\r\nConnection: Upgrade\r\nUpgrade: webtransport\r\nCapsule-Protocol: ?1\r\n\r\n");
            await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            if (!await ReadSwitchingProtocolsAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                tcp.Dispose();
                return null;
            }

            return new WebTransportOriginSession(tcp, stream);
        }
        catch (ProxyTimeoutException ex) when (ex.Kind == ProxyTimeoutKind.Connect)
        {
            tcp.Dispose();
            throw;
        }
        catch (Exception)
        {
            tcp.Dispose();
            return null;
        }
    }

    public static async Task RelayAsync(
        ChannelReader<ReadOnlyMemory<byte>> inbound, Stream origin, Stream clientBody, CancellationToken cancellationToken)
    {
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var toOrigin = PumpChannelAsync(inbound, origin, relay.Token);
        var toClient = PumpStreamAsync(origin, clientBody, relay.Token);
        await Task.WhenAny(toOrigin, toClient).ConfigureAwait(false);
        await relay.CancelAsync().ConfigureAwait(false);
        try
        {
            origin.Close();
        }
        catch (Exception)
        {
            // Closing unblocks the other direction.
        }

        await Task.WhenAll(
            toOrigin.ContinueWith(static _ => { }, TaskScheduler.Default),
            toClient.ContinueWith(static _ => { }, TaskScheduler.Default)).ConfigureAwait(false);
    }

    private static async Task PumpChannelAsync(ChannelReader<ReadOnlyMemory<byte>> inbound, Stream origin, CancellationToken cancellationToken)
    {
        await foreach (var chunk in inbound.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (chunk.Length == 0)
            {
                continue;
            }

            await origin.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task PumpStreamAsync(Stream origin, Stream clientBody, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        while (!cancellationToken.IsCancellationRequested)
        {
            var read = await origin.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            await clientBody.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> ReadSwitchingProtocolsAsync(Stream stream, CancellationToken cancellationToken)
    {
        var status = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
        if (status is null || !status.Contains(" 101 ", StringComparison.Ordinal))
        {
            return false;
        }

        while (true)
        {
            var line = await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                return false;
            }

            if (line.Length == 0)
            {
                return true;
            }
        }
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var one = new byte[1];
        while (builder.Length < 8192)
        {
            var read = await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return builder.Length == 0 ? null : builder.ToString();
            }

            if (one[0] == (byte)'\n')
            {
                if (builder.Length > 0 && builder[^1] == '\r')
                {
                    builder.Length--;
                }

                return builder.ToString();
            }

            builder.Append((char)one[0]);
        }

        return null;
    }

    private readonly record struct OriginTlsTarget(string Host, int Port, TlsStreamOptions? TlsOptions, TimeSpan? ConnectTimeout);

    private static async Task<Stream> AuthenticateOriginAsync(
        TcpClient tcp, Stream inner, bool useManagedTls, OriginTlsTarget target, CancellationToken cancellationToken)
    {
        var effectiveTimeout = ConnectHandshakeBudget.FormatTimeout(target.ConnectTimeout);
        using var handshakeBudget = new ConnectHandshakeBudget(cancellationToken, target.ConnectTimeout);
        Stream stream = useManagedTls
            ? new TlsStream(inner, leaveInnerStreamOpen: false, target.TlsOptions)
            : new SslStream(inner, leaveInnerStreamOpen: false);

        await ConnectHandshakeBudget.AwaitHandshakeAsync(
            AuthenticateAsync(stream, target.Host, handshakeBudget.Token),
            handshakeBudget,
            () =>
            {
                DisposeQuietly(stream);
                DisposeQuietly(tcp);
            },
            target.Host, target.Port, target.ConnectTimeout, effectiveTimeout).ConfigureAwait(false);
        return stream;
    }

    private static Task AuthenticateAsync(Stream stream, string host, CancellationToken cancellationToken)
    {
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = host,
            EnabledSslProtocols = SslProtocols.None,
            CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
        };
        return stream is TlsStream managed
            ? managed.AuthenticateAsClientAsync(options, cancellationToken)
            : ((SslStream)stream).AuthenticateAsClientAsync(options, cancellationToken);
    }

    private static void DisposeQuietly(IDisposable disposable)
    {
        try
        {
            disposable.Dispose();
        }
        catch (Exception)
        {
            // Best-effort cleanup during a failed origin handshake; nothing remains to recover.
        }
    }

    private static bool HttpHeaderHasDelimiter(string value) =>
        value.Contains('\r') || value.Contains('\n') || value.Contains('\0');
}

internal sealed class WebTransportOriginSession : IAsyncDisposable
{
    private readonly TcpClient client;

    public WebTransportOriginSession(TcpClient client, Stream stream)
    {
        this.client = client;
        Stream = stream;
    }

    public Stream Stream { get; }

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync().ConfigureAwait(false);
        client.Dispose();
    }
}
