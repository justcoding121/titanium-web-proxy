using System;
using System.Buffers;
using System.Net.Security;
using System.Security.Authentication;
using Titanium.Tls;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     Receives a finished or closed client TLS handshake from <see cref="H1InlineHandshakeConnection" />. The shard
///     implements this so the handshake state machine does not depend on the Linux reactor type.
/// </summary>
internal interface IH1InlineHandshakeSink
{
    void HandshakeCompleted(int client, H1InlineTlsHandoff handoff);

    void HandshakeClosed(int client, H1InlineHandshakeConnection connection);
}

/// <summary>
///     One accepted client socket owned by a shard while the server TLS handshake runs on the shard loop. Reads and
///     writes go through the same non-blocking kernel the relay uses, so the handshake costs no thread-pool hop. Once
///     the handshake completes the descriptor and detached traffic keys are handed to <see cref="H1InlineConnection" />.
/// </summary>
internal sealed class H1InlineHandshakeConnection
{
    private readonly IH1InlineKernel _kernel;
    private readonly ProxyServer _server;
    private readonly H1InlineRelayTarget _target;
    private readonly IH1InlineHandshakeSink _shard;
    private readonly byte[] _input;
    private byte[] _output;
    private TlsServerHandshake? _handshake;
    private int _inputLength;
    private int _outputOffset;
    private int _outputLength;
    private int _client;
    private bool _readEnabled;
    private bool _writeWanted;
    private bool _appliedRead;
    private bool _appliedWrite;
    private bool _flushing;
    private bool _completed;
    private bool _released;

    internal H1InlineHandshakeConnection(IH1InlineKernel kernel, ProxyServer server, H1InlineRelayTarget target,
        IH1InlineHandshakeSink shard, int client, TlsServerHandshake handshake)
    {
        _kernel = kernel;
        _server = server;
        _target = target;
        _shard = shard;
        _client = client;
        _handshake = handshake;
        _input = ArrayPool<byte>.Shared.Rent(H1InlineConnection.ReadBufferBytes);
        _output = ArrayPool<byte>.Shared.Rent(H1InlineConnection.ReadBufferBytes);
    }

    internal int Client => _client;

    internal bool Register()
    {
        if (!_kernel.RegisterRead(_client))
        {
            Close();
            return false;
        }

        _readEnabled = true;
        _appliedRead = true;
        _appliedWrite = false;
        return true;
    }

    internal void OnEvent(int descriptor, H1InlineReady ready)
    {
        if (_completed || _released || descriptor != _client)
        {
            return;
        }

        try
        {
            if ((ready & H1InlineReady.Write) != 0)
            {
                FlushPending();
            }

            if (_completed || _released)
            {
                return;
            }

            if ((ready & H1InlineReady.Read) != 0 && _readEnabled)
            {
                OnReadable();
            }

            if (!_completed && !_released && (ready & H1InlineReady.Closed) != 0
                && (ready & (H1InlineReady.Read | H1InlineReady.Write)) == 0)
            {
                Close();
            }
        }
        catch (Exception)
        {
            Close();
        }
    }

    private void OnReadable()
    {
        if (_inputLength == _input.Length)
        {
            Close();
            return;
        }

        H1InlineIoResult received = _kernel.Recv(_client, _input.AsSpan(_inputLength), _kernel.RecvFlags);
        if (received.Count == 0)
        {
            Close();
            return;
        }

        if (received.Count < 0)
        {
            if (H1InlineErrors.IsRetry(received.Error))
            {
                return;
            }

            Close();
            return;
        }

        _inputLength += (int)received.Count;
        Drive();
    }

    private void Drive()
    {
        if (_handshake is null)
        {
            Close();
            return;
        }

        int consumed = _handshake.Advance(_input.AsSpan(0, _inputLength));
        if (consumed > 0)
        {
            int remaining = _inputLength - consumed;
            if (remaining > 0)
            {
                Buffer.BlockCopy(_input, consumed, _input, 0, remaining);
            }

            _inputLength = remaining;
        }

        AppendOutput(_handshake.Output);
        if (_handshake.IsFailed)
        {
            TrySendAlertOnce();
            Close();
            return;
        }

        if (_handshake.IsCompleted)
        {
            _flushing = true;
        }

        if (_outputLength > _outputOffset)
        {
            FlushPending();
            if (_completed || _released)
            {
                return;
            }
        }

        if (_flushing && _outputLength == _outputOffset)
        {
            FinishHandshake();
            return;
        }

        UpdateInterest();
    }

    private void AppendOutput(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
        {
            return;
        }

        if (_outputOffset > 0)
        {
            int remaining = _outputLength - _outputOffset;
            if (remaining > 0)
            {
                Buffer.BlockCopy(_output, _outputOffset, _output, 0, remaining);
            }

            _outputLength = remaining;
            _outputOffset = 0;
        }

        if (_outputLength + bytes.Length > _output.Length)
        {
            int size = Math.Max(_output.Length * 2, _outputLength + bytes.Length);
            byte[] grown = ArrayPool<byte>.Shared.Rent(size);
            Buffer.BlockCopy(_output, 0, grown, 0, _outputLength);
            ArrayPool<byte>.Shared.Return(_output);
            _output = grown;
        }

        bytes.CopyTo(_output.AsSpan(_outputLength));
        _outputLength += bytes.Length;
    }

    private void FlushPending()
    {
        while (_outputLength > _outputOffset)
        {
            H1InlineIoResult sent = _kernel.Send(_client,
                _output.AsSpan(_outputOffset, _outputLength - _outputOffset), _kernel.SendFlags);
            if (sent.Count > 0)
            {
                _outputOffset += (int)sent.Count;
                continue;
            }

            if (sent.Count < 0 && H1InlineErrors.IsRetry(sent.Error))
            {
                _writeWanted = true;
                UpdateInterest();
                return;
            }

            Close();
            return;
        }

        _outputOffset = 0;
        _outputLength = 0;
        _writeWanted = false;
        if (_flushing)
        {
            FinishHandshake();
            return;
        }

        UpdateInterest();
    }

    private void TrySendAlertOnce()
    {
        while (_outputLength > _outputOffset)
        {
            H1InlineIoResult sent = _kernel.Send(_client,
                _output.AsSpan(_outputOffset, _outputLength - _outputOffset), _kernel.SendFlags);
            if (sent.Count > 0)
            {
                _outputOffset += (int)sent.Count;
                continue;
            }

            return;
        }
    }

    private void FinishHandshake()
    {
        if (_completed || _released || _handshake is null)
        {
            return;
        }

        TlsTrafficKeys? keys = _handshake.DetachTraffic();
        if (keys is null)
        {
            Close();
            return;
        }

        byte[] tail = _inputLength > 0 ? _input.AsSpan(0, _inputLength).ToArray() : Array.Empty<byte>();
        byte[] plain = Array.Empty<byte>();
        byte[]? plainBuffer = _handshake.DetachPlaintext(out int plainOffset, out int plainLength);
        if (plainBuffer is not null)
        {
            if (plainLength > 0)
            {
                plain = new byte[plainLength];
                Buffer.BlockCopy(plainBuffer, plainOffset, plain, 0, plainLength);
            }

            ArrayPool<byte>.Shared.Return(plainBuffer, clearArray: true);
        }

        var handoff = new H1InlineTlsHandoff(keys.Value, tail, plain,
            _handshake.NegotiatedProtocol, _handshake.NegotiatedCipherSuite);
        _completed = true;
        int client = _client;
        _client = -1;
        bool handedOff = false;
        try
        {
            ReleaseResources();
            // The descriptor leaves the handshake's epoll registration before the relay registers it again.
            _kernel.Release(client);
            _shard.HandshakeCompleted(client, handoff);
            handedOff = true;
        }
        finally
        {
            if (!handedOff)
            {
                // The handoff did not take ownership of the descriptor or the admission slot, so nothing else can
                // release them: a throw from the handoff must not leak the inline slot.
                handoff.DisposeKeys();
                _kernel.Close(client);
                _server.ReleaseInlineClient(_target.EndPoint);
            }
        }
    }

    internal void Close()
    {
        if (_released || _completed)
        {
            return;
        }

        _released = true;
        int client = _client;
        _client = -1;
        if (client >= 0)
        {
            _shard.HandshakeClosed(client, this);
            _kernel.Close(client);
        }

        ReleaseResources();
        _server.ReleaseInlineClient(_target.EndPoint);
    }

    private void UpdateInterest()
    {
        if (_completed || _released)
        {
            return;
        }

        bool writeWanted = _outputLength > _outputOffset;
        bool readEnabled = !_flushing && !writeWanted;
        if (readEnabled == _appliedRead && writeWanted == _appliedWrite)
        {
            _readEnabled = readEnabled;
            _writeWanted = writeWanted;
            return;
        }

        if (!_kernel.ApplyInterest(_client, readEnabled, writeWanted))
        {
            Close();
            return;
        }

        _readEnabled = readEnabled;
        _writeWanted = writeWanted;
        _appliedRead = readEnabled;
        _appliedWrite = writeWanted;
    }

    private void ReleaseResources()
    {
        _handshake?.Dispose();
        _handshake = null;
        ArrayPool<byte>.Shared.Return(_input);
        ArrayPool<byte>.Shared.Return(_output);
    }
}
