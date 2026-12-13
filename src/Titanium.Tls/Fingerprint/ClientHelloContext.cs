using System;
using System.Collections.Generic;

namespace Titanium.Tls;

/// <summary>
/// Inputs for one ClientHello. Pass the same <see cref="HelloRetryState"/> on the
/// ClientHello that follows a HelloRetryRequest so the extension order and GREASE values stay put.
/// </summary>
public sealed class ClientHelloContext
{
    /// <summary>The DNS name to put in the server_name extension. A null name omits that extension.</summary>
    public string? ServerName { get; set; }

    /// <summary>Protocols for the ALPN extension. Null uses the profile's own list.</summary>
    public IReadOnlyList<string>? ApplicationProtocols { get; set; }

    /// <summary>
    /// Key-share bytes keyed by the named group. The profile places these bytes; it does not invent them.
    /// A GREASE share is the exception and is filled from the entropy source.
    /// </summary>
    public IReadOnlyDictionary<ushort, byte[]>? KeyShares { get; set; }

    /// <summary>A session ticket. When set, the profile appends <c>pre_shared_key</c> as the last extension.</summary>
    public byte[]? SessionTicket { get; set; }

    /// <summary>The PSK binder that matches <see cref="SessionTicket"/>.</summary>
    public byte[]? PskBinder { get; set; }

    /// <summary>Opaque state written by the profile on the first ClientHello and read back after a HelloRetryRequest.</summary>
    public byte[]? HelloRetryState { get; set; }

    /// <summary>
    /// The encoded QUIC transport parameters for a ClientHello carried in a QUIC Initial packet
    /// (RFC 9001 section 8.2). When set, the profile writes <c>quic_transport_parameters</c> (57) as a fixed
    /// extension and adapts its shape to the datagram transport: an empty legacy session id, TLS 1.3 only,
    /// and no application settings. A null value keeps the stream-transport hello unchanged.
    /// </summary>
    public ReadOnlyMemory<byte>? QuicTransportParameters { get; set; }

    /// <summary>
    /// True for the ClientHello that answers a HelloRetryRequest. The key_share extension then carries
    /// exactly the entries in <see cref="KeyShares"/>, because the server named the one group it wants.
    /// </summary>
    internal bool AnswersHelloRetry { get; set; }
}
