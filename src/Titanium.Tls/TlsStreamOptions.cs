using System.Security.Cryptography.X509Certificates;

namespace Titanium.Tls;

/// <summary>Options the BCL authentication types do not carry.</summary>
public sealed class TlsStreamOptions
{
    /// <summary>The ClientHello profile. The engine hello does not use it yet; <see cref="TlsStream.FingerprintFidelity"/> still reports it.</summary>
    public TlsFingerprintProfile? FingerprintProfile { get; set; }

    /// <summary>
    /// When true, a transport end without <c>close_notify</c> throws. The default matches
    /// <c>SslStream</c> after the handshake: a clean TCP close with no partial record returns zero.
    /// A truncated record, or EOF before authentication, still throws.
    /// </summary>
    public bool StrictCloseNotify { get; set; }

    /// <summary>Optional NSS key log. Leave null except while debugging.</summary>
    public ITlsKeyLogSink? KeyLog { get; set; }

    /// <summary>Algorithms the handshake may offer or select. <see cref="TlsAlgorithmPolicy.Default"/> keeps the ordinary set.</summary>
    public TlsAlgorithmPolicy AlgorithmPolicy { get; set; }

    /// <summary>
    /// Allows authentication while FIPS mode is on. Without it, and without <c>TITANIUM_MANAGED_STACK_FIPS_OVERRIDE=1</c>,
    /// authentication throws <see cref="System.NotSupportedException"/>.
    /// </summary>
    public bool AllowManagedStackUnderFips { get; set; }

    internal ITlsSessionCache? SessionCache { get; set; }

    internal IEntropySource? Entropy { get; set; }

    internal X509Certificate2Collection? TrustAnchors { get; set; }

    internal NamedGroup[]? Groups { get; set; }

    internal ushort[]? CipherSuites { get; set; }

    internal ITicketProtector? Tickets { get; set; }

    /// <summary>
    /// When true, a resumed connection may use TLS 1.3 0-RTT early data. Off by default.
    /// The server advertises it only when this is set and <see cref="EarlyDataReplay"/> is set.
    /// The client offers it only when this is set, <see cref="EarlyData"/> is not empty, and the ticket allows it.
    /// A fingerprint profile suppresses it. Early data is not forward secret; see <see cref="TlsStream.EarlyDataLacksForwardSecrecy"/>.
    /// </summary>
    public bool EnableEarlyData { get; set; }

    /// <summary>
    /// Bytes to send on a resumed client when <see cref="EnableEarlyData"/> is set.
    /// If the server accepts them, they are not sent again. If the server rejects them, they are sent once after the handshake.
    /// </summary>
    public byte[]? EarlyData { get; set; }

    /// <summary>
    /// The shared single-use register a server must hold before it will accept 0-RTT.
    /// Without it, early data is rejected and the handshake continues at 1-RTT.
    /// </summary>
    public EarlyDataAntiReplay? EarlyDataReplay { get; set; }

    /// <summary>Test switch. Sends <see cref="EarlyData"/> past the ticket limit so the peer alerts.</summary>
    internal bool SendOversizedEarlyData { get; set; }

    internal bool RequestClientCertificate { get; set; }

    internal bool SuppressExtendedMasterSecret { get; set; }

    internal X509Certificate2Collection? ClientTrustAnchors { get; set; }
}

/// <summary>Selects server authentication options after the ClientHello arrives.</summary>
/// <param name="stream">The stream that received the hello.</param>
/// <param name="hello">The server name and the protocols the stack offered.</param>
/// <param name="state">The state passed to <see cref="TlsStream.AuthenticateAsServerAsync(TlsServerOptionsSelectionCallback, object?, System.Threading.CancellationToken)"/>.</param>
/// <param name="cancellationToken">Cancels the selection.</param>
/// <returns>The options used for the rest of the handshake.</returns>
public delegate System.Threading.Tasks.ValueTask<System.Net.Security.SslServerAuthenticationOptions> TlsServerOptionsSelectionCallback(
    TlsStream stream,
    System.Net.Security.SslClientHelloInfo hello,
    object? state,
    System.Threading.CancellationToken cancellationToken);
