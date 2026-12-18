using System.Net.Security;
using System.Security.Authentication;
using Titanium.Tls;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     The detached TLS record-layer state handed from the session path to an inline shard, or back
///     from a shard to the session path when the relay declines a connection.
/// </summary>
internal sealed class H1InlineTlsHandoff
{
    internal H1InlineTlsHandoff(TlsTrafficKeys keys, byte[] ciphertext, byte[] plaintext,
        SslProtocols protocol, TlsCipherSuite cipherSuite)
    {
        Keys = keys;
        Ciphertext = ciphertext;
        Plaintext = plaintext;
        Protocol = protocol;
        CipherSuite = cipherSuite;
    }

    internal TlsTrafficKeys Keys { get; }

    /// <summary>Unconsumed ciphertext bytes already read from the client socket.</summary>
    internal byte[] Ciphertext { get; }

    /// <summary>Decrypted plaintext bytes not yet consumed by the relay.</summary>
    internal byte[] Plaintext { get; }

    internal SslProtocols Protocol { get; }

    internal TlsCipherSuite CipherSuite { get; }

    internal void DisposeKeys()
    {
        Keys.Read?.Dispose();
        Keys.Write?.Dispose();
    }
}

/// <summary>One connection handed to an inline shard: a client descriptor and optional detached TLS state.</summary>
internal readonly struct H1InlineIntake
{
    internal H1InlineIntake(int client, H1InlineTlsHandoff? handoff)
    {
        Client = client;
        Handoff = handoff;
    }

    internal int Client { get; }

    internal H1InlineTlsHandoff? Handoff { get; }
}

/// <summary>
///     The detached TLS record-layer state of an origin leg dialled and handshaken off the shard thread, handed back
///     to the shard so the inline relay can encrypt the request and decrypt the response without a thread-pool hop.
///     Mirrors <see cref="H1InlineTlsHandoff" /> for the origin direction.
/// </summary>
internal sealed class H1InlineOriginTlsHandoff
{
    internal H1InlineOriginTlsHandoff(TlsTrafficKeys keys, byte[] ciphertext, byte[] plaintext,
        SslProtocols protocol, TlsCipherSuite cipherSuite)
    {
        Keys = keys;
        Ciphertext = ciphertext;
        Plaintext = plaintext;
        Protocol = protocol;
        CipherSuite = cipherSuite;
    }

    internal TlsTrafficKeys Keys { get; }

    /// <summary>Unconsumed ciphertext bytes already read from the origin socket.</summary>
    internal byte[] Ciphertext { get; }

    /// <summary>Decrypted plaintext bytes not yet consumed by the relay.</summary>
    internal byte[] Plaintext { get; }

    internal SslProtocols Protocol { get; }

    internal TlsCipherSuite CipherSuite { get; }

    internal void DisposeKeys()
    {
        Keys.Read?.Dispose();
        Keys.Write?.Dispose();
    }
}

/// <summary>
///     One origin-TLS handoff queued to a shard: the connection that requested the dial, the origin descriptor, and
///     the detached TLS state. A null <see cref="Handoff" /> is the failure signal for a dial that could not complete.
/// </summary>
internal readonly struct H1InlineOriginTlsIntake
{
    internal H1InlineOriginTlsIntake(H1InlineConnection connection, int origin, H1InlineOriginTlsHandoff? handoff)
    {
        Connection = connection;
        Origin = origin;
        Handoff = handoff;
    }

    internal H1InlineConnection Connection { get; }

    internal int Origin { get; }

    internal H1InlineOriginTlsHandoff? Handoff { get; }
}
