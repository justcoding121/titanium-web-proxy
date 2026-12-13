using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Web.Proxy.IntegrationTests.Helpers;

/// <summary>
///     A minimal raw TLS/HTTP-1.1 origin that answers every request with one configurable status and header
///     set. Used to stand in for an origin whose HTTP/1.1 reply is all a test needs to control, without a
///     real HTTP/2 stack in the way.
///     <para>Binds <see cref="IPAddress.Loopback" /> only, so the suite never raises a firewall prompt.</para>
/// </summary>
internal sealed class ScriptedHttp11OriginServer : IDisposable
{
    private readonly TcpListener listener;
    private readonly X509Certificate2 certificate;
    private readonly int statusCode;
    private readonly string reasonPhrase;
    private readonly (string Name, string Value)[] responseHeaders;
    private readonly string body;
    private readonly Task acceptLoop;
    private int disposed;

    internal ScriptedHttp11OriginServer(X509Certificate2 certificate, int statusCode, string reasonPhrase,
        string body, params (string Name, string Value)[] responseHeaders)
    {
        this.certificate = certificate;
        this.statusCode = statusCode;
        this.reasonPhrase = reasonPhrase;
        this.body = body;
        this.responseHeaders = responseHeaders;

        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        acceptLoop = AcceptLoopAsync();
    }

    internal string Url => $"https://localhost:{Port}/";

    internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    private async Task AcceptLoopAsync()
    {
        while (Volatile.Read(ref disposed) == 0)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            await using var ssl = new SslStream(client.GetStream(), false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                EnabledSslProtocols = SslProtocols.None
            }).ConfigureAwait(false);

            using var reader = new System.IO.StreamReader(ssl, Encoding.ASCII, false, 4096, leaveOpen: true);
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false)))
            {
                // Drain request headers; this origin answers every request the same way.
            }

            var payload = Encoding.ASCII.GetBytes(body);
            var builder = new StringBuilder()
                .Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reasonPhrase).Append("\r\n")
                .Append("Content-Length: ").Append(payload.Length).Append("\r\n")
                .Append("Connection: close\r\n");

            foreach (var (name, value) in responseHeaders)
                builder.Append(name).Append(": ").Append(value).Append("\r\n");

            builder.Append("\r\n");

            await ssl.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString())).ConfigureAwait(false);
            await ssl.WriteAsync(payload).ConfigureAwait(false);
            await ssl.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort test double; the test's own assertions surface any real failure.
        }
        finally
        {
            client.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        listener.Stop();
        try
        {
            acceptLoop.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The listener was stopped mid-accept; nothing to report.
        }
    }
}
