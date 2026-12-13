#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Quic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Network.Quic;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Masque;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Http3;

internal static partial class Http3RequestStream
{
    /// <summary>
    ///     CONNECT-UDP on the HTTP/3 request stream. When both peers negotiated
    ///     <c>SETTINGS_H3_DATAGRAM</c> and the QUIC connection has a datagram limit, UDP rides
    ///     RFC 9297 datagrams. Otherwise capsules stay on this request stream.
    /// </summary>
    private static async Task RunHttp3ConnectUdpAsync(Http3QuicStream stream, SessionEventArgs session,
        QpackContext? qpackContext, IHttp3QuicConnection quic, Http3DatagramRelay? datagrams,
        CancellationToken cancellationToken)
    {
        var server = session.Server;
        var admission = await server.TryOpenConnectUdpAsync(session, cancellationToken).ConfigureAwait(false);
        if (admission is null)
        {
            stream.Abort(QuicAbortDirection.Read, (long)Http3ErrorCode.RequestCancelled);
            await SendResponseAsync(stream, session.HttpClient.Response, qpackContext, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        Http3QuicDatagramChannel? quicChannel = null;
        try
        {
            if (datagrams is not null && quic.SupportsDatagrams)
            {
                await datagrams.WaitForPeerSettingsAsync(cancellationToken).ConfigureAwait(false);
                if (datagrams.UseQuicDatagrams)
                {
                    quicChannel = datagrams.Open(stream.Id);
                }
            }
        }
        catch
        {
            admission.Release();
            throw;
        }

        var inbound = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        var pump = quicChannel is null
            ? PumpRequestCapsulesAsync(stream, inbound.Writer, server, session, cancellationToken)
            : DrainIgnoredRequestAsync(stream, server, session, cancellationToken);
        var response = new Response
        {
            HttpVersion = HttpHeader.Version30,
            StatusCode = 200,
            StatusDescription = "OK",
        };
        response.Headers.AddHeader("capsule-protocol", "?1");
        session.RespondStreaming(response, async (body, token) =>
        {
            try
            {
                await MasqueTunnel.RelayAsync(admission.Host, inbound.Reader, new FlushingWriteStream(body),
                    admission.Open.Socket, server.Logger, token, admission.Quic, quicChannel).ConfigureAwait(false);
            }
            finally
            {
                if (quicChannel is not null)
                {
                    datagrams!.Close(stream.Id);
                }

                inbound.Writer.TryComplete();
                admission.Release();
            }
        });

        try
        {
            await SendResponseAsync(stream, session.HttpClient.Response, qpackContext, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            inbound.Writer.TryComplete();
            admission.Release();
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The request stream closed while the relay was finishing.
            }
        }
    }

    private static Task DrainIgnoredRequestAsync(Http3QuicStream stream, ProxyServer server, SessionEventArgs session,
        CancellationToken cancellationToken) =>
        StreamRequestBodyToWriteAsync(stream, static (_, _) => ValueTask.CompletedTask, server, session, cancellationToken);

    private static async Task PumpRequestCapsulesAsync(Http3QuicStream stream,
        ChannelWriter<ReadOnlyMemory<byte>> writer, ProxyServer server, SessionEventArgs session,
        CancellationToken cancellationToken)
    {
        try
        {
            await StreamRequestBodyToWriteAsync(stream, (data, token) =>
            {
                var copy = data.ToArray();
                return writer.WriteAsync(copy, token);
            }, server, session, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writer.TryComplete();
        }
    }

    internal static bool DeclaresDecompressibleBody(ProxyServer server,
        List<(string Name, string Value)> headers)
    {
        if (server.RequestDecompressionPolicy is null)
            return false;

        foreach (var (name, value) in headers)
        {
            if (!name.Equals("content-encoding", StringComparison.OrdinalIgnoreCase))
                continue;

            var coding = value.Trim();
            if (coding.Equals("gzip", StringComparison.OrdinalIgnoreCase)
                || coding.Equals("x-gzip", StringComparison.OrdinalIgnoreCase)
                || coding.Equals("br", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Flushes each capsule so the client can read it before the relay ends.</summary>
    private sealed class FlushingWriteStream : Stream
    {
        private readonly Stream inner;

        internal FlushingWriteStream(Stream inner) => this.inner = inner;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
