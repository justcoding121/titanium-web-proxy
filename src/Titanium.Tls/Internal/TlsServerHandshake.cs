using System;
using System.Collections.Generic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Titanium.Tls;

/// <summary>
///     Sans-I/O incremental server handshake. The caller feeds ciphertext read from the socket and writes the
///     bytes this returns, so a reactor shard can finish the handshake on its own thread without blocking or
///     hopping to the thread pool. Mirrors <see cref="TlsStream" />'s server preparation and selection rules.
/// </summary>
internal sealed class TlsServerHandshake : IDisposable
{
    private readonly TlsStreamOptions _options;
    private readonly SslServerAuthenticationOptions _serverOptions;
    private readonly TlsEngine _engine;
    private readonly TlsOutput _step = new();
    private readonly TlsOutput _resume = new();
    private readonly TlsOutput _accumulated = new();
    private bool _peerAlerted;
    private byte _peerAlert;
    private bool _disposed;

    internal TlsServerHandshake(TlsStreamOptions options, SslServerAuthenticationOptions serverOptions)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(serverOptions);
        _options = options;
        _serverOptions = serverOptions;
        TlsAlgorithmPolicy policy = EffectivePolicy(options);
        ValidateProtocols(serverOptions.EnabledSslProtocols);
        _engine = new TlsEngine(TlsRole.Server, entropy: options.Entropy, cache: options.SessionCache)
        {
            AlgorithmPolicy = policy,
            EnabledProtocols = EffectiveProtocols(serverOptions.EnabledSslProtocols),
            RevocationMode = serverOptions.CertificateRevocationCheckMode,
            SuppressExtendedMasterSecret = options.SuppressExtendedMasterSecret,
            DeferSealedAlerts = true,
            EnableEarlyData = options.EnableEarlyData && options.EarlyDataReplay is not null,
            EarlyDataReplay = options.EarlyDataReplay,
        };
    }

    internal bool IsCompleted => _engine.State == TlsEngineState.Connected;

    internal bool IsFailed => _engine.State == TlsEngineState.Closed || _peerAlerted;

    internal byte LastAlert => _peerAlerted ? _peerAlert : _engine.LastLocalAlert;

    /// <summary>Bytes produced by the last <see cref="Advance" /> call, valid until the next call.</summary>
    internal ReadOnlySpan<byte> Output => _accumulated.Bytes;

    internal SslProtocols NegotiatedProtocol => _engine.NegotiatedProtocol;

    internal TlsCipherSuite NegotiatedCipherSuite => (TlsCipherSuite)_engine.SelectedCipher;

    internal SslApplicationProtocol NegotiatedApplicationProtocol
    {
        get
        {
            string? protocol = _engine.SelectedApplicationProtocol;
            return string.IsNullOrEmpty(protocol) ? default : new SslApplicationProtocol(protocol);
        }
    }

    internal bool AcceptedResumption => _engine.AcceptedResumption;

    internal void ClearOutput() => _accumulated.Clear();

    /// <summary>
    ///     Consumes as much of <paramref name="input" /> as it can and returns the number of bytes taken.
    ///     Produced handshake records are in <see cref="Output" />.
    /// </summary>
    internal int Advance(ReadOnlySpan<byte> input)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _accumulated.Clear();
        int totalConsumed = 0;
        while (!IsCompleted && !IsFailed)
        {
            _step.Clear();
            System.ReadOnlySpan<byte> remaining = input[totalConsumed..];
            _engine.Advance(remaining, out int consumed, _step);
            totalConsumed += consumed;
            if (_step.Bytes.Length > 0)
            {
                _accumulated.AddBytes(_step.Bytes);
            }

            ProcessEvents();
            WriteDeferredAlert();
            if (IsFailed || IsCompleted)
            {
                break;
            }

            if (consumed == 0 || totalConsumed >= input.Length)
            {
                break;
            }
        }

        return totalConsumed;
    }

    internal TlsTrafficKeys? DetachTraffic() => _engine.DetachTraffic();

    internal byte[]? DetachPlaintext(out int offset, out int length) =>
        _engine.DetachPlaintext(out offset, out length);

    private void ProcessEvents()
    {
        for (int i = 0; i < _step.EventCount; i++)
        {
            TlsEvent ev = _step.Event(i);
            if (ev.Kind == TlsEventKind.ClientHelloReceived)
            {
                TlsServerSelection selection = BuildSelection(_serverOptions);
                _resume.Clear();
                _engine.Resume(_ => selection, _resume);
                if (_resume.Bytes.Length > 0)
                {
                    _accumulated.AddBytes(_resume.Bytes);
                }
            }
            else if (ev.Kind == TlsEventKind.PeerAlert)
            {
                _peerAlerted = true;
                _peerAlert = ev.Alert;
            }
            else if (ev.Kind == TlsEventKind.HandshakeCompleted)
            {
                if (_options.KeyLog is not null)
                {
                    _engine.WriteKeyLog(_options.KeyLog);
                }

                _engine.ReleaseIdleBuffers();
            }
            else if (ev.Kind == TlsEventKind.ClientCertificateReceived)
            {
                _engine.Resume(true, _resume);
                if (_resume.Bytes.Length > 0)
                {
                    _accumulated.AddBytes(_resume.Bytes);
                }
            }
        }
    }

    private void WriteDeferredAlert()
    {
        if (_engine is not { HasDeferredAlert: true })
        {
            return;
        }

        Span<byte> alert = stackalloc byte[64];
        int written = _engine.ProtectAlert(2, _engine.LastLocalAlert, alert);
        _engine.ClearDeferredAlert();
        _accumulated.AddBytes(alert[..written]);
    }

    private static TlsAlgorithmPolicy EffectivePolicy(TlsStreamOptions options) =>
        FipsEnvironment.IsEnabled() || options.AlgorithmPolicy == TlsAlgorithmPolicy.FipsApprovedOnly
            ? TlsAlgorithmPolicy.FipsApprovedOnly
            : TlsAlgorithmPolicy.Default;

    private static void ValidateProtocols(SslProtocols protocols)
    {
        if (protocols == SslProtocols.None)
        {
            return;
        }

        const SslProtocols allowed = SslProtocols.Tls12 | SslProtocols.Tls13;
        if ((protocols & ~allowed) != 0 || (protocols & allowed) == 0)
        {
            throw new TlsVersionNotSupportedException();
        }
    }

    private static SslProtocols EffectiveProtocols(SslProtocols protocols) =>
        protocols == SslProtocols.None ? SslProtocols.Tls12 | SslProtocols.Tls13 : protocols;

    private TlsServerSelection BuildSelection(SslServerAuthenticationOptions options)
    {
        X509Certificate2 certificate = CertificateOf(options)
            ?? throw new InvalidOperationException("A server certificate is required.");
        string[]? protocols = ProtocolNames(options.ApplicationProtocols);
        ushort[]? ciphers = _options.CipherSuites ?? CipherIds(options.CipherSuitesPolicy);
        return new TlsServerSelection
        {
            Certificate = certificate,
            ApplicationProtocols = protocols,
            RequireApplicationProtocol = protocols is { Length: > 0 },
            RequestClientCertificate = options.ClientCertificateRequired || _options.RequestClientCertificate,
            RequireClientCertificate = options.ClientCertificateRequired,
            ClientCertificateCallback = options.RemoteCertificateValidationCallback,
            ClientTrustAnchors = _options.ClientTrustAnchors,
            Groups = _options.Groups,
            CipherSuites = ciphers,
            PreferServerCipherOrder = true,
            Tickets = _options.Tickets,
        };
    }

    private static X509Certificate2? CertificateOf(SslServerAuthenticationOptions options)
    {
        if (options.ServerCertificate is X509Certificate2 certificate)
        {
            return certificate;
        }

        return options.ServerCertificateContext?.TargetCertificate;
    }

    private static string[]? ProtocolNames(List<SslApplicationProtocol>? protocols)
    {
        if (protocols is null || protocols.Count == 0)
        {
            return null;
        }

        var names = new string[protocols.Count];
        for (int i = 0; i < protocols.Count; i++)
        {
            names[i] = System.Text.Encoding.ASCII.GetString(protocols[i].Protocol.Span);
        }

        return names;
    }

    private static ushort[]? CipherIds(System.Net.Security.CipherSuitesPolicy? policy)
    {
        if (policy is null)
        {
            return null;
        }

        var ids = new List<ushort>();
        try
        {
#pragma warning disable CA1416
            foreach (TlsCipherSuite suite in policy.AllowedCipherSuites)
            {
                ushort id = (ushort)suite;
                if (id is 0x1301 or 0x1302 or 0x1303 or 0xC02B or 0xC02F or 0xC02C or 0xC030 or 0xCCA9 or 0xCCA8)
                {
                    ids.Add(id);
                }
            }
#pragma warning restore CA1416
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }

        return ids.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine.Dispose();
        _step.Release();
        _resume.Release();
        _accumulated.Release();
    }
}
