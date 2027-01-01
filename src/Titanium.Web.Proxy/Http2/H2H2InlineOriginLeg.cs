using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Text;
using Titanium.Quic.UdpOffload;
using Titanium.Tls;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Decoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;
using Encoder = Titanium.Web.Proxy.Http2.Hpack.Encoder;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Minimal on-shard h2tls origin leg for the fixed-shard reactor: drives the managed TLS client handshake
///     non-blockingly from shard buffers, advertises ALPN h2, and translates the loop's single HTTP/1.1 request
///     into HTTP/2 frames and the origin's HTTP/2 response back into an HTTP/1.1 response.
/// </summary>
internal sealed class H2H2InlineOriginLeg : IH2H1InlineOriginLeg
{
    private const int BufferBytes = H2H1InlineConnectionState.BufferBytes;
    private const int HandshakeStatusReady = 0;
    private const int HandshakeStatusNeedRead = 1;
    private const int HandshakeStatusNeedWrite = 2;
    private const int HandshakeStatusClosed = 3;

    private readonly IH2H1InlineShardOps ops;
    private readonly int descriptor;
    private H1InlineOriginTlsClient? client;
    private H2H1InlineOriginTlsLeg? inner;
    private readonly byte[] handshakeBuf = Http2WireBufferPool.Shared.Rent(16_384);
    private readonly byte[] request = Http2WireBufferPool.Shared.Rent(BufferBytes);
    private int requestLength;
    private bool requestBuilt;
    private readonly byte[] outbound = Http2WireBufferPool.Shared.Rent(BufferBytes);
    private int outboundStart;
    private int outboundEnd;
    private readonly byte[] inbound = Http2WireBufferPool.Shared.Rent(BufferBytes);
    private int inboundStart;
    private int inboundEnd;
    private readonly byte[] response = Http2WireBufferPool.Shared.Rent(BufferBytes);
    private int responseStart;
    private int responseEnd;
    private readonly List<(string Name, string Value)> responseHeaders = new();
    private readonly Decoder decoder = new(BufferBytes, 4096);
    private byte[] responseBody = Array.Empty<byte>();
    private int responseBodyLength;
    private int responseStatus = 200;
    private bool responseComplete;
    private bool closed;
    private bool handshakeClosed;

    internal H2H2InlineOriginLeg(int descriptor, IH2H1InlineShardOps ops, ProxyServer server, string host,
        TransparentBaseProxyEndPoint endPoint)
    {
        this.ops = ops ?? throw new ArgumentNullException(nameof(ops));
        this.descriptor = descriptor;
        client = H1InlineOriginTlsClient.TryCreate(server, host, endPoint, http2: true);
        if (client is null)
            handshakeClosed = true;
    }

    public H2H1InlineIoStatus Write(ReadOnlySpan<byte> source, out int written)
    {
        written = 0;
        if (closed || handshakeClosed)
            return H2H1InlineIoStatus.Closed;

        if (inner is null)
        {
            var hs = PumpHandshake(receive: false);
            if (hs == HandshakeStatusClosed || hs == HandshakeStatusNeedWrite)
                return hs == HandshakeStatusNeedWrite ? H2H1InlineIoStatus.WouldBlock : H2H1InlineIoStatus.Closed;
            if (hs != HandshakeStatusReady)
            {
                if (requestLength + source.Length > request.Length)
                    return H2H1InlineIoStatus.Closed;
                source.CopyTo(request.AsSpan(requestLength));
                requestLength += source.Length;
                written = source.Length;
                return H2H1InlineIoStatus.Progress;
            }
        }

        if (outboundStart < outboundEnd)
        {
            var flush = inner!.Write(outbound.AsSpan(outboundStart, outboundEnd - outboundStart), out var sent);
            if (flush == H2H1InlineIoStatus.Closed)
                return H2H1InlineIoStatus.Closed;
            if (flush == H2H1InlineIoStatus.Progress && sent > 0)
                outboundStart += sent;
            else
                return H2H1InlineIoStatus.WouldBlock;
        }

        if (requestLength + source.Length > request.Length)
            return H2H1InlineIoStatus.Closed;
        source.CopyTo(request.AsSpan(requestLength));
        requestLength += source.Length;
        written = source.Length;
        if (!requestBuilt)
            TryBuildRequest();
        return H2H1InlineIoStatus.Progress;
    }

    public H2H1InlineIoStatus Read(Span<byte> destination, out int read)
    {
        read = 0;
        if (closed || handshakeClosed)
            return H2H1InlineIoStatus.Closed;

        if (responseStart < responseEnd)
        {
            var take = Math.Min(destination.Length, responseEnd - responseStart);
            response.AsSpan(responseStart, take).CopyTo(destination);
            responseStart += take;
            read = take;
            return H2H1InlineIoStatus.Progress;
        }

        if (inner is null)
        {
            var hs = PumpHandshake(receive: true);
            if (hs == HandshakeStatusClosed)
                return H2H1InlineIoStatus.Closed;
            if (hs != HandshakeStatusReady)
                return H2H1InlineIoStatus.WouldBlock;
        }

        if (!requestBuilt && !TryBuildRequest())
            return H2H1InlineIoStatus.WouldBlock;

        if (outboundStart < outboundEnd)
        {
            var flush = inner!.Write(outbound.AsSpan(outboundStart, outboundEnd - outboundStart), out var sent);
            if (flush == H2H1InlineIoStatus.Closed)
                return H2H1InlineIoStatus.Closed;
            if (flush == H2H1InlineIoStatus.Progress && sent > 0)
                outboundStart += sent;
            if (outboundStart < outboundEnd)
                return H2H1InlineIoStatus.WouldBlock;
        }

        if (responseComplete)
            return H2H1InlineIoStatus.WouldBlock;

        TryCompactInbound();
        if (inboundEnd >= inbound.Length)
            return H2H1InlineIoStatus.Closed;
        var status = inner!.Read(inbound.AsSpan(inboundEnd), out var got);
        if (status == H2H1InlineIoStatus.Closed)
            return H2H1InlineIoStatus.Closed;
        if (status == H2H1InlineIoStatus.WouldBlock || got <= 0)
            return H2H1InlineIoStatus.WouldBlock;
        inboundEnd += got;
        if (!ParseInbound() || !responseComplete)
            return H2H1InlineIoStatus.WouldBlock;

        if (responseStart < responseEnd)
        {
            var take = Math.Min(destination.Length, responseEnd - responseStart);
            response.AsSpan(responseStart, take).CopyTo(destination);
            responseStart += take;
            read = take;
            return H2H1InlineIoStatus.Progress;
        }

        return H2H1InlineIoStatus.WouldBlock;
    }

    public void Close() => Dispose();

    private int PumpHandshake(bool receive)
    {
        var c = client!;
        bool advanced;
        try
        {
            advanced = c.Advance();
        }
        catch (Exception)
        {
            handshakeClosed = true;
            return HandshakeStatusClosed;
        }

        if (!FlushHandshakeOutput(c))
            return HandshakeStatusNeedWrite;
        if (advanced)
        {
            if (!TryDetachTls(c))
                return HandshakeStatusClosed;
            return HandshakeStatusReady;
        }

        if (!receive)
            return HandshakeStatusNeedRead;

        while (true)
        {
            var recv = ops.Recv(descriptor, handshakeBuf, ops.RecvFlags);
            if (recv.Count > 0)
            {
                c.AppendInput(handshakeBuf.AsSpan(0, (int)recv.Count));
            }
            else if (recv.Count == 0 || H1InlineErrors.IsRetry(recv.Error))
            {
                break;
            }
            else
            {
                handshakeClosed = true;
                return HandshakeStatusClosed;
            }

            try
            {
                advanced = c.Advance();
            }
            catch (Exception)
            {
                handshakeClosed = true;
                return HandshakeStatusClosed;
            }

            if (!FlushHandshakeOutput(c))
                return HandshakeStatusNeedWrite;
            if (advanced)
            {
                if (!TryDetachTls(c))
                    return HandshakeStatusClosed;
                return HandshakeStatusReady;
            }
        }

        return HandshakeStatusNeedRead;
    }

    private bool FlushHandshakeOutput(H1InlineOriginTlsClient c)
    {
        while (c.HasPendingOutput)
        {
            var pending = c.PendingOutput;
            if (pending.IsEmpty)
                return true;
            var sent = ops.Send(descriptor, pending, ops.SendFlags);
            if (sent.Count > 0)
            {
                c.ConsumeOutput((int)sent.Count);
                continue;
            }

            if (sent.Count == 0 || H1InlineErrors.IsRetry(sent.Error))
                return false;
            handshakeClosed = true;
            return false;
        }

        return true;
    }

    private bool TryDetachTls(H1InlineOriginTlsClient c)
    {
        try
        {
            var detach = c.TryDetach();
            if (detach is null)
            {
                handshakeClosed = true;
                return false;
            }

            var keys = detach.TakeKeys();
            if (keys.Read is null || keys.Write is null)
            {
                detach.Dispose();
                handshakeClosed = true;
                return false;
            }

            var cipher = new byte[detach.CiphertextTail.Length];
            detach.CiphertextTail.Span.CopyTo(cipher);
            var plain = new byte[detach.PlaintextTail.Length];
            detach.PlaintextTail.Span.CopyTo(plain);
            var handoff = new H1InlineOriginTlsHandoff(keys, cipher, plain, detach.Protocol, detach.CipherSuite);
            detach.ReleaseTransportOwnership();
            detach.Dispose();
            client = null;
            c.Dispose();
            inner = new H2H1InlineOriginTlsLeg(descriptor, handoff, ops);
            if (requestLength > 0 && !requestBuilt)
                TryBuildRequest();
            return true;
        }
        catch (Exception)
        {
            handshakeClosed = true;
            return false;
        }
    }

    private bool TryBuildRequest()
    {
        var headEnd = FindHeadEnd(request.AsSpan(0, requestLength));
        if (headEnd < 0)
            return false;

        var head = request.AsSpan(0, headEnd);
        var firstLineEnd = head.IndexOf("\r\n"u8);
        if (firstLineEnd < 0)
        {
            handshakeClosed = true;
            return false;
        }

        var firstLine = head.Slice(0, firstLineEnd);
        var sp1 = firstLine.IndexOf((byte)' ');
        var sp2 = sp1 > 0 ? firstLine.Slice(sp1 + 1).IndexOf((byte)' ') : -1;
        if (sp1 <= 0 || sp2 < 0)
        {
            handshakeClosed = true;
            return false;
        }

        var method = firstLine.Slice(0, sp1);
        var target = firstLine.Slice(sp1 + 1, sp2);
        var path = OriginPath(target);
        string authority = string.Empty;
        string? contentLengthText = null;
        var headers = new List<(string Name, string Value)>();
        var pos = firstLineEnd + 2;
        var headBody = head.Slice(0);
        while (pos < headBody.Length - 2)
        {
            var next = headBody.Slice(pos).IndexOf("\r\n"u8);
            if (next < 0)
                break;
            var line = headBody.Slice(pos, next);
            var colon = line.IndexOf((byte)':');
            if (colon > 0)
            {
                var name = Encoding.ASCII.GetString(line.Slice(0, colon)).ToLowerInvariant();
                var valueStart = colon + 1;
                if (valueStart < line.Length && line[valueStart] == (byte)' ')
                    valueStart++;
                var value = Encoding.ASCII.GetString(line.Slice(valueStart));
                if (name == "host")
                    authority = value;
                else if (name == "content-length")
                    contentLengthText = value;
                else if (!IsHopByHop(name))
                    headers.Add((name, value));
            }

            pos += next + 2;
        }

        if (string.IsNullOrEmpty(authority))
            authority = "localhost";
        var bodyOffset = headEnd;
        var bodyLength = requestLength - bodyOffset;
        long declared = 0;
        if (contentLengthText is not null && long.TryParse(contentLengthText, out var parsed))
            declared = parsed;
        var endStreamOnHeaders = declared == 0 && bodyLength == 0;

        var block = new MemoryStream();
        using (var writer = new BinaryWriter(block, Encoding.ASCII, leaveOpen: true))
        {
            var encoder = new Encoder(0);
            encoder.EncodeHeader(writer, StaticTable.KnownHeaderMethod, (ByteString)Encoding.ASCII.GetBytes(method.ToString()), false,
                HpackUtil.IndexType.None);
            encoder.EncodeHeader(writer, StaticTable.KnownHeaderAuhtority, (ByteString)Encoding.ASCII.GetBytes(authority), false,
                HpackUtil.IndexType.None);
            encoder.EncodeHeader(writer, StaticTable.KnownHeaderScheme, (ByteString)"https", false, HpackUtil.IndexType.None);
            encoder.EncodeHeader(writer, StaticTable.KnownHeaderPath, (ByteString)Encoding.ASCII.GetBytes(path), false,
                HpackUtil.IndexType.None);
            foreach (var (name, value) in headers)
            {
                encoder.EncodeHeader(writer, (ByteString)Encoding.ASCII.GetBytes(name),
                    (ByteString)Encoding.ASCII.GetBytes(value), false, HpackUtil.IndexType.None);
            }
        }

        AppendOutbound(H2H1InlineConnectionState.ClientPreface);
        Span<byte> settingsHeader = stackalloc byte[Http2WireBufferPool.FrameHeaderBytes];
        Http2FrameHeader.Write(settingsHeader, 0, Http2FrameType.Settings, 0, 0);
        AppendOutbound(settingsHeader);
        byte[] hpack = block.ToArray();
        AppendFrame(Http2FrameType.Headers,
            Http2FrameFlag.EndHeaders | (endStreamOnHeaders ? Http2FrameFlag.EndStream : 0), 1, hpack);
        if (!endStreamOnHeaders && bodyLength > 0)
        {
            var sendEnd = declared > 0 && bodyLength >= declared;
            AppendFrame(Http2FrameType.Data, sendEnd ? Http2FrameFlag.EndStream : 0, 1,
                request.AsSpan(bodyOffset, bodyLength));
        }

        requestBuilt = true;
        return true;
    }

    private static int FindHeadEnd(ReadOnlySpan<byte> data)
    {
        var idx = data.IndexOf("\r\n\r\n"u8);
        return idx < 0 ? -1 : idx + 4;
    }

    private static string OriginPath(ReadOnlySpan<byte> target)
    {
        var text = Encoding.ASCII.GetString(target);
        var marker = text.IndexOf("://", StringComparison.Ordinal);
        if (marker >= 0)
        {
            var slash = text.IndexOf('/', marker + 3);
            return slash < 0 ? "/" : text[slash..];
        }

        return text.Length == 0 ? "/" : text;
    }

    private static bool IsHopByHop(string name) =>
        name is "connection" or "keep-alive" or "proxy-connection" or "transfer-encoding" or "upgrade" or "te"
            or "trailer" or "proxy-authenticate" or "proxy-authorization";

    private void AppendOutbound(ReadOnlySpan<byte> data)
    {
        if (outboundEnd + data.Length > outbound.Length)
            return;
        data.CopyTo(outbound.AsSpan(outboundEnd));
        outboundEnd += data.Length;
    }

    private void AppendFrame(Http2FrameType type, Http2FrameFlag flags, int streamId, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[Http2WireBufferPool.FrameHeaderBytes];
        Http2FrameHeader.Write(header, payload.Length, type, flags, streamId);
        AppendOutbound(header);
        AppendOutbound(payload);
    }

    private void TryCompactInbound()
    {
        if (inboundStart == 0)
            return;
        var remaining = inboundEnd - inboundStart;
        if (remaining > 0)
            Buffer.BlockCopy(inbound, inboundStart, inbound, 0, remaining);
        inboundStart = 0;
        inboundEnd = remaining;
    }

    private bool ParseInbound()
    {
        Span<byte> ack = stackalloc byte[Http2WireBufferPool.FrameHeaderBytes];
        while (inboundEnd - inboundStart >= Http2WireBufferPool.FrameHeaderBytes)
        {
            var frame = inbound.AsSpan(inboundStart);
            var length = (frame[0] << 16) | (frame[1] << 8) | frame[2];
            if (length > BufferBytes)
                return false;
            var total = Http2WireBufferPool.FrameHeaderBytes + length;
            if (inboundEnd - inboundStart < total)
                return true;

            var type = (Http2FrameType)frame[3];
            var flags = (Http2FrameFlag)frame[4];
            var streamId = ((frame[5] & 0x7f) << 24) | (frame[6] << 16) | (frame[7] << 8) | frame[8];
            var payload = frame.Slice(Http2WireBufferPool.FrameHeaderBytes, length);
            inboundStart += total;
            if (streamId != 1 && streamId != 0)
                continue;

            switch (type)
            {
                case Http2FrameType.Settings:
                    if ((flags & Http2FrameFlag.Ack) == 0)
                    {
                        Http2FrameHeader.Write(ack, 0, Http2FrameType.Settings, Http2FrameFlag.Ack, 0);
                        AppendOutbound(ack);
                    }

                    break;
                case Http2FrameType.Headers:
                    if (!HandleHeaders(payload, (flags & Http2FrameFlag.EndStream) != 0))
                        return false;
                    break;
                case Http2FrameType.Data:
                    if (length > 0)
                    {
                        if (responseBodyLength + length > BufferBytes)
                            return false;
                        var grown = new byte[responseBodyLength + length];
                        responseBody.AsSpan(0, responseBodyLength).CopyTo(grown);
                        payload.CopyTo(grown.AsSpan(responseBodyLength));
                        responseBody = grown;
                        responseBodyLength += length;
                    }

                    if ((flags & Http2FrameFlag.EndStream) != 0)
                        CompleteResponse();
                    break;
                case Http2FrameType.RstStream:
                case Http2FrameType.GoAway:
                    return false;
                case Http2FrameType.Ping:
                    if ((flags & Http2FrameFlag.Ack) == 0)
                        AppendFrame(Http2FrameType.Ping, Http2FrameFlag.Ack, 0, payload);
                    break;
            }
        }

        return true;
    }

    private bool HandleHeaders(ReadOnlySpan<byte> payload, bool endStream)
    {
        responseHeaders.Clear();
        var listener = new Collector(responseHeaders);
        try
        {
            decoder.Decode(payload, listener);
        }
        catch (Exception)
        {
            return false;
        }

        responseStatus = listener.Status;

        if (endStream)
            CompleteResponse();
        return true;
    }

    private void CompleteResponse()
    {
        if (responseComplete)
            return;

        var builder = new StringBuilder();
        builder.Append("HTTP/1.1 ").Append(responseStatus).Append(' ').Append(ReasonPhrase(responseStatus)).Append("\r\n");
        var hasContentType = false;
        foreach (var (name, value) in responseHeaders)
        {
            if (name is "content-length" or "transfer-encoding" or "connection" or "keep-alive")
                continue;
            if (name == "content-type")
                hasContentType = true;
            builder.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        _ = hasContentType;
        builder.Append("content-length: ").Append(responseBodyLength).Append("\r\n\r\n");
        var head = Encoding.ASCII.GetBytes(builder.ToString());
        if (head.Length + responseBodyLength > response.Length)
        {
            closed = true;
            return;
        }

        head.CopyTo(response, 0);
        responseBody.AsSpan(0, responseBodyLength).CopyTo(response.AsSpan(head.Length));
        responseStart = 0;
        responseEnd = head.Length + responseBodyLength;
        responseComplete = true;
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        301 => "Moved Permanently",
        302 => "Found",
        304 => "Not Modified",
        400 => "Bad Request",
        404 => "Not Found",
        500 => "Internal Server Error",
        _ => "OK",
    };

    private sealed class Collector : IHeaderListener
    {
        private readonly List<(string Name, string Value)> headers;
        public Collector(List<(string Name, string Value)> headers)
        {
            this.headers = headers;
        }

        public int Status { get; private set; } = 200;

        public bool RetainsHeaderBuffers => false;

        public void AddHeader(ByteString name, ByteString value, bool sensitive)
        {
            var nameText = Encoding.ASCII.GetString(name.Span);
            var valueText = Encoding.ASCII.GetString(value.Span);
            if (nameText == ":status")
            {
                if (int.TryParse(valueText, out var parsed))
                    Status = parsed;
                return;
            }

            if (nameText.StartsWith(':'))
                return;
            headers.Add((nameText, valueText));
        }
    }

    private void Dispose()
    {
        if (closed)
            return;
        closed = true;
        inner?.Close();
        client?.Dispose();
        client = null;
    }
}
