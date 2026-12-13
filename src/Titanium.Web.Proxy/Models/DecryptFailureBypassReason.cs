namespace Titanium.Web.Proxy.Models;

/// <summary>
///     Why a host was learned as a decrypt-failure bypass. Lets a UI show a distinct reason instead of
///     one generic "decrypt failure" label, so an operator can tell an origin TLS rejection from a
///     bot-management HTTP block or a rejected certificate.
/// </summary>
public enum DecryptFailureBypassReason
{
    /// <summary>Reason not recorded (a forced learn with no classified failure, or an older entry).</summary>
    Unknown = 0,

    /// <summary>
    ///     Origin TLS handshake failed under MITM: a remote alert from the origin, or a non-certificate
    ///     handshake failure. Local non-certificate alerts sent by this stack are never learned.
    /// </summary>
    OriginTlsFailure = 1,

    /// <summary>
    ///     Certificate validation was rejected: the origin certificate failed validation, or the client
    ///     rejected the proxy certificate (pinning / untrusted root).
    /// </summary>
    CertificateRejected = 2,

    /// <summary>Origin answered the decrypted request with an HTTP 403 bot-management block.</summary>
    Http403Block = 3,

    /// <summary>Origin answered the decrypted request with an HTTP 429 bot-management block.</summary>
    Http429Block = 4
}
