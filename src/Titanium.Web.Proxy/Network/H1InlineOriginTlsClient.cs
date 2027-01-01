using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     Starts a non-blocking origin TCP connect on either inline host, so the shard never parks in the kernel
///     waiting for a SYN to complete.
/// </summary>
internal static class H1InlineOriginConnect
{
    internal static bool TryStart(TransparentBaseProxyEndPoint endpoint, out int descriptor, out bool connected)
    {
        descriptor = -1;
        connected = false;
        if (endpoint.ForwardHost is not { Length: > 0 } host
            || !IPAddress.TryParse(host, out IPAddress? address)
            || address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var port = endpoint.ForwardPort ?? 443;
        var socket = OperatingSystem.IsMacOS()
            ? MacKqueueInterop.Socket(MacKqueueInterop.AfInet, MacKqueueInterop.SockStream, 0)
            : H1InlineNative.Socket(H1InlineNative.AfInet, H1InlineNative.SockStream, 0);
        if (socket < 0)
        {
            return false;
        }

        Span<byte> raw = stackalloc byte[16];
        if (OperatingSystem.IsMacOS())
        {
            MacKqueueInterop.WriteAddress(raw, address, port);
            MacKqueueInterop.SetSocketOption(socket, MacKqueueInterop.SolSocket, MacKqueueInterop.SoNoSigPipe, 1);
            MacKqueueInterop.PrepareDescriptor(socket);
            if (MacKqueueInterop.Connect(socket, ref raw[0], MacKqueueInterop.SockAddrInBytes) == 0)
            {
                descriptor = socket;
                connected = true;
                return true;
            }

            var error = Marshal.GetLastPInvokeError();
            if (error != MacKqueueInterop.EInProgress && error != MacKqueueInterop.EAlready)
            {
                MacKqueueInterop.Close(socket);
                return false;
            }
        }
        else
        {
            H1InlineNative.WriteAddress(raw, address, port);
            H1InlineNative.PrepareDescriptor(socket);
            if (H1InlineNative.Connect(socket, raw, H1InlineNative.SockAddrInBytes) == 0)
            {
                descriptor = socket;
                connected = true;
                return true;
            }

            var error = Marshal.GetLastPInvokeError();
            if (error != H1InlineNative.EinProgress && error != H1InlineNative.EAlready)
            {
                LinuxEpollNative.Close(socket);
                return false;
            }
        }

        descriptor = socket;
        return true;
    }

    internal static int GetSocketError(int descriptor)
    {
        var error = 0;
        uint length = sizeof(int);
        if (OperatingSystem.IsMacOS())
        {
            return MacKqueueInterop.GetSockOpt(descriptor, MacKqueueInterop.SolSocket, MacKqueueInterop.SoError,
                ref error, ref length) == 0 ? error : -1;
        }

        return H1InlineNative.GetSockOpt(descriptor, H1InlineNative.SolSocket, H1InlineNative.SoError,
            ref error, ref length) == 0 ? error : -1;
    }
}

/// <summary>
///     Stream buffer between the managed TLS handshake and a non-blocking origin socket on the shard thread.
///     Writes are collected for the shard to flush; reads only take bytes the shard has received. Nothing in
///     this type ever blocks or touches a pool thread.
/// </summary>
internal sealed class H1InlineHandshakeTransport : Stream, ITlsHandshakeReadSource
{
    private const int InitialOutputBytes = 4096;
    private const int MaxBufferBytes = 65536;

    private byte[] _output = ArrayPool<byte>.Shared.Rent(InitialOutputBytes);
    private int _outputOffset;
    private int _outputLength;
    private byte[]? _input;
    private int _inputOffset;
    private int _inputLength;
    private bool _disposed;

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    internal bool HasPendingOutput => _outputOffset < _outputLength;

    internal ReadOnlySpan<byte> PendingOutput =>
        _output.AsSpan(_outputOffset, _outputLength - _outputOffset);

    internal void ConsumeOutput(int count)
    {
        _outputOffset += count;
        if (_outputOffset >= _outputLength)
        {
            _outputOffset = 0;
            _outputLength = 0;
        }
    }

    internal void AppendInput(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        if (data.Length > MaxBufferBytes)
        {
            throw new InvalidOperationException(
                "The origin handshake input exceeded the maximum buffer size.");
        }

        _input ??= ArrayPool<byte>.Shared.Rent(MaxBufferBytes);
        if (_inputLength + data.Length > _input.Length || _inputLength + data.Length > MaxBufferBytes)
        {
            if (_inputOffset > 0)
            {
                var remaining = _inputLength - _inputOffset;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(_input, _inputOffset, _input, 0, remaining);
                }

                _inputLength = remaining;
                _inputOffset = 0;
            }

            if (_inputLength + data.Length > MaxBufferBytes)
            {
                throw new InvalidOperationException(
                    "The origin handshake input exceeded the maximum buffer size.");
            }

            if (_inputLength + data.Length > _input.Length)
            {
                var grown = ArrayPool<byte>.Shared.Rent(MaxBufferBytes);
                Buffer.BlockCopy(_input, 0, grown, 0, _inputLength);
                ArrayPool<byte>.Shared.Return(_input);
                _input = grown;
            }
        }

        data.CopyTo(_input.AsSpan(_inputLength));
        _inputLength += data.Length;
    }

    public bool TryReadHandshakeInput(Span<byte> destination, out int count)
    {
        count = 0;
        if (_input is null || _inputOffset >= _inputLength)
        {
            return false;
        }

        count = Math.Min(destination.Length, _inputLength - _inputOffset);
        _input.AsSpan(_inputOffset, count).CopyTo(destination);
        _inputOffset += count;
        if (_inputOffset >= _inputLength)
        {
            _inputOffset = 0;
            _inputLength = 0;
        }

        return true;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (!TryReadHandshakeInput(buffer, out var count))
        {
            throw new EndOfStreamException("The handshake transport has no buffered input.");
        }

        return count;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        if (_outputLength + buffer.Length > _output.Length || _outputLength + buffer.Length > MaxBufferBytes)
        {
            if (_outputOffset > 0)
            {
                var remaining = _outputLength - _outputOffset;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(_output, _outputOffset, _output, 0, remaining);
                }

                _outputLength = remaining;
                _outputOffset = 0;
            }

            if (_outputLength + buffer.Length > MaxBufferBytes)
            {
                throw new InvalidOperationException(
                    "The origin handshake output exceeded the maximum buffer size.");
            }

            if (_outputLength + buffer.Length > _output.Length)
            {
                var grown = ArrayPool<byte>.Shared.Rent(
                    Math.Min(MaxBufferBytes, Math.Max(_output.Length * 2, _outputLength + buffer.Length)));
                Buffer.BlockCopy(_output, 0, grown, 0, _outputLength);
                ArrayPool<byte>.Shared.Return(_output);
                _output = grown;
            }
        }

        buffer.CopyTo(_output.AsSpan(_outputLength));
        _outputLength += buffer.Length;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ArrayPool<byte>.Shared.Return(_output);
        if (_input is not null)
        {
            ArrayPool<byte>.Shared.Return(_input);
            _input = null;
        }

        base.Dispose(disposing);
    }
}

/// <summary>
///     One on-shard origin TLS connect/handshake: the managed TLS stream and the non-blocking transport whose
///     bytes the shard flushes and reads through its readiness events. The shard thread owns every call.
/// </summary>
internal sealed class H1InlineOriginTlsClient : IDisposable
{
    private readonly H1InlineHandshakeTransport _transport = new();
    private readonly TlsStream _stream;
    private readonly CancellationTokenSource? _sessionCts;
    private readonly SessionEventArgs? _session;
    private readonly HttpClientStream? _placeholder;
    private readonly TcpClientConnection? _sessionClient;
    private bool _disposed;

    private H1InlineOriginTlsClient(ProxyServer server, string host, TransparentBaseProxyEndPoint endpoint, bool http2)
    {
        _stream = new TlsStream(_transport, leaveInnerStreamOpen: true, server.ManagedTlsOptions());
        if (server.HasServerCertificateValidationCallback || server.HasClientCertificateSelectionCallback)
        {
            _sessionCts = new CancellationTokenSource();
            _sessionClient = new InlineOriginSessionClientConnection(server);
            _placeholder = new HttpClientStream(server, _sessionClient, Stream.Null, server.BufferPool,
                CancellationToken.None, rentReadBuffer: false);
            _session = new SessionEventArgs(server, endpoint, _placeholder, null, _sessionCts) { IsFastPath = true };
        }

        var session = _session;
        var protocols = server.SupportedServerSslProtocols != SslProtocols.None
            ? server.SupportedServerSslProtocols
            : server.SupportedSslProtocols;
        var options = new SslClientAuthenticationOptions
        {
            ApplicationProtocols = http2 ? SslExtensions.Http2ProtocolAsList : SslExtensions.Http11ProtocolAsList,
            TargetHost = UpstreamTlsMaterial.For(session?.UpstreamHttpClient)?.ServerName ?? host,
            ClientCertificates = null,
            EnabledSslProtocols = ClusterSslProtocols(session, protocols),
            CertificateRevocationCheckMode = server.CheckCertificateRevocation,
            RemoteCertificateValidationCallback = (sender, certificate, chain, sslPolicyErrors) =>
                server.ValidateServerCertificate(sender, session, certificate, chain, sslPolicyErrors),
            LocalCertificateSelectionCallback = (sender, targetHost, localCertificates, remoteCertificate, acceptableIssuers) =>
                server.SelectClientCertificate(sender, session, targetHost, localCertificates, remoteCertificate, acceptableIssuers)!,
        };
        _stream.BeginClientHandshakeNonBlocking(options);
    }

    internal static H1InlineOriginTlsClient? TryCreate(ProxyServer server, string host,
        TransparentBaseProxyEndPoint endpoint, bool http2 = false)
    {
        try
        {
            return new H1InlineOriginTlsClient(server, host, endpoint, http2);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    internal Stream Stream => _stream;

    internal bool HasPendingOutput => _transport.HasPendingOutput;

    internal ReadOnlySpan<byte> PendingOutput => _transport.PendingOutput;

    internal void ConsumeOutput(int count) => _transport.ConsumeOutput(count);

    internal void AppendInput(ReadOnlySpan<byte> data) => _transport.AppendInput(data);

    internal bool Advance() => _stream.AdvanceClientHandshakeNonBlocking();

    internal TlsStreamDetach? TryDetach() => _stream.TryDetach();

    internal SslProtocols NegotiatedProtocol => _stream.SslProtocol;

    internal SslApplicationProtocol NegotiatedApplicationProtocol => _stream.NegotiatedApplicationProtocol;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();
        _transport.Dispose();
        // HttpClientStream and HttpStream override only Dispose(bool), not DisposeAsyncCore or DisposeAsync, so
        // Stream.DisposeAsync runs Dispose(true) synchronously and returns a completed ValueTask. The placeholder's
        // base stream is Stream.Null and rentReadBuffer is false, so nothing blocks or awaits on the shard thread.
        _placeholder?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _session?.Dispose();
        _sessionClient?.Dispose();
        _sessionCts?.Dispose();
    }

    private static SslProtocols ClusterSslProtocols(SessionEventArgs? session, SslProtocols fallback)
    {
        var text = session?.UpstreamHttpClient?.SslProtocols;
        if (string.IsNullOrEmpty(text) || !Enum.TryParse(text, out SslProtocols parsed) || parsed == SslProtocols.None)
        {
            return fallback;
        }

        return parsed;
    }

    private sealed class InlineOriginSessionClientConnection : TcpClientConnection
    {
        internal InlineOriginSessionClientConnection(ProxyServer proxyServer)
            : base(proxyServer, new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, 0),
                trackClientConnectionCount: false)
        {
        }
    }
}
