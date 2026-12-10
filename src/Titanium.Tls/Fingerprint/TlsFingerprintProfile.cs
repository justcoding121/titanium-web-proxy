using System.Buffers;

namespace Titanium.Tls;

/// <summary>
/// A browser ClientHello shape. The engine asks the profile for the hello and checks the
/// peer's reply against what that hello offered.
/// </summary>
#pragma warning disable CA1715 // Published type name. An I prefix would change every public signature that already uses this profile.
public interface TlsFingerprintProfile
{
    /// <summary>A short profile name, such as the browser family.</summary>
    string Name { get; }

    /// <summary>The captured browser version this profile was measured from.</summary>
    string Version { get; }

    /// <summary>Whether this profile can offer every captured group.</summary>
    TlsFingerprintFidelity Fidelity { get; }

    /// <summary>Writes one or more TLS records containing a ClientHello.</summary>
    /// <param name="context">Server name, key shares, and any HelloRetryRequest state.</param>
    /// <param name="destination">Receives the record bytes.</param>
    void BuildClientHello(ClientHelloContext context, IBufferWriter<byte> destination);
}
#pragma warning restore CA1715
