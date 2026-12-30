using System;
using System.Buffers;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Titanium.Tls;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Network.Tcp;
using LinuxIoUringStream = Titanium.Web.Proxy.Network.Tcp.LinuxIoUringStream;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     TLS 1.3 1-RTT origin record state detached after the off-loop handshake. Steady-state
///     HTTP/1.1 request and response bytes are protected on the one-thread loop.
/// </summary>
internal sealed class H3OneThreadOriginTls : IDisposable
{
    private const int CipherCapacity = 65_536;
    private const byte AlertContentType = 21;
    private const byte HandshakeContentType = 22;
    private const byte ApplicationContentType = 23;
    private const byte ChangeCipherSpecContentType = 20;
    private const byte KeyUpdateHandshakeType = 24;

    private readonly TlsRecordProtector _read;
    private readonly TlsRecordProtector _write;
    private readonly Stream _transport;
    private readonly SslProtocols _protocol;
    private readonly TlsCipherSuite _cipherSuite;
    private byte[]? _cipher;
    private byte[]? _plain;
    private byte[]? _encrypt;
    private int _cipherOffset;
    private int _cipherLength;
    private int _plainOffset;
    private int _plainLength;
    private int _pendingOffset;
    private int _pendingLength;
    private bool _closed;
    private bool _disposed;

    private H3OneThreadOriginTls(
        TlsRecordProtector read,
        TlsRecordProtector write,
        Stream transport,
        SslProtocols protocol,
        TlsCipherSuite cipherSuite)
    {
        _read = read;
        _write = write;
        _transport = transport;
        _protocol = protocol;
        _cipherSuite = cipherSuite;
        _cipher = InboundBufferPool.Rent();
        _plain = new byte[TlsRecordProtector.MaxPlaintext];
        _encrypt = InboundBufferPool.Rent();
    }

    internal bool IsClosed => _closed;

    internal bool HasPendingWrite => _pendingLength > _pendingOffset;

    internal bool WriteKeyUpdateDue => _write.KeyUpdateDue;

    internal ReadOnlySpan<byte> PendingWrite =>
        _encrypt is null || _pendingLength <= _pendingOffset
            ? ReadOnlySpan<byte>.Empty
            : _encrypt.AsSpan(_pendingOffset, _pendingLength - _pendingOffset);

    /// <summary>
    ///     Detaches a TLS 1.3 origin after the handshake. Returns null when the stream cannot stay
    ///     on the loop (platform TLS, TLS 1.2, KeyUpdate pending, write rekey due).
    /// </summary>
    internal static H3OneThreadOriginTls? TryAttach(TcpServerConnection origin)
    {
        if (origin.Stream.Transport is not TlsStream managed)
        {
            return null;
        }

        if (managed.SslProtocol != SslProtocols.Tls13)
        {
            return null;
        }

        TlsStreamDetach? detach = managed.TryDetach();
        if (detach is null)
        {
            return null;
        }

        if (detach.Keys.IsTls12 || detach.Keys.Read is null || detach.Keys.Write is null)
        {
            detach.Dispose();
            return null;
        }

        return AttachDetached(origin, detach);
    }

    private static H3OneThreadOriginTls? AttachDetached(TcpServerConnection origin, TlsStreamDetach detach)
    {
        byte[] cipherTail = detach.CiphertextTail.IsEmpty ? [] : detach.CiphertextTail.ToArray();
        byte[] plainTail = detach.PlaintextTail.IsEmpty ? [] : detach.PlaintextTail.ToArray();
        Stream transport = DetachTransport(origin, detach, out byte[] drained);
        int combined = cipherTail.Length + drained.Length;
        if (combined > CipherCapacity || plainTail.Length > TlsRecordProtector.MaxPlaintext)
        {
            detach.Dispose();
            return null;
        }

        TlsTrafficKeys keys = detach.TakeKeys();
        detach.ReleaseTransportOwnership();
        SslProtocols protocol = detach.Protocol;
        TlsCipherSuite cipherSuite = detach.CipherSuite;
        detach.Dispose();

        var state = new H3OneThreadOriginTls(keys.Read, keys.Write, transport, protocol, cipherSuite);
        if (combined > state._cipher!.Length)
        {
            InboundBufferPool.Return(state._cipher);
            state._cipher = new byte[CipherCapacity];
        }

        if (cipherTail.Length > 0)
        {
            cipherTail.CopyTo(state._cipher, 0);
            state._cipherLength = cipherTail.Length;
        }

        if (drained.Length > 0)
        {
            drained.CopyTo(state._cipher.AsSpan(state._cipherLength));
            state._cipherLength += drained.Length;
        }

        if (plainTail.Length > 0 && state._plain is not null)
        {
            plainTail.CopyTo(state._plain, 0);
            state._plainLength = plainTail.Length;
        }

        return state;
    }

    private static Stream DetachTransport(TcpServerConnection origin, TlsStreamDetach detach, out byte[] drained)
    {
        drained = [];
        Stream transport = detach.Transport;
        if (transport is LinuxIoUringStream uring)
        {
            uring.ReleaseRegistrationForHandoff(out drained);
            return new NetworkStream(origin.TcpSocket, ownsSocket: false);
        }

        if (transport is LinuxEpollStream epoll)
        {
            epoll.ReleaseRegistrationForHandoff();
            return new NetworkStream(origin.TcpSocket, ownsSocket: false);
        }

        return transport;
    }

    internal bool TryProtectRequest(ReadOnlySpan<byte> plaintext)
    {
        if (_disposed || _closed || _encrypt is null)
        {
            return false;
        }

        if (_write.KeyUpdateDue)
        {
            return false;
        }

        int consumed = ProtectAvailable(plaintext);
        return consumed == plaintext.Length && (consumed > 0 || plaintext.Length == 0);
    }

    /// <summary>
    ///     Protects as much of <paramref name="plaintext"/> as fits in the encrypt buffer.
    ///     Returns the consumed byte count, or -1 when the origin cannot stay on the loop.
    /// </summary>
    internal int ProtectAvailable(ReadOnlySpan<byte> plaintext)
    {
        if (_disposed || _closed || _encrypt is null || _write.KeyUpdateDue || HasPendingWrite)
        {
            return _disposed || _closed || _encrypt is null || _write.KeyUpdateDue ? -1 : 0;
        }

        int offset = 0;
        int written = 0;
        while (offset < plaintext.Length)
        {
            int chunk = Math.Min(plaintext.Length - offset, TlsRecordProtector.MaxPlaintext);
            int room = _encrypt.Length - written;
            if (room < TlsRecordProtector.HeaderLength + TlsRecordProtector.TagLength + chunk + 1)
            {
                break;
            }

            written += _write.Protect(ApplicationContentType, plaintext.Slice(offset, chunk), _encrypt.AsSpan(written));
            offset += chunk;
        }

        _pendingOffset = 0;
        _pendingLength = written;
        return offset;
    }

    internal void AdvancePending(int sent)
    {
        if (sent <= 0)
        {
            return;
        }

        _pendingOffset += sent;
        if (_pendingOffset >= _pendingLength)
        {
            _pendingOffset = 0;
            _pendingLength = 0;
        }
    }

    /// <summary>
    ///     Decrypts origin records into <paramref name="destination"/>. Returns 0 when the socket
    ///     would block and no plaintext is ready. Returns -1 on close, alert, or a decrypt error.
    /// </summary>
    internal int ReadPlaintext(Socket socket, Span<byte> destination)
    {
        if (_disposed || destination.Length == 0)
        {
            return _closed ? -1 : 0;
        }

        int copied = DrainPlain(destination);
        if (copied > 0)
        {
            return copied;
        }

        if (_closed)
        {
            return -1;
        }

        while (true)
        {
            if (!DecryptBufferedRecords())
            {
                return -1;
            }

            copied = DrainPlain(destination);
            if (copied > 0)
            {
                return copied;
            }

            if (_closed)
            {
                return -1;
            }

            int filled = FillCipher(socket);
            if (filled == 1)
            {
                continue;
            }

            if (filled == 0)
            {
                return 0;
            }

            return _plainLength > _plainOffset ? DrainPlain(destination) : -1;
        }
    }

    /// <summary>Returns 1 when bytes were appended, 0 when the socket would block, 2 when the buffer is full, and -1 on close or error.</summary>
    private int FillCipher(Socket socket)
    {
        CompactCipher();
        if (_cipher is null || _cipherLength >= _cipher.Length)
        {
            return 2;
        }

        while (true)
        {
            int read = socket.Receive(_cipher.AsSpan(_cipherLength), SocketFlags.None, out var error);
            if (error is SocketError.WouldBlock or SocketError.IOPending)
            {
                return 0;
            }

            if (error == SocketError.Interrupted)
            {
                continue;
            }

            if (error != SocketError.Success || read == 0)
            {
                _closed = true;
                return -1;
            }

            _cipherLength += read;
            return 1;
        }
    }

    /// <summary>
    ///     Consumes idle-socket records so a post-handshake ticket does not look like a closed origin.
    ///     Application data on an idle connection is treated as a close.
    /// </summary>
    internal bool TryKeepIdle(Socket socket)
    {
        if (_disposed || _closed)
        {
            return false;
        }

        while (true)
        {
            if (!DecryptBufferedRecords())
            {
                return false;
            }

            if (_plainLength > _plainOffset)
            {
                return false;
            }

            if (_closed)
            {
                return false;
            }

            int filled = FillCipher(socket);
            if (filled == 1)
            {
                continue;
            }

            return filled != -1;
        }
    }

    internal bool TryReattach(HttpServerStream stream)
    {
        if (_disposed || _read is null || _write is null)
        {
            return false;
        }

        byte[]? cipherCopy = null;
        int cipherCount = _cipherLength - _cipherOffset;
        if (cipherCount > 0 && _cipher is not null)
        {
            cipherCopy = cipherCount <= InboundBufferPool.BufferLength
                ? InboundBufferPool.Rent()
                : new byte[cipherCount];
            _cipher.AsSpan(_cipherOffset, cipherCount).CopyTo(cipherCopy);
        }

        byte[]? plainCopy = null;
        int plainCount = _plainLength - _plainOffset;
        if (plainCount > 0 && _plain is not null)
        {
            plainCopy = ArrayPool<byte>.Shared.Rent(plainCount);
            _plain.AsSpan(_plainOffset, plainCount).CopyTo(plainCopy);
        }

        var keys = new TlsTrafficKeys(_read, _write, isTls12: false, _read.Suite);
        var detach = new TlsStreamDetach(
            keys,
            _transport,
            leaveTransportOpen: true,
            cipherCopy,
            0,
            cipherCount,
            plainCopy,
            0,
            plainCount,
            _protocol,
            _cipherSuite);
        var layer = new TlsRecordLayerStream(detach);
        stream.ReplaceTransport(layer);
        _disposed = true;
        ReturnBuffers();
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _read.Dispose();
        _write.Dispose();
        ReturnBuffers();
    }

    private int DrainPlain(Span<byte> destination)
    {
        int available = _plainLength - _plainOffset;
        if (available <= 0 || _plain is null)
        {
            _plainOffset = 0;
            _plainLength = 0;
            return 0;
        }

        int take = Math.Min(available, destination.Length);
        _plain.AsSpan(_plainOffset, take).CopyTo(destination);
        _plainOffset += take;
        if (_plainOffset >= _plainLength)
        {
            _plainOffset = 0;
            _plainLength = 0;
        }

        return take;
    }

    private bool DecryptBufferedRecords()
    {
        if (_cipher is null)
        {
            return false;
        }

        while (_cipherLength - _cipherOffset >= TlsRecordProtector.HeaderLength)
        {
            int recordLength = (_cipher[_cipherOffset + 3] << 8) | _cipher[_cipherOffset + 4];
            if (recordLength > TlsRecordProtector.MaxCiphertext)
            {
                return false;
            }

            int total = TlsRecordProtector.HeaderLength + recordLength;
            if (_cipherLength - _cipherOffset < total)
            {
                break;
            }

            // TLS 1.3 peers may still send an unencrypted compatibility CCS.
            if (_cipher[_cipherOffset] == ChangeCipherSpecContentType)
            {
                _cipherOffset += total;
                continue;
            }

            if (!ProcessRecord(total))
            {
                return false;
            }

            // One application record can fill the plaintext buffer. Drain before the next record.
            if (_plainLength > _plainOffset)
            {
                break;
            }
        }

        return true;
    }

    private bool ProcessRecord(int total)
    {
        if (_cipher is null || _plain is null)
        {
            return false;
        }

        int recordStart = _cipherOffset;
        RecordResult result = _read.TryUnprotect(_cipher.AsSpan(recordStart, total));
        _cipherOffset += total;
        if (!result.Success)
        {
            return false;
        }

        if (result.ContentType == ApplicationContentType)
        {
            return AppendPlain(result, recordStart);
        }

        return HandleControlRecord(result, recordStart);
    }

    private bool HandleControlRecord(in RecordResult result, int recordStart)
    {
        if (result.ContentType == ChangeCipherSpecContentType)
        {
            return true;
        }

        if (result.ContentType == AlertContentType)
        {
            _closed = true;
            return true;
        }

        if (result.ContentType == HandshakeContentType && result.ContentLength >= 1 && _cipher is not null)
        {
            if (_cipher[recordStart + result.ContentOffset] == KeyUpdateHandshakeType)
            {
                return HandleKeyUpdate(_cipher.AsSpan(recordStart + result.ContentOffset, result.ContentLength));
            }

            // NewSessionTicket and other post-handshake messages carry no application data.
            return true;
        }

        return false;
    }

    private bool HandleKeyUpdate(ReadOnlySpan<byte> content)
    {
        if (content.Length < 5 || !_read.TryRotateKey())
        {
            return false;
        }

        if (content[4] != 1)
        {
            return true;
        }

        if (_encrypt is null)
        {
            return false;
        }

        Span<byte> message = stackalloc byte[5];
        message[0] = KeyUpdateHandshakeType;
        message[1] = 0;
        message[2] = 0;
        message[3] = 1;
        message[4] = 0;
        int written = _write.Protect(HandshakeContentType, message, _encrypt);
        _pendingOffset = 0;
        _pendingLength = written;
        return _write.TryRotateKey();
    }

    private bool AppendPlain(in RecordResult result, int recordStart)
    {
        if (result.ContentLength <= 0 || _cipher is null || _plain is null)
        {
            return true;
        }

        if (_plainLength - _plainOffset + result.ContentLength > _plain.Length)
        {
            return false;
        }

        if (_plainOffset > 0 && _plainLength > _plainOffset)
        {
            Buffer.BlockCopy(_plain, _plainOffset, _plain, 0, _plainLength - _plainOffset);
            _plainLength -= _plainOffset;
            _plainOffset = 0;
        }
        else if (_plainOffset > 0)
        {
            _plainOffset = 0;
            _plainLength = 0;
        }

        _cipher.AsSpan(recordStart + result.ContentOffset, result.ContentLength)
            .CopyTo(_plain.AsSpan(_plainLength));
        _plainLength += result.ContentLength;
        return true;
    }

    private void CompactCipher()
    {
        if (_cipher is null || _cipherOffset == 0)
        {
            return;
        }

        int remaining = _cipherLength - _cipherOffset;
        if (remaining > 0)
        {
            Buffer.BlockCopy(_cipher, _cipherOffset, _cipher, 0, remaining);
        }

        _cipherLength = remaining;
        _cipherOffset = 0;
    }

    private void ReturnBuffers()
    {
        if (_cipher is not null)
        {
            InboundBufferPool.Return(_cipher);
            _cipher = null;
        }

        if (_encrypt is not null)
        {
            InboundBufferPool.Return(_encrypt);
            _encrypt = null;
        }

        _plain = null;
        _cipherOffset = 0;
        _cipherLength = 0;
        _plainOffset = 0;
        _plainLength = 0;
        _pendingOffset = 0;
        _pendingLength = 0;
    }
}
