using System;
using System.IO;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Network.Auth;
using Titanium.Web.Proxy.ProxySocket;

namespace Titanium.Web.Proxy.Network.Socks;

/// <summary>
///     RFC 1961 (<c>GSS-API authentication for SOCKS V5</c>) message framing, shared by the downstream
///     acceptor and the upstream initiator so one implementation defines the wire format.
///     <para>
///         Every message is <c>VER(1) MTYP(1) LEN(2) TOKEN(LEN)</c> with <c>VER == 1</c>. An abort is the
///         two-byte <c>VER(1) ABORT(0xff)</c>. Message protection (<c>MTYP == 3</c>) is deliberately not
///         negotiated: the SOCKS greeting then carries the request in the clear, which is what RFC 1961
///         §4 permits a peer to do when it declines the protection subnegotiation.
///     </para>
/// </summary>
internal static class SocksGssapi
{
    internal const byte Version = 1;

    internal const byte MessageAuthentication = 0x01;

    internal const byte MessageProtection = 0x02;

    internal const byte MessageData = 0x03;

    internal const byte MessageAbort = 0xff;

    /// <summary>Bounds a peer that keeps the handshake alive forever. A real Kerberos/NTLM exchange needs two or three legs.</summary>
    internal const int MaxRounds = 16;

    private const int HeaderLength = 4;

    /// <summary>
    ///     Runs the acceptor side of an RFC 1961 exchange over <paramref name="stream" />.
    ///     Returns <see langword="true" /> only when the provider reported a completed context; any other
    ///     outcome writes the abort frame so the client is told rather than left hanging.
    /// </summary>
    internal static async Task<bool> AcceptServerAsync(Stream stream, ProxyNegotiateAcceptor acceptor,
        CancellationToken cancellationToken)
    {
        for (var round = 0; round < MaxRounds; round++)
        {
            var (frameOk, messageType, token) = await ReadFrameAsync(stream, cancellationToken)
                .ConfigureAwait(false);
            if (!frameOk) break;
            if (messageType == MessageAbort) return false;

            var leg = acceptor.Accept(token, out var challenge);
            if (leg == ProxyNegotiateLeg.Failed) break;

            await WriteFrameAsync(stream, MessageAuthentication, challenge ?? Array.Empty<byte>(), cancellationToken)
                .ConfigureAwait(false);

            if (leg == ProxyNegotiateLeg.Completed) return true;
        }

        await WriteAbortAsync(stream, cancellationToken).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    ///     Runs the initiator side of an RFC 1961 exchange and returns the authenticated context, or throws
    ///     <see cref="ProxyException" /> when the peer aborts or the provider rejects the exchange.
    ///     <para>
    ///         Two completion shapes exist and both must work. When the provider completes <i>after</i>
    ///         consuming the server's last token it produced no token of its own, so the server's confirmation
    ///         has already been read and reading again would block. When it completes <i>while</i> producing a
    ///         token (Kerberos completes on the first leg), the server still owes the frame RFC 1961 §3.6
    ///         defines - a zero-length token when it has nothing more to say - so exactly one is consumed.
    ///     </para>
    /// </summary>
    /// <param name="stream">The stream to the SOCKS server, positioned just after the method selection reply.</param>
    /// <param name="options">Client provider options (package, target name, credentials).</param>
    /// <param name="cancellationToken">Aborts a stalled exchange.</param>
    internal static async Task<NegotiateAuthentication> AuthenticateClientAsync(Stream stream,
        NegotiateAuthenticationClientOptions options, CancellationToken cancellationToken)
    {
        var authentication = new NegotiateAuthentication(options);
        try
        {
            byte[]? incoming = null;
            for (var round = 0; round < MaxRounds; round++)
            {
                var outgoing = authentication.GetOutgoingBlob(incoming, out var status);
                if (status is not (NegotiateAuthenticationStatusCode.Completed
                    or NegotiateAuthenticationStatusCode.ContinueNeeded))
                {
                    throw new ProxyException($"SOCKS5 GSS-API authentication failed: {status}.");
                }

                var sentToken = outgoing is { Length: > 0 };
                if (sentToken)
                {
                    await WriteFrameAsync(stream, MessageAuthentication, outgoing!, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (status == NegotiateAuthenticationStatusCode.Completed && !sentToken) return authentication;

                var (frameOk, messageType, token) = await ReadFrameAsync(stream, cancellationToken)
                    .ConfigureAwait(false);
                if (!frameOk)
                    throw new ProxyException("SOCKS5 GSS-API peer closed the connection during authentication.");
                if (messageType == MessageAbort)
                    throw new ProxyException("SOCKS5 GSS-API peer aborted the authentication exchange.");

                if (status == NegotiateAuthenticationStatusCode.Completed) return authentication;

                incoming = token;
            }

            throw new ProxyException("SOCKS5 GSS-API peer exceeded the authentication round limit.");
        }
        catch
        {
            authentication.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Writes one RFC 1961 frame. A token longer than the 16-bit length field allows is rejected rather
    ///     than truncated, which would desynchronize the peer.
    /// </summary>
    internal static async Task WriteFrameAsync(Stream stream, byte messageType, ReadOnlyMemory<byte> token,
        CancellationToken cancellationToken)
    {
        if (token.Length > ushort.MaxValue)
            throw new ProxyException("SOCKS5 GSS-API token exceeds the 16-bit frame length.");

        var frame = new byte[HeaderLength + token.Length];
        frame[0] = Version;
        frame[1] = messageType;
        frame[2] = (byte)(token.Length >> 8);
        frame[3] = (byte)token.Length;
        token.CopyTo(frame.AsMemory(HeaderLength));
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    private static Task WriteAbortAsync(Stream stream, CancellationToken cancellationToken)
    {
        return stream.WriteAsync(new[] { Version, MessageAbort }, cancellationToken).AsTask();
    }

    /// <summary>
    ///     Reads one RFC 1961 message (<c>VER MTYP LEN_HI LEN_LO TOKEN</c>). Validates the version so a peer
    ///     speaking something other than RFC 1961 is rejected instead of having its bytes reinterpreted as a
    ///     token length. An abort is the two-octet <c>01 FF</c> form and yields an empty token.
    /// </summary>
    private static async Task<(bool Ok, byte MessageType, byte[] Token)> ReadFrameAsync(Stream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[2];
        if (!await SocksIo.ReadExactAsync(stream, header, 0, 2, cancellationToken).ConfigureAwait(false))
            return (false, 0, Array.Empty<byte>());

        if (header[0] != Version) return (false, 0, Array.Empty<byte>());

        var messageType = header[1];
        if (messageType == MessageAbort) return (true, MessageAbort, Array.Empty<byte>());

        if (!await SocksIo.ReadExactAsync(stream, header, 0, 2, cancellationToken).ConfigureAwait(false))
            return (false, 0, Array.Empty<byte>());

        var length = (header[0] << 8) | header[1];
        var token = new byte[length];
        if (length > 0 &&
            !await SocksIo.ReadExactAsync(stream, token, 0, length, cancellationToken).ConfigureAwait(false))
            return (false, 0, Array.Empty<byte>());

        return (true, messageType, token);
    }
}
