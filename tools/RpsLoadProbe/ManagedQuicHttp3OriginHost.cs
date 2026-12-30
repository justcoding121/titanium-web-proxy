#pragma warning disable CA1416

using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Titanium.Quic;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Loopback HTTP/3 origin over the managed QUIC listener. Used by the origin-direct
/// client-handler arms so Windows never starts an MsQuic <c>QuicListener</c>.
/// </summary>
internal sealed class ManagedQuicHttp3OriginHost : IAsyncDisposable
{
    private readonly X509Certificate2 certificate;
    private readonly ManagedQuicListener listener;
    private readonly CancellationTokenSource cts = new();
    private readonly byte[] responseBody;

    public ManagedQuicHttp3OriginHost(int responseBytes = 0)
    {
        responseBody = OriginServer.BuildResponseBody(
            responseBytes > 0 ? responseBytes : WorkloadOptions.TinyJsonBytes);
        certificate = LoopbackCertificateAuthority.ServerCertificate;
        listener = ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
            {
                IdleTimeout = TimeSpan.FromSeconds(60),
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ApplicationProtocols = [SslApplicationProtocol.Http3],
                    EnabledSslProtocols = SslProtocols.Tls13
                }
            })
        }).AsTask().GetAwaiter().GetResult();
        _ = AcceptLoopAsync();
    }

    public int Port => listener.LocalEndPoint.Port;

    private async Task AcceptLoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            ManagedQuicConnection connection;
            try
            {
                connection = await listener.AcceptConnectionAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => HandleConnectionAsync(connection));
        }
    }

    private async Task HandleConnectionAsync(ManagedQuicConnection connection)
    {
        await using (connection)
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var stream = await connection.AcceptPeerInitiatedStreamAsync(cts.Token).ConfigureAwait(false);
                    if (stream.Type == QuicStreamType.Unidirectional)
                        _ = DrainAsync(stream);
                    else
                        _ = HandleRequestStreamAsync(stream);
                }
            }
            catch
            {
                // Connection closed.
            }
        }
    }

    private async Task DrainAsync(ManagedQuicStream stream)
    {
        await using (stream)
        {
            var buffer = new byte[4096];
            try
            {
                while (!cts.IsCancellationRequested && await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false) > 0)
                {
                }
            }
            catch
            {
                // Stream or connection ended.
            }
        }
    }

    private async Task HandleRequestStreamAsync(ManagedQuicStream stream)
    {
        await using (stream)
        {
            try
            {
                while (true)
                {
                    var frame = await Http3Frame.ReadAsync(stream, maxPayloadBytes: 64 * 1024, cts.Token)
                        .ConfigureAwait(false);
                    if (frame is null)
                        break;
                    frame.ReturnPayload();
                }

                var responseHeaders = QpackEncoder.Encode(
                [
                    (":status", "200"),
                    ("content-type", "application/octet-stream"),
                    ("content-length", responseBody.Length.ToString())
                ]);
                await Http3Frame.WriteHeadersAndDataAsync(stream, responseHeaders, responseBody, cts.Token,
                    completeWrites: true).ConfigureAwait(false);
            }
            catch
            {
                // Request stream aborted or connection closed.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await cts.CancelAsync().ConfigureAwait(false);
        await listener.DisposeAsync().ConfigureAwait(false);
        cts.Dispose();
        certificate.Dispose();
    }
}
