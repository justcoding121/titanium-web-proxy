namespace Titanium.Tls.Tests;

internal static class SessionTestFactory
{
    internal static TlsResumptionTicket Ticket(
        byte[] ticket, uint lifetime, uint ageAdd, byte[] nonce, byte[] psk, ushort cipher, long issuedUnixSeconds) =>
        new(new TlsResumptionTicket.TicketMaterial
        {
            Ticket = ticket,
            Lifetime = lifetime,
            AgeAdd = ageAdd,
            Nonce = nonce,
            Psk = psk,
            Cipher = cipher,
            IssuedUnixSeconds = issuedUnixSeconds,
        });

    internal static Tls12ServerSession Session(
        byte[] master,
        byte[] clientVerify,
        byte[] serverVerify,
        ushort cipher,
        bool extendedMasterSecret,
        string? alpn,
        string thumbprint,
        long expiresUnixSeconds) =>
        new(new Tls12ServerSession.Tls12SessionParts
        {
            Master = master,
            ClientVerify = clientVerify,
            ServerVerify = serverVerify,
            Cipher = cipher,
            ExtendedMasterSecret = extendedMasterSecret,
            Alpn = alpn,
            Thumbprint = thumbprint,
            ExpiresUnixSeconds = expiresUnixSeconds,
        });
}
