using System;
using System.Buffers;

namespace Titanium.Tls;

/// <summary>
/// A browser ClientHello shape. The engine asks the profile for the hello and checks the
/// peer's reply against what that hello offered.
/// </summary>
public class TlsFingerprintProfile
{
    /// <summary>Profiles are created by a derived type.</summary>
    protected TlsFingerprintProfile()
    {
    }

    /// <summary>A short profile name, such as the browser family.</summary>
    public virtual string Name => string.Empty;

    /// <summary>The captured browser version this profile was measured from.</summary>
    public virtual string Version => string.Empty;

    /// <summary>Whether this profile can offer every captured group.</summary>
    public virtual TlsFingerprintFidelity Fidelity => TlsFingerprintFidelity.Full;

    /// <summary>Writes one or more TLS records containing a ClientHello.</summary>
    /// <param name="context">Server name, key shares, and any HelloRetryRequest state.</param>
    /// <param name="destination">Receives the record bytes.</param>
    public virtual void BuildClientHello(ClientHelloContext context, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(destination);
    }

    internal virtual TlsFingerprintFidelity EffectiveFidelity(TlsAlgorithmPolicy policy) =>
        policy == TlsAlgorithmPolicy.FipsApprovedOnly ? TlsFingerprintFidelity.ReducedFipsPolicy : Fidelity;

    internal virtual void BuildClientHello(ClientHelloContext context, IBufferWriter<byte> destination, TlsAlgorithmPolicy policy) =>
        BuildClientHello(context, destination);
}
