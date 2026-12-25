#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography.X509Certificates;
using Titanium.Web.Proxy.IntegrationTests.Setup;

namespace Titanium.Web.Proxy.IntegrationTests.Helpers;

/// <summary>
///     A TLS-wrapped upstream HTTP proxy for <c>ExternalProxyType.Https</c> coverage.
///     <para>
///         It requires a completed TLS handshake before it reads a single request byte, so a test that
///         observes a recorded <c>CONNECT</c> proves Titanium established TLS to the proxy *before*
///         sending <c>Proxy-Authorization</c> — the property that makes this proxy type worth having.
///     </para>
/// </summary>
internal sealed class FakeTlsUpstreamProxy : IDisposable
{
    private readonly CancellationTokenSource cancellationTokenSource = new();
    private readonly ConcurrentBag<Task> clientTasks = new();
    private readonly TcpListener listener;
    private readonly X509Certificate2 certificate;
    private readonly int httpsTargetPort;
    private readonly Task acceptTask;
    private readonly string? expectedBasicCredentials;

    /// <param name="httpsTargetPort">Origin port a successful <c>CONNECT</c> is tunnelled to.</param>
    /// <param name="requireBasicAuth">
    ///     When set, the first request without matching <c>Proxy-Authorization: Basic …</c> gets a 407.
    /// </param>
    internal FakeTlsUpstreamProxy(int httpsTargetPort, string? requireBasicAuth = null)
    {
        this.httpsTargetPort = httpsTargetPort;
        expectedBasicCredentials = requireBasicAuth;
        certificate = TestCertificateAuthority.ServerCertificate;

        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        acceptTask = AcceptClientsAsync();
    }

    internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// <summary>Every <c>Proxy-Authorization</c> value received, in order (empty string when absent).</summary>
    internal ConcurrentQueue<string> ProxyAuthorizationValues { get; } = new();

    /// <summary>True once at least one client completed the TLS handshake with this proxy.</summary>
    internal bool SawTlsHandshake => Volatile.Read(ref tlsHandshakes) > 0;

    private int tlsHandshakes;

    public void Dispose()
    {
        cancellationTokenSource.Cancel();
        listener.Stop();

        try
        {
            acceptTask.GetAwaiter().GetResult();
            Task.WaitAll(clientTasks.ToArray(), TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
        }
        catch (AggregateException)
        {
        }

        cancellationTokenSource.Dispose();
        certificate.Dispose();
    }

    private async Task AcceptClientsAsync()
    {
        while (!cancellationTokenSource.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cancellationTokenSource.Token);
                clientTasks.Add(HandleClientAsync(client, cancellationTokenSource.Token));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException) when (cancellationTokenSource.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            try
            {
                // No ALPN: an HTTPS upstream proxy is a plain TLS-wrapped HTTP/1.1 endpoint.
                await ssl.AuthenticateAsServerAsync(certificate, false, false);

                // A broken TLS session must not be recorded as a proxy request, so the counter is bumped
                // only after the handshake completes.
                Interlocked.Increment(ref tlsHandshakes);
            }
            catch (Exception)
            {
                return;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                var requestHeaders = await ReadHeadersAsync(ssl, cancellationToken);
                if (requestHeaders == null) return;

                var requestLine = requestHeaders.Split("\r\n", StringSplitOptions.None)[0];
                var proxyAuthorization = GetHeaderValue(requestHeaders, "Proxy-Authorization") ?? string.Empty;
                ProxyAuthorizationValues.Enqueue(proxyAuthorization);

                if (expectedBasicCredentials != null)
                {
                    var expected = "Basic " +
                                   Convert.ToBase64String(Encoding.UTF8.GetBytes(expectedBasicCredentials));

                    if (!proxyAuthorization.Equals(expected, StringComparison.Ordinal))
                    {
                        const string denyBody = "deny";
                        await WriteAsync(ssl,
                            "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                            "Proxy-Authenticate: Basic realm=\"tls-upstream\"\r\n" +
                            "Proxy-Connection: keep-alive\r\n" +
                            $"Content-Length: {denyBody.Length}\r\n\r\n{denyBody}",
                            cancellationToken);
                        continue;
                    }
                }

                if (requestLine.StartsWith("CONNECT ", StringComparison.OrdinalIgnoreCase))
                {
                    await TunnelHttpsAsync(ssl, cancellationToken);
                    return;
                }

                const string body = "tls upstream plain http";
                await WriteAsync(ssl,
                    $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}",
                    cancellationToken);
                return;
            }
        }
    }

    private async Task TunnelHttpsAsync(Stream proxyStream, CancellationToken cancellationToken)
    {
        using var target = new TcpClient();
        await target.ConnectAsync(IPAddress.Loopback, httpsTargetPort, cancellationToken);
        await WriteAsync(proxyStream, "HTTP/1.1 200 Connection Established\r\n\r\n", cancellationToken);

        var targetStream = target.GetStream();
        using var tunnelCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var clientToTarget = proxyStream.CopyToAsync(targetStream, tunnelCancellation.Token);
        var targetToClient = targetStream.CopyToAsync(proxyStream, tunnelCancellation.Token);
        await Task.WhenAny(clientToTarget, targetToClient);
        await tunnelCancellation.CancelAsync();
        try
        {
            await Task.WhenAll(clientToTarget, targetToClient);
        }
        catch (OperationCanceledException) when (tunnelCancellation.IsCancellationRequested)
        {
            // The tunnel ended.
        }
        catch (IOException)
        {
            // The closed connection aborted the other direction.
        }
    }

    private static async Task<string?> ReadHeadersAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var value = new byte[1];
        var matched = 0;
        var terminator = new byte[] { 13, 10, 13, 10 };

        while (buffer.Length < 64 * 1024)
        {
            var read = await stream.ReadAsync(value, cancellationToken);
            if (read == 0) return null;

            buffer.WriteByte(value[0]);
            matched = value[0] == terminator[matched] ? matched + 1 : value[0] == terminator[0] ? 1 : 0;
            if (matched == terminator.Length)
                return Encoding.ASCII.GetString(buffer.ToArray());
        }

        throw new InvalidDataException("Proxy request headers exceeded the test limit.");
    }

    private static string? GetHeaderValue(string headers, string name)
    {
        var prefix = name + ":";
        return headers.Split("\r\n", StringSplitOptions.None)
            .FirstOrDefault(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            ?.Substring(prefix.Length).Trim();
    }

    private static Task WriteAsync(Stream stream, string value, CancellationToken cancellationToken)
    {
        return stream.WriteAsync(Encoding.ASCII.GetBytes(value), cancellationToken).AsTask();
    }
}
