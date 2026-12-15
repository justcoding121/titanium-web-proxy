namespace Titanium.Tls;

/// <summary>
/// Why a server handshake did or did not resume a session ticket. The engine records the reason beside
/// <see cref="TlsEngine.AcceptedResumption"/> so a test, a probe, or a diagnostic hook can tell "the
/// client never offered a ticket" from "the ticket it offered was refused, and why".
/// </summary>
/// <remarks>
/// Recording the reason is one enum write on a path that has already paid for a ticket unprotect or a
/// binder compare, so it costs a handshake nothing measurable and nothing is allocated.
/// </remarks>
internal enum TlsResumptionOutcome : byte
{
    /// <summary>No decision was recorded: the handshake has not reached the resumption point.</summary>
    None = 0,

    /// <summary>The ticket was accepted and this handshake resumed.</summary>
    Resumed,

    /// <summary>The listener holds no ticket protector, so it can neither issue nor accept a ticket.</summary>
    NoTicketProtector,

    /// <summary>
    /// The listener requested a client certificate. A ticket does not carry one, so resuming would skip
    /// <c>CertificateRequest</c> and silently drop client authentication.
    /// </summary>
    ClientCertificateRequested,

    /// <summary>The client offered no <c>pre_shared_key</c> extension: this is a full handshake by request.</summary>
    NoPskExtension,

    /// <summary>
    /// The client offered no <c>psk_key_exchange_modes</c>, or none this listener accepts. RFC 8446
    /// section 4.2.9 requires the extension before <c>pre_shared_key</c>, and the server needs
    /// <c>psk_dhe_ke</c> to keep the forward secret key exchange in the handshake.
    /// </summary>
    NoDheKeyExchange,

    /// <summary>The <c>pre_shared_key</c> or its ticket vector did not parse.</summary>
    MalformedExtension,

    /// <summary>The ticket did not unwrap: it is unknown, corrupt, or encrypted under a retired key.</summary>
    TicketInvalid,

    /// <summary>
    /// The ticket unwrapped but belongs to another suite, another name, another ALPN, another leaf, or its
    /// lifetime has passed.
    /// </summary>
    MetadataMismatch,

    /// <summary>The ticket was acceptable but the binder did not verify, which a client cannot recover from.</summary>
    BinderMismatch,
}
