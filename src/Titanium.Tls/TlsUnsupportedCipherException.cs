using System.Globalization;
using System.Security.Authentication;

namespace Titanium.Tls;

/// <summary>The peer selected a cipher suite this stack will not use for TLS 1.2.</summary>
public sealed class TlsUnsupportedCipherException : AuthenticationException
{
    /// <summary>Creates the exception for the suite the peer selected.</summary>
    /// <param name="cipher">The cipher suite code.</param>
    public TlsUnsupportedCipherException(ushort cipher)
        : base("The remote party selected an unsupported cipher suite: " + cipher.ToString("X4", CultureInfo.InvariantCulture) + ".")
    {
        CipherSuite = cipher;
    }

    /// <summary>The cipher suite the peer selected.</summary>
    public ushort CipherSuite { get; }
}
